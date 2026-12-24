using System;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.Transport;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

public enum FirmwareCheckState { None, Checking, UpToDate, Available, Failed }

public enum FirmwareDialog { None, Confirm, Installing, Done, Failed }

/// <summary>
/// Firmware version check against the GitHub releases (on every connect) and the
/// install flow, whose dialog lives in the shell so it survives the device
/// disconnecting while it restarts into the bootloader.
/// </summary>
public sealed class FirmwareUpdateViewModel : ViewModelBase
{
    private static readonly TimeSpan CheckCacheLifetime = TimeSpan.FromMinutes(30);

    private readonly DeviceService _device;
    private readonly FirmwareUpdateService _service;
    private readonly IKeyValueStore _store;
    private readonly Func<Task>? _prepareDeviceForUpdate;
    private readonly WakeLockService _wakeLock;

    private FirmwareCheckState _checkState;
    private FirmwareRelease? _latest;
    private DeviceModel _latestModel;
    private DateTime _checkedAt;

    private FirmwareDialog _dialog;

    // What the dialog installs: a release to download, or a package file picked by the user.
    private FirmwareRelease? _pendingRelease;
    private byte[]? _pendingFile;
    // Kept for Retry: a failed flash leaves the device waiting in its bootloader.
    private DfuPackage? _package;
    private IDfuTarget? _target;
    private DeviceBackup? _pendingRestore;
    private ChameleonClient? _backupFailedClient;
    private TransportKind? _bootloaderKind;
    private bool _packageRejected;
    // How the device was connected when the dialog opened; it is gone while the bootloader runs.
    private bool _overBle;

    public FirmwareUpdateViewModel(
        DeviceService device,
        FirmwareUpdateService service,
        IKeyValueStore? store = null,
        Func<Task>? prepareDeviceForUpdate = null,
        WakeLockService? wakeLock = null)
    {
        _device = device;
        _service = service;
        _store = store ?? AppServices.Store;
        _prepareDeviceForUpdate = prepareDeviceForUpdate;
        _wakeLock = wakeLock ?? service.WakeLock ?? AppServices.WakeLock;
        CheckCommand = ReactiveCommand.CreateFromTask(() => CheckAsync(force: true));
        InstallLatestCommand = ReactiveCommand.Create(ShowInstallLatest);
        InstallFromFileCommand = ReactiveCommand.CreateFromTask(InstallFromFileAsync);
        ConfirmCommand = ReactiveCommand.CreateFromTask(InstallAsync);
        RetryCommand = ReactiveCommand.CreateFromTask(InstallAsync);
        InstallWithoutBackupCommand = ReactiveCommand.CreateFromTask(InstallWithoutBackupAsync);
        InstallUsbBootloaderCommand = ReactiveCommand.CreateFromTask(() => InstallFromFileAsync(TransportKind.Serial));
        InstallBleBootloaderCommand = ReactiveCommand.CreateFromTask(() => InstallFromFileAsync(TransportKind.Ble));
        CloseCommand = ReactiveCommand.Create(Close);
        PickBootloaderCommand = ReactiveCommand.CreateFromTask(PickBootloaderAsync);
    }

    public event Action? DeviceDataRestored;
    public event Action<string>? RestoreFailed;

    public ICommand CheckCommand { get; }
    public ICommand InstallLatestCommand { get; }
    public ICommand InstallFromFileCommand { get; }
    public ICommand ConfirmCommand { get; }
    public ICommand RetryCommand { get; }
    public ICommand InstallWithoutBackupCommand { get; }
    public ICommand InstallUsbBootloaderCommand { get; }
    public ICommand InstallBleBootloaderCommand { get; }
    public ICommand CloseCommand { get; }
    public ICommand PickBootloaderCommand { get; }

