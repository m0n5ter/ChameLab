using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>Device action awaiting confirmation in the shell modal dialog.</summary>
public enum ChameleonDangerAction
{
    None,
    ClearBonds,
    ResetSettings,
    FactoryReset,
    ImportDevice,
}

/// <summary>The connected device: status, active slot, firmware and the settings it keeps.</summary>
public sealed class ChameleonViewModel : PageViewModelBase
{
    private readonly DeviceService _device;
    private readonly CardLibrary _cards;
    private bool _suppressModeWrite;
    private Values _saved;
    private CancellationTokenSource? _batteryRetryCts;
    private CancellationTokenSource? _settingsDebounce;
    private CancellationTokenSource? _brightnessPreviewDebounce;
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private ChameleonClient? _settingsClient;
    private bool _loadingSettings;
    private bool _settingsNeedRetry;
    private int? _lastPreviewedBrightness;
    private bool? _pendingMode;
    private DeviceBackup? _pendingImportBackup;
    private string? _pendingImportFileName;

    public ChameleonViewModel(DeviceService device, CardLibrary cards, FirmwareUpdateViewModel firmware,
        WakeLockService? wakeLock = null) : base(() => Strings.Nav_Chameleon, "dashboard", wakeLock)
    {
        _device = device;
        _cards = cards;
        StorageStats = device.StorageStats;
        device.StorageStatsChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            StorageStats = device.StorageStats);
        _cards.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            foreach (var slot in Slots) slot.OnLibraryChanged();
        });
        Firmware = firmware;
        RefreshCommand = ReactiveCommand.CreateFromTask(OnActivatedAsync);
        PrevSlotCommand = ReactiveCommand.CreateFromTask(() => ChangeSlotAsync(-1));
        NextSlotCommand = ReactiveCommand.CreateFromTask(() => ChangeSlotAsync(+1));
        SelectSlotCommand = ReactiveCommand.CreateFromTask<SlotItemViewModel>(s => ActivateSlotAsync(s.Index));
        EditSlotCommand = ReactiveCommand.CreateFromTask<SlotItemViewModel>(s =>
            EditSlotRequested?.Invoke(s.Index) ?? Task.CompletedTask);
        ScanHfCommand = ReactiveCommand.CreateFromTask(() => RequestScanAsync(CardBand.Hf, false));
        ScanLfCommand = ReactiveCommand.CreateFromTask(() => RequestScanAsync(CardBand.Lf, false));
        OpenHfContinuousScanCommand = ReactiveCommand.CreateFromTask(() => RequestScanAsync(CardBand.Hf, true));
        OpenLfContinuousScanCommand = ReactiveCommand.CreateFromTask(() => RequestScanAsync(CardBand.Lf, true));
        AskResetCommand = ReactiveCommand.Create(() => { PendingDanger = ChameleonDangerAction.ResetSettings; });
        AskClearBondsCommand = ReactiveCommand.Create(() => { PendingDanger = ChameleonDangerAction.ClearBonds; });
        AskFactoryResetCommand = ReactiveCommand.Create(() => { PendingDanger = ChameleonDangerAction.FactoryReset; });
        ExportDeviceCommand = ReactiveCommand.CreateFromTask(ExportDeviceAsync);
        ImportDeviceCommand = ReactiveCommand.CreateFromTask(PickImportDeviceAsync);
        CancelDangerCommand = ReactiveCommand.Create(() => { PendingDanger = ChameleonDangerAction.None; });
        ConfirmDangerCommand = ReactiveCommand.CreateFromTask(ConfirmDangerAsync);

        Firmware.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FirmwareUpdateViewModel.IsUpdateAvailable) && Firmware.IsUpdateAvailable)
                IsDeviceInfoExpanded = true;
        };
        IsDeviceInfoExpanded = Firmware.IsUpdateAvailable;

        // Writing the mode on user toggles only, not when we load the current value.
        this.WhenAnyValue(x => x.ReaderMode)
            .Skip(1)
            .Subscribe(ignored =>
            {
                if (_suppressModeWrite) return;
                _pendingMode = ReaderMode;
                ScheduleSettingsSave();
            });

        _saved = Current;
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AnimationMode) or nameof(LedBrightness) or nameof(SleepTimeout) or nameof(ButtonAShort)
                or nameof(ButtonBShort) or nameof(ButtonALong) or nameof(ButtonBLong)
                or nameof(LongPressThreshold) or nameof(ButtonWakeLock)
                or nameof(BlePairingEnabled) or nameof(BlePin))
            {
                if (e.PropertyName == nameof(BlePin)) this.RaisePropertyChanged(nameof(BlePinError));
                if (!_loadingSettings)
                {
                    if (e.PropertyName == nameof(LedBrightness)) ScheduleBrightnessPreview();
                    ScheduleSettingsSave();
                }
            }
        };

        _device.StateChanged += s => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (s == ConnectionState.Connected) return;
            IsDeviceInfoExpanded = false;
            CancelBatteryRetry();
            Battery = null;
            PendingDanger = ChameleonDangerAction.None;
            SupportsBle = false;
            SupportsLedBrightness = false;
            SupportsSleepTimeout = false;
            SupportsLongPressThreshold = false;
            SupportsButtonWakeLock = false;
            CancelSettingsDebounce();
            _settingsClient = null;
            _settingsNeedRetry = false;
            _lastPreviewedBrightness = null;
            _pendingMode = null;
            // Edits meant for that device are dropped; the next connection loads fresh values.
            BlePin = string.Empty;
            _saved = Current;
        });
    }

    public FirmwareUpdateViewModel Firmware { get; }

    public bool IsDeviceInfoExpanded
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public event Func<int, Task>? EditSlotRequested;
    public event Func<CardBand, bool, Task>? ScanRequested;

    private Task RequestScanAsync(CardBand band, bool continuous) =>
        RunAsync(() => ScanRequested?.Invoke(band, continuous) ?? Task.CompletedTask);

    public ICommand EditSlotCommand { get; }
    public ICommand ScanHfCommand { get; }
    public ICommand ScanLfCommand { get; }
    public ICommand OpenHfContinuousScanCommand { get; }
    public ICommand OpenLfContinuousScanCommand { get; }

    /// <summary>The eight slots as last read from the device (empty until then).</summary>
    public ObservableCollection<SlotItemViewModel> Slots { get; } = [];

    public bool HasSlots => Slots.Count > 0;

    public int ActiveSlot
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            foreach (var slot in Slots) slot.IsActive = slot.Index == value;
            this.RaisePropertyChanged(nameof(ActiveItem));
            this.RaisePropertyChanged(nameof(ActiveHeader));
        }
    } = 1;

    public SlotItemViewModel? ActiveItem => Slots.FirstOrDefault(s => s.Index == ActiveSlot);

    internal void ApplyLiveState(DeviceState state)
    {
        Battery = state.Battery;
        ActiveSlot = state.ActiveSlot;
        if (_pendingMode is null)
        {
            _suppressModeWrite = true;
            ReaderMode = state.Mode == DeviceMode.Reader;
            _suppressModeWrite = false;
        }
    }

    internal void ApplyLiveSlots(IReadOnlyList<SlotInfo> slots) =>
        ApplySlots(slots, _device.LiveState?.ActiveSlot ?? ActiveSlot);

    internal void ClearSlots()
    {
        ApplySlots([], 1);
        Battery = null;
        StorageStats = null;
    }

    private void ApplySlots(IReadOnlyList<SlotInfo> slots, int active)
    {
        if (Slots.Count != slots.Count)
        {
            Slots.Clear();
            foreach (var slot in slots) Slots.Add(new SlotItemViewModel(slot, _cards));
        }
        else
            for (var i = 0; i < slots.Count; i++) Slots[i].Update(slots[i]);
        ActiveSlot = active;
        this.RaisePropertyChanged(nameof(HasSlots));
    }

    public string ActiveHeader => ActiveItem?.Header ?? "-";

    public ICommand PrevSlotCommand { get; }
    public ICommand NextSlotCommand { get; }
    public ICommand SelectSlotCommand { get; }

    // Like the device buttons: step to the next active slot, wrapping around.
    private Task ChangeSlotAsync(int delta)
    {
        for (var step = 1; step < 8; step++)
        {
            var target = ((ActiveSlot - 1 + delta * step + 8 * 8) % 8) + 1;
            if (Slots.FirstOrDefault(s => s.Index == target) is { IsEnabled: true })
                return ActivateSlotAsync(target);
        }
        return Task.CompletedTask;
    }

    private Task ActivateSlotAsync(int target) => RunAsync(async () =>
    {
        var client = _device.Client;
        if (client is null || target == ActiveSlot) return;
        await client.SetActiveSlotAsync(target);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ActiveSlot = target);
        Notify(string.Format(Strings.Chameleon_SlotActive, target));
    });

    public DeviceInfo? Info
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public BatteryInfo? Battery
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public DeviceStorageStats? StorageStats
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    internal async Task RefreshStorageStatsAsync(ChameleonClient client)
    {
        try { await _device.RefreshStorageStatsAsync(client); }
        catch (Exception ex) { DiagnosticLog.Record("Storage statistics unavailable", ex); }
    }

    public bool ReaderMode
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ICommand RefreshCommand { get; }
    public ICommand ExportDeviceCommand { get; }
    public ICommand ImportDeviceCommand { get; }

    public bool CanUseFiles => StorageService.IsAvailable;
    public bool CanSaveFiles => StorageService.CanSave;

    public event Action? DeviceImported;

    public IReadOnlyList<AnimationMode> AnimationModes { get; } =
    [
        AnimationMode.Full, AnimationMode.Minimal, AnimationMode.Symmetric, AnimationMode.None
    ];

    public IReadOnlyList<ButtonPressFunction> ButtonFunctions { get; } =
    [
        ButtonPressFunction.None, ButtonPressFunction.NextSlot, ButtonPressFunction.PrevSlot,
        ButtonPressFunction.Clone, ButtonPressFunction.Battery, ButtonPressFunction.FieldGen
    ];

    public AnimationMode AnimationMode
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = AnimationMode.Full;

    private static int NormalizeLedBrightness(int percent) =>
        Math.Clamp((int)Math.Round(percent / 10.0) * 10, 10, 100);

    public int LedBrightness
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, NormalizeLedBrightness(value));
    } = DeviceBackupService.DefaultLedBrightness;

    public bool SupportsLedBrightness
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public int SleepTimeout
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = DeviceBackupService.DefaultSleepTimeoutSeconds;

    public bool SupportsSleepTimeout
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ButtonPressFunction ButtonAShort
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = ButtonPressFunction.None;

    public ButtonPressFunction ButtonBShort
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = ButtonPressFunction.None;

    public ButtonPressFunction ButtonALong
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = ButtonPressFunction.None;

    public ButtonPressFunction ButtonBLong
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = ButtonPressFunction.None;

    public int LongPressThreshold
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = 500;

    public bool SupportsLongPressThreshold
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool SupportsButtonWakeLock
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool ButtonWakeLock
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool SupportsBle
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool BlePairingEnabled
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string BlePin
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    private static bool IsValidPin(string? pin) => pin is { Length: 6 } && pin.All(char.IsAsciiDigit);

    public string? BlePinError => string.IsNullOrEmpty(BlePin) || IsValidPin(BlePin)
        ? null : Strings.Chameleon_PinLength;

    private bool HasPendingSettings => _settingsNeedRetry || Current != _saved
        || (SupportsLedBrightness && _lastPreviewedBrightness is { } preview && preview != LedBrightness)
        || (SupportsBle && IsValidPin(BlePin)) || _pendingMode is not null;

    // Settings as loaded or last persisted; a complete PIN is saved independently.
    private readonly record struct Values(
        AnimationMode AnimationMode, int LedBrightness, int SleepTimeout,
        ButtonPressFunction ButtonAShort, ButtonPressFunction ButtonBShort,
        ButtonPressFunction ButtonALong, ButtonPressFunction ButtonBLong,
        int LongPressThreshold, bool ButtonWakeLock, bool BlePairingEnabled);

    private Values Current => new(AnimationMode, LedBrightness, SleepTimeout, ButtonAShort, ButtonBShort,
        ButtonALong, ButtonBLong, LongPressThreshold, ButtonWakeLock, BlePairingEnabled);

    public ICommand AskResetCommand { get; }
    public ICommand AskClearBondsCommand { get; }
    public ICommand AskFactoryResetCommand { get; }
    public ICommand CancelDangerCommand { get; }
    public ICommand ConfirmDangerCommand { get; }

    /// <summary>Pending action awaiting user confirmation; <see cref="ChameleonDangerAction.None"/> when closed.</summary>
    public ChameleonDangerAction PendingDanger
    {
        get;
        private set
        {
            if (field == value) return;
            if (value == ChameleonDangerAction.None)
            {
                _pendingImportBackup = null;
                _pendingImportFileName = null;
            }
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(IsConfirmingDanger));
            this.RaisePropertyChanged(nameof(IsDangerActionDestructive));
            this.RaisePropertyChanged(nameof(DangerPrompt));
            this.RaisePropertyChanged(nameof(DangerDetail));
            this.RaisePropertyChanged(nameof(DangerConfirmText));
            this.RaisePropertyChanged(nameof(DangerConfirmIconKey));
        }
    }

    public bool IsConfirmingDanger => PendingDanger != ChameleonDangerAction.None;
    public bool IsDangerActionDestructive => PendingDanger != ChameleonDangerAction.ImportDevice;

    public string DangerPrompt => PendingDanger switch
    {
        ChameleonDangerAction.ClearBonds => Strings.Chameleon_ClearAllBondedBLEDevices,
        ChameleonDangerAction.ResetSettings => Strings.Chameleon_ResetAllSettings,
        ChameleonDangerAction.FactoryReset => Strings.Chameleon_FactoryResetTheChameleon,
        ChameleonDangerAction.ImportDevice => string.Format(Strings.Chameleon_ImportDevicePrompt, _pendingImportFileName ?? string.Empty),
        _ => string.Empty,
    };

    public string DangerDetail => PendingDanger switch
    {
        ChameleonDangerAction.ClearBonds => Strings.Chameleon_PairedPhonesAndTabletsWillHave,
        ChameleonDangerAction.ResetSettings => Strings.Chameleon_CurrentDeviceSettingsWillBeReplaced,
        ChameleonDangerAction.FactoryReset => Strings.Chameleon_AllSlotsNicknamesEmulatorDataAnd,
        ChameleonDangerAction.ImportDevice => Strings.Chameleon_ImportDeviceDetail,
        _ => string.Empty,
    };

    public string DangerConfirmText => PendingDanger switch
    {
        ChameleonDangerAction.ClearBonds => Strings.Chameleon_ClearBonds,
        ChameleonDangerAction.ResetSettings => Strings.Chameleon_ResetSettings,
        ChameleonDangerAction.FactoryReset => Strings.Chameleon_EraseEverything,
        ChameleonDangerAction.ImportDevice => Strings.Chameleon_ImportDeviceAction,
        _ => string.Empty,
    };

    public string DangerConfirmIconKey => PendingDanger switch
    {
        ChameleonDangerAction.ClearBonds => "ble",
        ChameleonDangerAction.ResetSettings => "reset",
        ChameleonDangerAction.ImportDevice => "import",
        _ => "delete",
    };

    /// <summary>Reads the device afresh without overwriting settings waiting to be applied.</summary>
    public override Task OnActivatedAsync() => RunAsync(async () =>
    {
        CancelBatteryRetry();
        var client = _device.Client;
        if (client is null) return;

        await LoadDeviceOverviewAsync(client);

        if (!ReferenceEquals(_settingsClient, client) || !HasPendingSettings) await LoadSettingsAsync(client);
        if (HasPendingSettings) ScheduleSettingsSave();
    });

    private async Task LoadDeviceOverviewAsync(ChameleonClient client)
    {
        var info = await client.GetDeviceInfoAsync();

        var active = 1;
        SlotInfo[] slots = [];
        try
        {
            slots = await client.WithSlotLockAsync(async () =>
            {
                var all = (await client.GetAllSlotsAsync()).ToArray();
                await client.ReadHfProfileSummariesAsync(all);
                await client.ReadLfProfileSummariesAsync(all);
                await client.ReadLfCyclesAsync(all);
                return all;
            });
            active = slots.FirstOrDefault(s => s.IsActive)?.Index ?? 1;
        }
        catch { /* older firmware */ }

        BatteryInfo? bat = null;
        try { bat = await client.GetBatteryInfoAsync(); } catch { /* lite has no gauge */ }
        await RefreshStorageStatsAsync(client);

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_device.Client, client)) return;
            Info = info;
            Battery = bat;
            ApplySlots(slots, active);
            if (_pendingMode is null)
            {
                _suppressModeWrite = true;
                ReaderMode = info.Mode == DeviceMode.Reader;
                _suppressModeWrite = false;
            }
            if (_device.LiveState is { } state) ApplyLiveState(state);
        });

        // Older firmware only measures battery on a 5 s timer (or takes a single unsettled sample at boot),
        // so re-read quietly in the background until settled.
        if (bat is not null)
            ScheduleBatteryRetry(client, settleOnly: bat.Millivolts > 0);
    }

    internal async Task RefreshBatteryAsync()
    {
        var client = _device.Client;
        if (client is null) return;
        try
        {
            var bat = await client.GetBatteryInfoAsync();
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(_device.Client, client) && Battery is null)
                    Battery = bat;
            });
            if (bat.Millivolts == 0)
                ScheduleBatteryRetry(client, settleOnly: false);
        }
        catch { /* lite has no gauge */ }
    }

    public override async Task OnDeactivatedAsync()
    {
        CancelBatteryRetry();
        PendingDanger = ChameleonDangerAction.None;
        CancelSettingsDebounce();
        await WriteSettingsAsync(CancellationToken.None);
        await base.OnDeactivatedAsync();
    }

    private void CancelBatteryRetry()
    {
        var previous = Interlocked.Exchange(ref _batteryRetryCts, null);
        if (previous is null) return;
        try { previous.Cancel(); } catch { /* ignore */ }
        previous.Dispose();
    }

    private void ScheduleBatteryRetry(ChameleonClient client, bool settleOnly)
    {
        CancelBatteryRetry();
        var cts = new CancellationTokenSource();
        _batteryRetryCts = cts;
        _ = RetryBatteryAsync(client, settleOnly, cts.Token);
    }

    private static readonly int[] ZeroBatteryRetryDelaysMs = [0, 1500, 1500, 1500, 1500];
    private static readonly int[] SettledBatteryRetryDelaysMs = [5200];

    private async Task RetryBatteryAsync(ChameleonClient client, bool settleOnly, CancellationToken ct)
    {
        // For 0 mV (pre-v2.4.26-cl), re-check right after settings load and then every 1.5 s up to 6 s;
        // otherwise re-check once after 5.2 s so older firmware / USB charger ramp-up updates cleanly.
        try
        {
            var delays = settleOnly ? SettledBatteryRetryDelaysMs : ZeroBatteryRetryDelaysMs;
            foreach (var delay in delays)
            {
                if (delay > 0) await Task.Delay(delay, ct);
                if (ct.IsCancellationRequested || !ReferenceEquals(_device.Client, client)) return;
                var fresh = await client.GetBatteryInfoAsync(ct);
                if (fresh.Millivolts > 0)
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (!ct.IsCancellationRequested && ReferenceEquals(_device.Client, client) && !Equals(Battery, fresh))
                            Battery = fresh;
                    });
                    return;
                }
            }
        }
        catch { /* disconnected, canceled, or unsupported */ }
    }

    private async Task LoadSettingsAsync(ChameleonClient client)
    {
        await _settingsGate.WaitAsync();
        try { await ReadSettingsAsync(client); }
        finally { _settingsGate.Release(); }
    }

    private static async Task<(T Value, bool Supported)> TryReadSettingAsync<T>(Func<Task<T>> read, T fallback)
    {
        try { return (await read(), true); }
        catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { return (fallback, false); }
    }

    private static async Task WriteSettingIfSupportedAsync(Func<Task> write)
    {
        try { await write(); }
        catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { /* older firmware */ }
    }

    private async Task ReadSettingsAsync(ChameleonClient client)
    {
        var (anim, _) = await TryReadSettingAsync(() => client.GetAnimationModeAsync(), AnimationMode.Full);
        var (ledBrightness, hasLedBrightness) = await TryReadSettingAsync(
            () => client.GetLedBrightnessAsync(), DeviceBackupService.DefaultLedBrightness);
        var (sleep, hasSleepTimeout) = await TryReadSettingAsync(
            () => client.GetSleepTimeoutAsync(), DeviceBackupService.DefaultSleepTimeoutSeconds);
        var (a, _) = await TryReadSettingAsync(
            () => client.GetButtonConfigAsync(ButtonType.A, longPress: false), ButtonPressFunction.NextSlot);
        var (b, _) = await TryReadSettingAsync(
            () => client.GetButtonConfigAsync(ButtonType.B, longPress: false), ButtonPressFunction.PrevSlot);
        var (aLong, _) = await TryReadSettingAsync(
            () => client.GetButtonConfigAsync(ButtonType.A, longPress: true), ButtonPressFunction.Clone);
        var (bLong, _) = await TryReadSettingAsync(
            () => client.GetButtonConfigAsync(ButtonType.B, longPress: true), ButtonPressFunction.Battery);

        var threshold = 500;
        var hasThreshold = false;
        try { threshold = await client.GetLongPressThresholdAsync(); hasThreshold = true; }
        catch { /* older firmware */ }

        var buttonWakeLock = false;
        var hasButtonWakeLock = false;
        try { buttonWakeLock = await client.GetButtonWakeLockAsync(); hasButtonWakeLock = true; }
        catch { /* older firmware */ }

        var blePairing = false;
        var hasBle = false;
        try { blePairing = await client.GetBlePairingEnableAsync(); hasBle = true; }
        catch { /* lite / older firmware has no BLE */ }

        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!ReferenceEquals(_device.Client, client)) return;
            _loadingSettings = true;
            try
            {
                AnimationMode = anim;
                LedBrightness = NormalizeLedBrightness(ledBrightness);
                SupportsLedBrightness = hasLedBrightness;
                SleepTimeout = sleep;
                SupportsSleepTimeout = hasSleepTimeout;
                ButtonAShort = a;
                ButtonBShort = b;
                ButtonALong = aLong;
                ButtonBLong = bLong;
                LongPressThreshold = threshold;
                SupportsLongPressThreshold = hasThreshold;
                ButtonWakeLock = buttonWakeLock;
                SupportsButtonWakeLock = hasButtonWakeLock;
                BlePairingEnabled = blePairing;
                SupportsBle = hasBle;
                BlePin = string.Empty;
                _saved = Current;
                _lastPreviewedBrightness = null;
                _settingsNeedRetry = false;
                _settingsClient = client;
            }
            finally { _loadingSettings = false; }
        });
    }

    private void CancelBrightnessPreviewDebounce()
    {
        var previous = Interlocked.Exchange(ref _brightnessPreviewDebounce, null);
        previous?.Cancel();
        previous?.Dispose();
    }

    private void CancelSettingsDebounce()
    {
        CancelBrightnessPreviewDebounce();
        var previous = Interlocked.Exchange(ref _settingsDebounce, null);
        previous?.Cancel();
        previous?.Dispose();
    }

    private void ScheduleBrightnessPreview()
    {
        CancelBrightnessPreviewDebounce();
        if (_loadingSettings || !SupportsLedBrightness || _settingsClient is null
            || !ReferenceEquals(_device.Client, _settingsClient)) return;
        var cts = new CancellationTokenSource();
        _brightnessPreviewDebounce = cts;
        _ = PreviewBrightnessAsync(cts.Token);
    }

    private async Task PreviewBrightnessAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(80, ct);
            await _settingsGate.WaitAsync(ct);
            var client = _settingsClient;
            try
            {
                if (client is null || client.Connection.IsClosed || !ReferenceEquals(_device.Client, client)
                    || !SupportsLedBrightness) return;
                var brightness = LedBrightness;
                if (_lastPreviewedBrightness == brightness) return;
                await client.Connection.RunExclusiveAsync(
                    () => WriteSettingIfSupportedAsync(() => client.SetLedBrightnessAsync(brightness, ct)), ct);
                _lastPreviewedBrightness = brightness;
            }
            finally { _settingsGate.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch { /* full debounced save will retry and surface any error */ }
    }

    private void ScheduleSettingsSave(TimeSpan? delay = null)
    {
        CancelSettingsDebounce();
        if (_loadingSettings || _settingsClient is null || !ReferenceEquals(_device.Client, _settingsClient)
            || !HasPendingSettings) return;
        var cts = new CancellationTokenSource();
        _settingsDebounce = cts;
        _ = DebounceSettingsAsync(delay ?? TimeSpan.FromMilliseconds(500), cts.Token);
    }

    private async Task DebounceSettingsAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
            await WriteSettingsAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    // Keep the snapshot immutable during I/O; later edits get their own debounced transaction.
    private async Task WriteSettingsAsync(CancellationToken ct)
    {
        await _settingsGate.WaitAsync(ct);
        var client = _settingsClient;
        try
        {
            if (client is null || client.Connection.IsClosed || !ReferenceEquals(_device.Client, client)
                || !HasPendingSettings) return;
            var values = Current;
            var saved = _saved;
            var pin = SupportsBle && IsValidPin(BlePin) ? BlePin : string.Empty;
            var mode = _pendingMode;
            var hasLedBrightness = SupportsLedBrightness;
            var hasSleepTimeout = SupportsSleepTimeout;
            var hasThreshold = SupportsLongPressThreshold;
            var hasButtonWakeLock = SupportsButtonWakeLock;
            var hasBle = SupportsBle;
            var retry = _settingsNeedRetry;
            _settingsNeedRetry = true;
            ClearError();
            await client.Connection.RunExclusiveAsync(async () =>
            {
                if (mode is { } reader) await client.SetDeviceModeAsync(reader ? DeviceMode.Reader : DeviceMode.Tag);
                if (retry || values.AnimationMode != saved.AnimationMode)
                    await WriteSettingIfSupportedAsync(() => client.SetAnimationModeAsync(values.AnimationMode));
                if (hasLedBrightness && (retry || values.LedBrightness != saved.LedBrightness || _lastPreviewedBrightness is not null))
                {
                    if (retry || _lastPreviewedBrightness != values.LedBrightness)
                        await WriteSettingIfSupportedAsync(() => client.SetLedBrightnessAsync(values.LedBrightness));
                    _lastPreviewedBrightness = null;
                }
                if (hasSleepTimeout && (retry || values.SleepTimeout != saved.SleepTimeout))
                    await WriteSettingIfSupportedAsync(() => client.SetSleepTimeoutAsync(values.SleepTimeout));
                if (retry || values.ButtonAShort != saved.ButtonAShort)
                    await WriteSettingIfSupportedAsync(() => client.SetButtonConfigAsync(ButtonType.A, false, values.ButtonAShort));
                if (retry || values.ButtonBShort != saved.ButtonBShort)
                    await WriteSettingIfSupportedAsync(() => client.SetButtonConfigAsync(ButtonType.B, false, values.ButtonBShort));
                if (retry || values.ButtonALong != saved.ButtonALong)
                    await WriteSettingIfSupportedAsync(() => client.SetButtonConfigAsync(ButtonType.A, true, values.ButtonALong));
                if (retry || values.ButtonBLong != saved.ButtonBLong)
                    await WriteSettingIfSupportedAsync(() => client.SetButtonConfigAsync(ButtonType.B, true, values.ButtonBLong));
                if (hasThreshold && (retry || values.LongPressThreshold != saved.LongPressThreshold))
                    await WriteSettingIfSupportedAsync(() => client.SetLongPressThresholdAsync(values.LongPressThreshold));
                if (hasButtonWakeLock && (retry || values.ButtonWakeLock != saved.ButtonWakeLock))
                    await WriteSettingIfSupportedAsync(() => client.SetButtonWakeLockAsync(values.ButtonWakeLock));
                if (hasBle && (retry || values.BlePairingEnabled != saved.BlePairingEnabled))
                    await WriteSettingIfSupportedAsync(() => client.SetBlePairingEnableAsync(values.BlePairingEnabled));
                if (pin.Length > 0) await WriteSettingIfSupportedAsync(() => client.SetBlePairingKeyAsync(pin));
                if (retry || values != saved || pin.Length > 0) await WriteSettingIfSupportedAsync(() => client.SaveSettingsAsync());
            });
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_settingsClient, client) || !ReferenceEquals(_device.Client, client)) return;
                _saved = values;
                _settingsNeedRetry = false;
                if (_pendingMode == mode) _pendingMode = null;
                _loadingSettings = true;
                try { if (pin.Length > 0 && BlePin == pin) BlePin = string.Empty; }
                finally { _loadingSettings = false; }
                // A user can return a field to its old saved value while this write is in flight.
                // That edit may have canceled its debounce, but now differs from the snapshot just sent.
                if (HasPendingSettings) ScheduleSettingsSave();
            });
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_device.Client, client))
            {
                DiagnosticLog.Record("Device settings auto-save failed", ex);
                ReportError(ex.Message);
                if (ex is not (ArgumentException or FormatException)) ScheduleSettingsSave(TimeSpan.FromSeconds(2));
            }
        }
        finally { _settingsGate.Release(); }
    }

    internal async Task FlushPendingAsync()
    {
        CancelSettingsDebounce();
        await WriteSettingsAsync(CancellationToken.None);
    }

    private Task ExportDeviceAsync() => RunAsync(async () =>
    {
        if (_device.Client is null) return;
        var model = Info?.Model == DeviceModel.Lite ? "lite" : "ultra";
        var suggestedName = $"chameleon-{model}-backup-{DateTime.Now:yyyy-MM-dd}.json";
        var saved = await StorageService.SaveAsync(Strings.Chameleon_ExportDeviceTitle, suggestedName, "json", async () =>
        {
            var client = _device.Client ?? throw new InvalidOperationException(Strings.Device_Disconnected);
            await using var awake = await WakeLock.AcquireAsync();
            await FlushPendingAsync();
            var backup = await DeviceBackupService.ExportFromDeviceAsync(client);
            return backup.ToBytes();
        });
        if (saved is not null) Notify(string.Format(Strings.Chameleon_DeviceDataExported, saved));
    });

    private Task PickImportDeviceAsync() => RunAsync(async () =>
    {
        if (_device.Client is null) return;
        var picked = await StorageService.OpenAsync(Strings.Chameleon_ImportDeviceTitle, "json");
        if (picked is not { } file) return;
        var backup = DeviceBackup.FromBytes(file.Data);
        _pendingImportBackup = backup;
        _pendingImportFileName = file.Name;
        PendingDanger = ChameleonDangerAction.ImportDevice;
    });

    private Task ConfirmDangerAsync()
    {
        var action = PendingDanger;
        var importBackup = _pendingImportBackup;
        PendingDanger = ChameleonDangerAction.None;
        return action switch
        {
            ChameleonDangerAction.ClearBonds => ClearBondsAsync(),
            ChameleonDangerAction.ResetSettings => ResetAsync(),
            ChameleonDangerAction.FactoryReset => FactoryResetAsync(),
            ChameleonDangerAction.ImportDevice when importBackup is not null => ImportDeviceAsync(importBackup),
            _ => Task.CompletedTask,
        };
    }

    private Task ImportDeviceAsync(DeviceBackup backup) => RunAwakeAsync(async () =>
    {
        var client = _device.Client;
        if (client is null) return;
        CancelSettingsDebounce();
        await _settingsGate.WaitAsync();
        try
        {
            await DeviceBackupService.ImportToDeviceAsync(client, backup);
            _pendingMode = null;
            await ReadSettingsAsync(client);
        }
        finally { _settingsGate.Release(); }
        await LoadDeviceOverviewAsync(client);
        DeviceImported?.Invoke();
    }, Strings.Chameleon_DeviceDataImported);

    private Task ResetAsync() => RunAsync(async () =>
    {
        var client = _device.Client;
        if (client is null) return;
        CancelSettingsDebounce();
        await _settingsGate.WaitAsync();
        try
        {
            await client.ResetSettingsAsync();
            await ReadSettingsAsync(client);
        }
        finally { _settingsGate.Release(); }
    }, Strings.Chameleon_SettingsReset);

    private Task ClearBondsAsync() => RunAsync(async () =>
    {
        var client = _device.Client;
        if (client is null) return;
        await client.DeleteAllBleBondsAsync();
    }, Strings.Chameleon_BondsCleared);

    private Task FactoryResetAsync() => RunAsync(async () =>
    {
        var client = _device.Client;
        if (client is null) return;
        CancelSettingsDebounce();
        await _settingsGate.WaitAsync();
        try
        {
            await client.WipeFdsAsync();
            // The device drops the link after a factory reset.
            await _device.DisconnectAsync();
        }
        finally { _settingsGate.Release(); }
    }, Strings.Chameleon_FactoryResetDone);
}
