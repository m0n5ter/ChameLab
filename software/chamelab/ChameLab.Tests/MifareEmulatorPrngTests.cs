using System;
using System.Linq;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

public partial class MifareWorkflowTests
{
    private static CardTransport EmulatorPrngTransport(bool legacy = false) => new()
    {
        Response = r => r.Command == Command.Mf1GetPrngType
            ? (Status.Success, legacy ? new byte[] { 1 } : new byte[] { 1, 1, 2, 3, 4 })
            : (Status.Success, Array.Empty<byte>()),
    };

    [Theory]
    [InlineData(MifareClassicPrngType.Weak, null, "01")]
    [InlineData(MifareClassicPrngType.Hard, null, "02")]
    [InlineData(MifareClassicPrngType.Static, 0x11223344U, "0011223344")]
    [InlineData(MifareClassicPrngType.Static, 0U, "0000000000")]
    public async Task Emulator_LoadUsesTheSavedCardPrngAndExactStaticNonce(MifareClassicPrngType prng, uint? nonce, string payload)
    {
        var transport = EmulatorPrngTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var card = CardFormats.FromHf14a(InspectionTag);
        card.Extra.MifareInfo = new(MifareClassicType.Classic1K, prng, nonce, null);
        await new ChameleonClient(connection).LoadCardToSlotAsync(card, 1);
        Assert.Equal(Convert.FromHexString(payload), Assert.Single(transport.Requests, r => r.Command == Command.Mf1SetPrngType).Data);
        Assert.True(transport.Requests.FindIndex(r => r.Command == Command.Mf1SetPrngType)
            < transport.Requests.FindIndex(r => r.Command == Command.SlotDataConfigSave));
    }

    [Fact]
    public async Task Emulator_LoadWithoutPrngMetadataKeepsFactoryBehavior()
    {
        var transport = EmulatorPrngTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        await new ChameleonClient(connection).LoadCardToSlotAsync(CardFormats.FromHf14a(InspectionTag), 1);
        Assert.DoesNotContain(transport.Requests, r => r.Command is Command.Mf1SetPrngType or Command.Mf1GetPrngType);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Emulator_PrngConfigReadsLegacyAndExtendedReplies(bool legacy)
    {
        var transport = EmulatorPrngTransport(legacy);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var config = await new ChameleonClient(connection).GetMf1PrngConfigAsync();
        Assert.Equal(MifareClassicPrngType.Weak, config.Type);
        Assert.Equal(legacy ? (uint?)null : 0x01020304U, config.StaticNonce);
    }

    [Theory]
    [InlineData(0U)]
    [InlineData(0x11223344U)]
    public async Task Emulator_CustomNonceIsNotSilentlyIgnoredOnOldFirmware(uint nonce)
    {
        var transport = EmulatorPrngTransport(legacy: true);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        await Assert.ThrowsAsync<NotSupportedException>(() => new ChameleonClient(connection)
            .SetMf1PrngConfigAsync(MifareClassicPrngType.Static, nonce));
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Mf1SetPrngType);
    }

    [Fact]
    public async Task Emulator_LegacyFirmwareCanStillUseItsOriginalStaticNonce()
    {
        var transport = EmulatorPrngTransport(legacy: true);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        await new ChameleonClient(connection).SetMf1PrngConfigAsync(MifareClassicPrngType.Static, Mf1PrngConfig.DefaultStaticNonce);
        Assert.Equal(new byte[] { 0 }, Assert.Single(transport.Requests, r => r.Command == Command.Mf1SetPrngType).Data);
    }

    [Fact]
    public void Emulator_EditorUsesPickedCardMetadataAndRetainsUserChanges()
    {
        var store = new MemoryKeyValueStore();
        var library = new CardLibrary(store);
        var editor = new SlotEditorViewModel(new DeviceService([]), library,
            new SlotInfo { Index = 1, HfType = TagSpecificType.Mifare1024 }, () => { }, _ => { }, new DictionaryLibrary(store));
        var card = CardFormats.FromHf14a(InspectionTag);
        card.Extra.MifareInfo = new(MifareClassicType.Classic1K, MifareClassicPrngType.Static, 0x11223344, false);
        editor.Hf.Pick(card);
        Assert.Equal(MifareClassicPrngType.Static, editor.Prng);
        Assert.Equal("11223344", editor.StaticNonce);
        Assert.True(editor.ShowStaticNonce);
        editor.StaticNonce = "00 00 00 00";
        Assert.Null(editor.StaticNonceError);
        editor.Hf.ColorMode = SlotColorMode.Default;
        Assert.Equal("00 00 00 00", editor.StaticNonce);
        editor.StaticNonce = "1234";
        Assert.NotNull(editor.StaticNonceError);
        editor.Hf.Pick(CardFormats.FromHf14a(InspectionTag));
        Assert.Equal(MifareClassicPrngType.Weak, editor.Prng);
        Assert.False(editor.ShowStaticNonce);
    }

