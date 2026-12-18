using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>A recovery session for the physical target card. It never edits the source card.
/// All methods share the same authenticated keys, dictionary selection and cancellation lifetime.</summary>
public sealed class MifareKeyRecoveryViewModel : ReactiveObject, IKeyRecoveryContext
{
    private readonly Func<ChameleonClient?> _client;
    private readonly DictionaryLibrary _dictionaries;
    private readonly Func<IReadOnlyList<SlotInfo>> _slots;
    private readonly Func<IReadOnlyList<byte[]>> _sourceKeys;
    private readonly Func<Func<Task>, Task> _run;
    private readonly IHardnestedEngine _hardnested;
    private readonly Action? _cancelWrite;
    private readonly Func<MifareDump, CardSave> _targetCard;
    private readonly Func<MifareDump, Task<CardSave>>? _targetCardAsync;
    private CardSave? _resolvedTarget;
    private CancellationTokenSource? _cts;
    private MifareSectorControl? _sectorControl;
    private MifareClassicPrngType? _prng;
    private bool _darkside;
    private bool _online, _busy;
    private int _version;
    private string? _progress, _detail, _foundKey;
    private string? _autoNotice;
    private int _tried, _total;
    private int? _captured;
    private bool _mfkey32;
    private bool _writing;
    private bool _usesKeys = true;
    private bool _showWriteProgress;
    private bool _hasWriteSession;
    private int _writeSector = -1;
    private int _dumpKeyCount;
    private DumpKeySourceViewModel? _knownKeySelection;
    private IDisposable? _knownKeySubscription;
    private CancellationTokenSource? _countCts;
    public MifareDump? Target { get; private set; }
    public Task? RunningTask { get; private set; }

    public MifareKeyRecoveryViewModel(Func<ChameleonClient?> client, DictionaryLibrary dictionaries,
        Func<IReadOnlyList<SlotInfo>> slots, Func<IReadOnlyList<byte[]>> sourceKeys,
        Func<Func<Task>, Task> run, IHardnestedEngine? hardnested = null, Action? cancelWrite = null,
        Func<MifareDump, CardSave>? targetCard = null,
        Func<MifareDump, Task<CardSave>>? targetCardAsync = null)
    {
        _client = client;
        _dictionaries = dictionaries;
        _slots = slots;
        _sourceKeys = sourceKeys;
        _run = run;
        _hardnested = hardnested ?? AppServices.Hardnested;
        _cancelWrite = cancelWrite;
        _targetCard = targetCard ?? (target => CardFormats.FromMifareDump(target));
        _targetCardAsync = targetCardAsync;
        var idle = this.WhenAnyValue(x => x.CanOperate);
        DumpCommand = ReactiveCommand.CreateFromTask(() => StartAsync(SearchAsync), idle);
        AutoRecoveryCommand = ReactiveCommand.CreateFromTask(() => StartAsync((client, ct) => RecoverAsync(client, null, ct)), idle);
        DarksideCommand = Attack(MifareRecoveryMethod.Darkside, this.WhenAnyValue(x => x.ShowDarkside));
        NestedCommand = Attack(MifareRecoveryMethod.Nested, this.WhenAnyValue(x => x.ShowNested));
        StaticNestedCommand = Attack(MifareRecoveryMethod.StaticNested, this.WhenAnyValue(x => x.ShowStaticNested));
        StaticEncryptedNestedCommand = Attack(MifareRecoveryMethod.StaticEncryptedNested, this.WhenAnyValue(x => x.ShowStaticEncryptedNested));
        HardnestedCommand = Attack(MifareRecoveryMethod.Hardnested, this.WhenAnyValue(x => x.ShowHardnested));
        Mfkey32Command = ReactiveCommand.CreateFromTask(() => StartAsync(Mfkey32Async),
            this.WhenAnyValue(x => x.CanRunMfkey32));
        CancelDumpCommand = ReactiveCommand.Create(Cancel);
        SkipSectorCommand = ReactiveCommand.Create(SkipSector, this.WhenAnyValue(x => x.CanSkipSector));
    }

    private ICommand Attack(MifareRecoveryMethod method, IObservable<bool> availability) =>
        ReactiveCommand.CreateFromTask(() => StartAsync((client, ct) => RecoverAsync(client, method, ct)),
            this.WhenAnyValue(x => x.CanOperate).CombineLatest(availability,
                (idle, show) => idle && show && (method != MifareRecoveryMethod.Hardnested || HardnestedWarning is null)));

