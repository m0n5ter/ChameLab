using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.Transport;
using ChameLab.ViewModels;
using ReactiveUI;
using RxVoid = ReactiveUI.Primitives.RxVoid;
using Xunit;

namespace ChameLab.Tests;

public class StoredProfilesTests
{
    private static LfCycleCard Lf(int index) => new(TagSpecificType.Em410x,
        [1, 2, (byte)(index >> 8), (byte)index, 5], 120000 + index);
    private static StoredHfCard Hf(int index) => new(0, HfCompactCodec.FromCardSave(new CardSave
        { Tag = index % 2 == 0 ? TagSpecificType.Mifare1024 : TagSpecificType.Ntag216, Uid = [4, 5, (byte)(index >> 8), (byte)index], Atqa = [4, 0], Sak = 8 }));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddingAndRemovingCardsKeepsRowsAndEditorAcrossSavesAndLiveRefresh(bool hf)
    {
        var transport = new ProfileTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        // Identical cards still represent separate stored entries and must retain their own rows.
        if (hf) await client.SetHfProfilesAsync(1, new HfCardList([Hf(0), Hf(0)]));
        else await client.SetLfProfilesAsync(1, new LfCardList([Lf(0), Lf(0)]));
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        StoredProfilesViewModel Bank() => new(device, 1, hf, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        var bank = Bank();
        await bank.LoadAsync();
        var library = new CardLibrary(new MemoryKeyValueStore());
        var side = new SlotSideViewModel(hf ? TagSenseType.Hf : TagSenseType.Lf, new SlotInfo { Index = 1 }, library,
            false, () => { }, _ => { }, _ => Task.CompletedTask, _ => { });
        var list = new ProfileSlotListViewModel(bank, side, library, _ => { }, () => { });
        // Busy disables input through the section; it must not hide Add or the drag hint.
        var busy = typeof(PageViewModelBase).GetProperty(nameof(PageViewModelBase.IsBusy))!;
        busy.SetValue(bank, true);
        Assert.True(list.IsBusy);
        Assert.True(list.CanAdd);
        Assert.All(list.Cards, row => Assert.True(row.CanAdd));
        Assert.True(list.CanReorder);
        busy.SetValue(bank, false);
        var sources = bank.Cards.ToArray();
        var rows = list.Cards.ToArray();
        var changes = new List<NotifyCollectionChangedAction>();
        var displayedChanges = new List<NotifyCollectionChangedAction>();
        bank.Cards.CollectionChanged += (_, change) => changes.Add(change.Action);
        list.Cards.CollectionChanged += (_, change) => displayedChanges.Add(change.Action);
        var supportNotifications = 0;
        var dirtyNotifications = 0;
        bank.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(bank.Supported) or nameof(bank.HasStoredList)) supportNotifications++;
            if (change.PropertyName == nameof(bank.IsDirty)) dirtyNotifications++;
        };

        bank.Add(hf ? StoredCardLists.ToCardSave(Hf(0).Card) : new CardSave { Tag = TagSpecificType.Em410x, Uid = Lf(0).Id });
        var addedSource = bank.Cards[2];
        var addedRow = list.Cards[2];
        var editor = addedRow.ParserResults;
        Assert.True(await bank.SavePendingAsync());
        if (hf) Assert.NotEqual(0, addedSource.Hf!.Key);
        var uploads = transport.Uploads;
        for (var i = 0; i < 2; i++)
        {
            var snapshot = Bank();
            await snapshot.LoadAsync();
            bank.ApplySnapshot(snapshot);
            await bank.LoadAsync();
        }
        Assert.Equal(new[] { NotifyCollectionChangedAction.Add }, changes);
        Assert.Equal(changes, displayedChanges);
        Assert.Same(sources[0], bank.Cards[0]);
        Assert.Same(sources[1], bank.Cards[1]);
        Assert.Same(addedSource, bank.Cards[2]);
        Assert.Same(rows[0], list.Cards[0]);
        Assert.Same(rows[1], list.Cards[1]);
        Assert.Same(addedRow, list.SelectedCard);
        Assert.Same(editor, list.SelectedCard!.ParserResults);
        Assert.Equal(2, dirtyNotifications);

