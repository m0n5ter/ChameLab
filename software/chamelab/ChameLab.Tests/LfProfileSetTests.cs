using System;
using System.Linq;
using ChameLab.Models;
using ChameLab.Protocol;
using Xunit;

namespace ChameLab.Tests;

public sealed class LfProfileSetTests
{
    [Fact]
    public void VersionedRecordRoundTripsEightMixedCardsAndTheirProfiles()
    {
        var cards = new[]
        {
            Card(TagSpecificType.Em410x, "0102030405", LfEmulationProfile.KHz134_83),
            Card(TagSpecificType.Em410xElectra, "0102030405060708090A0B0C0D", LfEmulationProfile.KHz120),
            Card(TagSpecificType.HidProx, "0102030405060708090A0B0C0D", LfEmulationProfile.KHz122),
            Card(TagSpecificType.IoProx, "0102030405060708090A0B0C0D0E0F10", LfEmulationProfile.KHz124),
            Card(TagSpecificType.FarpointePyramid, "000102030405060708090A0B0C0D0E0F", LfEmulationProfile.KHz125),
            Card(TagSpecificType.Viking, "01020304", LfEmulationProfile.KHz126),
            Card(TagSpecificType.Pac, "0102030405060708", LfEmulationProfile.KHz128),
            Card(TagSpecificType.Idteck, "0102030405060708", LfEmulationProfile.KHz130),
        };
        var expected = new LfProfileSet(cards);
        var encoded = expected.Encode();
        var decoded = LfProfileSet.Decode(encoded);
        Assert.Equal(LfProfileSet.RecordSize, encoded.Length);
        Assert.True(expected.SameAs(decoded));
        Assert.Equal(LfEmulationProfile.KHz134_83, decoded.Cards[0].Profile);
        Assert.Equal(LfEmulationProfile.KHz120, decoded.Cards[1].Profile);
    }

    [Fact]
    public void EmptyAndStandardSetsRoundTrip()
    {
        Assert.Empty(LfProfileSet.Decode(LfProfileSet.Empty.Encode()).Cards);
        var standard = new LfProfileSet([Card(TagSpecificType.Em410x, "0000000000", LfEmulationProfile.Standard)]);
        Assert.True(standard.SameAs(LfProfileSet.Decode(standard.Encode())));
    }

    [Fact]
    public void RejectsCorruptRecordsAndUnsupportedProtocolTypesAreStillRepresentable()
    {
        var electra = new LfProfileSet([Card(TagSpecificType.Em410xElectra,
            "0102030405060708090A0B0C0D", LfEmulationProfile.KHz134_83)]);
        var corrupt = electra.Encode();
        corrupt[^1] ^= 0x80;
        Assert.Throws<ArgumentException>(() => LfProfileSet.Decode(corrupt));
        Assert.True(electra.IsValid); // storage support is independent of modulation support
    }

    [Fact]
    public void ProfileFollowsCardIdentityWhenOrderChanges()
    {
        var first = Card(TagSpecificType.Em410x, "0102030405", LfEmulationProfile.KHz134_83);
        var second = Card(TagSpecificType.HidProx, "0102030405060708090A0B0C0D", LfEmulationProfile.KHz122);
        var original = new LfProfileSet([first, second]);
        var reordered = new LfProfileSet([second, first]);
        Assert.False(original.SameIdentitiesInOrder(reordered));
        Assert.Equal(LfEmulationProfile.KHz122, LfProfileSet.Decode(reordered.Encode()).Cards[0].Profile);
        Assert.Equal(LfEmulationProfile.KHz134_83, LfProfileSet.Decode(reordered.Encode()).Cards[1].Profile);
    }

    [Fact]
    public void RejectsDuplicateCustomProfilesAndMismatchedIdLengths()
    {
        var card = Card(TagSpecificType.Em410x, "0102030405", LfEmulationProfile.KHz125);
        Assert.Throws<ArgumentException>(() => new LfProfileSet([card, card with { Id = card.Id.ToArray() }]).Encode());
        Assert.Throws<ArgumentException>(() => new LfProfileSet([
            new LfProfileCard(TagSpecificType.Em410x, [1, 2], LfEmulationProfile.Standard)]).Encode());
    }

    private static LfProfileCard Card(TagSpecificType type, string hex, LfEmulationProfile profile) =>
        new(type, Convert.FromHexString(hex), profile);
}
