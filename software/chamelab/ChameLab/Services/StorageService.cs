using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using ChameLab.Localization;

namespace ChameLab.Services;

/// <summary>A file chosen for reading: its display name and bytes.</summary>
public readonly record struct PickedFile(string Name, byte[] Data);

/// <summary>
/// Cross-platform file open/save built on Avalonia's <see cref="IStorageProvider"/>.
/// The active <see cref="TopLevel"/> is supplied by the shell view once it is
/// attached, so view models can pick files without referencing any view.
/// </summary>
public static class StorageService
{
    public delegate Task<PickedFile?> PlatformFileOpener(string title, int? maxBytes, string[] extensions,
        CancellationToken ct, string? sizeError);

    /// <summary>Set by the shell view; resolves the current top-level window.</summary>
    public static Func<TopLevel?>? TopLevelAccessor { get; set; }

    /// <summary>Optional platform-native file open picker override (e.g. iOS <c>asCopy: true</c>).</summary>
    public static PlatformFileOpener? PlatformOpenAsync { get; set; }

    public static bool IsAvailable =>
        PlatformOpenAsync is not null || TopLevelAccessor?.Invoke()?.StorageProvider is { CanOpen: true };
    public static bool CanSave => TopLevelAccessor?.Invoke()?.StorageProvider is { CanSave: true };

    private static IStorageProvider Provider =>
        TopLevelAccessor?.Invoke()?.StorageProvider
        ?? throw new InvalidOperationException(Strings.Storage_NoWindow);

    /// <summary>Shows an open dialog and returns the chosen file's bytes, or null if canceled.</summary>
    public static Task<PickedFile?> OpenAsync(string title, params string[] extensions) => OpenCoreAsync(title, null, extensions);

    public static Task<PickedFile?> OpenLimitedAsync(string title, int maxBytes, params string[] extensions) =>
        OpenCoreAsync(title, maxBytes, extensions);

    public static Task<PickedFile?> OpenLimitedAsync(string title, int maxBytes, CancellationToken ct, params string[] extensions) =>
        OpenCoreAsync(title, maxBytes, extensions, ct, $"The file exceeds the {maxBytes / 1024} KiB limit.");

    private static async Task<PickedFile?> OpenCoreAsync(string title, int? maxBytes, string[] extensions,
        CancellationToken ct = default, string? sizeError = null)
    {
        ct.ThrowIfCancellationRequested();
        if (PlatformOpenAsync is { } open)
            return await open(title, maxBytes, extensions, ct, sizeError);

        var files = await Provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = BuildFilters(extensions),
        });

        ct.ThrowIfCancellationRequested();
        var file = files.FirstOrDefault();
        if (file is null) return null;

        await using var stream = await file.OpenReadAsync();
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            if (maxBytes is { } limit && ms.Length + read > limit)
                throw new InvalidOperationException(sizeError ?? Strings.Plugins_PackageTooLarge);
            await ms.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return new PickedFile(file.Name, ms.ToArray());
    }

    /// <summary>Shows a save dialog and writes <paramref name="data"/>; returns the saved name or null.</summary>
    public static Task<string?> SaveAsync(string title, string suggestedName, byte[] data, string extension,
        CancellationToken ct = default) =>
        SaveAsync(title, suggestedName, extension, () => Task.FromResult(data), ct);

    /// <summary>
    /// Shows a save dialog first, then produces the payload via <paramref name="produceData"/> and writes it;
    /// returns the saved name or null if canceled.
    /// </summary>
    public static async Task<string?> SaveAsync(string title, string suggestedName, string extension,
        Func<Task<byte[]>> produceData, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var file = await Provider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = SuggestedName(suggestedName, extension),
            DefaultExtension = extension,
            FileTypeChoices = BuildFilters([extension]),
        });

        ct.ThrowIfCancellationRequested();
        if (file is null) return null;

        var data = await produceData();
        ct.ThrowIfCancellationRequested();
        await using var stream = await file.OpenWriteAsync();
        if (stream.CanSeek) stream.SetLength(0);
        await stream.WriteAsync(data);
        return file.Name;
    }

    /// <summary>
    /// Avalonia's Android picker appends <c>DefaultExtension</c> to the suggested name
    /// unconditionally ("key.dic" became "key.dic.dic"), so there the extension is
    /// dropped from the name; the other platforms add it only when it's missing.
    /// </summary>
    private static string SuggestedName(string name, string extension)
    {
        var suffix = "." + extension.TrimStart('.');
        return OperatingSystem.IsAndroid() && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? name[..^suffix.Length]
            : name;
    }

    /// <summary>Shows a folder dialog; returns the chosen folder's local path, or null if canceled or not local.</summary>
    public static async Task<string?> PickFolderAsync(string title, string? start = null)
    {
        var options = new FolderPickerOpenOptions { Title = title, AllowMultiple = false };
        if (start is not null && Directory.Exists(start))
            options.SuggestedStartLocation = await Provider.TryGetFolderFromPathAsync(start);
        var folders = await Provider.OpenFolderPickerAsync(options);
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    private static FilePickerFileType[] BuildFilters(string[] extensions)
    {
        if (extensions.Length == 0)
            return [FilePickerFileTypes.All];

        var patterns = extensions.Select(e => "*." + e.TrimStart('.')).ToArray();
        return
        [
            new FilePickerFileType(string.Join(" / ", patterns)) { Patterns = patterns },
            FilePickerFileTypes.All
        ];
    }
}
