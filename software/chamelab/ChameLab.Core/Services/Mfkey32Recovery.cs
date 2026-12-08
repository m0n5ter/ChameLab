using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Crypto;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.Services;

/// <summary>
/// Incremental per-group Bloom filter state retained across polling snapshots so each uncovered
/// authentication record runs <c>Recover32</c> at most once.
/// </summary>
public sealed class Mfkey32IncrementalState
{
    private readonly Dictionary<(string UidHex, int Block, MfKeyType KeyType), SubgroupState> _groups = new();

    internal SubgroupState GetOrCreate((string UidHex, int Block, MfKeyType KeyType) key)
    {
        if (!_groups.TryGetValue(key, out var group))
        {
            group = new SubgroupState();
            _groups[key] = group;
        }
        return group;
    }

    internal sealed class SubgroupState
    {
        public HashSet<(string NtHex, string NrHex, string ArHex)> Processed { get; } = new();
        public HashSet<ulong> FoundKeys { get; } = new();
        public ulong[]? Bloom { get; set; }
        public int WordBits { get; set; }
    }
}

/// <summary>
/// Recovers a MIFARE Classic sector key from two captured reader authentications
/// (mfkey32, Moebius two-different-nonce variant) using the crapto1 port.
/// This replaces copying an <c>mfkey32v2</c> command to run elsewhere.
/// </summary>
public static class Mfkey32Recovery
{
    private readonly record struct PreparedRecord(uint UidXorNt, uint Nr, uint Ks2, int Index);

    private sealed record VerifiedCandidate(ulong Key, List<int> MatchedIndices, HashSet<int> MatchedSet);

    /// <summary>
    /// Recovers every distinct reader key in a collection, including different keys for the same block.
    /// Exchanges explained by a recovered key are skipped while the remaining exchanges are paired.
    /// </summary>
    public static Task<IReadOnlyList<(DetectionLog Log, ulong Key)>> RecoverAllAsync(
        IReadOnlyList<DetectionLog> logs, IKeyRecoveryEngine engine, CancellationToken ct = default,
        ISet<string>? attempted = null, Action<(DetectionLog Log, ulong Key)>? onRecovered = null) =>
        RecoverAllAsync(logs, engine, ct, attempted, onRecovered, state: null);

