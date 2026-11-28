using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

public partial class MifareWorkflowTests
{
    [Fact]
    public void Inspection_PersistsThroughLibraryReloadAndJsonExportImport()
    {
        var card = CardFormats.FromHf14a(InspectionTag);
        card.Tag = TagSpecificType.Mifare2048;
        var info = new MifareCardInfo(MifareClassicType.Classic2K, MifareClassicPrngType.Static, 0, false);
        card.Extra.MifareInfo = info;
        var store = new MemoryKeyValueStore();
        new CardLibrary(store).Add(card);
        var reloaded = Assert.Single(new CardLibrary(store).Cards);
        Assert.Equal(info, reloaded.Extra.MifareInfo);
        Assert.Equal(info, reloaded.Clone().Extra.MifareInfo);
        var exported = CardFormats.ExportJson(reloaded);
        Assert.Equal(info, Assert.Single(CardFormats.Import("card.json", exported)).Extra.MifareInfo);
        var json = reloaded.ToJson()["extra"]!["mifareInfo"]!;
        Assert.Equal(2048, json["capacity"]!.GetValue<int>());
        Assert.Equal("Static", json["prng"]!.GetValue<string>());
        Assert.Equal("00000000", json["staticNonce"]!.GetValue<string>());
        Assert.False(json["hasBackdoor"]!.GetValue<bool>());
    }

    [Fact]
    public void Inspection_OldCardsAndUnknownFieldsRemainReadable()
    {
        var card = CardFormats.FromHf14a(InspectionTag);
        Assert.Null(CardSave.FromJson(card.ToJson()).Extra.MifareInfo);
        var unknown = new MifareCardInfo(null, null, null, null);
        card.Extra.MifareInfo = unknown;
        Assert.Equal(unknown, CardSave.FromJson(card.ToJson()).Extra.MifareInfo);
        var json = card.ToJson();
        json["extra"]!["mifareInfo"]!["prng"] = "FuturePrng";
        json["extra"]!["mifareInfo"]!["capacity"] = 8192;
        json["extra"]!["mifareInfo"]!["staticNonce"] = "invalid";
        Assert.Equal(unknown, CardSave.FromJson(json).Extra.MifareInfo);
    }

    [Fact]
    public void Inspection_AnnotationsDoNotChangeSlotContentMatching()
    {
        var card = CardFormats.FromHf14a(InspectionTag);
        var inspected = card.Clone();
        inspected.Extra.MifareInfo = new(MifareClassicType.Classic1K, MifareClassicPrngType.Hard, null, true);
        Assert.True(CardSave.ContentEquals(card, inspected));
        Assert.Equal(card.ContentHash(), inspected.ContentHash());
    }

    [Fact]
    public void Inspection_EditorTracksNewEvidenceAndDropsItWhenIdentityChanges()
    {
        var card = CardFormats.FromHf14a(InspectionTag);
        var editor = new CardEditorViewModel(card);
        Assert.False(editor.IsDirty);
        var info = new MifareCardInfo(MifareClassicType.Classic1K, MifareClassicPrngType.Static, 0x11223344, true);
        editor.SetMifareInfo(info);
        Assert.True(editor.IsDirty);
        Assert.Equal(info, editor.Build().Extra.MifareInfo);
        Assert.Equal(info, editor.Draft().Extra.MifareInfo);
        Assert.Null(card.Extra.MifareInfo);
        editor.Uid = "11 22 33 44";
        Assert.Null(editor.Build().Extra.MifareInfo);
    }

    [Fact]
    public void Inspection_EditorKeepsEvidenceWhenADumpReplacesTheSameCard()
    {
        var card = CardFormats.FromHf14a(InspectionTag);
        var info = new MifareCardInfo(MifareClassicType.Classic1K, MifareClassicPrngType.Weak, null, false);
        card.Extra.MifareInfo = info;
        var editor = new CardEditorViewModel(card);
        var dumped = card.Clone();
        dumped.Extra.MifareInfo = null;
        dumped.Data.Add(new byte[16]);
        editor.ReplaceContent(dumped);
        Assert.Equal(info, editor.Build().Extra.MifareInfo);
        dumped.Uid = [5, 6, 7, 8];
        editor.ReplaceContent(dumped);
        Assert.Null(editor.Build().Extra.MifareInfo);
    }

