using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Media;
using ChameLab.Behaviors;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

/// <summary>The ordered LF identities. The first row is the firmware's primary card.</summary>
public sealed class LfSlotListViewModel : SlotCardSectionViewModel, IReorderableList, IDoubleClickList
{
    public sealed record SavedEntry(CardSave Card, int FrequencyHz);

    private readonly SlotSideViewModel _side;
    private readonly CardLibrary _library;
    private readonly Action _changed;
    private readonly Action<CardSave> _openCard;
    private readonly Func<string>? _saveFolder;
    private SavedEntry[] _saved = [];
    private SlotCardViewModel? _selectedCard;
    private int? _currentCycleIndex;
    private bool _syncing, _moving, _supportsCycle, _supportsFrequency;

    public LfSlotListViewModel(SlotSideViewModel side, CardLibrary library, Action changed, Action<CardSave> openCard,
        Func<string>? saveFolder = null)
    {
        _side = side;
        _library = library;
        _changed = changed;
        _openCard = openCard;
        _saveFolder = saveFolder;
        AddCommand = side.PickCommand;
        Load(false, new LfCardCycle([]));
    }

    public override string Label => _side.Label;
    public override bool IsHf => false;
    public override bool IsLf => true;
    public override string Band => _side.Band;
    public override bool ShowCount => _supportsCycle;
    public override ObservableCollection<SlotCardViewModel> Cards { get; } = [];

    private SlotCardViewModel? _revealCard;
    public override SlotCardViewModel? RevealCard => _revealCard;

    private void SetRevealCard(SlotCardViewModel? value)
    {
        if (ReferenceEquals(_revealCard, value)) return;
        _revealCard = value;
        this.RaisePropertyChanged(nameof(RevealCard));
    }

    public override bool CanReorder => Cards.Count > 1;
    public IList ReorderItems => Cards;

    public string ReorderKey(object item)
    {
        var row = (LfSlotCardViewModel)item;
        var key = Key(row.Card, row.FrequencyHz);
        var occurrence = Cards.OfType<LfSlotCardViewModel>()
            .TakeWhile(c => !ReferenceEquals(c, row))
            .Count(c => Key(c.Card, c.FrequencyHz) == key);
        return $"{key}#{occurrence}";
    }

    public void OpenItem(object item)
    {
        if (item is SlotCardViewModel card) SelectedCard = card;
    }

    public void DoubleClickItem(object item)
    {
        if (item is SlotCardViewModel { HasReadCard: true } card && card.OpenCommand.CanExecute(null))
            card.OpenCommand.Execute(null);
    }

    public void MoveItem(int from, int to)
    {
        if (from >= 0 && from < Cards.Count && to >= 0 && to < Cards.Count)
            Move((LfSlotCardViewModel)Cards[from], to - from);
    }

    public void CommitOrder() { /* Changes already notify the slot's automatic writer. */ }

