using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Behaviors;
using ChameLab.Collections;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

public sealed record ScanResultRow(string Field, string Value);

/// <summary>What the right-hand pane of the Cards page shows.</summary>
public enum CardsPane { None, Add, Scan, Card }

/// <summary>Order of the card list; <see cref="Manual"/> is the library's own order, changed by dragging.</summary>
public enum CardSort { Manual, Name, NameDesc, Type, TypeDesc, AddedDesc, AddedAsc }

public static class CardSortExtensions
{
    public static string Label(this CardSort s) => s switch
    {
        CardSort.Name => Strings.Common_SortNameAz,
        CardSort.NameDesc => Strings.Common_SortNameZa,
        CardSort.Type => Strings.Cards_SortTypeUp,
        CardSort.TypeDesc => Strings.Cards_SortTypeDown,
        CardSort.AddedDesc => Strings.Common_SortNewest,
        CardSort.AddedAsc => Strings.Common_SortOldest,
        _ => Strings.Common_SortManual,
    };
}

/// <summary>Frequency filter of the card list.</summary>
public enum CardBand { All, Hf, Lf }

/// <summary>An entry of the card type filter; no tag means any type.</summary>
public sealed record CardTypeOption(TagSpecificType? Tag)
{
    public static readonly CardTypeOption Any = new((TagSpecificType?)null);
    public string Label => Tag?.DisplayName() ?? Strings.Cards_AllTypes;
}

/// <summary>Which action panel is open under a saved card.</summary>
public enum CardAction { None, Slots, Write, Delete, Qr, Send, History, SlotLoad }

/// <summary>
/// A saved dictionary in the Save keys menu, shown like its row in the dictionary list: choosing
/// it adds the open card's keys to it.
/// </summary>
public sealed record KeysTargetViewModel(DictionaryItemViewModel Item, ICommand SaveCommand);

/// <summary>
/// Card library in one place: the list of saved cards, adding a card (scan
/// HF/LF with a full MIFARE Classic or Ultralight / NTAG dump, import from a file, or manual entry)
/// and an editor for a saved card with duplicate / export / emulate-in-slot /
/// write-to-tag / delete actions.
/// </summary>
public sealed partial class CardsViewModel : PageViewModelBase, IReorderableList, IDropOutList, IKeyRecoveryContext
{
    private readonly DeviceService _device;
    private readonly CardLibrary _library;
    private readonly DictionaryLibrary _dictionaries;
    private readonly LibraryFolderTreeState<CardItemViewModel, CardFolderNodeViewModel> _folderNodes;
    private CardItemViewModel? _selected;
    private CardEditorViewModel? _form;
    private CardsPane _pane;
    private CardAction _action;
    private string? _filter;
    private CardBand _band;
    private CardTypeOption _typeFilter = CardTypeOption.Any;
    private CardSort _sort = LoadSort();
    private bool _desfireExpanded = LoadDesfireExpanded();
    private bool _isConnected;
    private IReadOnlyList<SlotInfo> _slotInfos = [];
    private CardSave? _openedCard;
    private string? _pendingOpenCardId;
    private int _totalInScopeCount;
    private int _totalLibraryCount;
    private int _rebuildGeneration;
    private CancellationTokenSource? _rebuildCts;
    private CancellationTokenSource? _openSelectionCts;
    private CancellationTokenSource? _scanMatchesCts;
    private CancellationTokenSource? _keySourcesCts;
    private CancellationTokenSource? _keyTargetsCts;
    private bool _pendingRebuild;
    private bool _pendingKeyRebuild;
    private bool _isLoadingCard;
    private PreloadedKeySources? _preloadedKeySources;

    private sealed record PreloadedKeySources(
        IReadOnlyList<byte[]> KnownKeys,
        IReadOnlyList<DictionarySummary> Summaries,
        int UniqueKeyCount);

    internal Task PendingRefresh { get; private set; } = Task.CompletedTask;

    // Add-a-card state
    private MifareDump? _classicDump;
    private MifareClassicPrngType? _cardPrng;
    private MifareCardInfo? _cardInspection;
    private bool _darksideAvailable;
    private string? _autoRecoveryNotice;

    public bool ShowDarkside => _classicDump is not null && _darksideAvailable && HasUnknownKeys;
    public bool ShowAutoRecovery => CanDump && !IsUltralightDump;
    public bool CanStartClassicRecovery => _classicDump is not null;
    public bool ShowNested => _cardPrng == MifareClassicPrngType.Weak && HasKnownKeys && HasUnknownKeys;
    public bool ShowStaticNested => _cardPrng == MifareClassicPrngType.Static && HasKnownKeys && HasUnknownKeys;
    public bool ShowStaticEncryptedNested => _classicDump is not null && _cardPrng is not null && HasUnknownKeys;
    public bool ShowHardnested => _cardPrng == MifareClassicPrngType.Hard && HasKnownKeys && HasUnknownKeys;
    public bool CanRunHardnested => AppServices.Hardnested.UnavailableReason is null;
    public string? HardnestedWarning => ShowHardnested ? AppServices.Hardnested.UnavailableReason : null;
    private bool HasKnownKeys => DumpSectors.Any(s => s.KeyAState == KeyCellState.Found || s.KeyBState == KeyCellState.Found);
    private bool HasUnknownKeys => DumpSectors.Any(s => s.KeyAState != KeyCellState.Found || s.KeyBState != KeyCellState.Found);

    private void UpdateRecoveryMethods()
    {
        this.RaisePropertyChanged(nameof(ShowAutoRecovery));
        this.RaisePropertyChanged(nameof(CanStartClassicRecovery));
        this.RaisePropertyChanged(nameof(ShowMfkey32));
        this.RaisePropertyChanged(nameof(ShowDarkside));
        this.RaisePropertyChanged(nameof(ShowNested));
        this.RaisePropertyChanged(nameof(ShowStaticNested));
        this.RaisePropertyChanged(nameof(ShowStaticEncryptedNested));
        this.RaisePropertyChanged(nameof(ShowHardnested));
        this.RaisePropertyChanged(nameof(HardnestedWarning));
    }

    private bool _canDump;
    private bool _isUltralightDump;
    private string? _dumpPassword;
    private string? _writePassword;
    private bool _hasDump;
    // The card being added is entered by hand: there is no physical card to read or recover keys from.
    private bool _isManual;
    private CancellationTokenSource? _dumpCts;
    private CancellationTokenSource? _desfireCts;
    private IReadOnlyList<MifareBlockState> _dumpBlockStates = [];
    private string? _writeProgressText;
    private CancellationTokenSource? _writeCts;
    private IReadOnlyList<MifareBlockState> _writeBlockStates = [];
    private byte[] _scannedAts = [];
    // A dump result is being put into the form: its type change is not a user's change.
    private bool _applyingDump;
    // A dump stopped because its result no longer applies (type changed, add left): its result is dropped.
    private CancellationTokenSource? _discardedDump;

    // Page margins 56 + card list 280 + gap 18 + card editor 600 (see CardsView).
    public override double MinContentWidth => 954;

    /// <summary>Whether the view has room for only one library pane at a time.</summary>
    public bool IsSinglePane { get; set; } = true;

