using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using ChameLab.Transport;

namespace ChameLab.Services;

/// <summary>
/// Persists the list of device endpoints (USB serial ports and BLE identifiers)
/// that the Connect page should connect to automatically when seen alone.
/// </summary>
public static class AutoConnectDevices
{
    private const string Setting = "autoConnectDevices";

    public static bool CanAutoConnect(TransportCandidate? candidate) =>
        candidate is { Kind: TransportKind.Serial or TransportKind.Ble };

    public static string KeyOf(TransportCandidate candidate) => $"{candidate.Kind}:{candidate.Id}";

    private static HashSet<string> Load(JsonNode? value) =>
        value is JsonArray ids
            ? ids.Select(n => n is JsonValue v && v.TryGetValue<string>(out var key) ? key : null)
                .OfType<string>().ToHashSet(StringComparer.Ordinal)
            : new(StringComparer.Ordinal);

    public static bool Contains(TransportCandidate? candidate) =>
        CanAutoConnect(candidate) && Load(AppSettings.Get(Setting)).Contains(KeyOf(candidate!));

    public static void Set(TransportCandidate candidate, bool enabled)
    {
        if (!CanAutoConnect(candidate)) return;
        var key = KeyOf(candidate);
        AppSettings.Update(Setting, value =>
        {
            var keys = Load(value);
            if (enabled) keys.Add(key); else keys.Remove(key);
            return new JsonArray(keys.Order(StringComparer.Ordinal).Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
        });
    }

    /// <summary>
    /// Returns the single candidate in <paramref name="candidates"/> present in the saved
    /// auto-connect list, or null when none or more than one saved device is visible.
    /// </summary>
    public static TransportCandidate? FindSingleMatch(IEnumerable<TransportCandidate> candidates)
    {
        var saved = Load(AppSettings.Get(Setting));
        if (saved.Count == 0) return null;
        TransportCandidate? match = null;
        foreach (var candidate in candidates)
        {
            if (!CanAutoConnect(candidate) || !saved.Contains(KeyOf(candidate))) continue;
            if (match is not null) return null;
            match = candidate;
        }
        return match;
    }
}
