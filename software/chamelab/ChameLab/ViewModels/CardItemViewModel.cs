using System;
using System.Linq;
using Avalonia.Media;
using ChameLab.Converters;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Localization;
using ReactiveUI;

namespace ChameLab.ViewModels;

/// <summary>One saved card in the Cards list (summary-backed for SQLite paging, or wrapping an in-memory <see cref="CardSave"/>).</summary>
public sealed class CardItemViewModel : ViewModelBase
{
    public CardItemViewModel(CardSave card)
    {
        LoadedCard = card;
        CardSummary = new CardSummary(
            card.Id,
            card.Folder,
            0,
            card.Name,
            card.Color,
            card.Uid,
            Hex.Compact(card.Uid),
            card.Tag,
            card.Tag,
            card.Sense,
            card.Data.Any(d => d.Length > 0),
            card.ContentHash());
    }

    public CardItemViewModel(CardSummary summary)
    {
        CardSummary = summary;
    }

    public CardSummary CardSummary { get; }
    public CardSave? LoadedCard { get; }

    /// <summary>The full card payload when already loaded in memory; throws if summary-only.</summary>
    public CardSave Card => LoadedCard ?? throw new InvalidOperationException("Card payload has not been loaded yet.");

    public bool IsSavedMatch { get; init; }

    public MifareCardInfo? Inspection
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(TypeLabel));
            this.RaisePropertyChanged(nameof(Summary));
        }
    }

    public string Id => CardSummary.Id;
    public string Folder => CardSummary.Folder;
    public TagSpecificType Tag => CardSummary.Tag;
    public TagSenseType Sense => CardSummary.Sense;
    public byte[] Uid => CardSummary.Uid;
    public string Color => CardSummary.Color;
    public string RawName => CardSummary.Name;

    public string Name => string.IsNullOrWhiteSpace(CardSummary.Name) ? Strings.Common_NoName : CardSummary.Name;
    public string TypeLabel => Inspection?.Type is { } type ? MifareClassic.DisplayName(type) : CardSummary.Tag.DisplayName();
    public bool IsHf => CardSummary.Sense == TagSenseType.Hf;
    public bool IsLf => CardSummary.Sense == TagSenseType.Lf;
    public bool IsUnknownType => CardSummary.Sense == TagSenseType.Undefined;

    public string UidHex => CardSummary.UidDisplay;
    public string UidLabel => IsLf ? "ID" : "UID";
    public string SakHex => LoadedCard?.Sak.ToString("X2") ?? "00";
    public string AtqaHex => LoadedCard is null || LoadedCard.Atqa.Length == 0 ? "-" : Hex.Spaced(CardTags.SwapAtqa(LoadedCard.Atqa));
    public string AtsHex => LoadedCard is null || LoadedCard.Ats.Length == 0 ? "-" : Hex.Spaced(LoadedCard.Ats);

    public IBrush ColorBrush => HexBrushConverter.Brush(CardSummary.Color) ?? Brushes.OrangeRed;

    public bool HasData => CardSummary.HasData;

    /// <summary>A MIFARE Classic card with memory can also be exported as .bin / .eml.</summary>
    public bool CanExportDump => CardSummary.Tag.IsMifareClassic() && HasData;

    public string Summary => $"{TypeLabel} · {UidLabel} {UidHex}";

    public bool Matches(string? filter) =>
        string.IsNullOrWhiteSpace(filter)
        || Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || TypeLabel.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || Hex.Compact(CardSummary.Uid).Contains(filter.Replace(" ", string.Empty), StringComparison.OrdinalIgnoreCase);
}

/// <summary>A slot as a target for "emulate this card", labelled for the card's frequency.</summary>
public sealed class SlotTargetViewModel : ViewModelBase
{
    public SlotTargetViewModel(SlotInfo info, TagSenseType sense)
    {
        Index = info.Index;
        IsActive = info.IsActive;
        var (type, enabled, nick) = sense == TagSenseType.Lf
            ? (info.LfType, info.LfEnabled, info.LfNick)
            : (info.HfType, info.HfEnabled, info.HfNick);
        IsEmpty = type == TagSpecificType.Undefined || !enabled;
        Label = type == TagSpecificType.Undefined ? Strings.Common_Empty : (string.IsNullOrEmpty(nick) ? type.DisplayName() : nick);

        var hasHf = info.HfType != TagSpecificType.Undefined;
        var hasLf = info.LfType != TagSpecificType.Undefined;
        IsSlotEmpty = !hasHf && !hasLf;
        IsSlotEnabled = (hasHf && info.HfEnabled) || (hasLf && info.LfEnabled);
        var (hfLed, lfLed) = SlotColors.Effective(info, hasHf, hasLf);
        LedLeft = hfLed ?? lfLed;
        LedRight = lfLed ?? hfLed;
    }

    public int Index { get; }
    public bool IsActive { get; }
    public bool IsEmpty { get; }
    public bool IsSlotEmpty { get; }
    public bool IsSlotEnabled { get; }
    public string? LedLeft { get; }
    public string? LedRight { get; }
    public string Label { get; }
}
