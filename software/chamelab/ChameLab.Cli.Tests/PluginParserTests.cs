using System.IO.Compression;
using System.Text;
using ChameLab.Models;
using ChameLab.Plugins;
using ChameLab.Protocol;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Cli.Tests;

public sealed class PluginParserTests
{
    private static PluginPackage ParserPackage(string id, string name, string body,
        string cardParserJson = """{"tags":["Mifare1024"],"timeoutMs":2000}""",
        string actionsJson = "[]",
        string permissionsJson = "[]")
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false)))
                writer.Write($$"""{"id":"{{id}}","name":"{{name}}","version":"1.0.0","permissions":{{permissionsJson}},"cardParser":{{cardParserJson}},"actions":{{actionsJson}}}""");
            using var source = new StreamWriter(zip.CreateEntry("main.lua").Open(), new UTF8Encoding(false));
            source.Write(body);
        }
        return PluginPackage.Read(bytes.ToArray());
    }

    private static CardSave SampleCard(TagSpecificType tag = TagSpecificType.Mifare1024, byte[]? uid = null) => new()
    {
        Id = "card-1",
        Name = "Sample",
        Tag = tag,
        Uid = uid ?? [0x01, 0x02, 0x03, 0x04],
        Sak = 0x08,
        Atqa = [0x04, 0x00],
        Data = Enumerable.Range(0, tag.MifareClassicBlocks() > 0 ? tag.MifareClassicBlocks() : 16)
            .Select(i => i == 0 ? new byte[] { 0x01, 0x02, 0x03, 0x04, 0x04, 0x08, 0x04, 0x00, 0, 0, 0, 0, 0, 0, 0, 0 } : new byte[16])
            .ToList(),
    };

    [Fact]
    public void ParserOnlyManifestAllowsZeroActionsAndValidatesTags()
    {
        var valid = ParserPackage("test.parser", "Test Parser", "return { can_parse = function() return false end, parse = function() return nil end }");
        Assert.NotNull(valid.Manifest.CardParser);
        Assert.Empty(valid.Manifest.Actions);

        Assert.Throws<FormatException>(() => ParserPackage("test.badtag", "Bad", "return {}", cardParserJson: """{"tags":["NotARealTag"]}"""));
        Assert.Throws<FormatException>(() => ParserPackage("test.badtimeout", "Bad", "return {}", cardParserJson: """{"timeoutMs":50}"""));
    }

    [Fact]
    public async Task ParseCardRunsAllEnabledMatchingParsersAndIsolatesErrors()
    {
        var manager = new PluginManager(new MemoryKeyValueStore());
        var parserA = ParserPackage("test.alpha", "Alpha", """
            return {
                can_parse = function(card) return card.uid == '01020304' end,
                parse = function(card)
                    return {
                        title = 'Alpha Transit',
                        subtitle = 'City A',
                        card_number = '1234-5678',
                        balances = { { label = 'Wallet', value = '10.50 EUR' } },
                        fields = { { label = 'Lang', value = card.language } },
                        trips = { { timestamp = '2026-12-18 09:00', mode = 'metro', from = 'Central', fare = '-2.50 EUR' } },
                        warnings = { 'Test warning' }
                    }
                end
            }
            """);
        var parserB = ParserPackage("test.beta", "Beta", """
            return {
                can_parse = function(card) return true end,
                parse = function(card) error('boom') end
            }
            """);
        var parserC = ParserPackage("test.gamma", "Gamma", """
            return {
                can_parse = function(card) return true end,
                parse = function(card) return { title = 'Gamma Match' } end
            }
            """);
        var disabled = ParserPackage("test.disabled", "Disabled", """
            return {
                can_parse = function() return true end,
                parse = function() return { title = 'Should not run' } end
            }
            """);

        foreach (var pkg in new[] { parserA, parserB, parserC, disabled })
            manager.Install(pkg);
        manager.Enable(parserA.Manifest.Id, parserA.Sha256, []);
        manager.Enable(parserB.Manifest.Id, parserB.Sha256, []);
        manager.Enable(parserC.Manifest.Id, parserC.Sha256, []);

        var matches = await manager.ParseCardAsync(SampleCard(), "en");
        Assert.Equal(3, matches.Count);

        var alpha = Assert.Single(matches, m => m.PluginId == "test.alpha");
        Assert.Null(alpha.Error);
        Assert.NotNull(alpha.Result);
        Assert.Equal("Alpha Transit", alpha.Result.Title);
        Assert.Equal("1234-5678", alpha.Result.CardNumber);
        Assert.Equal("10.50 EUR", alpha.Result.Balances[0].Value);
        Assert.Equal("en", alpha.Result.Fields[0].Value);
        Assert.Equal("metro", alpha.Result.Trips[0].Mode);
        Assert.Equal("Test warning", alpha.Result.Warnings[0]);

        var beta = Assert.Single(matches, m => m.PluginId == "test.beta");
        Assert.Null(beta.Result);
        Assert.Contains("boom", beta.Error);

        var gamma = Assert.Single(matches, m => m.PluginId == "test.gamma");
        Assert.Equal("Gamma Match", gamma.Result?.Title);
    }

    [Fact]
    public async Task ParserSandboxExcludesDeviceLibraryStorageAndUiApis()
    {
        var manager = new PluginManager(new MemoryKeyValueStore());
        var pkg = ParserPackage("test.sandbox", "Sandbox", """
            return {
                can_parse = function() return true end,
                parse = function()
                    assert(chamelab.device == nil)
                    assert(chamelab.library == nil)
                    assert(chamelab.storage == nil)
                    assert(chamelab.ui == nil)
                    assert(chamelab.mifare == nil)
                    assert(chamelab.sleep == nil)
                    assert(chamelab.bytes ~= nil)
                    return { title = 'Pure' }
                end
            }
            """);
        manager.Install(pkg);
        manager.Enable(pkg.Manifest.Id, pkg.Sha256, []);

        var matches = await manager.ParseCardAsync(SampleCard(), "en");
        var match = Assert.Single(matches);
        Assert.Null(match.Error);
        Assert.Equal("Pure", match.Result?.Title);
    }

    [Fact]
    public async Task ParserRespectsTagFilterAndCachesResults()
    {
        var manager = new PluginManager(new MemoryKeyValueStore());
        var pkg = ParserPackage("test.ul", "UL Only", """
            return {
                can_parse = function() return true end,
                parse = function() return { title = 'UL Card' } end
            }
            """, cardParserJson: """{"tags":["Mf0Icu1"]}""");
        manager.Install(pkg);
        manager.Enable(pkg.Manifest.Id, pkg.Sha256, []);

        var service = new CardParserService(manager);
        var classicMatches = await service.ParseAsync(SampleCard(TagSpecificType.Mifare1024), "en");
        Assert.Empty(classicMatches);

        var ulCard = new CardSave
        {
            Id = "ul-1", Tag = TagSpecificType.Mf0Icu1, Uid = [4, 1, 2, 3, 4, 5, 6],
            Data = Enumerable.Range(0, 16).Select(_ => new byte[4]).ToList(),
        };
        var ulMatches1 = await service.ParseAsync(ulCard, "en");
        var ulMatches2 = await service.ParseAsync(ulCard, "en");
        Assert.Same(ulMatches1, ulMatches2);
        Assert.Equal("UL Card", Assert.Single(ulMatches1).Result?.Title);

        manager.Disable(pkg.Manifest.Id);
        var afterDisable = await service.ParseAsync(ulCard, "en");
        Assert.Empty(afterDisable);
    }
}
