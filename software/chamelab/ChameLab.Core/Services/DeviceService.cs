using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Transport;

namespace ChameLab.Services;

public enum ConnectionState { Disconnected, Connecting, Connected }

/// <summary>
/// Central connection state holder shared by all view models. Owns the active
/// <see cref="ChameleonConnection"/>/<see cref="ChameleonClient"/> and the set of
/// platform-provided transport scanners.
/// </summary>
public sealed class DeviceService(IEnumerable<ITransportScanner> scanners)
{
    private readonly IReadOnlyList<ITransportScanner> _scanners = scanners.ToList();
    private ChameleonConnection? _conn;
    private CancellationTokenSource? _stateMonitor;
    private uint[]? _slotRevisions;
    private readonly object _liveSync = new();

    public DeviceState? LiveState { get; private set; }
    public event Action<DeviceState>? DeviceChanged;

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    /// <summary>A manual disconnect pauses auto-connect across screens sharing this device session.</summary>
    public bool AutoConnectSuppressed { get; set; }
    public ChameleonClient? Client { get; private set; }
    public DeviceInfo? DeviceInfo { get; private set; }
    public DeviceStorageStats? StorageStats { get; private set; }
    public event Action? StorageStatsChanged;
    /// <summary>What the current (or last) connection was made to.</summary>
    public TransportCandidate? Candidate { get; private set; }

    public IReadOnlyList<ITransportScanner> Scanners => _scanners;

    public event Action<ConnectionState>? StateChanged;

    public async Task<DeviceStorageStats?> RefreshStorageStatsAsync(ChameleonClient client, CancellationToken ct = default)
    {
        if (!ReferenceEquals(Client, client)) return null;
        var stats = await client.GetStorageStatsAsync(ct);
        lock (_liveSync)
        {
            if (!ReferenceEquals(Client, client)) return null;
            if (!ReferenceEquals(StorageStats, stats))
            {
                StorageStats = stats;
                StorageStatsChanged?.Invoke();
            }
            return stats;
        }
    }

    private void SetState(ConnectionState s)
    {
        State = s;
        StateChanged?.Invoke(s);
    }

    /// <summary>
    /// Scans the registered transports and returns a flat candidate list. <paramref name="trigger"/>
    /// says why the scan runs: <see cref="AutoScan.Never"/> is an explicit Rescan and scans
    /// everything; automatic scans skip scanners that don't allow running for that reason.
    /// </summary>
    public async Task<IReadOnlyList<TransportCandidate>> ScanAsync(
        AutoScan trigger = AutoScan.Never, CancellationToken ct = default)
    {
        var all = new List<TransportCandidate>();
        foreach (var scanner in _scanners)
        {
            if (!RunsOn(scanner, trigger)) continue;
            try { all.AddRange(await scanner.ScanAsync(trigger, ct)); }
            catch (Exception ex) { Console.WriteLine($"[Scan] {scanner.DisplayName} failed: {ex}"); }
        }
        return all;
    }

    /// <summary>Whether a scan for <paramref name="trigger"/> runs <paramref name="scanner"/>; watchers report on their own.</summary>
    public static bool RunsOn(ITransportScanner scanner, AutoScan trigger) =>
        trigger == AutoScan.Never || (scanner.AutoScan >= trigger && scanner is not ITransportWatcher);

    /// <summary>Scans only the transport of <paramref name="kind"/>, whatever its auto-scan policy.</summary>
    public async Task<IReadOnlyList<TransportCandidate>> ScanAsync(TransportKind kind, CancellationToken ct = default)
    {
        var scanner = _scanners.FirstOrDefault(s => s.Kind == kind);
        return scanner is null ? [] : await scanner.ScanAsync(ct);
    }

