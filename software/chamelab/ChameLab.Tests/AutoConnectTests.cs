using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.Transport;
using ChameLab.ViewModels;
using ReactiveUI;
using ReactiveUI.Primitives;
using Xunit;

namespace ChameLab.Tests;

[Collection(AppSettingsCollection.Name)]
public sealed class AutoConnectTests : IDisposable
{
    private static readonly TransportCandidate Usb1 = new(TransportKind.Serial, "COM3", "Chameleon (COM3)");
    private static readonly TransportCandidate Usb2 = new(TransportKind.Serial, "COM4", "Chameleon (COM4)");
    private static readonly TransportCandidate Ble1 = new(TransportKind.Ble, "11111111-1111-1111-1111-111111111111", "ChameleonUltra");
    private static readonly TransportCandidate Tcp1 = new(TransportKind.Tcp, "127.0.0.1:4321", "tcp:127.0.0.1:4321");

    public AutoConnectTests() => AppSettings.Set("autoConnectDevices", new JsonArray());

    public void Dispose() => AppSettings.Set("autoConnectDevices", new JsonArray());

    [Fact]
    public void SavesBleAndUsbDevicesInSettingsAndIgnoresOtherTransports()
    {
        AutoConnectDevices.Set(Usb1, true);
        AutoConnectDevices.Set(Ble1, true);
        AutoConnectDevices.Set(Tcp1, true);

        Assert.True(AutoConnectDevices.Contains(Usb1));
        Assert.True(AutoConnectDevices.Contains(Ble1));
        Assert.False(AutoConnectDevices.Contains(Tcp1));

        var saved = Assert.IsType<JsonArray>(AppSettings.Get("autoConnectDevices"));
        Assert.Equal(2, saved.Count);
        Assert.Contains(saved, n => n?.GetValue<string>() == "Ble:11111111-1111-1111-1111-111111111111");
        Assert.Contains(saved, n => n?.GetValue<string>() == "Serial:COM3");

        AutoConnectDevices.Set(Usb1, false);
        Assert.False(AutoConnectDevices.Contains(Usb1));
        Assert.True(AutoConnectDevices.Contains(Ble1));
    }

    [Fact]
    public void FindSingleMatch_ReturnsOnlyWhenExactlyOneSavedDeviceIsVisible()
    {
        AutoConnectDevices.Set(Usb1, true);
        AutoConnectDevices.Set(Ble1, true);

        Assert.Null(AutoConnectDevices.FindSingleMatch([]));
        Assert.Null(AutoConnectDevices.FindSingleMatch([Usb2]));
        Assert.Equal(Usb1, AutoConnectDevices.FindSingleMatch([Usb1, Usb2]));
        Assert.Null(AutoConnectDevices.FindSingleMatch([Usb1, Ble1]));
        Assert.Equal(Ble1, AutoConnectDevices.FindSingleMatch([Ble1]));
    }

    [Fact]
    public void ToggleReflectsSelectedDeviceAndPersistsToSettings()
    {
        var scanner = new FakeScanner();
        var device = new DeviceService([scanner]);
        var vm = new ConnectViewModel(device, new DeviceSharingService(device));

        Assert.False(vm.CanAutoConnectSelected);
        Assert.False(vm.AutoConnectSelected);

        vm.Apply([Usb1, Ble1], [TransportKind.Serial, TransportKind.Ble]);
        Assert.Equal(Usb1, vm.Selected);
        Assert.True(vm.CanAutoConnectSelected);
        Assert.False(vm.AutoConnectSelected);

        vm.AutoConnectSelected = true;
        Assert.True(AutoConnectDevices.Contains(Usb1));
        Assert.True(vm.AutoConnectSelected);

        vm.Selected = Ble1;
        Assert.False(vm.AutoConnectSelected);
        Assert.True(AutoConnectDevices.Contains(Usb1));

        vm.Selected = Usb1;
        Assert.True(vm.AutoConnectSelected);

        vm.AutoConnectSelected = false;
        Assert.False(AutoConnectDevices.Contains(Usb1));
    }

    [Fact]
    public async Task AutoConnectsWhenOneSavedDeviceIsSeen_AndWaitsWhenTwoAreVisible()
    {
        AutoConnectDevices.Set(Usb1, true);
        AutoConnectDevices.Set(Ble1, true);

        var serialScanner = new FakeScanner(TransportKind.Serial);
        var bleScanner = new FakeScanner(TransportKind.Ble);
        var device = new DeviceService([serialScanner, bleScanner]);
        var vm = new ConnectViewModel(device, new DeviceSharingService(device));
        try
        {
            vm.StartWatching();
            vm.Apply([Usb1, Ble1], [TransportKind.Serial, TransportKind.Ble]);
            if (vm.ActiveAutoConnectTask is { } t0) await t0;
            Assert.Equal(ConnectionState.Disconnected, device.State);
            Assert.Empty(serialScanner.ConnectAttempts);
            Assert.Empty(bleScanner.ConnectAttempts);

            vm.Apply([Ble1], [TransportKind.Serial, TransportKind.Ble]);
            Assert.NotNull(vm.ActiveAutoConnectTask);
            await vm.ActiveAutoConnectTask!;

            Assert.Equal(ConnectionState.Connected, device.State);
            Assert.Equal(Ble1, device.Candidate);
            Assert.Equal([Ble1.Id], bleScanner.ConnectAttempts);
        }
        finally
        {
            vm.StopWatching();
            await device.DisconnectAsync();
        }
    }