    private static readonly Hf14aTag InspectionTag = new([1, 2, 3, 4], [0x44, 0], 0x08, []);

    private static CardTransport InspectionTransport(int lastBlock, MifareClassicPrngType prng = MifareClassicPrngType.Weak) => new()
    {
        Prng = prng,
        Response = r => r.Command == Command.Hf14aRaw
            ? (Status.HfTagOk, r.Data[5] == 0x60 && r.Data[6] <= lastBlock
                ? Convert.FromHexString("12345678") : []) : null,
    };

    [Theory]
    [InlineData(19, MifareClassicType.Mini, 4)]
    [InlineData(63, MifareClassicType.Classic1K, 3)]
    [InlineData(127, MifareClassicType.Classic2K, 2)]
    [InlineData(255, MifareClassicType.Classic4K, 1)]
    public async Task Inspection_MeasuresGeometryInsteadOfTrustingSak(int lastBlock, MifareClassicType expected, int probes)
    {
        var transport = InspectionTransport(lastBlock);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new ChameleonClient(connection).InspectMifareClassicAsync(InspectionTag);
        Assert.Equal(expected, result.Type);
        Assert.Equal(MifareClassicPrngType.Weak, result.Prng);
        Assert.False(result.HasBackdoor);
        Assert.Null(result.StaticNonce);
        var raw = transport.Requests.Where(r => r.Command == Command.Hf14aRaw && r.Data[5] == 0x60).ToArray();
        Assert.Equal(probes, raw.Length);
        Assert.All(raw, r => Assert.Equal(0xF0, r.Data[0])); // select, CRC append, fresh field; no response CRC check
        Assert.DoesNotContain(raw, r => r.Data[6] is 64 or 128); // EV1 extras / RF08S hidden sector
    }

    [Fact]
    public async Task Inspection_NoNonceAtAnyAddressDoesNotClaimMini()
    {
        var transport = InspectionTransport(-1);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        Assert.Null((await new ChameleonClient(connection).InspectMifareClassicAsync(InspectionTag)).Type);
    }

    [Theory]
    [InlineData("12345678", 0x12345678U)]
    [InlineData("00000000", 0U)]
    public async Task Inspection_StaticNonceIsReadFromBlockThreeAndConfirmed(string hex, uint expected)
    {
        var transport = InspectionTransport(63, MifareClassicPrngType.Static);
        var respond = transport.Response!;
        transport.Response = r => r.Command == Command.Hf14aRaw && r.Data[5] == 0x60 && r.Data[6] == 3
            ? (Status.HfTagOk, Convert.FromHexString(hex)) : respond(r);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var info = await new ChameleonClient(connection).InspectMifareClassicAsync(InspectionTag);
        Assert.Equal(expected, info.StaticNonce);
        Assert.Equal(2, transport.Requests.Count(r => r.Command == Command.Hf14aRaw && r.Data[6] == 3));
    }

    [Fact]
    public async Task Inspection_ChangingNonceIsNotPresentedAsAStaticValue()
    {
        var transport = InspectionTransport(63, MifareClassicPrngType.Static);
        var respond = transport.Response!;
        var reads = 0;
        transport.Response = r => r.Command == Command.Hf14aRaw && r.Data[6] == 3
            ? (Status.HfTagOk, new byte[] { 0, 0, 0, (byte)++reads }) : respond(r);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        Assert.Null((await new ChameleonClient(connection).InspectMifareClassicAsync(InspectionTag)).StaticNonce);
    }

