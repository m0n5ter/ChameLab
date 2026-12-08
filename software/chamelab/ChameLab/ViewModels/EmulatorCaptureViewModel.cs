using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

public sealed record EmulatorCaptureKey(string Prefix, string Key, bool IsRecovering = false)
{
    public string Text => Prefix + Key;
    public string? CopyText => Key.Length > 0 ? Text : null;
}

public sealed record EmulatorCaptureRecoveredKey(string UidHex, int Sector, MfKeyType KeyType, byte[] Key);

/// <summary>Reads an emulator's collection without changing or clearing it, and saves recovered keys.</summary>
public sealed class EmulatorCaptureViewModel : PageViewModelBase
{
    private readonly Func<ChameleonClient?> _client;
    private readonly int _slot;
    private readonly DictionaryLibrary _dictionaries;
    private readonly IKeyRecoveryEngine _engine;
    private readonly bool _rememberKnownKeys;
    private readonly Dictionary<CaptureGroupId, CaptureGroup> _groups = [];
    private IReadOnlyList<byte[]> _keys = [];
    private int _collectionVersion;
    private string? _lastNonces;

    private readonly record struct CaptureGroupId(string Uid, int Sector, MfKeyType KeyType);

    private sealed class CaptureGroup
    {
        public required string Fingerprint { get; set; }
        public required CancellationTokenSource Cancellation { get; set; }
        public HashSet<string> Attempted { get; } = [];
        public Mfkey32IncrementalState IncrementalState { get; } = new();
        public Dictionary<ulong, DetectionLog> Found { get; } = [];
        public IReadOnlyList<DetectionLog>? PendingLogs { get; set; }
        public IReadOnlyList<EmulatorCaptureKey> Rows { get; set; } = [];
        public bool IsRecovering { get; set; }
        public bool IsRunning { get; set; }
    }

    public EmulatorCaptureViewModel(Func<ChameleonClient?> client, int slot, bool isMifare,
        DictionaryLibrary dictionaries, IKeyRecoveryEngine? engine = null,
        bool rememberKnownKeys = true) : base(() => Strings.Cards_SaveKeys, "key")
    {
        _client = client;
        _slot = slot;
        IsMifare = isMifare;
        _dictionaries = dictionaries;
        _engine = engine ?? AppServices.KeyRecovery;
        _rememberKnownKeys = rememberKnownKeys;
        var idle = this.WhenAnyValue(x => x.IsBusy, busy => !busy);
        RefreshCommand = ReactiveCommand.CreateFromTask(() => RefreshAsync(),
            this.WhenAnyValue(x => x.IsBusy, x => x.IsRefreshing, x => x.CollectionEnabled,
                (busy, refreshing, enabled) => !busy && !refreshing && enabled));
        SaveToNewDictionaryCommand = AsyncCommand(SaveToNewDictionaryAsync);
        SaveToFileCommand = ReactiveCommand.CreateFromTask(SaveToFileAsync, idle);
        ClearCommand = AsyncCommand(ClearCollectionAsync,
            this.WhenAnyValue(x => x.IsBusy, x => x.IsRefreshing, x => x.CollectionEnabled, x => x.Count,
                (busy, refreshing, enabled, count) => !busy && !refreshing && enabled && count > 0));
    }

