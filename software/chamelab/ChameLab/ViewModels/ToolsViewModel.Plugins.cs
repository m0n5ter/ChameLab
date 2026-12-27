using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using ChameLab.Localization;
using ChameLab.Controls;
using ChameLab.Models;
using ChameLab.Plugins;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

public sealed partial class ToolsViewModel
{
    private readonly PluginManager _plugins = PluginManager.Shared;
    private CancellationTokenSource? _pluginCts;
    private Task _pluginRun = Task.CompletedTask;
    private CancellationTokenSource? _pluginImportCts;
    private Task _pluginImportTask = Task.CompletedTask;
    private string _pluginImportUrl = "";
    private IReadOnlyList<PluginInfo> _installedPlugins = [];
    private IObservable<bool>? _pluginIdle;
    private PluginRunState _pluginRunState;
    private readonly DispatcherTimer _pluginOutputTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private PluginOutputWriter? _pendingPluginOutput;
    private bool _pluginOutputComplete;

    public bool IsPlugin => _tool == SniffTool.Plugin;
    public PluginDialogsViewModel PluginDialogs { get; } = new();
    public CardsViewModel? CardWriter { get; init; }

    private async Task OpenRequestedWriterAsync()
    {
        if (PluginDialogs.TakeWriteCardRequest() is { } id && CardWriter is { } writer)
            await writer.OpenWriteDialogAsync(id);
    }

