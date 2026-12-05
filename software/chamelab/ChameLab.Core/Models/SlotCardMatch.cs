namespace ChameLab.Models;

public enum SlotCardMatchKind
{
    Unknown,
    Full,
    DataChanged,
    DataAndKeysChanged,
}

public sealed record SlotCardMatch(CardSave? Card, SlotCardMatchKind Kind);
