using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services.Sqlite;

namespace ChameLab.Services;

/// <summary>The kind of secret a known card holds: MIFARE Classic sector keys, or one password.</summary>
// T55xx is the persisted LF-password family, shared with EM4205/EM4305 by broadcast ID.
public enum KnownCardFamily { MifareClassic, Ultralight, T55xx }

/// <summary>
/// One learned card. <see cref="Tag"/> is the exact type when it was known (for a T55xx, the format it
/// broadcasts); MIFARE Classic cards hold <see cref="Keys"/>, the others one <see cref="Password"/>.
/// </summary>
public sealed record KnownCard(KnownCardFamily Family, string Uid, TagSpecificType? Tag,
    IReadOnlyList<byte[]> Keys, byte[]? Password)
{
    public KnownCardId Id => new(Family, Uid);
}

public readonly record struct KnownCardId(KnownCardFamily Family, string Uid);
public sealed record KnownMifareKey(int Sector, MfKeyType KeyType, byte[] Key);

public static class KnownCardFamilies
{
    public static readonly KnownCardFamily[] All = Enum.GetValues<KnownCardFamily>();

    public static KnownCardFamily? Of(TagSpecificType tag) =>
        tag.IsMifareClassic() ? KnownCardFamily.MifareClassic
        : tag.IsUltralight() ? KnownCardFamily.Ultralight
        : tag.SenseType() == TagSenseType.Lf ? KnownCardFamily.T55xx
        : null;

    public static IReadOnlyList<TagSpecificType> Tags(this KnownCardFamily family) =>
        TagTypeExtensions.All().Where(t => Of(t) == family).ToArray();

    public static string DisplayName(this KnownCardFamily family) => family switch
    {
        KnownCardFamily.MifareClassic => "MIFARE Classic",
        KnownCardFamily.Ultralight => "NTAG / Ultralight",
        _ => "T55XX / EM4305",
    };

    public static string ShortName(this KnownCardFamily family, TagSpecificType? tag) => tag switch
    {
        TagSpecificType.MifareMini => "MFC Mini",
        TagSpecificType.Mifare1024 => "MFC 1K",
        TagSpecificType.Mifare2048 => "MFC 2K",
        TagSpecificType.Mifare4096 => "MFC 4K",
        TagSpecificType.Ntag210 => "NTAG210",
        TagSpecificType.Ntag212 => "NTAG212",
        TagSpecificType.Ntag213 => "NTAG213",
        TagSpecificType.Ntag215 => "NTAG215",
        TagSpecificType.Ntag216 => "NTAG216",
        TagSpecificType.Mf0Icu1 => "UL",
        TagSpecificType.Mf0Icu2 => "UL C",
        TagSpecificType.Mf0Ul11 or TagSpecificType.Mf0Ul21 => "UL EV1",
        { } t when t.IsEm410x() => "EM",
        TagSpecificType.HidProx => "HID",
        TagSpecificType.IoProx => "ioProx",
        TagSpecificType.FarpointePyramid => "Pyramid",
        TagSpecificType.Paradox => "Paradox",
        TagSpecificType.Pac => "PAC",
        TagSpecificType.Viking => "Viking",
        TagSpecificType.Jablotron => "Jablotron",
        TagSpecificType.Indala => "Indala",
        TagSpecificType.Idteck => "IDTECK",
        _ => family switch
        {
            KnownCardFamily.MifareClassic => "MFC",
            KnownCardFamily.Ultralight => "NTAG / UL",
            _ => "T55XX / EM4305",
        },
    };

    public static int SecretLength(this KnownCardFamily family) => family == KnownCardFamily.MifareClassic ? 6 : 4;

    internal static string JsonName(this KnownCardFamily family) => family switch
    {
        KnownCardFamily.MifareClassic => "mifareClassic",
        KnownCardFamily.Ultralight => "ultralight",
        _ => "t55xx",
    };
}

