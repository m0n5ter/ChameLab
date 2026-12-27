using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using ChameLab.Localization;
using ChameLab.Plugins;
using ChameLab.Protocol;
using ChameLab.Models;
using ChameLab.Services;
using ReactiveUI;
using System.Collections.Generic;
using System.ComponentModel;

namespace ChameLab.ViewModels;

/// <summary>The common plugin modal surface, shared by Tools actions and the embedded console.</summary>
public sealed class PluginDialogsViewModel : ViewModelBase, IPluginDialogs
{
    private string? _writeCardRequest;
    private bool _fileDialogOpen;

    public CardLibrary? Library { get; set; }

    public Task<PluginDumpFile?> OpenDumpAsync(string title, CancellationToken ct) =>
        DoFileDialogAsync<PluginDumpFile?>(async () =>
        {
            var picked = await StorageService.OpenLimitedAsync(title.Length > 0 ? title : Strings.Cards_ImportCardTitle,
                PluginDumpFile.MaxBytes, ct, CardFormats.ImportExtensions);
            return picked is { } file ? new(file.Name, file.Data) : null;
        }, ct);

    public Task<string?> SaveReportAsync(string title, string name, string extension, byte[] report, CancellationToken ct) =>
        DoFileDialogAsync(() => StorageService.SaveAsync(title.Length > 0 ? title : Strings.Common_Save,
            name, report, extension, ct), ct);

    private Task<T> DoFileDialogAsync<T>(Func<Task<T>> show, CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            EnsureDialogClosed();
            _fileDialogOpen = true;
            try { return await show(); }
            finally { _fileDialogOpen = false; }
        }).WaitAsync(ct);

    public Task RequestWriteCardAsync(string cardId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _writeCardRequest, cardId, null) is not null)
            throw new InvalidOperationException("Only one card writing dialog may be requested per invocation.");
        return Task.CompletedTask;
    }

    public void CompleteInvocation(bool succeeded)
    {
        if (!succeeded) Interlocked.Exchange(ref _writeCardRequest, null);
    }

    public string? TakeWriteCardRequest() => Interlocked.Exchange(ref _writeCardRequest, null);

    public PluginDialogViewModel? Active
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsOpen));
        }
    }
    public bool IsOpen => Active is not null;

    public async Task<PluginDialogResult> ShowAsync(PluginDialogRequest request, CancellationToken ct)
    {
        var dialog = await OpenAsync(() => new(this, request), ct);
        try { return await dialog.Answer.Task.WaitAsync(ct).ConfigureAwait(false); }
        finally { await CloseAsync(dialog); }
    }

    public async Task<IPluginProgressDialog> OpenProgressAsync(PluginProgressRequest request, Action cancel, CancellationToken ct)
    {
        var dialog = await OpenAsync(() => new(this, request, cancel), ct);
        dialog.RegisterCancellation(ct);
        return dialog;
    }

    private async Task<PluginDialogViewModel> OpenAsync(Func<PluginDialogViewModel> create, CancellationToken ct) => await Dispatcher.UIThread.InvokeAsync(() =>
    {
        ct.ThrowIfCancellationRequested();
        EnsureDialogClosed();
        // Picker rows can create Avalonia brushes that must belong to the UI thread.
        var dialog = create();
        Active = dialog;
        return dialog;
    });

    private void EnsureDialogClosed()
    {
        if (Active is not null || _fileDialogOpen)
            throw new InvalidOperationException("Close the current plugin dialog before opening another.");
    }

    internal async Task CloseAsync(PluginDialogViewModel dialog) => await Dispatcher.UIThread.InvokeAsync(() =>
    {
        dialog.Detach();
        if (ReferenceEquals(Active, dialog)) Active = null;
    });

    public void CancelActive()
    {
        if (Active is { } dialog) dialog.CancelInvocation();
    }
}

public sealed class PluginDialogViewModel : ViewModelBase, IPluginProgressDialog
{
    private readonly PluginDialogsViewModel _owner;
    private readonly PluginDialogRequest? _question;
    private readonly PluginProgressRequest? _progress;
    private Action? _cancel;
    private CancellationTokenRegistration _registration;
    private PluginProgressState _state = new();
    private int _finished;
    private int _finishedTrial;

