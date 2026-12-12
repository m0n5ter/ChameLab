using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using System.Text;
using ChameLab.Plugins;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Cli.Tests;

public sealed class PluginIconTests
{
    private static byte[] Png() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a/s0AAAAASUVORK5CYII=");

    private static PluginPackage Package(string? path, byte[]? icon = null)
    {
        var manifest = new PluginManifest
        {
            Id = "test.icon", Name = "Icon test", Version = "1.0.0", Icon = path,
            Actions = [new() { Id = "run", Name = "Run" }],
        };
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            using (var stream = zip.CreateEntry("manifest.json").Open())
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(manifest, PluginJsonContext.Default.PluginManifest));
            using (var writer = new StreamWriter(zip.CreateEntry("main.lua").Open()))
                writer.Write("return {run=function() return true end}");
            if (path is not null && icon is not null)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(icon);
            }
        }
        return PluginPackage.Read(bytes.ToArray());
    }

    [Fact]
    public void IconIsOptionalAndReturnedBytesAreIndependent()
    {
        Assert.Null(Package(null).ReadIcon());
        var package = Package("assets/icon.png", Png());
        Assert.Equal(Png(), package.ReadIcon());
        var copy = package.ReadIcon()!;
        copy[0] = 0;
        Assert.Equal(137, package.ReadIcon()![0]);
    }

    [Theory]
    [InlineData("../icon.png")]
    [InlineData("/icon.png")]
    [InlineData("https://example.com/icon.png")]
    [InlineData("assets/icon.svg")]
    public void IconMustBeALocalPackagedImage(string path) => Assert.Throws<FormatException>(() => Package(path, Png()));

    [Fact]
    public void SvgIconsSupportViewBoxAndSurviveSourceEdits()
    {
        var svg = Encoding.UTF8.GetBytes("""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor">
              <path d="M2 12h20" />
            </svg>
            """);
        var package = Package("assets/icon.SVG", svg);
        Assert.Equal(svg, package.ReadIcon());
        var edited = package.WithSources(new Dictionary<string, string> { ["main.lua"] = "return {run=function() return 2 end}" });
        Assert.Equal(svg, edited.ReadIcon());
        Assert.Equal(svg, new PluginManager(new MemoryKeyValueStore()).Install(edited).IconData);
    }

    [Theory]
    [InlineData("<svg width='0' height='24'/>")]
    [InlineData("<svg width='513' height='24'/>")]
    [InlineData("<svg viewBox='0 0 NaN 24'/>")]
    [InlineData("<svg viewBox='0 0 0 24'/>")]
    [InlineData("<html/>")]
    [InlineData("<svg width='24' height='24'>")]
    [InlineData("<!DOCTYPE svg [<!ENTITY x SYSTEM 'file:///private'>]><svg width='24' height='24'>&x;</svg>")]
    [InlineData("<?xml-stylesheet href='https://example.com/style.css'?><svg width='24' height='24'/>")]
    [InlineData("<svg width='24' height='24'><script>alert(1)</script></svg>")]
    [InlineData("<svg width='24' height='24' onload='alert(1)'/>")]
    [InlineData("<svg width='24' height='24'><image href='https://example.com/image.png'/></svg>")]
    [InlineData("<svg width='24' height='24'><path style='fill:url(https://example.com/paint)'/></svg>")]
    [InlineData("<svg width='24' height='24'><path style='fill:u\\72l(https://example.com/paint)'/></svg>")]
    public void RejectsMalformedOrExternallyLoadedSvg(string svg) =>
        Assert.Throws<FormatException>(() => Package("icon.svg", Encoding.UTF8.GetBytes(svg)));

    [Fact]
    public void SvgIconsSupportLocalGradientsAndEnforceComplexityBounds()
    {
        var svg = """
            <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24">
              <defs><linearGradient id="paint"><stop stop-color="#38bdf8" /></linearGradient></defs>
              <path fill="url(#paint)" d="M0 0h24v24z" />
            </svg>
            """;
        Assert.NotNull(Package("icon.svg", Encoding.UTF8.GetBytes(svg)).ReadIcon());
        var deep = "<svg width='24' height='24'>" + string.Concat(Enumerable.Repeat("<g>", 33))
            + string.Concat(Enumerable.Repeat("</g>", 33)) + "</svg>";
        Assert.Throws<FormatException>(() => Package("icon.svg", Encoding.UTF8.GetBytes(deep)));
        var many = "<svg width='24' height='24'>" + string.Concat(Enumerable.Repeat("<path/>", 1024)) + "</svg>";
        Assert.Throws<FormatException>(() => Package("icon.svg", Encoding.UTF8.GetBytes(many)));
        var oversized = "<svg width='24' height='24'><!--" + new string('x', PluginPackage.MaxIconBytes) + "--></svg>";
        Assert.Throws<FormatException>(() => Package("icon.svg", Encoding.UTF8.GetBytes(oversized)));
    }

    [Fact]
    public void RejectsMissingMalformedAndOversizedIconAssets()
    {
        Assert.Throws<FormatException>(() => Package("assets/missing.png"));
        Assert.Throws<FormatException>(() => Package("assets/icon.png", "not an image"u8.ToArray()));
        var wide = Png();
        BinaryPrimitives.WriteUInt32BigEndian(wide.AsSpan(16), 513);
        Assert.Throws<FormatException>(() => Package("assets/icon.png", wide));
        var zeroHeight = Png();
        BinaryPrimitives.WriteUInt32BigEndian(zeroHeight.AsSpan(20), 0);
        Assert.Throws<FormatException>(() => Package("assets/icon.png", zeroHeight));
        var oversized = new byte[PluginPackage.MaxIconBytes + 1];
        Png().CopyTo(oversized, 0);
        Assert.Throws<FormatException>(() => Package("assets/icon.png", oversized));
    }

    [Fact]
    public void InstalledToolMetadataCarriesIconButCliInfoDoesNotEmbedTheImage()
    {
        var manager = new PluginManager(new MemoryKeyValueStore());
        var info = manager.Install(Package("assets/icon.png", Png()));
        Assert.Equal(Png(), info.IconData);
        Assert.Equal(Png(), manager.List().Single().IconData);
        var json = JsonSerializer.Serialize(info, CliJsonContext.Default.PluginInfo);
        Assert.Contains("assets/icon.png", json);
        Assert.DoesNotContain("IconData", json);
        Assert.DoesNotContain(Convert.ToBase64String(Png()), json);
    }
}
