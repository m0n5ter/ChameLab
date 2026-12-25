using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>Where the slot LED takes a card's color from.</summary>
public enum SlotColorMode
{
    /// <summary>The firmware's own HF / LF color (the only choice on the original firmware).</summary>
    Default,
    /// <summary>The color of the saved card the frequency holds.</summary>
    Card,
    /// <summary>A color picked for the slot.</summary>
    Custom,
}

/// <summary>
/// One frequency (HF or LF) of the slot editor. The card it holds is shown as the saved card
/// matched by full content, then UID/type/sector keys, then UID/type (the name breaks ties).
/// A card in the
/// slot is always emulated. Picking a saved card, clearing and LED color changes
/// are captured by the slot editor's automatic writer.
/// </summary>
public sealed class SlotSideViewModel : ViewModelBase
{
    private readonly CardLibrary _library;
    private readonly Action _changed;

    // What the frequency holds on the device; the edits are compared against it.
    private TagSpecificType _savedType;
    private string _savedNick;
    // Null until the slot card is read from the device (or when it can't be): matched by type and name until then.
    private CardSave? _savedCard;
    private int _savedFrequencyHz;
    private string? _deviceColor;
    private DeviceSlotColorMode? _deviceColorMode;
    private string? _profileCardColor;
    private SlotColorMode _savedMode;
    private string _savedCustom;

    private CardSave? _pending;
    private bool _cleared;
    private SlotColorMode _colorMode;
    private string _customColor;
    private CardItemViewModel? _match;
    private SlotCardMatchKind _matchKind;
    private int _matchVersion;
    private Task _matchTask = Task.CompletedTask;
    // The color of the last matched card, kept for Card mode if the card goes away meanwhile.
    private string _cardColor = CardSave.DefaultColor;

    public SlotSideViewModel(
        TagSenseType sense, SlotInfo info, CardLibrary library, bool supportsColors, Action changed,
        Action<SlotSideViewModel> pick, Func<SlotSideViewModel, Task> saveToLibrary, Action<CardSave> openCard,
        Func<SlotSideViewModel, Task>? updateSaved = null, Func<SlotSideViewModel, Task>? compare = null)
    {
        Sense = sense;
        SupportsColors = supportsColors;
        _library = library;
        _changed = changed;

        var hf = sense == TagSenseType.Hf;
        _savedType = hf ? info.HfType : info.LfType;
        _savedNick = hf ? info.HfNick : info.LfNick;
        _savedFrequencyHz = hf ? LfFrequencies.DefaultHz : LfFrequencies.Normalize(info.LfFrequencyHz);
        FindMatch();

        _deviceColor = (hf ? info.HfColor : info.LfColor) is { } c ? SlotColors.SnapToPalette(c) : null;
        _deviceColorMode = hf ? info.HfColorMode : info.LfColorMode;
        (_savedMode, _savedCustom) = InferColor(_deviceColor);
        (_colorMode, _customColor) = (_savedMode, _savedCustom);

        PickCommand = ReactiveCommand.Create(() => pick(this));
        ClearCommand = ReactiveCommand.Create(Clear);
        SaveToLibraryCommand = ReactiveCommand.CreateFromTask(() => saveToLibrary(this));
        OpenCardCommand = ReactiveCommand.Create(() =>
        {
            if (_match is { } m) openCard(m.Card);
            else if (SlotCard is { } current) openCard(current.Clone());
        });
        UpdateSavedCommand = ReactiveCommand.CreateFromTask(() => updateSaved?.Invoke(this) ?? Task.CompletedTask);
        CompareCommand = ReactiveCommand.CreateFromTask(() => compare?.Invoke(this) ?? Task.CompletedTask);
    }

    public TagSenseType Sense { get; }
    public bool IsHf => Sense == TagSenseType.Hf;
    public bool IsLf => Sense == TagSenseType.Lf;
    public string Label => IsHf ? "HF" : "LF";
    public string Band => IsHf ? Strings.Cards_1356MHz : Strings.Common_125KHz;