    public override SlotCardViewModel? SelectedCard
    {
        get => _selectedCard;
        set
        {
            if (_moving) return;
            if (value is null && HasCards)
            {
                if (_selectedCard is not null && Cards.Contains(_selectedCard)) return;
                value = Cards[0];
            }
            if (ReferenceEquals(_selectedCard, value)) return;
            _selectedCard = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(HasSelectedCard));
        }
    }

    public string ChooseLabel => HasCards ? Strings.Slots_Add : Strings.Slots_Choose;
    public override string CountLabel => $"{Cards.Count} / 8";
    public override bool CanAdd => !HasCards || (_supportsCycle && Cards.Count < 8 && CanCycle(RowAt(0).Card, RowAt(0).FrequencyHz));
    public override ICommand AddCommand { get; }

    public bool IsDirty => !Cards.OfType<LfSlotCardViewModel>()
        .Select(c => Key(c.Card, c.FrequencyHz))
        .SequenceEqual(_saved.Select(s => Key(s.Card, s.FrequencyHz)));

    private LfSlotCardViewModel RowAt(int index) => (LfSlotCardViewModel)Cards[index];

    private static string CardKey(CardSave card) =>
        $"{(int)ChameleonClient.SlotTypeFor(card.Tag)}:{Convert.ToHexString(card.Uid)}";

    private static string Key(CardSave card, int freqHz) => Key(card.Tag, card.Uid, freqHz);

    private static string Key(TagSpecificType tag, byte[] uid, int freqHz = LfFrequencies.DefaultHz) =>
        $"{(int)ChameleonClient.SlotTypeFor(tag)}:{Convert.ToHexString(uid)}:{LfFrequencies.Normalize(freqHz)}";

    public void SetCapabilities(bool supportsCycle, bool supportsFrequency)
    {
        if (_supportsCycle == supportsCycle && _supportsFrequency == supportsFrequency) return;
        _supportsCycle = supportsCycle;
        _supportsFrequency = supportsFrequency;
        foreach (var row in Cards.OfType<LfSlotCardViewModel>())
            row.SetSupportsFrequency(supportsFrequency);
        this.RaisePropertyChanged(nameof(ShowCount));
        this.RaisePropertyChanged(nameof(CanAdd));
        foreach (var row in Cards) row.RaiseCanAdd();
    }

    public void Load(bool supportsCycle, LfCardCycle cycle, bool supportsFrequency = false, int? currentIndex = null)
    {
        SetRevealCard(null);
        _supportsCycle = supportsCycle;
        _supportsFrequency = supportsFrequency;
        _currentCycleIndex = currentIndex;
        Cards.Clear();
        _selectedCard = null;
        if (_side.HasCard)
        {
            var primary = _side.CurrentCard();
            var primaryFreq = supportsFrequency && cycle.EffectivePrimaryFrequencyHz != LfFrequencies.DefaultHz
                ? cycle.EffectivePrimaryFrequencyHz
                : _side.SavedLfFrequencyHz;
            Cards.Add(Row(primary, primaryFreq));
        }
        foreach (var extra in cycle.Extras)
            Cards.Add(Row(new CardSave
            {
                Tag = extra.Type,
                Uid = extra.Id.ToArray(),
                Name = DefaultName(extra),
            }, extra.EffectiveFrequencyHz));
        UpdateCurrentCycleCards();
        SelectedCard = Cards.FirstOrDefault();
        this.RaisePropertyChanged(nameof(ShowCount));
        MarkSaved();
    }

    public void SetCurrentCycleIndex(int? index)
    {
        if (_currentCycleIndex == index) return;
        _currentCycleIndex = index;
        UpdateCurrentCycleCards();
    }

    private void UpdateCurrentCycleCards()
    {
        var activeIndex = _currentCycleIndex is { } idx && Cards.Count > 1 && idx >= 0 && idx < Cards.Count
            ? idx
            : -1;
        for (var i = 0; i < Cards.Count; i++)
        {
            if (Cards[i] is LfSlotCardViewModel card)
                card.SetCurrentCycleCard(i == activeIndex);
        }
    }

    /// <summary>The name of a cycled card that is not in the card library.</summary>
    public static string DefaultName(LfCycleCard card) => $"{card.Type.DisplayName()} {Convert.ToHexString(card.Id)}";

    // Cards of any emulated LF type can be mixed in one cycle.
    private static bool CanCycle(CardSave card, int freqHz = LfFrequencies.DefaultHz) => CanCycle(card.Tag, card.Uid, freqHz);
    private static bool CanCycle(TagSpecificType tag, byte[] uid, int freqHz = LfFrequencies.DefaultHz) =>
        new LfCycleCard(ChameleonClient.SlotTypeFor(tag), uid.ToArray(), freqHz).IsValid;

    private static LfCycleCard ToCycleCard(CardSave card, int freqHz) =>
        new(ChameleonClient.SlotTypeFor(card.Tag), card.Uid.ToArray(), LfFrequencies.Normalize(freqHz));

    public bool CanChoose(CardSave card, int frequencyHz = LfFrequencies.DefaultHz) =>
        CanChoose(card.Id, card.Sense, card.Tag, card.Uid, frequencyHz);

    public bool CanChoose(CardSummary card) => CanChoose(card.Id, card.Sense, card.Tag, card.Uid);

    private bool CanChoose(string id, TagSenseType sense, TagSpecificType tag, byte[] uid, int freqHz = LfFrequencies.DefaultHz) =>
        CanAdd && sense == TagSenseType.Lf &&
        (!HasCards || CanCycle(tag, uid, freqHz)) &&
        (!Guid.TryParse(id, out var guid) || guid == Guid.Empty ||
         !Cards.OfType<LfSlotCardViewModel>().Any(row => Guid.TryParse(row.Card.Id, out var storedId) && storedId == guid));

    public void Add(CardSave card, int frequencyHz = LfFrequencies.DefaultHz)
    {
        if (!CanChoose(card, frequencyHz)) return;
        var row = Row(card, frequencyHz);
        Cards.Add(row);
        _currentCycleIndex = null;
        UpdateCurrentCycleCards();
        SelectedCard = row;
        SyncPrimary();
        SetRevealCard(row);
    }

    public void Remove(SlotCardViewModel card)
    {
        if (card is LfSlotCardViewModel lfCard) Remove(lfCard);
    }

    public void Remove(LfSlotCardViewModel card)
    {
        var idx = Cards.IndexOf(card);
        if (idx < 0) return;
        if (ReferenceEquals(_selectedCard, card) && Cards.Count > 1)
            SelectedCard = Cards[idx + 1 < Cards.Count ? idx + 1 : idx - 1];
        Cards.RemoveAt(idx);
        _currentCycleIndex = null;
        UpdateCurrentCycleCards();
        if (ReferenceEquals(_revealCard, card)) SetRevealCard(null);
        if (ReferenceEquals(_selectedCard, card))
        {
            _selectedCard = null;
            SelectedCard = null;
        }
        SyncPrimary();
    }

    public void Move(SlotCardViewModel card, int delta)
    {
        if (card is LfSlotCardViewModel lfCard) Move(lfCard, delta);
    }

    public void Move(LfSlotCardViewModel card, int delta)
    {
        var index = Cards.IndexOf(card);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= Cards.Count) return;
        var selected = _selectedCard;
        _moving = true;
        try
        {
            Cards.Move(index, target);
        }
        finally
        {
            _moving = false;
        }
        _currentCycleIndex = null;
        UpdateCurrentCycleCards();
        if (selected is not null && Cards.Contains(selected))
        {
            _selectedCard = null;
            SelectedCard = selected;
        }
        SyncPrimary();
    }

    private LfSlotCardViewModel Row(CardSave card, int frequencyHz = LfFrequencies.DefaultHz) =>
        new(this, card, frequencyHz, _library, _openCard, Remove, OnCardFrequencyChanged, _supportsFrequency, _saveFolder);

    private void OnCardFrequencyChanged(LfSlotCardViewModel row)
    {
        Notify();
    }

    private void SyncPrimary()
    {
        var hadCard = _side.HasCard;
        var mode = _side.ColorMode;
        var color = _side.CustomColor;
        _syncing = true;
        try
        {
            if (!HasCards) _side.ClearCommand.Execute(null);
            else if (CardKey(RowAt(0).Card) != CardKey(_side.CurrentCard()))
            {
                if (_saved.Length > 0 && CardKey(RowAt(0).Card) == CardKey(_saved[0].Card)) _side.Discard();
                else _side.Pick(RowAt(0).Card);
                // Reordering changes the primary identity, while the slot keeps its LED setting.
                if (hadCard) { _side.ColorMode = mode; _side.CustomColor = color; }
            }
        }
        finally { _syncing = false; }
        Notify();
    }

    public void RefreshPrimary()
    {
        if (_syncing) return;
        if (!_side.HasCard)
        {
            Cards.Clear();
            SelectedCard = null;
        }
        else if (Cards.Count == 0)
        {
            var row = Row(_side.CurrentCard(), _side.SavedLfFrequencyHz);
            Cards.Add(row);
            SelectedCard = row;
        }
        else
        {
            var existing = RowAt(0);
            var updated = _side.CurrentCard();
            if (CardKey(existing.Card) == CardKey(updated))
            {
                existing.SyncFromPrimary(updated);
            }
            else
            {
                var wasSelected = ReferenceEquals(_selectedCard, existing);
                var row = Row(updated, _side.SavedLfFrequencyHz);
                Cards[0] = row;
                if (wasSelected)
                {
                    _selectedCard = null;
                    SelectedCard = row;
                }
            }
        }
        UpdateCurrentCycleCards();
        Notify();
    }

    public void OnLibraryChanged()
    {
        foreach (var row in Cards.OfType<LfSlotCardViewModel>()) row.Refresh();
    }

    internal Task WaitForRefreshAsync() =>
        Task.WhenAll(Cards.OfType<LfSlotCardViewModel>().Select(row => row.WaitForRefreshAsync()));

    /// <summary>
    /// The UID the slot emulates was read after the list was laid out: the saved first card is
    /// the one with that UID, so the row it refreshed to doesn't count as an edit.
    /// </summary>
    public void PrimaryUidRead(TagSpecificType type, byte[] uid)
    {
        if (_saved.Length == 0 || ChameleonClient.SlotTypeFor(_saved[0].Card.Tag) != type) return;
        _saved[0] = _saved[0] with
        {
            Card = new CardSave
            {
                Tag = _saved[0].Card.Tag,
                Name = _saved[0].Card.Name,
                Uid = uid.ToArray(),
            },
        };
        Notify();
    }

    internal SavedEntry[] CaptureSnapshot() =>
        Cards.OfType<LfSlotCardViewModel>().Select(c =>
        {
            var copy = c.Card.Clone();
            copy.Id = c.Card.Id;
            return new SavedEntry(copy, c.FrequencyHz);
        }).ToArray();

    public void MarkSaved()
    {
        AcknowledgeWrite(CaptureSnapshot());
    }

    internal void AcknowledgeWrite(SavedEntry[] cards)
    {
        _saved = cards;
        Notify();
    }

    public void Discard()
    {
        SetRevealCard(null);
        _currentCycleIndex = null;
        Cards.Clear();
        _selectedCard = null;
        foreach (var entry in _saved) Cards.Add(Row(entry.Card, entry.FrequencyHz));
        SelectedCard = Cards.FirstOrDefault();
        UpdateCurrentCycleCards();
        Notify();
    }

    public LfCardCycle Cycle()
    {
        var rows = Cards.OfType<LfSlotCardViewModel>().ToList();
        var primaryFreq = rows.Count > 0 ? rows[0].FrequencyHz : LfFrequencies.DefaultHz;
        var cycle = new LfCardCycle(rows.Skip(1).Select(c => ToCycleCard(c.Card, c.FrequencyHz)).ToArray())
        {
            PrimaryFrequencyHz = primaryFreq,
        };
        cycle.Encode(); // Validate before any slot writes.
        return cycle;
    }

    private void Notify()
    {
        foreach (var name in new[] { nameof(HasCards), nameof(ChooseLabel), nameof(CountLabel), nameof(CanAdd), nameof(IsDirty), nameof(CanReorder) })
            this.RaisePropertyChanged(name);
        foreach (var row in Cards) row.RaiseCanAdd();
        _changed();
    }
}

