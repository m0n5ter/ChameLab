using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Media;
using ChameLab.Behaviors;
using ChameLab.Converters;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

/// <summary>Presents paginated storage through the same card section as legacy LF slots.</summary>
public sealed class ProfileSlotListViewModel : SlotCardSectionViewModel, IReorderableList, IDoubleClickList
{
    private readonly StoredProfilesViewModel _store;
    private readonly SlotSideViewModel _side;
    private readonly CardLibrary _library;
    private readonly Action<CardSave> _open;
    private readonly Action _changed;
    private readonly Func<string>? _saveFolder;
    private readonly Action<CardSave, CardSave>? _compare;
    private bool _syncing;
    private SlotCardViewModel? _selectedCard;
    private SlotCardViewModel? _revealCard;
    private CancellationTokenSource? _selectionRead;
    internal bool DeferRead { get; set; }

    public ProfileSlotListViewModel(StoredProfilesViewModel store, SlotSideViewModel side, CardLibrary library,
        Action<CardSave> open, Action changed, Func<string>? saveFolder = null, Action<CardSave, CardSave>? compare = null)
    {
        _store = store; _side = side; _library = library; _open = open; _changed = changed;
        _saveFolder = saveFolder; _compare = compare;
        store.Cards.CollectionChanged += OnCardsChanged;
        store.CardAdded += source =>
        {
            _revealCard = Cards.OfType<ProfileSlotCardViewModel>().FirstOrDefault(row => ReferenceEquals(row.Source, source));
            this.RaisePropertyChanged(nameof(RevealCard));
        };
        store.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(store.CanAdd))
                foreach (var row in Cards) row.RaiseCanAdd();
            switch (args.PropertyName)
            {
                case nameof(store.Selected):
                    SyncSelection();
                    break;
                case nameof(store.IsBusy): this.RaisePropertyChanged(nameof(IsBusy)); break;
                case nameof(store.IsDirty): this.RaisePropertyChanged(nameof(HasPendingChanges)); break;
                case nameof(store.CanAdd): this.RaisePropertyChanged(nameof(CanAdd)); break;
                case nameof(store.CanReorder): this.RaisePropertyChanged(nameof(CanReorder)); break;
                case nameof(store.Error): this.RaisePropertyChanged(nameof(Error)); break;
                case nameof(store.CanSave): this.RaisePropertyChanged(nameof(CanSave)); break;
            }
        };
        foreach (var source in store.Cards) Cards.Add(CreateRow(source));
        SyncSelection();
    }

    public override string Label => _side.Label;
    public override bool IsHf => _side.IsHf;
    public override bool IsLf => _side.IsLf;
    public override string Band => _side.Band;
    public override bool ShowCount => true;
    public override string CountLabel => Cards.Count.ToString();
    public override ObservableCollection<SlotCardViewModel> Cards { get; } = [];
    public override CardParserResultsViewModel ParserResults { get; } = new();
    public override SlotCardViewModel? RevealCard => _revealCard;
    public override bool CanAdd => _store.CanAdd;
    public override bool CanReorder => Cards.Count > 1;
    public override bool IsBusy => _store.IsBusy;
    public override bool HasPendingChanges => _store.IsDirty;
    public override string? Error => _store.Error;
    public override ICommand RetrySaveCommand => _store.SaveCommand;
    public override bool CanSave => _store.CanSave;
    public override ICommand AddCommand => _store.AddCommand;
    public bool IsReordering { get; private set; }

    public override SlotCardViewModel? SelectedCard
    {
        get => _selectedCard;
        set
        {
            if (_syncing || value is not ProfileSlotCardViewModel row || !Cards.Contains(row)) return;
            if (ReferenceEquals(_store.Selected, row.Source)) return;
            _store.Selected = row.Source;
        }
    }

    private ProfileSlotCardViewModel CreateRow(StoredProfileRow source) =>
        new(this, source, _store, _library, ParserResults, _open, _saveFolder, _compare);

    private void SyncSelection()
    {
        var next = Cards.OfType<ProfileSlotCardViewModel>()
            .FirstOrDefault(row => ReferenceEquals(row.Source, _store.Selected));
        if (ReferenceEquals(_selectedCard, next)) return;
        var hadSelected = _selectedCard is not null;
        if (_selectedCard is ProfileSlotCardViewModel previous) previous.Source.PropertyChanged -= OnSelectedChanged;
        CancelRead();
        _selectedCard = next;
        if (next is not null) next.Source.PropertyChanged += OnSelectedChanged;
        LoadSelection();
        this.RaisePropertyChanged(nameof(SelectedCard));
        if (hadSelected != (_selectedCard is not null))
            this.RaisePropertyChanged(nameof(HasSelectedCard));
    }

    private void OnSelectedChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(StoredProfileRow.HasData)) LoadSelection();
    }

    internal void CancelRead()
    {
        if (_selectionRead is null) return;
        if (_selectedCard is { } row) row.IsReading = false;
        _selectionRead.Cancel();
        _selectionRead.Dispose();
        _selectionRead = null;
    }

    internal void LoadSelection()
    {
        CancelRead();
        if (DeferRead) return;
        var next = _selectedCard as ProfileSlotCardViewModel;
        ParserResults.ScheduleParse(next is { HasReadCard: true } ? next.Card : null);
        if (next is { HasReadCard: false })
        {
            _selectionRead = new CancellationTokenSource();
            _ = LoadSelectedAsync(next, _selectionRead.Token);
        }
    }

    private async Task LoadSelectedAsync(ProfileSlotCardViewModel row, CancellationToken ct)
    {
        row.IsReading = true;
        try { await _store.EnsureDataAsync(row.Source, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { if (!ct.IsCancellationRequested) row.IsReading = false; }
    }

    private void OnCardsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        _syncing = true;
        try
        {
            if (args.Action == NotifyCollectionChangedAction.Move) Cards.Move(args.OldStartingIndex, args.NewStartingIndex);
            else if (args.Action == NotifyCollectionChangedAction.Reset) Cards.Clear();
            else
            {
                if (args.OldItems is { } removed)
                    for (var i = 0; i < removed.Count; i++) Cards.RemoveAt(args.OldStartingIndex);
                if (args.NewItems is { } added)
                    for (var i = 0; i < added.Count; i++) Cards.Insert(args.NewStartingIndex + i, CreateRow((StoredProfileRow)added[i]!));
            }
        }
        finally { _syncing = false; }
        if (_revealCard is not null && !Cards.Contains(_revealCard))
        {
            _revealCard = null;
            this.RaisePropertyChanged(nameof(RevealCard));
        }
        SyncSelection();
        RefreshState();
    }

    private void RefreshState()
    {
        foreach (var row in Cards.OfType<ProfileSlotCardViewModel>()) row.RefreshCanUse();
        foreach (var name in new[] { nameof(HasCards), nameof(CountLabel),
                     nameof(CanAdd), nameof(CanReorder) }) this.RaisePropertyChanged(name);
    }

    public void OnLibraryChanged() { foreach (var row in Cards.OfType<ProfileSlotCardViewModel>()) row.Refresh(); }

    internal async Task EnsureLoadedAsync()
    {
        var rows = Cards.OfType<ProfileSlotCardViewModel>().Where(row => row.HasReadCard);
        await Task.WhenAll(rows.Select(row => row.WaitForMatchAsync()));
        if (SelectedCard is ProfileSlotCardViewModel { HasReadCard: true } selected)
            await ParserResults.ParseAsync(selected.Card);
    }
    public IList ReorderItems => Cards;
    public string ReorderKey(object item) => ((ProfileSlotCardViewModel)item).Source.GetHashCode().ToString();
    public void OpenItem(object item) => SelectedCard = (SlotCardViewModel)item;
    public void DoubleClickItem(object item) => ((SlotCardViewModel)item).OpenCommand.Execute(null);
    public void MoveItem(int from, int to) { IsReordering = true; _store.MoveItem(from, to); }
    public void CommitOrder() { IsReordering = false; _changed(); }
}

