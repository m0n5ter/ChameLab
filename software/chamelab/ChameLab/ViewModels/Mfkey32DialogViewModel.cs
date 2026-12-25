using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

/// <summary>Stage of the modal mfkey32 key recovery wizard.</summary>
public enum Mfkey32WizardStep
{
    SelectSlot,
    CollectNonces,
    ComputeKeys,
    WaitForCard,
}

/// <summary>Live nonce capture count for a single classic block and key type during Step 2.</summary>
public sealed class Mfkey32NonceGroupViewModel
{
    public Mfkey32NonceGroupViewModel(Mfkey32NonceGroup group)
    {
        var keyLetter = group.KeyType == MfKeyType.A ? "A" : "B";
        Label = string.Format(Strings.Mfkey32_SectorBlockKey, group.Sector, group.Block, keyLetter);
        IsReady = group.IsReady;
        CountText = group.IsReady ? $"{group.DistinctCount}" : $"{group.DistinctCount}/2";
    }

    public string Label { get; }
    public bool IsReady { get; }
    public string CountText { get; }
}

/// <summary>Recovered MIFARE Classic key entry shown after Step 3 completes.</summary>
public sealed class Mfkey32RecoveredKeyViewModel
{
    public Mfkey32RecoveredKeyViewModel(int sector, MfKeyType keyType, byte[] keyBytes)
    {
        Sector = sector;
        KeyType = keyType;
        KeyBytes = keyBytes;
        var keyLetter = keyType == MfKeyType.A ? "A" : "B";
        Label = string.Format(Strings.Mfkey32_SectorKey, sector, keyLetter);
        KeyHex = Hex.Spaced(keyBytes);
        CopyLine = $"{Label}: {Convert.ToHexString(keyBytes)}";
    }

    public int Sector { get; }
    public MfKeyType KeyType { get; }
    public byte[] KeyBytes { get; }
    public string Label { get; }
    public string KeyHex { get; }
    public string CopyLine { get; }
}

/// <summary>
/// Modal mfkey32 recovery wizard:
/// 1) Select slot (skipped automatically if the card is already in a slot),
/// 2) Collect nonces,
/// 3) Compute keys,
/// 4) Wait for original card on reader and launch Auto recovery without dictionaries.
/// Can be closed cleanly at any stage with full device state restoration.
/// </summary>
public sealed class Mfkey32DialogViewModel : ViewModelBase
{
    private const string KeepCardSettingKey = "mfkey32KeepCardInSlot";

    private readonly Func<ChameleonClient?> _client;
    private readonly Func<bool> _isConnected;
    private readonly Func<bool> _isHostBusy;
    private readonly Func<IReadOnlyList<SlotInfo>> _getCachedSlots;
    private readonly Action<IReadOnlyList<SlotInfo>> _onSlotsUpdated;
    private readonly DictionaryLibrary _dictionaries;
    private readonly IKeyRecoveryEngine _engine;
    private readonly Func<CardSave, Task> _onStartAuto;
    private readonly Action _onKeysSaved;
    private readonly Action<string> _reportError;
    private readonly TimeSpan _pollInterval;
    private readonly Func<bool> _getKeepCardInSlot;
    private readonly Action<bool> _setKeepCardInSlot;
    private readonly CardLibrary? _library;

    private CardSave? _card;
    private Mfkey32Session? _session;
    private IReadOnlyList<SlotInfo> _slots = [];
    private CancellationTokenSource? _opCts;
    private Task? _activeOpTask;
    private bool _isClosing;
    private bool _keepCardInSlot;

