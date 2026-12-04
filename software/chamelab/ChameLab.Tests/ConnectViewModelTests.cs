using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Services;
using ChameLab.Transport;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

[Collection(AppSettingsCollection.Name)]
public sealed class ConnectViewModelTests
{
    [Fact]
    public void Apply_SortsCandidatesAlphabeticallyAndKeepsOrderAcrossPartialRescans()
    {
        var device = new DeviceService([new DummyScanner(TransportKind.Serial), new DummyScanner(TransportKind.Ble)]);
        var vm = new ConnectViewModel(device, new DeviceSharingService(device));

        var com10 = new TransportCandidate(TransportKind.Serial, "COM10", "Chameleon (COM10)");
        var com2 = new TransportCandidate(TransportKind.Serial, "COM2", "Chameleon (COM2)");
        var ultra = new TransportCandidate(TransportKind.Ble, "22222222-2222-2222-2222-222222222222", "ChameleonUltra", "BLE · RSSI -55");
        var lite = new TransportCandidate(TransportKind.Ble, "11111111-1111-1111-1111-111111111111", "ChameleonLite", "BLE · RSSI -60");

        vm.Apply([ultra, com10, lite, com2], [TransportKind.Serial, TransportKind.Ble]);

        Assert.Equal([com2, com10, lite, ultra], vm.Candidates);
        vm.Selected = lite;

        // Rescanning only Serial must not push COM ports after BLE devices.
        vm.Apply([com10, com2], [TransportKind.Serial]);
        Assert.Equal([com2, com10, lite, ultra], vm.Candidates);
        Assert.Equal(lite, vm.Selected);

        // Rescanning BLE with updated RSSI in reversed order must keep both the order and selection.
        var ultraUpdated = ultra with { Detail = "BLE · RSSI -48" };
        var liteUpdated = lite with { Detail = "BLE · RSSI -72" };
        vm.Apply([ultraUpdated, liteUpdated], [TransportKind.Ble]);
        Assert.Equal([com2, com10, liteUpdated, ultraUpdated], vm.Candidates);
        Assert.Equal(liteUpdated, vm.Selected);
    }

    [Fact]
    public void Apply_BreaksSameDisplayNameTiesDeterministically()
    {
        var device = new DeviceService([new DummyScanner(TransportKind.Ble)]);
        var vm = new ConnectViewModel(device, new DeviceSharingService(device));

        var a = new TransportCandidate(TransportKind.Ble, "11111111-1111-1111-1111-111111111111", "ChameleonUltra", "BLE · RSSI -50");
        var b = new TransportCandidate(TransportKind.Ble, "22222222-2222-2222-2222-222222222222", "ChameleonUltra", "BLE · RSSI -60");

        vm.Apply([b, a], [TransportKind.Ble]);
        Assert.Equal([a, b], vm.Candidates);

        var aUpdated = a with { Detail = "BLE · RSSI -75" };
        var bUpdated = b with { Detail = "BLE · RSSI -42" };
        vm.Apply([bUpdated, aUpdated], [TransportKind.Ble]);
        Assert.Equal([aUpdated, bUpdated], vm.Candidates);
    }

    private sealed class DummyScanner(TransportKind kind) : ITransportScanner
    {
        public TransportKind Kind => kind;
        public string DisplayName => kind.ToString();
        public AutoScan AutoScan => AutoScan.Never;
        public Task<IReadOnlyList<TransportCandidate>> ScanAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TransportCandidate>>([]);
        public ITransport Create(TransportCandidate candidate) => throw new NotSupportedException();
    }
}