    [Fact]
    public async Task SuppressAutoConnectAfterUserDisconnectUntilManualConnect()
    {
        AutoConnectDevices.Set(Usb1, true);

        var scanner = new FakeScanner();
        var device = new DeviceService([scanner]);
        var vm = new ConnectViewModel(device, new DeviceSharingService(device));
        try
        {
            vm.StartWatching();
            vm.Apply([Usb1], [TransportKind.Serial]);
            await vm.ActiveAutoConnectTask!;
            Assert.Equal(ConnectionState.Connected, device.State);
            Assert.Single(scanner.ConnectAttempts);

            // User clicks Disconnect: auto-connect must stay paused when Connect sees the device again.
            vm.StopWatching();
            vm.SuppressAutoConnect();
            await device.DisconnectAsync();

            // Android may recreate the Connect screen while the USB device stays attached.
            vm = new ConnectViewModel(device, new DeviceSharingService(device));
            vm.StartWatching();
            vm.Apply([Usb1], [TransportKind.Serial]);
            Assert.Equal(ConnectionState.Disconnected, device.State);
            Assert.Single(scanner.ConnectAttempts);

            // User connects manually: suppression is lifted for future appearances.
            vm.Selected = Usb1;
            await ((ReactiveCommand<RxVoid, RxVoid>)vm.ConnectCommand).Execute();
            Assert.Equal(ConnectionState.Connected, device.State);
            Assert.Equal(2, scanner.ConnectAttempts.Count);

            // Simulate an unexpected link drop (not user disconnect): auto-connect works again.
            vm.StopWatching();
            await device.DisconnectAsync();

            vm.StartWatching();
            vm.Apply([Usb1], [TransportKind.Serial]);
            await vm.ActiveAutoConnectTask!;
            Assert.Equal(ConnectionState.Connected, device.State);
            Assert.Equal(3, scanner.ConnectAttempts.Count);
        }
        finally
        {
            vm.StopWatching();
            await device.DisconnectAsync();
        }
    }

    [Fact]
    public async Task FailedAutoConnectDoesNotLoopUntilDeviceReappears()
    {
        AutoConnectDevices.Set(Usb1, true);

        var scanner = new FakeScanner { FailConnect = true };
        var device = new DeviceService([scanner]);
        var vm = new ConnectViewModel(device, new DeviceSharingService(device));
        try
        {
            vm.StartWatching();
            vm.Apply([Usb1], [TransportKind.Serial]);
            await vm.ActiveAutoConnectTask!;

            Assert.Equal(ConnectionState.Disconnected, device.State);
            Assert.Single(scanner.ConnectAttempts);

            // Repeated poll with the same candidate still present must not retry.
            vm.Apply([Usb1], [TransportKind.Serial]);
            Assert.Single(scanner.ConnectAttempts);

            // Unplugging and plugging back in clears the failure latch and retries.
            scanner.FailConnect = false;
            vm.Apply([], [TransportKind.Serial]);
            vm.Apply([Usb1], [TransportKind.Serial]);
            await vm.ActiveAutoConnectTask!;

            Assert.Equal(ConnectionState.Connected, device.State);
            Assert.Equal(2, scanner.ConnectAttempts.Count);
        }
        finally
        {
            vm.StopWatching();
            await device.DisconnectAsync();
        }
    }

    private sealed class FakeScanner(TransportKind kind = TransportKind.Serial) : ITransportScanner
    {
        public TransportKind Kind => kind;
        public string DisplayName => "Fake";
        public AutoScan AutoScan => AutoScan.Never;
        public bool FailConnect { get; set; }
        public List<string> ConnectAttempts { get; } = [];

        public Task<IReadOnlyList<TransportCandidate>> ScanAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TransportCandidate>>([]);

        public ITransport Create(TransportCandidate candidate)
        {
            ConnectAttempts.Add(candidate.Id);
            return new FakeTransport(candidate, FailConnect);
        }
    }

    private sealed class FakeTransport(TransportCandidate candidate, bool failConnect) : ITransport
    {
        private readonly Channel<byte[]> _replies = Channel.CreateUnbounded<byte[]>();
        private readonly FrameParser _parser = new();

        public TransportKind Kind => candidate.Kind;
        public string DisplayName => candidate.DisplayName;
        public bool IsConnected { get; private set; }

        public Task ConnectAsync(CancellationToken ct = default)
        {
            if (failConnect) throw new InvalidOperationException("Simulated connection failure");
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            foreach (var request in _parser.Push(data))
            {
                byte[] payload = request.Command switch
                {
                    Command.GetAppVersion => [2, 0],
                    Command.GetDeviceModel => [0],
                    Command.GetDeviceChipId => [1, 2, 3, 4, 5, 6, 7, 8],
                    Command.GetDeviceAddress => [1, 2, 3, 4, 5, 6],
                    Command.GetDeviceMode => [(byte)DeviceMode.Tag],
                    _ => [],
                };
                _replies.Writer.TryWrite(FrameCodec.Encode(request.Command, payload, (ushort)Status.Success));
            }
            return Task.CompletedTask;
        }

        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var reply = await _replies.Reader.ReadAsync(ct);
            reply.CopyTo(buffer);
            return reply.Length;
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            _replies.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
