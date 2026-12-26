using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.Services;

public sealed record MifareAutoRecoveryResult(int MissingKeys, string? Message)
{
    public bool Complete => MissingKeys == 0;
    public string? Summary { get; init; }
}

public sealed partial class MifareKeyRecovery
{
    /// <summary>Spread recovered keys first, then choose an applicable recovery family.
    /// Only the supplied dictionary is searched. Every confirmed key is retained immediately.</summary>
    public async Task<MifareAutoRecoveryResult> RecoverAutomaticallyAsync(
        MifareDump dump, IReadOnlyList<byte[]> dictionary,
        IProgress<KeyRecoveryProgress>? progress = null, CancellationToken ct = default,
        MifareKeySearchOptions? options = null, bool useKnownUidKeys = true)
    {
        var started = _timeProvider.GetTimestamp();
        var session = MifareRecoverySession.For(dump, client);
        var search = (options ?? new()) with { StopAfterFirstKey = false, Session = session, SectorControl = _sectors };
        var keys = dictionary.Where(k => k.Length == 6).DistinctBy(Convert.ToHexString).ToArray();
        var rejected = session.Rejected;
        var reuseTiming = new AutoKeyReuseTiming();
        var senTiming = new NestedRecoveryTiming();
        bool HasSeed() => FirstKnownKey(dump) is not null;
        int Missing() => dump.KeyA.Concat(dump.KeyB).Count(k => k is null);
        var methodCounts = new Dictionary<string, int>();
        var stageMissing = Missing();
        void RecordMethod(string method, bool attempted = true)
        {
            var missing = Missing();
            var found = stageMissing - missing;
            stageMissing = missing;
            if (found > 0 || attempted)
                methodCounts[method] = methodCounts.GetValueOrDefault(method) + found;
        }
        void RecordDictionary() => RecordMethod(keys.Length > 0 ? Strings.Nav_Dictionaries : Strings.AutoRecovery_KnownKeys,
            attempted: keys.Length > 0);
        var sectorOrder = (options ?? new()).GetSectorOrder(dump.SectorCount);
        _sectors.SeedOrder(sectorOrder);
        using var autoPass = _sectors.EnterPass(sectorOrder
            .Where(s => dump.KeyA[s] is null || dump.KeyB[s] is null));
        async Task Store(int sector, MfKeyType type, byte[] key)
        {
            (type == MfKeyType.A ? dump.KeyA : dump.KeyB)[sector] = key;
            if (dump.KeyA[sector] is not null && dump.KeyB[sector] is not null)
                autoPass.Complete(sector);
            progress?.Report(new(Strings.Recovery_FoundKey, sector, type, KeyMark.Found, key));
            await RememberPositionAsync(dump, sector, type, key).ConfigureAwait(false);
        }
        var dictionaryProgress = new AutoDictionaryProgress(p =>
        {
            if (p.Phase == MifareKeyPhase.Found && p.Key is { } key)
            {
                if (dump.KeyA[p.Sector] is not null && dump.KeyB[p.Sector] is not null)
                    autoPass.Complete(p.Sector);
                QueueRememberPosition(dump, p.Sector, p.KeyType, key);
            }
            progress?.Report(new(p.Phase == MifareKeyPhase.Found ? Strings.Common_DictKeyFound
                    : Strings.Common_CheckingDictKeys, p.Sector, p.KeyType,
                p.Phase == MifareKeyPhase.Found ? KeyMark.Found
                    : p.Phase == MifareKeyPhase.Searching ? KeyMark.Checking : KeyMark.None, p.Key,
                string.Format(Strings.Recovery_KeyProgress,
                    p.Phase == MifareKeyPhase.Searching ? Math.Min(p.Tried + 1, p.Total) : p.Tried, p.Total))
                { Tried = p.Tried, Total = p.Total });
        });
        async Task Search(IReadOnlyList<byte[]> candidates, bool seedOnly)
        {
            if (candidates.Count == 0) return;
            try
            {
                await client.FindMifareKeysAsync(dump, candidates, dictionaryProgress, ct,
                    search with { StopAfterFirstKey = seedOnly }).ConfigureAwait(false);
            }
            finally { await FlushRememberedKeysAsync().ConfigureAwait(false); }
        }
        async Task Spread(TimeSpan? recoveryTime = null)
        {
            await ReadableKeysBAsync(dump, Store, session, ct);
            await SpreadKeysAsync(dump, Store, progress, rejected, ct, session, reuseTiming, recoveryTime);
            await ReadableKeysBAsync(dump, Store, session, ct);
            autoPass.CompleteWhere(s => dump.KeyA[s] is not null && dump.KeyB[s] is not null);
        }
        void Choosing(string method) => progress?.Report(new(Strings.AutoRecovery_Choosing,
            Detail: string.Format(Strings.AutoRecovery_NextMethod, method)));
        MifareAutoRecoveryResult Finish(string? reason = null)
        {
            ct.ThrowIfCancellationRequested();
            var missing = Missing();
            var message = missing == 0 ? null : string.Format(Strings.AutoRecovery_Incomplete, missing)
                + " " + (reason ?? Strings.AutoRecovery_TryReader);
            var elapsed = _timeProvider.GetElapsedTime(started);
            var duration = elapsed.TotalMinutes < 1
                ? string.Format(Strings.AutoRecovery_Seconds, elapsed.TotalSeconds)
                : elapsed.TotalHours < 1 ? $"{elapsed.Minutes}:{elapsed.Seconds:00}"
                : $"{(long)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
            var methods = string.Join(", ", methodCounts.Where(p => missing > 0 || p.Value > 0)
                .Select(p => $"{p.Key} ({p.Value})"));
            var summary = missing == 0 ? string.Format(Strings.AutoRecovery_SummaryComplete, duration)
                : string.Format(Strings.AutoRecovery_SummaryIncomplete, missing, duration);
            if (methods.Length > 0)
                summary += " " + string.Format(Strings.AutoRecovery_SummaryMethods, methods);
            if (missing > 0)
                summary += " " + (reason ?? Strings.AutoRecovery_ShortHint);
            progress?.Report(new(missing == 0 ? Strings.Recovery_Finished : message!));
            return new(missing, message) { Summary = summary };
        }

        try
        {
            await client.SetDeviceModeAsync(DeviceMode.Reader, ct);
            var tags = await client.Hf14aScanAsync(ct);
            if (tags.Count != 1 || !dump.Uid.AsSpan().SequenceEqual(tags[0].Uid))
                throw new InvalidOperationException(Strings.Recovery_CardChanged);
            if (Missing() == 0) return Finish();
            if (useKnownUidKeys) await KnownUidKeysAsync(dump, session, Store, progress, ct);
            await Spread();
            RecordMethod(Strings.AutoRecovery_KnownKeys, attempted: false);
            if (Missing() == 0) return Finish();
            var capabilities = await client.GetCapabilitiesAsync(ct);
            // Decide whether a confirmed seed opens another recovery family. SEN
            // gets the first chance without a seed, then yields after key reuse.
            async Task<MifareClassicPrngType> Prng()
            {
                if (session.Prng is not { } cached)
                {
                    progress?.Report(new(Strings.Common_CheckingRecoveryMethods));
                    cached = await client.DetectNtLevelAsync(ct);
                    session.Prng = cached;
                    progress?.Report(new(Strings.Common_CheckingRecoveryMethods) { Prng = cached });
                }
                return cached;
            }
            MifareRecoveryMethod? Method(MifareClassicPrngType type) => type switch
            {
                MifareClassicPrngType.Weak => MifareRecoveryMethod.Nested,
                MifareClassicPrngType.Static => MifareRecoveryMethod.StaticNested,
                MifareClassicPrngType.Hard => MifareRecoveryMethod.Hardnested,
                _ => null,
            };
            bool SupportsLegacy(Command command) => capabilities.Count == 0 || capabilities.Contains((ushort)command);
            bool Supports(MifareRecoveryMethod? method) => method switch
            {
                MifareRecoveryMethod.Nested => SupportsLegacy(Command.Mf1NestedAcquire) && SupportsLegacy(Command.Mf1DetectNtDist),
                MifareRecoveryMethod.StaticNested => SupportsLegacy(Command.Mf1StaticNestedAcquire),
                MifareRecoveryMethod.Hardnested => _hardnested.UnavailableReason is null &&
                    capabilities.Contains((ushort)Command.Mf1HardnestedAcquire),
                _ => false,
            };
            bool CanUseSeededFamily(MifareClassicPrngType type) => Supports(Method(type)) &&
                (session.SenCapture is null || type == MifareClassicPrngType.Static);
            async Task<bool> ReplanAfterSeed()
            {
                if (Missing() == 0 || !HasSeed()) return false;
                var type = await Prng();
                // Stable encrypted nonce evidence takes precedence over a changing
                // first-auth PRNG. Nested/HN need varying nested nonces on the target.
                return CanUseSeededFamily(type);
            }

            // SEN backdoors and local dictionary evidence precede dictionary guessing.
            // A newly confirmed key is spread before returning to the family selector.
            var hadSeedBeforeSen = HasSeed();
            if (capabilities.Contains((ushort)Command.Mf1CheckKeysOnBlock))
            {
                Choosing("Static encrypted nested");
                await RecoverSenAsync(dump, keys, session, Store, progress, () => Spread(senTiming.RecoveryTime), capabilities, ct,
                    replanAfterSeed: ReplanAfterSeed, timing: senTiming);
                RecordMethod("SEN");
                if (Missing() == 0) return Finish();
            }
            var prng = await Prng();
            var seededMethod = Method(prng);
            var canAttack = CanUseSeededFamily(prng);

            // Cards with a 0x64/0x65 backdoor and dynamic weak PRNG (such as FM11RF08)
            // cannot use SEN, but the confirmed backdoor key can seed Nested directly
            // without running a slow Darkside sweep.
            var ranNestedFromBackdoor = false;
            if (!HasSeed() && seededMethod == MifareRecoveryMethod.Nested && canAttack &&
                session.AcceptedBackdoorKey is not null && !session.BackdoorNestedFailed)
            {
                Choosing("Nested");
                await RecoverCoreAsync(dump, MifareRecoveryMethod.Nested, progress, ct, spreadKeys: true, rejected, session);
                RecordMethod("Nested");
                ranNestedFromBackdoor = HasSeed();
                if (Missing() == 0) return Finish();
            }

            if (!HasSeed() && prng == MifareClassicPrngType.Weak &&
                capabilities.Contains((ushort)Command.Mf1DarksideAcquire))
            {
                Choosing("Darkside");
                // Darkside is a seed attempt, not a slow vulnerability scan of every
                // sector. If this target does not work, continue to the selected keys.
                try { await TryDarksideAsync(dump, ReadUid(dump.Uid), Store, progress, ct, session, seedOnly: true); }
                catch (ChameleonException ex) when (ex.Status != Status.HfTagNo)
                {
                    progress?.Report(new(Strings.Recovery_NonceFailed));
                }
                await Spread();
                RecordMethod("Darkside");
                if (Missing() == 0) return Finish();
            }

            // A seed discovered by any preceding stage changes the plan immediately.
            // If no applicable seeded attack exists, exhaust the selected dictionary normally.
            if (!HasSeed() || !canAttack)
            {
                Choosing(Strings.Common_TryKeys);
                await Search(keys, seedOnly: canAttack);
                await Spread();
                RecordDictionary();
                if (Missing() == 0) return Finish();
            }
            if (HasSeed() && canAttack)
            {
                if (!ranNestedFromBackdoor)
                {
                    var methodName = seededMethod switch
                    {
                        MifareRecoveryMethod.StaticNested => "Static nested",
                        MifareRecoveryMethod.Hardnested => "Hardnested",
                        _ => "Nested",
                    };
                    Choosing(methodName);
                    await RecoverCoreAsync(dump, seededMethod!.Value, progress, ct, spreadKeys: true, rejected, session);
                    RecordMethod(methodName);
                    if (Missing() == 0) return Finish();
                }
                if (seededMethod == MifareRecoveryMethod.Nested && session.NestedUnreliable &&
                    _hardnested.UnavailableReason is null && capabilities.Contains((ushort)Command.Mf1HardnestedAcquire))
                {
                    Choosing("Hardnested");
                    await RecoverCoreAsync(dump, MifareRecoveryMethod.Hardnested, progress, ct, spreadKeys: true, rejected, session);
                    RecordMethod("Hardnested");
                    if (Missing() == 0) return Finish();
                }
                await Search(keys, seedOnly: false);
                await Spread();
                RecordDictionary();
                if (Missing() == 0) return Finish();
            }
            // Preserve SEN evidence/candidates when yielding. If the preferred seeded
            // method did not finish, resume SEN rather than repeating its preparation.
            // Without a new seed or a seeded attempt, the first SEN pass has already
            // exhausted the available path; do not repeat failed capture calibration.
            if (HasSeed() && (canAttack || !hadSeedBeforeSen) &&
                capabilities.Contains((ushort)Command.Mf1CheckKeysOnBlock))
            {
                Choosing("Static encrypted nested");
                await RecoverSenAsync(dump, keys, session, Store, progress, () => Spread(senTiming.RecoveryTime), capabilities, ct,
                    timing: senTiming);
                RecordMethod("SEN");
                if (Missing() == 0) return Finish();
            }

            return Finish(prng == MifareClassicPrngType.Hard && HasSeed() && !Supports(seededMethod)
                ? _hardnested.UnavailableReason ?? Strings.Recovery_NoHardnestedFirmware : null);
        }
        finally
        {
            await FlushRememberedKeysAsync();
        }
    }