    public CardsViewModel(DeviceService device, CardLibrary library, DictionaryLibrary dictionaries)
        : base(() => Strings.Nav_Cards, "cards")
    {
        _device = device;
        _library = library;
        _dictionaries = dictionaries;
        ContinuousScan = ContinuousScanViewModel.CreateAsync(device, FindScanMatchAsync, ReportError);
        FolderTree = new FolderBrowser(library, "cardFoldersExpanded", () => Strings.Nav_Cards,
            n => Loc.Plural(Strings.Plural_Cards, n),
            (n, name, to) => Loc.Plural(Strings.Plural_DeletedFolderCards, n, name, to),
            Notify, ReportError);
        _folderNodes = new LibraryFolderTreeState<CardItemViewModel, CardFolderNodeViewModel>(
            FolderTree,
            folder => new CardFolderNodeViewModel(
                folder,
                () => CanReorder,
                () => _selected,
                item => Selected = item,
                CommitFolderOrder,
                this,
                ToggleFolderNode),
            QueryFolderCardsAsync);
        FolderTree.CurrentChanged += Rebuild;
        FolderTree.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FolderBrowser.CurrentFolder)) this.RaisePropertyChanged(nameof(CurrentFolder));
            if (e.PropertyName == nameof(FolderBrowser.IsInFolder)) this.RaisePropertyChanged(nameof(IsRootCurrent));
        };
        WriteT55xxSettings = new(dictionaries);
        WriteEm4305Settings = new(dictionaries, em4305: true) { KeepKey = true };
        WriteEm4305Settings.WhenAnyValue(x => x.ReadyToStart, x => x.NewKeyError)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(WriteLfSettingsReady)));
        WriteT55xxSettings.WhenAnyValue(x => x.ReadyToStart, x => x.NewKeyError)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(WriteLfSettingsReady)));
        _isConnected = device.State == ConnectionState.Connected;
        MifareWrite = new MifareWriteViewModel(
            _device,
            _dictionaries,
            ActionCard,
            work => RunAwakeAsync(work),
            Notify,
            ReportError,
            slots: () => _slotInfos,
            sourceKeys: SourceWriteKeys,
            targetCardAsync: ResolveRecoveryTargetCardAsync,
            isConnected: () => IsConnected,
            isHostBusy: () => IsBusy,
            unknownKeyWarning: () => _form?.UnknownKeyWarning,
            cancelWrite: CancelWrite,
            manageKeySources: false);
        MifareWrite.PropertyChanged += (_, e) => OnMifareWritePropertyChanged(e.PropertyName);
        this.WhenAnyValue(x => x.IsConnected, x => x.IsBusy)
            .Subscribe(_ =>
            {
                MifareWrite.RaiseHostStateChanged();
                this.RaisePropertyChanged(nameof(CanChangeWriteOptions));
            });

        var hasForm = this.WhenAnyValue(x => x.Form).Select(f => f is not null);
        var cardOpen = this.WhenAnyValue(x => x.Selected).Select(s => s is not null);
        // Export / emulate / write: the open card (saved or new) as it stands in the editor.
        var actionable = this.WhenAnyValue(x => x.Pane, x => x.Form,
            (pane, form) => pane is CardsPane.Add or CardsPane.Card && form is not null);
        // Anything that talks to the device stays disabled without one.
        var connected = this.WhenAnyValue(x => x.IsConnected);
        var actionableOnline = actionable.CombineLatest(connected, (ok, online) => ok && online);

        // Off while the source buttons it brings up are already on screen.
        AddCommand = ReactiveCommand.Create(() => LeaveThen(BeginAdd),
            this.WhenAnyValue(x => x.IsPickingSource).Select(picking => !picking));
        CloseCommand = ReactiveCommand.Create(() => LeaveThen(ClosePane));
        SaveAndLeaveCommand = AsyncCommand(async () => ResolveLeave(run: await SaveAsync()));
        DiscardAndLeaveCommand = ReactiveCommand.Create(() => ResolveLeave(run: true));
        StayCommand = ReactiveCommand.Create(() =>
        {
            ResolveLeave(run: false);
            IsWriteDialogOpen = false;
        });

        ScanHfCommand = ReactiveCommand.CreateFromTask(ScanHfAsync, connected);
        ScanLfCommand = ReactiveCommand.CreateFromTask(ScanLfAsync, connected);
        ReadDesfireCommand = ReactiveCommand.CreateFromTask(ReadDesfireAsync,
            connected.CombineLatest(
                this.WhenAnyValue(x => x.IsBusy, x => x.Form, (busy, form) => !busy && form?.CanReadDesfire == true),
                (online, can) => online && can));
        CancelDesfireCommand = ReactiveCommand.Create(CancelDesfire,
            this.WhenAnyValue(x => x.IsDesfireReading));
        var canStartContinuous = connected.CombineLatest(this.WhenAnyValue(x => x.IsBusy), (online, busy) => online && !busy);
        OpenHfContinuousScanCommand = ReactiveCommand.CreateFromTask(() => StartContinuousScanAsync(CardBand.Hf), canStartContinuous);
        OpenLfContinuousScanCommand = ReactiveCommand.CreateFromTask(() => StartContinuousScanAsync(CardBand.Lf), canStartContinuous);
        CloseContinuousScanCommand = ReactiveCommand.CreateFromTask(CloseContinuousScanAsync);
        OpenContinuousCardCommand = ReactiveCommand.CreateFromTask<CardItemViewModel>(OpenContinuousCardAsync);
        DumpCommand = ReactiveCommand.CreateFromTask(DumpAsync,
            this.WhenAnyValue(x => x.CanDump, x => x.IsConnected, x => x.DumpKeyCount, x => x.IsUltralightDump,
                    x => x.DumpPasswordError, x => x.IsBusy,
                (can, online, keys, ultralight, pwdError, busy) =>
                    can && online && !busy && (ultralight ? pwdError is null : keys > 0)));
        var recoveryIdle = this.WhenAnyValue(x => x.CanDump, x => x.IsConnected, x => x.IsBusy,
            (can, online, busy) => can && online && !busy);
        AutoRecoveryCommand = ReactiveCommand.CreateFromTask(() => RecoverKeysAsync(null),
            recoveryIdle.CombineLatest(this.WhenAnyValue(x => x.CanStartClassicRecovery), (idle, valid) => idle && valid));
        DarksideCommand = ReactiveCommand.CreateFromTask(() => RecoverKeysAsync(MifareRecoveryMethod.Darkside),
            recoveryIdle.CombineLatest(this.WhenAnyValue(x => x.ShowDarkside), (idle, show) => idle && show));
        NestedCommand = ReactiveCommand.CreateFromTask(() => RecoverKeysAsync(MifareRecoveryMethod.Nested),
            recoveryIdle.CombineLatest(this.WhenAnyValue(x => x.ShowNested), (idle, show) => idle && show));
        StaticNestedCommand = ReactiveCommand.CreateFromTask(() => RecoverKeysAsync(MifareRecoveryMethod.StaticNested),
            recoveryIdle.CombineLatest(this.WhenAnyValue(x => x.ShowStaticNested), (idle, show) => idle && show));
        StaticEncryptedNestedCommand = ReactiveCommand.CreateFromTask(() => RecoverKeysAsync(MifareRecoveryMethod.StaticEncryptedNested),
            recoveryIdle.CombineLatest(this.WhenAnyValue(x => x.ShowStaticEncryptedNested), (idle, show) => idle && show));
        HardnestedCommand = ReactiveCommand.CreateFromTask(() => RecoverKeysAsync(MifareRecoveryMethod.Hardnested),
            recoveryIdle.CombineLatest(this.WhenAnyValue(x => x.ShowHardnested),
                (idle, show) => idle && show && CanRunHardnested));
        Mfkey32 = new Mfkey32DialogViewModel(
            client: () => _device.Client,
            isConnected: () => IsConnected,
            isHostBusy: () => IsBusy,
            getCachedSlots: () => _slotInfos,
            onSlotsUpdated: slots =>
            {
                _slotInfos = slots;
                RebuildTargets();
            },
            dictionaries: _dictionaries,
            onStartAuto: StartAutoFromMfkey32Async,
            onKeysSaved: RebuildKeySources,
            reportError: ReportError,
            library: _library);
        this.WhenAnyValue(x => x.IsConnected, x => x.IsBusy).Subscribe(_ => RaiseMfkey32Availability());
        Mfkey32Command = ReactiveCommand.CreateFromTask(OpenMfkey32Async,
            this.WhenAnyValue(x => x.CanRunMfkey32));
        CancelDumpCommand = ReactiveCommand.Create(CancelDump);
        SkipSectorCommand = ReactiveCommand.Create(SkipSector, this.WhenAnyValue(x => x.CanSkipSector));
        InitQr();
        InitSync();
        ImportCommand = ReactiveCommand.CreateFromTask(ImportAsync);
        ManualCommand = AsyncCommand(BeginManualAsync);
        CancelAddCommand = ReactiveCommand.Create(CancelAdd);
        OpenScanMatchCommand = AsyncCommand<CardItemViewModel>(OpenScanMatchAsync);

        SaveCommand = AsyncCommand(SaveAsync, hasForm);
        DiscardCommand = ReactiveCommand.Create(Discard);
        UpdateSlotsCommand = ReactiveCommand.Create(() => ResolveSlotUpdate(update: true), connected);
        SkipSlotUpdateCommand = ReactiveCommand.Create(() => ResolveSlotUpdate(update: false));

        DuplicateCommand = AsyncCommand(DuplicateAsync, cardOpen);
        ExportCommand = ReactiveCommand.CreateFromTask(ExportAsync, actionable);
        ExportBinCommand = ReactiveCommand.CreateFromTask(() => ExportDumpAsync(bin: true), actionable);
        ExportEmlCommand = ReactiveCommand.CreateFromTask(() => ExportDumpAsync(bin: false), actionable);
        SaveKeysToNewDictionaryCommand = AsyncCommand(SaveKeysToNewDictionaryAsync, actionable);
        SaveKeysToFileCommand = ReactiveCommand.CreateFromTask(SaveKeysToFileAsync, actionable);
        SaveKeysToMetrodroidCommand = ReactiveCommand.CreateFromTask(SaveKeysToMetrodroidAsync, actionable);
        SaveWriteT55xxKeyToNewDictionaryCommand = AsyncCommand(SaveWriteT55xxKeyToNewDictionaryAsync);
        SaveWriteT55xxKeyToFileCommand = ReactiveCommand.CreateFromTask(SaveWriteT55xxKeyToFileAsync);
        AssignCommand = ReactiveCommand.Create(() => Toggle(CardAction.Slots),
            actionableOnline.CombineLatest(this.WhenAnyValue(x => x.CanAssignSelected), (ok, can) => ok && can));
        WriteCommand = ReactiveCommand.Create(() => Toggle(CardAction.Write),
            actionableOnline.CombineLatest(this.WhenAnyValue(x => x.CanWriteSelected), (ok, can) => ok && can));
        DeleteCommand = ReactiveCommand.Create(() => Toggle(CardAction.Delete), this.WhenAnyValue(x => x.Selected).Select(s => s is not null));
        CloseActionCommand = ReactiveCommand.Create(() => { Action = CardAction.None; });
        CancelWriteCommand = ReactiveCommand.Create(() =>
        {
            if (IsWriting) CancelWrite();
            else
            {
                Action = CardAction.None;
                IsWriteDialogOpen = false;
            }
        });
        CloseWriteDialogCommand = ReactiveCommand.CreateFromTask(CloseWriteDialogAsync);
        ConfirmDeleteCommand = AsyncCommand(ConfirmDeleteAsync);
        LoadToSlotCommand = ReactiveCommand.CreateFromTask<SlotTargetViewModel>(LoadToSlotAsync, connected);
        ReplaceSlotCardsCommand = ReactiveCommand.CreateFromTask(() => ConfirmSlotLoadAsync(append: false), connected);
        AppendSlotCardCommand = ReactiveCommand.CreateFromTask(() => ConfirmSlotLoadAsync(append: true), connected);
        RefreshSlotsCommand = ReactiveCommand.CreateFromTask(RefreshSlotsAsync, connected);
        WriteNowCommand = ReactiveCommand.CreateFromTask(WriteAsync,
            this.WhenAnyValue(x => x.IsConnected, x => x.WritePasswordError,
                x => x.WriteAccessConditionsError, x => x.WriteCardIdError, x => x.WriteLfSettingsReady, x => x.IsBusy,
                x => x.HasRequiredWriteKeys, x => x.IsWriteSuccessful,
                (online, ulError, accessError, cardIdError, lfReady, busy, keysReady, succeeded) =>
                    online && !busy && !succeeded && keysReady && ulError is null
                    && accessError is null && cardIdError is null && lfReady));
        WriteAnotherCommand = ReactiveCommand.CreateFromTask(WriteAnotherAsync,
            this.WhenAnyValue(x => x.IsConnected, x => x.IsBusy, x => x.IsWriteSuccessful,
                (online, busy, succeeded) => online && !busy && succeeded));
        ResetFiltersCommand = ReactiveCommand.Create(ResetFilters, this.WhenAnyValue(x => x.HasFilters));

        _library.Changed += () => DispatchOrRun(Rebuild);
        _library.StateChanged += () => DispatchOrRun(() => PendingRefresh = OnLibraryStateChangedAsync());
        _device.StateChanged += s => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            IsConnected = s == ConnectionState.Connected;
            if (IsConnected) _ = RefreshSlotsAsync();
            if (!IsConnected)
            {
                IsWriteDialogOpen = false;
                _ = ContinuousScan.StopAsync();
                Mfkey32.RefreshAvailability();
                _slotInfos = [];
                RebuildTargets();
                if (_slotUpdate is not null) ResolveSlotUpdate(update: false);
                if (_action is CardAction.Slots or CardAction.SlotLoad or CardAction.Write) Action = CardAction.None;
            }
        });

        _dictionaries.Changed += () => DispatchOrRun(() => { RebuildKeySources(); RebuildKeysTargets(); });
        _dictionaries.StateChanged += () => DispatchOrRun(() => _ = OnDictionariesStateChangedAsync());

        Rebuild();
        RebuildKeySources();
        RebuildKeysTargets();
        if (_library.LoadError is { } err) ReportError(err);
    }

    // ---- List ----------------------------------------------------------

    public BulkObservableCollection<CardItemViewModel> Cards { get; } = [];

    /// <summary>Expandable folders shown inline under the current folder's direct cards.</summary>
    public ObservableCollection<CardFolderNodeViewModel> FolderNodes => _folderNodes.RootNodes;

    /// <summary>True when there are loose cards directly in the current folder.</summary>
    public bool HasDirectCards => Cards.Count > 0;

    /// <summary>True when there are expandable folders shown in the current list.</summary>
    public bool HasFolderNodes => _folderNodes.HasFolders;

    /// <summary>Selection projection for the root CardList (null when the selected card lives inside an expanded folder).</summary>
    public CardItemViewModel? SelectedInRoot
    {
        get => _selected is { } s ? Cards.FirstOrDefault(c => c.Id == s.Id) : null;
        set
        {
            if (_rebuilding || value is null) return;
            Selected = value;
        }
    }

    private void RaiseSelectionChanged()
    {
        this.RaisePropertyChanged(nameof(Selected));
        this.RaisePropertyChanged(nameof(SelectedInRoot));
        _folderNodes.SyncSelections();
    }

    /// <summary>No cards and no folders: the list shows how to add a card instead.</summary>
    public bool IsEmpty => _library.IsReady && _totalLibraryCount == 0 && !FolderTree.HasFolders;
    /// <summary>The search or filters hide every card and folder of the folder (or of Cards) shown.</summary>
    public bool NoMatches => _library.IsReady && HasFilters && Cards.Count == 0 && FolderNodes.Count == 0
        && (_totalInScopeCount > 0 || FolderTree.ShowsTiles);
    /// <summary>The open folder has no cards and no folders.</summary>
    public bool IsFolderEmpty => _library.IsReady && !IsEmpty && FolderTree.IsInFolder && !HasFilters
        && !FolderTree.ShowsTiles && _totalInScopeCount == 0;

    public string CountText => Loc.Plural(Strings.Plural_Cards,
        FolderTree.IsInFolder ? (FolderTree.CurrentFolder?.Count ?? _totalInScopeCount) : _totalLibraryCount);

    public bool CanUseFiles => StorageService.IsAvailable;

    public string? Filter
    {
        get => _filter;
        set { this.RaiseAndSetIfChanged(ref _filter, value); RaiseFilters(); Rebuild(); }
    }

    public CardBand Band
    {
        get => _band;
        set
        {
            if (_band == value) return;
            this.RaiseAndSetIfChanged(ref _band, value);
            this.RaisePropertyChanged(nameof(IsBandAll));
            this.RaisePropertyChanged(nameof(IsBandHf));
            this.RaisePropertyChanged(nameof(IsBandLf));
            RaiseFilters();
            Rebuild();
        }
    }

    // One per segment of the frequency switch; unchecking a segment is the other one's job.
    public bool IsBandAll { get => _band == CardBand.All; set { if (value) Band = CardBand.All; } }
    public bool IsBandHf { get => _band == CardBand.Hf; set { if (value) Band = CardBand.Hf; } }
    public bool IsBandLf { get => _band == CardBand.Lf; set { if (value) Band = CardBand.Lf; } }

    /// <summary>“All types” and the types of the saved cards on the chosen frequency.</summary>
    public ObservableCollection<CardTypeOption> TypeOptions { get; } = [CardTypeOption.Any];

    public CardTypeOption? TypeFilter
    {
        get => _typeFilter;
        set
        {
            // The combo drops its selection while the options are rebuilt; Rebuild restores it.
            if (_rebuilding || value is null || value == _typeFilter) return;
            _typeFilter = value;
            this.RaisePropertyChanged();
            RaiseFilters();
            Rebuild();
        }
    }

    public IReadOnlyList<CardSort> SortModes { get; } = Enum.GetValues<CardSort>();

    public CardSort Sort
    {
        get => _sort;
        set
        {
            if (_sort == value) return;
            this.RaiseAndSetIfChanged(ref _sort, value);
            this.RaisePropertyChanged(nameof(CanReorder));
            SaveSort(value);
            Rebuild();
        }
    }

    /// <summary>Cards can be dragged into place only in the library's own order.</summary>
    public bool CanReorder => _sort == CardSort.Manual;

    /// <summary>The list is narrowed by search, frequency or type.</summary>
    public bool HasFilters => !string.IsNullOrWhiteSpace(_filter) || _band != CardBand.All || _typeFilter.Tag is not null;

    public ICommand ResetFiltersCommand { get; }

    private void RaiseFilters() => this.RaisePropertyChanged(nameof(HasFilters));

    private void ResetFilters()
    {
        _filter = null;
        _band = CardBand.All;
        _typeFilter = CardTypeOption.Any;
        foreach (var name in new[] { nameof(Filter), nameof(Band), nameof(IsBandAll), nameof(IsBandHf), nameof(IsBandLf) })
            this.RaisePropertyChanged(name);
        RaiseFilters();
        Rebuild();
    }

    private bool MatchesBand(CardSave card) => _band switch
    {
        CardBand.Hf => card.Sense == TagSenseType.Hf,
        CardBand.Lf => card.Sense == TagSenseType.Lf,
        _ => true,
    };

    private const string SortSetting = "cardsSort";
    internal const string DesfireExpandedSetting = "cardsDesfireExpanded";

    private static CardSort LoadSort()
    {
        var saved = AppSettings.GetString(SortSetting);
        return Enum.TryParse<CardSort>(saved, out var sort) ? sort : CardSort.Name;
    }

    private static void SaveSort(CardSort sort)
    {
        AppSettings.Set(SortSetting, sort.ToString());
    }

    public bool DesfireExpanded
    {
        get => _desfireExpanded;
        set
        {
            if (_desfireExpanded == value) return;
            this.RaiseAndSetIfChanged(ref _desfireExpanded, value);
            AppSettings.Set(DesfireExpandedSetting, value);
        }
    }

    private static bool LoadDesfireExpanded() => AppSettings.GetBool(DesfireExpandedSetting, fallback: true);

    private void ExpandDesfireTemporarily()
    {
        if (_desfireExpanded) return;
        _desfireExpanded = true;
        this.RaisePropertyChanged(nameof(DesfireExpanded));
    }

    private void ResetDesfireExpanded()
    {
        var saved = LoadDesfireExpanded();
        if (_desfireExpanded == saved) return;
        _desfireExpanded = saved;
        this.RaisePropertyChanged(nameof(DesfireExpanded));
    }

    IList IReorderableList.ReorderItems => Cards;
    string IReorderableList.ReorderKey(object item) => ((CardItemViewModel)item).Id;
    void IReorderableList.OpenItem(object item) => Selected = (CardItemViewModel)item;

    /// <summary>Moves a card within the list while it is dragged; <see cref="CommitOrder"/> saves the result.</summary>
    public void MoveItem(int from, int to)
    {
        if (!CanReorder || from == to || from < 0 || to < 0 || from >= Cards.Count || to >= Cards.Count) return;
        _rebuilding = true;
        try { Cards.Move(from, to); }
        finally { _rebuilding = false; }
        // The list may have dropped its highlight while the item moved.
        RaiseSelectionChanged();
    }

    /// <summary>Saves the dragged order of the shown cards to the library.</summary>
    public void CommitOrder()
    {
        if (CanReorder && _library.IsReady)
            RunAsyncOrSyncInTests(() => _library.ReorderAsync(Cards.Select(c => c.Id).ToList()));
    }

    private void CommitFolderOrder(IReadOnlyList<string> ids)
    {
        if (CanReorder && _library.IsReady)
            RunAsyncOrSyncInTests(() => _library.ReorderAsync(ids));
    }

    /// <summary>The saved card open in the editor; selecting one leaves “add a card”.</summary>
    /// <remarks>Picking another card while the open one has unsaved work asks first.</remarks>
    public CardItemViewModel? Selected
    {
        get => _selected;
        set
        {
            // Detaching the view can clear the list selection. Only an actual card pick
            // changes the editor; closing it goes through CloseCommand instead.
            if (value is null) return;
            if (ReferenceEquals(value, _selected)) return;
            // Clearing the list during a rebuild resets the ListBox selection; Rebuild restores it itself.
            if (_rebuilding) return;
            if (HasUnsavedWork)
            {
                LeaveThen(() => SetSelected(value));
                // The list has already moved its highlight; put it back on the open card.
                Avalonia.Threading.Dispatcher.UIThread.Post(RaiseSelectionChanged);
                return;
            }
            SetSelected(value);
        }
    }

    /// <summary>Opens a saved card in the editor (asked from another page), clearing filters that hide it.</summary>
    public void OpenCard(string id) => LeaveThen(() => RunAsyncOrSyncInTests(() => OpenCardAsync(id)));

    public bool IsWriteDialogOpen
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ICommand CloseWriteDialogCommand { get; }

    public Task OpenWriteDialogAsync(string id)
    {
        IsWriteDialogOpen = true;
        var opening = Task.CompletedTask;
        LeaveThen(() =>
        {
            Action = CardAction.None;
            opening = RunAsync(async () =>
            {
                var card = await _library.GetCardAsync(id);
                if (!IsWriteDialogOpen) return;
                if (card is null) throw new InvalidOperationException(Strings.Cards_NotFound);
                if (!card.Tag.CanWriteToTag()) throw new InvalidOperationException(Strings.Cards_CannotWriteType);
                await SetSelectedAsync(new CardItemViewModel(card));
                if (!IsWriteDialogOpen) return;
                Toggle(CardAction.Write);
            });
        });
        return opening;
    }

    public async Task CloseWriteDialogAsync()
    {
        try
        {
            WriteRecovery.Cancel();
            if (WriteRecovery.RunningTask is { IsCompleted: false } recovery) await recovery;
            CancelWrite();
            await _writeTask;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Closing write dialog failed", ex);
            ReportError(ex.Message);
        }
        finally
        {
            if (IsConfirmingLeave) ResolveLeave(run: false);
            _afterSlotUpdate = null;
            Action = CardAction.None;
            IsWriteDialogOpen = false;
        }
    }

    /// <summary>Review a slot snapshot as a new card without adding it to the library.</summary>
    public void OpenUnsavedCard(CardSave card) => LeaveThen(() => RunAsyncOrSyncInTests(() => OpenUnsavedCardAsync(card)));

    internal void BeginExternalCardLoad()
    {
        if (!IsHeadlessTest && !HasUnsavedWork) BeginLoadingCard();
    }

    internal void CancelExternalCardLoad()
    {
        if (_isLoadingCard && _openSelectionCts is null) IsLoadingCard = false;
    }

    private void CancelPendingCardOpen()
    {
        _openSelectionCts?.Cancel();
        _openSelectionCts?.Dispose();
        _openSelectionCts = null;
    }

    private void BeginLoadingCard(CancellationTokenSource? cts = null)
    {
        CancelPendingCardOpen();
        _openSelectionCts = cts;
        IsLoadingCard = true;
        if (_selected is not null)
        {
            _selected = null;
            RaiseSelectionChanged();
        }
        Action = CardAction.None;
        SetSlotUpdate(null);
        if (_pane == CardsPane.Add) ResetAddState();
        _openedCard = null;
        Form = null;
        Pane = CardsPane.None;
    }

    private async Task OpenUnsavedCardAsync(CardSave card)
    {
        var cts = new CancellationTokenSource();
        var ct = cts.Token;
        if (!IsHeadlessTest)
        {
            BeginLoadingCard(cts);
        }
        else
        {
            CancelPendingCardOpen();
            _openSelectionCts = cts;
            BeginAdd();
        }
        try
        {
            var copy = card.Clone();
            await RememberCardKeysAsync(copy);
            var (form, keySources) = await PrepareCardEditorAsync(copy, restrictType: false, sameFrequency: true, ct);
            if (ct.IsCancellationRequested) return;
            CommitLoadedCard(copy, form, CardsPane.Add, keySources, scannedAts: copy.Ats.ToArray());
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(_openSelectionCts, cts))
            {
                IsLoadingCard = false;
                DiagnosticLog.Record("Opening unsaved card failed", ex);
                ReportError(ex.Message);
            }
        }
    }

    public async Task OpenCardAsync(string id)
    {
        if (!_library.IsReady)
        {
            _pendingOpenCardId = id;
            return;
        }
        _pendingOpenCardId = null;
        CancellationTokenSource? cts = null;
        if (!IsHeadlessTest)
        {
            cts = new CancellationTokenSource();
            BeginLoadingCard(cts);
        }
        try
        {
            var ct = cts?.Token ?? CancellationToken.None;
            if (await _library.GetSummaryAsync(id, ct) is not { } summary)
            {
                if (cts is null || ReferenceEquals(_openSelectionCts, cts)) IsLoadingCard = false;
                return;
            }
            if (ct.IsCancellationRequested) return;
            var visible = Cards.FirstOrDefault(c => c.Id == id) ?? _folderNodes.FindVisibleItem(id);
            if (visible is null)
            {
                await FolderTree.ShowAsync(summary.Folder);
                if (ct.IsCancellationRequested) return;
                ResetFilters();
                await RebuildAsync(ensureIncludedId: id);
                if (ct.IsCancellationRequested) return;
                visible = Cards.FirstOrDefault(c => c.Id == id) ?? _folderNodes.FindVisibleItem(id);
            }
            await SetSelectedAsync(visible ?? new CardItemViewModel(summary));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (cts is null || ReferenceEquals(_openSelectionCts, cts))
            {
                IsLoadingCard = false;
                DiagnosticLog.Record("Opening card failed", ex);
                ReportError(ex.Message);
            }
        }
    }

    private async Task SelectByIdAsync(string id)
    {
        await RebuildAsync();
        await SetSelectedAsync(Cards.FirstOrDefault(c => c.Id == id) ?? _folderNodes.FindVisibleItem(id));
    }

    private void SetSelected(CardItemViewModel? value) =>
        RunAsyncOrSyncInTests(() => SetSelectedAsync(value));

    private async Task SetSelectedAsync(CardItemViewModel? value)
    {
        if (ReferenceEquals(value, _selected) && !_isLoadingCard && (value is null || (_form is not null && _pane == CardsPane.Card)))
            return;
        CancelPendingCardOpen();

        this.RaiseAndSetIfChanged(ref _selected, value, nameof(Selected));
        this.RaisePropertyChanged(nameof(SelectedInRoot));
        _folderNodes.SyncSelections();
        Action = CardAction.None;
        // Moving to another card or closing the editor answers the slot question with “no”.
        SetSlotUpdate(null);
        if (value is null)
        {
            IsLoadingCard = false;
            _openedCard = null;
            if (_pane == CardsPane.Card)
            {
                Form = null;
                Pane = CardsPane.None;
            }
            RaiseCardInfo();
            RebuildTargets();
            return;
        }

        // Leaving the add pane drops the scan (and stops a dump still in flight).
        if (_pane == CardsPane.Add) ResetAddState();
        // Once saved, a card entered by hand is read and recovered like any other.
        _isManual = false;

        var cts = _openSelectionCts = new CancellationTokenSource();
        var ct = cts.Token;
        if (!IsHeadlessTest)
        {
            IsLoadingCard = true;
            _openedCard = null;
            Form = null;
            Pane = CardsPane.None;
        }

        try
        {
            var card = value.LoadedCard ?? await _library.GetCardAsync(value.Id, ct);
            if (ct.IsCancellationRequested || _selected?.Id != value.Id) return;
            if (card is null)
            {
                await SetSelectedAsync(null);
                return;
            }
            var (form, keySources) = await PrepareCardEditorAsync(card, restrictType: true, sameFrequency: false, ct);
            if (ct.IsCancellationRequested || _selected?.Id != value.Id) return;
            CommitLoadedCard(card, form, CardsPane.Card, keySources);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(_openSelectionCts, cts))
            {
                IsLoadingCard = false;
                DiagnosticLog.Record("Opening card failed", ex);
                ReportError(ex.Message);
            }
        }
    }

    private async Task<(CardEditorViewModel Form, PreloadedKeySources? KeySources)> PrepareCardEditorAsync(
        CardSave card, bool restrictType, bool sameFrequency, CancellationToken ct)
    {
        var form = new CardEditorViewModel(card, restrictType: restrictType, sameFrequency: sameFrequency, deferParse: true);
        var parseTask = form.ParserResults.ParseAsync(form.Draft(), ct);
        var keySourcesTask = PreloadKeySourcesAsync(card, ct);
        await Task.WhenAll(parseTask, keySourcesTask);
        return (form, await keySourcesTask);
    }

    private void CommitLoadedCard(CardSave card, CardEditorViewModel form, CardsPane pane,
        PreloadedKeySources? keySources, byte[]? scannedAts = null)
    {
        _openedCard = pane == CardsPane.Card ? card : null;
        if (pane == CardsPane.Add) ResetAddState();
        if (scannedAts is not null) _scannedAts = scannedAts;
        _isManual = false;
        _preloadedKeySources = keySources;
        try
        {
            Pane = pane;
            Form = form;
            IsLoadingCard = false;
        }
        finally
        {
            _preloadedKeySources = null;
        }
        RaiseCardInfo();
        RebuildTargets();
    }

    // ---- Leaving unsaved work -------------------------------------------

    private Action? _pendingLeave;

    /// <summary>The open card (saved and edited, or new) would be lost by navigating away.</summary>
    public bool HasUnsavedWork => _pane switch
    {
        CardsPane.Card => _form?.IsDirty == true,
        CardsPane.Add => IsNewCardUnsaved,
        _ => false,
    };

    /// <summary>Runs <paramref name="next"/> now, or holds it until the user saves or discards.</summary>
    private void LeaveThen(Action next)
    {
        if (!HasUnsavedWork) { next(); return; }
        _pendingLeave = next;
        this.RaisePropertyChanged(nameof(IsConfirmingLeave));
        this.RaisePropertyChanged(nameof(LeaveText));
        this.RaisePropertyChanged(nameof(IsAsking));
    }

    private void ResolveLeave(bool run)
    {
        var next = _pendingLeave;
        _pendingLeave = null;
        this.RaisePropertyChanged(nameof(IsConfirmingLeave));
        this.RaisePropertyChanged(nameof(IsAsking));
        if (!run) return;
        // Saving may have raised the slot-update question; leave once it is answered.
        if (_slotUpdate is not null) _afterSlotUpdate = next;
        else next?.Invoke();
    }

    /// <summary>Asking whether to save before switching card, closing or starting a new one.</summary>
    public bool IsConfirmingLeave => _pendingLeave is not null;

    /// <summary>A question or a dialog waits for an answer.</summary>
    public bool IsAsking => IsConfirmingLeave || IsConfirmingDelete || IsAskingSlotUpdate || IsSlotsOpen || IsSlotLoadOpen
        || IsQrOpen || IsSendOpen || IsHistoryOpen || IsConfirmingBlock0;

    public string LeaveText => _pane == CardsPane.Add
        ? Strings.Cards_SaveNewBeforeLeaving
        : string.Format(Strings.Common_SaveChangesTo, _selected?.Name);

    public ICommand SaveAndLeaveCommand { get; }
    public ICommand DiscardAndLeaveCommand { get; }
    public ICommand StayCommand { get; }

    public CardEditorViewModel? Form
    {
        get => _form;
        private set
        {
            var previousId = _form?.Id;
            if (_form is not null) _form.PropertyChanged -= OnFormPropertyChanged;
            // Another card (or the saved state of this one): an earlier save error is moot.
            // Its library check, if any, follows the scan that opened it.
            if (!ReferenceEquals(_form, value))
            {
                ClearSaveError();
                _scanMatchesChecked = false;
                if (!_applyingDump) ClearCardInspection();
                if (value is null || !string.Equals(previousId, value.Id, StringComparison.Ordinal))
                    ResetDesfireExpanded();
            }
            this.RaiseAndSetIfChanged(ref _form, value);
            this.RaisePropertyChanged(nameof(RecoverySelectedSector));
            if (_form is not null) _form.PropertyChanged += OnFormPropertyChanged;
            if (!_applyingDump) InitializeDumpFromForm();
            this.RaisePropertyChanged(nameof(IsCardDirty));
            this.RaisePropertyChanged(nameof(ShowEditor));
            this.RaisePropertyChanged(nameof(ShowMemoryEditor));
            RaiseMemoryView();
            RaiseAddStage();
            RaiseCardInfo();
            RebuildTargets();
        }
    }

    private void OnFormPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        var identityEdit = e.PropertyName is nameof(CardEditorViewModel.Uid) or nameof(CardEditorViewModel.Sak)
            or nameof(CardEditorViewModel.Atqa) or nameof(CardEditorViewModel.Ats);
        if (!_applyingDump && (identityEdit || e.PropertyName == nameof(CardEditorViewModel.Tag)))
            ClearCardInspection();
        if (e.PropertyName == nameof(CardEditorViewModel.SelectedSector))
            this.RaisePropertyChanged(nameof(RecoverySelectedSector));
        if (e.PropertyName == nameof(CardEditorViewModel.Memory))
            this.RaisePropertyChanged(nameof(ShowMemoryEditor));
        if (e.PropertyName is nameof(CardEditorViewModel.Name) or nameof(CardEditorViewModel.Tag)
            or nameof(CardEditorViewModel.Uid) or nameof(CardEditorViewModel.Sak)
            or nameof(CardEditorViewModel.Atqa) or nameof(CardEditorViewModel.Ats))
            RaiseMfkey32Availability(refreshSessions: false);
        if (e.PropertyName == nameof(CardEditorViewModel.UidError))
            this.RaisePropertyChanged(nameof(WriteCardIdError));
        // The card actions follow its type and memory as they are edited.
        if (e.PropertyName == nameof(CardEditorViewModel.Tag))
        {
            RaiseCardInfo();
            RebuildTargets();
            InitializeDumpFromForm();
            RaiseMemoryView();
        }
        else if (e.PropertyName == nameof(CardEditorViewModel.HasDesfireSnapshot))
        {
            this.RaisePropertyChanged(nameof(CanAssignSelected));
            this.RaisePropertyChanged(nameof(AssignTip));
        }
        else if (e.PropertyName == nameof(CardEditorViewModel.HasData))
        {
            this.RaisePropertyChanged(nameof(CanExportDump));
            this.RaisePropertyChanged(nameof(CanSaveKeys));
            this.RaisePropertyChanged(nameof(CanSaveMetrodroidKeys));
        }
        // HasData is raised on every memory edit. MIFARE Classic picks up typed trailer keys from it;
        // for Ultralight only a change of it restarts the dump section, which would otherwise
        // rebuild (and scroll to) the page strip on each edit, e.g. of the password settings.
        if (!_applyingDump && ((e.PropertyName == nameof(CardEditorViewModel.HasData)
                && (!IsUltralightDump || _form?.HasData != _hasDump))
            || identityEdit))
            InitializeDumpFromForm(editing: true);
        else if (!_applyingDump && _classicDump is null && _form?.IsMifareClassic == true
            && e.PropertyName == nameof(CardEditorViewModel.Name))
            InitializeDumpFromForm(editing: true);
        // A new card checked against the library is checked again as its UID or memory changes,
        // e.g. a scanned card given a random UID is no longer the saved one.
        if (_scanMatchesChecked && !_applyingDump && IsEditingNew && _form is { } edited
            && e.PropertyName is nameof(CardEditorViewModel.Uid) or nameof(CardEditorViewModel.HasData))
            RunAsyncOrSyncInTests(() => SetScanMatchesAsync(edited.Draft(), debounce: true));
        if (e.PropertyName != nameof(CardEditorViewModel.IsDirty)) return;
        this.RaisePropertyChanged(nameof(IsCardDirty));
        // Editing again supersedes the question about the previous save.
        if (_form?.IsDirty == true && _slotUpdate is not null) SetSlotUpdate(null);
    }

    /// <summary>A saved card is open and has unsaved edits (drives the save bar).</summary>
    public bool IsCardDirty => _pane == CardsPane.Card && _form?.IsDirty == true;

    public CardsPane Pane
    {
        get => _pane;
        private set
        {
            if (_pane == CardsPane.Scan && value != CardsPane.Scan) _ = ContinuousScan.StopAsync();
            this.RaiseAndSetIfChanged(ref _pane, value);
            this.RaisePropertyChanged(nameof(IsAdding));
            this.RaisePropertyChanged(nameof(IsContinuousScan));
            this.RaisePropertyChanged(nameof(ShowMfkey32));
            this.RaisePropertyChanged(nameof(IsCardOpen));
            this.RaisePropertyChanged(nameof(HasPane));
            this.RaisePropertyChanged(nameof(IsCardDirty));
            RaiseAddStage();
            // Open actions belong to the card that was open.
            Action = CardAction.None;
            RaiseCardInfo();
            RebuildTargets();
        }
    }

    /// <summary>A card editor is loading its full data in the background before being displayed.</summary>
    public bool IsLoadingCard
    {
        get => _isLoadingCard;
        private set
        {
            if (_isLoadingCard == value) return;
            this.RaiseAndSetIfChanged(ref _isLoadingCard, value);
            this.RaisePropertyChanged(nameof(HasPane));
            this.RaisePropertyChanged(nameof(HasActivity));
            this.RaisePropertyChanged(nameof(ShowCardHeader));
            this.RaisePropertyChanged(nameof(ShowEditor));
            this.RaisePropertyChanged(nameof(ShowMemoryEditor));
        }
    }

    public override bool HasActivity => base.HasActivity || _isLoadingCard;

    /// <summary>A card (saved or new) is open: its color, name and actions stay above the scrolling editor.</summary>
    public bool ShowCardHeader => !_isLoadingCard && (IsCardOpen || IsEditingNew);

    public bool IsAdding => _pane == CardsPane.Add;

    public bool IsContinuousScan => _pane == CardsPane.Scan;

    /// <summary>Adding, nothing scanned or imported yet: the source buttons are offered.</summary>
    public bool IsPickingSource => _pane == CardsPane.Add && _form is null;

    /// <summary>
    /// Adding, and the new card is open in the editor. Leaving it (another card, close)
    /// asks to save or discard it first.
    /// </summary>
    public bool IsEditingNew => _pane == CardsPane.Add && _form is not null;

    /// <summary>
    /// The new card is not in the library yet: the save bar is offered and leaving asks first.
    /// A scan matching a saved card has nothing to lose, so neither happens.
    /// </summary>
    public bool IsNewCardUnsaved => IsEditingNew && !HasScanMatches;

    /// <summary>The page that opened this card directly, if Back should return there.</summary>
    public string? BackPageTitle
    {
        get;
        internal set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HeaderBackTip));
        }
    }

    /// <summary>Back returns to the caller, source selection, or library list.</summary>
    public string HeaderBackTip => BackPageTitle is { } title
        ? string.Format(Strings.Common_BackTo, title)
        : IsEditingNew
        ? string.Format(Strings.Common_BackTo, Strings.Cards_AddACard)
        : Strings.Common_BackToTheList;

    private void RaiseAddStage()
    {
        this.RaisePropertyChanged(nameof(HeaderBackTip));
        this.RaisePropertyChanged(nameof(IsPickingSource));
        this.RaisePropertyChanged(nameof(IsEditingNew));
        this.RaisePropertyChanged(nameof(IsNewCardUnsaved));
        this.RaisePropertyChanged(nameof(ShowCardHeader));
    }

    public bool IsCardOpen => _pane == CardsPane.Card;

    /// <summary>The right-hand pane is in use; on phones it replaces the list.</summary>
    public bool HasPane => _pane != CardsPane.None || _isLoadingCard;

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isConnected, value);
            RaiseDumpToolbar();
            MifareWrite?.RaiseHostStateChanged();
        }
    }

    public string? ProgressText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>Current operation shown on the first progress line; null when idle.</summary>
    public string? DumpProgressText
    {
        get;
        private set
        {
            if (field is null && value is not null) _autoRecoveryNotice = null;
            this.RaiseAndSetIfChanged(ref field, value);
            DumpProgressDetail = null;
            RaiseDumpToolbar();
            if (value is null) SetDumpKeyProgress(0, 0);
        }
    }

    public bool IsDumpProgressSuccess
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsDumpProgressError
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>Target and counters shown on the second progress line.</summary>
    public string? DumpProgressDetail
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    private int _dumpKeyTried;
    private int _dumpKeyTotal;

    /// <summary>Candidate keys tried so far for the key a MIFARE Classic dump is searching.</summary>
    public int DumpKeyTried
    {
        get => _dumpKeyTried;
        private set => this.RaiseAndSetIfChanged(ref _dumpKeyTried, value);
    }

    /// <summary>Candidate keys in the search; 0 when no key search is under way.</summary>
    public int DumpKeyTotal
    {
        get => _dumpKeyTotal;
        private set => this.RaiseAndSetIfChanged(ref _dumpKeyTotal, value);
    }

    public bool HasDumpKeyProgress => _dumpKeyTotal > 0;

    public string DumpKeyProgressTip => string.Format(Strings.Common_KeysTriedOf, _dumpKeyTried, _dumpKeyTotal);

    private void SetDumpKeyProgress(int tried, int total)
    {
        DumpKeyTotal = total;
        DumpKeyTried = tried;
        this.RaisePropertyChanged(nameof(HasDumpKeyProgress));
        this.RaisePropertyChanged(nameof(DumpKeyProgressTip));
    }

    /// <summary>
    /// The MIFARE Classic dump sector grid: one entry per sector, each drawn as a key A / key B
    /// square pair by <see cref="Controls.SectorKeyGrid"/>. Initialized on scan and kept across methods.
    /// </summary>
    public ObservableCollection<DumpSectorRow> DumpSectors { get; } = [];

    public bool HasDumpSectors => DumpSectors.Count > 0;

    /// <summary>Builds empty (unknown) sectors for a card of <paramref name="blockCount"/> blocks.</summary>
    private void ResetDumpSectors(int blockCount)
    {
        if (DumpSectors.Count > 0) DumpSectors.Clear();
        for (var s = 0; MifareClassic.SectorFirstBlock(s) < blockCount; s++)
            DumpSectors.Add(new DumpSectorRow(s));
        this.RaisePropertyChanged(nameof(HasDumpSectors));
    }

    /// <summary>The first Pending tick (covering the whole card) sizes the sector grid.</summary>
    private void OnDumpSectorBlock(MifareBlockProgress p)
    {
        if (p is { State: MifareBlockState.Pending, First: 0 } && DumpSectors.Count == 0) ResetDumpSectors(p.Count);
        if (p.State == MifareBlockState.Reading)
        {
            SetDumpKeyProgress(0, 0);
            var sector = MifareClassic.SectorOfBlock(p.First);
            DumpProgressText = p.Count == 1 ? Strings.Cards_ReadingCard : Strings.Cards_PreparingSector;
            DumpProgressDetail = string.Format(Strings.Cards_SectorBlock, sector, p.First);
        }
        RefreshDumpReadState();
    }

    private void RefreshDumpReadState()
    {
        if (_classicDump is not { } dump) return;
        foreach (var sector in DumpSectors) sector.UpdateReadState(dump);
    }

    private void OnDumpKey(MifareKeyProgress p)
    {
        if (p.Sector < 0 || p.Sector >= DumpSectors.Count) return;
        if (_dumpSectorControl?.IsDeferred(p.Sector) == true && p.Phase != MifareKeyPhase.Found) return;
        DumpSectors[p.Sector].ApplyKey(p);
        UpdateRecoveryMethods();
        var key = p.KeyType == MfKeyType.A ? "A" : "B";
        var current = p.Phase == MifareKeyPhase.Searching ? Math.Min(p.Tried + 1, p.Total) : p.Tried;
        var detail = string.Format(Strings.Recovery_KeyProgress, current, p.Total);
        DumpProgressText = p.Phase switch
        {
            MifareKeyPhase.Found => Strings.Common_DictKeyFound,
            MifareKeyPhase.NotFound => Strings.Common_DictKeyNotFound,
            _ => Strings.Common_CheckingDictKeys,
        };
        DumpProgressDetail = p.IsBatch
            ? string.Format(Strings.Cards_CheckingKey, current, p.Total)
            : string.Format(Strings.Recovery_SectorKeyDetail, p.Sector, key, detail);
        IsDumpProgressSuccess = p.Phase == MifareKeyPhase.Found;
        IsDumpProgressError = p.Phase == MifareKeyPhase.NotFound;
        SetDumpKeyProgress(p.Tried, p.Total);
    }

    /// <summary>
    /// Read state of every Ultralight / NTAG page, drawn by the block strip; kept after the dump.
    /// Replaced with a new array on each change so the strip redraws.
    /// </summary>
    public IReadOnlyList<MifareBlockState> DumpBlockStates
    {
        get => _dumpBlockStates;
        private set
        {
            if (_dumpBlockStates.SequenceEqual(value)) return;
            this.RaiseAndSetIfChanged(ref _dumpBlockStates, value);
            this.RaisePropertyChanged(nameof(HasDumpBlocks));
        }
    }

    public bool HasDumpBlocks => _dumpBlockStates.Count > 0;

    private void OnDumpBlocks(MifareBlockProgress p)
    {
        if (p is { State: MifareBlockState.Pending, First: 0 })
        {
            ResetDumpBlocks(p.Count);
            return;
        }
        SetDumpBlocks(p.First, p.Count, p.State);
    }

    private void SetDumpBlocks(int first, int count, MifareBlockState state, MifareBlockState? onlyFrom = null) =>
        DumpBlockStates = WithBlocks(_dumpBlockStates, first, count, state, onlyFrom);

    private void ResetDumpBlocks(int count) => DumpBlockStates = new MifareBlockState[count];

    public ICommand AddCommand { get; }
    public ICommand CloseCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand DiscardCommand { get; }

    public override Task OnActivatedAsync()
    {
        WriteT55xxKeys.Refresh();
        IsConnected = _device.State == ConnectionState.Connected;
        return IsConnected && !IsContinuousScan ? RefreshSlotsAsync() : Task.CompletedTask;
    }

    private bool _rebuilding;

    private async Task OnLibraryStateChangedAsync()
    {
        if (_library.IsReady)
        {
            if (_pendingRebuild || Cards.Count == 0)
            {
                _pendingRebuild = false;
                await RebuildAsync();
            }
            if (_pendingOpenCardId is { } openId)
            {
                _pendingOpenCardId = null;
                await OpenCardAsync(openId);
            }
        }
        else if (_library.LoadError is { } err)
        {
            ReportError(err);
        }
    }

    private async Task OnDictionariesStateChangedAsync()
    {
        if (_dictionaries.IsReady && (_pendingKeyRebuild || DumpKeySources.Count == 0))
        {
            _pendingKeyRebuild = false;
            await RebuildKeySourcesAsync();
            await RebuildKeysTargetsAsync();
        }
    }

    private void Rebuild() =>
        RunAsyncOrSyncInTests(() => PendingRefresh = RebuildAsync());

    private static CardSortOrder ToSortOrder(CardSort sort) => sort switch
    {
        CardSort.Name => CardSortOrder.Name,
        CardSort.NameDesc => CardSortOrder.NameDesc,
        CardSort.Type => CardSortOrder.Type,
        CardSort.TypeDesc => CardSortOrder.TypeDesc,
        CardSort.AddedDesc => CardSortOrder.AddedDesc,
        CardSort.AddedAsc => CardSortOrder.AddedAsc,
        _ => CardSortOrder.Manual,
    };

    private CardQuery BuildQuery(string? folder = null, bool includeSubfolders = false, bool ignoreTextFilter = false) => new(
        Folder: folder ?? FolderTree.Location,
        Filter: ignoreTextFilter ? null : _filter,
        SenseFilter: _band switch { CardBand.Hf => TagSenseType.Hf, CardBand.Lf => TagSenseType.Lf, _ => null },
        TagFilter: _typeFilter.Tag,
        Sort: ToSortOrder(_sort),
        UnnamedLabel: Strings.Common_NoName,
        IncludeSubfolders: includeSubfolders);

    private async Task<IReadOnlyList<CardItemViewModel>> QueryFolderCardsAsync(string folder, bool ignoreTextFilter, CancellationToken ct)
    {
        if (!_library.IsReady) return [];
        var page = await _library.QueryPageAsync(BuildQuery(folder: folder, includeSubfolders: false, ignoreTextFilter: ignoreTextFilter), 0, int.MaxValue, ct);
        return page.Items.Select(s => new CardItemViewModel(s)).ToArray();
    }

    private void ToggleFolderNode(CardFolderNodeViewModel node) =>
        RunAsyncOrSyncInTests(() => ToggleFolderNodeAsync(node));

    private async Task ToggleFolderNodeAsync(CardFolderNodeViewModel node)
    {
        try
        {
            await _folderNodes.ToggleExpandAsync(node, HasFilters, () => RebuildAsync(), CancellationToken.None);
            node.SyncSelectionRecursive();
            this.RaisePropertyChanged(nameof(HasFolderNodes));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Expanding card folder failed", ex);
            ReportError(ex.Message);
        }
    }

    internal async Task RebuildAsync(string? ensureIncludedId = null)
    {
        if (!_library.IsReady)
        {
            _pendingRebuild = true;
            _totalInScopeCount = 0;
            _totalLibraryCount = 0;
            RaiseListStateProperties();
            return;
        }

        _pendingRebuild = false;
        _rebuildCts?.Cancel();
        _rebuildCts?.Dispose();
        var cts = _rebuildCts = new CancellationTokenSource();
        var ct = cts.Token;
        var generation = ++_rebuildGeneration;
        var selectedId = _selected?.Id;

        try
        {
            await FolderTree.RebuildAsync();
            if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;

            var senseFilter = _band switch { CardBand.Hf => TagSenseType.Hf, CardBand.Lf => TagSenseType.Lf, _ => (TagSenseType?)null };
            var tags = await _library.GetTagOptionsAsync(senseFilter, ct);
            if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;

            var tagFilterReset = ApplyTypeOptions(tags);
            var scope = FolderTree.Location;
            var hasFilters = HasFilters;
            _folderNodes.UpdateFilterKey(hasFilters ? $"{_filter}|{_band}|{_typeFilter.Tag}|{scope}" : $"|{scope}");

            var page = await _library.QueryPageAsync(BuildQuery(folder: scope, includeSubfolders: hasFilters), 0, int.MaxValue, ct);
            if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;

            IReadOnlyList<CardSummary> items = page.Items;
            if (ensureIncludedId is not null && items.All(c => c.Id != ensureIncludedId))
            {
                var target = await _library.GetSummaryAsync(ensureIncludedId, ct);
                if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;
                if (target is not null)
                    items = items.Append(target).ToArray();
            }

            _totalInScopeCount = page.TotalInScopeCount;
            _totalLibraryCount = page.TotalLibraryCount;

            if (!hasFilters)
            {
                _rebuilding = true;
                try
                {
                    Cards.ReplaceAll(items.Select(s => new CardItemViewModel(s)));
                }
                finally { _rebuilding = false; }

                await _folderNodes.RebuildNormalAsync(scope, ct);
                if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;
            }
            else
            {
                var directItems = new List<CardItemViewModel>();
                var matchedByFolder = new Dictionary<string, List<CardItemViewModel>>(StringComparer.Ordinal);
                foreach (var summary in items)
                {
                    var vm = new CardItemViewModel(summary);
                    if (string.Equals(summary.Folder, scope, StringComparison.Ordinal))
                    {
                        directItems.Add(vm);
                    }
                    else
                    {
                        if (!matchedByFolder.TryGetValue(summary.Folder, out var list))
                            matchedByFolder[summary.Folder] = list = [];
                        list.Add(vm);
                    }
                }

                var hasText = !string.IsNullOrWhiteSpace(_filter);
                var hasNonText = _band != CardBand.All || _typeFilter.Tag is not null;
                Dictionary<string, List<CardItemViewModel>>? nonTextByFolder = null;
                if (hasText && hasNonText)
                {
                    var trimmed = _filter!.Trim();
                    var anyFolderNameMatches = FolderTree.Folders.Any(f =>
                        f.Path.Length > 0
                        && (scope.Length == 0 || (FolderPath.IsWithin(f.Path, scope) && !FolderPath.Same(f.Path, scope)))
                        && FolderPath.Name(f.Path).Contains(trimmed, StringComparison.OrdinalIgnoreCase));
                    if (anyFolderNameMatches)
                    {
                        var nonTextPage = await _library.QueryPageAsync(
                            BuildQuery(folder: scope, includeSubfolders: true, ignoreTextFilter: true), 0, int.MaxValue, ct);
                        if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;
                        nonTextByFolder = new Dictionary<string, List<CardItemViewModel>>(StringComparer.Ordinal);
                        foreach (var summary in nonTextPage.Items)
                        {
                            if (string.Equals(summary.Folder, scope, StringComparison.Ordinal)) continue;
                            if (!nonTextByFolder.TryGetValue(summary.Folder, out var list))
                                nonTextByFolder[summary.Folder] = list = [];
                            list.Add(new CardItemViewModel(summary));
                        }
                    }
                }

                _rebuilding = true;
                try
                {
                    Cards.ReplaceAll(directItems);
                }
                finally { _rebuilding = false; }

                await _folderNodes.RebuildFilteredAsync(scope, _filter, hasNonText, matchedByFolder, nonTextByFolder, ct);
                if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;
            }

            if (tagFilterReset) RaiseFilters();
            this.RaisePropertyChanged(nameof(TypeFilter));

            await RestoreSelectionAfterRebuildAsync(selectedId, ct);
            if (ct.IsCancellationRequested || generation != _rebuildGeneration) return;
            RaiseListStateProperties();
        }
        catch (OperationCanceledException) { }
    }

    private async Task RestoreSelectionAfterRebuildAsync(string? selectedId, CancellationToken ct)
    {
        if (selectedId is null || _selected?.Id != selectedId) return;

        var inList = Cards.FirstOrDefault(c => c.Id == selectedId) ?? _folderNodes.FindVisibleItem(selectedId);
        CardItemViewModel? reselect = inList;
        if (reselect is null)
        {
            var stillExists = await _library.GetSummaryAsync(selectedId, ct);
            if (ct.IsCancellationRequested || _selected?.Id != selectedId) return;
            reselect = stillExists is not null ? _selected : null;
        }

        if (reselect is not null && _form is not null && _pane == CardsPane.Card
            && _library.IsApplyingSync && !_form.IsDirty)
        {
            var latest = await _library.GetCardAsync(selectedId, ct);
            if (ct.IsCancellationRequested || _selected?.Id != selectedId) return;
            if (latest is not null && (_openedCard is null || latest.ToJson().ToJsonString() != _openedCard.ToJson().ToJsonString()))
            {
                _openedCard = latest;
                _selected = reselect;
                Form = new CardEditorViewModel(latest, restrictType: true);
                RaiseSelectionChanged();
                RaiseCardInfo();
                return;
            }
        }

        if (reselect is not null && _form is not null && _pane == CardsPane.Card)
        {
            _selected = reselect;
            RaiseSelectionChanged();
            RaiseCardInfo();
        }
        else if (reselect is not null && _isLoadingCard)
        {
            _selected = reselect;
            RaiseSelectionChanged();
        }
        else if (!ReferenceEquals(reselect, _selected))
        {
            SetSelected(reselect);
        }
    }

    private void RaiseListStateProperties()
    {
        this.RaisePropertyChanged(nameof(HasDirectCards));
        this.RaisePropertyChanged(nameof(HasFolderNodes));
        this.RaisePropertyChanged(nameof(IsEmpty));
        this.RaisePropertyChanged(nameof(NoMatches));
        this.RaisePropertyChanged(nameof(IsFolderEmpty));
        this.RaisePropertyChanged(nameof(CountText));
        this.RaisePropertyChanged(nameof(SelectedCardFolder));
        this.RaisePropertyChanged(nameof(CardFolderLabel));
        this.RaisePropertyChanged(nameof(SelectedInRoot));
        _folderNodes.SyncSelections();
    }

    // ---- Folders ---------------------------------------------------------

    /// <summary>The cards' nested folders: the one shown, the navigation pane's rows, the tiles and the pickers.</summary>
    public FolderBrowser FolderTree { get; }

    /// <summary>The folder shown, or null for the cards in no folder.</summary>
    public FolderViewModel? CurrentFolder => FolderTree.CurrentFolder;

    /// <summary>The cards root itself is the current folder (no nested folder is open).</summary>
    public bool IsRootCurrent => !FolderTree.IsInFolder;

    /// <summary>The open card's folder; picking another moves the card, and the list follows it there.</summary>
    public FolderOption? SelectedCardFolder
    {
        get => _selected is { } s ? new FolderOption(s.Folder, string.Empty) : null;
        set
        {
            if (_rebuilding || value is null || _selected is not { } s || s.Folder == value.Path || !_library.IsReady) return;
            RunAsyncOrSyncInTests(() => MoveSelectedCardAsync(s, value.Path));
        }
    }

    private async Task MoveSelectedCardAsync(CardItemViewModel item, string folder)
    {
        await FolderTree.ShowAsync(folder);
        await _library.MoveToFolderAsync(item.Id, folder);
        Notify(MovedText(item.Name, folder));
    }

    private static string MovedText(string name, string folder) => folder.Length == 0
        ? string.Format(Strings.Cards_MovedOutOfFolder, name)
        : string.Format(Strings.Cards_MovedToFolder, name, FolderPath.Name(folder));

    /// <summary>Label of the open card's folder button.</summary>
    public string CardFolderLabel => _selected is { Folder: { Length: > 0 } folder } ? FolderPath.Name(folder) : Strings.Cards_Folder;

    /// <summary>Shows the cards of a folder, or those in no folder for null.</summary>
    public void ShowFolder(FolderViewModel? folder) => FolderTree.Show(folder?.Path);

    /// <summary>Menu navigation leaves the editor and opens a folder list.</summary>
    internal Task ShowFolderFromNavigationAsync(string? path, Action folderShown)
    {
        var navigation = Task.CompletedTask;
        LeaveThen(() => navigation = ShowFolderListAsync(path, folderShown));
        return navigation;
    }

    private async Task ShowFolderListAsync(string? path, Action folderShown)
    {
        try
        {
            if (Pane == CardsPane.Scan) await ContinuousScan.StopAsync();
            _pendingOpenCardId = null;
            await SetSelectedAsync(null);
            if (Pane == CardsPane.Add) CancelAdd();
            Form = null;
            Pane = CardsPane.None;
            await FolderTree.ShowAsync(path);
            folderShown();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Opening card folder failed", ex);
            ReportError(ex.Message);
        }
    }

    /// <summary>
    /// Moves a card to a folder (empty for none). Taking the open card out of the folder shown
    /// closes it, so unsaved edits are asked about first.
    /// </summary>
    private void MoveCard(CardItemViewModel card, string folder)
    {
        var name = card.RawName.Length == 0 ? Strings.Common_NoName : card.RawName;
        void Move()
        {
            RunAsyncOrSyncInTests(() => MoveCardCoreAsync(card.Id, folder, name));
        }
        if (folder != FolderTree.Location && _selected?.Id == card.Id) LeaveThen(Move);
        else Move();
    }

    private async Task MoveCardCoreAsync(string id, string folder, string name)
    {
        if (!_library.IsReady) return;
        await _library.MoveToFolderAsync(id, folder);
        Notify(MovedText(name, folder));
    }

    // Cards are dropped onto a folder (its row in the navigation pane, its tile), or onto Cards to take them out of theirs.
    bool IDropOutList.CanDropOut(object item, object target) =>
        item is CardItemViewModel card && TargetFolder(target) is { } folder && card.Folder != folder;

    void IDropOutList.DropOut(object item, object target)
    {
        if (item is CardItemViewModel card && TargetFolder(target) is { } folder) MoveCard(card, folder);
    }

    private string? TargetFolder(object target) => target switch
    {
        FolderViewModel f when ReferenceEquals(f.Owner, FolderTree) => f.Path,
        ILibraryFolderNode n when ReferenceEquals(n.Owner, FolderTree) => n.Path,
        CardsViewModel c when ReferenceEquals(c, this) => string.Empty,
        _ => null,
    };

    /// <summary>
    /// Offers the types of the saved cards on the chosen frequency. A chosen type no card
    /// has any more (or not on that frequency) falls back to all types.
    /// </summary>
    private bool ApplyTypeOptions(IReadOnlyList<TagSpecificType> tags)
    {
        var reset = false;
        if (_typeFilter.Tag is { } chosen && !tags.Contains(chosen))
        {
            _typeFilter = CardTypeOption.Any;
            reset = true;
        }
        // Updated in place: the combo would lose its selection if the chosen entry were replaced.
        var wanted = tags.Select(t => new CardTypeOption(t)).Prepend(CardTypeOption.Any).ToList();
        for (var i = TypeOptions.Count - 1; i >= 0; i--)
            if (!wanted.Contains(TypeOptions[i])) TypeOptions.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
            if (i >= TypeOptions.Count || TypeOptions[i] != wanted[i]) TypeOptions.Insert(i, wanted[i]);
        return reset;
    }

    private void SelectById(string id) => SetSelected(Cards.FirstOrDefault(c => c.Id == id) ?? _folderNodes.FindVisibleItem(id));

    private void ClosePane()
    {
        if (_pane == CardsPane.Card || _isLoadingCard) SetSelected(null);
        // Back from a scanned or imported card returns to choosing a source, not to an empty pane.
        else if (IsEditingNew) CancelAdd();
        else
        {
            Form = null;
            Pane = CardsPane.None;
        }
        OnContentClosed();
    }

    // ---- Add a card ----------------------------------------------------

    public ICommand ScanHfCommand { get; }
    public ICommand ReadDesfireCommand { get; }
    public ICommand CancelDesfireCommand { get; }
    public ICommand ScanLfCommand { get; }
    public ICommand OpenHfContinuousScanCommand { get; }
    public ICommand OpenLfContinuousScanCommand { get; }
    public ICommand CloseContinuousScanCommand { get; }
    public ICommand OpenContinuousCardCommand { get; }
    public ContinuousScanViewModel ContinuousScan { get; }
    public ICommand DumpCommand { get; }
    public ICommand AutoRecoveryCommand { get; }
    public ICommand DarksideCommand { get; }
    public ICommand NestedCommand { get; }
    public ICommand StaticNestedCommand { get; }
    public ICommand StaticEncryptedNestedCommand { get; }
    public ICommand HardnestedCommand { get; }
    public ICommand CancelDumpCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand ManualCommand { get; }
    public ICommand CancelAddCommand { get; }
    public ICommand OpenScanMatchCommand { get; }

    /// <summary>Why the last scan produced no card (“No HF tag detected.”); null otherwise.</summary>
    public string? ScanMissText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// The inspected MIFARE Classic card's PRNG. Null when unknown.
    /// </summary>
    public string? Prng
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string? CardInspectionSummary
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }
    public bool HasCardInspection => _cardInspection is not null;

    public string CardInspectionCapacity => _cardInspection?.Type is { } type
        ? string.Format(Strings.Cards_InspectionCapacityShort, MifareClassic.BlockCount(type) * 16) : "?";

    public string CardInspectionPrng => _cardInspection?.Prng switch
    {
        MifareClassicPrngType.Static => _cardInspection.StaticNonce?.ToString("X8") ?? "?",
        MifareClassicPrngType.Weak => Strings.Prng_WeakShort,
        MifareClassicPrngType.Hard => Strings.Prng_HardShort,
        _ => "?",
    };

    public string CardInspectionBackdoor => _cardInspection?.HasBackdoor switch
    {
        true => "0x64/0x65",
        false => Strings.Cards_NotDetected,
        null => "?",
    };

    public string CardInspectionCapacityLong => _cardInspection?.Type is { } type
        ? string.Format(Strings.Cards_InspectionCapacityLong, MifareClassic.BlockCount(type) * 16,
            MifareClassic.BlockCount(type), MifareClassic.SectorCount(type)) : Strings.Common_Unknown;

    public string CardInspectionPrngLong => _cardInspection?.Prng == MifareClassicPrngType.Static
        ? CardInspectionPrng : _cardInspection?.Prng?.Label() ?? Strings.Common_Unknown;

    public string CardInspectionBackdoorLong => _cardInspection?.HasBackdoor switch
    {
        true => string.Format(Strings.Cards_InspectionBackdoorLong, "0x64/0x65"),
        false => Strings.Cards_InspectionNoBackdoorLong,
        null => Strings.Common_Unknown,
    };

    private void RaiseCardInspection()
    {
        this.RaisePropertyChanged(nameof(HasCardInspection));
        this.RaisePropertyChanged(nameof(CardInspectionCapacity));
        this.RaisePropertyChanged(nameof(CardInspectionPrng));
        this.RaisePropertyChanged(nameof(CardInspectionBackdoor));
        this.RaisePropertyChanged(nameof(CardInspectionCapacityLong));
        this.RaisePropertyChanged(nameof(CardInspectionPrngLong));
        this.RaisePropertyChanged(nameof(CardInspectionBackdoorLong));
    }

    private void ClearCardInspection()
    {
        if (_cardInspection is null) return;
        _cardInspection = null;
        CardInspectionSummary = null;
        RaiseCardInspection();
    }

    private void ApplyCardInspection(MifareCardInfo info, bool live = false)
    {
        if (info.Type is { } detectedType) Form?.ApplyDetectedMifareType(detectedType);
        Form?.SetMifareInfo(info);
        _cardInspection = info;
        _cardPrng = info.Prng;
        Prng = info.Prng?.Label();
        _darksideAvailable = info.Prng == MifareClassicPrngType.Weak;
        if (live && _classicDump is { } dump && _device.Client is { } client)
            MifareRecoverySession.For(dump, client).Prng = info.Prng;
        CardInspectionSummary = $"{Strings.Cards_DetectedCapacity}: {CardInspectionCapacity} · PRNG: {CardInspectionPrng} · {Strings.Cards_Backdoor}: {CardInspectionBackdoor}";
        RaiseCardInspection();
        UpdateRecoveryMethods();
    }

    /// <summary>Where the card being added came from (“MIFARE Classic 1K, UID …”, “Imported from x.nfc”, “Manual entry”).</summary>
    public string? FormSource
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>The open card supports memory reading, regardless of its source.</summary>
    public bool CanDump
    {
        get => _canDump;
        private set
        {
            if (_canDump == value) return;
            this.RaiseAndSetIfChanged(ref _canDump, value);
            this.RaisePropertyChanged(nameof(ShowAutoRecovery));
            this.RaisePropertyChanged(nameof(ShowMemoryEditor));
            RaiseSaveLabel();
            RaiseDumpToolbar();
        }
    }

    /// <summary>
    /// The dump reads Ultralight / NTAG pages (no keys) rather than MIFARE Classic blocks;
    /// switches the dump section's wording and hides the key dictionaries.
    /// </summary>
    public bool IsUltralightDump
    {
        get => _isUltralightDump;
        private set
        {
            if (_isUltralightDump == value) return;
            this.RaiseAndSetIfChanged(ref _isUltralightDump, value);
            this.RaisePropertyChanged(nameof(ShowAutoRecovery));
            this.RaisePropertyChanged(nameof(DumpHint));
            this.RaisePropertyChanged(nameof(DumpUnit));
            this.RaisePropertyChanged(nameof(TryKeysLabel));
            this.RaisePropertyChanged(nameof(TryKeysTip));
            RaiseDumpToolbar();
        }
    }

    public string DumpHint => _isUltralightDump
        ? Strings.Cards_DumpUlHint
        : Strings.Cards_DumpClassicHint;

    /// <summary>
    /// Optional key for the protected pages of an Ultralight / NTAG dump: the 4-byte PWD
    /// (NTAG21x, Ultralight EV1) or the 16-byte 3DES key of an Ultralight C. Kept between scans,
    /// since a set of cards usually shares one password.
    /// </summary>
    public string? DumpPassword
    {
        get => _dumpPassword;
        set
        {
            this.RaiseAndSetIfChanged(ref _dumpPassword, value);
            this.RaisePropertyChanged(nameof(DumpPasswordError));
        }
    }

    /// <summary>Why <see cref="DumpPassword"/> can't be used; null when it is empty or valid.</summary>
    public string? DumpPasswordError =>
        string.IsNullOrWhiteSpace(_dumpPassword) ? null
        : !Hex.TryParse(_dumpPassword, out var key) ? Strings.Common_NotHex
        : key.Length is 4 or 16 ? null
        : Strings.Cards_UlPasswordLength;

    /// <summary>What one cell of the block strip is: a MIFARE Classic block or an Ultralight page.</summary>
    public string DumpUnit => _isUltralightDump ? Strings.Common_Page : Strings.Common_Block;

    /// <summary>A MIFARE Classic or Ultralight card was scanned but its memory has not been dumped yet.</summary>
    public bool NeedsDump => _canDump && !_hasDump;

    /// <summary>Every memory block or page was read; partial dumps can still be continued.</summary>
    public bool IsDumpComplete
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseDumpToolbar();
        }
    }

    public bool IsDumpRunning => DumpProgressText is not null;
    public bool ShowDumpActions => CanDump && !_isManual && !IsDumpRunning && NeedsRecovery;
    public bool ShowDumpNotice => !IsDumpRunning && (_autoRecoveryNotice is not null || ShowDumpActions && !IsConnected);

    /// <summary>The Ultralight password goes with the Read button: gone once every page is read.</summary>
    public bool ShowDumpPassword => IsUltralightDump && ShowDumpActions;

    /// <summary>The hint over the dump button: until the first dump, or for Ultralight while Read is offered.</summary>
    public bool ShowDumpHint => IsUltralightDump ? ShowDumpPassword : NeedsDump && !_isManual;

    /// <summary>Blocks are missing, or a read trailer lacks key A or key B (held as zeros).</summary>
    private bool NeedsRecovery => !IsDumpComplete || HasMissingKeys;

    private bool HasMissingKeys => _classicDump is { } d && Enumerable.Range(0, d.SectorCount)
        .Any(s => (d.KeyAUnknown[s] && d.KeyA[s] is null) || (d.KeyBUnknown[s] && d.KeyB[s] is null));
    public string DumpNotice => _autoRecoveryNotice ?? Strings.Cards_DumpNotice;

    private void RaiseDumpToolbar()
    {
        this.RaisePropertyChanged(nameof(ShowRecoveryTools));
        this.RaisePropertyChanged(nameof(IsDumpRunning));
        this.RaisePropertyChanged(nameof(ShowSkipSector));
        this.RaisePropertyChanged(nameof(CanSkipSector));
        this.RaisePropertyChanged(nameof(SkipSectorTip));
        this.RaisePropertyChanged(nameof(ShowDumpActions));
        this.RaisePropertyChanged(nameof(ShowDumpNotice));
        this.RaisePropertyChanged(nameof(ShowDumpPassword));
        this.RaisePropertyChanged(nameof(ShowDumpHint));
        this.RaisePropertyChanged(nameof(DumpNotice));
    }

    /// <summary>Makes it explicit that saving before a dump keeps only the card's identity.</summary>
    public string AddSaveLabel => NeedsDump ? Strings.Cards_SaveUidOnly : Strings.Common_Save;

    private void RaiseSaveLabel()
    {
        this.RaisePropertyChanged(nameof(NeedsDump));
        this.RaisePropertyChanged(nameof(ShowDumpHint));
        this.RaisePropertyChanged(nameof(AddSaveLabel));
    }

    /// <summary>Start a scan from another page, preserving the usual unsaved-work prompt.</summary>
    public void RequestScan(CardBand band, bool continuous) => LeaveThen(() =>
    {
        _ = ScanFromDeviceAsync(band, continuous);
    });

    /// <summary>Scan immediately; the shell shows the result or continuous scanner afterward.</summary>
    public async Task ScanFromDeviceAsync(CardBand band, bool continuous)
    {
        IsConnected = _device.State == ConnectionState.Connected;
        if (!IsConnected || IsBusy) return;
        await ContinuousScan.StopAsync();
        BeginAdd();
        if (continuous) await RunAsync(() => StartContinuousScanAsync(band));
        else if (band == CardBand.Hf) await ScanHfAsync();
        else await ScanLfAsync();
        // Finish posted scan state before page activation tries to refresh the slot targets.
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void BeginAdd()
    {
        if (_selected is not null || _isLoadingCard) SetSelected(null);
        ResetAddState();
        Form = null;
        Pane = CardsPane.Add;
    }

    /// <summary>Drops the new card and goes back to choosing a source; the list unlocks.</summary>
    private void CancelAdd()
    {
        // The writer or slot list opened for the new card goes with it.
        Action = CardAction.None;
        ResetAddState();
        Form = null;
    }

    private void ResetAddState()
    {
        ClearCardInspection();
        ScanMissText = null;
        Prng = null;
        FormSource = null;
        _hasDump = false;
        _isManual = false;
        // Leaving the add pane stops a dump still in flight.
        ClearDump();
        CanDump = false;
        IsUltralightDump = false;
        ProgressText = null;
        _scannedAts = [];
        SetScanMatches(null);
    }

    /// <summary>
    /// Wraps a dump's UI update so it is skipped once <see cref="ClearDump"/> dropped that dump: its ticks
    /// still queued on the dispatcher must not repaint (or re-show the progress of) the reset section.
    /// </summary>
    private Action<T> IfKept<T>(CancellationTokenSource cts, Action<T> apply) =>
        v => { if (!ReferenceEquals(_discardedDump, cts)) apply(v); };

    private Action IfKept(CancellationTokenSource cts, Action apply) =>
        () => { if (!ReferenceEquals(_discardedDump, cts)) apply(); };

    public bool IsDesfireReading
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string? DesfireProgressText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public double DesfireProgressValue
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public double DesfireProgressMax
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = 1;

    public bool IsDesfireProgressIndeterminate
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = true;

    private void CancelDesfire()
    {
        if (_desfireCts is not { } cts) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        DesfireProgressText = Strings.Common_Stopping;
    }

    /// <summary>Stops a running dump (dropping its result) and empties the grid, strip and summary.</summary>
    private void ClearDump(bool keepSectors = false, bool keepBlocks = false)
    {
        if (_desfireCts is { } desfireCts)
        {
            try { desfireCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (_dumpCts is { } cts)
        {
            _discardedDump = cts;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        _classicDump = null;
        _autoRecoveryNotice = null;
        Prng = null;
        IsDumpComplete = false;
        _cardPrng = null;
        _darksideAvailable = false;
        if (!keepBlocks) ResetDumpBlocks(0);
        if (!keepSectors && DumpSectors.Count > 0) DumpSectors.Clear();
        UpdateRecoveryMethods();
        this.RaisePropertyChanged(nameof(HasDumpSectors));
        if (DumpStats.Count > 0) DumpStats.Clear();
        HasDumpStats = false;
        DumpProgressText = null;
    }

    /// <summary>Resume from the editor's memory regardless of how the card was added.</summary>
    private void InitializeDumpFromForm(bool editing = false)
    {
        if (_applyingDump) return;
        var tag = Form?.Tag ?? TagSpecificType.Undefined;
        // Editing identity or memory leaves the sector layout intact. Refresh the read
        // state and discard prior authentication results in the existing rows.
        var keepSectors = editing && tag.IsMifareClassic()
            && DumpSectors.Count == MifareClassic.SectorOfBlock(tag.MifareClassicBlocks() - 1) + 1;
        if (keepSectors && Form is { HasData: false, MifareInfo: null } uidOnly && TryRefreshUidOnlyDump(uidOnly)) return;
        using var notifications = this.DelayChangeNotifications();
        ClearDump(keepSectors, keepBlocks: editing && tag.IsUltralight());
        IsUltralightDump = tag.IsUltralight();
        CanDump = tag.IsMifareClassic() || IsUltralightDump;
        _hasDump = Form?.HasData == true;
        if (!keepSectors && tag.IsMifareClassic()) ResetDumpSectors(tag.MifareClassicBlocks());
        IReadOnlyList<MifareBlockState> blockStates = [];
        try
        {
            if (CanDump && Form is { } form
                && (_isManual ? form.Draft() : form.BuildIfValid()) is { } card)
            {
                // A card entered by hand shows its memory while its identity is still being typed.
                _scannedAts = card.Ats;
                if (tag.IsMifareClassic())
                {
                    // Saved trailer keys are candidates until authenticated on the physical card.
                    _classicDump = card.ToMifareDump();
                    if (_isManual) ApplyTrailerKeys(_classicDump);
                    IsDumpComplete = _classicDump.RecoveredBlocks == _classicDump.BlockCount;
                }
                else
                {
                    var count = tag.UltralightPages();
                    IsDumpComplete = count > 0 && card.Data.Count >= count
                        && card.Data.Take(count).All(b => b.Length == 4);
                    // Every page shows from the scan on: those in the editor as read, the rest not tried.
                    blockStates = Enumerable.Range(0, count)
                        .Select(p => p < card.Data.Count && card.Data[p].Length == 4 ? MifareBlockState.Read : MifareBlockState.Pending)
                        .ToArray();
                }
            }
        }
        catch (FormatException) { /* The manual identity is still being entered. */ }
        DumpBlockStates = blockStates;
        foreach (var sector in DumpSectors) sector.ResetRecovery(_classicDump);
        if (_preloadedKeySources is { } preloaded)
        {
            _preloadedKeySources = null;
            ApplyPreloadedKeySources(preloaded);
        }
        else
        {
            RunAsyncOrSyncInTests(() => RebuildKeySourcesAsync(debounce: editing));
        }
        if ((_cardInspection ?? Form?.MifareInfo) is { } info) ApplyCardInspection(info);
        UpdateRecoveryMethods();
        RaiseSaveLabel();
    }

    /// <summary>Updating an unread Classic card usually changes only the identity and its known keys.</summary>
    private bool TryRefreshUidOnlyDump(CardEditorViewModel form)
    {
        if (_isManual || _hasDump || !CanDump || IsUltralightDump || IsDumpComplete || IsDumpRunning
            || _dumpCts is not null || HasDumpStats || _autoRecoveryNotice is not null
            || _cardInspection is not null || _cardPrng is not null || _darksideAvailable || Prng is not null)
            return false;

        var wasValid = CanStartClassicRecovery;
        _classicDump = null;
        if (form.ValidateFields(out var identity) is null)
        {
            var (uid, sak, atqa, ats) = identity;
            _scannedAts = ats;
            _classicDump = new MifareDump(MifareClassic.FromSlotTagType(form.Tag), uid, atqa, sak);
        }
        foreach (var sector in DumpSectors) sector.ResetRecovery(_classicDump);
        if (wasValid != CanStartClassicRecovery)
            this.RaisePropertyChanged(nameof(CanStartClassicRecovery));

        RunAsyncOrSyncInTests(() => RebuildKeySourcesAsync(debounce: true));
        return true;
    }

    /// <summary>A card entered by hand has no physical card to authenticate against: its trailer keys are its keys.</summary>
    private void ApplyTrailerKeys(MifareDump dump)
    {
        for (var sector = 0; sector < Math.Min(dump.SectorCount, DumpSectors.Count); sector++)
        {
            if (dump.GetBlock(MifareClassic.SectorTrailerBlock(sector)) is not { Length: 16 } trailer) continue;
            dump.KeyA[sector] = trailer[..6];
            dump.KeyB[sector] = trailer[10..];
        }
    }

    // ---- Scanned card already saved ---------------------------------------

    /// <summary>
    /// The first saved card matching the scanned tag, in library order: once its memory is dumped,
    /// match memory; before that, frequency and UID / ID (and protocol, for LF; EM410x bit rates aside).
    /// </summary>
    public ObservableCollection<CardItemViewModel> ScanMatches { get; } = [];

    public bool HasScanMatches => ScanMatches.Count > 0;

    private bool _scanMatchesByDump;
    // The new card came from a scan and was checked against the library; edits check it again.
    private bool _scanMatchesChecked;

    public string ScanMatchText => _scanMatchesByDump
        ? Strings.Cards_DumpAlreadySaved
        : Strings.Cards_TagAlreadySaved;

    private void SetScanMatches(CardSave? scanned) =>
        RunAsyncOrSyncInTests(() => SetScanMatchesAsync(scanned));

    private async Task<(CardSave? Match, bool ByDump)> ResolveScanMatchAsync(CardSave scanned, CancellationToken ct)
    {
        if (!_library.IsReady) return (null, false);
        var byDump = scanned.Data.Any(d => d.Length > 0);
        var match = byDump
            ? await _library.FindScanMatchByMemoryAsync(scanned, SameMemory, ct)
            : await _library.FindScanMatchAsync(scanned, ct);
        return (match, byDump);
    }

    private void ApplyScanMatch(CardSave? scanned, CardSave? match, bool byDump)
    {
        _scanMatchesCts?.Cancel();
        _scanMatchesCts?.Dispose();
        _scanMatchesCts = null;

        if (ScanMatches.Count > 0) ScanMatches.Clear();
        _scanMatchesChecked = scanned is not null;
        _scanMatchesByDump = byDump;
        if (match is not null)
            ScanMatches.Add(new CardItemViewModel(match));

        this.RaisePropertyChanged(nameof(HasScanMatches));
        this.RaisePropertyChanged(nameof(IsNewCardUnsaved));
        this.RaisePropertyChanged(nameof(ScanMatchText));
    }

    private async Task SetScanMatchesAsync(CardSave? scanned, bool debounce = false)
    {
        var form = Form;
        _scanMatchesCts?.Cancel();
        _scanMatchesCts?.Dispose();
        _scanMatchesCts = null;

        if (ScanMatches.Count > 0) ScanMatches.Clear();
        _scanMatchesChecked = scanned is not null;
        _scanMatchesByDump = scanned is not null && scanned.Data.Any(d => d.Length > 0);
        this.RaisePropertyChanged(nameof(HasScanMatches));
        this.RaisePropertyChanged(nameof(IsNewCardUnsaved));
        this.RaisePropertyChanged(nameof(ScanMatchText));
        if (scanned is not null && _library.IsReady)
        {
            var cts = _scanMatchesCts = new CancellationTokenSource();
            var ct = cts.Token;
            try
            {
                if (debounce && !IsHeadlessTest) await Task.Delay(250, ct);
                var (match, byDump) = await ResolveScanMatchAsync(scanned, ct);
                if (!ct.IsCancellationRequested && ReferenceEquals(Form, form))
                    ApplyScanMatch(scanned, match, byDump);
                return;
            }
            catch (OperationCanceledException) { }
        }
    }

    private static bool SameMemory(IReadOnlyList<byte[]> a, IReadOnlyList<byte[]> b)
    {
        if (a.Count != b.Count) return false;
        var compared = false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Length == 0 || b[i].Length == 0) continue;
            if (!a[i].AsSpan().SequenceEqual(b[i])) return false;
            compared = true;
        }
        return compared;
    }

    private async Task<CardSave?> FindScanMatchAsync(CardSave scanned) =>
        scanned.Uid.Length == 0 || !_library.IsReady
            ? null
            : await _library.FindScanMatchAsync(scanned);

    /// <summary>
    /// Opens the saved copy of the scanned card. The scan is dropped, unless it is unsaved work
    /// (no longer matching after a dump): then the usual “save before leaving?” question comes first.
    /// </summary>
    private async Task OpenScanMatchAsync(CardItemViewModel match)
    {
        try
        {
            var inspection = Form is { } form && form.Draft().Uid.AsSpan().SequenceEqual(match.Uid)
                ? _cardInspection : null;
            if (!HasUnsavedWork)
            {
                ResetAddState();
                Form = null;
            }
            await OpenCardAsync(match.Id);
            if (inspection is not null && Selected?.Id == match.Id)
                ApplyCardInspection(inspection);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Opening matched card failed", ex);
            ReportError(ex.Message);
        }
    }

    private async Task BeginManualAsync()
    {
        try
        {
            ResetAddState();
            _isManual = true;
            // Starts as a MIFARE Classic 1K with its usual SAK / ATQA; changing the type adapts them.
            // Its memory is that of a factory-blank card of the type, all of it known.
            var name = _library.IsReady ? await _library.FreeNameAsync(Strings.Cards_NewCard) : Strings.Cards_NewCard;
            var card = new CardSave { Name = name, Tag = TagSpecificType.Mifare1024 };
            if (card.Tag.DefaultSakAtqa(sevenByteUid: false) is { } id) { card.Sak = id.Sak; card.Atqa = id.Atqa; }
            Form = new CardEditorViewModel(card, blankMemory: true);
            FormSource = Strings.Cards_ManualEntry;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Starting manual card entry failed", ex);
            ReportError(ex.Message);
        }
    }

    private async Task StartContinuousScanAsync(CardBand band)
    {
        try
        {
            BeginAdd();
            Pane = CardsPane.Scan;
            await ContinuousScan.StartAsync(band);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Starting continuous scan failed", ex);
            ReportError(ex.Message);
        }
    }

    private async Task CloseContinuousScanAsync()
    {
        try
        {
            await ContinuousScan.StopAsync();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Stopping continuous scan failed", ex);
            ReportError(ex.Message);
        }
        if (Pane != CardsPane.Scan) return;
        ResetAddState();
        Form = null;
        Pane = CardsPane.Add;
        OnContentClosed();
    }

    private Task OpenContinuousCardAsync(CardItemViewModel row) => RunAsync(async () =>
    {
        if (Pane != CardsPane.Scan) return;
        var card = row.Card;
        var band = ContinuousScan.Band;
        await ContinuousScan.StopAsync();
        if (Pane != CardsPane.Scan) return;
        if (row.IsSavedMatch)
        {
            await OpenCardAsync(row.Id);
            if (row.Inspection is { } savedInfo) ApplyCardInspection(savedInfo, live: true);
            return;
        }
        ResetAddState();
        Pane = CardsPane.Add;
        var previousForm = Form;
        if (_library.IsReady) card.Name = await _library.FreeNameAsync(card.Name);
        if (Pane != CardsPane.Add || !ReferenceEquals(Form, previousForm)) return;
        _scannedAts = card.Ats;
        var form = new CardEditorViewModel(card, sameFrequency: true);
        Form = form;
        if (row.Inspection is { } info) ApplyCardInspection(info, live: true);
        FormSource = band == CardBand.Hf
            ? string.Format(Strings.Cards_SourceTypeUid, form.Tag.DisplayName(), Convert.ToHexString(card.Uid))
            : string.Format(Strings.Cards_SourceTag, card.Tag.DisplayName());
        await SetScanMatchesAsync(card);
    });

    private Task ScanHfAsync() => RunAsync(async () =>
    {
        var client = _device.Client;
        if (client is null) return;
        await client.SetDeviceModeAsync(DeviceMode.Reader);
        var tags = await WithMissFeedback(client.Hf14aScanAsync());
        if (tags.Count > 0) ScanFeedback.Found();
        else ScanFeedback.Missed();

        // The SAK only says “Ultralight family”; GET_VERSION tells the exact model.
        TagSpecificType? ultralight = null;
        MifareCardInfo? inspection = null;
        DesfireChipVersion? desfireVersion = null;
        if (tags.Count == 1 && CardFormats.GuessHfType(tags[0].Sak, tags[0].Atqa).IsMifareClassic())
            inspection = await client.InspectMifareClassicAsync(tags[0]);
        if (tags.Count > 0 && CardFormats.GuessHfType(tags[0].Sak, tags[0].Atqa).IsUltralight())
        {
            try { ultralight = await client.IdentifyUltralightAsync(); }
            catch (ChameleonException) { /* keep the guess */ }
        }
        if (tags.Count > 0 && CardFormats.GuessHfType(tags[0].Sak, tags[0].Atqa) == TagSpecificType.Hf14a4)
        {
            desfireVersion = await DesfireReader.ProbeVersionAsync(client);
        }

        CardSave? scannedCard = null;
        CardSave? scanMatch = null;
        var scanByDump = false;
        if (tags.Count > 0)
        {
            var t = tags[0];
            scannedCard = CardFormats.FromHf14a(t);
            if (ultralight is { } exact) scannedCard.Tag = exact;
            if (inspection?.Type is { } classicType) scannedCard.Tag = MifareClassic.ToSlotTagType(classicType);
            if (desfireVersion is not null) scannedCard.Name = desfireVersion.VariantName;
            if (_library.IsReady) scannedCard.Name = await _library.FreeNameAsync(scannedCard.Name);
            (scanMatch, scanByDump) = await ResolveScanMatchAsync(scannedCard, CancellationToken.None);
        }

        await InvokeOnUiAsync(() =>
        {
            ResetAddState();
            if (scannedCard is null)
            {
                ScanMissText = Strings.Cards_NoHfTag;
                Form = null;
                return;
            }
            _scannedAts = scannedCard.Ats;
            var form = new CardEditorViewModel(scannedCard, sameFrequency: true);
            if (desfireVersion is not null) form.SetProbedDesfireVersion(desfireVersion);
            Form = form;
            if (desfireVersion is not null) ExpandDesfireTemporarily();
            if (inspection is not null) ApplyCardInspection(inspection, live: true);
            ApplyScanMatch(scannedCard, scanMatch, scanByDump);
            FormSource = string.Format(Strings.Cards_SourceTypeUid,
                desfireVersion?.VariantName ?? scannedCard.Tag.DisplayName(), tags[0].UidHex);
        });

        Notify(Loc.Plural(Strings.Plural_FoundHfTags, tags.Count));
    });

    private Task ReadDesfireAsync()
    {
        ExpandDesfireTemporarily();
        return RunAwakeAsync(async () =>
        {
            var client = _device.Client;
            if (client is null || Form is not { } form) return;
            if (!await client.SupportsHf14a4SessionAsync())
                throw new NotSupportedException(Strings.Cards_DesfireFirmwareRequired);

            var cts = new CancellationTokenSource();
            _desfireCts = cts;
            var progress = new PostedProgress<DesfireReadProgress>(p =>
            {
                if (!ReferenceEquals(_desfireCts, cts)) return;
                var total = Math.Max(1, p.TotalSteps);
                DesfireProgressText = p.CurrentAid is not null && p.CurrentFileId is { } fid
                    ? string.Format(Strings.Cards_DesfireReadingFile, p.CurrentAid, fid, p.CompletedSteps + 1, total)
                    : p.CurrentAid is not null
                        ? string.Format(Strings.Cards_DesfireReadingApp, p.CurrentAid, p.CompletedSteps + 1, total)
                        : Strings.Cards_DesfireReading;
                if (p.Stage is "Application" or "File" or "Done" && p.TotalSteps > 0)
                {
                    IsDesfireProgressIndeterminate = false;
                    DesfireProgressMax = p.TotalSteps;
                    DesfireProgressValue = p.Stage == "Done" ? p.TotalSteps : p.CompletedSteps;
                }
                else
                {
                    IsDesfireProgressIndeterminate = true;
                }
            });

            await InvokeOnUiAsync(() =>
            {
                IsDesfireReading = true;
                IsDesfireProgressIndeterminate = true;
                DesfireProgressValue = 0;
                DesfireProgressMax = 1;
                DesfireProgressText = Strings.Cards_DesfireReading;
            });

            try
            {
                var options = new DesfireReadOptions { ReturnPartialOnCancel = true };
                var card = await WithMissFeedback(DesfireReader.ReadAsync(client, options, progress: progress, ct: cts.Token));
                if (!cts.IsCancellationRequested) ScanFeedback.Found();
                await InvokeOnUiAsync(() =>
                {
                    if (!ReferenceEquals(Form, form)) return;
                    form.ReplaceContent(card);
                    form.ParserResults.ScheduleParse(form.Draft(), debounceMs: 0, force: true);
                    FormSource = string.Format(Strings.Cards_SourceTypeUid,
                        card.Extra.Desfire?.Version.VariantName ?? card.Tag.DisplayName(),
                        Convert.ToHexString(card.Uid));
                });
                Notify(card.Extra.Desfire?.IsPartial == true ? Strings.Cards_DesfirePartial : form.DesfireSummaryText);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                Notify(Strings.Cards_DumpCanceled);
            }
            finally
            {
                if (ReferenceEquals(_desfireCts, cts)) _desfireCts = null;
                cts.Dispose();
                await InvokeOnUiAsync(() =>
                {
                    IsDesfireReading = false;
                    DesfireProgressText = null;
                    IsDesfireProgressIndeterminate = true;
                });
            }
        });
    }

    private Task ScanLfAsync() => RunAsync(async () =>
    {
        var client = _device.Client;
        if (client is null) return;
        await client.SetDeviceModeAsync(DeviceMode.Reader);

        var result = await WithMissFeedback(client.LfAutoScanAsync());
        ScanFeedback.Found();
        var baseName = $"{result.Type.DisplayName()} {result.IdHex}";
        var freeName = _library.IsReady ? await _library.FreeNameAsync(baseName) : baseName;
        var card = new CardSave
        {
            Name = freeName,
            Tag = result.Type,
            Uid = result.Id,
        };
        var (scanMatch, scanByDump) = await ResolveScanMatchAsync(card, CancellationToken.None);
        await InvokeOnUiAsync(() =>
        {
            ResetAddState();
            FormSource = string.Format(Strings.Cards_SourceTag, result.Type.DisplayName());
            Form = new CardEditorViewModel(card, sameFrequency: true);
            ApplyScanMatch(card, scanMatch, scanByDump);
        });
        Notify(string.Format(Strings.Cards_LfTagRead, result.Type.DisplayName()));
    });

    // Buzzes when a scan or dump fails outright (no tag, card lost); a cancel stays quiet.
    private static async Task<T> WithMissFeedback<T>(Task<T> scan)
    {
        try { return await scan; }
        catch (Exception e) when (e is not OperationCanceledException) { ScanFeedback.Missed(); throw; }
    }

    private Task DumpAsync() => IsUltralightDump ? DumpUltralightAsync() : RunAwakeAsync(async () =>
    {
        var client = _device.Client;
        if (client is null) return;

        if (_classicDump is null && Form is { } form) _classicDump = form.Build().ToMifareDump();
        using var cts = new CancellationTokenSource();
        _dumpCts = cts;
        BeginSectorControl();
        var keys = await BuildKeyDictionaryAsync(cts.Token);
        try
        {
            // A saved full dump still needs its physical card's keys authenticated, and so do
            // sectors whose blocks are all there but whose key A or B is missing.
            // The normal continuation reader deliberately skips blocks already present.
            if ((IsDumpComplete || HasMissingKeys) && _classicDump is { } complete && HasUnknownKeys)
            {
                DumpProgressText = Strings.Common_CheckingDictKeys;
                var progress = new PostedProgress<MifareKeyProgress>(IfKept<MifareKeyProgress>(cts, OnDumpKey));
                await client.FindMifareKeysAsync(complete, keys, progress, cts.Token,
                    KeySearchSettings.CreateOptions(RecoverySelectedSector) with { SectorControl = _dumpSectorControl });
                // The explicit search already exhausted the dictionary; continue reading with its results.
                keys = [];
            }
            await MifareDumpBodyAsync(client, keys, DumpFormType(), cts, finish: false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        finally
        {
            if (_classicDump is { } dump) await RememberCardKeysAsync(dump);
            if (ReferenceEquals(_dumpCts, cts)) _dumpCts = null;
            Avalonia.Threading.Dispatcher.UIThread.Post(IfKept(cts, FinishClassicOperation));
        }
    });

    private async Task RecoverKeysAsync(MifareRecoveryMethod? method) => await RecoverKeysCoreAsync(
        method,
        await BuildKeyDictionaryAsync(),
        DumpKeySources.Any(s => s.IsKnownCardKeys && s.IsSelected));

    private Task RecoverKeysCoreAsync(
        MifareRecoveryMethod? method,
        IReadOnlyList<byte[]> dictionary,
        bool useKnownUidKeys) => RunAwakeAsync(async () =>
    {
        var client = _device.Client;
        if (client is null || _classicDump is not { } dump) return;
        using var cts = new CancellationTokenSource();
        _dumpCts = cts;
        BeginSectorControl();
        DumpProgressText = Strings.Common_StartingRecovery;
        try
        {
            var recovery = new MifareKeyRecovery(client, AppServices.Hardnested, _dictionaries.KnownKeys, sectorControl: _dumpSectorControl);
            var progress = new PostedProgress<KeyRecoveryProgress>(IfKept<KeyRecoveryProgress>(cts, OnRecoverProgress));
            MifareAutoRecoveryResult? result = null;
            try
            {
                var searchOptions = KeySearchSettings.CreateOptions(RecoverySelectedSector) with { SectorControl = _dumpSectorControl };
                if (method is { } selected) await recovery.RecoverAsync(dump, selected, progress, cts.Token, searchOptions);
                else result = await recovery.RecoverAutomaticallyAsync(dump, dictionary, progress, cts.Token,
                    searchOptions, useKnownUidKeys: useKnownUidKeys);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            if (ReferenceEquals(_discardedDump, cts)) return;
            // Read missing blocks with the keys we now know; another dictionary pass is explicit via Dump.
            await MifareDumpBodyAsync(client, [], dump.Type, cts, read: !cts.IsCancellationRequested);
            if (!cts.IsCancellationRequested && result?.Summary is { } message)
                Avalonia.Threading.Dispatcher.UIThread.Post(IfKept(cts, () =>
                {
                    _autoRecoveryNotice = message;
                    RaiseDumpToolbar();
                }));
        }
        finally
        {
            await RememberCardKeysAsync(dump);
            if (ReferenceEquals(_dumpCts, cts)) _dumpCts = null;
            Avalonia.Threading.Dispatcher.UIThread.Post(IfKept(cts, FinishClassicOperation));
        }
    });

    private void FinishClassicOperation()
    {
        _dumpSectorControl = null;
        foreach (var sector in DumpSectors)
            foreach (var kt in new[] { MfKeyType.A, MfKeyType.B })
                if ((kt == MfKeyType.A ? sector.KeyAState : sector.KeyBState) == KeyCellState.Searching)
                    sector.ApplyKey(new MifareKeyProgress(sector.Sector, kt, MifareKeyPhase.NotFound, 0, 0, null));
        DumpProgressText = null;
        UpdateRecoveryMethods();
    }

    /// <summary>The MIFARE Classic type the form is set to, or null when it is not a Classic card.</summary>
    private MifareClassicType? DumpFormType() =>
        Form?.Tag is { } tag && tag.IsMifareClassic() ? MifareClassic.FromSlotTagType(tag) : null;

    /// <summary>Maps a recovery tick onto the dump's per-sector key grid and status line.</summary>
    private void OnRecoverProgress(KeyRecoveryProgress p)
    {
        if (_dumpSectorControl?.IsDeferred(p.Sector) == true && p.Mark != KeyMark.Found) return;
        if (p.Prng is { } prng)
        {
            _cardPrng = prng;
            Prng = prng.Label();
            if (_cardInspection is { } info)
                ApplyCardInspection(info with { Prng = prng, StaticNonce = prng == MifareClassicPrngType.Static ? info.StaticNonce : null });
            UpdateRecoveryMethods();
        }
        DumpProgressText = p.Status;
        DumpProgressDetail = p.Detail;
        SetDumpKeyProgress(p.Tried, p.Total);
        IsDumpProgressSuccess = p.Mark == KeyMark.Found;
        IsDumpProgressError = p.Sector >= 0 && p.Mark == KeyMark.None;
        if (p.Sector < 0 || p.Sector >= DumpSectors.Count) return;
        var key = p.KeyType == MfKeyType.A ? "A" : "B";
        DumpProgressDetail = p.Detail is { } detail
            ? string.Format(Strings.Recovery_SectorKeyDetail, p.Sector, key, detail)
            : string.Format(Strings.Common_SectorN, $"{p.Sector}{key}");
        var phase = p.Mark switch
        {
            KeyMark.Found => MifareKeyPhase.Found,
            KeyMark.Checking => MifareKeyPhase.Searching,
            _ => MifareKeyPhase.NotFound,
        };
        DumpSectors[p.Sector].ApplyKey(new MifareKeyProgress(p.Sector, p.KeyType, phase, p.Tried, p.Total, p.Key));
        UpdateRecoveryMethods();
    }

    /// <summary>
    /// Shared dump body for dictionary and attack runs: continues reading the card with
    /// <paramref name="keys"/> and fills the grid, stats and card form. The caller owns
    /// <paramref name="cts"/> (and has set <see cref="_dumpCts"/>).
    /// </summary>
    private async Task MifareDumpBodyAsync(
        ChameleonClient client, IReadOnlyList<byte[]> keys, MifareClassicType? type, CancellationTokenSource cts, bool read = true,
        bool finish = true)
    {
        // Posted (not Progress<T>) so ticks reach the UI in order: a "found" key must not be
        // overtaken by the "searching" tick before it.
        // Sector-done ticks are not shown: the key ticks name the sector and the grid shows the rest.
        var progress = new PostedProgress<MifareProgress>(_ => { });
        var blockProgress = new PostedProgress<MifareBlockProgress>(IfKept<MifareBlockProgress>(cts, OnDumpSectorBlock));
        var keyProgress = new PostedProgress<MifareKeyProgress>(IfKept<MifareKeyProgress>(cts, OnDumpKey));
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            DumpStats.Clear();
            HasDumpStats = false;
            DumpProgressText = Strings.Common_Starting;
        });

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var learnedDump = _classicDump;
        try
        {
            // A stop keeps the partial dump: the call returns what was read, so a canceled dump
            // is handled the same as a completed one and can still be saved.
            var dump = read
                ? await WithMissFeedback(client.ReadMifareClassicAsync(keys, progress, cts.Token, blockProgress, keyProgress, type, _classicDump,
                    KeySearchSettings.CreateOptions(RecoverySelectedSector) with { SectorControl = _dumpSectorControl }))
                : _classicDump!;
            learnedDump = dump;
            dump.FillRecoveredKeys();
            clock.Stop();
            if (!cts.IsCancellationRequested) ScanFeedback.Found();
            var stats = BuildDumpStats(dump, clock.Elapsed);
            var card = CardFormats.FromMifareDump(dump);
            card.Ats = _scannedAts;
            var freeCardName = _library.IsReady ? await _library.FreeNameAsync(card.Name) : card.Name;
            (CardSave? Match, bool ByDump) scanMatch = default;
            try
            {
                cts.Token.ThrowIfCancellationRequested();
                scanMatch = await ResolveScanMatchAsync(card, cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                // Stop can skip the library comparison, but the partial dump still goes to the editor.
            }
            await InvokeOnUiAsync(() =>
            {
                if (ReferenceEquals(_discardedDump, cts)) return;
                _classicDump = dump;
                RefreshDumpReadState();
                IsDumpComplete = dump.RecoveredBlocks == dump.BlockCount;
                UpdateRecoveryMethods();
                DumpStats.Clear();
                foreach (var row in stats) DumpStats.Add(row);
                HasDumpStats = true;
                if (Form is null) card.Name = freeCardName;
                _applyingDump = true;
                if (Form is { } form) form.ReplaceContent(card);
                else Form = new CardEditorViewModel(card, sameFrequency: true);
                _applyingDump = false;
                ApplyScanMatch(card, scanMatch.Match, scanMatch.ByDump);
                _hasDump = true;
                RaiseSaveLabel();
            });
            if (ReferenceEquals(_discardedDump, cts)) return;
            Notify(cts.IsCancellationRequested
                ? string.Format(Strings.Cards_DumpStoppedKept, ReadSectorCount(dump), dump.SectorCount, dump.UidHex)
                : string.Format(Strings.Cards_ReadSectorsFrom, ReadSectorCount(dump), dump.SectorCount, dump.UidHex));
        }
        finally
        {
            if (learnedDump is not null) await RememberCardKeysAsync(learnedDump);
            if (finish)
            {
                if (ReferenceEquals(_dumpCts, cts)) _dumpCts = null;
                Avalonia.Threading.Dispatcher.UIThread.Post(IfKept(cts, FinishClassicOperation));
            }
        }
    }

    private Task DumpUltralightAsync() => RunAwakeAsync(async () =>
    {
        var client = _device.Client;
        if (client is null) return;

        using var cts = new CancellationTokenSource();
        _dumpCts = cts;
        var progress = new Progress<MifareProgress>(IfKept<MifareProgress>(cts, p =>
            DumpProgressText = string.Format(Strings.Cards_PageProgress, p.Done, p.Total)));
        var pageProgress = new Progress<MifareBlockProgress>(IfKept<MifareBlockProgress>(cts, OnDumpBlocks));
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            DumpStats.Clear();
            HasDumpStats = false;
            DumpProgressText = Strings.Common_Starting;
        });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var key = Hex.TryParse(DumpPassword, out var k) && k.Length > 0 ? k : null;
            var previous = Form?.Build();
            if (previous is not null)
            {
                await client.SetDeviceModeAsync(DeviceMode.Reader, cts.Token);
                var tags = await WithMissFeedback(client.Hf14aScanAsync(cts.Token));
                if (tags.Count == 0 || !previous.Uid.AsSpan().SequenceEqual(tags[0].Uid))
                {
                    ScanFeedback.Missed();
                    throw new InvalidOperationException(Strings.Cards_PlaceSelectedCard);
                }
            }
            var result = await WithMissFeedback(client.DumpUltralightAsync(key, progress, cts.Token, pageProgress,
                knownPassword: null,
                knownPasswordAsync: _dictionaries.IsReady ? uid => _dictionaries.KnownKeys.PasswordForUidAsync(uid, cts.Token) : null));
            if (result.Pwd is { } accepted) await RememberCardPasswordAsync(result.Card.Uid, accepted, result.Card.Tag);
            // Pages an earlier read got stay read.
            var kept = new List<int>();
            if (previous is not null && previous.Tag == result.Card.Tag)
            {
                for (var page = 0; page < Math.Min(previous.Data.Count, result.Card.Data.Count); page++)
                    if (result.Card.Data[page].Length != 4 && previous.Data[page].Length == 4)
                    {
                        result.Card.Data[page] = previous.Data[page];
                        kept.Add(page);
                    }
                if (previous.Extra.UltralightPasswordKnown && !result.Card.Extra.UltralightPasswordKnown
                    && result.KeyAccepted is null && previous.Tag.UltralightCfg0Page() is > 0 and var cfg0
                    && previous.Data.Count > cfg0 + 2 && result.Card.Data.Count > cfg0 + 2
                    && previous.Data[cfg0 + 2].Length == 4)
                {
                    result.Card.Data[cfg0 + 2] = previous.Data[cfg0 + 2];
                    result.Card.Extra.UltralightPasswordKnown = true;
                }
                result = result with { PagesRead = result.Card.Data.Count(p => p.Length == 4) };
            }
            clock.Stop();
            ScanFeedback.Found();
            var stats = BuildUltralightStats(result, clock.Elapsed);
            var freeCardName = _library.IsReady ? await _library.FreeNameAsync(result.Card.Name) : result.Card.Name;
            var (scanMatch, scanByDump) = await ResolveScanMatchAsync(result.Card, cts.Token);
            await InvokeOnUiAsync(() =>
            {
                if (ReferenceEquals(_discardedDump, cts)) return;
                DumpStats.Clear();
                foreach (var row in stats) DumpStats.Add(row);
                HasDumpStats = true;
                foreach (var page in kept) SetDumpBlocks(page, 1, MifareBlockState.Read);
                _applyingDump = true;
                if (Form is { } form) form.ReplaceContent(result.Card);
                else
                {
                    result.Card.Name = freeCardName;
                    Form = new CardEditorViewModel(result.Card, sameFrequency: true);
                }
                _applyingDump = false;
                FormSource = string.Format(Strings.Cards_SourceTypeUid, result.Card.Tag.DisplayName(), Hex.Compact(result.Card.Uid));
                IsDumpComplete = result.PagesRead == result.PageCount;
                ApplyScanMatch(result.Card, scanMatch, scanByDump);
                _hasDump = true;
                RaiseSaveLabel();
            });
            Notify(string.Format(Strings.Cards_ReadPagesFrom, result.PagesRead, result.PageCount, Hex.Compact(result.Card.Uid)));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Notify(Strings.Cards_DumpCanceled);
            Avalonia.Threading.Dispatcher.UIThread.Post(IfKept(cts, () =>
                SetDumpBlocks(0, _dumpBlockStates.Count, MifareBlockState.Pending, onlyFrom: MifareBlockState.Reading)));
        }
        finally
        {
            if (ReferenceEquals(_dumpCts, cts)) _dumpCts = null;
            Avalonia.Threading.Dispatcher.UIThread.Post(IfKept(cts, () => DumpProgressText = null));
        }
    });

    private static List<ScanResultRow> BuildUltralightStats(UltralightDumpResult r, TimeSpan elapsed)
    {
        var extra = r.Card.Extra;
        var pct = r.PageCount == 0 ? 0 : 100.0 * r.PagesRead / r.PageCount;
        var rows = new List<ScanResultRow>
        {
            new(Strings.Cards_Model, r.Card.Tag.DisplayName()),
            new(Strings.Cards_PagesRead, $"{r.PagesRead} / {r.PageCount} ({pct:0}%)"),
        };
        if (r.KeyAccepted is { } accepted)
            rows.Add(new(r.Card.Tag == TagSpecificType.Mf0Icu2 ? Strings.Cards_3DesKey : Strings.Cards_Password, accepted
                ? (r.KnownKeyUsed ? string.Format(Strings.Cards_RememberedAccepted, Hex.Spaced(r.Pwd ?? [])) : "accepted")
                    + (r.Pack is { } pack ? $" · PACK {Hex.Spaced(pack)}" : "")
                : r.KnownKeyUsed ? Strings.Cards_RememberedRejected
                : Strings.Cards_PasswordRejected));
        else if (r.KeyNotNeeded)
            rows.Add(new(Strings.Cards_Password, Strings.Cards_PasswordNotSent));
        if (r.LockedFrom is { } locked)
            rows.Add(r.CardLost
                ? new(Strings.Cards_Stopped, string.Format(Strings.Cards_StoppedAtPage, locked))
                : new(Strings.Cards_Protected, locked == r.PageCount - 1 ? string.Format(Strings.Cards_PageN, locked) : string.Format(Strings.Cards_PagesRange, locked, r.PageCount - 1)));
        if (extra.UltralightSignature.Length > 0) rows.Add(new(Strings.Cards_Signature, Hex.Compact(extra.UltralightSignature)));
        if (extra.UltralightCounters.Count > 0)
            rows.Add(new(extra.UltralightCounters.Count == 1 ? Strings.Cards_Counter : Strings.Cards_Counters, string.Join(", ", extra.UltralightCounters)));
        rows.Add(new(Strings.Cards_Time, $"{elapsed.TotalSeconds:0.0} s"));
        return rows;
    }

    /// <summary>Stops a running dump; whatever was read so far is kept and can be saved.</summary>
    private void CancelDump()
    {
        if (_dumpCts is not { } cts) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* already finished */ }
        DumpProgressText = Strings.Common_Stopping;
    }

    // ---- Dump statistics -------------------------------------------------

    /// <summary>Summary of the last dump; per-sector keys are already on the sector grid.</summary>
    public ObservableCollection<ScanResultRow> DumpStats { get; } = [];

    public bool HasDumpStats
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    private static int ReadSectorCount(MifareDump dump) =>
        Enumerable.Range(0, dump.SectorCount).Count(s =>
            Enumerable.Range(MifareClassic.SectorFirstBlock(s), MifareClassic.BlocksInSector(s))
                .All(b => dump.GetBlock(b) is not null));

    private static List<ScanResultRow> BuildDumpStats(MifareDump dump, TimeSpan elapsed)
    {
        // A sector counts once every one of its blocks was read, as in the memory summary.
        var read = ReadSectorCount(dump);
        return
        [
            new(Strings.Cards_SectorsRead, $"{read} / {dump.SectorCount}"),
            new(Strings.Cards_Time, $"{elapsed.TotalSeconds:0.0} s")
        ];
    }

    // ---- Dump key sources ------------------------------------------------

    /// <summary>Built-in keys plus every saved dictionary, each with a check box for the next dump.</summary>
    public ObservableCollection<DumpKeySourceViewModel> DumpKeySources { get; } = [];

    private async Task RememberCardKeysAsync(MifareDump dump)
    {
        try { await _dictionaries.KnownKeys.RememberAsync(dump); }
        catch (Exception ex) { ReportError(string.Format(Strings.Cards_CouldNotSaveKnownKeys, ex.Message)); }
    }

    private async Task RememberCardKeysAsync(CardSave card)
    {
        try { await _dictionaries.KnownKeys.RememberAsync(card); }
        catch (Exception ex) { ReportError(string.Format(Strings.Cards_CouldNotSaveKnownKeys, ex.Message)); }
    }

    private async Task RememberCardPasswordAsync(byte[] uid, byte[] pwd, TagSpecificType? tag = null)
    {
        try { await _dictionaries.KnownKeys.RememberPasswordAsync(uid, pwd, tag); }
        catch (Exception ex) { ReportError(string.Format(Strings.Cards_CouldNotSavePassword, ex.Message)); }
    }

    private async Task RememberLfPasswordsAsync(LfScanResult? original, byte[]? oldKey, LfScanResult written, byte[]? newKey)
    {
        if (!_dictionaries.IsReady) return;
        try
        {
            var sameId = original is not null && original.Id.AsSpan().SequenceEqual(written.Id);
            if (original is not null && oldKey is { Length: 4 } && !(sameId && newKey is { Length: 4 }))
                await _dictionaries.KnownKeys.RememberT55xxPasswordAsync(original.Id, oldKey, original.Type);
            if (newKey is { Length: 4 })
                await _dictionaries.KnownKeys.RememberT55xxPasswordAsync(written.Id, newKey, written.Type);
        }
        catch (Exception ex) { ReportError(string.Format(Strings.Cards_CouldNotSavePassword, ex.Message)); }
    }

    private async Task RememberLfOriginalPasswordAsync(LfScanResult? original, byte[]? oldKey)
    {
        if (!_dictionaries.IsReady || original is null || oldKey is not { Length: 4 }) return;
        try { await _dictionaries.KnownKeys.RememberT55xxPasswordAsync(original.Id, oldKey, original.Type); }
        catch (Exception ex) { ReportError(string.Format(Strings.Cards_CouldNotSavePassword, ex.Message)); }
    }

    /// <summary>Unique keys across the checked sources: what a dump will try per sector and key type.</summary>
    public int DumpKeyCount
    {
        get;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(DumpKeyCountText));
        }
    }

    public string DumpKeyCountText => DumpKeyCount switch
    {
        0 => Strings.Cards_NoKeysSelected,
        var n => Loc.Plural(Strings.Plural_UniqueKeys, n),
    };

    private async Task<PreloadedKeySources?> PreloadKeySourcesAsync(CardSave card, CancellationToken ct)
    {
        if (!_dictionaries.IsReady) return null;
        MifareDump? dump = null;
        if (card.Tag.IsMifareClassic())
        {
            try { dump = card.ToMifareDump(); }
            catch (FormatException) { }
        }
        var knownKeys = dump is not null
            ? await _dictionaries.KnownKeys.ForUidAsync(dump.Uid, ct)
            : [];
        var summaries = await _dictionaries.GetAllSummariesAsync(requiredKeyLength: 6, ct);
        if (ct.IsCancellationRequested) return null;

        var extraKeys = new List<byte[]>();
        var dictIds = new List<string>();
        if (KeySourceSelection.IsSelected(KnownCardKeys.Id))
            extraKeys.AddRange(knownKeys);
        if (KeySourceSelection.IsSelected(DumpKeySourceViewModel.BuiltInId))
            extraKeys.AddRange(MifareClassic.DefaultKeys);
        foreach (var d in summaries)
            if (KeySourceSelection.IsSelected(d.Id))
                dictIds.Add(d.Id);
        if (dump is not null)
        {
            for (var sector = 0; sector < dump.SectorCount; sector++)
                extraKeys.AddRange(dump.TrailerKeys(sector));
        }

        var uniqueCount = dictIds.Count > 0
            ? await _dictionaries.CountUniqueKeysAsync(dictIds, 6, extraKeys, ct)
            : extraKeys.Where(k => k.Length == 6).DistinctBy(Convert.ToHexString).Count();
        return new PreloadedKeySources(knownKeys, summaries, uniqueCount);
    }

    private void ApplyPreloadedKeySources(PreloadedKeySources preloaded)
    {
        _pendingKeyRebuild = false;
        _keySourcesCts?.Cancel();
        _keySourcesCts?.Dispose();
        _keySourcesCts = null;

        ApplyKeySources(preloaded.KnownKeys, preloaded.Summaries);
        DumpKeyCount = preloaded.UniqueKeyCount;
        WriteRecovery.Refresh();
    }

    private void ApplyKeySources(IReadOnlyList<byte[]> knownKeys, IReadOnlyList<DictionarySummary> summaries, bool editing = false)
    {
        // The known keys follow the UID. The built-in row and dictionary metadata normally
        // stay the same while a card is edited, so retain their controls and selection.
        if (editing && DumpKeySources.Count == summaries.Count + 2 && DumpKeySources[0].IsKnownCardKeys
            && DumpKeySources[1].Name == Strings.Common_BuiltInKeys
            && summaries.Zip(DumpKeySources.Skip(2)).All(pair =>
                pair.First.Id == pair.Second.Id && pair.First.Folder == pair.Second.Folder
                && pair.First.Color == pair.Second.Color && pair.First.KeyCount == pair.Second.KeyCount
                && (string.IsNullOrWhiteSpace(pair.First.Name) ? Strings.Common_Untitled : pair.First.Name) == pair.Second.Name))
        {
            DumpKeySources[0].UpdateKeys(knownKeys);
            return;
        }

        DumpKeySources.Clear();
        DumpKeySources.Add(NewKeySource(KnownCardKeys.Id, KnownCardKeys.Name, knownKeys));
        DumpKeySources.Add(NewKeySource(DumpKeySourceViewModel.BuiltInId, Strings.Common_BuiltInKeys, MifareClassic.DefaultKeys, separatorAfter: true));
        foreach (var d in summaries)
        {
            DumpKeySources.Add(NewKeySource(
                d.Id,
                string.IsNullOrWhiteSpace(d.Name) ? Strings.Common_Untitled : d.Name,
                d.KeyCount,
                d.Color,
                folder: d.Folder));
        }
        WriteRecovery.SetKeySources(DumpKeySources);
    }

    /// <summary>Rebuilds the source list from the dictionary library, keeping earlier unchecks.</summary>
    private void RebuildKeySources() => RunAsyncOrSyncInTests(() => RebuildKeySourcesAsync());

    private async Task RebuildKeySourcesAsync(bool debounce = false)
    {
        if (!_dictionaries.IsReady)
        {
            _pendingKeyRebuild = true;
            ApplyKeySources([], [], editing: debounce);
            await UpdateDumpKeyCountAsync();
            return;
        }

        _pendingKeyRebuild = false;
        _keySourcesCts?.Cancel();
        _keySourcesCts?.Dispose();
        var cts = _keySourcesCts = new CancellationTokenSource();
        var ct = cts.Token;

        try
        {
            if (debounce && !IsHeadlessTest) await Task.Delay(250, ct);
            var knownKeys = _classicDump is { } dump
                ? await _dictionaries.KnownKeys.ForUidAsync(dump.Uid, ct)
                : [];
            var summaries = await _dictionaries.GetAllSummariesAsync(requiredKeyLength: 6, ct);
            if (ct.IsCancellationRequested) return;

            ApplyKeySources(knownKeys, summaries, editing: debounce);
            await UpdateDumpKeyCountAsync(ct, refreshWriteRecovery: !debounce);
        }
        catch (OperationCanceledException) { }
    }

    private DumpKeySourceViewModel NewKeySource(string id, string name, IReadOnlyList<byte[]> keys, string? color = null,
        bool separatorAfter = false, string folder = "")
    {
        var source = new DumpKeySourceViewModel(id, name, keys, KeySourceSelection.IsSelected(id), color, separatorAfter, folder);
        SubscribeKeySource(source, id);
        return source;
    }

    private DumpKeySourceViewModel NewKeySource(string id, string name, int keyCount, string? color = null,
        bool separatorAfter = false, string folder = "")
    {
        var source = new DumpKeySourceViewModel(id, name, keyCount, KeySourceSelection.IsSelected(id), color, separatorAfter, folder);
        SubscribeKeySource(source, id);
        return source;
    }

    private void SubscribeKeySource(DumpKeySourceViewModel source, string id)
    {
        source.WhenAnyValue(x => x.IsSelected).Skip(1).Subscribe(on =>
        {
            if (!DumpKeySources.Contains(source)) return;
            KeySourceSelection.SetSelected(id, on);
            UpdateDumpKeyCount();
        });
    }

    private void UpdateDumpKeyCount() => RunAsyncOrSyncInTests(() => UpdateDumpKeyCountAsync());

    private async Task UpdateDumpKeyCountAsync(CancellationToken ct = default, bool refreshWriteRecovery = true)
    {
        var extraKeys = new List<byte[]>();
        var dictIds = new List<string>();
        var dump = _classicDump;
        foreach (var source in DumpKeySources.ToArray())
        {
            if (!source.IsSelected) continue;
            if (source.IsKnownCardKeys)
            {
                if (dump is not null && _dictionaries.IsReady)
                    extraKeys.AddRange(await _dictionaries.KnownKeys.ForUidAsync(dump.Uid, ct));
            }
            else if (source.Keys.Count > 0)
            {
                extraKeys.AddRange(source.Keys);
            }
            else if (!string.IsNullOrEmpty(source.Id))
            {
                dictIds.Add(source.Id);
            }
        }
        if (dump is not null)
            for (var sector = 0; sector < dump.SectorCount; sector++)
                extraKeys.AddRange(dump.TrailerKeys(sector));

        var count = _dictionaries.IsReady && dictIds.Count > 0
            ? await _dictionaries.CountUniqueKeysAsync(dictIds, 6, extraKeys, ct)
            : extraKeys.Where(k => k.Length == 6).DistinctBy(Convert.ToHexString).Count();
        if (ct.IsCancellationRequested || !ReferenceEquals(dump, _classicDump)) return;
        DumpKeyCount = count;
        if (refreshWriteRecovery) WriteRecovery.Refresh();
    }

    /// <summary>Sync compatibility wrapper for unit tests inspecting BuildKeyDictionary via reflection.</summary>
    private IReadOnlyList<byte[]> BuildKeyDictionary()
    {
        IReadOnlyList<byte[]> result = [];
        RunAsyncOrSyncInTests(async () => result = await BuildKeyDictionaryAsync());
        return result;
    }

    /// <summary>Keys of the checked sources in list order (built-in first), de-duplicated.</summary>
    private async Task<IReadOnlyList<byte[]>> BuildKeyDictionaryAsync(CancellationToken ct = default)
    {
        var seen = new HashSet<string>();
        var keys = new List<byte[]>();
        var dictIds = new List<string>();

        foreach (var source in DumpKeySources)
        {
            if (!source.IsSelected) continue;
            if (source.IsKnownCardKeys)
            {
                var known = _classicDump is { } dump && _dictionaries.IsReady
                    ? await _dictionaries.KnownKeys.ForUidAsync(dump.Uid, ct)
                    : [];
                foreach (var k in known)
                    if (seen.Add(Convert.ToHexString(k))) keys.Add(k);
            }
            else if (source.Keys.Count > 0)
            {
                foreach (var k in source.Keys)
                    if (seen.Add(Convert.ToHexString(k))) keys.Add(k);
            }
            else if (!string.IsNullOrEmpty(source.Id))
            {
                dictIds.Add(source.Id);
            }
        }

        if (dictIds.Count > 0 && _dictionaries.IsReady)
        {
            var dictKeys = await _dictionaries.GetKeysFromDictionariesAsync(dictIds, 6, ct);
            foreach (var k in dictKeys)
                if (seen.Add(Convert.ToHexString(k))) keys.Add(k);
        }

        if (_classicDump is { } saved)
            for (var sector = 0; sector < saved.SectorCount; sector++)
                foreach (var key in saved.TrailerKeys(sector))
                    if (seen.Add(Convert.ToHexString(key))) keys.Add(key);
        return keys;
    }

    private Task ImportAsync() => RunAsync(async () =>
    {
        var picked = await StorageService.OpenAsync(Strings.Cards_ImportCardTitle, CardFormats.ImportExtensions);
        if (picked is not { } file) return;

        // A Chameleon Ultra GUI library (settings export, folder export or shared_preferences.json) keeps its folders under the open folder.
        if (ChameleonGuiImport.TryRead(file.Data) is { } gui)
        {
            await ApplyImportedGuiLibraryAsync(gui);
            return;
        }

        IReadOnlyList<CardSave> cards;
        try { cards = CardFormats.Import(file.Name, file.Data); }
        catch (Exception ex) { throw new FormatException(string.Format(Strings.Cards_UnsupportedFile, file.Name, ex.Message)); }
        if (cards.Count == 0) throw new FormatException(string.Format(Strings.Cards_FileHasNoCards, file.Name));

        await ApplyImportedCardsAsync(file.Name, cards);
    });

    internal void ApplyImportedGuiLibrary(ChameleonGuiLibrary gui) =>
        RunAsyncOrSyncInTests(() => ApplyImportedGuiLibraryAsync(gui));

    internal async Task ApplyImportedGuiLibraryAsync(ChameleonGuiLibrary gui)
    {
        var (added, refiled) = await _library.MergeAsync(gui.Cards, gui.Folders, FolderTree.Location);
        if (gui.Cards.Count > 0) await SelectByIdAsync(gui.Cards[^1].Id);
        Notify(Loc.Plural(Strings.Plural_ImportedCards, added + refiled));
    }

    internal void ApplyImportedCards(string fileName, IReadOnlyList<CardSave> cards) =>
        RunAsyncOrSyncInTests(() => ApplyImportedCardsAsync(fileName, cards));

    internal async Task ApplyImportedCardsAsync(string fileName, IReadOnlyList<CardSave> cards)
    {
        var target = FolderTree.Location;
        if (cards.Count == 1)
        {
            await RememberCardKeysAsync(cards[0]);
            // A single card is reviewed (name, color, identity) before it is saved into the open folder.
            ResetAddState();
            cards[0].Folder = target;
            if (_library.IsReady) cards[0].Name = await _library.FreeNameAsync(cards[0].Name);
            Form = new CardEditorViewModel(cards[0]);
            FormSource = string.Format(Strings.Common_ImportedFrom, fileName);
            return;
        }
        // Multiple cards go straight in, rooted inside the open folder.
        if (target.Length > 0)
            foreach (var card in cards)
                card.Folder = FolderPath.Combine(target, FolderPath.Normalize(card.Folder));
        await _library.EnsureUniqueNamesAsync(cards);
        await _library.AddRangeAsync(cards);
        await SelectByIdAsync(cards[^1].Id);
        Notify(Loc.Plural(Strings.Plural_ImportedCards, cards.Count));
    }

    // ---- Save ----------------------------------------------------------

    /// <returns>False when the card could not be saved (it stays open).</returns>
    private async Task<bool> SaveAsync()
    {
        if (Form is not { } form) return false;
        ClearSaveError();
        CardSave card;
        try { card = form.Build(); }
        catch (FormatException ex) { ReportSaveError(ex.Message); return false; }

        var isNew = _pane == CardsPane.Add;
        var inspection = _cardInspection;
        var previous = isNew ? null : _openedCard;
        if (isNew) card.Folder = FolderTree.Location;
        try
        {
            if (isNew) await _library.AddAsync(card); else await _library.UpdateAsync(card);
        }
        catch (Exception ex) { ReportSaveError(string.Format(Strings.Common_CouldNotSave, ex.Message)); return false; }

        if (isNew)
        {
            Pane = CardsPane.None;
            Form = null;
            await SelectByIdAsync(card.Id);
            if (inspection is not null) ApplyCardInspection(inspection);
            return true;
        }

        // Fresh editor so the saved state becomes the new baseline.
        _openedCard = card;
        Form = new CardEditorViewModel(card, restrictType: true);
        if (inspection is not null) ApplyCardInspection(inspection);
        RaiseCardInfo();
        RebuildTargets();
        if (previous is not null) OfferSlotUpdate(previous, card);
        return true;
    }

    // ---- Updating slots that emulate an edited card ----------------------

    private sealed record SlotUpdate(CardSave Card, IReadOnlyList<int> Slots);

    private SlotUpdate? _slotUpdate;
    private Action? _afterSlotUpdate;

    /// <summary>
    /// After an edit that changes what the device emulates, asks whether to re-upload
    /// the card to the slots still holding its previous version. A new color alone
    /// is just the slot LED, so it goes to those slots right away.
    /// </summary>
    private void OfferSlotUpdate(CardSave previous, CardSave saved)
    {
        if (!IsConnected) return;
        var slots = _slotInfos.Where(s => ChameleonClient.SlotHoldsCard(s, previous)).Select(s => s.Index).ToList();
        if (slots.Count == 0) return;
        if (ChangesEmulation(previous, saved))
            SetSlotUpdate(new SlotUpdate(saved, slots));
        else if (previous.Color != saved.Color)
            _ = UpdateSlotColorsAsync(saved, slots);
    }

    private Task UpdateSlotColorsAsync(CardSave card, IReadOnlyList<int> slots) => RunAsync(async () =>
    {
        var client = _device.Client;
        if (client is null) return;
        try
        {
            var supportsColorModes = await client.SupportsSlotColorModesAsync();
            var cardMeta = ProfileMetadata.FromCard(card);
            foreach (var slot in slots)
            {
                var updatedMeta = false;
                if (supportsColorModes && cardMeta.HasGuid)
                {
                    if (card.Sense == TagSenseType.Hf && await client.GetHfProfilesAsync(slot) is { IsStored: true } hf)
                    {
                        var meta = hf.Cards.Select(c => c.Meta ?? ProfileMetadata.Empty).ToArray();
                        var changed = false;
                        for (var i = 0; i < meta.Length; i++)
                        {
                            if (meta[i].CardId != cardMeta.CardId) continue;
                            meta[i] = meta[i] with { Color = cardMeta.Color };
                            changed = true;
                        }
                        if (changed)
                        {
                            await client.SetHfProfileMetaAsync(slot, hf.Revision, meta);
                            updatedMeta = true;
                        }
                    }
                    else if (card.Sense == TagSenseType.Lf && await client.GetLfProfilesAsync(slot) is { } lf)
                    {
                        var meta = Enumerable.Range(0, lf.Cards.Length)
                            .Select(i => lf.Metadata is { } ms && i < ms.Length ? ms[i] : ProfileMetadata.Empty).ToArray();
                        var changed = false;
                        for (var i = 0; i < meta.Length; i++)
                        {
                            if (meta[i].CardId != cardMeta.CardId) continue;
                            meta[i] = meta[i] with { Color = cardMeta.Color };
                            changed = true;
                        }
                        if (changed)
                        {
                            await client.SetLfProfileMetaAsync(slot, lf.Revision, meta);
                            updatedMeta = true;
                        }
                    }
                }
                if (!updatedMeta)
                    await client.SetSlotColorAsync(slot, card.Sense, card.Color);
            }
        }
        catch (ChameleonException) { return; /* older firmware: no per-card LED colors */ }
        await client.SaveSlotConfigAsync();
        var infos = await ReadSlotsWithSummariesAsync(client);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { _slotInfos = infos; RebuildTargets(); });
    });

    /// <summary>Everything but the color needs a full upload (the name becomes the slot nick).</summary>
    private static bool ChangesEmulation(CardSave a, CardSave b)
    {
        static string Payload(CardSave c)
        {
            var json = c.ToJson();
            json.Remove("color");
            return json.ToJsonString();
        }
        return Payload(a) != Payload(b);
    }

    private void SetSlotUpdate(SlotUpdate? update)
    {
        _slotUpdate = update;
        if (update is null) _afterSlotUpdate = null;
        this.RaisePropertyChanged(nameof(IsAskingSlotUpdate));
        this.RaisePropertyChanged(nameof(SlotUpdateText));
        this.RaisePropertyChanged(nameof(IsAsking));
    }

    /// <summary>Asking whether to push the saved card to the slots that emulate it.</summary>
    public bool IsAskingSlotUpdate => _slotUpdate is not null;

    public string SlotUpdateText => _slotUpdate is not { } u
        ? string.Empty
        : u.Slots.Count == 1
            ? string.Format(Strings.Cards_LoadedInSlot, u.Card.Name, u.Slots[0])
            : string.Format(Strings.Cards_LoadedInSlots, u.Card.Name, string.Join(", ", u.Slots));

    public ICommand UpdateSlotsCommand { get; }
    public ICommand SkipSlotUpdateCommand { get; }

    /// <summary>Closes the question and carries on with a navigation that was waiting for it.</summary>
    private void ResolveSlotUpdate(bool update)
    {
        var pending = _slotUpdate;
        var next = _afterSlotUpdate;
        SetSlotUpdate(null);
        if (update && pending is not null) _ = UpdateSlotsAsync(pending);
        next?.Invoke();
    }

    private Task UpdateSlotsAsync(SlotUpdate update) => RunAsync(async () =>
    {
        var client = _device.Client;
        if (client is null) return;
        // Loading a card activates its slot; put the user's active slot back afterwards.
        var active = _slotInfos.FirstOrDefault(s => s.IsActive)?.Index;

        try
        {
            foreach (var slot in update.Slots)
            {
                var progress = new Progress<MifareProgress>(p =>
                    ProgressText = string.Format(Strings.Cards_UpdatingSlot, slot, p.Done, p.Total));
                if (!await UpdateLoadedProfileAsync(client, update.Card, slot))
                    await client.LoadCardToSlotAsync(update.Card, slot, progress);
            }
            if (!await client.SupportsSlotScopedCommandsAsync() && active is { } a && a != update.Slots[^1])
            {
                await client.SetActiveSlotAsync(a);
                await client.SaveSlotConfigAsync();
            }
        }
        finally
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => ProgressText = null);
        }

        var slots = await ReadSlotsWithSummariesAsync(client);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { _slotInfos = slots; RebuildTargets(); });
        Notify(update.Slots.Count == 1
            ? string.Format(Strings.Cards_UpdatedSlot, update.Slots[0], update.Card.Name)
            : string.Format(Strings.Cards_UpdatedSlots, string.Join(", ", update.Slots), update.Card.Name));
    });

    private void Discard()
    {
        var card = _openedCard ?? _selected?.LoadedCard;
        if (card is not null) Form = new CardEditorViewModel(card, restrictType: true);
    }

    // ---- Saved card actions ---------------------------------------------

    public ICommand DuplicateCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand ExportBinCommand { get; }
    public ICommand ExportEmlCommand { get; }
    public ICommand AssignCommand { get; }
    public ICommand WriteCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand CloseActionCommand { get; }
    public ICommand ConfirmDeleteCommand { get; }
    public ICommand LoadToSlotCommand { get; }
    public ICommand RefreshSlotsCommand { get; }
    public MifareWriteViewModel MifareWrite { get; }
    public MifareKeyRecoveryViewModel WriteRecovery => MifareWrite.WriteRecovery;
    public ICommand UseDefaultWriteAccessConditionsCommand => MifareWrite.UseDefaultWriteAccessConditionsCommand;
    public ICommand WriteNowCommand { get; }
    public ICommand WriteAnotherCommand { get; }
    public ICommand CancelWriteCommand { get; }
    public ICommand DetectCommand => MifareWrite.DetectCommand;

    public ObservableCollection<SlotTargetViewModel> SlotTargets { get; } = [];

    public CardAction Action
    {
        get => _action;
        private set
        {
            if (value != CardAction.SlotLoad) _pendingSlotLoad = null;
            // Closing the writer (Cancel, another action, a disconnect) stops a write in flight.
            if (value != CardAction.Write)
            {
                CancelWrite();
                ClearWriteSession();
                WriteRecovery.Reset();
            }
            this.RaiseAndSetIfChanged(ref _action, value);
            this.RaisePropertyChanged(nameof(IsSlotsOpen));
            this.RaisePropertyChanged(nameof(IsSlotLoadOpen));
            this.RaisePropertyChanged(nameof(SlotLoadText));
            this.RaisePropertyChanged(nameof(CanAppendSlotCard));
            this.RaisePropertyChanged(nameof(IsWriteOpen));
            this.RaisePropertyChanged(nameof(IsConfirmingDelete));
            this.RaisePropertyChanged(nameof(IsQrOpen));
            this.RaisePropertyChanged(nameof(IsAsking));
            this.RaisePropertyChanged(nameof(ShowEditor));
            this.RaisePropertyChanged(nameof(ShowMemoryEditor));
            OnQrActionChanged();
            OnSyncActionChanged();
        }
    }

    public bool IsSlotsOpen => _action == CardAction.Slots;
    public bool IsWriteOpen => _action == CardAction.Write;
    public bool IsConfirmingDelete => _action == CardAction.Delete;

    /// <summary>
    /// The list stays usable (leaving unsaved work asks first), except while a write runs:
    /// picking another card would stop it halfway through the tag.
    /// </summary>
    public bool ListLocked => IsWriting;

    /// <summary>The card editor is shown unless loading or the writer view has taken over the pane.</summary>
    public bool ShowEditor => !_isLoadingCard && _form is not null && !IsWriteOpen;

    /// <summary>The memory panel is shown only for an open card with readable or editable memory.</summary>
    public bool ShowMemoryEditor => ShowEditor && (CanDump || _form?.Memory is not null);

    private bool _isNdefView;

    /// <summary>The memory of an Ultralight / NTAG card is shown as NDEF records rather than hex; kept between cards.</summary>
    public bool IsNdefView
    {
        get => _isNdefView;
        set
        {
            this.RaiseAndSetIfChanged(ref _isNdefView, value);
            RaiseMemoryView();
        }
    }

    /// <summary>The other segment of the view switch.</summary>
    public bool IsHexView
    {
        get => !_isNdefView;
        set => IsNdefView = !value;
    }

    public bool CanShowNdef => _form?.IsUltralight == true;
    public bool ShowNdefView => _isNdefView && CanShowNdef;
    public bool ShowHexView => !ShowNdefView;

    private void RaiseMemoryView()
    {
        this.RaisePropertyChanged(nameof(IsHexView));
        this.RaisePropertyChanged(nameof(CanShowNdef));
        this.RaisePropertyChanged(nameof(ShowNdefView));
        this.RaisePropertyChanged(nameof(ShowHexView));
    }

    private void Toggle(CardAction action)
    {
        Action = _action == action ? CardAction.None : action;
        if (_action == CardAction.Write)
        {
            WriteT55xxKeys.Refresh();
            WriteEm4305Settings.Keys.Refresh();
            ClearWriteT55xxResult();
            WriteBlockStates = [];
            ResetWriteRecovery();
            // A clone of a protected card gets its settings rewritten; otherwise the target keeps its own.
            WriteProtection = _form is { Protection: { } p } form ? new WriteProtectionViewModel(p, form.Tag) : null;
            RewriteProtection = _form?.IsProtected == true;
        }
    }

    /// <summary>Short progress line shown beside the Stop button while a write runs; null otherwise.</summary>
    public string? WriteProgressText
    {
        get => _writeProgressText;
        private set
        {
            this.RaiseAndSetIfChanged(ref _writeProgressText, value);
            this.RaisePropertyChanged(nameof(IsWriting));
            this.RaisePropertyChanged(nameof(ListLocked));
            this.RaisePropertyChanged(nameof(IsT55xxWriting));
            this.RaisePropertyChanged(nameof(IsLfWriting));
            this.RaisePropertyChanged(nameof(WriteKeyHint));
            this.RaisePropertyChanged(nameof(CancelWriteLabel));
            this.RaisePropertyChanged(nameof(CancelWriteTip));
        }
    }

    public bool IsWriting => _writeProgressText is not null;
    public bool IsT55xxWriting => IsT55xxWrite && IsWriting;
    public bool IsLfWriting => IsLfWrite && IsWriting;

    public string CancelWriteLabel => IsWriting ? Strings.Common_Cancel : Strings.Common_Close;

    public string CancelWriteTip => IsWriting
        ? Strings.Cards_StopWriteTip
        : Strings.Cards_CloseWriter;

    /// <summary>
    /// Write state of every card block (or Ultralight page), drawn by the writer's block strip;
    /// kept after the write. Replaced with a new array on each change so the strip redraws.
    /// </summary>
    public IReadOnlyList<MifareBlockState> WriteBlockStates
    {
        get => _writeBlockStates;
        private set
        {
            this.RaiseAndSetIfChanged(ref _writeBlockStates, value);
            this.RaisePropertyChanged(nameof(HasWriteBlocks));
        }
    }

    public bool HasWriteBlocks => IsUltralightWrite && _writeBlockStates.Count > 0;

    /// <summary>What one cell of the writer's strip is.</summary>
    public string WriteUnit => IsUltralightWrite ? Strings.Common_Page : Strings.Common_Block;

    private void OnWriteBlocks(MifareBlockProgress p)
    {
        if (IsMifareWrite) WriteRecovery.ApplyWriteProgress(p);
        if (p is { State: MifareBlockState.Pending, First: 0 })
        {
            WriteBlockStates = new MifareBlockState[p.Count];
            return;
        }
        WriteBlockStates = WithBlocks(_writeBlockStates, p.First, p.Count, p.State);
    }

    private static MifareBlockState[] WithBlocks(
        IReadOnlyList<MifareBlockState> states, int first, int count, MifareBlockState state, MifareBlockState? onlyFrom = null)
    {
        var next = states.ToArray();
        for (var b = first; b < first + count && b < next.Length; b++)
            if (onlyFrom is null || next[b] == onlyFrom) next[b] = state;
        return next;
    }

    /// <summary>Stops a running write; blocks already written stay on the card.</summary>
    private void CancelWrite()
    {
        MifareWrite.CancelWrite();
        if (_writeCts is not { } cts) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* already finished */ }
        WriteProgressText = Strings.Common_Stopping;
    }

    /// <summary>Tag type the card actions work on: the open card's, as edited.</summary>
    private TagSpecificType? ActionTag => _pane is CardsPane.Card or CardsPane.Add ? _form?.Tag : null;

    /// <summary>
    /// The card to duplicate, export, emulate or write: built from the form, unsaved edits included
    /// (throws with a user-facing message when the form is incomplete).
    /// </summary>
    private CardSave? ActionCard() => _pane is CardsPane.Card or CardsPane.Add ? _form?.Build() : null;

    public bool CanExportDump => _pane is CardsPane.Card or CardsPane.Add
        && _form is { IsMifareClassic: true, HasData: true };

    public bool CanAssignSelected => _form?.HasDesfireSnapshot != true;

    public string AssignTip => CanAssignSelected
        ? Strings.Cards_EmulateThisCardInOneOf
        : Strings.Cards_DesfireCannotLoadToSlot;

    public bool CanWriteSelected => ActionTag?.CanWriteToTag() == true;

    /// <summary>The writer targets a MIFARE Classic card, so the Gen1/2/3 choice applies.</summary>
    public bool IsMifareWrite => ActionTag?.IsMifareClassic() == true;

    public IReadOnlyList<MagicGeneration> MagicGenerations => MifareWrite.MagicGenerations;

    public bool IsGen2Write => IsMifareWrite && MifareWrite.IsGen2Write;

    public bool WriteGen2Block0
    {
        get => MifareWrite.WriteGen2Block0;
        set => MifareWrite.WriteGen2Block0 = value;
    }

    public bool UseWriteAccessConditions
    {
        get => MifareWrite.UseWriteAccessConditions;
        set => MifareWrite.UseWriteAccessConditions = value;
    }

    public string? WriteAccessConditions
    {
        get => MifareWrite.WriteAccessConditions;
        set => MifareWrite.WriteAccessConditions = value ?? string.Empty;
    }

    public string? WriteAccessConditionsError =>
        IsMifareWrite ? MifareWrite.WriteAccessConditionsError : null;

    /// <summary>Protocol validation error of the open LF card's ID; blocks writing until fixed.</summary>
    public string? WriteCardIdError => IsLfWrite ? _form?.UidError : null;

    /// <summary>The writer targets an Ultralight / NTAG card: only its user pages are written.</summary>
    public bool IsUltralightWrite => ActionTag?.IsUltralight() == true;

    /// <summary>The writer targets an LF (T55xx) tag, so the unlock password applies.</summary>
    public bool IsLfWrite => ActionTag is { } t && t.SenseType() == TagSenseType.Lf && t.CanWriteToTag();

    /// <summary>Optional 4-byte PWD of the target Ultralight EV1 / NTAG card when its pages are write-protected.</summary>
    public string? WritePassword
    {
        get => _writePassword;
        set
        {
            this.RaiseAndSetIfChanged(ref _writePassword, value);
            this.RaisePropertyChanged(nameof(WritePasswordError));
        }
    }

    /// <summary>Why <see cref="WritePassword"/> can't be used; null when it is empty or valid.</summary>
    public string? WritePasswordError =>
        !IsUltralightWrite || string.IsNullOrWhiteSpace(_writePassword) ? null
        : !Hex.TryParse(_writePassword, out var key) ? Strings.Common_NotHex
        : key.Length == 4 ? null
        : Strings.Common_Password4Bytes;

    /// <summary>Password settings (Ultralight EV1 / NTAG21x) can be put on the target card.</summary>
    public bool CanWriteProtection => IsUltralightWrite && _writeProtection is not null;

    private WriteProtectionViewModel? _writeProtection;

    /// <summary>
    /// Password settings for the target, set up from the card's own each time the writer opens;
    /// null when the card's configuration pages were not read.
    /// </summary>
    public WriteProtectionViewModel? WriteProtection
    {
        get => _writeProtection;
        private set
        {
            this.RaiseAndSetIfChanged(ref _writeProtection, value);
            this.RaisePropertyChanged(nameof(CanWriteProtection));
        }
    }

    private bool _rewriteProtection;

    /// <summary>Write <see cref="WriteProtection"/> onto the target; otherwise it keeps its password settings as they are.</summary>
    public bool RewriteProtection
    {
        get => _rewriteProtection;
        set
        {
            this.RaiseAndSetIfChanged(ref _rewriteProtection, value);
            this.RaisePropertyChanged(nameof(KeepProtection));
        }
    }

    /// <summary>The other segment of the choice: the target keeps its password settings.</summary>
    public bool KeepProtection
    {
        get => !_rewriteProtection;
        set => RewriteProtection = !value;
    }

    private bool _writeToEm4305;

    /// <summary>An EM410x RF/64 or Electra ID can also be cloned onto an EM4205 / EM4305 instead of a T55xx.</summary>
    public bool CanWriteEm4305 => IsLfWrite && ActionTag is TagSpecificType.Em410x or TagSpecificType.Em410x64 or TagSpecificType.Em410xElectra;

    /// <summary>The LF write targets an EM4205 / EM4305 tag (the alternative to <see cref="WriteToT55xx"/>).</summary>
    public bool WriteToEm4305
    {
        get => _writeToEm4305;
        set
        {
            if (_writeToEm4305 == value) return;
            this.RaiseAndSetIfChanged(ref _writeToEm4305, value);
            ClearWriteT55xxResult();
            RaiseLfChip();
        }
    }

    /// <summary>The other segment of the chip choice: the LF write targets a T55xx tag.</summary>
    public bool WriteToT55xx
    {
        get => !_writeToEm4305;
        set => WriteToEm4305 = !value;
    }

    /// <summary>The LF write actually goes to an EM4305: chosen, and possible for this card.</summary>
    public bool IsEm4305Write => CanWriteEm4305 && _writeToEm4305;

    /// <summary>A T55xx is written, so its new-password option applies.</summary>
    public bool IsT55xxWrite => IsLfWrite && !IsEm4305Write;

    public T55xxPasswordSettingsViewModel WriteT55xxSettings { get; }
    public T55xxPasswordSettingsViewModel WriteEm4305Settings { get; }
    public T55xxPasswordSettingsViewModel WriteLfSettings => IsEm4305Write ? WriteEm4305Settings : WriteT55xxSettings;
    public T55xxKeySelectionViewModel WriteT55xxKeys => WriteT55xxSettings.Keys;
    public bool WriteLfSettingsReady => !IsLfWrite || WriteLfSettings.NewKeyError is null &&
        (IsEm4305Write && !WriteLfSettings.KnowKey || WriteLfSettings.ReadyToStart);
    public double WriteT55xxProgress { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// <summary>The target tag's UID before the write, as hex.</summary>
    public string? WriteT55xxUid { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// <summary>The target's matching password, as hex (or a note when it had none).</summary>
    public string? WriteT55xxFoundKey { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// <summary>The password the written tag now has, as hex (shown green).</summary>
    public string? WriteT55xxSetKey { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// <summary>The recovered password, as bytes; null when the target had none or nothing was found.</summary>
    private byte[]? _writeT55xxFoundKeyBytes;

    /// <summary>The password written to the target tag, as bytes; null when unprotected or not written.</summary>
    private byte[]? _writeT55xxSetKeyBytes;

    private void ClearWriteT55xxResult()
    {
        WriteT55xxUid = null;
        WriteT55xxFoundKey = null;
        WriteT55xxSetKey = null;
        _writeT55xxFoundKeyBytes = null;
        _writeT55xxSetKeyBytes = null;
        this.RaisePropertyChanged(nameof(CanSaveWriteT55xxKey));
        this.RaisePropertyChanged(nameof(ShowSaveWriteT55xxKey));
    }

    private Task _writeTask = Task.CompletedTask;

    private void RaiseLfChip()
    {
        this.RaisePropertyChanged(nameof(WriteLfSettings));
        this.RaisePropertyChanged(nameof(IsLfWriting));
        this.RaisePropertyChanged(nameof(WriteToT55xx));
        this.RaisePropertyChanged(nameof(CanWriteEm4305));
        this.RaisePropertyChanged(nameof(IsEm4305Write));
        this.RaisePropertyChanged(nameof(IsT55xxWrite));
        this.RaisePropertyChanged(nameof(IsT55xxWriting));
        this.RaisePropertyChanged(nameof(WriteLfSettingsReady));
        this.RaisePropertyChanged(nameof(ShowSaveWriteT55xxKey));
        this.RaisePropertyChanged(nameof(WriteKind));
        this.RaisePropertyChanged(nameof(WriteInstructions));
    }

    /// <summary>Which magic generation the MIFARE write targets.</summary>
    public MagicGeneration SelectedGeneration
    {
        get => MifareWrite.SelectedGeneration;
        set => MifareWrite.SelectedGeneration = value;
    }

    private void OnMifareWritePropertyChanged(string? propertyName)
    {
        switch (propertyName)
        {
            case nameof(MifareWriteViewModel.SelectedGeneration):
                this.RaisePropertyChanged(nameof(SelectedGeneration));
                this.RaisePropertyChanged(nameof(WriteInstructions));
                this.RaisePropertyChanged(nameof(WriteWarning));
                this.RaisePropertyChanged(nameof(ShowWriteSectors));
                this.RaisePropertyChanged(nameof(IsGen2Write));
                ResetWriteRecovery();
                RaiseWriteKeyAvailability();
                break;
            case nameof(MifareWriteViewModel.WriteGen2Block0):
                this.RaisePropertyChanged(nameof(WriteGen2Block0));
                this.RaisePropertyChanged(nameof(WriteInstructions));
                this.RaisePropertyChanged(nameof(WriteWarning));
                RefreshWritePreview();
                break;
            case nameof(MifareWriteViewModel.UseWriteAccessConditions):
                this.RaisePropertyChanged(nameof(UseWriteAccessConditions));
                this.RaisePropertyChanged(nameof(WriteAccessConditionsError));
                break;
            case nameof(MifareWriteViewModel.WriteAccessConditions):
                this.RaisePropertyChanged(nameof(WriteAccessConditions));
                this.RaisePropertyChanged(nameof(WriteAccessConditionsError));
                break;
            case nameof(MifareWriteViewModel.WriteAccessConditionsError):
                this.RaisePropertyChanged(nameof(WriteAccessConditionsError));
                break;
            case nameof(MifareWriteViewModel.HasRequiredWriteKeys):
            case nameof(MifareWriteViewModel.WriteKeyHint):
                RaiseWriteKeyAvailability();
                break;
            case nameof(MifareWriteViewModel.Block0Warning):
            case nameof(MifareWriteViewModel.HasCriticalBlock0Warning):
                this.RaisePropertyChanged(nameof(Block0Warning));
                this.RaisePropertyChanged(nameof(HasCriticalBlock0Warning));
                break;
            case nameof(MifareWriteViewModel.IsConfirmingBlock0):
            case nameof(MifareWriteViewModel.IsBlock0ConfirmDanger):
            case nameof(MifareWriteViewModel.Block0ConfirmTitle):
            case nameof(MifareWriteViewModel.Block0ConfirmMessage):
                this.RaisePropertyChanged(nameof(IsConfirmingBlock0));
                this.RaisePropertyChanged(nameof(IsBlock0ConfirmDanger));
                this.RaisePropertyChanged(nameof(Block0ConfirmTitle));
                this.RaisePropertyChanged(nameof(Block0ConfirmMessage));
                this.RaisePropertyChanged(nameof(IsAsking));
                break;
        }
    }

    public string WriteKind => ActionTag switch
    {
        null => string.Empty,
        { } t when t.IsMifareClassic() => Strings.Cards_WriteToMagic,
        { } t when t.IsUltralight() => Strings.Cards_WriteToUl,
        { } t when t.SenseType() == TagSenseType.Lf && t.CanWriteToTag() =>
            IsEm4305Write ? Strings.Cards_WriteToEm4305 : Strings.Cards_WriteToT55xx,
        _ => Strings.Cards_CannotWriteType,
    };

    public string WriteInstructions => ActionTag switch
    {
        { } t when t.IsMifareClassic() => MifareWrite.WriteInstructions,
        { } t when t.IsUltralight() =>
            Strings.Cards_WriteHintUl,
        { } t when t.SenseType() == TagSenseType.Lf =>
            IsEm4305Write ? Strings.Cards_WriteHintEm4305 : Strings.Cards_WriteHintT55xx,
        _ => string.Empty,
    };

    public string? WriteWarning => IsMifareWrite
        ? MifareWrite.WriteWarning
        : null;

    public string? Block0Warning => IsMifareWrite
        ? MifareWrite.Block0Warning
        : null;

    public bool HasCriticalBlock0Warning => IsMifareWrite && MifareWrite.HasCriticalBlock0Warning;

    public bool IsConfirmingBlock0 => MifareWrite.IsConfirmingBlock0;
    public bool IsBlock0ConfirmDanger => MifareWrite.IsBlock0ConfirmDanger;
    public string Block0ConfirmTitle => MifareWrite.Block0ConfirmTitle;
    public string? Block0ConfirmMessage => MifareWrite.Block0ConfirmMessage;
    public ICommand ConfirmBlock0Command => MifareWrite.ConfirmBlock0Command;
    public ICommand CancelBlock0Command => MifareWrite.CancelBlock0Command;

    private void RaiseCardInfo()
    {
        RaiseWriteKeyAvailability();
        this.RaisePropertyChanged(nameof(SelectedCardFolder));
        this.RaisePropertyChanged(nameof(CardFolderLabel));
        this.RaisePropertyChanged(nameof(CanExportDump));
        this.RaisePropertyChanged(nameof(CanAssignSelected));
        this.RaisePropertyChanged(nameof(AssignTip));
        this.RaisePropertyChanged(nameof(CanSaveKeys));
        this.RaisePropertyChanged(nameof(CanSaveMetrodroidKeys));
        this.RaisePropertyChanged(nameof(CanWriteSelected));
        this.RaisePropertyChanged(nameof(IsMifareWrite));
        this.RaisePropertyChanged(nameof(IsGen2Write));
        this.RaisePropertyChanged(nameof(HasWriteBlocks));
        this.RaisePropertyChanged(nameof(ShowWriteSectors));
        this.RaisePropertyChanged(nameof(IsUltralightWrite));
        this.RaisePropertyChanged(nameof(IsLfWrite));
        RaiseLfChip();
        this.RaisePropertyChanged(nameof(WriteUnit));
        this.RaisePropertyChanged(nameof(WritePasswordError));
        this.RaisePropertyChanged(nameof(WriteAccessConditionsError));
        this.RaisePropertyChanged(nameof(WriteCardIdError));
        this.RaisePropertyChanged(nameof(CanWriteProtection));
        this.RaisePropertyChanged(nameof(WriteLfSettingsReady));
        this.RaisePropertyChanged(nameof(ShowSaveWriteT55xxKey));
        this.RaisePropertyChanged(nameof(WriteKind));
        this.RaisePropertyChanged(nameof(WriteInstructions));
        this.RaisePropertyChanged(nameof(WriteWarning));
        this.RaisePropertyChanged(nameof(Block0Warning));
        this.RaisePropertyChanged(nameof(HasCriticalBlock0Warning));
    }

    private async Task DuplicateAsync()
    {
        if (!_library.IsReady) return;
        CardSave? card;
        try { card = ActionCard(); }
        catch (FormatException ex) { ReportError(ex.Message); return; }
        if (card is null) return;
        try
        {
            // The copy takes the unsaved edits; the original stays as last saved.
            var copy = card.Clone();
            copy.Name = await _library.FreeNameAsync(card.Name);
            await _library.AddAsync(copy);
            await SelectByIdAsync(copy.Id);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Duplicating card failed", ex);
            ReportError(ex.Message);
        }
    }

    private async Task ConfirmDeleteAsync()
    {
        if (!_library.IsReady || Selected is not { } s) return;
        var id = s.Id;
        SetSelected(null);
        try
        {
            await _library.RemoveAsync(id);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Deleting card failed", ex);
            ReportError(ex.Message);
        }
    }

    private Task ExportAsync() => RunAsync(async () =>
    {
        if (ActionCard() is not { } card) return;
        var name = await StorageService.SaveAsync(Strings.Cards_ExportCardTitle, $"{SafeFileName(card.Name)}.json", CardFormats.ExportJson(card), "json");
        if (name is not null) Notify(string.Format(Strings.Common_SavedFile, name));
    });

    /// <summary>Exports a MIFARE Classic card's memory as a raw .bin or Proxmark .eml dump.</summary>
    private Task ExportDumpAsync(bool bin) => RunAsync(async () =>
    {
        if (!CanExportDump || ActionCard() is not { } card) return;
        var dump = card.ToMifareDump();
        var safe = SafeFileName(card.Name);
        var name = bin
            ? await StorageService.SaveAsync(Strings.Cards_ExportBinTitle, $"{safe}.bin", dump.ToBin(), "bin")
            : await StorageService.SaveAsync(Strings.Cards_ExportEmlTitle, $"{safe}.eml",
                System.Text.Encoding.UTF8.GetBytes(dump.ToEml()), "eml");
        if (name is not null) Notify(string.Format(Strings.Common_SavedFile, name));
    });

    // ---- Save keys -------------------------------------------------------

    /// <summary>The open card's keys (see <see cref="CardEditorViewModel.Keys"/>); empty when none is open.</summary>
    private IReadOnlyList<byte[]> ActionKeys() =>
        _pane is CardsPane.Card or CardsPane.Add && _form is { } form ? form.Keys() : [];

    /// <summary>The open card has keys to save.</summary>
    public bool CanSaveKeys => ActionKeys().Count > 0;

    public bool CanSaveMetrodroidKeys => ActionTag?.IsMifareClassic() == true && CanSaveKeys;

    /// <summary>The saved dictionaries, each a choice of where to add the card's keys.</summary>
    public ObservableCollection<KeysTargetViewModel> KeysTargets { get; } = [];

    public bool HasKeysTargets => KeysTargets.Count > 0;

    public ICommand SaveKeysToNewDictionaryCommand { get; }
    public ICommand SaveKeysToFileCommand { get; }
    public ICommand SaveKeysToMetrodroidCommand { get; }

    private static string KeysText(IEnumerable<byte[]> keys) =>
        string.Concat(keys.Select(k => Convert.ToHexString(k) + "\n"));

    /// <summary>The open card's keys, one hex key per line, for the clipboard; null when it has none.</summary>
    public string? CardKeysText() => ActionKeys() is { Count: > 0 } keys ? KeysText(keys) : null;

    /// <summary>A link that opens the card in ChameLab (the web app, or the app via a pasted link); null without a card.</summary>
    public string? CardLinkText()
    {
        if (ActionCard() is not { } card) return null;
        try { return CardQr.Link(card); }
        catch (FormatException ex) { ReportError(ex.Message); return null; }
    }

    /// <summary>Confirms that the view put the card's link on the clipboard.</summary>
    public void NotifyLinkCopied() => Notify(string.Format(Strings.Cards_LinkCopied, ActionCard()?.Name));

    /// <summary>Confirms that the view put <paramref name="count"/> keys on the clipboard.</summary>
    public void NotifyKeysCopied(int count) => Notify(string.Format(Strings.Cards_KeysCopied, Loc.Plural(Strings.Plural_Keys, count)));

    private static string DictionaryName(DictionarySummary dict) =>
        string.IsNullOrWhiteSpace(dict.Name) ? Strings.Common_Untitled : dict.Name;

    private void RebuildKeysTargets() => RunAsyncOrSyncInTests(RebuildKeysTargetsAsync);

    private async Task RebuildKeysTargetsAsync()
    {
        if (!_dictionaries.IsReady)
        {
            _pendingKeyRebuild = true;
            KeysTargets.Clear();
            WriteT55xxKeysTargets.Clear();
            this.RaisePropertyChanged(nameof(HasKeysTargets));
            this.RaisePropertyChanged(nameof(HasWriteT55xxKeysTargets));
            return;
        }

        _keyTargetsCts?.Cancel();
        _keyTargetsCts?.Dispose();
        var cts = _keyTargetsCts = new CancellationTokenSource();
        var ct = cts.Token;
        try
        {
            var summaries = await _dictionaries.GetAllSummariesAsync(ct: ct);
            if (ct.IsCancellationRequested) return;

            KeysTargets.Clear();
            WriteT55xxKeysTargets.Clear();
            foreach (var summary in summaries)
            {
                var target = summary;
                KeysTargets.Add(new KeysTargetViewModel(new DictionaryItemViewModel(target),
                    AsyncCommand(() => AddKeysToAsync(target, ActionKeys()))));
                WriteT55xxKeysTargets.Add(new KeysTargetViewModel(new DictionaryItemViewModel(target),
                    AsyncCommand(() => AddKeysToAsync(target, WriteT55xxActionKeys()))));
            }
            this.RaisePropertyChanged(nameof(HasKeysTargets));
            this.RaisePropertyChanged(nameof(HasWriteT55xxKeysTargets));
        }
        catch (OperationCanceledException) { }
    }

    private async Task AddKeysToAsync(DictionarySummary target, IReadOnlyList<byte[]> keys)
    {
        if (keys.Count == 0 || !_dictionaries.IsReady) return;
        int added;
        try { added = await _dictionaries.AppendKeysAsync(target.Id, keys); }
        catch (Exception ex) { ReportError(ex.Message); return; }
        if (added == 0)
            Notify(string.Format(Strings.Cards_KeysAlreadyInDictionary, DictionaryName(target)));
        else
            Notify(string.Format(Strings.Cards_KeysAddedTo, Loc.Plural(Strings.Plural_Keys, added), DictionaryName(target)));
    }

    private async Task SaveKeysToNewDictionaryAsync()
    {
        var keys = ActionKeys();
        if (keys.Count == 0 || _form is not { } form || !_dictionaries.IsReady) return;
        var name = await _dictionaries.FreeNameAsync(form.Name);
        var dict = new KeyDictionary { Name = name, Color = form.Color, Keys = keys.Select(k => k.ToArray()).ToList() };
        try { await _dictionaries.AddAsync(dict); }
        catch (Exception ex) { ReportError(ex.Message); return; }
        Notify(string.Format(Strings.Cards_KeysSavedToNewDictionary, Loc.Plural(Strings.Plural_Keys, keys.Count), name));
    }

    private Task SaveKeysToFileAsync() => RunAsync(async () =>
    {
        var keys = ActionKeys();
        if (keys.Count == 0 || _form is not { } form) return;
        var data = System.Text.Encoding.UTF8.GetBytes(KeysText(keys));
        var name = await StorageService.SaveAsync(Strings.Cards_ExportKeysTitle, $"{SafeFileName(form.Name)}.dic", data, "dic");
        if (name is not null) Notify(string.Format(Strings.Common_SavedFile, name));
    });

    private Task SaveKeysToMetrodroidAsync() => RunAsync(async () =>
    {
        if (!CanSaveMetrodroidKeys || ActionCard() is not { } card) return;
        var data = CardFormats.ExportMetrodroidKeys(card);
        var name = await StorageService.SaveAsync(Strings.Cards_KeysToMetrodroid, $"{SafeFileName(card.Name)}-keys.json", data, "json");
        if (name is not null) Notify(string.Format(Strings.Common_SavedFile, name));
    });

    // ---- Save the password recovered while writing a T55xx (as Tools / T55xx does) ----

    /// <summary>The saved dictionaries, each a choice of where to add the recovered password.</summary>
    public ObservableCollection<KeysTargetViewModel> WriteT55xxKeysTargets { get; } = [];

    public bool HasWriteT55xxKeysTargets => WriteT55xxKeysTargets.Count > 0;

    /// <summary>At least one LF password (old or new) is available to save.</summary>
    public bool CanSaveWriteT55xxKey => _writeT55xxFoundKeyBytes is not null || _writeT55xxSetKeyBytes is not null;

    /// <summary>Shows the Save keys button after an LF write (disabled when neither password exists).</summary>
    public bool ShowSaveWriteT55xxKey => IsLfWrite && (IsWriteSuccessful || CanSaveWriteT55xxKey);

    public ICommand SaveWriteT55xxKeyToNewDictionaryCommand { get; }
    public ICommand SaveWriteT55xxKeyToFileCommand { get; }

    internal IReadOnlyList<byte[]> WriteT55xxActionKeys()
    {
        var keys = new List<byte[]>(2);
        if (_writeT55xxFoundKeyBytes is { Length: 4 } oldKey)
            keys.Add(oldKey);
        if (_writeT55xxSetKeyBytes is { Length: 4 } newKey &&
            (keys.Count == 0 || !keys[0].AsSpan().SequenceEqual(newKey)))
            keys.Add(newKey);
        return keys;
    }

    /// <summary>The recovered password, as a hex line for the clipboard; null when there is none.</summary>
    public string? WriteT55xxFoundKeyText() => WriteT55xxActionKeys() is { Count: > 0 } keys ? KeysText(keys) : null;

    private async Task SaveWriteT55xxKeyToNewDictionaryAsync()
    {
        var keys = WriteT55xxActionKeys();
        if (keys.Count == 0 || !_dictionaries.IsReady) return;
        var name = await _dictionaries.FreeNameAsync(IsEm4305Write ? Strings.Cards_Em4305Password : Strings.Tools_T55xxPassword);
        var dict = new KeyDictionary { Name = name, Keys = keys.Select(k => k.ToArray()).ToList() };
        try { await _dictionaries.AddAsync(dict); }
        catch (Exception ex) { ReportError(ex.Message); return; }
        Notify(string.Format(Strings.Cards_KeysSavedToNewDictionary, Loc.Plural(Strings.Plural_Keys, keys.Count), name));
    }

    private Task SaveWriteT55xxKeyToFileAsync() => RunAsync(async () =>
    {
        var keys = WriteT55xxActionKeys();
        if (keys.Count == 0) return;
        var data = System.Text.Encoding.UTF8.GetBytes(KeysText(keys));
        var name = await StorageService.SaveAsync(Strings.Cards_ExportKeysTitle, IsEm4305Write ? "em4305-key.dic" : "t55xx-key.dic", data, "dic");
        if (name is not null) Notify(string.Format(Strings.Common_SavedFile, name));
    });

    private static string SafeFileName(string name) =>
        string.Concat(name.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    private static async Task<IReadOnlyList<SlotInfo>> ReadSlotsWithSummariesAsync(ChameleonClient client)
    {
        var slots = await client.GetAllSlotsAsync();
        await client.ReadHfProfileSummariesAsync(slots);
        await client.ReadLfProfileSummariesAsync(slots);
        await client.ReadLfCyclesAsync(slots);
        return slots;
    }

    private Task RefreshSlotsAsync() => RunAsync(async () =>
    {
        var client = _device.Client;
        if (client is null) return;
        var slots = await ReadSlotsWithSummariesAsync(client);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { _slotInfos = slots; RebuildTargets(); });
    });

    private void RebuildTargets()
    {
        RaiseMfkey32Availability();
        SlotTargets.Clear();
        if (ActionTag is not { } tag) return;
        var sense = tag.SenseType() == TagSenseType.Lf ? TagSenseType.Lf : TagSenseType.Hf;
        foreach (var info in _slotInfos) SlotTargets.Add(new SlotTargetViewModel(info, sense, _library));
    }

    internal Task WriteAsync() => _writeTask = RunAwakeAsync(async () =>
    {
        var client = _device.Client;
        if (client is null || ActionCard() is not { } card) return;
        if (WriteAccessConditionsError is { } accessConditionsError)
        {
            ReportError(accessConditionsError);
            return;
        }
        if (!HasRequiredWriteKeys)
        {
            ReportError(Strings.Cards_RecoverGen2KeysFirst);
            return;
        }

        var version = _writeVersion;
        if (card.Tag.IsMifareClassic())
        {
            IsWriteSuccessful = await MifareWrite.ExecuteWriteAsync(
                card, OnWriteBlocks, text => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (version == _writeVersion) WriteProgressText = text;
                }));
            return;
        }

        var unit = card.Tag.IsUltralight() ? "page" : "block";
        var succeeded = false;
        (byte[] Uid, byte[] Password)? confirmedPassword = null;
        using var cts = new CancellationTokenSource();
        _writeCts = cts;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long lastProgress = -200;
        var progress = new PostedProgress<MifareProgress>(p =>
        {
            if (version != _writeVersion || cts.IsCancellationRequested) return;
            // Counts change at most ~7 times a second; completion is always delivered.
            if (clock.ElapsedMilliseconds - lastProgress < 150 && p.Done != p.Total) return;
            lastProgress = clock.ElapsedMilliseconds;
            WriteProgressText = $"{WriteUnit} {p.Done}/{p.Total}";
        });
        var blockProgress = new PostedProgress<MifareBlockProgress>(p =>
        {
            if (version == _writeVersion) OnWriteBlocks(p);
        });
        var keyProgress = new PostedProgress<MifareKeyProgress>(p =>
        {
            if (version == _writeVersion) WriteRecovery.ApplyKey(p);
        });
        var writeKeys = Array.Empty<byte[]>();
        DispatchOrRun(() =>
        {
            if (version != _writeVersion) return;
            WriteBlockStates = [];
            if (IsLfWrite)
            {
                ClearWriteT55xxResult();
                WriteT55xxProgress = 0;
            }
            WriteProgressText = Strings.Common_Starting;
            this.RaisePropertyChanged(nameof(CanChangeWriteOptions));
        });
        try
        {
            if (card.Tag.SenseType() == TagSenseType.Lf)
            {
                if (IsEm4305Write)
                {
                    var settings = WriteEm4305Settings;
                    var emKeys = await settings.BuildOldKeysAsync();
                    var mode = settings.SetNewKey ? Em4x05PasswordMode.Set :
                        settings.ClearKey ? Em4x05PasswordMode.Clear : Em4x05PasswordMode.Keep;
                    var useEmKnownKeys = !settings.KnowKey && settings.Keys.IncludeKnownCardKeys && _dictionaries.IsReady;
                    LfScanResult? originalEmTag = null;
                    byte[]? foundEmKey = null;
                    var emKnownSaved = false;
                    try
                    {
                        var emResult = await Em4x05PasswordRecovery.WriteAsync(client, card.Uid, emKeys, mode,
                            settings.BuildNewKey(), (done, total) => DispatchOrRun(() =>
                            {
                                if (version != _writeVersion) return;
                                WriteT55xxProgress = total == 0 ? 0 : 100.0 * done / total;
                                WriteProgressText = string.Format(Strings.Tools_T55xxProgress, done, total);
                            }), key =>
                            {
                                foundEmKey = key;
                                DispatchOrRun(() =>
                                {
                                    if (version != _writeVersion) return;
                                    _writeT55xxFoundKeyBytes = key;
                                    WriteT55xxFoundKey = key is null ? Strings.Tools_T55xxUnprotected : Hex.Spaced(key);
                                    this.RaisePropertyChanged(nameof(CanSaveWriteT55xxKey));
                                    this.RaisePropertyChanged(nameof(ShowSaveWriteT55xxKey));
                                });
                            }, cts.Token,
                            originalRead: original => originalEmTag = original,
                            knownPasswordAsync: useEmKnownKeys ? original => _dictionaries.KnownKeys.T55xxPasswordForIdAsync(original.Id) : null);
                        // LF known passwords are keyed by the broadcast ID for both writable chip families.
                        // Clear removes protection but retains the stored secret, which is still needed to re-key.
                        var storedKey = settings.SetNewKey ? emResult.NewKey : emResult.Key;
                        await RememberLfPasswordsAsync(emResult.Original ?? originalEmTag, emResult.Key,
                            new LfScanResult(card.Tag, card.Uid), storedKey);
                        emKnownSaved = true;
                        DispatchOrRun(() =>
                        {
                            if (version != _writeVersion) return;
                            _writeT55xxFoundKeyBytes = emResult.Key;
                            _writeT55xxSetKeyBytes = emResult.NewKey;
                            WriteT55xxUid = emResult.Uid.ToString("X8");
                            WriteT55xxProgress = 100;
                            WriteT55xxSetKey = emResult.NewKey is { } final ? Hex.Spaced(final) : Strings.Tools_T55xxUnprotected;
                            this.RaisePropertyChanged(nameof(CanSaveWriteT55xxKey));
                            this.RaisePropertyChanged(nameof(ShowSaveWriteT55xxKey));
                        });
                        succeeded = true;
                        ScanFeedback.Found();
                        Notify(string.Format(Strings.Cards_WroteEm4305, card.Name));
                        return;
                    }
                    finally
                    {
                        if (!emKnownSaved)
                            await RememberLfOriginalPasswordAsync(originalEmTag, foundEmKey);
                    }
                }
                var oldKeys = await WriteT55xxSettings.BuildOldKeysAsync();
                var newKey = WriteT55xxSettings.BuildNewKey();
                var keepPassword = WriteT55xxSettings.KeepKey;
                var clearPassword = WriteT55xxSettings.ClearKey;
                // The target tag's own learned password rides along only while the known keys are chosen.
                var useKnownKeys = !WriteT55xxSettings.KnowKey && WriteT55xxSettings.Keys.IncludeKnownCardKeys && _dictionaries.IsReady;
                LfScanResult? originalT55Tag = null;
                byte[]? foundT55Key = null;
                var t55KnownSaved = false;
                try
                {
                    var result = await T55xxPasswordRecovery.WriteAsync(client, card.Tag, card.Uid, oldKeys, newKey,
                        (done, total) => DispatchOrRun(() =>
                        {
                            if (version != _writeVersion) return;
                            WriteT55xxProgress = total == 0 ? 0 : 100.0 * done / total;
                            if (!cts.IsCancellationRequested)
                                WriteProgressText = string.Format(Strings.Tools_T55xxProgress, done, total);
                        }), original =>
                        {
                            originalT55Tag = original;
                            DispatchOrRun(() =>
                            {
                                if (version == _writeVersion) WriteT55xxUid = Hex.Spaced(original.Id);
                            });
                        }, key =>
                        {
                            foundT55Key = key;
                            DispatchOrRun(() =>
                            {
                                if (version != _writeVersion) return;
                                _writeT55xxFoundKeyBytes = key;
                                WriteT55xxFoundKey = key is null ? Strings.Tools_T55xxUnprotected : Hex.Spaced(key);
                                this.RaisePropertyChanged(nameof(CanSaveWriteT55xxKey));
                                this.RaisePropertyChanged(nameof(ShowSaveWriteT55xxKey));
                            });
                        }, knownPassword: null,
                        cts.Token, keepPassword, clearPassword,
                        knownPasswordAsync: useKnownKeys ? original => _dictionaries.KnownKeys.T55xxPasswordForIdAsync(original.Id) : null);
                    if (result is null) throw new InvalidOperationException(Strings.Tools_T55xxNoMatch);
                    await RememberLfPasswordsAsync(result.Original ?? originalT55Tag, result.Key, result.Card, result.NewKey);
                    t55KnownSaved = true;
                    DispatchOrRun(() =>
                    {
                        if (version != _writeVersion) return;
                        _writeT55xxFoundKeyBytes = result.Key;
                        _writeT55xxSetKeyBytes = result.NewKey;
                        WriteT55xxProgress = 100;
                        WriteT55xxSetKey = keepPassword ? null
                            : result.NewKey is { } written ? Hex.Spaced(written)
                            : Strings.Tools_T55xxUnprotected;
                        this.RaisePropertyChanged(nameof(CanSaveWriteT55xxKey));
                        this.RaisePropertyChanged(nameof(ShowSaveWriteT55xxKey));
                    });
                    succeeded = true;
                    ScanFeedback.Found();
                    Notify(string.Format(Strings.Cards_WroteT55xx, card.Name));
                    return;
                }
                finally
                {
                    if (!t55KnownSaved)
                        await RememberLfOriginalPasswordAsync(originalT55Tag, foundT55Key);
                }
            }

            IReadOnlyList<int> failed;
            if (card.Tag.IsUltralight())
            {
                await RememberCardKeysAsync(card);
                var pwd = Hex.TryParse(WritePassword, out var k) && k.Length > 0 ? k : null;
                var protection = RewriteProtection ? WriteProtection?.Settings : null;
                failed = await client.WriteUltralightUserPagesAsync(card, pwd, progress, cts.Token, blockProgress, protection,
                    knownPassword: null, (uid, password) => confirmedPassword = (uid, password),
                    knownPasswordAsync: _dictionaries.IsReady ? uid => _dictionaries.KnownKeys.PasswordForUidAsync(uid, cts.Token) : null);
            }
            else return;

            succeeded = failed.Count == 0;
            if (succeeded)
            {
                ScanFeedback.Found();
                Notify(string.Format(Strings.Cards_WroteCard, card.Name));
            }
            else
            {
                ScanFeedback.Missed();
                ReportError(Loc.Plural(card.Tag.IsUltralight() ? Strings.Plural_WriteFailedPages : Strings.Plural_WriteFailedBlocks,
                    failed.Count, card.Name, string.Join(", ", failed)));
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Notify(IsT55xxWrite ? Strings.Tools_T55xxCancelled
                : card.Tag.IsUltralight() ? Strings.Cards_WriteStoppedPages : Strings.Cards_WriteStoppedBlocks);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ScanFeedback.Missed();
            throw;
        }
        finally
        {
            if (confirmedPassword is { } confirmed)
                await RememberCardPasswordAsync(confirmed.Uid, confirmed.Password, card.Tag);
            if (ReferenceEquals(_writeCts, cts)) _writeCts = null;
            DispatchOrRun(() =>
            {
                if (version != _writeVersion) return;
                WriteBlockStates = WithBlocks(_writeBlockStates, 0, _writeBlockStates.Count,
                    MifareBlockState.Pending, onlyFrom: MifareBlockState.Reading);
                WriteProgressText = null;
                IsWriteSuccessful = succeeded;
            });
        }
    });
}
