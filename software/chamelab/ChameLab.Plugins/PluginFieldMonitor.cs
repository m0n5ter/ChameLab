using System.Diagnostics;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.Plugins;

/// <summary>Observes every field transition, including taps shorter than the UI's polling interval.</summary>
internal sealed class PluginFieldMonitor(ChameleonClient client, bool preserveSubscription) : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private PluginTapTracker _tap = new();
    private bool _field;
    public bool FieldActive { get { lock (_sync) return _field; } }
    public bool TapCompleted { get { lock (_sync) return _tap.Observe(_field, _clock.ElapsedMilliseconds); } }

    public async Task StartAsync(CancellationToken ct)
    {
        client.Connection.DeviceStateChanged += OnState;
        await client.GetDeviceStateAsync(subscribe: true, ct: ct).ConfigureAwait(false);
    }

    private void OnState(ChameleonFrame frame)
    {
        DeviceState state;
        try { state = DeviceState.Decode(frame.Data); }
        catch (FormatException) { return; }
        lock (_sync)
        {
            _field = state.FieldActive;
            _tap.Observe(_field, _clock.ElapsedMilliseconds);
        }
    }

    public void ResetTap()
    {
        lock (_sync)
        {
            _tap = new();
            _tap.Observe(_field, _clock.ElapsedMilliseconds);
        }
    }

    public Task PollAsync(CancellationToken ct) => client.GetDeviceStateAsync(ct: ct);

    public async ValueTask DisposeAsync()
    {
        client.Connection.DeviceStateChanged -= OnState;
        if (preserveSubscription || client.Connection.IsClosed) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.GetDeviceStateAsync(subscribe: false, ct: timeout.Token).ConfigureAwait(false);
    }
}
