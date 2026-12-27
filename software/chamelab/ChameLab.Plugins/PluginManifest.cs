using System.Text.Json;
using System.Text.Json.Serialization;
using ChameLab.Protocol;

namespace ChameLab.Plugins;

public sealed record PluginManifest
{
    public int SchemaVersion { get; set; } = 1;
    public int ApiVersion { get; set; } = 1;
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public string Description { get; set; } = "";
    public string EntryPoint { get; set; } = "main.lua";
    public string? Icon { get; set; }
    public string? Compatibility { get; set; }
    public string[] Permissions { get; set; } = [];
    public PluginCardParser? CardParser { get; init; }
    public PluginAction[] Actions { get; init; } = [];

    internal void Validate()
    {
        if (SchemaVersion != 1 || ApiVersion != 1 || Compatibility is not (null or "cugui"))
            throw new FormatException("Unsupported plugin schema or API version. This host supports version 1.");
        if (!IsIdentifier(Id) || string.IsNullOrWhiteSpace(Name) || Name.Length > 100
            || Description is null || Description.Length > 2000
            || !System.Version.TryParse(Version, out var version) || version.Major < 0)
            throw new FormatException("Invalid plugin identity, name, description, or version.");
        if (Permissions is null || Permissions.Length > PluginPermissions.All.Length
            || Permissions.Distinct(StringComparer.Ordinal).Count() != Permissions.Length
            || Permissions.Any(p => !PluginPermissions.All.Contains(p, StringComparer.Ordinal)))
            throw new FormatException("Unknown or duplicate plugin permission.");
        CardParser?.Validate();
        var minActions = CardParser is null ? 1 : 0;
        if (Actions is null || Actions.Length < minActions || Actions.Length > 32
            || Actions.Any(a => a is null) || Actions.Select(a => a.Id).Distinct(StringComparer.Ordinal).Count() != Actions.Length)
            throw new FormatException(CardParser is null
                ? "A plugin must declare 1-32 actions with unique IDs."
                : "A card parser plugin may declare 0-32 actions with unique IDs.");
        foreach (var action in Actions) action.Validate();
    }

    internal static bool IsIdentifier(string? value) => value is { Length: > 0 and <= 80 }
        && char.IsAsciiLetterLower(value[0])
        && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.')
        && !value.Contains("..", StringComparison.Ordinal) && !value.EndsWith('.');
}

public static class PluginPermissions
{
    public const string Storage = "storage";
    public const string DeviceRead = "device.read";
    public const string DeviceWrite = "device.write";
    public const string EmrtdRead = "emrtd.read";
    public const string LibraryRead = "library.read";
    public const string LibraryWrite = "library.write";
    public const string SettingsRead = "settings.read";
    public const string SettingsWrite = "settings.write";
    public const string OfflineRecovery = "recovery.offline";
    public const string Mfkey32 = "recovery.mfkey32";
    public const string DeviceRecovery = "recovery.device";
    public const string KnownKeysWrite = "known-keys.write";
    internal static readonly string[] All = [Storage, DeviceRead, DeviceWrite, EmrtdRead, LibraryRead, LibraryWrite,
        SettingsRead, SettingsWrite, OfflineRecovery, Mfkey32, DeviceRecovery, KnownKeysWrite];
}

