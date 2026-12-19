using System;
using System.IO;
using ChameLab.Models;
using ChameLab.Protocol;
using Xunit;

namespace ChameLab.Tests;

public class HfCompactCodecTests
{
    [Fact]
    public void SharedFirmwareVectorsMatchExactly()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Reference", "hf_compact_v1.txt"));
        Assert.Equal(15, lines.Length);
        foreach (var line in lines)
        {
            var parts = line.Split(' ');
            var type = (TagSpecificType)ushort.Parse(parts[0]);
            var payload = HfCompactCodec.MemorySize(type) > 0 ? HfCompactCodec.DefaultMemory(type)
                : (ushort)type == 3000 ? new byte[1] : new byte[54];
            var card = new HfCompactCard(type, [222, 173, 190, 239], [4, 0], 8, [],
                (ushort)type < 1100 ? [0, 32, 0, 0] : [0, 0, 0, 0], [1, 2, 3, 4], payload);
            var encoded = HfCompactCodec.Encode(card);
            Assert.Equal(parts[1], Convert.ToHexString(encoded));
            CheckRoundtrip(card);
            for (var n = 0; n < encoded.Length; n++)
            {
                var truncated = encoded[..n];
                Assert.Throws<InvalidDataException>(() => HfCompactCodec.Decode(truncated));
            }
            if ((ushort)type >= 3000) continue;
            for (var i = 0; i < payload.Length; i += 16) payload[i] ^= 165;
            CheckRoundtrip(card);
            payload.AsSpan().Fill(127);
            CheckRoundtrip(card with { Ats = new byte[255] });
        }
    }

    [Fact]
    public void ClassicBlockZeroUsesDedicatedFlag()
    {
        var type = (TagSpecificType)1001;
        var memory = HfCompactCodec.DefaultMemory(type);
        memory[0] = 4;
        var card = new HfCompactCard(type, [4, 1, 2, 3], [4, 0], 8, [], [0, 32, 0, 0], [1, 2, 3, 4], memory);
        var encoded = HfCompactCodec.Encode(card);
        Assert.Equal(1, encoded[4]);
        Assert.Equal(60, HfCompactCodec.EstimateFlashBytes(card));
        CheckRoundtrip(card);
        encoded[29] = 1;
        Assert.Throws<InvalidDataException>(() => HfCompactCodec.Decode(encoded));
    }

    private static void CheckRoundtrip(HfCompactCard card)
    {
        var encoded = HfCompactCodec.Encode(card);
        var decoded = HfCompactCodec.Decode(encoded);
        Assert.Equal(card.Type, decoded.Type);
        Assert.Equal(card.Uid, decoded.Uid);
        Assert.Equal(card.Atqa, decoded.Atqa);
        Assert.Equal(card.Sak, decoded.Sak);
        Assert.Equal(card.Ats, decoded.Ats);
        Assert.Equal(card.Payload, decoded.Payload);
        Assert.Equal(encoded, HfCompactCodec.Encode(decoded));
        Assert.Equal(12 + ((encoded.Length + 3) & ~3), HfCompactCodec.EstimateFlashBytes(card));
    }
}
