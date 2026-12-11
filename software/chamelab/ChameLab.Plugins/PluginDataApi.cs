using System.Globalization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using Lua;

namespace ChameLab.Plugins;

/// <summary>Bounded adapters for the operations used by the upstream default plugin catalog.</summary>
internal sealed class PluginDataApi(PluginHost host, Action<string> demand, Action checkCall)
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
            var rows = input["keys"].Read<LuaTable>();
            var entries = rows.Take(4097).ToArray();
            if (entries.Length > 4096 || entries.Any(p => !p.Key.TryRead<double>(out var index)
                || index < 1 || index > entries.Length || index != Math.Truncate(index)))
                throw new ArgumentException("Expected a contiguous array of at most 4096 hexadecimal keys.");
            for (var i = 1; i <= entries.Length; i++)
            {
                var hex = rows[i].Read<string>();
                if (hex.Length is < 8 or > 32) throw new ArgumentException("Dictionary keys contain 4-16 bytes.");
                dictionary.Keys.Add(Convert.FromHexString(hex));
            }
            dictionary.Keys = dictionary.Keys.DistinctBy(Convert.ToHexString).ToList();
            await save(dictionary, ct).ConfigureAwait(false);
            return context.Return(dictionary.Id);
        }),
    };

    private static string Name(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 100
        ? name : throw new ArgumentException("Dictionary names must contain 1-100 characters.");

    private static LuaTable ToTable(KeyDictionary dictionary)
    {
        if (dictionary.Keys.Count > 4096) throw new InvalidOperationException("Plugin dictionary reads are limited to 4096 keys.");
        var keys = new LuaTable();
        for (var i = 0; i < dictionary.Keys.Count; i++) keys[i + 1] = Convert.ToHexString(dictionary.Keys[i]);
        return new() { ["id"] = dictionary.Id, ["name"] = dictionary.Name, ["keys"] = keys };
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
