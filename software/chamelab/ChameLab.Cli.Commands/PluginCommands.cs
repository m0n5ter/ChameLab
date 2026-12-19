using System.Text.Json;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Plugins;
using ChameLab.Protocol;
using ChameLab.Services;

namespace ChameLab.Cli;

public sealed partial class CliSession
{
    private void RegisterPlugins()
    {
        Add("plugin list", (_, _) =>
        {
            foreach (var plugin in Host.Plugins.List())
            {
                var role = plugin.Manifest.CardParser is not null ? " [parser]" : "";
                Output.WriteLine($"{plugin.Manifest.Id} {plugin.Manifest.Version} {(plugin.Enabled ? "enabled" : "disabled")}{role} {plugin.Manifest.Name}");
            }
            return Task.CompletedTask;
        });
        Add("plugin info", (args, _) =>
        {
            PrintPlugin(Host.Plugins.Get(args.Text("id")));
            return Task.CompletedTask;
        });
        Add("plugin pack", async (args, ct) =>
        {
            var package = PluginPackage.FromDirectory(Host.ResolvePath(args.Text("folder")));
            await File.WriteAllBytesAsync(Host.ResolvePath(args.Text("out")), package.ToArray(), ct);
            Output.WriteLine($"{package.Manifest.Id} SHA-256: {package.Sha256}");
        });
        Add("plugin install", (args, _) =>
        {
            var package = args.Has("folder") ? PluginPackage.FromDirectory(Host.ResolvePath(args.Text("folder")))
                : PluginPackage.ReadFile(Host.ResolvePath(args.Text("file")));
            PrintPlugin(Host.Plugins.Install(package));
            Output.WriteLine("Review the source and permissions before enabling this fingerprint. Plugins execute in the app process and must be trusted.");
            return Task.CompletedTask;
        });
        Add("plugin enable", (args, _) =>
        {
            Host.Plugins.Enable(args.Text("id"), args.Text("sha256"), args.Text("grant").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            PrintPlugin(Host.Plugins.Get(args.Text("id")));
            return Task.CompletedTask;
        });
        Add("plugin disable", (args, _) =>
        {
            Host.Plugins.Disable(args.Text("id"));
            PrintPlugin(Host.Plugins.Get(args.Text("id")));
            return Task.CompletedTask;
        });
        Add("plugin remove", (args, _) =>
        {
            Host.Plugins.Remove(args.Text("id"));
            Output.WriteLine("Removed plugin and its stored data.");
            return Task.CompletedTask;
        });
        Add("plugin rollback", (args, _) =>
        {
            PrintPlugin(Host.Plugins.Rollback(args.Text("id")));
            return Task.CompletedTask;
        });
        Add("plugin run", async (args, ct) =>
        {
            var json = args.Has("args_file")
                ? await ReadPluginArgumentsAsync(Host.ResolvePath(args.Text("args_file")), ct)
                : args.Text("args", "{}");
            var host = PluginHost.Application(() => Host.Connection, Output) with
            {
                Dialogs = Host.PluginDialogs ?? new CliPluginDialogs(Host, Output),
                PreserveDeviceStateSubscription = Host.PreservePluginDeviceStateSubscription,
            };
            var result = await Host.Plugins.RunAsync(args.Text("id"), args.Text("action"), json, host, ct: ct);
            Output.WriteLine(result);
        });
        Add("plugin parse", async (args, ct) =>
        {
            CardSave card;
            if (args.Has("file"))
            {
                var path = Host.ResolvePath(args.Text("file"));
                var bytes = await File.ReadAllBytesAsync(path, ct);
                if (bytes.Length > PluginDumpFile.MaxBytes)
                    throw new ArgumentException("Dump files are limited to 256 KiB.");
                var cards = CardFormats.Import(Path.GetFileName(path), bytes);
                if (cards.Count == 0) throw new ArgumentException("No cards found in file: " + path);
                card = cards[0];
            }
            else if (args.Has("card_id"))
            {
                await AppServices.LoadLibrariesAsync();
                if (!AppServices.Cards.IsReady)
                    throw new InvalidOperationException(AppServices.Cards.LoadError ?? "Card library is not ready.");
                card = await AppServices.Cards.GetCardAsync(args.Text("card_id"), ct)
                    ?? throw new ArgumentException("Library card not found: " + args.Text("card_id"));
            }
            else
            {
                var slotIndex = args.Int("slot");
                if (slotIndex is < 1 or > 8) throw new ArgumentException("Slot must be between 1 and 8.");
                var connection = Host.Connection ?? throw new InvalidOperationException("Connect to a Chameleon before reading a slot.");
                var client = new ChameleonClient(connection);
                var side = string.Equals(args.Text("sense", "hf"), "lf", StringComparison.OrdinalIgnoreCase)
                    ? TagSenseType.Lf : TagSenseType.Hf;
                var slot = (await client.GetAllSlotsAsync(ct))[slotIndex - 1];
                var tag = side == TagSenseType.Hf ? slot.HfType : slot.LfType;
                if (tag == TagSpecificType.Undefined)
                    throw new InvalidOperationException($"Slot {slotIndex} has no {(side == TagSenseType.Hf ? "HF" : "LF")} card.");
                card = await client.ReadCardFromSlotAsync(slot, side, null, ct);
            }

            var pluginId = args.Has("id") ? args.Text("id") : null;
            var language = LocalizationService.LoadLanguage();
            var matches = await Host.Plugins.ParseCardAsync(card, language, pluginId, ct);
            Output.WriteLine(JsonSerializer.Serialize(matches.ToArray(), CliJsonContext.Default.CardParserMatchArray));
        });
    }

    private void PrintPlugin(PluginInfo plugin) => Output.WriteLine(JsonSerializer.Serialize(plugin, CliJsonContext.Default.PluginInfo));

    private static async Task<string> ReadPluginArgumentsAsync(string path, CancellationToken ct)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 32768) throw new ArgumentException("Plugin arguments exceed 32 KiB.");
        using var reader = new StreamReader(stream);
        var buffer = new char[32769];
        var count = await reader.ReadBlockAsync(buffer, ct);
        if (count > 32768) throw new ArgumentException("Plugin arguments exceed 32 KiB.");
        return new string(buffer, 0, count);
    }
}
