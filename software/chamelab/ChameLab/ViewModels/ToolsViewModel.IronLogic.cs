using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

public enum IronLogicStep
{
    Setup = 1,
    Collect = 2,
    Emulate = 3,
    Result = 4,
}

/// <summary>One slot tile inside the IronLogic wizard's slot selector.</summary>
public sealed class IronLogicSlotOption : ViewModelBase
{
    public IronLogicSlotOption(SlotTargetViewModel slot, ICommand selectCommand)
    {
        Slot = slot;
        SelectCommand = selectCommand;
    }

    public SlotTargetViewModel Slot { get; }
    public ICommand SelectCommand { get; }
    public bool IsSelected { get; set => this.RaiseAndSetIfChanged(ref field, value); }
}

public sealed partial class ToolsViewModel
{
    private DictionaryLibrary _ironLogicDictionaries = null!;
    private CardLibrary _ironLogicCards = null!;
    private CardSave? _ironLogicSourceCard;
    private CardSave? _ironLogicSlotCard;
    private int _ironLogicTargetSlot = 1;
    private CancellationTokenSource? _ironLogicPollCts;
    private CancellationTokenSource? _ironLogicAdvanceCts;
    private bool _ironLogicSawField;
    private bool _ironLogicSwitchingCombo;
    private bool _ironLogicCardSaved;
    private string _ironLogicResultFolder = string.Empty;
    private IronLogicStep _ironLogicStep = IronLogicStep.Setup;