public sealed class LfSlotCardViewModel : SlotCardViewModel
{
    private static readonly LfFrequencyPreset CustomFrequencyOption = new(0, Strings.Cards_FrequencyCustom);

    private readonly CardLibrary _library;
    private readonly Action<LfSlotCardViewModel>? _frequencyChanged;
    private CardSave? _match;
    private CardItemViewModel _item;
    private int _frequencyHz;
    private bool _isCustomFrequency;
    private bool _supportsFrequency;
    private bool _isCurrentCycleCard;
    private Task _refreshTask = Task.CompletedTask;

    public LfSlotCardViewModel(SlotCardSectionViewModel section, CardSave card, int frequencyHz, CardLibrary library,
        Action<CardSave> open, Action<LfSlotCardViewModel> remove, Action<LfSlotCardViewModel>? frequencyChanged = null,
        bool supportsFrequency = false, Func<string>? saveFolder = null)
        : base(section)
    {
        Card = card.Clone();
        Card.Id = card.Id;
        _frequencyHz = LfFrequencies.Normalize(frequencyHz);
        _isCustomFrequency = LfFrequencies.FindPreset(_frequencyHz) is null;
        _supportsFrequency = supportsFrequency;
        _library = library;
        _frequencyChanged = frequencyChanged;
        _item = new CardItemViewModel(Card);
        OpenCommand = ReactiveCommand.Create(() => open(_match ?? Card.Clone()));
        RemoveCommand = ReactiveCommand.Create(() => remove(this));
        SaveCommand = AsyncCommand(async () =>
        {
            if (!_library.IsReady) return;
            var copy = Card.Clone();
            copy.Name = await _library.FreeNameAsync(copy.Name);
            var folder = saveFolder?.Invoke();
            copy.Folder = string.IsNullOrEmpty(folder) ? string.Empty : await _library.FindFolderAsync(folder) ?? string.Empty;
            await _library.AddAsync(copy);
            section.OnCardSaved(copy);
            await RefreshAsync();
        });
        Refresh();
    }

