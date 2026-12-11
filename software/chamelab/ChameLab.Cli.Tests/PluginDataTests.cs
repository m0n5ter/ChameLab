using System.IO.Compression;
using System.Text;
using ChameLab.Models;
using ChameLab.Plugins;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Cli.Tests;

public sealed class PluginDataTests
{
    private static PluginPackage Package(string body, string permissions = "[]", string inputs = "[]")
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false)))
                writer.Write($$"""{"id":"test.data","name":"Data","version":"1.0.0","permissions":{{permissions}},"actions":[{"id":"run","name":"Run","inputs":{{inputs}}}]}""");
            using var source = new StreamWriter(zip.CreateEntry("main.lua").Open(), new UTF8Encoding(false));
            source.Write("return {run=function(a) " + body + " end}");
        }
        return PluginPackage.Read(bytes.ToArray());
    }

    private static Task<string> Run(PluginPackage package, PluginHost host, string json = "{}")
    {
        var manager = new PluginManager(new MemoryKeyValueStore());
        manager.Install(package);
        manager.Enable(package.Manifest.Id, package.Sha256, package.Manifest.Permissions);
        return manager.RunAsync(package.Manifest.Id, "run", json, host);
    }

    [Theory]
    [InlineData("dropdown")]
    [InlineData("radio")]
    [InlineData("pills")]
    public async Task ChoiceInputsValidateMembershipAndPassTheSelectedString(string presentation)
    {
        var inputs = """[{"name":"mode","label":"Mode","type":"choice","presentation":"PRESENTATION","choices":[{"value":"a","label":"A"},{"value":"b","label":"B"}],"default":"a"}]"""
            .Replace("PRESENTATION", presentation);
        var package = Package("return a.mode", inputs: inputs);
        Assert.Equal("\"b\"", await Run(package, new(() => null, TextWriter.Null), """{"mode":"b"}"""));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(package, new(() => null, TextWriter.Null), """{"mode":"missing"}"""));
    }

    [Theory]
    [InlineData("\"00FF\"")]
    [InlineData("[0,255]")]
    public async Task ByteInputsReachLuaAsTablesFromHexAndJsonArrays(string value)
    {
        var package = Package("assert(type(a.bytes)=='table'); return chamelab.bytes.to_hex(a.bytes)",
            inputs: """[{"name":"bytes","label":"Bytes","type":"bytes","byteLength":2,"required":true}]""");
        Assert.Equal("\"00FF\"", await Run(package, new(() => null, TextWriter.Null), "{\"bytes\":" + value + "}"));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[0,256]")]
    [InlineData("[0,-1]")]
    [InlineData("[0,1.5]")]
    [InlineData("[false,0]")]
    [InlineData("\"00\"")]
    [InlineData("\"GG00\"")]
    public async Task InvalidByteValuesFailBeforeExecutingLua(string value)
    {
        var package = Package("error('must not run')", inputs:
            """[{"name":"bytes","label":"Bytes","type":"bytes","byteLength":2,"required":true}]""");
        await Assert.ThrowsAsync<ArgumentException>(() => Run(package, new(() => null, TextWriter.Null), "{\"bytes\":" + value + "}"));
    }

    [Fact]
    public void ByteMetadataAndDefaultsAreValidatedOnImport()
    {
        Assert.Throws<FormatException>(() => Package("", inputs:
            """[{"name":"b","label":"Bytes","type":"bytes","byteLength":5,"maxBytes":4}]"""));
        Assert.Throws<ArgumentException>(() => Package("", inputs:
            """[{"name":"b","label":"Bytes","type":"bytes","byteLength":2,"default":"00"}]"""));
    }

    [Fact]
    public async Task DictionaryDecodingDeduplicationAndSavingUseTheHostAdapter()
    {
        KeyDictionary? saved = null;
        var host = new PluginHost(() => null, TextWriter.Null)
        {
            SaveDictionary = (dictionary, _) => { saved = dictionary; return Task.CompletedTask; },
        };
        var package = Package("""
            local dictionary=chamelab.dictionaries.decode('FFFFFFFFFFFF\nA0A1A2A3A4A5\nFFFFFFFFFFFF\n','Example')
            assert(#dictionary.keys == 2)
            return chamelab.dictionaries.save(dictionary)
            """, "[\"library.write\"]");
        await Run(package, host);
        Assert.Equal("Example", saved!.Name);
        Assert.Equal(2, saved.Keys.Count);
        saved = null;
        package = Package("chamelab.dictionaries.save({name='No',keys={'FFFFFFFFFFFF'}})");
        await Assert.ThrowsAnyAsync<Exception>(() => Run(package, host));
        Assert.Null(saved);
    }

    [Fact]
    public async Task PreferencesExposeOnlyReviewedSettingsAndRespectPermissions()
    {
        var values = new Dictionary<string, string> { ["theme"] = "Dark", ["language"] = "" };
        var host = new PluginHost(() => null, TextWriter.Null)
        {
            GetSetting = key => values[key],
            SetSetting = (key, value, _) => { values[key] = value; return Task.CompletedTask; },
        };
        var package = Package("chamelab.settings.set('theme','Light'); return chamelab.settings.get('theme')",
            "[\"settings.read\",\"settings.write\"]");
        Assert.Equal("\"Light\"", await Run(package, host));
        package = Package("chamelab.settings.set('theme','Other')", "[\"settings.write\"]");
        await Assert.ThrowsAnyAsync<Exception>(() => Run(package, host));
        package = Package("return chamelab.settings.get('bleKey')", "[\"settings.read\"]");
        await Assert.ThrowsAnyAsync<Exception>(() => Run(package, host));
        package = Package("chamelab.settings.set('language','ru')");
        await Assert.ThrowsAnyAsync<Exception>(() => Run(package, host));
        Assert.Equal("", values["language"]);
    }

    [Fact]
    public async Task OfflineNestedUsesTheRegisteredRecoveryEngineAndNeverNeedsADevice()
    {
        var engine = new OfflineEngine();
        var host = new PluginHost(() => throw new Exception("No device expected"), TextWriter.Null) { KeyRecovery = engine };
        var package = Package("return chamelab.recovery.nested({uid=1,distance=613,nt0=2,nt0_enc=3,par0=0,nt1=4,nt1_enc=5,par1=7})",
            "[\"recovery.offline\"]");
        Assert.Equal("[\"A0A1A2A3A4A5\"]", await Run(package, host));
        Assert.NotNull(engine.Request);
        Assert.Equal(KeyRecoveryOperation.Nested, engine.Request.Operation);
        Assert.Equal(613u, engine.Request.Distance);
        Assert.Equal(2, engine.Request.Nonces.Length);
    }

    private sealed class OfflineEngine : IKeyRecoveryEngine
    {
        public KeyRecoveryRequest? Request { get; private set; }
        public Task<IReadOnlyList<ulong>> RecoverAsync(KeyRecoveryRequest request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult<IReadOnlyList<ulong>>([0xA0A1A2A3A4A5UL]);
        }
    }
}
