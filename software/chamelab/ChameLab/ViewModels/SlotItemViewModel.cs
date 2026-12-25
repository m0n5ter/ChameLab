using System;
using System.Collections.Generic;
using System.Linq;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>One entry rendered in a slot card's HF or LF card name strip.</summary>
public sealed record SlotCardNameItem(string Name, bool IsActive, bool ShowSeparator);

/// <summary>Row for one of the eight emulation slots.</summary>
public sealed class SlotItemViewModel(SlotInfo info, CardLibrary? library = null) : ViewModelBase
{
    private SlotInfo _info = info;
    private IReadOnlyList<SlotCardNameItem>? _hfCardItemsCache;
    private IReadOnlyList<SlotCardNameItem>? _lfCardItemsCache;
    private string? _hfNamesCache;
    private string? _lfNamesCache;

    private void InvalidateNameCaches()
    {
        _hfCardItemsCache = null;
        _lfCardItemsCache = null;
        _hfNamesCache = null;
        _lfNamesCache = null;
    }

    /// <summary>Cards in HF and LF lists are named after the saved cards they match.</summary>
    public void OnLibraryChanged()
    {
        InvalidateNameCaches();
        this.RaisePropertyChanged(nameof(HfNames));
        this.RaisePropertyChanged(nameof(HfCardItems));
        this.RaisePropertyChanged(nameof(LfNames));
        this.RaisePropertyChanged(nameof(LfCardItems));
        RaiseLedColors();
    }

    /// <summary>Takes the slot as read back from the device, keeping this row (and the list selection).</summary>
    public void Update(SlotInfo info)
    {
        _info = info;
        InvalidateNameCaches();
        IsActive = info.IsActive;
        foreach (var name in new[]
                 {
                     nameof(Info), nameof(HfNick), nameof(LfNick), nameof(HfType), nameof(LfType),
                     nameof(HasHf), nameof(HasLf), nameof(IsEmpty), nameof(IsEnabled), nameof(HfLed), nameof(LfLed), nameof(LedLeft), nameof(LedRight),
                     nameof(HfLabel), nameof(HfNames), nameof(HfCardItems), nameof(LfLabel), nameof(LfNames), nameof(LfCardItems), nameof(HfTypeLabel), nameof(LfTypeLabel), nameof(Summary),
                 })
            this.RaisePropertyChanged(name);
    }

    internal void SetActiveCardIndex(bool hf, int? index, TagSpecificType? activeType = null, int? activeFrequencyHz = null)
    {
        // The overview and slot list can share SlotInfo, but each row owns its name cache.
        if (hf)
        {
            var value = index ?? 0;
            var nextType = HasHf && activeType is { } t && t != TagSpecificType.Undefined ? t : (TagSpecificType?)null;
            _info.HfProfileSelectedIndex = value;
            if (nextType is { } resolved) _info.HfType = resolved;
            _hfCardItemsCache = null;
            this.RaisePropertyChanged(nameof(HfCardItems));
            this.RaisePropertyChanged(nameof(HfType));
            this.RaisePropertyChanged(nameof(HfTypeLabel));
            RaiseLedColors();
        }
        else if (_info.LfProfileCount > 0 || _info.LfProfileSummaries.Length > 0)
        {
            var value = index ?? 0;
            var nextType = HasLf && activeType is { } t && t != TagSpecificType.Undefined ? t : (TagSpecificType?)null;
            var nextFreq = HasLf && activeFrequencyHz is { } f ? LfFrequencies.Normalize(f) : (int?)null;
            _info.LfProfileSelectedIndex = value;
            if (nextType is { } resolved) _info.LfType = resolved;
            if (nextFreq is { } resolvedFreq) _info.LfFrequencyHz = resolvedFreq;
            _lfCardItemsCache = null;
            this.RaisePropertyChanged(nameof(LfCardItems));
            this.RaisePropertyChanged(nameof(LfType));
            this.RaisePropertyChanged(nameof(LfTypeLabel));
            RaiseLedColors();
        }
        else
        {
            _info.LfCyclePosition = index;
            _lfCardItemsCache = null;
            this.RaisePropertyChanged(nameof(LfCardItems));
            this.RaisePropertyChanged(nameof(LfType));
            this.RaisePropertyChanged(nameof(LfTypeLabel));
            RaiseLedColors();
        }
    }

