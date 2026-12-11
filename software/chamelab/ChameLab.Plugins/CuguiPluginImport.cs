using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ChameLab.Plugins;

/// <summary>Imports the upstream portable envelope without executing source or extracting files.</summary>
internal static class CuguiPluginImport
{
    public static PluginPackage Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > PluginPackage.MaxArchiveBytes) throw new FormatException("CUGUI imports are limited to 1 MiB.");
        try
        {
            using var envelope = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            var root = envelope.RootElement;
            if (root.GetProperty("format").GetString() != "chameleon-ultra-gui-plugin" || root.GetProperty("version").GetInt32() != 1)
                throw new FormatException("Unsupported CUGUI plugin format or version.");
            using var compressed = root.GetProperty("encoding").GetString() switch
            {
                "json" => null,
                "gzip+base64" => Expand(root.GetProperty("data").GetString()!),
                _ => throw new FormatException("Unsupported CUGUI payload encoding."),
            };
            var data = compressed?.RootElement ?? root.GetProperty("data");
            var code = data.GetProperty("code").GetString() ?? throw new FormatException("Missing CUGUI source.");
            var resources = data.GetProperty("resources");
            ValidateResources(resources);
            var originalId = root.TryGetProperty("id", out var id) ? id.GetString() : root.GetProperty("name").GetString();
            var manifest = new PluginManifest
            {
                Id = "cugui." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(originalId ?? code)))[..32],
                Name = root.GetProperty("name").GetString()!,
                Description = root.TryGetProperty("description", out var description) ? description.GetString()! : "",
                Version = "1.0.0", Compatibility = "cugui",
                // CUGUI files have no permission declaration. The compatibility surface is reviewed explicitly.
                Permissions = [PluginPermissions.LibraryRead, PluginPermissions.LibraryWrite, PluginPermissions.SettingsRead,
                    PluginPermissions.SettingsWrite, PluginPermissions.OfflineRecovery],
                Actions = [new() { Id = "run", Name = "Run", TimeoutSeconds = 300 }],
            };
            manifest.Validate();
            return PluginPackage.FromFiles(new Dictionary<string, byte[]>
            {
                ["manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(manifest, PluginJsonContext.Default.PluginManifest),
                ["main.lua"] = Encoding.UTF8.GetBytes("return {run=function()\n" + code + "\nend}\n"),
                ["cugui-resources.json"] = Encoding.UTF8.GetBytes(resources.GetRawText()),
            });
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException or ArgumentException)
        {
            throw new FormatException("Invalid CUGUI plugin: " + ex.Message, ex);
        }
    }

    internal static void ValidateResources(JsonElement resources)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (resources.ValueKind != JsonValueKind.Object || resources.EnumerateObject().Take(129).Count() > 128
            || resources.EnumerateObject().Any(p => p.Name.Length > 200 || p.Value.ValueKind != JsonValueKind.String || !names.Add(p.Name)))
            throw new FormatException("CUGUI resources must be at most 128 uniquely named text resources.");
    }

    private static JsonDocument Expand(string base64)
    {
        using var input = new MemoryStream(Convert.FromBase64String(base64));
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = gzip.Read(buffer)) > 0)
        {
            if (output.Length + count > PluginPackage.MaxExpandedBytes) throw new FormatException("Expanded CUGUI payload exceeds 2 MiB.");
            output.Write(buffer, 0, count);
        }
        return JsonDocument.Parse(output.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
    }
}