    internal int SavedLfFrequencyHz => IsHf || _cleared ? LfFrequencies.DefaultHz : _savedFrequencyHz;

    /// <summary>The firmware takes per-card LED colors (ChameLab firmware).</summary>
    public bool SupportsColors { get; }

    // ---- The card ------------------------------------------------------

    /// <summary>The tag type the frequency holds once saved.</summary>
    public TagSpecificType Type => _pending is { } card
        ? ChameleonClient.SlotTypeFor(card.Tag)
        : _cleared ? TagSpecificType.Undefined : _savedType;

    /// <summary>The slot nick once saved.</summary>
    public string Nick => _pending is { } card
        ? ChameleonClient.SlotNickFor(card)
        : _cleared ? string.Empty : _savedNick;

    public bool HasCard => Type != TagSpecificType.Undefined;
    internal CardSave? PendingCard => _pending;
    public bool IsEmpty => !HasCard;

    /// <summary>The saved card the frequency holds (the picked one, or the one with the slot's type and UID).</summary>
    public CardItemViewModel? Match => _match;
    public bool HasMatch => _match is not null;
    internal CardSave? SlotCard => _pending ?? (_cleared ? null : _savedCard);
    public bool HasReadCard => HasCard && SlotCard is not null;
    public SlotCardMatchKind MatchKind => _matchKind;
    public bool IsFullMatch => _matchKind == SlotCardMatchKind.Full;
    public bool IsDataChanged => _matchKind == SlotCardMatchKind.DataChanged;
    public bool IsKeysChanged => _matchKind == SlotCardMatchKind.DataAndKeysChanged;
    public bool IsUnknownCard => _matchKind == SlotCardMatchKind.Unknown;
    public bool HasChangedMatch => HasReadCard && HasMatch
        && _matchKind is SlotCardMatchKind.DataChanged or SlotCardMatchKind.DataAndKeysChanged;
    public string MatchStatus => _matchKind switch
    {
        SlotCardMatchKind.Full => Strings.Slots_MatchFull,
        SlotCardMatchKind.DataChanged => Strings.Slots_MatchDataChanged,
        SlotCardMatchKind.DataAndKeysChanged => Strings.Slots_MatchKeysChanged,
        _ => Strings.Slots_MatchUnknown,
    };
    public string EditLabel => Strings.Slots_Edit;
    public string EditTip => HasMatch ? Strings.Slots_EditSaved : Strings.Slots_Edit;
    public string SaveLabel => HasMatch ? Strings.Slots_Copy : Strings.Common_Save;
    public string SaveTip => HasMatch ? Strings.Slots_SaveCopy : Strings.Common_Save;

    /// <summary>A card that is not in Saved cards: shown by name and type, with Save.</summary>
    public bool IsUnmatched => HasCard && _match is null;

    public string Name => string.IsNullOrEmpty(Nick) ? Type.DisplayName() : Nick;
    public string TypeLabel => Type.DisplayName();

    /// <summary>The type and the UID / ID the slot emulates (once read), for a card not in Saved cards.</summary>
    public string UnmatchedSummary => _savedCard is { Uid.Length: > 0 } card
        ? string.Format(Strings.Slots_NotInSavedId, TypeLabel, (IsLf ? "ID" : "UID"), Hex.Spaced(card.Uid))
        : string.Format(Strings.Slots_NotInSaved, TypeLabel);

    /// <summary>What the slot holds on the device, for reading the card back.</summary>
    public TagSpecificType SavedType => _savedType;
    public string SavedNick => _savedNick;
    public string? SavedColor => ColorOf(_savedMode, _savedCustom);

    /// <summary>The LF identity being edited, including an identity absent from the library.</summary>
    public CardSave CurrentCard() => _pending ?? new CardSave
    {
        Id = _match?.Card.Id ?? Guid.NewGuid().ToString(),
        Tag = Type,
        Name = _match?.Card.Name ?? Name,
        Uid = _savedCard?.Uid.ToArray() ?? [],
        Color = _match?.Card.Color ?? EffectiveColor ?? CardSave.DefaultColor,
    };