    public Mfkey32DialogViewModel(
        Func<ChameleonClient?> client,
        Func<bool> isConnected,
        Func<bool> isHostBusy,
        Func<IReadOnlyList<SlotInfo>> getCachedSlots,
        Action<IReadOnlyList<SlotInfo>> onSlotsUpdated,
        DictionaryLibrary dictionaries,
        Func<CardSave, Task> onStartAuto,
        Action onKeysSaved,
        Action<string> reportError,
        IKeyRecoveryEngine? engine = null,
        TimeSpan? pollInterval = null,
        Func<bool>? getKeepCardInSlot = null,
        Action<bool>? setKeepCardInSlot = null,
        CardLibrary? library = null)
    {
        _client = client;
        _isConnected = isConnected;
        _isHostBusy = isHostBusy;
        _getCachedSlots = getCachedSlots;
        _onSlotsUpdated = onSlotsUpdated;
        _dictionaries = dictionaries;
        _onStartAuto = onStartAuto;
        _onKeysSaved = onKeysSaved;
        _reportError = reportError;
        _engine = engine ?? AppServices.KeyRecovery;
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(350);
        _getKeepCardInSlot = getKeepCardInSlot ?? (() => AppSettings.GetBool(KeepCardSettingKey, false));
        _setKeepCardInSlot = setKeepCardInSlot ?? (v => AppSettings.Set(KeepCardSettingKey, v));
        _library = library;
        _keepCardInSlot = _getKeepCardInSlot();

        SelectSlotCommand = ReactiveCommand.CreateFromTask<SlotTargetViewModel>(
            SelectSlotAsync,
            this.WhenAnyValue(x => x.CanSelectSlot));
        ComputeKeysCommand = ReactiveCommand.CreateFromTask(
            ComputeKeysAsync,
            this.WhenAnyValue(x => x.CanComputeKeys));
        CollectAgainCommand = ReactiveCommand.CreateFromTask(
            CollectAgainAsync,
            this.WhenAnyValue(x => x.CanCollectAgain));
        CloseCommand = ReactiveCommand.CreateFromTask(CloseAsync);
    }

    public ObservableCollection<SlotTargetViewModel> SlotTargets { get; } = [];
    public ObservableCollection<Mfkey32NonceGroupViewModel> NonceGroups { get; } = [];
    public ObservableCollection<Mfkey32RecoveredKeyViewModel> RecoveredKeys { get; } = [];

    public ICommand SelectSlotCommand { get; }
    public ICommand ComputeKeysCommand { get; }
    public ICommand CollectAgainCommand { get; }
    public ICommand CloseCommand { get; }

    public bool IsOpen
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public Mfkey32WizardStep Step
    {
        get;
        private set
        {
            if (field == value) return;
            field = value;
            this.RaisePropertyChanged();
            RaiseStepProperties();
        }
    }

    public bool IsSelectSlotStep => Step == Mfkey32WizardStep.SelectSlot;
    public bool IsCollectNoncesStep => Step == Mfkey32WizardStep.CollectNonces;
    public bool IsComputeKeysStep => Step == Mfkey32WizardStep.ComputeKeys;
    public bool IsWaitForCardStep => Step == Mfkey32WizardStep.WaitForCard;

    public string StepSubtitle => Step switch
    {
        Mfkey32WizardStep.SelectSlot => Strings.Mfkey32_StepSelectSlot,
        Mfkey32WizardStep.CollectNonces => Strings.Mfkey32_StepCollectNonces,
        Mfkey32WizardStep.ComputeKeys => Strings.Mfkey32_StepComputeKeys,
        Mfkey32WizardStep.WaitForCard => Strings.Mfkey32_StepWaitForCard,
        _ => string.Empty,
    };

