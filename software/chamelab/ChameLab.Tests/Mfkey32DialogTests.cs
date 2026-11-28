using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.Transport;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

public class Mfkey32DialogTests
{
    private static CardSave MakeClassicCard(string name = "Badge") => new()
    {
        Name = name,
        Tag = TagSpecificType.Mifare1024,
        Uid = [0x12, 0x34, 0x56, 0x78],
        Sak = 0x08,
        Atqa = [0x04, 0x00],
        Data = Enumerable.Range(0, 64).Select(MifareClassic.BlankBlock).ToList(),
    };

    [Fact]
    public async Task CardAlreadyInSlotSkipsStep1WaitsForCardAfterComputeAndAutoStarts()
    {
        var transport = new WizardTransport
        {
            Slot3Type = TagSpecificType.Mifare1024,
            Slot3Enabled = true,
            Slot3Nick = "Badge",
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        var card = MakeClassicCard();
        var store = new MemoryKeyValueStore();
        var dictionaries = new DictionaryLibrary(store);
        CardSave? autoStartedFor = null;
        var keysSavedCount = 0;

        var dialog = new Mfkey32DialogViewModel(
            client: () => client,
            isConnected: () => true,
            isHostBusy: () => false,
            getCachedSlots: () => Array.Empty<SlotInfo>(),
            onSlotsUpdated: _ => { },
            dictionaries: dictionaries,
            onStartAuto: c =>
            {
                autoStartedFor = c;
                return Task.CompletedTask;
            },
            onKeysSaved: () => keysSavedCount++,
            reportError: _ => { },
            engine: new FixedEngine([0xA0A1A2A3A4A5]),
            pollInterval: TimeSpan.FromMilliseconds(15));

        await dialog.OpenAsync(card);

        // Card already exists in Slot 3 -> automatically activates Slot 3 and skips Step 1.
        Assert.True(dialog.IsOpen);
        Assert.Equal(Mfkey32WizardStep.CollectNonces, dialog.Step);
        Assert.False(dialog.CanComputeKeys);
        Assert.DoesNotContain(transport.GetRequests(), r => r.Command == Command.Mf1WriteEmuBlockData);
        Assert.Equal(DeviceMode.Tag, transport.Mode);
        Assert.Equal(2, transport.ActiveSlotZeroBased);
        Assert.Equal((byte)EmulatorWriteMode.Denied, transport.WriteMode);
        Assert.True(transport.DetectionEnabled);

        // 1 authentication -> still cannot compute.
        transport.Logs =
        [
            BuildDetectionLog(block: 0, keyType: 0, uid: "12345678", nt: "87654321", nr: "E6B99E33", ar: "3748C47B"),
        ];
        await WaitUntilAsync(() => dialog.CapturedCount == 1);
        Assert.False(dialog.CanComputeKeys);
        var singleGroup = Assert.Single(dialog.NonceGroups);
        Assert.False(singleGroup.IsReady);

        // 2nd distinct authentication on the same block & key type -> Compute becomes available.
        transport.Logs =
        [
            BuildDetectionLog(block: 0, keyType: 0, uid: "12345678", nt: "87654321", nr: "E6B99E33", ar: "3748C47B"),
            BuildDetectionLog(block: 0, keyType: 0, uid: "12345678", nt: "87654321", nr: "5C62D730", ar: "55F2311D"),
        ];
        await WaitUntilAsync(() => dialog.CapturedCount == 2 && dialog.CanComputeKeys);
        var readyGroup = Assert.Single(dialog.NonceGroups);
        Assert.True(readyGroup.IsReady);

        // Step 2 -> Compute -> Step 4 (WaitForCard) while card is not yet on the reader.
        dialog.ComputeKeysCommand.Execute(null);
        await WaitUntilAsync(() => dialog.Step == Mfkey32WizardStep.WaitForCard);

        Assert.Equal(DeviceMode.Reader, transport.Mode);
        Assert.False(transport.DetectionEnabled);
        Assert.Equal((byte)EmulatorWriteMode.Normal, transport.WriteMode);

        var keyItem = Assert.Single(dialog.RecoveredKeys);
        Assert.Equal(0, keyItem.Sector);
        Assert.Equal(MfKeyType.A, keyItem.KeyType);
        Assert.Equal("A0 A1 A2 A3 A4 A5", keyItem.KeyHex);
        Assert.Equal(1, keysSavedCount);
        Assert.Contains(dictionaries.KnownKeys.ForUid(card.Uid), k => Convert.ToHexString(k) == "A0A1A2A3A4A5");
        Assert.Null(autoStartedFor);
        Assert.True(dialog.IsOpen);

        // Presenting the original card on the reader automatically closes the wizard and launches Auto.
        transport.OriginalCardPresent = true;
        await WaitUntilAsync(() => !dialog.IsOpen && autoStartedFor is not null);
        Assert.Same(card, autoStartedFor);
    }

    [Fact]
    public async Task MissingCardOpensSlotPickerAndClosingDuringWaitForCardCancelsAuto()
    {
        var transport = new WizardTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        var autoStarted = false;
        var dialog = new Mfkey32DialogViewModel(
            client: () => client,
            isConnected: () => true,
            isHostBusy: () => false,
            getCachedSlots: () => Array.Empty<SlotInfo>(),
            onSlotsUpdated: _ => { },
            dictionaries: new DictionaryLibrary(new MemoryKeyValueStore()),
            onStartAuto: _ =>
            {
                autoStarted = true;
                return Task.CompletedTask;
            },
            onKeysSaved: () => { },
            reportError: _ => { },
            engine: new FixedEngine([0xA0A1A2A3A4A5]),
            pollInterval: TimeSpan.FromMilliseconds(15));

        await dialog.OpenAsync(MakeClassicCard());

        // Card not in any slot -> remains on Step 1 showing all 8 slots.
        Assert.True(dialog.IsOpen);
        Assert.Equal(Mfkey32WizardStep.SelectSlot, dialog.Step);
        Assert.Equal(8, dialog.SlotTargets.Count);

        dialog.SelectSlotCommand.Execute(dialog.SlotTargets[0]);
        await WaitUntilAsync(() => dialog.Step == Mfkey32WizardStep.CollectNonces);

        transport.Logs =
        [
            BuildDetectionLog(block: 0, keyType: 0, uid: "12345678", nt: "87654321", nr: "E6B99E33", ar: "3748C47B"),
            BuildDetectionLog(block: 0, keyType: 0, uid: "12345678", nt: "87654321", nr: "5C62D730", ar: "55F2311D"),
        ];
        await WaitUntilAsync(() => dialog.CanComputeKeys);

        dialog.ComputeKeysCommand.Execute(null);
        await WaitUntilAsync(() => dialog.Step == Mfkey32WizardStep.WaitForCard);
        Assert.False(autoStarted);

        await dialog.CloseAsync();
        Assert.False(dialog.IsOpen);
        Assert.False(autoStarted);
    }

    [Fact]
    public async Task ClosingAtStep2CancelsPollingAndRestoresOriginalDeviceState()
    {
        var transport = new WizardTransport
        {
            Mode = DeviceMode.Reader,
            ActiveSlotZeroBased = 1,
            WriteMode = (byte)EmulatorWriteMode.Deceive,
            DetectionEnabled = false,
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        var card = MakeClassicCard("NewCard");
        var dictionaries = new DictionaryLibrary(new MemoryKeyValueStore());
        IReadOnlyList<SlotInfo> latestSlots = Array.Empty<SlotInfo>();

        var dialog = new Mfkey32DialogViewModel(
            client: () => client,
            isConnected: () => true,
            isHostBusy: () => false,
            getCachedSlots: () => Array.Empty<SlotInfo>(),
            onSlotsUpdated: s => latestSlots = s,
            dictionaries: dictionaries,
            onStartAuto: _ => Task.CompletedTask,
            onKeysSaved: () => { },
            reportError: _ => { },
            engine: new FixedEngine([]),
            pollInterval: TimeSpan.FromMilliseconds(15));

        await dialog.OpenAsync(card);
        Assert.Equal(Mfkey32WizardStep.SelectSlot, dialog.Step);
        dialog.SelectSlotCommand.Execute(dialog.SlotTargets[0]); // Empty slot 1 -> uploads card
        await WaitUntilAsync(() => dialog.Step == Mfkey32WizardStep.CollectNonces);

        Assert.Contains(transport.GetRequests(), r => r.Command == Command.Mf1WriteEmuBlockData);
        Assert.Equal(DeviceMode.Tag, transport.Mode);
        Assert.True(transport.DetectionEnabled);

        await dialog.CloseAsync();

        Assert.False(dialog.IsOpen);
        Assert.Equal(DeviceMode.Reader, transport.Mode);
        Assert.Equal(1, transport.ActiveSlotZeroBased);
        Assert.Equal((byte)EmulatorWriteMode.Deceive, transport.WriteMode);
        Assert.False(transport.DetectionEnabled);
        Assert.NotEmpty(latestSlots);
    }

    [Fact]
    public async Task NoRecoveredKeysAllowsCollectingAgainPreservingCapturedAuths()
    {
        var transport = new WizardTransport
        {
            Slot3Type = TagSpecificType.Mifare1024,
            Slot3Enabled = true,
            Slot3Nick = "Badge",
        };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        var dialog = new Mfkey32DialogViewModel(
            client: () => client,
            isConnected: () => true,
            isHostBusy: () => false,
            getCachedSlots: () => Array.Empty<SlotInfo>(),
            onSlotsUpdated: _ => { },
            dictionaries: new DictionaryLibrary(new MemoryKeyValueStore()),
            onStartAuto: _ => Task.CompletedTask,
            onKeysSaved: () => { },
            reportError: _ => { },
            engine: new FixedEngine([]),
            pollInterval: TimeSpan.FromMilliseconds(15));

        await dialog.OpenAsync(MakeClassicCard());
        Assert.Equal(Mfkey32WizardStep.CollectNonces, dialog.Step);

        transport.Logs =
        [
            BuildDetectionLog(block: 0, keyType: 0, uid: "12345678", nt: "87654321", nr: "E6B99E33", ar: "3748C47B"),
            BuildDetectionLog(block: 0, keyType: 0, uid: "12345678", nt: "87654321", nr: "5C62D730", ar: "55F2311D"),
        ];
        await WaitUntilAsync(() => dialog.CanComputeKeys);

        dialog.ComputeKeysCommand.Execute(null);
        await WaitUntilAsync(() => dialog.Step == Mfkey32WizardStep.ComputeKeys && dialog.NoKeysFound);
        Assert.True(dialog.CanCollectAgain);

        dialog.CollectAgainCommand.Execute(null);
        await WaitUntilAsync(() => dialog.Step == Mfkey32WizardStep.CollectNonces || dialog.ErrorText is not null);
        Assert.Null(dialog.ErrorText);
        Assert.Equal(Mfkey32WizardStep.CollectNonces, dialog.Step);
        Assert.Equal(2, dialog.CapturedCount);
        Assert.True(transport.DetectionEnabled);

        await dialog.CloseAsync();
        Assert.False(transport.DetectionEnabled);
    }

    [Fact]
    public async Task AutoTriggeredFromWizardRunsWithoutDictionaryKeys()
    {
        var transport = new AutoNoDictTransport();
        var device = new DeviceService([new FakeScanner(transport)]);
        await device.ConnectAsync(new TransportCandidate(TransportKind.Tcp, "test", "Auto test"));

        var store = new MemoryKeyValueStore();
        var library = new CardLibrary(store);
        var dictionaries = new DictionaryLibrary(store);

        // User dictionary containing a sentinel key that MUST NOT be searched when Auto starts from mfkey32.
        var dict = new KeyDictionary { Name = "UserDict" };
        dict.Keys.Add(Convert.FromHexString("BAD111BAD222"));
        dictionaries.Add(dict);

        var card = new CardSave
        {
            Name = "Mini",
            Tag = TagSpecificType.MifareMini,
            Uid = [0x12, 0x34, 0x56, 0x78],
            Sak = 0x09,
            Atqa = [0x04, 0x00],
            Data = Enumerable.Range(0, 20).Select(MifareClassic.BlankBlock).ToList(),
        };
        library.Add(card);

        // Save known UID key (as Step 3 of the mfkey32 wizard does).
        dictionaries.KnownKeys.RememberPosition(card.Uid, 0, MfKeyType.A, Convert.FromHexString("A0A1A2A3A4A5"), card.Tag);

        var vm = new CardsViewModel(device, library, dictionaries);
        vm.OpenCard(card.Id);

        var method = typeof(CardsViewModel).GetMethod("StartAutoFromMfkey32Async",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(vm, [card])!;

        Assert.DoesNotContain(transport.TestedKeys, k => k == "BAD111BAD222");
        Assert.Contains(transport.TestedKeys, k => k == "A0A1A2A3A4A5");

        await device.DisconnectAsync();
    }

    private static byte[] BuildDetectionLog(byte block, byte keyType, string uid, string nt, string nr, string ar)
    {
        var bytes = new byte[18];
        bytes[0] = block;
        bytes[1] = keyType;
        Convert.FromHexString(uid).CopyTo(bytes, 2);
        Convert.FromHexString(nt).CopyTo(bytes, 6);
        Convert.FromHexString(nr).CopyTo(bytes, 10);
        Convert.FromHexString(ar).CopyTo(bytes, 14);
        return bytes;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out waiting for dialog condition.");
            await Task.Delay(15);
        }
    }

    private sealed class FixedEngine(IReadOnlyList<ulong> result) : IKeyRecoveryEngine
    {
        public Task<IReadOnlyList<ulong>> RecoverAsync(KeyRecoveryRequest request, CancellationToken ct) =>
            Task.FromResult(result);
    }

    private sealed class FakeScanner(ITransport transport) : ITransportScanner
    {
        public TransportKind Kind => TransportKind.Tcp;
        public string DisplayName => "Fake";
        public AutoScan AutoScan => AutoScan.Never;
        public Task<IReadOnlyList<TransportCandidate>> ScanAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TransportCandidate>>([]);
        public ITransport Create(TransportCandidate candidate) => transport;
    }

    private sealed class WizardTransport : ITransport
    {
        private readonly Channel<byte[]> _replies = Channel.CreateUnbounded<byte[]>();
        private readonly FrameParser _parser = new();
        private readonly List<ChameleonFrame> _requests = [];

        public IReadOnlyList<ChameleonFrame> GetRequests()
        {
            lock (_requests) return _requests.ToArray();
        }

        public DeviceMode Mode { get; set; } = DeviceMode.Reader;
        public int ActiveSlotZeroBased { get; set; }
        public byte WriteMode { get; set; } = (byte)EmulatorWriteMode.Normal;
        public bool DetectionEnabled { get; set; }
        public bool OriginalCardPresent { get; set; }
        public TagSpecificType Slot3Type { get; set; }
        public bool Slot3Enabled { get; set; }
        public string Slot3Nick { get; set; } = string.Empty;
        public IReadOnlyList<byte[]> Logs { get; set; } = Array.Empty<byte[]>();

        public TransportKind Kind => TransportKind.Tcp;
        public string DisplayName => "Wizard test";
        public bool IsConnected => true;

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            foreach (var request in _parser.Push(data))
            {
                lock (_requests) _requests.Add(request);
                byte[] payload = [];
                var status = Status.Success;

                switch (request.Command)
                {
                    case Command.GetDeviceMode:
                        payload = [(byte)Mode];
                        break;
                    case Command.ChangeDeviceMode:
                        Mode = (DeviceMode)request.Data[0];
                        break;
                    case Command.GetActiveSlot:
                        payload = [(byte)ActiveSlotZeroBased];
                        break;
                    case Command.SetActiveSlot:
                        ActiveSlotZeroBased = request.Data[0];
                        break;
                    case Command.GetSlotInfo:
                        payload = new byte[32];
                        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(8), (ushort)Slot3Type);
                        break;
                    case Command.GetEnabledSlots:
                        payload = new byte[16];
                        payload[4] = (byte)(Slot3Enabled ? 1 : 0);
                        break;
                    case Command.GetAllSlotNicks:
                    {
                        var buf = new List<byte>();
                        for (var s = 0; s < 8; s++)
                        {
                            if (s == 2 && !string.IsNullOrEmpty(Slot3Nick))
                            {
                                var nick = Encoding.UTF8.GetBytes(Slot3Nick);
                                buf.Add((byte)nick.Length);
                                buf.AddRange(nick);
                            }
                            else
                            {
                                buf.Add(0);
                            }

                            buf.Add(0);
                        }

                        payload = [.. buf];
                        break;
                    }
                    case Command.Hf14aGetAntiCollData:
                        payload = [4, 0x12, 0x34, 0x56, 0x78, 4, 0, 8, 0];
                        break;
                    case Command.Hf14aScan:
                        if (OriginalCardPresent)
                        {
                            status = Status.HfTagOk;
                            payload = [4, 0x12, 0x34, 0x56, 0x78, 4, 0, 8, 0];
                        }
                        else
                        {
                            status = Status.HfTagNo;
                        }
                        break;
                    case Command.Mf1GetEmulatorConfig:
                        payload = [(byte)(DetectionEnabled ? 1 : 0), 0, 0, 0, WriteMode];
                        break;
                    case Command.Mf1SetWriteMode:
                        WriteMode = request.Data[0];
                        break;
                    case Command.Mf1SetDetectionEnable:
                        DetectionEnabled = request.Data[0] != 0;
                        break;
                    case Command.Mf1GetDetectionCount:
                        payload = new byte[4];
                        BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)Logs.Count);
                        break;
                    case Command.Mf1GetDetectionLog:
                    {
                        var offset = BinaryPrimitives.ReadInt32BigEndian(request.Data);
                        payload = Logs.Skip(offset).SelectMany(x => x).ToArray();
                        break;
                    }
                }

                _replies.Writer.TryWrite(FrameCodec.Encode(request.Command, payload, (ushort)status));
            }

