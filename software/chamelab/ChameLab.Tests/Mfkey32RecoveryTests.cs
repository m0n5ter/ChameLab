using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Crypto;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Tests;

public class Mfkey32RecoveryTests
{
    // First pair generated with the original C Crypto1 implementation.
    private static DetectionLog First => new(3, MfKeyType.A, false,
        Convert.FromHexString("12345678"), Convert.FromHexString("87654321"),
        Convert.FromHexString("E6B99E33"), Convert.FromHexString("3748C47B"));

    [Theory]
    [InlineData("uid")]
    [InlineData("block")]
    [InlineData("keytype")]
    [InlineData("nested")]
    [InlineData("short-nt")]
    [InlineData("long-nr")]
    [InlineData("empty-ar")]
    [InlineData("short-uid")]
    public void UnrelatedOrMalformedRecords_AreRejected(string mismatch)
    {
        var a = First;
        var b = mismatch switch
        {
            "uid" => a with { Uid = Convert.FromHexString("23456789") },
            "block" => a with { Block = 7 },
            "keytype" => a with { KeyType = MfKeyType.B },
            "nested" => a with { IsNested = true },
            "short-nt" => a with { Nt = new byte[3] },
            "long-nr" => a with { Nr = new byte[5] },
            "empty-ar" => a with { Ar = Array.Empty<byte>() },
            "short-uid" => a with { Uid = new byte[3] },
            _ => throw new ArgumentException(mismatch),
        };
        if (mismatch == "short-uid") a = a with { Uid = b.Uid };

        Assert.Null(Mfkey32Recovery.Recover(a, b));
        Assert.Null(Mfkey32Recovery.Recover(b, a));
    }

    [Theory]
    [InlineData("04010212345678")]
    [InlineData("04010203040512345678")]
    public void LongUid_UsesLastCascadeLevel(string uidHex)
    {
        var uid = Convert.FromHexString(uidHex);
        var a = First with { Uid = uid };
        var b = a with { Nr = Convert.FromHexString("5C62D730"), Ar = Convert.FromHexString("55F2311D") };
        Assert.Equal(0UL, Mfkey32Recovery.Recover(a, b));
    }

    [Fact]
    public void RecoveryObservesCancellationDuringSearch()
    {
        var a = First with
        {
            Uid = Convert.FromHexString("DFB01561"), Nt = Convert.FromHexString("6577EB9F"),
            Nr = Convert.FromHexString("3C61AF9A"), Ar = Convert.FromHexString("54C2FBBE"),
        };
        var b = a with
        {
            Nt = Convert.FromHexString("13978D2C"), Nr = Convert.FromHexString("F3CCB971"),
            Ar = Convert.FromHexString("F4B6736B"),
        };
        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(20));

