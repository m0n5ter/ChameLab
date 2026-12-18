using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Tests;

public partial class MifareWorkflowTests
{
    [Theory]
    [InlineData(MifareKeySearchMethod.SingleKey, true)]
    [InlineData(MifareKeySearchMethod.AllSectors, true)]
    [InlineData(MifareKeySearchMethod.OneSector, true)]
    [InlineData(MifareKeySearchMethod.AllSectors, false)]
    public async Task SkipSector_DictionaryMovesSkippedSectorToEndAndProcessesAllSectors(
        MifareKeySearchMethod method, bool batch)
    {
        var control = new MifareSectorControl();
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        dump.KeyA[3] = Key;
        var transport = BatchTransport((_, _) => null);
        var reply = transport.Response!;
        transport.Response = r => r.Command switch
        {
            Command.GetDeviceCapabilities when !batch => (Status.Success, []),
            Command.Mf1AuthOneKeyBlock => (Status.MfErrAuth, []),
            _ => reply(r),
        };
        var skippedAt = -1;
        var canSkipLast = true;
        transport.OnRequest = r =>
        {
            if (r.Command is not (Command.Mf1CheckKeysOfSectors or Command.Mf1AuthOneKeyBlock)) return;
            if (skippedAt < 0)
            {
                Assert.Equal(3, control.CurrentSector);
                Assert.True(control.CanSkipCurrent);
                skippedAt = transport.Requests.Count;
                Assert.Equal(3, control.SkipCurrent());
                Assert.True(control.IsDeferred(3));
                return;
            }
            if (control.CurrentSector == 3)
                canSkipLast = control.CanSkipCurrent;
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        using var stop = new CancellationTokenSource();
        var client = new ChameleonClient(connection);
        await client.FindMifareKeysAsync(dump, DistinctKeys(24), ct: stop.Token, options:
            new(method, MifareKeySearchStart.Selected, SelectedSector: 3) { SectorControl = control });
        await client.SetDeviceModeAsync(DeviceMode.Tag);

        Assert.Equal(-1, control.CurrentSector);
        Assert.False(control.CanSkipCurrent);
        Assert.False(stop.IsCancellationRequested);
        Assert.Equal(Key, dump.KeyA[3]);
        var later = transport.Requests.Skip(skippedAt)
            .Where(r => r.Command is Command.Mf1AuthOneKeyBlock or Command.Mf1CheckKeysOfSectors).ToArray();
        Assert.NotEmpty(later);
        // After skipping sector 3, the search continues through the remaining sectors and revisits 3B at the end.
        Assert.Equal(method == MifareKeySearchMethod.SingleKey || !batch ? 4 : 0, RequestedPairs(later[0])[0] / 2);
        if (method == MifareKeySearchMethod.AllSectors && batch) Assert.Equal(4, RequestedPairs(later[1])[0] / 2);
        Assert.Contains(7, later.SelectMany(RequestedPairs));
        Assert.Equal(3, RequestedPairs(later[^1])[^1] / 2);
        Assert.Equal(method == MifareKeySearchMethod.AllSectors && batch, canSkipLast);
    }

    [Fact]
    public async Task SkipSector_BatchRetainsKeysFromTheInFlightReplyAndDefersRemainingKey()
    {
        var control = new MifareSectorControl();
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var transport = BatchTransport((s, type) => s == 0 && type == MfKeyType.A ? Key : null);
        var skipped = false;
        transport.OnRequest = r =>
        {
            if (r.Command == Command.Mf1CheckKeysOfSectors && !skipped)
            {
                skipped = true;
                Assert.Equal(0, control.SkipCurrent());
            }
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        await new ChameleonClient(connection).FindMifareKeysAsync(dump, new[] { Key }.Concat(DistinctKeys(24)).ToArray(),
            options: new() { SectorControl = control });
        Assert.Equal(Key, dump.KeyA[0]);
        Assert.Null(dump.KeyB[0]);
        var checks = transport.Requests.Where(r => r.Command == Command.Mf1CheckKeysOfSectors).Skip(1).ToArray();
        Assert.Equal(4, RequestedPairs(checks[0])[0] / 2);
        Assert.Equal(1, RequestedPairs(checks[1])[0] / 2);
        Assert.Equal(0, RequestedPairs(checks[^1])[0] / 2);
    }

    [Theory]
    [InlineData(MifareRecoveryMethod.Nested, MifareClassicPrngType.Weak)]
    [InlineData(MifareRecoveryMethod.StaticNested, MifareClassicPrngType.Static)]
    [InlineData(MifareRecoveryMethod.Hardnested, MifareClassicPrngType.Hard)]
    public async Task SkipSector_CancelsSolverAndMovesSkippedSectorToEndBeforeFinishing(
        MifareRecoveryMethod method, MifareClassicPrngType prng)
    {
        var dump = KnownCard();
        dump.KeyA[0] = dump.KeyB[0] = dump.KeyA[1] = null;
        var otherKeyA = new byte[] { 1, 2, 3, 4, 5, 6 };
        var otherKeyB = new byte[] { 6, 5, 4, 3, 2, 1 };
        var control = new MifareSectorControl();
        var engine = new SkipTestEngine(control, [0, 0x010203040506UL, 0x060504030201UL]);
        var hardnested = new SkipHardnestedEngine(engine, count => count switch
        {
            3 => 0x010203040506UL,
            4 => 0x060504030201UL,
            _ => 0UL,
        });
        var transport = AutoTransport(prng, (s, type) =>
            s == 0 ? (type == MfKeyType.A ? otherKeyA : otherKeyB)
            : s == 1 && type == MfKeyType.A ? new byte[6] : Key);
        var reply = transport.Response!;
        var nonce = 0;
        transport.Response = r => r.Command == Command.Mf1HardnestedAcquire
            ? (Status.HfTagOk, HardnestedBatch(ref nonce)) : reply(r);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        using var stop = new CancellationTokenSource();
        await new MifareKeyRecovery(new ChameleonClient(connection), hardnested, keyRecovery: engine, sectorControl: control)
            .RecoverAsync(dump, method, ct: stop.Token);

        Assert.True(engine.Canceled);
        Assert.False(stop.IsCancellationRequested);
        Assert.Equal(new[] { 0, 1, 0, 0 }, engine.Sectors);
        Assert.Equal(new[] { true, true, false, false }, engine.CanSkipAtEntry);
        Assert.Equal(otherKeyA, dump.KeyA[0]);
        Assert.Equal(otherKeyB, dump.KeyB[0]);
        Assert.Equal(new byte[6], dump.KeyA[1]);
        Assert.Equal(Key, dump.KeyB[1]);
    }

    [Fact]
    public async Task SkipSector_AutoDefersSkippedSectorToEndAndStillCompletesAllSectors()
    {
        var dump = KnownCard();
        dump.KeyA[0] = dump.KeyB[0] = dump.KeyA[1] = null;
        var otherKey = new byte[] { 1, 2, 3, 4, 5, 6 };
        var control = new MifareSectorControl();
        var clock = new RecoveryClock();
        var transport = AutoTransport(MifareClassicPrngType.Weak,
            (s, type) => s == 0 ? otherKey : s == 1 && type == MfKeyType.A ? new byte[6] : Key);
        var skippedAt = -1;
        transport.OnRequest = r =>
        {
            if (r.Command == Command.Mf1NestedAcquire) clock.Advance(100);
            if (r.Command == Command.Mf1CheckKeysOfSectors) clock.Advance(5);
            if (skippedAt >= 0 || r.Command != Command.Mf1CheckKeysOfSectors) return;
            skippedAt = transport.Requests.Count;
            Assert.Equal(0, control.SkipCurrent());
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection),
            keyRecovery: new AutoTestEngine([0, 0x010203040506UL]),
            timeProvider: clock, sectorControl: control).RecoverAutomaticallyAsync(dump, DistinctKeys(24));

        Assert.Equal(0, result.MissingKeys);
        Assert.Equal(new byte[6], dump.KeyA[1]);
        Assert.Equal(otherKey, dump.KeyA[0]);
        Assert.Equal(otherKey, dump.KeyB[0]);
        var attacks = transport.Requests.Skip(skippedAt)
            .Where(r => r.Command == Command.Mf1NestedAcquire)
            .Select(r => MifareClassic.SectorOfBlock(r.Data[9])).ToArray();
        Assert.Equal(new[] { 1, 0 }, attacks);
    }

    [Fact]
    public async Task SkipSector_SenMovesSkippedSectorToEndDuringPreparationAndRecovery()
    {
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var control = new MifareSectorControl();
        var engine = new SkipTestEngine(control);
        var transport = new CardTransport { Response = r => r.Command switch
        {
            Command.GetDeviceCapabilities => (Status.Success, Convert.FromHexString("07DE07DF")),
            Command.Mf1EncNestedAcquire => (Status.HfTagOk, EncryptedCapture(5)),
            Command.Mf1CheckKeysOnBlock => (Status.HfTagOk, new byte[] { 1 }.Concat(r.Data[3..9]).ToArray()),
            _ => null,
        }};
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        await new MifareKeyRecovery(client, keyRecovery: engine, sectorControl: control)
            .RecoverAsync(dump, MifareRecoveryMethod.StaticEncryptedNested);

        Assert.True(engine.Canceled);
        Assert.All(dump.KeyA.Concat(dump.KeyB), k => Assert.Equal(new byte[6], k));
        Assert.Equal(0, engine.Sectors[0]);
        Assert.Equal(1, engine.Sectors[1]);
        Assert.Equal(0, engine.Sectors[^1]);
        Assert.False(engine.CanSkipAtEntry[^1]);
    }

    [Fact]
    public async Task SkipSector_DarksideMovesSkippedSectorToEndAndProcessesAllSectors()
    {
        var dump = KnownCard();
        dump.KeyA[0] = dump.KeyB[0] = dump.KeyA[1] = null;
        var control = new MifareSectorControl();
        var engine = new SkipTestEngine(control);
        var transport = new CardTransport { Response = r => r.Command switch
        {
            Command.Mf1DarksideAcquire when r.Data.Length == 4 && r.Data[2] == 1 && r.Data[3] == 2 =>
                (Status.HfTagOk, [(byte)DarksideResult.Vulnerable]),
            Command.Mf1DarksideAcquire => (Status.HfTagOk, new byte[33]),
            Command.Mf1AuthOneKeyBlock => (Status.HfTagOk, []),
            _ => null,
        }};
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        await new MifareKeyRecovery(new ChameleonClient(connection), keyRecovery: engine, sectorControl: control)
            .RecoverAsync(dump, MifareRecoveryMethod.Darkside);

        Assert.True(engine.Canceled);
        Assert.Equal(new[] { 0, 1, 0, 0 }, engine.Sectors);
        Assert.Equal(new[] { true, true, false, false }, engine.CanSkipAtEntry);
        Assert.Equal(new byte[6], dump.KeyA[0]);
        Assert.Equal(new byte[6], dump.KeyB[0]);
        Assert.Equal(new byte[6], dump.KeyA[1]);
    }

    [Fact]
    public async Task SkipSector_LastSectorInQueueCannotBeSkipped()
    {
        var control = new MifareSectorControl();
        using var pass = control.EnterPass([0, 1]);
        using (var first = control.Watch(0))
        {
            Assert.True(control.HasActiveQueueOrSector);
            Assert.True(control.CanSkipCurrent);
            Assert.Equal(0, control.SkipCurrent());
            Assert.False(control.CanSkipCurrent);
        }
        Assert.Equal(new[] { 1, 0 }, pass.Snapshot());
        pass.Complete(1);
        Assert.Equal(new[] { 0 }, pass.Snapshot());

        await control.RunAsync(0, CancellationToken.None, token =>
        {
            Assert.True(control.HasActiveQueueOrSector);
            Assert.False(control.CanSkipCurrent);
            Assert.Equal(-1, control.SkipCurrent());
            Assert.False(token.IsCancellationRequested);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task SkipSector_GlobalStopStillCancelsTheWholeOperation()
    {
        var control = new MifareSectorControl();
        using var pass = control.EnterPass([0, 1]);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => control.RunAsync(0, stop.Token, token =>
        {
            control.SkipCurrent();
            stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }));
        Assert.Equal(-1, control.CurrentSector);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nested_FollowsSelectedStartAndRandomOrderInAutoAndManualModes(bool auto)
    {
        var dump = new MifareDump(MifareClassicType.Classic1K, [1, 2, 3, 4]);
        dump.KeyA[0] = Key;
        dump.KeyB[0] = Key;
        var sectorKeys = Enumerable.Range(0, dump.SectorCount)
            .Select(s => new byte[] { 0xA0, (byte)s, 0, 0, 0, 1 })
            .ToArray();
        var transport = AutoTransport(MifareClassicPrngType.Weak,
            (s, _) => s == 0 ? Key : sectorKeys[s]);
        var attackOrder = new List<int>();
        var engine = new AutoTestEngine(Enumerable.Range(1, dump.SectorCount - 1)
            .Select(s => 0xA00000000001UL | ((ulong)(byte)s << 32)).ToArray());
        var innerResponse = transport.Response!;
        transport.Response = r =>
        {
            if (r.Command == Command.Mf1NestedAcquire)
                attackOrder.Add(MifareClassic.SectorOfBlock(r.Data[9]));
            return innerResponse(r);
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var options = new MifareKeySearchOptions(MifareKeySearchMethod.OneSector,
            MifareKeySearchStart.Selected, MifareKeySearchOrder.Random, SelectedSector: 7);
        var recovery = new MifareKeyRecovery(new ChameleonClient(connection), keyRecovery: engine);
        if (auto) await recovery.RecoverAutomaticallyAsync(dump, [], options: options, useKnownUidKeys: false);
        else await recovery.RecoverAsync(dump, MifareRecoveryMethod.Nested, options: options);

        var visitedSectors = attackOrder.Distinct().ToArray();
        Assert.Equal(15, visitedSectors.Length);
        Assert.Equal(7, visitedSectors[0]);
        Assert.Equal(Enumerable.Range(1, 15), visitedSectors.Order());
        Assert.NotEqual([7, 8, 9, 10, 11, 12, 13, 14, 15, 1, 2, 3, 4, 5, 6], visitedSectors);
    }

    private sealed class SkipTestEngine(MifareSectorControl control, IReadOnlyList<ulong>? results = null) : IKeyRecoveryEngine
    {
        public List<int> Sectors { get; } = [];
        public List<bool> CanSkipAtEntry { get; } = [];
        public bool Canceled { get; private set; }
        public async Task<IReadOnlyList<ulong>> RecoverAsync(KeyRecoveryRequest request, CancellationToken ct)
        {
            if (request.Operation is KeyRecoveryOperation.OrderStaticEncrypted) return request.Keys;
            if (request.Operation is KeyRecoveryOperation.FilterStaticEncrypted) return [];
            if (Sectors.Count > 0 && Sectors[^1] == control.CurrentSector && request.Operation == KeyRecoveryOperation.StaticEncryptedNested)
                return results ?? [0];
            Sectors.Add(control.CurrentSector);
            CanSkipAtEntry.Add(control.CanSkipCurrent);
            if (Sectors.Count == 1)
            {
                control.SkipCurrent();
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
                catch (OperationCanceledException) { Canceled = true; throw; }
            }
            return results ?? [0];
        }
    }

    private sealed class SkipHardnestedEngine(SkipTestEngine engine, Func<int, ulong>? pickKey = null) : IHardnestedEngine
    {
        public string? UnavailableReason => null;
        public async Task<ulong?> RecoverAsync(HardnestedCapture capture, IProgress<string>? progress, CancellationToken ct)
        {
            var results = await engine.RecoverAsync(new(KeyRecoveryOperation.Nested), ct);
            return pickKey is null ? results[0] : pickKey(engine.Sectors.Count);
        }
    }
}
