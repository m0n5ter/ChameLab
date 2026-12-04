using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChameLab.Services;

public sealed record InstallationState
{
    public bool DesktopShortcut { get; init; } = true;
    public bool PortableLaunchAccepted { get; init; }
    public string? PortableReadyVersion { get; init; }
    public string? InstalledReadyVersion { get; init; }
    public string? InstalledExecutable { get; init; }
    public string? InstalledVersion { get; init; }
    public string? PackageFormat { get; init; }
}

/// <summary>All persistent setup flags live in the user's installation.json, outside app preferences.</summary>
public sealed class InstallationStateStore(IKeyValueStore store)
{
    private static readonly object Gate = new();
    private const string Key = "installation";

    public void EnsureCreated()
    {
        lock (Gate)
            if (store.Read(Key) is null) Update(state => state);
    }

    public InstallationState Read()
    {
        lock (Gate)
        {
            if (store.Read(Key) is { } json)
            {
                try
                {
                    using var document = JsonDocument.Parse(json);
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
                    return new()
                    {
                        DesktopShortcut = !root.TryGetProperty("desktopShortcut", out var shortcut) || shortcut.ValueKind != JsonValueKind.False,
                        PortableLaunchAccepted = root.TryGetProperty("portableLaunchAccepted", out var accepted) && accepted.ValueKind == JsonValueKind.True,
                        PortableReadyVersion = Text(root, "portableReadyVersion"),
                        InstalledReadyVersion = Text(root, "installedReadyVersion"),
                        InstalledExecutable = Text(root, "installedExecutable"),
                        InstalledVersion = Text(root, "installedVersion"),
                        PackageFormat = Text(root, "packageFormat"),
                    };
                }
                catch (JsonException) { }
            }
            // Read legacy flags without changing files during a preview or a canceled wizard.
            var legacyAccepted = false;
            try
            {
                using var settings = JsonDocument.Parse(store.Read("settings") ?? "{}");
                legacyAccepted = settings.RootElement.ValueKind == JsonValueKind.Object
                    && settings.RootElement.TryGetProperty("portableLaunchAccepted", out var value) && value.ValueKind == JsonValueKind.True;
            }
            catch (JsonException) { }
            return new()
            {
                PortableLaunchAccepted = legacyAccepted,
                PortableReadyVersion = store.Read("portable-ready-version"),
                InstalledReadyVersion = store.Read("setup-completed-version"),
            };
        }
    }

    public void Update(Func<InstallationState, InstallationState> update)
    {
        lock (Gate)
        {
            var value = update(Read());
            store.Write(Key, new JsonObject
            {
                ["schemaVersion"] = 1,
                ["desktopShortcut"] = value.DesktopShortcut,
                ["portableLaunchAccepted"] = value.PortableLaunchAccepted,
                ["portableReadyVersion"] = value.PortableReadyVersion,
                ["installedReadyVersion"] = value.InstalledReadyVersion,
                ["installedExecutable"] = value.InstalledExecutable,
                ["installedVersion"] = value.InstalledVersion,
                ["packageFormat"] = value.PackageFormat,
            }.ToJsonString());
            RemoveLegacyFlags();
        }
    }

    private void RemoveLegacyFlags()
    {
        try
        {
            if (JsonNode.Parse(store.Read("settings") ?? "{}") is JsonObject settings && settings.Remove("portableLaunchAccepted"))
            {
                store.Write("settings", settings.ToJsonString());
            }
        }
        catch (JsonException) { }
        if (store is not FileKeyValueStore files) return;
        File.Delete(Path.Combine(files.RootDirectory, "portable-ready-version.json"));
        File.Delete(Path.Combine(files.RootDirectory, "setup-completed-version.json"));
    }

    private static string? Text(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
