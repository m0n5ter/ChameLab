using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.Services.Sqlite;
using ChameLab.Sqlite;
using Xunit;

namespace ChameLab.Tests;

public partial class MifareWorkflowTests
{
    [Theory]
    [InlineData(MifareKeySearchMethod.AllSectors, true)]
    [InlineData(MifareKeySearchMethod.OneSector, true)]
    [InlineData(MifareKeySearchMethod.SingleKey, true)]
    [InlineData(MifareKeySearchMethod.AllSectors, false)]
    public async Task SeedSearch_StopsAfterFirstReplyAndLeavesConnectionUsable(MifareKeySearchMethod method, bool batch)
    {
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var transport = AutoTransport(MifareClassicPrngType.Weak, (s, type) => s == 0 && type == MfKeyType.A ? Key : null);
        var reply = transport.Response!;
        if (!batch) transport.Response = r => r.Command == Command.GetDeviceCapabilities
            ? (Status.Success, []) : reply(r);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        await client.FindMifareKeysAsync(dump, new[] { Key }.Concat(DistinctKeys(100)).ToArray(),
            options: new(method) { StopAfterFirstKey = true });
        await client.SetDeviceModeAsync(DeviceMode.Tag);

        Assert.Equal(Key, dump.KeyA[0]);
        Assert.All(dump.KeyA.Skip(1).Concat(dump.KeyB), Assert.Null);
        Assert.Single(transport.Requests, r => r.Command is Command.Mf1CheckKeysOfSectors or Command.Mf1AuthOneKeyBlock);
    }