    /// <summary>Saving the card to the library named it; the slot now carries that name and content.</summary>
    public void Renamed(string nick, CardSave card)
    {
        _savedNick = nick;
        _savedCard = card;
        FindMatch();
        RaiseCard();
    }

    /// <summary>The UID the slot emulates was read for <paramref name="type"/>: updates the LF card match.</summary>
    public void UidRead(TagSpecificType type, byte[] uid)
    {
        if (type != _savedType) return;
        if (uid.Length == 0)
        {
            _savedCard = null;
            RunAsyncOrSyncInTests(ApplyCardReadAsync);
            return;
        }
        CardRead(new CardSave
        {
            Tag = type,
            Uid = uid.ToArray(),
        });
    }

    /// <summary>The full slot card was read; identify it in the saved library.</summary>
    public void CardRead(CardSave card) => RunAsyncOrSyncInTests(() => CardReadAsync(card));

    internal async Task CardReadAsync(CardSave card)
    {
        if (ChameleonClient.SlotTypeFor(card.Tag) != _savedType) return;
        _savedCard = card;
        await ApplyCardReadAsync();
    }

    internal bool ApplyLiveSnapshot(SlotSideViewModel snapshot)
    {
        var sameCard = _savedCard is null ? snapshot._savedCard is null
            : snapshot._savedCard is { } card && CardSave.ContentEquals(_savedCard, card);
        if (_savedType == snapshot._savedType && _savedNick == snapshot._savedNick
            && _savedFrequencyHz == snapshot._savedFrequencyHz
            && _deviceColor == snapshot._deviceColor
            && _deviceColorMode == snapshot._deviceColorMode
            && _profileCardColor == snapshot._profileCardColor && sameCard) return false;
        _savedType = snapshot._savedType;
        _savedNick = snapshot._savedNick;
        _savedCard = snapshot._savedCard;
        _savedFrequencyHz = snapshot._savedFrequencyHz;
        _deviceColor = snapshot._deviceColor;
        _deviceColorMode = snapshot._deviceColorMode;
        _profileCardColor = snapshot._profileCardColor;
        _savedMode = _colorMode = snapshot._savedMode;
        _savedCustom = _customColor = snapshot._savedCustom;
        _match = snapshot._match;
        _matchKind = snapshot._matchKind;
        _matchVersion++;
        _cardColor = snapshot._cardColor;
        RaiseAll();
        return true;
    }

    private async Task ApplyCardReadAsync()
    {
        await FindMatchAsync();
        // Another card may have matched: an untouched color is read again against it.
        if (_pending is null && !_cleared && _colorMode == _savedMode && _customColor == _savedCustom)
            (_savedMode, _savedCustom) = (_colorMode, _customColor) = InferColor(_deviceColor);
        RaiseAll();
    }

    /// <summary>Queues a card for the frequency, colored like the card where the firmware can.</summary>
    public void Pick(CardSave card)
    {
        _pending = card;
        _cleared = false;
        _match = new CardItemViewModel(card);
        _matchKind = SlotCardMatchKind.Full;
        _cardColor = card.Color;
        FindMatch();
        _colorMode = SupportsColors ? SlotColorMode.Card : SlotColorMode.Default;
        RaiseAll();
    }

    private void Clear()
    {
        _pending = null;
        _cleared = true; // Keep an explicit clear even if an earlier card upload is still in flight.
        FindMatch();
        RaiseAll();
    }

    /// <summary>Puts the fields back to what the frequency holds.</summary>
    public void Discard()
    {
        _pending = null;
        _cleared = false;
        FindMatch();
        (_colorMode, _customColor) = (_savedMode, _savedCustom);
        RaiseAll();
    }

    /// <summary>The library changed: the card may have been saved, renamed or deleted.</summary>
    public void OnLibraryChanged() => RunAsyncOrSyncInTests(OnLibraryChangedAsync);

