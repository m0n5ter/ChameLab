using System.Text.Json;
using ChameLab.Plugins;
using ChameLab.Services;

namespace ChameLab.Cli;

public sealed partial class CliSession
{
    private void RegisterPlugins()
    {
        Add("plugin list", (_, _) =>
        {
            foreach (var plugin in Host.Plugins.List())
                Output.WriteLine($"{plugin.Manifest.Id} {plugin.Manifest.Version} {(plugin.Enabled ? "enabled" : "disabled")} {plugin.Manifest.Name}");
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