    /// <summary>
    /// While waiting for a bootloader the browser lets the app reach only once the user picks it
    /// in the browser's chooser (the first update; the browser remembers the permission).
    /// </summary>
    public bool CanPickBootloader
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>Installing needs the bootloader over USB serial (desktop, Web Serial) or BLE (phones, Web Bluetooth).</summary>
    public bool CanInstall => _service.CanInstall(_device.Candidate?.Kind);
    public bool CanInstallUsbBootloader => _service.CanInstall(TransportKind.Serial);
    public bool CanInstallBleBootloader => _service.CanInstall(TransportKind.Ble);
    public bool CanInstallFromBootloader => CanInstallUsbBootloader || CanInstallBleBootloader;

    public FirmwareCheckState CheckState
    {
        get => _checkState;
        private set
        {
            this.RaiseAndSetIfChanged(ref _checkState, value);
            this.RaisePropertyChanged(nameof(IsUpdateAvailable));
            this.RaisePropertyChanged(nameof(IsChecking));
            this.RaisePropertyChanged(nameof(CanInstallLatest));
        }
    }

    public bool IsChecking => _checkState == FirmwareCheckState.Checking;
    public bool IsUpdateAvailable => _checkState == FirmwareCheckState.Available;
    public bool CanInstallLatest => IsUpdateAvailable && CanInstall && _latest?.PackageUrl is not null;

    public string CheckMessage
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public FirmwareRelease? Latest
    {
        get => _latest;
        private set => this.RaiseAndSetIfChanged(ref _latest, value);
    }

    public string CurrentVersion
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "-";

    public FirmwareDialog Dialog
    {
        get => _dialog;
        private set
        {
            this.RaiseAndSetIfChanged(ref _dialog, value);
            this.RaisePropertyChanged(nameof(IsDialogOpen));
            this.RaisePropertyChanged(nameof(IsConfirming));
            this.RaisePropertyChanged(nameof(IsInstalling));
            this.RaisePropertyChanged(nameof(IsDone));
            this.RaisePropertyChanged(nameof(IsFailed));
            this.RaisePropertyChanged(nameof(CanRetry));
            this.RaisePropertyChanged(nameof(BackupFailed));
            this.RaisePropertyChanged(nameof(ShowBootloaderRetryHint));
        }
    }

    /// <summary>A failed install or post-update restore can be retried; a file that isn't a package can't.</summary>
    public bool CanRetry => !_packageRejected &&
        (_package is not null || _pendingRelease is not null || _pendingFile is not null || _pendingRestore is not null);

    public bool IsDialogOpen => _dialog != FirmwareDialog.None;
    public bool IsConfirming => _dialog == FirmwareDialog.Confirm;
    public bool IsInstalling => _dialog == FirmwareDialog.Installing;
    public bool IsDone => _dialog == FirmwareDialog.Done;
    public bool IsFailed => _dialog == FirmwareDialog.Failed;
    public bool BackupFailed => IsFailed && _backupFailedClient is not null;
    public bool ShowBootloaderRetryHint => CanRetry && _target is not null && !BackupFailed;

    public string InstallTitle
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public string InstallHint => _bootloaderKind is not null ? Strings.Firmware_BootloaderHint : _overBle
        ? Strings.Firmware_HowBle
        : Strings.Firmware_HowUsb;

    public string KeepConnectedHint => _overBle
        ? Strings.Firmware_KeepClose
        : Strings.Firmware_DontUnplug;

    public string StepText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    /// <summary>0..100 while the step reports progress.</summary>
    public double Progress
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool ProgressKnown
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string? Error
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>Called on every connect: restores pending pre-update data if needed, shows version, and checks for a newer release.</summary>
    public async Task OnConnectedAsync()
    {
        if (_device.DeviceInfo is not { } info) return;
        CurrentVersion = info.FullFirmwareVersion;
        this.RaisePropertyChanged(nameof(CanInstall));
        this.RaisePropertyChanged(nameof(CanInstallLatest));
        if (!IsInstalling && _device.Client is { } client)
            await TryRestorePendingBackupAsync(client, info.ChipId);
        await CheckAsync(force: false);
    }

