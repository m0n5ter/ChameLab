namespace ChameLab.Plugins;

/// <summary>Downloads a bounded ZIP through the same validator as a local import, without running it.</summary>
public static class PluginPackageDownload
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public static Task<PluginPackage> DownloadAsync(string url, IProgress<double?>? progress = null, CancellationToken ct = default) =>
        DownloadAsync(Http, url, progress, ct);

    internal static async Task<PluginPackage> DownloadAsync(HttpClient http, string url, IProgress<double?>? progress, CancellationToken ct)
    {
        if (url.Length > 8192 || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0)
            throw new ArgumentException("Enter a direct HTTP or HTTPS link to a plugin ZIP.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        try
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            if (total > PluginPackage.MaxArchiveBytes) throw new FormatException("Plugin archives must be at most 1 MiB.");
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            progress?.Report(total > 0 ? 0 : null);
            int read;
            while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                if (output.Length + read > PluginPackage.MaxArchiveBytes)
                    throw new FormatException("Plugin archives must be at most 1 MiB.");
                output.Write(buffer, 0, read);
                progress?.Report(total > 0 ? Math.Clamp((double)output.Length / total.Value, 0, 1) : null);
            }
            token.ThrowIfCancellationRequested();
            return PluginPackage.ReadZip(output.ToArray());
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The plugin download timed out. Try again.", ex);
        }
    }
}
