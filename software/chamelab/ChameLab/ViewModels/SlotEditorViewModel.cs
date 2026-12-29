using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Models;
using ChameLab.Plugins;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>
/// Editor for one emulation slot: the HF and LF card (a saved card picked from the library,
/// or cleared), their LED colors, and the MIFARE Classic / Ultralight
/// emulator settings of the HF card. All firmware calls act on the active slot, so the editor
/// activates its slot before reading or writing anything. Edits are written automatically
/// after a short debounce; each immutable snapshot is one exclusive device transaction.
/// </summary>
public sealed class SlotEditorViewModel : PageViewModelBase
{
    private readonly DeviceService _device;
    private readonly CardLibrary _library;
    private readonly int _slot;
    private readonly Action _onChanged;
    private readonly Func<string>? _saveFolder;
    private readonly Action<CardSave, CardSave>? _compareCards;
    private readonly ChameleonClient? _client;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private CancellationTokenSource? _debounce;
    private Task _loadTask = Task.CompletedTask;
    private Task _pickerLoad = Task.CompletedTask;
    private int _pickerRevision;
    private int _autoSaveSuppression = 1;
    private bool _closed, _applying, _refreshingLive, _loadingInitial;
    internal int EditVersion { get; private set; }
    internal bool IsApplying => _applying;
    internal TimeSpan AutoSaveDelay { get; set; } = TimeSpan.FromMilliseconds(300);
    internal string? WriteError { get; private set; }
    internal Action<Action> PostToUi { get; set; } = a => Avalonia.Threading.Dispatcher.UIThread.Post(a);

    /// <summary>The HF card's emulator settings; compared against what the slot holds.</summary>
    private sealed record Emulator(
        bool Gen1a, bool Gen2, bool BlockAntiColl, bool MfcDetection, bool FieldOffReset,
        EmulatorWriteMode MfcWriteMode, MifareClassicPrngType Prng,
        bool UlUidMagic, bool UlDetection, EmulatorWriteMode UlWriteMode, uint? StaticNonce)
    {
        // What the firmware gives a fresh card (see nfc_mf1.c / nfc_mf0_ntag.c).
        public static readonly Emulator Defaults = new(
            false, false, false, false, false, EmulatorWriteMode.Normal, MifareClassicPrngType.Weak,
            false, false, EmulatorWriteMode.Normal, Mf1PrngConfig.DefaultStaticNonce);
    }

    /// <summary>Which emulator settings an HF type has.</summary>
    private enum EmulatorKind { None, Mfc, Ul }

    private Emulator _savedEmulator = Emulator.Defaults;
    // Which HF emulator families have saved settings and which are currently shown in the fields.
    private bool _hasSavedMfc, _hasFieldsMfc;
    private bool _hasSavedUl, _hasFieldsUl;
    private bool _switchToTagAfterProfileSave;

    private bool _gen1a, _gen2, _blockAntiColl, _mfcDetection, _fieldOffReset;
    private EmulatorWriteMode _mfcWriteMode;
    private MifareClassicPrngType _prng;
    private CardSave? _prngCard;
    private bool _ulUidMagic, _ulDetection;
    private EmulatorWriteMode _ulWriteMode;

    private bool _savedSlotEnabled, _isSlotEnabled, _hadAnyCard, _hasOtherEnabledSlot;
    private SlotSideViewModel? _pickerSide;
    private bool _supportsLfCycle, _supportsCycleMode, _supportsLfFrequency, _supportsCyclePos;
    private bool _supportsPrng = true, _supportsStaticNonce = true;
    // The cycle the LF cards were loaded with while multi-LF is supported, else null.
    private LfCardCycle? _shownCycle;
    private int? _shownCycleIndex;
    private bool _savedCycleWhilePresent;
    private int _savedCycleBursts = 1;
    private decimal _savedCycleGapSeconds;

    public HfSlotListViewModel HfCards { get; }
    public LfSlotListViewModel LfCards { get; }
    public StoredProfilesViewModel HfProfiles { get; }
    public StoredProfilesViewModel LfProfiles { get; }
    private readonly ProfileSlotListViewModel _hfProfileCards;
    private readonly ProfileSlotListViewModel _lfProfileCards;
    public SlotCardSectionViewModel HfCardSection => HfProfiles.Supported ? _hfProfileCards : HfCards;
    public SlotCardSectionViewModel LfCardSection => LfProfiles.Supported ? _lfProfileCards : LfCards;
    private StoredProfilesViewModel? _profilePicker;
    public bool SupportsMultiLf => _supportsLfCycle;

    /// <summary>How the cards are switched on legacy firmware (before v2 profile mode commands).</summary>
    public bool ShowLfCycle => !(LfProfiles.Supported && LfProfiles.SupportsSwitchMode) && !LfProfiles.HasStoredList && _supportsLfCycle && _supportsCycleMode && LfCards.Cards.Count > 1;
    public bool ShowCycleTiming => ShowLfCycle && CycleWhilePresent;

    /// <summary>The next card on each appearance of the reader's field (the default).</summary>
    public bool CyclePerField
    {
        get => !CycleWhilePresent;
        set { if (value) CycleWhilePresent = false; }
    }

    /// <summary>The cards in turn while the field is present, with the bursts and silence below.</summary>
    public bool CycleWhilePresent
    {
        get;
        set
        {
            if (field == value) return;
            SetField(ref field, value, nameof(CycleWhilePresent));
            this.RaisePropertyChanged(nameof(CyclePerField));
            this.RaisePropertyChanged(nameof(ShowCycleTiming));
        }
    }

    public int CycleBursts
    {
        get;
        set => SetField(ref field, Math.Clamp(value, 1, LfCardCycle.MaxBursts), nameof(CycleBursts));
    } = 1;

    public decimal CycleGapSeconds
    {
        get;
        set => SetField(ref field, Math.Clamp(decimal.Round(value, 1), 0m, LfCardCycle.MaxGapSteps / 10m), nameof(CycleGapSeconds));
    }

    private bool IsCycleModeDirty => CycleWhilePresent != _savedCycleWhilePresent ||
                                     (CycleWhilePresent && (CycleBursts != _savedCycleBursts || CycleGapSeconds != _savedCycleGapSeconds));

    private bool IsCycleDirty => SupportsMultiLf && ((LfProfiles is not { Supported: true } && LfCards.IsDirty) || (ShowLfCycle && IsCycleModeDirty));

    internal void SetLfCapabilities(IReadOnlyList<ushort> capabilities)
    {
        _supportsLfCycle = capabilities.Contains((ushort)Command.LfSetCycle) && capabilities.Contains((ushort)Command.LfGetCycle);
        _supportsCycleMode = capabilities.Contains((ushort)Command.LfSetCycleMode) && capabilities.Contains((ushort)Command.LfGetCycleMode);
        _supportsLfFrequency = capabilities.Contains((ushort)Command.LfSetFrequency) && capabilities.Contains((ushort)Command.LfGetFrequency);
        _supportsCyclePos = capabilities.Contains((ushort)Command.LfGetCyclePos);
        LfCards?.SetCapabilities(_supportsLfCycle, _supportsLfFrequency);
        this.RaisePropertyChanged(nameof(SupportsMultiLf));
        RaiseCycleShown();
        RaiseDirty();
    }

    internal void SetHfCapabilities(IReadOnlyList<ushort> capabilities)
    {
        _supportsPrng = capabilities.Contains((ushort)Command.Mf1GetPrngType)
            && capabilities.Contains((ushort)Command.Mf1SetPrngType);
        if (!_supportsPrng) _supportsStaticNonce = false;
        RaisePrngShown();
    }

    private void RaisePrngShown()
    {
        this.RaisePropertyChanged(nameof(ShowPrng));
        this.RaisePropertyChanged(nameof(ShowStaticNonce));
        this.RaisePropertyChanged(nameof(StaticNonceError));
    }

    private void RaiseCycleShown()
    {
        this.RaisePropertyChanged(nameof(ShowLfCycle));
        this.RaisePropertyChanged(nameof(ShowCycleTiming));
    }

    /// <summary>The list with the mode being edited.</summary>
    private LfCardCycle EditedCycle() => LfCards.Cycle() with
    {
        Mode = CycleWhilePresent ? LfCycleMode.WhilePresent : LfCycleMode.PerField,
        Bursts = CycleBursts,
        GapSteps = (int)(CycleGapSeconds * 10m),
    };

