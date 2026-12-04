using System;
using System.IO;
using System.Text.Json;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Tests;

public sealed class InstallationStateTests
{
    [Fact]
    public void ReadingLegacyFlagsDoesNotChangeFiles()
    {
        var store = new MemoryKeyValueStore();
        store.Write("settings", "{\"theme\":\"Light\",\"portableLaunchAccepted\":true}");
        store.Write("portable-ready-version", "1.2.3");
        store.Write("setup-completed-version", "1.2.2");
        var state = new InstallationStateStore(store).Read();
        Assert.True(state.PortableLaunchAccepted);
        Assert.Equal("1.2.3", state.PortableReadyVersion);
        Assert.Equal("1.2.2", state.InstalledReadyVersion);
        Assert.Null(store.Read("installation"));
        Assert.Contains("portableLaunchAccepted", store.Read("settings"));
    }

    [Fact]
    public void MigrationConsolidatesFlagsAndKeepsPreferences()
    {
        var directory = Path.Combine(Path.GetTempPath(), "chamelab-state-" + Guid.NewGuid().ToString("N"));
        var store = new FileKeyValueStore(directory);
        try
        {
            store.Write("settings", "{\"theme\":\"Light\",\"portableLaunchAccepted\":true,\"language\":\"ru\"}");
            store.Write("portable-ready-version", "1.2.3");
            store.Write("setup-completed-version", "1.2.2");
            var flags = new InstallationStateStore(store);
            flags.EnsureCreated();
            flags.Update(state => state with { InstalledVersion = "1.2.4", PackageFormat = "windows" });
            var state = new InstallationStateStore(new FileKeyValueStore(directory)).Read();
            Assert.True(state.PortableLaunchAccepted);
            Assert.Equal("1.2.3", state.PortableReadyVersion);
            Assert.Equal("1.2.2", state.InstalledReadyVersion);
            Assert.Equal("1.2.4", state.InstalledVersion);
            Assert.False(File.Exists(Path.Combine(directory, "portable-ready-version.json")));
            Assert.False(File.Exists(Path.Combine(directory, "setup-completed-version.json")));
            using var settings = JsonDocument.Parse(store.Read("settings")!);
            Assert.False(settings.RootElement.TryGetProperty("portableLaunchAccepted", out _));
            Assert.Equal("ru", settings.RootElement.GetProperty("language").GetString());
            Assert.Equal("Light", settings.RootElement.GetProperty("theme").GetString());
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void SeparateStoreInstancesPreserveEachOthersFlags()
    {
        var store = new MemoryKeyValueStore();
        var first = new InstallationStateStore(store);
        var second = new InstallationStateStore(store);
        first.Update(state => state with { PortableLaunchAccepted = true, PortableReadyVersion = "1.2.3" });
        second.EnsureCreated();
        second.Update(state => state with { InstalledExecutable = "app", InstalledVersion = "1.2.3", PackageFormat = "pkg" });
        first.Update(state => state with { InstalledExecutable = null, InstalledVersion = null, PackageFormat = null, InstalledReadyVersion = null });
        Assert.True(second.Read().PortableLaunchAccepted);
        Assert.Equal("1.2.3", second.Read().PortableReadyVersion);
        Assert.Null(second.Read().InstalledExecutable);
    }

    [Fact]
    public void DesktopShortcutDefaultsOnAndPreservesOptOutAcrossUpdates()
    {
        var store = new MemoryKeyValueStore();
        store.Write("installation", "{\"installedVersion\":\"1.12.69\"}");
        Assert.True(new InstallationStateStore(store).Read().DesktopShortcut);
        new InstallationStateStore(store).Update(state => state with { DesktopShortcut = false });
        new InstallationStateStore(store).Update(state => state with { InstalledVersion = "1.12.70", InstalledReadyVersion = "1.12.70" });
        Assert.False(new InstallationStateStore(store).Read().DesktopShortcut);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("broken")]
    public void InvalidJsonFallsBackToLegacyState(string json)
    {
        var store = new MemoryKeyValueStore();
        store.Write("installation", json);
        store.Write("settings", "{\"portableLaunchAccepted\":true}");
        Assert.True(new InstallationStateStore(store).Read().PortableLaunchAccepted);
    }
}
