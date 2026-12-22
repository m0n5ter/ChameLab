using System;
using System.Text;
using ChameLab.Models;
using Xunit;

namespace ChameLab.Tests;

public class Block0IdentityTests
{
    // 4-byte UID: UID(4) BCC SAK ATQA(2)
    private const string Block0Uid4 = "4D4F4E531F0804006263646566676869";
    // 7-byte NXP UID: UID(7) SAK ATQA(2), ATQA 0x0044 LSB first
    private const string Block0Uid7 = "04A1B2C3D4E5F60844000000000000AA";
    // 10-byte UID: UID(10) SAK ATQA(2), ATQA 0x0084 LSB first
    private const string Block0Uid10 = "0411223344556677889908840000000A";

    [Theory]
    [InlineData(Block0Uid4, "4D4F4E53", 0x08, "0400")]
    [InlineData(Block0Uid7, "04A1B2C3D4E5F6", 0x08, "4400")]
    [InlineData(Block0Uid10, "04112233445566778899", 0x08, "8400")]
    public void DecodesUidSakAtqaForEachUidSize(string block0, string uid, byte sak, string atqa)
    {
        var id = MifareClassic.DecodeBlock0(Convert.FromHexString(block0));

        Assert.NotNull(id);
        Assert.Equal(Convert.FromHexString(uid), id.Value.Uid);
        Assert.Equal(sak, id.Value.Sak);
        Assert.Equal(Convert.FromHexString(atqa), id.Value.Atqa);
    }

    [Fact]
    public void SevenByteUidWhoseFourthByteLooksLikeABccStaysSevenBytes()
    {
        // 04^A1^B2^C3 = D4: the BCC check alone would call it a 4-byte UID, the ATQA says double size.
        var id = MifareClassic.DecodeBlock0(Convert.FromHexString(Block0Uid7));
        Assert.Equal(7, id!.Value.Uid.Length);
    }

    [Theory]
    [InlineData(Block0Uid4, "4D4F4E53")]
    [InlineData(Block0Uid7, "04A1B2C3D4E5F6")]
    [InlineData(Block0Uid10, "04112233445566778899")]
    public void BinRoundTripKeepsTheUid(string block0, string uid)
    {
        var dump = new MifareDump(MifareClassicType.Classic1K);
        dump.SetBlock(0, Convert.FromHexString(block0));
        var card = Assert.Single(CardFormats.Import("card.bin", dump.ToBin()));

        Assert.Equal(Convert.FromHexString(uid), card.Uid);
        Assert.Equal(0x08, card.Sak);
    }

    [Fact]
    public void EmlImportKeepsASevenByteUid()
    {
        var dump = new MifareDump(MifareClassicType.Classic1K);
        dump.SetBlock(0, Convert.FromHexString(Block0Uid7));
        var card = Assert.Single(CardFormats.Import("card.eml", Encoding.UTF8.GetBytes(dump.ToEml())));

        Assert.Equal(Convert.FromHexString("04A1B2C3D4E5F6"), card.Uid);
        Assert.Equal(Convert.FromHexString("4400"), card.Atqa);
    }

    [Fact]
    public void WriteDumpBuildsBlock0ForACardKnownOnlyByItsUid()
    {
        var card = new CardSave
        {
            Tag = Protocol.TagSpecificType.Mifare1024,
            Uid = Convert.FromHexString("4D4F4E53"), Sak = 0x08, Atqa = Convert.FromHexString("0400"),
        };

        var dump = card.ToMifareWriteDump();

        Assert.Equal(Convert.FromHexString(Block0Uid4), dump.GetBlock(0));
        Assert.Null(dump.GetBlock(1));
    }

    [Fact]
    public void WriteDumpBuildsASevenByteBlock0()
    {
        var card = new CardSave
        {
            Tag = Protocol.TagSpecificType.Mifare1024,
            Uid = Convert.FromHexString("04A1B2C3D4E5F6"), Sak = 0x08, Atqa = Convert.FromHexString("4400"),
        };

        Assert.Equal(Convert.FromHexString("04A1B2C3D4E5F6" + "08" + "4400" + "000000000000"), card.ToMifareWriteDump().GetBlock(0));
    }