    private void RaiseLedColors()
    {
        this.RaisePropertyChanged(nameof(HfLed));
        this.RaisePropertyChanged(nameof(LfLed));
        this.RaisePropertyChanged(nameof(LedLeft));
        this.RaisePropertyChanged(nameof(LedRight));
    }

    public int Index => _info.Index;
    public string Header => string.Format(Strings.Slots_SlotN, _info.Index);

    public SlotInfo Info => _info;
    public string HfNick => _info.HfNick;
    public string LfNick => _info.LfNick;

    public TagSpecificType HfType
    {
        get
        {
            if (!HasHf) return TagSpecificType.Undefined;
            var headers = _info.HfProfileHeaders;
            if (headers.Length > 0 && _info.HfProfileSelectedIndex >= 0 && _info.HfProfileSelectedIndex < headers.Length)
                return headers[_info.HfProfileSelectedIndex].Type;
            return _info.HfType;
        }
    }

    public TagSpecificType LfType => ActiveLfCard().Type;

    private (TagSpecificType Type, int FrequencyHz) ActiveLfCard()
    {
        if (!HasLf) return (TagSpecificType.Undefined, LfFrequencies.DefaultHz);
        var summaries = _info.LfProfileSummaries;
        if (summaries.Length > 0)
        {
            if (_info.LfProfileSelectedIndex >= 0 && _info.LfProfileSelectedIndex < summaries.Length)
            {
                var active = summaries[_info.LfProfileSelectedIndex];
                return (active.Type, LfFrequencies.Normalize(active.FrequencyHz));
            }
            return (_info.LfType, LfFrequencies.Normalize(_info.LfFrequencyHz));
        }
        var extras = _info.LfCycleCards;
        if (extras.Length > 0 && _info.LfCyclePosition is { } pos && pos >= 1 && pos - 1 < extras.Length)
        {
            var active = extras[pos - 1];
            return (active.Type, active.EffectiveFrequencyHz);
        }
        return (_info.LfType, LfFrequencies.Normalize(_info.LfFrequencyHz));
    }

    public bool HasHf => _info.HfType != TagSpecificType.Undefined;
    public bool HasLf => _info.LfType != TagSpecificType.Undefined;
    public bool IsEmpty => !HasHf && !HasLf;
    public bool IsEnabled => (_info.HfType != TagSpecificType.Undefined && _info.HfEnabled)
        || (_info.LfType != TagSpecificType.Undefined && _info.LfEnabled);

    /// <summary>The LED color the device shows for each card (#RRGGBB), null when the frequency is empty.</summary>
    public string? HfLed => EffectiveLedColors().Hf;
    public string? LfLed => EffectiveLedColors().Lf;

    private (string? Hf, string? Lf) EffectiveLedColors()
    {
        var hfColor = ResolveSideLedColor(true);
        var lfColor = ResolveSideLedColor(false);
        if (HasHf && HasLf && hfColor is null && lfColor is null)
            return (SlotColors.DefaultDual, SlotColors.DefaultDual);
        return (HasHf ? hfColor ?? SlotColors.DefaultHf : null, HasLf ? lfColor ?? SlotColors.DefaultLf : null);
    }

    private string? ResolveSideLedColor(bool hf)
    {
        var mode = hf ? _info.HfColorMode : _info.LfColorMode;
        if (mode == DeviceSlotColorMode.Default) return null;
        if (mode == DeviceSlotColorMode.Card)
        {
            var activeMeta = ActiveProfileMetadata(hf);
            if (activeMeta is { HasGuid: true } && library?.FindColorById(activeMeta.CardId!.Value.ToString()) is { } libColor)
                return libColor;
            if (ProfileMetadata.NormalizeColor(activeMeta?.Color) is { } metaColor)
                return metaColor;
        }
        return hf ? _info.HfColor : _info.LfColor;
    }

    private ProfileMetadata? ActiveProfileMetadata(bool hf)
    {
        if (hf)
        {
            var headers = _info.HfProfileHeaders;
            if (headers.Length > 0 && _info.HfProfileSelectedIndex >= 0 && _info.HfProfileSelectedIndex < headers.Length)
                return headers[_info.HfProfileSelectedIndex].Meta;
            return null;
        }
        var summaries = _info.LfProfileSummaries;
        if (summaries.Length > 0 && _info.LfProfileSelectedIndex >= 0 && _info.LfProfileSelectedIndex < summaries.Length)
            return summaries[_info.LfProfileSelectedIndex].Meta;
        return null;
    }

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
    public string HfNames => _hfNamesCache ??= BuildHfNames();

