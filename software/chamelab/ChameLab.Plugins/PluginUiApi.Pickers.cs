using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Localization;
using Lua;

namespace ChameLab.Plugins;

internal sealed partial class PluginUiApi
{
    private async ValueTask<int> SelectFolderAsync(LuaFunctionExecutionContext context, CancellationToken ct, bool cards)
    {
        demand(PluginPermissions.LibraryRead);
        var options = context.HasArgument(0) && context.GetArgument(0).Type != LuaValueType.Nil
            ? context.GetArgument<LuaTable>(0) : new LuaTable();
        var list = (cards ? host.ListCardFolders : host.ListDictionaryFolders)
            ?? throw new NotSupportedException("Folder storage is unavailable in this host.");
        var folders = await list(ct).ConfigureAwait(false);
        if (folders.Count > 4096) throw new InvalidOperationException("Plugin folder selection is limited to 4096 folders.");
        var paths = folders.Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).Order(FolderPath.TreeOrder).ToArray();
        var defaultPath = FolderPath.Normalize(OptionalText(options, "default", 8192));
        if (defaultPath.Length > 0)
            defaultPath = paths.FirstOrDefault(p => FolderPath.Same(p, defaultPath))
                ?? throw new ArgumentException("Unknown default folder.");
        var result = await Dialogs().ShowAsync(new(cards ? PluginDialogKind.CardFolder : PluginDialogKind.DictionaryFolder,
            pluginName, OptionalText(options, "title", 200), OptionalText(options, "message", 4096))
        {
            Folders = paths,
            DefaultValue = defaultPath,
            Options = new[] { new PluginDialogOption("", Strings.Cards_NoFolder) }
                .Concat(paths.Select(p => new PluginDialogOption(p, p))).ToArray(),
        }, ct).ConfigureAwait(false);
        if (!result.Accepted) return context.Return(LuaValue.Nil);
        if (result.Value is null || result.Value.Length > 0 && !paths.Contains(result.Value, StringComparer.Ordinal))
            throw new InvalidOperationException("The picker returned an unknown folder.");
        return context.Return(result.Value);
    }

    private async ValueTask<int> SelectCardAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        demand(PluginPermissions.LibraryRead);
        var options = context.HasArgument(0) ? context.GetArgument<LuaTable>(0) : new LuaTable();
        var list = host.ListCards ?? throw new NotSupportedException("Card storage is unavailable in this host.");
        var cards = await list(ct).ConfigureAwait(false);
        if (cards.Count > 4096) throw new InvalidOperationException("Plugin card selection is limited to 4096 cards.");
        var tag = OptionalText(options, "tag", 80);
        if (tag.Length > 0 && (!Enum.TryParse<TagSpecificType>(tag, out var parsed) || parsed.ToString() != tag))
            throw new ArgumentException("Unknown card tag filter.");
        var sense = OptionalText(options, "sense", 2);
        if (sense is not ("" or "hf" or "lf")) throw new ArgumentException("Card sense must be hf or lf.");
        var filtered = cards.Where(c => (tag.Length == 0 || c.Tag.ToString() == tag)
            && (sense.Length == 0 || c.Tag.SenseType() == (sense == "hf" ? TagSenseType.Hf : TagSenseType.Lf))).ToArray();
        var result = await Dialogs().ShowAsync(new(PluginDialogKind.Card, pluginName,
            OptionalText(options, "title", 200), OptionalText(options, "message", 4096))
        {
            Cards = filtered, DefaultValue = OptionalText(options, "default", 80),
            Options = filtered.Select(c => new PluginDialogOption(c.Id, c.Name, Convert.ToHexString(c.Uid))).ToArray(),
        }, ct).ConfigureAwait(false);
        if (!result.Accepted) return context.Return(LuaValue.Nil);
        var card = filtered.FirstOrDefault(c => c.Id == result.Value) ?? throw new InvalidOperationException("The picker returned an unknown card.");
        return context.Return(new LuaTable
        {
            ["id"] = card.Id, ["name"] = card.Name, ["folder"] = card.Folder, ["uid"] = Convert.ToHexString(card.Uid),
            ["tag"] = card.Tag.ToString(), ["has_data"] = card.HasData,
        });
    }

    private async ValueTask<int> SelectDictionaryAsync(LuaFunctionExecutionContext context, CancellationToken ct, bool multiple)
    {
        demand(PluginPermissions.LibraryRead);
        var options = context.HasArgument(0) && context.GetArgument(0).Type != LuaValueType.Nil
            ? context.GetArgument<LuaTable>(0) : new LuaTable();
        var list = host.ListDictionaries ?? throw new NotSupportedException("Dictionary storage is unavailable in this host.");
        var dictionaries = await list(ct).ConfigureAwait(false);
        if (dictionaries.Count > 4096) throw new InvalidOperationException("Plugin dictionary selection is limited to 4096 dictionaries.");
        int? length = null;
        if (options["key_length"].Type != LuaValueType.Nil)
        {
            var value = options["key_length"].Read<double>();
            if (value is < 4 or > 16 || value != Math.Truncate(value)) throw new ArgumentException("Key length must be an integer from 4 to 16.");
            length = (int)value;
        }
        var filtered = dictionaries.Where(d => length is null || d.HasKeysOfLength(length.Value)).ToArray();
        var result = await Dialogs().ShowAsync(new(PluginDialogKind.Dictionary, pluginName,
            OptionalText(options, "title", 200), OptionalText(options, "message", 4096))
        {
            Dictionaries = filtered, DefaultValue = OptionalText(options, "default", 80), AllowMultiple = multiple,
            Options = filtered.Select(d => new PluginDialogOption(d.Id, d.Name, d.KeyCount.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray(),
        }, ct).ConfigureAwait(false);
        if (!result.Accepted) return context.Return(LuaValue.Nil);
        if (multiple)
        {
            var ids = result.Values.ToHashSet(StringComparer.Ordinal);
            var selected = filtered.Where(d => ids.Contains(d.Id)).ToArray();
            if (selected.Length == 0 || selected.Length != result.Values.Count)
                throw new InvalidOperationException("The picker returned invalid dictionary selections.");
            var table = new LuaTable();
            for (var i = 0; i < selected.Length; i++) table[i + 1] = DictionaryTable(selected[i]);
            return context.Return(table);
        }
        var dictionary = filtered.FirstOrDefault(d => d.Id == result.Value) ?? throw new InvalidOperationException("The picker returned an unknown dictionary.");
        return context.Return(DictionaryTable(dictionary));
    }

    private static LuaTable DictionaryTable(DictionarySummary dictionary) => new()
    {
        ["id"] = dictionary.Id, ["name"] = dictionary.Name, ["folder"] = dictionary.Folder,
        ["key_count"] = dictionary.KeyCount, ["key_length"] = dictionary.KeyLength,
    };
}