    public ICommand DumpCommand { get; }
    public ICommand AutoRecoveryCommand { get; }
    public bool ShowAutoRecovery => true;
    public ICommand DarksideCommand { get; }
    public ICommand NestedCommand { get; }
    public ICommand StaticNestedCommand { get; }
    public ICommand StaticEncryptedNestedCommand { get; }
    public ICommand HardnestedCommand { get; }
    public ICommand Mfkey32Command { get; }
    public ICommand CancelDumpCommand { get; }
    public ICommand SkipSectorCommand { get; }
    public bool ShowSkipSector => _cts is { IsCancellationRequested: false } && !_writing && !_mfkey32
        && _sectorControl is { HasActiveQueueOrSector: true };
    public bool CanSkipSector => ShowSkipSector && _sectorControl?.CanSkipCurrent == true;
    public string SkipSectorTip => _sectorControl?.CurrentSector is >= 0 and var sector
        ? string.Format(Strings.Recovery_SkipSectorTip, sector)
        : Strings.Recovery_SkipSector;

    private void SkipSector()
    {
        if (!CanSkipSector || _sectorControl is not { } control) return;
        var sector = control.SkipCurrent();
        if (sector >= 0 && sector < DumpSectors.Count) DumpSectors[sector].StopSearch();
        Refresh();
    }
    public ObservableCollection<DumpKeySourceViewModel> DumpKeySources { get; } = [];
    public ObservableCollection<DumpSectorRow> DumpSectors { get; } = [];
    public bool CanOperate => _online && !_busy && _cts is null && !_writing && !_hasWriteSession;
    public bool CanDump => true;
    public bool ShowRecoveryTools => _usesKeys && (IsDumpRunning || !RecoveryComplete);
    public bool ShowWriteProgress => _showWriteProgress;
    public bool IsBusy => _busy || IsDumpRunning;
    public bool IsDumpRunning => _cts is not null || _writing;
    public bool ShowDumpActions => !IsDumpRunning && !RecoveryComplete;
    public bool IsUltralightDump => false;
    public bool HasDumpSectors => DumpSectors.Count > 0;
    public bool AllTargetKeysRecovered => Target is { } target
        && target.KeyA.All(key => key is { Length: 6 })
        && target.KeyB.All(key => key is { Length: 6 })
        && DumpSectors.Count == target.SectorCount
        && DumpSectors.All(sector => sector is { KeyAState: KeyCellState.Found, KeyBState: KeyCellState.Found });
    public bool AllPlannedSectorsWritten => ShowWriteProgress
        && DumpSectors.Any(sector => sector.WriteState != SectorWriteState.None)
        && DumpSectors.All(sector => sector.WriteState is SectorWriteState.None or SectorWriteState.Written);
    private bool RecoveryComplete => _hasWriteSession || AllTargetKeysRecovered || AllPlannedSectorsWritten;
    private bool HasKnownKeys => Target is { } d && d.KeyA.Concat(d.KeyB).Any(k => k is not null);
    private bool HasUnknownKeys => Target is null || Target.KeyA.Concat(Target.KeyB).Any(k => k is null);
    public bool ShowDarkside => _darkside && HasUnknownKeys;
    public bool ShowNested => _prng == MifareClassicPrngType.Weak && HasKnownKeys && HasUnknownKeys;
    public bool ShowStaticNested => _prng == MifareClassicPrngType.Static && HasKnownKeys && HasUnknownKeys;
    public bool ShowStaticEncryptedNested => Target is not null && HasUnknownKeys;
    public bool ShowHardnested => _prng == MifareClassicPrngType.Hard && HasKnownKeys && HasUnknownKeys;
    public string? HardnestedWarning => _hardnested.UnavailableReason;
    public string TryKeysLabel => Strings.Common_TryKeys;
    public MifareKeySearchSettingsViewModel KeySearchSettings => MifareKeySearchSettingsViewModel.Shared;
    public string TryKeysTip => Strings.Recovery_TryKeysTip;
    public string? RecoverySectorHint => ShowWriteProgress ? null : Strings.Recovery_HoverKeys;