    [Fact]
    public void WriteDumpPutsTheCardUidIntoAStaleBlock0()
    {
        var card = new CardSave
        {
            Tag = Protocol.TagSpecificType.Mifare1024,
            Uid = Convert.FromHexString("11223344"), Sak = 0x08, Atqa = Convert.FromHexString("0400"),
            Data = [Convert.FromHexString(Block0Uid4)],
        };

        // UID and BCC replaced; SAK, ATQA and manufacturer data kept.
        Assert.Equal(Convert.FromHexString("11223344440804006263646566676869"), card.ToMifareWriteDump().GetBlock(0));
        Assert.Equal(Convert.FromHexString(Block0Uid4), card.ToMifareDump().GetBlock(0));
    }

    [Fact]
    public void WriteDumpKeepsAMatchingBlock0()
    {
        var card = new CardSave
        {
            Tag = Protocol.TagSpecificType.Mifare1024,
            Uid = Convert.FromHexString("4D4F4E53"), Sak = 0x08, Atqa = Convert.FromHexString("0400"),
            Data = [Convert.FromHexString(Block0Uid4)],
        };

        Assert.Equal(Convert.FromHexString(Block0Uid4), card.ToMifareWriteDump().GetBlock(0));
    }

    [Fact]
    public void WriteDumpOverridesAccessConditionsWithoutChangingKeysOrGpb()
    {
        var first = Convert.FromHexString("A0A1A2A3A4A5FF078069D3F7D3F7D3F7");
        var second = Convert.FromHexString("11223344556678778800AABBCCDDEEFF");
        var card = new CardSave
        {
            Tag = Protocol.TagSpecificType.Mifare1024,
            Uid = Convert.FromHexString("4D4F4E53"), Sak = 0x08, Atqa = Convert.FromHexString("0400"),
        };
        for (var block = 0; block < 12; block++)
            card.Data.Add(block switch { 3 => first, 7 => second, _ => [] });

        var dump = card.ToMifareWriteDump(Convert.FromHexString("08778F"));

        Assert.Equal(Convert.FromHexString("A0A1A2A3A4A508778F69D3F7D3F7D3F7"), dump.GetBlock(3));
        Assert.Equal(Convert.FromHexString("11223344556608778F00AABBCCDDEEFF"), dump.GetBlock(7));
        Assert.Null(dump.GetBlock(11));
        Assert.Equal(first, card.Data[3]);
        Assert.Equal(second, card.Data[7]);
    }

    [Theory]
    [InlineData("FF0780", true)]
    [InlineData("08778F", true)]
    [InlineData("787788", true)]
    [InlineData("000000", false)]
    [InlineData("FF07", false)]
    [InlineData("FF078000", false)]
    public void AccessConditionsRequireThreeBytesWithValidRedundancy(string hex, bool valid)
    {
        Assert.Equal(valid, MifareClassic.AccessConditionsValid(Convert.FromHexString(hex)));
    }

    [Fact]
    public void WriteDumpRejectsInvalidAccessConditionsBeforeChangingAnyTrailer()
    {
        var trailer = Convert.FromHexString("A0A1A2A3A4A5FF078069D3F7D3F7D3F7");
        var card = new CardSave
        {
            Tag = Protocol.TagSpecificType.Mifare1024,
            Uid = Convert.FromHexString("4D4F4E53"), Sak = 0x08, Atqa = Convert.FromHexString("0400"),
            Data = [[], [], [], trailer],
        };

        Assert.Throws<ArgumentException>(() => card.ToMifareWriteDump(new byte[3]));
        Assert.Equal(trailer, card.Data[3]);
    }

