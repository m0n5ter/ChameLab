using System;
using System.IO;
using System.Windows.Input;
using Avalonia.Media.Imaging;
using ChameLab.Plugins;
using ChameLab.Localization;
using System.Buffers.Binary;

namespace ChameLab.ViewModels;

/// <summary>The same tile model is used for built-in tools and imported plugin packages.</summary>
public sealed class ToolTileViewModel : IDisposable
{
    public ToolTileViewModel(string name, string description, string iconKey, ICommand command,
        bool blue = false, bool amber = false, string? hint = null, PluginInfo? plugin = null)
    {
        Name = name;
        Description = description;
        IconKey = iconKey;
        Command = command;
        IsBlue = blue;
        IsAmber = amber;
        Hint = hint ?? description;
        Plugin = plugin;
        if (plugin?.IconData is { } bytes)
        {
            try
            {
                using var stream = new MemoryStream(bytes, false);
                var width = (int)Math.Clamp(BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)), 1u, 96u);
                Image = Bitmap.DecodeToWidth(stream, width);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Keep a malformed optional asset from hiding an otherwise valid tool.
                System.Diagnostics.Debug.WriteLine("Plugin icon could not be decoded: " + ex.Message);
            }
        }
    }

    public string Name { get; }
    public string Description { get; }
    public string Hint { get; }
    public string IconKey { get; }
    public bool IsBlue { get; }
    public bool IsAmber { get; }
    public ICommand Command { get; }
    public PluginInfo? Plugin { get; }
    public bool IsPlugin => Plugin is not null;
    public bool NeedsReview => Plugin is { Enabled: false };
    public string PluginStatus => Plugin is { } plugin ? $"{plugin.Manifest.Version} / {(plugin.Enabled ? Strings.Tools_PluginReady : Strings.Tools_PluginReview)}" : "";
    public Bitmap? Image { get; }
    public bool HasImage => Image is not null;
    public void Dispose()
    {
        Image?.Dispose();
        if (Plugin is not null && Command is IDisposable disposable) disposable.Dispose();
    }
}
