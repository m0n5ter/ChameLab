using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ChameLab.Plugins;
using ChameLab.Protocol;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Cli.Tests;

public sealed class PluginTests
{
    private const string Manifest = """
        {"id":"test.plugin","name":"Test","version":"1.0.0","permissions":["storage"],
         "actions":[{"id":"run","name":"Run","inputs":[{"name":"name","label":"Name","default":"Lua"}]}]}
        """;

    private static PluginPackage Package(string source, string? manifest = null, params (string Path, string Source)[] modules)
        => PluginPackage.Read(Archive([("manifest.json", manifest ?? Manifest), ("main.lua", source), .. modules]));

    private static byte[] Archive(params (string Path, string Source)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            foreach (var (path, source) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(source);
            }
        return stream.ToArray();
    }

    private static PluginManager Install(PluginPackage package)
    {
        var manager = new PluginManager(new MemoryKeyValueStore());
        manager.Install(package);
        manager.Enable(package.Manifest.Id, package.Sha256, package.Manifest.Permissions);
        return manager;
    }

    [Fact]
    public async Task ConsentIsRequiredForTheExactPackageAndPermissionSet()
    {
        var package = Package("return {run=function(a) return a.name end}");
        var manager = new PluginManager(new MemoryKeyValueStore());
        Assert.False(manager.Install(package).Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RunAsync("test.plugin", "run", "{}", new(() => null, TextWriter.Null)));
        Assert.Throws<ArgumentException>(() => manager.Enable("test.plugin", new string('0', 64), ["storage"]));
        Assert.Throws<ArgumentException>(() => manager.Enable("test.plugin", package.Sha256, []));
        manager.Enable("test.plugin", package.Sha256, ["storage"]);
        Assert.True(manager.Get("test.plugin").Enabled);
        Assert.Equal("\"Lua\"", await manager.RunAsync("test.plugin", "run", "{}", new(() => null, TextWriter.Null)));
    }

    [Fact]
    public async Task ModulesDefaultsBytesAndStorageWorkWithFreshGlobals()
    {
        var package = Package("""
            local message = require('greeting')
            assert(require('greeting') == message)
            assert(io == nil and os == nil and debug == nil and package == nil)
            assert(load == nil and dofile == nil and loadfile == nil and collectgarbage == nil)
            assert(leaked == nil)
            leaked = true
            return {run=function(a)
              local n = tonumber(chamelab.storage.get('n') or '0') + 1
              chamelab.storage.set('n', tostring(n))
              print(message(a.name))
              return {runs=n, bytes=chamelab.bytes.to_hex(chamelab.bytes.from_hex('0080FF'))}
            end}
            """, null, ("modules/greeting.lua", "return function(name) return 'Hello ' .. name end"));
        var manager = Install(package);
        using var output = new StringWriter();
        for (var i = 1; i <= 2; i++)
        {
            using var result = JsonDocument.Parse(await manager.RunAsync("test.plugin", "run", "{}", new(() => null, output)));
            Assert.Equal(i, result.RootElement.GetProperty("runs").GetInt32());
            Assert.Equal("0080FF", result.RootElement.GetProperty("bytes").GetString());
        }
        Assert.Contains("Hello Lua", output.ToString());
    }

    [Theory]
    [InlineData("while true do end")]
    [InlineData("while true do pcall(function() while true do end end) end")]
    [InlineData("local co=coroutine.create(function() while true do end end); coroutine.resume(co)")]
    public async Task InstructionLimitStopsTopLevelProtectedCallsAndCoroutines(string body)
    {
        var manager = Install(Package("return {run=function(a) " + body + " end}"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RunAsync("test.plugin", "run", "{}",
            new(() => null, TextWriter.Null), new() { Instructions = 2000 }));
        // The global run gate must be released after cancellation.
        Assert.Equal("1", await Install(Package("return {run=function() return 1 end}"))
            .RunAsync("test.plugin", "run", "{}", new(() => null, TextWriter.Null)));
    }

    [Fact]
    public async Task CallerCancellationIsPreservedAndFailedRunsDoNotCommitStorage()
    {
        var manager = Install(Package("return {run=function() chamelab.storage.set('n','changed'); chamelab.sleep(30000) end}"));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.RunAsync("test.plugin", "run", "{}", new(() => null, TextWriter.Null), ct: cts.Token));
        var next = Package("return {run=function() return chamelab.storage.get('n') end}");
        manager.Install(next);
        manager.Enable("test.plugin", next.Sha256, ["storage"]);
        Assert.Equal("null", await manager.RunAsync("test.plugin", "run", "{}", new(() => null, TextWriter.Null)));
    }

    [Theory]
    [InlineData("../outside.lua")]
    [InlineData("/absolute.lua")]
    [InlineData("modules/../outside.lua")]
    [InlineData("C:/outside.lua")]
    [InlineData("modules\\outside.lua")]
    [InlineData("modules//outside.lua")]
    public void RejectsUnsafeArchivePaths(string path) => Assert.Throws<FormatException>(() =>
        PluginPackage.Read(Archive(("manifest.json", Manifest), ("main.lua", "return {}"), (path, "return {}"))));

