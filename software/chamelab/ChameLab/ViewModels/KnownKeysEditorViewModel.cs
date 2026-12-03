using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Threading;
using ChameLab.Collections;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>A choice in the type filter: one family, or every card when <see cref="Family"/> is null.</summary>
public sealed record KnownCardFamilyOption(KnownCardFamily? Family)
{
    public string Name => Family?.DisplayName() ?? Strings.Dictionaries_AllCardTypes;
    public override string ToString() => Name;
}

/// <summary>A choice of a card's exact type; null when it isn't known.</summary>
public sealed record KnownCardTagOption(TagSpecificType? Tag)
{
    public string Name => Tag?.DisplayName() ?? Strings.Dictionaries_CardTypeUnknown;
    public override string ToString() => Name;
}

public sealed class KnownCardViewModel : ViewModelBase
{
    private readonly TagSpecificType? _storedTag;
    private readonly KnownCardTagOption _baselineTag;
    private string _baselinePassword = "";
    private int _summaryKeyCount;
    private DictionaryEditorViewModel? _form;
    private bool _loaded;
    private string _password = "";

    public KnownCardViewModel(KnownCardSummary summary)
    {
        Family = summary.Family;
        Uid = summary.UidHex;
        _storedTag = summary.Tag;
        CardNames = summary.CardNames;
        _summaryKeyCount = summary.KeyCount;
        TagOptions = [new(null), .. summary.Family.Tags().Select(t => new KnownCardTagOption(t))];
        var tag = summary.Tag ?? summary.EffectiveTag;
        _baselineTag = TagOptions.First(o => o.Tag == tag);
        SelectedTag = _baselineTag;
        _baselinePassword = "";
    }

    public KnownCardViewModel(KnownCard card, string cardNames = "", TagSpecificType? effectiveTag = null)
    {
        Family = card.Family;
        Uid = card.Uid;
        _storedTag = card.Tag;
        CardNames = cardNames;
        _summaryKeyCount = card.Keys.Count;
        TagOptions = [new(null), .. card.Family.Tags().Select(t => new KnownCardTagOption(t))];
        var tag = card.Tag ?? effectiveTag;
        _baselineTag = TagOptions.First(o => o.Tag == tag);
        SelectedTag = _baselineTag;
        ApplyLoadedCard(card);
    }

    public KnownCardFamily Family { get; }
    public string Uid { get; }
    public KnownCardId Id => new(Family, Uid);
    public string DisplayUid => Hex.Spaced(Convert.FromHexString(Uid));
    public string CardNames { get; }
    public bool HasCardNames => CardNames.Length > 0;
    public string CardNamesText => HasCardNames ? $"({CardNames})" : "";

    public bool IsClassic => Family == KnownCardFamily.MifareClassic;
    public bool HasPassword => !IsClassic;
    public bool IsLoaded => _loaded;

    public async Task LoadAsync(KnownCardKeys known, CancellationToken ct = default)
    {
        if (_loaded) return;
        var card = await known.GetCardAsync(Id, ct);
        if (ct.IsCancellationRequested || card is null || _loaded) return;
        ApplyLoadedCard(card);
    }

