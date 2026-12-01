using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace ChameLab.Services;

/// <summary>Lets the single-threaded browser runtime process input and paint during startup.</summary>
internal sealed class LibraryLoadYield
{
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(12);
    private long _lastYield = Stopwatch.GetTimestamp();

    public async ValueTask CheckpointAsync()
    {
        if (Stopwatch.GetElapsedTime(_lastYield) < Budget) return;
        await NextTurnAsync();
    }

    public async ValueTask NextTurnAsync()
    {
        // A browser timer returns to the event loop, which can render between batches.
        await Task.Delay(1);
        _lastYield = Stopwatch.GetTimestamp();
    }
}
