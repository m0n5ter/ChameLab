using System.Text.Json.Serialization;
using Lua;

namespace ChameLab.Plugins;

public sealed record CardParseBalance(string Label, string Value, string? Note = null);

public sealed record CardParseField(string Label, string Value, bool Copyable = false);

public sealed record CardParseSubscription(
    string Name,
    string? ValidFrom = null,
    string? ValidTo = null,
    string? Remaining = null,
    string? Status = null,
    string? Agency = null);

public sealed record CardParseTrip(
    string? Timestamp = null,
    string? Mode = null,
    string? Agency = null,
    string? Line = null,
    string? From = null,
    string? To = null,
    string? Fare = null,
    string? BalanceAfter = null,
    string? Note = null);

public sealed record CardParseSection(string Title, CardParseField[] Items);

public sealed record CardParseResult
{
    public required string Title { get; init; }
    public string? Subtitle { get; init; }
    public string? CardNumber { get; init; }
    public CardParseBalance[] Balances { get; init; } = [];
    public CardParseField[] Fields { get; init; } = [];
    public CardParseSubscription[] Subscriptions { get; init; } = [];
    public CardParseTrip[] Trips { get; init; } = [];
    public CardParseSection[] Sections { get; init; } = [];
    public string[] Warnings { get; init; } = [];

    private const int MaxListItems = 256;
    private const int MaxSections = 32;
    private const int MaxStringLength = 512;

    private static readonly HashSet<string> ValidModes = new(StringComparer.Ordinal)
    {
        "metro", "bus", "tram", "train", "ferry", "topup", "other",
    };

    internal static CardParseResult FromLua(LuaTable table)
    {
        var title = RequiredString(table, "title", 120);
        return new CardParseResult
        {
            Title = title,
            Subtitle = OptionalString(table, "subtitle", 200),
            CardNumber = OptionalString(table, "card_number", 120) ?? OptionalString(table, "serial", 120),
            Balances = ReadArray(table, "balances", MaxListItems, ReadBalance),
            Fields = ReadArray(table, "fields", MaxListItems, ReadField),
            Subscriptions = ReadArray(table, "subscriptions", MaxListItems, ReadSubscription),
            Trips = ReadArray(table, "trips", MaxListItems, ReadTrip),
            Sections = ReadArray(table, "sections", MaxSections, ReadSection),
            Warnings = ReadStringArray(table, "warnings", 64, MaxStringLength),
        };
    }

    private static CardParseBalance ReadBalance(LuaTable item) => new(
        RequiredString(item, "label", 120),
        RequiredString(item, "value", 120),
        OptionalString(item, "note", 200));

    private static CardParseField ReadField(LuaTable item) => new(
        RequiredString(item, "label", 120),
        RequiredString(item, "value", MaxStringLength),
        OptionalBool(item, "copyable"));

    private static CardParseSubscription ReadSubscription(LuaTable item) => new(
        RequiredString(item, "name", 200),
        OptionalString(item, "valid_from", 80),
        OptionalString(item, "valid_to", 80),
        OptionalString(item, "remaining", 120),
        OptionalString(item, "status", 80),
        OptionalString(item, "agency", 120));

    private static CardParseTrip ReadTrip(LuaTable item)
    {
        var mode = OptionalString(item, "mode", 32)?.ToLowerInvariant();
        if (mode is not null && !ValidModes.Contains(mode)) mode = "other";
        return new CardParseTrip(
            OptionalString(item, "timestamp", 80),
            mode,
            OptionalString(item, "agency", 120),
            OptionalString(item, "line", 120),
            OptionalString(item, "from", 200),
            OptionalString(item, "to", 200),
            OptionalString(item, "fare", 80),
            OptionalString(item, "balance_after", 80),
            OptionalString(item, "note", MaxStringLength));
    }

    private static CardParseSection ReadSection(LuaTable item) => new(
        RequiredString(item, "title", 120),
        ReadArray(item, "items", MaxListItems, ReadField));

    private static string RequiredString(LuaTable table, string key, int maxLength)
    {
        var value = OptionalString(table, key, maxLength);
        if (string.IsNullOrWhiteSpace(value))
            throw new FormatException($"Card parser result requires a non-empty string field '{key}'.");
        return value;
    }

    private static string? OptionalString(LuaTable table, string key, int maxLength)
    {
        var raw = table[key];
        if (raw.Type == LuaValueType.Nil) return null;
        string text;
        if (raw.Type == LuaValueType.String) text = raw.Read<string>();
        else if (raw.Type == LuaValueType.Number)
        {
            var number = raw.Read<double>();
            if (!double.IsFinite(number))
                throw new FormatException($"Card parser field '{key}' must be a finite number or string.");
            text = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        else throw new FormatException($"Card parser field '{key}' must be a string.");
        if (text.Length > maxLength)
            throw new FormatException($"Card parser field '{key}' exceeds {maxLength} characters.");
        return text;
    }

    private static bool OptionalBool(LuaTable table, string key)
    {
        var raw = table[key];
        if (raw.Type == LuaValueType.Nil) return false;
        if (raw.Type != LuaValueType.Boolean)
            throw new FormatException($"Card parser field '{key}' must be a boolean.");
        return raw.Read<bool>();
    }

    private static T[] ReadArray<T>(LuaTable parent, string key, int maxItems, Func<LuaTable, T> reader)
    {
        var raw = parent[key];
        if (raw.Type == LuaValueType.Nil) return [];
        if (!raw.TryRead<LuaTable>(out var list))
            throw new FormatException($"Card parser field '{key}' must be an array.");
        var count = list.ArrayLength;
        if (count > maxItems)
            throw new FormatException($"Card parser field '{key}' exceeds {maxItems} items.");
        var items = new List<T>(count);
        for (var i = 1; i <= count; i++)
        {
            var element = list[i];
            if (element.Type == LuaValueType.Nil) continue;
            if (!element.TryRead<LuaTable>(out var entry))
                throw new FormatException($"Card parser field '{key}[{i}]' must be a table.");
            items.Add(reader(entry));
        }
        return items.ToArray();
    }

    private static string[] ReadStringArray(LuaTable parent, string key, int maxItems, int maxLength)
    {
        var raw = parent[key];
        if (raw.Type == LuaValueType.Nil) return [];
        if (!raw.TryRead<LuaTable>(out var list))
            throw new FormatException($"Card parser field '{key}' must be an array of strings.");
        var count = list.ArrayLength;
        if (count > maxItems)
            throw new FormatException($"Card parser field '{key}' exceeds {maxItems} items.");
        var items = new List<string>(count);
        for (var i = 1; i <= count; i++)
        {
            var element = list[i];
            if (element.Type == LuaValueType.Nil) continue;
            if (element.Type != LuaValueType.String)
                throw new FormatException($"Card parser field '{key}[{i}]' must be a string.");
            var text = element.Read<string>();
            if (text.Length > maxLength)
                throw new FormatException($"Card parser field '{key}[{i}]' exceeds {maxLength} characters.");
            if (!string.IsNullOrWhiteSpace(text)) items.Add(text);
        }
        return items.ToArray();
    }
}

public sealed record CardParserMatch(
    string PluginId,
    string PluginName,
    [property: JsonIgnore] byte[]? IconData,
    CardParseResult? Result,
    string? Error = null);