    private async Task SpreadKeysAsync(MifareDump dump, Func<int, MfKeyType, byte[], Task> store,
        IProgress<KeyRecoveryProgress>? progress, MifareKeyRejections rejected,
        CancellationToken ct, MifareRecoverySession? session = null,
        AutoKeyReuseTiming? timing = null, TimeSpan? recoveryTime = null)
    {
        bool Known(int sector, MfKeyType type) =>
            (type == MfKeyType.A ? dump.KeyA : dump.KeyB)[sector] is not null;
        var checkedThisPass = new HashSet<ulong>();
        var batch = await client.SupportsBatchKeyCheckAsync(ct);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // A successful A authentication can disclose a new trailer B; spread that too.
            var knownKeys = dump.KeyA.Concat(dump.KeyB).OfType<byte[]>();
            if (timing is not null && session is not null)
                knownKeys = knownKeys.Concat(session.SenExtraKeys.Values.OfType<ulong>().Select(KeyBytes));
            var key = knownKeys
                .FirstOrDefault(k => !checkedThisPass.Contains(KeyValue(k)));
            if (key is null) return;
            var value = KeyValue(key);
            checkedThisPass.Add(value);
            var pending = _sectors.OrderSectors(Enumerable.Range(0, dump.SectorCount))
                .SelectMany(s => new[] { (Sector: s, Type: MfKeyType.A), (Sector: s, Type: MfKeyType.B) })
                .Where(p => !Known(p.Sector, p.Type) &&
                    !rejected.Contains((MifareClassic.SectorTrailerBlock(p.Sector), p.Type, value))).ToArray();
            if (pending.Length == 0) continue;
            if (timing is not null && !timing.ShouldCheck(pending.Length, recoveryTime)) continue;
            var started = timing is null ? 0 : _timeProvider.GetTimestamp();
            void RecordSpread()
            {
                // Initial seed discovery is not representative of newly recovered sector keys.
                if (recoveryTime is not null)
                    timing?.Record(_timeProvider.GetElapsedTime(started), pending.Length,
                        pending.Count(p => Known(p.Sector, p.Type)));
            }
            if (batch)
            {
                try
                {
                    try
                    {
                        await client.CheckMifareKeysOfSectorsAsync(pending, [key], onFound: (p, found) =>
                        {
                            if (!Known(p.Sector, p.Type)) QueueStore(store, p.Sector, p.Type, found);
                        }, ct: ct, session: session, sectorControl: _sectors, onChecking: (pairs, _) =>
                        {
                            foreach (var p in pairs)
                                progress?.Report(new(Strings.AutoRecovery_Reusing, p.Sector, p.Type, KeyMark.Checking));
                        });
                    }
                    finally { await FlushRememberedKeysAsync(); }
                    if (session is null)
                        foreach (var p in pending.Where(p => !Known(p.Sector, p.Type)))
                            rejected.Add((MifareClassic.SectorTrailerBlock(p.Sector), p.Type, value));
                    RecordSpread();
                    continue;
                }
                catch (NotSupportedException) { batch = false; }
                catch (ChameleonException ex) when (ex.Status != Status.HfTagNo) { batch = false; }
            }
            var queue = new Queue<(int Sector, MfKeyType Type)>(pending);
            while (queue.Count > 0)
            {
                var p = queue.Dequeue();
                if (Known(p.Sector, p.Type)) continue;
                var completed = await _sectors.RunAsync(p.Sector, ct, async token =>
                {
                    progress?.Report(new(Strings.AutoRecovery_Reusing, p.Sector, p.Type, KeyMark.Checking));
                    if (await TryAuthAsync(MifareClassic.SectorTrailerBlock(p.Sector), p.Type, key, token, rejected, session))
                        await store(p.Sector, p.Type, key);
                });
                if (!completed) queue.Enqueue(p);
            }
            RecordSpread();
        }
    }

    private sealed class AutoDictionaryProgress(Action<MifareKeyProgress> report) : IProgress<MifareKeyProgress>
    {
        public void Report(MifareKeyProgress value) => report(value);
    }
}