    [Fact]
    public async Task Inspection_BackdoorRequiresAConfirmedKeyAndOnlyOneSector()
    {
        var transport = InspectionTransport(63, MifareClassicPrngType.Hard);
        var respond = transport.Response!;
        var attempts = 0;
        transport.Response = r => r.Command switch
        {
            Command.Hf14aRaw when r.Data[5] == 0x64 => (Status.HfTagOk, new byte[4]),
            Command.GetDeviceCapabilities => (Status.Success, new byte[] { 0x07, 0xDE }), // 2014
            Command.Mf1EncNestedAcquire => ++attempts == 1
                ? (Status.MfErrAuth, Array.Empty<byte>()) : (Status.HfTagOk, EncryptedCapture(1)),
            _ => respond(r),
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var result = await new ChameleonClient(connection).InspectMifareClassicAsync(InspectionTag);
        Assert.True(result.HasBackdoor);
        Assert.Equal(MifareClassicPrngType.Hard, result.Prng);
        var captures = transport.Requests.Where(r => r.Command == Command.Mf1EncNestedAcquire).ToArray();
        Assert.Equal(2, captures.Length);
        Assert.All(captures, r => Assert.Equal(new byte[] { 1, 0 }, r.Data[6..]));
        Assert.DoesNotContain(transport.Requests, r => r.Command is Command.Mf1DarksideAcquire or Command.Mf1ReadOneBlock
            or Command.Mf1WriteOneBlock or Command.Mf1AuthOneKeyBlock);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, null)]
    public async Task Inspection_UnconfirmedBackdoorIsNotReportedAsDetected(bool supported, bool? expected)
    {
        var transport = InspectionTransport(63);
        var respond = transport.Response!;
        transport.Response = r => r.Command switch
        {
            Command.Hf14aRaw when r.Data[5] == 0x64 => (Status.HfTagOk, new byte[4]),
            Command.GetDeviceCapabilities => (Status.Success, supported ? new byte[] { 0x07, 0xDE } : []),
            Command.Mf1EncNestedAcquire => (Status.MfErrAuth, Array.Empty<byte>()),
            _ => respond(r),
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var info = await new ChameleonClient(connection).InspectMifareClassicAsync(InspectionTag);
        Assert.Equal(expected, info.HasBackdoor);
        Assert.Equal(supported ? 4 : 0, transport.Requests.Count(r => r.Command == Command.Mf1EncNestedAcquire));
    }

    [Fact]
    public async Task Inspection_UnsupportedCommandsRemainUnknown()
    {
        var transport = new CardTransport
        {
            Response = r => r.Command is Command.Hf14aRaw or Command.Mf1DetectPrng
                ? (Status.InvalidCmd, Array.Empty<byte>()) : null,
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        Assert.Equal(new MifareCardInfo(null, null, null, null),
            await new ChameleonClient(connection).InspectMifareClassicAsync(InspectionTag));
    }

    [Fact]
    public async Task Inspection_ParityFailureDoesNotDowngradeCapacity()
    {
        var transport = InspectionTransport(127);
        var respond = transport.Response!;
        transport.Response = r => r.Command == Command.Hf14aRaw && r.Data[6] == 80
            ? (Status.HfErrParity, Array.Empty<byte>()) : respond(r);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        Assert.Null((await new ChameleonClient(connection).InspectMifareClassicAsync(InspectionTag)).Type);
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Hf14aRaw && r.Data[6] == 63);
    }

    [Fact]
    public async Task Inspection_RejectsResultsIfTheCardChanges()
    {
        var transport = InspectionTransport(127);
        var respond = transport.Response!;
        var scans = 0;
        transport.Response = r => r.Command == Command.Hf14aScan && ++scans > 1
            ? (Status.HfTagOk, new byte[] { 4, 5, 6, 7, 8, 0x44, 0, 8, 0 }) : respond(r);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ChameleonClient(connection).InspectMifareClassicAsync(InspectionTag));
    }

    [Fact]
    public async Task Inspection_RespectsCancellationBeforeSendingRequests()
    {
        var transport = InspectionTransport(127);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ChameleonClient(connection).InspectMifareClassicAsync(InspectionTag, stop.Token));
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public void Inspection_ResizingAnExistingCardPreservesItsAnticollisionAndData()
    {
        var card = CardFormats.FromHf14a(InspectionTag);
        card.Data.Add(new byte[16]);
        var editor = new CardEditorViewModel(card, restrictType: true);
        editor.ApplyDetectedMifareType(MifareClassicType.Classic2K);
        var result = editor.Build();
        Assert.Equal(TagSpecificType.Mifare2048, result.Tag);
        Assert.Equal(0x08, result.Sak);
        Assert.Equal(InspectionTag.Atqa, result.Atqa);
        Assert.Equal(128, result.Data.Count);
        Assert.Equal(card.Data[0], result.Data[0]);
        Assert.All(result.Data.Skip(1), Assert.Empty);
    }
}