            return Task.CompletedTask;
        }

        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var reply = await _replies.Reader.ReadAsync(ct);
            reply.CopyTo(buffer);
            return reply.Length;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AutoNoDictTransport : ITransport
    {
        private readonly Channel<byte[]> _replies = Channel.CreateUnbounded<byte[]>();
        private readonly FrameParser _parser = new();
        private readonly byte[] _knownKey = Convert.FromHexString("A0A1A2A3A4A5");
        private readonly byte[] _blockZero = Convert.FromHexString("12345678000804000000000000000000");

        public List<string> TestedKeys { get; } = [];

        public TransportKind Kind => TransportKind.Tcp;
        public string DisplayName => "Auto no-dict test";
        public bool IsConnected => true;

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            foreach (var request in _parser.Push(data))
            {
                byte[] payload = [];
                var status = Status.Success;

                switch (request.Command)
                {
                    case Command.GetAppVersion:
                        payload = [0, 1];
                        break;
                    case Command.GetDeviceModel:
                        payload = [0];
                        break;
                    case Command.GetDeviceChipId:
                        payload = [1, 2, 3, 4, 5, 6, 7, 8];
                        break;
                    case Command.GetDeviceMode:
                        payload = [(byte)DeviceMode.Reader];
                        break;
                    case Command.GetSlotInfo:
                        payload = new byte[32];
                        break;
                    case Command.GetEnabledSlots:
                        payload = new byte[16];
                        break;
                    case Command.GetSlotTagNick:
                        status = Status.FlashReadFail;
                        break;
                    case Command.Hf14aScan:
                        status = Status.HfTagOk;
                        payload = [4, 0x12, 0x34, 0x56, 0x78, 4, 0, 8, 0];
                        break;
                    case Command.Mf1CheckKeysOfSectors:
                    {
                        var mask = request.Data[..10];
                        var keys = request.Data[10..];
                        var foundMask = new byte[10];
                        var foundKeys = new byte[80 * 6];
                        for (var offset = 0; offset + 6 <= keys.Length; offset += 6)
                        {
                            var key = keys.AsSpan(offset, 6);
                            TestedKeys.Add(Convert.ToHexString(key));
                            if (key.SequenceEqual(_knownKey))
                            {
                                Array.Copy(mask, foundMask, 10);
                                for (var bit = 0; bit < 80; bit++)
                                    _knownKey.CopyTo(foundKeys.AsSpan(bit * 6));
                            }
                        }

                        status = Status.HfTagOk;
                        payload = [.. foundMask, .. foundKeys];
                        break;
                    }
                    case Command.Mf1AuthOneKeyBlock:
                    {
                        var key = request.Data[2..8];
                        TestedKeys.Add(Convert.ToHexString(key));
                        status = key.SequenceEqual(_knownKey) ? Status.HfTagOk : Status.MfErrAuth;
                        break;
                    }
                    case Command.Mf1ReadOneBlock:
                    {
                        var key = request.Data[2..8];
                        TestedKeys.Add(Convert.ToHexString(key));
                        if (key.SequenceEqual(_knownKey))
                        {
                            status = Status.HfTagOk;
                            payload = _blockZero;
                        }
                        else
                        {
                            status = Status.MfErrAuth;
                        }
                        break;
                    }
                    case Command.Mf1DetectPrng:
                        status = Status.HfTagOk;
                        payload = [0];
                        break;
                }

                _replies.Writer.TryWrite(FrameCodec.Encode(request.Command, payload, (ushort)status));
            }

            return Task.CompletedTask;
        }

        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var reply = await _replies.Reader.ReadAsync(ct);
            reply.CopyTo(buffer);
            return reply.Length;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
