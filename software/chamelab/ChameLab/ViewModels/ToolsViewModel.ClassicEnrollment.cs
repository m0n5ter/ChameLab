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

public enum ClassicEnrollmentStep
{
    Setup = 1,
    Collect = 2,
    Emulate = 3,
    Result = 4,
}

/// <summary>One slot tile inside the ClassicEnrollment wizard's slot selector.</summary>
public sealed class ClassicEnrollmentSlotOption : ViewModelBase
{
    public ClassicEnrollmentSlotOption(SlotTargetViewModel slot, ICommand selectCommand)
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
    private DictionaryLibrary _classicEnrollmentDictionaries = null!;
    private CardLibrary _classicEnrollmentCards = null!;
    private CardSave? _classicEnrollmentSourceCard;
    private CardSave? _classicEnrollmentSlotCard;
    private int _classicEnrollmentTargetSlot = 1;
    private CancellationTokenSource? _classicEnrollmentPollCts;
    private CancellationTokenSource? _classicEnrollmentAdvanceCts;
    private bool _classicEnrollmentSawField;
    private bool _classicEnrollmentSwitchingCombo;
    private bool _classicEnrollmentCardSaved;
    private string _classicEnrollmentResultFolder = string.Empty;
    private ClassicEnrollmentStep _classicEnrollmentStep = ClassicEnrollmentStep.Setup;

