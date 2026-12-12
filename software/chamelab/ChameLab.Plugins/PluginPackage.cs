using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Buffers.Binary;
using Lua;

namespace ChameLab.Plugins;

/// <summary>An immutable, validated archive. Files are read in memory and never extracted to host paths.</summary>
public sealed class PluginPackage
{
    public const int MaxArchiveBytes = 1024 * 1024;
    public const int MaxExpandedBytes = 2 * 1024 * 1024;
    public const int MaxFileBytes = 256 * 1024;
    public const int MaxIconBytes = 128 * 1024;
    private readonly byte[] _archive;
    private readonly Dictionary<string, byte[]> _files;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public PluginManifest Manifest { get; }
    public string Sha256 { get; }

    private PluginPackage(byte[] archive, Dictionary<string, byte[]> files, PluginManifest manifest)
    {
        _archive = archive;
        _files = files;
        Manifest = manifest;
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(archive));
    }

    public static PluginPackage Read(ReadOnlySpan<byte> bytes)
    {
        var start = 0;
        if (bytes.StartsWith(new byte[] { 239, 187, 191 })) start = 3;
        while (start < bytes.Length && bytes[start] is 9 or 10 or 13 or 32) start++;
        if (start < bytes.Length && bytes[start] == '{') return CuguiPluginImport.Read(bytes[start..]);
        return ReadZip(bytes);
    }

    /// <summary>Reads only ZIP packages, without interpreting a JSON file as an import.</summary>
    public static PluginPackage ReadZip(ReadOnlySpan<byte> bytes)
    {
        try { return ReadCore(bytes); }
        catch (InvalidDataException ex) { throw new FormatException("Invalid plugin ZIP archive: " + ex.Message, ex); }
        catch (DecoderFallbackException ex) { throw new FormatException("Plugin Lua sources must be valid UTF-8.", ex); }
    }

    private static PluginPackage ReadCore(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaxArchiveBytes) throw new FormatException("Plugin archives must be at most 1 MiB.");
        var archive = bytes.ToArray();
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        if (zip.Entries.Count > 128) throw new FormatException("A plugin archive may contain at most 128 entries.");
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            var path = entry.FullName;
            ValidatePath(path.TrimEnd('/'));
            if (!names.Add(path.TrimEnd('/'))) throw new FormatException("Duplicate plugin archive path: " + path);
            if (path.EndsWith('/'))
            {
                if (entry.Length != 0) throw new FormatException("Invalid plugin directory entry.");
                continue;
            }
            // Reject links and other special Unix file types, even though archives are not extracted.
            var fileType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (fileType is not (0 or 0x8000)) throw new FormatException("Plugin archives may contain only regular files.");
            expanded += entry.Length;
            if (entry.Length > MaxFileBytes || expanded > MaxExpandedBytes) throw new FormatException("Plugin expanded size limit exceeded.");
            using var stream = entry.Open();
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = stream.Read(buffer)) > 0)
            {
                if (output.Length + read > entry.Length) throw new FormatException("Invalid plugin file size.");
                output.Write(buffer, 0, read);
            }
            if (output.Length != entry.Length) throw new FormatException("Truncated plugin file.");
            files.Add(path, output.ToArray());
        }
        if (!files.TryGetValue("manifest.json", out var manifestBytes) || manifestBytes.Length > 32768)
            throw new FormatException("A plugin requires manifest.json at the archive root (at most 32 KiB).");
        PluginManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(manifestBytes, PluginJsonContext.Default.PluginManifest)
                ?? throw new FormatException("Empty plugin manifest.");
            manifest.Validate();
        }
        catch (JsonException ex) { throw new FormatException("Invalid plugin manifest: " + ex.Message, ex); }
        ValidatePath(manifest.EntryPoint);
        if (manifest.Compatibility == "cugui")
        {
            if (!files.TryGetValue("cugui-resources.json", out var resourceBytes)) throw new FormatException("Missing CUGUI resource bundle.");
            try
            {
                using var resources = JsonDocument.Parse(resourceBytes, new JsonDocumentOptions { MaxDepth = 4 });
                CuguiPluginImport.ValidateResources(resources.RootElement);
            }
            catch (JsonException ex) { throw new FormatException("Invalid CUGUI resource bundle.", ex); }
        }
        if (!manifest.EntryPoint.EndsWith(".lua", StringComparison.Ordinal) || !files.ContainsKey(manifest.EntryPoint))
            throw new FormatException("Plugin entryPoint must name a packaged .lua source file.");
        if (manifest.Icon is { } iconPath)
        {
            ValidatePath(iconPath);
            if (!files.TryGetValue(iconPath, out var icon))
                throw new FormatException("Plugin icon must name a packaged PNG or SVG file.");
            if (iconPath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) PluginSvgIcon.Validate(icon);
            else if (iconPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) ValidateIcon(icon);
            else throw new FormatException("Plugin icon must name a packaged PNG or SVG file.");
        }
        foreach (var (path, data) in files)
            if (path.EndsWith(".lua", StringComparison.Ordinal))
            {
                var text = Utf8.GetString(data);
                if (text.TrimStart('\uFEFF').StartsWith('\u001b')) throw new FormatException("Lua bytecode is not supported.");
            }
        return new PluginPackage(archive, files, manifest);
    }

    public static PluginPackage ReadFile(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxArchiveBytes) throw new FormatException("Plugin archives must be at most 1 MiB.");
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            if (output.Length + read > MaxArchiveBytes) throw new FormatException("Plugin archives must be at most 1 MiB.");
            output.Write(buffer, 0, read);
        }
        return Read(output.ToArray());
    }

    /// <summary>Builds a portable package from a development folder without following symbolic links.</summary>
    public static PluginPackage FromDirectory(string directory)
    {
        var root = new DirectoryInfo(Path.GetFullPath(directory));
        if ((root.Attributes & FileAttributes.ReparsePoint) != 0) throw new FormatException("Plugin folders cannot be symbolic links.");
        using var output = new MemoryStream();
        long expanded = 0;
        var count = 0;
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true)) AddDirectory(root, zip);
        return Read(output.ToArray());

        void AddDirectory(DirectoryInfo current, ZipArchive zip)
        {
            foreach (var item in current.EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
            {
                if (++count > 128) throw new FormatException("A plugin folder may contain at most 128 entries.");
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new FormatException("Plugin folders cannot contain symbolic links.");
                if (item is DirectoryInfo child) { AddDirectory(child, zip); continue; }
                var file = (FileInfo)item;
                expanded += file.Length;
                if (file.Length > MaxFileBytes || expanded > MaxExpandedBytes) throw new FormatException("Plugin expanded size limit exceeded.");
                var path = Path.GetRelativePath(root.FullName, file.FullName).Replace('\\', '/');
                ValidatePath(path);
                // Stable timestamps make repeated packing produce the same review fingerprint.
                var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
                entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var input = file.OpenRead();
                using var destination = entry.Open();
                var copied = 0;
                var buffer = new byte[8192];
                int read;
                while ((read = input.Read(buffer)) > 0)
                {
                    copied += read;
                    if (copied > file.Length || copied > MaxFileBytes) throw new FormatException("Plugin file changed while packaging.");
                    destination.Write(buffer, 0, read);
                }
            }
        }
    }

    internal string ReadSource(string path) => _files.TryGetValue(path, out var data)
        ? Utf8.GetString(data).TrimStart('\uFEFF') : throw new FileNotFoundException("Plugin module not found: " + path);

    /// <summary>Editable sources. Binary assets and resource bundles stay in the package.</summary>
    public IReadOnlyList<string> SourceFiles => _files.Keys
        .Where(path => path == "manifest.json" || path.EndsWith(".lua", StringComparison.Ordinal))
        .OrderBy(path => path, StringComparer.Ordinal).ToArray();

    public string ReadText(string path) => SourceFiles.Contains(path, StringComparer.Ordinal)
        ? ReadSource(path) : throw new ArgumentException("Only manifest.json and Lua source files are editable.");

    public PluginPackage WithSources(IReadOnlyDictionary<string, string> sources)
    {
        var files = new Dictionary<string, byte[]>(_files, StringComparer.Ordinal);
        var changed = false;
        foreach (var (path, text) in sources)
        {
            if (!SourceFiles.Contains(path, StringComparer.Ordinal))
                throw new ArgumentException("Only existing manifest.json and Lua source files are editable.");
            if (Utf8.GetByteCount(text) > MaxFileBytes) throw new FormatException("Plugin source size limit exceeded.");
            if (ReadSource(path) == text) continue;
            files[path] = Utf8.GetBytes(text);
            changed = true;
        }
        return changed ? FromFiles(files) : this;
    }

    /// <summary>Compiles all packaged Lua sources without executing them or opening host APIs.</summary>
    public void ValidateSources()
    {
        using var state = LuaState.Create();
        foreach (var path in SourceFiles.Where(path => path.EndsWith(".lua", StringComparison.Ordinal)))
            state.Load(ReadSource(path), path);
    }

    public static PluginPackage Create(string id, string name)
    {
        var manifest = new PluginManifest
        {
            Id = id, Name = name, Version = "1.0.0",
            Actions = [new() { Id = "run", Name = name }],
        };
        var options = new JsonSerializerOptions(PluginJsonContext.Default.Options) { WriteIndented = true };
        var context = new PluginJsonContext(options);
        return FromFiles(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(manifest, context.PluginManifest),
            ["main.lua"] = Utf8.GetBytes("return {\n    run = function(args)\n        chamelab.log(\"Hello from Lua!\")\n    end\n}\n"),
        });
    }

    public byte[] ToArray() => _archive.ToArray();
    internal static PluginPackage FromFiles(IReadOnlyDictionary<string, byte[]> files)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
            foreach (var (path, bytes) in files.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
                entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var stream = entry.Open();
                stream.Write(bytes);
            }
        return Read(output.ToArray());
    }
    /// <summary>Optional validated PNG or SVG asset; callers receive their own copy.</summary>
    public byte[]? ReadIcon() => Manifest.Icon is { } path ? _files[path].ToArray() : null;
    internal string ToBase64() => Convert.ToBase64String(_archive);
    internal static void ValidatePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 200 || path.Contains('\\')
            || path.Split('/').Any(s => s.Length == 0 || s is "." or ".." || s.EndsWith('.') || s.EndsWith(' ')
                || s.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))))
            throw new FormatException("Invalid plugin archive path: " + path);
    }

    private static void ValidateIcon(ReadOnlySpan<byte> bytes)
    {
        // Bound the dimensions before any platform image decoder is invoked.
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.Length is < 45 or > MaxIconBytes || !bytes[..8].SequenceEqual(signature)
            || BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) != 13 || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8)
            || BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]) is < 1 or > 512
            || BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]) is < 1 or > 512)
            throw new FormatException("Plugin icons must be PNG images up to 512 x 512 pixels and 128 KiB.");
    }
}