    internal PluginDialogViewModel(PluginDialogsViewModel owner, PluginDialogRequest request)
    {
        _owner = owner;
        _question = request;
        if (request.Image is { } image) Image = PluginImageDecoder.Decode(image);
        PluginName = request.PluginName;
        Title = request.Title.Length > 0 ? request.Title : request.Kind switch
        {
            PluginDialogKind.Slot => Strings.Plugins_SelectSlot,
            PluginDialogKind.Confirm => Strings.Plugins_Confirm,
            PluginDialogKind.Input => Strings.Plugins_Input,
            PluginDialogKind.Choice => Strings.Plugins_Choose,
            PluginDialogKind.Card => Strings.Common_Card,
            PluginDialogKind.Dictionary => Strings.KeyRecovery_KeyDictionariesHeader,
            PluginDialogKind.CardFolder or PluginDialogKind.DictionaryFolder => Strings.Cards_Folder,
            _ => Strings.Plugins_Title,
        };
        foreach (var option in request.Options) Options.Add(option);
        SelectedChoice = (Options.FirstOrDefault(o => o.Value == request.DefaultValue) ?? Options.FirstOrDefault())?.Value;
        foreach (var card in request.Cards) Cards.Add(new(card));
        SelectedCard = Cards.FirstOrDefault(c => c.Id == request.DefaultValue);
        var step = FolderViewModel.IndentStepForMaxDepth(request.Folders.Count == 0 ? 0 : request.Folders.Max(FolderPath.Depth));
        foreach (var folder in request.Folders) Folders.Add(new(folder, FolderPath.Name(folder), Step: step));
        SelectedFolder = RootFolders.Concat(Folders).FirstOrDefault(f => f.Path == request.DefaultValue);
        foreach (var slot in request.Slots) Slots.Add(new(slot, request.Sense, owner.Library));
        foreach (var dictionary in request.Dictionaries)
        {
            var source = new DumpKeySourceViewModel(dictionary.Id, dictionary.Name, dictionary.KeyCount,
                dictionary.Id == request.DefaultValue, dictionary.Color, folder: dictionary.Folder);
            source.PropertyChanged += OnDictionaryChanged;
            Dictionaries.Add(source);
        }
        Value = request.DefaultValue;
        SelectSlotCommand = ReactiveCommand.Create<SlotTargetViewModel>(slot =>
            Answer.TrySetResult(new(true, slot.Index.ToString(CultureInfo.InvariantCulture))));
        AcceptCommand = ReactiveCommand.Create(Accept, this.WhenAnyValue(x => x.CanAccept));
        CancelCommand = ReactiveCommand.Create(() => Answer.TrySetResult(new(false)));
        FinishCommand = ReactiveCommand.Create(() => { });
    }

    internal PluginDialogViewModel(PluginDialogsViewModel owner, PluginProgressRequest request, Action cancel)
    {
        _owner = owner;
        _progress = request;
        _cancel = cancel;
        PluginName = request.PluginName;
        Title = request.Title.Length > 0 ? request.Title
            : request.NonceCollection ? Strings.Plugins_CollectNonces : Strings.Plugins_Progress;
        AcceptCommand = ReactiveCommand.Create(() => { });
        CancelCommand = ReactiveCommand.Create(() => _cancel?.Invoke());
        FinishCommand = ReactiveCommand.Create(() =>
        {
            if (IsCombinationTrial) Interlocked.Exchange(ref _finishedTrial, _state.TrialIndex);
            Interlocked.Exchange(ref _finished, 1);
            this.RaisePropertyChanged(nameof(CanFinish));
        }, this.WhenAnyValue(x => x.CanFinish));
    }

