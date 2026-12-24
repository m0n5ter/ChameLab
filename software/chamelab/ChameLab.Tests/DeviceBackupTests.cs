using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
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

public sealed class DeviceBackupTests
{
    [Fact]
    public void DeviceBackupRoundTripsThroughJson()
    {
        var mfcCard = new CardSave
        {
            Name = "Work Badge",
            Tag = TagSpecificType.Mifare1024,
            Uid = [0xDE, 0xAD, 0xBE, 0xEF],
            Atqa = [0x04, 0x00],
            Sak = 0x08,
            Color = "#00C853",
            Data = Enumerable.Range(0, 64).Select(i => Enumerable.Repeat((byte)i, 16).ToArray()).ToList(),
        };
        var ulCard = new CardSave
        {
            Name = "Transit",
            Tag = TagSpecificType.Ntag213,
            Uid = [0x04, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66],
            Atqa = [0x44, 0x00],
            Sak = 0x00,
            Color = "#2979FF",
            Data = Enumerable.Range(0, 45).Select(i => new byte[] { (byte)i, 1, 2, 3 }).ToList(),
        };
        ulCard.Extra.UltralightVersion = [0x00, 0x04, 0x04, 0x02, 0x01, 0x00, 0x0F, 0x03];
        ulCard.Extra.UltralightSignature = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        ulCard.Extra.UltralightCounters.Add(42);

        var lfCard = new CardSave
        {
            Name = "Door EM",
            Tag = TagSpecificType.Em410x,
            Uid = [0x12, 0x34, 0x56, 0x78, 0x9A],
            Color = "#FFB300",
        };
        var cycle = new LfCardCycle([
            new LfCycleCard(TagSpecificType.HidProx, Enumerable.Range(1, TagSpecificType.HidProx.LfIdLength()).Select(i => (byte)i).ToArray(), 134200),
            new LfCycleCard(TagSpecificType.Viking, [0xAA, 0xBB, 0xCC, 0xDD], 125000),
        ])
        {
            Mode = LfCycleMode.WhilePresent,
            Bursts = 3,
            GapSteps = 5,
            PrimaryFrequencyHz = 128000,
        };

        var slots = new List<SlotContent>
        {
            new(1,
                new SlotSide(mfcCard, "Work", "#00C853", true),
                new SlotSide(lfCard, "Door", "#FFB300", false),
                new SlotEmulatorSettings(
                    new Mf1EmulatorSettings(true, false, true, true, EmulatorWriteMode.Shadow, MifareClassicPrngType.Static, true, 0x11223344),
                    null),
                cycle),
            new(2,
                new SlotSide(ulCard, "NTAG", null, true),
                null,
                new SlotEmulatorSettings(null, new Mf0EmulatorSettings(true, EmulatorWriteMode.Denied, true)),
                null),
        };
        for (var i = 3; i <= 8; i++)
            slots.Add(new SlotContent(i, null, null, SlotEmulatorSettings.None, null));

        var original = new DeviceBackup(
            ExportedAt: new DateTimeOffset(2026, 12, 7, 11, 30, 0, TimeSpan.Zero),
            ChipId: "AABBCCDDEEFF0011",
            Model: DeviceModel.Ultra,
            FirmwareVersion: "v2.4.42-cl",
            ActiveSlot: 2,
            Mode: DeviceMode.Reader,
            Settings: new DeviceSettingsBackup(
                AnimationMode.Symmetric,
                30,
                ButtonPressFunction.NextSlot,
                ButtonPressFunction.PrevSlot,
                ButtonPressFunction.Battery,
                ButtonPressFunction.FieldGen,
                LongPressThreshold: 750,
                BlePairingEnabled: true,
                BlePin: "654321",
                ButtonWakeLock: true),
            Slots: slots);

        var bytes = original.ToBytes();
        var restored = DeviceBackup.FromBytes(bytes);

        Assert.Equal(original.ChipId, restored.ChipId);
        Assert.Equal(original.Model, restored.Model);
        Assert.Equal(original.FirmwareVersion, restored.FirmwareVersion);
        Assert.Equal(original.ActiveSlot, restored.ActiveSlot);
        Assert.Equal(original.Mode, restored.Mode);
        Assert.Equal(original.Settings, restored.Settings);
        Assert.Equal(8, restored.Slots.Count);

        var s1 = restored.Slots[0];
        Assert.NotNull(s1.Hf);
        Assert.True(CardSave.ContentEquals(mfcCard, s1.Hf!.Card));
        Assert.Equal("Work", s1.Hf.Nick);
        Assert.Equal("#00C853", s1.Hf.Color);
        Assert.True(s1.Hf.Enabled);
        Assert.NotNull(s1.Lf);
        Assert.True(CardSave.ContentEquals(lfCard, s1.Lf!.Card));
        Assert.False(s1.Lf.Enabled);
        Assert.Equal(original.Slots[0].Emulator, s1.Emulator);
        Assert.NotNull(s1.LfCycle);
        Assert.True(cycle.SameAs(s1.LfCycle!));

        var s2 = restored.Slots[1];
        Assert.NotNull(s2.Hf);
        Assert.True(CardSave.ContentEquals(ulCard, s2.Hf!.Card));
        Assert.Null(s2.Hf.Color);
        Assert.Null(s2.Lf);
        Assert.Equal(original.Slots[1].Emulator, s2.Emulator);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"format\":\"chamelab-backup\",\"version\":1}")]
    [InlineData("{\"format\":\"chamelab-device-backup\",\"version\":99,\"settings\":{},\"slots\":[]}")]
    [InlineData("not json")]
    public void FromBytesRejectsInvalidBackup(string json)
    {
        Assert.Throws<FormatException>(() => DeviceBackup.FromBytes(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void PendingFirmwareBackupStoreMatchesChipIdAndClears()
    {
        var store = new MemoryKeyValueStore();
        var backup = new DeviceBackup(
            DateTimeOffset.UtcNow,
            "CHIP-01",
            DeviceModel.Ultra,
            "v2.4.41-cl",
            1,
            DeviceMode.Tag,
            new DeviceSettingsBackup(AnimationMode.Full, 15, ButtonPressFunction.NextSlot,
                ButtonPressFunction.PrevSlot, ButtonPressFunction.None, ButtonPressFunction.None),
            Enumerable.Range(1, 8).Select(i => new SlotContent(i, null, null, SlotEmulatorSettings.None, null)).ToList());

        DeviceBackupService.SavePendingFirmwareBackup(store, backup);

        Assert.Null(DeviceBackupService.TryLoadPendingFirmwareBackup(store, "OTHER-CHIP"));
        Assert.Null(DeviceBackupService.TryLoadPendingFirmwareBackup(store, null));
        var loaded = DeviceBackupService.TryLoadPendingFirmwareBackup(store, "chip-01");
        Assert.NotNull(loaded);
        Assert.Equal("CHIP-01", loaded!.ChipId);

        DeviceBackupService.ClearPendingFirmwareBackup(store);
        Assert.Null(DeviceBackupService.TryLoadPendingFirmwareBackup(store, "CHIP-01"));
    }

    [Fact]
    public async Task FirmwareUpdateRequiresExplicitConsentAfterBackupFailure()
    {
        var oldTransport = new FakeChameleonTransport();
        var flashed = false;
        var device = new DeviceService([new FakeScanner(_ => flashed ? new FakeChameleonTransport() : oldTransport)]);
        await device.ConnectAsync(new TransportCandidate(TransportKind.Serial, "dev-1", "Chameleon", null));
        var service = new FirmwareUpdateService(device, [new FakeDfuLocator(() => flashed = true)]);
        var attempts = 0;
        var vm = new FirmwareUpdateViewModel(device, service, new MemoryKeyValueStore(), () =>
        {
            attempts++;
            throw new NotSupportedException("Unsupported slot command");
        });

        Assert.True(vm.LoadPackageFile("ultra-dfu-app.zip", BuildFakeDfuZip()));
        await vm.InstallAsync();
        Assert.True(vm.BackupFailed);
        Assert.False(oldTransport.EnteredBootloader);
        await vm.InstallAsync();
        Assert.Equal(2, attempts);
        Assert.False(flashed);

        await vm.InstallWithoutBackupAsync();
        Assert.True(flashed);
        Assert.Equal(2, attempts);
        Assert.Equal(FirmwareDialog.Done, vm.Dialog);
        await device.DisconnectAsync();
    }

    [Fact]
    public async Task FirmwareUpdateCanFlashBootloaderWithoutApplicationConnection()
    {
        var flashed = false;
        var device = new DeviceService([]);
        var service = new FirmwareUpdateService(device, [new FakeDfuLocator(() => flashed = true)]);
        var vm = new FirmwareUpdateViewModel(device, service, new MemoryKeyValueStore());

        Assert.True(vm.LoadPackageFile("ultra-dfu-app.zip", BuildFakeDfuZip(), TransportKind.Serial));
        await vm.InstallAsync();

        Assert.True(flashed);
        Assert.Equal(FirmwareDialog.Done, vm.Dialog);
        Assert.Null(device.Client);
    }

    [Fact]
    public async Task FirmwareUpdateExportsBeforeFlashAndRestoresAfterReconnect()
    {
        var acquired = 0;
        var released = 0;
        var awakeDuringExport = false;
        var awakeDuringFlash = false;
        var awakeDuringRestore = false;
        var wakeLock = new WakeLockService(() =>
        {
            acquired++;
            return Task.FromResult<IAsyncDisposable?>(WakeLockService.ReleaseWith(() =>
            {
                released++;
                return ValueTask.CompletedTask;
            }));
        });

        var store = new MemoryKeyValueStore();
        var oldTransport = new FakeChameleonTransport
        {
            ChipId = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88],
            Mode = DeviceMode.Reader,
            ActiveSlot = 2,
            SleepTimeout = 40,
            Animation = AnimationMode.Minimal,
            OnCommand = cmd =>
            {
                if (cmd == Command.GetAllSlotNicks)
                    awakeDuringExport = acquired == 1 && released == 0;
            },
        };
        oldTransport.Slots[1].HfType = TagSpecificType.MifareMini;
        oldTransport.Slots[1].HfEnabled = true;
        oldTransport.Slots[1].HfNick = "PreUpdateCard";
        oldTransport.Slots[1].HfUid = [0xAA, 0xBB, 0xCC, 0xDD];

        // Post-flash device starts fresh (as if FDS was reset/reformatted by new firmware).
        var newTransport = new FakeChameleonTransport
        {
            ChipId = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88],
            GitVersion = "v2.4.43-cl",
            Mode = DeviceMode.Tag,
            ActiveSlot = 1,
            SleepTimeout = 8,
            Animation = AnimationMode.Full,
            OnCommand = cmd =>
            {
                if (cmd == Command.SaveSettings)
                    awakeDuringRestore = acquired == 1 && released == 0;
            },
        };

        var flashed = false;
        var scanner = new FakeScanner(c => flashed ? newTransport : oldTransport);
        var device = new DeviceService([scanner]);
        await device.ConnectAsync(new TransportCandidate(TransportKind.Serial, "dev-1", "Chameleon", null));

        var dfuLocator = new FakeDfuLocator(() =>
        {
            awakeDuringFlash = acquired == 1 && released == 0;
            flashed = true;
        });
        var service = new FirmwareUpdateService(device, [dfuLocator], wakeLock)
        {
            ReconnectTimeout = TimeSpan.FromSeconds(5),
        };
        var flushed = false;
        var restoredEventFired = false;
        var vm = new FirmwareUpdateViewModel(device, service, store, () => { flushed = true; return Task.CompletedTask; });
        vm.DeviceDataRestored += () => restoredEventFired = true;

        Assert.True(vm.LoadPackageFile("ultra-dfu-app.zip", BuildFakeDfuZip()));
        await vm.InstallAsync();

        Assert.True(flushed);
        Assert.True(oldTransport.EnteredBootloader);
        Assert.True(flashed);
        Assert.True(restoredEventFired);
        Assert.True(awakeDuringExport);
        Assert.True(awakeDuringFlash);
        Assert.True(awakeDuringRestore);
        Assert.Equal(1, acquired);
        Assert.Equal(1, released);
        Assert.Equal(FirmwareDialog.Done, vm.Dialog);
        Assert.Null(DeviceBackupService.TryLoadPendingFirmwareBackup(store, "1122334455667788"));

        Assert.Equal(DeviceMode.Reader, newTransport.Mode);
        Assert.Equal(2, newTransport.ActiveSlot);
        Assert.Equal(40, newTransport.SleepTimeout);
        Assert.Equal(AnimationMode.Minimal, newTransport.Animation);
        Assert.Equal(TagSpecificType.MifareMini, newTransport.Slots[1].HfType);
        Assert.Equal("PreUpdateCard", newTransport.Slots[1].HfNick);
        Assert.True(newTransport.Slots[1].HfEnabled);
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }, newTransport.Slots[1].HfUid);

        await device.DisconnectAsync();
    }

    [Fact]
    public async Task OnConnectedRestoresPendingBackupWhenDeviceWakesLater()
    {
        var store = new MemoryKeyValueStore();
        var backup = new DeviceBackup(
            DateTimeOffset.UtcNow,
            "1122334455667788",
            DeviceModel.Ultra,
            "v2.4.41-cl",
            4,
            DeviceMode.Tag,
            new DeviceSettingsBackup(AnimationMode.None, 55, ButtonPressFunction.Battery,
                ButtonPressFunction.NextSlot, ButtonPressFunction.None, ButtonPressFunction.None),
            Enumerable.Range(1, 8).Select(i =>
                i == 4
                    ? new SlotContent(i, null,
                        new SlotSide(new CardSave { Tag = TagSpecificType.Em410x, Uid = [1, 2, 3, 4, 5], Name = "Door" }, "Door", null, true),
                        SlotEmulatorSettings.None, null)
                    : new SlotContent(i, null, null, SlotEmulatorSettings.None, null)).ToList());
        DeviceBackupService.SavePendingFirmwareBackup(store, backup);

        var acquired = 0;
        var released = 0;
        var awakeDuringRestore = false;
        var wakeLock = new WakeLockService(() =>
        {
            acquired++;
            return Task.FromResult<IAsyncDisposable?>(WakeLockService.ReleaseWith(() =>
            {
                released++;
                return ValueTask.CompletedTask;
            }));
        });

        var transport = new FakeChameleonTransport
        {
            ChipId = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88],
            OnCommand = cmd =>
            {
                if (cmd == Command.SaveSettings)
                    awakeDuringRestore = acquired == 1 && released == 0;
            },
        };
        var device = new DeviceService([new FakeScanner(_ => transport)]);
        await device.ConnectAsync(new TransportCandidate(TransportKind.Serial, "dev-1", "Chameleon", null));

        var vm = new FirmwareUpdateViewModel(device, new FirmwareUpdateService(device, [], wakeLock), store);
        var restored = false;
        vm.DeviceDataRestored += () => restored = true;

        await vm.OnConnectedAsync();

        Assert.True(restored);
        Assert.True(awakeDuringRestore);
        Assert.Equal(1, acquired);
        Assert.Equal(1, released);
        Assert.Null(DeviceBackupService.TryLoadPendingFirmwareBackup(store, "1122334455667788"));
        Assert.Equal(4, transport.ActiveSlot);
        Assert.Equal(55, transport.SleepTimeout);
        Assert.Equal(AnimationMode.None, transport.Animation);
        Assert.Equal(TagSpecificType.Em410x, transport.Slots[3].LfType);
        Assert.Equal("Door", transport.Slots[3].LfNick);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, transport.Slots[3].LfId);

        await device.DisconnectAsync();
    }

    private static byte[] BuildFakeDfuZip()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var manifest = zip.CreateEntry("manifest.json");
            using (var w = new StreamWriter(manifest.Open()))
                w.Write("{\"manifest\":{\"application\":{\"dat_file\":\"app.dat\",\"bin_file\":\"app.bin\"}}}");
            var dat = zip.CreateEntry("app.dat");
            using (var s = dat.Open()) s.Write([1, 2, 3, 4]);
            var bin = zip.CreateEntry("app.bin");
            using (var s = bin.Open()) s.Write([5, 6, 7, 8]);
        }
        return ms.ToArray();
    }

    private sealed class FakeScanner(Func<TransportCandidate, ITransport> factory) : ITransportScanner
    {
        public TransportKind Kind => TransportKind.Serial;
        public string DisplayName => "Fake";
        public Task<IReadOnlyList<TransportCandidate>> ScanAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TransportCandidate>>([new TransportCandidate(TransportKind.Serial, "dev-1", "Chameleon", null)]);
        public ITransport Create(TransportCandidate candidate) => factory(candidate);
    }

    private sealed class FakeDfuLocator(Action onFlashed) : IDfuLocator
    {
        public TransportKind Kind => TransportKind.Serial;
        public IDfuTarget Prepare(TransportCandidate? device) => new FakeDfuTarget(onFlashed);
    }

    private sealed class FakeDfuTarget(Action onFlashed) : IDfuTarget
    {
        public Task<IDfuChannel?> TryOpenAsync(CancellationToken ct) => Task.FromResult<IDfuChannel?>(new FakeDfuChannel(onFlashed));
    }

    private sealed class FakeDfuChannel(Action onFlashed) : IDfuChannel
    {
        private readonly Queue<byte[]> _responses = new();
        private uint _offset;
        private uint _crc;
        private byte _obj;

        public int MaxDataSize => 64;
        public int PacketReceiptInterval => 0;

        public Task<byte[]> RequestAsync(byte[] request, CancellationToken ct)
        {
            byte[] reply;
            switch (request[0])
            {
                case SecureDfu.OpSetPrn:
                    reply = [SecureDfu.OpResponse, SecureDfu.OpSetPrn, 0x01];
                    break;
                case SecureDfu.OpMtu:
                    reply = [SecureDfu.OpResponse, SecureDfu.OpMtu, 0x01, 0x80, 0x00];
                    break;
                case SecureDfu.OpSelect:
                    _obj = request[1];
                    reply = [SecureDfu.OpResponse, SecureDfu.OpSelect, 0x01, .. BitConverter.GetBytes(4096u), .. BitConverter.GetBytes(0u), .. BitConverter.GetBytes(0u)];
                    break;
                case SecureDfu.OpCreate:
                    _obj = request[1];
                    if (_obj == 0x01) { _offset = 0; _crc = 0; }
                    reply = [SecureDfu.OpResponse, SecureDfu.OpCreate, 0x01];
                    break;
                case SecureDfu.OpWrite:
                    // Serial SLIP write uses RequestAsync or WriteDataAsync.
                    reply = [SecureDfu.OpResponse, SecureDfu.OpWrite, 0x01];
                    break;
                case SecureDfu.OpCrc:
                    reply = [SecureDfu.OpResponse, SecureDfu.OpCrc, 0x01, .. BitConverter.GetBytes(_offset), .. BitConverter.GetBytes(_crc)];
                    break;
                case SecureDfu.OpExecute:
                    if (_obj == 0x01) { _offset = 0; _crc = 0; }
                    else onFlashed();
                    reply = [SecureDfu.OpResponse, SecureDfu.OpExecute, 0x01];
                    break;
                default:
                    reply = [SecureDfu.OpResponse, request[0], 0x01];
                    break;
            }
            return Task.FromResult(reply);
        }

        public Task<byte[]> ReceiveAsync(CancellationToken ct) =>
            Task.FromResult(_responses.Count > 0 ? _responses.Dequeue() : []);

        public Task WriteDataAsync(byte[] data, CancellationToken ct)
        {
            _offset += (uint)data.Length;
            _crc = Crc32Update(_crc, data);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static uint Crc32Update(uint crc, ReadOnlySpan<byte> data)
        {
            var c = ~crc;
            foreach (var b in data)
            {
                c ^= b;
                for (var i = 0; i < 8; i++)
                    c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            }
            return ~c;
        }
    }

    [Fact]
    public async Task ExportAndImportRoundTripsDeviceStateOverProtocol()
    {
        var sourceTransport = new FakeChameleonTransport
        {
            ChipId = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x00, 0x11],
            Mode = DeviceMode.Reader,
            ActiveSlot = 3,
            Animation = AnimationMode.Minimal,
            SleepTimeout = 45,
            ButtonAShort = ButtonPressFunction.Clone,
            ButtonBShort = ButtonPressFunction.Battery,
            ButtonALong = ButtonPressFunction.NextSlot,
            ButtonBLong = ButtonPressFunction.PrevSlot,
            LongPressThreshold = 900,
            BlePairingEnabled = true,
            BlePin = "246810",
        };
        sourceTransport.Slots[2].HfType = TagSpecificType.MifareMini;
        sourceTransport.Slots[2].HfEnabled = true;
        sourceTransport.Slots[2].HfNick = "MiniCard";
        sourceTransport.Slots[2].HfColor = [0x11, 0x22, 0x33];
        sourceTransport.Slots[2].HfUid = [0x01, 0x02, 0x03, 0x04];
        sourceTransport.Slots[2].HfAtqa = [0x04, 0x00];
        sourceTransport.Slots[2].HfSak = 0x09;
        sourceTransport.Slots[2].Mf1Gen1a = true;
        sourceTransport.Slots[2].Mf1Detection = true;
        sourceTransport.Slots[2].Mf1Prng = MifareClassicPrngType.Static;
        sourceTransport.Slots[2].Mf1StaticNonce = 0xCAFEBABE;

        sourceTransport.Slots[2].LfType = TagSpecificType.Em410x;
        sourceTransport.Slots[2].LfEnabled = false;
        sourceTransport.Slots[2].LfNick = "Gate";
        sourceTransport.Slots[2].LfId = [0x10, 0x20, 0x30, 0x40, 0x50];
        sourceTransport.Slots[2].LfCycle = new LfCardCycle([
            new LfCycleCard(TagSpecificType.HidProx, Enumerable.Range(1, TagSpecificType.HidProx.LfIdLength()).Select(i => (byte)i).ToArray(), 134200),
        ])
        {
            Mode = LfCycleMode.WhilePresent,
            Bursts = 2,
            GapSteps = 4,
            PrimaryFrequencyHz = 128000,
        };

        await using var sourceConn = new ChameleonConnection(sourceTransport);
        await sourceConn.OpenAsync();
        var sourceClient = new ChameleonClient(sourceConn);

        var exported = await DeviceBackupService.ExportFromDeviceAsync(sourceClient);

        var targetTransport = new FakeChameleonTransport();
        targetTransport.Slots[0].HfType = TagSpecificType.Mifare1024;
        targetTransport.Slots[0].HfEnabled = true;
        await using var targetConn = new ChameleonConnection(targetTransport);
        await targetConn.OpenAsync();
        var targetClient = new ChameleonClient(targetConn);

        await DeviceBackupService.ImportToDeviceAsync(targetClient, exported);

        Assert.Equal(DeviceMode.Reader, targetTransport.Mode);
        Assert.Equal(3, targetTransport.ActiveSlot);
        Assert.Equal(AnimationMode.Minimal, targetTransport.Animation);
        Assert.Equal(45, targetTransport.SleepTimeout);
        Assert.Equal(ButtonPressFunction.Clone, targetTransport.ButtonAShort);
        Assert.Equal(ButtonPressFunction.Battery, targetTransport.ButtonBShort);
        Assert.Equal(ButtonPressFunction.NextSlot, targetTransport.ButtonALong);
        Assert.Equal(ButtonPressFunction.PrevSlot, targetTransport.ButtonBLong);
        Assert.Equal(900, targetTransport.LongPressThreshold);
        Assert.True(targetTransport.BlePairingEnabled);
        Assert.Equal("246810", targetTransport.BlePin);
        Assert.True(targetTransport.SettingsSaved);
        Assert.True(targetTransport.SlotConfigSaved);

        Assert.Equal(TagSpecificType.Undefined, targetTransport.Slots[0].HfType);
        var slot3 = targetTransport.Slots[2];
        Assert.Equal(TagSpecificType.MifareMini, slot3.HfType);
        Assert.True(slot3.HfEnabled);
        Assert.Equal("MiniCard", slot3.HfNick);
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33 }, slot3.HfColor);
        Assert.True(slot3.Mf1Gen1a);
        Assert.True(slot3.Mf1Detection);
        Assert.Equal(MifareClassicPrngType.Static, slot3.Mf1Prng);
        Assert.Equal(0xCAFEBABEu, slot3.Mf1StaticNonce);

        Assert.Equal(TagSpecificType.Em410x, slot3.LfType);
        Assert.False(slot3.LfEnabled);
        Assert.Equal("Gate", slot3.LfNick);
        Assert.Equal(new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50 }, slot3.LfId);
        Assert.NotNull(slot3.LfCycle);
        Assert.True(sourceTransport.Slots[2].LfCycle!.SameAs(slot3.LfCycle!));
    }

    [Fact]
    public async Task BackupSkipsLegacyPositionForActiveLfSlotWithMoreThanEightCards()
    {
        var transport = new FakeChameleonTransport { SupportsSlotScopedCommands = true };
        var slot = transport.Slots[0];
        slot.LfType = TagSpecificType.Em410x;
        slot.LfEnabled = true;
        slot.LfId = [1, 2, 3, 4, 5];
        // The legacy view exposes only the first eight cards of the nine-card list.
        slot.LfCycle = new LfCardCycle(Enumerable.Range(1, 7)
            .Select(i => new LfCycleCard(TagSpecificType.Em410x, [1, 2, 3, 4, (byte)i])).ToArray());

        await using var conn = new ChameleonConnection(transport);
        await conn.OpenAsync();
        var backup = await DeviceBackupService.ExportFromDeviceAsync(new ChameleonClient(conn));

        Assert.DoesNotContain(Command.LfGetCyclePos, transport.SentCommands);
        Assert.Equal(1, backup.ActiveSlot);
        Assert.True(slot.LfCycle.SameAs(backup.Slots[0].LfCycle!));
    }

    [Fact]
    public async Task ExportAndImportUseSlotCommandsWithoutSwitchingActiveSlot()
    {
        var sourceTransport = new FakeChameleonTransport
        {
            SupportsSlotScopedCommands = true,
            ActiveSlot = 1,
            Mode = DeviceMode.Reader,
        };
        sourceTransport.Slots[2].HfType = TagSpecificType.MifareMini;
        sourceTransport.Slots[2].HfEnabled = true;
        sourceTransport.Slots[2].HfNick = "NoSwitchMfc";
        sourceTransport.Slots[2].HfUid = [0xAA, 0xBB, 0xCC, 0xDD];
        sourceTransport.Slots[2].Mf1Blocks[0][0] = 0x55;
        sourceTransport.Slots[2].Mf1Gen1a = true;
        sourceTransport.Slots[2].Mf1Prng = MifareClassicPrngType.Static;
        sourceTransport.Slots[2].Mf1StaticNonce = 0xDEADBEEFu;

        sourceTransport.Slots[4].LfType = TagSpecificType.Em410x;
        sourceTransport.Slots[4].LfEnabled = true;
        sourceTransport.Slots[4].LfNick = "NoSwitchLf";
        sourceTransport.Slots[4].LfId = [0x01, 0x02, 0x03, 0x04, 0x05];
        sourceTransport.Slots[4].LfCycle = new LfCardCycle([
            new LfCycleCard(TagSpecificType.Viking, [0xAA, 0xBB, 0xCC, 0xDD], 134200),
        ]) { Mode = LfCycleMode.WhilePresent, Bursts = 2, GapSteps = 4, PrimaryFrequencyHz = 128000 };

        await using var srcConn = new ChameleonConnection(sourceTransport);
        await srcConn.OpenAsync();
        var srcClient = new ChameleonClient(srcConn);

        var backup = await DeviceBackupService.ExportFromDeviceAsync(srcClient);
        Assert.DoesNotContain(Command.SetActiveSlot, sourceTransport.SentCommands);
        Assert.Equal(1, sourceTransport.ActiveSlot);
        Assert.Contains(Command.Hf14aGetSlotAntiColl, sourceTransport.SentCommands);
        Assert.Contains(Command.Mf1ReadSlotEmuBlockData, sourceTransport.SentCommands);
        Assert.Contains(Command.Mf1GetSlotEmulatorConfig, sourceTransport.SentCommands);
        Assert.Contains(Command.LfGetSlotEmuId, sourceTransport.SentCommands);

        var targetTransport = new FakeChameleonTransport
        {
            SupportsSlotScopedCommands = true,
            ActiveSlot = 6,
            Mode = DeviceMode.Tag,
        };
        await using var dstConn = new ChameleonConnection(targetTransport);
        await dstConn.OpenAsync();
        var dstClient = new ChameleonClient(dstConn);

        await DeviceBackupService.ImportToDeviceAsync(dstClient, backup);
        // Only the final restoration of backup.ActiveSlot (= 1) calls SetActiveSlot.
        Assert.Equal(1, targetTransport.SentCommands.Count(c => c == Command.SetActiveSlot));
        Assert.Equal(1, targetTransport.ActiveSlot);
        Assert.Contains(Command.Mf1WriteSlotEmuBlockData, targetTransport.SentCommands);
        Assert.Contains(Command.Mf1SetSlotEmulatorConfig, targetTransport.SentCommands);
        Assert.Contains(Command.LfSetSlotEmuId, targetTransport.SentCommands);
        Assert.Contains(Command.LfSetSlotCycle, targetTransport.SentCommands);

        var restoredSlot3 = targetTransport.Slots[2];
        Assert.Equal("NoSwitchMfc", restoredSlot3.HfNick);
        Assert.Equal(0x55, restoredSlot3.Mf1Blocks[0][0]);
        Assert.True(restoredSlot3.Mf1Gen1a);
        Assert.Equal(MifareClassicPrngType.Static, restoredSlot3.Mf1Prng);
        Assert.Equal(0xDEADBEEFu, restoredSlot3.Mf1StaticNonce);

        var restoredSlot5 = targetTransport.Slots[4];
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 }, restoredSlot5.LfId);
        Assert.NotNull(restoredSlot5.LfCycle);
        Assert.True(sourceTransport.Slots[4].LfCycle!.SameAs(restoredSlot5.LfCycle!));
    }

    [Fact]
    public async Task SlotContentReadAndWriteUseSlotCommandsWithoutSwitchingActiveSlot()
    {
        var transport = new FakeChameleonTransport
        {
            SupportsSlotScopedCommands = true,
            ActiveSlot = 1,
        };
        transport.Slots[3].HfType = TagSpecificType.MifareMini;
        transport.Slots[3].HfEnabled = true;
        transport.Slots[3].HfNick = "InactiveHf";
        transport.Slots[3].HfUid = [0x12, 0x34, 0x56, 0x78];
        transport.Slots[3].Mf1Gen2 = true;
        transport.Slots[3].LfType = TagSpecificType.Em410x;
        transport.Slots[3].LfEnabled = true;
        transport.Slots[3].LfNick = "InactiveLf";
        transport.Slots[3].LfId = [0x11, 0x22, 0x33, 0x44, 0x55];

        await using var conn = new ChameleonConnection(transport);
        await conn.OpenAsync();
        var client = new ChameleonClient(conn);

        var slots = await client.GetAllSlotsAsync();
        await client.ReadLfCyclesAsync(slots);
        var content = await client.ReadSlotContentAsync(slots[3]);
        await client.WriteSlotContentAsync(5, content);

        Assert.DoesNotContain(Command.SetActiveSlot, transport.SentCommands);
        Assert.Equal(1, transport.ActiveSlot);
        Assert.Equal("InactiveHf", transport.Slots[4].HfNick);
        Assert.True(transport.Slots[4].Mf1Gen2);
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55 }, transport.Slots[4].LfId);
    }

    [Fact]
    public async Task FirmwareUpdateFromLegacy200FirmwareFallsBackToDefaultsAndRestores()
    {
        var store = new MemoryKeyValueStore();
        var oldTransport = new FakeChameleonTransport
        {
            ChipId = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88],
            GitVersion = "v2.0.0",
            Mode = DeviceMode.Tag,
            ActiveSlot = 1,
            Animation = AnimationMode.Minimal,
            ButtonAShort = ButtonPressFunction.NextSlot,
            ButtonBShort = ButtonPressFunction.PrevSlot,
            ButtonALong = ButtonPressFunction.Clone,
            ButtonBLong = ButtonPressFunction.Battery,
            LegacyBareEm410xId = true,
            UnsupportedCommands =
            [
                Command.GetDeviceModel,
                Command.GetDeviceCapabilities,
                Command.GetSleepTimeout,
                Command.SetSleepTimeout,
                Command.GetLongPressThreshold,
                Command.GetButtonWakeLock,
                Command.GetAllSlotNicks,
                Command.GetAllSlotColors,
                Command.Mf1GetPrngType,
                Command.Mf1GetFieldOffDoReset,
                Command.Mf0NtagGetUidMagicMode,
                Command.Mf0NtagGetWriteMode,
                Command.Mf0NtagGetDetectionEnable,
                Command.Mf0NtagGetPageCount,
                Command.Mf0NtagReadEmuPageData,
            ],
        };
        oldTransport.Slots[0].HfType = TagSpecificType.Mifare1024;
        oldTransport.Slots[0].HfEnabled = true;
        oldTransport.Slots[0].HfNick = "LegacyHf";
        oldTransport.Slots[0].HfUid = [0xDE, 0xAD, 0xBE, 0xEF];
        oldTransport.Slots[0].LfType = TagSpecificType.Em410x;
        oldTransport.Slots[0].LfEnabled = true;
        oldTransport.Slots[0].LfNick = "LegacyLf";
        oldTransport.Slots[0].LfId = [0x12, 0x34, 0x56, 0x78, 0x9A];
        oldTransport.Slots[1].HfType = TagSpecificType.Mf0Icu1;
        oldTransport.Slots[1].HfEnabled = true;
        oldTransport.Slots[1].HfUid = [0x04, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66];

        var newTransport = new FakeChameleonTransport
        {
            ChipId = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88],
            GitVersion = "v2.5.55-cl",
            SupportsSlotScopedCommands = true,
            SleepTimeout = 20,
        };

        var flashed = false;
        var scanner = new FakeScanner(_ => flashed ? newTransport : oldTransport);
        var device = new DeviceService([scanner]);
        await device.ConnectAsync(new TransportCandidate(TransportKind.Serial, "dev-legacy", "Chameleon", null));

        var dfuLocator = new FakeDfuLocator(() => flashed = true);
        var service = new FirmwareUpdateService(device, [dfuLocator])
        {
            ReconnectTimeout = TimeSpan.FromSeconds(5),
        };
        var vm = new FirmwareUpdateViewModel(device, service, store);

        Assert.True(vm.LoadPackageFile("ultra-dfu-app.zip", BuildFakeDfuZip()));
        await vm.InstallAsync();

        Assert.Equal(FirmwareDialog.Done, vm.Dialog);
        Assert.True(oldTransport.EnteredBootloader);
        Assert.True(flashed);
        Assert.Equal(DeviceBackupService.DefaultSleepTimeoutSeconds, newTransport.SleepTimeout);
        Assert.Equal(AnimationMode.Minimal, newTransport.Animation);
        Assert.Equal("LegacyHf", newTransport.Slots[0].HfNick);
        Assert.Equal("LegacyLf", newTransport.Slots[0].LfNick);
        Assert.Equal(new byte[] { 0x12, 0x34, 0x56, 0x78, 0x9A }, newTransport.Slots[0].LfId);
        Assert.Equal(TagSpecificType.Mf0Icu1, newTransport.Slots[1].HfType);

        await device.DisconnectAsync();
    }

    private sealed class FakeSlot
    {
        public TagSpecificType HfType { get; set; } = TagSpecificType.Undefined;
        public TagSpecificType LfType { get; set; } = TagSpecificType.Undefined;
        public bool HfEnabled { get; set; }
        public bool LfEnabled { get; set; }
        public string HfNick { get; set; } = string.Empty;
        public string LfNick { get; set; } = string.Empty;
        public byte[] HfColor { get; set; } = new byte[3];
        public byte[] LfColor { get; set; } = new byte[3];
        public byte[] HfUid { get; set; } = [0x11, 0x22, 0x33, 0x44];
        public byte[] HfAtqa { get; set; } = [0x04, 0x00];
        public byte HfSak { get; set; } = 0x08;
        public byte[] HfAts { get; set; } = [];
        public byte[][] Mf1Blocks { get; } = Enumerable.Range(0, 256).Select(_ => new byte[16]).ToArray();
        public bool Mf1Detection { get; set; }
        public bool Mf1Gen1a { get; set; }
        public bool Mf1Gen2 { get; set; }
        public bool Mf1BlockAntiColl { get; set; }
        public EmulatorWriteMode Mf1WriteMode { get; set; }
        public MifareClassicPrngType Mf1Prng { get; set; } = MifareClassicPrngType.Weak;
        public uint Mf1StaticNonce { get; set; } = Mf1PrngConfig.DefaultStaticNonce;
        public bool Mf1FieldOffReset { get; set; }
        public byte[] LfId { get; set; } = [0x00, 0x00, 0x00, 0x00, 0x00];
        public LfCardCycle? LfCycle { get; set; }
    }

    private sealed class FakeChameleonTransport : ITransport
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private readonly FrameParser _parser = new();

        public bool SupportsSlotScopedCommands { get; init; }
        public bool LegacyBareEm410xId { get; init; }
        public HashSet<Command> UnsupportedCommands { get; init; } = [];
        public Action<Command>? OnCommand { get; init; }
        public List<Command> SentCommands { get; } = [];
        public byte[] ChipId { get; init; } = [1, 2, 3, 4, 5, 6, 7, 8];
        public string GitVersion { get; init; } = "v2.4.42-cl";
        public bool EnteredBootloader { get; private set; }
        public DeviceMode Mode { get; set; } = DeviceMode.Tag;
        public int ActiveSlot { get; set; } = 1;
        public AnimationMode Animation { get; set; } = AnimationMode.Full;
        public int SleepTimeout { get; set; } = 8;
        public ButtonPressFunction ButtonAShort { get; set; }
        public ButtonPressFunction ButtonBShort { get; set; }
        public ButtonPressFunction ButtonALong { get; set; }
        public ButtonPressFunction ButtonBLong { get; set; }
        public int LongPressThreshold { get; set; } = 1000;
        public bool BlePairingEnabled { get; set; }
        public string BlePin { get; set; } = "123456";
        public bool SettingsSaved { get; private set; }
        public bool SlotConfigSaved { get; private set; }
        public FakeSlot[] Slots { get; } = Enumerable.Range(0, 8).Select(_ => new FakeSlot()).ToArray();

        public TransportKind Kind => TransportKind.Serial;
        public string DisplayName => "Fake Chameleon";
        public bool IsConnected => true;

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var msg = await _incoming.Reader.ReadAsync(ct);
            msg.CopyTo(buffer);
            return msg.Length;
        }

        public ValueTask DisposeAsync()
        {
            _incoming.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            foreach (var req in _parser.Push(data))
                Handle(req);
            return Task.CompletedTask;
        }

        private static byte[] Reply(Command cmd, Status status = Status.Success, ReadOnlySpan<byte> data = default) =>
            FrameCodec.Encode(cmd, data, (ushort)status);

        private void Handle(ChameleonFrame req)
        {
            SentCommands.Add(req.Command);
            OnCommand?.Invoke(req.Command);
            if (UnsupportedCommands.Contains(req.Command))
            {
                _incoming.Writer.TryWrite(Reply(req.Command, Status.InvalidCmd));
                return;
            }
            var active = Slots[ActiveSlot - 1];
            byte[] reply;
            switch (req.Command)
            {
                case Command.GetAppVersion:
                    reply = Reply(req.Command, data: [2, 4]);
                    break;
                case Command.GetGitVersion:
                    reply = Reply(req.Command, data: Encoding.UTF8.GetBytes(GitVersion));
                    break;
                case Command.EnterBootloader:
                    EnteredBootloader = true;
                    return;
                case Command.GetDeviceModel:
                    reply = Reply(req.Command, data: [(byte)DeviceModel.Ultra]);
                    break;
                case Command.GetDeviceChipId:
                    reply = Reply(req.Command, data: ChipId);
                    break;
                case Command.GetDeviceAddress:
                    reply = Reply(req.Command, data: [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF]);
                    break;
                case Command.GetDeviceMode:
                    reply = Reply(req.Command, data: [(byte)Mode]);
                    break;
                case Command.ChangeDeviceMode:
                    Mode = (DeviceMode)req.Data[0];
                    reply = Reply(req.Command);
                    break;
                case Command.GetDeviceCapabilities:
                    var capList = new List<Command>
                    {
                        Command.SetSlotColor, Command.GetAllSlotColors,
                        Command.LfSetCycle, Command.LfGetCycle, Command.LfGetAllCycles, Command.LfGetCyclePos,
                        Command.LfSetCycleMode, Command.LfGetCycleMode, Command.LfGetAllCycleModes,
                        Command.LfSetFrequency, Command.LfGetFrequency, Command.LfGetAllFrequencies,
                        Command.Mf1GetPrngType, Command.Mf1SetPrngType,
                    };
                    if (SupportsSlotScopedCommands)
                    {
                        capList.AddRange([
                            Command.Hf14aGetSlotAntiColl, Command.Hf14aSetSlotAntiColl,
                            Command.Mf1ReadSlotEmuBlockData, Command.Mf1WriteSlotEmuBlockData,
                            Command.Mf1GetSlotEmulatorConfig, Command.Mf1SetSlotEmulatorConfig,
                            Command.Mf0NtagReadSlotEmuPageData, Command.Mf0NtagWriteSlotEmuPageData,
                            Command.Mf0NtagGetSlotEmulatorConfig, Command.Mf0NtagSetSlotEmulatorConfig,
                            Command.SeosReadSlotEmuData, Command.SeosWriteSlotEmuData, Command.SeosWriteSlotEmuKeys,
                            Command.Hf14a4SlotStaticResp,
                            Command.LfGetSlotEmuId, Command.LfSetSlotEmuId,
                            Command.LfSetSlotCycle, Command.LfSetSlotCycleMode, Command.LfSetSlotFreq,
                        ]);
                    }
                    var caps = capList.ToArray();
                    var capBytes = new byte[caps.Length * 2];
                    for (var i = 0; i < caps.Length; i++)
                        BinaryPrimitives.WriteUInt16BigEndian(capBytes.AsSpan(i * 2), (ushort)caps[i]);
                    reply = Reply(req.Command, data: capBytes);
                    break;
                case Command.GetActiveSlot:
                    reply = Reply(req.Command, data: [(byte)(ActiveSlot - 1)]);
                    break;
                case Command.SetActiveSlot:
                    ActiveSlot = req.Data[0] + 1;
                    reply = Reply(req.Command);
                    break;
                case Command.GetSlotInfo:
                    var info = new byte[32];
                    for (var i = 0; i < 8; i++)
                    {
                        BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(i * 4), (ushort)Slots[i].HfType);
                        BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(i * 4 + 2), (ushort)Slots[i].LfType);
                    }
                    reply = Reply(req.Command, data: info);
                    break;
                case Command.GetEnabledSlots:
                    var en = new byte[16];
                    for (var i = 0; i < 8; i++)
                    {
                        en[i * 2] = (byte)(Slots[i].HfEnabled ? 1 : 0);
                        en[i * 2 + 1] = (byte)(Slots[i].LfEnabled ? 1 : 0);
                    }
                    reply = Reply(req.Command, data: en);
                    break;
                case Command.GetSlotTagNick:
                {
                    var ts = Slots[req.Data[0]];
                    var nickStr = (TagSenseType)req.Data[1] == TagSenseType.Hf ? ts.HfNick : ts.LfNick;
                    reply = string.IsNullOrEmpty(nickStr)
                        ? Reply(req.Command, Status.FlashReadFail)
                        : Reply(req.Command, data: Encoding.UTF8.GetBytes(nickStr));
                    break;
                }
                case Command.GetAllSlotNicks:
                    var nicks = new List<byte>();
                    foreach (var s in Slots)
                    {
                        var hf = Encoding.UTF8.GetBytes(s.HfNick);
                        nicks.Add((byte)hf.Length);
                        nicks.AddRange(hf);
                        var lf = Encoding.UTF8.GetBytes(s.LfNick);
                        nicks.Add((byte)lf.Length);
                        nicks.AddRange(lf);
                    }
                    reply = Reply(req.Command, data: [.. nicks]);
                    break;
                case Command.GetAllSlotColors:
                    var colors = new byte[48];
                    for (var i = 0; i < 8; i++)
                    {
                        Slots[i].HfColor.CopyTo(colors, i * 6);
                        Slots[i].LfColor.CopyTo(colors, i * 6 + 3);
                    }
                    reply = Reply(req.Command, data: colors);
                    break;
                case Command.SetSlotTagType:
                    var type = (TagSpecificType)BinaryPrimitives.ReadUInt16BigEndian(req.Data.AsSpan(1));
                    if (type.SenseType() == TagSenseType.Hf) Slots[req.Data[0]].HfType = type;
                    else if (type.SenseType() == TagSenseType.Lf) Slots[req.Data[0]].LfType = type;
                    reply = Reply(req.Command);
                    break;
                case Command.SetSlotDataDefault:
                    var defType = (TagSpecificType)BinaryPrimitives.ReadUInt16BigEndian(req.Data.AsSpan(1));
                    if (defType.SenseType() == TagSenseType.Lf) Slots[req.Data[0]].LfCycle = null;
                    reply = Reply(req.Command);
                    break;
                case Command.SetSlotEnable:
                    if ((TagSenseType)req.Data[1] == TagSenseType.Hf) Slots[req.Data[0]].HfEnabled = req.Data[2] != 0;
                    else Slots[req.Data[0]].LfEnabled = req.Data[2] != 0;
                    reply = Reply(req.Command);
                    break;
                case Command.SetSlotTagNick:
                    var nick = Encoding.UTF8.GetString(req.Data, 2, req.Data.Length - 2);
                    if ((TagSenseType)req.Data[1] == TagSenseType.Hf) Slots[req.Data[0]].HfNick = nick;
                    else Slots[req.Data[0]].LfNick = nick;
                    reply = Reply(req.Command);
                    break;
                case Command.DeleteSlotTagNick:
                    if ((TagSenseType)req.Data[1] == TagSenseType.Hf) Slots[req.Data[0]].HfNick = string.Empty;
                    else Slots[req.Data[0]].LfNick = string.Empty;
                    reply = Reply(req.Command);
                    break;
                case Command.SetSlotColor:
                    if ((TagSenseType)req.Data[1] == TagSenseType.Hf) Slots[req.Data[0]].HfColor = req.Data[2..5];
                    else Slots[req.Data[0]].LfColor = req.Data[2..5];
                    reply = Reply(req.Command);
                    break;
                case Command.DeleteSlotSenseType:
                    if ((TagSenseType)req.Data[1] == TagSenseType.Hf)
                    {
                        Slots[req.Data[0]].HfType = TagSpecificType.Undefined;
                        Slots[req.Data[0]].HfEnabled = false;
                        Slots[req.Data[0]].HfNick = string.Empty;
                        Slots[req.Data[0]].HfColor = new byte[3];
                    }
                    else
                    {
                        Slots[req.Data[0]].LfType = TagSpecificType.Undefined;
                        Slots[req.Data[0]].LfEnabled = false;
                        Slots[req.Data[0]].LfNick = string.Empty;
                        Slots[req.Data[0]].LfColor = new byte[3];
                        Slots[req.Data[0]].LfCycle = null;
                    }
                    reply = Reply(req.Command);
                    break;
                case Command.SlotDataConfigSave:
                    SlotConfigSaved = true;
                    reply = Reply(req.Command);
                    break;
                case Command.Hf14aGetAntiCollData:
                    var ac = new List<byte> { (byte)active.HfUid.Length };
                    ac.AddRange(active.HfUid);
                    ac.AddRange(active.HfAtqa);
                    ac.Add(active.HfSak);
                    ac.Add((byte)active.HfAts.Length);
                    ac.AddRange(active.HfAts);
                    reply = Reply(req.Command, data: [.. ac]);
                    break;
                case Command.Hf14aSetAntiCollData:
                    var uLen = req.Data[0];
                    active.HfUid = req.Data[1..(1 + uLen)];
                    active.HfAtqa = req.Data[(1 + uLen)..(3 + uLen)];
                    active.HfSak = req.Data[3 + uLen];
                    var aLen = req.Data[4 + uLen];
                    active.HfAts = req.Data[(5 + uLen)..(5 + uLen + aLen)];
                    reply = Reply(req.Command);
                    break;
                case Command.Mf1ReadEmuBlockData:
                    var start = req.Data[0];
                    var count = req.Data[1];
                    var rd = new byte[count * 16];
                    for (var i = 0; i < count; i++) active.Mf1Blocks[start + i].CopyTo(rd, i * 16);
                    reply = Reply(req.Command, data: rd);
                    break;
                case Command.Mf1WriteEmuBlockData:
                    var ws = req.Data[0];
                    var blocks = (req.Data.Length - 1) / 16;
                    for (var i = 0; i < blocks; i++)
                        active.Mf1Blocks[ws + i] = req.Data[(1 + i * 16)..(1 + (i + 1) * 16)];
                    reply = Reply(req.Command);
                    break;
                case Command.Mf1GetEmulatorConfig:
                    reply = Reply(req.Command, data:
                    [
                        (byte)(active.Mf1Detection ? 1 : 0),
                        (byte)(active.Mf1Gen1a ? 1 : 0),
                        (byte)(active.Mf1Gen2 ? 1 : 0),
                        (byte)(active.Mf1BlockAntiColl ? 1 : 0),
                        (byte)active.Mf1WriteMode,
                    ]);
                    break;
                case Command.Mf1SetDetectionEnable:
                    active.Mf1Detection = req.Data[0] != 0;
                    reply = Reply(req.Command);
                    break;
                case Command.Mf1SetGen1aMode:
                    active.Mf1Gen1a = req.Data[0] != 0;
                    reply = Reply(req.Command);
                    break;
                case Command.Mf1SetGen2Mode:
                    active.Mf1Gen2 = req.Data[0] != 0;
                    reply = Reply(req.Command);
                    break;
                case Command.Mf1SetBlockAntiCollMode:
                    active.Mf1BlockAntiColl = req.Data[0] != 0;
                    reply = Reply(req.Command);
                    break;
                case Command.Mf1SetWriteMode:
                    active.Mf1WriteMode = (EmulatorWriteMode)req.Data[0];
                    reply = Reply(req.Command);
                    break;
                case Command.Mf1GetFieldOffDoReset:
                    reply = Reply(req.Command, data: [(byte)(active.Mf1FieldOffReset ? 1 : 0)]);
                    break;
                case Command.Mf1SetFieldOffDoReset:
                    active.Mf1FieldOffReset = req.Data[0] != 0;
                    reply = Reply(req.Command);
                    break;
                case Command.Mf1GetPrngType:
                    var prngBuf = new byte[5];
                    prngBuf[0] = (byte)active.Mf1Prng;
                    BinaryPrimitives.WriteUInt32BigEndian(prngBuf.AsSpan(1), active.Mf1StaticNonce);
                    reply = Reply(req.Command, data: prngBuf);
                    break;
                case Command.Mf1SetPrngType:
                    active.Mf1Prng = (MifareClassicPrngType)req.Data[0];
                    if (req.Data.Length >= 5)
                        active.Mf1StaticNonce = BinaryPrimitives.ReadUInt32BigEndian(req.Data.AsSpan(1));
                    reply = Reply(req.Command);
                    break;
                case Command.Em410xGetEmuId:
                    reply = LegacyBareEm410xId
                        ? Reply(req.Command, data: active.LfId)
                        : Reply(req.Command, data: [0x00, 0x64, .. active.LfId]);
                    break;
                case Command.Em410xSetEmuId:
                    active.LfId = req.Data.ToArray();
                    reply = Reply(req.Command);
                    break;
                case Command.LfGetCyclePos:
                    reply = Reply(req.Command, data: [8, 9, 0]);
                    break;
                case Command.LfGetAllCycles:
                    var allCyc = new byte[8 * LfCardCycle.AllCyclesEntrySize];
                    for (var i = 0; i < 8; i++)
                    {
                        var s = Slots[i];
                        if (!LfCycleCard.CanCycle(s.LfType)) continue;
                        var e = allCyc.AsSpan(i * LfCardCycle.AllCyclesEntrySize, LfCardCycle.AllCyclesEntrySize);
                        BinaryPrimitives.WriteUInt16BigEndian(e, (ushort)s.LfType);
                        s.LfId.CopyTo(e.Slice(2));
                        if (s.LfCycle is { } cyc) cyc.Encode().CopyTo(e.Slice(2 + 16));
                    }
                    reply = Reply(req.Command, data: allCyc);
                    break;
                case Command.LfGetAllCycleModes:
                    var allModes = new byte[8 * LfCardCycle.ModeSize];
                    for (var i = 0; i < 8; i++)
                    {
                        var m = (Slots[i].LfCycle ?? new LfCardCycle([])).EncodeMode();
                        m.CopyTo(allModes, i * LfCardCycle.ModeSize);
                    }
                    reply = Reply(req.Command, data: allModes);
                    break;
                case Command.LfGetAllFrequencies:
                    var allFreq = new byte[8 * LfCardCycle.AllFrequenciesEntrySize];
                    for (var i = 0; i < 8; i++)
                    {
                        var s = Slots[i];
                        if (!LfCycleCard.CanCycle(s.LfType)) continue;
                        var freqs = (s.LfCycle ?? new LfCardCycle([])).AllFrequenciesHz;
                        LfCardCycle.EncodeFrequencies(freqs).CopyTo(allFreq, i * LfCardCycle.AllFrequenciesEntrySize);
                    }
                    reply = Reply(req.Command, data: allFreq);
                    break;
                case Command.LfSetCycle:
                    var decoded = LfCardCycle.Decode(req.Data);
                    active.LfCycle = active.LfCycle is { } prev
                        ? prev with { Extras = decoded.Extras }
                        : decoded;
                    reply = Reply(req.Command);
                    break;
                case Command.LfSetCycleMode:
                    active.LfCycle = (active.LfCycle ?? new LfCardCycle([])).WithMode(req.Data);
                    reply = Reply(req.Command);
                    break;
                case Command.LfSetFrequency:
                    var f = LfCardCycle.DecodeFrequencies(req.Data.AsSpan(1));
                    active.LfCycle = (active.LfCycle ?? new LfCardCycle([])).WithFrequencies(f);
                    reply = Reply(req.Command);
                    break;
                case Command.GetAnimationMode:
                    reply = Reply(req.Command, data: [(byte)Animation]);
                    break;
                case Command.SetAnimationMode:
                    Animation = (AnimationMode)req.Data[0];
                    reply = Reply(req.Command);
                    break;
                case Command.GetSleepTimeout:
                    reply = Reply(req.Command, data: [(byte)SleepTimeout]);
                    break;
                case Command.SetSleepTimeout:
                    SleepTimeout = req.Data[0];
                    reply = Reply(req.Command);
                    break;
                case Command.GetButtonPressConfig:
                    reply = Reply(req.Command, data:
                        [(byte)((ButtonType)req.Data[0] == ButtonType.A ? ButtonAShort : ButtonBShort)]);
                    break;
                case Command.SetButtonPressConfig:
                    if ((ButtonType)req.Data[0] == ButtonType.A) ButtonAShort = (ButtonPressFunction)req.Data[1];
                    else ButtonBShort = (ButtonPressFunction)req.Data[1];
                    reply = Reply(req.Command);
                    break;
                case Command.GetLongButtonPressConfig:
                    reply = Reply(req.Command, data:
                        [(byte)((ButtonType)req.Data[0] == ButtonType.A ? ButtonALong : ButtonBLong)]);
                    break;
                case Command.SetLongButtonPressConfig:
                    if ((ButtonType)req.Data[0] == ButtonType.A) ButtonALong = (ButtonPressFunction)req.Data[1];
                    else ButtonBLong = (ButtonPressFunction)req.Data[1];
                    reply = Reply(req.Command);
                    break;
                case Command.GetLongPressThreshold:
                    var lpt = new byte[2];
                    BinaryPrimitives.WriteUInt16BigEndian(lpt, (ushort)LongPressThreshold);
                    reply = Reply(req.Command, data: lpt);
                    break;
                case Command.SetLongPressThreshold:
                    LongPressThreshold = BinaryPrimitives.ReadUInt16BigEndian(req.Data);
                    reply = Reply(req.Command);
                    break;
                case Command.GetBlePairingEnable:
                    reply = Reply(req.Command, data: [(byte)(BlePairingEnabled ? 1 : 0)]);
                    break;
                case Command.SetBlePairingEnable:
                    BlePairingEnabled = req.Data[0] != 0;
                    reply = Reply(req.Command);
                    break;
                case Command.GetBlePairingKey:
                    reply = Reply(req.Command, data: Encoding.ASCII.GetBytes(BlePin));
                    break;
                case Command.SetBlePairingKey:
                    BlePin = Encoding.ASCII.GetString(req.Data);
                    reply = Reply(req.Command);
                    break;
                case Command.Mf0NtagWriteEmuPageData:
                case Command.Mf0NtagWriteSlotEmuPageData:
                case Command.Mf0NtagSetUidMagicMode:
                case Command.Mf0NtagSetWriteMode:
                case Command.Mf0NtagSetDetectionEnable:
                case Command.Mf0NtagSetSlotEmulatorConfig:
                    reply = Reply(req.Command);
                    break;
                case Command.SaveSettings:
                    SettingsSaved = true;
                    reply = Reply(req.Command);
                    break;
                case Command.Hf14aGetSlotAntiColl:
                {
                    var ts = Slots[req.Data[0]];
                    var sac = new List<byte> { (byte)ts.HfUid.Length };
                    sac.AddRange(ts.HfUid);
                    sac.AddRange(ts.HfAtqa);
                    sac.Add(ts.HfSak);
                    sac.Add((byte)ts.HfAts.Length);
                    sac.AddRange(ts.HfAts);
                    reply = Reply(req.Command, data: [.. sac]);
                    break;
                }
                case Command.Hf14aSetSlotAntiColl:
                {
                    var ts = Slots[req.Data[0]];
                    var u = req.Data[1];
                    ts.HfUid = req.Data[2..(2 + u)];
                    ts.HfAtqa = req.Data[(2 + u)..(4 + u)];
                    ts.HfSak = req.Data[4 + u];
                    var a = req.Data[5 + u];
                    ts.HfAts = req.Data[(6 + u)..(6 + u + a)];
                    reply = Reply(req.Command);
                    break;
                }
                case Command.Mf1ReadSlotEmuBlockData:
                {
                    var ts = Slots[req.Data[0]];
                    var sb = req.Data[1];
                    var cnt = req.Data[2];
                    var buf = new byte[cnt * 16];
                    for (var i = 0; i < cnt; i++) ts.Mf1Blocks[sb + i].CopyTo(buf, i * 16);
                    reply = Reply(req.Command, data: buf);
                    break;
                }
                case Command.Mf1WriteSlotEmuBlockData:
                {
                    var ts = Slots[req.Data[0]];
                    var sb = req.Data[1];
                    var cnt = (req.Data.Length - 2) / 16;
                    for (var i = 0; i < cnt; i++)
                        ts.Mf1Blocks[sb + i] = req.Data[(2 + i * 16)..(2 + (i + 1) * 16)];
                    reply = Reply(req.Command);
                    break;
                }
                case Command.Mf1GetSlotEmulatorConfig:
                {
                    var ts = Slots[req.Data[0]];
                    var cfg = new byte[11];
                    cfg[0] = (byte)(ts.Mf1Detection ? 1 : 0);
                    cfg[1] = (byte)(ts.Mf1Gen1a ? 1 : 0);
                    cfg[2] = (byte)(ts.Mf1Gen2 ? 1 : 0);
                    cfg[3] = (byte)(ts.Mf1BlockAntiColl ? 1 : 0);
                    cfg[4] = (byte)ts.Mf1WriteMode;
                    cfg[5] = (byte)(ts.Mf1FieldOffReset ? 1 : 0);
                    cfg[6] = (byte)ts.Mf1Prng;
                    BinaryPrimitives.WriteUInt32BigEndian(cfg.AsSpan(7), ts.Mf1StaticNonce);
                    reply = Reply(req.Command, data: cfg);
                    break;
                }
                case Command.Mf1SetSlotEmulatorConfig:
                {
                    var ts = Slots[req.Data[0]];
                    var m = req.Data[1];
                    if ((m & 0x01) != 0) ts.Mf1Detection = req.Data[2] != 0;
                    if ((m & 0x02) != 0) ts.Mf1Gen1a = req.Data[3] != 0;
                    if ((m & 0x04) != 0) ts.Mf1Gen2 = req.Data[4] != 0;
                    if ((m & 0x08) != 0) ts.Mf1BlockAntiColl = req.Data[5] != 0;
                    if ((m & 0x10) != 0) ts.Mf1WriteMode = (EmulatorWriteMode)req.Data[6];
                    if ((m & 0x20) != 0) ts.Mf1FieldOffReset = req.Data[7] != 0;
                    if ((m & 0x40) != 0) ts.Mf1Prng = (MifareClassicPrngType)req.Data[8];
                    if ((m & 0x80) != 0) ts.Mf1StaticNonce = BinaryPrimitives.ReadUInt32BigEndian(req.Data.AsSpan(9));
                    reply = Reply(req.Command);
                    break;
                }
                case Command.LfGetSlotEmuId:
                {
                    var ts = Slots[req.Data[0]];
                    var resp = new byte[2 + ts.LfId.Length];
                    BinaryPrimitives.WriteUInt16BigEndian(resp, (ushort)ts.LfType);
                    ts.LfId.CopyTo(resp, 2);
                    reply = Reply(req.Command, data: resp);
                    break;
                }
                case Command.LfSetSlotEmuId:
                {
                    var ts = Slots[req.Data[0]];
                    ts.LfType = (TagSpecificType)BinaryPrimitives.ReadUInt16BigEndian(req.Data.AsSpan(1));
                    ts.LfId = req.Data[3..];
                    ts.LfCycle = null;
                    reply = Reply(req.Command);
                    break;
                }
                case Command.LfSetSlotCycle:
                {
                    var ts = Slots[req.Data[0]];
                    var dec = LfCardCycle.Decode(req.Data.AsSpan(1));
                    ts.LfCycle = ts.LfCycle is { } p ? p with { Extras = dec.Extras } : dec;
                    reply = Reply(req.Command);
                    break;
                }
                case Command.LfSetSlotCycleMode:
                {
                    var ts = Slots[req.Data[0]];
                    ts.LfCycle = (ts.LfCycle ?? new LfCardCycle([])).WithMode(req.Data.AsSpan(1));
                    reply = Reply(req.Command);
                    break;
                }
                case Command.LfSetSlotFreq:
                {
                    var ts = Slots[req.Data[0]];
                    var fr = LfCardCycle.DecodeFrequencies(req.Data.AsSpan(2));
                    ts.LfCycle = (ts.LfCycle ?? new LfCardCycle([])).WithFrequencies(fr);
                    reply = Reply(req.Command);
                    break;
                }
                default:
                    reply = Reply(req.Command, Status.NotImplemented);
                    break;
            }
            _incoming.Writer.TryWrite(reply);
        }
    }
}
