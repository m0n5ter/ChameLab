using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Tests;

public class AppInstallerDownloadTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadVerifiesContentAndRemovesCorruptPayload(bool corrupt)
    {
        var directory = Path.Combine(Path.GetTempPath(), "chamelab-download-" + Guid.NewGuid().ToString("N"));
        var bytes = Encoding.UTF8.GetBytes("installer payload");
        var asset = Asset(bytes);
        using var http = new HttpClient(new ResponseHandler(corrupt ? Encoding.UTF8.GetBytes("installer changed") : bytes));
        try
        {
            if (corrupt)
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => AppInstallerDownload.DownloadAsync(http, asset, directory, null, CancellationToken.None));
                Assert.False(File.Exists(Path.Combine(directory, asset.Name)));
            }
            else
            {
                var path = await AppInstallerDownload.DownloadAsync(http, asset, directory, null, CancellationToken.None);
                Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            }
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task RefusingAnExistingFilePreservesIt()
    {
        var directory = Path.Combine(Path.GetTempPath(), "chamelab-download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var bytes = Encoding.UTF8.GetBytes("installer payload");
        var asset = Asset(bytes);
        var path = Path.Combine(directory, asset.Name);
        await File.WriteAllTextAsync(path, "keep this file");
        using var http = new HttpClient(new ResponseHandler(bytes));
        try
        {
            await Assert.ThrowsAsync<IOException>(() => AppInstallerDownload.DownloadAsync(http, asset, directory, null, CancellationToken.None));
            Assert.Equal("keep this file", await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void FeedCannotSubstituteAnotherRepositoryOrUnverifiedAsset()
    {
        using var doc = JsonDocument.Parse("""
            {"assets":[
              {"name":"chamelab-1.2.3-win-x64.exe","browser_download_url":"https://github.com/other/project/releases/download/v1.2.3/app.exe","size":10,"digest":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},
              {"name":"chamelab-1.2.3-win-x64.exe","browser_download_url":"https://github.com/m0n5ter/ChameLab/releases/download/v1.2.3/app.exe","size":10}
            ]}
            """);
        Assert.Empty(AppInstallerDownload.ReadAssets(doc.RootElement));
    }

    private static AppInstallerAsset Asset(byte[] bytes) => new("chamelab-1.2.3-win-x64.exe",
        new Uri("https://github.com/m0n5ter/ChameLab/releases/download/v1.2.3/chamelab-1.2.3-win-x64.exe"), bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)));

    private sealed class ResponseHandler(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
    }
}