    internal TaskCompletionSource<PluginDialogResult> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string PluginName { get; }
    public string Title { get; }
    public string Message => _state.Message.Length > 0 ? _state.Message : _question?.Message
        ?? (_progress is { NonceCollection: true, Message.Length: 0 } ? Strings.Plugins_NonceInstructions : _progress?.Message) ?? "";
    public bool IsQuestion => _question is not null;
    public Avalonia.Media.Imaging.Bitmap? Image { get; }
    public bool IsMessage => _question?.Kind == PluginDialogKind.Message;
    public bool HasControls => !IsMessage && !IsCard;
    public bool IsInput => _question?.Kind == PluginDialogKind.Input;
    public bool IsChoice => _question?.Kind == PluginDialogKind.Choice;
    public bool IsSlot => _question?.Kind == PluginDialogKind.Slot;
    public bool IsCard => _question?.Kind == PluginDialogKind.Card;
    public VerticalAlignment DialogVerticalAlignment => IsCard ? VerticalAlignment.Stretch : VerticalAlignment.Center;
    public bool IsDictionary => _question?.Kind == PluginDialogKind.Dictionary;
    public bool AllowMultipleDictionaries => IsDictionary && _question?.AllowMultiple == true;
    public bool IsFolder => _question?.Kind is PluginDialogKind.CardFolder or PluginDialogKind.DictionaryFolder;
    public bool IsCardFolder => _question?.Kind == PluginDialogKind.CardFolder;
    public bool IsDictionaryFolder => _question?.Kind == PluginDialogKind.DictionaryFolder;
    public bool HasFolders => Folders.Count > 0;
    public bool ShowAccept => IsQuestion && !IsSlot;
    public string Presentation => _question?.Presentation ?? "dropdown";
    public bool IsProgress => _progress is not null;
    public bool IsNonceCollection => _progress?.NonceCollection == true;
    public bool IsCombinationTrial => _progress?.CombinationTrial == true;
    public bool HasFinishAction => IsNonceCollection || IsCombinationTrial;
    public bool CanAccept => IsQuestion && (!IsChoice || Options.Any(o => o.Value == SelectedChoice))
        && (!IsCard || SelectedCard is not null) && (!IsDictionary || Dictionaries.Any(d => d.IsSelected))
        && (!IsFolder || SelectedFolder is not null);
    public bool CanFinish => (IsNonceCollection || IsCombinationTrial) && _state.CanFinish && !FinishRequested;
    public bool FinishRequested => Volatile.Read(ref _finished) != 0;
    public int? FinishedTrialIndex => FinishRequested && IsCombinationTrial ? Volatile.Read(ref _finishedTrial) : null;
    public string FinishLabel => IsCombinationTrial ? Strings.Plugins_TrialSucceeded : Strings.Plugins_FinishCollection;
    public string TrialStatus => string.Format(CultureInfo.CurrentCulture, Strings.Plugins_TrialCombination, _state.TrialIndex, _state.TrialCount);
    public string TrialInstructions => _state.FieldActive ? Strings.Plugins_TrialRemove
        : !_state.CanFinish ? Strings.Common_WaitForOperation : Strings.Plugins_TrialWaiting;
    public bool IsIndeterminate => _state.Fraction is null;
    public double ProgressValue => (_state.Fraction ?? 0) * 100;
    public string NonceStatus => string.Format(CultureInfo.CurrentCulture, Strings.Plugins_NonceStatus, _state.Nonces, _state.ReadyGroups);
    public string TimeRemaining => string.Format(CultureInfo.CurrentCulture, Strings.Plugins_TimeRemaining, _state.SecondsRemaining);
    public string AcceptLabel => _question?.AcceptLabel ?? (_question?.Kind == PluginDialogKind.Slot ? Strings.Slots_Choose : Strings.Common_OK);
    public bool IsDestructive => _question?.IsDestructive == true;
    public ObservableCollection<PluginDialogOption> Options { get; } = [];
    public ObservableCollection<CardItemViewModel> Cards { get; } = [];
    public ObservableCollection<SlotTargetViewModel> Slots { get; } = [];
    public ObservableCollection<DumpKeySourceViewModel> Dictionaries { get; } = [];
    public IReadOnlyList<FolderOption> RootFolders { get; } = [new("", Strings.Cards_NoFolder)];
    public ObservableCollection<FolderOption> Folders { get; } = [];
    public FolderOption? SelectedFolder
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanAccept));
        }
    }
    public string DictionaryCountText => Loc.Plural(Strings.Plural_Keys, Dictionaries.Where(d => d.IsSelected).Sum(d => d.KeyCount));
    public ObservableCollection<PluginNonceRowViewModel> NonceGroups { get; } = [];
    public string Value { get; set; } = "";
    public string? SelectedChoice
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanAccept));
        }
    }
    public CardItemViewModel? SelectedCard
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanAccept));
            if (value is null || !ReferenceEquals(_owner.Active, this)) return;
            // Like the dump comparer, finish after the picker's selection event has returned.
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_owner.Active, this) && ReferenceEquals(SelectedCard, value))
                    Answer.TrySetResult(new(true, value.Id));
            });
        }
    }
    public ICommand? SelectSlotCommand { get; }
    public ICommand AcceptCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand FinishCommand { get; }

    private void Accept()
    {
        if (AllowMultipleDictionaries)
        {
            Answer.TrySetResult(new(true) { Values = Dictionaries.Where(d => d.IsSelected).Select(d => d.Id).ToArray() });
            return;
        }
        var value = IsChoice ? SelectedChoice : IsCard ? SelectedCard?.Id : IsFolder ? SelectedFolder?.Path
            : IsDictionary ? Dictionaries.FirstOrDefault(d => d.IsSelected)?.Id : Value;
        Answer.TrySetResult(new(true, value));
    }

    public void Report(PluginProgressState state) => Dispatcher.UIThread.Post(() => ApplyState(state));

    public async Task ReportAsync(PluginProgressState state) =>
        await Dispatcher.UIThread.InvokeAsync(() => ApplyState(state));

    private void ApplyState(PluginProgressState state)
    {
        if (!ReferenceEquals(_owner.Active, this)) return;
        if (!_state.Groups.SequenceEqual(state.Groups))
        {
            NonceGroups.Clear();
            foreach (var group in state.Groups) NonceGroups.Add(new(group));
        }
        _state = state;
        this.RaisePropertyChanged(nameof(Message));
        this.RaisePropertyChanged(nameof(CanFinish));
        this.RaisePropertyChanged(nameof(IsIndeterminate));
        this.RaisePropertyChanged(nameof(ProgressValue));
        this.RaisePropertyChanged(nameof(NonceStatus));
        this.RaisePropertyChanged(nameof(TimeRemaining));
        this.RaisePropertyChanged(nameof(TrialStatus));
        this.RaisePropertyChanged(nameof(TrialInstructions));
    }

    internal void RegisterCancellation(CancellationToken ct) => _registration = ct.Register(() =>
        Dispatcher.UIThread.Post(() => { if (ReferenceEquals(_owner.Active, this)) _ = _owner.CloseAsync(this); }));

    internal void CancelInvocation()
    {
        if (IsProgress) _cancel?.Invoke();
        else Answer.TrySetException(new PluginDialogCancelledException());
    }

    private void OnDictionaryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DumpKeySourceViewModel.IsSelected)) return;
        this.RaisePropertyChanged(nameof(CanAccept));
        this.RaisePropertyChanged(nameof(DictionaryCountText));
    }

    internal void Detach()
    {
        Image?.Dispose();
        _cancel = null;
        foreach (var dictionary in Dictionaries) dictionary.PropertyChanged -= OnDictionaryChanged;
    }

    public async ValueTask DisposeAsync()
    {
        _registration.Dispose();
        await _owner.CloseAsync(this);
    }
}

public sealed class PluginNonceRowViewModel(Mfkey32NonceGroup group)
{
    public string Label => $"{string.Format(CultureInfo.CurrentCulture, Strings.Common_SectorN, group.Sector)} / {Strings.Common_Block} {group.Block} / {(group.KeyType == MfKeyType.A ? Strings.Common_KeyA : Strings.Common_KeyB)}";
    public string Count => string.Format(CultureInfo.CurrentCulture, Strings.Plugins_DistinctNonces, group.DistinctCount);
    public bool IsReady => group.IsReady;
}
