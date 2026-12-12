using System.IO.Compression;
using System.Text;
using ChameLab.Plugins;
using ChameLab.Protocol;
using Xunit;

namespace ChameLab.Cli.Tests;

public sealed class PluginDialogTests
{
    private static PluginPackage Package(string body, string permissions = "[]")
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false)))
                writer.Write($$"""{"id":"test.dialogs","name":"Dialog test","version":"1.0.0","permissions":{{permissions}},"actions":[{"id":"run","name":"Run"}]}""");
            using var source = new StreamWriter(zip.CreateEntry("main.lua").Open(), new UTF8Encoding(false));
            source.Write("return {run=function() " + body + " end}");
        }
        return PluginPackage.Read(bytes.ToArray());
    }

    private static PluginManager Install(PluginPackage package)
    {
        var manager = new PluginManager(new ChameLab.Services.MemoryKeyValueStore());
        manager.Install(package);
        manager.Enable(package.Manifest.Id, package.Sha256, package.Manifest.Permissions);
        return manager;
    }

    [Fact]
    public async Task DialogsReturnTypedValuesAndIdentifyTheCallingPlugin()
    {
        var dialogs = new Dialogs
        {
            Respond = r => r.Kind switch
            {
                PluginDialogKind.Confirm => new(false),
                PluginDialogKind.Input => new(true, "Alice"),
                PluginDialogKind.Choice => new(true, "second"),
                _ => new(true),
            },
        };
        var package = Package("""
            assert(chamelab.ui.available)
            chamelab.ui.message('Message', 'Hello')
            assert(chamelab.ui.confirm('Confirm','Proceed?') == false)
            assert(chamelab.ui.input('Name','Enter a name','Default') == 'Alice')
            return chamelab.ui.choose('Choice','Choose one', {{id='first',label='One'},{id='second',label='Two'}})
            """);
        Assert.Equal("\"second\"", await Install(package).RunAsync("test.dialogs", "run", "{}", new(() => null, TextWriter.Null) { Dialogs = dialogs }));
        Assert.Equal(4, dialogs.Requests.Count);
        Assert.All(dialogs.Requests, request => Assert.Equal("Dialog test", request.PluginName));
        Assert.Equal("Default", dialogs.Requests[2].DefaultValue);
    }

    [Fact]
    public async Task CancelledQuestionsReturnNilAndUnknownChoicesAreRejected()
    {
        var package = Package("return chamelab.ui.input('Name','Name?')");
        var host = new PluginHost(() => null, TextWriter.Null) { Dialogs = new Dialogs { Respond = _ => new(false) } };
        Assert.Equal("null", await Install(package).RunAsync("test.dialogs", "run", "{}", host));
        package = Package("return chamelab.ui.choose('Choose','One',{{id='one',label='One'}})");
        host = host with { Dialogs = new Dialogs { Respond = _ => new(true, "unknown") } };
        await Assert.ThrowsAnyAsync<Exception>(() => Install(package).RunAsync("test.dialogs", "run", "{}", host));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FolderPickersUseTheirOwnLibraryAndIncludeEmptyNestedFolders(bool cards)
    {
        var api = cards ? "select_card_folder" : "select_dictionary_folder";
        var path = cards ? "Work/Empty" : "Keys/Empty";
        var dialogs = new Dialogs { Respond = _ => new(true, path) };
        var package = Package($"return chamelab.ui.{api}({{title='Destination',default='{path.ToLowerInvariant()}'}})", "[\"library.read\"]");
        var host = new PluginHost(() => null, TextWriter.Null)
        {
            Dialogs = dialogs,
            ListCardFolders = _ => Task.FromResult<IReadOnlyList<string>>(["Work/Empty", "Work"]),
            ListDictionaryFolders = _ => Task.FromResult<IReadOnlyList<string>>(["Keys/Empty", "Keys"]),
        };
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(path), await Install(package).RunAsync("test.dialogs", "run", "{}", host));
        var request = Assert.Single(dialogs.Requests);
        Assert.Equal(cards ? PluginDialogKind.CardFolder : PluginDialogKind.DictionaryFolder, request.Kind);
        Assert.Equal("Destination", request.Title);
        Assert.Equal(path, request.DefaultValue);
        Assert.Equal(new[] { path.Split('/')[0], path }, request.Folders);
        Assert.Equal("", request.Options[0].Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FolderSelectionDistinguishesRootFromCancellationAndRejectsUnknownPaths(bool cards)
    {
        var api = cards ? "select_card_folder" : "select_dictionary_folder";
        var package = Package($"return chamelab.ui.{api}()", "[\"library.read\"]");
        var host = new PluginHost(() => null, TextWriter.Null)
        {
            Dialogs = new Dialogs { Respond = _ => new(true, "") },
            ListCardFolders = _ => Task.FromResult<IReadOnlyList<string>>([]),
            ListDictionaryFolders = _ => Task.FromResult<IReadOnlyList<string>>([]),
        };
        var manager = Install(package);
        Assert.Equal("\"\"", await manager.RunAsync("test.dialogs", "run", "{}", host));
        Assert.Equal("null", await manager.RunAsync("test.dialogs", "run", "{}",
            host with { Dialogs = new Dialogs { Respond = _ => new(false) } }));
        await Assert.ThrowsAnyAsync<Exception>(() => manager.RunAsync("test.dialogs", "run", "{}",
            host with { Dialogs = new Dialogs { Respond = _ => new(true, "missing") } }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FolderSelectionDemandsLibraryReadBeforeListingFolders(bool cards)
    {
        var listed = false;
        Task<IReadOnlyList<string>> List(CancellationToken ct)
        {
            listed = true;
            return Task.FromResult<IReadOnlyList<string>>([]);
        }
        var api = cards ? "select_card_folder" : "select_dictionary_folder";
        var package = Package($"return chamelab.ui.{api}()");
        var dialogs = new Dialogs();
        var host = new PluginHost(() => null, TextWriter.Null)
        {
            Dialogs = dialogs, ListCardFolders = List, ListDictionaryFolders = List,
        };
        await Assert.ThrowsAnyAsync<Exception>(() => Install(package).RunAsync("test.dialogs", "run", "{}", host));
        Assert.False(listed);
        Assert.Empty(dialogs.Requests);
    }

    [Fact]
    public async Task ProgressReturnsTheCallbackResultAndClosesOnError()
    {
        var dialogs = new Dialogs();
        var package = Package("return chamelab.ui.progress('Upload','Working',function(report) report({current=3,total=4,message='Writing'}); return 42 end)");
        Assert.Equal("42", await Install(package).RunAsync("test.dialogs", "run", "{}", new(() => null, TextWriter.Null) { Dialogs = dialogs }));
        Assert.True(dialogs.Progress.Closed);
        Assert.Equal(0.75, Assert.Single(dialogs.Progress.Updates).Fraction);
        dialogs = new Dialogs();
        package = Package("return chamelab.ui.progress('Upload','Working',function(report) error('failed') end)");
        await Assert.ThrowsAnyAsync<Exception>(() => Install(package).RunAsync("test.dialogs", "run", "{}", new(() => null, TextWriter.Null) { Dialogs = dialogs }));
        Assert.True(dialogs.Progress.Closed);
    }

    [Fact]
    public async Task ProgressCancellationRemainsUserCancellationAndClosesTheDialog()
    {
        var dialogs = new Dialogs { CancelImmediately = true };
        var package = Package("return chamelab.ui.progress('Work','Working',function(report) chamelab.sleep(1000) end)");
        await Assert.ThrowsAsync<PluginDialogCancelledException>(() => Install(package).RunAsync("test.dialogs", "run", "{}",
            new(() => null, TextWriter.Null) { Dialogs = dialogs }));
        Assert.True(dialogs.Progress.Closed);
    }

    [Fact]
    public async Task SlotPickerReadsAllSlotsAndDoesNotMutateDeviceState()
    {
        var transport = new ScriptedTransport(request => ScriptedTransport.Reply(request, request.Command == Command.GetActiveSlot ? [1] : []));
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var dialogs = new Dialogs { Respond = _ => new(true, "8") };
        var package = Package("return chamelab.ui.select_slot({sense='hf'})", "[\"device.read\"]");
        Assert.Equal("8", await Install(package).RunAsync("test.dialogs", "run", "{}", new(() => connection, TextWriter.Null) { Dialogs = dialogs }));
        var request = Assert.Single(dialogs.Requests);
        Assert.Equal(PluginDialogKind.Slot, request.Kind);
        Assert.Equal(8, request.Options.Count);
        Assert.Equal("2", request.DefaultValue);
        Assert.DoesNotContain(transport.Requests, r => r.Command is Command.SetActiveSlot or Command.ChangeDeviceMode or Command.SetSlotDataDefault);
    }

    [Fact]
    public async Task LastCombinationStaysAvailableAfterItsTapUntilExplicitSuccess()
    {
        var stateQueries = 0;
        var transport = new ScriptedTransport(request =>
        {
            byte[] data = request.Command switch
            {
                Command.GetActiveSlot => [0],
                Command.GetDeviceMode => [(byte)DeviceMode.Reader],
                Command.Mf1GetEmulatorConfig => [0, 0, 0, 0, 0],
                Command.DeviceState => [1, 2, 0, (byte)(++stateQueries == 3 ? 1 : 0), 0, 0x0F, 0xA0, 90, 0],
                _ => [],
            };
            return ScriptedTransport.Reply(request, data);
        });
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var dialogs = new Dialogs { SuccessAfterDelay = true };
        var package = Package("""
            chamelab.mifare.prepare_1k(3,'12345678')
            return chamelab.ui.trial_combinations({{sector=1,key_type='A',key='A0A1A2A3A4A5'}},{timeout_seconds=5}).succeeded
            """, "[\"device.read\",\"device.write\"]");
        Assert.Equal("true", await Install(package).RunAsync("test.dialogs", "run", "{}",
            new(() => connection, TextWriter.Null) { Dialogs = dialogs }));
        Assert.True(dialogs.Progress.Closed);
        Assert.Contains(dialogs.Progress.Updates, state => state.FieldActive);
        Assert.All(dialogs.Progress.Updates.Where(state => state.CanFinish), state => Assert.Equal(1, state.TrialIndex));
    }

    [Theory]
    [InlineData("dropdown")]
    [InlineData("radio")]
    [InlineData("pills")]
    public async Task ChoicePresentationDoesNotChangeTheReturnedValue(string presentation)
    {
        var dialogs = new Dialogs { Respond = _ => new(true, "second") };
        var package = Package("return chamelab.ui.choose('Choose','Pick',{{id='first',label='First'},{id='second',label='Second'}},{presentation='" + presentation + "',default='second'})");
        Assert.Equal("\"second\"", await Install(package).RunAsync("test.dialogs", "run", "{}", new(() => null, TextWriter.Null) { Dialogs = dialogs }));
        Assert.Equal(presentation, Assert.Single(dialogs.Requests).Presentation);
        Assert.Equal("second", dialogs.Requests[0].DefaultValue);
    }

    [Fact]
    public async Task NonceCollectorFinishesEarlyAndRestoresEmulatorState()
    {
        var active = 1;
        var mode = DeviceMode.Reader;
        var transport = new ScriptedTransport(request =>
        {
            byte[] data = [];
            switch (request.Command)
            {
                case Command.GetActiveSlot: data = [(byte)(active - 1)]; break;
                case Command.GetDeviceMode: data = [(byte)mode]; break;
                case Command.SetActiveSlot: active = request.Data[0] + 1; break;
                case Command.ChangeDeviceMode: mode = (DeviceMode)request.Data[0]; break;
                case Command.Mf1GetEmulatorConfig: data = [0, 0, 0, 0, 0]; break;
                case Command.Mf1GetDetectionCount: data = [0, 0, 0, 2]; break;
                case Command.Mf1GetDetectionLog:
                    data = Convert.FromHexString("03001234567887654321E6B99E333748C47B030012345678876543215C62D73055F2311D");
                    break;
            }
            return ScriptedTransport.Reply(request, data);
        });
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var dialogs = new Dialogs { FinishWhenReady = true };
        var package = Package("chamelab.mifare.prepare_1k(3,'12345678'); return chamelab.ui.collect_nonces({timeout_seconds=120}).finished_early",
            "[\"device.read\",\"device.write\"]");
        Assert.Equal("true", await Install(package).RunAsync("test.dialogs", "run", "{}", new(() => connection, TextWriter.Null) { Dialogs = dialogs }));
        Assert.True(dialogs.Progress.Closed);
        Assert.Equal(2, Assert.Single(dialogs.Progress.Updates).Nonces);
        Assert.Equal(1, active);
        Assert.Equal(DeviceMode.Reader, mode);
    }

    private sealed class Dialogs : IPluginDialogs
    {
        public List<PluginDialogRequest> Requests { get; } = [];
        public Func<PluginDialogRequest, PluginDialogResult> Respond { get; init; } = _ => new(true);
        public bool CancelImmediately { get; init; }
        public bool FinishWhenReady { get; init; }
        public bool SuccessAfterDelay { get; init; }
        public ProgressDialog Progress { get; } = new();
        public Task<PluginDialogResult> ShowAsync(PluginDialogRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(Respond(request));
        }
        public Task<IPluginProgressDialog> OpenProgressAsync(PluginProgressRequest request, Action cancel, CancellationToken ct)
        {
            if (CancelImmediately) cancel();
            Progress.FinishWhenReady = FinishWhenReady;
            Progress.SuccessAfterDelay = SuccessAfterDelay;
            return Task.FromResult<IPluginProgressDialog>(Progress);
        }
    }

    private sealed class ProgressDialog : IPluginProgressDialog
    {
        public bool Closed { get; private set; }
        public bool FinishWhenReady { get; set; }
        public bool SuccessAfterDelay { get; set; }
        private readonly System.Diagnostics.Stopwatch _clock = new();
        public List<PluginProgressState> Updates { get; } = [];
        public bool FinishRequested => (FinishWhenReady || SuccessAfterDelay && _clock.ElapsedMilliseconds >= 1400)
            && Updates.LastOrDefault()?.CanFinish == true;
        public void Report(PluginProgressState state)
        {
            if (SuccessAfterDelay && state.CanFinish && !_clock.IsRunning) _clock.Start();
            Updates.Add(state);
        }
        public ValueTask DisposeAsync() { Closed = true; return ValueTask.CompletedTask; }
    }
}
