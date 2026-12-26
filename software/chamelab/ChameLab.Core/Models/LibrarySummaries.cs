using System.Collections.Generic;
using System.Linq;
using ChameLab.Protocol;
using ChameLab.Services;

namespace ChameLab.Models;

public enum CardSortOrder
{
    Manual,
    Name,
    NameDesc,
    Type,
    TypeDesc,
    AddedDesc,
    AddedAsc,
}

public enum DictionarySortOrder
{
    Manual,
    Name,
    NameDesc,
    Size,
    SizeAsc,
    AddedDesc,
    AddedAsc,
}

/// <summary>
/// Lightweight card metadata loaded from the SQLite <c>cards</c> index table without touching <c>card_payloads</c>.
/// </summary>
public sealed record CardSummary(
    string Id,
    string Folder,
    int Position,
    string Name,
    string Color,
    byte[] Uid,
    string UidHex,
    TagSpecificType Tag,
    TagSpecificType SlotTag,
    TagSenseType Sense,
    bool HasData,
    string ContentHash)
{
    public string UidDisplay => Uid.Length == 0 ? "-" : Hex.Spaced(Uid);
}

public sealed record CardQuery(
    string Folder = "",
    string? Filter = null,
    TagSenseType? SenseFilter = null,
    TagSpecificType? TagFilter = null,
    CardSortOrder Sort = CardSortOrder.Name,
    string? UnnamedLabel = null,
    bool IncludeSubfolders = false);

/// <summary>
/// Lightweight dictionary metadata loaded from <c>dictionaries</c> and <c>dictionary_key_lengths</c>
/// without materializing rows from <c>dictionary_keys</c>.
/// </summary>
public sealed record DictionarySummary(
    string Id,
    string Folder,
    int Position,
    string Name,
    string Color,
    int EmptyKeyLength,
    int KeyCount,
    int KeyLength,
    IReadOnlyList<int> KeyLengths)
{
    public KeyDictionaryType Type => KeyLength switch
    {
        4 => KeyDictionaryType.T55xx,
        6 => KeyDictionaryType.MifareClassic,
        _ => KeyDictionaryType.Generic,
    };

    public bool HasKeysOfLength(int length) =>
        KeyCount == 0 ? EmptyKeyLength == length : KeyLengths.Contains(length);
}

public sealed record DictionaryQuery(
    string Folder = "",
    string? Filter = null,
    int KeyLengthFilter = 0,
    DictionarySortOrder Sort = DictionarySortOrder.Name,
    string? UnnamedLabel = null,
    bool IncludeSubfolders = false);

public sealed record KnownCardSummary(
    KnownCardFamily Family,
    byte[] Uid,
    string UidHex,
    TagSpecificType? Tag,
    int KeyCount,
    bool HasPassword,
    string CardNames,
    TagSpecificType? EffectiveTag = null)
{
    public KnownCardId Id => new(Family, UidHex);
    public string DisplayUid => Hex.Spaced(Uid);
}

public sealed record KnownCardQuery(KnownCardFamily? Family = null, string? Filter = null);

public sealed record KnownCardCounts(int CardCount, int KeyCount, int PasswordCount, int T55xxPasswordCount);

public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int TotalMatchedCount,
    int TotalInScopeCount,
    int TotalLibraryCount);