    public int RecoverySelectedSector
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string? DumpProgressText => _progress;
    public string? DumpProgressDetail => _detail;
    public int DumpKeyTried => _tried;
    public int DumpKeyTotal => _total;
    public bool HasDumpKeyProgress => _total > 0;
    public string DumpKeyProgressTip => _writing ? string.Format(Strings.Recovery_BlocksWritten, _tried, _total) : string.Format(Strings.Common_KeysTriedOf, _tried, _total);
    public string DumpKeyCountText => string.Format(Strings.Recovery_UniqueKeysWithSource, _dumpKeyCount);
    public string DumpStopLabel => Strings.Common_Stop;
    public string DumpStopTip => _writing ? Strings.Recovery_StopWritingTip
        : Strings.Recovery_StopRecoveryTip;
    public bool IsMfkey32Done => false;
    public bool IsMfkey32Progress => _mfkey32;
    public string? Mfkey32FoundKey => _foundKey;
    public bool ShowMfkey32FoundKey => _foundKey is not null && _detail is null;
    public string Mfkey32CaptureText => string.Format(Strings.Cards_CapturedAuths, _captured);
    public bool ShowMfkey32CaptureCount => _captured is not null && _foundKey is null && _detail is null;
    public string? DumpNotice => _autoNotice ?? (Target is null ? Strings.Recovery_PlaceTarget
        : string.Format(Strings.Recovery_TargetUid, Target.UidHex));
    public bool ShowDumpNotice => _autoNotice is not null && !IsDumpRunning;
    public string? RecoveryIdentity => !_usesKeys ? null : Target is null ? Strings.Recovery_PlaceTarget
        : string.Format(Strings.Recovery_TargetUid, Target.UidHex);
    public bool ShowMfkey32 => false;
    public bool CanRunMfkey32 => ShowMfkey32 && CanOperate && Target is not null && Mfkey32Slot is not null;
    private SlotInfo? Mfkey32Slot => Target is { } target
        ? Mfkey32Wizard.FindSlot(_slots(), _resolvedTarget ?? _targetCard(target)) : null;
    public string Mfkey32Tip => Target is null ? Strings.Recovery_ScanTargetFirst
        : Mfkey32Slot is null ? Strings.Recovery_LoadTargetIntoSlot
        : Strings.Recovery_Mfkey32Tip;

    public void SetAvailability(bool online, bool busy)
    {
        _online = online;
        _busy = busy;
        if (!online) Reset();
        Refresh();
    }

    public void SetKeySources(IEnumerable<DumpKeySourceViewModel> sources)
    {
        var dictionaries = sources.ToArray();
        _knownKeySubscription?.Dispose();
        var sharedKnown = dictionaries.FirstOrDefault(s => s.IsKnownCardKeys);
        if (sharedKnown is not null) _knownKeySelection = sharedKnown;
        DumpKeySources.Clear();
        var known = new DumpKeySourceViewModel(KnownCardKeys.Id, KnownCardKeys.Name,
            0, _knownKeySelection?.IsSelected ?? KeySourceSelection.IsSelected(KnownCardKeys.Id));
        known.WhenAnyValue(x => x.IsSelected).Skip(1).Subscribe(selected =>
        {
            if (!DumpKeySources.Contains(known)) return;
            if (_knownKeySelection is { } shared) shared.IsSelected = selected;
            else KeySourceSelection.SetSelected(KnownCardKeys.Id, selected);
            UpdateDumpKeyCount();
        });
        if (_knownKeySelection is { } selection)
            _knownKeySubscription = selection.WhenAnyValue(x => x.IsSelected).Skip(1)
                .Subscribe(selected => known.IsSelected = selected);
        DumpKeySources.Add(known);
        foreach (var source in dictionaries.Where(s => !s.IsKnownCardKeys)) DumpKeySources.Add(source);
        UpdateDumpKeyCount();
        Refresh();
    }

    private void UpdateDumpKeyCount() => ViewModelBase.RunAsyncOrSyncInTests(UpdateDumpKeyCountAsync);