    public CardSave Card { get; }
    public int FrequencyHz => _frequencyHz;

    public override bool SupportsFrequency => _supportsFrequency;

    internal void SetSupportsFrequency(bool value)
    {
        if (_supportsFrequency == value) return;
        _supportsFrequency = value;
        this.RaisePropertyChanged(nameof(SupportsFrequency));
        this.RaisePropertyChanged(nameof(FrequencyPrefix));
        this.RaisePropertyChanged(nameof(FrequencyPrefixSeparator));
        this.RaisePropertyChanged(nameof(Subtitle));
    }

    public override IReadOnlyList<LfFrequencyPreset> FrequencyOptions { get; } =
        [.. LfFrequencies.Presets, CustomFrequencyOption];

    public override LfFrequencyPreset? SelectedFrequencyOption
    {
        get => _isCustomFrequency
            ? CustomFrequencyOption
            : (LfFrequencies.FindPreset(_frequencyHz) ?? CustomFrequencyOption);
        set
        {
            if (value is null) return;
            if (value.FrequencyHz == 0)
            {
                if (_isCustomFrequency) return;
                _isCustomFrequency = true;
                this.RaisePropertyChanged();
                this.RaisePropertyChanged(nameof(IsCustomFrequency));
                return;
            }
            _isCustomFrequency = false;
            SetFrequencyHz(value.FrequencyHz);
        }
    }

