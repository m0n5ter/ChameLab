using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;

namespace ChameLab.Services;

public sealed record AppInstallerAsset(string Name, Uri Url, long Size, string Sha256);

/// <summary>Only verified release assets can be handed to the desktop installer.</summary>
public static class AppInstallerDownload
{
    private const long MaxSize = 1024L * 1024 * 1024;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(15) };

    internal static IReadOnlyList<AppInstallerAsset> ReadAssets(JsonElement release)
    {
        var result = new List<AppInstallerAsset>();
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return result;
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (!name.StartsWith("chamelab-", StringComparison.Ordinal)
                || !Uri.TryCreate(asset.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var url)
                || !IsReleaseUrl(url)
                || !asset.TryGetProperty("size", out var sizeValue) || !sizeValue.TryGetInt64(out var size)
                || size is <= 0 or > MaxSize) continue;
            var digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
            if (digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) != true) continue;
            var hash = digest[7..];
            if (hash.Length == 64 && System.Linq.Enumerable.All(hash, Uri.IsHexDigit))
                result.Add(new(name, url, size, hash));
        }
        return result;
    }

    private static bool IsReleaseUrl(Uri url) => url.Scheme == Uri.UriSchemeHttps
        && url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        && url.IsDefaultPort && string.IsNullOrEmpty(url.UserInfo)
        && url.AbsolutePath.StartsWith("/" + FirmwareUpdateService.Repository + "/releases/download/", StringComparison.Ordinal);

    /// <summary>The exact version and platform are required; never substitute an unrelated asset.</summary>
    public static AppInstallerAsset? Select(AppRelease release, string rid, string format)
    {
        var name = $"chamelab-{release.Tag.TrimStart('v')}-{rid}{format}";
        foreach (var asset in release.Installers)
            if (asset.Name.Equals(name, StringComparison.Ordinal)) return asset;
        return null;
    }

    public static Task<string> DownloadAsync(AppInstallerAsset asset, string directory, IProgress<double>? progress, CancellationToken ct) =>
        DownloadAsync(Http, asset, directory, progress, ct);

    internal static async Task<string> DownloadAsync(HttpClient http, AppInstallerAsset asset, string directory, IProgress<double>? progress, CancellationToken ct)
    {
        if (!IsReleaseUrl(asset.Url) || Path.GetFileName(asset.Name) != asset.Name || asset.Size is <= 0 or > MaxSize)
            throw new InvalidDataException(Strings.Setup_InvalidPackage);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, asset.Name);
        var created = false;
        try
        {
            using var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != asset.Size)
                throw new InvalidDataException(Strings.Setup_InvalidPackage);
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                created = true;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > asset.Size) throw new InvalidDataException(Strings.Setup_InvalidPackage);
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    progress?.Report((double)total / asset.Size);
                }
                if (total != asset.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(Strings.Setup_InvalidPackage);
            }
            return path;
        }
        catch
        {
            // Delete only the partial download, never any other cached update.
            if (created) File.Delete(path);
            throw;
        }
    }
}