    public async Task ConnectAsync(TransportCandidate candidate, CancellationToken ct = default)
    {
        AutoConnectSuppressed = false;
        await DisconnectAsync();
        var scanner = _scanners.First(s => s.Kind == candidate.Kind);
        var transport = scanner.Create(candidate);

        SetState(ConnectionState.Connecting);
        try
        {
            var conn = new ChameleonConnection(transport);
            conn.Disconnected += ex =>
            {
                Console.WriteLine($"[Device] {candidate.Id} link dropped: {ex}");
                _ = HandleDropAsync(conn);
            };
            await conn.OpenAsync(ct);

            var client = new ChameleonClient(conn);
            var info = await client.GetDeviceInfoAsync(ct);

            _conn = conn;
            Client = client;
            DeviceInfo = info;
            Candidate = candidate;
            conn.DeviceStateChanged += frame =>
            {
                try { PublishDeviceState(client, DeviceState.Decode(frame.Data)); }
                catch (FormatException) { /* An unknown event payload must not break the RPC reader. */ }
            };
            if ((await client.GetCapabilitiesAsync(ct)).Contains((ushort)Command.DeviceState))
            {
                await client.GetDeviceStateAsync(subscribe: true, ct);
                _stateMonitor = new CancellationTokenSource();
                _ = MonitorDeviceStateAsync(client, _stateMonitor.Token);
            }
            SetState(ConnectionState.Connected);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Device] Connecting to {candidate.Id} failed: {ex}");
            if (ReferenceEquals(_conn?.Transport, transport)) await DisconnectAsync();
            else
            {
                await transport.DisposeAsync();
                SetState(ConnectionState.Disconnected);
            }
            throw;
        }
    }

    private void PublishDeviceState(ChameleonClient client, DeviceState state)
    {
        lock (_liveSync)
        {
            if (!ReferenceEquals(Client, client)) return;
            var changed = state.ChangedSlots;
            if (state.SlotRevisions is { } revisions)
            {
                for (var i = 0; i < 8; i++)
                    if (_slotRevisions is null || _slotRevisions[i] != revisions[i]) changed |= (byte)(1 << i);
                _slotRevisions = revisions;
            }
            state = state with { ChangedSlots = changed };
            var previous = LiveState;
            LiveState = state;
            if (changed == 0 && previous is not null && previous.ActiveSlot == state.ActiveSlot
                && previous.Mode == state.Mode && previous.FieldActive == state.FieldActive && previous.Battery == state.Battery) return;
            // Subscribers only enqueue UI work. Keep publication ordered with incoming events and resync replies.
            DeviceChanged?.Invoke(state);
        }
    }

    private async Task MonitorDeviceStateAsync(ChameleonClient client, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                try { await client.Connection.TryRunWhenIdleAsync(async () => await client.GetDeviceStateAsync(ct: ct)); }
                catch (Exception ex) when (!ct.IsCancellationRequested && !client.Connection.IsClosed)
                {
                    Console.WriteLine($"[Device] State resync failed, will retry: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Console.WriteLine($"[Device] State resync stopped: {ex.Message}"); }
    }

    private async Task HandleDropAsync(ChameleonConnection conn)
    {
        // A drop during the handshake fails ConnectAsync itself; a late drop from an older
        // connection must not tear down the current one.
        if (!ReferenceEquals(_conn, conn)) return;
        Console.WriteLine($"[Device] {Candidate?.Id} disconnected unexpectedly.");
        await DisconnectAsync();
    }

    public async Task DisconnectAsync()
    {
        var monitor = Interlocked.Exchange(ref _stateMonitor, null);
        monitor?.Cancel();
        monitor?.Dispose();
        var conn = _conn;
        _conn = null;
        Client = null;
        DeviceInfo = null;
        lock (_liveSync)
        {
            LiveState = null;
            if (StorageStats is not null)
            {
                StorageStats = null;
                StorageStatsChanged?.Invoke();
            }
            _slotRevisions = null;
        }
        if (conn is not null)
            await conn.DisposeAsync();
        SetState(ConnectionState.Disconnected);
    }
}