    private async Task UpdateDumpKeyCountAsync()
    {
        _countCts?.Cancel();
        _countCts?.Dispose();
        var cts = _countCts = new CancellationTokenSource();
        var ct = cts.Token;

        try
        {
            var extraKeys = new List<byte[]>();
            var dictIds = new List<string>();
            foreach (var source in DumpKeySources)
            {
                if (!source.IsSelected) continue;
                if (source.IsKnownCardKeys)
                {
                    if (Target is { } d && _dictionaries.IsReady)
                        extraKeys.AddRange(await _dictionaries.KnownKeys.ForUidAsync(d.Uid, ct));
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

            var knownCount = Target is { } target && _dictionaries.IsReady
                ? (await _dictionaries.KnownKeys.ForUidAsync(target.Uid, ct)).Count
                : 0;
            var total = _dictionaries.IsReady && dictIds.Count > 0
                ? await _dictionaries.CountUniqueKeysAsync(dictIds, 6, extraKeys, ct)
                : extraKeys.Where(k => k.Length == 6).DistinctBy(Convert.ToHexString).Count();
            if (ct.IsCancellationRequested) return;

            if (DumpKeySources.FirstOrDefault(s => s.IsKnownCardKeys) is { } knownRow && knownRow.KeyCount != knownCount)
            {
                var idx = DumpKeySources.IndexOf(knownRow);
                var replacement = new DumpKeySourceViewModel(KnownCardKeys.Id, KnownCardKeys.Name,
                    knownCount, knownRow.IsSelected);
                replacement.WhenAnyValue(x => x.IsSelected).Skip(1).Subscribe(selected =>
                {
                    if (!DumpKeySources.Contains(replacement)) return;
                    if (_knownKeySelection is { } shared) shared.IsSelected = selected;
                    else KeySourceSelection.SetSelected(KnownCardKeys.Id, selected);
                    UpdateDumpKeyCount();
                });
                DumpKeySources[idx] = replacement;
            }

            _dumpKeyCount = total;
            this.RaisePropertyChanged(nameof(DumpKeyCountText));
        }
        catch (OperationCanceledException) { }
    }

    public IReadOnlyList<byte[]> BuildKeyDictionary()
    {
        IReadOnlyList<byte[]> result = [];
        ViewModelBase.RunAsyncOrSyncInTests(async () => result = await BuildKeyDictionaryAsync());
        return result;
    }

    public async Task<IReadOnlyList<byte[]>> BuildKeyDictionaryAsync(CancellationToken ct = default)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keys = new List<byte[]>();
        var dictIds = new List<string>();
        foreach (var source in DumpKeySources)
        {
            if (!source.IsSelected) continue;
            if (source.IsKnownCardKeys)
            {
                if (Target is { } d && _dictionaries.IsReady)
                    foreach (var k in await _dictionaries.KnownKeys.ForUidAsync(d.Uid, ct))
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
            foreach (var k in await _dictionaries.GetKeysFromDictionariesAsync(dictIds, 6, ct))
                if (seen.Add(Convert.ToHexString(k))) keys.Add(k);
        }
        return keys;
    }

    public void Cancel()
    {
        if (_cts is { } cts) cts.Cancel();
        else if (_writing) _cancelWrite?.Invoke();
        else return;
        _progress = Strings.Common_Stopping;
        Refresh();
    }

    public void Reset()
    {
        Cancel();
        _version++;
        Target = null;
        _resolvedTarget = null;
        _prng = null;
        _darkside = false;
        _writing = false;
        _showWriteProgress = false;
        _hasWriteSession = false;
        DumpSectors.Clear();
        _progress = _detail = _foundKey = null;
        _autoNotice = null;
        _tried = _total = 0;
        SetKeySources(DumpKeySources.Where(s => !s.IsKnownCardKeys));
        Refresh();
    }

    public void SetGeneration(MagicGeneration generation)
    {
        _usesKeys = generation != MagicGeneration.Gen1a;
        Reset();
    }

    public void PrepareWrite(TagSpecificType tag, MifareDump? source = null, bool writeBlock0 = true, bool resume = false)
    {
        _writing = true;
        _showWriteProgress = true;
        _hasWriteSession = true;
        _writeSector = -1;
        _progress = resume ? Strings.Common_CheckingTargetUid : Strings.Recovery_PreparingWrite;
        _detail = null;
        if (!resume) InitializeWriteSectors(tag, source, writeBlock0);
        Refresh();
    }

    /// <summary>Show the card geometry before any device operation starts, including keyless Gen1a writes.</summary>
    public void PreviewWrite(TagSpecificType tag, MifareDump? source = null, bool writeBlock0 = true)
    {
        _showWriteProgress = !_usesKeys;
        InitializeWriteSectors(tag, source, writeBlock0);
        Refresh();
    }

    private void InitializeWriteSectors(TagSpecificType tag, MifareDump? source, bool writeBlock0)
    {
        if (DumpSectors.Count == 0)
            ResizeSectors(MifareClassic.SectorCount(MifareClassic.FromSlotTagType(tag)));
        var blocks = source is null ? Enumerable.Range(0, tag.MifareClassicBlocks()).ToArray()
            : Enumerable.Range(0, source.BlockCount).Where(b => source.GetBlock(b) is { Length: 16 }).ToArray();
        foreach (var sector in DumpSectors) sector.BeginWrite(blocks.Where(b => b != 0 || writeBlock0));
    }

    // Keep acknowledged blocks and the updated UID/keys for a retry on the same physical target.
    public void FinishWrite(MifareWriteSession? session = null)
    {
        if (session?.TargetKeys is { } target) Target = target;
        _writing = false;
        _progress = _detail = null;
        _tried = _total = 0;
        foreach (var row in DumpSectors)
        {
            row.StopSearch();
            row.StopWrite();
            if (Target is { } keys && row.Sector < keys.SectorCount)
            {
                if (keys.KeyA[row.Sector] is { } a)
                    row.ApplyKey(new MifareKeyProgress(row.Sector, MfKeyType.A, MifareKeyPhase.Found, 0, 0, a));
                if (keys.KeyB[row.Sector] is { } b)
                    row.ApplyKey(new MifareKeyProgress(row.Sector, MfKeyType.B, MifareKeyPhase.Found, 0, 0, b));
            }
        }
        if (session is not null)
            foreach (var block in session.WrittenBlocks)
                foreach (var row in DumpSectors) row.ApplyWrite(new MifareBlockProgress(block, 1, MifareBlockState.Read));
        SetKeySources(DumpKeySources.Where(s => !s.IsKnownCardKeys));
        Refresh();
    }

    public void ReportWritingBlock(int block)
    {
        if (!_writing) return;
        var sector = MifareClassic.SectorOfBlock(block);
        if (_writeSector == sector) return;
        _writeSector = sector;
        _progress = Strings.Recovery_WritingCard;
        _detail = string.Format(Strings.Common_SectorN, sector);
        Refresh();
    }

    public void ReportWriteCount(MifareProgress progress)
    {
        _tried = progress.Done;
        _total = progress.Total;
        Refresh();
    }

    public void ApplyWriteProgress(MifareBlockProgress progress)
    {
        foreach (var sector in DumpSectors) sector.ApplyWrite(progress);
        if (progress.State == MifareBlockState.Reading) ReportWritingBlock(progress.First);
    }

    private void ResizeSectors(int count)
    {
        DumpSectors.Clear();
        for (var s = 0; s < count; s++) DumpSectors.Add(new DumpSectorRow(s));
        RecoverySelectedSector = 0;
    }

    private Task StartAsync(Func<ChameleonClient, CancellationToken, Task> operation)
    {
        if (!CanOperate) return Task.CompletedTask;
        return RunningTask = _run(async () =>
        {
            if (_client() is not { } client) return;
            using var cts = new CancellationTokenSource();
            _cts = cts;
            _sectorControl = new MifareSectorControl();
            _sectorControl.Changed += () => Dispatcher.UIThread.Post(RefreshSkipSector);
            _autoNotice = null;
            _progress = Strings.Common_StartingRecovery;
            Refresh();
            try { await operation(client, cts.Token); }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            finally
            {
                try
                {
                    if (Target is { } target && _dictionaries.IsReady)
                        await _dictionaries.KnownKeys.RememberAsync(target);
                }
                finally
                {
                    // Drain posted progress before clearing the session's running state.
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        _cts = null;
                        _sectorControl = null;
                        _progress = _detail = _foundKey = null;
                        _captured = null;
                        _mfkey32 = false;
                        _tried = _total = 0;
                        foreach (var row in DumpSectors) row.StopSearch();
                        Refresh();
                    }, DispatcherPriority.Background);
                }
            }
        });
    }