    public string CardTitle
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public string CardUidHex
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public string? ErrorText
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    public bool IsLoadingSlots
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanSelectSlot));
            this.RaisePropertyChanged(nameof(ShowSlotBusy));
        }
    }

    public bool IsPreparingSlot
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanSelectSlot));
            this.RaisePropertyChanged(nameof(CanCollectAgain));
            this.RaisePropertyChanged(nameof(ShowSlotBusy));
        }
    }

    public bool ShowSlotBusy => IsLoadingSlots || IsPreparingSlot;

    public string? SlotStatusText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool CanSelectSlot => IsSelectSlotStep && !IsLoadingSlots && !IsPreparingSlot && !_isClosing && _isConnected();

    public bool KeepCardInSlot
    {
        get => _keepCardInSlot;
        set
        {
            if (_keepCardInSlot == value) return;
            _keepCardInSlot = value;
            this.RaisePropertyChanged();
            _setKeepCardInSlot(value);
        }
    }

    public bool SupportsProfileAppend
    {
        get;
        private set
        {
            if (field == value) return;
            field = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(SelectSlotHintText));
        }
    }

    public string SelectSlotHintText => SupportsProfileAppend
        ? Strings.Mfkey32_SelectSlotAppendHint
        : Strings.Cards_TheCardReplacesTheSlotsCurrent;

    public string SelectedSlotText
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public int CapturedCount
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CollectHintText));
        }
    }

    public bool HasNonceGroups => NonceGroups.Count > 0;

    public bool CanComputeKeys
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CollectHintText));
        }
    }

    public string CollectHintText => CanComputeKeys
        ? Strings.Mfkey32_ReadyToCompute
        : CapturedCount > 0
            ? Strings.Mfkey32_NeedTwoAuths
            : Strings.Mfkey32_HoldToReader;

    public bool IsComputing
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseResultProperties();
        }
    }

    public bool NoKeysFound => IsComputeKeysStep && !IsComputing && RecoveredKeys.Count == 0 && !HasError;
    public bool CanCollectAgain => NoKeysFound && !IsPreparingSlot && !_isClosing && _isConnected() && _session is not null;

    public string ResultSummaryText => RecoveredKeys.Count > 0
        ? string.Format(Strings.Mfkey32_RecoveredCount, Loc.Plural(Strings.Plural_Keys, RecoveredKeys.Count))
        : Strings.Tools_NoUniqueKey;

    public string AllRecoveredKeysText => string.Join(Environment.NewLine, RecoveredKeys.Select(k => k.CopyLine));

    /// <summary>
    /// Opens the modal wizard for <paramref name="card"/>. Automatically switches to an existing matching slot
    /// and skips Step 1 if <see cref="Mfkey32Wizard.FindSlot"/> matches a slot.
    /// </summary>
    public Task OpenAsync(CardSave card)
    {
        if (IsOpen || _isClosing) return Task.CompletedTask;

        _card = card;
        _session = null;
        _keepCardInSlot = _getKeepCardInSlot();
        this.RaisePropertyChanged(nameof(KeepCardInSlot));
        var client = _client();
        SupportsProfileAppend = client?.Capabilities?.Contains((ushort)Command.HfSelectProfile) ?? false;
        CardTitle = string.IsNullOrWhiteSpace(card.Name) ? card.Tag.DisplayName() : card.Name;
        CardUidHex = card.UidHex;
        ErrorText = null;
        SlotStatusText = null;
        SelectedSlotText = string.Empty;
        CapturedCount = 0;
        CanComputeKeys = false;
        IsPreparingSlot = false;
        IsComputing = false;
        NonceGroups.Clear();
        this.RaisePropertyChanged(nameof(HasNonceGroups));
        RecoveredKeys.Clear();
        Step = Mfkey32WizardStep.SelectSlot;

        _slots = _getCachedSlots();
        RebuildSlotTargets();
        IsOpen = true;
        RefreshAvailability();

        if (client is null || !_isConnected())
        {
            ErrorText = Strings.Common_ConnectFirst;
            return Task.CompletedTask;
        }

        var cts = new CancellationTokenSource();
        _opCts = cts;
        IsLoadingSlots = true;
        var task = OpenAndAutoSelectCoreAsync(card, client, cts);
        _activeOpTask = task;
        return task;
    }

    /// <summary>Cancels any running step, restores the device state if modified, and closes the dialog.</summary>
    public async Task CloseAsync()
    {
        if (!IsOpen || _isClosing) return;
        _isClosing = true;
        RefreshAvailability();

        try
        {
            await CancelActiveOperationAsync();

            if (_session is not null)
            {
                var shouldRefresh = _session.SlotUploaded || _session.HasPendingAddedCardCleanup;
                var restored = await _session.RestoreAsync(removeAddedCard: true);
                if (!restored && _isConnected())
                    _reportError(Strings.Mfkey32_RestoreFailed);

                if (shouldRefresh && _client() is { } client && _isConnected())
                {
                    try
                    {
                        var updatedSlots = await client.GetAllSlotsAsync();
                        await client.ReadHfProfileSummariesAsync(updatedSlots);
                        _slots = updatedSlots;
                        _onSlotsUpdated(updatedSlots);
                    }
                    catch
                    {
                        // Ignore best-effort slot refresh when closing or disconnecting.
                    }
                }
            }
        }
        finally
        {
            _session = null;
            _card = null;
            IsPreparingSlot = false;
            IsLoadingSlots = false;
            IsComputing = false;
            IsOpen = false;
            _isClosing = false;
            RefreshAvailability();
        }
    }

    /// <summary>Called when the connection drops or host busy state changes while the dialog may be open.</summary>
    public void RefreshAvailability()
    {
        if (!_isConnected() && IsOpen && (IsSelectSlotStep || IsCollectNoncesStep || IsWaitForCardStep))
        {
            _opCts?.Cancel();
            ErrorText ??= Strings.Common_ConnectFirst;
        }

        this.RaisePropertyChanged(nameof(CanSelectSlot));
        this.RaisePropertyChanged(nameof(CanComputeKeys));
        this.RaisePropertyChanged(nameof(CanCollectAgain));
    }

    private async Task OpenAndAutoSelectCoreAsync(CardSave card, ChameleonClient client, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        SlotTargetViewModel? autoTarget = null;
        int? autoProfileIndex = null;
        var completed = false;

        try
        {
            var latest = await client.GetAllSlotsAsync(ct);
            await client.ReadHfProfileSummariesAsync(latest, ct);
            var supportsProfiles = await client.SupportsManualHfProfilesAsync(ct);
            if (!ct.IsCancellationRequested)
            {
                SupportsProfileAppend = supportsProfiles;
                _slots = latest;
                _onSlotsUpdated(latest);
                RebuildSlotTargets();

                var matched = await Mfkey32Session.FindCardInSlotsAsync(client, latest, card, ct);
                if (matched is { } found)
                {
                    autoTarget = SlotTargets.FirstOrDefault(t => t.Index == found.SlotIndex);
                    autoProfileIndex = found.ProfileIndex;
                }

                completed = true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                ErrorText = ex.Message;
        }
        finally
        {
            IsLoadingSlots = false;
        }

        if (completed && autoTarget is not null && !ct.IsCancellationRequested && !_isClosing && IsOpen)
        {
            await PrepareSlotAndStartCollectAsync(autoTarget, card, client, cts, autoProfileIndex);
            return;
        }

        if (ReferenceEquals(_opCts, cts)) _opCts = null;
        _activeOpTask = null;
        cts.Dispose();
    }

    private void RebuildSlotTargets()
    {
        SlotTargets.Clear();
        var sense = _card?.Tag.SenseType() ?? TagSenseType.Hf;
        if (sense == TagSenseType.Undefined) sense = TagSenseType.Hf;
        foreach (var info in _slots)
            SlotTargets.Add(new SlotTargetViewModel(info, sense, _library));
    }

    private async Task SelectSlotAsync(SlotTargetViewModel target)
    {
        if (target is null || _card is not { } card || _isClosing) return;
        var client = _client();
        if (client is null || !_isConnected())
        {
            ErrorText = Strings.Common_ConnectFirst;
            return;
        }

        await CancelActiveOperationAsync();

        var cts = new CancellationTokenSource();
        _opCts = cts;
        var task = PrepareSlotAndStartCollectAsync(target, card, client, cts);
        _activeOpTask = task;
        await task;
    }

    private async Task PrepareSlotAndStartCollectAsync(
        SlotTargetViewModel target,
        CardSave card,
        ChameleonClient client,
        CancellationTokenSource cts,
        int? existingProfileIndex = null)
    {
        var ct = cts.Token;

        ErrorText = null;
        IsPreparingSlot = true;
        SlotStatusText = string.Format(Strings.Mfkey32_PreparingSlot, target.Index);
        SelectedSlotText = string.Format(Strings.Slots_SlotN, target.Index);

        var session = new Mfkey32Session(client, card);
        _session = session;

        var progress = new Progress<MifareProgress>(p =>
        {
            if (ct.IsCancellationRequested) return;
            SlotStatusText = p.Total > 0
                ? $"{string.Format(Strings.Mfkey32_PreparingSlot, target.Index)} ({p.Done}/{p.Total})"
                : string.Format(Strings.Mfkey32_PreparingSlot, target.Index);
        });

        var prepared = false;
        try
        {
            await session.PrepareSlotAsync(
                target.Index,
                _slots,
                progress,
                ct,
                existingProfileIndex: existingProfileIndex,
                keepCardInSlot: KeepCardInSlot);
            prepared = !ct.IsCancellationRequested;
            if (prepared && session.SlotUploaded)
            {
                var updated = await client.GetAllSlotsAsync(ct);
                await client.ReadHfProfileSummariesAsync(updated, ct);
                _slots = updated;
                _onSlotsUpdated(updated);
                RebuildSlotTargets();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_isClosing)
            {
                await session.RestoreAsync(removeAddedCard: true);
                if (ReferenceEquals(_session, session)) _session = null;
            }
        }
        catch (Exception ex)
        {
            await session.RestoreAsync(removeAddedCard: true);
            if (ReferenceEquals(_session, session)) _session = null;
            ErrorText = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_opCts, cts)) _opCts = null;
            _activeOpTask = null;
            cts.Dispose();
            IsPreparingSlot = false;
            SlotStatusText = null;
        }

        if (!prepared || _isClosing || !IsOpen) return;

        UpdateCapturedSummary(session.CapturedLogs);
        Step = Mfkey32WizardStep.CollectNonces;
        StartPolling(session);
    }

    private void StartPolling(Mfkey32Session session)
    {
        var cts = new CancellationTokenSource();
        _opCts = cts;
        _activeOpTask = PollNoncesCoreAsync(session, cts);
    }

    private async Task PollNoncesCoreAsync(Mfkey32Session session, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            while (!ct.IsCancellationRequested && _isConnected())
            {
                if (await session.PollLogsAsync(ct))
                    UpdateCapturedSummary(session.CapturedLogs);

                await Task.Delay(_pollInterval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                ErrorText = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_opCts, cts)) _opCts = null;
            _activeOpTask = null;
            cts.Dispose();
        }
    }

    private async Task ComputeKeysAsync()
    {
        if (_session is not { } session || _card is not { } card || !CanComputeKeys || _isClosing)
            return;

        await CancelActiveOperationAsync();

        ErrorText = null;
        var restored = await session.RestoreAsync();
        if (!restored && _isConnected())
            ErrorText = Strings.Mfkey32_RestoreFailed;

        if (session.SlotUploaded && _client() is { } client && _isConnected())
        {
            try
            {
                var updated = await client.GetAllSlotsAsync();
                _slots = updated;
                _onSlotsUpdated(updated);
            }
            catch
            {
                // Non-fatal: keep cached slots if refresh fails.
            }
        }

        var snapshot = session.CapturedLogs.ToArray();
        RecoveredKeys.Clear();
        Step = Mfkey32WizardStep.ComputeKeys;
        IsComputing = true;

        var cts = new CancellationTokenSource();
        _opCts = cts;
        var task = ComputeKeysBodyAsync(snapshot, card, cts);
        _activeOpTask = task;
        await task;
    }

    private async Task ComputeKeysBodyAsync(IReadOnlyList<DetectionLog> snapshot, CardSave card, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var finished = false;
        try
        {
            await ComputeKeysCoreAsync(snapshot, card, ct);
            finished = !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                ErrorText = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_opCts, cts)) _opCts = null;
            _activeOpTask = null;
            cts.Dispose();
            IsComputing = false;
        }

        if (finished && RecoveredKeys.Count > 0 && !_isClosing && IsOpen)
        {
            if (_session is { HasPendingAddedCardCleanup: true } session)
            {
                await session.CleanupAddedCardAsync();
                if (_client() is { } client && _isConnected())
                {
                    try
                    {
                        var updated = await client.GetAllSlotsAsync();
                        await client.ReadHfProfileSummariesAsync(updated);
                        _slots = updated;
                        _onSlotsUpdated(updated);
                    }
                    catch
                    {
                        // Non-fatal: keep cached slots if refresh fails.
                    }
                }
            }

            Step = Mfkey32WizardStep.WaitForCard;
            StartWaitingForCard(card);
        }
    }

    private async Task ComputeKeysCoreAsync(IReadOnlyList<DetectionLog> snapshot, CardSave card, CancellationToken ct)
    {
        var recovered = await Mfkey32Recovery.RecoverAllAsync(snapshot, _engine, ct);
        ct.ThrowIfCancellationRequested();

        var unique = new Dictionary<(int Sector, MfKeyType KeyType, string Key), Mfkey32RecoveredKeyViewModel>();
        foreach (var (log, keyValue) in recovered)
        {
            var normalized = $"{keyValue:X12}";
            var sector = MifareClassic.SectorOfBlock(log.Block);
            var identity = (sector, log.KeyType, normalized);
            if (unique.ContainsKey(identity)) continue;

            var keyBytes = Convert.FromHexString(normalized);
            if (_dictionaries.IsReady)
                await _dictionaries.KnownKeys.RememberPositionAsync(card.Uid, sector, log.KeyType, keyBytes, card.Tag);
            unique[identity] = new Mfkey32RecoveredKeyViewModel(sector, log.KeyType, keyBytes);
        }

        foreach (var item in unique.Values
                     .OrderBy(k => k.Sector)
                     .ThenBy(k => k.KeyType)
                     .ThenBy(k => k.KeyHex, StringComparer.Ordinal))
        {
            RecoveredKeys.Add(item);
        }

        if (RecoveredKeys.Count > 0)
            _onKeysSaved();

        RaiseResultProperties();
    }

    private void StartWaitingForCard(CardSave card)
    {
        var client = _client();
        if (client is null || !_isConnected())
        {
            ErrorText = Strings.Common_ConnectFirst;
            return;
        }

        var cts = new CancellationTokenSource();
        _opCts = cts;
        _activeOpTask = WaitForCardCoreAsync(card, client, cts);
    }

    private async Task WaitForCardCoreAsync(CardSave card, ChameleonClient client, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var detected = false;
        try
        {
            await client.SetDeviceModeAsync(DeviceMode.Reader, ct);
            await Mfkey32Session.WaitForCardAsync(client, card.Uid, ct, _pollInterval);
            detected = !ct.IsCancellationRequested && !_isClosing && IsOpen && !_isHostBusy();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                ErrorText = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_opCts, cts)) _opCts = null;
            _activeOpTask = null;
            cts.Dispose();
        }

        if (!detected) return;

        await CloseAsync();
        await _onStartAuto(card);
    }

    private async Task CollectAgainAsync()
    {
        if (_session is not { } session || !CanCollectAgain)
            return;

        var cts = new CancellationTokenSource();
        _opCts = cts;
        var task = CollectAgainBodyAsync(session, cts);
        _activeOpTask = task;
        await task;
    }

    private async Task CollectAgainBodyAsync(Mfkey32Session session, CancellationTokenSource cts)
    {
        var ct = cts.Token;

        ErrorText = null;
        IsPreparingSlot = true;

        var resumed = false;
        try
        {
            await session.ResumeEmulationAsync(ct);
            resumed = !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_isClosing)
                await session.RestoreAsync();
        }
        catch (Exception ex)
        {
            await session.RestoreAsync();
            ErrorText = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_opCts, cts)) _opCts = null;
            _activeOpTask = null;
            cts.Dispose();
            IsPreparingSlot = false;
        }

        if (!resumed || _isClosing || !IsOpen) return;

        UpdateCapturedSummary(session.CapturedLogs);
        Step = Mfkey32WizardStep.CollectNonces;
        StartPolling(session);
    }

    private async Task CancelActiveOperationAsync()
    {
        var cts = _opCts;
        var task = _activeOpTask;
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        if (task is not null)
        {
            try { await task; }
            catch (OperationCanceledException) { }
            catch
            {
                // Any non-cancellation exception was already handled by the operation owner.
            }
        }

        _activeOpTask = null;
    }

    private void UpdateCapturedSummary(IReadOnlyList<DetectionLog> logs)
    {
        NonceGroups.Clear();
        foreach (var group in Mfkey32Session.SummarizeLogs(logs))
            NonceGroups.Add(new Mfkey32NonceGroupViewModel(group));
        this.RaisePropertyChanged(nameof(HasNonceGroups));
        // Publish the count only after the corresponding per-block rows are available.
        CapturedCount = logs.Count;
        CanComputeKeys = IsCollectNoncesStep && Mfkey32Session.HasRecoverablePair(logs);
    }

    private void RaiseStepProperties()
    {
        this.RaisePropertyChanged(nameof(IsSelectSlotStep));
        this.RaisePropertyChanged(nameof(IsCollectNoncesStep));
        this.RaisePropertyChanged(nameof(IsComputeKeysStep));
        this.RaisePropertyChanged(nameof(IsWaitForCardStep));
        this.RaisePropertyChanged(nameof(StepSubtitle));
        this.RaisePropertyChanged(nameof(CanSelectSlot));
        this.RaisePropertyChanged(nameof(CanComputeKeys));
        RaiseResultProperties();
    }

    private void RaiseResultProperties()
    {
        this.RaisePropertyChanged(nameof(NoKeysFound));
        this.RaisePropertyChanged(nameof(CanCollectAgain));
        this.RaisePropertyChanged(nameof(ResultSummaryText));
        this.RaisePropertyChanged(nameof(AllRecoveredKeysText));
    }
}
