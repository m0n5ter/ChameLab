using System;
using System.Buffers.Binary;
using System.Linq;
using System.Numerics;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

public class LfIdValidatorTests
{
    [Theory]
    [InlineData("A000000087AE90E1", true)]
    [InlineData("A000000000000000", true)]
    [InlineData("1122334455667788", false)]
    [InlineData("FFFFFFFFFFFFFFFF", false)]
    [InlineData("5FFFFFFF87AE90E1", false)]
    public void IndalaRequiresPreamble(string hex, bool valid)
    {
        var error = LfIdValidator.Validate(TagSpecificType.Indala, Hex.Parse(hex));
        Assert.Equal(valid, error is null);
        if (!valid) Assert.Equal(Strings.Cards_LfInvalidIndala, error);
    }

    [Theory]
    [InlineData("4944544B11223344", true)]
    [InlineData("1122334455667788", false)]
    [InlineData("4944544C11223344", false)]
    public void IdteckRequiresPreamble(string hex, bool valid)
    {
        var error = LfIdValidator.Validate(TagSpecificType.Idteck, Hex.Parse(hex));
        Assert.Equal(valid, error is null);
        if (!valid) Assert.Equal(Strings.Cards_LfInvalidIdteck, error);
    }

    [Theory]
    [InlineData("0011223344", true)]
    [InlineData("7FFFFFFFFF", true)]
    [InlineData("8011223344", false)]
    [InlineData("FFFFFFFFFF", false)]
    public void JablotronRequiresClearMsb(string hex, bool valid)
    {
        var error = LfIdValidator.Validate(TagSpecificType.Jablotron, Hex.Parse(hex));
        Assert.Equal(valid, error is null);
        if (!valid) Assert.Equal(Strings.Cards_LfInvalidJablotron, error);
    }

    [Theory]
    [InlineData("3132333435363738", true)]
    [InlineData("007F204142434445", true)]
    [InlineData("8032333435363738", false)]
    [InlineData("31323334353637FF", false)]
    public void PacRequiresSevenBitAscii(string hex, bool valid)
    {
        var error = LfIdValidator.Validate(TagSpecificType.Pac, Hex.Parse(hex));
        Assert.Equal(valid, error is null);
        if (!valid) Assert.Equal(Strings.Cards_LfInvalidPac, error);
    }

    [Fact]
    public void ElectraRejectsValidEm410xFrameAsExtension()
    {
        Assert.Null(LfIdValidator.Validate(TagSpecificType.Em410xElectra, Hex.Parse("123456789AFEDCBA9876543210")));
        Assert.Null(LfIdValidator.Validate(TagSpecificType.Em410xElectra, Hex.Parse("123456789AFFFFFFFFFFFFFFFF")));

        var em = Hex.Parse("123456789A");
        var encoded = EncodeEm410xFrame(em);
        var invalid = new byte[13];
        em.CopyTo(invalid, 0);
        BinaryPrimitives.WriteUInt64BigEndian(invalid.AsSpan(5), encoded);
        Assert.Equal(Strings.Cards_LfInvalidElectra, LfIdValidator.Validate(TagSpecificType.Em410xElectra, invalid));
    }

    [Fact]
    public void PyramidValidatesPreambleParityAndCrc()
    {
        var raw = Hex.Parse("0001014A3E0101010101016BE38CD64A");
        Assert.Null(LfIdValidator.Validate(TagSpecificType.FarpointePyramid, raw));

        for (ushort cn = 0; cn < 32; cn++)
            Assert.Null(LfIdValidator.Validate(TagSpecificType.FarpointePyramid, PyramidFrame.Encode26(12, cn)));

        var badPreamble = (byte[])raw.Clone();
        badPreamble[0] = 0xFF;
        Assert.Equal(Strings.Cards_LfInvalidPyramid, LfIdValidator.Validate(TagSpecificType.FarpointePyramid, badPreamble));

        var badCrc = (byte[])raw.Clone();
        badCrc[15] ^= 0x01;
        Assert.Equal(Strings.Cards_LfInvalidPyramid, LfIdValidator.Validate(TagSpecificType.FarpointePyramid, badCrc));

        var badParity = (byte[])raw.Clone();
        badParity[3] ^= 0x01;
        Assert.Equal(Strings.Cards_LfInvalidPyramid, LfIdValidator.Validate(TagSpecificType.FarpointePyramid, badParity));
    }