    private async Task<MifareDump> EnsureTargetAsync(ChameleonClient client, CancellationToken ct, bool allowChange = false)
    {
        await client.SetDeviceModeAsync(DeviceMode.Reader, ct);
        var tags = await client.Hf14aScanAsync(ct);
        if (tags.Count != 1) throw new InvalidOperationException(Strings.Recovery_PlaceExactlyOne);
        var tag = tags[0];
        if (!await client.Mf1IsSupportedAsync(ct))
            throw new InvalidOperationException(Strings.Recovery_TargetMustBeClassic);
        ct.ThrowIfCancellationRequested();
        if (Target is { } current && !current.Uid.AsSpan().SequenceEqual(tag.Uid) && !allowChange)
            throw new InvalidOperationException(Strings.Recovery_TargetChanged);
        var changed = Target is null || !Target.Uid.AsSpan().SequenceEqual(tag.Uid);
        if (changed)
        {
            _showWriteProgress = false;
            var type = await client.DetectMifareClassicTypeAsync(ct) ?? MifareClassic.FromSak(tag.Sak);
            Target = new MifareDump(type, tag.Uid, tag.Atqa, tag.Sak);
            _resolvedTarget = null;
            _prng = null;
            _darkside = false;
            ResizeSectors(Target.SectorCount);
            SetKeySources(DumpKeySources.Where(s => !s.IsKnownCardKeys));
        }
        if ((changed || _resolvedTarget is null) && _targetCardAsync is not null)
            _resolvedTarget = await _targetCardAsync(Target!);
        Refresh();
        return Target!;
    }