    public bool IsMifare { get; }
    /// <summary>Collection reads run independently of user actions and the window's activity bar.</summary>
    public bool IsRefreshing { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    /// <summary>The collection flag last read from the device or successfully saved, excluding pending edits.</summary>
    public bool CollectionEnabled { get; internal set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool CanUseFiles => StorageService.IsAvailable;
    public int? Count { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool HasCapturedValues => Count > 0;
    public string CountLabel => IsMifare ? Strings.Slots_NonceCount : Strings.Slots_PasswordCount;
    public string CountValue => Count?.ToString() ?? "-";
    public bool HasKeys => _keys.Count > 0;
    public bool HasKeyRows => KeyRows.Count > 0;
    public string? KeysText => HasKeys ? string.Concat(_keys.Select(k => Convert.ToHexString(k) + "\n")) : null;
    public IReadOnlyList<EmulatorCaptureKey> KeyRows { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = [];
    public IReadOnlyList<EmulatorCaptureRecoveredKey> RecoveredKeys { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = [];
    public bool IsRecovering { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? Results => HasKeys ? string.Join('\n', KeyRows.Where(r => r.Key.Length > 0).Select(r => r.Text)) : null;
    public string? ResultNote { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public ICommand RefreshCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand SaveToNewDictionaryCommand { get; }
    public ICommand SaveToFileCommand { get; }
    public ObservableCollection<KeysTargetViewModel> KeysTargets { get; } = [];
    public bool HasKeysTargets => KeysTargets.Count > 0;

    public Task RefreshAsync() => RefreshAsync(CancellationToken.None);

    internal async Task RefreshAsync(CancellationToken ct, bool activate = true)
    {
        if (IsRefreshing || IsBusy) return;
        IsRefreshing = true;
        ClearError();
        try
        {
            await using var wakeLock = await AppServices.WakeLock.AcquireAsync();
            await ReadCollectionAsync(ct, activate);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[{nameof(EmulatorCaptureViewModel)}] {ex}");
            ReportError(ex.Message);
        }
        finally { IsRefreshing = false; }
    }

    private async Task ReadCollectionAsync(CancellationToken ct, bool activate)
    {
        ct.ThrowIfCancellationRequested();
        var version = _collectionVersion;
        var client = _client() ?? throw new InvalidOperationException(Strings.Common_ConnectFirst);
        var captured = await client.WithSlotLockAsync(async () =>
        {
            if (activate) await client.SetActiveSlotAsync(_slot, ct);
            else if (await client.GetActiveSlotAsync(ct) != _slot)
                return (Count: -1, Passwords: (IReadOnlyList<byte[]>?)null, Nonces: (IReadOnlyList<DetectionLog>?)null);
            if (IsMifare)
            {
                var count = await client.GetMf1DetectionCountAsync(ct);
                var logs = count >= 1 ? await client.GetAllMf1DetectionLogsAsync(ct) : null;
                return (Count: logs?.Count ?? count, Passwords: (IReadOnlyList<byte[]>?)null, Nonces: logs);
            }
            var passwords = await client.GetAllMf0DetectionPasswordsAsync(ct);
            return (Count: passwords.Count, Passwords: (IReadOnlyList<byte[]>?)passwords,
                Nonces: (IReadOnlyList<DetectionLog>?)null);
        }, ct);
        ct.ThrowIfCancellationRequested();
        if (version != _collectionVersion || captured.Count < 0) return;
        if (IsMifare && captured.Count < Count) ResetGroups();
        SetCount(captured.Count);
        if (captured.Passwords is { } values)
        {
            var keys = values.DistinctBy(Convert.ToHexString).ToArray();
            if (keys.Select(Convert.ToHexString).SequenceEqual(_keys.Select(Convert.ToHexString))) return;
            SetKeys(keys);
        }
        else if (captured.Nonces is { Count: >= 1 } logs)
        {
            UpdateGroups(logs);
        }
        else
        {
            ResetGroups();
            SetKeys([]);
        }
    }

    private void UpdateGroups(IReadOnlyList<DetectionLog> logs)
    {
        var fingerprint = NonceFingerprint(logs);
        if (fingerprint == _lastNonces) return;
        _lastNonces = fingerprint;
        foreach (var group in logs.Where(l => !l.IsNested)
                     .GroupBy(l => new CaptureGroupId(l.UidHex, MifareClassic.SectorOfBlock(l.Block), l.KeyType)))
        {
            var id = group.Key;
            var records = group.ToArray();
            var groupFingerprint = NonceFingerprint(records);
            if (_groups.TryGetValue(id, out var next))
            {
                if (next.Fingerprint == groupFingerprint) continue;
                next.Fingerprint = groupFingerprint;
                if (next.IsRunning)
                {
                    next.PendingLogs = records;
                    continue;
                }
                next.PendingLogs = null;
                if (next.Cancellation.IsCancellationRequested)
                {
                    next.Cancellation.Dispose();
                    next.Cancellation = new CancellationTokenSource();
                }
                next.IsRecovering = true;
            }
            else
            {
                next = new CaptureGroup
                {
                    Fingerprint = groupFingerprint,
                    Cancellation = new CancellationTokenSource(),
                    IsRecovering = true,
                };
                _groups[id] = next;
            }
            UpdateGroupRows(id, next);
            if (records.DistinctBy(l => (l.Block, l.NtHex, l.NrHex, l.ArHex)).Count() >= 2)
            {
                next.IsRunning = true;
                _ = RecoverGroupAsync(id, next, records);
            }
        }
        RebuildKeyRows();
    }

    private async Task RecoverGroupAsync(CaptureGroupId id, CaptureGroup group, IReadOnlyList<DetectionLog> logs)
    {
        try
        {
            while (IsCurrent(id, group))
            {
                var found = await Mfkey32Recovery.RecoverAllAsync(logs, _engine, group.Cancellation.Token,
                    group.Attempted, item => PublishRecoveredKey(id, group, item), group.IncrementalState);
                if (!IsCurrent(id, group)) return;
                if (_rememberKnownKeys && _dictionaries.IsReady)
                {
                    foreach (var item in found)
                    {
                        if (!IsCurrent(id, group)) return;
                        await _dictionaries.KnownKeys.RememberPositionAsync(item.Log.Uid, id.Sector, id.KeyType,
                            Convert.FromHexString(item.Key.ToString("X12")));
                    }
                }
                if (group.PendingLogs is not { } pending) break;
                group.PendingLogs = null;
                logs = pending;
                if (logs.DistinctBy(l => (l.Block, l.NtHex, l.NrHex, l.ArHex)).Count() < 2) break;
            }
            if (!IsCurrent(id, group)) return;
            group.IsRunning = false;
            group.IsRecovering = false;
            UpdateGroupRows(id, group);
            RebuildKeyRows();
        }
        catch (OperationCanceledException) when (group.Cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!IsCurrent(id, group)) return;
            group.PendingLogs = null;
            group.IsRunning = false;
            group.IsRecovering = false;
            UpdateGroupRows(id, group);
            RebuildKeyRows();
            ReportError(ex.Message);
        }
    }

    private void PublishRecoveredKey(CaptureGroupId id, CaptureGroup group, (DetectionLog Log, ulong Key) item)
    {
        if (!IsCurrent(id, group) || !group.Found.TryAdd(item.Key, item.Log)) return;
        UpdateGroupRows(id, group);
        RebuildKeyRows();
    }

    private static void UpdateGroupRows(CaptureGroupId id, CaptureGroup group)
    {
        group.Rows = group.Found.Count > 0
            ? group.Found.OrderBy(f => f.Key).Select(f => new EmulatorCaptureKey(
                Prefix(id), f.Key.ToString("X12"), group.IsRecovering)).ToArray()
            : [new EmulatorCaptureKey(Prefix(id), "", group.IsRecovering)];
    }

    private bool IsCurrent(CaptureGroupId id, CaptureGroup group) =>
        _groups.TryGetValue(id, out var current) && ReferenceEquals(current, group);

    private static string Prefix(CaptureGroupId id) =>
        $"{id.Uid} {id.Sector,2}{(id.KeyType == MfKeyType.A ? 'A' : 'B')} ";

    private static string NonceFingerprint(IEnumerable<DetectionLog> logs) => string.Join('|', logs.Select(l =>
        $"{l.Block}:{l.KeyType}:{l.IsNested}:{Convert.ToHexString(l.Uid)}:{Convert.ToHexString(l.Nt)}:{Convert.ToHexString(l.Nr)}:{Convert.ToHexString(l.Ar)}"));

    private void RebuildKeyRows()
    {
        var ordered = _groups.OrderBy(g => g.Key.Uid, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Sector).ThenBy(g => g.Key.KeyType).ToArray();
        var rows = ordered.SelectMany(g => g.Value.Rows).ToArray();
        RecoveredKeys = ordered.SelectMany(g => g.Value.Rows
            .Where(r => r.Key.Length == 12)
            .Select(r => new EmulatorCaptureRecoveredKey(g.Key.Uid, g.Key.Sector, g.Key.KeyType, Convert.FromHexString(r.Key))))
            .ToArray();
        IsRecovering = ordered.Any(g => g.Value.IsRecovering);
        SetKeys(rows.Where(r => r.Key.Length == 12).Select(r => Convert.FromHexString(r.Key))
            .DistinctBy(Convert.ToHexString).ToArray(), rows);
        ResultNote = rows.Length > 0 && !HasKeys && !IsRecovering
            ? Strings.Tools_NoUniqueKey : null;
    }

    private void ResetGroups()
    {
        foreach (var group in _groups.Values) group.Cancellation.Cancel();
        _groups.Clear();
        _lastNonces = null;
    }

    /// <summary>Stops any background key recovery without discarding already captured counts or keys.</summary>
    public void CancelRecovery()
    {
        var changed = false;
        foreach (var (id, group) in _groups)
        {
            if (!group.IsRunning && !group.IsRecovering) continue;
            group.Cancellation.Cancel();
            group.PendingLogs = null;
            group.IsRunning = false;
            group.IsRecovering = false;
            UpdateGroupRows(id, group);
            changed = true;
        }
        if (changed) RebuildKeyRows();
    }

    private Task ClearCollectionAsync() => RunAwakeAsync(async () =>
    {
        var client = _client() ?? throw new InvalidOperationException(Strings.Common_ConnectFirst);
        var enabled = CollectionEnabled;
        Clear();
        await client.WithSlotLockAsync(async () =>
        {
            await client.SetActiveSlotAsync(_slot);
            if (IsMifare)
            {
                await client.SetMf1DetectionEnableAsync(false);
                if (enabled)
                {
                    await client.SetMf1DetectionEnableAsync(true);
                    await client.SetDeviceModeAsync(DeviceMode.Tag);
                }
            }
            else
            {
                await client.SetMf0DetectionEnableAsync(false);
                if (enabled) await client.SetMf0DetectionEnableAsync(true);
            }
        });
    });

    /// <summary>Forget the collection after saving with detection disabled, including pending results.</summary>
    public void Clear()
    {
        _collectionVersion++;
        ResetGroups();
        RecoveredKeys = [];
        IsRecovering = false;
        SetCount(0);
        SetKeys([]);
        ClearMessages();
    }

    internal static Task<IReadOnlyList<(DetectionLog Log, ulong Key)>> RecoverKeysAsync(
        IReadOnlyList<DetectionLog> logs, IKeyRecoveryEngine engine, CancellationToken ct = default) =>
        Mfkey32Recovery.RecoverAllAsync(logs, engine, ct);

    private void SetCount(int count)
    {
        Count = count;
        this.RaisePropertyChanged(nameof(HasCapturedValues));
        this.RaisePropertyChanged(nameof(CountValue));
    }

    private void SetKeys(IReadOnlyList<byte[]> keys, IReadOnlyList<EmulatorCaptureKey>? rows = null)
    {
        _keys = keys;
        KeyRows = rows ?? keys.Select(k => new EmulatorCaptureKey("", Convert.ToHexString(k))).ToArray();
        ResultNote = null;
        this.RaisePropertyChanged(nameof(HasKeys));
        this.RaisePropertyChanged(nameof(HasKeyRows));
        this.RaisePropertyChanged(nameof(KeysText));
        this.RaisePropertyChanged(nameof(Results));
    }

    // Rebuilt when the menu opens, so dictionary edits need no subscription tied to a closed slot editor.
    public void RebuildKeysTargets() => RunAsyncOrSyncInTests(RebuildKeysTargetsAsync);

    private async Task RebuildKeysTargetsAsync()
    {
        KeysTargets.Clear();
        if (_dictionaries.IsReady)
        {
            var summaries = await _dictionaries.GetAllSummariesAsync();
            foreach (var summary in summaries)
                KeysTargets.Add(new KeysTargetViewModel(new DictionaryItemViewModel(summary),
                    AsyncCommand(() => AddKeysToAsync(summary))));
        }
        this.RaisePropertyChanged(nameof(HasKeysTargets));
    }

    private async Task AddKeysToAsync(DictionarySummary dictionary)
    {
        if (!HasKeys || !_dictionaries.IsReady) return;
        try
        {
            var added = await _dictionaries.AppendKeysAsync(dictionary.Id, _keys);
            var name = string.IsNullOrWhiteSpace(dictionary.Name) ? Strings.Common_Untitled : dictionary.Name;
            if (added == 0) { Notify(string.Format(Strings.Cards_KeysAlreadyInDictionary, name)); return; }
            Notify(string.Format(Strings.Cards_KeysAddedTo, Loc.Plural(Strings.Plural_Keys, added), name));
        }
        catch (Exception ex) { ReportError(ex.Message); }
    }

    private async Task SaveToNewDictionaryAsync()
    {
        if (!HasKeys || !_dictionaries.IsReady) return;
        try
        {
            var basis = $"{string.Format(Strings.Slots_SlotN, _slot)} · {(IsMifare ? "mfkey32" : "NTAG")}";
            var name = await _dictionaries.FreeNameAsync(basis);
            await _dictionaries.AddAsync(new KeyDictionary { Name = name, Keys = _keys.Select(k => k.ToArray()).ToList() });
            Notify(string.Format(Strings.Cards_KeysSavedToNewDictionary, Loc.Plural(Strings.Plural_Keys, _keys.Count), name));
        }
        catch (Exception ex) { ReportError(ex.Message); }
    }

    private Task SaveToFileAsync() => RunAsync(async () =>
    {
        if (KeysText is not { } text) return;
        var name = await StorageService.SaveAsync(Strings.Cards_ExportKeysTitle,
            $"slot-{_slot}-{(IsMifare ? "mfkey32" : "ntag")}.dic", Encoding.UTF8.GetBytes(text), "dic");
        if (name is not null) Notify(string.Format(Strings.Common_SavedFile, name));
    });

    public void NotifyKeysCopied() => Notify(string.Format(Strings.Cards_KeysCopied, Loc.Plural(Strings.Plural_Keys, _keys.Count)));
}