    private async Task OnLibraryChangedAsync()
    {
        if (_pending is { } card && _library.IsReady && await _library.GetCardAsync(card.Id) is { } fresh)
            _pending = fresh;
        await FindMatchAsync();
        RaiseAll();
    }

    private void FindMatch() => RunAsyncOrSyncInTests(FindMatchAsync);

    internal Task WaitForMatchAsync() => _matchTask;

    private Task FindMatchAsync()
    {
        var task = FindMatchCoreAsync();
        _matchTask = task;
        return task;
    }

    private async Task FindMatchCoreAsync()
    {
        var version = ++_matchVersion;
        CardSave? match;
        var kind = SlotCardMatchKind.Unknown;
        if (_pending is { } card)
        {
            match = (_library.IsReady ? await _library.GetCardAsync(card.Id) : null) ?? card;
            kind = SlotCardMatchKind.Full;
        }
        else if (HasCard)
        {
            if (_library.IsReady && _savedCard is { } held)
            {
                var result = await _library.FindSlotMatchAsync(held, _savedNick);
                (match, kind) = (result.Card, result.Kind);
            }
            else match = await FindHeldAsync();
        }
        else
            match = null;
        if (version != _matchVersion) return;
        _matchKind = kind;
        _match = match is null ? null : new CardItemViewModel(match);
        if (match is not null) _cardColor = match.Color;
        RaiseCard();
        RaiseColor();
    }

    // Until the slot is read, show a tentative saved card by type and name.
    private async Task<CardSave?> FindHeldAsync()
    {
        if (!_library.IsReady) return null;
        if (_savedNick.Length == 0) return null;
        var summary = await _library.FindSlotFallbackMatchAsync(Sense, _savedType, _savedNick);
        return summary is null ? null : await _library.GetCardAsync(summary.Id);
    }

    // ---- LED color ----------------------------------------------------

    /// <summary>The card's own color can be used: our firmware and a saved card or stored metadata color to take it from.</summary>
    public bool CanUseCardColor => SupportsColors && (HasMatch || _profileCardColor is not null);

    public SlotColorMode ColorMode
    {
        get => _colorMode;
        set
        {
            if (_colorMode == value) return;
            _colorMode = value;
            RaiseColor();
        }
    }

    public bool IsColorDefault { get => _colorMode == SlotColorMode.Default; set { if (value) ColorMode = SlotColorMode.Default; } }
    public bool IsColorCard { get => _colorMode == SlotColorMode.Card; set { if (value) ColorMode = SlotColorMode.Card; } }
    public bool IsColorCustom { get => _colorMode == SlotColorMode.Custom; set { if (value) ColorMode = SlotColorMode.Custom; } }

