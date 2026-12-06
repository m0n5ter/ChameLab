using System;
using System.Collections;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;
using ChameLab.Behaviors;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>The ordered LF identities. The first row is the firmware's primary card.</summary>
public sealed class LfSlotListViewModel : ViewModelBase, IReorderableList
{
    private readonly SlotSideViewModel _side;
    private readonly CardLibrary _library;
    private readonly Action _changed;
    private readonly Action<CardSave> _openCard;
    private readonly Func<string>? _saveFolder;
    private CardSave[] _saved = [];
    private LfProfileSet _profiles = LfProfileSet.Empty;
    private bool _syncing, _supportsCycle;

    public LfSlotListViewModel(SlotSideViewModel side, CardLibrary library, Action changed, Action<CardSave> openCard,
        Func<string>? saveFolder = null)
    {
        _side = side;
        _library = library;
        _changed = changed;
        _openCard = openCard;
        _saveFolder = saveFolder;
        Load(false, new LfCardCycle([]));
    }

    public ObservableCollection<LfSlotCardViewModel> Cards { get; } = new();

    public LfSlotCardViewModel? RevealCard
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool CanReorder => Cards.Count > 1;
    public IList ReorderItems => Cards;
    public string ReorderKey(object item) => Key(((LfSlotCardViewModel)item).Card);
    public void OpenItem(object item) => ((LfSlotCardViewModel)item).OpenCommand.Execute(null);
    public void MoveItem(int from, int to)
    {
        if (from >= 0 && from < Cards.Count && to >= 0 && to < Cards.Count) Move(Cards[from], to - from);
    }
    public void CommitOrder() { /* Changes already notify the slot's automatic writer. */ }
    public LfSlotCardViewModel? SelectedCard { get => null; set { if (value is not null) OpenItem(value); } }
    public bool HasCards => Cards.Count > 0;
    public string ChooseLabel => HasCards ? Strings.Slots_Add : Strings.Slots_Choose;
    public string CountLabel => $"{Cards.Count} / 8";
    public bool CanAdd => !HasCards || (_supportsCycle && Cards.Count < 8 && CanCycle(Cards[0].Card));
    public bool IsDirty => !Cards.Select(c => SavedKey(c.Card)).SequenceEqual(_saved.Select(SavedKey));
    public bool IsCardListDirty => !Cards.Select(c => Key(c.Card)).SequenceEqual(_saved.Select(Key));
    private static string Key(CardSave card) => Key(card.Tag, card.Uid);
    private static string Key(TagSpecificType tag, byte[] uid) => $"{(int)ChameleonClient.SlotTypeFor(tag)}:{Convert.ToHexString(uid)}";

    public void Load(bool supportsCycle, LfCardCycle cycle, LfProfileSet? profiles = null)
    {
        RevealCard = null;
        _supportsCycle = supportsCycle;
        _profiles = profiles ?? LfProfileSet.Empty;
        Cards.Clear();
        if (_side.HasCard) Cards.Add(Row(WithStoredProfile(_side.CurrentCard())));
        foreach (var extra in cycle.Extras)
            Cards.Add(Row(new CardSave
            {
                Tag = extra.Type, Uid = extra.Id.ToArray(), Name = DefaultName(extra),
                LfEmulationProfile = ProfileFor(extra.Type, extra.Id),
            }));
        MarkSaved();
    }

    private CardSave WithStoredProfile(CardSave card)
    {
        card = card.Clone();
        var type = ChameleonClient.SlotTypeFor(card.Tag);
        var match = _profiles.Cards.FirstOrDefault(c => c.Type == type && c.Id.AsSpan().SequenceEqual(card.Uid));
        card.LfEmulationProfile = match?.Profile ?? LfEmulationProfile.Standard;
        return card;
    }

    private LfEmulationProfile ProfileFor(TagSpecificType type, byte[] id) =>
        _profiles.Cards.FirstOrDefault(c => c.Type == type && c.Id.AsSpan().SequenceEqual(id))?.Profile
        ?? LfEmulationProfile.Standard;

    private static string SavedKey(CardSave card) => $"{Key(card)}:{(byte)card.LfEmulationProfile}";

    /// <summary>The name of a cycled card that is not in the card library.</summary>
    public static string DefaultName(LfCycleCard card) => $"{card.Type.DisplayName()} {Convert.ToHexString(card.Id)}";

    // Cards of any emulated LF type can be mixed in one cycle.
    private static bool CanCycle(CardSave card) => CanCycle(card.Tag, card.Uid);
    private static bool CanCycle(TagSpecificType tag, byte[] uid) => new LfCycleCard(ChameleonClient.SlotTypeFor(tag), uid.ToArray()).IsValid;
    private static LfCycleCard ToCycleCard(CardSave card) =>
        new(ChameleonClient.SlotTypeFor(card.Tag), card.Uid.ToArray()) { Profile = card.LfEmulationProfile };

    public bool CanChoose(CardSave card) => CanChoose(card.Sense, card.Tag, card.Uid);

    public bool CanChoose(CardSummary card) => CanChoose(card.Sense, card.Tag, card.Uid);

    private bool CanChoose(TagSenseType sense, TagSpecificType tag, byte[] uid) => CanAdd && sense == TagSenseType.Lf &&
        (!HasCards || CanCycle(tag, uid)) && Cards.All(row => Key(row.Card) != Key(tag, uid));