    private async Task FinishPluginRunAsync()
    {
        await _pluginRun;
        await OpenRequestedWriterAsync();
    }
    public PluginEditorViewModel PluginEditor { get; private set; } = null!;
    public ObservableCollection<ToolTileViewModel> ToolTiles { get; } = [];
    public ObservableCollection<PluginInputValue> PluginInputs { get; } = [];
    private readonly Dictionary<string, PluginInputValue[]> _actionInputs = new(StringComparer.Ordinal);
    public bool HasPluginInputs => PluginInputs.Count > 0;
    public IReadOnlyList<PluginAction> PluginActions => SelectedPlugin?.Manifest.Actions ?? [];
    public bool HasPluginActions => PluginActions.Count > 0;
    public bool IsCardParserPlugin => SelectedPlugin?.Manifest.CardParser is not null;
    public bool HasMultiplePluginActions => PluginActions.Count > 1;
    public string PluginDescription => SelectedPlugin?.Manifest.Description ?? "";
    public bool HasPluginDescription => PluginDescription.Length > 0;
    public string PluginIdentity => SelectedPlugin?.Manifest.Id ?? "";
    public string PluginVersion => SelectedPlugin?.Manifest.Version ?? "";
    public bool PluginNeedsReview => SelectedPlugin is { Enabled: false };
    public string PluginRunStatus => IsPluginRunning ? Strings.Tools_PluginRunning : PluginNeedsReview ? Strings.Tools_PluginReview
        : _pluginRunState switch
        {
            PluginRunState.Succeeded => Strings.Tools_PluginCompleted,
            PluginRunState.Failed => Strings.Tools_PluginFailed,
            PluginRunState.Canceled => Strings.Tools_PluginCanceled,
            _ => Strings.Tools_PluginReady,
        };
    public bool PluginRunFailed => _pluginRunState == PluginRunState.Failed;
    public bool PluginRunSucceeded => _pluginRunState == PluginRunState.Succeeded;
    public string PluginActionDescription => SelectedPluginAction?.Description ?? "";
    public bool HasPluginActionDescription => PluginActionDescription.Length > 0;
    public bool HasPluginOutput => !string.IsNullOrWhiteSpace(PluginOutput);
    public bool PluginOutputWrap
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(PluginOutputWrapping));
        }
    } = true;
    public Avalonia.Media.TextWrapping PluginOutputWrapping => PluginOutputWrap ? Avalonia.Media.TextWrapping.Wrap : Avalonia.Media.TextWrapping.NoWrap;
    public Avalonia.Media.IImage? SelectedPluginIcon => ToolTiles.FirstOrDefault(t => t.Plugin?.Manifest.Id == SelectedPlugin?.Manifest.Id)?.Image;
    public bool HasSelectedPluginIcon => SelectedPluginIcon is not null;
    public string PluginDetails => SelectedPlugin is { } plugin
        ? $"{plugin.Manifest.Id} {plugin.Manifest.Version}\n{plugin.Manifest.Description}"
        : "";
    public string PluginPermissionBreadcrumbs => SelectedPlugin is { } plugin ? string.Join(" / ", plugin.Manifest.Permissions) : "";
    public bool HasPluginPermissions => SelectedPlugin?.Manifest.Permissions.Length > 0;
    public bool HasSelectedPlugin => SelectedPlugin is not null;
    public bool CanEnablePlugin => SelectedPlugin is { Enabled: false } && PluginTrusted;
    public bool CanDisablePlugin => SelectedPlugin is { Enabled: true };
    public bool CanRunPlugin => SelectedPlugin is { Enabled: true } && SelectedPluginAction is not null;

    public PluginInfo? SelectedPlugin
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            PluginTrusted = false;
            PluginDetailsExpanded = value is { Enabled: false };
            ResetPluginOutput();
            SetPluginRunState(PluginRunState.Idle);
            // The picker must receive the new items before we select one of them.
            _actionInputs.Clear();
            this.RaisePropertyChanged(nameof(PluginActions));
            this.RaisePropertyChanged(nameof(HasPluginActions));
            this.RaisePropertyChanged(nameof(IsCardParserPlugin));
            SelectedPluginAction = value?.Manifest.Actions.FirstOrDefault();
            this.RaisePropertyChanged(nameof(HasMultiplePluginActions));
            this.RaisePropertyChanged(nameof(PluginDescription));
            this.RaisePropertyChanged(nameof(HasPluginDescription));
            this.RaisePropertyChanged(nameof(PluginIdentity));
            this.RaisePropertyChanged(nameof(PluginVersion));
            this.RaisePropertyChanged(nameof(PluginNeedsReview));
            this.RaisePropertyChanged(nameof(PluginRunStatus));
            this.RaisePropertyChanged(nameof(SelectedPluginIcon));
            this.RaisePropertyChanged(nameof(HasSelectedPluginIcon));
            this.RaisePropertyChanged(nameof(CurrentToolTitle));
            this.RaisePropertyChanged(nameof(PluginDetails));
            this.RaisePropertyChanged(nameof(PluginPermissionBreadcrumbs));
            this.RaisePropertyChanged(nameof(HasPluginPermissions));
            this.RaisePropertyChanged(nameof(HasSelectedPlugin));
            this.RaisePropertyChanged(nameof(CanEnablePlugin));
            this.RaisePropertyChanged(nameof(CanDisablePlugin));
            this.RaisePropertyChanged(nameof(CanRunPlugin));
            this.RaisePropertyChanged(nameof(PluginActionDescription));
            this.RaisePropertyChanged(nameof(HasPluginActionDescription));
        }
    }

    public PluginAction? SelectedPluginAction
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            PluginInputs.Clear();
            if (value is not null)
            {
                if (!_actionInputs.TryGetValue(value.Id, out var inputs))
                {
                    inputs = value.Inputs.Select(input => new PluginInputValue(input)).ToArray();
                    _actionInputs.Add(value.Id, inputs);
                }
                foreach (var input in inputs) PluginInputs.Add(input);
            }
            this.RaisePropertyChanged(nameof(HasPluginInputs));
            this.RaisePropertyChanged(nameof(CanRunPlugin));
            this.RaisePropertyChanged(nameof(PluginActionDescription));
            this.RaisePropertyChanged(nameof(HasPluginActionDescription));
        }
    }

    public bool PluginTrusted
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanEnablePlugin));
        }
    }

    public bool PluginDetailsExpanded
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string PluginOutput
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasPluginOutput));
        }
    } = "";

    public bool IsPluginRunning
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasActivity));
            this.RaisePropertyChanged(nameof(PluginRunStatus));
        }
    }

    public ICommand ImportPluginCommand { get; private set; } = null!;
    public ICommand ImportPluginUrlCommand { get; private set; } = null!;
    public ICommand CreatePluginCommand { get; private set; } = null!;
    public ICommand EditPluginCommand { get; private set; } = null!;
    public ICommand UpdatePluginCommand { get; private set; } = null!;
    public ICommand EnablePluginCommand { get; private set; } = null!;
    public ICommand DisablePluginCommand { get; private set; } = null!;
    public ICommand RemovePluginCommand { get; private set; } = null!;
    public ICommand RunPluginCommand { get; private set; } = null!;
    public ICommand CancelPluginCommand { get; private set; } = null!;
    public ICommand ClearPluginOutputCommand { get; private set; } = null!;

    private void InitPlugins()
    {
        PluginDialogs.Library = _cards;
        var idle = this.WhenAnyValue(x => x.IsBusy, x => x.IsPluginRunning, (busy, running) => !busy && !running);
        _pluginIdle = idle;
        _pluginOutputTimer.Tick += (_, _) => PublishPluginOutput();
        PluginEditor = new((package, fingerprint) =>
        {
            _plugins.SaveEdited(package, fingerprint);
            RefreshPlugins(package.Manifest.Id);
            Tool = SniffTool.Plugin;
        });
        CreatePluginCommand = ReactiveCommand.Create(() => PluginEditor.Open(
            PluginPackage.Create("local.tool." + Guid.NewGuid().ToString("N"), Strings.Tools_NewTool), isNew: true), idle);
        EditPluginCommand = ReactiveCommand.Create(() =>
        {
            try
            {
                if (SelectedPlugin is { } plugin) PluginEditor.Open(_plugins.GetPackage(plugin.Manifest.Id));
            }
            catch (Exception ex) { ReportError(ex.Message); }
        }, this.WhenAnyValue(x => x.HasSelectedPlugin, x => x.IsBusy, x => x.IsPluginRunning, (has, busy, running) => has && !busy && !running));
        ImportPluginCommand = ReactiveCommand.CreateFromTask(() => ImportToolAsync(false), idle);
        ImportPluginUrlCommand = ReactiveCommand.CreateFromTask(() => _pluginImportTask = ImportToolUrlAsync(), idle);
        UpdatePluginCommand = ReactiveCommand.CreateFromTask(() => ImportToolAsync(true),
            this.WhenAnyValue(x => x.HasSelectedPlugin, x => x.IsBusy, x => x.IsPluginRunning, (has, busy, running) => has && !busy && !running));
        EnablePluginCommand = ReactiveCommand.CreateFromTask(() => RunAsync(() =>
        {
            if (SelectedPlugin is { } plugin && PluginTrusted)
                _plugins.Enable(plugin.Manifest.Id, plugin.Sha256, plugin.Manifest.Permissions);
            RefreshPlugins();
            return Task.CompletedTask;
        }), this.WhenAnyValue(x => x.CanEnablePlugin, x => x.IsBusy, x => x.IsPluginRunning, (can, busy, running) => can && !busy && !running));
        DisablePluginCommand = ReactiveCommand.CreateFromTask(() => ChangePluginAsync(id => _plugins.Disable(id)),
            this.WhenAnyValue(x => x.CanDisablePlugin, x => x.IsBusy, x => x.IsPluginRunning, (can, busy, running) => can && !busy && !running));
        RemovePluginCommand = ReactiveCommand.CreateFromTask(() => DeleteInstalledToolAsync(SelectedPlugin?.Manifest.Id),
            this.WhenAnyValue(x => x.HasSelectedPlugin, x => x.IsBusy, x => x.IsPluginRunning, (has, busy, running) => has && !busy && !running));
        RunPluginCommand = ReactiveCommand.CreateFromTask(StartPluginAsync,
            this.WhenAnyValue(x => x.CanRunPlugin, x => x.IsBusy, x => x.IsPluginRunning, (can, busy, running) => can && !busy && !running));
        CancelPluginCommand = ReactiveCommand.Create(() => _pluginCts?.Cancel(), this.WhenAnyValue(x => x.IsPluginRunning));
        ClearPluginOutputCommand = ReactiveCommand.Create(() => { ResetPluginOutput(); SetPluginRunState(PluginRunState.Idle); },
            this.WhenAnyValue(x => x.HasPluginOutput, x => x.IsPluginRunning, (has, running) => has && !running));
    }

    private Task ImportToolAsync(bool update) => RunAsync(async () =>
    {
        var id = update ? SelectedPlugin?.Manifest.Id : null;
        if (update && id is null) return;
        if (await StorageService.OpenLimitedAsync(update ? Strings.Tools_UpdateTool : Strings.Tools_AddTool,
            PluginPackage.MaxArchiveBytes, "zip") is not { } file) return;
        var package = PluginPackage.ReadZip(file.Data);
        InstallTool(package, id);
    });

    private Task ImportToolUrlAsync() => RunAsync(async () =>
    {
        using var cts = new CancellationTokenSource();
        _pluginImportCts = cts;
        try
        {
            var answer = await PluginDialogs.ShowAsync(new(PluginDialogKind.Input, Strings.Tools_Tools,
                Strings.Tools_ImportUrl, Strings.Tools_ImportUrlHint)
            {
                DefaultValue = _pluginImportUrl,
                AcceptLabel = Strings.Tools_DownloadInstall,
            }, cts.Token);
            if (!answer.Accepted) return;
            _pluginImportUrl = answer.Value?.Trim() ?? "";
            PluginPackage package;
            await using (var progress = await PluginDialogs.OpenProgressAsync(new(Strings.Tools_Tools,
                Strings.Tools_ImportUrl, Strings.Tools_DownloadingTool), cts.Cancel, cts.Token))
            {
                var report = new Progress<double?>(fraction => progress.Report(new(Strings.Tools_DownloadingTool, fraction)));
                package = await PluginPackageDownload.DownloadAsync(_pluginImportUrl, report, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
            }
            cts.Token.ThrowIfCancellationRequested();
            InstallTool(package);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested || ex is PluginDialogCancelledException) { }
        finally { _pluginImportCts = null; }
    });

    private void InstallTool(PluginPackage package, string? id = null)
    {
        if (id is not null && package.Manifest.Id != id)
            throw new InvalidOperationException(Strings.Tools_UpdateToolMismatch);
        _plugins.Install(package);
        RefreshPlugins(package.Manifest.Id);
        Tool = SniffTool.Plugin;
    }

    private void OpenPlugin(string id)
    {
        try
        {
            SelectedPlugin = _plugins.Get(id);
            Tool = SniffTool.Plugin;
        }
        catch (Exception ex) { ReportError(ex.Message); }
    }

    private void RefreshPlugins() => RefreshPlugins(SelectedPlugin?.Manifest.Id);

    private void RefreshPlugins(string? id)
    {
        try
        {
            var plugins = _plugins.List();
            _installedPlugins = plugins;
            RebuildToolTiles();
            SelectedPlugin = plugins.FirstOrDefault(p => p.Manifest.Id == id);
            if (IsPlugin && SelectedPlugin is null) Tool = SniffTool.None;
        }
        catch (Exception ex)
        {
            _installedPlugins = [];
            RebuildToolTiles();
            SelectedPlugin = null;
            if (IsPlugin) Tool = SniffTool.None;
            ReportError(ex.Message);
        }
    }

    private void RebuildToolTiles()
    {
        var oldTiles = ToolTiles.ToArray();
        ToolTiles.Clear();
        ToolTiles.Add(new(Strings.Tools_SniffHF, Strings.Tools_1356MHzISO14443A, "sniff", OpenHfCommand,
            blue: true, hint: Strings.Tools_AnswerAReaderAsACard));
        ToolTiles.Add(new(Strings.Tools_SniffLF, Strings.Tools_125KHzRawSignal, "sniff", OpenLfCommand,
            amber: true, hint: Strings.Tools_RecordTheRawSignalAtThe));
        if (IsConnected)
        {
            ToolTiles.Add(new(Strings.Tools_Gen4Title, Strings.Tools_Gen4Hint, "card", OpenGen4Command, blue: true));
            ToolTiles.Add(new(Strings.Tools_T55xxPassword, Strings.Tools_T55xxDictionaryHint, "key", OpenT55xxCommand, amber: true));
            ToolTiles.Add(new(Strings.Tools_Pcf7931Title, Strings.Tools_Pcf7931Hint, "dump", OpenPcf7931Command, amber: true));
        }
        ToolTiles.Add(new(Strings.Tools_Console, Strings.Tools_ConsoleHint, "console", OpenConsoleCommand));
        ToolTiles.Add(new(Strings.Compare_Title, Strings.Compare_TileHint, "compare", OpenCompareCommand,
            blue: true, hint: Strings.Compare_Hint));
        foreach (var plugin in _installedPlugins)
        {
            var id = plugin.Manifest.Id;
            ToolTiles.Add(new(plugin.Manifest.Name, plugin.Manifest.Description,
                "tools", ReactiveCommand.Create(() => OpenPlugin(id), _pluginIdle), plugin: plugin));
        }
        this.RaisePropertyChanged(nameof(SelectedPluginIcon));
        this.RaisePropertyChanged(nameof(HasSelectedPluginIcon));
        foreach (var tile in oldTiles) tile.Dispose();
    }

    private Task ChangePluginAsync(Action<string> change) => RunAsync(() =>
    {
        if (SelectedPlugin is { } plugin) change(plugin.Manifest.Id);
        RefreshPlugins();
        return Task.CompletedTask;
    });

    private Task DeleteInstalledToolAsync(string? id) => RunAsync(async () =>
    {
        if (id is null) return;
        var tool = _plugins.Get(id);
        PluginDialogResult answer;
        try
        {
            answer = await PluginDialogs.ShowAsync(new(PluginDialogKind.Confirm, tool.Manifest.Name,
                Strings.Tools_DeleteTool, string.Format(CultureInfo.CurrentCulture, Strings.Tools_DeleteToolConfirm, tool.Manifest.Name))
            {
                AcceptLabel = Strings.Common_Delete,
                IsDestructive = true,
            }, CancellationToken.None);
        }
        catch (PluginDialogCancelledException) { return; }
        if (!answer.Accepted) return;
        _plugins.Remove(id);
        RefreshPlugins();
    });

    private Task StartPluginAsync()
    {
        if (IsPluginRunning || SelectedPlugin is not { } plugin || SelectedPluginAction is not { } action) return Task.CompletedTask;
        // Capture the form before executing on a worker or yielding to the browser event loop.
        string json;
        try
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var input in PluginInputs) input.Write(writer);
                writer.WriteEndObject();
            }
            json = Encoding.UTF8.GetString(stream.ToArray());
            action.ParseArguments(json);
        }
        catch (Exception ex) { ReportError(ex.Message); return Task.CompletedTask; }
        _pluginRun = RunAwakeAsync(async () =>
        {
            using var cts = new CancellationTokenSource();
            _pluginCts = cts;
            IsPluginRunning = true;
            SetPluginRunState(PluginRunState.Idle);
            using var output = new PluginOutputWriter();
            _pendingPluginOutput = output;
            _pluginOutputComplete = false;
            if (!_pluginOutputTimer.IsEnabled) _pluginOutputTimer.Start();
            var state = PluginRunState.Succeeded;
            try
            {
                var host = PluginHost.Application(() => _device.Client?.Connection, output) with
                {
                    Dialogs = PluginDialogs, PreserveDeviceStateSubscription = true,
                };
                var result = await Task.Run(() => _plugins.RunAsync(plugin.Manifest.Id, action.Id, json, host, ct: cts.Token));
                if (result != "null") output.WriteLine(FormatPluginResult(result));
            }
            catch (OperationCanceledException ex) when (cts.IsCancellationRequested || ex is PluginDialogCancelledException)
            {
                PluginDialogs.CompleteInvocation(false);
                state = PluginRunState.Canceled;
            }
            catch (Exception ex)
            {
                PluginDialogs.CompleteInvocation(false);
                state = PluginRunState.Failed;
                output.WriteLine(ex.Message);
                DiagnosticLog.Record("Plugin action failed", ex);
            }
            finally
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ReferenceEquals(_pendingPluginOutput, output)) _pluginOutputComplete = true;
                    _pluginCts = null;
                    SetPluginRunState(state);
                    IsPluginRunning = false;
                    ApplyPluginPreferences();
                });
            }
        });
        return FinishPluginRunAsync();
    }

    private void PublishPluginOutput()
    {
        if (_pendingPluginOutput is not { } output) return;
        var text = output.GetText();
        // Keep the previous output visible until the new run has output or finishes.
        if (_pluginOutputComplete || !string.IsNullOrWhiteSpace(text)) PluginOutput = text;
        if (!_pluginOutputComplete) return;
        _pendingPluginOutput = null;
        _pluginOutputTimer.Stop();
    }

    private void ResetPluginOutput()
    {
        _pluginOutputTimer.Stop();
        _pendingPluginOutput = null;
        PluginOutput = "";
    }

    private void SetPluginRunState(PluginRunState state)
    {
        _pluginRunState = state;
        this.RaisePropertyChanged(nameof(PluginRunStatus));
        this.RaisePropertyChanged(nameof(PluginRunFailed));
        this.RaisePropertyChanged(nameof(PluginRunSucceeded));
    }

    private static string FormatPluginResult(string result)
    {
        using var document = JsonDocument.Parse(result);
        if (document.RootElement.ValueKind == JsonValueKind.String) return document.RootElement.GetString() ?? "";
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true })) document.RootElement.WriteTo(writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private enum PluginRunState { Idle, Succeeded, Failed, Canceled }

    // Language changes rebuild the shell. Apply them only after plugin cleanup has completed.
    private static void ApplyPluginPreferences()
    {
        AppearanceService.ApplyTheme(AppearanceService.LoadTheme(), persist: false);
        LocalizationService.Apply(LocalizationService.LoadLanguage());
    }

    private sealed class PluginOutputWriter : TextWriter
    {
        private readonly StringBuilder _text = new();
        private string? _snapshot;
        public override Encoding Encoding => Encoding.UTF8;

        public string GetText()
        {
            lock (_text) return _snapshot ??= _text.ToString();
        }

        public override void WriteLine(string? value)
        {
            lock (_text)
            {
                _text.AppendLine(value);
                _snapshot = null;
            }
        }
    }
}

