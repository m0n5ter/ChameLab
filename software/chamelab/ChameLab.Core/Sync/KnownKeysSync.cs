using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using ChameLab.Services;

namespace ChameLab.Sync;

/// <summary>Syncs learned secrets by card identity, with separate fields for each key and sector position.</summary>
internal static class KnownKeysSync
{
    public static List<SyncOp> Capture(SyncDocument doc, JsonObject local, JsonObject? baseline)
    {
        var current = Fields(local);
        var previous = baseline is null ? [] : Fields(baseline);
        var ops = new List<SyncOp>();
        foreach (var (id, fields) in current)
        {
            previous.TryGetValue(id, out var before);
            var remote = doc.Find(EntityTypes.KnownCard, id);
            var changes = new Dictionary<string, JsonNode?>();
            foreach (var (name, value) in fields)
            {
                if (before is not null && JsonNode.DeepEquals(before[name], value)) continue;
                // On first sync or joining, preserve existing passwords and sector positions.
                // Keys are independent fields, so keys from both devices are retained.
                if (baseline is null && remote is { IsDeleted: false } && remote.Value(name) is not null) continue;
                changes[name] = value;
            }
            if (before is not null)
                foreach (var (name, _) in before)
                    if (!fields.ContainsKey(name)) changes[name] = null;

            if (changes.Count > 0 && remote is { IsDeleted: true })
            {
                // A new observation can revive a deleted card. Do not revive its removed secrets.
                foreach (var name in remote.Fields.Keys)
                    if (!fields.ContainsKey(name)) changes[name] = null;
                foreach (var (name, value) in fields) changes[name] = value;
            }
            if (doc.Change(EntityTypes.KnownCard, id, changes) is { } op) ops.Add(op);
        }
        foreach (var id in previous.Keys)
            if (!current.ContainsKey(id) && doc.Delete(EntityTypes.KnownCard, id) is { } op) ops.Add(op);
        return ops;
    }

    public static JsonObject Materialize(SyncDocument doc, JsonObject local)
    {
        var localEntries = KnownCardKeys.ParseEntriesForMerge(local);
        var cards = new List<(KnownCardFamily Family, string Uid, JsonObject Card)>();
        foreach (var view in doc.View(EntityTypes.KnownCard))
        {
            var fields = view.Fields;
            var familyName = StringValue(fields["family"]);
            var uid = StringValue(fields["uid"]);
            var family = KnownCardFamilies.All.Cast<KnownCardFamily?>()
                .FirstOrDefault(f => f!.Value.JsonName() == familyName);
            if (family is not { } fam || uid is not { Length: > 0 } || uid.Length % 2 != 0
                || !uid.All(Uri.IsHexDigit) || view.Id != Id(fam, uid)) continue;
            var card = new JsonObject { ["family"] = familyName, ["uid"] = uid };
            if (StringValue(fields["tag"]) is { } tag) card["tag"] = tag;

            if (fam == KnownCardFamily.MifareClassic)
            {
                var keys = fields.Where(p => p.Key.StartsWith("key:", StringComparison.Ordinal)
                    && p.Value is JsonValue value && value.TryGetValue<bool>(out var present) && present
                    && IsHex(p.Key[4..], 12)).Select(p => p.Key[4..]).ToHashSet(StringComparer.Ordinal);
                var ordered = (localEntries.GetValueOrDefault(new(fam, uid))?.Keys ?? [])
                    .Where(keys.Contains).Concat(keys.Order(StringComparer.Ordinal)).Distinct(StringComparer.Ordinal);
                card["keys"] = new JsonArray(ordered.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
                var positions = new JsonArray();
                for (var sector = 0; sector < 40; sector++)
                    foreach (var type in new[] { "A", "B" })
                        if (StringValue(fields[$"sector:{sector}:{type}"]) is { } key && keys.Contains(key))
                            positions.Add((JsonNode)new JsonObject { ["sector"] = sector, ["type"] = type, ["key"] = key });
                if (positions.Count > 0) card["sectors"] = positions;
            }
            else
            {
                if (StringValue(fields["password"]) is not { } password || !IsHex(password, 8)) continue;
                card["password"] = password;
            }
            cards.Add((fam, uid, card));
        }
        return new JsonObject
        {
            ["version"] = 2,
            ["cards"] = new JsonArray(cards.OrderBy(c => c.Family).ThenBy(c => c.Uid, StringComparer.Ordinal)
                .Select(c => (JsonNode)c.Card).ToArray()),
        };
    }

    private static Dictionary<string, JsonObject> Fields(JsonObject snapshot)
    {
        var entries = KnownCardKeys.ParseEntriesForMerge(snapshot);
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var (id, entry) in entries)
        {
            var fields = new JsonObject { ["family"] = id.Family.JsonName(), ["uid"] = id.Uid };
            if (entry.Tag is { } tag) fields["tag"] = tag.ToString();
            if (entry.Password is { } password) fields["password"] = password;
            foreach (var key in entry.Keys) fields["key:" + key] = true;
            foreach (var p in entry.Positions)
                fields[$"sector:{p.Sector}:{p.KeyType}"] = p.Key;
            result[Id(id.Family, id.Uid)] = fields;
        }
        return result;
    }

    private static string Id(KnownCardFamily family, string uid) => family.JsonName() + ":" + uid;
    private static string? StringValue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static bool IsHex(string text, int length) => text.Length == length && text.All(Uri.IsHexDigit);
}