    [Theory]
    [InlineData(Block0Uid7, "04A1B2C3D4E5F6", "4D4F4E53", "0400", 0x08)]
    [InlineData(Block0Uid4, "4D4F4E53", "04A1B2C3D4E5F6", "4400", 0x08)]
    [InlineData(Block0Uid10, "04112233445566778899", "4D4F4E53", "0400", 0x08)]
    [InlineData(Block0Uid7, "", "4D4F4E53", "0400", 0x08)]
    public void Block0ValidationRejectsUidLengthMismatch(
        string block0Hex, string sourceUidHex, string targetUidHex, string targetAtqaHex, byte targetSak)
    {
        var result = MifareBlock0Validation.Validate(
            Convert.FromHexString(block0Hex),
            Convert.FromHexString(sourceUidHex),
            Convert.FromHexString(targetUidHex),
            Convert.FromHexString(targetAtqaHex),
            targetSak);

        Assert.True(result.HasIssues);
        Assert.True(result.HasCritical);
        var issue = Assert.Single(result.Issues);
        Assert.Equal(MifareBlock0IssueKind.UidLengthMismatch, issue.Kind);
    }

    [Fact]
    public void Block0ValidationRejectsInvalidBccOnFourByteTarget()
    {
        var block0 = Convert.FromHexString("4D4F4E53000804006263646566676869");
        var result = MifareBlock0Validation.Validate(
            block0, Convert.FromHexString("4D4F4E53"), Convert.FromHexString("11223344"), [0x04, 0x00], 0x08);

        Assert.True(result.HasCritical);
        var issue = Assert.Single(result.Issues);
        Assert.Equal(MifareBlock0IssueKind.InvalidBcc, issue.Kind);
    }

    [Fact]
    public void Block0ValidationRejectsCascadeSakOnFourByteTarget()
    {
        var block0 = Convert.FromHexString("4D4F4E531F8C04006263646566676869");
        var result = MifareBlock0Validation.Validate(
            block0, Convert.FromHexString("4D4F4E53"), Convert.FromHexString("11223344"), [0x04, 0x00], 0x08);

        Assert.True(result.HasCritical);
        var issue = Assert.Single(result.Issues);
        Assert.Equal(MifareBlock0IssueKind.InvalidSakCascade, issue.Kind);
    }

    [Theory]
    [InlineData("4D4F4E531F0800006263646566676869")] // ATQA 00 00
    [InlineData("4D4F4E531F0800046263646566676869")] // swapped ATQA bytes (no anticollision bit)
    [InlineData("4D4F4E531F0844006263646566676869")] // 7-byte UID size bits in ATQA
    public void Block0ValidationRejectsInvalidAtqaOnFourByteTarget(string block0Hex)
    {
        var result = MifareBlock0Validation.Validate(
            Convert.FromHexString(block0Hex), Convert.FromHexString("4D4F4E53"),
            Convert.FromHexString("11223344"), [0x04, 0x00], 0x08);

        Assert.True(result.HasCritical);
        var issue = Assert.Single(result.Issues);
        Assert.Equal(MifareBlock0IssueKind.InvalidAtqa, issue.Kind);
    }

    [Fact]
    public void Block0ValidationWarnsOnSakOrAtqaChangeWithoutCriticalSeverity()
    {
        var block0 = Convert.FromHexString("4D4F4E531F1802006263646566676869");
        var result = MifareBlock0Validation.Validate(
            block0, Convert.FromHexString("4D4F4E53"), Convert.FromHexString("11223344"), [0x04, 0x00], 0x08);

        Assert.True(result.HasIssues);
        Assert.False(result.HasCritical);
        var issue = Assert.Single(result.Issues);
        Assert.Equal(MifareBlock0IssueKind.SakAtqaChanged, issue.Kind);
    }

    [Fact]
    public void Block0ValidationAcceptsMatchingFourByteAndSevenByteBlocks()
    {
        var fourByte = MifareBlock0Validation.Validate(
            Convert.FromHexString(Block0Uid4), Convert.FromHexString("4D4F4E53"),
            Convert.FromHexString("11223344"), [0x04, 0x00], 0x08);
        Assert.False(fourByte.HasIssues);

        // 7-byte NXP EV1 / blank card with zero manufacturer bytes after UID must not false-positive.
        var sevenByte = MifareBlock0Validation.Validate(
            Convert.FromHexString("04A1B2C3D4E5F6000000000000000000"),
            Convert.FromHexString("04A1B2C3D4E5F6"),
            Convert.FromHexString("04112233445566"), [0x44, 0x00], 0x08);
        Assert.False(sevenByte.HasIssues);
    }
}
