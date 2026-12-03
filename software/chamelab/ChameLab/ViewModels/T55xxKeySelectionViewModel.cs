using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

/// <summary>The same saved T55xx dictionary choices in Tools and the card writer.</summary>
public sealed class T55xxKeySelectionViewModel : ViewModelBase
{
    private readonly DictionaryLibrary _library;
    private readonly List<IDisposable> _subscriptions = [];
    private CancellationTokenSource? _refreshCts;
    private bool _pendingRefresh;
    private readonly string _builtInId;
    private readonly IReadOnlyList<byte[]> _builtInKeys;

    public T55xxKeySelectionViewModel(DictionaryLibrary library, bool em4305 = false)
    {
        _library = library;
        _builtInId = em4305 ? "em4305-built-in" : "t55xx-built-in";
        _builtInKeys = em4305 ? [new byte[4], .. ChameleonClient.DefaultT55xxOldKeys] : ChameleonClient.DefaultT55xxOldKeys;
        library.Changed += () => DispatchOrRun(Refresh);
        library.StateChanged += () =>
        {
            if (_library.IsReady && (_pendingRefresh || Sources.Count <= 2))
                DispatchOrRun(Refresh);
        };
        Refresh();
    }

    public ObservableCollection<DumpKeySourceViewModel> Sources { get; } = [];
    public int Count { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string CountText => Count == 0 ? Strings.Cards_NoKeysSelected : Loc.Plural(Strings.Plural_UniqueKeys, Count);

    public IReadOnlyList<byte[]> BuildKeys()
    {
        IReadOnlyList<byte[]> keys = Array.Empty<byte[]>();
        RunAsyncOrSyncInTests(async () => keys = await BuildKeysAsync());
        return keys;
    }

    public async Task<IReadOnlyList<byte[]>> BuildKeysAsync(CancellationToken ct = default)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keys = new List<byte[]>();
        var dictIds = new List<string>();
        foreach (var source in Sources)
        {
            if (!source.IsSelected) continue;
            if (source.IsKnownCardKeys)
            {
                if (_library.IsReady)
                    foreach (var k in await _library.KnownKeys.AllT55xxPasswordsAsync(ct))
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
        if (dictIds.Count > 0 && _library.IsReady)
        {
            foreach (var k in await _library.GetKeysFromDictionariesAsync(dictIds, 4, ct))
                if (seen.Add(Convert.ToHexString(k))) keys.Add(k);
        }
        return keys;
    }

    /// <summary>Whether the learned card passwords are in play (also prepends the scanned tag's own).</summary>
    public bool IncludeKnownCardKeys => Sources.Any(s => s.IsKnownCardKeys && s.IsSelected);

    public void Refresh() => RunAsyncOrSyncInTests(RefreshAsync);

    public async Task RefreshAsync()
    {
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        var cts = _refreshCts = new CancellationTokenSource();
        var ct = cts.Token;

        foreach (var subscription in _subscriptions) subscription.Dispose();
        _subscriptions.Clear();
        Sources.Clear();

        if (!_library.IsReady)
        {
            _pendingRefresh = true;
            Add(KnownCardKeys.Id, KnownCardKeys.Name, 0);
            Add(_builtInId, Strings.Common_BuiltInKeys, _builtInKeys, separatorAfter: true);
            await UpdateCountAsync(ct);
            return;
        }

        _pendingRefresh = false;
        try
        {
            var counts = await _library.KnownKeys.GetCountsAsync(ct);
            var summaries = await _library.GetAllSummariesAsync(requiredKeyLength: 4, ct);
            if (ct.IsCancellationRequested) return;

            Add(KnownCardKeys.Id, KnownCardKeys.Name, counts.T55xxPasswordCount);
            Add(_builtInId, Strings.Common_BuiltInKeys, _builtInKeys, separatorAfter: true);
            foreach (var dict in summaries)
                Add(dict.Id, string.IsNullOrWhiteSpace(dict.Name) ? Strings.Common_Untitled : dict.Name,
                    dict.KeyCount, dict.Color, folder: dict.Folder);
            await UpdateCountAsync(ct);
        }
        catch (OperationCanceledException) { }
    }

    private void Add(string id, string name, IReadOnlyList<byte[]> keys, string? color = null, bool separatorAfter = false,
        string folder = "") =>
        AddSource(new DumpKeySourceViewModel(id, name, keys, KeySourceSelection.IsSelected(id), color, separatorAfter, folder), id);

    private void Add(string id, string name, int keyCount, string? color = null, bool separatorAfter = false,
        string folder = "") =>
        AddSource(new DumpKeySourceViewModel(id, name, keyCount, KeySourceSelection.IsSelected(id), color, separatorAfter, folder), id);

    private void AddSource(DumpKeySourceViewModel source, string id)
    {
        Sources.Add(source);
        _subscriptions.Add(source.WhenAnyValue(x => x.IsSelected).Skip(1).Subscribe(selected =>
        {
            KeySourceSelection.SetSelected(id, selected);
            UpdateCount();
        }));
    }

    private void UpdateCount() => RunAsyncOrSyncInTests(() => UpdateCountAsync(_refreshCts?.Token ?? CancellationToken.None));

    private async Task UpdateCountAsync(CancellationToken ct = default)
    {
        var snapshot = Sources.ToArray();
        var extraKeys = new List<byte[]>();
        var dictIds = new List<string>();
        foreach (var source in snapshot)
        {
            if (!source.IsSelected) continue;
            if (source.IsKnownCardKeys)
            {
                if (_library.IsReady)
                    extraKeys.AddRange(await _library.KnownKeys.AllT55xxPasswordsAsync(ct));
                if (ct.IsCancellationRequested) return;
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
        var count = _library.IsReady && dictIds.Count > 0
            ? await _library.CountUniqueKeysAsync(dictIds, 4, extraKeys, ct)
            : extraKeys.Where(k => k.Length == 4).DistinctBy(Convert.ToHexString).Count();
        if (ct.IsCancellationRequested) return;
        Count = count;
        this.RaisePropertyChanged(nameof(CountText));
    }
}