/// <summary>
/// Automatically learned keys, persisted in SQLite through <see cref="LibraryStore"/>:
/// MIFARE Classic keys + per-sector positions, Ultralight / NTAG passwords, and T55xx passwords.
/// </summary>
public sealed class KnownCardKeys
{
    public const string Id = "known-card-keys";
    public static string Name => Strings.Dictionaries_KnownCardKeys;
    public const string LegacyPasswordsSection = "ntagPasswords";
    private const int FormatVersion = 2;

    private readonly LibraryStore _store;

    internal sealed record ParsedPosition(int Sector, MfKeyType KeyType, string Key);
    internal sealed record ParsedEntry(TagSpecificType? Tag, List<string> Keys, string? Password, List<ParsedPosition> Positions);

    public KnownCardKeys(IKeyValueStore store)
        : this(LibraryStore.For(store), ensureReadySync: true)
    {
    }

    internal KnownCardKeys(LibraryStore store, bool ensureReadySync)
    {
        _store = store;
        _store.KnownKeysChanged += () => Changed?.Invoke();
        _store.StateChanged += () => StateChanged?.Invoke();
        if (ensureReadySync && !PlatformLimits.UiThreadMustNotBlock)
            TryEnsureReadySync();
    }

    public bool IsReady => _store.IsReady;

    private void TryEnsureReadySync()
    {
        try { _store.EnsureReadySync(); }
        catch (LibraryDatabaseException) { }
        catch (Exception) { }
    }

    private void EnsureWritable()
    {
        if (!PlatformLimits.UiThreadMustNotBlock) TryEnsureReadySync();
        if (_store.State == LibraryStoreState.Error)
            throw new InvalidOperationException(_store.ErrorMessage ?? "Known keys failed to load.");
    }

    public string? LoadError => _store.State == LibraryStoreState.Error ? _store.ErrorMessage : null;
    public event Action? Changed;
    public event Action? StateChanged;

    // ---- Async APIs -----------------------------------------------------

    public Task<KnownCardCounts> GetCountsAsync(CancellationToken ct = default) =>
        _store.GetKnownCardCountsAsync(ct);

    public Task<PagedResult<KnownCardSummary>> QueryPageAsync(KnownCardQuery query, int offset, int limit, CancellationToken ct = default) =>
        _store.QueryKnownCardsPageAsync(query, offset, limit, ct);

    public Task<KnownCard?> GetCardAsync(KnownCardId id, CancellationToken ct = default) =>
        _store.GetKnownCardAsync(id, ct);

    public Task<IReadOnlyList<byte[]>> ForUidAsync(byte[] uid, CancellationToken ct = default) =>
        _store.GetKnownMifareKeysForUidAsync(uid, ct);

    public Task<IReadOnlyList<byte[]>> GetKeysPageAsync(byte[] uid, int offset, int limit, CancellationToken ct = default) =>
        _store.GetKnownMifareKeysPageAsync(uid, offset, limit, ct);

    public Task<IReadOnlyList<KnownMifareKey>> PositionsForUidAsync(byte[] uid, CancellationToken ct = default) =>
        _store.GetKnownMifarePositionsForUidAsync(uid, ct);

    public Task<byte[]?> PasswordForUidAsync(byte[] uid, CancellationToken ct = default) =>
        _store.GetKnownPasswordAsync(KnownCardFamily.Ultralight, uid, ct);

    public Task<byte[]?> T55xxPasswordForIdAsync(byte[] id, CancellationToken ct = default) =>
        _store.GetKnownPasswordAsync(KnownCardFamily.T55xx, id, ct);

    public Task<IReadOnlyList<byte[]>> AllT55xxPasswordsAsync(CancellationToken ct = default) =>
        _store.GetAllT55xxPasswordsAsync(ct);

    public Task ApplyEditsAsync(IEnumerable<KnownCard> changed, IEnumerable<KnownCardId> removed, CancellationToken ct = default) =>
        _store.ApplyKnownCardEditsAsync(changed, removed, ct);

    public Task MergeAsync(JsonNode node, CancellationToken ct = default) =>
        _store.MergeKnownCardsAsync(node, ct);

    public Task<JsonObject> ToJsonAsync(CancellationToken ct = default) =>
        _store.ExportKnownCardsJsonAsync(ct);

