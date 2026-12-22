using System;
using System.Linq;
using ChameLab.Models;
using ChameLab.Protocol;
using Xunit;

namespace ChameLab.Tests;

public class ParadoxFrameTests
{
    [Theory]
    [InlineData(96, 40426, "0F55555695596A6A9999A59A")]
    [InlineData(8, 36619, "0F55555559595AA559A5566A")]
    public void MatchesProxmarkFrames(int facility, int card, string hex)
    {
        var frame = Convert.FromHexString(hex);
        Assert.Equal(frame, ParadoxFrame.Encode((byte)facility, (ushort)card));
        Assert.True(ParadoxFrame.TryDecode(frame, out var decodedFacility, out var decodedCard));
        Assert.Equal(facility, decodedFacility);
        Assert.Equal(card, decodedCard);
        Assert.Equal(ParadoxFrame.Length, TagSpecificType.Paradox.LfIdLength());
        Assert.True(TagSpecificType.Paradox.CanWriteToTag());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SniffMatcherRecognizesRepeatedFrames(bool inverted)
    {
        var frame = ParadoxFrame.Encode(8, 36619);
        var bits = Enumerable.Range(0, 192).Select(i =>
            (byte)(((frame[(i % 96) / 8] >> (7 - i % 8)) & 1) ^ (inverted ? 1 : 0))).ToArray();
        var match = Assert.Single(LfProtocolMatcher.MatchAll(bits, LfDemodulatorKind.Fsk2a),
            result => result.Protocol == "Paradox");
        Assert.Equal(96, match.FrameBitCount);
        Assert.Equal(Convert.ToHexString(frame), match.Hex);
        Assert.Equal(LfMatchConfidence.Confirmed, match.Confidence);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(255, 65535)]
    public void RoundTripsCredentialLimits(int facility, int card)
    {
        var frame = ParadoxFrame.Encode((byte)facility, (ushort)card);
        Assert.True(ParadoxFrame.TryDecode(frame, out var decodedFacility, out var decodedCard));
        Assert.Equal(facility, decodedFacility);
        Assert.Equal(card, decodedCard);
        frame[10] ^= 3; // change one Manchester pair, preserving framing
        Assert.False(ParadoxFrame.TryDecode(frame, out _, out _));
    }
}