    // The swatch list deselects (and writes null) when the color isn't in the palette.
    public string CustomColor
    {
        get => _customColor;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || value == _customColor) return;
            _customColor = value;
            RaiseColor();
        }
    }

    /// <summary>The color written to the device; null is the firmware default.</summary>
    public string? EffectiveColor => ColorOf(_colorMode, _customColor);

    /// <summary>The color the slot LED shows for the card.</summary>
    public string LedPreview => EffectiveColor
        ?? (Partner is { } other && IsLit && other is { IsLit: true, EffectiveColor: null } ? SlotColors.DefaultDual
            : IsHf ? SlotColors.DefaultHf : SlotColors.DefaultLf);

    /// <summary>The other frequency of the slot: two cards without colors of their own light the LED red.</summary>
    public SlotSideViewModel? Partner { get; set; }

    // Saving enables every card, so a card the slot holds will light the LED.
    private bool IsLit => HasCard;

    /// <summary>The other frequency changed, which may change this one's default color.</summary>
    public void RaiseLed() => this.RaisePropertyChanged(nameof(LedPreview));

    private string? ColorOf(SlotColorMode mode, string custom) => mode switch
    {
        SlotColorMode.Card => _match?.Card.Color ?? _profileCardColor ?? _cardColor,
        SlotColorMode.Custom => custom,
        _ => null,
    };

    private static DeviceSlotColorMode ToDeviceMode(SlotColorMode mode) => mode switch
    {
        SlotColorMode.Card => DeviceSlotColorMode.Card,
        SlotColorMode.Custom => DeviceSlotColorMode.Custom,
        _ => DeviceSlotColorMode.Default,
    };

    /// <summary>Which choice the color read from the device stands for.</summary>
    private (SlotColorMode, string) InferColor(string? color)
    {
        var cardColor = _match?.Card.Color ?? _profileCardColor;
        var custom = color ?? cardColor ?? SlotColors.Palette[0];
        if (!SupportsColors) return (SlotColorMode.Default, custom);
        if (_deviceColorMode is { } explicitMode)
        {
            return explicitMode switch
            {
                DeviceSlotColorMode.Default => (SlotColorMode.Default, custom),
                DeviceSlotColorMode.Card => (SlotColorMode.Card, custom),
                DeviceSlotColorMode.Custom => (SlotColorMode.Custom, color ?? custom),
                _ => (SlotColorMode.Default, custom),
            };
        }
        if (color is null) return (SlotColorMode.Default, custom);
        if (cardColor is not null && SlotColors.SameLed(color, cardColor)) return (SlotColorMode.Card, custom);
        return (SlotColorMode.Custom, custom);
    }

    // ---- Saving --------------------------------------------------------

    /// <summary>The card or color differ from what the frequency holds.</summary>
    public bool IsDirty =>
        IsEmpty
            ? _cleared
            : _pending is not null
              || _colorMode != _savedMode
              || (_colorMode == SlotColorMode.Custom && _customColor != _savedCustom);

    /// <summary>Writes the edits to <paramref name="slot"/> (not yet to flash).</summary>
    public async Task WriteAsync(ChameleonClient client, int slot, IProgress<MifareProgress>? progress)
    {
        await WriteSnapshotAsync(CaptureWrite(), client, slot, progress);
    }

    internal sealed record WriteSnapshot(CardSave? Original, CardSave? Card, bool Cleared, bool HasCard,
        TagSpecificType Type, string Nick, SlotColorMode Mode, string Custom, string? Color, bool Changed)
    {
        public bool ReplacesCard => Card is not null || Cleared;
    }

    internal WriteSnapshot CaptureWrite() => new(_pending, _pending?.Clone(), _cleared, HasCard,
        Type, Nick, _colorMode, _customColor, EffectiveColor, IsDirty);

    internal async Task WriteSnapshotAsync(WriteSnapshot state, ChameleonClient client, int slot,
        IProgress<MifareProgress>? progress = null)
    {
        if (!state.Changed) return;
        if (state.Cleared)
        {
            await client.DeleteSlotSenseTypeAsync(slot, Sense);
            return;
        }
        if (!state.HasCard) return;
        if (state.Card is not null) await client.LoadCardToSlotAsync(state.Card, slot, progress);
        if (SupportsColors) await client.SetSlotColorModeAsync(slot, Sense, ToDeviceMode(state.Mode), state.Color);
    }

    internal void AcknowledgeWrite(WriteSnapshot state)
    {
        if (!state.Changed) return;
        if (state.Card is not null) _savedCard = state.Card;
        else if (state.Cleared) _savedCard = null;
        _savedType = state.Type;
        _savedNick = state.Nick;
        if (IsLf && (state.Cleared || state.Card is not null)) _savedFrequencyHz = LfFrequencies.DefaultHz;
        _savedMode = state.HasCard ? state.Mode : SlotColorMode.Default;
        _savedCustom = state.Custom;
        _deviceColor = state.Color;
        if (_deviceColorMode is not null)
            _deviceColorMode = state.HasCard ? ToDeviceMode(state.Mode) : DeviceSlotColorMode.Default;
        if (ReferenceEquals(_pending, state.Original) && _cleared == state.Cleared)
        {
            _pending = null;
            _cleared = false;
        }
        FindMatch();
        RaiseAll();
    }

    internal void SetSavedLfFrequency(int freqHz)
    {
        if (!IsLf) return;
        freqHz = LfFrequencies.Normalize(freqHz);
        if (_savedFrequencyHz == freqHz) return;
        _savedFrequencyHz = freqHz;
        this.RaisePropertyChanged(nameof(Band));
    }

    /// <summary>Synchronizes committed card metadata with the active card of a stored profile list.</summary>
    internal bool SyncFromProfile(CardSave? card, string? nick = null, string? profileColor = null)
    {
        var type = card is null ? TagSpecificType.Undefined : ChameleonClient.SlotTypeFor(card.Tag);
        var resolvedNick = card is null ? string.Empty : (!string.IsNullOrEmpty(nick) ? nick : ChameleonClient.SlotNickFor(card));
        var normalizedProfileColor = ProfileMetadata.NormalizeColor(profileColor);
        var sameCard = _savedCard is null ? card is null : card is not null && CardSave.ContentEquals(_savedCard, card);
        if (_savedType == type && _pending is null && !_cleared && sameCard &&
            _profileCardColor == normalizedProfileColor &&
            (string.IsNullOrEmpty(nick) || _savedNick == resolvedNick))
            return false;
        _pending = null;
        _cleared = false;
        _savedType = type;
        if (!string.IsNullOrEmpty(nick) || card is null || string.IsNullOrEmpty(_savedNick))
            _savedNick = resolvedNick;
        _savedCard = card;
        _profileCardColor = normalizedProfileColor;
        if (normalizedProfileColor is not null) _cardColor = normalizedProfileColor;
        FindMatch();
        if (_colorMode == _savedMode && _customColor == _savedCustom)
            (_savedMode, _savedCustom) = (_colorMode, _customColor) = InferColor(_deviceColor);
        RaiseCard();
        RaiseColor();
        return true;
    }

    /// <summary>The edits are on the device now.</summary>
    public void MarkSaved()
    {
        _deviceColor = EffectiveColor;
        if (_deviceColorMode is not null)
            _deviceColorMode = IsEmpty ? DeviceSlotColorMode.Default : ToDeviceMode(_colorMode);
        if (_pending is { } card) _savedCard = card;
        else if (_cleared) _savedCard = null;
        _savedType = Type;
        _savedNick = Nick;
        if (IsLf && (_cleared || _pending is not null)) _savedFrequencyHz = LfFrequencies.DefaultHz;
        _savedMode = IsEmpty ? SlotColorMode.Default : _colorMode;
        _savedCustom = _customColor;
        _pending = null;
        _cleared = false;
        FindMatch();
        RaiseAll();
    }

    public ICommand PickCommand { get; }
    public ICommand ClearCommand { get; }
    public ICommand SaveToLibraryCommand { get; }
    public ICommand OpenCardCommand { get; }
    public ICommand UpdateSavedCommand { get; }
    public ICommand CompareCommand { get; }

    private void RaiseCard()
    {
        foreach (var name in new[]
                 {
                     nameof(Type), nameof(Nick), nameof(Band), nameof(HasCard), nameof(IsEmpty), nameof(Match), nameof(HasMatch),
                     nameof(IsUnmatched), nameof(Name), nameof(TypeLabel), nameof(UnmatchedSummary), nameof(CanUseCardColor),
                     nameof(HasReadCard), nameof(MatchKind), nameof(MatchStatus), nameof(HasChangedMatch),
                     nameof(IsFullMatch), nameof(IsDataChanged), nameof(IsKeysChanged), nameof(IsUnknownCard),
                     nameof(EditLabel), nameof(SaveLabel), nameof(EditTip), nameof(SaveTip),
                 })
            this.RaisePropertyChanged(name);
        _changed();
    }

    private void RaiseColor()
    {
        foreach (var name in new[]
                 {
                     nameof(ColorMode), nameof(IsColorDefault), nameof(IsColorCard), nameof(IsColorCustom),
                     nameof(CustomColor), nameof(EffectiveColor), nameof(LedPreview),
                 })
            this.RaisePropertyChanged(name);
        _changed();
    }

    private void RaiseAll()
    {
        RaiseCard();
        RaiseColor();
    }
}
