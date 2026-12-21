using System.Linq;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>Row for one of the eight emulation slots.</summary>
public sealed class SlotItemViewModel(SlotInfo info, CardLibrary? library = null) : ViewModelBase
{
    private SlotInfo _info = info;

    /// <summary>Cards in HF and LF lists are named after the saved cards they match.</summary>
    public void OnLibraryChanged()
    {
        this.RaisePropertyChanged(nameof(HfNames));
        this.RaisePropertyChanged(nameof(LfNames));
    }

    /// <summary>Takes the slot as read back from the device, keeping this row (and the list selection).</summary>
    public void Update(SlotInfo info)
    {
        _info = info;
        IsActive = info.IsActive;
        foreach (var name in new[]
                 {
                     nameof(Info), nameof(HfNick), nameof(LfNick), nameof(HfType), nameof(LfType),
                     nameof(HasHf), nameof(HasLf), nameof(IsEmpty), nameof(IsEnabled), nameof(HfLed), nameof(LfLed), nameof(LedLeft), nameof(LedRight),
                     nameof(HfLabel), nameof(HfNames), nameof(LfLabel), nameof(LfNames), nameof(HfTypeLabel), nameof(LfTypeLabel), nameof(Summary),
                 })
            this.RaisePropertyChanged(name);
    }

    public int Index => _info.Index;
    public string Header => string.Format(Strings.Slots_SlotN, _info.Index);

    public SlotInfo Info => _info;
    public string HfNick => _info.HfNick;
    public string LfNick => _info.LfNick;

    public TagSpecificType HfType => _info.HfType;
    public TagSpecificType LfType => _info.LfType;

    public bool HasHf => _info.HfType != TagSpecificType.Undefined;
    public bool HasLf => _info.LfType != TagSpecificType.Undefined;
    public bool IsEmpty => !HasHf && !HasLf;
    public bool IsEnabled => (_info.HfType != TagSpecificType.Undefined && _info.HfEnabled)
        || (_info.LfType != TagSpecificType.Undefined && _info.LfEnabled);

    /// <summary>The LED color the device shows for each card (#RRGGBB), null when the frequency is empty.</summary>
    public string? HfLed => SlotColors.Effective(_info, HasHf, HasLf).Hf;
    public string? LfLed => SlotColors.Effective(_info, HasHf, HasLf).Lf;

    /// <summary>The two halves of a split LED dot: HF left, LF right; a single card fills both.</summary>
    public string? LedLeft => HfLed ?? LfLed;
    public string? LedRight => LfLed ?? HfLed;

    public string HfLabel => HasHf
        ? (!string.IsNullOrEmpty(_info.HfNick) ? _info.HfNick : _info.HfType.DisplayName())
        : "-";

    public string LfLabel => HasLf
        ? (!string.IsNullOrEmpty(_info.LfNick) ? _info.LfNick : _info.LfType.DisplayName())
        : "-";

    /// <summary>Every card of the HF side in order, named from the library when matched.</summary>
    public string HfNames
    {
        get
        {
            if (!HasHf) return "-";
            var headers = _info.HfProfileHeaders;
            if (headers.Length == 0) return HfLabel;
            var names = headers.Select((card, i) => HfCardName(card, i == 0 && headers.Length == 1)).ToList();
            if (_info.HfProfileCount > headers.Length)
                names.Add($"+{_info.HfProfileCount - headers.Length}");
            return string.Join("  •  ", names);
        }
    }

    private string HfCardName(HfProfileHeader card, bool fallbackToNick)
    {
        if (card.Meta is { HasGuid: true } meta)
        {
            if (library?.FindNameById(meta.CardId!.Value.ToString()) is { } byId)
                return byId;
            if (!string.IsNullOrWhiteSpace(meta.Name))
                return meta.Name;
            return $"{card.Type.DisplayName()} {System.Convert.ToHexString(card.Uid)}";
        }
        return library?.FindNameByIdentity(card.Type, card.Uid, fallbackToNick ? _info.HfNick : null)
            ?? (fallbackToNick && !string.IsNullOrEmpty(_info.HfNick)
                ? _info.HfNick
                : $"{card.Type.DisplayName()} {System.Convert.ToHexString(card.Uid)}");
    }

    /// <summary>Every card of the LF side in the order it cycles through them.</summary>
    public string LfNames
    {
        get
        {
            if (!HasLf) return "-";
            var summaries = _info.LfProfileSummaries;
            if (summaries.Length > 0)
            {
                var names = summaries.Select((card, i) => LfCardName(card, i == 0 && summaries.Length == 1)).ToList();
                if (_info.LfProfileCount > summaries.Length)
                    names.Add($"+{_info.LfProfileCount - summaries.Length}");
                return string.Join("  •  ", names);
            }
            return string.Join("  •  ", _info.LfCycleCards.Select(ExtraName).Prepend(LfLabel));
        }
    }

    private string LfCardName(LfProfileSummary card, bool fallbackToNick)
    {
        if (card.Meta is { HasGuid: true } meta)
        {
            if (library?.FindNameById(meta.CardId!.Value.ToString()) is { } byId)
                return byId;
            if (!string.IsNullOrWhiteSpace(meta.Name))
                return meta.Name;
            return LfSlotListViewModel.DefaultName(new LfCycleCard(card.Type, card.Id, card.FrequencyHz));
        }
        return library?.FindNameByIdentity(card.Type, card.Id, fallbackToNick ? _info.LfNick : null)
            ?? (fallbackToNick && !string.IsNullOrEmpty(_info.LfNick)
                ? _info.LfNick
                : LfSlotListViewModel.DefaultName(new LfCycleCard(card.Type, card.Id, card.FrequencyHz)));
    }

    private string ExtraName(LfCycleCard card) =>
        library?.FindMatch(new CardSave { Tag = card.Type, Uid = card.Id })?.Name
        ?? LfSlotListViewModel.DefaultName(card);

    /// <summary>Type of each card, under its name in the slot tile; a dash (hidden) when the frequency is empty.</summary>
    public string HfTypeLabel => HasHf ? _info.HfType.DisplayName() : "-";
    public string LfTypeLabel => HasLf
        ? (_info.LfFrequencyHz != LfFrequencies.DefaultHz
            ? $"{_info.LfType.DisplayName()} · {LfFrequencies.FormatKHz(_info.LfFrequencyHz)}"
            : _info.LfType.DisplayName())
        : "-";

    public string Summary => IsEmpty
        ? Strings.Slots_EmptySlot
        : string.Join("  •  ",
            new[] { HasHf ? $"HF: {HfNames}" : null, HasLf ? $"LF: {LfNames}" : null }
            .Where(x => x is not null)!);

    public bool IsActive
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = info.IsActive;
}