    public override bool IsCustomFrequency => _isCustomFrequency || LfFrequencies.FindPreset(_frequencyHz) is null;

    public override decimal FrequencyKHz
    {
        get => _frequencyHz / 1000m;
        set
        {
            var hz = (int)Math.Round(Math.Clamp(value, LfFrequencies.MinHz / 1000m, LfFrequencies.MaxHz / 1000m) * 1000m);
            if (hz == _frequencyHz && _isCustomFrequency) return;
            _isCustomFrequency = true;
            SetFrequencyHz(hz);
        }
    }

    public void SetFrequencyHz(int hz)
    {
        var clamped = Math.Clamp(hz, LfFrequencies.MinHz, LfFrequencies.MaxHz);
        var changed = _frequencyHz != clamped;
        _frequencyHz = clamped;
        this.RaisePropertyChanged(nameof(FrequencyHz));
        this.RaisePropertyChanged(nameof(SelectedFrequencyOption));
        this.RaisePropertyChanged(nameof(IsCustomFrequency));
        this.RaisePropertyChanged(nameof(FrequencyKHz));
        if (changed)
        {
            this.RaisePropertyChanged(nameof(FrequencyPrefix));
            this.RaisePropertyChanged(nameof(FrequencyPrefixSeparator));
            this.RaisePropertyChanged(nameof(Subtitle));
            _frequencyChanged?.Invoke(this);
        }
    }