public sealed class ProfileSlotCardViewModel : SlotCardViewModel
{
    private readonly StoredProfilesViewModel _store;
    private readonly CardLibrary _library;
    private CardSave _card;
    private CardSave? _match;
    private SlotCardMatchKind _kind;
    private bool _customFrequency;
    private Task _matchTask = Task.CompletedTask;
    private static readonly LfFrequencyPreset CustomFrequency = new(0, Strings.Cards_FrequencyCustom);

    internal ProfileSlotCardViewModel(SlotCardSectionViewModel section, StoredProfileRow source, StoredProfilesViewModel store,
        CardLibrary library, CardParserResultsViewModel parserResults, Action<CardSave> open, Func<string>? folder,
        Action<CardSave, CardSave>? compare) : base(section)
    {
        Source = source; _store = store; _library = library; _card = source.Preview();
        ParserResults = parserResults;
        _customFrequency = LfFrequencies.FindPreset(FrequencyHz) is null;
        OpenCommand = AsyncCommand(async () =>
        {
            if (!await store.EnsureDataAsync(source)) return;
            await _matchTask;
            open(_match ?? _card.Clone());
        });
        RemoveCommand = ReactiveCommand.Create(() => store.Remove(source));
        UseCommand = ReactiveCommand.Create(() =>
        {
            store.Selected = source;
            store.UseCommand.Execute(null);
        });
        SaveCommand = AsyncCommand(async () =>
        {
            if (!library.IsReady || !await store.EnsureDataAsync(source)) return;
            await _matchTask;
            var copy = _card.Clone();
            if (_match is null && source.Meta is { HasGuid: true } meta)
                copy.Id = meta.CardId!.Value.ToString();
            copy.Name = await library.FreeNameAsync(Title);
            var target = folder?.Invoke();
            copy.Folder = string.IsNullOrEmpty(target) ? string.Empty : await library.FindFolderAsync(target) ?? string.Empty;
            await library.AddAsync(copy);
            section.OnCardSaved(copy);
            await RefreshAsync();
        });
        UpdateCommand = AsyncCommand(async () =>
        {
            if (_match is null || await library.GetCardAsync(_match.Id) is not { } saved) return;
            var updated = _card.Clone(); updated.Id = saved.Id; updated.Name = saved.Name;
            updated.Folder = saved.Folder; updated.Color = saved.Color;
            await library.UpdateAsync(updated);
            await RefreshAsync();
        });
        CompareCommand = ReactiveCommand.Create(() => { if (_match is not null) compare?.Invoke(_match, _card.Clone()); });
        source.PropertyChanged += (_, args) =>
        {
            RefreshState();
            if (args.PropertyName == nameof(StoredProfileRow.HasData))
            {
                _card = source.Preview();
                _match = null;
                _kind = SlotCardMatchKind.Unknown;
                this.RaisePropertyChanged(nameof(HasReadCard));
                this.RaisePropertyChanged(nameof(Title));
                this.RaisePropertyChanged(nameof(ColorBrush));
                this.RaisePropertyChanged(nameof(HasMatch));
                this.RaisePropertyChanged(nameof(HasChangedMatch));
                Refresh();
            }
            if (args.PropertyName == nameof(StoredProfileRow.Meta))
            {
                if (source.PreferredName is { } name) _card.Name = name;
                if (ProfileMetadata.NormalizeColor(source.Meta?.Color) is { } color) _card.Color = color;
                this.RaisePropertyChanged(nameof(Title));
                this.RaisePropertyChanged(nameof(ColorBrush));
            }
        };
        if (source.InitialMatch is { } initialMatch)
        {
            _match = initialMatch.Card;
            _kind = initialMatch.Kind;
        }
        else
        {
            Refresh();
        }
    }