    [Theory]
    [InlineData(MifareClassicPrngType.Weak, MifareKeySearchMethod.AllSectors)]
    [InlineData(MifareClassicPrngType.Weak, MifareKeySearchMethod.OneSector)]
    [InlineData(MifareClassicPrngType.Weak, MifareKeySearchMethod.SingleKey)]
    [InlineData(MifareClassicPrngType.Static, MifareKeySearchMethod.OneSector)]
    [InlineData(MifareClassicPrngType.Hard, MifareKeySearchMethod.OneSector)]
    public async Task Auto_SlowFirstDictionaryHitSpreadsAcrossWholeCardBeforeAnyAttack(
        MifareClassicPrngType prng, MifareKeySearchMethod method)
    {
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var keys = DistinctKeys(200);
        keys[21] = Key;
        var transport = AutoTransport(prng, (_, _) => Key);
        var known = new KnownCardKeys(new MemoryKeyValueStore());
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection), new HardnestedEngine(), known,
            new AutoTestEngine([])).RecoverAutomaticallyAsync(dump, keys, options: new(method));

        Assert.True(result.Complete);
        Assert.Contains($"{Strings.Nav_Dictionaries} (10)", result.Summary);
        Assert.All(dump.KeyA.Concat(dump.KeyB), key => Assert.Equal(Key, key));
        Assert.Equal(Key, Assert.Single(known.ForUid(dump.Uid)));
        Assert.DoesNotContain(transport.Requests, IsAttack);
        Assert.DoesNotContain(transport.Requests.Where(r => r.Command == Command.Mf1CheckKeysOfSectors),
            r => Enumerable.Range(0, (r.Data.Length - 10) / 6).Any(i => r.Data.AsSpan(10 + i * 6, 6).SequenceEqual(keys[24])));
    }

    [Theory]
    [InlineData(MifareClassicPrngType.Weak)]
    [InlineData(MifareClassicPrngType.Static)]
    public async Task Auto_EveryNewAttackKeyIsSpreadBeforeStartingAnotherAttack(MifareClassicPrngType prng)
    {
        var recovered = Convert.FromHexString("112233445566");
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        dump.KeyA[4] = Key;
        // The first unresolved sector uses a different key. Other sectors share the seed.
        // Both groups must be exhausted by propagation, with exactly one solver invocation.
        var transport = AutoTransport(prng, (s, _) => s is 1 or 4 ? Key : recovered);
        var engine = new AutoTestEngine([0x112233445566UL]);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection), keyRecovery: engine)
            .RecoverAutomaticallyAsync(dump, DistinctKeys(100));

        Assert.True(result.Complete);
        Assert.Equal(1, engine.Calls);
        Assert.Equal(prng == MifareClassicPrngType.Weak ? KeyRecoveryOperation.Nested : KeyRecoveryOperation.StaticNested,
            Assert.Single(engine.Operations));
        Assert.Equal(1, transport.Requests.Count(r => r.Command is Command.Mf1NestedAcquire or Command.Mf1StaticNestedAcquire));
        var firstAttack = transport.Requests.FindIndex(IsAttack);
        var initialReuse = transport.Requests.FindIndex(r => r.Command == Command.Mf1CheckKeysOfSectors);
        Assert.True(initialReuse >= 0 && initialReuse < firstAttack);
        var propagation = transport.Requests.Last(r => r.Command == Command.Mf1CheckKeysOfSectors);
        Assert.Equal(recovered, propagation.Data[10..]);
        Assert.Equal(Key, dump.KeyA[1]);
        Assert.Equal(Key, dump.KeyB[1]);
        Assert.DoesNotContain(transport.Requests, r => r.Command is Command.Mf1NestedAcquire or Command.Mf1StaticNestedAcquire
            && r.Data[9] == MifareClassic.SectorTrailerBlock(1));
        Assert.All([0, 2, 3], s => Assert.Equal(recovered, dump.KeyA[s]));
    }

    [Fact]
    public async Task Auto_BackdoorRejectionFallsThroughToDictionaryAndNested()
    {
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var keys = DistinctKeys(100);
        keys[12] = Key;
        var transport = AutoTransport(MifareClassicPrngType.Weak, (_, _) => Key, backdoor: true);
        var reply = transport.Response!;
        transport.Response = r => r.Command == Command.Mf1EncNestedAcquire ? (Status.MfErrAuth, []) : reply(r);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection), keyRecovery: new AutoTestEngine([]))
            .RecoverAutomaticallyAsync(dump, keys);

        Assert.True(result.Complete);
        Assert.Equal(4, transport.Requests.Count(r => r.Command == Command.Mf1EncNestedAcquire));
        var firstDictionary = transport.Requests.FindIndex(r => r.Command == Command.Mf1CheckKeysOfSectors);
        var lastBackdoor = transport.Requests.FindLastIndex(r => r.Command == Command.Mf1EncNestedAcquire);
        Assert.True(lastBackdoor < firstDictionary);
        Assert.Equal(keys[0], transport.Requests[firstDictionary].Data[10..16]);
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Mf1NestedAcquire);
    }

    [Fact]
    public async Task Auto_UnstableBackdoorNeverRunsStaticEncryptedSolver()
    {
        var captures = 0;
        var engine = new AutoTestEngine([]);
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var transport = AutoTransport(MifareClassicPrngType.Hard, (_, _) => null, backdoor: true);
        var reply = transport.Response!;
        transport.Response = r =>
        {
            if (r.Command != Command.Mf1EncNestedAcquire) return reply(r);
            var payload = AutoEncryptedCapture(5);
            if (++captures == 2) payload[7] ^= 1;
            return (Status.HfTagOk, payload);
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection), keyRecovery: engine)
            .RecoverAutomaticallyAsync(dump, []);

        Assert.False(result.Complete);
        Assert.Equal(10, result.MissingKeys);
        Assert.Contains("mfkey32", result.Message);
        Assert.Equal(2, captures);
        Assert.Equal(0, engine.Calls);
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Mf1HardnestedAcquire);
    }

    [Fact]
    public async Task Auto_CancellationDuringSeedBatchKeepsKeysAndDoesNotStartAttack()
    {
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var known = new KnownCardKeys(new MemoryKeyValueStore());
        using var stop = new CancellationTokenSource();
        var transport = AutoTransport(MifareClassicPrngType.Weak, (_, _) => Key);
        transport.OnRequest = r => { if (r.Command == Command.Mf1CheckKeysOfSectors) stop.Cancel(); };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new MifareKeyRecovery(client, knownKeys: known).RecoverAutomaticallyAsync(dump, [Key], ct: stop.Token));
        await client.SetDeviceModeAsync(DeviceMode.Tag);

        Assert.Equal(Key, dump.KeyA[0]);
        Assert.Equal(Key, Assert.Single(known.ForUid(dump.Uid)));
        Assert.DoesNotContain(transport.Requests, IsAttack);
    }

    [Fact]
    public async Task Auto_ChangedCardIsRejectedBeforeSearching()
    {
        var transport = AutoTransport(MifareClassicPrngType.Weak, (_, _) => Key);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new MifareKeyRecovery(new ChameleonClient(connection))
            .RecoverAutomaticallyAsync(new(MifareClassicType.Mini, [9, 8, 7, 6]), [Key]));
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Mf1CheckKeysOfSectors || IsAttack(r));
    }

    [Fact]
    public async Task Auto_HardnestedUnavailableStillRecoversAllDictionaryKeys()
    {
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var transport = AutoTransport(MifareClassicPrngType.Hard, (_, _) => Key);
        var keys = DistinctKeys(100);
        keys[50] = Key;
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection)).RecoverAutomaticallyAsync(dump, keys);
        Assert.True(result.Complete);
        Assert.DoesNotContain(transport.Requests, IsAttack);
    }

    [Fact]
    public async Task Auto_HardnestedRunsOnceAndSpreadsItsKeyBeforeAnotherCapture()
    {
        var dump = KnownCard();
        dump.KeyB[0] = dump.KeyA[1] = null;
        var engine = new HardnestedEngine();
        var counter = 0;
        var transport = AutoTransport(MifareClassicPrngType.Hard,
            (s, type) => s == 0 && type == MfKeyType.B || s == 1 && type == MfKeyType.A ? new byte[6] : Key);
        var reply = transport.Response!;
        transport.Response = r => r.Command == Command.Mf1HardnestedAcquire
            ? (Status.HfTagOk, HardnestedBatch(ref counter)) : reply(r);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection), engine)
            .RecoverAutomaticallyAsync(dump, []);

        Assert.True(result.Complete);
        Assert.Equal(1, engine.Calls);
        Assert.Equal(new byte[6], dump.KeyB[0]);
        Assert.Equal(new byte[6], dump.KeyA[1]);
        Assert.All(transport.Requests.Where(r => r.Command == Command.Mf1HardnestedAcquire),
            r => Assert.Equal(MifareClassic.SectorTrailerBlock(0), r.Data[10]));
        Assert.Equal(2, transport.Requests.Count(r => r.Command == Command.Mf1CheckKeysOfSectors));
    }

    [Fact]
    public async Task Auto_DarksideSeedIsSpreadBeforeNested()
    {
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var engine = new AutoTestEngine([0xFFFFFFFFFFFFUL]);
        var transport = AutoTransport(MifareClassicPrngType.Weak, (_, _) => Key);
        var reply = transport.Response!;
        transport.Response = r => r.Command switch
        {
            Command.GetDeviceCapabilities => (Status.Success, Convert.FromHexString("07DC07D407D507D6")),
            Command.Mf1DarksideAcquire => (Status.HfTagOk, new byte[33]),
            _ => reply(r),
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection), keyRecovery: engine)
            .RecoverAutomaticallyAsync(dump, []);

        Assert.True(result.Complete);
        Assert.Equal(KeyRecoveryOperation.Darkside, Assert.Single(engine.Operations));
        var darkside = Assert.Single(transport.Requests, r => r.Command == Command.Mf1DarksideAcquire);
        Assert.Equal(new byte[] { (byte)MfKeyType.B, 3, 1, 15 }, darkside.Data);
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Mf1NestedAcquire);
    }

    [Fact]
    public async Task Auto_NonStaticBackdoorWeakPrng_UsesBackdoorForNestedWithoutDarkside()
    {
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var engine = new AutoTestEngine([0xFFFFFFFFFFFFUL]);
        var backdoor = Convert.FromHexString("A396EFA4E24F");
        var transport = AutoTransport(MifareClassicPrngType.Weak, (_, _) => Key, backdoor: true);
        var reply = transport.Response!;
        var senCalls = 0;
        byte[] NonStaticCapture()
        {
            var payload = AutoEncryptedCapture(5);
            if (++senCalls == 2) payload[7] ^= 1;
            return payload;
        }
        transport.Response = r => r.Command switch
        {
            Command.GetDeviceCapabilities => (Status.Success, Convert.FromHexString("07DC07DD07DE07DF07D307D407D507D6")),
            Command.Mf1EncNestedAcquire when r.Data.AsSpan(0, 6).SequenceEqual(backdoor) =>
                (Status.HfTagOk, NonStaticCapture()),
            Command.Mf1EncNestedAcquire => (Status.MfErrAuth, []),
            Command.Mf1DetectNtDist => (Status.HfTagOk, [1, 2, 3, 4, 0, 0, 0x01, 0x20]),
            _ => reply(r),
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection), keyRecovery: engine)
            .RecoverAutomaticallyAsync(dump, []);

        Assert.True(result.Complete);
        Assert.Equal(KeyRecoveryOperation.Nested, Assert.Single(engine.Operations));
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Mf1DarksideAcquire);
        var dist = Assert.Single(transport.Requests, r => r.Command == Command.Mf1DetectNtDist);
        Assert.Equal(0x64, dist.Data[0]);
        Assert.Equal(0, dist.Data[1]);
        Assert.Equal(backdoor, dist.Data[2..8]);
        var nested = Assert.Single(transport.Requests, r => r.Command == Command.Mf1NestedAcquire);
        Assert.Equal(0x64, nested.Data[0]);
        Assert.Equal(0, nested.Data[1]);
        Assert.Equal(backdoor, nested.Data[2..8]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Auto_NonStaticBackdoorNestedFailure_FallsBackToDarksideAndNormalNested(bool zeroDistance)
    {
        var key0 = Convert.FromHexString("112233445566");
        var key1 = Convert.FromHexString("AABBCCDDEEFF");
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var engine = new AutoTestEngine([0x112233445566UL, 0xAABBCCDDEEFFUL]);
        var backdoor = Convert.FromHexString("A396EFA4E24F");
        var transport = AutoTransport(MifareClassicPrngType.Weak, (sector, _) => sector == 0 ? key0 : key1, backdoor: true);
        var reply = transport.Response!;
        var senCalls = 0;
        byte[] NonStaticCapture()
        {
            var payload = AutoEncryptedCapture(5);
            if (++senCalls == 2) payload[7] ^= 1;
            return payload;
        }
        transport.Response = r => r.Command switch
        {
            Command.GetDeviceCapabilities => (Status.Success, Convert.FromHexString("07DC07DD07DE07DF07D307D407D507D6")),
            Command.Mf1EncNestedAcquire when r.Data.AsSpan(0, 6).SequenceEqual(backdoor) =>
                (Status.HfTagOk, NonStaticCapture()),
            Command.Mf1EncNestedAcquire => (Status.MfErrAuth, []),
            Command.Mf1DetectNtDist when r.Data[0] == 0x64 =>
                zeroDistance ? (Status.HfTagOk, new byte[8]) : (Status.MfErrAuth, []),
            Command.Mf1DetectNtDist => (Status.HfTagOk, [1, 2, 3, 4, 0, 0, 0x01, 0x20]),
            Command.Mf1DarksideAcquire => (Status.HfTagOk, new byte[33]),
            _ => reply(r),
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var result = await new MifareKeyRecovery(client, keyRecovery: engine)
            .RecoverAutomaticallyAsync(dump, []);

        Assert.True(result.Complete);
        Assert.Single(transport.Requests, r => r.Command == Command.Mf1DarksideAcquire);
        Assert.Contains(transport.Requests, r => r.Command == Command.Mf1NestedAcquire && r.Data[0] is (byte)MfKeyType.A or (byte)MfKeyType.B);
        var session = MifareRecoverySession.For(dump, client);
        Assert.False(session.NestedUnreliable);
        Assert.Empty(session.Refused);
    }

    [Theory]
    [InlineData(DarksideResult.CantFixNt)]
    [InlineData(DarksideResult.NotSendingNack)]
    public async Task Auto_DarksideRejectionDoesNotRepeatSlowProbeAcrossEverySector(DarksideResult rejection)
    {
        var transport = AutoTransport(MifareClassicPrngType.Weak, (_, _) => Key);
        var reply = transport.Response!;
        transport.Response = r => r.Command switch
        {
            Command.GetDeviceCapabilities => (Status.Success, Convert.FromHexString("07DC07D407D507D6")),
            Command.Mf1DarksideAcquire => (Status.HfTagOk, [(byte)rejection]),
            _ => reply(r),
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        Assert.True((await new MifareKeyRecovery(new ChameleonClient(connection)).RecoverAutomaticallyAsync(dump, [Key])).Complete);
        Assert.Single(transport.Requests, r => r.Command == Command.Mf1DarksideAcquire);
    }

    [Fact]
    public async Task Auto_StaticEncryptedGlobalReuseCanCompleteWithoutIndividualChecks()
    {
        var recovered = Convert.FromHexString("112233445566");
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var engine = new AutoTestEngine([0x112233445566UL]);
        var hardnested = new HardnestedEngine();
        var transport = AutoTransport(MifareClassicPrngType.Hard, (_, _) => recovered, backdoor: true);
        var reply = transport.Response!;
        transport.Response = r => r.Command switch
        {
            Command.Mf1EncNestedAcquire => (Status.HfTagOk, AutoEncryptedCapture(5)),
            Command.Mf1CheckKeysOnBlock => (Status.HfTagOk, new byte[] { 1 }.Concat(recovered).ToArray()),
            _ => reply(r),
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection), hardnested, keyRecovery: engine)
            .RecoverAutomaticallyAsync(dump, []);

        Assert.True(result.Complete);
        Assert.Equal(0, hardnested.Calls);
        Assert.Equal(20, engine.Calls); // Prepare every path, then finish in the global reuse pass.
        Assert.Equal(2, transport.Requests.Count(r => r.Command == Command.Mf1CheckKeysOfSectors));
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Mf1CheckKeysOnBlock);
        Assert.All(dump.KeyA.Concat(dump.KeyB), key => Assert.Equal(recovered, key));
    }

    [Theory]
    [InlineData(MifareClassicPrngType.Weak)]
    [InlineData(MifareClassicPrngType.Static)]
    [InlineData(MifareClassicPrngType.Hard)]
    public async Task Auto_StaticEncryptedWithoutSeedPrecedesDictionaryRegardlessOfPrng(MifareClassicPrngType prng)
    {
        var first = Convert.FromHexString("112233445566");
        var second = Convert.FromHexString("665544332211");
        byte[] CardKey(int sector, MfKeyType _) => sector switch { 4 => Key, < 2 => first, _ => second };
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var engine = new AutoTestEngine([0x112233445566UL, 0x665544332211UL, 0xFFFFFFFFFFFFUL]);
        var transport = AutoTransport(prng, CardKey, backdoor: true);
        var reply = transport.Response!;
        transport.Response = r => r.Command switch
        {
            Command.Mf1EncNestedAcquire => (Status.HfTagOk, AutoEncryptedCapture(5)),
            Command.Mf1CheckKeysOnBlock => (Status.HfTagOk,
                Enumerable.Range(0, r.Data[2]).Any(i => r.Data.AsSpan(3 + i * 6, 6).SequenceEqual(
                    CardKey(MifareClassic.SectorOfBlock(r.Data[0]), (MfKeyType)r.Data[1])))
                    ? new byte[] { 1 }.Concat(CardKey(MifareClassic.SectorOfBlock(r.Data[0]), (MfKeyType)r.Data[1])).ToArray()
                    : [0, 0, 0, 0, 0, 0, 0]),
            _ => reply(r),
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        // A working factory key heads a large dictionary. It must not delay SEN
        // when there is no confirmed seed yet.
        var result = await new MifareKeyRecovery(new ChameleonClient(connection), new HardnestedEngine(), keyRecovery: engine)
            .RecoverAutomaticallyAsync(dump, new[] { Key }.Concat(DistinctKeys(200)).ToArray());

        Assert.True(result.Complete);
        Assert.Equal(2, transport.Requests.Count(r => r.Command == Command.Mf1EncNestedAcquire));
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Mf1DetectPrng);
        var capture = transport.Requests.FindIndex(r => r.Command == Command.Mf1EncNestedAcquire);
        var beforeCapture = transport.Requests.Take(capture).Where(r =>
            r.Command is Command.Mf1CheckKeysOfSectors or Command.Mf1AuthOneKeyBlock or Command.Mf1CheckKeysOnBlock);
        Assert.Empty(beforeCapture);
        Assert.All(engine.Operations, op => Assert.True(op is KeyRecoveryOperation.StaticEncryptedNested
            or KeyRecoveryOperation.FilterStaticEncrypted or KeyRecoveryOperation.MatchStaticEncrypted or KeyRecoveryOperation.OrderStaticEncrypted));
        Assert.DoesNotContain(transport.Requests, r => r.Command is Command.Mf1NestedAcquire
            or Command.Mf1StaticNestedAcquire or Command.Mf1HardnestedAcquire or Command.Mf1DarksideAcquire);
        for (var s = 0; s < dump.SectorCount; s++)
        {
            Assert.Equal(CardKey(s, MfKeyType.A), dump.KeyA[s]);
            Assert.Equal(CardKey(s, MfKeyType.B), dump.KeyB[s]);
        }
    }

    [Fact]
    public async Task Auto_UnstableStaticEncryptedFallsBackToWorkingDictionary()
    {
        var captures = 0;
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var engine = new AutoTestEngine([]);
        var transport = AutoTransport(MifareClassicPrngType.Weak, (_, _) => Key, backdoor: true);
        var reply = transport.Response!;
        transport.Response = r =>
        {
            if (r.Command != Command.Mf1EncNestedAcquire) return reply(r);
            var payload = AutoEncryptedCapture(5);
            if (++captures == 2) payload[7] ^= 1;
            return (Status.HfTagOk, payload);
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection), keyRecovery: engine)
            .RecoverAutomaticallyAsync(dump, [Key]);

        Assert.True(result.Complete);
        Assert.Equal(2, captures);
        Assert.Equal(0, engine.Calls);
        Assert.True(transport.Requests.FindLastIndex(r => r.Command == Command.Mf1EncNestedAcquire)
            < transport.Requests.FindIndex(r => r.Command == Command.Mf1CheckKeysOfSectors));
    }

    [Fact]
    public async Task Auto_CancelingStaticEncryptedProbeNeverStartsDictionaryAndDrainsReply()
    {
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        var engine = new AutoTestEngine([]);
        using var stop = new CancellationTokenSource();
        var transport = AutoTransport(MifareClassicPrngType.Hard, (_, _) => null, backdoor: true);
        var reply = transport.Response!;
        transport.Response = r => r.Command == Command.Mf1EncNestedAcquire
            ? (Status.HfTagOk, AutoEncryptedCapture(5)) : reply(r);
        transport.OnRequest = r => { if (r.Command == Command.Mf1EncNestedAcquire) stop.Cancel(); };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new MifareKeyRecovery(client, keyRecovery: engine)
            .RecoverAutomaticallyAsync(dump, DistinctKeys(200), ct: stop.Token));
        await client.SetDeviceModeAsync(DeviceMode.Tag);

        Assert.Single(transport.Requests, r => r.Command == Command.Mf1EncNestedAcquire);
        Assert.DoesNotContain(transport.Requests, r => r.Command is Command.Mf1CheckKeysOfSectors or Command.Mf1AuthOneKeyBlock);
        Assert.Equal(0, engine.Calls);
    }

    [Fact]
    public async Task Auto_FailedNestedFallsBackToDictionaryWithoutLosingExistingData()
    {
        var recovered = Convert.FromHexString("112233445566");
        var dump = KnownCard();
        dump.KeyB[4] = null;
        var block = new byte[16];
        block[0] = 123;
        dump.SetBlock(0, block);
        var transport = AutoTransport(MifareClassicPrngType.Weak, (s, type) => s == 4 && type == MfKeyType.B ? recovered : Key);
        var engine = new AutoTestEngine([]);
        var known = new KnownCardKeys(new MemoryKeyValueStore());
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection), knownKeys: known, keyRecovery: engine)
            .RecoverAutomaticallyAsync(dump, [recovered]);

        Assert.True(result.Complete);
        Assert.Equal(2, engine.Calls); // One bounded retry with fresh calibration, then dictionary fallback.
        Assert.Equal(recovered, dump.KeyB[4]);
        Assert.Equal(block, dump.GetBlock(0));
        Assert.Contains(known.ForUid(dump.Uid), key => key.SequenceEqual(recovered));
    }

    [Fact]
    public async Task Auto_MissingFirmwareCommandsDoNotRunUnsupportedAttacks()
    {
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        dump.KeyA[0] = Key;
        var transport = AutoTransport(MifareClassicPrngType.Weak, (_, _) => new byte[6]);
        var reply = transport.Response!;
        transport.Response = r => r.Command == Command.GetDeviceCapabilities
            ? (Status.Success, Convert.FromHexString("07DC")) : reply(r);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection)).RecoverAutomaticallyAsync(dump, [new byte[6]]);

        Assert.True(result.Complete);
        Assert.DoesNotContain(transport.Requests, IsAttack);
    }

    [Fact]
    public async Task Auto_UnavailableHardnestedExplainsPartialResult()
    {
        var dump = KnownCard();
        dump.KeyB[4] = null;
        var transport = AutoTransport(MifareClassicPrngType.Hard, (_, _) => null);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new MifareKeyRecovery(new ChameleonClient(connection)).RecoverAutomaticallyAsync(dump, []);

        Assert.False(result.Complete);
        Assert.Equal(1, result.MissingKeys);
        Assert.Contains(Strings.Recovery_HardnestedUnavailable, result.Message);
        Assert.Contains(Strings.Recovery_HardnestedUnavailable, result.Summary);
        Assert.All(dump.KeyA, key => Assert.Equal(Key, key));
        Assert.DoesNotContain(transport.Requests, IsAttack);
    }

    [Fact]
    public async Task Auto_WithAsyncOnlySqliteAndSenBackdoor_DoesNotBlockSynchronously()
    {
        var kv = new MemoryKeyValueStore();
        await using var innerConn = new NativeSqliteConnectionFactory().Create(kv);
        await using var store = new LibraryStore(kv, new AsyncOnlySqliteConnection(innerConn));
        var known = new KnownCardKeys(store, ensureReadySync: false);

        var recovered = Convert.FromHexString("112233445566");
        var dump = new MifareDump(MifareClassicType.Mini, [1, 2, 3, 4]);
        await store.OpenAndMigrateAsync();
        await known.RememberPositionAsync(dump.Uid, 0, MfKeyType.A, Key);

        var transport = AutoTransport(MifareClassicPrngType.Hard,
            (s, kt) => s == 0 && kt == MfKeyType.A ? Key : recovered, backdoor: true);
        var baseResponse = transport.Response!;
        transport.Response = r => r.Command == Command.Mf1EncNestedAcquire
            ? (Status.HfTagOk, EncryptedCapture(5))
            : baseResponse(r);
        var engine = new AutoSenTestEngine();

        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();

        var previousCtx = SynchronizationContext.Current;
        var ctx = new NoSyncWaitSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(ctx);
        try
        {
            var result = await new MifareKeyRecovery(new ChameleonClient(connection), knownKeys: known, keyRecovery: engine)
                .RecoverAutomaticallyAsync(dump, [Key]);

            Assert.True(result.Complete);
            Assert.Equal(Key, dump.KeyA[0]);
            Assert.Equal(recovered, dump.KeyB[0]);
            Assert.Contains(await known.ForUidAsync(dump.Uid), key => key.SequenceEqual(recovered));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousCtx);
        }
    }

    private static bool IsAttack(ChameleonFrame r) => r.Command is Command.Mf1NestedAcquire
        or Command.Mf1StaticNestedAcquire or Command.Mf1HardnestedAcquire or Command.Mf1EncNestedAcquire or Command.Mf1DarksideAcquire;

    private static CardTransport AutoTransport(MifareClassicPrngType prng,
        Func<int, MfKeyType, byte[]?> keyFor, bool backdoor = false) => new()
    {
        Prng = prng,
        Response = r => r.Command switch
        {
            Command.GetDeviceCapabilities => (Status.Success,
                Convert.FromHexString(backdoor ? "07DC07DD07DE07DF07D307D507D6" : "07DC07DD07D307D507D6")),
            Command.Mf1CheckKeysOfSectors => (Status.HfTagOk, BatchKeyResponse(r, keyFor)),
            Command.Mf1CheckKeysOnBlock => keyFor(MifareClassic.SectorOfBlock(r.Data[0]), (MfKeyType)r.Data[1]) is { } found
                && Enumerable.Range(0, r.Data[2]).Any(i => r.Data.AsSpan(3 + i * 6, 6).SequenceEqual(found))
                    ? (Status.HfTagOk, new byte[] { 1 }.Concat(found).ToArray())
                    : (Status.MfErrAuth, new byte[7]),
            Command.Mf1AuthOneKeyBlock => (keyFor(MifareClassic.SectorOfBlock(r.Data[1]), (MfKeyType)r.Data[0]) is { } key
                && key.AsSpan().SequenceEqual(r.Data.AsSpan(2)) ? Status.HfTagOk : Status.MfErrAuth, []),
            Command.Mf1NestedAcquire => (Status.HfTagOk, new byte[18]),
            _ => null,
        },
    };

    private sealed class AutoTestEngine(IReadOnlyList<ulong> result) : IKeyRecoveryEngine
    {
        public int Calls { get; private set; }
        public List<KeyRecoveryOperation> Operations { get; } = [];
        public Task<IReadOnlyList<ulong>> RecoverAsync(KeyRecoveryRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls++;
            Operations.Add(request.Operation);
            if (request.Operation == KeyRecoveryOperation.MatchStaticEncrypted)
                return Task.FromResult(ManagedKeyRecoveryEngine.Execute(request, ct));
            return Task.FromResult(result);
        }
    }

    private sealed class AutoSenTestEngine : IKeyRecoveryEngine
    {
        public Task<IReadOnlyList<ulong>> RecoverAsync(KeyRecoveryRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<ulong> keys = request.Operation switch
            {
                KeyRecoveryOperation.StaticEncryptedNested => [0x112233445566UL],
                KeyRecoveryOperation.FilterStaticEncrypted => [],
                KeyRecoveryOperation.OrderStaticEncrypted => request.Keys,
                KeyRecoveryOperation.MatchStaticEncrypted => ManagedKeyRecoveryEngine.Execute(request, ct),
                _ => throw new InvalidOperationException("Unexpected recovery operation."),
            };
            return Task.FromResult(keys);
        }
    }

    private sealed class NoSyncWaitSynchronizationContext : SynchronizationContext
    {
        public NoSyncWaitSynchronizationContext() => SetWaitNotificationRequired();

        public override void Post(SendOrPostCallback d, object? state) =>
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var prev = Current;
                SetSynchronizationContext(this);
                try { d(state); }
                finally { SetSynchronizationContext(prev); }
            });

        public override int Wait(IntPtr[] waitHandles, bool waitAll, int millisecondsTimeout) =>
            throw new PlatformNotSupportedException("Arg_PlatformNotSupported");
    }

    private sealed class AsyncOnlySqliteConnection(ISqliteConnection inner) : ISqliteConnection
    {
        public bool IsInMemory => inner.IsInMemory;

        private static async Task DelayAsync(CancellationToken ct) =>
            await Task.Delay(10, ct).ConfigureAwait(false);

        public async Task OpenAsync(string locale, CancellationToken ct = default)
        {
            await DelayAsync(ct).ConfigureAwait(false);
            await inner.OpenAsync(locale, ct).ConfigureAwait(false);
        }

        public async Task SetLocaleAsync(string locale, CancellationToken ct = default)
        {
            await DelayAsync(ct).ConfigureAwait(false);
            await inner.SetLocaleAsync(locale, ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<SqliteRow>> QueryAsync(string sql, IReadOnlyList<SqliteParam>? parameters = null, CancellationToken ct = default)
        {
            await DelayAsync(ct).ConfigureAwait(false);
            return await inner.QueryAsync(sql, parameters, ct).ConfigureAwait(false);
        }

        public async Task<int> ExecuteAsync(string sql, IReadOnlyList<SqliteParam>? parameters = null, CancellationToken ct = default)
        {
            await DelayAsync(ct).ConfigureAwait(false);
            return await inner.ExecuteAsync(sql, parameters, ct).ConfigureAwait(false);
        }

        public async Task ExecuteBatchAsync(IReadOnlyList<SqliteStatement> statements, bool transactional = true, CancellationToken ct = default)
        {
            await DelayAsync(ct).ConfigureAwait(false);
            await inner.ExecuteBatchAsync(statements, transactional, ct).ConfigureAwait(false);
        }

        public async Task BulkInsertCardsAsync(string cardsTable, string payloadsTable, IReadOnlyList<CardBulkInsertRow> rows, CancellationToken ct = default)
        {
            await DelayAsync(ct).ConfigureAwait(false);
            await inner.BulkInsertCardsAsync(cardsTable, payloadsTable, rows, ct).ConfigureAwait(false);
        }

        public async Task BulkInsertDictionaryKeysAsync(string keysTable, string dictionaryId, int startPosition, IReadOnlyList<byte[]> keys, CancellationToken ct = default)
        {
            await DelayAsync(ct).ConfigureAwait(false);
            await inner.BulkInsertDictionaryKeysAsync(keysTable, dictionaryId, startPosition, keys, ct).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
