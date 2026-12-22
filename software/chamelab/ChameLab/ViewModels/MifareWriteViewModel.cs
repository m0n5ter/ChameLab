using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

/// <summary>
/// Shared MIFARE Classic magic-card write options, target key recovery, detection, and write execution,
/// used by the Cards write view.
/// </summary>
public sealed class MifareWriteViewModel : ViewModelBase
{
    private const string DefaultAccessConditions = "FF0780";
    private readonly DeviceService _device;
    private readonly DictionaryLibrary _dictionaries;
    private readonly Func<CardSave?> _getCard;
    private readonly Func<IReadOnlyList<byte[]>>? _getSourceKeys;
    private readonly Func<Func<Task>, Task> _runAwake;
    private readonly Action<string> _notify;
    private readonly Action<string> _reportError;
    private readonly Func<bool> _isConnected;
    private readonly Func<bool> _isHostBusy;
    private readonly Func<bool>? _getAssumeDefaultKeys;
    private readonly Func<string?>? _getUnknownKeyWarning;
    private readonly string? _generationSettingKey;
    private readonly string? _gen2Block0SettingKey;
    private readonly string? _useAccessConditionsSettingKey;
    private readonly string? _accessConditionsSettingKey;
    private readonly bool _manageKeySources;
    private readonly List<DumpKeySourceViewModel> _managedKeySources = [];
    private CancellationTokenSource? _writeCts;
    private CancellationTokenSource? _keySourcesCts;
    private TaskCompletionSource<bool>? _block0Confirm;
    private MifareBlock0ValidationResult? _pendingBlock0Validation;
    private MifareWriteSession? _writeSession;
    private bool _writeTargetHadDefaultKeys;
    private bool _assumeDefaultWriteKeys;
    private int _writeVersion;

