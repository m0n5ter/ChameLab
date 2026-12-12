using System.Net;
using ChameLab.Plugins;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Cli.Tests;

public sealed class PluginPackageDownloadTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadsValidZipWithOrWithoutContentLengthAndKeepsReviewRequired(bool knownLength)
    {
        var original = PluginPackage.Create("test.download", "Downloaded tool");
        var data = original.ToArray();
        var handler = new Handler(() => new(HttpStatusCode.OK)
        {
            Content = knownLength ? new ByteArrayContent(data) : new StreamContent(new UnseekableStream(data)),
        });
        using var http = new HttpClient(handler);
        var progress = new ProgressValues();
        var package = await PluginPackageDownload.DownloadAsync(http, " https://example.test/tool.zip ", progress, CancellationToken.None);
        Assert.Equal(original.Sha256, package.Sha256);
        Assert.Equal(new Uri("https://example.test/tool.zip"), handler.RequestUri);
        Assert.NotEmpty(progress.Values);
        if (knownLength) Assert.Equal(1d, progress.Values.Last());
        else Assert.All(progress.Values, value => Assert.Null(value));
        var manager = new PluginManager(new MemoryKeyValueStore());
        manager.Install(package);
        Assert.False(manager.Get(package.Manifest.Id).Enabled);
    }

    [Theory]
    [InlineData("file:///tmp/tool.zip")]
    [InlineData("ftp://example.test/tool.zip")]
    [InlineData("https://user:password@example.test/tool.zip")]
    [InlineData("tool.zip")]
    [InlineData("")]
    public async Task RejectsInvalidUrlsBeforeMakingARequest(string url)
    {
        var handler = new Handler(() => new(HttpStatusCode.OK));
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<ArgumentException>(() => PluginPackageDownload.DownloadAsync(http, url, null, CancellationToken.None));
        Assert.Null(handler.RequestUri);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsOversizedDownloadsEvenWithoutALengthHeader(bool knownLength)
    {
        var data = new byte[PluginPackage.MaxArchiveBytes + 1];
        var handler = new Handler(() => new(HttpStatusCode.OK)
        {
            Content = knownLength ? new ByteArrayContent(data) : new StreamContent(new UnseekableStream(data)),
        });
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<FormatException>(() => PluginPackageDownload.DownloadAsync(http,
            "https://example.test/tool.zip", null, CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task RejectsHttpFailures(HttpStatusCode status)
    {
        using var http = new HttpClient(new Handler(() => new(status)));
        await Assert.ThrowsAsync<HttpRequestException>(() => PluginPackageDownload.DownloadAsync(http,
            "https://example.test/tool.zip", null, CancellationToken.None));
    }

    [Fact]
    public async Task RejectsHtmlAndCuguiJsonInsteadOfTreatingThemAsZipPackages()
    {
        foreach (var body in new[] { "<html>Download page</html>", "{\"name\":\"plugin\"}" })
        {
            using var http = new HttpClient(new Handler(() => new(HttpStatusCode.OK) { Content = new StringContent(body) }));
            await Assert.ThrowsAsync<FormatException>(() => PluginPackageDownload.DownloadAsync(http,
                "https://example.test/tool.zip", null, CancellationToken.None));
        }
    }

    [Fact]
    public async Task CancellationDuringBodyReadIsPreserved()
    {
        using var cts = new CancellationTokenSource();
        using var http = new HttpClient(new Handler(() => new(HttpStatusCode.OK)
        {
            Content = new StreamContent(new UnseekableStream(new byte[100])),
        }));
        var progress = new ProgressValues { OnReport = _ => cts.Cancel() };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PluginPackageDownload.DownloadAsync(http,
            "https://example.test/tool.zip", progress, cts.Token));
    }

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestUri = request.RequestUri;
            return Task.FromResult(respond());
        }
    }

    private sealed class UnseekableStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
    }

    private sealed class ProgressValues : IProgress<double?>
    {
        public List<double?> Values { get; } = [];
        public Action<double?>? OnReport { get; init; }
        public void Report(double? value) { Values.Add(value); OnReport?.Invoke(value); }
    }
}