    /// <summary>
    /// Recovers every distinct reader key in a collection using optional incremental per-group state
    /// to avoid re-processing previously seen nonces across live capture snapshots.
    /// </summary>
    public static async Task<IReadOnlyList<(DetectionLog Log, ulong Key)>> RecoverAllAsync(
        IReadOnlyList<DetectionLog> logs, IKeyRecoveryEngine engine, CancellationToken ct,
        ISet<string>? attempted, Action<(DetectionLog Log, ulong Key)>? onRecovered,
        Mfkey32IncrementalState? state)
    {
        var found = new List<(DetectionLog, ulong)>();
        foreach (var group in logs.Where(l => !l.IsNested)
                     .GroupBy(l => (l.UidHex, l.Block, l.KeyType)))
        {
            ct.ThrowIfCancellationRequested();
            var records = group.Where(IsValidRecord)
                .DistinctBy(l => (l.NtHex, l.NrHex, l.ArHex))
                .ToArray();
            if (records.Length < 2) continue;

            var keys = new HashSet<ulong>();
            if (!engine.SupportsBatchMfkey32)
            {
                await RecoverPairwiseAsync(records, engine, ct, attempted, onRecovered, found, keys);
                continue;
            }

            if (engine is ManagedKeyRecoveryEngine)
            {
                if (records.Length == 2 && state is null)
                {
                    await RecoverPairwiseAsync(records, engine, ct, attempted, onRecovered, found, keys);
                    continue;
                }

                var subgroup = state?.GetOrCreate(group.Key);
                var batch = await Task.Run(() => RecoverGroupCore(records, subgroup, ct), ct);
                ct.ThrowIfCancellationRequested();
                foreach (var item in batch)
                {
                    if (keys.Add(item.Key))
                    {
                        found.Add(item);
                        onRecovered?.Invoke(item);
                    }
                }
                continue;
            }

            // Remote/Web Worker batch engine (e.g. Browser WASM)
            if (records.Length == 2)
            {
                await RecoverPairwiseAsync(records, engine, ct, attempted, onRecovered, found, keys);
                continue;
            }

            var subgroupRemote = state?.GetOrCreate(group.Key);
            var uncovered = FilterUncovered(records, subgroupRemote?.FoundKeys);
            if (uncovered.Length < 2) continue;

            var batchKeys = await engine.RecoverAsync(new(KeyRecoveryOperation.Mfkey32Group)
                { Logs = uncovered }, ct);
            ct.ThrowIfCancellationRequested();
            foreach (var key in batchKeys)
            {
                var rep = uncovered.FirstOrDefault(r => Matches(r, key));
                if (rep is null) continue;
                subgroupRemote?.FoundKeys.Add(key);
                if (keys.Add(key))
                {
                    var item = (rep, key);
                    found.Add(item);
                    onRecovered?.Invoke(item);
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        return found;
    }

    /// <summary>
    /// Recovers all unique mfkey32 keys present in a homogeneous (UID, block, key type) record array.
    /// Used by <see cref="KeyRecoveryOperation.Mfkey32Group"/>.
    /// </summary>
    public static IReadOnlyList<ulong> RecoverGroupKeys(IReadOnlyList<DetectionLog> logs, CancellationToken ct = default)
    {
        if (logs.Count < 2) return Array.Empty<ulong>();
        var records = logs.Where(l => !l.IsNested && IsValidRecord(l))
            .DistinctBy(l => (l.NtHex, l.NrHex, l.ArHex))
            .ToArray();
        if (records.Length < 2) return Array.Empty<ulong>();
        var recovered = RecoverGroupCore(records, subgroup: null, ct);
        return recovered.Select(x => x.Key).Distinct().ToArray();
    }

    private static async Task RecoverPairwiseAsync(
        DetectionLog[] records,
        IKeyRecoveryEngine engine,
        CancellationToken ct,
        ISet<string>? attempted,
        Action<(DetectionLog Log, ulong Key)>? onRecovered,
        List<(DetectionLog, ulong)> found,
        HashSet<ulong> keys)
    {
        var covered = new bool[records.Length];
        for (var i = 0; i < records.Length; i++)
        {
            if (covered[i]) continue;
            for (var j = i + 1; j < records.Length; j++)
            {
                ct.ThrowIfCancellationRequested();
                if (covered[j]) continue;
                var a = records[i];
                var b = records[j];
                if (attempted is not null && !attempted.Add(
                        $"{a.UidHex}:{a.Block}:{a.KeyChar}:{a.NtHex}{a.NrHex}{a.ArHex}:{b.NtHex}{b.NrHex}{b.ArHex}"))
                    continue;
                var recovered = await engine.RecoverAsync(new(KeyRecoveryOperation.Mfkey32)
                    { Logs = [a, b] }, ct);
                ct.ThrowIfCancellationRequested();
                if (recovered.Count == 0) continue;
                var key = recovered[0];
                if (keys.Add(key))
                {
                    var item = (a, key);
                    found.Add(item);
                    onRecovered?.Invoke(item);
                }
                covered[i] = covered[j] = true;
                for (var k = 0; k < records.Length; k++)
                    if (!covered[k] && Matches(records[k], key)) covered[k] = true;
                break;
            }
        }
    }

    private static List<(DetectionLog Log, ulong Key)> RecoverGroupCore(
        DetectionLog[] records,
        Mfkey32IncrementalState.SubgroupState? subgroup,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var results = new List<(DetectionLog Log, ulong Key)>();
        var prepared = new PreparedRecord[records.Length];
        for (var i = 0; i < records.Length; i++)
            prepared[i] = Prepare(records[i], i);

        var covered = new bool[records.Length];
        if (subgroup is { FoundKeys.Count: > 0 })
        {
            for (var i = 0; i < prepared.Length; i++)
            {
                foreach (var existing in subgroup.FoundKeys)
                {
                    if (Matches(prepared[i], existing))
                    {
                        covered[i] = true;
                        break;
                    }
                }
            }
        }

        var uncoveredIndices = new List<int>(records.Length);
        for (var i = 0; i < records.Length; i++)
        {
            if (!covered[i]) uncoveredIndices.Add(i);
        }
        if (uncoveredIndices.Count < 2) return results;

        List<int> toProcess;
        ulong[] bloom;
        int wordBits;
        if (subgroup is not null)
        {
            toProcess = new List<int>(uncoveredIndices.Count);
            foreach (var idx in uncoveredIndices)
            {
                var r = records[idx];
                if (!subgroup.Processed.Contains((r.NtHex, r.NrHex, r.ArHex)))
                    toProcess.Add(idx);
            }
            if (toProcess.Count == 0) return results;

            var totalCount = subgroup.Processed.Count + toProcess.Count;
            var neededWordBits = ChooseWordBits(totalCount);
            if (subgroup.Bloom is null || neededWordBits > subgroup.WordBits)
            {
                subgroup.WordBits = neededWordBits;
                subgroup.Bloom = new ulong[1 << neededWordBits];
                subgroup.Processed.Clear();
                toProcess = uncoveredIndices;
            }
            bloom = subgroup.Bloom;
            wordBits = subgroup.WordBits;
        }
        else
        {
            wordBits = ChooseWordBits(uncoveredIndices.Count);
            bloom = new ulong[1 << wordBits];
            toProcess = uncoveredIndices;
        }

        var wordMask = (uint)((1 << wordBits) - 1);
        var workers = GetWorkerCount(toProcess.Count);
        var suspects = new ConcurrentBag<ulong>();
        var next = -1;

        void ProcessBatch()
        {
            using var workspace = new Crypto1RecoveryWorkspace();
            var scratch = ArrayPool<uint>.Shared.Rent(Crypto1RecoveryWorkspace.Recovery32BufferLength);
            var localSuspects = new List<ulong>();
            try
            {
                int pos;
                while ((pos = Interlocked.Increment(ref next)) < toProcess.Count)
                {
                    ct.ThrowIfCancellationRequested();
                    var r = prepared[toProcess[pos]];
                    var inContrib = NestedKeyTransform.GetInputContribution(r.UidXorNt);
                    var ticks = 0;
                    Crapto1.Recover32Core(r.Ks2, 0, workspace, s =>
                    {
                        if ((++ticks & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                        var s1 = NestedKeyTransform.RollbackZeroWord(s);
                        s1.LfsrRollbackWord(r.Nr, true);
                        var key = NestedKeyTransform.GetKey(s1, inContrib);

                        var h1 = key * 0x9E3779B97F4A7C15UL;
                        var h2 = (key ^ (key >> 23)) * 0xBF58476D1CE4E5B9UL;
                        var wIdx = (int)((h1 >> 32) & wordMask);
                        var mask = (1UL << ((int)h2 & 63))
                            | (1UL << ((int)(h2 >> 6) & 63))
                            | (1UL << ((int)(h2 >> 12) & 63))
                            | (1UL << ((int)(h2 >> 18) & 63));
                        if ((Volatile.Read(ref bloom[wIdx]) & mask) == mask)
                        {
                            localSuspects.Add(key);
                        }
                        else if ((Interlocked.Or(ref bloom[wIdx], mask) & mask) == mask)
                        {
                            localSuspects.Add(key);
                        }
                        return true;
                    }, scratch, ct: ct);
                }
                foreach (var k in localSuspects)
                    suspects.Add(k);
            }
            finally
            {
                Array.Clear(scratch);
                ArrayPool<uint>.Shared.Return(scratch);
            }
        }

        if (workers <= 1)
            ProcessBatch();
        else
            Parallel.For(0, workers, new ParallelOptions
            {
                MaxDegreeOfParallelism = workers,
                CancellationToken = ct,
            }, _ => ProcessBatch());

        ct.ThrowIfCancellationRequested();

        if (subgroup is not null)
        {
            foreach (var idx in toProcess)
            {
                var r = records[idx];
                subgroup.Processed.Add((r.NtHex, r.NrHex, r.ArHex));
            }
        }

        if (suspects.IsEmpty) return results;
        var distinctSuspects = suspects.Distinct().ToArray();
        var candidates = new ConcurrentBag<VerifiedCandidate>();

        void VerifySuspect(ulong key)
        {
            ct.ThrowIfCancellationRequested();
            List<int>? matched = null;
            for (var u = 0; u < uncoveredIndices.Count; u++)
            {
                var idx = uncoveredIndices[u];
                if (Matches(prepared[idx], key))
                {
                    matched ??= new List<int>(4);
                    matched.Add(idx);
                }
            }
            if (matched is { Count: >= 2 })
                candidates.Add(new VerifiedCandidate(key, matched, new HashSet<int>(matched)));
        }

        if (workers <= 1 || distinctSuspects.Length < 16)
        {
            foreach (var key in distinctSuspects)
                VerifySuspect(key);
        }
        else
        {
            Parallel.ForEach(distinctSuspects, new ParallelOptions
            {
                MaxDegreeOfParallelism = workers,
                CancellationToken = ct,
            }, VerifySuspect);
        }

        ct.ThrowIfCancellationRequested();
        if (candidates.IsEmpty) return results;

        var ordered = candidates
            .OrderBy(c => c.MatchedIndices[0])
            .ThenBy(c => c.Key)
            .ToArray();

        for (var ci = 0; ci < ordered.Length; ci++)
        {
            ct.ThrowIfCancellationRequested();
            var cand = ordered[ci];
            var repIndex = FindUniquePairRepresentative(cand, ordered, ci, covered);
            if (repIndex < 0) continue;

            subgroup?.FoundKeys.Add(cand.Key);
            results.Add((records[repIndex], cand.Key));
            foreach (var m in cand.MatchedIndices)
                covered[m] = true;
        }

        return results;
    }

    private static int FindUniquePairRepresentative(
        VerifiedCandidate candidate,
        VerifiedCandidate[] allCandidates,
        int candidateIndex,
        bool[] covered)
    {
        var indices = candidate.MatchedIndices;
        for (var a = 0; a < indices.Count; a++)
        {
            var i = indices[a];
            if (covered[i]) continue;
            for (var b = a + 1; b < indices.Count; b++)
            {
                var j = indices[b];
                if (covered[j]) continue;

                var unique = true;
                if (allCandidates.Length > 1)
                {
                    for (var other = 0; other < allCandidates.Length; other++)
                    {
                        if (other == candidateIndex) continue;
                        var set = allCandidates[other].MatchedSet;
                        if (set.Contains(i) && set.Contains(j))
                        {
                            unique = false;
                            break;
                        }
                    }
                }
                if (unique) return i;
            }
        }
        return -1;
    }

    private static DetectionLog[] FilterUncovered(DetectionLog[] records, HashSet<ulong>? foundKeys)
    {
        if (foundKeys is null || foundKeys.Count == 0) return records;
        var uncovered = new List<DetectionLog>(records.Length);
        foreach (var r in records)
        {
            var hit = false;
            foreach (var k in foundKeys)
            {
                if (Matches(r, k)) { hit = true; break; }
            }
            if (!hit) uncovered.Add(r);
        }
        return uncovered.ToArray();
    }

    private static int ChooseWordBits(int recordCount)
    {
        if (recordCount <= 16) return 17; // 1 MiB
        if (recordCount <= 128) return 20; // 8 MiB
        return OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() || OperatingSystem.IsBrowser() ? 20 : 21;
    }

    private static int GetWorkerCount(int workCount)
    {
        if (OperatingSystem.IsBrowser()) return 1;
        var cap = OperatingSystem.IsAndroid() || OperatingSystem.IsIOS() ? 4 : 8;
        return Math.Max(1, Math.Min(workCount, Math.Min(Environment.ProcessorCount, cap)));
    }

    private static bool IsValidRecord(DetectionLog log) =>
        log.Uid.Length is 4 or 7 or 10 && log.Nt.Length == 4 && log.Nr.Length == 4 && log.Ar.Length == 4;

    private static PreparedRecord Prepare(DetectionLog log, int index)
    {
        var uid = ToUInt32(log.Uid);
        var nt = ToUInt32(log.Nt);
        var nr = ToUInt32(log.Nr);
        var ar = ToUInt32(log.Ar);
        var p64 = Crypto1.PrngSuccessor(nt, 64);
        return new PreparedRecord(uid ^ nt, nr, ar ^ p64, index);
    }

    private static bool Matches(PreparedRecord r, ulong key)
    {
        var state = new Crypto1State(key);
        state.Crypto1Word(r.UidXorNt);
        state.Crypto1Word(r.Nr, true);
        return r.Ks2 == state.Crypto1Word();
    }

    private static bool Matches(DetectionLog log, ulong key)
    {
        if (!IsValidRecord(log)) return false;
        var nt = ToUInt32(log.Nt);
        var state = new Crypto1State(key);
        state.Crypto1Word(ToUInt32(log.Uid) ^ nt);
        state.Crypto1Word(ToUInt32(log.Nr), true);
        return ToUInt32(log.Ar) == (state.Crypto1Word() ^ Crypto1.PrngSuccessor(nt, 64));
    }

    /// <summary>
    /// Computes the sector key from two distinct <paramref name="a"/>/<paramref name="b"/>
    /// auth exchanges on the same block and key type. Returns the 48-bit key, or
    /// <c>null</c> when no (or more than one) candidate validates; capture more nonces then.
    /// </summary>
    public static ulong? Recover(DetectionLog a, DetectionLog b, CancellationToken ct = default)
    {
        // The C command receives words for one card/authentication type. Reject
        // malformed or unrelated records rather than silently padding/truncating them.
        if (a.IsNested || b.IsNested || a.Block != b.Block || a.KeyType != b.KeyType
            || !a.Uid.AsSpan().SequenceEqual(b.Uid) || !IsValidRecord(a) || !IsValidRecord(b))
            return null;
        var uid = ToUInt32(a.Uid);
        var nt0 = ToUInt32(a.Nt);
        var nr0 = ToUInt32(a.Nr);
        var ar0 = ToUInt32(a.Ar);
        var nt1 = ToUInt32(b.Nt);
        var nr1 = ToUInt32(b.Nr);
        var ar1 = ToUInt32(b.Ar);

        var key = MfKey.MfKey32(uid, nt0, nr0, ar0, nt1, nr1, ar1,
            new MfKeyExecutionOptions { CancellationToken = ct });
        return key == ulong.MaxValue ? null : key;
    }

    /// <summary>
    /// Recovers the key of a sniffed authentication group: mfkey64 from an exchange the card answered (its
    /// encrypted <c>at</c> pins the key down from one run), else mfkey32 from two exchanges. Null when there is
    /// neither, or no pair gives a unique key.
    /// </summary>
    public static (ulong Key, string Method)? Recover(HfAuthGroup group)
    {
        if (group.Exchanges.FirstOrDefault(e => e.AtEnc is not null) is { AtEnc: { } at } full)
            return (MfKey.MfKey64(group.Uid, full.Nt, full.NrEnc, full.ArEnc, at), "mfkey64");
        var list = group.Exchanges;
        for (var i = 0; i < list.Count; i++)
        for (var j = i + 1; j < list.Count; j++)
        {
            if (list[i].Nt == list[j].Nt && list[i].NrEnc == list[j].NrEnc) continue;
            var key = MfKey.MfKey32(group.Uid, list[i].Nt, list[i].NrEnc, list[i].ArEnc,
                list[j].Nt, list[j].NrEnc, list[j].ArEnc);
            if (key != ulong.MaxValue) return (key, "mfkey32");
        }
        return null;
    }

    /// <summary>Reads a 4-byte big-endian word (MSB first), matching the device's hex order.</summary>
    private static uint ToUInt32(byte[] value)
    {
        // ISO14443 authentication uses the last cascade level (last four UID bytes).
        return BinaryPrimitives.ReadUInt32BigEndian(value.AsSpan(value.Length - 4));
    }
}