public sealed record PluginAction
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 30;
    public PluginInput[] Inputs { get; set; } = [];

    internal void Validate()
    {
        if (!PluginManifest.IsIdentifier(Id) || string.IsNullOrWhiteSpace(Name) || Name.Length > 100
            || Description is null || Description.Length > 2000 || TimeoutSeconds is < 1 or > 1800 || Inputs is null || Inputs.Length > 32
            || Inputs.Any(i => i is null) || Inputs.Select(i => i.Name).Distinct(StringComparer.Ordinal).Count() != Inputs.Length)
            throw new FormatException("Invalid plugin action or input definitions.");
        foreach (var input in Inputs)
        {
            if (!PluginManifest.IsIdentifier(input.Name) || string.IsNullOrWhiteSpace(input.Label) || input.Label.Length > 100
                || input.Type is not ("string" or "number" or "integer" or "boolean" or "bytes" or "choice")
                || input.MaxBytes is < 1 or > 4096 || input.ByteLength is <= 0 or > 4096
                || input.ByteLength > input.MaxBytes || input.Type != "bytes" && input.ByteLength is not null)
                throw new FormatException("Plugin inputs require a name, label, supported type, and valid byte limits (1-4096).");
            if (input.Type == "choice") PluginChoices.Validate(input.Choices, input.Presentation);
            else if (input.Choices is null || input.Choices.Length > 0 || input.Presentation != "dropdown")
                throw new FormatException("Choice options apply only to choice inputs.");
            if (input.Default.ValueKind != JsonValueKind.Undefined) input.ValidateValue(input.Default);
        }
    }

    public Dictionary<string, JsonElement> ParseArguments(string json)
    {
        if (json.Length > 32768) throw new ArgumentException("Plugin arguments exceed 32 KiB.");
        using var document = ParseDocument(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("Plugin arguments must be a JSON object.");
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            var input = Inputs.FirstOrDefault(i => i.Name == property.Name)
                ?? throw new ArgumentException("Unknown plugin input: " + property.Name);
            input.ValidateValue(property.Value);
            if (!values.TryAdd(property.Name, property.Value.Clone())) throw new ArgumentException("Duplicate plugin input: " + property.Name);
        }
        foreach (var input in Inputs)
        {
            if (values.ContainsKey(input.Name)) continue;
            if (input.Default.ValueKind != JsonValueKind.Undefined) values.Add(input.Name, input.Default.Clone());
            else if (input.Required) throw new ArgumentException("Missing plugin input: " + input.Name);
        }
        return values;
    }

    private static JsonDocument ParseDocument(string json)
    {
        try { return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 }); }
        catch (JsonException ex) { throw new ArgumentException("Invalid plugin input JSON: " + ex.Message, ex); }
    }
}

public sealed record PluginInput
{
    public required string Name { get; init; }
    public required string Label { get; init; }
    public string Type { get; set; } = "string";
    public bool Required { get; set; }
    public int? ByteLength { get; set; }
    public int MaxBytes { get; set; } = 4096;
    public PluginDialogOption[] Choices { get; set; } = [];
    public string Presentation { get; set; } = "dropdown";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Default { get; set; }

    internal void ValidateValue(JsonElement value)
    {
        var valid = Type switch
        {
            "string" => value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 8192,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "number" => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n),
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && Math.Abs((double)n) <= 9007199254740991d,
            "bytes" => ValidBytes(value),
            "choice" => value.ValueKind == JsonValueKind.String && Choices.Any(c => c.Value == value.GetString()),
            _ => false,
        };
        if (!valid) throw new ArgumentException($"Invalid {Type} value for plugin input {Name}.");
    }

    private bool ValidBytes(JsonElement value)
    {
        try
        {
            var bytes = ReadBytes(value);
            return bytes.Length <= MaxBytes && (ByteLength is null || bytes.Length == ByteLength);
        }
        catch (ArgumentException) { return false; }
        catch (FormatException) { return false; }
    }

    /// <summary>Byte parameters accept hex strings or JSON byte arrays and reach Lua as byte tables.</summary>
    public static byte[] ReadBytes(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var hex = value.GetString()!;
            if (hex.Length > 8192) throw new ArgumentException("Byte parameters are limited to 4096 bytes.");
            return Convert.FromHexString(hex);
        }
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 4096)
            throw new ArgumentException("Expected a hex string or an array of at most 4096 bytes.");
        var bytes = new byte[value.GetArrayLength()];
        var i = 0;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetByte(out var b))
                throw new ArgumentException("Byte values must be integers from 0 to 255.");
            bytes[i++] = b;
        }
        return bytes;
    }
}

public sealed record PluginCardParser
{
    public string[] Tags { get; set; } = [];
    public int TimeoutMs { get; set; } = 2000;

    internal void Validate()
    {
        if (TimeoutMs is < 100 or > 10_000)
            throw new FormatException("Card parser timeoutMs must be between 100 and 10000.");
        if (Tags is null || Tags.Length > 64
            || Tags.Distinct(StringComparer.Ordinal).Count() != Tags.Length
            || Tags.Any(t => string.IsNullOrEmpty(t) || !Enum.TryParse<TagSpecificType>(t, false, out var tag) || tag == TagSpecificType.Undefined))
            throw new FormatException("Card parser tags must be unique valid tag type names.");
    }

    public bool Accepts(TagSpecificType tag) =>
        Tags.Length == 0 || Tags.Contains(tag.ToString(), StringComparer.Ordinal);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PluginManifest))]
[JsonSerializable(typeof(PluginRegistry))]
[JsonSerializable(typeof(CardParseResult))]
[JsonSerializable(typeof(CardParserMatch[]))]
internal partial class PluginJsonContext : JsonSerializerContext;
