using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ChameLab.Plugins;
using ChameLab.Services;
using Lua;
using Xunit;

namespace ChameLab.Cli.Tests;

public sealed class PluginEditingTests
{
    [Fact]
    public void EditingSourcePreservesModulesAndBinaryAssets()
    {
        var manifest = new PluginManifest
        {
            Id = "test.editor", Name = "Editor", Version = "1.0.0", Icon = "icon.png",
            Actions = [new() { Id = "run", Name = "Run" }],
        };
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a/s0AAAAASUVORK5CYII=");
        var package = PluginPackage.FromFiles(new Dictionary<string, byte[]>
        {
            ["manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(manifest, PluginJsonContext.Default.PluginManifest),
            ["main.lua"] = Encoding.UTF8.GetBytes("return { run = function() return 1 end }"),
            ["modules/value.lua"] = Encoding.UTF8.GetBytes("return 42"),
            ["icon.png"] = png,
            ["data.txt"] = Encoding.UTF8.GetBytes("unchanged resource"),
        });
        var edited = package.WithSources(new Dictionary<string, string> { ["main.lua"] = "return { run = function() return 2 end }" });
        edited.ValidateSources();
        Assert.Equal("return 42", edited.ReadText("modules/value.lua"));
        Assert.Equal(png, edited.ReadIcon());
        Assert.NotEqual(package.Sha256, edited.Sha256);
        using var zip = new ZipArchive(new MemoryStream(edited.ToArray()));
        using var reader = new StreamReader(zip.GetEntry("data.txt")!.Open());
        Assert.Equal("unchanged resource", reader.ReadToEnd());
    }

    [Fact]
    public void SyntaxChecksCompileWithoutExecutingSource()
    {
        var package = PluginPackage.Create("test.syntax", "Syntax");
        package.WithSources(new Dictionary<string, string> { ["main.lua"] = "error('do not run this'); while true do end" }).ValidateSources();
        var broken = package.WithSources(new Dictionary<string, string> { ["main.lua"] = "return function(" });
        Assert.Throws<LuaCompileException>(broken.ValidateSources);
    }

    [Fact]
    public void ChangedSourcesRequireReviewAndStaleDraftsCannotOverwrite()
    {
        var manager = new PluginManager(new MemoryKeyValueStore());
        var package = PluginPackage.Create("test.review", "Review");
        manager.SaveEdited(package, null);
        manager.Enable(package.Manifest.Id, package.Sha256, []);
        var edited = package.WithSources(new Dictionary<string, string> { ["main.lua"] = "return {run=function() return true end}" });
        Assert.False(manager.SaveEdited(edited, package.Sha256).Enabled);
        Assert.Equal(edited.Sha256, manager.GetPackage(package.Manifest.Id).Sha256);
        Assert.Throws<InvalidOperationException>(() => manager.SaveEdited(package, package.Sha256));
        Assert.Throws<InvalidOperationException>(() => manager.SaveEdited(package, null));
        Assert.Equal(edited.Sha256, manager.GetPackage(package.Manifest.Id).Sha256);
    }

    [Fact]
    public void UnchangedSavePreservesConsentAndArchiveBytes()
    {
        var manager = new PluginManager(new MemoryKeyValueStore());
        var package = PluginPackage.Create("test.unchanged", "Unchanged");
        manager.SaveEdited(package, null);
        manager.Enable(package.Manifest.Id, package.Sha256, []);
        var unchanged = package.WithSources(package.SourceFiles.ToDictionary(path => path, package.ReadText));
        Assert.Same(package, unchanged);
        Assert.True(manager.SaveEdited(unchanged, package.Sha256).Enabled);
    }

    [Fact]
    public void ZipOnlyImportRejectsPlainCuguiJson()
    {
        var json = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cugui", "choose-language.plugin.json"));
        Assert.Throws<FormatException>(() => PluginPackage.ReadZip(json));
        var normalized = PluginPackage.Read(json);
        Assert.Equal(normalized.Sha256, PluginPackage.ReadZip(normalized.ToArray()).Sha256);
    }

    [Fact]
    public void EditorRejectsInvalidManifestsAndNonSourcePaths()
    {
        var package = PluginPackage.Create("test.validation", "Validation");
        Assert.Throws<FormatException>(() => package.WithSources(new Dictionary<string, string> { ["manifest.json"] = "{}" }));
        Assert.Throws<ArgumentException>(() => package.WithSources(new Dictionary<string, string> { ["../main.lua"] = "return {}" }));
        Assert.Throws<ArgumentException>(() => package.ReadText("icon.png"));
    }
}