    private async Task TryRestorePendingBackupAsync(ChameleonClient client, string chipId)
    {
        var pending = DeviceBackupService.TryLoadPendingFirmwareBackup(_store, chipId);
        if (pending is null) return;
        try
        {
            await using var awake = await _wakeLock.AcquireAsync();
            await DeviceBackupService.ImportToDeviceAsync(client, pending);
            DeviceBackupService.ClearPendingFirmwareBackup(_store);
            if (ReferenceEquals(_pendingRestore, pending)) _pendingRestore = null;
            DeviceDataRestored?.Invoke();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Auto-restore after firmware update failed", ex);
            RestoreFailed?.Invoke(string.Format(Strings.Firmware_RestoreFailed, ex.Message));
        }
    }

    private async Task CheckAsync(bool force)
    {
        if (_device.DeviceInfo is not { } info || IsChecking) return;
        CheckState = FirmwareCheckState.Checking;
        CheckMessage = Strings.Update_Checking;
        try
        {
            // GitHub allows 60 anonymous API calls an hour; reconnects reuse a recent answer.
            if (force || _latest is null || _latestModel != info.Model || DateTime.UtcNow - _checkedAt > CheckCacheLifetime)
            {
                Latest = await _service.GetLatestAsync(info.Model);
                _latestModel = info.Model;
                _checkedAt = DateTime.UtcNow;
            }

            var current = FirmwareVersion.OfDevice(info.GitVersion, info.FirmwareVersion);
            if (current is { } c && !(_latest!.Version > c))
            {
                CheckState = FirmwareCheckState.UpToDate;
                CheckMessage = string.Format(Strings.Firmware_UpToDate, _latest.Version);
            }
            else
            {
                CheckState = FirmwareCheckState.Available;
                CheckMessage = _latest!.PackageUrl is null
                    ? string.Format(Strings.Firmware_NoPackage, _latest.Version)
                    : CanInstall
                        ? string.Format(Strings.Firmware_Available, _latest.Version)
                        : string.Format(Strings.Firmware_AvailableConnect, _latest.Version);
            }
        }
        catch (Exception ex)
        {
            CheckState = FirmwareCheckState.Failed;
            CheckMessage = string.Format(Strings.Update_CheckFailed, ex.Message);
        }
    }

    private void ShowInstallLatest()
    {
        if (_latest is null) return;
        _pendingRelease = _latest;
        _pendingFile = null;
        _package = null;
        _target = null;
        _pendingRestore = null;
        _backupFailedClient = null;
        _bootloaderKind = null;
        InstallTitle = string.Format(Strings.Firmware_InstallPrompt, _latest.Version);
        SetTransport();
        Error = null;
        Dialog = FirmwareDialog.Confirm;
    }

    private Task InstallFromFileAsync() => InstallFromFileAsync(null);

    private async Task InstallFromFileAsync(TransportKind? bootloaderKind)
    {
        if (bootloaderKind is null && !CanInstall) return;
        PickedFile? picked;
        try { picked = await StorageService.OpenAsync(Strings.Firmware_PackageTitle, "zip"); }
        catch (Exception ex) { Error = ex.Message; Dialog = FirmwareDialog.Failed; return; }
        if (picked is not { } file) return;
        LoadPackageFile(file.Name, file.Data, bootloaderKind);
    }

    internal bool LoadPackageFile(string fileName, byte[] data, TransportKind? bootloaderKind = null)
    {
        _bootloaderKind = bootloaderKind;
        _backupFailedClient = null;
        try { _package = DfuPackage.Parse(data); }
        catch (Exception ex)
        {
            _package = null;
            _pendingRelease = null;
            _pendingFile = null;
            _pendingRestore = null;
            Error = $"{fileName}: {ex.Message}";
            InstallTitle = Strings.Firmware_CantInstallFile;
            Dialog = FirmwareDialog.Failed;
            return false;
        }
        _pendingRelease = null;
        _pendingFile = data;
        _target = null;
        _pendingRestore = null;
        InstallTitle = string.Format(Strings.Firmware_InstallFromPrompt, fileName);
        SetTransport();
        Error = null;
        Dialog = FirmwareDialog.Confirm;
        return true;
    }

    internal Task InstallAsync() => InstallAsync(skipBackup: false);