    public Task RememberAsync(byte[] uid, IEnumerable<byte[]> keys, TagSpecificType? tag = null, CancellationToken ct = default) =>
        _store.RememberKnownMifareKeysAsync(uid, keys, tag, ct);

    public Task<int> RemoveKeysAsync(byte[] uid, IReadOnlyList<byte[]> keys, CancellationToken ct = default) =>
        _store.RemoveKnownMifareKeysAsync(uid, keys, ct);

    public Task RememberAsync(MifareDump dump, CancellationToken ct = default) =>
        RememberPositionsAsync(dump.Uid, DumpPositions(dump), MifareClassic.ToSlotTagType(dump.Type), ct);

    public Task RememberAsync(CardSave card, CancellationToken ct = default) =>
        _store.RememberCardKeysAsync([card], ct);

    internal static IEnumerable<KnownMifareKey> DumpPositions(MifareDump dump)
    {
        for (var sector = 0; sector < dump.SectorCount; sector++)
        {
            var trailer = dump.GetBlock(MifareClassic.SectorTrailerBlock(sector));
            var keyA = dump.KeyA[sector];
            var keyB = dump.KeyB[sector];
            if (trailer is { Length: 16 } && trailer.Any(b => b != 0))
            {
                if (!dump.KeyAUnknown[sector]) keyA ??= trailer[..6];
                if (!dump.KeyBUnknown[sector]) keyB ??= trailer[10..];
            }
            if (keyA is { Length: 6 }) yield return new(sector, MfKeyType.A, keyA);
            if (keyB is { Length: 6 }) yield return new(sector, MfKeyType.B, keyB);
        }
    }

    public Task RememberPositionAsync(byte[] uid, int sector, MfKeyType type, byte[] key, TagSpecificType? tag = null, CancellationToken ct = default) =>
        _store.RememberKnownMifarePositionsAsync(uid, [new(sector, type, key)], tag, ct);

    public Task RememberPositionsAsync(byte[] uid, IEnumerable<KnownMifareKey> positions, TagSpecificType? tag = null, CancellationToken ct = default) =>
        _store.RememberKnownMifarePositionsAsync(uid, positions, tag, ct);

    public Task RememberPasswordAsync(byte[] uid, byte[] pwd, TagSpecificType? tag = null, CancellationToken ct = default) =>
        _store.RememberKnownPasswordAsync(KnownCardFamily.Ultralight, uid, pwd, tag, ct);

    public Task RememberT55xxPasswordAsync(byte[] id, byte[] pwd, TagSpecificType? tag = null, CancellationToken ct = default) =>
        _store.RememberKnownPasswordAsync(KnownCardFamily.T55xx, id, pwd, tag, ct);

    public Task ForgetT55xxPasswordAsync(byte[] id, CancellationToken ct = default) =>
        _store.ForgetKnownPasswordAsync(KnownCardFamily.T55xx, id, ct);

    // ---- Synchronous APIs -----------------------------------------------

    public int CardCount => GetCountsSync().CardCount;
    public int KeyCount => GetCountsSync().KeyCount;
    public int PasswordCount => GetCountsSync().PasswordCount;
    public int T55xxPasswordCount => GetCountsSync().T55xxPasswordCount;

    private KnownCardCounts GetCountsSync()
    {
        TryEnsureReadySync();
        return LoadError is not null ? new(0, 0, 0, 0) : _store.GetKnownCardCountsAsync().GetAwaiter().GetResult();
    }

    public IReadOnlyList<KnownCard> Cards
    {
        get
        {
            TryEnsureReadySync();
            return LoadError is not null ? [] : _store.GetAllKnownCardsAsync().GetAwaiter().GetResult();
        }
    }

    public IReadOnlyList<byte[]> ForUid(byte[] uid)
    {
        TryEnsureReadySync();
        return LoadError is not null ? [] : _store.GetKnownMifareKeysForUidAsync(uid).GetAwaiter().GetResult();
    }

    public IReadOnlyList<KnownMifareKey> PositionsForUid(byte[] uid)
    {
        TryEnsureReadySync();
        return LoadError is not null ? [] : _store.GetKnownMifarePositionsForUidAsync(uid).GetAwaiter().GetResult();
    }

