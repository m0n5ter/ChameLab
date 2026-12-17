using System.Text;
using ChameLab.Models;
using Lua;

namespace ChameLab.Plugins;

internal sealed partial class PluginUiApi
{
    private async ValueTask<int> OpenDumpAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        checkCall();
        var raw = context.HasArgument(1) && context.GetArgument(1).Type != LuaValueType.Nil
            && context.GetArgument<bool>(1);
        var file = await Dialogs().OpenDumpAsync(DialogTitle(context, 0), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (file is null) return context.Return(LuaValue.Nil);
        if (file.Data.Length > PluginDumpFile.MaxBytes)
            throw new IOException("Dump files are limited to 256 KiB.");
        var result = new LuaTable { ["name"] = file.Name };
        if (raw)
        {
            result["hex"] = Convert.ToHexString(file.Data);
            return context.Return(result);
        }

        var cards = CardFormats.Import(file.Name, file.Data);
        if (cards.Count > 32) throw new FormatException("The dump picker accepts up to 32 cards in a file.");
        var records = new LuaTable();
        for (var i = 0; i < cards.Count; i++) records[i + 1] = PluginCardDump.ToTable(cards[i]);
        result["cards"] = records;
        return context.Return(result);
    }

    private async ValueTask<int> SaveReportAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        checkCall();
        var name = Text(context.GetArgument<string>(0), 120);
        if (string.IsNullOrWhiteSpace(name) || name.EndsWith('.') || name.EndsWith(' ')
            || name.Any(c => char.IsControl(c) || "/\\:\"<>|?*".Contains(c)))
            throw new ArgumentException("The report name must be a file name without a path.");
        var extension = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        if (extension.Length == 0)
        {
            name += ".txt";
            extension = "txt";
        }
        if (extension is not ("txt" or "md" or "csv" or "json"))
            throw new ArgumentException("Report files must use a txt, md, csv, or json extension.");
        var content = context.GetArgument<string>(1);
        if (Encoding.UTF8.GetByteCount(content) > PluginDumpFile.MaxBytes)
            throw new ArgumentException("Reports are limited to 256 KiB of UTF-8 text.");
        var saved = await Dialogs().SaveReportAsync(DialogTitle(context, 2), name, extension,
            Encoding.UTF8.GetBytes(content), ct).ConfigureAwait(false);
        return context.Return(saved is null ? LuaValue.Nil : (LuaValue)saved);
    }

    private static string DialogTitle(LuaFunctionExecutionContext context, int index) =>
        context.HasArgument(index) && context.GetArgument(index).Type != LuaValueType.Nil
            ? Text(context.GetArgument<string>(index), 200) : "";
}
