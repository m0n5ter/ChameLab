using System;
using System.Windows.Input;
﻿using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using ChameLab.Services;
using ChameLab.Services.Sqlite;
using ChameLab.Models;
using ChameLab.Protocol;
using Avalonia.Threading;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

public sealed class MainViewModel : ViewModelBase
{
    private readonly DeviceService _device;
    private readonly CardLibrary _cards;
    private readonly ConnectViewModel _connect;
    private PageViewModelBase _currentPage;
    private readonly List<NavigationEntry> _navigationHistory = [];
    private bool _returnOnContentClose;
    private bool _exiting;
    private bool _viewAttached = !OperatingSystem.IsAndroid();

    private DateTime _exitHintShownAt;
    private readonly DispatcherTimer _liveRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private byte _liveSlotsDirty;
    private byte _liveEditorDirty;
    private bool _livePositionsDirty;
    private bool _liveRefreshing;

    private sealed record NavigationEntry(PageViewModelBase Page, bool ReturnOnContentClose);

    /// <summary>How long a second Back press still counts as confirming the exit.</summary>
    private static readonly TimeSpan ExitConfirmWindow = TimeSpan.FromSeconds(2);

    public MainViewModel(DeviceService device, CardLibrary cards, DictionaryLibrary dictionaries,
        FirmwareUpdateService firmware)
    {
        _device = device;
        _cards = cards;

        Firmware = new FirmwareUpdateViewModel(device, firmware, prepareDeviceForUpdate: PrepareDeviceForUpdateAsync);
        _connect = new ConnectViewModel(device, AppServices.Sharing, Firmware);
        Chameleon = new ChameleonViewModel(device, cards, Firmware);
        Cards = new CardsViewModel(device, cards, dictionaries);
        Slots = new SlotsViewModel(device, cards, dictionaries, () => Cards.FolderTree.Location);
        Dictionaries = new DictionariesViewModel(dictionaries, cards);
        Tools = new ToolsViewModel(device, dictionaries, cards) { CardWriter = Cards };
        AppUpdate = new AppUpdateViewModel();
        Settings = new SettingsViewModel(cards, dictionaries, AppUpdate);

        Chameleon.DeviceImported += () => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(CurrentPage, Slots)) Slots.RequestReload();
        });

        foreach (var page in new PageViewModelBase[] { Cards, Slots, Tools })
            page.ContentClosed += () =>
            {
                if (ReferenceEquals(CurrentPage, page) && _returnOnContentClose) GoBack();
            };

        _liveRefreshTimer.Tick += async (_, _) => await RefreshLiveDeviceAsync();
        device.DeviceChanged += state =>
        {
            var source = device.Client;
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(device.Client, source) || device.LiveState is null) return;
                Chameleon.ApplyLiveState(state);
                Slots.ApplyLiveState(state);
                _liveSlotsDirty |= state.ChangedSlots;
                _liveEditorDirty |= state.ChangedSlots;
                _livePositionsDirty = state.FieldActive;
                if (Slots.Editor is { } editor && editor.SlotIndex != state.ActiveSlot) _liveEditorDirty = 255;
                _liveRefreshTimer.Start();
            });
        };
        device.StateChanged += state => Dispatcher.UIThread.Post(() =>
        {
            if (state == ConnectionState.Connected) return;
            _liveRefreshTimer.Stop();
            _liveSlotsDirty = _liveEditorDirty = 0;
            _livePositionsDirty = false;
            Chameleon.ClearSlots();
        });

        // Chameleon takes the place of Connect once a device is attached.
        _connectedPages = [Chameleon, Slots, Cards, Dictionaries, Tools, Settings];
        // Without a device only the app-side pages make sense, behind Connect to attach one.
        _disconnectedPages = [_connect, Cards, Dictionaries, Tools, Settings];
        NavPages = new ObservableCollection<PageViewModelBase>(_disconnectedPages);

        _currentPage = _connect;
        DiagnosticLog.Record("Page: connect");

        NavigateCommand = ReactiveCommand.CreateFromTask<PageViewModelBase>(NavigateAsync);
        OpenTabCommand = AsyncCommand<PageViewModelBase>(OpenTabAsync);
        OpenLibraryFolderCommand = AsyncCommand<object>(OpenLibraryFolderAsync);
        DisconnectCommand = ReactiveCommand.CreateFromTask(DisconnectAsync,
            this.WhenAnyValue(x => x.IsNavigationLocked, locked => !locked));
        TogglePaneCommand = ReactiveCommand.Create(() => { IsPaneOpen = !IsPaneOpen; });
        AddCardCommand = ReactiveCommand.CreateFromTask(AddCardAsync,
            this.WhenAnyValue(x => x.CurrentPage, x => x.Cards.IsPickingSource,
                (page, picking) => !(ReferenceEquals(page, Cards) && picking)));

        AddDictionaryCommand = ReactiveCommand.CreateFromTask(AddDictionaryAsync,
            this.WhenAnyValue(x => x.CurrentPage, x => x.Dictionaries.IsPickingSource,
                (page, picking) => !(ReferenceEquals(page, Dictionaries) && picking)));

        // Page titles are read again by the rebuilt views; the header text is kept here.
        LocalizationService.LanguageChanged += () =>
        {
            UpdateDeviceSummary();
            RaiseHeaderResourcesChanged();
            UpdateContentBackTarget();
            RaiseLibraryStateChanged();
        };

        RetryLibraryCommand = ReactiveCommand.CreateFromTask(RetryLibraryAsync);
        ExportLegacyBackupCommand = ReactiveCommand.CreateFromTask(ExportLegacyBackupAsync);
        AppServices.LibraryStore.StateChanged += OnLibraryStateChanged;

        Slots.OpenCardRequested += card => _ = OpenSlotCardAsync(card);
        Slots.CompareCardsRequested += (saved, slot) => _ = CompareSlotCardAsync(saved, slot);
        Slots.SlotWrittenAndRefreshed += (slots, slotIndex) =>
        {
            Chameleon.ApplyLiveSlots(slots);
            var bit = (byte)(1 << (slotIndex - 1));
            _liveSlotsDirty &= (byte)~bit;
            _liveEditorDirty &= (byte)~bit;
            if (!_livePositionsDirty && _liveSlotsDirty == 0 && (_liveEditorDirty == 0 || !ReferenceEquals(CurrentPage, Slots)))
                _liveRefreshTimer.Stop();
        };
        Chameleon.EditSlotRequested += async index =>
        {
            try
            {
                Slots.RequestOpenSlot(index);
                await NavigateToContentAsync(Slots);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Record("Opening slot editor failed", ex);
                Chameleon.ReportError(ex.Message);
            }
        };
        Chameleon.ScanRequested += async (band, continuous) =>
        {
            if (Cards.HasUnsavedWork)
            {
                await NavigateToContentAsync(Cards);
                if (ReferenceEquals(CurrentPage, Cards)) Cards.RequestScan(band, continuous);
                return;
            }
            await Cards.ScanFromDeviceAsync(band, continuous);
            if (_device.State == ConnectionState.Connected && ReferenceEquals(CurrentPage, Chameleon))
                await NavigateToContentAsync(Cards);
        };
        Tools.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ToolsViewModel.IsConsoleRunning)) this.RaisePropertyChanged(nameof(IsNavigationLocked));
        };
        Slots.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SlotsViewModel.IsAsking)) RaisePageDialogProperties();
        };
        Cards.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CardsViewModel.CurrentFolder)) RaiseNavSelection();
            if (e.PropertyName == nameof(CardsViewModel.IsAsking)) RaisePageDialogProperties();
        };
        Dictionaries.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DictionariesViewModel.CurrentFolder)) RaiseNavSelection();
            if (e.PropertyName == nameof(DictionariesViewModel.IsAsking)) RaisePageDialogProperties();
        };
        NavPages.CollectionChanged += (_, _) => SyncNavItems();
        Cards.FolderTree.NavFolders.CollectionChanged += (_, _) => SyncNavItems();
        Dictionaries.FolderTree.NavFolders.CollectionChanged += (_, _) => SyncNavItems();
        SyncNavItems();
        Chameleon.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ChameleonViewModel.Battery) or nameof(ChameleonViewModel.StorageStats))
                RaiseHeaderResourcesChanged();
        };
        _device.StateChanged += OnStateChanged;
        UpdateWatching();
        _ = AppUpdate.CheckInBackgroundAsync();
        Firmware.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FirmwareUpdateViewModel.IsInstalling)) UpdateWatching();
        };
        // A shared card's link that opened the web app; after start-up, once the shell is shown.
        AppLinks.Subscribe(link => Dispatcher.UIThread.Post(() => _ = OpenLinkAsync(link)));
    }

    private async Task RefreshLiveDeviceAsync()
    {
        if (_liveRefreshing) return;
        var entered = false;
        try
        {
            var client = _device.Client;
            if (client is null || _device.LiveState is not { } state)
            {
                _liveRefreshTimer.Stop();
                return;
            }
            if (CurrentPage.HasActivity || Cards.ContinuousScan.IsRunning || Slots.HasActivity || Slots.IsApplying || Chameleon.HasActivity || Tools.IsConsoleRunning) return;
            _liveRefreshing = true;
            entered = true;
            if (state.FieldActive)
            {
                // During emulation only read the current indexes. Keep content invalidations
                // queued until the field is gone, when full profile reads are safe.
                if (_livePositionsDirty)
                {
                    _livePositionsDirty = false;
                    try
                    {
                        if (!await RefreshLivePositionsAsync(client, state.ActiveSlot)) _livePositionsDirty = true;
                    }
                    catch { _livePositionsDirty = true; throw; }
                }
                if (!_livePositionsDirty && _device.LiveState?.FieldActive == true) _liveRefreshTimer.Stop();
                return;
            }
            _livePositionsDirty = false;
            if (_liveSlotsDirty != 0)
            {
                var dirty = _liveSlotsDirty;
                _liveSlotsDirty = 0;
                try
                {
                    var slots = await client.WithSlotLockAsync(async () =>
                    {
                        var all = await client.GetAllSlotsAsync();
                        await client.ReadHfProfileSummariesAsync(all);
                        await client.ReadLfProfileSummariesAsync(all);
                        await client.ReadLfCyclesAsync(all);
                        return all;
                    });
                    if (!ReferenceEquals(_device.Client, client)) return;
                    Chameleon.ApplyLiveSlots(slots);
                    Slots.ApplyLiveSlots(slots);
                    await Chameleon.RefreshStorageStatsAsync(client);
                }
                catch { _liveSlotsDirty |= dirty; throw; }
            }
            if (ReferenceEquals(CurrentPage, Slots) && !state.FieldActive && _liveEditorDirty != 0)
            {
                var dirty = _liveEditorDirty;
                _liveEditorDirty = 0;
                if (!await Slots.RefreshLiveEditorAsync(dirty)) _liveEditorDirty |= dirty;
            }
            if (!_livePositionsDirty && _liveSlotsDirty == 0 && (_liveEditorDirty == 0 || !ReferenceEquals(CurrentPage, Slots)))
                _liveRefreshTimer.Stop();
        }
        catch (Exception ex)
        {
            // Keep invalidations for retry without disrupting the current page with background errors.
            DiagnosticLog.Record("Live device refresh failed", ex);
        }
        finally
        {
            if (entered) _liveRefreshing = false;
        }
    }

    private async Task<bool> RefreshLivePositionsAsync(ChameleonClient client, int slot)
    {
        var overview = Chameleon.Slots.FirstOrDefault(s => s.Index == slot);
        var item = Slots.Slots.FirstOrDefault(s => s.Index == slot);
        var editor = Slots.Editor is { } candidate && candidate.SlotIndex == slot ? candidate : null;
        var info = (ReferenceEquals(CurrentPage, Slots) ? item ?? overview : overview ?? item)?.Info;
        var readHf = info?.HfProfileCount > 1 || editor?.HfProfiles.CanRefreshRuntimePosition == true;
        var readLf = info?.LfProfileCount > 1 || editor?.LfProfiles.CanRefreshRuntimePosition == true;
        var readLegacy = !readLf && info?.LfCycleCards.Length > 0;
        if (!readHf && !readLf && !readLegacy) return true;

        CardProfilePosition? hf = null, lf = null;
        LfCyclePosition? legacy = null;
        var read = await client.Connection.TryRunWhenIdleAsync(async () =>
        {
            if (readHf) hf = await client.GetHfProfilePositionAsync(slot);
            if (readLf) lf = await client.GetLfProfilePositionAsync(slot);
            if (readLegacy && (await client.GetCapabilitiesAsync()).Contains((ushort)Command.LfGetCyclePos) && await client.GetActiveSlotAsync() == slot)
                legacy = await client.GetLfCyclePositionAsync();
        });
        if (!read || !ReferenceEquals(_device.Client, client) || _device.LiveState?.ActiveSlot != slot) return read;

        foreach (var row in new[] { overview, item })
        {
            if (row is null) continue;
            if (hf is not null && hf.Count == row.Info.HfProfileCount) row.SetActiveCardIndex(true, hf.SelectedIndex);
            if (lf is not null && lf.Count == row.Info.LfProfileCount) row.SetActiveCardIndex(false, lf.SelectedIndex);
            if (legacy is { } pos && row.Info.LfProfileCount == 0 && pos.Count == row.Info.LfCycleCards.Length + 1)
                row.SetActiveCardIndex(false, pos.Index);
        }
        if (editor is not null && ReferenceEquals(Slots.Editor, editor) && !editor.HasPendingChanges && !editor.HasActivity && !editor.IsApplying)
        {
            if (hf is not null) editor.HfProfiles.ApplyRuntimePosition(hf);
            if (lf is not null) editor.LfProfiles.ApplyRuntimePosition(lf);
            if (legacy is { } pos) editor.ApplyLiveCyclePosition(pos);
        }
        return true;
    }

    private async Task OpenLinkAsync(string link)
    {
        if (!CardQr.TryParse(link, out _)) return;
        try
        {
            await NavigateAsync(Cards);
            Cards.ReceiveQrLink(link);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Opening card link failed", ex);
            CurrentPage.ReportError(ex.Message);
        }
    }

    public ConnectViewModel Connect => _connect;
    /// <summary>Version check and install dialog; the dialog overlays the whole shell.</summary>
    public FirmwareUpdateViewModel Firmware { get; }
    /// <summary>Whether a newer ChameLab is out; shown in the top bar and in Settings.</summary>
    public AppUpdateViewModel AppUpdate { get; }
    /// <summary>The connected device: status, firmware and its settings.</summary>
    public ChameleonViewModel Chameleon { get; }
    public SlotsViewModel Slots { get; }
    public CardsViewModel Cards { get; }
    public DictionariesViewModel Dictionaries { get; }
    /// <summary>Tools: HF and LF sniffing. Captures also load from files, so it is listed without a device too.</summary>
    public ToolsViewModel Tools { get; }
    public SettingsViewModel Settings { get; }

    private readonly PageViewModelBase[] _connectedPages;
    private readonly PageViewModelBase[] _disconnectedPages;

    /// <summary>Pages listed in the navigation pane: the full set when connected, the app-side ones without a device.</summary>
    public ObservableCollection<PageViewModelBase> NavPages { get; }

    public PageViewModelBase CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (!ReferenceEquals(_currentPage, value)) DiagnosticLog.Record($"Page: {value.Icon}");
            this.RaiseAndSetIfChanged(ref _currentPage, value);
            RaisePageDialogProperties();
            if (_device.LiveState is not null) _liveRefreshTimer.Start();
            RaiseNavSelectionProperties();
            UpdateWatching();
        }
    }

    public bool IsCardsDialogOpen => ReferenceEquals(CurrentPage, Cards) && Cards.IsAsking;
    public bool IsDictionariesDialogOpen => ReferenceEquals(CurrentPage, Dictionaries) && Dictionaries.IsAsking;
    public bool IsSlotsDialogOpen => ReferenceEquals(CurrentPage, Slots) && Slots.IsAsking;
    public bool IsPageDialogOpen => IsCardsDialogOpen || IsDictionariesDialogOpen || IsSlotsDialogOpen;

    private void RaisePageDialogProperties()
    {
        this.RaisePropertyChanged(nameof(IsCardsDialogOpen));
        this.RaisePropertyChanged(nameof(IsDictionariesDialogOpen));
        this.RaisePropertyChanged(nameof(IsSlotsDialogOpen));
        this.RaisePropertyChanged(nameof(IsPageDialogOpen));
    }

    /// <summary>
    /// Looks for devices only while the Connect page, which lists them, is shown and nothing is
    /// connected. Scanning on other pages wasted battery and, on Android, filled the heap with
    /// Java objects for every nearby device's advertisement: each garbage collection then had to
    /// check them with the Java side and froze the app for 100-200 ms every few seconds.
    /// </summary>
    private void UpdateWatching()
    {
        if (_exiting || !_viewAttached) return;
        // A firmware install looks for the bootloader itself: a Connect page scan running beside
        // it would cut its BLE scan short, so watching resumes only once the install is over.
        if (ReferenceEquals(_currentPage, _connect) && _device.State != ConnectionState.Connected && !Firmware.IsInstalling)
            _connect.StartWatching();
        else
            _connect.StopWatching();
    }

    // A replaced Android activity can still receive events from the shared device service.
    internal void SetViewAttached(bool attached)
    {
        if (_viewAttached == attached) return;
        _viewAttached = attached;
        if (attached) UpdateWatching();
        else _connect.StopWatching();
    }

    /// <summary>The page shown, for the bottom tab bar of narrow layouts (the folders stay in the pane).</summary>
    public PageViewModelBase? SelectedNavPage
    {
        get => _clearingNavSelection ? null : NavPages.Contains(_currentPage) ? _currentPage : null;
        set
        {
            if (!_clearingNavSelection && !_swappingNavPages && value is not null && !ReferenceEquals(value, _currentPage)
                && OpenTabCommand.CanExecute(value)) OpenTabCommand.Execute(value);
        }
    }

    /// <summary>
    /// The navigation list in three parts: the device pages above the library (Connect or Chameleon,
    /// Slots), the library itself (Cards and Dictionaries, each with its folders under it), which
    /// alone scrolls, and the pages below it (Tools, Settings).
    /// </summary>
    public ObservableCollection<object> NavTopItems { get; } = [];
    public ObservableCollection<object> NavLibraryItems { get; } = [];
    public ObservableCollection<object> NavBottomItems { get; } = [];

    /// <summary>The page whose folders these are.</summary>
    private PageViewModelBase PageOf(FolderBrowser tree) => ReferenceEquals(tree, Cards.FolderTree) ? Cards : Dictionaries;

    /// <summary>The folder shown on the page shown, if it has folders and shows one.</summary>
    private FolderViewModel? ShownFolder =>
        ReferenceEquals(_currentPage, Cards) ? Cards.CurrentFolder
        : ReferenceEquals(_currentPage, Dictionaries) ? Dictionaries.CurrentFolder
        : null;

    /// <summary>Keeps the navigation lists in step with the pages and folders, in place (so a folder being renamed keeps its row).</summary>
    private void SyncNavItems()
    {
        var top = new List<object>();
        var library = new List<object>();
        var bottom = new List<object>();
        foreach (var page in NavPages)
        {
            if (ReferenceEquals(page, Cards))
            {
                library.Add(page);
                library.AddRange(Cards.FolderTree.NavFolders);
            }
            else if (ReferenceEquals(page, Dictionaries))
            {
                library.Add(page);
                library.AddRange(Dictionaries.FolderTree.NavFolders);
            }
            else (library.Count == 0 ? top : bottom).Add(page);
        }
        SyncList(NavTopItems, top);
        SyncList(NavLibraryItems, library);
        SyncList(NavBottomItems, bottom);
        if (!_swappingNavPages) RaiseNavSelection();
    }

    private static void SyncList(ObservableCollection<object> items, List<object> wanted)
    {
        for (var i = items.Count - 1; i >= 0; i--)
            if (!wanted.Contains(items[i])) items.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            var at = items.IndexOf(wanted[i]);
            if (at < 0) items.Insert(i, wanted[i]);
            else if (at != i) items.Move(at, i);
        }
    }

    /// <summary>Each navigation list's selection: the place shown when it is in that list, nothing otherwise.</summary>
    public object? SelectedNavTopItem
    {
        get => SelectedIn(NavTopItems);
        set { if (value is not null) SelectedNavItem = value; }
    }

    public object? SelectedNavLibraryItem
    {
        get => SelectedIn(NavLibraryItems);
        set { if (value is not null) SelectedNavItem = value; }
    }

    public object? SelectedNavBottomItem
    {
        get => SelectedIn(NavBottomItems);
        set { if (value is not null) SelectedNavItem = value; }
    }

    private object? SelectedIn(ObservableCollection<object> items) =>
        SelectedNavItem is { } item && items.Contains(item) ? item : null;

    private void RaiseNavSelectionProperties()
    {
        this.RaisePropertyChanged(nameof(SelectedNavItem));
        this.RaisePropertyChanged(nameof(SelectedNavPage));
        this.RaisePropertyChanged(nameof(SelectedNavTopItem));
        this.RaisePropertyChanged(nameof(SelectedNavLibraryItem));
        this.RaisePropertyChanged(nameof(SelectedNavBottomItem));
    }

    /// <summary>
    /// Two-way selection for the navigation list: the page shown, or the folder shown.
    /// </summary>
    public object? SelectedNavItem
    {
        get => _clearingNavSelection ? null
            : ShownFolder is { } folder ? folder
            : NavPages.Contains(_currentPage) ? _currentPage : null;
        set
        {
            if (_clearingNavSelection || _swappingNavPages || ReferenceEquals(value, SelectedNavItem)) return;
            switch (value)
            {
                case CardsViewModel or DictionariesViewModel or FolderViewModel:
                    if (OpenLibraryFolderCommand.CanExecute(value)) OpenLibraryFolderCommand.Execute(value);
                    break;
                case PageViewModelBase page:
                    if (!ReferenceEquals(page, _currentPage)) _ = NavigateAsync(page);
                    break;
            }
        }
    }

    private bool _clearingNavSelection;

    /// <summary>
    /// Puts the list's highlight on the place shown, now and once more after layout: unsaved work may
    /// have kept the page where it was, and folders added or moving to a new place drop the highlight
    /// (while the list still holds the item as selected, so it is cleared before it is set again).
    /// </summary>
    private void RaiseNavSelection()
    {
        RaiseNavSelectionProperties();
        Dispatcher.UIThread.Post(() =>
        {
            _clearingNavSelection = true;
            RaiseNavSelectionProperties();
            _clearingNavSelection = false;
            RaiseNavSelectionProperties();
        }, DispatcherPriority.Background);
    }

    private Task OpenTabAsync(PageViewModelBase page)
    {
        if (page is CardsViewModel cards)
        {
            var path = ReferenceEquals(page, CurrentPage) && (!cards.IsSinglePane || (!cards.HasPane && cards.Selected is null))
                ? FolderPath.Parent(cards.FolderTree.Location) : cards.FolderTree.Location;
            return NavigateLibraryAsync(page, path);
        }
        if (page is DictionariesViewModel dictionaries)
        {
            var path = ReferenceEquals(page, CurrentPage) && (!dictionaries.IsSinglePane || (!dictionaries.HasPane && dictionaries.Selected is null))
                ? FolderPath.Parent(dictionaries.FolderTree.Location) : dictionaries.FolderTree.Location;
            return NavigateLibraryAsync(page, path);
        }
        if (ReferenceEquals(page, Tools) && ReferenceEquals(CurrentPage, Tools))
            return OpenToolsRootAsync();
        if (ReferenceEquals(page, Slots) && ReferenceEquals(CurrentPage, Slots))
        {
            if (IsNavigationLocked) return Task.CompletedTask;
            if (IsCompact) IsPaneOpen = false;
            _returnOnContentClose = false;
            Slots.CloseCommand.Execute(null);
            return Task.CompletedTask;
        }
        return ReferenceEquals(page, CurrentPage) ? Task.CompletedTask : NavigateAsync(page);
    }

    private async Task OpenToolsRootAsync()
    {
        if (IsNavigationLocked) return;
        if (IsCompact) IsPaneOpen = false;
        if (Tools.IsHome || !Tools.BackCommand.CanExecute(null)) return;

        // Close any tool dialogs just as when navigating away from the page.
        try { await Tools.OnDeactivatedAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Closing tool failed", ex);
            Tools.ReportError(ex.Message);
            return;
        }

        if (!ReferenceEquals(CurrentPage, Tools) || !Tools.BackCommand.CanExecute(null)) return;
        _returnOnContentClose = false;
        Tools.BackCommand.Execute(null);
    }

    private Task OpenLibraryFolderAsync(object item) => item switch
    {
        FolderViewModel folder => NavigateLibraryAsync(PageOf(folder.Owner), folder.Path),
        CardsViewModel or DictionariesViewModel => NavigateLibraryAsync((PageViewModelBase)item, null),
        _ => Task.CompletedTask,
    };

    private async Task NavigateLibraryAsync(PageViewModelBase page, string? path)
    {
        if (IsNavigationLocked) return;
        if (!ReferenceEquals(CurrentPage, page))
        {
            await NavigateAsync(page);
            // A previously hidden library page may have a different width now.
            if (!IsHeadlessTest) await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        }
        if (!ReferenceEquals(CurrentPage, page)) return;
        if (IsCompact) IsPaneOpen = false;

        var visibleList = page switch
        {
            CardsViewModel { IsSinglePane: false } => Cards.FolderTree,
            DictionariesViewModel { IsSinglePane: false } => Dictionaries.FolderTree,
            _ => null,
        };
        if (visibleList is not null)
        {
            try { await visibleList.ShowAsync(path); }
            catch (Exception ex)
            {
                DiagnosticLog.Record("Opening library folder failed", ex);
                page.ReportError(ex.Message);
            }
            RaiseNavSelection();
            return;
        }

        void FolderShown()
        {
            if (!ReferenceEquals(CurrentPage, page)) return;
            _returnOnContentClose = false;
            UpdateContentBackTarget();
            RaiseNavSelection();
        }

        if (page is CardsViewModel cards) await cards.ShowFolderFromNavigationAsync(path, FolderShown);
        else if (page is DictionariesViewModel dictionaries) await dictionaries.ShowFolderFromNavigationAsync(path, FolderShown);
        // Restore the highlight while waiting for an unsaved-changes decision, too.
        RaiseNavSelection();
    }

    /// <summary>Set by the view when the window is too narrow to dock the pane (it overlays content).</summary>
    public bool IsCompact { get; set; }

    /// <summary>
    /// A console command is running: it has the device to itself, so the rest of the app (other pages,
    /// Disconnect) stays out of reach until it ends or is canceled.
    /// </summary>
    public bool IsNavigationLocked => Tools.IsConsoleRunning;

    public bool IsConnected
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsPaneOpen
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = true;

    public string DeviceSummary
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = Strings.Main_NotConnected;

    public bool HasHeaderBattery => IsConnected && Chameleon.Battery is not null;
    public bool HasHeaderStorage => IsConnected && Chameleon.StorageStats is not null;
    public bool HasHeaderResources => HasHeaderBattery || HasHeaderStorage;
    public bool ShowConnectedDot => IsConnected && !HasHeaderResources;
    public int HeaderBatteryPercent => Math.Clamp(Chameleon.Battery?.Percent ?? 0, 0, 100);
    public int HeaderStoragePercent => Chameleon.StorageStats?.UsedAfterGcPercent ?? 0;
    public string HeaderDeviceName => _device.DeviceInfo?.ModelName ?? Strings.Main_Connected;
    public string? HeaderFirmwareVersion => _device.DeviceInfo?.FullFirmwareVersion;

    public string HeaderConnectionTip
    {
        get
        {
            var lines = new List<string> { DeviceSummary };
            if (HasHeaderBattery && Chameleon.Battery is { } battery)
            {
                var batteryText = $"{Strings.Chameleon_BatteryHeader}: {HeaderBatteryPercent}%";
                if (battery.Millivolts > 0)
                    batteryText += $" ({string.Format(Strings.Chameleon_BatteryVolts, battery.Volts)})";
                lines.Add(batteryText);
            }
            if (HasHeaderStorage && Chameleon.StorageStats is { } stats)
                lines.Add($"{Strings.Storage_FdsHeader}: {HeaderStoragePercent}% - {string.Format(Strings.Storage_FreeAfterGcFormat, stats.FreeAfterGcKiB)}");
            return string.Join(Environment.NewLine, lines);
        }
    }

    private void RaiseHeaderResourcesChanged()
    {
        this.RaisePropertyChanged(nameof(HasHeaderBattery));
        this.RaisePropertyChanged(nameof(HasHeaderStorage));
        this.RaisePropertyChanged(nameof(HasHeaderResources));
        this.RaisePropertyChanged(nameof(ShowConnectedDot));
        this.RaisePropertyChanged(nameof(HeaderBatteryPercent));
        this.RaisePropertyChanged(nameof(HeaderStoragePercent));
        this.RaisePropertyChanged(nameof(HeaderConnectionTip));
    }

    /// <summary>"Press Back again to exit", shown after a Back press on the start page.</summary>
    public bool IsExitHintVisible
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>The page Back returns to before leaving the app: where the current session starts.</summary>
    private PageViewModelBase StartPage => IsConnected ? Chameleon : _connect;

    /// <summary>
    /// Steps back inside the shell for the system Back button: closes the overlaid navigation
    /// pane, else returns through the visited pages. False at the start, so the app may close.
    /// </summary>
    public bool TryGoBack()
    {
        if (IsCompact && IsPaneOpen)
        {
            IsPaneOpen = false;
            return true;
        }
        if (IsNavigationLocked) return true;
        if (GoBack()) return true;
        if (ReferenceEquals(CurrentPage, StartPage)) return false;
        _ = NavigateAsync(StartPage, remember: false, returnOnContentClose: false);
        return true;
    }

    private bool GoBack()
    {
        if (IsNavigationLocked) return false;
        while (_navigationHistory.Count > 0)
        {
            var entry = _navigationHistory[^1];
            _navigationHistory.RemoveAt(_navigationHistory.Count - 1);
            // Removing unavailable device pages can leave adjacent visits to the same page.
            if (ReferenceEquals(entry.Page, CurrentPage)) continue;
            _ = NavigateAsync(entry.Page, remember: false, returnOnContentClose: entry.ReturnOnContentClose);
            return true;
        }
        return false;
    }

    /// <summary>
    /// The first Back on the start page only shows a hint; a second one within a couple of
    /// seconds is let through and closes the app.
    /// </summary>
    public bool ConfirmExit()
    {
        if (IsExitHintVisible && DateTime.UtcNow - _exitHintShownAt < ExitConfirmWindow) return true;
        var shownAt = _exitHintShownAt = DateTime.UtcNow;
        IsExitHintVisible = true;
        DispatcherTimer.RunOnce(() =>
        {
            if (_exitHintShownAt == shownAt) IsExitHintVisible = false;
        }, ExitConfirmWindow);
        return false;
    }

    public ICommand NavigateCommand { get; }
    public ICommand OpenTabCommand { get; }
    public ICommand OpenLibraryFolderCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand TogglePaneCommand { get; }
    /// <summary>The navigation pane's Add card: opens Cards (from any page) and starts a new card there.</summary>
    public ICommand AddCardCommand { get; }

    /// <summary>The navigation pane's Add on Dictionaries: opens the page and where a new dictionary comes from.</summary>
    public ICommand AddDictionaryCommand { get; }

    private Task NavigateAsync(PageViewModelBase page) =>
        NavigateAsync(page, remember: true, returnOnContentClose: false);

    /// <summary>A shortcut opened an editor or tool directly: its Back returns to the caller.</summary>
    internal Task NavigateToContentAsync(PageViewModelBase page) =>
        NavigateAsync(page, remember: true, returnOnContentClose: true);

    private async Task NavigateAsync(PageViewModelBase page, bool remember, bool returnOnContentClose)
    {
        if (page is null) return;
        // Held on the console while its command runs; the selection snaps back to it.
        if (IsNavigationLocked && !ReferenceEquals(page, CurrentPage))
        {
            RaiseNavSelection();
            return;
        }
        var leaving = CurrentPage;
        if (!ReferenceEquals(leaving, page))
        {
            if (remember) _navigationHistory.Add(new NavigationEntry(leaving, _returnOnContentClose));
            _returnOnContentClose = returnOnContentClose;
            IsExitHintVisible = false;
            if (ReferenceEquals(page, Slots)) Slots.RequestOpenActiveSlot();
        }
        CurrentPage = page;
        UpdateContentBackTarget();
        if (IsCompact) IsPaneOpen = false;
        if (!ReferenceEquals(leaving, page))
        {
            leaving.ClearMessages();
            try { await leaving.OnDeactivatedAsync(); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                DiagnosticLog.Record($"Page deactivation failed: {leaving.Icon}", ex);
            }
        }
        try { await page.OnActivatedAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLog.Record($"Page activation failed: {page.Icon}", ex);
            page.ReportError(ex.Message);
        }
    }

    private void UpdateContentBackTarget() => Cards.BackPageTitle =
        ReferenceEquals(CurrentPage, Cards) && _returnOnContentClose && _navigationHistory.Count > 0
            ? _navigationHistory[^1].Page.Title : null;

    private async Task OpenCardAsync(string id)
    {
        await NavigateAsync(Cards);
        Cards.OpenCard(id);
    }

    private async Task OpenSlotCardAsync(CardSave card)
    {
        var preload = !Cards.HasUnsavedWork;
        try
        {
            if (preload) Cards.BeginExternalCardLoad();
            await NavigateToContentAsync(Cards);
            if (!ReferenceEquals(CurrentPage, Cards))
            {
                if (preload) Cards.CancelExternalCardLoad();
                return;
            }
            if (await _cards.GetCardAsync(card.Id) is not null) Cards.OpenCard(card.Id);
            else Cards.OpenUnsavedCard(card);
        }
        catch (Exception ex)
        {
            if (preload) Cards.CancelExternalCardLoad();
            DiagnosticLog.Record("Opening slot card failed", ex);
            CurrentPage.ReportError(ex.Message);
        }
    }

    private async Task CompareSlotCardAsync(CardSave saved, CardSave slot)
    {
        try
        {
            await NavigateToContentAsync(Tools);
            if (ReferenceEquals(CurrentPage, Tools)) Tools.OpenComparison(saved, slot);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Opening slot card comparison failed", ex);
            CurrentPage.ReportError(ex.Message);
        }
    }

    private async Task AddCardAsync()
    {
        try
        {
            await NavigateAsync(Cards);
            // Cards may have been left with the source buttons up: then they are simply shown again.
            if (Cards.AddCommand.CanExecute(null)) Cards.AddCommand.Execute(null);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Opening Add card failed", ex);
            CurrentPage.ReportError(ex.Message);
        }
    }

    private async Task AddDictionaryAsync()
    {
        try
        {
            await NavigateAsync(Dictionaries);
            if (Dictionaries.AddCommand.CanExecute(null)) Dictionaries.AddCommand.Execute(null);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Opening Add dictionary failed", ex);
            CurrentPage.ReportError(ex.Message);
        }
    }

    private async Task PrepareDeviceForUpdateAsync()
    {
        await Chameleon.FlushPendingAsync();
        await Slots.FlushPendingAsync();
    }

    private async Task DisconnectAsync()
    {
        _connect.SuppressAutoConnect();
        try { await Slots.FlushPendingAsync(); }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Slot flush before disconnect failed", ex);
        }
        try { await _device.DisconnectAsync(); }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Device disconnect failed", ex);
            CurrentPage.ReportError(ex.Message);
        }
    }

    /// <summary>Drops the device connection as the app closes; a failure only gets logged.</summary>
    public async Task ReleaseDeviceAsync()
    {
        _exiting = true;
        _liveRefreshTimer.Stop();
        try
        {
            await _connect.StopConnectingAsync();
            await _device.DisconnectAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Device] Disconnect on exit failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Swaps the listed pages. Our CollectionChanged handler runs before the tab bar's, so any selection
    /// raised mid-swap (even none) makes the ListBox read an index it has not caught up with: the
    /// selection is raised only once the swap is done.
    /// </summary>
    private void SetNavPages(IReadOnlyList<PageViewModelBase> pages)
    {
        _swappingNavPages = true;
        try
        {
            NavPages.Clear();
            foreach (var p in pages) NavPages.Add(p);
        }
        finally
        {
            _swappingNavPages = false;
        }
        // A disconnected device's pages (or Connect after attaching) cannot be revisited.
        for (var i = _navigationHistory.Count - 1; i >= 0; i--)
        {
            if (NavPages.Contains(_navigationHistory[i].Page)) continue;
            _navigationHistory.RemoveAt(i);
            // The shortcut's caller went away; closing it should now stay on its library page.
            if (i < _navigationHistory.Count)
                _navigationHistory[i] = _navigationHistory[i] with { ReturnOnContentClose = false };
            else _returnOnContentClose = false;
        }
        UpdateContentBackTarget();
        RaiseNavSelection();
    }

    private bool _swappingNavPages;

    private void OnStateChanged(ConnectionState state)
    {
        DiagnosticLog.Record($"Device connection: {state}");
        Dispatcher.UIThread.Post(() => _ = HandleStateChangedAsync(state));
    }

    private async Task HandleStateChangedAsync(ConnectionState state)
    {
        if (_exiting) return;
        try
        {
            IsConnected = state == ConnectionState.Connected;
            if (state == ConnectionState.Connected)
            {
                UpdateWatching();
                SetNavPages(_connectedPages);
                UpdateDeviceSummary();
                if (_device.LiveState is { } live && Chameleon.Battery is null) Chameleon.ApplyLiveState(live);
                _ = Firmware.OnConnectedAsync();
                // Connecting from the Connect page goes on to the device; any other page stays.
                if (ReferenceEquals(CurrentPage, _connect))
                    await NavigateAsync(Chameleon, remember: false, returnOnContentClose: false);
                else
                {
                    if (_device.LiveState is null) _ = Chameleon.RefreshBatteryAsync();
                    if (_device.Client is { } client) _ = Chameleon.RefreshStorageStatsAsync(client);
                }
            }
            else
            {
                UpdateDeviceSummary();
                SetNavPages(_disconnectedPages);
                UpdateWatching();
                // A device page has nothing left to show: back to Connect. App-side pages stay.
                if (!NavPages.Contains(CurrentPage))
                    await NavigateAsync(_connect, remember: false, returnOnContentClose: false);
            }
            RaiseHeaderResourcesChanged();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Device state transition failed", ex);
        }
    }

    /// <summary>The header's device line, in the current UI language.</summary>
    private void UpdateDeviceSummary()
    {
        var info = _device.DeviceInfo;
        DeviceSummary = !IsConnected ? Strings.Main_NotConnected
            : info is null ? Strings.Main_Connected
            : string.Format(Strings.Main_DeviceSummary, info.ModelName, info.FullFirmwareVersion);
        this.RaisePropertyChanged(nameof(HeaderDeviceName));
        this.RaisePropertyChanged(nameof(HeaderFirmwareVersion));
    }

    public ICommand RetryLibraryCommand { get; }
    public ICommand ExportLegacyBackupCommand { get; }

    public LibraryStoreState LibraryState => AppServices.LibraryStore.State;
    public bool IsLibraryBusy => LibraryState is LibraryStoreState.Opening or LibraryStoreState.Migrating;
    public bool IsLibraryError => LibraryState == LibraryStoreState.Error;
    public bool IsLibraryBannerVisible => IsLibraryBusy || IsLibraryError;
    public bool CanExportLegacyBackup => IsLibraryError && AppServices.ExportLegacyBackup is not null && StorageService.CanSave;

    public string LibraryStatusText => LibraryState switch
    {
        LibraryStoreState.Opening => Strings.Library_Opening,
        LibraryStoreState.Migrating => Strings.Library_Migrating,
        LibraryStoreState.Error => AppServices.LibraryStore.ErrorCode switch
        {
            LibraryDatabaseErrorCode.LockedByOtherTab => Strings.Library_LockedByOtherTab,
            LibraryDatabaseErrorCode.StorageUnavailable => Strings.Library_StorageUnavailable,
            LibraryDatabaseErrorCode.QuotaExceeded => Strings.Library_QuotaExceeded,
            _ => AppServices.LibraryStore.ErrorMessage ?? Strings.Common_Error,
        },
        _ => string.Empty,
    };

    private void OnLibraryStateChanged() =>
        Dispatcher.UIThread.Post(RaiseLibraryStateChanged);

    private void RaiseLibraryStateChanged()
    {
        this.RaisePropertyChanged(nameof(LibraryState));
        this.RaisePropertyChanged(nameof(IsLibraryBusy));
        this.RaisePropertyChanged(nameof(IsLibraryError));
        this.RaisePropertyChanged(nameof(IsLibraryBannerVisible));
        this.RaisePropertyChanged(nameof(CanExportLegacyBackup));
        this.RaisePropertyChanged(nameof(LibraryStatusText));
    }

    private static async Task RetryLibraryAsync()
    {
        try { await AppServices.RetryLibrariesAsync(); }
        catch (Exception ex) { DiagnosticLog.Record("Library retry failed", ex); }
    }

    private async Task ExportLegacyBackupAsync()
    {
        if (AppServices.ExportLegacyBackup is not { } export) return;
        try
        {
            var data = export();
            var name = await StorageService.SaveAsync(Strings.Library_ExportRawData, "chamelab-legacy-backup.json", data, "json");
            if (name is not null) DiagnosticLog.Record("Exported legacy raw browser backup");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record($"Legacy raw export failed: {ex.Message}");
        }
    }
}