    public CardItemViewModel Item => _item;

    public override string Title => _match is not null
        ? _item.Name
        : (!string.IsNullOrWhiteSpace(Card.Name) ? Card.Name : Card.Tag.DisplayName());

    private bool HasCustomSlotFrequency => SupportsFrequency && _frequencyHz != LfFrequencies.DefaultHz;

    public override string FrequencyPrefix => HasCustomSlotFrequency
        ? LfFrequencies.FormatKHz(_frequencyHz)
        : string.Empty;

    public override string FrequencyPrefixSeparator => HasCustomSlotFrequency
        ? " · "
        : string.Empty;

    public override string Subtitle
    {
        get
        {
            var type = _item.TypeLabel;
            return HasReadCard
                ? $"{type} · {_item.UidLabel} {_item.UidHex}"
                : type;
        }
    }

    public override IBrush ColorBrush => _item.ColorBrush;
    public override bool HasMatch => _match is not null;
    public override bool HasReadCard => Card.Uid.Length > 0;
    public override bool IsCurrentCycleCard => _isCurrentCycleCard;
    public override string MatchStatus => HasMatch ? Strings.Slots_MatchFull : Strings.Slots_MatchUnknown;
    public override string EditLabel => Strings.Slots_Edit;
    public override string EditTip => HasMatch ? Strings.Slots_EditSaved : Strings.Slots_Edit;
    public override string SaveLabel => HasMatch ? Strings.Slots_Copy : Strings.Common_Save;
    public override string SaveTip => HasMatch ? Strings.Slots_SaveCopy : Strings.Common_Save;
    public override ICommand OpenCommand { get; }
    public override ICommand RemoveCommand { get; }
    public override ICommand SaveCommand { get; }

    internal void SetCurrentCycleCard(bool value)
    {
        if (_isCurrentCycleCard == value) return;
        _isCurrentCycleCard = value;
        this.RaisePropertyChanged(nameof(IsCurrentCycleCard));
    }

    public void Refresh() => RunAsyncOrSyncInTests(RefreshAsync);

    internal Task WaitForRefreshAsync() => _refreshTask;

    internal void SyncFromPrimary(CardSave updated)
    {
        var changed = !Card.Uid.AsSpan().SequenceEqual(updated.Uid)
            || (!HasMatch && (Card.Id != updated.Id || Card.Name != updated.Name));
        if (!changed) return;
        Card.Uid = updated.Uid.ToArray();
        if (!HasMatch)
        {
            Card.Id = updated.Id;
            Card.Name = updated.Name;
            Card.Color = updated.Color;
        }
        Refresh();
    }

    public Task RefreshAsync()
    {
        var task = RefreshCoreAsync();
        _refreshTask = task;
        return task;
    }

    private async Task RefreshCoreAsync()
    {
        _match = _library.IsReady
            ? await _library.FindMatchAsync(Card, preferredId: Card.Id, preferredName: Card.Name)
            : null;
        if (_match is not null) Card.Id = _match.Id;
        _item = new CardItemViewModel(_match ?? Card);
        foreach (var name in new[]
                 {
                     nameof(Item), nameof(Title), nameof(FrequencyPrefix), nameof(FrequencyPrefixSeparator),
                     nameof(Subtitle), nameof(ColorBrush), nameof(HasMatch),
                     nameof(MatchStatus), nameof(IsFullMatch), nameof(IsUnknownCard),
                     nameof(EditLabel), nameof(SaveLabel), nameof(EditTip), nameof(SaveTip),
                 })
            this.RaisePropertyChanged(name);
    }
}