public sealed class PluginInputValue : ViewModelBase
{
    public PluginInputValue(PluginInput input)
    {
        Input = input;
        if (input.Type == "bytes")
        {
            var bytes = input.Default.ValueKind == JsonValueKind.Undefined ? [] : PluginInput.ReadBytes(input.Default);
            if (IsHexBox) HexValue = Hex.Spaced(bytes);
            else
            {
                Dump = new HexBuffer([bytes], input.ByteLength ?? input.MaxBytes)
                {
                    VariableRowLength = input.ByteLength is null,
                    RowLabel = _ => "0000",
                };
            }
        }
        else if (input.Default.ValueKind != JsonValueKind.Undefined)
        {
            switch (input.Type)
            {
                case "boolean": BooleanValue = input.Default.GetBoolean(); break;
                case "choice": ChoiceValue = input.Default.GetString(); break;
                case "string": TextValue = input.Default.GetString()!; break;
                case "integer": TextValue = input.Default.GetInt64().ToString(CultureInfo.CurrentCulture); break;
                case "number": TextValue = input.Default.GetDouble().ToString("R", CultureInfo.CurrentCulture); break;
            }
        }
    }

    public PluginInput Input { get; }
    public string Label => Input.Label + (Input.Required ? " *" : "");
    public bool IsBoolean => Input.Type == "boolean";
    public bool IsHexBox => Input.Type == "bytes" && Input.ByteLength is <= 32 and > 0;
    public bool IsHexDump => Input.Type == "bytes" && !IsHexBox;
    public bool IsChoice => Input.Type == "choice";
    public bool IsText => !IsBoolean && Input.Type is not ("bytes" or "choice");
    public PluginDialogOption[] Choices => Input.Choices;
    public string Presentation => Input.Presentation;
    public string? ByteLengths => Input.ByteLength?.ToString(CultureInfo.InvariantCulture);
    public HexBuffer? Dump { get; }
    public string TextValue { get; set; } = "";
    public string? ChoiceValue { get; set; }
    public string HexValue { get; set; } = "";
    public bool BooleanValue { get; set; }

