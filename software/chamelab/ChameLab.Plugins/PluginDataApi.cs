using System.Globalization;
using ChameLab.Models;
using ChameLab.Services;
using Lua;

namespace ChameLab.Plugins;

/// <summary>Bounded adapters for the operations used by the upstream default plugin catalog.</summary>
internal sealed partial class PluginDataApi(PluginHost host, Action<string> demand, Action checkCall)
{
    public LuaTable Settings() => new()
    {
        ["get"] = new LuaFunction((context, _) =>
        {
            demand(PluginPermissions.SettingsRead);
            var key = SettingKey(context.GetArgument<string>(0));
            var get = host.GetSetting ?? throw new NotSupportedException("Preferences are unavailable in this host.");
            return new(context.Return(get(key)));
        }),
        ["set"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.SettingsWrite);
            var key = SettingKey(context.GetArgument<string>(0));
            var value = context.GetArgument<string>(1);
            if (key == "theme" ? value is not ("Default" or "Light" or "Dark")
                : !LocalizationService.Languages.Any(l => l.Code == value))
                throw new ArgumentException("Unknown theme or language.");
            var set = host.SetSetting ?? throw new NotSupportedException("Preferences are unavailable in this host.");
            await set(key, value, ct).ConfigureAwait(false);
            return context.Return();
        }),
        ["languages"] = new LuaFunction((context, _) =>
        {
            demand(PluginPermissions.SettingsRead);
            var table = new LuaTable();
            var i = 1;
            foreach (var language in LocalizationService.Languages)
                table[i++] = new LuaTable { ["code"] = language.Code, ["name"] = language.Name };
            return new(context.Return(table));
        }),
    };

    private static string SettingKey(string key) => key is "theme" or "language" ? key
        : throw new ArgumentException("Plugins can access only theme and language preferences.");

    public LuaTable Dictionaries() => new()
    {
        ["list"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.LibraryRead);
            var list = host.ListDictionaries ?? throw new NotSupportedException("Dictionary storage is unavailable in this host.");
            var dictionaries = await list(ct).ConfigureAwait(false);
            if (dictionaries.Count > 4096) throw new InvalidOperationException("Plugin dictionary listing is limited to 4096 entries.");
            var table = new LuaTable();
            var i = 1;
            foreach (var dictionary in dictionaries)
                table[i++] = new LuaTable
                {
                    ["id"] = dictionary.Id, ["name"] = dictionary.Name,
                    ["folder"] = dictionary.Folder, ["color"] = dictionary.Color,
                    ["key_count"] = dictionary.KeyCount, ["key_length"] = dictionary.KeyLength,
                };
            return context.Return(table);
        }),
        ["get"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.LibraryRead);
            var get = host.GetDictionary ?? throw new NotSupportedException("Dictionary storage is unavailable in this host.");
            var dictionary = await get(context.GetArgument<string>(0), ct).ConfigureAwait(false);
            return context.Return(dictionary is null ? LuaValue.Nil : ToTable(dictionary));
        }),
        ["decode"] = new LuaFunction((context, _) =>
        {
            checkCall();
            var text = context.GetArgument<string>(0);
            var name = Name(context.GetArgument<string>(1));
            if (text.Length > 65536) throw new ArgumentException("Dictionary text is limited to 64 KiB.");
            return new(context.Return(ToTable(KeyDictionary.FromText(name, text))));
        }),
        ["save"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.LibraryWrite);
            var save = host.SaveDictionary ?? throw new NotSupportedException("Dictionary storage is unavailable in this host.");
            var input = context.GetArgument<LuaTable>(0);
            var dictionary = new KeyDictionary { Name = Name(input["name"].Read<string>()) };
            dictionary.Keys = ReadHexKeys(input["keys"].Read<LuaTable>());
            if (input["key_length"].Type != LuaValueType.Nil)
                dictionary.KeyLength = Integer(input["key_length"].Read<double>(), 4, 16, "Key length");
            await save(dictionary, ct).ConfigureAwait(false);
            return context.Return(dictionary.Id);
        }),
        ["get_keys"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.LibraryRead);
            var id = context.GetArgument<string>(0);
            var offset = Offset(context, 1);
            var limit = Limit(context, 2);
            var library = await OpenLibraryAsync(ct).ConfigureAwait(false);
            if (await library.GetSummaryAsync(id, ct).ConfigureAwait(false) is null)
                return context.Return(LuaValue.Nil);
            return context.Return(HexKeys(await library.GetKeysPageAsync(id, offset, limit, ct).ConfigureAwait(false)));
        }),
        ["add_keys"] = new LuaFunction((context, ct) => EditKeysAsync(context, DictionaryKeyEdit.Add, ct)),
        ["remove_keys"] = new LuaFunction((context, ct) => EditKeysAsync(context, DictionaryKeyEdit.Remove, ct)),
        ["replace_keys"] = new LuaFunction((context, ct) => EditKeysAsync(context, DictionaryKeyEdit.Replace, ct)),
        ["rename"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.LibraryWrite);
            var id = context.GetArgument<string>(0);
            var name = Name(context.GetArgument<string>(1));
            var library = await OpenLibraryAsync(ct).ConfigureAwait(false);
            return context.Return(await library.RenameAsync(id, name, ct).ConfigureAwait(false));
        }),
        ["move"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.LibraryWrite);
            var id = context.GetArgument<string>(0);
            var folder = context.GetArgument<string>(1);
            var library = await OpenLibraryAsync(ct).ConfigureAwait(false);
            var resolved = await library.MoveToFolderAsync(id, folder, ct).ConfigureAwait(false);
            return context.Return(resolved is null ? LuaValue.Nil : resolved);
        }),
        ["delete"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.LibraryWrite);
            var id = context.GetArgument<string>(0);
            var library = await OpenLibraryAsync(ct).ConfigureAwait(false);
            return context.Return(await library.RemoveAsync(id, ct).ConfigureAwait(false));
        }),
    };

    private Task<DictionaryLibrary> OpenLibraryAsync(CancellationToken ct) =>
        (host.OpenDictionaryLibrary ?? throw new NotSupportedException("Dictionary storage is unavailable in this host."))(ct);

    private async ValueTask<int> EditKeysAsync(LuaFunctionExecutionContext context, DictionaryKeyEdit edit, CancellationToken ct)
    {
        demand(PluginPermissions.LibraryWrite);
        var id = context.GetArgument<string>(0);
        var keys = ReadHexKeys(context.GetArgument<LuaTable>(1));
        var library = await OpenLibraryAsync(ct).ConfigureAwait(false);
        return context.Return(await library.EditKeysAsync(id, keys, edit, ct).ConfigureAwait(false));
    }

    private static List<byte[]> ReadHexKeys(LuaTable rows, int minLength = 4, int maxLength = 16)
    {
        var entries = rows.Take(4097).ToArray();
        if (entries.Length > 4096 || entries.Any(p => !p.Key.TryRead<double>(out var index)
            || index < 1 || index > entries.Length || index != Math.Truncate(index)))
            throw new ArgumentException("Expected a contiguous array of at most 4096 hexadecimal keys.");
        var keys = new List<byte[]>();
        for (var i = 1; i <= entries.Length; i++)
        {
            var hex = rows[i].Read<string>();
            if (hex.Length < minLength * 2 || hex.Length > maxLength * 2 || hex.Length % 2 != 0)
                throw new ArgumentException($"Keys must contain {minLength}-{maxLength} bytes.");
            keys.Add(Convert.FromHexString(hex));
        }
        return keys.DistinctBy(Convert.ToHexString).ToList();
    }

    private static int Offset(LuaFunctionExecutionContext context, int argument) =>
        context.HasArgument(argument) ? Integer(context.GetArgument<double>(argument), 0, int.MaxValue, "Offset") : 0;

    private static int Limit(LuaFunctionExecutionContext context, int argument) =>
        context.HasArgument(argument) ? Integer(context.GetArgument<double>(argument), 1, 4096, "Limit") : 4096;

    private static int Integer(double value, int min, int max, string name) =>
        double.IsFinite(value) && value >= min && value <= max && value == Math.Truncate(value)
            ? (int)value : throw new ArgumentException($"{name} must be an integer from {min} to {max}.");

    private static LuaTable HexKeys(IReadOnlyList<byte[]> values)
    {
        if (values.Count > 4096) throw new InvalidOperationException("Plugin key reads are limited to 4096 keys.");
        var keys = new LuaTable();
        for (var i = 0; i < values.Count; i++) keys[i + 1] = Convert.ToHexString(values[i]);
        return keys;
    }

    private static string Name(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 100
        ? name : throw new ArgumentException("Dictionary names must contain 1-100 characters.");

    private static LuaTable ToTable(KeyDictionary dictionary)
    {
        return new()
        {
            ["id"] = dictionary.Id, ["name"] = dictionary.Name, ["folder"] = dictionary.Folder,
            ["color"] = dictionary.Color, ["key_length"] = dictionary.KeyLength,
            ["key_count"] = dictionary.Count, ["keys"] = HexKeys(dictionary.Keys),
        };
    }

    public LuaTable Recovery() => new()
    {
        ["nested"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.OfflineRecovery);
            var engine = host.KeyRecovery ?? throw new NotSupportedException("Key recovery is unavailable in this host.");
            var input = context.GetArgument<LuaTable>(0);
            var request = new KeyRecoveryRequest(KeyRecoveryOperation.Nested)
            {
                Uid = UInt(input, "uid"), Distance = UInt(input, "distance"),
                Nonces = [new(UInt(input, "nt0"), UInt(input, "nt0_enc"), Parity(input, "par0")),
                    new(UInt(input, "nt1"), UInt(input, "nt1_enc"), Parity(input, "par1"))],
            };
            var found = await engine.RecoverAsync(request, ct).ConfigureAwait(false);
            if (found.Count > 4096) throw new InvalidOperationException("Offline recovery returned more than 4096 candidates. Refine the capture.");
            var keys = new LuaTable();
            for (var i = 0; i < found.Count; i++) keys[i + 1] = found[i].ToString("X12", CultureInfo.InvariantCulture);
            return context.Return(keys);
        }),
    };

    private static byte Parity(LuaTable table, string key)
    {
        var value = UInt(table, key);
        return value <= 7 ? (byte)value : throw new ArgumentException("Nested parity must be from 0 to 7.");
    }

    private static uint UInt(LuaTable table, string key)
    {
        var value = table[key].Read<double>();
        return double.IsFinite(value) && value >= 0 && value <= uint.MaxValue && value == Math.Truncate(value)
            ? (uint)value : throw new ArgumentException(key + " must be an unsigned 32-bit integer.");
    }
}