    public byte[]? PasswordForUid(byte[] uid)
    {
        TryEnsureReadySync();
        return LoadError is not null ? null : _store.GetKnownPasswordAsync(KnownCardFamily.Ultralight, uid).GetAwaiter().GetResult();
    }

    public byte[]? T55xxPasswordForId(byte[] id)
    {
        TryEnsureReadySync();
        return LoadError is not null ? null : _store.GetKnownPasswordAsync(KnownCardFamily.T55xx, id).GetAwaiter().GetResult();
    }

    public IReadOnlyList<byte[]> AllT55xxPasswords()
    {
        TryEnsureReadySync();
        return LoadError is not null ? [] : _store.GetAllT55xxPasswordsAsync().GetAwaiter().GetResult();
    }

    public void ApplyEdits(IEnumerable<KnownCard> changed, IEnumerable<KnownCardId> removed)
    {
        EnsureWritable();
        _store.ApplyKnownCardEditsAsync(changed, removed).GetAwaiter().GetResult();
    }

    public JsonObject ToJson()
    {
        TryEnsureReadySync();
        return LoadError is not null ? new JsonObject { ["version"] = FormatVersion, ["cards"] = new JsonArray() }
            : _store.ExportKnownCardsJsonAsync().GetAwaiter().GetResult();
    }

    public void Merge(JsonNode node)
    {
        EnsureWritable();
        _store.MergeKnownCardsAsync(node).GetAwaiter().GetResult();
    }

    public void Remember(byte[] uid, IEnumerable<byte[]> keys, TagSpecificType? tag = null)
    {
        EnsureWritable();
        _store.RememberKnownMifareKeysAsync(uid, keys, tag).GetAwaiter().GetResult();
    }

    public void Remember(MifareDump dump) => RememberPositions(dump.Uid,
        DumpPositions(dump), MifareClassic.ToSlotTagType(dump.Type));

    public void RememberPosition(byte[] uid, int sector, MfKeyType type, byte[] key, TagSpecificType? tag = null) =>
        RememberPositions(uid, [new(sector, type, key)], tag);

    private void RememberPositions(byte[] uid, IEnumerable<KnownMifareKey> positions, TagSpecificType? tag)
    {
        EnsureWritable();
        _store.RememberKnownMifarePositionsAsync(uid, positions, tag).GetAwaiter().GetResult();
    }

    public void RememberPassword(byte[] uid, byte[] pwd, TagSpecificType? tag = null)
    {
        EnsureWritable();
        _store.RememberKnownPasswordAsync(KnownCardFamily.Ultralight, uid, pwd, tag).GetAwaiter().GetResult();
    }

    public void RememberT55xxPassword(byte[] id, byte[] pwd, TagSpecificType? tag = null)
    {
        EnsureWritable();
        _store.RememberKnownPasswordAsync(KnownCardFamily.T55xx, id, pwd, tag).GetAwaiter().GetResult();
    }

    public void ForgetT55xxPassword(byte[] id)
    {
        EnsureWritable();
        _store.ForgetKnownPasswordAsync(KnownCardFamily.T55xx, id).GetAwaiter().GetResult();
    }

    // ---- Shared JSON parsing for BackupService.Merge --------------------

    internal static Dictionary<KnownCardId, ParsedEntry> ParseEntriesForMerge(JsonNode? node)
    {
        if (node is not JsonObject root) throw new FormatException(Strings.Keys_ExpectedGrouped);
        return root.ContainsKey("version") ? ParseCards(root) : ParseLegacy(root);
    }