    public MifareWriteViewModel(
        DeviceService device,
        DictionaryLibrary dictionaries,
        Func<CardSave?> getCard,
        Func<Func<Task>, Task> runAwake,
        Action<string> notify,
        Action<string> reportError,
        Func<IReadOnlyList<SlotInfo>>? slots = null,
        Func<IReadOnlyList<byte[]>>? sourceKeys = null,
        Func<MifareDump, CardSave>? targetCard = null,
        Func<MifareDump, Task<CardSave>>? targetCardAsync = null,
        Func<bool>? isConnected = null,
        Func<bool>? isHostBusy = null,
        Func<bool>? assumeDefaultKeys = null,
        Func<string?>? unknownKeyWarning = null,
        Action? cancelWrite = null,
        string? generationSettingKey = "cardsWriteGeneration",
        string? gen2Block0SettingKey = "cardsWriteGen2Block0",
        string? useAccessConditionsSettingKey = "cardsWriteUseAccessConditions",
        string? accessConditionsSettingKey = "cardsWriteAccessConditions",
        bool defaultWriteGen2Block0 = false,
        bool manageKeySources = true)
    {
        _device = device;
        _dictionaries = dictionaries;
        _getCard = getCard;
        _getSourceKeys = sourceKeys;
        _runAwake = runAwake;
        _notify = notify;
        _reportError = reportError;
        _isConnected = isConnected ?? new Func<bool>(() => _device.State == ConnectionState.Connected);
        _isHostBusy = isHostBusy ?? new Func<bool>(() => false);
        _getAssumeDefaultKeys = assumeDefaultKeys;
        _getUnknownKeyWarning = unknownKeyWarning;
        _generationSettingKey = generationSettingKey;
        _gen2Block0SettingKey = gen2Block0SettingKey;
        _useAccessConditionsSettingKey = useAccessConditionsSettingKey;
        _accessConditionsSettingKey = accessConditionsSettingKey;
        _manageKeySources = manageKeySources;

        SelectedGeneration = generationSettingKey is not null
            && Enum.TryParse<MagicGeneration>(AppSettings.GetString(generationSettingKey), out var savedGen)
                ? savedGen
                : MagicGeneration.Gen2;
        WriteGen2Block0 = ReadBoolSetting(gen2Block0SettingKey, defaultWriteGen2Block0);
        UseWriteAccessConditions = ReadBoolSetting(useAccessConditionsSettingKey, false);
        WriteAccessConditions = accessConditionsSettingKey is not null
            ? AppSettings.GetString(accessConditionsSettingKey) ?? DefaultAccessConditions
            : DefaultAccessConditions;

        WriteRecovery = new MifareKeyRecoveryViewModel(
            () => _device.Client,
            _dictionaries,
            slots ?? (() => []),
            GetSourceWriteKeys,
            work => _runAwake(work),
            cancelWrite: cancelWrite ?? CancelWrite,
            targetCard: targetCard,
            targetCardAsync: targetCardAsync);
        WriteRecovery.SetGeneration(SelectedGeneration);
        WriteRecovery.WhenAnyValue(x => x.AllTargetKeysRecovered, x => x.AllPlannedSectorsWritten,
            (keys, written) => (keys, written)).Subscribe(_ =>
        {
            this.RaisePropertyChanged(nameof(HasRequiredWriteKeys));
            this.RaisePropertyChanged(nameof(WriteKeyHint));
            this.RaisePropertyChanged(nameof(ShowWriteSectors));
        });
        WriteRecovery.WhenAnyValue(x => x.IsDumpRunning).Subscribe(_ =>
        {
            this.RaisePropertyChanged(nameof(CanChangeWriteOptions));
            this.RaisePropertyChanged(nameof(ProgressText));
            this.RaisePropertyChanged(nameof(ShowWriteSectors));
        });
        WriteRecovery.WhenAnyValue(x => x.DumpProgressText).Subscribe(_ =>
            this.RaisePropertyChanged(nameof(ProgressText)));
        WriteRecovery.WhenAnyValue(x => x.Target).Subscribe(_ => RaiseBlock0WarningChanged());

        UseDefaultWriteAccessConditionsCommand = ReactiveCommand.Create(() => { WriteAccessConditions = DefaultAccessConditions; });
        DetectCommand = ReactiveCommand.CreateFromTask(DetectAsync,
            this.WhenAnyValue(x => x.IsConnected, x => x.CanChangeWriteOptions, (online, editable) => online && editable));
        WriteNowCommand = ReactiveCommand.CreateFromTask(WriteNowAsync,
            this.WhenAnyValue(x => x.IsConnected, x => x.IsWriting, x => x.IsWriteSuccessful,
                x => x.HasRequiredWriteKeys, x => x.WriteAccessConditionsError, x => x.WriteRecovery.IsDumpRunning,
                (online, writing, succeeded, keysReady, accessError, recovering) =>
                    online && !writing && !recovering && !_isHostBusy() && !succeeded && keysReady && accessError is null));
        WriteAnotherCommand = ReactiveCommand.CreateFromTask(WriteAnotherAsync,
            this.WhenAnyValue(x => x.IsConnected, x => x.IsWriting, x => x.IsWriteSuccessful, x => x.WriteRecovery.IsDumpRunning,
                (online, writing, succeeded, recovering) => online && !writing && !recovering && !_isHostBusy() && succeeded));
        CancelWriteCommand = ReactiveCommand.Create(CancelWrite,
            this.WhenAnyValue(x => x.IsWriting));
        ConfirmBlock0Command = ReactiveCommand.Create(() => ResolveBlock0Confirm(true));
        CancelBlock0Command = ReactiveCommand.Create(() => ResolveBlock0Confirm(false));

        _device.StateChanged += _ => DispatchOrRun(RaiseHostStateChanged);

        if (_manageKeySources)
        {
            _dictionaries.StateChanged += () => DispatchOrRun(() => _ = RebuildKeySourcesAsync());
            _dictionaries.Changed += () => DispatchOrRun(() => _ = RebuildKeySourcesAsync());
            DispatchOrRun(() => _ = RebuildKeySourcesAsync());
        }
    }

    public MifareKeyRecoveryViewModel WriteRecovery { get; }
    public IReadOnlyList<MagicGeneration> MagicGenerations { get; } =
        [MagicGeneration.Gen1a, MagicGeneration.Gen2, MagicGeneration.Gen3];