    public void Add(CardSave card)
    {
        if (!CanChoose(card)) return;
        var row = Row(card);
        Cards.Add(row);
        SyncPrimary();
        RevealCard = row;
    }

    public void Remove(LfSlotCardViewModel card)
    {
        if (!Cards.Remove(card)) return;
        if (ReferenceEquals(RevealCard, card)) RevealCard = null;
        SyncPrimary();
    }

    public void Move(LfSlotCardViewModel card, int delta)
    {
        var index = Cards.IndexOf(card);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= Cards.Count) return;
        Cards.Move(index, target);
        SyncPrimary();
    }

    private LfSlotCardViewModel Row(CardSave card) => new(card, _library, _openCard, Remove, _saveFolder);

    private void SyncPrimary()
    {
        var hadCard = _side.HasCard;
        var mode = _side.ColorMode;
        var color = _side.CustomColor;
        _syncing = true;
        try
        {
            if (!HasCards) _side.ClearCommand.Execute(null);
            else if (Key(Cards[0].Card) != Key(_side.CurrentCard()))
            {
                if (_saved.Length > 0 && Key(Cards[0].Card) == Key(_saved[0])) _side.Discard();
                else _side.Pick(Cards[0].Card);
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
        if (!_side.HasCard) Cards.Clear();
        else if (Cards.Count == 0) Cards.Add(Row(_side.CurrentCard()));
        else Cards[0] = Row(_side.CurrentCard());
        Notify();
    }

    public void OnLibraryChanged()
    {
        foreach (var row in Cards) row.Refresh();
    }

    /// <summary>
    /// The UID the slot emulates was read after the list was laid out: the saved first card is
    /// the one with that UID, so the row it refreshed to doesn't count as an edit.
    /// </summary>
    public void PrimaryUidRead(TagSpecificType type, byte[] uid)
    {
        if (_saved.Length == 0 || ChameleonClient.SlotTypeFor(_saved[0].Tag) != type) return;
        _saved[0] = new CardSave { Tag = _saved[0].Tag, Name = _saved[0].Name, Uid = uid.ToArray() };
        Notify();
    }

    public void MarkSaved()
    {
        AcknowledgeWrite(Cards.Select(c => c.Card.Clone()).ToArray());
    }

    internal void AcknowledgeWrite(CardSave[] cards)
    {
        _saved = cards;
        Notify();
    }

    public void Discard()
    {
        RevealCard = null;
        Cards.Clear();
        foreach (var card in _saved) Cards.Add(Row(card));
        Notify();
    }

    public LfCardCycle Cycle()
    {
        var cycle = new LfCardCycle(Cards.Skip(1).Select(c => ToCycleCard(c.Card)).ToArray());
        cycle.Encode(); // Validate before any slot writes.
        return cycle;
    }

    public LfProfileSet GetProfileSet() => LfProfileSet.FromCards(Cards.Select(c => c.Card));

    private void Notify()
    {
        foreach (var name in new[] { nameof(HasCards), nameof(ChooseLabel), nameof(CountLabel), nameof(CanAdd), nameof(IsDirty), nameof(IsCardListDirty), nameof(CanReorder) })
            this.RaisePropertyChanged(name);
        _changed();
    }
}

public sealed class LfSlotCardViewModel : ViewModelBase
{
    private readonly CardLibrary _library;
    private CardSave? _match;
    private CardItemViewModel _item;

    public LfSlotCardViewModel(CardSave card, CardLibrary library, Action<CardSave> open,
        Action<LfSlotCardViewModel> remove, Func<string>? saveFolder = null)
    {
        Card = card;
        _library = library;
        _item = new CardItemViewModel(card);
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
            await RefreshAsync();
        });
        Refresh();
    }

    public CardSave Card { get; }
    public CardItemViewModel Item => _item;
    public bool HasMatch => _match is not null;
    public bool HasReadCard => Card.Uid.Length > 0;
    public string MatchStatus => HasMatch ? Strings.Slots_MatchFull : Strings.Slots_MatchUnknown;
    public string EditLabel => Strings.Slots_Edit;
    public string EditTip => HasMatch ? Strings.Slots_EditSaved : Strings.Slots_Edit;
    public string SaveLabel => HasMatch ? Strings.Slots_Copy : Strings.Common_Save;
    public string SaveTip => HasMatch ? Strings.Slots_SaveCopy : Strings.Common_Save;
    public ICommand OpenCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand SaveCommand { get; }

    public void Refresh() => RunAsyncOrSyncInTests(RefreshAsync);

    public async Task RefreshAsync()
    {
        _match = _library.IsReady
            ? await _library.FindMatchAsync(Card, preferredId: Card.Id, preferredName: Card.Name)
            : null;
        _item = new CardItemViewModel(_match ?? Card);
        this.RaisePropertyChanged(nameof(Item));
        this.RaisePropertyChanged(nameof(HasMatch));
        this.RaisePropertyChanged(nameof(MatchStatus));
        this.RaisePropertyChanged(nameof(EditLabel));
        this.RaisePropertyChanged(nameof(SaveLabel));
        this.RaisePropertyChanged(nameof(EditTip));
        this.RaisePropertyChanged(nameof(SaveTip));
    }
}
