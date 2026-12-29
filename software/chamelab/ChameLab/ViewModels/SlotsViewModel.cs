using System;
using System.Collections;
using System.Windows.Input;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using Avalonia.Threading;
using ChameLab.Behaviors;
using ChameLab.Models;
using ChameLab.Services;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>
/// The device's eight emulation slots, laid out like the Cards page: the list of slots on the
/// left and an editor for the open one on the right (the saved card and LED color of
/// each frequency plus the automatically saved HF emulator settings). Opening a slot makes
/// it the active one, since the firmware reads and writes only the active slot. Dropping a slot
/// onto another swaps what the two hold.
/// </summary>
public sealed class SlotsViewModel : PageViewModelBase, IReorderableList, IDropOntoList
{
    private readonly DeviceService _device;
    private readonly CardLibrary _cards;
    private readonly DictionaryLibrary _dictionaries;
    private readonly Func<string>? _saveFolder;
    private DispatcherTimer? _captureTimer;
    private CancellationTokenSource? _capturePoll;
    private bool _capturePageActive;
    private SlotEditorViewModel? _loadingEditor;
    private SlotItemViewModel? _selected;
    private SlotEditorViewModel? _editor;
    private bool _isConnected;
    private bool _rebuilding;
    private bool _isSinglePane;
    private bool _autoOpened;
    private string? _progressText;
    private int? _requestedSlot;
    private bool _openActiveOnLoad;
    private bool _keepListOpen;
    private Task _editorTransition = Task.CompletedTask;
    private int _selectionVersion;
    private bool _switchingEditor;
    private bool _reloadQueued;

    /// <summary>Open this slot after the next page activation has loaded its rows.</summary>
    public void RequestOpenSlot(int index)
    {
        _requestedSlot = index;
        _keepListOpen = false;
    }

    /// <summary>Start on the list in single-pane mode, or open the active slot beside it.</summary>
    internal void RequestOpenActiveSlot()
    {
        if (_requestedSlot is not null) return;
        _keepListOpen = false;
        _openActiveOnLoad = !_isSinglePane;
        if (_isSinglePane) SetSelected(null);
    }

    // Page margins 56 + list 280 + gap 18 + details 420 (see SlotsView).
    public override double MinContentWidth => 774;