    private async Task ProbeCurrentAsync(ChameleonClient client, CancellationToken ct, bool allowChange)
    {
        var version = _version;
        await EnsureTargetAsync(client, ct, allowChange);
        _progress = Strings.Common_CheckingRecoveryMethods;
        Refresh();
        var recoverySession = MifareRecoverySession.For(Target!, client);
        var profile = await MifareRecoveryProfile.ReadAsync(client, recoverySession, ct);
        var prng = profile.Prng;
        var darkside = profile.CanTryDarkside;
        ct.ThrowIfCancellationRequested();
        if (version != _version) return;
        _prng = prng;
        _darkside = darkside;
        Refresh();
    }

    private async Task SearchAsync(ChameleonClient client, CancellationToken ct)
    {
        var target = await EnsureTargetAsync(client, ct);
        var dict = await BuildKeyDictionaryAsync(ct);
        var keys = _sourceKeys().Concat(dict).DistinctBy(Convert.ToHexString).ToArray();
        await client.FindMifareKeysAsync(target, keys, KeyProgress(), ct,
            KeySearchSettings.CreateOptions(RecoverySelectedSector) with { SectorControl = _sectorControl });
        if (_prng is null && !ct.IsCancellationRequested) await ProbeCurrentAsync(client, ct, allowChange: false);
        Refresh();
    }

    private async Task RecoverAsync(ChameleonClient client, MifareRecoveryMethod? method, CancellationToken ct)
    {
        var target = await EnsureTargetAsync(client, ct);
        var version = _version;
        var progress = new CallbackProgress<KeyRecoveryProgress>(p => Dispatcher.UIThread.Post(() =>
        {
            if (version != _version) return;
            if (_sectorControl?.IsDeferred(p.Sector) == true && p.Mark != KeyMark.Found) return;
            if (p.Prng is { } prng) _prng = prng;
            _progress = p.Status;
            _detail = p.Sector < 0 ? p.Detail
                : p.Detail is { } detail
                ? string.Format(Strings.Recovery_SectorKeyDetail, p.Sector, (p.KeyType == MfKeyType.A ? "A" : "B"), detail)
                : string.Format(Strings.Common_SectorN, $"{p.Sector}{(p.KeyType == MfKeyType.A ? "A" : "B")}");
            _tried = p.Tried;
            _total = p.Total;
            if (p.Sector >= 0 && p.Sector < DumpSectors.Count)
                DumpSectors[p.Sector].ApplyKey(new MifareKeyProgress(p.Sector, p.KeyType, p.Mark switch
                {
                    KeyMark.Found => MifareKeyPhase.Found,
                    KeyMark.Checking => MifareKeyPhase.Searching,
                    _ => MifareKeyPhase.NotFound,
                }, p.Tried, p.Total, p.Key));
            Refresh();
        }));
        var recovery = new MifareKeyRecovery(client, _hardnested, _dictionaries.KnownKeys, sectorControl: _sectorControl);
        var searchOptions = KeySearchSettings.CreateOptions(RecoverySelectedSector) with { SectorControl = _sectorControl };
        if (method is { } selected) await recovery.RecoverAsync(target, selected, progress, ct, searchOptions);
        else
        {
            var dict = await BuildKeyDictionaryAsync(ct);
            var keys = _sourceKeys().Concat(dict).DistinctBy(Convert.ToHexString).ToArray();
            var result = await recovery.RecoverAutomaticallyAsync(target, keys, progress, ct,
                searchOptions,
                useKnownUidKeys: DumpKeySources.Any(s => s.IsKnownCardKeys && s.IsSelected));
            if (version == _version) _autoNotice = result.Summary;
        }
        Refresh();
    }