    private void InitClassicEnrollment(DictionaryLibrary dictionaries, CardLibrary cards, IObservable<bool> idle)
    {
        _classicEnrollmentDictionaries = dictionaries;
        _classicEnrollmentCards = cards;

        ClassicEnrollmentWriter = new MifareWriteViewModel(
            _device,
            dictionaries,
            () => ClassicEnrollmentResultCard,
            work => RunAwakeAsync(work),
            Notify,
            ReportError,
            isConnected: () => IsConnected,
            isHostBusy: () => IsBusy,
            generationSettingKey: "cardsWriteGeneration",
            gen2Block0SettingKey: null,
            defaultWriteGen2Block0: true,
            manageKeySources: true);
        ClassicEnrollmentWriter.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MifareWriteViewModel.IsWriting))
                this.RaisePropertyChanged(nameof(HasActivity));
        };

        ClassicEnrollmentFolderRootOptions = new[] { new FolderOption(string.Empty, Strings.Cards_NoFolder) };
        RebuildDefaultClassicEnrollmentSlots();
        RollClassicEnrollmentUid();

        OpenClassicEnrollmentCommand = ReactiveCommand.Create(() =>
        {
            Tool = SniffTool.ClassicEnrollment;
            if (IsConnected) _ = RefreshClassicEnrollmentSlotsAsync();
        });
        RollClassicEnrollmentUidCommand = ReactiveCommand.Create(RollClassicEnrollmentUid, idle);
        OpenClassicEnrollmentCardPickerCommand = ReactiveCommand.Create(OpenClassicEnrollmentCardPicker, idle);
        CloseClassicEnrollmentCardPickerCommand = ReactiveCommand.Create(CloseClassicEnrollmentCardPicker);
        PrepareClassicEnrollmentSlotCommand = ReactiveCommand.CreateFromTask(PrepareClassicEnrollmentSlotAsync,
            this.WhenAnyValue(
                x => x.IsConnected,
                x => x.IsBusy,
                x => x.ClassicEnrollmentNewCard,
                x => x.ClassicEnrollmentUidError,
                x => x.HasClassicEnrollmentSourceCard,
                x => x.ClassicEnrollmentSelectedSlot,
                (online, busy, isNew, uidErr, hasSource, slot) =>
                    online && !busy && slot is >= 1 and <= 8 && (isNew ? uidErr is null : hasSource)));
        ClassicEnrollmentBackToSetupCommand = ReactiveCommand.CreateFromTask(BackToClassicEnrollmentSetupAsync, idle);
        ProceedToClassicEnrollmentEmulateCommand = ReactiveCommand.CreateFromTask(ProceedToClassicEnrollmentEmulateAsync,
            this.WhenAnyValue(x => x.IsConnected, x => x.IsBusy, x => x.CanProceedToClassicEnrollmentEmulate,
                (online, busy, ready) => online && !busy && ready));
        ClassicEnrollmentPrevCombinationCommand = ReactiveCommand.CreateFromTask(
            () => StepClassicEnrollmentCombinationAsync(-1),
            this.WhenAnyValue(x => x.IsConnected, x => x.IsBusy, x => x.HasMultipleClassicEnrollmentCombinations,
                (online, busy, multi) => online && !busy && multi));
        ClassicEnrollmentNextCombinationCommand = ReactiveCommand.CreateFromTask(
            () => StepClassicEnrollmentCombinationAsync(1),
            this.WhenAnyValue(x => x.IsConnected, x => x.IsBusy, x => x.HasMultipleClassicEnrollmentCombinations,
                (online, busy, multi) => online && !busy && multi));
        ConfirmClassicEnrollmentOpenedCommand = ReactiveCommand.CreateFromTask(ConfirmClassicEnrollmentOpenedAsync,
            this.WhenAnyValue(x => x.IsBusy, x => x.ClassicEnrollmentCurrentCombination,
                (busy, combo) => !busy && combo is not null));
        ToggleClassicEnrollmentWriteCommand = ReactiveCommand.Create(() =>
        {
            IsClassicEnrollmentWriteOpen = !IsClassicEnrollmentWriteOpen;
            if (!IsClassicEnrollmentWriteOpen) ClassicEnrollmentWriter.CancelWrite();
        }, this.WhenAnyValue(x => x.IsBusy, x => x.ClassicEnrollmentResultCard,
            (busy, card) => !busy && card is not null));
        ClassicEnrollmentBackToEmulateCommand = ReactiveCommand.Create(() =>
        {
            IsClassicEnrollmentWriteOpen = false;
            ClassicEnrollmentWriter.CancelWrite();
            ClassicEnrollmentStep = ClassicEnrollmentStep.Emulate;
            if (IsConnected && ClassicEnrollmentCurrentCombination is not null)
                _ = ApplyClassicEnrollmentCombinationAsync(ClassicEnrollmentCombinationIndex);
        }, this.WhenAnyValue(x => x.IsConnected, x => x.IsBusy, x => x.ClassicEnrollmentWriter.IsWriting,
            (online, busy, writing) => online && !busy && !writing));
        SaveClassicEnrollmentCardCommand = ReactiveCommand.CreateFromTask(SaveClassicEnrollmentCardAsync,
            this.WhenAnyValue(x => x.IsBusy, x => x.ClassicEnrollmentResultCard,
                (busy, card) => !busy && card is not null));
        SaveClassicEnrollmentKeysToNewDictionaryCommand = AsyncCommand(SaveClassicEnrollmentKeysToNewDictionaryAsync);
        SaveClassicEnrollmentKeysToFileCommand = ReactiveCommand.CreateFromTask(SaveClassicEnrollmentKeysToFileAsync);
        RestartClassicEnrollmentCommand = ReactiveCommand.Create(() =>
        {
            StopClassicEnrollmentBackgroundWork();
            IsClassicEnrollmentWriteOpen = false;
            ClassicEnrollmentWriter.Reset();
            ClassicEnrollmentConfirmedCombo = null;
            ClassicEnrollmentResultCard = null;
            _classicEnrollmentCardSaved = false;
            _classicEnrollmentResultFolder = string.Empty;
            ClassicEnrollmentCombinations = Array.Empty<ClassicEnrollmentCombination>();
            ClassicEnrollmentCombinationIndex = 0;
            ClassicEnrollmentCapture?.CancelRecovery();
            ClassicEnrollmentCapture = null;
            if (ClassicEnrollmentNewCard) RollClassicEnrollmentUid();
            ClassicEnrollmentStep = ClassicEnrollmentStep.Setup;
            if (IsConnected) _ = RefreshClassicEnrollmentSlotsAsync();
        }, idle);

        _cards.Changed += () => DispatchOrRun(() => _ = OnClassicEnrollmentCardsChangedAsync());
        _cards.StateChanged += () => DispatchOrRun(() => _ = OnClassicEnrollmentCardsStateChangedAsync());
        dictionaries.Changed += () => DispatchOrRun(RebuildClassicEnrollmentKeysTargets);
        dictionaries.StateChanged += () => { if (_classicEnrollmentDictionaries.IsReady) DispatchOrRun(RebuildClassicEnrollmentKeysTargets); };
        LocalizationService.LanguageChanged += OnClassicEnrollmentLanguageChanged;
        _device.DeviceChanged += OnClassicEnrollmentDeviceChanged;
        RebuildClassicEnrollmentKeysTargets();
    }

    public bool IsClassicEnrollmentVisible => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
    public bool IsClassicEnrollment => _tool == SniffTool.ClassicEnrollment;
    public MifareWriteViewModel ClassicEnrollmentWriter { get; private set; } = null!;

    public ClassicEnrollmentStep ClassicEnrollmentStep
    {
        get => _classicEnrollmentStep;
        private set
        {
            if (_classicEnrollmentStep == value) return;
            this.RaiseAndSetIfChanged(ref _classicEnrollmentStep, value);
            this.RaisePropertyChanged(nameof(ClassicEnrollmentStepLabel));
            this.RaisePropertyChanged(nameof(IsClassicEnrollmentSetup));
            this.RaisePropertyChanged(nameof(IsClassicEnrollmentCollect));
            this.RaisePropertyChanged(nameof(IsClassicEnrollmentEmulate));
            this.RaisePropertyChanged(nameof(IsClassicEnrollmentResult));
            this.RaisePropertyChanged(nameof(HasActivity));
        }
    }

    public string ClassicEnrollmentStepLabel => _classicEnrollmentStep switch
    {
        ClassicEnrollmentStep.Setup => Strings.ClassicEnrollment_StepSetup,
        ClassicEnrollmentStep.Collect => Strings.ClassicEnrollment_StepCollect,
        ClassicEnrollmentStep.Emulate => Strings.ClassicEnrollment_StepEmulate,
        _ => Strings.ClassicEnrollment_StepResult,
    };

    public bool IsClassicEnrollmentSetup => _classicEnrollmentStep == ClassicEnrollmentStep.Setup;
    public bool IsClassicEnrollmentCollect => _classicEnrollmentStep == ClassicEnrollmentStep.Collect;
    public bool IsClassicEnrollmentEmulate => _classicEnrollmentStep == ClassicEnrollmentStep.Emulate;
    public bool IsClassicEnrollmentResult => _classicEnrollmentStep == ClassicEnrollmentStep.Result;

    // ---- Step 1: Card & Slot ---------------------------------------------

    public bool ClassicEnrollmentNewCard
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ClassicEnrollmentExistingCardMode));
            this.RaisePropertyChanged(nameof(ClassicEnrollmentUidError));
            this.RaisePropertyChanged(nameof(ShowClassicEnrollmentFolderPicker));
        }
    } = true;

    public bool ClassicEnrollmentExistingCardMode
    {
        get => !ClassicEnrollmentNewCard;
        set => ClassicEnrollmentNewCard = !value;
    }

    public string? ClassicEnrollmentUidHex
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ClassicEnrollmentUidError));
        }
    }

    public string? ClassicEnrollmentUidError =>
        !ClassicEnrollmentNewCard ? null
        : !Hex.TryParse(ClassicEnrollmentUidHex, out var uid) ? Strings.Common_NotHex
        : uid.Length is 4 or 7 ? null
        : Strings.ClassicEnrollment_UidLengthError;

    public bool HasClassicEnrollmentSourceCard => _classicEnrollmentSourceCard is not null;
    public string? ClassicEnrollmentSourceCardName => _classicEnrollmentSourceCard?.Name;
    public string? ClassicEnrollmentSourceCardUid => _classicEnrollmentSourceCard is { } c ? Hex.Spaced(c.Uid) : null;

    public bool IsClassicEnrollmentPicking
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ObservableCollection<CardItemViewModel> ClassicEnrollmentPickerCards { get; } = new();

    public CardItemViewModel? ClassicEnrollmentPickerSelected
    {
        get => null;
        set
        {
            if (value is null || !IsClassicEnrollmentPicking) return;
            _ = PickClassicEnrollmentCardAsync(value);
        }
    }

    public ObservableCollection<ClassicEnrollmentSlotOption> ClassicEnrollmentSlotOptions { get; } = new();

    public int ClassicEnrollmentSelectedSlot
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            UpdateClassicEnrollmentSlotSelection();
        }
    } = 1;

    // ---- Step 2: Nonce Collection ----------------------------------------

    public EmulatorCaptureViewModel? ClassicEnrollmentCapture
    {
        get;
        private set
        {
            if (ReferenceEquals(field, value)) return;
            if (field is not null) field.PropertyChanged -= OnClassicEnrollmentCapturePropertyChanged;
            this.RaiseAndSetIfChanged(ref field, value);
            if (field is not null) field.PropertyChanged += OnClassicEnrollmentCapturePropertyChanged;
            RefreshClassicEnrollmentCollectStats();
        }
    }

    public bool CanProceedToClassicEnrollmentEmulate
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    // ---- Step 3: Combination Emulation -----------------------------------

    public IReadOnlyList<ClassicEnrollmentCombination> ClassicEnrollmentCombinations
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasMultipleClassicEnrollmentCombinations));
            this.RaisePropertyChanged(nameof(ClassicEnrollmentCombinationProgress));
            this.RaisePropertyChanged(nameof(ClassicEnrollmentCurrentCombination));
            this.RaisePropertyChanged(nameof(ClassicEnrollmentCurrentComboEntries));
        }
    } = Array.Empty<ClassicEnrollmentCombination>();

    public int ClassicEnrollmentCombinationIndex
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ClassicEnrollmentCombinationProgress));
            this.RaisePropertyChanged(nameof(ClassicEnrollmentCurrentCombination));
            this.RaisePropertyChanged(nameof(ClassicEnrollmentCurrentComboEntries));
        }
    }

    public bool HasMultipleClassicEnrollmentCombinations => ClassicEnrollmentCombinations.Count > 1;

    public ClassicEnrollmentCombination? ClassicEnrollmentCurrentCombination =>
        ClassicEnrollmentCombinations.Count > 0 && ClassicEnrollmentCombinationIndex >= 0 && ClassicEnrollmentCombinationIndex < ClassicEnrollmentCombinations.Count
            ? ClassicEnrollmentCombinations[ClassicEnrollmentCombinationIndex]
            : null;

    public IReadOnlyList<ClassicEnrollmentKeyEntry> ClassicEnrollmentCurrentComboEntries =>
        ClassicEnrollmentCurrentCombination?.Entries ?? Array.Empty<ClassicEnrollmentKeyEntry>();

    public string ClassicEnrollmentCombinationProgress => ClassicEnrollmentCombinations.Count == 0
        ? string.Empty
        : string.Format(Strings.ClassicEnrollment_CombinationProgress, ClassicEnrollmentCombinationIndex + 1, ClassicEnrollmentCombinations.Count);

    public bool ClassicEnrollmentAutoAdvance
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            if (!value) _classicEnrollmentAdvanceCts?.Cancel();
        }
    } = true;

    public bool ClassicEnrollmentFieldActive
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool ClassicEnrollmentSupportsFieldDetect
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    // ---- Step 4: Confirmed Keys, Card Save & Tag Write -------------------

    public ClassicEnrollmentCombination? ClassicEnrollmentConfirmedCombo
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ClassicEnrollmentConfirmedEntries));
            this.RaisePropertyChanged(nameof(CanSaveClassicEnrollmentKeys));
        }
    }

    public IReadOnlyList<ClassicEnrollmentKeyEntry> ClassicEnrollmentConfirmedEntries =>
        ClassicEnrollmentConfirmedCombo?.Entries ?? Array.Empty<ClassicEnrollmentKeyEntry>();

    public ObservableCollection<KeysTargetViewModel> ClassicEnrollmentKeysTargets { get; } = new();
    public bool HasClassicEnrollmentKeysTargets => ClassicEnrollmentKeysTargets.Count > 0;
    public bool CanSaveClassicEnrollmentKeys => ClassicEnrollmentConfirmedEntries.Count > 0;

    public CardSave? ClassicEnrollmentResultCard
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ClassicEnrollmentResultUid));
            this.RaisePropertyChanged(nameof(SaveClassicEnrollmentCardLabel));
        }
    }

    public string ClassicEnrollmentResultUid => ClassicEnrollmentResultCard is { } c ? Hex.Spaced(c.Uid) : string.Empty;

    public string ClassicEnrollmentResultName
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            if (ClassicEnrollmentResultCard is { } card) card.Name = value;
        }
    } = string.Empty;

    public bool ClassicEnrollmentKnownKeysSaved
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsClassicEnrollmentWriteOpen
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool ShowClassicEnrollmentFolderPicker => ClassicEnrollmentNewCard;
    public IReadOnlyList<FolderOption> ClassicEnrollmentFolderRootOptions { get; private set; } = Array.Empty<FolderOption>();
    public ObservableCollection<FolderOption> ClassicEnrollmentFolderOptions { get; } = new();
    public bool HasClassicEnrollmentFolders => ClassicEnrollmentFolderOptions.Count > 0;

    public FolderOption? ClassicEnrollmentSelectedFolderOption
    {
        get => new(_classicEnrollmentResultFolder, string.Empty);
        set
        {
            if (value is null || _classicEnrollmentResultFolder == value.Path) return;
            _classicEnrollmentResultFolder = value.Path;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(ClassicEnrollmentFolderLabel));
        }
    }

    public string ClassicEnrollmentFolderLabel => _classicEnrollmentResultFolder.Length == 0
        ? Strings.Cards_NoFolder
        : FolderPath.Name(_classicEnrollmentResultFolder);

    public string SaveClassicEnrollmentCardLabel => _classicEnrollmentCardSaved
        ? Strings.ClassicEnrollment_UpdateCard
        : Strings.ClassicEnrollment_SaveNewCard;

    // ---- Commands --------------------------------------------------------

    public ICommand OpenClassicEnrollmentCommand { get; private set; } = null!;
    public ICommand RollClassicEnrollmentUidCommand { get; private set; } = null!;
    public ICommand OpenClassicEnrollmentCardPickerCommand { get; private set; } = null!;
    public ICommand CloseClassicEnrollmentCardPickerCommand { get; private set; } = null!;
    public ICommand PrepareClassicEnrollmentSlotCommand { get; private set; } = null!;
    public ICommand ClassicEnrollmentBackToSetupCommand { get; private set; } = null!;
    public ICommand ProceedToClassicEnrollmentEmulateCommand { get; private set; } = null!;
    public ICommand ClassicEnrollmentPrevCombinationCommand { get; private set; } = null!;
    public ICommand ClassicEnrollmentNextCombinationCommand { get; private set; } = null!;
    public ICommand ConfirmClassicEnrollmentOpenedCommand { get; private set; } = null!;
    public ICommand ToggleClassicEnrollmentWriteCommand { get; private set; } = null!;
    public ICommand ClassicEnrollmentBackToEmulateCommand { get; private set; } = null!;
    public ICommand SaveClassicEnrollmentCardCommand { get; private set; } = null!;
    public ICommand SaveClassicEnrollmentKeysToNewDictionaryCommand { get; private set; } = null!;
    public ICommand SaveClassicEnrollmentKeysToFileCommand { get; private set; } = null!;
    public ICommand RestartClassicEnrollmentCommand { get; private set; } = null!;

    // ---- Implementation --------------------------------------------------

    private bool IsClassicEnrollmentActive =>
        IsClassicEnrollment && (IsClassicEnrollmentCollect || IsClassicEnrollmentEmulate || ClassicEnrollmentWriter.IsWriting);

    private void RollClassicEnrollmentUid() =>
        ClassicEnrollmentUidHex = Hex.Spaced(RandomUid.Generate(TagSpecificType.Mifare1024, 4));

    private void RebuildDefaultClassicEnrollmentSlots()
    {
        var defaults = Enumerable.Range(1, 8)
            .Select(i => new SlotInfo { Index = i })
            .ToArray();
        ApplyClassicEnrollmentSlots(defaults);
    }

    private async Task RefreshClassicEnrollmentSlotsAsync()
    {
        if (_device.Client is not { } client)
        {
            RebuildDefaultClassicEnrollmentSlots();
            return;
        }
        try
        {
            var slots = await client.GetAllSlotsAsync();
            await InvokeOnUiAsync(() => ApplyClassicEnrollmentSlots(slots));
        }
        catch { /* Keep last slot summary if disconnected mid-refresh. */ }
    }

    private void ApplyClassicEnrollmentSlots(IReadOnlyList<SlotInfo> slots)
    {
        var preferred = ClassicEnrollmentSelectedSlot;
        var currentActive = slots.FirstOrDefault(s => s.IsActive)?.Index ?? 0;
        var firstEmpty = slots.FirstOrDefault(s => s.HfType == TagSpecificType.Undefined || !s.HfEnabled)?.Index ?? 0;
        if (preferred is < 1 or > 8)
            preferred = firstEmpty > 0 ? firstEmpty : (currentActive > 0 ? currentActive : 1);

        ClassicEnrollmentSlotOptions.Clear();
        foreach (var info in slots)
        {
            var target = new SlotTargetViewModel(info, TagSenseType.Hf);
            var index = target.Index;
            var option = new ClassicEnrollmentSlotOption(target, ReactiveCommand.Create(() => { ClassicEnrollmentSelectedSlot = index; }));
            option.IsSelected = index == preferred;
            ClassicEnrollmentSlotOptions.Add(option);
        }
        ClassicEnrollmentSelectedSlot = preferred;
    }

    private void UpdateClassicEnrollmentSlotSelection()
    {
        foreach (var option in ClassicEnrollmentSlotOptions)
            option.IsSelected = option.Slot.Index == ClassicEnrollmentSelectedSlot;
    }

    private void OpenClassicEnrollmentCardPicker()
    {
        IsClassicEnrollmentPicking = true;
        _ = RebuildClassicEnrollmentPickerAsync();
    }

    private void CloseClassicEnrollmentCardPicker()
    {
        ClassicEnrollmentPickerCards.Clear();
        IsClassicEnrollmentPicking = false;
    }

    private async Task RebuildClassicEnrollmentPickerAsync()
    {
        ClassicEnrollmentPickerCards.Clear();
        if (!_classicEnrollmentCards.IsReady || !IsClassicEnrollmentPicking) return;
        var summaries = await _classicEnrollmentCards.GetSummariesBySenseAsync(TagSenseType.Hf);
        if (!IsClassicEnrollmentPicking) return;
        foreach (var summary in summaries)
        {
            if (summary.Tag == TagSpecificType.Mifare1024)
                ClassicEnrollmentPickerCards.Add(new CardItemViewModel(summary));
        }
    }

    private async Task PickClassicEnrollmentCardAsync(CardItemViewModel item)
    {
        try
        {
            var loaded = item.LoadedCard ?? (_classicEnrollmentCards.IsReady ? await _classicEnrollmentCards.GetCardAsync(item.Id) : null);
            if (loaded is null || loaded.Tag != TagSpecificType.Mifare1024) return;
            await InvokeOnUiAsync(() =>
            {
                _classicEnrollmentSourceCard = loaded;
                ClassicEnrollmentNewCard = false;
                CloseClassicEnrollmentCardPicker();
                this.RaisePropertyChanged(nameof(HasClassicEnrollmentSourceCard));
                this.RaisePropertyChanged(nameof(ClassicEnrollmentSourceCardName));
                this.RaisePropertyChanged(nameof(ClassicEnrollmentSourceCardUid));
            });
        }
        catch (Exception ex) { ReportError(ex.Message); }
    }

    private async Task OnClassicEnrollmentCardsChangedAsync()
    {
        if (IsClassicEnrollmentPicking) await RebuildClassicEnrollmentPickerAsync();
        if (IsClassicEnrollmentResult) await RefreshClassicEnrollmentFoldersAsync();
    }

    private async Task OnClassicEnrollmentCardsStateChangedAsync()
    {
        if (!_classicEnrollmentCards.IsReady) return;
        if (IsClassicEnrollmentPicking) await RebuildClassicEnrollmentPickerAsync();
        if (IsClassicEnrollmentResult) await RefreshClassicEnrollmentFoldersAsync();
    }

    private Task PrepareClassicEnrollmentSlotAsync() => RunAwakeAsync(async () =>
    {
        if (_device.Client is not { } client) throw new InvalidOperationException(Strings.Common_ConnectFirst);
        var slot = ClassicEnrollmentSelectedSlot;
        byte[] uid;
        byte? sak = null;
        byte[]? atqa = null;
        string cardName;

        if (ClassicEnrollmentNewCard)
        {
            if (!Hex.TryParse(ClassicEnrollmentUidHex, out var parsed) || parsed.Length is not (4 or 7))
                throw new InvalidOperationException(Strings.ClassicEnrollment_UidLengthError);
            uid = parsed;
            cardName = "ClassicEnrollment";
        }
        else
        {
            var source = _classicEnrollmentSourceCard ?? throw new InvalidOperationException(Strings.ClassicEnrollment_ChooseSourceCardFirst);
            uid = source.Uid;
            sak = source.Sak;
            atqa = source.Atqa;
            cardName = source.Name;
        }

        var slotCard = ClassicEnrollmentEnrollment.CreateSlotBlankCard(uid, sak, atqa, name: cardName);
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
            _classicEnrollmentSlotCard = slotCard;
            _classicEnrollmentTargetSlot = slot;
            ClassicEnrollmentCombinations = Array.Empty<ClassicEnrollmentCombination>();
            ClassicEnrollmentCombinationIndex = 0;
            ClassicEnrollmentConfirmedCombo = null;
            ClassicEnrollmentResultCard = null;
            _classicEnrollmentCardSaved = !ClassicEnrollmentNewCard && _classicEnrollmentSourceCard is not null;
            ClassicEnrollmentCapture = new EmulatorCaptureViewModel(
                () => _device.Client, slot, isMifare: true, _classicEnrollmentDictionaries, rememberKnownKeys: false)
            {
                CollectionEnabled = true,
            };
            ClassicEnrollmentStep = ClassicEnrollmentStep.Collect;
            StartClassicEnrollmentPolling();
        });
    });

    private async Task BackToClassicEnrollmentSetupAsync()
    {
        StopClassicEnrollmentBackgroundWork();
        if (_device.Client is { } client)
        {
            try
            {
                await client.WithSlotLockAsync(async () =>
                {
                    await client.SetActiveSlotAsync(_classicEnrollmentTargetSlot);
                    await client.SetMf1DetectionEnableAsync(false);
                });
            }
            catch { /* Best effort when returning to setup. */ }
        }
        ClassicEnrollmentCapture?.CancelRecovery();
        ClassicEnrollmentCapture = null;
        ClassicEnrollmentStep = ClassicEnrollmentStep.Setup;
        if (IsConnected) _ = RefreshClassicEnrollmentSlotsAsync();
    }

    private void OnClassicEnrollmentCapturePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EmulatorCaptureViewModel.RecoveredKeys)
            or nameof(EmulatorCaptureViewModel.HasKeys)
            or nameof(EmulatorCaptureViewModel.IsRecovering)
            or nameof(EmulatorCaptureViewModel.Count))
        {
            RefreshClassicEnrollmentCollectStats();
        }
    }

    private void RefreshClassicEnrollmentCollectStats()
    {
        if (ClassicEnrollmentCapture is not { } capture)
        {
            CanProceedToClassicEnrollmentEmulate = false;
            return;
        }

        var entries = capture.RecoveredKeys
            .Select(k => new ClassicEnrollmentKeyEntry(k.Sector, k.KeyType, k.Key));
        var axes = ClassicEnrollmentEnrollment.BuildAxes(entries);

        CanProceedToClassicEnrollmentEmulate = capture.HasKeys && axes.Count > 0;
    }

    private Task ProceedToClassicEnrollmentEmulateAsync() => RunAwakeAsync(async () =>
    {
        if (_device.Client is not { } client) throw new InvalidOperationException(Strings.Common_ConnectFirst);
        if (ClassicEnrollmentCapture is not { } capture) return;

        StopClassicEnrollmentPolling();
        capture.CancelRecovery();

        var entries = capture.RecoveredKeys
            .Select(k => new ClassicEnrollmentKeyEntry(k.Sector, k.KeyType, k.Key));
        var axes = ClassicEnrollmentEnrollment.BuildAxes(entries);
        var combos = ClassicEnrollmentEnrollment.BuildCombinations(axes);
        if (combos.Count == 0) throw new InvalidOperationException(Strings.ClassicEnrollment_NoKeysCollected);

        var slot = _classicEnrollmentTargetSlot;
        var firstTrailers = ClassicEnrollmentEnrollment.BuildSlotTrailers(combos[0], _classicEnrollmentSlotCard?.Data);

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
            ClassicEnrollmentSupportsFieldDetect = client.Capabilities?.Contains((ushort)Command.DeviceState) == true;
            ClassicEnrollmentFieldActive = _device.LiveState?.FieldActive == true;
            _classicEnrollmentSawField = false;
            ClassicEnrollmentCombinations = combos;
            ClassicEnrollmentCombinationIndex = 0;
            ClassicEnrollmentStep = ClassicEnrollmentStep.Emulate;
        });
    });

    private async Task StepClassicEnrollmentCombinationAsync(int delta)
    {
        if (ClassicEnrollmentCombinations.Count == 0 || !IsClassicEnrollmentEmulate) return;
        _classicEnrollmentAdvanceCts?.Cancel();
        _classicEnrollmentSawField = false;
        var next = (ClassicEnrollmentCombinationIndex + delta) % ClassicEnrollmentCombinations.Count;
        if (next < 0) next += ClassicEnrollmentCombinations.Count;
        await ApplyClassicEnrollmentCombinationAsync(next);
    }

    private async Task ApplyClassicEnrollmentCombinationAsync(int index, CancellationToken ct = default)
    {
        if (_device.Client is not { } client) return;
        if (index < 0 || index >= ClassicEnrollmentCombinations.Count || _classicEnrollmentSwitchingCombo) return;
        _classicEnrollmentSwitchingCombo = true;
        try
        {
            var combo = ClassicEnrollmentCombinations[index];
            var trailers = ClassicEnrollmentEnrollment.BuildSlotTrailers(combo, _classicEnrollmentSlotCard?.Data);
            var slot = _classicEnrollmentTargetSlot;
            await client.WithSlotLockAsync(async () =>
            {
                await client.SetActiveSlotAsync(slot, ct);
                foreach (var (block, data) in trailers)
                    await client.Mf1WriteEmuBlockDataAsync(block, data, ct);
                await client.SetDeviceModeAsync(DeviceMode.Tag, ct);
            }, ct);
            await InvokeOnUiAsync(() =>
            {
                ClassicEnrollmentCombinationIndex = index;
                if (ClassicEnrollmentCombinations.Count > 1 && index == 0)
                    Notify(Strings.ClassicEnrollment_CycledCombinations);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ReportError(ex.Message); }
        finally { _classicEnrollmentSwitchingCombo = false; }
    }

    private void OnClassicEnrollmentDeviceChanged(DeviceState state) => DispatchOrRun(() =>
    {
        if (!IsClassicEnrollment || !IsClassicEnrollmentEmulate) return;
        ClassicEnrollmentFieldActive = state.FieldActive;
        if (state.FieldActive)
        {
            _classicEnrollmentSawField = true;
            _classicEnrollmentAdvanceCts?.Cancel();
            return;
        }

        if (_classicEnrollmentSawField && ClassicEnrollmentAutoAdvance && ClassicEnrollmentCombinations.Count > 1 && !_classicEnrollmentSwitchingCombo)
        {
            _classicEnrollmentSawField = false;
            ScheduleClassicEnrollmentAutoAdvance();
        }
    });

    private void ScheduleClassicEnrollmentAutoAdvance()
    {
        _classicEnrollmentAdvanceCts?.Cancel();
        _classicEnrollmentAdvanceCts?.Dispose();
        var cts = _classicEnrollmentAdvanceCts = new CancellationTokenSource();
        _ = RunAutoAdvanceAfterDelayAsync(cts.Token);
    }

    private async Task RunAutoAdvanceAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(850, ct);
            if (!IsClassicEnrollment || !IsClassicEnrollmentEmulate || !ClassicEnrollmentAutoAdvance || ClassicEnrollmentCombinations.Count <= 1) return;
            await StepClassicEnrollmentCombinationAsync(1);
        }
        catch (OperationCanceledException) { }
    }

    private Task ConfirmClassicEnrollmentOpenedAsync() => RunAwakeAsync(async () =>
    {
        if (ClassicEnrollmentCurrentCombination is not { } combo) return;
        _classicEnrollmentAdvanceCts?.Cancel();
        _classicEnrollmentSawField = false;

        CardSave resultCard;
        bool alreadySaved;
        if (!ClassicEnrollmentNewCard && _classicEnrollmentSourceCard is { } source)
        {
            resultCard = source.Clone();
            resultCard.Id = source.Id;
            alreadySaved = true;
        }
        else
        {
            var baseCard = _classicEnrollmentSlotCard ?? ClassicEnrollmentEnrollment.CreateSlotBlankCard(
                Hex.TryParse(ClassicEnrollmentUidHex, out var u) && u.Length > 0 ? u : RandomUid.Generate(TagSpecificType.Mifare1024, 4));
            resultCard = baseCard.Clone();
            var defaultName = $"IL {Convert.ToHexString(resultCard.Uid)}";
            resultCard.Name = _classicEnrollmentCards.IsReady
                ? await _classicEnrollmentCards.FreeNameAsync(defaultName)
                : defaultName;
            alreadySaved = false;
        }

        var knownKeys = ClassicEnrollmentEnrollment.ApplyWinningKeysToCard(resultCard, combo.Entries);

        var knownSaved = false;
        if (_classicEnrollmentDictionaries.IsReady && knownKeys.Count > 0)
        {
            await _classicEnrollmentDictionaries.KnownKeys.RememberPositionsAsync(
                resultCard.Uid, knownKeys, TagSpecificType.Mifare1024);
            knownSaved = true;
        }

        if (_device.Client is { } client)
        {
            try
            {
                var trailers = ClassicEnrollmentEnrollment.BuildSlotTrailers(combo, resultCard.Data);
                var slot = _classicEnrollmentTargetSlot;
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

        await RefreshClassicEnrollmentFoldersAsync();

        await InvokeOnUiAsync(() =>
        {
            _classicEnrollmentCardSaved = alreadySaved;
            _classicEnrollmentResultFolder = alreadySaved ? resultCard.Folder : string.Empty;
            IsClassicEnrollmentWriteOpen = false;
            ClassicEnrollmentConfirmedCombo = combo;
            ClassicEnrollmentResultCard = resultCard;
            ClassicEnrollmentResultName = string.IsNullOrWhiteSpace(resultCard.Name)
                ? $"IL {Convert.ToHexString(resultCard.Uid)}"
                : resultCard.Name;
            ClassicEnrollmentKnownKeysSaved = knownSaved;
            this.RaisePropertyChanged(nameof(ClassicEnrollmentSelectedFolderOption));
            this.RaisePropertyChanged(nameof(ClassicEnrollmentFolderLabel));
            this.RaisePropertyChanged(nameof(SaveClassicEnrollmentCardLabel));
            this.RaisePropertyChanged(nameof(ShowClassicEnrollmentFolderPicker));
            ClassicEnrollmentWriter.Reset(resultCard);
            ClassicEnrollmentStep = ClassicEnrollmentStep.Result;
        });
    });

    private async Task RefreshClassicEnrollmentFoldersAsync()
    {
        var folders = _classicEnrollmentCards.IsReady
            ? await _classicEnrollmentCards.GetFoldersAsync()
            : Array.Empty<string>();
        await InvokeOnUiAsync(() =>
        {
            ClassicEnrollmentFolderOptions.Clear();
            foreach (var path in folders)
                ClassicEnrollmentFolderOptions.Add(new FolderOption(path, FolderPath.Name(path), 0));
            this.RaisePropertyChanged(nameof(HasClassicEnrollmentFolders));
        });
    }

    private Task SaveClassicEnrollmentCardAsync() => RunAsync(async () =>
    {
        if (!_classicEnrollmentCards.IsReady || ClassicEnrollmentResultCard is not { } card) return;
        var fallback = $"IL {Convert.ToHexString(card.Uid)}";
        var name = string.IsNullOrWhiteSpace(ClassicEnrollmentResultName)
            ? await _classicEnrollmentCards.FreeNameAsync(fallback)
            : ClassicEnrollmentResultName.Trim();
        card.Name = name;
        if (ClassicEnrollmentNewCard) card.Folder = _classicEnrollmentResultFolder;

        if (!_classicEnrollmentCardSaved)
        {
            await _classicEnrollmentCards.AddAsync(card);
            _classicEnrollmentCardSaved = true;
            var snapshot = card.Clone();
            snapshot.Id = card.Id;
            _classicEnrollmentSourceCard = snapshot;
        }
        else
        {
            await _classicEnrollmentCards.UpdateAsync(card);
            if (!ClassicEnrollmentNewCard)
            {
                var snapshot = card.Clone();
                snapshot.Id = card.Id;
                _classicEnrollmentSourceCard = snapshot;
            }
        }

        await InvokeOnUiAsync(() =>
        {
            ClassicEnrollmentResultName = name;
            this.RaisePropertyChanged(nameof(SaveClassicEnrollmentCardLabel));
            Notify(string.Format(Strings.ClassicEnrollment_CardSaved, name));
        });
    });

    private void StartClassicEnrollmentPolling()
    {
        StopClassicEnrollmentPolling();
        var cts = _classicEnrollmentPollCts = new CancellationTokenSource();
        _ = PollClassicEnrollmentCaptureAsync(cts.Token);
    }

    private void StopClassicEnrollmentPolling()
    {
        _classicEnrollmentPollCts?.Cancel();
        _classicEnrollmentPollCts?.Dispose();
        _classicEnrollmentPollCts = null;
    }

    private void StopClassicEnrollmentBackgroundWork()
    {
        StopClassicEnrollmentPolling();
        _classicEnrollmentAdvanceCts?.Cancel();
        _classicEnrollmentAdvanceCts?.Dispose();
        _classicEnrollmentAdvanceCts = null;
        _classicEnrollmentSawField = false;
        ClassicEnrollmentFieldActive = false;
    }

    private async Task PollClassicEnrollmentCaptureAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && IsClassicEnrollment && IsClassicEnrollmentCollect && IsConnected)
            {
                if (ClassicEnrollmentCapture is { } capture && !capture.IsRefreshing && !capture.IsBusy)
                    await capture.RefreshAsync(ct, activate: true);
                await Task.Delay(500, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void OnClassicEnrollmentLanguageChanged() => DispatchOrRun(() =>
    {
        this.RaisePropertyChanged(nameof(IsClassicEnrollmentVisible));
        if (!IsClassicEnrollmentVisible && IsClassicEnrollment)
        {
            StopClassicEnrollmentBackgroundWork();
            IsClassicEnrollmentWriteOpen = false;
            ClassicEnrollmentWriter.CancelWrite();
            Tool = SniffTool.None;
        }
    });

    /// <summary>Confirmed keys deduplicated in display order for export, clipboard, or dictionary saving.</summary>
    private IReadOnlyList<byte[]> ClassicEnrollmentActionKeys()
    {
        if (ClassicEnrollmentConfirmedEntries.Count == 0) return Array.Empty<byte[]>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return ClassicEnrollmentConfirmedEntries
            .Where(e => seen.Add(Convert.ToHexString(e.Key)))
            .Select(e => e.Key)
            .ToArray();
    }

    /// <summary>Confirmed keys, one hex key per line, for the clipboard; null when none are confirmed.</summary>
    public string? ClassicEnrollmentConfirmedKeysText() =>
        ClassicEnrollmentActionKeys() is { Count: > 0 } keys ? FormatKeysText(keys) : null;

    private string ClassicEnrollmentKeysBaseName() =>
        !string.IsNullOrWhiteSpace(ClassicEnrollmentResultName) ? ClassicEnrollmentResultName.Trim() : Strings.Tools_ClassicEnrollment;

    private void RebuildClassicEnrollmentKeysTargets() => RunAsyncOrSyncInTests(RebuildClassicEnrollmentKeysTargetsAsync);

    private Task RebuildClassicEnrollmentKeysTargetsAsync() => RebuildKeysTargetsCoreAsync(
        ClassicEnrollmentKeysTargets, nameof(HasClassicEnrollmentKeysTargets),
        summary => AddKeysToDictionaryAsync(summary, ClassicEnrollmentActionKeys()));

    private Task SaveClassicEnrollmentKeysToNewDictionaryAsync() =>
        SaveKeysToNewDictionaryCoreAsync(ClassicEnrollmentActionKeys(), ClassicEnrollmentKeysBaseName());

    private Task SaveClassicEnrollmentKeysToFileAsync()
    {
        var raw = ClassicEnrollmentKeysBaseName();
        var invalid = Path.GetInvalidFileNameChars();
        var clean = string.Concat(raw.Select(c => invalid.Contains(c) ? '_' : c)).Trim();
        var fileName = (clean.Length > 0 ? clean : "classic-enrollment-keys") + ".dic";
        return SaveKeysToFileCoreAsync(ClassicEnrollmentActionKeys(), fileName);
    }

    private void ResetClassicEnrollmentOnDisconnect()
    {
        StopClassicEnrollmentBackgroundWork();
        ClassicEnrollmentCapture?.CancelRecovery();
        ClassicEnrollmentWriter?.CancelWrite();
        RebuildDefaultClassicEnrollmentSlots();
    }

    private async Task CleanupClassicEnrollmentOnLeaveAsync()
    {
        var wasCollecting = IsClassicEnrollmentCollect;
        StopClassicEnrollmentBackgroundWork();
        ClassicEnrollmentCapture?.CancelRecovery();
        ClassicEnrollmentWriter?.CancelWrite();
        if (wasCollecting && _device.Client is { } client)
        {
            try
            {
                await client.WithSlotLockAsync(async () =>
                {
                    await client.SetActiveSlotAsync(_classicEnrollmentTargetSlot);
                    await client.SetMf1DetectionEnableAsync(false);
                });
            }
            catch { /* Best effort when leaving tools page. */ }
        }
    }
}
