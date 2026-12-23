using System.IO.Compression;
using System.Text;
using ChameLab.Models;
using ChameLab.Plugins;
using ChameLab.Protocol;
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
    public async Task SavedCardDumpPreservesMissingRowsAndOnlyFlattensCompleteMemory()
    {
        var classic = new CardSave
        {
            Id = "classic", Tag = TagSpecificType.Mifare1024, Uid = [1, 2, 3, 4],
            Sak = 8, Atqa = [4, 0], Data = [new byte[16], [], [0xAB]],
        };
        var ultralight = new CardSave
        {
            Id = "ultralight", Tag = TagSpecificType.Mf0Icu1,
            Data = Enumerable.Range(0, 16).Select(page => new byte[] { (byte)page, 0, 0, 0 }).ToList(),
        };
        var host = new PluginHost(() => null, TextWriter.Null)
        {
            GetCard = (id, _) => Task.FromResult(id switch
            {
                "classic" => classic,
                "ultralight" => ultralight,
                _ => null,
            }),
        };
        var package = Package("""
            local classic = chamelab.library.get_dump('classic')
            assert(classic.id == 'classic' and classic.tag == 'Mifare1024' and classic.uid == '01020304')
            assert(classic.sak == '08' and classic.atqa == '0400')
            assert(classic.block_count == 64 and #classic.blocks == 64 and classic.blocks_read == 2)
            assert(classic.blocks[1].block == 0 and classic.blocks[1].read)
            assert(classic.blocks[1].hex == string.rep('00', 16))
            assert(classic.blocks[2].block == 1 and not classic.blocks[2].read and classic.blocks[2].hex == nil)
            assert(classic.blocks[3].read and classic.blocks[3].hex == 'AB')
            assert(classic.blocks[64].block == 63 and not classic.blocks[64].read)
            assert(not classic.complete and classic.dump_hex == nil)

            local ultralight = chamelab.library.get_dump('ultralight')
            assert(ultralight.complete and ultralight.blocks_read == 16 and #ultralight.blocks == 16)
            assert(ultralight.blocks[16].block == 15 and ultralight.blocks[16].hex == '0F000000')
            assert(#ultralight.dump_hex == 128 and string.sub(ultralight.dump_hex, -8) == '0F000000')
            return chamelab.library.get_dump('missing') == nil
            """, "[\"library.read\"]");
        Assert.Equal("true", await Run(package, host));
    }

    [Fact]
    public async Task SavedCardDumpChecksPermissionBeforeReadingTheLibrary()
    {
        var host = new PluginHost(() => null, TextWriter.Null)
        {
            GetCard = (_, _) => throw new InvalidOperationException("Unexpected library access."),
        };
        var package = Package("return chamelab.library.get_dump('classic')");
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => Run(package, host));
        Assert.Contains("library.read", exception.Message);
    }

    [Fact]
    public async Task SaveCardCopiesTheSnapshotAndKeepsSparseMemoryAndKeyAnnotations()
    {
        var source = new CardSave
        {
            Id = "original", Tag = TagSpecificType.Mifare1024, Name = "Ticket",
            Uid = [1, 2, 3, 4], Sak = 8, Atqa = [4, 0], Folder = "Transit",
            Data = [new byte[16], [], [], new byte[16]],
            Extra = new() { UnknownKeyA = [0] },
        };
        CardSave? saved = null;
        var host = new PluginHost(() => null, TextWriter.Null)
        {
            GetCard = (_, _) => Task.FromResult<CardSave?>(source),
            SaveCard = (card, _) => { saved = card; return Task.CompletedTask; },
        };
        const string script = """
            local card = chamelab.library.get_dump('original')
            card.name = 'Ticket copy'
            return chamelab.library.save_card(card)
            """;
        await Assert.ThrowsAnyAsync<Exception>(() => Run(Package(script, "[\"library.read\"]"), host));
        Assert.Null(saved);

        var id = await Run(Package(script, "[\"library.read\",\"library.write\"]"), host);
        Assert.NotNull(saved);
        Assert.Equal($"\"{saved.Id}\"", id);
        Assert.NotEqual(source.Id, saved.Id);
        Assert.Equal("Ticket", source.Name);
        Assert.Equal("Ticket copy", saved.Name);
        Assert.Equal("Transit", saved.Folder);
        Assert.Equal(source.Sak, saved.Sak);
        Assert.Equal(source.Uid, saved.Uid);
        Assert.Equal(new byte[16], saved.Data[0]);
        Assert.Empty(saved.Data[1]);
        Assert.Equal(new byte[16], saved.Data[3]);
        Assert.Equal([0], saved.Extra.UnknownKeyA);
    }

    [Fact]
    public async Task FileDialogsImportCardsAndPassTheReportAsUtf8()
    {
        var card = new CardSave
        {
            Name = "Ticket", Tag = TagSpecificType.Mf0Icu1, Uid = [1, 2, 3, 4, 5, 6, 7],
            Data = [[0, 0, 0, 0], [], [1, 2, 3, 4]],
        };
        var dialogs = new FileDialogs(new("ticket.json", CardFormats.ExportJson(card)));
        var host = new PluginHost(() => null, TextWriter.Null) { Dialogs = dialogs };
        var package = Package("""
            local file = chamelab.ui.open_dump()
            assert(file.name == 'ticket.json' and #file.cards == 1)
            local dump = file.cards[1]
            assert(dump.blocks[1].hex == '00000000' and not dump.blocks[2].read)
            assert(dump.blocks[3].hex == '01020304')
            return chamelab.ui.save_report('ticket.md', 'Café')
            """);
        Assert.Equal("\"ticket.md\"", await Run(package, host));
        Assert.Equal("md", dialogs.Extension);
        Assert.Equal(Encoding.UTF8.GetBytes("Café"), dialogs.Report);

        await Assert.ThrowsAnyAsync<Exception>(() => Run(
            Package("return chamelab.ui.save_report('../ticket.md', 'invalid')"), host));
        Assert.Equal(1, dialogs.Saves);

        dialogs.File = new("custom.bin", [0xAA, 0, 0xBB]);
        Assert.Equal("\"AA00BB\"", await Run(Package("return chamelab.ui.open_dump(nil, true).hex"), host));
        dialogs.File = null;
        Assert.Equal("null", await Run(Package("return chamelab.ui.open_dump()"), host));
    }

    private sealed class FileDialogs(PluginDumpFile file) : IPluginDialogs
    {
        public PluginDumpFile? File { get; set; } = file;
        public string? Extension { get; private set; }
        public byte[]? Report { get; private set; }
        public int Saves { get; private set; }

        public Task<PluginDumpFile?> OpenDumpAsync(string title, CancellationToken ct) => Task.FromResult(File);

        public Task<string?> SaveReportAsync(string title, string name, string extension, byte[] report, CancellationToken ct)
        {
            Extension = extension;
            Report = report;
            Saves++;
            return Task.FromResult<string?>(name);
        }

        public Task<PluginDialogResult> ShowAsync(PluginDialogRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<IPluginProgressDialog> OpenProgressAsync(PluginProgressRequest request, Action cancel, CancellationToken ct) =>
            throw new NotSupportedException();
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
    public async Task DictionaryKeyEditsKeepIdentityAndWorkBeyondTheReadLimit()
    {
        var library = new DictionaryLibrary(new MemoryKeyValueStore());
        var dictionary = new KeyDictionary
        {
            Name = "Existing", Folder = "Keys",
            Keys = Enumerable.Range(0, 4097).Select(i => Convert.FromHexString(i.ToString("X12"))).ToList(),
        };
        await library.AddAsync(dictionary);
        var host = new PluginHost(() => null, TextWriter.Null)
        {
            OpenDictionaryLibrary = _ => Task.FromResult(library),
        };
        var package = Package($$"""
            local d = chamelab.dictionaries
            local id = '{{dictionary.Id}}'
            assert(d.add_keys(id, {'FFFFFFFFFFFF', 'ffffffffffff', '000000000000'}) == 1)
            assert(d.add_keys(id, {'FFFFFFFFFFFF'}) == 0)
            local page = d.get_keys(id, 4096, 2)
            assert(#page == 2 and page[2] == 'FFFFFFFFFFFF')
            assert(d.remove_keys(id, {'000000000000','FFFFFFFFFFFF','FFFFFFFFFFFF'}) == 2)
            assert(d.get_keys(id, 0, 1)[1] == '000000000001')
            return d.replace_keys(id, {'01020304', '01020304', 'A0A1A2A3A4A5'})
            """, "[\"library.read\",\"library.write\"]");
        Assert.Equal("2", await Run(package, host));
        var summary = Assert.Single(await library.GetAllSummariesAsync());
        Assert.Equal(dictionary.Id, summary.Id);
        Assert.Equal("Existing", summary.Name);
        Assert.Equal("Keys", summary.Folder);
        Assert.Equal(2, summary.KeyCount);
        Assert.Equal(4, summary.KeyLength);
        Assert.Equal(new[] { 4, 6 }, summary.KeyLengths);

        await Assert.ThrowsAnyAsync<Exception>(() => Run(Package(
            $"chamelab.dictionaries.delete('{dictionary.Id}')", "[\"library.read\"]"), host));
        Assert.NotNull(await library.GetSummaryAsync(dictionary.Id));
        package = Package($$"""
            local d = chamelab.dictionaries
            local id = '{{dictionary.Id}}'
            assert(d.rename(id, 'Renamed'))
            assert(d.move(id, 'New') == 'New')
            assert(d.replace_keys(id, {}) == 0)
            assert(d.delete(id))
            assert(not d.delete(id))
            assert(d.get_keys(id) == nil)
            """, "[\"library.read\",\"library.write\"]");
        await Run(package, host);
        Assert.Empty(await library.GetAllSummariesAsync());
    }

    [Fact]
    public async Task KnownCardKeysExposeFamiliesAndPreserveUnrelatedSecrets()
    {
        var library = new DictionaryLibrary(new MemoryKeyValueStore());
        var host = new PluginHost(() => null, TextWriter.Null)
        {
            OpenDictionaryLibrary = _ => Task.FromResult(library),
            PrepareKnownKeys = _ => Task.CompletedTask,
            RememberMifareKeys = (uid, keys, ct) => library.KnownKeys.RememberPositionsAsync(uid, keys, ct: ct),
        };
        var package = Package("""
            local k = chamelab.known_keys
            local uid = '11223344'
            assert(k.remember_keys(uid, {'FFFFFFFFFFFF', 'ffffffffffff'}, 'Mifare4096') == 1)
            k.remember_positions(uid, {{sector=39, key_type='B', key='A0A1A2A3A4A5'}})
            k.remember_password('t55xx', uid, '11223344')
            local m = k.get('mifareClassic', uid)
            assert(m.tag == 'Mifare4096' and #m.keys == 2)
            assert(m.positions[1].sector == 39 and m.positions[1].key_type == 'B')
            assert(k.get_keys(uid, 1, 1)[1] == 'A0A1A2A3A4A5')
            assert(k.get_positions(uid)[1].key == 'A0A1A2A3A4A5')
            assert(k.remove_keys(uid, {'A0A1A2A3A4A5'}) == 1)
            m = k.get('mifareClassic', uid)
            assert(#m.keys == 1 and #m.positions == 0)
            assert(k.get('t55xx', uid).password == '11223344')
            assert(#k.list(0, 1) == 1 and #k.list(0, 10, 't55xx') == 1)
            k.delete('mifareClassic', uid)
            assert(k.get('mifareClassic', uid) == nil)
            return k.get('t55xx', uid).password
            """, "[\"library.read\",\"known-keys.write\"]");
        Assert.Equal("\"11223344\"", await Run(package, host));
        await Assert.ThrowsAnyAsync<Exception>(() => Run(Package(
            "return chamelab.known_keys.get('t55xx','11223344')"), host));
        await Assert.ThrowsAnyAsync<Exception>(() => Run(Package(
            "chamelab.known_keys.delete('t55xx','11223344')", "[\"library.read\"]"), host));
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0x44 }, await library.KnownKeys.T55xxPasswordForIdAsync([0x11, 0x22, 0x33, 0x44]));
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