    [Fact]
    public void ParadoxValidatesFrame()
    {
        var valid = ParadoxFrame.Encode(157, 40426);
        Assert.Null(LfIdValidator.Validate(TagSpecificType.Paradox, valid));

        var badHeader = (byte[])valid.Clone();
        badHeader[0] = 0x00;
        Assert.Equal(Strings.Cards_LfInvalidParadox, LfIdValidator.Validate(TagSpecificType.Paradox, badHeader));

        var badChecksum = (byte[])valid.Clone();
        badChecksum[1] ^= 0x03;
        Assert.Equal(Strings.Cards_LfInvalidParadox, LfIdValidator.Validate(TagSpecificType.Paradox, badChecksum));
    }

    [Fact]
    public void HidProxValidatesFormatAndFieldLimits()
    {
        // H10301 max values: FC=255, CN=65535, IL=0, OEM=0
        Assert.Null(LfIdValidator.Validate(TagSpecificType.HidProx, Hex.Parse("01000000FF000000FFFF000000")));
        // P10004 max values: FC=8191, CN=262143, IL=0, OEM=64 (0x40)
        Assert.Null(LfIdValidator.Validate(TagSpecificType.HidProx, Hex.Parse("1C00001FFF000003FFFF000040")));
        // ACTPHID (42 = 0x2A): FC=255, CN=65535, IL=0, OEM=1023
        Assert.Null(LfIdValidator.Validate(TagSpecificType.HidProx, Hex.Parse("2A000000FF000000FFFF0003FF")));

        // Unsupported format IDs (0 and 31/BQT38 which is not in firmware formats[])
        Assert.NotNull(LfIdValidator.Validate(TagSpecificType.HidProx, Hex.Parse("00000000010000000001000000")));
        Assert.NotNull(LfIdValidator.Validate(TagSpecificType.HidProx, Hex.Parse("1F000000010000000001000000")));

        // H10301 FC overflow (256)
        Assert.NotNull(LfIdValidator.Validate(TagSpecificType.HidProx, Hex.Parse("01000001000000000001000000")));
        // H10301 CN overflow (65536)
        Assert.NotNull(LfIdValidator.Validate(TagSpecificType.HidProx, Hex.Parse("01000000010000010000000000")));
        // H10301 non-zero IL
        Assert.NotNull(LfIdValidator.Validate(TagSpecificType.HidProx, Hex.Parse("01000000010000000001010000")));
        // H10301 non-zero OEM
        Assert.NotNull(LfIdValidator.Validate(TagSpecificType.HidProx, Hex.Parse("01000000010000000001000001")));
        // P10004 OEM overflow (65)
        Assert.NotNull(LfIdValidator.Validate(TagSpecificType.HidProx, Hex.Parse("1C000000010000000001000041")));
    }

    [Fact]
    public void IoProxValidatesFramingChecksumHeaderAndInvertedRaw()
    {
        var valid = BuildIoProx(version: 1, facility: 0x12, cardNumber: 0x3456);
        Assert.Null(LfIdValidator.Validate(TagSpecificType.IoProx, valid));

        // Inverted raw8 from FSK phase inversion is also accepted by firmware scan_tail.
        var inverted = (byte[])valid.Clone();
        for (var i = 4; i < 12; i++) inverted[i] = (byte)~inverted[i];
        Assert.Null(LfIdValidator.Validate(TagSpecificType.IoProx, inverted));

        // Header mismatch
        var badHeader = (byte[])valid.Clone();
        badHeader[1] ^= 0x01;
        Assert.Equal(Strings.Cards_LfInvalidIoProx, LfIdValidator.Validate(TagSpecificType.IoProx, badHeader));

        // Bad checksum / raw bit
        var badRaw = (byte[])valid.Clone();
        badRaw[11] ^= 0x04;
        Assert.Equal(Strings.Cards_LfInvalidIoProx, LfIdValidator.Validate(TagSpecificType.IoProx, badRaw));

        // Non-zero reserved bytes
        var badReserved = (byte[])valid.Clone();
        badReserved[15] = 0x01;
        Assert.Equal(Strings.Cards_LfInvalidIoProx, LfIdValidator.Validate(TagSpecificType.IoProx, badReserved));
    }

    [Fact]
    public void AllRandomGeneratedLfIdsPassValidation()
    {
        foreach (var tag in TagTypeExtensions.LfTypes().Where(RandomUid.Supports))
        {
            for (var i = 0; i < 50; i++)
            {
                var id = RandomUid.Generate(tag, random: new Random(i));
                Assert.Null(LfIdValidator.Validate(tag, id));
            }
        }
    }

