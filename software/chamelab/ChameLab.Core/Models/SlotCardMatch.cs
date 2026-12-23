namespace ChameLab.Models;

public enum SlotCardMatchKind
{
    Unknown,
    Full,
    DataChanged,
    DataAndKeysChanged,
}

public sealed record SlotCardMatch(CardSave? Card, SlotCardMatchKind Kind)
{
    /// <summary>
    /// Classifies how a saved library card compares to a card currently held in a device slot,
    /// normalizing incomplete HF cards with emulator defaults strictly for the comparison.
    /// </summary>
    public static SlotCardMatchKind Compare(CardSave saved, CardSave slotCard)
    {
        if (CardSave.ContentEquals(saved, slotCard))
            return SlotCardMatchKind.Full;
        var normalizedSlot = HfCompactCodec.NormalizeForSlotComparison(slotCard);
        return CompareNormalizedSlot(saved, normalizedSlot, normalizedSlot.IdentityKeysHash());
    }

    internal static SlotCardMatchKind CompareNormalizedSlot(
        CardSave saved,
        CardSave normalizedSlot,
        string? normalizedSlotKeysHash)
    {
        var normalizedSaved = HfCompactCodec.NormalizeForSlotComparison(saved);
        if (CardSave.ContentEquals(normalizedSaved, normalizedSlot))
            return SlotCardMatchKind.Full;
        if (normalizedSlotKeysHash is not null
            && normalizedSaved.IdentityKeysHash() is { } savedHash
            && savedHash == normalizedSlotKeysHash)
            return SlotCardMatchKind.DataChanged;
        return SlotCardMatchKind.DataAndKeysChanged;
    }
}