        bank.Remove(sources[0]);
        Assert.True(await bank.SavePendingAsync());
        var finalSnapshot = Bank();
        await finalSnapshot.LoadAsync();
        bank.ApplySnapshot(finalSnapshot);
        Assert.Equal(new[] { NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Remove }, changes);
        Assert.Equal(changes, displayedChanges);
        Assert.Same(sources[1], bank.Cards[0]);
        Assert.Same(addedSource, bank.Cards[1]);
        Assert.Same(rows[1], list.Cards[0]);
        Assert.Same(addedRow, list.SelectedCard);
        Assert.Same(editor, list.SelectedCard!.ParserResults);
        Assert.Equal(0, supportNotifications);
        Assert.Equal(4, dirtyNotifications);
        Assert.Equal(uploads, transport.Uploads);
        Assert.DoesNotContain(transport.Requests, command => command is Command.HfSelectProfile or Command.LfSelectProfile);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedCardSectionKeepsActionsSelectionAndDragOrderForBothBands(bool hf)
    {
        var transport = new ProfileTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        if (hf) await client.SetHfProfilesAsync(1, new HfCardList(Enumerable.Range(0, 12).Select(Hf).ToArray()));
        else await client.SetLfProfilesAsync(1, new LfCardList(Enumerable.Range(0, 12).Select(Lf).ToArray()));
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var bank = new StoredProfilesViewModel(device, 1, hf, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        await bank.LoadAsync();
        var library = new CardLibrary(new MemoryKeyValueStore());
        CardSave? opened = null;
        var side = new SlotSideViewModel(hf ? TagSenseType.Hf : TagSenseType.Lf, new SlotInfo { Index = 1 }, library,
            false, () => { }, _ => { }, _ => Task.CompletedTask, _ => { });
        var list = new ProfileSlotListViewModel(bank, side, library, card => opened = card, () => { });
        Assert.Equal(12, list.Cards.Count);
        Assert.True(list.CanAdd);
        Assert.True(list.CanReorder);
        list.SelectedCard = list.Cards[5];
        Assert.Equal(0, hf ? (await client.GetHfProfilesAsync(1))!.SelectedIndex : (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        var edited = list.SelectedCard!;
        var first = list.Cards[0];
        edited.OpenCommand.Execute(null);
        Assert.NotNull(opened);
        Assert.Equal(hf, opened.Sense == TagSenseType.Hf);
        Assert.NotNull(edited.SaveCommand);
        Assert.NotNull(edited.RemoveCommand);
        list.MoveItem(0, 11);
        list.CommitOrder();
        Assert.Same(first, list.Cards[11]);
        Assert.Same(edited, list.SelectedCard);
        Assert.True(await bank.SavePendingAsync());
        Assert.Equal(11, hf ? (await client.GetHfProfilesAsync(1))!.SelectedIndex : (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        Assert.Equal(4, list.Cards.IndexOf(list.SelectedCard!));
        list.Cards[4].RemoveCommand.Execute(null);
        Assert.Equal(11, list.Cards.Count);
        Assert.True(await bank.SavePendingAsync());
        Assert.Equal(11, hf ? (await client.GetHfProfilesAsync(1))!.Cards.Length : (await client.GetLfProfilesAsync(1))!.Cards.Length);
        list.OpenItem(list.Cards[2]);
        Assert.Same(list.Cards[2], list.SelectedCard);
        Assert.Equal(10, hf ? (await client.GetHfProfilesAsync(1))!.SelectedIndex : (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        Assert.DoesNotContain(transport.Requests, command => command is Command.HfSelectProfile or Command.LfSelectProfile);
    }

    [Fact]
    public async Task CommonSectionsAutosaveNewHfCardsWithoutASeparatePanel()
    {
        var transport = new ProfileTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var editor = new SlotEditorViewModel(device, new CardLibrary(new MemoryKeyValueStore()), new SlotInfo { Index = 1 },
            () => applied.TrySetResult(), _ => { }) { PostToUi = action => action(), AutoSaveDelay = TimeSpan.FromMilliseconds(20) };
        await editor.HfProfiles.LoadAsync();
        await editor.LfProfiles.LoadAsync();
        var reboundSections = 0;
        editor.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(editor.HfCardSection) or nameof(editor.LfCardSection)) reboundSections++;
        };
        Assert.IsType<ProfileSlotListViewModel>(editor.HfCardSection);
        Assert.Same(editor.LfCards, editor.LfCardSection);
        editor.HfProfiles.Add(StoredCardLists.ToCardSave(Hf(0).Card));
        await applied.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single(editor.HfCardSection.Cards);
        Assert.False(editor.HfProfiles.IsDirty);
        Assert.Single((await client.GetHfProfilesAsync(1))!.Cards);
        Assert.Equal(0, reboundSections);
    }

    [Fact]
    public async Task EditorReordersSavesReloadsAndManuallySelectsLargeList()
    {
        var transport = new ProfileTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        await client.SetLfProfilesAsync(1, new LfCardList(Enumerable.Range(0, 300).Select(Lf).ToArray(), 299));
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var bank = new StoredProfilesViewModel(device, 1, false, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        await bank.LoadAsync();
        Assert.True(bank.Supported);
        Assert.Equal(300, bank.Cards.Count);
        Assert.True(bank.Cards[299].IsActive);
        bank.MoveItem(299, 0);
        Assert.True(await bank.SavePendingAsync());
        Assert.Equal(0, (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        bank.Cards[0].FrequencyKHz = 144.4m;
        Assert.True(bank.IsDirty);
        await ((ReactiveCommand<RxVoid, RxVoid>)bank.ReloadCommand).Execute();
        Assert.False(bank.IsDirty);
        Assert.Equal(120.299m, bank.Cards[0].FrequencyKHz);
        bank.Selected = bank.Cards[256];
        await ((ReactiveCommand<RxVoid, RxVoid>)bank.UseCommand).Execute();
        Assert.True(bank.Cards[256].IsActive);
        Assert.Equal(256, (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        bank.Cards[0].FrequencyKHz = 140;
        await client.SelectLfProfileAsync(1, (await client.GetLfProfilesAsync(1))!.Revision, 0);
        Assert.False(await bank.SavePendingAsync());
        Assert.True(bank.IsDirty);
    }

    [Fact]
    public void LibraryExportSeparatesPhysicalPagesAndUltralightMetadata()
    {
        var source = new CardSave { Tag = TagSpecificType.Ntag216, Uid = [4, 1, 2, 3, 4, 5, 6] };
        source.Extra.UltralightCounters.Add(0x123456);
        source.Extra.UltralightSignature = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var compact = HfCompactCodec.FromCardSave(source);
        var exported = StoredCardLists.ToCardSave(compact);
        Assert.Equal(231, exported.Data.Count);
        Assert.Equal(source.Extra.UltralightCounters, exported.Extra.UltralightCounters);
        Assert.Equal(source.Extra.UltralightSignature, exported.Extra.UltralightSignature);
        Assert.Equal(HfCompactCodec.Encode(compact), HfCompactCodec.Encode(HfCompactCodec.FromCardSave(exported)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreflightRejectsProvenShortageBeforeUploadingRecords(bool hf)
    {
        var transport = new ProfileTransport { NearlyFull = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var error = await Assert.ThrowsAsync<ChameleonException>(() => hf
            ? client.SetHfProfilesAsync(1, new HfCardList([Hf(1)]))
            : client.SetLfProfilesAsync(1, new LfCardList([Lf(1)])));
        Assert.Equal(Status.FlashFull, error.Status);
        Assert.DoesNotContain(transport.Requests, command => command is Command.HfWriteProfile or Command.HfSetSlotProfiles or Command.LfSetSlotProfiles);
    }

    [Fact]
    public async Task LargeLfListUsesPagesAndPersistsExplicitSelection()
    {
        var device = new ProfileTransport();
        await using var connection = new ChameleonConnection(device);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var original = new LfCardList(Enumerable.Range(0, 300).Select(Lf).ToArray(), 299);
        await client.SetLfProfilesAsync(1, original);
        var restored = (await client.GetLfProfilesAsync(1))!;
        Assert.Equal(300, restored.Cards.Length);
        Assert.Equal(299, restored.SelectedIndex);
        Assert.Equal(1u, restored.Revision);
        Assert.All(original.Cards.Zip(restored.Cards), pair => Assert.True(pair.First.SameAs(pair.Second)));
        await client.SelectLfProfileAsync(1, restored.Revision, 256);
        Assert.Equal(256, (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        Assert.Equal(256, (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        Assert.Equal(new CardProfilePosition(256, 300, false, 2), await client.GetLfProfilePositionAsync(1));
        Assert.DoesNotContain(device.Requests, command => command is Command.LfSetCycle or Command.LfSetCycleMode);
    }

    [Fact]
    public async Task MixedHfListAndFull4kProfileRoundTripInChunks()
    {
        var device = new ProfileTransport();
        await using var connection = new ChameleonConnection(device);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var cards = Enumerable.Range(0, 70).Select(Hf).ToArray();
        var full = HfCompactCodec.FromCardSave(new CardSave
        {
            Tag = TagSpecificType.Mifare4096, Uid = [4, 3, 2, 1], Ats = new byte[255],
            Data = Enumerable.Range(0, 256).Select(index => Enumerable.Repeat((byte)(index + 1), 16).ToArray()).ToList(),
        });
        cards[69] = new StoredHfCard(0, full);
        await client.SetHfProfilesAsync(1, new HfCardList(cards, 69));
        var restored = (await client.GetHfProfilesAsync(1))!;
        Assert.Equal(70, restored.Cards.Length);
        Assert.Equal(69, restored.SelectedIndex);
        Assert.True(device.MaxUploadChunks >= 5);
        for (var i = 0; i < cards.Length; i++)
            Assert.Equal(HfCompactCodec.Encode(cards[i].Card), HfCompactCodec.Encode(restored.Cards[i].Card));
        var uploaded = device.Uploads;
        var imported = new HfCardList(cards.Reverse().Select(card => card.AsNewRecord()).ToArray());
        await client.SetHfProfilesAsync(1, StoredCardLists.ReuseHfRecords(imported, restored));
        Assert.Equal(uploaded, device.Uploads);
        var reordered = (await client.GetHfProfilesAsync(1))!;
        await client.SelectHfProfileAsync(1, reordered.Revision, 32);
        Assert.Equal(32, (await client.GetHfProfilesAsync(1))!.SelectedIndex);
        Assert.Equal(70, (await client.GetHfProfilesSummaryAsync())![0].Count);
    }

    [Fact]
    public async Task FailedSaveDiscardsStagingAndKeepsPreviousCommittedList()
    {
        var device = new ProfileTransport();
        await using var connection = new ChameleonConnection(device);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        await client.SetLfProfilesAsync(1, new LfCardList(Enumerable.Range(0, 70).Select(Lf).ToArray(), 66));
        device.FailLfPage = 32;
        var replacement = new LfCardList(Enumerable.Range(0, 120).Select(index => Lf(index + 400)).ToArray(), 119, 1);
        var failure = await Assert.ThrowsAsync<ChameleonException>(() => client.SetLfProfilesAsync(1, replacement));
        Assert.Equal(Status.FlashFull, failure.Status);
        var current = (await client.GetLfProfilesAsync(1))!;
        Assert.Equal(70, current.Cards.Length);
        Assert.Equal(66, current.SelectedIndex);
        Assert.True(device.Discards >= 3);
        device.FailLfPage = -1;
        await client.SetLfProfilesAsync(1, replacement);
        Assert.Equal(120, (await client.GetLfProfilesAsync(1))!.Cards.Length);
        await Assert.ThrowsAsync<ChameleonException>(() => client.SelectLfProfileAsync(1, 1, 0));
        Assert.Equal(119, (await client.GetLfProfilesAsync(1))!.SelectedIndex);
    }

    [Fact]
    public async Task OlderFirmwareGetsCapabilityFallbackAndBackupRejectionBeforeWrites()
    {
        var device = new ProfileTransport { Supported = false };
        await using var connection = new ChameleonConnection(device);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        Assert.Null(await client.GetHfProfilesAsync(1));
        Assert.Null(await client.GetLfProfilesAsync(1));
        await Assert.ThrowsAsync<NotSupportedException>(() => DeviceBackupService.ImportToDeviceAsync(client, Backup()));
        Assert.All(device.Requests, command => Assert.Equal(Command.GetDeviceCapabilities, command));
    }

    [Fact]
    public void BackupPreservesAllProfilesAndReadsVersionOne()
    {
        var backup = Backup();
        var restored = DeviceBackup.FromBytes(backup.ToBytes());
        Assert.Equal(299, restored.Slots[0].LfProfiles!.SelectedIndex);
        Assert.Equal(300, restored.Slots[0].LfProfiles!.Cards.Length);
        Assert.Equal(HfCompactCodec.Encode(backup.Slots[0].HfProfiles!.Cards[0].Card),
            HfCompactCodec.Encode(restored.Slots[0].HfProfiles!.Cards[0].Card));
        var old = backup.ToJson();
        old["version"] = 1;
        foreach (var slot in old["slots"]!.AsArray())
        {
            slot!.AsObject().Remove("hfProfiles"); slot.AsObject().Remove("lfProfiles");
        }
        Assert.Null(DeviceBackup.FromJson(old).Slots[0].HfProfiles);
    }

    private static DeviceBackup Backup() => new(DateTimeOffset.UtcNow, "test", DeviceModel.Ultra, "dev", 1, DeviceMode.Tag,
        new DeviceSettingsBackup(AnimationMode.Symmetric, 30, ButtonPressFunction.NextSlot, ButtonPressFunction.PrevSlot,
            ButtonPressFunction.Battery, ButtonPressFunction.FieldGen),
        [new SlotContent(1, null, null, SlotEmulatorSettings.None, null, new HfCardList([Hf(0)]),
            new LfCardList(Enumerable.Range(0, 300).Select(Lf).ToArray(), 299))]);

    private sealed class ProfileTransport : ITransport
    {
        private readonly Channel<byte[]> _responses = Channel.CreateUnbounded<byte[]>();
        private readonly Dictionary<ushort, byte[]> _hfRecords = [];
        private readonly Dictionary<ushort, List<byte>> _uploads = [];
        private ushort[] _hf = [];
        private byte[][] _lf = [];
        private List<ushort> _pendingHf = [];
        private List<byte[]> _pendingLf = [];
        private uint _hfRevision, _lfRevision;
        private int _hfSelected, _lfSelected;
        private bool _hfStored, _lfStored;
        private ushort _nextKey = 16;
        private int _uploadChunks;
        public bool Supported { get; init; } = true;
        public int FailLfPage { get; set; } = -1;
        public int Uploads { get; private set; }
        public int MaxUploadChunks { get; private set; }
        public int Discards { get; private set; }
        public List<Command> Requests { get; } = [];
        public TransportKind Kind => TransportKind.Serial;
        public string DisplayName => "Manual profile test device";
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            var request = new FrameParser().Push(bytes).Single();
            Requests.Add(request.Command);
            var (status, data) = Process(request.Command, request.Data);
            _responses.Writer.TryWrite(FrameCodec.Encode(request.Command, data, (ushort)status));
            return Task.CompletedTask;
        }
        private static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
        private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset));
        private static void Put16(byte[] data, int offset, int value) => BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(offset), (ushort)value);
        public bool NearlyFull { get; init; }
        private (Status, byte[]) Process(Command command, byte[] data)
        {
            if (command is Command.SetSlotEnable or Command.SlotDataConfigSave) return (Status.Success, []);
            if (command == Command.GetDeviceCapabilities)
            {
                Command[] capabilities = Supported ? [Command.DiscardProfileStaging, Command.HfSelectProfile, Command.LfSelectProfile,
                    Command.HfGetProfilePosition, Command.LfGetProfilePosition, Command.HfGetProfilesSummary] : [];
                if (NearlyFull) capabilities = [.. capabilities, Command.GetStorageStats];
                var result = new byte[capabilities.Length * 2];
                for (var i = 0; i < capabilities.Length; i++) Put16(result, i * 2, (int)capabilities[i]);
                return (Status.Success, result);
            }
            if (command == Command.GetStorageStats)
            {
                var result = new byte[DeviceStorageStats.WireSize];
                uint[] values = [171864, 8184, 171840, 0, 24, 24];
                for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(i * 4), values[i]);
                return (Status.Success, result);
            }
            if (command is Command.HfGetProfilePosition or Command.LfGetProfilePosition)
            {
                var hf = command == Command.HfGetProfilePosition;
                var result = new byte[9];
                Put16(result, 0, hf ? _hfSelected : _lfSelected); Put16(result, 2, hf ? _hf.Length : _lf.Length);
                BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(5), hf ? _hfRevision : _lfRevision);
                return (Status.Success, result);
            }
            if (command == Command.HfGetProfilesSummary)
            {
                var result = new byte[88];
                for (var slot = 0; slot < 8; slot++) result[slot * 11 + 2] = 2;
                Put16(result, 0, _hf.Length); Put16(result, 5, _hfSelected);
                return (Status.Success, result);
            }
            if (command == Command.DiscardProfileStaging)
            {
                Discards++; _pendingHf.Clear(); _pendingLf.Clear(); _uploads.Clear();
                foreach (var key in _hfRecords.Keys.Where(key => !_hf.Contains(key)).ToArray()) _hfRecords.Remove(key);
                return (Status.Success, []);
            }
            if (command is Command.HfGetSlotProfiles or Command.LfGetSlotProfiles)
            {
                var hf = command == Command.HfGetSlotProfiles;
                var total = hf ? _hf.Length : _lf.Length;
                var start = U16(data, 1);
                var count = Math.Min(data[3], total - start);
                var result = new byte[12 + count * 22];
                BinaryPrimitives.WriteUInt32BigEndian(result, hf ? _hfRevision : _lfRevision);
                Put16(result, 4, total); Put16(result, 6, hf ? _hfSelected : _lfSelected); Put16(result, 8, start);
                result[10] = (byte)((hf ? _hfStored : _lfStored) ? 2 : 0); result[11] = (byte)count;
                for (var i = 0; i < count; i++)
                {
                    if (!hf) { _lf[start + i].CopyTo(result, 12 + i * 22); continue; }
                    var key = _hf[start + i]; var card = HfCompactCodec.Decode(_hfRecords[key]);
                    var offset = 12 + i * 22;
                    Put16(result, offset, key); Put16(result, offset + 2, (int)card.Type); result[offset + 4] = (byte)card.Uid.Length;
                    card.Uid.CopyTo(result, offset + 5); card.Atqa.CopyTo(result, offset + 15); result[offset + 17] = card.Sak;
                    BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(offset + 18), (uint)(12 + _hfRecords[key].Length));
                }
                return (Status.Success, result);
            }
            if (command == Command.HfReadProfile)
            {
                var profile = _hfRecords[U16(data, 1)]; var count = U16(data, 5);
                var result = new byte[2 + count]; Put16(result, 0, profile.Length);
                profile.AsSpan(U16(data, 3), count).CopyTo(result.AsSpan(2));
                return (Status.Success, result);
            }
            if (command == Command.HfWriteProfile)
            {
                var key = U16(data, 1);
                if (key == 0) { key = _nextKey++; _uploads[key] = []; _uploadChunks = 0; Uploads++; }
                Assert.Equal(U16(data, 5), _uploads[key].Count);
                _uploads[key].AddRange(data[7..]);
                MaxUploadChunks = Math.Max(MaxUploadChunks, ++_uploadChunks);
                if (_uploads[key].Count == U16(data, 3))
                {
                    var encoded = new byte[(_uploads[key].Count + 3) & ~3]; _uploads[key].CopyTo(encoded);
                    _hfRecords[key] = encoded;
                }
                byte[] result = new byte[2]; Put16(result, 0, key); return (Status.Success, result);
            }
            if (command is Command.HfSetSlotProfiles or Command.LfSetSlotProfiles)
            {
                var hf = command == Command.HfSetSlotProfiles;
                if (U32(data, 1) != (hf ? _hfRevision : _lfRevision)) return (Status.StateConflict, []);
                var total = U16(data, 5); var selected = U16(data, 7); var start = U16(data, 9); var count = data[11];
                if (!hf && start == FailLfPage) return (Status.FlashFull, []);
                if (start == 0) { if (hf) _pendingHf = []; else _pendingLf = []; }
                for (var i = 0; i < count; i++)
                    if (hf) _pendingHf.Add(U16(data, 12 + i * 2)); else _pendingLf.Add(data.AsSpan(12 + i * 22, 22).ToArray());
                if (start + count == total)
                {
                    if (hf) { _hf = _pendingHf.ToArray(); _hfSelected = selected; _hfRevision++; _hfStored = true; }
                    else { _lf = _pendingLf.ToArray(); _lfSelected = selected; _lfRevision++; _lfStored = true; }
                }
                return (Status.Success, []);
            }
            if (command is Command.HfSelectProfile or Command.LfSelectProfile)
            {
                var hf = command == Command.HfSelectProfile;
                if (U32(data, 1) != (hf ? _hfRevision : _lfRevision)) return (Status.StateConflict, []);
                if (hf) { _hfSelected = U16(data, 5); _hfRevision++; }
                else { _lfSelected = U16(data, 5); _lfRevision++; }
                return (Status.Success, []);
            }
            throw new InvalidOperationException($"Unexpected command {command}");
        }
        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var data = await _responses.Reader.ReadAsync(ct); data.CopyTo(buffer); return data.Length;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