    internal StoredProfileRow Source { get; }
    internal CardSave Card => _card;
    public override string Title => _match?.Name
        ?? (Source.Meta?.CardId is { } id ? _library.FindNameById(id.ToString()) : null)
        ?? _card.Name;
    public override string Subtitle => $"{_card.Tag.DisplayName()} · {(_card.Sense == Protocol.TagSenseType.Hf ? "UID" : "ID")} {Hex.Spaced(_card.Uid)}";
    public override IBrush ColorBrush => HexBrushConverter.Brush(_match?.Color
        ?? (Source.Meta?.CardId is { } id ? _library.FindColorById(id.ToString()) : null)
        ?? _card.Color) ?? Brushes.OrangeRed;
    public override bool HasReadCard => Source.HasData;
    public override bool HasMatch => _match is not null;
    public override bool IsFullMatch => _kind == SlotCardMatchKind.Full;
    public override bool IsDataChanged => _kind == SlotCardMatchKind.DataChanged;
    public override bool IsKeysChanged => _kind == SlotCardMatchKind.DataAndKeysChanged;
    public override bool HasChangedMatch => HasMatch && (IsDataChanged || IsKeysChanged);
    public override string MatchStatus => _kind switch
    {
        SlotCardMatchKind.Full => Strings.Slots_MatchFull,
        SlotCardMatchKind.DataChanged => Strings.Slots_MatchDataChanged,
        SlotCardMatchKind.DataAndKeysChanged => Strings.Slots_MatchKeysChanged,
        _ => Strings.Slots_MatchUnknown,
    };
    public override string EditLabel => Strings.Slots_Edit;
    public override string EditTip => HasMatch ? Strings.Slots_EditSaved : Strings.Slots_Edit;
    public override string SaveLabel => HasMatch ? Strings.Slots_Copy : Strings.Common_Save;
    public override string SaveTip => HasMatch ? Strings.Slots_SaveCopy : Strings.Common_Save;
    public override ICommand OpenCommand { get; }
    public override ICommand SaveCommand { get; }
    public override ICommand RemoveCommand { get; }
    public override bool CanUse => _store.Cards.Count > 1 && !Source.IsActive;
    public override ICommand UseCommand { get; }
    public override ICommand UpdateCommand { get; }
    public override ICommand CompareCommand { get; }
    public override bool IsCurrentCycleCard => Source.IsActive;
    public override string SizeLabel => Source.Size;
    public override CardParserResultsViewModel ParserResults { get; }
    private int FrequencyHz => (int)(Source.FrequencyKHz * 1000);
    public override bool SupportsFrequency => Source.IsLf;
    public override string FrequencyPrefix => Source.IsLf && FrequencyHz != LfFrequencies.DefaultHz ? LfFrequencies.FormatKHz(FrequencyHz) : "";
    public override string FrequencyPrefixSeparator => FrequencyPrefix.Length > 0 ? " · " : "";
    public override IReadOnlyList<LfFrequencyPreset> FrequencyOptions { get; } = [.. LfFrequencies.Presets, CustomFrequency];
    public override bool IsCustomFrequency => _customFrequency;
    public override LfFrequencyPreset? SelectedFrequencyOption
    {
        get => _customFrequency ? CustomFrequency : LfFrequencies.FindPreset(FrequencyHz) ?? CustomFrequency;
        set
        {
            if (value is null) return;
            _customFrequency = value.FrequencyHz == 0;
            if (!_customFrequency) Source.FrequencyKHz = value.FrequencyHz / 1000m;
            RefreshState();
        }
    }
    public override decimal FrequencyKHz { get => Source.FrequencyKHz; set => Source.FrequencyKHz = value; }
    internal void RefreshCanUse() => this.RaisePropertyChanged(nameof(CanUse));
    internal void RefreshState()
    {
        foreach (var name in new[] { nameof(IsCurrentCycleCard), nameof(CanUse), nameof(FrequencyPrefix), nameof(FrequencyPrefixSeparator),
                     nameof(SelectedFrequencyOption), nameof(IsCustomFrequency), nameof(FrequencyKHz) }) this.RaisePropertyChanged(name);
    }
    internal void Refresh()
    {
        if (HasReadCard) RunAsyncOrSyncInTests(RefreshAsync);
        else
        {
            this.RaisePropertyChanged(nameof(Title));
            this.RaisePropertyChanged(nameof(ColorBrush));
        }
    }