    private string BuildHfNames()
    {
        if (!HasHf) return "-";
        var headers = _info.HfProfileHeaders;
        if (headers.Length == 0) return HfLabel;
        var names = headers.Select((card, i) => HfCardName(card, i == 0 && headers.Length == 1)).ToList();
        if (_info.HfProfileCount > headers.Length)
            names.Add($"+{_info.HfProfileCount - headers.Length}");
        return string.Join("  •  ", names);
    }

    /// <summary>Structured HF card entries with active-card state for slot card rendering.</summary>
    public IReadOnlyList<SlotCardNameItem> HfCardItems => _hfCardItemsCache ??= BuildHfCardItems();

    private IReadOnlyList<SlotCardNameItem> BuildHfCardItems()
    {
        if (!HasHf) return [new SlotCardNameItem("-", false, false)];
        var headers = _info.HfProfileHeaders;
        if (headers.Length == 0) return [new SlotCardNameItem(HfLabel, false, false)];
        var totalCount = Math.Max(_info.HfProfileCount, headers.Length);
        var activeIndex = totalCount > 1 && _info.HfProfileSelectedIndex >= 0 && _info.HfProfileSelectedIndex < headers.Length
            ? _info.HfProfileSelectedIndex
            : -1;
        var items = new List<SlotCardNameItem>(headers.Length + (_info.HfProfileCount > headers.Length ? 1 : 0));
        for (var i = 0; i < headers.Length; i++)
            items.Add(new SlotCardNameItem(HfCardName(headers[i], i == 0 && headers.Length == 1), i == activeIndex, i > 0));
        if (_info.HfProfileCount > headers.Length)
            items.Add(new SlotCardNameItem($"+{_info.HfProfileCount - headers.Length}", false, items.Count > 0));
        return items;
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
    public string LfNames => _lfNamesCache ??= BuildLfNames();

    private string BuildLfNames()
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

    /// <summary>Structured LF card entries with active-card state for slot card rendering.</summary>
    public IReadOnlyList<SlotCardNameItem> LfCardItems => _lfCardItemsCache ??= BuildLfCardItems();

    private IReadOnlyList<SlotCardNameItem> BuildLfCardItems()
    {
        if (!HasLf) return [new SlotCardNameItem("-", false, false)];
        var summaries = _info.LfProfileSummaries;
        if (summaries.Length > 0)
        {
            var totalCount = Math.Max(_info.LfProfileCount, summaries.Length);
            var activeIndex = totalCount > 1 && _info.LfProfileSelectedIndex >= 0 && _info.LfProfileSelectedIndex < summaries.Length
                ? _info.LfProfileSelectedIndex
                : -1;
            var items = new List<SlotCardNameItem>(summaries.Length + (_info.LfProfileCount > summaries.Length ? 1 : 0));
            for (var i = 0; i < summaries.Length; i++)
                items.Add(new SlotCardNameItem(LfCardName(summaries[i], i == 0 && summaries.Length == 1), i == activeIndex, i > 0));
            if (_info.LfProfileCount > summaries.Length)
                items.Add(new SlotCardNameItem($"+{_info.LfProfileCount - summaries.Length}", false, items.Count > 0));
            return items;
        }
        var extras = _info.LfCycleCards;
        if (extras.Length == 0) return [new SlotCardNameItem(LfLabel, false, false)];
        var totalLegacy = extras.Length + 1;
        var legacyActive = _info.LfCyclePosition is { } pos && pos >= 0 && pos < totalLegacy ? pos : -1;
        var legacyItems = new List<SlotCardNameItem>(totalLegacy)
        {
            new(LfLabel, legacyActive == 0, false),
        };
        for (var i = 0; i < extras.Length; i++)
            legacyItems.Add(new SlotCardNameItem(ExtraName(extras[i]), legacyActive == i + 1, true));
        return legacyItems;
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
        library?.FindNameByIdentity(card.Type, card.Id)
        ?? LfSlotListViewModel.DefaultName(card);

    /// <summary>Type of the active card, under its name in the slot tile; a dash (hidden) when the frequency is empty.</summary>
    public string HfTypeLabel => HasHf ? HfType.DisplayName() : "-";
    public string LfTypeLabel
    {
        get
        {
            if (!HasLf) return "-";
            var (type, freqHz) = ActiveLfCard();
            return freqHz != LfFrequencies.DefaultHz
                ? $"{type.DisplayName()} · {LfFrequencies.FormatKHz(freqHz)}"
                : type.DisplayName();
        }
    }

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
