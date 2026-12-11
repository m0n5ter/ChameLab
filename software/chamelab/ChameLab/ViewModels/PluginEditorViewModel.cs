using System;
using System.Collections.ObjectModel;
using System.Linq;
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

    public PluginEditorViewModel(Action<PluginPackage, string?> save)
    {
        _save = save;
        var idle = this.WhenAnyValue(x => x.IsWorking, working => !working);
        CloseCommand = ReactiveCommand.Create(Close, idle);
        ValidateCommand = ReactiveCommand.CreateFromTask(() => UsePackageAsync(_ => Task.CompletedTask), idle);
        SaveCommand = ReactiveCommand.CreateFromTask(() => UsePackageAsync(package =>
        {
            _save(package, _isNew ? null : _original!.Sha256);
            Close();
            return Task.CompletedTask;
        }), idle);
        ExportCommand = ReactiveCommand.CreateFromTask(() => UsePackageAsync(async package =>
        {
            await StorageService.SaveAsync(Strings.Common_Export, package.Manifest.Id + ".zip", package.ToArray(), "zip");
        }), idle);
    }

    public bool IsOpen { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool IsWorking { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string Status { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public bool HasError { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public ObservableCollection<PluginSourceFileViewModel> Files { get; } = new();
    public PluginSourceFileViewModel? SelectedFile { get; set => this.RaiseAndSetIfChanged(ref field, value); }
    public ICommand CloseCommand { get; }
    public ICommand ValidateCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand ExportCommand { get; }

    public void Open(PluginPackage package, bool isNew = false)
    {
        if (IsWorking) return;
        _original = package;
        _isNew = isNew;
        Files.Clear();
        foreach (var path in package.SourceFiles) Files.Add(new(path, package.ReadText(path), ClearStatus));
        SelectedFile = Files.First(file => file.Path == package.Manifest.EntryPoint);
        ClearStatus();
        IsOpen = true;
    }

    public void Close() => IsOpen = false;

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

public sealed class PluginSourceFileViewModel(string path, string text, Action changed) : ViewModelBase
{
    public string Path { get; } = path;
    private string _text = text;
    public string Text
    {
        get => _text;
        set
        {
            if (_text == value) return;
            this.RaiseAndSetIfChanged(ref _text, value);
            changed();
        }
    }
}