    internal void Write(Utf8JsonWriter writer)
    {
        if (IsBoolean) { writer.WriteBoolean(Input.Name, BooleanValue); return; }
        if (Input.Type == "bytes")
        {
            var bytes = IsHexDump ? Dump!.Rows.SelectMany(r => r).ToArray() : Hex.Parse(HexValue);
            if (bytes.Length == 0 && CanOmit) return;
            writer.WriteString(Input.Name, Convert.ToHexString(bytes));
            return;
        }
        if (IsChoice)
        {
            if (ChoiceValue is null && CanOmit) return;
            writer.WriteString(Input.Name, ChoiceValue ?? "");
            return;
        }
        if (TextValue.Length == 0 && CanOmit) return;
        if (Input.Type == "string") writer.WriteString(Input.Name, TextValue);
        else if (Input.Type == "integer" &&
            (long.TryParse(TextValue, NumberStyles.Integer, CultureInfo.CurrentCulture, out var integer) ||
             long.TryParse(TextValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer)))
            writer.WriteNumber(Input.Name, integer);
        else if (Input.Type == "number" &&
            (double.TryParse(TextValue, NumberStyles.Float, CultureInfo.CurrentCulture, out var number) ||
             double.TryParse(TextValue, NumberStyles.Float, CultureInfo.InvariantCulture, out number)) && double.IsFinite(number))
            writer.WriteNumber(Input.Name, number);
        else throw new ArgumentException($"Invalid {Input.Type} value for plugin input {Input.Label}.");
    }

    private bool CanOmit => !Input.Required && Input.Default.ValueKind == JsonValueKind.Undefined;
}