    [Fact]
    public void RejectsOversizedFilesCaseCollisionsUnsupportedApiAndUnknownPermissions()
    {
        Assert.Throws<FormatException>(() => PluginPackage.Read("invalid zip"u8));
        Assert.Throws<FormatException>(() => Package(new string(' ', PluginPackage.MaxFileBytes + 1)));
        Assert.Throws<FormatException>(() => Package("return {}", null, ("MAIN.lua", "return {}")));
        Assert.Throws<FormatException>(() => Package("return {}", Manifest.Replace("\"id\":", "\"apiVersion\":2,\"id\":")));
        Assert.Throws<FormatException>(() => Package("return {}", Manifest.Replace("storage", "filesystem")));
        Assert.Throws<FormatException>(() => Package("return {}", Manifest.Replace("\"actions\":[", "\"actions\":null,\"other\":[")));
    }

    [Fact]
    public async Task InputsAndPermissionsAreEnforcedInsideHostBindings()
    {
        var package = Package("return {run=function(a) return chamelab.storage.get('x') end}", Manifest.Replace("[\"storage\"]", "[]"));
        var manager = Install(package);
        await Assert.ThrowsAsync<ArgumentException>(() => manager.RunAsync("test.plugin", "run", "{\"unknown\":1}", new(() => null, TextWriter.Null)));
        await Assert.ThrowsAsync<ArgumentException>(() => manager.RunAsync("test.plugin", "run", "{invalid", new(() => null, TextWriter.Null)));
        await Assert.ThrowsAsync<ArgumentException>(() => manager.RunAsync("test.plugin", "run", "{\"name\":1}", new(() => null, TextWriter.Null)));
        await Assert.ThrowsAnyAsync<Exception>(() => manager.RunAsync("test.plugin", "run", "{}", new(() => null, TextWriter.Null)));
    }

    [Fact]
    public async Task DeviceWritesRequireSeparatePermissionAndEncodeOneBasedSlots()
    {
        var package = Package("return {run=function() chamelab.device.set_active_slot(3); return chamelab.device.active_slot() end}",
            Manifest.Replace("[\"storage\"]", "[\"device.read\",\"device.write\"]"));
        var transport = new ScriptedTransport(request => ScriptedTransport.Reply(request, request.Command == Command.GetActiveSlot ? [2] : []));
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        Assert.Equal("3", await Install(package).RunAsync("test.plugin", "run", "{}", new(() => connection, TextWriter.Null)));
        Assert.Equal(new byte[] { 2 }, Assert.Single(transport.Requests, r => r.Command == Command.SetActiveSlot).Data);
    }

    [Fact]
    public async Task UpdatesRollbackAndRemovalRequireReviewAndKeepStorageConsistent()
    {
        var first = Package("return {run=function() return 1 end}");
        var manager = Install(first);
        Assert.True(manager.Install(first).Enabled);
        var second = Package("return {run=function() return 2 end}", Manifest.Replace("1.0.0", "1.1.0"));
        Assert.False(manager.Install(second).Enabled);
        Assert.True(manager.Get("test.plugin").CanRollback);
        Assert.Equal(first.Sha256, manager.Rollback("test.plugin").Sha256);
        Assert.False(manager.Get("test.plugin").Enabled);
        manager.Enable("test.plugin", first.Sha256, ["storage"]);
        Assert.Equal("1", await manager.RunAsync("test.plugin", "run", "{}", new(() => null, TextWriter.Null)));
        manager.Remove("test.plugin");
        Assert.Empty(manager.List());
    }

    [Theory]
    [InlineData("local t={}; t.self=t; return t")]
    [InlineData("return { [1]='one', other='two' }")]
    [InlineData("return function() end")]
    [InlineData("return 0/0")]
    public async Task RejectsInvalidResults(string body)
    {
        var manager = Install(Package("return {run=function() " + body + " end}"));
        await Assert.ThrowsAsync<FormatException>(() => manager.RunAsync("test.plugin", "run", "{}", new(() => null, TextWriter.Null)));
    }

    [Fact]
    public async Task CliCommandsUseTheSuppliedHostAndReturnExistingExitCodes()
    {
        await using var host = new PluginCliHost();
        var package = Package("return {run=function(a) print(a.name); return true end}");
        host.Plugins.Install(package);
        using var output = new StringWriter();
        using var error = new StringWriter();
        await using var session = new CliSession(output, error, host);
        Assert.Equal(1, await session.ExecuteAsync("plugin run --id test.plugin --action run"));
        Assert.Equal(0, await session.ExecuteAsync($"plugin enable --id test.plugin --sha256 {package.Sha256} --grant storage"));
        Assert.Equal(2, await session.ExecuteAsync("plugin run --id test.plugin --action missing"));
        Assert.Equal(0, await session.ExecuteAsync("plugin run --id test.plugin --action run"));
        Assert.Contains("Lua", output.ToString());
        Assert.Equal(0, await session.ExecuteAsync("plugin disable --id test.plugin"));
        Assert.Equal(1, await session.ExecuteAsync("plugin run --id test.plugin --action run"));
    }

    private sealed class PluginCliHost : CliHost
    {
        public override ChameleonConnection? Connection => null;
        public override PluginManager Plugins { get; } = new(new MemoryKeyValueStore());
        public override Task<string> ConnectAsync(string? port, string? code, CancellationToken ct) => throw new NotSupportedException();
        public override Task DisconnectAsync() => Task.CompletedTask;
    }
}