    internal Task InstallWithoutBackupAsync()
    {
        if (!BackupFailed) return Task.CompletedTask;
        if (ReferenceEquals(_backupFailedClient, _device.Client)) return InstallAsync(skipBackup: true);
        _backupFailedClient = null;
        _target = null;
        Error = Strings.Device_Disconnected;
        this.RaisePropertyChanged(nameof(BackupFailed));
        return Task.CompletedTask;
    }

    private async Task InstallAsync(bool skipBackup)
    {
        _packageRejected = false;
        _backupFailedClient = null;
        Dialog = FirmwareDialog.Installing;
        Error = null;
        var restoreOnly = _package is null && _pendingRelease is null && _pendingFile is null && _pendingRestore is not null;
        var name = _pendingRelease?.Version.ToString() ?? Strings.Firmware_TheFirmware;
        InstallTitle = restoreOnly ? Strings.Firmware_Updated : string.Format(Strings.Firmware_Installing, name);
        try
        {
            await using var awake = await _wakeLock.AcquireAsync();
            if (restoreOnly)
            {
                if (_device.Client is not { } client || !MatchesDevice(_pendingRestore!))
                    throw new InvalidOperationException(Strings.Device_Disconnected);
                SetStep(Strings.Firmware_Restoring);
                await DeviceBackupService.ImportToDeviceAsync(client, _pendingRestore!);
                DeviceBackupService.ClearPendingFirmwareBackup(_store);
                _pendingRestore = null;
                DeviceDataRestored?.Invoke();
                InstallTitle = Strings.Firmware_Updated;
                StepText = _device.DeviceInfo is { } updatedInfo
                    ? string.Format(Strings.Firmware_NowRuns, updatedInfo.ModelName, updatedInfo.FullFirmwareVersion)
                    : Strings.Firmware_Restarted;
                Dialog = FirmwareDialog.Done;
                return;
            }

            if (_package is null)
            {
                SetStep(Strings.Firmware_Downloading, 0);
                var zip = _pendingFile ?? await _service.DownloadAsync(_pendingRelease!,
                    new Progress<double>(f => SetStep(Strings.Firmware_Downloading, f)));
                _package = DfuPackage.Parse(zip);
            }
            // Prepared before the restart, so a retry still knows which bootloader is this device's.
            if (_target is null && _bootloaderKind is null && _device.Client is null)
                throw new InvalidOperationException(Strings.Device_Disconnected);
            _target ??= _bootloaderKind is { } kind ? _service.PrepareBootloader(kind) : _service.PrepareTarget();

            if (!skipBackup && _bootloaderKind is null && _pendingRestore is null && _device.Client is { } connectedClient)
            {
                SetStep(Strings.Firmware_BackingUp);
                try
                {
                    if (_prepareDeviceForUpdate is not null)
                        await _prepareDeviceForUpdate();
                    var backup = await DeviceBackupService.ExportFromDeviceAsync(connectedClient);
                    DeviceBackupService.SavePendingFirmwareBackup(_store, backup);
                    _pendingRestore = backup;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    DiagnosticLog.Record("Pre-update device backup failed", ex);
                    _backupFailedClient = ReferenceEquals(connectedClient, _device.Client) ? connectedClient : null;
                    _target = null;
                    InstallTitle = Strings.Firmware_Failed;
                    Error = _backupFailedClient is null
                        ? $"{Strings.Device_Disconnected}\n{ex.Message}"
                        : string.Format(Strings.Firmware_BackupFailed, ex.Message);
                    Dialog = FirmwareDialog.Failed;
                    return;
                }
            }

            var result = await _service.InstallAsync(_package, _target, new Progress<FirmwareUpdateProgress>(p =>
            {
                switch (p.Step)
                {
                    case FirmwareUpdateStep.Restarting: SetStep(Strings.Firmware_Restarting); break;
                    case FirmwareUpdateStep.WaitingForBootloader:
                        CanPickBootloader = _target is IDfuPickTarget;
                        SetStep(!CanPickBootloader ? Strings.Firmware_WaitingBootloader
                            : _overBle ? Strings.Firmware_PickBootloaderBle : Strings.Firmware_PickBootloaderUsb);
                        break;
                    case FirmwareUpdateStep.Flashing:
                        CanPickBootloader = false;
                        SetStep(string.Format(Strings.Firmware_Flashing, p.Fraction), p.Fraction);
                        break;
                    case FirmwareUpdateStep.Reconnecting:
                        SetStep(_overBle ? Strings.Firmware_WaitingRestartBle : Strings.Firmware_WaitingRestart);
                        break;
                }
            }), bootloaderOnly: _bootloaderKind is not null);

            _package = null;
            _target = null;
            _pendingRelease = null;
            _pendingFile = null;

            if (result == FirmwareInstallResult.Unconfirmed)
            {
                _pendingRestore = null;
                Error = Strings.Dfu_Unconfirmed;
                Dialog = FirmwareDialog.Failed;
                return;
            }

            if (result == FirmwareInstallResult.Reconnected && _device.Client is { } restoredClient)
            {
                var backup = _pendingRestore;
                if (backup is not null)
                {
                    SetStep(Strings.Firmware_Restoring);
                    try
                    {
                        if (!MatchesDevice(backup))
                            throw new InvalidOperationException(Strings.Device_Disconnected);
                        await DeviceBackupService.ImportToDeviceAsync(restoredClient, backup);
                        DeviceBackupService.ClearPendingFirmwareBackup(_store);
                        _pendingRestore = null;
                        DeviceDataRestored?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        DiagnosticLog.Record("Post-update device restore failed", ex);
                        _pendingRestore = backup;
                        InstallTitle = Strings.Firmware_Updated;
                        Error = string.Format(Strings.Firmware_RestoreFailed, ex.Message);
                        Dialog = FirmwareDialog.Failed;
                        return;
                    }
                }
            }

            InstallTitle = Strings.Firmware_Updated;
            StepText = result switch
            {
                FirmwareInstallResult.Reconnected when _device.DeviceInfo is { } info =>
                    string.Format(Strings.Firmware_NowRuns, info.ModelName, info.FullFirmwareVersion),
                FirmwareInstallResult.NotReconnected =>
                    _overBle ? Strings.Firmware_InstalledWakeBle : Strings.Firmware_DidNotReturn,
                FirmwareInstallResult.BootloaderOnly => Strings.Firmware_BootloaderInstalled,
                _ => Strings.Firmware_Restarted,
            };
            Dialog = FirmwareDialog.Done;
        }
        catch (Exception ex)
        {
            CanPickBootloader = false;
            _packageRejected = ex is DfuRejectedException { CanRetry: false } or System.IO.InvalidDataException;
            InstallTitle = restoreOnly ? Strings.Firmware_Updated : Strings.Firmware_Failed;
            Error = restoreOnly ? string.Format(Strings.Firmware_RestoreFailed, ex.Message) : ex.Message;
            Dialog = FirmwareDialog.Failed;
        }
    }

    private bool MatchesDevice(DeviceBackup backup) =>
        string.IsNullOrEmpty(backup.ChipId)
        || string.Equals(backup.ChipId, _device.DeviceInfo?.ChipId, StringComparison.OrdinalIgnoreCase);

    private async Task PickBootloaderAsync()
    {
        if (_target is not IDfuPickTarget target) return;
        // The install keeps polling: the bootloader is opened as soon as it is picked.
        try { await target.PickAsync(default); }
        catch { /* the chooser was dismissed or failed; the button stays for another try */ }
    }

    private void SetTransport()
    {
        _overBle = (_bootloaderKind ?? _device.Candidate?.Kind) == TransportKind.Ble;
        this.RaisePropertyChanged(nameof(InstallHint));
        this.RaisePropertyChanged(nameof(KeepConnectedHint));
    }

    private void SetStep(string text, double? fraction = null)
    {
        StepText = text;
        ProgressKnown = fraction is not null;
        Progress = (fraction ?? 0) * 100;
    }

    private void Close()
    {
        if (IsInstalling) return;
        _backupFailedClient = null;
        if (_package is null && _pendingRelease is null && _pendingFile is null)
            _pendingRestore = null;
        Dialog = FirmwareDialog.None;
    }
}