        Assert.Throws<OperationCanceledException>(() => Mfkey32Recovery.Recover(a, b, cts.Token));
    }

    [Fact]
    public void RepeatedSameTranscript_IsNotIndependentEvidence()
    {
        Assert.Null(Mfkey32Recovery.Recover(First, First));
    }

    [Fact]
    public void AmbiguousRecoveryUnderLoad_ReturnsNullInsteadOfThrowing()
    {
        // The validation pipeline stops its workers on a second valid key; under load the producing thread
        // used to throw OperationCanceledException (Crapto1Sharp 2.0.0). Many ambiguous recoveries at once make
        // that race likely.
        var results = new ulong?[16];
        System.Threading.Tasks.Parallel.For(0, results.Length,
            new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 8 },
            i => results[i] = Mfkey32Recovery.Recover(First, First));
        Assert.All(results, Assert.Null);
    }

    [Fact]
    public void ZeroRollbackAndKeyTransform_MatchSequentialRollback()
    {
        var rng = new Random(0x13572468);
        for (var i = 0; i < 256; i++)
        {
            var s = new Crypto1State((uint)rng.Next() & 0xffffffu, (uint)rng.Next() & 0xffffffu);
            var nr = (uint)rng.Next();
            var uidXorNt = (uint)rng.Next();

            var reference = s;
            reference.LfsrRollbackWord();
            reference.LfsrRollbackWord(nr, true);
            reference.LfsrRollbackWord(uidXorNt);

            var fast = NestedKeyTransform.RollbackZeroWord(s);
            fast.LfsrRollbackWord(nr, true);
            var key = NestedKeyTransform.GetKey(fast, NestedKeyTransform.GetInputContribution(uidXorNt));

            Assert.Equal(reference.Lfsr, key);
        }
    }

    [Fact]
    public async Task RecoverAllAsync_TraceWithManyUnpairedNonces_RecoversAllKeys()
    {
        var logs = ParseTrace("""
            Block 1 A UID=6F16120D NT=7A8AF87D NR=7B9A82FD AR=5679491F
            Block 1 A UID=6F16120D NT=A7CA0FBF NR=E968CED2 AR=08AFCC83
            Block 1 A UID=6F16120D NT=D5CA6C07 NR=4FE10563 AR=CEA74FE8
            Block 1 A UID=6F16120D NT=616E460B NR=5743C3EE AR=E0F850CE
            Block 1 A UID=6F16120D NT=A5C09DE6 NR=5D3BBBCA AR=5FBC3FBB
            Block 1 A UID=6F16120D NT=DDCC1778 NR=5ADB033F AR=119370C7
            Block 1 A UID=6F16120D NT=D0EA688A NR=F50AB057 AR=646FD4E2
            Block 1 A UID=6F16120D NT=EC5DC58B NR=0D695919 AR=36BD657D
            Block 0 A UID=6F16120D NT=12ECF4ED NR=A03C1752 AR=217088CB
            Block 0 A UID=6F16120D NT=580CA716 NR=31FFEA24 AR=700DCE76
            Block 0 A UID=6F16120D NT=6F495200 NR=1A952F81 AR=50BFB4BF
            Block 0 A UID=6F16120D NT=4E30D6CB NR=3F8E1FFE AR=C4714ECA
            Block 0 A UID=6F16120D NT=07FEB629 NR=852CE73E AR=CF591900
            Block 0 A UID=6F16120D NT=A0278143 NR=21B6AA96 AR=DD9AE5DF
            Block 0 A UID=6F16120D NT=0DD1E7E1 NR=0F76BDC9 AR=607E31B8
            Block 0 A UID=6F16120D NT=AD4A0623 NR=066BB575 AR=9CF55341
            Block 0 A UID=6F16120D NT=BFF67282 NR=1D69284A AR=E2A9DBA4
            Block 0 A UID=6F16120D NT=B38EBCD8 NR=B2997AB6 AR=F8A54D5C
            Block 0 A UID=6F16120D NT=419B2312 NR=5A42ED63 AR=6EA07145
            Block 0 A UID=6F16120D NT=7EA4CD14 NR=772E0009 AR=1A4200E6
            Block 0 A UID=6F16120D NT=C17B97F1 NR=BB031ADA AR=91BDAF1A
            Block 0 A UID=6F16120D NT=4C34741E NR=9684C6CB AR=E3C91A46
            Block 0 A UID=6F16120D NT=D43AEDBA NR=79F2CE63 AR=DE3E65EE
            Block 0 A UID=6F16120D NT=DCE686B4 NR=C057BBB0 AR=38328435
            Block 0 A UID=6F16120D NT=93B2F165 NR=100EE72F AR=A9DCD4E2
            Block 0 A UID=6F16120D NT=1C132015 NR=85AE57FA AR=1D405B20
            Block 0 A UID=6F16120D NT=65DA6349 NR=91A72BA7 AR=23B04E19
            Block 0 A UID=6F16120D NT=5C30C2EB NR=8B8A61FA AR=D52FF984
            Block 0 A UID=6F16120D NT=14EBEB33 NR=289A4746 AR=2ED9B51D
            Block 0 A UID=6F16120D NT=F300D6F0 NR=0D685271 AR=5555B7E4
            Block 0 A UID=6F16120D NT=7F0DE4AF NR=CA7539F9 AR=749050A3
            Block 0 A UID=6F16120D NT=CCFDE89A NR=F7AE4296 AR=D63F204F
            Block 0 A UID=6F16120D NT=D86B0B87 NR=1A44DDC5 AR=F03C9249
            Block 0 A UID=6F16120D NT=10324649 NR=D3EDB5A0 AR=DE89B52B
            Block 0 A UID=6F16120D NT=7518A5D5 NR=8CED2649 AR=67C04870
            Block 0 A UID=6F16120D NT=D5B4DCEA NR=36A3DE03 AR=E28AD2E9
            Block 0 A UID=6F16120D NT=66BA6086 NR=8C80B075 AR=93E0916B
            Block 0 A UID=6F16120D NT=07ABFE21 NR=BC9F3F33 AR=37C69694
            Block 0 A UID=6F16120D NT=B1C42EDB NR=39963DCE AR=9EBECD72
            Block 0 A UID=6F16120D NT=59588637 NR=9953786D AR=D15943DE
            Block 0 A UID=6F16120D NT=2BC5ED62 NR=9571F459 AR=8EF867A7
            Block 0 A UID=6F16120D NT=1C155092 NR=826754B7 AR=8823D115
            Block 0 A UID=6F16120D NT=1CC0182E NR=B6E39EBE AR=01C6CEB8
            Block 0 A UID=6F16120D NT=2DA90A03 NR=EBC4C64C AR=7FAF2E3D
            Block 0 A UID=6F16120D NT=B1EB763B NR=5021D94B AR=A547590E
            Block 0 A UID=6F16120D NT=1E83A267 NR=93FE613C AR=39B70D2D
            Block 0 A UID=6F16120D NT=83C99F3C NR=9CB0F52D AR=2F25F07F
            Block 0 A UID=6F16120D NT=CF6D6B80 NR=2E08CDC3 AR=633D7D75
            Block 0 A UID=6F16120D NT=7F6C8C99 NR=045256B4 AR=C32EDE82
            Block 0 A UID=6F16120D NT=12F8D4FE NR=DDE05E82 AR=1DB3754F
            Block 0 A UID=6F16120D NT=4D51BD45 NR=066F0E2B AR=F3F624B7
            Block 0 A UID=6F16120D NT=481EE172 NR=522AC26B AR=3E74F40C
            Block 0 A UID=6F16120D NT=923398F8 NR=AB631EE8 AR=4507722F
            Block 0 A UID=6F16120D NT=69F68D5A NR=7F832976 AR=FF503773
            Block 0 A UID=6F16120D NT=ABBD9928 NR=3087BFA7 AR=70A1B194
            Block 0 A UID=6F16120D NT=E866B8B0 NR=CBD52B5C AR=CD57DE5A
            Block 0 A UID=6F16120D NT=042F5D28 NR=BAADCCE5 AR=64E075EA
            """);

        var streamed = new List<(int Block, string Key)>();
        var found = await Mfkey32Recovery.RecoverAllAsync(
            logs,
            new ManagedKeyRecoveryEngine(),
            CancellationToken.None,
            attempted: null,
            item => streamed.Add((item.Log.Block, $"{item.Key:X12}")));

        var expected = new[]
        {
            (0, "000102030405"),
            (0, "000102030450"),
            (0, "B7B8B9BABBBC"),
            (0, "B7B8B9BABBE9"),
            (1, "660E3B2F3956"),
            (1, "E98522F21087"),
        };
        var actual = found.Select(x => (x.Log.Block, $"{x.Key:X12}"))
            .OrderBy(x => x.Block).ThenBy(x => x.Item2, StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, actual);
        Assert.Equal(expected, streamed.OrderBy(x => x.Block).ThenBy(x => x.Key, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task RecoverAllAsync_IncrementalState_PairsNewRecordWithPriorSnapshot()
    {
        var logs = ParseTrace("""
            Block 1 A UID=6F16120D NT=7A8AF87D NR=7B9A82FD AR=5679491F
            Block 1 A UID=6F16120D NT=A7CA0FBF NR=E968CED2 AR=08AFCC83
            Block 1 A UID=6F16120D NT=D5CA6C07 NR=4FE10563 AR=CEA74FE8
            Block 1 A UID=6F16120D NT=616E460B NR=5743C3EE AR=E0F850CE
            Block 1 A UID=6F16120D NT=A5C09DE6 NR=5D3BBBCA AR=5FBC3FBB
            Block 1 A UID=6F16120D NT=DDCC1778 NR=5ADB033F AR=119370C7
            Block 1 A UID=6F16120D NT=D0EA688A NR=F50AB057 AR=646FD4E2
            Block 1 A UID=6F16120D NT=EC5DC58B NR=0D695919 AR=36BD657D
            """);

        var engine = new ManagedKeyRecoveryEngine();
        var state = new Mfkey32IncrementalState();

        var firstBatch = await Mfkey32Recovery.RecoverAllAsync(
            logs.Take(4).ToArray(), engine, CancellationToken.None, null, null, state);
        var secondBatch = await Mfkey32Recovery.RecoverAllAsync(
            logs, engine, CancellationToken.None, null, null, state);

        var allKeys = firstBatch.Concat(secondBatch)
            .Select(x => $"{x.Key:X12}")
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(new[] { "660E3B2F3956", "E98522F21087" }, allKeys);
    }

    private static DetectionLog[] ParseTrace(string trace) => trace
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(line =>
        {
            var parts = line.Split(' ');
            return new DetectionLog(
                int.Parse(parts[1]),
                parts[2] == "A" ? MfKeyType.A : MfKeyType.B,
                false,
                Convert.FromHexString(parts[3][4..]),
                Convert.FromHexString(parts[4][3..]),
                Convert.FromHexString(parts[5][3..]),
                Convert.FromHexString(parts[6][3..]));
        })
        .ToArray();
}
