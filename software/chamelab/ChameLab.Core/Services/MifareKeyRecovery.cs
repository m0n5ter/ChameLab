using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Localization;

namespace ChameLab.Services;

/// <summary>Independently selectable MIFARE Classic recovery methods.</summary>
public enum MifareRecoveryMethod { Darkside, Nested, StaticNested, Hardnested, StaticEncryptedNested }

/// <summary>State of one sector key during recovery, surfaced to the per-sector grid.</summary>
public enum KeyMark { None, Checking, Found }

/// <summary>A live recovery update: a status line and, when it concerns one key, which sector/key changed.</summary>
public sealed record KeyRecoveryProgress(
    string Status, int Sector = -1, MfKeyType KeyType = MfKeyType.A, KeyMark Mark = KeyMark.None, byte[]? Key = null, string? Detail = null)
{
    public int Tried { get; init; }
    public int Total { get; init; }
    public MifareClassicPrngType? Prng { get; init; }
}

/// <summary>Runs one selected recovery method, preserving keys already found in the shared dump.</summary>
public sealed partial class MifareKeyRecovery(ChameleonClient client, IHardnestedEngine? hardnested = null,
    KnownCardKeys? knownKeys = null, IKeyRecoveryEngine? keyRecovery = null, TimeProvider? timeProvider = null,
    MifareSectorControl? sectorControl = null)
{
    private const byte BackdoorKeyTypeA = 0x64;
    private readonly record struct NestedSeed(int Block, byte KeyTypeWire, byte[] Key, bool IsBackdoor = false);

    private readonly object _rememberGate = new();
    private readonly List<Task> _pendingRemember = [];
    private readonly MifareSectorControl _sectors = sectorControl ?? new();
    private readonly IHardnestedEngine _hardnested = hardnested ?? new UnavailableHardnestedEngine();
    private readonly IKeyRecoveryEngine _keyRecovery = keyRecovery ?? AppServices.KeyRecovery;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public Task RecoverAsync(
        MifareDump dump, MifareRecoveryMethod method,
        IProgress<KeyRecoveryProgress>? progress = null, CancellationToken ct = default,
        MifareKeySearchOptions? options = null) =>
        RecoverCoreAsync(dump, method, progress, ct, spreadKeys: false, [], options: options);

    private async Task RecoverCoreAsync(MifareDump dump, MifareRecoveryMethod method,
        IProgress<KeyRecoveryProgress>? progress, CancellationToken ct, bool spreadKeys,
        MifareKeyRejections rejected, MifareRecoverySession? session = null, MifareKeySearchOptions? options = null)
    {
        if (options is not null)
            _sectors.SeedOrder(options.GetSectorOrder(dump.SectorCount));
        if (method == MifareRecoveryMethod.Hardnested && _hardnested.UnavailableReason is { } unavailable)
            throw new NotSupportedException(unavailable);
        await client.SetDeviceModeAsync(DeviceMode.Reader, ct);
        var tags = await client.Hf14aScanAsync(ct);
        if (tags.Count == 0)
            throw new ChameleonException(Strings.Recovery_NoHfTag, Status.HfTagNo);
        if (!dump.Uid.AsSpan().SequenceEqual(tags[0].Uid))
            throw new InvalidOperationException(Strings.Recovery_CardChanged);
        var authUid = ReadUid(tags[0].Uid);
        var reusable = dump.KeyA.Concat(dump.KeyB).OfType<byte[]>()
            .DistinctBy(KeyValue).ToDictionary(KeyValue);
        var successes = new Dictionary<ulong, int>();
        // Recalibrate when changing families: seed keys from SEN or Darkside can
        // have a different reuse rate from the keys recovered by the next attack.
        var reuseTiming = spreadKeys ? new AutoKeyReuseTiming() : null;
        var timing = method == MifareRecoveryMethod.Nested || spreadKeys ? new NestedRecoveryTiming() : null;

        bool Known(int s, MfKeyType kt) => (kt == MfKeyType.A ? dump.KeyA : dump.KeyB)[s] is not null;
        void Mark(int s, MfKeyType kt, KeyMark mark, string status) =>
            progress?.Report(new KeyRecoveryProgress(status, s, kt, mark));
        async Task Store(int s, MfKeyType kt, byte[] key)
        {
            (kt == MfKeyType.A ? dump.KeyA : dump.KeyB)[s] = key;
            var value = KeyValue(key);
            reusable.TryAdd(value, key);
            successes[value] = successes.GetValueOrDefault(value) + 1;
            progress?.Report(new KeyRecoveryProgress(Strings.Recovery_FoundKey, s, kt, KeyMark.Found, key));
            await RememberPositionAsync(dump, s, kt, key).ConfigureAwait(false);
        }
        async Task<bool> TryKnownKeysAsync(int s, MfKeyType kt, CancellationToken token)
        {
            var block = MifareClassic.SectorTrailerBlock(s);
            var keys = reusable.Where(k => !rejected.Contains((block, kt, k.Key)))
                .OrderByDescending(k => successes.GetValueOrDefault(k.Key)).ToArray();
            if (keys.Length == 0) return false;
            for (var i = 0; i < keys.Length; i++)
            {
                progress?.Report(new KeyRecoveryProgress(Strings.Recovery_CheckingPrevious, s, kt,
                    KeyMark.Checking, Detail: string.Format(Strings.Recovery_KnownKeyProgress, i + 1, keys.Length)));
                var started = timing is null ? 0 : _timeProvider.GetTimestamp();
                var confirmed = await TryAuthAsync(block, kt, keys[i].Value, token, rejected, session);
                timing?.RecordKeyAttempt(_timeProvider.GetElapsedTime(started));
                if (!confirmed) continue;
                await Store(s, kt, keys[i].Value);
                return true;
            }
            Mark(s, kt, KeyMark.None, Strings.Recovery_NoKnownConfirmed);
            return false;
        }
        async Task SpreadKnownKeysAsync()
        {
            if (!spreadKeys) return;
            if (session is not null) await ReadableKeysBAsync(dump, Store, session, ct);
            await SpreadKeysAsync(dump, Store, progress, rejected, ct, session, reuseTiming, timing?.RecoveryTime);
            if (session is not null) await ReadableKeysBAsync(dump, Store, session, ct);
        }

        if (method == MifareRecoveryMethod.Darkside)
        {
            try { await TryDarksideAsync(dump, authUid, Store, progress, ct); }
            finally { await FlushRememberedKeysAsync(); }
            return;
        }

        if (method == MifareRecoveryMethod.StaticEncryptedNested)
        {
            try { await StaticEncryptedNestedAsync(dump, Store, progress, ct); }
            finally { await FlushRememberedKeysAsync(); }
            return;
        }

        var prng = session?.Prng ?? await client.DetectNtLevelAsync(ct);
        if (session is not null) session.Prng = prng;
        var isStatic = method == MifareRecoveryMethod.StaticNested;
        var isHardnested = method == MifareRecoveryMethod.Hardnested;
        if (prng != (isHardnested ? MifareClassicPrngType.Hard :
                isStatic ? MifareClassicPrngType.Static : MifareClassicPrngType.Weak) &&
            !(isHardnested && session?.NestedUnreliable == true && prng == MifareClassicPrngType.Weak))
            throw new InvalidOperationException(Strings.Recovery_PrngUnsupported);
        NestedSeed? ResolveSeed() => FirstKnownKey(dump) ?? (
            method == MifareRecoveryMethod.Nested && session is { AcceptedBackdoorKey: { } backdoor, BackdoorNestedFailed: false }
                ? new NestedSeed(0, BackdoorKeyTypeA, backdoor, IsBackdoor: true)
                : null);
        if (ResolveSeed() is null)
            throw new InvalidOperationException(Strings.Recovery_NeedOneKey);
        if (isHardnested && !(await client.GetCapabilitiesAsync(ct)).Contains((ushort)Command.Mf1HardnestedAcquire))
            throw new NotSupportedException(Strings.Recovery_NoHardnestedFirmware);

        var initialSectors = Enumerable.Range(0, dump.SectorCount)
            .Where(s => !Known(s, MfKeyType.A) || !Known(s, MfKeyType.B));
        try
        {
            using var pass = _sectors.EnterPass(initialSectors);
            await SpreadKnownKeysAsync();
            pass.CompleteWhere(s => Known(s, MfKeyType.A) && Known(s, MfKeyType.B));
            var finishedKeys = new HashSet<(int Sector, MfKeyType Type)>();
            while (pass.TryNext(out var s))
            {
                ct.ThrowIfCancellationRequested();
                if (Known(s, MfKeyType.A) && Known(s, MfKeyType.B))
                {
                    pass.Complete(s);
                    continue;
                }
                var skipped = false;
                foreach (var kt in new[] { MfKeyType.A, MfKeyType.B })
                {
                    ct.ThrowIfCancellationRequested();
                    if (Known(s, kt) || finishedKeys.Contains((s, kt))) continue;
                    var abortFamily = false;
                    var completed = await _sectors.RunAsync(s, ct, async token =>
                    {
                        var target = MifareClassic.SectorTrailerBlock(s);
                        if (session?.Refused.Contains((target, kt)) == true) return;
                        var untestedKeys = reusable.Count(k => !rejected.Contains((target, kt, k.Key)));
                        var knownListIsFast = timing?.ShouldCheckKnownKeys(untestedKeys) ?? true;
                        var knownFirst = knownListIsFast &&
                            (reuseTiming?.ShouldCheck(untestedKeys, timing?.RecoveryTime) ?? true);
                        if (knownFirst && await TryKnownKeysAsync(s, kt, token)) return;
                        if (method == MifareRecoveryMethod.Nested && !knownListIsFast && untestedKeys > 0 &&
                            timing?.EstimateKnownKeys(untestedKeys) is { } knownCost && timing.RecoveryTime is { } nestedCost)
                            progress?.Report(new KeyRecoveryProgress(Strings.Recovery_UsingNested, s, kt,
                                KeyMark.Checking, Detail: $"Known keys ({untestedKeys}): {knownCost.TotalMilliseconds:F0} ms · " +
                                $"nested: {nestedCost.TotalMilliseconds:F0} ms"));
                        if (ResolveSeed() is not { } seed)
                        {
                            abortFamily = true;
                            return;
                        }
                        Mark(s, kt, KeyMark.Checking,
                            isHardnested ? Strings.Recovery_CollectingHardnested :
                            isStatic ? Strings.Recovery_CollectingStaticNested : Strings.Recovery_CollectingNested);
                        var attempts = session is not null && method == MifareRecoveryMethod.Nested ? 2 : 1;
                        var started = timing is null ? 0 : _timeProvider.GetTimestamp();
                        for (var attempt = 0; attempt < attempts; attempt++)
                        {
                            try
                            {
                                IReadOnlyList<ulong> candidates;
                                if (isHardnested)
                                    candidates = await HardnestedSectorAsync(dump.Uid, authUid, seed, target, kt, progress, token);
                                else if (isStatic)
                                    candidates = await StaticNestedSectorAsync(seed, target, kt, progress, token);
                                else
                                {
                                    var (nestedCandidates, backdoorUnavailable) = await NestedSectorAsync(seed, target, kt, progress, token, session);
                                    if (backdoorUnavailable)
                                    {
                                        if (session is not null)
                                        {
                                            session.BackdoorNestedFailed = true;
                                            session.BackdoorDistance = null;
                                        }
                                        Mark(s, kt, KeyMark.None, Strings.Recovery_NonceFailed);
                                        abortFamily = true;
                                        return;
                                    }
                                    candidates = nestedCandidates;
                                }
                                Mark(s, kt, KeyMark.Checking, string.Format(Strings.Recovery_CheckingCandidatesN, candidates.Count));
                                var hit = await FirstWorkingKeyAsync(target, kt, candidates, progress, token, rejected: rejected, session: session);
                                if (hit is { } key)
                                {
                                    timing?.RecordRecovery(_timeProvider.GetElapsedTime(started));
                                    await Store(s, kt, key);
                                    break;
                                }
                                Mark(s, kt, KeyMark.None, Strings.Recovery_KeyNotRecovered);
                            }
                            catch (HardnestedStaticNonceException ex) when (session is not null)
                            {
                                // Auto resumes dictionary/SEN evidence after this method;
                                // a static target must not abort the whole recovery run.
                                Mark(s, kt, KeyMark.None, ex.Message);
                                abortFamily = true;
                                return;
                            }
                            catch (ChameleonException ex)
                            {
                                if (session is not null && ex.Status == Status.HfTagNo) throw;
                                Mark(s, kt, KeyMark.None, Strings.Recovery_NonceFailed);
                                if (seed.IsBackdoor)
                                {
                                    if (session is not null)
                                    {
                                        session.BackdoorNestedFailed = true;
                                        session.BackdoorDistance = null;
                                    }
                                    abortFamily = true;
                                    return;
                                }
                                if (session is not null && ex.Status == Status.MfErrAuth)
                                { session.Refused.Add((target, kt)); break; }
                            }
                            if (session is not null && method == MifareRecoveryMethod.Nested)
                            {
                                if (seed.IsBackdoor)
                                {
                                    session.BackdoorDistance = null;
                                    if (attempt == attempts - 1)
                                    {
                                        session.BackdoorNestedFailed = true;
                                        abortFamily = true;
                                        return;
                                    }
                                }
                                else
                                {
                                    session.Distances.Clear();
                                    if (attempt == attempts - 1) session.NestedUnreliable = true;
                                }
                            }
                        }
                        // A fast attack is only the preferred first path. Preserve reuse
                        // as a fallback, with rejected combinations filtered as usual.
                        if (!knownFirst && !Known(s, kt)) await TryKnownKeysAsync(s, kt, token);
                    });
                    if (abortFamily) return;
                    if (!completed) { skipped = true; break; }
                    finishedKeys.Add((s, kt));
                    await SpreadKnownKeysAsync();
                    pass.CompleteWhere(sec => Known(sec, MfKeyType.A) && Known(sec, MfKeyType.B));
                    // Two inconclusive Nested attempts are enough to reconsider the
                    // family, rather than repeat the same failure across the whole card.
                    if (method == MifareRecoveryMethod.Nested && session?.NestedUnreliable == true) return;
                }
                if (!skipped) pass.Complete(s);
            }
            pass.Dispose();
            // A later sector may reveal a key for an earlier failed attack. Only untested
            // combinations (and inconclusive RF failures) need another authentication.
            var retrySectors = Enumerable.Range(0, dump.SectorCount)
                .Where(s => new[] { MfKeyType.A, MfKeyType.B }.Any(kt => !Known(s, kt) &&
                    reusable.Any(k => !rejected.Contains((MifareClassic.SectorTrailerBlock(s), kt, k.Key)))))
                .ToArray();
            if (retrySectors.Length > 0)
            {
                using var retryPass = _sectors.EnterPass(retrySectors);
                var finishedRetry = new HashSet<(int Sector, MfKeyType Type)>();
                while (retryPass.TryNext(out var s))
                {
                    ct.ThrowIfCancellationRequested();
                    var skipped = false;
                    foreach (var kt in new[] { MfKeyType.A, MfKeyType.B })
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Known(s, kt) || finishedRetry.Contains((s, kt))) continue;
                        var completed = await _sectors.RunAsync(s, ct, async token => { await TryKnownKeysAsync(s, kt, token); });
                        if (!completed) { skipped = true; break; }
                        finishedRetry.Add((s, kt));
                    }
                    if (!skipped) retryPass.Complete(s);
                }
            }
            progress?.Report(new KeyRecoveryProgress(Strings.Recovery_Finished));
        }
        finally
        {
            await FlushRememberedKeysAsync();
        }
    }

    // ---- attack helpers ---------------------------------------------------

    private async Task StaticEncryptedNestedAsync(MifareDump dump, Func<int, MfKeyType, byte[], Task> store,
        IProgress<KeyRecoveryProgress>? progress, CancellationToken ct)
    {
        var capabilities = await client.GetCapabilitiesAsync(ct);
        if (!capabilities.Contains((ushort)Command.Mf1EncNestedAcquire) ||
            !capabilities.Contains((ushort)Command.Mf1CheckKeysOnBlock))
            throw new NotSupportedException(Strings.Recovery_NoStaticEncFirmware);

        if (dump.KeyA.Concat(dump.KeyB).All(k => k is not null)) return;

        var session = MifareRecoverySession.For(dump, client);
        async Task Spread()
        {
            await ReadableKeysBAsync(dump, store, session, ct);
            await SpreadKeysAsync(dump, store, progress, session.Rejected, ct, session);
            await ReadableKeysBAsync(dump, store, session, ct);
        }
        await RecoverSenAsync(dump, [], session, store, progress, Spread, capabilities, ct, manual: true);
        progress?.Report(new KeyRecoveryProgress(Strings.Recovery_Finished));
    }

    private static ulong KeyValue(byte[] key)
    {
        ulong value = 0;
        foreach (var b in key) value = (value << 8) | b;
        return value;
    }

    private async Task<IReadOnlyList<ulong>> HardnestedSectorAsync(
        byte[] uid, uint authenticationUid, NestedSeed seed,
        int target, MfKeyType targetType, IProgress<KeyRecoveryProgress>? progress, CancellationToken ct)
    {
        var sector = MifareClassic.SectorOfBlock(target);
        var updates = new RecoveryProgress(progress, sector, targetType);
        var source = new ChameleonHardnestedSource(client, uid, seed.Block, (MfKeyType)seed.KeyTypeWire, seed.Key, target, targetType);
        var capture = await HardnestedCollector.CollectAsync(source, authenticationUid, updates, ct);
        updates.Report(Strings.Recovery_CalcHardnested);
        var candidate = await _hardnested.RecoverAsync(capture, updates, ct);
        var tags = await client.Hf14aScanAsync(ct);
        if (tags.Count != 1 || !uid.AsSpan().SequenceEqual(tags[0].Uid))
            throw new InvalidOperationException(Strings.Recovery_CardRemoved);
        return candidate is { } key ? new[] { key } : Array.Empty<ulong>();
    }

    private sealed class RecoveryProgress(IProgress<KeyRecoveryProgress>? progress, int sector, MfKeyType type) : IProgress<string>
    {
        public void Report(string value) => progress?.Report(new KeyRecoveryProgress(value, sector, type, KeyMark.Checking));
    }

    private async Task TryDarksideAsync(
        MifareDump dump, uint authUid, Func<int, MfKeyType, byte[], Task> store,
        IProgress<KeyRecoveryProgress>? progress, CancellationToken ct, MifareRecoverySession? session = null, bool seedOnly = false)
    {
        var missingSectors = Enumerable.Range(0, dump.SectorCount)
            .Where(s => dump.KeyA[s] is null || dump.KeyB[s] is null);
        using var pass = _sectors.EnterPass(missingSectors);
        var finishedKeys = new HashSet<(int Sector, MfKeyType Type)>();
        while (pass.TryNext(out var sector))
        {
            ct.ThrowIfCancellationRequested();
            if (dump.KeyA[sector] is not null && dump.KeyB[sector] is not null)
            {
                pass.Complete(sector);
                continue;
            }
            var skipped = false;
            foreach (var kt in new[] { MfKeyType.B, MfKeyType.A })
            {
                if ((kt == MfKeyType.A ? dump.KeyA : dump.KeyB)[sector] is not null || finishedKeys.Contains((sector, kt))) continue;
                var foundSeed = false;
                var completed = await _sectors.RunAsync(sector, ct, async token =>
                {
                    var target = MifareClassic.SectorTrailerBlock(sector);
                    if (session is not null && session.Darkside.TryGetValue((target, kt), out var cached) &&
                        cached is DarksideResult.NotSendingNack or DarksideResult.Fixed)
                    {
                        progress?.Report(new KeyRecoveryProgress(Strings.Recovery_NotDarksideVulnerable, sector, kt));
                        return;
                    }
                    progress?.Report(new KeyRecoveryProgress(Strings.Recovery_RunningDarkside, sector, kt, KeyMark.Checking));
                    var items = new List<DarksideItem>();
                    for (var tries = 0; tries < 5; tries++)
                    {
                        token.ThrowIfCancellationRequested();
                        var detail = string.Format(Strings.Recovery_AttemptOf5, tries + 1);
                        progress?.Report(new KeyRecoveryProgress(Strings.Recovery_CollectingDarkside, sector, kt, KeyMark.Checking, Detail: detail));
                        var capture = await client.TryGetDarksideAsync(target, kt, tries == 0, 15, token);
                        if (capture.Status != DarksideResult.Vulnerable || capture.Item is null)
                        {
                            if (capture.Status is DarksideResult.NotSendingNack or DarksideResult.Fixed)
                            {
                                if (session is not null) session.Darkside[(target, kt)] = capture.Status;
                                progress?.Report(new KeyRecoveryProgress(Strings.Recovery_NotDarksideVulnerable, sector, kt));
                            }
                            else if (capture.Status == DarksideResult.CantFixNt)
                            {
                                progress?.Report(new KeyRecoveryProgress(Strings.Recovery_DarksideCantFixNt, sector, kt));
                            }
                            else if (capture.Status == DarksideResult.TagChanged)
                            {
                                progress?.Report(new KeyRecoveryProgress(Strings.Recovery_CardChanged, sector, kt));
                            }
                            else
                            {
                                progress?.Report(new KeyRecoveryProgress(Strings.Recovery_KeyNotRecovered, sector, kt));
                            }
                            return;
                        }
                        if (session is not null) session.Darkside[(target, kt)] = DarksideResult.Vulnerable;
                        items.Add(capture.Item);
                        if (capture.Uid != 0) authUid = capture.Uid;
                        progress?.Report(new KeyRecoveryProgress(Strings.Recovery_CalcDarkside, sector, kt, KeyMark.Checking, Detail: detail));
                        var candidates = await _keyRecovery.RecoverAsync(new(KeyRecoveryOperation.Darkside)
                            { Uid = authUid, Items = items.ToArray() }, token);
                        var hit = await FirstWorkingKeyAsync(target, kt, candidates, progress, token, detail);
                        if (hit is { } key) { await store(sector, kt, key); foundSeed = true; return; }
                    }
                    progress?.Report(new KeyRecoveryProgress(Strings.Recovery_KeyNotRecovered, sector, kt));
                });
                if (seedOnly && (foundSeed || completed)) return;
                if (!completed) { skipped = true; break; }
                finishedKeys.Add((sector, kt));
            }
            if (!skipped) pass.Complete(sector);
        }
    }

    private async Task<(IReadOnlyList<ulong> Candidates, bool BackdoorUnavailable)> NestedSectorAsync(
        NestedSeed seed, int target, MfKeyType targetKeyType,
        IProgress<KeyRecoveryProgress>? progress, CancellationToken ct, MifareRecoverySession? session = null)
    {
        var updates = new RecoveryProgress(progress, MifareClassic.SectorOfBlock(target), targetKeyType);
        updates.Report(Strings.Recovery_MeasuringDistance);
        NtDistance dist;
        if (seed.IsBackdoor)
        {
            if (session?.BackdoorDistance is { } cachedBackdoor) dist = cachedBackdoor;
            else
            {
                dist = await client.GetNtDistanceAsync(seed.Block, seed.KeyTypeWire, seed.Key, ct);
                if (dist.Distance == 0) return ([], true);
                if (session is not null) session.BackdoorDistance = dist;
            }
        }
        else
        {
            var seedType = (MfKeyType)seed.KeyTypeWire;
            var seedId = (seed.Block, seedType, KeyValue(seed.Key));
            if (session is not null && session.Distances.TryGetValue(seedId, out var cached)) dist = cached;
            else
            {
                dist = await client.GetNtDistanceAsync(seed.Block, seedType, seed.Key, ct);
                if (session is not null) session.Distances[seedId] = dist;
            }
        }
        updates.Report(Strings.Recovery_CollectingNestedNonces);
        var nonces = await client.GetNestedNoncesAsync(seed.Block, seed.KeyTypeWire, seed.Key, target, targetKeyType, ct);
        if (nonces.Count < 2) return ([], false);
        updates.Report(Strings.Recovery_CalcNested);
        var candidates = await _keyRecovery.RecoverAsync(new(KeyRecoveryOperation.Nested)
            { Uid = dist.Uid, Distance = dist.Distance, Nonces = [nonces[0], nonces[1]] }, ct);
        return (candidates, false);
    }

    private async Task<IReadOnlyList<ulong>> StaticNestedSectorAsync(
        NestedSeed seed, int target, MfKeyType targetKeyType,
        IProgress<KeyRecoveryProgress>? progress, CancellationToken ct)
    {
        const int attempts = 3;
        var sector = MifareClassic.SectorOfBlock(target);
        var seedType = (MfKeyType)seed.KeyTypeWire;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var detail = string.Format(Strings.Recovery_Attempt, attempt + 1, attempts);
            progress?.Report(new KeyRecoveryProgress(
                attempt == 0 ? Strings.Recovery_CollectingStaticNestedNonces : Strings.Recovery_CollectingAgain,
                sector, targetKeyType, KeyMark.Checking, Detail: detail));
            var capture = await client.GetStaticNestedNoncesAsync(seed.Block, seedType, seed.Key, target, targetKeyType, ct);
            var nonces = capture.Nonces;
            progress?.Report(new KeyRecoveryProgress(Strings.Recovery_CalcStaticNested, sector, targetKeyType, KeyMark.Checking, Detail: detail));
            var candidates = await _keyRecovery.RecoverAsync(new(KeyRecoveryOperation.StaticNested)
                { Uid = capture.Uid, KeyType = seedType, Nonces = [nonces[0], nonces[1]] }, ct);
            if (candidates.Count > 0) return candidates;
        }
        return [];
    }

    private async Task<byte[]?> FirstWorkingKeyAsync(int block, MfKeyType keyType, IReadOnlyList<ulong> candidates,
        IProgress<KeyRecoveryProgress>? progress, CancellationToken ct, string? detail = null,
        MifareKeyRejections? rejected = null, MifareRecoverySession? session = null)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var counter = string.Format(Strings.Recovery_CandidateN, i + 1, candidates.Count);
            progress?.Report(new KeyRecoveryProgress(Strings.Recovery_CheckingCandidates,
                MifareClassic.SectorOfBlock(block), keyType, KeyMark.Checking,
                Detail: detail is null ? counter : $"{detail} · {counter}"));
            var key = KeyBytes(candidates[i]);
            if (await TryAuthAsync(block, keyType, key, ct, rejected, session)) return key;
        }
        return null;
    }

    private async Task<bool> TryAuthAsync(int block, MfKeyType keyType, byte[] key, CancellationToken ct,
        MifareKeyRejections? rejected = null, MifareRecoverySession? session = null)
    {
        var combination = (block, keyType, KeyValue(key));
        if (rejected?.Contains(combination) == true) return false;
        var started = _timeProvider.GetTimestamp();
        for (var attempt = 0; attempt < 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var status = await client.Mf1AuthStatusAsync(block, keyType, key, ct, drain: session is not null || sectorControl is not null);
            if (status == Status.HfTagOk)
            { session?.RecordAuthentication(_timeProvider.GetElapsedTime(started)); return true; }
            if (status == Status.MfErrAuth)
            {
                rejected?.Add(combination);
                session?.RecordAuthentication(_timeProvider.GetElapsedTime(started));
                return false;
            }
            if (status is not (Status.HfTagNo or Status.HfErrStat or Status.HfErrCrc
                or Status.HfCollision or Status.HfErrBcc or Status.HfErrParity or Status.HfErrAts))
                throw new ChameleonException(Strings.Recovery_AuthFailed, status);
            if (session is not null && status == Status.HfTagNo && attempt == 3)
                throw new ChameleonException(Strings.Recovery_CardRemoved, status);
        }
        return false;
    }

    // ---- small helpers ----------------------------------------------------

    private static NestedSeed? FirstKnownKey(MifareDump r)
    {
        for (var s = 0; s < r.KeyA.Length; s++)
        {
            if (r.KeyA[s] is { } a) return new(MifareClassic.SectorTrailerBlock(s), MfKeyType.A.ToWire(), a);
            if (r.KeyB[s] is { } b) return new(MifareClassic.SectorTrailerBlock(s), MfKeyType.B.ToWire(), b);
        }
        return null;
    }

    private static uint ReadUid(byte[] uid)
    {
        // rc522.c get_4byte_tag_uid selects the last cascade level for 7/10-byte UIDs.
        if (uid.Length is not (4 or 7 or 10))
            throw new ArgumentException("Expected a 4-, 7- or 10-byte card UID.", nameof(uid));
        return BinaryPrimitives.ReadUInt32BigEndian(uid.AsSpan(uid.Length - 4));
    }

    private Task RememberPositionAsync(MifareDump dump, int sector, MfKeyType type, byte[] key) =>
        knownKeys is null || knownKeys.LoadError is not null
            ? Task.CompletedTask
            : knownKeys.RememberPositionAsync(dump.Uid, sector, type, key, MifareClassic.ToSlotTagType(dump.Type));

    private void QueueStore(Func<int, MfKeyType, byte[], Task> store, int sector, MfKeyType type, byte[] key)
    {
        var task = store(sector, type, key);
        lock (_rememberGate) _pendingRemember.Add(task);
    }

    private void QueueRememberPosition(MifareDump dump, int sector, MfKeyType type, byte[] key)
    {
        if (knownKeys is null || knownKeys.LoadError is not null) return;
        var task = RememberPositionAsync(dump, sector, type, key);
        lock (_rememberGate) _pendingRemember.Add(task);
    }

    private async Task FlushRememberedKeysAsync()
    {
        Task[] tasks;
        lock (_rememberGate)
        {
            if (_pendingRemember.Count == 0) return;
            tasks = [.. _pendingRemember];
            _pendingRemember.Clear();
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static byte[] KeyBytes(ulong key)
    {
        var b = new byte[6];
        for (var i = 0; i < 6; i++) b[5 - i] = (byte)(key >> (8 * i));
        return b;
    }
}
