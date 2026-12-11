using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using ChameLab.Models;
using ChameLab.Plugins;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Cli.Tests;

public sealed class PluginCuguiTests
{
    [Theory]
    [InlineData("choose-language")]
    [InlineData("toggle-theme")]
    [InlineData("saved-card-count")]
    [InlineData("create-dictionary")]
    [InlineData("offline-nested")]
    public async Task OriginalCatalogSourceRunsWithoutRewritingThePlugin(string name)
    {
        var package = PluginPackage.ReadFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cugui", name + ".plugin.json"));
        Assert.Equal("cugui", package.Manifest.Compatibility);
        var preferences = new Dictionary<string, string> { ["theme"] = "Dark", ["language"] = "en" };
        KeyDictionary? saved = null;
        var dialogs = new Dialogs();
        using var output = new StringWriter();
        var host = new PluginHost(() => throw new Exception("Catalog plugins must not acquire a device"), output)
        {
            GetSetting = key => preferences[key],
            SetSetting = (key, value, _) => { preferences[key] = value; return Task.CompletedTask; },
            ListCards = _ => Task.FromResult<IReadOnlyList<CardSummary>>([]),
            SaveDictionary = (dictionary, _) => { saved = dictionary; return Task.CompletedTask; },
            KeyRecovery = new Engine(), Dialogs = dialogs,
        };
        var manager = new PluginManager(new MemoryKeyValueStore());
        manager.Install(package);
        manager.Enable(package.Manifest.Id, package.Sha256, package.Manifest.Permissions);
        Assert.Equal("null", await manager.RunAsync(package.Manifest.Id, "run", "{}", host));
        switch (name)
        {
            case "toggle-theme": Assert.Equal("Light", preferences["theme"]); break;
            case "choose-language": Assert.NotEmpty(dialogs.Requests.Single().Options); break;
            case "create-dictionary": Assert.Equal(2, saved!.Keys.Count); break;
            case "saved-card-count": Assert.Contains("0 saved cards", output.ToString()); break;
            case "offline-nested": Assert.Contains("1 candidate keys", dialogs.Requests.Single().Message); break;
        }
    }

    [Fact]
    public void CompressedEnvelopeNormalizesToTheSameReviewedPackage()
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cugui", "saved-card-count.plugin.json"));
        var plain = PluginPackage.Read(Encoding.UTF8.GetBytes(text));
        var root = JsonNode.Parse(text)!.AsObject();
        var payload = Encoding.UTF8.GetBytes(root["data"]!.ToJsonString());
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, true)) gzip.Write(payload);
        root["encoding"] = "gzip+base64";
        root["data"] = Convert.ToBase64String(compressed.ToArray());
        var zipped = PluginPackage.Read(Encoding.UTF8.GetBytes(root.ToJsonString()));
        Assert.Equal(plain.Manifest.Id, zipped.Manifest.Id);
        Assert.Equal(plain.ReadSource("main.lua"), zipped.ReadSource("main.lua"));
        Assert.Equal(plain.Sha256, zipped.Sha256);
    }

    private sealed class Engine : IKeyRecoveryEngine
    {
        public Task<IReadOnlyList<ulong>> RecoverAsync(KeyRecoveryRequest request, CancellationToken ct)
        {
            Assert.Equal(KeyRecoveryOperation.Nested, request.Operation);
            Assert.Equal(613u, request.Distance);
            Assert.Equal(3173333529u, request.Nonces[0].NtEnc);
            return Task.FromResult<IReadOnlyList<ulong>>([0xA0A1A2A3A4A5]);
        }
    }

    private sealed class Dialogs : IPluginDialogs
    {
        public List<PluginDialogRequest> Requests { get; } = [];
        public Task<PluginDialogResult> ShowAsync(PluginDialogRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new PluginDialogResult(true, request.Options.FirstOrDefault()?.Value));
        }
        public Task<IPluginProgressDialog> OpenProgressAsync(PluginProgressRequest request, Action cancel, CancellationToken ct) =>
            throw new Exception("Catalog plugins do not open progress dialogs");
    }
}
