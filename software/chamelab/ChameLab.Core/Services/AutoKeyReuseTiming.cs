using System;

namespace ChameLab.Services;

/// <summary>Measured cost and yield of spreading confirmed keys on the current card.</summary>
internal sealed class AutoKeyReuseTiming
{
    private double _milliseconds;
    private int _pairs;
    private int _hits;

    internal void Record(TimeSpan elapsed, int pairs, int hits)
    {
        if (elapsed <= TimeSpan.Zero || pairs <= 0) return;
        _milliseconds += elapsed.TotalMilliseconds;
        _pairs += pairs;
        _hits += hits;
    }

    internal bool ShouldCheck(int pairs, TimeSpan? recoveryTime)
    {
        if (pairs <= 0) return false;
        if (_pairs == 0 || recoveryTime is null) return true;

        var cost = _milliseconds / _pairs * pairs;
        // An optimistic extra hit keeps cheap probes worthwhile while evidence is scarce.
        // Its influence decreases as we check more pairs without turning reuse into a permanent blacklist.
        var expectedHits = (double)(_hits + 1) / (_pairs + 1) * pairs;
        return cost <= expectedHits * recoveryTime.Value.TotalMilliseconds;
    }
}