    public SlotEditorViewModel(DeviceService device, CardLibrary library, SlotInfo info,
        Action onChanged, Action<CardSave> openCard, DictionaryLibrary? dictionaries = null,
        bool hasOtherEnabledSlot = true, Func<string>? saveFolder = null, Action<CardSave, CardSave>? compareCards = null)
        : base(() => string.Format(Strings.Slots_SlotN, info.Index), "slots")
    {
        _device = device;
        _client = device.Client;
        _library = library;
        _slot = info.Index;
        _onChanged = onChanged;
        _saveFolder = saveFolder;
        _compareCards = compareCards;
        var keyDictionaries = dictionaries ?? AppServices.Dictionaries;
        MfcCapture = new EmulatorCaptureViewModel(() => _device.Client, _slot, true, keyDictionaries);
        UlCapture = new EmulatorCaptureViewModel(() => _device.Client, _slot, false, keyDictionaries);
        MfcCapture.PropertyChanged += OnCapturePropertyChanged;
        UlCapture.PropertyChanged += OnCapturePropertyChanged;

        var colors = device.DeviceInfo?.SupportsSlotColors == true;
        Hf = new SlotSideViewModel(TagSenseType.Hf, info, library, colors, OnHfChanged, OpenPicker, SaveToLibraryAsync, openCard,
            UpdateSavedAsync, CompareAsync);
        Lf = new SlotSideViewModel(TagSenseType.Lf, info, library, colors, OnLfChanged, OpenPicker, SaveToLibraryAsync, openCard,
            UpdateSavedAsync, CompareAsync);
        Hf.Partner = Lf;
        Lf.Partner = Hf;
        HfCards = new HfSlotListViewModel(Hf);
        LfCards = new LfSlotListViewModel(Lf, library, OnLfListChanged, openCard, saveFolder);
        HfProfiles = new StoredProfilesViewModel(device, _slot, true, () => OpenProfilePicker(true), openCard,
            FlushLegacyAsync, onChanged, () => Hf.SavedNick) { ReadEmulatorSettings = true };
        LfProfiles = new StoredProfilesViewModel(device, _slot, false, () => OpenProfilePicker(false), openCard,
            FlushLegacyAsync, onChanged, () => Lf.SavedNick);
        _hfProfileCards = new ProfileSlotListViewModel(HfProfiles, Hf, library, openCard, RaiseDirty, saveFolder, compareCards);
        _lfProfileCards = new ProfileSlotListViewModel(LfProfiles, Lf, library, openCard, RaiseDirty, saveFolder, compareCards);
        LfCards.CardSaved += NotifyCardSaved;
        _hfProfileCards.CardSaved += NotifyCardSaved;
        _lfProfileCards.CardSaved += NotifyCardSaved;
        HfProfiles.ActiveCardChanged += () => SyncSideFromProfiles(Hf, HfProfiles);
        LfProfiles.ActiveCardChanged += () => SyncSideFromProfiles(Lf, LfProfiles);
        HfProfiles.RuntimePositionChanged += index => NotifyActiveCardPosition(true, index);
        LfProfiles.RuntimePositionChanged += index => NotifyActiveCardPosition(false, index);
        foreach (var profiles in new[] { HfProfiles, LfProfiles })
            profiles.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(StoredProfilesViewModel.IsDirty))
                {
                    this.RaisePropertyChanged(nameof(HasPendingChanges));
                    if (profiles.IsDirty)
                    {
                        if (_hfProfileCards.IsReordering || _lfProfileCards.IsReordering) CancelDebounce();
                        else RaiseDirty();
                    }
                }
                if (args.PropertyName == nameof(StoredProfilesViewModel.Supported))
                    this.RaisePropertyChanged(ReferenceEquals(profiles, HfProfiles) ? nameof(HfCardSection) : nameof(LfCardSection));
                if (args.PropertyName == nameof(IsBusy)) this.RaisePropertyChanged(nameof(HasActivity));
                if (ReferenceEquals(profiles, LfProfiles) && args.PropertyName is
                    nameof(StoredProfilesViewModel.HasStoredList) or nameof(StoredProfilesViewModel.Supported) or nameof(StoredProfilesViewModel.SupportsSwitchMode))
                {
                    this.RaisePropertyChanged(nameof(ShowLfCycle));
                    this.RaisePropertyChanged(nameof(ShowCycleTiming));
                }
            };
        _hasOtherEnabledSlot = hasOtherEnabledSlot;
        _savedSlotEnabled = _isSlotEnabled = (info.HfType != TagSpecificType.Undefined && info.HfEnabled)
            || (info.LfType != TagSpecificType.Undefined && info.LfEnabled);
        _hadAnyCard = HasAnyCard;
        // Lay the LF cards out from what the slot list read, so they don't change shape once the device answers.
        if (device.Client?.Capabilities is { } capabilities)
        {
            SetLfCapabilities(capabilities);
            SetHfCapabilities(capabilities);
        }
        LoadCycle(LfCycleCard.CanCycle(info.LfType) ? info.LfCycle ?? new LfCardCycle([]) : new LfCardCycle([]));
        SetEmulator(Emulator.Defaults);
        _hasSavedMfc = _hasFieldsMfc = HasMfcCard;
        _hasSavedUl = _hasFieldsUl = HasUlCard;

        ClosePickerCommand = ReactiveCommand.Create(ClosePicker);
        _autoSaveSuppression--;
    }

    public int SlotIndex => _slot;
    internal event Action<bool, int?, TagSpecificType?, int?>? ActiveCardPositionChanged;

    private void NotifyActiveCardPosition(bool hf, int index)
    {
        var profiles = hf ? HfProfiles : LfProfiles;
        var row = profiles.Cards.ElementAtOrDefault(index);
        var type = row?.Type;
        var freq = hf ? null : row?.Lf?.EffectiveFrequencyHz;
        ActiveCardPositionChanged?.Invoke(hf, index, type, freq);
    }

    internal void NotifyCurrentActiveCards()
    {
        if (HfProfiles is { Supported: true, HasStoredList: true, IsDirty: false, ActiveCard: { } hfActive })
        {
            var index = HfProfiles.Cards.IndexOf(hfActive);
            if (index >= 0) NotifyActiveCardPosition(true, index);
        }
        if (LfProfiles is { Supported: true, HasStoredList: true, IsDirty: false, ActiveCard: { } lfActive })
        {
            var index = LfProfiles.Cards.IndexOf(lfActive);
            if (index >= 0) NotifyActiveCardPosition(false, index);
        }
        else if (!LfProfiles.HasStoredList && _shownCycle is { Extras.Length: > 0 })
        {
            ActiveCardPositionChanged?.Invoke(false, _shownCycleIndex, null, null);
        }
    }

    private async Task<DeviceStorageStats?> RefreshStorageStatsAsync(ChameleonClient client)
    {
        try { return await _device.RefreshStorageStatsAsync(client); }
        catch (Exception ex) { DiagnosticLog.Record("Storage statistics unavailable", ex); return null; }
    }

    public SlotSideViewModel Hf { get; }
    public SlotSideViewModel Lf { get; }
    public EmulatorCaptureViewModel MfcCapture { get; }
    public EmulatorCaptureViewModel UlCapture { get; }

    public override bool HasActivity => base.HasActivity || MfcCapture.IsBusy || UlCapture.IsBusy || HfProfiles.IsBusy || LfProfiles.IsBusy;

    internal bool HasPendingChanges => HasPendingLegacyChanges || HfProfiles.IsDirty || LfProfiles.IsDirty;
    private bool HasPendingLegacyChanges => Hf.IsDirty || Lf.IsDirty || IsEmulatorDirty || IsCycleDirty
        || IsSlotEnabled != _savedSlotEnabled;

    private void OnCapturePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IsBusy)) this.RaisePropertyChanged(nameof(HasActivity));
    }

    public static IReadOnlyList<EmulatorWriteMode> WriteModes { get; } =
    [
        EmulatorWriteMode.Normal, EmulatorWriteMode.Denied,
        EmulatorWriteMode.Deceive, EmulatorWriteMode.Shadow
    ];

    public static IReadOnlyList<MifareClassicPrngType> PrngTypes { get; } =
    [
        MifareClassicPrngType.Static, MifareClassicPrngType.Weak, MifareClassicPrngType.Hard
    ];

    public bool HasAnyCard =>
        (HfProfiles.Supported ? HfProfiles.Cards.Count > 0 : Hf.HasCard) ||
        (LfProfiles.Supported ? LfProfiles.Cards.Count > 0 : Lf.HasCard);
    public bool CanToggleSlotEnabled => HasAnyCard && (!IsSlotEnabled || _hasOtherEnabledSlot);

    public void SetHasOtherEnabledSlot(bool value)
    {
        if (_hasOtherEnabledSlot == value) return;
        _hasOtherEnabledSlot = value;
        this.RaisePropertyChanged(nameof(CanToggleSlotEnabled));
    }

    public bool IsSlotEnabled
    {
        get => _isSlotEnabled;
        set
        {
            if (_isSlotEnabled == value) return;
            this.RaiseAndSetIfChanged(ref _isSlotEnabled, value);
            this.RaisePropertyChanged(nameof(CanToggleSlotEnabled));
            RaiseDirty();
        }
    }

    private bool IsMfcEmulatorDirty => ShowMfcSettings && (
        _gen1a != _savedEmulator.Gen1a || _gen2 != _savedEmulator.Gen2 ||
        _blockAntiColl != _savedEmulator.BlockAntiColl || _mfcDetection != _savedEmulator.MfcDetection ||
        _fieldOffReset != _savedEmulator.FieldOffReset || _mfcWriteMode != _savedEmulator.MfcWriteMode ||
        _prng != _savedEmulator.Prng || ParsedStaticNonce != _savedEmulator.StaticNonce);

    private bool IsUlEmulatorDirty => ShowUlSettings && (
        _ulUidMagic != _savedEmulator.UlUidMagic || _ulDetection != _savedEmulator.UlDetection ||
        _ulWriteMode != _savedEmulator.UlWriteMode);

    private bool IsEmulatorDirty => IsMfcEmulatorDirty || IsUlEmulatorDirty;

    private void RaiseDirty()
    {
        this.RaisePropertyChanged(nameof(HasPendingChanges));
        if (_autoSaveSuppression == 0)
        {
            EditVersion++;
            ScheduleAutoSave();
        }
    }

    /// <summary>The library changed: the sides re-match their cards, the open picker its list.</summary>
    public void OnLibraryChanged()
    {
        Hf.OnLibraryChanged();
        Lf.OnLibraryChanged();
        LfCards.OnLibraryChanged();
        _hfProfileCards.OnLibraryChanged();
        _lfProfileCards.OnLibraryChanged();
        if (IsPicking) RebuildPicker();
    }

    // ---- Emulator settings (HF) ----------------------------------------

    private const string MfcExpandedSetting = "slotsMfcSettingsExpanded";
    private const string UlExpandedSetting = "slotsUlSettingsExpanded";

    public bool MfcSettingsExpanded
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            AppSettings.Set(MfcExpandedSetting, value);
        }
    } = AppSettings.Get(MfcExpandedSetting) is JsonValue savedMfc
        && savedMfc.TryGetValue<bool>(out var expandedMfc) && expandedMfc;

    public bool UlSettingsExpanded
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            AppSettings.Set(UlExpandedSetting, value);
        }
    } = AppSettings.Get(UlExpandedSetting) is JsonValue savedUl
        && savedUl.TryGetValue<bool>(out var expandedUl) && expandedUl;

    /// <summary>The emulator settings the active HF card's type has.</summary>
    private EmulatorKind ActiveTypeKind =>
        Hf.Type.IsMifareClassic() ? EmulatorKind.Mfc
        : Hf.Type.IsUltralight() ? EmulatorKind.Ul
        : EmulatorKind.None;

    private bool HasMfcCard => HfProfiles.Supported
        ? HfProfiles.Cards.Any(r => r.Type.IsMifareClassic())
        : Hf.Type.IsMifareClassic();

    private bool HasUlCard => HfProfiles.Supported
        ? HfProfiles.Cards.Any(r => r.Type.IsUltralight())
        : Hf.Type.IsUltralight();

    public bool ShowMfcSettings => HasMfcCard;
    public bool ShowUlSettings => HasUlCard;

    private void UpdateHfSwitchModePaused() =>
        HfProfiles.SwitchModePaused = _device.DeviceInfo?.SupportsDetectionCyclingPause == true
            && ((ShowMfcSettings && _mfcDetection) || (ShowUlSettings && _ulDetection));

    private Mf1EmulatorSettings? ReadMfcFromProfiles()
    {
        if (HfProfiles.SharedSettings?.Mf1 is { } shared) return shared;
        var card = HfProfiles.ActiveCard?.Hf?.Card is { } active && active.Type.IsMifareClassic()
            ? active
            : HfProfiles.Cards.FirstOrDefault(r => r.Type.IsMifareClassic())?.Hf?.Card;
        return card is null ? null : HfCompactCodec.ReadMf1Settings(card);
    }

    private Mf0EmulatorSettings? ReadUlFromProfiles()
    {
        if (HfProfiles.SharedSettings?.Mf0 is { } shared) return shared;
        var card = HfProfiles.ActiveCard?.Hf?.Card is { } active && active.Type.IsUltralight()
            ? active
            : HfProfiles.Cards.FirstOrDefault(r => r.Type.IsUltralight())?.Hf?.Card;
        return card is null ? null : HfCompactCodec.ReadMf0Settings(card);
    }

    private static Emulator WithMfc(Emulator e, Mf1EmulatorSettings m) => e with
    {
        Gen1a = m.Gen1a,
        Gen2 = m.Gen2,
        BlockAntiColl = m.BlockAntiColl,
        MfcDetection = m.Detection,
        FieldOffReset = m.FieldOffReset ?? e.FieldOffReset,
        MfcWriteMode = m.WriteMode,
        Prng = m.Prng ?? e.Prng,
        StaticNonce = m.StaticNonce ?? e.StaticNonce,
    };

    private static Emulator WithUl(Emulator e, Mf0EmulatorSettings u) => e with
    {
        UlUidMagic = u.UidMagic,
        UlDetection = u.Detection ?? e.UlDetection,
        UlWriteMode = u.WriteMode,
    };

    private void UpdateSlotEnabledForCardChange()
    {
        var hasAny = HasAnyCard;
        if (!_hadAnyCard && hasAny)
            IsSlotEnabled = true;
        else if (!hasAny)
            IsSlotEnabled = false;
        _hadAnyCard = hasAny;
        this.RaisePropertyChanged(nameof(CanToggleSlotEnabled));
    }

    private void SyncSideFromProfiles(SlotSideViewModel side, StoredProfilesViewModel profiles)
    {
        if (!profiles.Supported) return;
        _autoSaveSuppression++;
        var prevRefreshing = _refreshingLive;
        _refreshingLive = true;
        var reloadEmulator = false;
        try
        {
            // Legacy LF commands address the primary card even when a different card is being emulated.
            var sideRow = !profiles.IsHf && !profiles.HasStoredList && !profiles.IsDirty
                ? profiles.Cards.FirstOrDefault()
                : profiles.ActiveCard;
            var changed = side.SyncFromProfile(sideRow?.Preview(), sideRow?.PreferredName, sideRow?.PreferredColor);
            Hf.RaiseLed();
            Lf.RaiseLed();
            var hasAny = HasAnyCard;
            if (!_hadAnyCard && hasAny)
            {
                _savedSlotEnabled = _isSlotEnabled = true;
                this.RaisePropertyChanged(nameof(IsSlotEnabled));
            }
            else if (!hasAny)
            {
                _savedSlotEnabled = _isSlotEnabled = false;
                this.RaisePropertyChanged(nameof(IsSlotEnabled));
            }
            _hadAnyCard = hasAny;
            this.RaisePropertyChanged(nameof(HasAnyCard));
            this.RaisePropertyChanged(nameof(CanToggleSlotEnabled));
            if (ReferenceEquals(side, Hf))
            {
                var hasMfc = HasMfcCard;
                var hasUl = HasUlCard;
                if (hasMfc)
                {
                    var profileMfc = ReadMfcFromProfiles();
                    if (!_hasFieldsMfc)
                    {
                        _hasFieldsMfc = true;
                        var mfcEmulator = profileMfc is not null ? WithMfc(_savedEmulator, profileMfc) : Emulator.Defaults;
                        if (!profiles.IsDirty || !_hasSavedMfc)
                        {
                            _savedEmulator = WithMfc(_savedEmulator, profileMfc ?? new Mf1EmulatorSettings(
                                Emulator.Defaults.Gen1a, Emulator.Defaults.Gen2, Emulator.Defaults.BlockAntiColl,
                                Emulator.Defaults.MfcDetection, Emulator.Defaults.MfcWriteMode, Emulator.Defaults.Prng,
                                Emulator.Defaults.FieldOffReset, Emulator.Defaults.StaticNonce));
                            _hasSavedMfc = !profiles.IsDirty;
                        }
                        SetMfcEmulator(mfcEmulator);
                    }
                    else if (!profiles.IsDirty && !IsMfcEmulatorDirty && profileMfc is not null)
                    {
                        _savedEmulator = WithMfc(_savedEmulator, profileMfc);
                        _hasSavedMfc = true;
                        SetMfcEmulator(_savedEmulator);
                    }
                }
                else
                {
                    _hasFieldsMfc = false;
                    _hasSavedMfc = false;
                }

                if (hasUl)
                {
                    var profileUl = ReadUlFromProfiles();
                    if (!_hasFieldsUl)
                    {
                        _hasFieldsUl = true;
                        var ulEmulator = profileUl is not null ? WithUl(_savedEmulator, profileUl) : Emulator.Defaults;
                        if (!profiles.IsDirty || !_hasSavedUl)
                        {
                            _savedEmulator = WithUl(_savedEmulator, profileUl ?? new Mf0EmulatorSettings(
                                Emulator.Defaults.UlUidMagic, Emulator.Defaults.UlWriteMode, Emulator.Defaults.UlDetection));
                            _hasSavedUl = !profiles.IsDirty;
                        }
                        SetUlEmulator(ulEmulator);
                    }
                    else if (!profiles.IsDirty && !IsUlEmulatorDirty && profileUl is not null)
                    {
                        _savedEmulator = WithUl(_savedEmulator, profileUl);
                        _hasSavedUl = true;
                        SetUlEmulator(_savedEmulator);
                    }
                }
                else
                {
                    _hasFieldsUl = false;
                    _hasSavedUl = false;
                }

                UpdateSavedCollection(_hasSavedMfc, _hasSavedUl, _savedEmulator);
                UpdateHfSwitchModePaused();
                this.RaisePropertyChanged(nameof(ShowMfcSettings));
                RaisePrngShown();
                this.RaisePropertyChanged(nameof(ShowUlSettings));
                if (changed && !profiles.IsDirty && ActiveTypeKind != EmulatorKind.None)
                    reloadEmulator = true;
            }
        }
        finally
        {
            _refreshingLive = prevRefreshing;
            _autoSaveSuppression--;
        }
        if (!profiles.IsDirty && profiles.HasStoredList && profiles.ActiveCard is { } committedActive)
        {
            var activeIndex = profiles.Cards.IndexOf(committedActive);
            if (activeIndex >= 0) NotifyActiveCardPosition(ReferenceEquals(side, Hf), activeIndex);
        }
        if (reloadEmulator && !_loadingInitial && _client is { } client && ReferenceEquals(_device.Client, client) && !_closed)
            _ = ReloadEmulatorForProfileAsync(client);
        if (ReferenceEquals(_profilePicker, profiles)) RebuildPicker();
    }

    private async Task ReloadEmulatorForProfileAsync(ChameleonClient client)
    {
        try
        {
            await client.WithSlotLockAsync(async () =>
            {
                if (await client.GetActiveSlotAsync() == _slot)
                    await LoadEmulatorAsync(client);
            });
        }
        catch (Exception ex) { DiagnosticLog.Record("Reload emulator after profile switch failed", ex); }
    }

    private void OnLfChanged()
    {
        if (_refreshingLive || Lf is null || LfCards is null) return;
        Hf.RaiseLed();
        if (LfProfiles is not { Supported: true }) LfCards.RefreshPrimary();
        UpdateSlotEnabledForCardChange();
        OnLfListChanged();
    }

    private void OnLfListChanged()
    {
        RaiseCycleShown();
        RaiseDirty();
        if (_pickerSide is not null && _pickerSide == Lf && _profilePicker is null) RebuildPicker();
    }

    private void OnHfChanged()
    {
        if (_refreshingLive || Lf is null || LfCards is null || HfCards is null) return;
        Lf.RaiseLed();
        if (HfProfiles is not { Supported: true }) HfCards.Sync();
        UpdateSlotEnabledForCardChange();
        // Another kind of card starts from the firmware's defaults; the saved kind gets the slot's settings back.
        var hasMfc = HasMfcCard;
        var hasUl = HasUlCard;
        if (hasMfc != _hasFieldsMfc)
        {
            _hasFieldsMfc = hasMfc;
            if (hasMfc) SetMfcEmulator(_hasSavedMfc ? _savedEmulator : Emulator.Defaults);
        }
        if (hasUl != _hasFieldsUl)
        {
            _hasFieldsUl = hasUl;
            if (hasUl) SetUlEmulator(_hasSavedUl ? _savedEmulator : Emulator.Defaults);
        }
        if (!ReferenceEquals(_prngCard, Hf.PendingCard))
        {
            _prngCard = Hf.PendingCard;
            if (_prngCard is { } card && hasMfc && _supportsPrng)
            {
                var fallback = _hasSavedMfc ? _savedEmulator : Emulator.Defaults;
                Prng = card.Extra.MifareInfo?.Prng ?? fallback.Prng;
                StaticNonce = ((_supportsStaticNonce ? card.Extra.MifareInfo?.StaticNonce : null)
                    ?? fallback.StaticNonce ?? Mf1PrngConfig.DefaultStaticNonce).ToString("X8");
            }
        }
        UpdateHfSwitchModePaused();
        this.RaisePropertyChanged(nameof(ShowMfcSettings));
        RaisePrngShown();
        this.RaisePropertyChanged(nameof(ShowUlSettings));
        RaiseDirty();
    }

    private Emulator CurrentEmulator => new(
        _gen1a, _gen2, _blockAntiColl, _mfcDetection, _fieldOffReset, _mfcWriteMode, _prng,
        _ulUidMagic, _ulDetection, _ulWriteMode, ParsedStaticNonce);

    private void SetMfcEmulator(Emulator e)
    {
        Gen1a = e.Gen1a; Gen2 = e.Gen2; BlockAntiColl = e.BlockAntiColl; MfcDetection = e.MfcDetection;
        FieldOffReset = e.FieldOffReset; MfcWriteMode = e.MfcWriteMode; Prng = e.Prng;
        StaticNonce = (e.StaticNonce ?? Mf1PrngConfig.DefaultStaticNonce).ToString("X8");
    }

    private void SetUlEmulator(Emulator e)
    {
        UlUidMagic = e.UlUidMagic; UlDetection = e.UlDetection; UlWriteMode = e.UlWriteMode;
    }

    private void SetEmulator(Emulator e)
    {
        SetMfcEmulator(e);
        SetUlEmulator(e);
    }

    private void SetField<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        this.RaiseAndSetIfChanged(ref field, value, name);
        RaiseDirty();
    }

    public bool Gen1a { get => _gen1a; set => SetField(ref _gen1a, value, nameof(Gen1a)); }
    public bool Gen2 { get => _gen2; set => SetField(ref _gen2, value, nameof(Gen2)); }
    public bool BlockAntiColl { get => _blockAntiColl; set => SetField(ref _blockAntiColl, value, nameof(BlockAntiColl)); }
    public bool MfcDetection
    {
        get => _mfcDetection;
        set
        {
            if (_mfcDetection == value) return;
            SetField(ref _mfcDetection, value, nameof(MfcDetection));
            UpdateHfSwitchModePaused();
        }
    }
    public bool FieldOffReset { get => _fieldOffReset; set => SetField(ref _fieldOffReset, value, nameof(FieldOffReset)); }
    public EmulatorWriteMode MfcWriteMode { get => _mfcWriteMode; set => SetField(ref _mfcWriteMode, value, nameof(MfcWriteMode)); }
    public MifareClassicPrngType Prng
    {
        get => _prng;
        set
        {
            SetField(ref _prng, value, nameof(Prng));
            this.RaisePropertyChanged(nameof(ShowStaticNonce));
            this.RaisePropertyChanged(nameof(StaticNonceError));
        }
    }

    public bool ShowPrng => ShowMfcSettings && _supportsPrng;

    public bool ShowStaticNonce => ShowPrng && _supportsStaticNonce && Prng == MifareClassicPrngType.Static;

    public string StaticNonce
    {
        get;
        set
        {
            SetField(ref field, value, nameof(StaticNonce));
            this.RaisePropertyChanged(nameof(StaticNonceError));
        }
    } = "01020304";

    private uint? ParsedStaticNonce => Hex.TryParse(StaticNonce, out var bytes) && bytes.Length == 4
        ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : null;

    public string? StaticNonceError => ShowStaticNonce && ParsedStaticNonce is null ? Strings.Slots_StaticNonceInvalid : null;

    public bool UlUidMagic { get => _ulUidMagic; set => SetField(ref _ulUidMagic, value, nameof(UlUidMagic)); }
    public bool UlDetection
    {
        get => _ulDetection;
        set
        {
            if (_ulDetection == value) return;
            SetField(ref _ulDetection, value, nameof(UlDetection));
            UpdateHfSwitchModePaused();
        }
    }
    public EmulatorWriteMode UlWriteMode { get => _ulWriteMode; set => SetField(ref _ulWriteMode, value, nameof(UlWriteMode)); }

    public override Task OnActivatedAsync() => _loadTask = LoadAsync(activate: true);

    /// <summary>Background refresh must never reactivate a slot changed with the device buttons.</summary>
    internal bool LiveLoaded { get; private set; }
    internal Task LoadLiveAsync() => _loadTask = LoadAsync(activate: false);

    private Task LoadAsync(bool activate) => activate ? RunAsync(() => ReadSlotAsync(true)) : ReadSlotAsync(false);

    private async Task ReadSlotAsync(bool activate)
    {
        _autoSaveSuppression++;
        _loadingInitial = true;
        _hfProfileCards.DeferRead = true;
        _hfProfileCards.CancelRead();
        try
        {
            var client = _client;
            if (client is null || !ReferenceEquals(_device.Client, client) || _closed) return;
            var supportsHfProfiles = false;
            var supportsLfProfiles = false;
            var readOk = false;
            await client.WithSlotLockAsync(async () =>
            {
                async Task ReadAsync()
                {
                    if (_closed) return;
                    if (activate) await client.SetActiveSlotAsync(_slot);
                    else if (await client.GetActiveSlotAsync() != _slot || _device.LiveState?.FieldActive == true) return;
                    if (_closed) return;
                    var capabilities = await client.GetCapabilitiesAsync();
                    supportsHfProfiles = capabilities.Contains((ushort)Command.HfSelectProfile);
                    supportsLfProfiles = capabilities.Contains((ushort)Command.LfSelectProfile);
                    if (!supportsHfProfiles)
                    {
                        await LoadCardAsync(client, Hf);
                        if (_closed) return;
                    }
                    if (!supportsLfProfiles)
                    {
                        await LoadCardAsync(client, Lf);
                        if (_closed) return;
                        var supportsCycle = capabilities.Contains((ushort)Command.LfSetCycle) && capabilities.Contains((ushort)Command.LfGetCycle);
                        var supportsCyclePos = capabilities.Contains((ushort)Command.LfGetCyclePos);
                        var cycle = supportsCycle && LfCycleCard.CanCycle(Lf.SavedType)
                            ? await client.GetLfCycleAsync() : new LfCardCycle([]);
                        int? cyclePos = null;
                        if (supportsCyclePos && cycle.Extras.Length > 0)
                        {
                            var pos = await client.GetLfCyclePositionAsync();
                            cyclePos = pos.Count > 1 ? pos.Index : null;
                        }
                        await OnUiAsync(() =>
                        {
                            SetLfCapabilities(capabilities);
                            SetHfCapabilities(capabilities);
                            // Reloading the same cycle would only rebuild the rows (and drop edits made meanwhile).
                            if (_shownCycle is null || !_shownCycle.SameAs(cycle)) LoadCycle(cycle, cyclePos);
                            else SetCurrentCyclePosition(cyclePos);
                        });
                    }
                    else
                    {
                        await OnUiAsync(() =>
                        {
                            SetLfCapabilities(capabilities);
                            SetHfCapabilities(capabilities);
                        });
                    }
                    if (_closed) return;
                    await LoadEmulatorAsync(client);
                    readOk = activate || await client.GetActiveSlotAsync() == _slot;
                    if (!activate) LiveLoaded = readOk;
                }
                if (activate) await ReadAsync();
                else await client.Connection.TryRunWhenIdleAsync(ReadAsync);
            });
            if (_closed || !readOk) return;
            var stats = await RefreshStorageStatsAsync(client);
            if (_closed) return;
            if (supportsHfProfiles)
            {
                await HfProfiles.LoadAsync(refreshStats: false);
                HfProfiles.SetStorageStats(stats);
            }
            if (_closed) return;
            if (supportsLfProfiles)
            {
                await LfProfiles.LoadAsync(refreshStats: false, readLegacyLf: () => ReadLegacyLfAsync(client));
                if (_closed) return;
                LfProfiles.SetStorageStats(stats);
            }
            if (_closed) return;
            var activeKind = ActiveTypeKind;
            if ((activeKind == EmulatorKind.Mfc && !_hasSavedMfc) || (activeKind == EmulatorKind.Ul && !_hasSavedUl))
                await ReloadEmulatorForProfileAsync(client);
            if (_closed) return;
            // Refresh acquires the slot lock itself; run it after loading the slot has released it.
            if (activate)
            {
                if (ShowMfcSettings) await MfcCapture.RefreshAsync();
                if (ShowUlSettings && !_closed) await UlCapture.RefreshAsync();
            }
            if (!_closed)
            {
                await Task.WhenAll(
                    Hf.WaitForMatchAsync(),
                    Lf.WaitForMatchAsync(),
                    HfProfiles.Supported ? Task.CompletedTask : HfCards.EnsureParsedAsync(),
                    LfProfiles.Supported ? _lfProfileCards.EnsureLoadedAsync() : LfCards.WaitForRefreshAsync());
            }
        }
        finally
        {
            _loadingInitial = false;
            await OnUiAsync(() =>
            {
                _autoSaveSuppression--;
                if (activate) StartCardRead();
            });
        }
    }

    internal void StartCardRead()
    {
        if (_closed || !_hfProfileCards.DeferRead) return;
        _hfProfileCards.DeferRead = false;
        _hfProfileCards.LoadSelection();
    }

    private Task<LfCardList> ReadLegacyLfAsync(ChameleonClient client) => client.WithSlotLockAsync(async () =>
    {
        if (_closed || !Lf.HasCard) return new LfCardList([]);
        await LoadCardAsync(client, Lf);
        if (_closed) return new LfCardList([]);
        var cycle = _supportsLfCycle && LfCycleCard.CanCycle(Lf.SavedType)
            ? await client.GetLfCycleAsync() : new LfCardCycle([]);
        int? cyclePos = null;
        if (_supportsCyclePos && cycle.Extras.Length > 0)
        {
            var pos = await client.GetLfCyclePositionAsync();
            cyclePos = pos.Count > 1 ? pos.Index : null;
        }
        await OnUiAsync(() =>
        {
            if (_shownCycle is null || !_shownCycle.SameAs(cycle)) LoadCycle(cycle, cyclePos);
            else SetCurrentCyclePosition(cyclePos);
        });
        if (_closed) return new LfCardList([]);
        var primaryUid = Lf.CurrentCard().Uid;
        if (primaryUid.Length == 0 && Lf.SavedType != TagSpecificType.Undefined)
        {
            try { primaryUid = await client.GetLfEmulatorIdAsync(_slot, Lf.SavedType); }
            catch (Exception ex) when (ex is ChameleonException or NotSupportedException) { }
        }
        var primary = new LfCycleCard(Lf.SavedType, primaryUid, _shownCycle?.EffectivePrimaryFrequencyHz ?? Lf.SavedLfFrequencyHz);
        var cards = (primary.IsValid ? new[] { primary } : Array.Empty<LfCycleCard>())
            .Concat(_shownCycle?.Extras.Where(c => c.IsValid) ?? []).ToArray();
        CardSwitchSettings? settings = _shownCycle is { Extras.Length: > 0 } legacyCycle
            ? new CardSwitchSettings((CardSwitchMode)legacyCycle.Mode, legacyCycle.Bursts, legacyCycle.GapSteps).Normalize(false)
            : null;
        return new LfCardList(cards, _shownCycleIndex ?? 0, Switch: settings);
    });

    /// <summary>Apply a detached read without rebuilding the pane or overwriting an intervening edit.</summary>
    internal bool TryApplyLiveSnapshot(SlotEditorViewModel snapshot, int editVersion)
    {
        if (_closed || snapshot.SlotIndex != SlotIndex || EditVersion != editVersion
            || HasPendingChanges || HasActivity || IsApplying) return false;
        _autoSaveSuppression++;
        _refreshingLive = true;
        try
        {
            Hf.ApplyLiveSnapshot(snapshot.Hf);
            HfProfiles.ApplySnapshot(snapshot.HfProfiles);
            LfProfiles.ApplySnapshot(snapshot.LfProfiles);
            var lfChanged = Lf.ApplyLiveSnapshot(snapshot.Lf);
            var capabilitiesChanged = _supportsLfCycle != snapshot._supportsLfCycle || _supportsLfFrequency != snapshot._supportsLfFrequency;
            _supportsLfCycle = snapshot._supportsLfCycle;
            _supportsCycleMode = snapshot._supportsCycleMode;
            _supportsLfFrequency = snapshot._supportsLfFrequency;
            _supportsCyclePos = snapshot._supportsCyclePos;
            _supportsPrng = snapshot._supportsPrng;
            _supportsStaticNonce = snapshot._supportsStaticNonce;
            this.RaisePropertyChanged(nameof(SupportsMultiLf));
            var sameCycle = _shownCycle is null ? snapshot._shownCycle is null
                : snapshot._shownCycle is { } cycle && _shownCycle.SameAs(cycle);
            if (lfChanged || capabilitiesChanged || !sameCycle)
                LoadCycle(snapshot._shownCycle ?? new LfCardCycle([]), snapshot._shownCycleIndex);
            else
                SetCurrentCyclePosition(snapshot._shownCycleIndex);
            _savedEmulator = snapshot._savedEmulator;
            _hasSavedMfc = _hasFieldsMfc = snapshot._hasSavedMfc;
            _hasSavedUl = _hasFieldsUl = snapshot._hasSavedUl;
            SetEmulator(_savedEmulator);
            _savedSlotEnabled = snapshot._savedSlotEnabled;
            IsSlotEnabled = _savedSlotEnabled;
            _hadAnyCard = HasAnyCard;
            UpdateSavedCollection(_hasSavedMfc, _hasSavedUl, _savedEmulator);
            if (!MfcCapture.CollectionEnabled) MfcCapture.Clear();
            if (!UlCapture.CollectionEnabled) UlCapture.Clear();
            _refreshingLive = false;
            OnHfChanged();
            RaiseCycleShown();
            RaiseDirty();
            return true;
        }
        finally
        {
            _refreshingLive = false;
            _autoSaveSuppression--;
        }
    }

    private void LoadCycle(LfCardCycle cycle, int? cyclePos = null)
    {
        _shownCycle = _supportsLfCycle ? cycle : null;
        _shownCycleIndex = _supportsLfCycle && cycle.Extras.Length > 0 ? cyclePos : null;
        LfCards.Load(_supportsLfCycle, cycle, _supportsLfFrequency, _shownCycleIndex);
        _savedCycleWhilePresent = cycle.Mode == LfCycleMode.WhilePresent;
        _savedCycleBursts = cycle.Bursts;
        _savedCycleGapSeconds = cycle.GapSteps / 10m;
        RestoreCycleMode();
        RaiseCycleShown();
    }

    private void SetCurrentCyclePosition(int? cyclePos)
    {
        var next = _supportsLfCycle && _shownCycle is { Extras.Length: > 0 } ? cyclePos : null;
        var changed = _shownCycleIndex != next;
        _shownCycleIndex = next;
        LfCards.SetCurrentCycleIndex(_shownCycleIndex);
        if (next is { } index && _shownCycle is { } cycle)
            LfProfiles.ApplyLegacyRuntimePosition(index, cycle.Extras.Length + 1);
        if (changed) ActiveCardPositionChanged?.Invoke(false, _shownCycleIndex, null, null);
    }

    internal bool CanRefreshCyclePosition =>
        (_supportsCyclePos && SupportsMultiLf && _shownCycle is { Extras.Length: > 0 } && !LfCards.IsDirty && !LfProfiles.HasStoredList) ||
        HfProfiles.CanRefreshRuntimePosition ||
        LfProfiles.CanRefreshRuntimePosition;

    internal async Task RefreshCyclePositionAsync(CancellationToken ct = default)
    {
        var client = _client;
        if (client is null || !ReferenceEquals(_device.Client, client) || !CanRefreshCyclePosition) return;
        if (HfProfiles.CanRefreshRuntimePosition)
            await HfProfiles.RefreshRuntimePositionAsync(ct);
        if (LfProfiles.CanRefreshRuntimePosition)
            await LfProfiles.RefreshRuntimePositionAsync(ct);
        if (!(_supportsCyclePos && SupportsMultiLf && _shownCycle is { Extras.Length: > 0 } && !LfCards.IsDirty && !LfProfiles.HasStoredList))
            return;
        LfCyclePosition? cyclePos = null;
        try
        {
            await client.WithSlotLockAsync(async () =>
            {
                await client.Connection.TryRunWhenIdleAsync(async () =>
                {
                    if (await client.GetActiveSlotAsync(ct) != _slot) return;
                    cyclePos = await client.GetLfCyclePositionAsync(ct);
                });
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        if (cyclePos is not { } position || ct.IsCancellationRequested) return;
        PostToUi(() =>
        {
            if (!ct.IsCancellationRequested && ReferenceEquals(_device.Client, client)) ApplyLiveCyclePosition(position);
        });
    }

    internal void ApplyLiveCyclePosition(LfCyclePosition pos)
    {
        if (!_closed && !LfCards.IsDirty && !LfProfiles.HasStoredList &&
            _shownCycle is { Extras.Length: > 0 } cycle && pos.Count == cycle.Extras.Length + 1)
            SetCurrentCyclePosition(pos.Index);
    }

    private void RestoreCycleMode()
    {
        CycleWhilePresent = _savedCycleWhilePresent;
        CycleBursts = _savedCycleBursts;
        CycleGapSeconds = _savedCycleGapSeconds;
    }

    // Read the entire card so identification can distinguish changed data from changed keys.
    private async Task LoadCardAsync(ChameleonClient client, SlotSideViewModel side)
    {
        var type = side.SavedType;
        if (type == TagSpecificType.Undefined) return;
        var info = side.IsHf
            ? new SlotInfo { Index = _slot, HfType = type, HfNick = side.SavedNick, HfColor = side.SavedColor }
            : new SlotInfo { Index = _slot, LfType = type, LfNick = side.SavedNick, LfColor = side.SavedColor };
        CardSave card;
        try { card = await client.ReadActiveSlotCardAsync(info, side.Sense); }
        catch (Exception ex) when (ex is ChameleonException or NotSupportedException) { return; /* matched by name */ }
        var matching = Task.CompletedTask;
        await OnUiAsync(() =>
        {
            matching = side.CardReadAsync(card);
            // The LF list was laid out before the UID was known; its saved first card has it now.
            if (side == Lf) LfCards.PrimaryUidRead(type, card.Uid);
        });
        await matching;
    }

    private async Task LoadEmulatorAsync(ChameleonClient client)
    {
        // Read whether or not the card is enabled, so enabling it shows what the slot holds.
        var kind = ActiveTypeKind;
        var hasMfc = HasMfcCard;
        var hasUl = HasUlCard;
        var e = _savedEmulator;
        if (!hasMfc) e = WithMfc(e, new Mf1EmulatorSettings(
            Emulator.Defaults.Gen1a, Emulator.Defaults.Gen2, Emulator.Defaults.BlockAntiColl,
            Emulator.Defaults.MfcDetection, Emulator.Defaults.MfcWriteMode, Emulator.Defaults.Prng,
            Emulator.Defaults.FieldOffReset, Emulator.Defaults.StaticNonce));
        if (!hasUl) e = WithUl(e, new Mf0EmulatorSettings(
            Emulator.Defaults.UlUidMagic, Emulator.Defaults.UlWriteMode, Emulator.Defaults.UlDetection));
        try
        {
            if (kind == EmulatorKind.Mfc)
            {
                var cfg = await client.GetMf1EmulatorConfigAsync();
                var prng = Emulator.Defaults.Prng;
                var staticNonce = Emulator.Defaults.StaticNonce;
                var fieldReset = false;
                var caps = client.Capabilities;
                var supportsPrng = caps is { Count: > 0 }
                    ? caps.Contains((ushort)Command.Mf1GetPrngType) && caps.Contains((ushort)Command.Mf1SetPrngType)
                    : _supportsPrng;
                var supportsStaticNonce = supportsPrng && _supportsStaticNonce;
                if (caps is null || caps.Count == 0 || supportsPrng)
                {
                    try
                    {
                        var config = await client.GetMf1PrngConfigAsync();
                        prng = config.Type;
                        staticNonce = config.StaticNonce ?? Mf1PrngConfig.DefaultStaticNonce;
                        supportsPrng = true;
                        supportsStaticNonce = config.StaticNonce is not null;
                    }
                    catch (ChameleonException ex) when (ex.Status is Status.InvalidCmd or Status.NotImplemented)
                    {
                        supportsPrng = false;
                        supportsStaticNonce = false;
                    }
                    catch (ChameleonException) { }
                }
                try { fieldReset = await client.GetMf1FieldOffDoResetAsync(); } catch (ChameleonException) { }
                e = e with
                {
                    Gen1a = cfg.Gen1a, Gen2 = cfg.Gen2, BlockAntiColl = cfg.BlockAntiColl,
                    MfcDetection = cfg.Detection, MfcWriteMode = cfg.WriteMode, Prng = prng, FieldOffReset = fieldReset,
                    StaticNonce = staticNonce,
                };
                if (HfProfiles.Supported && hasUl && ReadUlFromProfiles() is { } profileUl)
                    e = WithUl(e, profileUl);
                UpdateSavedCollection(hasMfc, hasUl, e);
                await OnUiAsync(() =>
                {
                    _supportsPrng = supportsPrng;
                    _supportsStaticNonce = supportsStaticNonce;
                    _savedEmulator = e;
                    _hasSavedMfc = _hasFieldsMfc = hasMfc;
                    _hasSavedUl = _hasFieldsUl = hasUl;
                    SetMfcEmulator(e);
                    if (hasUl && !IsUlEmulatorDirty) SetUlEmulator(e);
                    RaisePrngShown();
                    RaiseDirty();
                });
                return;
            }
            else if (kind == EmulatorKind.Ul)
            {
                var uid = await client.GetMf0UidMagicModeAsync();
                var wm = await client.GetMf0WriteModeAsync();
                var det = false;
                try { det = await client.GetMf0DetectionEnableAsync(); } catch (ChameleonException) { }
                e = e with { UlUidMagic = uid, UlWriteMode = wm, UlDetection = det };
                if (HfProfiles.Supported && hasMfc && ReadMfcFromProfiles() is { } profileMfc)
                    e = WithMfc(e, profileMfc);
            }
            else if (HfProfiles.Supported)
            {
                if (hasMfc && ReadMfcFromProfiles() is { } profileMfc) e = WithMfc(e, profileMfc);
                if (hasUl && ReadUlFromProfiles() is { } profileUl) e = WithUl(e, profileUl);
            }
        }
        catch (ChameleonException) { /* the firmware defaults are shown */ }

        UpdateSavedCollection(hasMfc, hasUl, e);
        await OnUiAsync(() =>
        {
            _savedEmulator = e;
            _hasSavedMfc = _hasFieldsMfc = hasMfc;
            _hasSavedUl = _hasFieldsUl = hasUl;
            if (kind == EmulatorKind.Ul)
            {
                SetUlEmulator(e);
                if (hasMfc && !IsMfcEmulatorDirty) SetMfcEmulator(e);
            }
            else
            {
                SetEmulator(e);
            }
            RaiseDirty();
        });
    }

    // ---- Saving --------------------------------------------------------

    private void UpdateSavedCollection(bool hasMfc, bool hasUl, Emulator emulator)
    {
        MfcCapture.CollectionEnabled = hasMfc && emulator.MfcDetection;
        UlCapture.CollectionEnabled = hasUl && emulator.UlDetection;
    }

    private void CancelDebounce()
    {
        var previous = Interlocked.Exchange(ref _debounce, null);
        previous?.Cancel();
        previous?.Dispose();
    }

    private void ScheduleAutoSave(TimeSpan? delay = null)
    {
        CancelDebounce();
        if (_closed || _client is null || _client.Connection.IsClosed || !ReferenceEquals(_device.Client, _client)
            || (!HasPendingChanges && !_applying)) return;
        var cts = new CancellationTokenSource();
        _debounce = cts;
        _ = DebounceAsync(delay ?? AutoSaveDelay, cts.Token);
    }

    private async Task DebounceAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
            if (!await WritePendingAsync(ct)) return;
            if (!ct.IsCancellationRequested) await SaveCardListsAsync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { ReportError(ex.Message); }
    }

    /// <summary>Flushes the last edit before navigation; it does not cancel a transaction already sending.</summary>
    private async Task<bool> FlushLegacyAsync()
    {
        await _pickerLoad;
        CancelDebounce();
        do
        {
            if (!await WritePendingAsync(CancellationToken.None)) return false;
        } while (HasPendingLegacyChanges);
        return true;
    }

    private async Task<bool> SaveCardListsAsync()
    {
        foreach (var profiles in new[] { HfProfiles, LfProfiles })
            if (!await profiles.SavePendingAsync())
            {
                WriteError = profiles.LastSaveError;
                return false;
            }
        if (_switchToTagAfterProfileSave)
        {
            _switchToTagAfterProfileSave = false;
            if (_client is { } client && !client.Connection.IsClosed && ReferenceEquals(_device.Client, client))
            {
                try
                {
                    await client.WithSlotLockAsync(async () =>
                    {
                        await client.SetActiveSlotAsync(_slot);
                        await client.SetDeviceModeAsync(DeviceMode.Tag);
                    });
                }
                catch (Exception ex) { DiagnosticLog.Record("Switch to tag mode after profile save failed", ex); }
            }
        }
        return true;
    }

    internal async Task<bool> FlushAsync() => await FlushLegacyAsync() && await SaveCardListsAsync();

    internal async Task<bool> CloseAsync()
    {
        await _pickerLoad;
        _closed = true;
        ClosePicker();
        return await FlushAsync();
    }

    internal void Abandon()
    {
        _closed = true;
        _hfProfileCards.CancelRead();
        CancelDebounce();
    }

    private Task OnUiAsync(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PostToUi(() =>
        {
            try { action(); done.TrySetResult(); }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        return done.Task;
    }

    private async Task<bool> WritePendingAsync(CancellationToken ct)
    {
        await _loadTask;
        await _writeGate.WaitAsync(ct);
        try
        {
            if (_client is null || _client.Connection.IsClosed || !ReferenceEquals(_device.Client, _client)) return !HasPendingLegacyChanges;
            if (!HasPendingLegacyChanges) return true;
            if (StaticNonceError is { } nonceError)
            {
                WriteError = nonceError;
                ReportError(nonceError);
                return false;
            }
            var client = _client;
            var hf = Hf.CaptureWrite();
            var lf = Lf.CaptureWrite();
            var hasMfc = HasMfcCard;
            var hasUl = HasUlCard;
            var emulator = CurrentEmulator;
            var mfcDirty = hasMfc && (IsMfcEmulatorDirty || (!HfProfiles.Supported && hf.ReplacesCard));
            var ulDirty = hasUl && (IsUlEmulatorDirty || (!HfProfiles.Supported && hf.ReplacesCard));
            bool mfcViaSlotCmd, ulViaSlotCmd, mfcViaProfiles, ulViaProfiles;
            if (HfProfiles.Supported)
            {
                var activeIsMfc = HfProfiles.ActiveCard?.Type.IsMifareClassic() == true
                    || (!HfProfiles.HasStoredList && Hf.Type.IsMifareClassic());
                var activeIsUl = HfProfiles.ActiveCard?.Type.IsUltralight() == true
                    || (!HfProfiles.HasStoredList && Hf.Type.IsUltralight());
                var mfcCount = HfProfiles.Cards.Count(r => r.Type.IsMifareClassic());
                var ulCount = HfProfiles.Cards.Count(r => r.Type.IsUltralight());
                mfcViaSlotCmd = mfcDirty && (HfProfiles.SharedSettings?.Mf1 is not null ||
                    !HfProfiles.IsDirty && activeIsMfc && mfcCount <= 1);
                ulViaSlotCmd = ulDirty && (HfProfiles.SharedSettings?.Mf0 is not null ||
                    !HfProfiles.IsDirty && activeIsUl && ulCount <= 1);
                mfcViaProfiles = mfcDirty && !mfcViaSlotCmd;
                ulViaProfiles = ulDirty && !ulViaSlotCmd;
            }
            else
            {
                mfcViaSlotCmd = mfcDirty;
                ulViaSlotCmd = ulDirty;
                mfcViaProfiles = false;
                ulViaProfiles = false;
            }
            var mf1Settings = mfcDirty
                ? new Mf1EmulatorSettings(emulator.Gen1a, emulator.Gen2, emulator.BlockAntiColl,
                    emulator.MfcDetection, emulator.MfcWriteMode,
                    _supportsPrng ? emulator.Prng : null,
                    emulator.FieldOffReset,
                    _supportsPrng && _supportsStaticNonce && emulator.Prng == MifareClassicPrngType.Static
                        ? emulator.StaticNonce : null)
                : null;
            var mf0Settings = ulDirty
                ? new Mf0EmulatorSettings(emulator.UlUidMagic, emulator.UlWriteMode, emulator.UlDetection)
                : null;
            if ((mfcViaProfiles || ulViaProfiles) && !await HfProfiles.LoadEmulatorCardsAsync(mfcViaProfiles, ulViaProfiles, ct))
                return false;
            var switchToCapture = mfcViaSlotCmd && emulator.MfcDetection && Hf.Type.IsMifareClassic();
            var captureModeActivated = false;
            var writeEnabled = IsSlotEnabled != _savedSlotEnabled;
            var enabled = IsSlotEnabled;
            var cycle = _supportsLfCycle && LfCycleCard.CanCycle(lf.Type) && (IsCycleDirty || (!LfProfiles.Supported && lf.ReplacesCard))
                ? EditedCycle() : null;
            var lfCards = LfCards.CaptureSnapshot();
            var hasSlotWrites = hf.Changed || lf.Changed || cycle is not null || mfcViaSlotCmd || ulViaSlotCmd || writeEnabled;
            _applying = true;
            WriteError = null;
            ClearError();
            int? writtenCyclePos = null;
            if (hasSlotWrites)
            {
                await client.WithSlotLockAsync(async () =>
                {
                    var slotCmds = await client.SupportsSlotScopedCommandsAsync();
                    var previous = await client.GetActiveSlotAsync();
                    var switchedForLegacy = !slotCmds && previous != _slot;
                    if (switchedForLegacy) await client.SetActiveSlotAsync(_slot);
                    try
                    {
                        await Hf.WriteSnapshotAsync(hf, client, _slot);
                        await Lf.WriteSnapshotAsync(lf, client, _slot);
                        if (cycle is not null) await client.SetLfCycleAsync(_slot, cycle);
                        if (mfcViaSlotCmd || ulViaSlotCmd)
                            await client.ApplyEmulatorSettingsAsync(_slot, new SlotEmulatorSettings(
                                mfcViaSlotCmd ? mf1Settings : null,
                                ulViaSlotCmd ? mf0Settings : null));
                        if (switchToCapture)
                        {
                            if (slotCmds && previous != _slot) await client.SetActiveSlotAsync(_slot);
                            await client.SetDeviceModeAsync(DeviceMode.Tag);
                            captureModeActivated = true;
                        }
                        if (hf.HasCard && (writeEnabled || hf.ReplacesCard)) await client.SetSlotEnableAsync(_slot, TagSenseType.Hf, enabled);
                        if (lf.HasCard && (writeEnabled || lf.ReplacesCard)) await client.SetSlotEnableAsync(_slot, TagSenseType.Lf, enabled);
                        if (_supportsCyclePos && cycle is { Extras.Length: > 0 }
                            && (captureModeActivated || previous == _slot || switchedForLegacy))
                        {
                            var pos = await client.GetLfCyclePositionAsync();
                            writtenCyclePos = pos.Count > 1 ? pos.Index : null;
                        }
                    }
                    finally
                    {
                        if (!captureModeActivated && switchedForLegacy && previous is >= 1 and <= 8) await client.SetActiveSlotAsync(previous);
                    }
                    await client.SaveSlotConfigAsync();
                });
                await RefreshStorageStatsAsync(client);
                if (HfProfiles.SharedSettings is null && (mfcViaSlotCmd || ulViaSlotCmd) && !mfcViaProfiles && !ulViaProfiles && HfProfiles.Supported && !HfProfiles.IsDirty)
                    await HfProfiles.LoadAsync();
            }
            if (mfcViaProfiles && emulator.MfcDetection) _switchToTagAfterProfileSave = true;
            // Acknowledge the values actually sent; edits made while awaiting I/O stay pending.
            await OnUiAsync(() =>
            {
                _autoSaveSuppression++;
                try
                {
                    Hf.AcknowledgeWrite(hf);
                    Lf.AcknowledgeWrite(lf);
                    if (cycle is not null || lf.ReplacesCard) LfCards.AcknowledgeWrite(lfCards);
                    _savedSlotEnabled = enabled;
                    if (cycle is not null)
                    {
                        _shownCycle = cycle;
                        _savedCycleWhilePresent = cycle.Mode == LfCycleMode.WhilePresent;
                        _savedCycleBursts = cycle.Bursts;
                        _savedCycleGapSeconds = cycle.GapSteps / 10m;
                        Lf.SetSavedLfFrequency(cycle.EffectivePrimaryFrequencyHz);
                        SetCurrentCyclePosition(writtenCyclePos);
                    }
                    HfProfiles.AcknowledgeSettings(mfcViaSlotCmd ? mf1Settings : null, ulViaSlotCmd ? mf0Settings : null);
                    if (mfcViaProfiles || ulViaProfiles)
                        HfProfiles.ApplyHfEmulatorSettings(mfcViaProfiles ? mf1Settings : null, ulViaProfiles ? mf0Settings : null);
                    if (mfcDirty)
                    {
                        _savedEmulator = _savedEmulator with
                        {
                            Gen1a = emulator.Gen1a, Gen2 = emulator.Gen2, BlockAntiColl = emulator.BlockAntiColl,
                            MfcDetection = emulator.MfcDetection, FieldOffReset = emulator.FieldOffReset,
                            MfcWriteMode = emulator.MfcWriteMode, Prng = emulator.Prng, StaticNonce = emulator.StaticNonce,
                        };
                        _hasSavedMfc = true;
                    }
                    else if (!hasMfc) _hasSavedMfc = false;
                    if (ulDirty)
                    {
                        _savedEmulator = _savedEmulator with
                        {
                            UlUidMagic = emulator.UlUidMagic, UlDetection = emulator.UlDetection, UlWriteMode = emulator.UlWriteMode,
                        };
                        _hasSavedUl = true;
                    }
                    else if (!hasUl) _hasSavedUl = false;
                    UpdateSavedCollection(_hasSavedMfc, _hasSavedUl, _savedEmulator);
                    if (mfcDirty && !emulator.MfcDetection) MfcCapture.Clear();
                    if (ulDirty && !emulator.UlDetection) UlCapture.Clear();
                    RaiseDirty();
                }
                finally { _autoSaveSuppression--; }
            });
            if (hasSlotWrites) _onChanged();
            return true;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_device.Client, _client))
            {
                WriteError = ex.Message;
                ReportError(ex.Message);
                if (ex is not (ArgumentException or FormatException
                    or ChameleonException { Status: Status.FlashFull or Status.ParErr or Status.InvalidCmd or Status.NotImplemented or Status.InvalidSlotType }))
                    ScheduleAutoSave(TimeSpan.FromSeconds(2));
            }
            return false;
        }
        finally
        {
            _applying = false;
            _writeGate.Release();
        }
    }

    /// <summary>Copies the card a frequency holds on the device into Saved cards.</summary>
    private Task SaveToLibraryAsync(SlotSideViewModel side) => RunAsync(async () =>
    {
        if (!await FlushAsync()) return;
        var client = _client;
        if (client is null || !ReferenceEquals(_device.Client, client) || side.SavedType == TagSpecificType.Undefined) return;
        var folder = _saveFolder?.Invoke();
        if (side.SlotCard is not { } content) return;
        var card = content.Clone();
        card.Name = await _library.FreeNameAsync(string.IsNullOrEmpty(card.Name) ? side.Name : card.Name);
        card.Folder = string.IsNullOrEmpty(folder) ? string.Empty : await _library.FindFolderAsync(folder) ?? string.Empty;
        var nick = ChameleonClient.SlotNickFor(card);
        await client.WithSlotLockAsync(async () =>
        {
            if (nick != side.SavedNick)
            {
                await client.SetSlotNickAsync(_slot, side.Sense, nick);
                await client.SaveSlotConfigAsync();
            }
        });
        _onChanged();
        try
        {
            await _library.AddAsync(card);
        }
        finally
        {
            // The nickname was already saved to the device, even if the library write failed.
            await OnUiAsync(() => side.Renamed(nick, card));
        }
        NotifyCardSaved(card);
    });

    private void NotifyCardSaved(CardSave card)
    {
        var message = string.IsNullOrEmpty(card.Folder)
            ? string.Format(Strings.Slots_SavedToCards, card.Name)
            : string.Format(Strings.Slots_SavedToFolder, card.Name, card.Folder);
        Notify(message);
    }

    private Task UpdateSavedAsync(SlotSideViewModel side) => RunAsync(async () =>
    {
        if (!await FlushAsync() || !side.HasChangedMatch || side.Match is not { } match
            || side.SlotCard is not { } content) return;
        // Re-read metadata in case the saved card was renamed or refiled while the slot was open.
        if (await _library.GetCardAsync(match.Card.Id) is not { } saved) return;
        var updated = content.Clone();
        updated.Id = saved.Id;
        updated.Name = saved.Name;
        updated.Folder = saved.Folder;
        updated.Color = saved.Color;
        await _library.UpdateAsync(updated);
        PostToUi(side.OnLibraryChanged);
        Notify(string.Format(Strings.Slots_UpdatedSaved, saved.Name));
    });

    private Task CompareAsync(SlotSideViewModel side) => RunAsync(async () =>
    {
        if (!await FlushAsync() || !side.HasChangedMatch || side.Match is not { } match
            || side.SlotCard is not { } content) return;
        var slot = content.Clone();
        slot.Name = string.Format(Strings.Slots_SlotDump, side.Name, _slot);
        PostToUi(() => _compareCards?.Invoke(match.Card, slot));
    });

    // ---- Choosing a saved card -----------------------------------------

    /// <summary>The dialog listing the saved cards of one frequency is open.</summary>
    public bool IsPicking => _pickerSide is not null;

    public string PickerTitle => (SupportsMultiLf || LfProfiles.Supported) && _pickerSide == Lf && LfCardSection.HasCards
        ? Strings.Slots_AddSavedLf : string.Format(Strings.Slots_ChooseSavedSide, _pickerSide?.Label);

    /// <summary>
    /// The saved cards the frequency can take (the picker searches them itself). A new list each time
    /// the picker opens, so its search starts over; a library change updates it in place.
    /// </summary>
    public ObservableCollection<CardItemViewModel> PickerCards
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = [];

    public string PickerEmptyText => string.Format(Strings.Slots_NoSavedSide, _pickerSide?.Label);

    /// <summary>Picking a card in the dialog puts it into the frequency.</summary>
    public CardItemViewModel? PickerSelected
    {
        get => null;
        set
        {
            if (value is null || _pickerSide is not { } side) return;
            var profiles = _profilePicker;
            // Keep a chosen card in the transition queue even if its lazy library load finishes later.
            var picked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pickerLoad = Task.WhenAll(_pickerLoad, picked.Task);
            PostToUi(async () =>
            {
                try
                {
                    if (_closed || !ReferenceEquals(_pickerSide, side)) return;
                    ClosePicker();
                    var card = value.LoadedCard ?? (_library.IsReady ? await _library.GetCardAsync(value.Id) : null);
                    if (!_closed && card is not null)
                        await AddPickedCardAsync(side, profiles, card);
                }
                catch (Exception ex) { WriteError = ex.Message; ReportError(ex.Message); }
                finally { picked.TrySetResult(); }
            });
        }
    }

    private async Task AddPickedCardAsync(SlotSideViewModel side, StoredProfilesViewModel? profiles, CardSave card)
    {
        if (profiles is not null)
        {
            if (!profiles.CanAdd || !profiles.CanImport(card)) return;
            var meta = ProfileMetadata.FromCard(card);
            var profileCard = profiles.IsHf
                ? StoredCardLists.ToCardSave(HfCompactCodec.FromCardSave(card), meta)
                : new CardSave
                {
                    Id = meta.CardId?.ToString() ?? card.Id,
                    Tag = ChameleonClient.SlotTypeFor(card.Tag),
                    Uid = card.Uid.ToArray(),
                    Name = !string.IsNullOrWhiteSpace(meta.Name) ? meta.Name : card.Name,
                };
            SlotCardMatch? initialMatch = null;
            var matchTask = _library.IsReady && Guid.TryParse(card.Id, out var parsedId) && parsedId != Guid.Empty
                ? _library.FindSlotMatchByIdAsync(parsedId, profileCard)
                : null;
            var parseTask = WarmParserCacheAsync(profileCard);
            if (matchTask is not null)
            {
                await Task.WhenAll(matchTask, parseTask);
                initialMatch = matchTask.Result;
            }
            else
            {
                await parseTask;
            }
            if (!_closed)
            {
                var wasEmpty = profiles.Cards.Count == 0;
                profiles.Add(card, initialMatch);
                if (wasEmpty && side.SupportsColors) side.ColorMode = SlotColorMode.Card;
            }
            return;
        }
        if (side.IsHf) await WarmParserCacheAsync(card);
        if (!_closed) PickSavedCard(side, card);
    }

    private static async Task WarmParserCacheAsync(CardSave card)
    {
        if (!CardParserService.Shared.HasEnabledParsers) return;
        var language = LocalizationService.LoadLanguage();
        if (CardParserService.Shared.TryGetCached(card, language, out _)) return;
        try
        {
            await Task.Run(() => CardParserService.Shared.ParseAsync(card, language));
        }
        catch
        {
            // Parser errors are handled when the view model schedules the parse.
        }
    }

    public ICommand ClosePickerCommand { get; }

    internal void PickSavedCard(SlotSideViewModel side, CardSave card)
    {
        if (side == Lf && LfProfiles.Supported) LfProfiles.Add(card);
        else if (side == Hf && HfProfiles.Supported) HfProfiles.Add(card);
        else if (side == Lf) LfCards.Add(card);
        else side.Pick(card);
    }

    private void OpenPicker(SlotSideViewModel side)
    {
        if (side == Lf && LfProfiles.Supported)
        {
            OpenProfilePicker(false);
            return;
        }
        if (side == Lf && !LfCards.CanAdd) return;
        if (side == Hf && !HfCards.CanAdd) return;
        _pickerSide = side;
        PickerCards = [];
        this.RaisePropertyChanged(nameof(PickerTitle));
        this.RaisePropertyChanged(nameof(PickerEmptyText));
        RebuildPicker();
        this.RaisePropertyChanged(nameof(IsPicking));
    }

    private void OpenProfilePicker(bool hf)
    {
        var profiles = hf ? HfProfiles : LfProfiles;
        if (!profiles.CanAdd) return;
        _profilePicker = profiles;
        _pickerSide = hf ? Hf : Lf;
        PickerCards = [];
        this.RaisePropertyChanged(nameof(PickerTitle));
        this.RaisePropertyChanged(nameof(PickerEmptyText));
        RebuildPicker();
        this.RaisePropertyChanged(nameof(IsPicking));
    }

    private void ClosePicker()
    {
        _pickerSide = null;
        _profilePicker = null;
        PickerCards.Clear();
        this.RaisePropertyChanged(nameof(IsPicking));
    }

    private void RebuildPicker() => RunAsyncOrSyncInTests(RebuildPickerAsync);

    private async Task RebuildPickerAsync()
    {
        var revision = ++_pickerRevision;
        PickerCards.Clear();
        if (_pickerSide is not { } side || !_library.IsReady) return;
        var summaries = await _library.GetSummariesBySenseAsync(side.Sense);
        if (_closed || revision != _pickerRevision || !ReferenceEquals(_pickerSide, side)) return;
        var available = _profilePicker is { } profiles ? profiles.ImportableCards(summaries)
            : summaries.Where(card => side != Lf || LfCards.CanChoose(card));
        foreach (var card in available) PickerCards.Add(new CardItemViewModel(card));
    }
}
