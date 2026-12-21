using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Localization;
using ChameLab.Plugins;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

public sealed class PluginEditorViewModel : ViewModelBase
{
    private readonly Action<PluginPackage, string?> _save;
    private PluginPackage? _original;
    private bool _isNew;
    private bool _syncingName;
    private string _toolName = "";
    private CancellationTokenSource? _manifestNameCts;
    private string? _invalidManifestText;

    public PluginEditorViewModel(Action<PluginPackage, string?> save)
    {
        _save = save;
        var idle = this.WhenAnyValue(x => x.IsWorking, working => !working);
        CloseCommand = ReactiveCommand.Create(RequestClose, idle);
        KeepEditingCommand = ReactiveCommand.Create(() => IsConfirmingDiscard = false);
        DiscardCommand = ReactiveCommand.Create(Close);
        ValidateCommand = ReactiveCommand.CreateFromTask(() => UsePackageAsync(_ => Task.CompletedTask), idle);
        SaveCommand = ReactiveCommand.CreateFromTask(() => UsePackageAsync(package =>
        {
            _save(package, _isNew ? null : _original!.Sha256);
            Close();
            return Task.CompletedTask;
        }), this.WhenAnyValue(x => x.IsWorking, x => x.CanSave, (working, canSave) => !working && canSave));
        ExportCommand = ReactiveCommand.CreateFromTask(() => UsePackageAsync(async package =>
        {
            await StorageService.SaveAsync(Strings.Common_Export, package.Manifest.Id + ".zip", package.ToArray(), "zip");
        }), idle);
    }

