using System;
using System.Collections.Generic;
using System.Globalization;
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
using ReactiveUI.Primitives;
using Xunit;

namespace ChameLab.Tests;

[Collection(AppSettingsCollection.Name)]
public class ClassicEnrollmentEnrollmentTests
{
    private sealed class CapturingTransport : ITransport
    {
        private readonly Channel<byte[]> _replies = Channel.CreateUnbounded<byte[]>();
        private readonly FrameParser _parser = new();

        public List<ChameleonFrame> Requests { get; } = new();
        public Func<ChameleonFrame, (Status Status, byte[] Payload)?>? Response { get; set; }
        public TransportKind Kind => TransportKind.Tcp;
        public string DisplayName => "ClassicEnrollment test device";
        public bool IsConnected => true;

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            foreach (var request in _parser.Push(data))
            {
                Requests.Add(request);
                var (status, payload) = Response?.Invoke(request) ?? (Status.Success, Array.Empty<byte>());
                _replies.Writer.TryWrite(FrameCodec.Encode(request.Command, payload, (ushort)status));
            }
            return Task.CompletedTask;
        }

        public void PushUnsolicited(Command command, byte[] payload) =>
            _replies.Writer.TryWrite(FrameCodec.Encode(command, payload, (ushort)Status.Success));

        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var reply = await _replies.Reader.ReadAsync(ct);
            reply.CopyTo(buffer);
            return reply.Length;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FixedScanner(ITransport transport) : ITransportScanner
    {
        public TransportKind Kind => TransportKind.Tcp;
        public string DisplayName => "Fixed test scanner";
        public Task<IReadOnlyList<TransportCandidate>> ScanAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TransportCandidate>>([
                new TransportCandidate(TransportKind.Tcp, "test-1", "Test Ultra", "127.0.0.1"),
            ]);
        public ITransport Create(TransportCandidate candidate) => transport;
    }

    private sealed class StubRecoveryEngine(IReadOnlyDictionary<(int Block, byte Seed), ulong> keysBySeed)
        : IKeyRecoveryEngine
    {
        public Task<IReadOnlyList<ulong>> RecoverAsync(KeyRecoveryRequest request, CancellationToken ct)
        {
            if (request.Logs.Length == 0) return Task.FromResult<IReadOnlyList<ulong>>([]);
            var first = request.Logs[0];
            var found = keysBySeed.TryGetValue((first.Block, first.Nt[0]), out var key)
                ? new[] { key }
                : Array.Empty<ulong>();
            return Task.FromResult<IReadOnlyList<ulong>>(found);
        }
    }

    [Theory]
    [InlineData("11223344")]
    [InlineData("04AABBCCDDEE11")]
    public void CreateSlotBlankCard_CopiesUidToStartOfBlock1(string uidHex)
    {
        var uid = Convert.FromHexString(uidHex);
        var card = ClassicEnrollmentEnrollment.CreateSlotBlankCard(uid, name: "Door");

        Assert.Equal(TagSpecificType.Mifare1024, card.Tag);
        Assert.Equal(64, card.Data.Count);
        Assert.Equal(uid, card.Data[0][..uid.Length]);
        Assert.Equal(uid, card.Data[1][..uid.Length]);
        Assert.All(card.Data[1][uid.Length..], b => Assert.Equal((byte)0, b));
    }