    public SlotsViewModel(DeviceService device, CardLibrary cards, DictionaryLibrary? dictionaries = null,
        Func<string>? saveFolder = null) : base(() => Strings.Nav_Slots, "slots")
    {
        _device = device;
        _cards = cards;
        _dictionaries = dictionaries ?? AppServices.Dictionaries;
        _saveFolder = saveFolder;
        _isConnected = device.State == ConnectionState.Connected;

        CloseCommand = ReactiveCommand.Create(() =>
        {
            _requestedSlot = null;
            _openActiveOnLoad = false;
            _keepListOpen = true;
            SetSelected(null);
            OnContentClosed();
        });
        AskRemoveCardCommand = ReactiveCommand.Create<SlotCardViewModel>(AskRemoveCard);
        ConfirmRemoveCardCommand = ReactiveCommand.Create(ConfirmRemoveCard);
        CancelRemoveCardCommand = ReactiveCommand.Create(() => { CardToRemove = null; });

        _cards.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            _editor?.OnLibraryChanged();
            foreach (var slot in Slots) slot.OnLibraryChanged();
        });
        _device.StateChanged += s => Dispatcher.UIThread.Post(() =>
        {
            IsConnected = s == ConnectionState.Connected;
            if (IsConnected) return;
            _requestedSlot = null;
            _openActiveOnLoad = false;
            _keepListOpen = false;
            _reloadQueued = false;
            // Nothing to show or edit without the device.
            _loadingEditor?.Abandon();
            _editor?.Abandon();
            _switchingEditor = false;
            SetSelected(null);
            Slots.Clear();
            RaiseListState();
            RaiseEditorVisibility();
        });
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IsBusy) && !IsBusy && _reloadQueued)
            {
                _reloadQueued = false;
                Dispatcher.UIThread.Post(() => _ = OnActivatedAsync());
            }
        };
    }

    // ---- List ----------------------------------------------------------

    public bool UseListSlotStyle => AppearanceService.LoadListSlotStyle();

    public ObservableCollection<SlotItemViewModel> Slots { get; } = [];

    internal void ApplyLiveState(DeviceState state)
    {
        foreach (var slot in Slots) slot.IsActive = slot.Index == state.ActiveSlot;
        RaiseListState();
    }

    internal void ApplyLiveSlots(System.Collections.Generic.IReadOnlyList<SlotInfo> slots)
    {
        if (Slots.Count == slots.Count)
        {
            for (var i = 0; i < slots.Count; i++) Slots[i].Update(slots[i]);
        }
        else
        {
            Slots.Clear();
            foreach (var slot in slots) Slots.Add(new SlotItemViewModel(slot, _cards));
        }
        if (_device.LiveState is { } state) ApplyLiveState(state);
        RaiseListState();
    }

    internal async Task<bool> RefreshLiveEditorAsync(byte changedSlots)
    {
        var client = _device.Client;
        var state = _device.LiveState;
        if (client is null || state is null || state.FieldActive || IsBusy || IsAsking || _loadingEditor is not null) return false;
        var previous = _editor;
        if (previous is null) return true;
        if (previous.HasPendingChanges || previous.HasActivity || previous.IsApplying) return false;
        var editVersion = previous.EditVersion;
        if (previous.SlotIndex == state.ActiveSlot && (changedSlots & (1 << (state.ActiveSlot - 1))) == 0) return true;
        var slot = Slots.FirstOrDefault(s => s.Index == state.ActiveSlot);
        if (slot is null) return false;
        var editor = new SlotEditorViewModel(_device, _cards, slot.Info, OnSlotChanged, OpenCard, _dictionaries,
            Slots.Any(s => s.Index != slot.Index && s.IsEnabled), _saveFolder, CompareCards);
        _loadingEditor = editor;
        _captureTimer?.Stop();
        try
        {
            await editor.LoadLiveAsync();
            if (!ReferenceEquals(_device.Client, client) || !ReferenceEquals(_editor, previous)
                || previous.HasPendingChanges || previous.HasActivity || previous.IsApplying
                || previous.EditVersion != editVersion || IsBusy || IsAsking
                || _device.LiveState is not { FieldActive: false } fresh
                || fresh.ActiveSlot != slot.Index || !editor.LiveLoaded || editor.Error is not null) return false;
            if (!ReferenceEquals(_selected, slot))
            {
                _selected = slot;
                this.RaisePropertyChanged(nameof(Selected));
            }
            if (previous.SlotIndex == editor.SlotIndex)
            {
                if (!previous.TryApplyLiveSnapshot(editor, editVersion)) return false;
            }
            else
            {
                previous.Abandon();
                Editor = editor;
                editor.StartCardRead();
            }
            return true;
        }
        finally
        {
            if (!ReferenceEquals(_editor, editor)) editor.Abandon();
            if (ReferenceEquals(_loadingEditor, editor)) _loadingEditor = null;
            ScheduleCaptureRefresh();
        }
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isConnected, value);
            this.RaisePropertyChanged(nameof(IsEmpty));
        }
    }

    /// <summary>No slots to show (no device, or not read yet).</summary>
    public bool IsEmpty => Slots.Count == 0;

    public string CountText
    {
        get
        {
            if (_progressText is not null) return _progressText;
            if (Slots.Count == 0) return IsConnected ? Strings.Slots_Reading : Strings.Slots_NoDevice;
            var used = Slots.Count(s => !s.IsEmpty);
            var active = Slots.FirstOrDefault(s => s.IsActive);
            var usedText = Loc.Plural(Strings.Plural_SlotsInUse, used);
            return active is null ? usedText : string.Format(Strings.Slots_UsedActive, usedText, active.Index);
        }
    }

    private void RaiseListState()
    {
        this.RaisePropertyChanged(nameof(IsEmpty));
        this.RaisePropertyChanged(nameof(CountText));
    }

    // The slots keep the device's order: a slot dragged onto another swaps contents with it
    // (IDropOntoList) instead of moving.
    bool IReorderableList.CanReorder => IsConnected && !IsBusy && !IsAsking;
    IList IReorderableList.ReorderItems => Slots;
    string IReorderableList.ReorderKey(object item) => ((SlotItemViewModel)item).Index.ToString();
    void IReorderableList.OpenItem(object item) => Selected = (SlotItemViewModel)item;
    void IReorderableList.MoveItem(int from, int to) { }
    void IReorderableList.CommitOrder() { }

    // Swapping two empty slots would change nothing.
    bool IDropOntoList.CanDropOnto(object item, object target) =>
        !(((SlotItemViewModel)item).IsEmpty && ((SlotItemViewModel)target).IsEmpty);

    void IDropOntoList.DropOnto(object item, object target)
    {
        var (a, b) = ((SlotItemViewModel)item, (SlotItemViewModel)target);
        _ = FlushThenAsync(() => SwapAsync(a, b));
    }

    /// <summary>What a long operation (a swap) is doing; shown under the title instead of the count.</summary>
    private string? ProgressText
    {
        get => _progressText;
        set
        {
            _progressText = value;
            this.RaisePropertyChanged(nameof(CountText));
        }
    }

    /// <summary>The selected slot. A transition flushes the previous editor without a confirmation dialog.</summary>
    public SlotItemViewModel? Selected
    {
        get => _selected;
        set
        {
            if (ReferenceEquals(value, _selected) || _rebuilding) return;
            SetSelected(value);
        }
    }

    private void SetSelected(SlotItemViewModel? value, bool auto = false)
    {
        if (ReferenceEquals(value, _selected) && (value is not null || Editor is null)) return;
        QueueEditor(value, auto);
    }

    private void QueueEditor(SlotItemViewModel? value, bool auto = false)
    {
        _loadingEditor?.Abandon();
        var previous = Editor;
        if (value is not null)
        {
            _requestedSlot = null;
            _openActiveOnLoad = false;
            _keepListOpen = false;
        }
        _autoOpened = auto && value is not null;
        this.RaiseAndSetIfChanged(ref _selected, value, nameof(Selected));
        _switchingEditor = value is not null || previous is not null;
        Editor = null;
        RaiseEditorVisibility();
        var version = ++_selectionVersion;
        _editorTransition = SwitchEditorAsync(_editorTransition, previous, value, version);
    }

    private async Task SwitchEditorAsync(Task preceding, SlotEditorViewModel? previous, SlotItemViewModel? slot, int version)
    {
        try
        {
            await preceding;
            if (previous is not null && !await previous.CloseAsync() && IsConnected)
                ReportError(previous.WriteError ?? previous.Error ?? Strings.Device_Disconnected);
            if (version != _selectionVersion || !IsConnected || slot is null || !_capturePageActive) return;
            var editor = new SlotEditorViewModel(_device, _cards, slot.Info, OnSlotChanged, OpenCard, _dictionaries,
                Slots.Any(s => s.Index != slot.Index && s.IsEnabled), _saveFolder, CompareCards);
            await ActivateEditorAsync(editor);
            if (version != _selectionVersion || !IsConnected || !_capturePageActive)
            {
                editor.Abandon();
                return;
            }
            foreach (var item in Slots) item.IsActive = item.Index == slot.Index;
            this.RaisePropertyChanged(nameof(CountText));
            if (editor.Error is { } error) ReportError(error);
            _switchingEditor = false;
            Editor = editor;
        }
        catch (Exception ex) { if (IsConnected) ReportError(ex.Message); }
        finally
        {
            if (version == _selectionVersion)
            {
                _switchingEditor = false;
                RaiseEditorVisibility();
            }
        }
    }

    private async Task FlushThenAsync(Func<Task> next)
    {
        await _editorTransition;
        if (_editor is { } editor && !await editor.FlushAsync())
        {
            ReportError(editor.WriteError ?? editor.Error ?? Strings.Device_Disconnected);
            return;
        }
        await next();
    }

    private async Task ActivateEditorAsync(SlotEditorViewModel editor)
    {
        _loadingEditor = editor;
        _captureTimer?.Stop();
        try
        {
            await editor.OnActivatedAsync();
            await FlushUiQueueAsync();
        }
        finally
        {
            if (ReferenceEquals(_loadingEditor, editor)) _loadingEditor = null;
            ScheduleCaptureRefresh();
        }
    }

    private static Task FlushUiQueueAsync()
    {
        if (Avalonia.Application.Current is null) return Task.CompletedTask;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() => done.TrySetResult());
        return done.Task;
    }

    public override Task OnActivatedAsync()
    {
        this.RaisePropertyChanged(nameof(UseListSlotStyle));
        StartCaptureRefresh();
        return LoadAsync(reopen: true);
    }

    public override async Task OnDeactivatedAsync()
    {
        CardToRemove = null;
        _requestedSlot = null;
        _openActiveOnLoad = false;
        StopCaptureRefresh();
        await FlushPendingAsync();
    }

    internal Task FlushPendingAsync() => FlushThenAsync(() => Task.CompletedTask);

    internal void RequestReload()
    {
        if (IsBusy) { _reloadQueued = true; return; }
        _ = OnActivatedAsync();
    }

    internal void StartCaptureRefresh()
    {
        _capturePageActive = true;
        if (_captureTimer is null)
        {
            _captureTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _captureTimer.Tick += async (_, _) => await TickCaptureRefreshAsync();
        }
        ScheduleCaptureRefresh();
    }

    private void ScheduleCaptureRefresh()
    {
        if (_capturePageActive && _editor is not null && _loadingEditor is null) _captureTimer?.Start();
    }

    internal async Task TickCaptureRefreshAsync()
    {
        // One-shot scheduling: the one-second pause starts only after the refresh has finished.
        _captureTimer?.Stop();
        try { await RefreshCaptureAsync(); }
        catch (OperationCanceledException)
        {
            // Leaving the page or replacing its editor cancels the pending background read.
        }
        catch (Exception ex)
        {
            // A background read must not escape the timer's async void event handler.
            DiagnosticLog.Record("Slot background refresh failed", ex);
        }
        finally
        {
            ScheduleCaptureRefresh();
        }
    }

    internal void StopCaptureRefresh()
    {
        _capturePageActive = false;
        _captureTimer?.Stop();
        _capturePoll?.Cancel();
    }

    internal async Task RefreshCaptureAsync()
    {
        if (!_capturePageActive || !IsConnected || IsBusy || IsAsking || _capturePoll is not null
            || _editor is not { IsBusy: false } editor || editor.HasPendingChanges || editor.HasActivity || editor.IsApplying) return;
        var canRefreshMfc = editor.ShowMfcSettings && editor.MfcCapture.RefreshCommand.CanExecute(null);
        var canRefreshUl = editor.ShowUlSettings && editor.UlCapture.RefreshCommand.CanExecute(null);
        var canRefreshCyclePos = editor.CanRefreshCyclePosition;
        if (!canRefreshMfc && !canRefreshUl && !canRefreshCyclePos) return;
        using var poll = new CancellationTokenSource();
        _capturePoll = poll;
        try
        {
            if (canRefreshMfc) await editor.MfcCapture.RefreshAsync(poll.Token, activate: false);
            if (canRefreshUl && !poll.IsCancellationRequested) await editor.UlCapture.RefreshAsync(poll.Token, activate: false);
            if (canRefreshCyclePos && !poll.IsCancellationRequested) await editor.RefreshCyclePositionAsync(poll.Token);
        }
        finally { _capturePoll = null; }
    }

    /// <summary>
    /// Reads the slots, updating the rows in place so the selection stays. With
    /// <paramref name="reopen"/> the open slot's editor starts over from what was read.
    /// </summary>
    private Task LoadAsync(bool reopen) => RunAsync(() => ReadSlotsAsync(reopen));

    private async Task<System.Collections.Generic.IReadOnlyList<SlotInfo>?> ReadSlotsAsync(bool reopen)
    {
        var client = _device.Client;
        if (client is null) return null;
        var slots = await client.WithSlotLockAsync(async () =>
        {
            var all = await client.GetAllSlotsAsync();
            await client.ReadHfProfileSummariesAsync(all);
            await client.ReadLfProfileSummariesAsync(all);
            await client.ReadLfCyclesAsync(all);
            return all;
        });
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_device.Client, client)) ApplyReadSlots(slots, reopen);
        });
        return slots;
    }

    internal void ApplyReadSlots(System.Collections.Generic.IReadOnlyList<SlotInfo> slots, bool reopen)
    {
        if (Slots.Count == slots.Count && Slots.Select(s => s.Index).SequenceEqual(slots.Select(s => s.Index)))
        {
            for (var i = 0; i < slots.Count; i++) Slots[i].Update(slots[i]);
        }
        else
        {
            var openIndex = _selected?.Index;
            _rebuilding = true;
            try
            {
                Slots.Clear();
                foreach (var s in slots) Slots.Add(new SlotItemViewModel(s, _cards));
            }
            finally { _rebuilding = false; }
            _selected = Slots.FirstOrDefault(s => s.Index == openIndex);
            this.RaisePropertyChanged(nameof(Selected));
            if (_selected is null) Editor = null;
        }
        RaiseListState();
        if (_capturePageActive && (_requestedSlot is not null || _openActiveOnLoad))
        {
            var requested = _requestedSlot is { } index
                ? Slots.FirstOrDefault(s => s.Index == index)
                : Slots.FirstOrDefault(s => s.IsActive)
                    ?? Slots.FirstOrDefault(s => s.Index == _device.LiveState?.ActiveSlot)
                    ?? _selected;
            var explicitSlot = _requestedSlot is not null;
            _requestedSlot = null;
            _openActiveOnLoad = false;
            if (!explicitSlot && _editor?.HasPendingChanges == true) return;
            if (requested is not null && !ReferenceEquals(requested, _selected))
            {
                SetSelected(requested, auto: !explicitSlot);
                return;
            }
            if (_editor?.HasPendingChanges == true) return;
            if (requested is not null)
            {
                QueueEditor(requested, auto: !explicitSlot);
                return;
            }
        }
        if (_keepListOpen) return;
        if (_capturePageActive && reopen && _editor?.HasPendingChanges != true)
        {
            if (_isSinglePane && _selected is null) return;
            var auto = _autoOpened || _selected is null;
            if (_device.LiveState is { } live)
            {
                _selected = Slots.FirstOrDefault(s => s.Index == live.ActiveSlot);
                this.RaisePropertyChanged(nameof(Selected));
            }
            if (_selected is { } open)
            {
                QueueEditor(open, auto);
                return;
            }
        }
        if (_editor is { } openEditor)
            openEditor.SetHasOtherEnabledSlot(Slots.Any(s => s.Index != openEditor.SlotIndex && s.IsEnabled));
        OpenActiveIfIdle();
    }

    // Outside explicit navigation, open the active slot automatically only beside the list.
    private void OpenActiveIfIdle()
    {
        if (_capturePageActive && !_keepListOpen && !_openActiveOnLoad && _requestedSlot is null
            && _selected is null && !_isSinglePane && Slots.FirstOrDefault(s => s.IsActive) is { } active)
            SetSelected(active, auto: true);
    }

    /// <summary>The list and the details show one at a time (set by the view from its layout).</summary>
    public bool IsSinglePane
    {
        get => _isSinglePane;
        set
        {
            if (value == _isSinglePane) return;
            _isSinglePane = value;
            // Flush an automatically opened editor before the compact layout returns to the list.
            if (value && _autoOpened) SetSelected(null);
            else if (!value) OpenActiveIfIdle();
        }
    }

    // The editor saved something: show it in the list, keep the editor as it is.
    internal event Action<System.Collections.Generic.IReadOnlyList<SlotInfo>, int>? SlotWrittenAndRefreshed;

    private void OnSlotChanged() => _ = RefreshAfterWriteAsync(_editor?.SlotIndex ?? 0);

    private async Task RefreshAfterWriteAsync(int slotIndex)
    {
        try
        {
            var slots = await ReadSlotsAsync(reopen: false);
            if (slots is not null && slotIndex is >= 1 and <= 8)
                Dispatcher.UIThread.Post(() => SlotWrittenAndRefreshed?.Invoke(slots, slotIndex));
        }
        catch (Exception ex) { ReportError(ex.Message); }
    }

    /// <summary>Asks for a saved card to be opened in the Cards page (MainViewModel goes there).</summary>
    public event Action<CardSave>? OpenCardRequested;
    public event Action<CardSave, CardSave>? CompareCardsRequested;

    private void CompareCards(CardSave saved, CardSave slot) => CompareCardsRequested?.Invoke(saved, slot);

    private void OpenCard(CardSave card) => _ = FlushThenAsync(() =>
    {
        OpenCardRequested?.Invoke(card);
        return Task.CompletedTask;
    });

    // ---- Editor ----------------------------------------------------------

    public SlotEditorViewModel? Editor
    {
        get => _editor;
        private set
        {
            if (!ReferenceEquals(_editor, value))
            {
                CardToRemove = null;
                _capturePoll?.Cancel();
            }
            if (_editor is not null)
            {
                _editor.PropertyChanged -= OnEditorPropertyChanged;
                _editor.ActiveCardPositionChanged -= OnEditorActiveCardPositionChanged;
            }
            this.RaiseAndSetIfChanged(ref _editor, value);
            if (_editor is null) _captureTimer?.Stop();
            else ScheduleCaptureRefresh();
            if (_editor is not null)
            {
                _editor.PropertyChanged += OnEditorPropertyChanged;
                _editor.ActiveCardPositionChanged += OnEditorActiveCardPositionChanged;
                _editor.NotifyCurrentActiveCards();
            }
            RaiseEditorVisibility();
        }
    }

    private void RaiseEditorVisibility()
    {
        this.RaisePropertyChanged(nameof(HasEditor));
        this.RaisePropertyChanged(nameof(IsLoadingEditor));
        this.RaisePropertyChanged(nameof(HasPane));
        this.RaisePropertyChanged(nameof(HasActivity));
        this.RaisePropertyChanged(nameof(IsPicking));
        this.RaisePropertyChanged(nameof(IsAsking));
    }

    private void OnEditorActiveCardPositionChanged(bool hf, int? index, Protocol.TagSpecificType? activeType, int? activeFrequencyHz)
    {
        if (_editor is { } editor)
            Slots.FirstOrDefault(s => s.Index == editor.SlotIndex)?.SetActiveCardIndex(hf, index, activeType, activeFrequencyHz);
    }

    private void OnEditorPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(HasActivity):
                this.RaisePropertyChanged(nameof(HasActivity));
                break;
            case nameof(SlotEditorViewModel.IsPicking):
                this.RaisePropertyChanged(nameof(IsPicking));
                this.RaisePropertyChanged(nameof(IsAsking));
                break;
            // Automatic write errors and editor messages are shown on the slot page.
            case nameof(Notice) when sender is SlotEditorViewModel { Notice: { } notice }:
                Notify(notice);
                break;
            case nameof(Error) when sender is SlotEditorViewModel editor:
                if (editor.Error is { } error) ReportError(error); else ClearError();
                break;
        }
    }

    /// <summary>The loaded slot editor is ready to show.</summary>
    public bool HasEditor => _editor is not null;

    /// <summary>The selected slot is loading its full data in the background.</summary>
    public bool IsLoadingEditor => _switchingEditor && _selected is not null && _editor is null;

    /// <summary>The right-hand pane is in use; on phones it replaces the list.</summary>
    public bool HasPane => _editor is not null || IsLoadingEditor;

    public override bool HasActivity => base.HasActivity || _switchingEditor || _editor?.HasActivity == true;
    internal bool IsApplying => _editor?.IsApplying == true;

    public ICommand CloseCommand { get; }

    public bool IsPicking => _editor?.IsPicking == true;

    /// <summary>The saved-card picker or a removal confirmation is open.</summary>
    public bool IsAsking => IsPicking || IsConfirmingRemove;

    public SlotCardViewModel? CardToRemove
    {
        get;
        private set
        {
            if (ReferenceEquals(field, value)) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsConfirmingRemove));
            this.RaisePropertyChanged(nameof(IsAsking));
        }
    }

    public bool IsConfirmingRemove => CardToRemove is not null;
    public ICommand AskRemoveCardCommand { get; }
    public ICommand ConfirmRemoveCardCommand { get; }
    public ICommand CancelRemoveCardCommand { get; }

    private bool ContainsCard(SlotCardViewModel card) => _editor is { } editor &&
        (editor.HfCardSection.Cards.Contains(card) || editor.LfCardSection.Cards.Contains(card));

    private void AskRemoveCard(SlotCardViewModel? card)
    {
        if (!IsAsking && card is not null && ContainsCard(card)) CardToRemove = card;
    }

    private void ConfirmRemoveCard()
    {
        var card = CardToRemove;
        CardToRemove = null;
        if (card is not null && ContainsCard(card) && card.RemoveCommand.CanExecute(null))
            card.RemoveCommand.Execute(null);
    }

    // ---- Actions ---------------------------------------------------------

    /// <summary>
    /// Swaps what two slots hold: both cards of each (with nick, LED color and enable flag) and the
    /// HF emulator settings. Both are read first, so a failed write can put the first slot back.
    /// The active slot stays the same number; an open slot reopens on its new content.
    /// </summary>
    private async Task SwapAsync(SlotItemViewModel a, SlotItemViewModel b)
    {
        await SwapSlotsAsync(a, b);
        // Show what the slots hold now, whether or not the swap went through. Posted after the swap
        // has posted IsBusy = false, or the reload would see the page still busy and skip.
        Dispatcher.UIThread.Post(() => _ = LoadAsync(reopen: true));
    }

    private Task SwapSlotsAsync(SlotItemViewModel a, SlotItemViewModel b) => RunAsync(async () =>
    {
        var client = _device.Client;
        if (client is null) return;
        var (ia, ib) = (a.Index, b.Index);
        try
        {
            // An editor opening a slot meanwhile would switch the active slot under the writes.
            await client.WithSlotLockAsync(async () =>
            {
                var slotCmds = await client.SupportsSlotScopedCommandsAsync();
                var active = slotCmds ? 0 : await client.GetActiveSlotAsync();
                SetProgress(string.Format(Strings.Slots_ReadingSlotEllipsis, ia));
                var first = await client.ReadSlotContentAsync(a.Info, Progress(string.Format(Strings.Slots_ReadingSlot, ia)));
                SetProgress(string.Format(Strings.Slots_ReadingSlotEllipsis, ib));
                var second = await client.ReadSlotContentAsync(b.Info, Progress(string.Format(Strings.Slots_ReadingSlot, ib)));

                SetProgress(string.Format(Strings.Slots_WritingSlotEllipsis, ib));
                await client.WriteSlotContentAsync(ib, first, Progress(string.Format(Strings.Slots_WritingSlot, ib)));
                try
                {
                    SetProgress(string.Format(Strings.Slots_WritingSlotEllipsis, ia));
                    await client.WriteSlotContentAsync(ia, second, Progress(string.Format(Strings.Slots_WritingSlot, ia)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Slot b now holds a's content and a is half written: put b back as it was.
                    try { await client.WriteSlotContentAsync(ib, second); }
                    catch { /* the error below still tells what happened */ }
                    throw new InvalidOperationException(
                        string.Format(Strings.Slots_SwapFailed, ia, ex.Message, ib, ia));
                }

                if (!slotCmds && active is >= 1 and <= 8)
                {
                    await client.SetActiveSlotAsync(active);
                    await client.SaveSlotConfigAsync();
                }
            });
            Notify(string.Format(Strings.Slots_Swapped, ia, ib));
        }
        finally { SetProgress(null); }
    });

    private void SetProgress(string? text) => Dispatcher.UIThread.Post(() => ProgressText = text);

    // Reported in line and posted like SetProgress, so no late report can land after the final SetProgress(null)
    // (a Progress<T> made off the UI thread reports on the thread pool, in no particular order).
    private IProgress<MifareProgress> Progress(string label) =>
        new InlineProgress(p => SetProgress($"{label}: {p.Done}/{p.Total}…"));

    private sealed class InlineProgress(Action<MifareProgress> report) : IProgress<MifareProgress>
    {
        public void Report(MifareProgress value) => report(value);
    }
}