    private void InitIronLogic(DictionaryLibrary dictionaries, CardLibrary cards, IObservable<bool> idle)
    {
        _ironLogicDictionaries = dictionaries;
        _ironLogicCards = cards;

        IronLogicWriter = new MifareWriteViewModel(
            _device,
            dictionaries,
            () => IronLogicResultCard,
            work => RunAwakeAsync(work),
            Notify,
            ReportError,
            isConnected: () => IsConnected,
            isHostBusy: () => IsBusy,
            generationSettingKey: "cardsWriteGeneration",
            gen2Block0SettingKey: null,
            defaultWriteGen2Block0: true,
            manageKeySources: true);
        IronLogicWriter.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MifareWriteViewModel.IsWriting))
                this.RaisePropertyChanged(nameof(HasActivity));
        };

        IronLogicFolderRootOptions = new[] { new FolderOption(string.Empty, Strings.Cards_NoFolder) };
        RebuildDefaultIronLogicSlots();
        RollIronLogicUid();

        OpenIronLogicCommand = ReactiveCommand.Create(() =>
        {
            Tool = SniffTool.IronLogic;
            if (IsConnected) _ = RefreshIronLogicSlotsAsync();
        });
        RollIronLogicUidCommand = ReactiveCommand.Create(RollIronLogicUid, idle);
        OpenIronLogicCardPickerCommand = ReactiveCommand.Create(OpenIronLogicCardPicker, idle);
        CloseIronLogicCardPickerCommand = ReactiveCommand.Create(CloseIronLogicCardPicker);
        PrepareIronLogicSlotCommand = ReactiveCommand.CreateFromTask(PrepareIronLogicSlotAsync,
            this.WhenAnyValue(
                x => x.IsConnected,
                x => x.IsBusy,
                x => x.IronLogicNewCard,
                x => x.IronLogicUidError,
                x => x.HasIronLogicSourceCard,
                x => x.IronLogicSelectedSlot,
                (online, busy, isNew, uidErr, hasSource, slot) =>
                    online && !busy && slot is >= 1 and <= 8 && (isNew ? uidErr is null : hasSource)));
        IronLogicBackToSetupCommand = ReactiveCommand.CreateFromTask(BackToIronLogicSetupAsync, idle);
        ProceedToIronLogicEmulateCommand = ReactiveCommand.CreateFromTask(ProceedToIronLogicEmulateAsync,
            this.WhenAnyValue(x => x.IsConnected, x => x.IsBusy, x => x.CanProceedToIronLogicEmulate,
                (online, busy, ready) => online && !busy && ready));
        IronLogicPrevCombinationCommand = ReactiveCommand.CreateFromTask(
            () => StepIronLogicCombinationAsync(-1),
            this.WhenAnyValue(x => x.IsConnected, x => x.IsBusy, x => x.HasMultipleIronLogicCombinations,
                (online, busy, multi) => online && !busy && multi));
        IronLogicNextCombinationCommand = ReactiveCommand.CreateFromTask(
            () => StepIronLogicCombinationAsync(1),
            this.WhenAnyValue(x => x.IsConnected, x => x.IsBusy, x => x.HasMultipleIronLogicCombinations,
                (online, busy, multi) => online && !busy && multi));
        ConfirmIronLogicOpenedCommand = ReactiveCommand.CreateFromTask(ConfirmIronLogicOpenedAsync,
            this.WhenAnyValue(x => x.IsBusy, x => x.IronLogicCurrentCombination,
                (busy, combo) => !busy && combo is not null));
        ToggleIronLogicWriteCommand = ReactiveCommand.Create(() =>
        {
            IsIronLogicWriteOpen = !IsIronLogicWriteOpen;
            if (!IsIronLogicWriteOpen) IronLogicWriter.CancelWrite();
        }, this.WhenAnyValue(x => x.IsBusy, x => x.IronLogicResultCard,
            (busy, card) => !busy && card is not null));
        IronLogicBackToEmulateCommand = ReactiveCommand.Create(() =>
        {
            IsIronLogicWriteOpen = false;
            IronLogicWriter.CancelWrite();
            IronLogicStep = IronLogicStep.Emulate;
            if (IsConnected && IronLogicCurrentCombination is not null)
                _ = ApplyIronLogicCombinationAsync(IronLogicCombinationIndex);
        }, this.WhenAnyValue(x => x.IsConnected, x => x.IsBusy, x => x.IronLogicWriter.IsWriting,
            (online, busy, writing) => online && !busy && !writing));
        SaveIronLogicCardCommand = ReactiveCommand.CreateFromTask(SaveIronLogicCardAsync,
            this.WhenAnyValue(x => x.IsBusy, x => x.IronLogicResultCard,
                (busy, card) => !busy && card is not null));
        SaveIronLogicKeysToNewDictionaryCommand = AsyncCommand(SaveIronLogicKeysToNewDictionaryAsync);
        SaveIronLogicKeysToFileCommand = ReactiveCommand.CreateFromTask(SaveIronLogicKeysToFileAsync);
        RestartIronLogicCommand = ReactiveCommand.Create(() =>
        {
            StopIronLogicBackgroundWork();
            IsIronLogicWriteOpen = false;
            IronLogicWriter.Reset();
            IronLogicConfirmedCombo = null;
            IronLogicResultCard = null;
            _ironLogicCardSaved = false;
            _ironLogicResultFolder = string.Empty;
            IronLogicCombinations = Array.Empty<IronLogicCombination>();
            IronLogicCombinationIndex = 0;
            IronLogicCapture?.CancelRecovery();
            IronLogicCapture = null;
            if (IronLogicNewCard) RollIronLogicUid();
            IronLogicStep = IronLogicStep.Setup;
            if (IsConnected) _ = RefreshIronLogicSlotsAsync();
        }, idle);

        _cards.Changed += () => DispatchOrRun(() => _ = OnIronLogicCardsChangedAsync());
        _cards.StateChanged += () => DispatchOrRun(() => _ = OnIronLogicCardsStateChangedAsync());
        dictionaries.Changed += () => DispatchOrRun(RebuildIronLogicKeysTargets);
        dictionaries.StateChanged += () => { if (_ironLogicDictionaries.IsReady) DispatchOrRun(RebuildIronLogicKeysTargets); };
        LocalizationService.LanguageChanged += OnIronLogicLanguageChanged;
        _device.DeviceChanged += OnIronLogicDeviceChanged;
        RebuildIronLogicKeysTargets();
    }

    public bool IsIronLogicVisible => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
    public bool IsIronLogic => _tool == SniffTool.IronLogic;
    public MifareWriteViewModel IronLogicWriter { get; private set; } = null!;

    public IronLogicStep IronLogicStep
    {
        get => _ironLogicStep;
        private set
        {
            if (_ironLogicStep == value) return;
            this.RaiseAndSetIfChanged(ref _ironLogicStep, value);
            this.RaisePropertyChanged(nameof(IronLogicStepLabel));
            this.RaisePropertyChanged(nameof(IsIronLogicSetup));
            this.RaisePropertyChanged(nameof(IsIronLogicCollect));
            this.RaisePropertyChanged(nameof(IsIronLogicEmulate));
            this.RaisePropertyChanged(nameof(IsIronLogicResult));
            this.RaisePropertyChanged(nameof(HasActivity));
        }
    }

    public string IronLogicStepLabel => _ironLogicStep switch
    {
        IronLogicStep.Setup => Strings.IronLogic_StepSetup,
        IronLogicStep.Collect => Strings.IronLogic_StepCollect,
        IronLogicStep.Emulate => Strings.IronLogic_StepEmulate,
        _ => Strings.IronLogic_StepResult,
    };

    public bool IsIronLogicSetup => _ironLogicStep == IronLogicStep.Setup;
    public bool IsIronLogicCollect => _ironLogicStep == IronLogicStep.Collect;
    public bool IsIronLogicEmulate => _ironLogicStep == IronLogicStep.Emulate;
    public bool IsIronLogicResult => _ironLogicStep == IronLogicStep.Result;

    // ---- Step 1: Card & Slot ---------------------------------------------

    public bool IronLogicNewCard
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IronLogicExistingCardMode));
            this.RaisePropertyChanged(nameof(IronLogicUidError));
            this.RaisePropertyChanged(nameof(ShowIronLogicFolderPicker));
        }
    } = true;

    public bool IronLogicExistingCardMode
    {
        get => !IronLogicNewCard;
        set => IronLogicNewCard = !value;
    }

    public string? IronLogicUidHex
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IronLogicUidError));
        }
    }

    public string? IronLogicUidError =>
        !IronLogicNewCard ? null
        : !Hex.TryParse(IronLogicUidHex, out var uid) ? Strings.Common_NotHex
        : uid.Length is 4 or 7 ? null
        : Strings.IronLogic_UidLengthError;

    public bool HasIronLogicSourceCard => _ironLogicSourceCard is not null;
    public string? IronLogicSourceCardName => _ironLogicSourceCard?.Name;
    public string? IronLogicSourceCardUid => _ironLogicSourceCard is { } c ? Hex.Spaced(c.Uid) : null;

    public bool IsIronLogicPicking
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ObservableCollection<CardItemViewModel> IronLogicPickerCards { get; } = new();

    public CardItemViewModel? IronLogicPickerSelected
    {
        get => null;
        set
        {
            if (value is null || !IsIronLogicPicking) return;
            _ = PickIronLogicCardAsync(value);
        }
    }

    public ObservableCollection<IronLogicSlotOption> IronLogicSlotOptions { get; } = new();

    public int IronLogicSelectedSlot
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            UpdateIronLogicSlotSelection();
        }
    } = 1;

    // ---- Step 2: Nonce Collection ----------------------------------------

    public EmulatorCaptureViewModel? IronLogicCapture
    {
        get;
        private set
        {
            if (ReferenceEquals(field, value)) return;
            if (field is not null) field.PropertyChanged -= OnIronLogicCapturePropertyChanged;
            this.RaiseAndSetIfChanged(ref field, value);
            if (field is not null) field.PropertyChanged += OnIronLogicCapturePropertyChanged;
            RefreshIronLogicCollectStats();
        }
    }

    public bool CanProceedToIronLogicEmulate
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    // ---- Step 3: Combination Emulation -----------------------------------

    public IReadOnlyList<IronLogicCombination> IronLogicCombinations
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasMultipleIronLogicCombinations));
            this.RaisePropertyChanged(nameof(IronLogicCombinationProgress));
            this.RaisePropertyChanged(nameof(IronLogicCurrentCombination));
            this.RaisePropertyChanged(nameof(IronLogicCurrentComboEntries));
        }
    } = Array.Empty<IronLogicCombination>();

    public int IronLogicCombinationIndex
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IronLogicCombinationProgress));
            this.RaisePropertyChanged(nameof(IronLogicCurrentCombination));
            this.RaisePropertyChanged(nameof(IronLogicCurrentComboEntries));
        }
    }

    public bool HasMultipleIronLogicCombinations => IronLogicCombinations.Count > 1;

    public IronLogicCombination? IronLogicCurrentCombination =>
        IronLogicCombinations.Count > 0 && IronLogicCombinationIndex >= 0 && IronLogicCombinationIndex < IronLogicCombinations.Count
            ? IronLogicCombinations[IronLogicCombinationIndex]
            : null;

    public IReadOnlyList<IronLogicKeyEntry> IronLogicCurrentComboEntries =>
        IronLogicCurrentCombination?.Entries ?? Array.Empty<IronLogicKeyEntry>();

    public string IronLogicCombinationProgress => IronLogicCombinations.Count == 0
        ? string.Empty
        : string.Format(Strings.IronLogic_CombinationProgress, IronLogicCombinationIndex + 1, IronLogicCombinations.Count);

    public bool IronLogicAutoAdvance
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            if (!value) _ironLogicAdvanceCts?.Cancel();
        }
    } = true;

    public bool IronLogicFieldActive
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IronLogicSupportsFieldDetect
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    // ---- Step 4: Confirmed Keys, Card Save & Tag Write -------------------

    public IronLogicCombination? IronLogicConfirmedCombo
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IronLogicConfirmedEntries));
            this.RaisePropertyChanged(nameof(CanSaveIronLogicKeys));
        }
    }

    public IReadOnlyList<IronLogicKeyEntry> IronLogicConfirmedEntries =>
        IronLogicConfirmedCombo?.Entries ?? Array.Empty<IronLogicKeyEntry>();

    public ObservableCollection<KeysTargetViewModel> IronLogicKeysTargets { get; } = new();
    public bool HasIronLogicKeysTargets => IronLogicKeysTargets.Count > 0;
    public bool CanSaveIronLogicKeys => IronLogicConfirmedEntries.Count > 0;

    public CardSave? IronLogicResultCard
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IronLogicResultUid));
            this.RaisePropertyChanged(nameof(SaveIronLogicCardLabel));
        }
    }

    public string IronLogicResultUid => IronLogicResultCard is { } c ? Hex.Spaced(c.Uid) : string.Empty;

    public string IronLogicResultName
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            if (IronLogicResultCard is { } card) card.Name = value;
        }
    } = string.Empty;

    public bool IronLogicKnownKeysSaved
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsIronLogicWriteOpen
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool ShowIronLogicFolderPicker => IronLogicNewCard;
    public IReadOnlyList<FolderOption> IronLogicFolderRootOptions { get; private set; } = Array.Empty<FolderOption>();
    public ObservableCollection<FolderOption> IronLogicFolderOptions { get; } = new();
    public bool HasIronLogicFolders => IronLogicFolderOptions.Count > 0;

    public FolderOption? IronLogicSelectedFolderOption
    {
        get => new(_ironLogicResultFolder, string.Empty);
        set
        {
            if (value is null || _ironLogicResultFolder == value.Path) return;
            _ironLogicResultFolder = value.Path;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(IronLogicFolderLabel));
        }
    }

    public string IronLogicFolderLabel => _ironLogicResultFolder.Length == 0
        ? Strings.Cards_NoFolder
        : FolderPath.Name(_ironLogicResultFolder);

    public string SaveIronLogicCardLabel => _ironLogicCardSaved
        ? Strings.IronLogic_UpdateCard
        : Strings.IronLogic_SaveNewCard;

    // ---- Commands --------------------------------------------------------

    public ICommand OpenIronLogicCommand { get; private set; } = null!;
    public ICommand RollIronLogicUidCommand { get; private set; } = null!;
    public ICommand OpenIronLogicCardPickerCommand { get; private set; } = null!;
    public ICommand CloseIronLogicCardPickerCommand { get; private set; } = null!;
    public ICommand PrepareIronLogicSlotCommand { get; private set; } = null!;
    public ICommand IronLogicBackToSetupCommand { get; private set; } = null!;
    public ICommand ProceedToIronLogicEmulateCommand { get; private set; } = null!;
    public ICommand IronLogicPrevCombinationCommand { get; private set; } = null!;
    public ICommand IronLogicNextCombinationCommand { get; private set; } = null!;
    public ICommand ConfirmIronLogicOpenedCommand { get; private set; } = null!;
    public ICommand ToggleIronLogicWriteCommand { get; private set; } = null!;
    public ICommand IronLogicBackToEmulateCommand { get; private set; } = null!;
    public ICommand SaveIronLogicCardCommand { get; private set; } = null!;
    public ICommand SaveIronLogicKeysToNewDictionaryCommand { get; private set; } = null!;
    public ICommand SaveIronLogicKeysToFileCommand { get; private set; } = null!;
    public ICommand RestartIronLogicCommand { get; private set; } = null!;

    // ---- Implementation --------------------------------------------------

    private bool IsIronLogicActive =>
        IsIronLogic && (IsIronLogicCollect || IsIronLogicEmulate || IronLogicWriter.IsWriting);

    private void RollIronLogicUid() =>
        IronLogicUidHex = Hex.Spaced(RandomUid.Generate(TagSpecificType.Mifare1024, 4));

    private void RebuildDefaultIronLogicSlots()
    {
        var defaults = Enumerable.Range(1, 8)
            .Select(i => new SlotInfo { Index = i })
            .ToArray();
        ApplyIronLogicSlots(defaults);
    }

    private async Task RefreshIronLogicSlotsAsync()
    {
        if (_device.Client is not { } client)
        {
            RebuildDefaultIronLogicSlots();
            return;
        }
        try
        {
            var slots = await client.GetAllSlotsAsync();
            await InvokeOnUiAsync(() => ApplyIronLogicSlots(slots));
        }
        catch { /* Keep last slot summary if disconnected mid-refresh. */ }
    }

    private void ApplyIronLogicSlots(IReadOnlyList<SlotInfo> slots)
    {
        var preferred = IronLogicSelectedSlot;
        var currentActive = slots.FirstOrDefault(s => s.IsActive)?.Index ?? 0;
        var firstEmpty = slots.FirstOrDefault(s => s.HfType == TagSpecificType.Undefined || !s.HfEnabled)?.Index ?? 0;
        if (preferred is < 1 or > 8)
            preferred = firstEmpty > 0 ? firstEmpty : (currentActive > 0 ? currentActive : 1);

        IronLogicSlotOptions.Clear();
        foreach (var info in slots)
        {
            var target = new SlotTargetViewModel(info, TagSenseType.Hf);
            var index = target.Index;
            var option = new IronLogicSlotOption(target, ReactiveCommand.Create(() => { IronLogicSelectedSlot = index; }));
            option.IsSelected = index == preferred;
            IronLogicSlotOptions.Add(option);
        }
        IronLogicSelectedSlot = preferred;
    }

    private void UpdateIronLogicSlotSelection()
    {
        foreach (var option in IronLogicSlotOptions)
            option.IsSelected = option.Slot.Index == IronLogicSelectedSlot;
    }

    private void OpenIronLogicCardPicker()
    {
        IsIronLogicPicking = true;
        _ = RebuildIronLogicPickerAsync();
    }

    private void CloseIronLogicCardPicker()
    {
        IronLogicPickerCards.Clear();
        IsIronLogicPicking = false;
    }

    private async Task RebuildIronLogicPickerAsync()
    {
        IronLogicPickerCards.Clear();
        if (!_ironLogicCards.IsReady || !IsIronLogicPicking) return;
        var summaries = await _ironLogicCards.GetSummariesBySenseAsync(TagSenseType.Hf);
        if (!IsIronLogicPicking) return;
        foreach (var summary in summaries)
        {
            if (summary.Tag == TagSpecificType.Mifare1024)
                IronLogicPickerCards.Add(new CardItemViewModel(summary));
        }
    }

    private async Task PickIronLogicCardAsync(CardItemViewModel item)
    {
        try
        {
            var loaded = item.LoadedCard ?? (_ironLogicCards.IsReady ? await _ironLogicCards.GetCardAsync(item.Id) : null);
            if (loaded is null || loaded.Tag != TagSpecificType.Mifare1024) return;
            await InvokeOnUiAsync(() =>
            {
                _ironLogicSourceCard = loaded;
                IronLogicNewCard = false;
                CloseIronLogicCardPicker();
                this.RaisePropertyChanged(nameof(HasIronLogicSourceCard));
                this.RaisePropertyChanged(nameof(IronLogicSourceCardName));
                this.RaisePropertyChanged(nameof(IronLogicSourceCardUid));
            });
        }
        catch (Exception ex) { ReportError(ex.Message); }
    }

    private async Task OnIronLogicCardsChangedAsync()
    {
        if (IsIronLogicPicking) await RebuildIronLogicPickerAsync();
        if (IsIronLogicResult) await RefreshIronLogicFoldersAsync();
    }

    private async Task OnIronLogicCardsStateChangedAsync()
    {
        if (!_ironLogicCards.IsReady) return;
        if (IsIronLogicPicking) await RebuildIronLogicPickerAsync();
        if (IsIronLogicResult) await RefreshIronLogicFoldersAsync();
    }

    private Task PrepareIronLogicSlotAsync() => RunAwakeAsync(async () =>
    {
        if (_device.Client is not { } client) throw new InvalidOperationException(Strings.Common_ConnectFirst);
        var slot = IronLogicSelectedSlot;
        byte[] uid;
        byte? sak = null;
        byte[]? atqa = null;
        string cardName;

        if (IronLogicNewCard)
        {
            if (!Hex.TryParse(IronLogicUidHex, out var parsed) || parsed.Length is not (4 or 7))
                throw new InvalidOperationException(Strings.IronLogic_UidLengthError);
            uid = parsed;
            cardName = "IronLogic";
        }
        else
        {
            var source = _ironLogicSourceCard ?? throw new InvalidOperationException(Strings.IronLogic_ChooseSourceCardFirst);
            uid = source.Uid;
            sak = source.Sak;
            atqa = source.Atqa;
            cardName = source.Name;
        }

        var slotCard = IronLogicEnrollment.CreateSlotBlankCard(uid, sak, atqa, name: cardName);
        await client.WithSlotLockAsync(async () =>
        {
            await client.LoadCardToSlotAsync(slotCard, slot);
            await client.SetActiveSlotAsync(slot);
            await client.SetMf1WriteModeAsync(EmulatorWriteMode.Denied);
            await client.SetMf1DetectionEnableAsync(false);
            await client.SetMf1DetectionEnableAsync(true);
            await client.SetDeviceModeAsync(DeviceMode.Tag);
        });

        await InvokeOnUiAsync(() =>
        {
            _ironLogicSlotCard = slotCard;
            _ironLogicTargetSlot = slot;
            IronLogicCombinations = Array.Empty<IronLogicCombination>();
            IronLogicCombinationIndex = 0;
            IronLogicConfirmedCombo = null;
            IronLogicResultCard = null;
            _ironLogicCardSaved = !IronLogicNewCard && _ironLogicSourceCard is not null;
            IronLogicCapture = new EmulatorCaptureViewModel(
                () => _device.Client, slot, isMifare: true, _ironLogicDictionaries, rememberKnownKeys: false)
            {
                CollectionEnabled = true,
            };
            IronLogicStep = IronLogicStep.Collect;
            StartIronLogicPolling();
        });
    });

    private async Task BackToIronLogicSetupAsync()
    {
        StopIronLogicBackgroundWork();
        if (_device.Client is { } client)
        {
            try
            {
                await client.WithSlotLockAsync(async () =>
                {
                    await client.SetActiveSlotAsync(_ironLogicTargetSlot);
                    await client.SetMf1DetectionEnableAsync(false);
                });
            }
            catch { /* Best effort when returning to setup. */ }
        }
        IronLogicCapture?.CancelRecovery();
        IronLogicCapture = null;
        IronLogicStep = IronLogicStep.Setup;
        if (IsConnected) _ = RefreshIronLogicSlotsAsync();
    }

    private void OnIronLogicCapturePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EmulatorCaptureViewModel.RecoveredKeys)
            or nameof(EmulatorCaptureViewModel.HasKeys)
            or nameof(EmulatorCaptureViewModel.IsRecovering)
            or nameof(EmulatorCaptureViewModel.Count))
        {
            RefreshIronLogicCollectStats();
        }
    }

    private void RefreshIronLogicCollectStats()
    {
        if (IronLogicCapture is not { } capture)
        {
            CanProceedToIronLogicEmulate = false;
            return;
        }

        var entries = capture.RecoveredKeys
            .Select(k => new IronLogicKeyEntry(k.Sector, k.KeyType, k.Key));
        var axes = IronLogicEnrollment.BuildAxes(entries);

        CanProceedToIronLogicEmulate = capture.HasKeys && axes.Count > 0;
    }

    private Task ProceedToIronLogicEmulateAsync() => RunAwakeAsync(async () =>
    {
        if (_device.Client is not { } client) throw new InvalidOperationException(Strings.Common_ConnectFirst);
        if (IronLogicCapture is not { } capture) return;

        StopIronLogicPolling();
        capture.CancelRecovery();

        var entries = capture.RecoveredKeys
            .Select(k => new IronLogicKeyEntry(k.Sector, k.KeyType, k.Key));
        var axes = IronLogicEnrollment.BuildAxes(entries);
        var combos = IronLogicEnrollment.BuildCombinations(axes);
        if (combos.Count == 0) throw new InvalidOperationException(Strings.IronLogic_NoKeysCollected);

        var slot = _ironLogicTargetSlot;
        var firstTrailers = IronLogicEnrollment.BuildSlotTrailers(combos[0], _ironLogicSlotCard?.Data);

        await client.WithSlotLockAsync(async () =>
        {
            await client.SetActiveSlotAsync(slot);
            await client.SetMf1DetectionEnableAsync(false);
            await client.SetMf1WriteModeAsync(EmulatorWriteMode.Normal);
            foreach (var (block, data) in firstTrailers)
                await client.Mf1WriteEmuBlockDataAsync(block, data);
            await client.SetDeviceModeAsync(DeviceMode.Tag);
        });

        await InvokeOnUiAsync(() =>
        {
            IronLogicSupportsFieldDetect = client.Capabilities?.Contains((ushort)Command.DeviceState) == true;
            IronLogicFieldActive = _device.LiveState?.FieldActive == true;
            _ironLogicSawField = false;
            IronLogicCombinations = combos;
            IronLogicCombinationIndex = 0;
            IronLogicStep = IronLogicStep.Emulate;
        });
    });

    private async Task StepIronLogicCombinationAsync(int delta)
    {
        if (IronLogicCombinations.Count == 0 || !IsIronLogicEmulate) return;
        _ironLogicAdvanceCts?.Cancel();
        _ironLogicSawField = false;
        var next = (IronLogicCombinationIndex + delta) % IronLogicCombinations.Count;
        if (next < 0) next += IronLogicCombinations.Count;
        await ApplyIronLogicCombinationAsync(next);
    }

    private async Task ApplyIronLogicCombinationAsync(int index, CancellationToken ct = default)
    {
        if (_device.Client is not { } client) return;
        if (index < 0 || index >= IronLogicCombinations.Count || _ironLogicSwitchingCombo) return;
        _ironLogicSwitchingCombo = true;
        try
        {
            var combo = IronLogicCombinations[index];
            var trailers = IronLogicEnrollment.BuildSlotTrailers(combo, _ironLogicSlotCard?.Data);
            var slot = _ironLogicTargetSlot;
            await client.WithSlotLockAsync(async () =>
            {
                await client.SetActiveSlotAsync(slot, ct);
                foreach (var (block, data) in trailers)
                    await client.Mf1WriteEmuBlockDataAsync(block, data, ct);
                await client.SetDeviceModeAsync(DeviceMode.Tag, ct);
            }, ct);
            await InvokeOnUiAsync(() =>
            {
                IronLogicCombinationIndex = index;
                if (IronLogicCombinations.Count > 1 && index == 0)
                    Notify(Strings.IronLogic_CycledCombinations);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ReportError(ex.Message); }
        finally { _ironLogicSwitchingCombo = false; }
    }

    private void OnIronLogicDeviceChanged(DeviceState state) => DispatchOrRun(() =>
    {
        if (!IsIronLogic || !IsIronLogicEmulate) return;
        IronLogicFieldActive = state.FieldActive;
        if (state.FieldActive)
        {
            _ironLogicSawField = true;
            _ironLogicAdvanceCts?.Cancel();
            return;
        }

        if (_ironLogicSawField && IronLogicAutoAdvance && IronLogicCombinations.Count > 1 && !_ironLogicSwitchingCombo)
        {
            _ironLogicSawField = false;
            ScheduleIronLogicAutoAdvance();
        }
    });

    private void ScheduleIronLogicAutoAdvance()
    {
        _ironLogicAdvanceCts?.Cancel();
        _ironLogicAdvanceCts?.Dispose();
        var cts = _ironLogicAdvanceCts = new CancellationTokenSource();
        _ = RunAutoAdvanceAfterDelayAsync(cts.Token);
    }

    private async Task RunAutoAdvanceAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(850, ct);
            if (!IsIronLogic || !IsIronLogicEmulate || !IronLogicAutoAdvance || IronLogicCombinations.Count <= 1) return;
            await StepIronLogicCombinationAsync(1);
        }
        catch (OperationCanceledException) { }
    }

    private Task ConfirmIronLogicOpenedAsync() => RunAwakeAsync(async () =>
    {
        if (IronLogicCurrentCombination is not { } combo) return;
        _ironLogicAdvanceCts?.Cancel();
        _ironLogicSawField = false;

        CardSave resultCard;
        bool alreadySaved;
        if (!IronLogicNewCard && _ironLogicSourceCard is { } source)
        {
            resultCard = source.Clone();
            resultCard.Id = source.Id;
            alreadySaved = true;
        }
        else
        {
            var baseCard = _ironLogicSlotCard ?? IronLogicEnrollment.CreateSlotBlankCard(
                Hex.TryParse(IronLogicUidHex, out var u) && u.Length > 0 ? u : RandomUid.Generate(TagSpecificType.Mifare1024, 4));
            resultCard = baseCard.Clone();
            var defaultName = $"IL {Convert.ToHexString(resultCard.Uid)}";
            resultCard.Name = _ironLogicCards.IsReady
                ? await _ironLogicCards.FreeNameAsync(defaultName)
                : defaultName;
            alreadySaved = false;
        }

        var knownKeys = IronLogicEnrollment.ApplyWinningKeysToCard(resultCard, combo.Entries);

        var knownSaved = false;
        if (_ironLogicDictionaries.IsReady && knownKeys.Count > 0)
        {
            await _ironLogicDictionaries.KnownKeys.RememberPositionsAsync(
                resultCard.Uid, knownKeys, TagSpecificType.Mifare1024);
            knownSaved = true;
        }

        if (_device.Client is { } client)
        {
            try
            {
                var trailers = IronLogicEnrollment.BuildSlotTrailers(combo, resultCard.Data);
                var slot = _ironLogicTargetSlot;
                await client.WithSlotLockAsync(async () =>
                {
                    await client.SetActiveSlotAsync(slot);
                    foreach (var (block, data) in trailers)
                        await client.Mf1WriteEmuBlockDataAsync(block, data);
                    await client.SetDeviceModeAsync(DeviceMode.Tag);
                    await client.SaveSlotConfigAsync();
                });
            }
            catch { /* Saving slot config to flash is best effort after confirmation. */ }
        }

        await RefreshIronLogicFoldersAsync();

        await InvokeOnUiAsync(() =>
        {
            _ironLogicCardSaved = alreadySaved;
            _ironLogicResultFolder = alreadySaved ? resultCard.Folder : string.Empty;
            IsIronLogicWriteOpen = false;
            IronLogicConfirmedCombo = combo;
            IronLogicResultCard = resultCard;
            IronLogicResultName = string.IsNullOrWhiteSpace(resultCard.Name)
                ? $"IL {Convert.ToHexString(resultCard.Uid)}"
                : resultCard.Name;
            IronLogicKnownKeysSaved = knownSaved;
            this.RaisePropertyChanged(nameof(IronLogicSelectedFolderOption));
            this.RaisePropertyChanged(nameof(IronLogicFolderLabel));
            this.RaisePropertyChanged(nameof(SaveIronLogicCardLabel));
            this.RaisePropertyChanged(nameof(ShowIronLogicFolderPicker));
            IronLogicWriter.Reset(resultCard);
            IronLogicStep = IronLogicStep.Result;
        });
    });

    private async Task RefreshIronLogicFoldersAsync()
    {
        var folders = _ironLogicCards.IsReady
            ? await _ironLogicCards.GetFoldersAsync()
            : Array.Empty<string>();
        await InvokeOnUiAsync(() =>
        {
            IronLogicFolderOptions.Clear();
            foreach (var path in folders)
                IronLogicFolderOptions.Add(new FolderOption(path, FolderPath.Name(path), 0));
            this.RaisePropertyChanged(nameof(HasIronLogicFolders));
        });
    }

    private Task SaveIronLogicCardAsync() => RunAsync(async () =>
    {
        if (!_ironLogicCards.IsReady || IronLogicResultCard is not { } card) return;
        var fallback = $"IL {Convert.ToHexString(card.Uid)}";
        var name = string.IsNullOrWhiteSpace(IronLogicResultName)
            ? await _ironLogicCards.FreeNameAsync(fallback)
            : IronLogicResultName.Trim();
        card.Name = name;
        if (IronLogicNewCard) card.Folder = _ironLogicResultFolder;

        if (!_ironLogicCardSaved)
        {
            await _ironLogicCards.AddAsync(card);
            _ironLogicCardSaved = true;
            var snapshot = card.Clone();
            snapshot.Id = card.Id;
            _ironLogicSourceCard = snapshot;
        }
        else
        {
            await _ironLogicCards.UpdateAsync(card);
            if (!IronLogicNewCard)
            {
                var snapshot = card.Clone();
                snapshot.Id = card.Id;
                _ironLogicSourceCard = snapshot;
            }
        }

        await InvokeOnUiAsync(() =>
        {
            IronLogicResultName = name;
            this.RaisePropertyChanged(nameof(SaveIronLogicCardLabel));
            Notify(string.Format(Strings.IronLogic_CardSaved, name));
        });
    });

    private void StartIronLogicPolling()
    {
        StopIronLogicPolling();
        var cts = _ironLogicPollCts = new CancellationTokenSource();
        _ = PollIronLogicCaptureAsync(cts.Token);
    }

    private void StopIronLogicPolling()
    {
        _ironLogicPollCts?.Cancel();
        _ironLogicPollCts?.Dispose();
        _ironLogicPollCts = null;
    }

    private void StopIronLogicBackgroundWork()
    {
        StopIronLogicPolling();
        _ironLogicAdvanceCts?.Cancel();
        _ironLogicAdvanceCts?.Dispose();
        _ironLogicAdvanceCts = null;
        _ironLogicSawField = false;
        IronLogicFieldActive = false;
    }

    private async Task PollIronLogicCaptureAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && IsIronLogic && IsIronLogicCollect && IsConnected)
            {
                if (IronLogicCapture is { } capture && !capture.IsRefreshing && !capture.IsBusy)
                    await capture.RefreshAsync(ct, activate: true);
                await Task.Delay(500, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void OnIronLogicLanguageChanged() => DispatchOrRun(() =>
    {
        this.RaisePropertyChanged(nameof(IsIronLogicVisible));
        if (!IsIronLogicVisible && IsIronLogic)
        {
            StopIronLogicBackgroundWork();
            IsIronLogicWriteOpen = false;
            IronLogicWriter.CancelWrite();
            Tool = SniffTool.None;
        }
    });

    /// <summary>Confirmed keys deduplicated in display order for export, clipboard, or dictionary saving.</summary>
    private IReadOnlyList<byte[]> IronLogicActionKeys()
    {
        if (IronLogicConfirmedEntries.Count == 0) return Array.Empty<byte[]>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return IronLogicConfirmedEntries
            .Where(e => seen.Add(Convert.ToHexString(e.Key)))
            .Select(e => e.Key)
            .ToArray();
    }

    /// <summary>Confirmed keys, one hex key per line, for the clipboard; null when none are confirmed.</summary>
    public string? IronLogicConfirmedKeysText() =>
        IronLogicActionKeys() is { Count: > 0 } keys ? FormatKeysText(keys) : null;

    private string IronLogicKeysBaseName() =>
        !string.IsNullOrWhiteSpace(IronLogicResultName) ? IronLogicResultName.Trim() : Strings.Tools_IronLogic;

    private void RebuildIronLogicKeysTargets() => RunAsyncOrSyncInTests(RebuildIronLogicKeysTargetsAsync);

    private Task RebuildIronLogicKeysTargetsAsync() => RebuildKeysTargetsCoreAsync(
        IronLogicKeysTargets, nameof(HasIronLogicKeysTargets),
        summary => AddKeysToDictionaryAsync(summary, IronLogicActionKeys()));

    private Task SaveIronLogicKeysToNewDictionaryAsync() =>
        SaveKeysToNewDictionaryCoreAsync(IronLogicActionKeys(), IronLogicKeysBaseName());

    private Task SaveIronLogicKeysToFileAsync()
    {
        var raw = IronLogicKeysBaseName();
        var invalid = Path.GetInvalidFileNameChars();
        var clean = string.Concat(raw.Select(c => invalid.Contains(c) ? '_' : c)).Trim();
        var fileName = (clean.Length > 0 ? clean : "ironlogic-keys") + ".dic";
        return SaveKeysToFileCoreAsync(IronLogicActionKeys(), fileName);
    }

    private void ResetIronLogicOnDisconnect()
    {
        StopIronLogicBackgroundWork();
        IronLogicCapture?.CancelRecovery();
        IronLogicWriter?.CancelWrite();
        RebuildDefaultIronLogicSlots();
    }

    private async Task CleanupIronLogicOnLeaveAsync()
    {
        var wasCollecting = IsIronLogicCollect;
        StopIronLogicBackgroundWork();
        IronLogicCapture?.CancelRecovery();
        IronLogicWriter?.CancelWrite();
        if (wasCollecting && _device.Client is { } client)
        {
            try
            {
                await client.WithSlotLockAsync(async () =>
                {
                    await client.SetActiveSlotAsync(_ironLogicTargetSlot);
                    await client.SetMf1DetectionEnableAsync(false);
                });
            }
            catch { /* Best effort when leaving tools page. */ }
        }
    }
}