    private static Dictionary<KnownCardId, ParsedEntry> ParseCards(JsonObject root)
    {
        if (root["version"]?.GetValue<int>() is not FormatVersion || root["cards"] is not JsonArray cards)
            throw new FormatException(Strings.Keys_ExpectedGrouped);
        var result = new Dictionary<KnownCardId, ParsedEntry>();
        foreach (var node in cards)
        {
            if (node is not JsonObject card) throw new FormatException(Strings.Keys_InvalidUidGroup);
            var familyName = card["family"]?.GetValue<string>();
            var family = KnownCardFamilies.All.Cast<KnownCardFamily?>().FirstOrDefault(f => f!.Value.JsonName() == familyName)
                ?? throw new FormatException(Strings.Keys_InvalidUidGroup);
            var uid = ParseUid(card["uid"]?.GetValue<string>());
            var tag = Enum.TryParse<TagSpecificType>(card["tag"]?.GetValue<string>(), out var t) ? ValidTag(family, t) : null;
            var id = new KnownCardId(family, uid);
            if (family == KnownCardFamily.MifareClassic)
            {
                if (card["keys"] is not JsonArray keys) throw new FormatException(Strings.Keys_InvalidUidGroup);
                AddKeys(result, id, tag, keys);
                if (card["sectors"] is JsonArray positions)
                {
                    foreach (var nodePosition in positions)
                    {
                        var sector = nodePosition?["sector"]?.GetValue<int>() ?? -1;
                        var type = nodePosition?["type"]?.GetValue<string>();
                        var key = Convert.FromHexString(nodePosition?["key"]?.GetValue<string>() ?? "");
                        if (sector is < 0 or >= 40 || type is not ("A" or "B") || key.Length != 6)
                            throw new FormatException(Strings.Keys_InvalidKey);
                        var hex = Convert.ToHexString(key);
                        if (!result[id].Keys.Contains(hex)) result[id].Keys.Add(hex);
                        var kt = type == "A" ? MfKeyType.A : MfKeyType.B;
                        result[id].Positions.RemoveAll(p => p.Sector == sector && p.KeyType == kt);
                        result[id].Positions.Add(new(sector, kt, hex));
                    }
                }
            }
            else
            {
                result[id] = new(tag, [], ParsePassword(card["password"]?.GetValue<string>()), []);
            }
        }
        return result;
    }

    private static Dictionary<KnownCardId, ParsedEntry> ParseLegacy(JsonObject root)
    {
        var result = new Dictionary<KnownCardId, ParsedEntry>();
        foreach (var (uid, value) in root)
        {
            if (uid == LegacyPasswordsSection)
            {
                if (value is not JsonObject section) throw new FormatException(Strings.Keys_InvalidPasswordSection);
                foreach (var (cardUid, pwd) in section)
                {
                    result[new(KnownCardFamily.Ultralight, ParseUid(cardUid))] =
                        new(null, [], ParsePassword(pwd?.GetValue<string>()), []);
                }
                continue;
            }
            if (value is not JsonArray keys) throw new FormatException(Strings.Keys_InvalidUidGroup);
            AddKeys(result, new(KnownCardFamily.MifareClassic, ParseUid(uid)), null, keys);
        }
        return result;
    }

    private static void AddKeys(Dictionary<KnownCardId, ParsedEntry> result, KnownCardId id, TagSpecificType? tag, JsonArray keys)
    {
        if (!result.TryGetValue(id, out var entry)) result[id] = entry = new(tag, [], null, []);
        var existing = entry.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var bytes = Convert.FromHexString(key?.GetValue<string>() ?? "");
            if (bytes.Length != 6) throw new FormatException(Strings.Keys_InvalidKey);
            var hex = Convert.ToHexString(bytes);
            if (existing.Add(hex)) entry.Keys.Add(hex);
        }
    }

    private static TagSpecificType? ValidTag(KnownCardFamily family, TagSpecificType? tag) =>
        tag is { } t && KnownCardFamilies.Of(t) == family ? t : null;

    private static string ParseUid(string? uid)
    {
        var normalized = Convert.ToHexString(Convert.FromHexString(uid ?? ""));
        if (normalized.Length == 0) throw new FormatException(Strings.Keys_InvalidUidGroup);
        return normalized;
    }

    private static string ParsePassword(string? pwd)
    {
        var bytes = Convert.FromHexString(pwd ?? "");
        if (bytes.Length != 4) throw new FormatException(Strings.Keys_InvalidPassword);
        return Convert.ToHexString(bytes);
    }
}
