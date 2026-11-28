using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;

namespace ChameLab.Protocol;

public sealed partial class ChameleonClient
{
    private async Task SearchConfiguredMifareKeysAsync(MifareDump dump, IReadOnlyList<byte[]> keyDict,
        MifareKeySearchOptions options, bool onlyMissingData, IProgress<MifareKeyProgress>? progress, CancellationToken ct)
    {
        var control = options.SectorControl ?? new MifareSectorControl();
        if (options.SectorControl is not null && options.Session is null)
            options = options with { Session = new MifareRecoverySession() };
        bool SeedFound() => options.StopAfterFirstKey && dump.KeyA.Concat(dump.KeyB).Any(k => k is not null);
        ct.ThrowIfCancellationRequested();
        if (SeedFound()) return;
        var dictionary = keyDict.Where(k => k.Length == 6).DistinctBy(Convert.ToHexString).ToArray();
        var sectors = options.GetSectorOrder(dump.SectorCount).Where(s =>
            (dump.KeyA[s] is null || dump.KeyB[s] is null) &&
            (!onlyMissingData || !Enumerable
                .Range(MifareClassic.SectorFirstBlock(s), MifareClassic.BlocksInSector(s))
                .All(b => dump.GetBlock(b) is { Length: 16 }))).ToArray();
        if (sectors.Length == 0) return;
        using var pass = control.EnterPass(sectors);
        byte[]? Known((int Sector, MfKeyType Type) pair) =>
            pair.Type == MfKeyType.A ? dump.KeyA[pair.Sector] : dump.KeyB[pair.Sector];
        (int Sector, MfKeyType Type)[] Pending() => pass.Snapshot()
            .SelectMany(s => new[] { (Sector: s, Type: MfKeyType.A), (Sector: s, Type: MfKeyType.B) })
            .Where(p => Known(p) is null).ToArray();
        void Found((int Sector, MfKeyType Type) pair, byte[] key)
        {
            if (Known(pair) is not null) return;
            if (pair.Type == MfKeyType.A) dump.KeyA[pair.Sector] = key;
            else dump.KeyB[pair.Sector] = key;
            if (dump.KeyA[pair.Sector] is not null && dump.KeyB[pair.Sector] is not null)
                pass.Complete(pair.Sector);
            progress?.Report(new(pair.Sector, pair.Type, MifareKeyPhase.Found, 0, 0, key));
        }
        async Task Singles()
        {
            var finishedPairs = new HashSet<(int Sector, MfKeyType Type)>();
            while (pass.TryNext(out var s))
            {
                ct.ThrowIfCancellationRequested();
                if (SeedFound()) return;
                if (Known((s, MfKeyType.A)) is not null && Known((s, MfKeyType.B)) is not null)
                {
                    pass.Complete(s);
                    continue;
                }
                var skipped = false;
                foreach (var type in new[] { MfKeyType.A, MfKeyType.B })
                {
                    ct.ThrowIfCancellationRequested();
                    if (SeedFound()) return;
                    if (Known((s, type)) is not null || finishedPairs.Contains((s, type))) continue;
                    var completed = await control.RunAsync(s, ct, async token =>
                    {
                        if (type == MfKeyType.B && options.Session is { } session && dump.KeyA[s] is { } a
                            && dump.KeyB[s] is null && !session.TrailersChecked.Contains(s))
                        {
                            for (var attempt = 0; attempt < 2; attempt++)
                                try
                                {
                                    token.ThrowIfCancellationRequested();
                                    var trailer = await Mf1ReadBlockAsync(MifareClassic.SectorTrailerBlock(s), MfKeyType.A, a);
                                    if (trailer.Length != 16 || !MifareClassic.AccessBitsValid(trailer)) break;
                                    session.TrailersChecked.Add(s);
                                    dump.SetTrailerFromCard(s, trailer);
                                    if (MifareClassic.KeyBReadable(trailer)) Found((s, MfKeyType.B), trailer[10..16]);
                                    break;
                                }
                                catch (ChameleonException ex) when (ex.Status != Status.HfTagNo)
                                { if (ex.Status == Status.MfErrAuth) break; }
                        }
                        if (Known((s, type)) is not null) return;
                        var own = (type == MfKeyType.A ? dump.KeyA : dump.KeyB).OfType<byte[]>().ToArray();
                        var other = (type == MfKeyType.A ? dump.KeyB : dump.KeyA).OfType<byte[]>().ToArray();
                        if (await FindSectorKeyAsync(MifareClassic.SectorFirstBlock(s), type, s, dictionary, own, other, progress, token, options.Session) is { } key)
                        {
                            if (type == MfKeyType.A) dump.KeyA[s] = key;
                            else dump.KeyB[s] = key;
                        }
                    });
                    if (!completed) { skipped = true; break; }
                    finishedPairs.Add((s, type));
                    if (Known((s, MfKeyType.A)) is not null && Known((s, MfKeyType.B)) is not null)
                        pass.Complete(s);
                }
                if (!skipped) pass.Complete(s);
            }
        }

        if (options.Method == MifareKeySearchMethod.SingleKey || !await SupportsBatchKeyCheckAsync(ct))
        {
            await Singles();
            return;
        }

        // Firmware 2012 always walks sectors in ascending order. Split a rotated/shuffled order
        // into ascending runs, preserving its order without requiring a different firmware.
        static IEnumerable<(int Sector, MfKeyType Type)[]> Runs((int Sector, MfKeyType Type)[] pairs)
        {
            var run = new List<(int Sector, MfKeyType Type)>();
            foreach (var pair in pairs)
            {
                if (run.Count > 0 && pair.Sector < run[^1].Sector) { yield return run.ToArray(); run.Clear(); }
                run.Add(pair);
            }
            if (run.Count > 0) yield return run.ToArray();
        }
        var reused = new HashSet<string>();
        async Task BatchInOrder(IReadOnlyList<byte[]> keys, int dictionaryDone = 0)
        {
            if (keys.Count == 0) return;
            var deferredSectors = new HashSet<int>();
            foreach (var run in Runs(Pending()))
            {
                ct.ThrowIfCancellationRequested();
                if (SeedFound()) return;
                // Only combine adjacent pairs. GroupBy would move a later sector ahead of an
                // intervening sector when their retained rejection lists differ.
                var groups = new List<(string Keys, List<(int Sector, MfKeyType Type)> Pairs)>();
                foreach (var pair in run.Where(p => Known(p) is null && !deferredSectors.Contains(p.Sector)))
                {
                    var signature = string.Join(",", keys.Where(k => options.Session?.Rejected.Contains(
                        (MifareClassic.SectorTrailerBlock(pair.Sector), pair.Type, MifareRecoverySession.Value(k))) != true)
                        .Select(Convert.ToHexString));
                    if (groups.Count == 0 || groups[^1].Keys != signature) groups.Add((signature, []));
                    groups[^1].Pairs.Add(pair);
                }
                foreach (var group in groups)
                {
                    if (SeedFound()) return;
                    var candidates = group.Keys.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Convert.FromHexString).ToArray();
                    if (candidates.Length == 0) continue;
                    var activePairs = group.Pairs.Where(p => Known(p) is null && !deferredSectors.Contains(p.Sector)).ToArray();
                    if (activePairs.Length == 0) continue;
                    var before = control.SkipVersion;
                    await CheckMifareKeysOfSectorsAsync(activePairs,
                        candidates, onFound: Found, ct: ct, stopAfterFirstKey: options.StopAfterFirstKey,
                        session: options.Session, sectorControl: control, onChecking: (pairs, done) =>
                        {
                            foreach (var pair in pairs)
                                progress?.Report(new(pair.Sector, pair.Type, MifareKeyPhase.Searching,
                                    dictionaryDone + done, dictionary.Length, null));
                        });
                    if (control.SkipVersion != before)
                        deferredSectors.Add(activePairs[0].Sector);
                }
            }
            foreach (var key in keys) reused.Add(Convert.ToHexString(key));
        }
        async Task ReuseFoundKeys()
        {
            // A newly discovered A or trailer B gets priority over the rest of the dictionary.
            // Trying each distinct key only once also prevents repeated work on sectors it misses.
            while (Pending().Length > 0 && !SeedFound())
            {
                var key = dump.KeyA.Concat(dump.KeyB).OfType<byte[]>()
                    .FirstOrDefault(k => !reused.Contains(Convert.ToHexString(k)));
                if (key is null) break;
                reused.Add(Convert.ToHexString(key));
                await BatchInOrder([key]);
            }
        }