    internal async Task WaitForMatchAsync()
    {
        if (await _store.EnsureDataAsync(Source)) await _matchTask;
    }
    internal Task EnsureParsedAsync() => ParserResults.ParseAsync(_card);
    internal void ScheduleParse() => ParserResults.ScheduleParse(_card);

    private Task RefreshAsync()
    {
        _matchTask = RefreshCoreAsync();
        return _matchTask;
    }

    private async Task RefreshCoreAsync()
    {
        if (_library.IsReady)
        {
            var card = _card;
            SlotCardMatch result;
            if (Source.Meta is { HasGuid: true } meta)
            {
                // Stored GUID: match strictly by ID with no content/UID fallback.
                result = await _library.FindSlotMatchByIdAsync(meta.CardId!.Value, _card);
            }
            else
            {
                result = await _library.FindSlotMatchAsync(_card, _card.Name);
            }
            if (card != _card) return;
            if (result.Card is not null) Source.AdoptLegacyLibraryMatch(result.Card);
            _match = result.Card; _kind = result.Kind;
        }
        foreach (var name in new[] { nameof(Title), nameof(ColorBrush), nameof(HasMatch), nameof(IsFullMatch), nameof(IsDataChanged),
                     nameof(IsKeysChanged), nameof(HasChangedMatch), nameof(IsUnknownCard), nameof(MatchStatus), nameof(EditTip), nameof(SaveLabel), nameof(SaveTip) })
            this.RaisePropertyChanged(name);
    }
}