    public bool IsOpen
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanSave));
        }
    }
    public bool IsWorking { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string Status
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasStatus));
        }
    } = "";
    public bool HasStatus => Status.Length > 0;
    public bool HasError { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool HasChanges => Files.Any(file => file.IsModified);
    public bool IsNew => _isNew;
    public string ShortcutHint => OperatingSystem.IsMacOS() ? "Cmd+S / Cmd+Enter / Cmd+F" : "Ctrl+S / Ctrl+Enter / Ctrl+F";
    public bool CanSave => IsOpen && !IsConfirmingDiscard && (_isNew || HasChanges);
    public string DraftStatus => HasChanges ? Strings.Tools_EditorUnsaved : _isNew ? Strings.Tools_NewTool : Strings.Tools_EditorUnchanged;
    public bool IsConfirmingDiscard
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanSave));
        }
    }
    public string ToolName
    {
        get => _toolName;
        set
        {
            if (_toolName == value) return;
            this.RaiseAndSetIfChanged(ref _toolName, value);
            if (_syncingName || Files.FirstOrDefault(file => file.Path == "manifest.json") is not { } manifest) return;
            CancelManifestNameRefresh();
            if (manifest.Text == _invalidManifestText) return;
            try
            {
                if (JsonNode.Parse(manifest.Text) is not JsonObject json) return;
                json["name"] = value;
                _syncingName = true;
                manifest.Text = json.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                _invalidManifestText = null;
            }
            catch (JsonException) { _invalidManifestText = manifest.Text; /* Keep invalid text intact for correction. */ }
            finally { _syncingName = false; }
        }
    }
    public ObservableCollection<PluginSourceFileViewModel> Files { get; } = [];
    public PluginSourceFileViewModel? SelectedFile { get; set => this.RaiseAndSetIfChanged(ref field, value); }
    public ICommand CloseCommand { get; }
    public ICommand ValidateCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand KeepEditingCommand { get; }
    public ICommand DiscardCommand { get; }

    public void Open(PluginPackage package, bool isNew = false)
    {
        if (IsWorking) return;
        if (_original?.Sha256 == package.Sha256 && HasChanges)
        {
            IsOpen = true;
            this.RaisePropertyChanged(nameof(CanSave));
            return;
        }
        _original = package;
        _isNew = isNew;
        CancelManifestNameRefresh();
        _invalidManifestText = null;
        Files.Clear();
        foreach (var path in package.SourceFiles) Files.Add(new(path, package.ReadText(path), OnSourceChanged));
        SelectedFile = Files.First(file => file.Path == package.Manifest.EntryPoint);
        this.RaiseAndSetIfChanged(ref _toolName, package.Manifest.Name, nameof(ToolName));
        IsConfirmingDiscard = false;
        ClearStatus();
        IsOpen = true;
        UpdateDraftStatus();
        this.RaisePropertyChanged(nameof(IsNew));
    }

    public void Suspend() => IsOpen = false;

    public void Close()
    {
        IsOpen = false;
        IsConfirmingDiscard = false;
        _original = null;
        CancelManifestNameRefresh();
        _invalidManifestText = null;
        SelectedFile = null;
        Files.Clear();
        UpdateDraftStatus();
    }

    private void RequestClose()
    {
        if (HasChanges) IsConfirmingDiscard = true;
        else Close();
    }

    private void OnSourceChanged(PluginSourceFileViewModel file)
    {
        ClearStatus();
        IsConfirmingDiscard = false;
        UpdateDraftStatus();
        if (_syncingName || file.Path != "manifest.json") return;
        RunAsyncOrSyncInTests(() => RefreshManifestNameAsync(file));
    }

    private void CancelManifestNameRefresh()
    {
        _manifestNameCts?.Cancel();
        _manifestNameCts?.Dispose();
        _manifestNameCts = null;
    }

    private async Task RefreshManifestNameAsync(PluginSourceFileViewModel file)
    {
        CancelManifestNameRefresh();
        var text = file.Text;
        if (text == _invalidManifestText) return;
        var cts = _manifestNameCts = new CancellationTokenSource();
        var ct = cts.Token;
        try
        {
            if (!IsHeadlessTest) await Task.Delay(250, ct);
            var (valid, name) = await Task.Run(() => ReadManifestName(text), ct);
            if (ct.IsCancellationRequested || !Files.Contains(file) || file.Text != text) return;
            _invalidManifestText = valid ? null : text;
            if (name is not null) this.RaiseAndSetIfChanged(ref _toolName, name, nameof(ToolName));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_manifestNameCts, cts))
            {
                _manifestNameCts = null;
                cts.Dispose();
            }
        }
    }

    private static (bool Valid, string? Name) ReadManifestName(string text)
    {
        try
        {
            using var json = JsonDocument.Parse(text);
            return (true, json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                    ? name.GetString() ?? "" : null);
        }
        catch (JsonException) { return (false, null); }
    }

    private void UpdateDraftStatus()
    {
        this.RaisePropertyChanged(nameof(HasChanges));
        this.RaisePropertyChanged(nameof(CanSave));
        this.RaisePropertyChanged(nameof(DraftStatus));
    }

    private void ClearStatus()
    {
        Status = "";
        HasError = false;
    }

    private async Task UsePackageAsync(Func<PluginPackage, Task> use)
    {
        if (IsWorking || _original is not { } original) return;
        IsWorking = true;
        ClearStatus();
        try
        {
            var sources = Files.ToDictionary(file => file.Path, file => file.Text, StringComparer.Ordinal);
            var package = await Task.Run(() =>
            {
                var edited = original.WithSources(sources);
                if (!_isNew && edited.Manifest.Id != original.Manifest.Id)
                    throw new InvalidOperationException(Strings.Tools_EditorKeepId);
                edited.ValidateSources();
                return edited;
            });
            if (!IsOpen) return;
            await use(package);
            Status = Strings.Tools_EditorValid;
        }
        catch (Exception ex)
        {
            HasError = true;
            Status = ex.Message;
        }
        finally { IsWorking = false; }
    }
}

public sealed class PluginSourceFileViewModel(string path, string text, Action<PluginSourceFileViewModel> changed) : ViewModelBase
{
    public string Path { get; } = path;
    private readonly string _originalText = text;
    public bool IsModified => _text != _originalText;
    public string DisplayName => Path + (IsModified ? " *" : "");
    private string _text = text;
    public string Text
    {
        get => _text;
        set
        {
            if (_text == value) return;
            this.RaiseAndSetIfChanged(ref _text, value);
            this.RaisePropertyChanged(nameof(IsModified));
            this.RaisePropertyChanged(nameof(DisplayName));
            changed(this);
        }
    }
}