    private void ApplyLoadedCard(KnownCard card)
    {
        _loaded = true;
        _summaryKeyCount = card.Keys.Count;
        if (IsClassic)
        {
            var form = new DictionaryEditorViewModel(new KeyDictionary { Name = card.Uid, Keys = card.Keys.ToList() });
            form.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DictionaryEditorViewModel.KeyCountText))
                    this.RaisePropertyChanged(nameof(SummaryText));
                if (e.PropertyName == nameof(DictionaryEditorViewModel.IsDirty))
                    this.RaisePropertyChanged(nameof(IsDirty));
            };
            Form = form;
        }
        _baselinePassword = card.Password is { } pwd ? Hex.Spaced(pwd) : "";
        _password = _baselinePassword;
        this.RaisePropertyChanged(nameof(Password));
        this.RaisePropertyChanged(nameof(PasswordError));
        this.RaisePropertyChanged(nameof(SummaryText));
        this.RaisePropertyChanged(nameof(IsDirty));
        this.RaisePropertyChanged(nameof(IsLoaded));
    }

    /// <summary>The exact type when known (“MIFARE Classic 1K”), otherwise the family.</summary>
    public string TypeText => Family switch
    {
        // A T55XX broadcasts another card's format; show both.
        KnownCardFamily.T55xx => SelectedTag.Tag is { } t ? $"{Family.DisplayName()} · {t.DisplayName()}" : Family.DisplayName(),
        _ => SelectedTag.Tag?.DisplayName() ?? Family.DisplayName(),
    };

    /// <summary>The type in a few letters, for the list row (“MFC 1K”, “NTAG215”, “EM”).</summary>
    public string ShortTypeText => Family.ShortName(SelectedTag.Tag);

    public IReadOnlyList<KnownCardTagOption> TagOptions { get; }

    public KnownCardTagOption SelectedTag
    {
        get;
        set
        {
            // The list deselects (and writes null) while its items are replaced.
            if (value is null) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(TypeText));
            this.RaisePropertyChanged(nameof(ShortTypeText));
            this.RaisePropertyChanged(nameof(IsDirty));
        }
    } = null!;

    /// <summary>MIFARE Classic keys, one per row; null for password cards or before selected load.</summary>
    public DictionaryEditorViewModel? Form
    {
        get => _form;
        private set => this.RaiseAndSetIfChanged(ref _form, value);
    }

    /// <summary>The NTAG / T55XX password, as hex.</summary>
    public string Password
    {
        get => _password;
        set
        {
            this.RaiseAndSetIfChanged(ref _password, value);
            this.RaisePropertyChanged(nameof(PasswordError));
            this.RaisePropertyChanged(nameof(IsDirty));
        }
    }

    public string? PasswordError => !HasPassword || !_loaded || ParsePassword() is not null ? null : Strings.Common_Password4Bytes;

    private byte[]? ParsePassword() => Hex.TryParse(_password, out var pwd) && pwd.Length == 4 ? pwd : null;

    public string SummaryText => IsClassic
        ? Loc.Plural(Strings.Plural_KnownKeys, Form is { } f ? f.Build().Count : _summaryKeyCount)
        : Strings.Dictionaries_KnownPassword;

    public bool IsDirty => SelectedTag != _baselineTag
        || (Form?.IsDirty ?? false)
        || (HasPassword && _loaded && _password != _baselinePassword);

    /// <summary>Needs writing on Save: edited, or a type found in the card library that isn't stored yet.</summary>
    public bool NeedsSave => IsDirty || SelectedTag.Tag != _storedTag;

    public KnownCard Build() => new(Family, Uid, SelectedTag.Tag,
        Form?.Build().Keys ?? (IReadOnlyList<byte[]>)Array.Empty<byte[]>(),
        HasPassword ? ParsePassword() ?? throw new FormatException(
            $"{DisplayUid}: {Strings.Common_Password4Bytes}") : null);
}

/// <summary>A working copy: switching cards keeps edits; only Save writes to the store.</summary>
public sealed class KnownKeysEditorViewModel : ViewModelBase
{
    private readonly KnownCardKeys _known;
    private readonly Dictionary<KnownCardId, KnownCardViewModel> _cache = new();
    private readonly HashSet<KnownCardId> _deleted = new();
    private string? _filter;
    private KnownCardFamilyOption _family;
    private KnownCardViewModel? _selected;
    private int _totalLibraryCount;
    private CancellationTokenSource? _rebuildCts;
    private CancellationTokenSource? _loadSelectedCts;

    internal Task PendingRefresh { get; private set; } = Task.CompletedTask;

    public KnownKeysEditorViewModel(KnownCardKeys known, CardLibrary cards)
    {
        _ = cards;
        _known = known;
        FamilyOptions = [new(null), .. KnownCardFamilies.All.Select(f => new KnownCardFamilyOption(f))];
        _family = FamilyOptions[0];
        DeleteCardCommand = ReactiveCommand.Create(DeleteSelected,
            this.WhenAnyValue(x => x.Selected).Select(x => x is not null));
        _known.StateChanged += OnStoreStateChanged;
        if (_known.IsReady) Reset();
    }

    public BulkObservableCollection<KnownCardViewModel> Cards { get; } = new();

    public KnownCardViewModel? Selected
    {
        get => _selected;
        set
        {
            if (ReferenceEquals(value, _selected)) return;
            this.RaiseAndSetIfChanged(ref _selected, value);
            if (value is not null && !value.IsLoaded)
            {
                _loadSelectedCts?.Cancel();
                _loadSelectedCts?.Dispose();
                var cts = _loadSelectedCts = new CancellationTokenSource();
                RunAsyncOrSyncInTests(() => value.LoadAsync(_known, cts.Token));
            }
        }
    }