    [Fact]
    public void BuildAxesAndCombinations_ProducesSortedCartesianProduct()
    {
        var entries = new[]
        {
            new ClassicEnrollmentKeyEntry(14, MfKeyType.A, Convert.FromHexString("FFEEDDCCBBAA")),
            new ClassicEnrollmentKeyEntry(0, MfKeyType.A, Convert.FromHexString("AABBCCDDEEFF")),
            new ClassicEnrollmentKeyEntry(0, MfKeyType.A, Convert.FromHexString("112233445566")),
            new ClassicEnrollmentKeyEntry(0, MfKeyType.A, Convert.FromHexString("112233445566")), // duplicate
            new ClassicEnrollmentKeyEntry(14, MfKeyType.A, Convert.FromHexString("001122334455")),
            new ClassicEnrollmentKeyEntry(14, MfKeyType.A, Convert.FromHexString("998877665544")),
        };

        var axes = ClassicEnrollmentEnrollment.BuildAxes(entries);
        Assert.Equal(2, axes.Count);
        Assert.Equal((0, MfKeyType.A), (axes[0].Sector, axes[0].KeyType));
        Assert.Equal(2, axes[0].Keys.Count);
        Assert.Equal((14, MfKeyType.A), (axes[1].Sector, axes[1].KeyType));
        Assert.Equal(3, axes[1].Keys.Count);

        var combinations = ClassicEnrollmentEnrollment.BuildCombinations(axes);
        Assert.Equal(6, combinations.Count);
        Assert.Equal("S0A: 112233445566, S14A: 001122334455", combinations[0].Summary);
        Assert.Equal("S0A: AABBCCDDEEFF, S14A: FFEEDDCCBBAA", combinations[^1].Summary);

        var trailers = ClassicEnrollmentEnrollment.BuildSlotTrailers(combinations[0]);
        Assert.Equal(2, trailers.Count);
        Assert.Equal(3, trailers[0].Block);
        Assert.Equal(Convert.FromHexString("112233445566FF078069FFFFFFFFFFFF"), trailers[0].Data);
        Assert.Equal(59, trailers[1].Block);
        Assert.Equal(Convert.FromHexString("001122334455FF078069FFFFFFFFFFFF"), trailers[1].Data);
    }

    [Fact]
    public void ApplyWinningKeysToCard_WritesTrailersAndBlock1AndClearsUnknownFlags()
    {
        var uid = Convert.FromHexString("A1B2C3D4");
        var card = new CardSave
        {
            Name = "Office",
            Tag = TagSpecificType.Mifare1024,
            Uid = uid,
            Sak = 0x08,
            Atqa = [0x04, 0x00],
            Data = [],
        };
        card.Extra.UnknownKeyA.Add(0);
        card.Extra.UnknownKeyB.Add(14);

        var known = ClassicEnrollmentEnrollment.ApplyWinningKeysToCard(card,
        [
            new ClassicEnrollmentKeyEntry(0, MfKeyType.A, Convert.FromHexString("111111111111")),
            new ClassicEnrollmentKeyEntry(14, MfKeyType.B, Convert.FromHexString("222222222222")),
        ]);

        Assert.Equal(64, card.Data.Count);
        Assert.Equal(uid, card.Data[1][..4]);
        Assert.Equal(Convert.FromHexString("111111111111"), card.Data[3][..6]);
        Assert.Equal(Convert.FromHexString("222222222222"), card.Data[59][10..]);
        Assert.DoesNotContain(0, card.Extra.UnknownKeyA);
        Assert.DoesNotContain(14, card.Extra.UnknownKeyB);
        Assert.Equal(2, known.Count);
    }