    [Theory]
    [InlineData(MifareClassicPrngType.Weak, null, false)]
    [InlineData(MifareClassicPrngType.Hard, null, false)]
    [InlineData(MifareClassicPrngType.Static, 0x11223344U, false)]
    [InlineData(MifareClassicPrngType.Static, 0U, true)]
    public async Task Emulator_LoadWithCardPrngMetadataSucceedsOnStockFirmware(
        MifareClassicPrngType prng, uint? nonce, bool cachedCapabilities)
    {
        var transport = new CardTransport
        {
            Response = r => r.Command switch
            {
                Command.GetDeviceCapabilities => cachedCapabilities
                    ? (Status.Success, new byte[] { 0x07, 0xD0 }) // 2000 (Hf14aScan), no 4040/4041
                    : (Status.InvalidCmd, Array.Empty<byte>()),
                Command.Mf1GetPrngType or Command.Mf1SetPrngType => (Status.InvalidCmd, Array.Empty<byte>()),
                _ => (Status.Success, Array.Empty<byte>()),
            },
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        if (cachedCapabilities) await client.GetCapabilitiesAsync();

        var card = CardFormats.FromHf14a(InspectionTag);
        card.Extra.MifareInfo = new(MifareClassicType.Classic1K, prng, nonce, null);
        await client.LoadCardToSlotAsync(card, 1);

        Assert.Contains(transport.Requests, r => r.Command == Command.SlotDataConfigSave);
        if (cachedCapabilities)
            Assert.DoesNotContain(transport.Requests, r => r.Command is Command.Mf1SetPrngType or Command.Mf1GetPrngType);
    }

    [Fact]
    public async Task Emulator_LoadWithCustomStaticNonceFallsBackOnOlderChameLabFirmware()
    {
        var transport = EmulatorPrngTransport(legacy: true);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var card = CardFormats.FromHf14a(InspectionTag);
        card.Extra.MifareInfo = new(MifareClassicType.Classic1K, MifareClassicPrngType.Static, 0x11223344, null);

        await new ChameleonClient(connection).LoadCardToSlotAsync(card, 1);

        Assert.Equal(new byte[] { (byte)MifareClassicPrngType.Static },
            Assert.Single(transport.Requests, r => r.Command == Command.Mf1SetPrngType).Data);
        Assert.Contains(transport.Requests, r => r.Command == Command.SlotDataConfigSave);
    }

    [Theory]
    [InlineData(Status.InvalidCmd)]
    [InlineData(Status.NotImplemented)]
    public async Task Emulator_ApplySettingsWithStaticNonceSucceedsOnStockFirmware(Status unsupported)
    {
        var transport = new CardTransport
        {
            Response = r => r.Command switch
            {
                Command.Mf1GetPrngType or Command.Mf1SetPrngType or Command.Mf1GetFieldOffDoReset or Command.Mf1SetFieldOffDoReset
                    => (unsupported, Array.Empty<byte>()),
                Command.Mf1GetEmulatorConfig => (Status.Success, new byte[5]),
                _ => (Status.Success, Array.Empty<byte>()),
            },
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var settings = new SlotEmulatorSettings(
            new Mf1EmulatorSettings(false, false, false, false, EmulatorWriteMode.Normal,
                MifareClassicPrngType.Static, false, 0x11223344),
            null);

        await new ChameleonClient(connection).ApplyEmulatorSettingsAsync(settings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Emulator_EditorHandlesPickingStaticNonceCardAcrossOlderFirmwares(bool legacyChameLab)
    {
        var transport = new CardTransport
        {
            Response = r => r.Command switch
            {
                Command.GetActiveSlot => (Status.Success, new byte[] { 0 }),
                Command.GetDeviceCapabilities => legacyChameLab
                    ? (Status.Success, new byte[] { 0x0F, 0xC8, 0x0F, 0xC9 }) // 4040, 4041
                    : (Status.Success, new byte[] { 0x07, 0xD0 }), // 2000 only (stock)
                Command.Mf1GetEmulatorConfig => (Status.Success, new byte[5]),
                Command.Mf1GetPrngType => legacyChameLab
                    ? (Status.Success, new byte[] { 1 })
                    : (Status.InvalidCmd, Array.Empty<byte>()),
                Command.Mf1SetPrngType => legacyChameLab
                    ? (Status.Success, new byte[] { r.Data[0] })
                    : (Status.InvalidCmd, Array.Empty<byte>()),
                Command.Mf1GetFieldOffDoReset or Command.Mf1SetFieldOffDoReset
                    => (Status.InvalidCmd, Array.Empty<byte>()),
                Command.Hf14aGetAntiCollData => (Status.Success, new byte[] { 4, 1, 2, 3, 4, 4, 0, 8, 0 }),
                Command.Mf1ReadEmuBlockData => (Status.Success, new byte[16 * 16]),
                _ => (Status.Success, Array.Empty<byte>()),
            },
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var store = new MemoryKeyValueStore();
        var editor = new SlotEditorViewModel(device, new CardLibrary(store),
            new SlotInfo { Index = 1, HfType = TagSpecificType.Mifare1024 }, () => { }, _ => { }, new DictionaryLibrary(store))
        {
            PostToUi = a => a(),
            AutoSaveDelay = TimeSpan.FromHours(1),
        };

        await editor.OnActivatedAsync();
        Assert.Equal(legacyChameLab, editor.ShowPrng);
        Assert.False(editor.ShowStaticNonce);

        var card = CardFormats.FromHf14a(InspectionTag);
        card.Extra.MifareInfo = new(MifareClassicType.Classic1K, MifareClassicPrngType.Static, 0x11223344, false);
        editor.Hf.Pick(card);
        Assert.False(editor.ShowStaticNonce);
        Assert.True(await editor.FlushAsync());
        Assert.Null(editor.WriteError);

        if (legacyChameLab)
            Assert.All(transport.Requests.Where(r => r.Command == Command.Mf1SetPrngType),
                r => Assert.Equal(new byte[] { (byte)MifareClassicPrngType.Static }, r.Data));
        else
            Assert.DoesNotContain(transport.Requests, r => r.Command is Command.Mf1SetPrngType or Command.Mf1GetPrngType);
        editor.Abandon();
    }
}