    private async Task Mfkey32Async(ChameleonClient client, CancellationToken ct)
    {
        var target = await EnsureTargetAsync(client, ct);
        var version = _version;
        _mfkey32 = true;
        Refresh();
        var progress = new CallbackProgress<Mfkey32Progress>(p => Dispatcher.UIThread.Post(() =>
        {
            if (version != _version) return;
            _progress = p.Status;
            _captured = p.CapturedCount;
            _foundKey = p.KeyFound ?? _foundKey;
            Refresh();
        }));
        var card = _targetCardAsync is not null
            ? (_resolvedTarget = await _targetCardAsync(target))
            : _targetCard(target);
        await new Mfkey32Wizard(client, _dictionaries.KnownKeys).RunAsync(card,
            progress, keys => client.FindMifareKeysAsync(target, keys, KeyProgress(), ct,
                KeySearchSettings.CreateOptions(RecoverySelectedSector) with { SectorControl = _sectorControl }), ct);
    }

    private IProgress<MifareKeyProgress> KeyProgress()
    {
        var version = _version;
        return new CallbackProgress<MifareKeyProgress>(p => Dispatcher.UIThread.Post(() =>
        {
            if (version == _version) ApplyKey(p);
        }));
    }

    public void ApplyKey(MifareKeyProgress p)
    {
        if (_writing) return;
        if (_sectorControl?.IsDeferred(p.Sector) == true && p.Phase != MifareKeyPhase.Found) return;
        if (p.Sector < 0 || p.Sector >= DumpSectors.Count) return;
        DumpSectors[p.Sector].ApplyKey(p);
        if (_cts?.IsCancellationRequested == true) return;
        _progress = p.Phase == MifareKeyPhase.Searching ? Strings.Common_CheckingDictKeys
            : p.Phase == MifareKeyPhase.Found ? Strings.Common_DictKeyFound : Strings.Common_DictKeyNotFound;
        var current = p.Phase == MifareKeyPhase.Searching ? Math.Min(p.Tried + 1, p.Total) : p.Tried;
        _detail = p.IsBatch
            ? string.Format(Strings.Cards_CheckingKey, current, p.Total)
            : string.Format(Strings.Recovery_SectorKeyDetail, p.Sector, p.KeyType == MfKeyType.A ? "A" : "B",
                string.Format(Strings.Recovery_KeyProgress, current, p.Total));
        _tried = p.Tried;
        _total = p.Total;
        Refresh();
    }

    public void Refresh()
    {
        // The panel is a projection of this session; one update refreshes its derived availability and progress.
        foreach (var name in PresentationProperties) this.RaisePropertyChanged(name);
        this.RaisePropertyChanged(nameof(CanOperate));
        this.RaisePropertyChanged(nameof(CanRunMfkey32));
        this.RaisePropertyChanged(nameof(AllTargetKeysRecovered));
        this.RaisePropertyChanged(nameof(AllPlannedSectorsWritten));
    }

    private void RefreshSkipSector()
    {
        this.RaisePropertyChanged(nameof(ShowSkipSector));
        this.RaisePropertyChanged(nameof(CanSkipSector));
        this.RaisePropertyChanged(nameof(SkipSectorTip));
    }
    private static readonly string[] PresentationProperties = typeof(IKeyRecoveryContext).GetProperties()
        .Where(p => !typeof(ICommand).IsAssignableFrom(p.PropertyType)).Select(p => p.Name).ToArray();

    private sealed class CallbackProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