    [Fact]
    public void LiveInputFlagsBadPrefixImmediatelyAndAllowsValidPrefixInProgress()
    {
        Assert.Null(LfIdValidator.ValidateInput(TagSpecificType.Indala, []));
        Assert.Null(LfIdValidator.ValidateInput(TagSpecificType.Indala, Hex.Parse("A000")));
        Assert.Equal(Strings.Cards_LfInvalidIndala, LfIdValidator.ValidateInput(TagSpecificType.Indala, Hex.Parse("11")));
        Assert.Equal(Strings.Cards_LfInvalidIndala, LfIdValidator.ValidateInput(TagSpecificType.Indala, Hex.Parse("A001")));

        Assert.Null(LfIdValidator.ValidateInput(TagSpecificType.Idteck, Hex.Parse("4944")));
        Assert.Equal(Strings.Cards_LfInvalidIdteck, LfIdValidator.ValidateInput(TagSpecificType.Idteck, Hex.Parse("4945")));

        Assert.Null(LfIdValidator.ValidateInput(TagSpecificType.Jablotron, Hex.Parse("7F")));
        Assert.Equal(Strings.Cards_LfInvalidJablotron, LfIdValidator.ValidateInput(TagSpecificType.Jablotron, Hex.Parse("80")));
    }

    [Fact]
    public void CardEditorReportsLiveUidErrorAndBlocksBuild()
    {
        var form = new CardEditorViewModel(new CardSave { Name = "Badge", Tag = TagSpecificType.Indala }, blankMemory: true);
        Assert.Null(form.UidError);
        Assert.False(form.HasUidError);

        form.Uid = "1122334455667788";
        Assert.Equal(Strings.Cards_LfInvalidIndala, form.UidError);
        Assert.True(form.HasUidError);
        Assert.Throws<FormatException>(() => form.Build());

        form.Uid = "FFFFFFFFFFFFFFFF";
        Assert.Equal(Strings.Cards_LfInvalidIndala, form.UidError);
        Assert.Throws<FormatException>(() => form.Build());

        form.Uid = "A000000087AE90E1";
        Assert.Null(form.UidError);
        Assert.False(form.HasUidError);
        Assert.Equal(Hex.Parse("A000000087AE90E1"), form.Build().Uid);
    }

    [Fact]
    public void LfWriterBlocksInvalidSavedCardIdUntilFixed()
    {
        var store = new MemoryKeyValueStore();
        var library = new CardLibrary(store);
        var card = new CardSave { Name = "Bad Indala", Tag = TagSpecificType.Indala, Uid = Hex.Parse("1122334455667788") };
        library.Add(card);

        var vm = new CardsViewModel(new DeviceService([]), library, new DictionaryLibrary(store));
        vm.OpenCard(card.Id);
        typeof(CardsViewModel).GetProperty(nameof(CardsViewModel.IsConnected))!.SetValue(vm, true);
        vm.WriteCommand.Execute(null);

        Assert.Equal(Strings.Cards_LfInvalidIndala, vm.WriteCardIdError);
        Assert.False(vm.WriteNowCommand.CanExecute(null));

        vm.Form!.Uid = "A0 00 00 00 55 66 77 88";
        Assert.Null(vm.WriteCardIdError);
        Assert.True(vm.WriteNowCommand.CanExecute(null));
    }

    private static ulong EncodeEm410xFrame(ReadOnlySpan<byte> id)
    {
        ulong raw = 0x1FF;
        uint columns = 0;
        foreach (var value in id)
        {
            foreach (var nibble in new uint[] { (uint)(value >> 4), (uint)(value & 15) })
            {
                columns ^= nibble;
                raw = (raw << 5) | (nibble << 1) | (uint)(BitOperations.PopCount(nibble) & 1);
            }
        }
        return (raw << 5) | (columns << 1);
    }

    private static byte[] BuildIoProx(byte version, byte facility, ushort cardNumber)
    {
        const byte b1 = 0xF0;
        var b2 = facility;
        var b3 = version;
        var b4 = (byte)(cardNumber >> 8);
        var b5 = (byte)(cardNumber & 0xFF);
        var b6 = (byte)(0xFF - (byte)(b1 + b2 + b3 + b4 + b5));

        var bits = ((ulong)b1 << 47)
            | (1UL << (63 - 17)) | ((ulong)b2 << 38)
            | (1UL << (63 - 26)) | ((ulong)b3 << 29)
            | (1UL << (63 - 35)) | ((ulong)b4 << 20)
            | (1UL << (63 - 44)) | ((ulong)b5 << 11)
            | (1UL << (63 - 53)) | ((ulong)b6 << 2)
            | 3UL;

        var id = new byte[16];
        id[0] = b3;
        id[1] = b2;
        id[2] = b4;
        id[3] = b5;
        BinaryPrimitives.WriteUInt64BigEndian(id.AsSpan(4), bits);
        return id;
    }
}
