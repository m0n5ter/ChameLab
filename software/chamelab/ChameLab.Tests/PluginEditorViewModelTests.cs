using System;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChameLab.Plugins;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

public class PluginEditorViewModelTests
{
    [Fact]
    public void ManifestEditingDoesNotParseInvalidJsonOnTheEditingThread()
    {
        var editor = new PluginEditorViewModel((_, _) => { });
        editor.Open(PluginPackage.Create("test.manifest", "Original tool"));
        var manifest = editor.Files.Single(f => f.Path == "manifest.json");
        var validManifest = JsonNode.Parse(manifest.Text)!.AsObject();
        validManifest["name"] = "Updated tool";
        var thread = Environment.CurrentManagedThreadId;
        var exceptions = 0;
        EventHandler<FirstChanceExceptionEventArgs> count = (_, e) =>
        {
            if (Environment.CurrentManagedThreadId == thread && e.Exception is JsonException) exceptions++;
        };
        AppDomain.CurrentDomain.FirstChanceException += count;
        try
        {
            manifest.Text = "{";
            editor.ToolName = "New name";
            editor.ToolName = "Another name";
            Assert.Equal("{", manifest.Text);

            manifest.Text = validManifest.ToJsonString();
            Assert.Equal("Updated tool", editor.ToolName);
            editor.ToolName = "Renamed tool";
            Assert.Equal("Renamed tool", (string?)JsonNode.Parse(manifest.Text)!["name"]);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= count;
            editor.Close();
        }
        Assert.Equal(0, exceptions);
    }
}