    public MagicGeneration SelectedGeneration
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (_generationSettingKey is not null)
                AppSettings.Set(_generationSettingKey, value.ToString());
            this.RaisePropertyChanged();
            InvalidateSession();
            IsWriteSuccessful = false;
            WriteRecovery?.SetGeneration(value);
            this.RaisePropertyChanged(nameof(IsGen2Write));
            this.RaisePropertyChanged(nameof(ShowWriteSectors));
            this.RaisePropertyChanged(nameof(HasRequiredWriteKeys));
            this.RaisePropertyChanged(nameof(WriteKeyHint));
            this.RaisePropertyChanged(nameof(WriteInstructions));
            this.RaisePropertyChanged(nameof(WriteWarning));
            RaiseBlock0WarningChanged();
        }
    }

    public bool IsGen2Write => SelectedGeneration == MagicGeneration.Gen2;

    public bool WriteGen2Block0
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (_gen2Block0SettingKey is not null)
                AppSettings.Set(_gen2Block0SettingKey, value);
            this.RaisePropertyChanged();
            InvalidateSession();
            this.RaisePropertyChanged(nameof(WriteInstructions));
            this.RaisePropertyChanged(nameof(WriteWarning));
            RaiseBlock0WarningChanged();
        }
    }

    public bool UseWriteAccessConditions
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (_useAccessConditionsSettingKey is not null)
                AppSettings.Set(_useAccessConditionsSettingKey, value);
            this.RaisePropertyChanged();
            InvalidateSession();
            this.RaisePropertyChanged(nameof(WriteAccessConditionsError));
        }
    }

    public string WriteAccessConditions
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (_accessConditionsSettingKey is not null)
                AppSettings.Set(_accessConditionsSettingKey, value);
            this.RaisePropertyChanged();
            InvalidateSession();
            this.RaisePropertyChanged(nameof(WriteAccessConditionsError));
        }
    } = DefaultAccessConditions;

    public string? WriteAccessConditionsError =>
        !UseWriteAccessConditions ? null
        : !Hex.TryParse(WriteAccessConditions, out var accessConditions) ? Strings.Common_NotHex
        : MifareClassic.AccessConditionsValid(accessConditions) ? null
        : Strings.Cards_InvalidWriteAccessConditions;

    public bool IsConnected => _isConnected();

    public bool IsWriting
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanChangeWriteOptions));
            this.RaisePropertyChanged(nameof(ShowWriteSectors));
        }
    }

    public bool IsWriteSuccessful
    {
        get;
        internal set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool CanChangeWriteOptions => !IsWriting && !WriteRecovery.IsDumpRunning && !_isHostBusy()
        && _writeSession is null && !IsWriteSuccessful;

    public bool ShowWriteSectors => IsWriting || HasWriteBlocks || SelectedGeneration != MagicGeneration.Gen1a;

    public bool HasRequiredWriteKeys => SelectedGeneration != MagicGeneration.Gen2
        || _assumeDefaultWriteKeys || WriteRecovery.AllTargetKeysRecovered;

    public string? WriteKeyHint => !IsGen2Write || HasRequiredWriteKeys || WriteRecovery.AllPlannedSectorsWritten || IsWriting
        ? null
        : Strings.Cards_RecoverAllKeysHint;

    public string WriteInstructions => SelectedGeneration switch
    {
        MagicGeneration.Gen1a => Strings.Cards_WriteHintGen1a,
        MagicGeneration.Gen3 => Strings.Cards_WriteHintGen3,
        _ => WriteGen2Block0 ? Strings.Cards_WriteHintGen2 : Strings.Cards_WriteHintGen2KeepUid,
    };

    public string? WriteWarning
    {
        get
        {
            var gen2 = !IsGen2Write ? null
                : WriteGen2Block0 ? Strings.Cards_WarnBlock0 : Strings.Cards_WarnAccessBits;
            var unknown = _getUnknownKeyWarning?.Invoke();
            return gen2 is null ? unknown : unknown is null ? gen2 : $"{gen2}\n{unknown}";
        }
    }

    public string? Block0Warning
    {
        get
        {
            var result = ValidateCurrentBlock0();
            return result.HasIssues ? result.FormatSummary() : null;
        }
    }

    public bool HasCriticalBlock0Warning => ValidateCurrentBlock0().HasCritical;

    public bool IsConfirmingBlock0 => _block0Confirm is not null;
    public bool IsBlock0ConfirmDanger => _pendingBlock0Validation?.HasCritical == true;
    public string Block0ConfirmTitle => IsBlock0ConfirmDanger
        ? Strings.Cards_Block0ConfirmDangerTitle
        : Strings.Cards_Block0ConfirmWarningTitle;
    public string? Block0ConfirmMessage => _pendingBlock0Validation?.FormatSummary();

    public IReadOnlyList<MifareBlockState> WriteBlockStates
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasWriteBlocks));
            this.RaisePropertyChanged(nameof(ShowWriteSectors));
        }
    } = [];

    public string WriteUnit => "block";
    public bool HasWriteBlocks => WriteBlockStates.Count > 0;
    public string? WriteProgressText { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? ProgressText => WriteRecovery.IsDumpRunning ? WriteRecovery.DumpProgressText : null;
    internal bool HasSession => _writeSession is not null;

    public ICommand UseDefaultWriteAccessConditionsCommand { get; }
    public ICommand DetectCommand { get; }
    public ICommand WriteNowCommand { get; }
    public ICommand WriteAnotherCommand { get; }
    public ICommand CancelWriteCommand { get; }
    public ICommand ConfirmBlock0Command { get; }
    public ICommand CancelBlock0Command { get; }

    /// <summary>Raises change notifications when external host properties (IsConnected, host busy, card warning) change.</summary>
    public void RaiseHostStateChanged()
    {
        this.RaisePropertyChanged(nameof(IsConnected));
        this.RaisePropertyChanged(nameof(CanChangeWriteOptions));
        this.RaisePropertyChanged(nameof(HasRequiredWriteKeys));
        this.RaisePropertyChanged(nameof(WriteKeyHint));
        this.RaisePropertyChanged(nameof(WriteInstructions));
        this.RaisePropertyChanged(nameof(WriteWarning));
        RaiseBlock0WarningChanged();
        this.RaisePropertyChanged(nameof(ShowWriteSectors));
        WriteRecovery.SetAvailability(IsConnected, _isHostBusy());
    }

    /// <summary>Resets session and sector preview for a newly prepared card.</summary>
    public void Reset(CardSave? previewCard = null)
    {
        CancelWrite();
        _writeVersion++;
        _writeSession = null;
        _writeTargetHadDefaultKeys = false;
        _assumeDefaultWriteKeys = false;
        IsWriteSuccessful = false;
        WriteBlockStates = [];
        WriteProgressText = null;
        WriteRecovery.Reset();
        if (previewCard is { Tag: var tag } && tag.IsMifareClassic())
            WriteRecovery.PreviewWrite(tag, BuildMifareWriteDump(previewCard), SelectedGeneration != MagicGeneration.Gen2 || WriteGen2Block0);
        if (_manageKeySources)
            DispatchOrRun(() => _ = RebuildKeySourcesAsync());
        RaiseHostStateChanged();
    }

    /// <summary>Refreshes known-card and dictionary sources from the library.</summary>
    public void RefreshKeySources()
    {
        if (_manageKeySources)
            DispatchOrRun(() => _ = RebuildKeySourcesAsync());
    }

    /// <summary>Invalidates any buffered resume session when card contents or write options change.</summary>
    public void InvalidateSession() => _writeSession = null;

    /// <summary>Resets session state for writing another tag and returns whether auto-write can start immediately.</summary>
    public bool PrepareWriteAnother()
    {
        var assumeDefault = _writeTargetHadDefaultKeys;
        _writeVersion++;
        _writeSession = null;
        _writeTargetHadDefaultKeys = false;
        IsWriteSuccessful = false;
        _assumeDefaultWriteKeys = assumeDefault;
        WriteBlockStates = [];
        WriteProgressText = null;
        WriteRecovery.Reset();
        if (_getCard() is { Tag: var tag } preview && tag.IsMifareClassic())
            WriteRecovery.PreviewWrite(tag, BuildMifareWriteDump(preview), SelectedGeneration != MagicGeneration.Gen2 || WriteGen2Block0);
        RaiseHostStateChanged();
        return HasRequiredWriteKeys;
    }

    /// <summary>Prepares a fresh write onto another blank target while retaining options.</summary>
    public async Task WriteAnotherAsync()
    {
        if (PrepareWriteAnother() && _getCard() is { } card)
            await _runAwake(() => ExecuteWriteAsync(card));
    }

    public void CancelWrite()
    {
        ResolveBlock0Confirm(false);
        _writeCts?.Cancel();
    }

    private MifareBlock0ValidationResult ValidateCurrentBlock0()
    {
        if (SelectedGeneration == MagicGeneration.Gen2 && !WriteGen2Block0)
            return MifareBlock0ValidationResult.Valid;
        if (WriteRecovery.Target is not { } target || target.Uid.Length is not (4 or 7 or 10))
            return MifareBlock0ValidationResult.Valid;
        try
        {
            if (_getCard() is not { } card || !card.Tag.IsMifareClassic())
                return MifareBlock0ValidationResult.Valid;
            var dump = BuildMifareWriteDump(card);
            if (dump.GetBlock(0) is not { Length: 16 } block0)
                return MifareBlock0ValidationResult.Valid;
            return MifareBlock0Validation.Validate(block0, dump.Uid, target.Uid, target.Atqa, target.Sak);
        }
        catch (FormatException)
        {
            return MifareBlock0ValidationResult.Valid;
        }
    }

    private void RaiseBlock0WarningChanged()
    {
        this.RaisePropertyChanged(nameof(Block0Warning));
        this.RaisePropertyChanged(nameof(HasCriticalBlock0Warning));
    }

    private void RaiseBlock0ConfirmChanged()
    {
        this.RaisePropertyChanged(nameof(IsConfirmingBlock0));
        this.RaisePropertyChanged(nameof(IsBlock0ConfirmDanger));
        this.RaisePropertyChanged(nameof(Block0ConfirmTitle));
        this.RaisePropertyChanged(nameof(Block0ConfirmMessage));
    }

    private async Task<bool> ConfirmBlock0WriteAsync(MifareBlock0ValidationResult validation, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await InvokeOnUiAsync(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }
            _block0Confirm?.TrySetResult(false);
            _block0Confirm = tcs;
            _pendingBlock0Validation = validation;
            RaiseBlock0ConfirmChanged();
        });
        using var reg = ct.Register(() => DispatchOrRun(() => ResolveBlock0Confirm(false, tcs)));
        try
        {
            return await tcs.Task;
        }
        finally
        {
            await InvokeOnUiAsync(() =>
            {
                if (ReferenceEquals(_block0Confirm, tcs))
                {
                    _block0Confirm = null;
                    _pendingBlock0Validation = null;
                    RaiseBlock0ConfirmChanged();
                }
            });
        }
    }

    private void ResolveBlock0Confirm(bool proceed, TaskCompletionSource<bool>? expected = null)
    {
        if (_block0Confirm is not { } tcs) return;
        if (expected is not null && !ReferenceEquals(tcs, expected)) return;
        _block0Confirm = null;
        _pendingBlock0Validation = null;
        RaiseBlock0ConfirmChanged();
        tcs.TrySetResult(proceed);
    }

    /// <summary>Parses optional 3-byte sector trailer access conditions.</summary>
    public bool TryParseAccessConditions(out byte[] bytes)
    {
        if (UseWriteAccessConditions && Hex.TryParse(WriteAccessConditions, out var parsed)
            && MifareClassic.AccessConditionsValid(parsed))
        {
            bytes = parsed;
            return true;
        }
        bytes = [];
        return false;
    }

    /// <summary>Builds a write-ready MIFARE Classic dump with optional override access conditions applied.</summary>
    public MifareDump BuildMifareWriteDump(CardSave card)
    {
        byte[]? accessConditions = TryParseAccessConditions(out var parsed) ? parsed : null;
        return card.ToMifareWriteDump(accessConditions);
    }

    private Task DetectAsync() => _runAwake(async () =>
    {
        if (_device.Client is not { } client) return;
        var gen = await client.DetectMagicAsync();
        await InvokeOnUiAsync(() =>
        {
            if (gen is null)
            {
                _reportError(Strings.Cards_NoCardOnReader);
                return;
            }
            SelectedGeneration = gen.Value;
            _notify(gen.Value switch
            {
                MagicGeneration.Gen1a => Strings.Cards_DetectedGen1a,
                MagicGeneration.Gen3 => Strings.Cards_DetectedGen3,
                _ => Strings.Cards_AssumingGen2,
            });
        });
    });

    private Task WriteNowAsync()
    {
        if (_getCard() is not { } card) return Task.CompletedTask;
        return _runAwake(() => ExecuteWriteAsync(card));
    }

    /// <summary>
    /// Executes or resumes writing <paramref name="card"/> onto a physical magic MIFARE Classic tag.
    /// </summary>
    public async Task<bool> ExecuteWriteAsync(
        CardSave card,
        Action<MifareBlockProgress>? externalBlockProgress = null,
        Action<string?>? externalProgressText = null,
        Action<bool>? externalWritingChanged = null)
    {
        if (_device.Client is not { } client) return false;
        if (!HasRequiredWriteKeys)
        {
            _reportError(Strings.Cards_RecoverGen2KeysFirst);
            return false;
        }

        var version = _writeVersion;
        var resume = _writeSession is not null;
        if (!resume)
            _writeTargetHadDefaultKeys = (_getAssumeDefaultKeys?.Invoke() ?? false) || HasOnlyDefaultKeys(WriteRecovery.Target);
        var session = _writeSession ??= new MifareWriteSession(
            BuildMifareWriteDump(card), SelectedGeneration, WriteGen2Block0, WriteRecovery.Target);
        var succeeded = false;
        using var cts = new CancellationTokenSource();
        _writeCts = cts;
        var clock = Stopwatch.StartNew();
        long lastProgress = -200;

        var progress = new PostedProgress<MifareProgress>(p =>
        {
            if (version != _writeVersion) return;
            var now = clock.ElapsedMilliseconds;
            if (now - lastProgress < 100 && p.Done < p.Total) return;
            lastProgress = now;
            WriteRecovery.ReportWriteCount(p);
            var text = p.Total > 0 ? $"{WriteUnit} {p.Done}/{p.Total}" : null;
            WriteProgressText = text;
            externalProgressText?.Invoke(text);
        });
        var blockProgress = new PostedProgress<MifareBlockProgress>(p =>
        {
            if (version != _writeVersion) return;
            OnWriteBlocks(p);
            externalBlockProgress?.Invoke(p);
        });
        var keyProgress = new PostedProgress<MifareKeyProgress>(p =>
        {
            if (version == _writeVersion) WriteRecovery.ApplyKey(p);
        });

        var writeKeys = (_getAssumeDefaultKeys?.Invoke() ?? false)
            ? []
            : await BuildCombinedWriteKeysAsync(card, session, cts.Token);

        await InvokeOnUiAsync(() =>
        {
            IsWriting = true;
            externalWritingChanged?.Invoke(true);
            IsWriteSuccessful = false;
            if (!resume) WriteBlockStates = [];
            var writeBlock0 = SelectedGeneration != MagicGeneration.Gen2 || WriteGen2Block0;
            WriteRecovery.PrepareWrite(card.Tag, session.Source, writeBlock0, resume);
            var initial = resume ? Strings.Common_CheckingTargetUid : Strings.Common_Starting;
            WriteProgressText = initial;
            externalProgressText?.Invoke(initial);
        });

        var block0Declined = false;
        try
        {
            var failed = await client.WriteMifareDumpToCardAsync(
                session.Source, writeKeys, SelectedGeneration, progress, cts.Token,
                blockProgress, keyProgress, session.TargetKeys, WriteGen2Block0, session,
                confirmBlock0: async (validation, token) =>
                {
                    var confirmed = await ConfirmBlock0WriteAsync(validation, token);
                    if (!confirmed) block0Declined = true;
                    return confirmed;
                });
            succeeded = failed.Count == 0;
            var cardName = string.IsNullOrWhiteSpace(card.Name) ? Strings.Common_Untitled : card.Name;
            if (succeeded)
            {
                ScanFeedback.Found();
                _notify(string.Format(Strings.Cards_WroteCard, cardName));
            }
            else
            {
                ScanFeedback.Missed();
                _reportError(Loc.Plural(Strings.Plural_WriteFailedBlocks,
                    failed.Count, cardName, string.Join(", ", failed)));
            }
        }
        catch (OperationCanceledException) when (block0Declined && !cts.IsCancellationRequested)
        {
            // User declined the block 0 mismatch warning before any block was written.
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            _notify(Strings.Cards_WriteStoppedResume);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException) ScanFeedback.Missed();
            _reportError(ex.Message);
        }
        finally
        {
            _writeCts = null;
            if (!cts.IsCancellationRequested && _dictionaries.IsReady)
            {
                try
                {
                    if (session.TargetKeys is { } targetKeys && !HasOnlyDefaultKeys(targetKeys))
                        await _dictionaries.KnownKeys.RememberAsync(targetKeys);
                }
                catch (Exception ex)
                {
                    _reportError(string.Format(Strings.Cards_CouldNotSaveKnownKeys, ex.Message));
                }
            }

            if (succeeded || (block0Declined && !session.Started))
                _writeSession = null;

            await InvokeOnUiAsync(() =>
            {
                IsWriting = false;
                externalWritingChanged?.Invoke(false);
                WriteBlockStates = WithBlocks(WriteBlockStates, 0, WriteBlockStates.Count,
                    MifareBlockState.Pending, onlyFrom: MifareBlockState.Reading);
                WriteProgressText = null;
                externalProgressText?.Invoke(null);
                WriteRecovery.FinishWrite(session);
                IsWriteSuccessful = succeeded;
                RaiseHostStateChanged();
            });
        }

        return succeeded;
    }

    private void OnWriteBlocks(MifareBlockProgress p)
    {
        WriteRecovery.ApplyWriteProgress(p);
        if (p is { State: MifareBlockState.Pending, First: 0 })
        {
            WriteBlockStates = new MifareBlockState[p.Count];
            return;
        }
        WriteBlockStates = WithBlocks(WriteBlockStates, p.First, p.Count, p.State);
    }

    internal static MifareBlockState[] WithBlocks(
        IReadOnlyList<MifareBlockState> states, int first, int count, MifareBlockState state, MifareBlockState? onlyFrom = null)
    {
        var next = states.ToArray();
        for (var b = first; b < first + count && b < next.Length; b++)
            if (onlyFrom is null || next[b] == onlyFrom) next[b] = state;
        return next;
    }

    private IReadOnlyList<byte[]> GetSourceWriteKeys()
    {
        if (_getSourceKeys is not null) return _getSourceKeys();
        if (_getCard() is not { } card || !card.Tag.IsMifareClassic()) return [];
        return KeysFromDump(card.ToMifareDump());
    }

    private async Task<IReadOnlyList<byte[]>> BuildCombinedWriteKeysAsync(CardSave card, MifareWriteSession session, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keys = new List<byte[]>();
        void AddRange(IEnumerable<byte[]>? range)
        {
            if (range is null) return;
            foreach (var k in range)
                if (k.Length == 6 && seen.Add(Convert.ToHexString(k))) keys.Add(k);
        }

        if (_assumeDefaultWriteKeys)
            AddRange([MifareClassic.DefaultKeys[0]]);
        if (session.TargetKeys is { } target)
            AddRange(KeysFromDump(target));
        AddRange(GetSourceWriteKeys());
        if (_writeTargetHadDefaultKeys || SelectedGeneration != MagicGeneration.Gen2)
            AddRange(MifareClassic.DefaultKeys);
        AddRange(await WriteRecovery.BuildKeyDictionaryAsync(ct));
        if (_dictionaries.IsReady && card.Uid.Length > 0)
            AddRange(await _dictionaries.KnownKeys.ForUidAsync(card.Uid, ct));
        return keys;
    }

    private static IReadOnlyList<byte[]> KeysFromDump(MifareDump dump)
    {
        var list = new List<byte[]>();
        for (var s = 0; s < dump.SectorCount; s++)
        {
            if (dump.KeyA[s] is { Length: 6 } a) list.Add(a);
            if (dump.KeyB[s] is { Length: 6 } b) list.Add(b);
        }
        return list;
    }

    private static bool HasOnlyDefaultKeys(MifareDump? target) => target is not null
        && target.KeyA.Concat(target.KeyB).All(key => key is { } k && k.AsSpan().SequenceEqual(MifareClassic.DefaultKeys[0]));

    private async Task RebuildKeySourcesAsync()
    {
        _keySourcesCts?.Cancel();
        _keySourcesCts?.Dispose();
        var cts = _keySourcesCts = new CancellationTokenSource();
        var ct = cts.Token;

        _managedKeySources.Clear();
        if (!_dictionaries.IsReady)
        {
            _managedKeySources.Add(NewManagedSource(KnownCardKeys.Id, KnownCardKeys.Name, []));
            _managedKeySources.Add(NewManagedSource(DumpKeySourceViewModel.BuiltInId, Strings.Common_BuiltInKeys, MifareClassic.DefaultKeys, separatorAfter: true));
            WriteRecovery.SetKeySources(_managedKeySources);
            return;
        }

        try
        {
            var card = _getCard();
            var known = card?.Uid is { Length: > 0 } uid
                ? await _dictionaries.KnownKeys.ForUidAsync(uid, ct)
                : [];
            var summaries = await _dictionaries.GetAllSummariesAsync(requiredKeyLength: 6, ct);
            if (ct.IsCancellationRequested) return;

            _managedKeySources.Clear();
            _managedKeySources.Add(NewManagedSource(KnownCardKeys.Id, KnownCardKeys.Name, known));
            _managedKeySources.Add(NewManagedSource(DumpKeySourceViewModel.BuiltInId, Strings.Common_BuiltInKeys, MifareClassic.DefaultKeys, separatorAfter: true));
            foreach (var d in summaries)
            {
                _managedKeySources.Add(NewManagedSource(
                    d.Id,
                    string.IsNullOrWhiteSpace(d.Name) ? Strings.Common_Untitled : d.Name,
                    d.KeyCount,
                    d.Color,
                    folder: d.Folder));
            }
            WriteRecovery.SetKeySources(_managedKeySources);
        }
        catch (OperationCanceledException) { }
    }

    private DumpKeySourceViewModel NewManagedSource(string id, string name, IReadOnlyList<byte[]> keys, string? color = null,
        bool separatorAfter = false, string folder = "")
    {
        var source = new DumpKeySourceViewModel(id, name, keys, KeySourceSelection.IsSelected(id), color, separatorAfter, folder);
        source.WhenAnyValue(x => x.IsSelected).Subscribe(on => KeySourceSelection.SetSelected(id, on));
        return source;
    }

    private DumpKeySourceViewModel NewManagedSource(string id, string name, int keyCount, string? color = null,
        bool separatorAfter = false, string folder = "")
    {
        var source = new DumpKeySourceViewModel(id, name, keyCount, KeySourceSelection.IsSelected(id), color, separatorAfter, folder);
        source.WhenAnyValue(x => x.IsSelected).Subscribe(on => KeySourceSelection.SetSelected(id, on));
        return source;
    }

    private static bool ReadBoolSetting(string? key, bool fallback) =>
        key is not null && AppSettings.Get(key) is JsonValue value && value.TryGetValue<bool>(out var flag)
            ? flag
            : fallback;
}