    public string? Filter
    {
        get => _filter;
        set { this.RaiseAndSetIfChanged(ref _filter, value); Rebuild(); }
    }

    public IReadOnlyList<KnownCardFamilyOption> FamilyOptions { get; }

    /// <summary>The card type the list shows; “All types” shows every card.</summary>
    public KnownCardFamilyOption FamilyFilter
    {
        get => _family;
        set
        {
            if (value is null) return;
            this.RaiseAndSetIfChanged(ref _family, value);
            Rebuild();
        }
    }

    public bool IsDirty => _deleted.Count > 0 || _cache.Values.Any(i => i.IsDirty);
    public bool NoMatches => _known.IsReady && Cards.Count == 0 && _totalLibraryCount > _deleted.Count;
    public bool HasNoCards => _known.IsReady && _totalLibraryCount <= _deleted.Count;
    public ICommand DeleteCardCommand { get; }

    private void OnStoreStateChanged()
    {
        if (!_known.IsReady) return;
        DispatchOrRun(() => _ = ResetAsync());
    }

    private void Rebuild() =>
        RunAsyncOrSyncInTests(() => PendingRefresh = RebuildAsync());

    public async Task RebuildAsync()
    {
        if (!_known.IsReady)
        {
            Cards.Clear();
            Selected = null;
            _totalLibraryCount = 0;
            this.RaisePropertyChanged(nameof(NoMatches));
            this.RaisePropertyChanged(nameof(HasNoCards));
            return;
        }

        _rebuildCts?.Cancel();
        _rebuildCts?.Dispose();
        var cts = _rebuildCts = new CancellationTokenSource();
        var ct = cts.Token;
        var prevSelectedId = Selected?.Id;

        try
        {
            var query = new KnownCardQuery(_family.Family, _filter);
            var page = await _known.QueryPageAsync(query, 0, int.MaxValue, ct);
            if (ct.IsCancellationRequested) return;

            _totalLibraryCount = page.TotalLibraryCount;

            var rebuilt = new List<KnownCardViewModel>(page.Items.Count);
            foreach (var summary in page.Items)
            {
                if (_deleted.Contains(summary.Id)) continue;
                if (!_cache.TryGetValue(summary.Id, out var vm))
                {
                    vm = new KnownCardViewModel(summary);
                    vm.PropertyChanged += OnItemChanged;
                    _cache[summary.Id] = vm;
                }
                rebuilt.Add(vm);
            }
            Cards.ReplaceAll(rebuilt);

            var next = (prevSelectedId is { } pid ? Cards.FirstOrDefault(c => c.Id == pid) : null)
                ?? Cards.FirstOrDefault();
            Selected = next;
            this.RaisePropertyChanged(nameof(NoMatches));
            this.RaisePropertyChanged(nameof(HasNoCards));
        }
        catch (OperationCanceledException) { }
    }

    private void DeleteSelected()
    {
        if (Selected is not { } item) return;
        var idx = Cards.IndexOf(item);
        _deleted.Add(item.Id);
        _cache.Remove(item.Id);
        Cards.Remove(item);
        if (Cards.Count > 0)
            Selected = Cards[Math.Min(idx, Cards.Count - 1)];
        else
            Selected = null;
        this.RaisePropertyChanged(nameof(IsDirty));
        this.RaisePropertyChanged(nameof(NoMatches));
        this.RaisePropertyChanged(nameof(HasNoCards));
    }

    public void Reset() => RunAsyncOrSyncInTests(ResetAsync);

    public async Task ResetAsync()
    {
        foreach (var item in _cache.Values) item.PropertyChanged -= OnItemChanged;
        _cache.Clear();
        _deleted.Clear();
        _selected = null;
        this.RaisePropertyChanged(nameof(Selected));
        await RebuildAsync();
        this.RaisePropertyChanged(nameof(IsDirty));
    }

    private void OnItemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(KnownCardViewModel.IsDirty))
            this.RaisePropertyChanged(nameof(IsDirty));
    }

    public void Save() => RunAsyncOrSyncInTests(SaveAsync);

    public async Task SaveAsync()
    {
        if (!_known.IsReady) return;
        var candidates = _cache.Values.Where(i => i.NeedsSave).ToArray();
        foreach (var item in candidates)
            await item.LoadAsync(_known);
        var changed = candidates.Select(i => i.Build()).ToArray();
        if (changed.Length > 0 || _deleted.Count > 0)
            await _known.ApplyEditsAsync(changed, _deleted);
        await ResetAsync();
    }
}