        try
        {
            await ReuseFoundKeys();
            if (options.Method == MifareKeySearchMethod.OneSector)
            {
                var finishedPairs = new HashSet<(int Sector, MfKeyType Type)>();
                while (pass.TryNext(out var s))
                {
                    ct.ThrowIfCancellationRequested();
                    if (SeedFound()) return;
                    if (Known((s, MfKeyType.A)) is not null && Known((s, MfKeyType.B)) is not null)
                    {
                        pass.Complete(s);
                        continue;
                    }
                    var skipped = false;
                    foreach (var type in new[] { MfKeyType.A, MfKeyType.B })
                    {
                        ct.ThrowIfCancellationRequested();
                        if (SeedFound()) return;
                        if (Known((s, type)) is not null || finishedPairs.Contains((s, type))) continue;
                        var completed = await control.RunAsync(s, ct, async token =>
                        {
                            var candidates = dictionary.Where(k => !reused.Contains(Convert.ToHexString(k)) && options.Session?.Rejected
                                .Contains((MifareClassic.SectorTrailerBlock(s), type, MifareRecoverySession.Value(k))) != true).ToArray();
                            progress?.Report(new(s, type, MifareKeyPhase.Searching, 0, candidates.Length, null));
                            await CheckMifareKeysOfSectorsAsync([(s, type)], candidates,
                                keysChecked: new DelegateProgress<int>(done =>
                                {
                                    if (Known((s, type)) is null)
                                        progress?.Report(new(s, type, MifareKeyPhase.Searching, done, candidates.Length, null));
                                }), onFound: Found, ct: token, stopAfterFirstKey: options.StopAfterFirstKey, session: options.Session, sectorControl: control);
                            if (Known((s, type)) is null)
                                progress?.Report(new(s, type, MifareKeyPhase.NotFound, candidates.Length, candidates.Length, null));
                        });
                        if (SeedFound()) return;
                        await ReuseFoundKeys();
                        if (!completed) { skipped = true; break; }
                        finishedPairs.Add((s, type));
                    }
                    if (!skipped) pass.Complete(s);
                }
            }
            else
            {
                var done = 0;
                while (done < dictionary.Length && Pending().Length > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunk = dictionary.Skip(done).Take(MifareKeyCheckBatchLimit).ToArray();
                    await BatchInOrder(chunk.Where(k => !reused.Contains(Convert.ToHexString(k))).ToArray(), done);
                    if (SeedFound()) return;
                    done += chunk.Length;
                    await ReuseFoundKeys();
                }
                // A sector deferred mid-chunk when pairs were split across groups may still have untested keys.
                while (Pending().Length > 0 && !SeedFound() && options.Session is { } session)
                {
                    var missed = false;
                    foreach (var pair in Pending())
                    {
                        var missing = dictionary.Where(k => !session.Rejected
                            .Contains((MifareClassic.SectorTrailerBlock(pair.Sector), pair.Type, MifareRecoverySession.Value(k)))).ToArray();
                        if (missing.Length == 0) continue;
                        missed = true;
                        await CheckMifareKeysOfSectorsAsync([pair], missing.Take(MifareKeyCheckBatchLimit).ToArray(),
                            onFound: Found, ct: ct, stopAfterFirstKey: options.StopAfterFirstKey,
                            session: session, sectorControl: control,
                            onChecking: (pairs, checkedCount) =>
                            {
                                foreach (var p in pairs)
                                    progress?.Report(new(p.Sector, p.Type, MifareKeyPhase.Searching,
                                        dictionary.Length - missing.Length + checkedCount, dictionary.Length, null));
                            });
                        await ReuseFoundKeys();
                        break;
                    }
                    if (!missed) break;
                }
                foreach (var pair in Pending())
                    progress?.Report(new(pair.Sector, pair.Type, MifareKeyPhase.NotFound, dictionary.Length, dictionary.Length, null));
            }
        }
        catch (Exception ex) when (ex is NotSupportedException || ex is ChameleonException { Status: not Status.HfTagNo })
        {
            // Rejected commands fall back; lost cards, cancellation and failed links propagate.
            await Singles();
        }
    }
}