    [Fact]
    public async Task EmulatorCapture_WhenRememberKnownKeysFalse_DoesNotSaveToKnownCardKeys()
    {
        var store = new MemoryKeyValueStore();
        var dictionaries = new DictionaryLibrary(store);
        var uid = Convert.FromHexString("12345678");
        var logs = Convert.FromHexString(
            "03001234567887654321E6B99E333748C47B030012345678876543215C62D73055F2311D");

        var transport = new CapturingTransport
        {
            Response = req => req.Command switch
            {
                Command.GetActiveSlot => (Status.Success, [0]),
                Command.Mf1GetDetectionCount => (Status.Success, [0, 0, 0, 2]),
                Command.Mf1GetDetectionLog => (Status.Success, logs),
                _ => (Status.Success, Array.Empty<byte>()),
            },
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        var vm = new EmulatorCaptureViewModel(() => client, 1, isMifare: true, dictionaries,
            rememberKnownKeys: false)
        {
            CollectionEnabled = true,
        };

        await vm.RefreshAsync();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!vm.HasKeys && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        Assert.True(vm.HasKeys);
        var entry = Assert.Single(vm.RecoveredKeys);
        Assert.Equal(0, entry.Sector);
        Assert.Equal(MfKeyType.A, entry.KeyType);
        Assert.Equal(new byte[6], entry.Key);
        Assert.Equal(0, dictionaries.KnownKeys.CardCount);
        Assert.Empty(await dictionaries.KnownKeys.ForUidAsync(uid));
    }

    [Fact]
    public async Task ToolsViewModel_ClassicEnrollmentWizard_FullFlow_AutoAdvancesAndSaves()
    {
        var store = new MemoryKeyValueStore();
        var cards = new CardLibrary(store);
        await cards.AddFolderAsync("Work/Doors");
        var dictionaries = new DictionaryLibrary(store);

        var capabilities = Convert.FromHexString("076E"); // Command.DeviceState (1902)
        var transport = new CapturingTransport();
        transport.Response = req => req.Command switch
        {
            Command.GetAppVersion => (Status.Success, [2, 4]),
            Command.GetDeviceModel => (Status.Success, [0]),
            Command.GetDeviceCapabilities => (Status.Success, capabilities),
            Command.DeviceState => (Status.Success, [1, 0, 0, 0, 0, 15, 0, 90, 0]),
            Command.GetActiveSlot => (Status.Success, [0]),
            Command.GetSlotInfo => (Status.Success, new byte[16]),
            Command.GetEnabledSlots => (Status.Success, new byte[16]),
            Command.GetAllSlotNicks => (Status.Success, Array.Empty<byte>()),
            Command.Mf1GetDetectionCount => (Status.Success, [0, 0, 0, 8]),
            Command.Mf1GetDetectionLog => (Status.Success, BuildEightNonceLogs()),
            _ => (Status.Success, Array.Empty<byte>()),
        };

        var device = new DeviceService([new FixedScanner(transport)]);
        await device.ConnectAsync(new TransportCandidate(TransportKind.Tcp, "test-1", "Test Ultra", "127.0.0.1"));

        var tools = new ToolsViewModel(device, dictionaries, cards);
        tools.OpenClassicEnrollmentCommand.Execute(null);
        Assert.Equal(SniffTool.ClassicEnrollment, tools.Tool);
        Assert.True(tools.IsClassicEnrollmentSetup);

        var chosenUid = Convert.FromHexString("DEADBEEF");
        tools.ClassicEnrollmentNewCard = true;
        tools.ClassicEnrollmentUidHex = "DE AD BE EF";
        tools.ClassicEnrollmentSlotOptions[2].SelectCommand.Execute(null); // Select slot 3
        Assert.Equal(3, tools.ClassicEnrollmentSelectedSlot);

        await ((ReactiveCommand<RxVoid, RxVoid>)tools.PrepareClassicEnrollmentSlotCommand).Execute();
        Assert.True(tools.IsClassicEnrollmentCollect);

        // Verify block 1 received a copy of UID and detection was enabled.
        var emuWrites = transport.Requests.Where(r => r.Command == Command.Mf1WriteEmuBlockData).ToList();
        Assert.Contains(emuWrites, r => r.Data[0] == 0 && r.Data.Length >= 21 && r.Data[17..21].SequenceEqual(chosenUid));
        Assert.Contains(transport.Requests, r => r.Command == Command.Mf1SetDetectionEnable && r.Data.SequenceEqual(new byte[] { 1 }));

        // Feed stub recovery keys on capture VM directly by replacing logs recovery or refreshing with stub engine:
        // Wait for polling to read the 8 nonces first, then drive EmulatorCaptureViewModel with known candidate keys.
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (tools.ClassicEnrollmentCapture?.Count is not 8 && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.Equal(8, tools.ClassicEnrollmentCapture!.Count);

        // Inject a stub capture instance with deterministic multi-key candidates across sectors 0 and 14.
        var stubEngine = new StubRecoveryEngine(new Dictionary<(int, byte), ulong>
        {
            [(3, 0x10)] = 0x111111111111UL,
            [(3, 0x30)] = 0x222222222222UL,
            [(59, 0x50)] = 0xAAAAAAAAAAAAUL,
            [(59, 0x70)] = 0xBBBBBBBBBBBBUL,
        });
        var stubCapture = new EmulatorCaptureViewModel(() => device.Client, 3, isMifare: true, dictionaries,
            stubEngine, rememberKnownKeys: false)
        {
            CollectionEnabled = true,
        };
        await stubCapture.RefreshAsync();
        await WaitUntilAsync(() => stubCapture.RecoveredKeys.Count == 4 && !stubCapture.IsRecovering);

        typeof(ToolsViewModel).GetProperty(nameof(ToolsViewModel.ClassicEnrollmentCapture))!
            .SetValue(tools, stubCapture);
        Assert.True(tools.CanProceedToClassicEnrollmentEmulate);

        transport.Requests.Clear();
        await ((ReactiveCommand<RxVoid, RxVoid>)tools.ProceedToClassicEnrollmentEmulateCommand).Execute();
        Assert.True(tools.IsClassicEnrollmentEmulate);

        Assert.Equal(4, tools.ClassicEnrollmentCombinations.Count);
        Assert.Equal(0, tools.ClassicEnrollmentCombinationIndex);
        Assert.Contains(transport.Requests, r => r.Command == Command.Mf1SetDetectionEnable && r.Data.SequenceEqual(new byte[] { 0 }));
        Assert.Contains(transport.Requests, r => r.Command == Command.Mf1SetWriteMode && r.Data.SequenceEqual(new byte[] { (byte)EmulatorWriteMode.Normal }));

        // Simulate reader tap via DeviceStateChanged events -> FieldActive = true then false -> auto-advance to index 1.
        transport.Requests.Clear();
        transport.PushUnsolicited(Command.DeviceStateChanged, [1, 2, 0, 1, 0, 15, 0, 90, 0]);
        await WaitUntilAsync(() => tools.ClassicEnrollmentFieldActive);
        transport.PushUnsolicited(Command.DeviceStateChanged, [1, 2, 0, 0, 0, 15, 0, 90, 0]);
        await WaitUntilAsync(() => tools.ClassicEnrollmentCombinationIndex == 1, timeoutMs: 4000);

        Assert.Equal("S0A: 111111111111, S14A: BBBBBBBBBBBB", tools.ClassicEnrollmentCurrentCombination!.Summary);
        var stepTrailers = transport.Requests.Where(r => r.Command == Command.Mf1WriteEmuBlockData).ToList();
        Assert.Contains(stepTrailers, r => r.Data[0] == 3 && r.Data[1..7].SequenceEqual(Convert.FromHexString("111111111111")));
        Assert.Contains(stepTrailers, r => r.Data[0] == 59 && r.Data[1..7].SequenceEqual(Convert.FromHexString("BBBBBBBBBBBB")));

        // User confirms the door opened -> Step 4, KnownCardKeys saved, SlotConfig saved.
        transport.Requests.Clear();
        await ((ReactiveCommand<RxVoid, RxVoid>)tools.ConfirmClassicEnrollmentOpenedCommand).Execute();
        Assert.True(tools.IsClassicEnrollmentResult);
        Assert.StartsWith("4/4", tools.ClassicEnrollmentStepLabel);
        Assert.Equal("IL DEADBEEF", tools.ClassicEnrollmentResultName);
        Assert.False(tools.IsClassicEnrollmentWriteOpen);
        ((System.Windows.Input.ICommand)tools.ToggleClassicEnrollmentWriteCommand).Execute(null);
        Assert.True(tools.IsClassicEnrollmentWriteOpen);

        Assert.True(tools.ClassicEnrollmentKnownKeysSaved);
        var remembered = await dictionaries.KnownKeys.ForUidAsync(chosenUid);
        Assert.Contains(remembered, k => k.AsSpan().SequenceEqual(Convert.FromHexString("111111111111")));
        Assert.Contains(remembered, k => k.AsSpan().SequenceEqual(Convert.FromHexString("BBBBBBBBBBBB")));
        Assert.Contains(transport.Requests, r => r.Command == Command.SlotDataConfigSave);
        Assert.True(tools.ClassicEnrollmentWriter.WriteGen2Block0);

        // Save new card with custom name and selected folder.
        tools.ClassicEnrollmentResultName = "Front Gate";
        tools.ClassicEnrollmentSelectedFolderOption = new FolderOption("Work/Doors", "Doors");
        Assert.True(tools.CanSaveClassicEnrollmentKeys);
        Assert.Equal("111111111111\nBBBBBBBBBBBB\n", tools.ClassicEnrollmentConfirmedKeysText());

        await ((ReactiveCommand<RxVoid, RxVoid>)tools.SaveClassicEnrollmentKeysToNewDictionaryCommand).Execute();
        var dicts = await dictionaries.GetAllSummariesAsync();
        var createdDict = Assert.Single(dicts);
        Assert.Equal("Front Gate", createdDict.Name);
        Assert.Equal(2, createdDict.KeyCount);

        await ((ReactiveCommand<RxVoid, RxVoid>)tools.SaveClassicEnrollmentCardCommand).Execute();
        Assert.Single(cards.Cards);

        var saved = Assert.Single(cards.Cards);
        Assert.Equal("Front Gate", saved.Name);
        Assert.Equal("Work/Doors", saved.Folder);
        Assert.Equal(chosenUid, saved.Uid);
        Assert.Equal(chosenUid, saved.Data[1][..4]);
        Assert.Equal(Convert.FromHexString("111111111111"), saved.Data[3][..6]);
        Assert.Equal(Convert.FromHexString("BBBBBBBBBBBB"), saved.Data[59][..6]);

        tools.BackCommand.Execute(null);
        Assert.Equal(SniffTool.None, tools.Tool);

        await device.DisconnectAsync();
    }

    [Fact]
    public void ToolsViewModel_ClassicEnrollmentVisibility_HiddenForEveryCulture()
    {
        var store = new MemoryKeyValueStore();
        var tools = new ToolsViewModel(new DeviceService([]), new DictionaryLibrary(store), new CardLibrary(store));
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.False(tools.IsClassicEnrollmentVisible);

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru-RU");
            Assert.False(tools.IsClassicEnrollmentVisible);

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-Hans");
            Assert.False(tools.IsClassicEnrollmentVisible);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public async Task ToolsViewModel_ClassicEnrollmentWizard_ExistingCard_UpdatesCardWithoutDuplicating()
    {
        var store = new MemoryKeyValueStore();
        var cards = new CardLibrary(store);
        var uid = Convert.FromHexString("01020304");
        var existing = new CardSave
        {
            Name = "Office Pass",
            Folder = "Work",
            Tag = TagSpecificType.Mifare1024,
            Uid = uid,
            Sak = 0x08,
            Atqa = [0x04, 0x00],
            Data = Enumerable.Range(0, 64).Select(MifareClassic.BlankBlock).ToList(),
        };
        await cards.AddAsync(existing);
        var dictionaries = new DictionaryLibrary(store);

        var transport = new CapturingTransport
        {
            Response = req => req.Command switch
            {
                Command.GetAppVersion => (Status.Success, [2, 4]),
                Command.GetDeviceModel => (Status.Success, [0]),
                Command.GetDeviceCapabilities => (Status.Success, Array.Empty<byte>()),
                Command.GetActiveSlot => (Status.Success, [0]),
                Command.GetSlotInfo => (Status.Success, new byte[16]),
                Command.GetEnabledSlots => (Status.Success, new byte[16]),
                Command.GetAllSlotNicks => (Status.Success, Array.Empty<byte>()),
                Command.Mf1GetDetectionCount => (Status.Success, [0, 0, 0, 2]),
                Command.Mf1GetDetectionLog => (Status.Success, BuildEightNonceLogs()[..36]),
                _ => (Status.Success, Array.Empty<byte>()),
            },
        };

        var device = new DeviceService([new FixedScanner(transport)]);
        await device.ConnectAsync(new TransportCandidate(TransportKind.Tcp, "test-2", "Test Ultra", "127.0.0.1"));

        var tools = new ToolsViewModel(device, dictionaries, cards);
        tools.OpenClassicEnrollmentCommand.Execute(null);
        tools.ClassicEnrollmentExistingCardMode = true;
        tools.OpenClassicEnrollmentCardPickerCommand.Execute(null);
        await WaitUntilAsync(() => tools.ClassicEnrollmentPickerCards.Count == 1);

        tools.ClassicEnrollmentPickerSelected = tools.ClassicEnrollmentPickerCards[0];
        await WaitUntilAsync(() => !tools.IsClassicEnrollmentPicking && tools.HasClassicEnrollmentSourceCard);
        Assert.Equal("Office Pass", tools.ClassicEnrollmentSourceCardName);

        await ((ReactiveCommand<RxVoid, RxVoid>)tools.PrepareClassicEnrollmentSlotCommand).Execute();
        Assert.True(tools.IsClassicEnrollmentCollect);

        var stubEngine = new StubRecoveryEngine(new Dictionary<(int, byte), ulong>
        {
            [(3, 0x10)] = 0xAABBCCDDEEFFUL,
        });
        var stubCapture = new EmulatorCaptureViewModel(() => device.Client, 1, isMifare: true, dictionaries,
            stubEngine, rememberKnownKeys: false)
        {
            CollectionEnabled = true,
        };
        await stubCapture.RefreshAsync();
        await WaitUntilAsync(() => stubCapture.RecoveredKeys.Count == 1 && !stubCapture.IsRecovering);
        typeof(ToolsViewModel).GetProperty(nameof(ToolsViewModel.ClassicEnrollmentCapture))!
            .SetValue(tools, stubCapture);
        Assert.True(tools.CanProceedToClassicEnrollmentEmulate);

        await ((ReactiveCommand<RxVoid, RxVoid>)tools.ProceedToClassicEnrollmentEmulateCommand).Execute();
        Assert.True(tools.IsClassicEnrollmentEmulate);

        await ((ReactiveCommand<RxVoid, RxVoid>)tools.ConfirmClassicEnrollmentOpenedCommand).Execute();
        Assert.True(tools.IsClassicEnrollmentResult);
        Assert.False(tools.ShowClassicEnrollmentFolderPicker);

        tools.ClassicEnrollmentResultName = "Office Pass Enrolled";
        await ((ReactiveCommand<RxVoid, RxVoid>)tools.SaveClassicEnrollmentCardCommand).Execute();
        Assert.Equal("Office Pass Enrolled", cards.Cards[0].Name);

        var updated = Assert.Single(cards.Cards);
        Assert.Equal(existing.Id, updated.Id);
        Assert.Equal("Work", updated.Folder);
        Assert.Equal(uid, updated.Data[1][..4]);
        Assert.Equal(Convert.FromHexString("AABBCCDDEEFF"), updated.Data[3][..6]);

        await device.DisconnectAsync();
    }

    [Fact]
    public async Task ToolsViewModel_ClassicEnrollmentWizard_AllowsProceedingWhileRemainingNoncesRecoverAndCancelsBackgroundWork()
    {
        var store = new MemoryKeyValueStore();
        var cards = new CardLibrary(store);
        var dictionaries = new DictionaryLibrary(store);
        var transport = new CapturingTransport
        {
            Response = req => req.Command switch
            {
                Command.GetAppVersion => (Status.Success, [2, 4]),
                Command.GetDeviceModel => (Status.Success, [0]),
                Command.GetDeviceCapabilities => (Status.Success, Array.Empty<byte>()),
                Command.GetActiveSlot => (Status.Success, [0]),
                Command.GetSlotInfo => (Status.Success, new byte[16]),
                Command.GetEnabledSlots => (Status.Success, new byte[16]),
                Command.GetAllSlotNicks => (Status.Success, Array.Empty<byte>()),
                Command.Mf1GetDetectionCount => (Status.Success, [0, 0, 0, 4]),
                Command.Mf1GetDetectionLog => (Status.Success, BuildEightNonceLogs()[..72]),
                _ => (Status.Success, Array.Empty<byte>()),
            },
        };

        var device = new DeviceService([new FixedScanner(transport)]);
        await device.ConnectAsync(new TransportCandidate(TransportKind.Tcp, "test-3", "Test Ultra", "127.0.0.1"));

        var tools = new ToolsViewModel(device, dictionaries, cards);
        tools.OpenClassicEnrollmentCommand.Execute(null);
        await ((ReactiveCommand<RxVoid, RxVoid>)tools.PrepareClassicEnrollmentSlotCommand).Execute();

        var secondCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new FirstThenHangEngine(secondCancelled);
        var capture = new EmulatorCaptureViewModel(() => device.Client, 1, isMifare: true, dictionaries,
            engine, rememberKnownKeys: false)
        {
            CollectionEnabled = true,
        };
        typeof(ToolsViewModel).GetProperty(nameof(ToolsViewModel.ClassicEnrollmentCapture))!
            .SetValue(tools, capture);

        await capture.RefreshAsync();
        await WaitUntilAsync(() => capture.HasKeys && capture.IsRecovering);
        Assert.True(tools.CanProceedToClassicEnrollmentEmulate);

        await ((ReactiveCommand<RxVoid, RxVoid>)tools.ProceedToClassicEnrollmentEmulateCommand).Execute();
        Assert.True(tools.IsClassicEnrollmentEmulate);
        Assert.False(capture.IsRecovering);
        await secondCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await device.DisconnectAsync();
    }

    private sealed class FirstThenHangEngine(TaskCompletionSource secondCancelled) : IKeyRecoveryEngine
    {
        private int _calls;

        public Task<IReadOnlyList<ulong>> RecoverAsync(KeyRecoveryRequest request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == 1)
                return Task.FromResult<IReadOnlyList<ulong>>([0x112233445566UL]);
            var tcs = new TaskCompletionSource<IReadOnlyList<ulong>>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() =>
            {
                secondCancelled.TrySetResult();
                tcs.TrySetCanceled(ct);
            });
            return tcs.Task;
        }
    }

    private static byte[] BuildEightNonceLogs()
    {
        var uid = Convert.FromHexString("DEADBEEF");
        byte[] MakeRecord(byte block, byte seed) =>
        [
            block, 0x00,
            uid[0], uid[1], uid[2], uid[3],
            seed, 0x01, 0x02, 0x03,
            seed, 0x11, 0x22, 0x33,
            seed, 0x44, 0x55, 0x66,
        ];
        return
        [
            .. MakeRecord(3, 0x10),
            .. MakeRecord(3, 0x20),
            .. MakeRecord(3, 0x30),
            .. MakeRecord(3, 0x40),
            .. MakeRecord(59, 0x50),
            .. MakeRecord(59, 0x60),
            .. MakeRecord(59, 0x70),
            .. MakeRecord(59, 0x80),
        ];
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2500)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.True(condition());
    }
}
