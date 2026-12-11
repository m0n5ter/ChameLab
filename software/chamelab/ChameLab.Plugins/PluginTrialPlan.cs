using ChameLab.Models;
using ChameLab.Services;

namespace ChameLab.Plugins;

internal static class PluginTrialPlan
{
    public const int MaxCombinations = 256;

    public static IReadOnlyList<IReadOnlyList<KnownMifareKey>> Build(IReadOnlyList<KnownMifareKey> keys)
    {
        var axes = keys.GroupBy(k => (k.Sector, k.KeyType)).OrderBy(g => g.Key.Sector).ThenBy(g => g.Key.KeyType)
            .Select(g => g.DistinctBy(k => Convert.ToHexString(k.Key)).OrderBy(k => Convert.ToHexString(k.Key), StringComparer.Ordinal).ToArray())
            .ToArray();
        if (axes.Length == 0) throw new ArgumentException("Recover keys before starting combination trials.");
        var count = 1;
        foreach (var axis in axes)
        {
            if (axis.Length > MaxCombinations / count)
                throw new ArgumentException("More than 256 combinations. Narrow the candidate keys before trialing; no combinations were applied.");
            count *= axis.Length;
        }
        var result = new List<IReadOnlyList<KnownMifareKey>>(count);
        var current = new KnownMifareKey[axes.Length];
        void Add(int depth)
        {
            if (depth == axes.Length) { result.Add(current.ToArray()); return; }
            foreach (var key in axes[depth]) { current[depth] = key; Add(depth + 1); }
        }
        Add(0);
        return result;
    }

    public static string Summary(IReadOnlyList<KnownMifareKey> keys) => string.Join(", ",
        keys.Select(k => $"S{k.Sector}{k.KeyType}: {Convert.ToHexString(k.Key)}"));
}

/// <summary>One complete tap, armed outside the field, with a release debounce before advancing.</summary>
internal sealed class PluginTapTracker
{
    private bool _armed;
    private bool _sawField;
    private long? _releasedAt;

    public bool Observe(bool fieldActive, long milliseconds)
    {
        if (!_armed) { _armed = !fieldActive; return false; }
        if (fieldActive) { _sawField = true; _releasedAt = null; return false; }
        if (!_sawField) return false;
        _releasedAt ??= milliseconds;
        return milliseconds - _releasedAt.Value >= 850;
    }
}
