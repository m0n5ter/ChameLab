using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ChameLab.Models;
using ChameLab.Plugins;
using ChameLab.Protocol;
using ChameLab.Services;
using Xunit;

namespace ChameLab.Cli.Tests;

public sealed class PluginMifareTests
{
    private const string Permissions = "[\"device.read\",\"device.write\",\"recovery.mfkey32\",\"known-keys.write\"]";

    private static PluginPackage Package(string source, string permissions = Permissions, int timeout = 300)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false)))
                writer.Write($$"""
                    {"id":"test.mfc1k","name":"MFC1K","version":"1.0.0","permissions":{{permissions}},
                     "actions":[{"id":"run","name":"Run","timeoutSeconds":{{timeout}}}]}
                    """);
            using var sourceWriter = new StreamWriter(zip.CreateEntry("main.lua").Open(), new UTF8Encoding(false));
            sourceWriter.Write(source);
        }
        return PluginPackage.Read(bytes.ToArray());
    }

    private static PluginManager Install(PluginPackage package)
    {
        var manager = new PluginManager(new MemoryKeyValueStore());
        manager.Install(package);
        manager.Enable(package.Manifest.Id, package.Sha256, package.Manifest.Permissions);
        return manager;
    }

    [Fact]
    public void BlankMfc1kContainsMatchingManufacturerBlockAndDefaultTrailers()
    {
        var uid = Convert.FromHexString("12345678");
        var card = PluginMifareApi.CreateCard(uid);
        Assert.Equal(TagSpecificType.Mifare1024, card.Tag);
        Assert.Equal(64, card.Data.Count);
        Assert.All(card.Data, block => Assert.Equal(16, block.Length));
        Assert.Equal(Convert.FromHexString("12345678080804000000000000000000"), card.Data[0]);
        for (var block = 1; block < 64; block++)
            Assert.Equal(MifareClassic.IsTrailer(block)
                ? Convert.FromHexString("FFFFFFFFFFFFFF078069FFFFFFFFFFFF") : new byte[16], card.Data[block]);
        Assert.Equal(MifareClassicPrngType.Weak, card.Extra.MifareInfo!.Prng);
        uid[0] = 0;
        Assert.Equal(0x12, card.Uid[0]);
        Assert.Throws<ArgumentException>(() => PluginMifareApi.CreateCard([0x88, 1, 2, 3]));
    }

    [Fact]
    public async Task CaptureRecoversAndSavesPositionsThenRestoresTheDevice()
    {
        var fixture = new CaptureFixture();
        await using var connection = new ChameleonConnection(fixture.Transport);
        await connection.OpenAsync();
        var engine = new FixtureEngine();
        byte[]? savedUid = null;
        IReadOnlyList<KnownMifareKey>? saved = null;
        var preflight = false;
        var host = new PluginHost(() => connection, TextWriter.Null)
        {
            KeyRecovery = engine,
            PrepareKnownKeys = _ => { preflight = true; return Task.CompletedTask; },
            RememberMifareKeys = (uid, keys, _) => { savedUid = uid; saved = keys; return Task.CompletedTask; },
        };
        fixture.OnMutation = () => Assert.True(preflight);
        var package = Package("""
            return {run=function()
              chamelab.mifare.prepare_1k(3, '12345678')
              local capture=chamelab.mifare.poll()
              assert(capture.nonces == 2 and capture.ready_groups == 1)
              local keys=chamelab.mifare.recover()
              return chamelab.known_keys.remember_mifare('12345678', keys)
            end}
            """);
        Assert.Equal("1", await Install(package).RunAsync("test.mfc1k", "run", "{}", host));
        Assert.Equal(Convert.FromHexString("12345678"), savedUid);
        var key = Assert.Single(saved!);
        Assert.Equal(0, key.Sector);
        Assert.Equal(MfKeyType.A, key.KeyType);
        Assert.Equal(new byte[6], key.Key);
        Assert.Equal(1, engine.Calls);
        Assert.Equal(1, fixture.ActiveSlot);
        Assert.Equal(DeviceMode.Reader, fixture.Mode);
        Assert.False(fixture.Detection);
        Assert.Equal(EmulatorWriteMode.Normal, fixture.WriteMode);
        Assert.Contains(fixture.Transport.Requests, r => r.Command == Command.SlotDataConfigSave);
        Assert.Contains(fixture.Transport.Requests, r => r.Command == Command.Mf1SetPrngType && r.Data[0] == (byte)MifareClassicPrngType.Weak);
    }

    [Fact]
    public async Task TrialCommitReadsTheWinningImageAndPersistsOnlyItsKeyPositions()
    {
        var fixture = new CaptureFixture();
        fixture.BeforeRead = () => fixture.Memory[16 + 8] = 0xAB; // A reader write after the trial upload.
        await using var connection = new ChameleonConnection(fixture.Transport);
        await connection.OpenAsync();
        CardSave? saved = null;
        IReadOnlyList<KnownMifareKey>? remembered = null;
        var host = new PluginHost(() => connection, TextWriter.Null)
        {
            PrepareKnownKeys = _ => Task.CompletedTask,
            SaveCard = (card, _) => { saved = card; return Task.CompletedTask; },
            RememberMifareKeys = (_, keys, _) => { remembered = keys; return Task.CompletedTask; },
        };
        var package = Package("""
            return {run=function()
              chamelab.mifare.prepare_1k(3,'12345678',{uid_in_block1=true})
              chamelab.mifare.trial({{sector=1,key_type='B',key='A0A1A2A3A4A5'}})
              return chamelab.mifare.commit('Confirmed').saved_records
            end}
            """, "[\"device.read\",\"device.write\",\"library.write\",\"known-keys.write\"]");
        Assert.Equal("1", await Install(package).RunAsync("test.mfc1k", "run", "{}", host));
        Assert.Equal("Confirmed", saved!.Name);
        Assert.Equal(64, saved.Data.Count);
        Assert.Equal(Convert.FromHexString("12345678"), saved.Data[1][..4]);
        Assert.Equal(0xAB, saved.Data[1][8]);
        var key = Assert.Single(remembered!);
        Assert.Equal((1, MfKeyType.B), (key.Sector, key.KeyType));
        Assert.Equal(Convert.FromHexString("A0A1A2A3A4A5"), key.Key);
        Assert.Equal(key.Key, saved.Data[7][10..]);
        Assert.Equal(1, fixture.ActiveSlot);
        Assert.Equal(DeviceMode.Reader, fixture.Mode);
        Assert.False(fixture.Detection);
    }

    [Fact]
    public async Task UnavailableKnownKeyStoreFailsBeforeTheFirstDeviceRequest()
    {
        var fixture = new CaptureFixture();
        await using var connection = new ChameleonConnection(fixture.Transport);
        await connection.OpenAsync();
        var host = new PluginHost(() => connection, TextWriter.Null)
        {
            KeyRecovery = new FixtureEngine(),
            PrepareKnownKeys = _ => throw new InvalidOperationException("Database unavailable"),
            RememberMifareKeys = (_, _, _) => throw new Exception("Must not save"),
        };
        var package = Package("return {run=function() chamelab.mifare.prepare_1k(3,'12345678') end}");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Install(package).RunAsync("test.mfc1k", "run", "{}", host));
        Assert.Contains("Database unavailable", error.Message);
        Assert.Empty(fixture.Transport.Requests);
    }

    [Fact]
    public async Task FailureAfterUploadRestoresModeSlotAndDetectionWithoutSavingKeys()
    {
        var fixture = new CaptureFixture();
        await using var connection = new ChameleonConnection(fixture.Transport);
        await connection.OpenAsync();
        var package = Package("return {run=function() chamelab.mifare.prepare_1k(3,'12345678'); error('stop') end}",
            "[\"device.read\",\"device.write\"]");
        await Assert.ThrowsAnyAsync<Exception>(() => Install(package).RunAsync("test.mfc1k", "run", "{}", new(() => connection, TextWriter.Null)));
        Assert.Equal(1, fixture.ActiveSlot);
        Assert.Equal(DeviceMode.Reader, fixture.Mode);
        Assert.False(fixture.Detection);
        Assert.Equal(EmulatorWriteMode.Normal, fixture.WriteMode);
    }

    [Fact]
    public async Task EarlyUploadFailureRestoresModeEvenBeforeDetectionWasConfigured()
    {
        var fixture = new CaptureFixture { FailUpload = true };
        await using var connection = new ChameleonConnection(fixture.Transport);
        await connection.OpenAsync();
        var package = Package("return {run=function() chamelab.mifare.prepare_1k(3,'12345678') end}",
            "[\"device.read\",\"device.write\"]");
        await Assert.ThrowsAnyAsync<Exception>(() => Install(package).RunAsync("test.mfc1k", "run", "{}", new(() => connection, TextWriter.Null)));
        Assert.Equal(1, fixture.ActiveSlot);
        Assert.Equal(DeviceMode.Reader, fixture.Mode);
        Assert.DoesNotContain(fixture.Transport.Requests, r => r.Command == Command.Mf1GetDetectionCount);
    }

    [Fact]
    public async Task WriteBindingRejectsAReadOnlyPluginWithoutSendingCommands()
    {
        var fixture = new CaptureFixture();
        await using var connection = new ChameleonConnection(fixture.Transport);
        await connection.OpenAsync();
        var package = Package("return {run=function() chamelab.mifare.prepare_1k(3,'12345678') end}", "[\"device.read\"]");
        await Assert.ThrowsAnyAsync<Exception>(() => Install(package).RunAsync("test.mfc1k", "run", "{}", new(() => connection, TextWriter.Null)));
        Assert.Empty(fixture.Transport.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1801)]
    public void ActionTimeoutMustStayWithinTheHostLimit(int timeout) => Assert.Throws<FormatException>(() => Package("return {}", timeout: timeout));

    [Fact]
    public async Task ActionTimeoutCanExtendTheDefaultAndAnExplicitHostLimitStillWins()
    {
        var package = Package("return {run=function() chamelab.sleep(1000); return true end}", "[]");
        Assert.Equal(300, package.Manifest.Actions[0].TimeoutSeconds);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Install(package).RunAsync("test.mfc1k", "run", "{}",
            new(() => null, TextWriter.Null), new() { TimeLimit = TimeSpan.FromMilliseconds(10) }));
    }

    [Fact]
    public async Task AutoReadRecoversKeysFromDictionariesAppliesSearchOptionsReadsFullDumpAndPersistsResults()
    {
        var customKey = Convert.FromHexString("AABBCCDDEEFF");
        var mode = DeviceMode.Tag;
        Command[] capabilities = [Command.Mf1CheckKeysOnBlock, Command.Mf1EncNestedAcquire, Command.Mf1DarksideAcquire, Command.Mf1CheckKeysOfSectors];
        var transport = new ScriptedTransport(r =>
        {
            switch (r.Command)
            {
                case Command.GetDeviceMode: return ScriptedTransport.Reply(r, [(byte)mode]);
                case Command.ChangeDeviceMode: mode = (DeviceMode)r.Data[0]; return ScriptedTransport.Reply(r);
                case Command.Hf14aScan: return ScriptedTransport.Reply(r, [4, 1, 2, 3, 4, 4, 0, 9, 0], Status.HfTagOk);
                case Command.Hf14aRaw: return ScriptedTransport.Reply(r, status: Status.InvalidCmd);
                case Command.GetDeviceCapabilities:
                    return ScriptedTransport.Reply(r, capabilities.SelectMany(c =>
                    {
                        var bytes = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)c); return bytes;
                    }).ToArray());
                case Command.Mf1DetectPrng: return ScriptedTransport.Reply(r, [(byte)MifareClassicPrngType.Hard], Status.HfTagOk);
                case Command.Mf1EncNestedAcquire: return ScriptedTransport.Reply(r, status: Status.MfErrAuth);
                case Command.Mf1DarksideAcquire: return ScriptedTransport.Reply(r, [(byte)DarksideResult.Fixed], Status.HfTagOk);
                case Command.Mf1AuthOneKeyBlock:
                    return ScriptedTransport.Reply(r, status: r.Data.AsSpan(2).SequenceEqual(customKey) ? Status.HfTagOk : Status.MfErrAuth);
                case Command.Mf1ReadOneBlock:
                    return ScriptedTransport.Reply(r,
                        MifareClassic.IsTrailer(r.Data[1])
                            ? Convert.FromHexString("0000000000007F078869000000000000")
                            : Enumerable.Repeat((byte)(r.Data[1] + 1), 16).ToArray(),
                        Status.HfTagOk);
                default: return ScriptedTransport.Reply(r);
            }
        });
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        IReadOnlyList<string>? requestedDictionaries = null;
        IReadOnlyList<KnownMifareKey>? remembered = null;
        CardSave? savedCard = null;
        var host = new PluginHost(() => connection, TextWriter.Null)
        {
            PrepareKnownKeys = _ => Task.CompletedTask,
            PrepareLibraryWrite = _ => Task.CompletedTask,
            GetMifareDictionaryKeys = (ids, _) => { requestedDictionaries = ids; return Task.FromResult<IReadOnlyList<byte[]>>([customKey]); },
            RememberMifareKeys = (_, keys, _) => { remembered = keys; return Task.CompletedTask; },
            SaveCard = (card, _) => { savedCard = card; return Task.CompletedTask; },
        };
        var package = Package("""
            return {run=function()
              return chamelab.mifare.auto_read({
                dictionary_ids = {'dict-1'},
                use_builtin_keys = false,
                use_known_keys = false,
                search_method = 'single-key',
                start = 'selected',
                selected_sector = 3,
                order = 'sequential',
                remember_keys = true,
                save_card = true,
                card_name = 'Auto Card'
              })
            end}
            """, "[\"device.read\",\"device.write\",\"library.read\",\"library.write\",\"recovery.device\",\"known-keys.write\"]");

        using var doc = JsonDocument.Parse(await Install(package).RunAsync("test.mfc1k", "run", "{}", host));
        var root = doc.RootElement;
        Assert.Equal(["dict-1"], requestedDictionaries);
        Assert.Equal("01020304", root.GetProperty("uid").GetString());
        Assert.Equal("Mini", root.GetProperty("type").GetString());
        Assert.Equal(5, root.GetProperty("sectors").GetInt32());
        Assert.Equal(20, root.GetProperty("blocks_read").GetInt32());
        Assert.True(root.GetProperty("complete").GetBoolean());
        Assert.Equal(10, root.GetProperty("key_count").GetInt32());
        var dumpBytes = Convert.FromHexString(root.GetProperty("dump_hex").GetString()!);
        Assert.Equal(320, dumpBytes.Length);
        Assert.Equal(customKey, dumpBytes[(3 * 16)..(3 * 16 + 6)]);
        Assert.Equal(customKey, dumpBytes[(3 * 16 + 10)..(3 * 16 + 16)]);
        Assert.Equal(10, remembered!.Count);
        Assert.Equal("Auto Card", savedCard!.Name);
        Assert.Equal(20, savedCard.Data.Count);
        Assert.Equal(DeviceMode.Tag, mode);
        var auths = transport.Requests.Where(r => r.Command == Command.Mf1AuthOneKeyBlock).ToArray();
        Assert.Equal(12, auths[0].Data[1]); // Sector 3 trailer block 12 checked first.
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Mf1CheckKeysOfSectors);
    }

    [Fact]
    public async Task AutoReadChecksOptionalPermissionsBeforeDeviceAccess()
    {
        var transport = new ScriptedTransport(r => ScriptedTransport.Reply(r));
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var host = new PluginHost(() => connection, TextWriter.Null);
        var noLibraryRead = Package("return {run=function() return chamelab.mifare.auto_read({dictionary_ids={'d1'}}) end}",
            "[\"device.read\",\"device.write\",\"recovery.device\"]");
        var readError = await Assert.ThrowsAsync<Lua.LuaRuntimeException>(() =>
            Install(noLibraryRead).RunAsync("test.mfc1k", "run", "{}", host));
        Assert.IsType<UnauthorizedAccessException>(readError.InnerException);
        var noLibraryWrite = Package("return {run=function() return chamelab.mifare.auto_read({save_card=true}) end}",
            "[\"device.read\",\"device.write\",\"recovery.device\"]");
        var writeError = await Assert.ThrowsAsync<Lua.LuaRuntimeException>(() =>
            Install(noLibraryWrite).RunAsync("test.mfc1k", "run", "{}", host));
        Assert.IsType<UnauthorizedAccessException>(writeError.InnerException);
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public void DeviceDemoPackageIncludesValidAutoReadExample()
    {
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "ChameLab.Plugins", "Examples", "device-demo"));
        var package = PluginPackage.FromDirectory(dir);
        package.ValidateSources();
        var action = Assert.Single(package.Manifest.Actions, a => a.Id == "auto-read-mifare");
        Assert.Contains(action.Inputs, i => i.Name == "search_method");
        Assert.Contains(action.Inputs, i => i.Name == "start_sector");
        Assert.Contains(action.Inputs, i => i.Name == "sector_order");
        Assert.Contains(action.Inputs, i => i.Name == "select_dictionaries");
    }

    private sealed class FixtureEngine : IKeyRecoveryEngine
    {
        public int Calls { get; private set; }
        public Task<IReadOnlyList<ulong>> RecoverAsync(KeyRecoveryRequest request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(KeyRecoveryOperation.Mfkey32, request.Operation);
            Assert.Equal(2, request.Logs.Length);
            Assert.All(request.Logs, l => Assert.Equal("12345678", l.UidHex));
            return Task.FromResult<IReadOnlyList<ulong>>([0UL]);
        }
    }

    private sealed class CaptureFixture
    {
        public CaptureFixture() => Transport = new ScriptedTransport(Reply);
        public ScriptedTransport Transport { get; }
        public int ActiveSlot { get; private set; } = 1;
        public DeviceMode Mode { get; private set; } = DeviceMode.Reader;
        public bool Detection { get; private set; }
        public EmulatorWriteMode WriteMode { get; private set; } = EmulatorWriteMode.Normal;
        public bool FailUpload { get; init; }
        public Action? OnMutation { get; set; }
        public byte[] Memory { get; } = new byte[1024];
        public Action? BeforeRead { get; set; }

        private ChameleonFrame? Reply(ChameleonFrame request)
        {
            byte[] data = [];
            switch (request.Command)
            {
                case Command.GetDeviceMode: data = [(byte)Mode]; break;
                case Command.GetActiveSlot: data = [(byte)(ActiveSlot - 1)]; break;
                case Command.SetActiveSlot: OnMutation?.Invoke(); ActiveSlot = request.Data[0] + 1; break;
                case Command.ChangeDeviceMode: OnMutation?.Invoke(); Mode = (DeviceMode)request.Data[0]; break;
                case Command.SetSlotDataDefault when FailUpload: return ScriptedTransport.Reply(request, status: Status.FlashWriteFail);
                case Command.Mf1GetEmulatorConfig: data = [(byte)(Detection ? 1 : 0), 0, 0, 0, (byte)WriteMode]; break;
                case Command.Mf1SetWriteMode: WriteMode = (EmulatorWriteMode)request.Data[0]; break;
                case Command.Mf1SetDetectionEnable: Detection = request.Data[0] != 0; break;
                case Command.Mf1WriteEmuBlockData:
                    request.Data.AsSpan(1).CopyTo(Memory.AsSpan(request.Data[0] * 16));
                    break;
                case Command.Mf1ReadEmuBlockData:
                    BeforeRead?.Invoke();
                    data = Memory.AsSpan(request.Data[0] * 16, request.Data[1] * 16).ToArray();
                    break;
                case Command.Mf1GetDetectionCount: data = [0, 0, 0, 2]; break;
                case Command.Mf1GetDetectionLog:
                    data = Convert.FromHexString("03001234567887654321E6B99E333748C47B030012345678876543215C62D73055F2311D");
                    break;
            }
            return ScriptedTransport.Reply(request, data);
        }
    }
}
