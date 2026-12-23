using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.Services.Sqlite;

public sealed partial class LibraryStore
{
    public async Task<KnownCardCounts> GetKnownCardCountsAsync(CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            """
            SELECT
                (SELECT COUNT(*) FROM known_cards),
                (SELECT COUNT(*) FROM known_mifare_keys),
                (SELECT COUNT(*) FROM known_passwords WHERE family = 1),
                (SELECT COUNT(*) FROM known_passwords WHERE family = 2);
            """, ct: ct).ConfigureAwait(false);
        var r = rows[0];
        return new KnownCardCounts(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3));
    }

    public async Task<PagedResult<KnownCardSummary>> QueryKnownCardsPageAsync(
        KnownCardQuery query,
        int offset,
        int limit,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);

        var rows = await _conn.QueryAsync(
            """
            SELECT
                kc.family,
                kc.uid,
                kc.uid_hex,
                kc.tag,
                CASE WHEN kc.family = 0
                     THEN (SELECT COUNT(*) FROM known_mifare_keys km WHERE km.family = 0 AND km.uid = kc.uid)
                     ELSE 0 END AS key_count,
                CASE WHEN kc.family <> 0
                     THEN EXISTS (SELECT 1 FROM known_passwords kp WHERE kp.family = kc.family AND kp.uid = kc.uid)
                     ELSE 0 END AS has_pwd
            FROM known_cards kc
            ORDER BY kc.family ASC, kc.uid_hex ASC;
            """, ct: ct).ConfigureAwait(false);

        var totalLibrary = rows.Count;
        var uidHexes = rows.Select(r => r.GetString(2)).Distinct(StringComparer.Ordinal).ToArray();
        var cardInfosByUid = await LoadCardHintsForKnownUidsAsync(uidHexes, ct).ConfigureAwait(false);

        var search = (query.Filter ?? string.Empty).Trim();
        var uidSearch = search.Replace(" ", string.Empty, StringComparison.Ordinal);

        var matched = new List<KnownCardSummary>();
        var inScopeCount = 0;

        foreach (var r in rows)
        {
            var family = (KnownCardFamily)r.GetInt32(0);
            if (query.Family is { } famFilter && family != famFilter) continue;
            inScopeCount++;

            var uid = r.GetBlob(1);
            var uidHex = r.GetString(2);
            var storedTag = r.GetNullableInt32(3) is { } t ? (TagSpecificType?)t : null;
            var keyCount = r.GetInt32(4);
            var hasPwd = r.GetBoolean(5);

            var cardNames = string.Empty;
            var effectiveTag = storedTag;
            if (cardInfosByUid.TryGetValue(uidHex, out var hints))
            {
                var matchingHints = hints.Where(h =>
                {
                    var f = KnownCardFamilies.Of(h.Tag);
                    return f is null || f == family;
                }).ToArray();
                cardNames = string.Join(", ", matchingHints.Select(h => h.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct());
                if (effectiveTag is null)
                {
                    var savedTags = matchingHints.Select(h => h.Tag).Where(tg => KnownCardFamilies.Of(tg) == family).Distinct().ToArray();
                    if (savedTags.Length == 1) effectiveTag = savedTags[0];
                }
            }

            if (search.Length > 0)
            {
                var typeText = family switch
                {
                    KnownCardFamily.T55xx => effectiveTag is { } tt ? $"{family.DisplayName()} · {tt.DisplayName()}" : family.DisplayName(),
                    _ => effectiveTag?.DisplayName() ?? family.DisplayName(),
                };
                var shortType = family.ShortName(effectiveTag);
                var isMatch = uidHex.Contains(uidSearch, StringComparison.OrdinalIgnoreCase)
                    || cardNames.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || typeText.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || shortType.Contains(search, StringComparison.OrdinalIgnoreCase);
                if (!isMatch) continue;
            }

            matched.Add(new KnownCardSummary(family, uid, uidHex, storedTag, keyCount, hasPwd, cardNames, effectiveTag));
        }

        var paged = matched.Skip(Math.Max(0, offset)).Take(Math.Max(0, limit)).ToArray();
        return new PagedResult<KnownCardSummary>(paged, matched.Count, inScopeCount, totalLibrary);
    }

    private async Task<Dictionary<string, List<(string Name, TagSpecificType Tag)>>> LoadCardHintsForKnownUidsAsync(
        IReadOnlyList<string> uidHexes,
        CancellationToken ct)
    {
        var map = new Dictionary<string, List<(string Name, TagSpecificType Tag)>>(StringComparer.Ordinal);
        if (uidHexes.Count == 0) return map;

        const int chunk = 200;
        for (var i = 0; i < uidHexes.Count; i += chunk)
        {
            var slice = uidHexes.Skip(i).Take(chunk).ToArray();
            var sb = new StringBuilder();
            var parameters = new List<SqliteParam>(slice.Length);
            for (var j = 0; j < slice.Length; j++)
            {
                if (j > 0) sb.Append(',');
                var p = $"@u{j}";
                sb.Append(p);
                parameters.Add(SqliteParam.Text(p, slice[j]));
            }
            var rows = await _conn.QueryAsync(
                $"SELECT uid_hex, name, tag FROM cards WHERE uid_hex IN ({sb}) ORDER BY position ASC, id ASC;",
                parameters, ct).ConfigureAwait(false);
            foreach (var r in rows)
            {
                var hex = r.GetString(0);
                if (!map.TryGetValue(hex, out var list))
                    map[hex] = list = [];
                list.Add((r.GetString(1), (TagSpecificType)r.GetInt32(2)));
            }
        }
        return map;
    }

    public async Task<KnownCard?> GetKnownCardAsync(KnownCardId id, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var uidBytes = Convert.FromHexString(id.Uid);
        var rows = await _conn.QueryAsync(
            "SELECT tag FROM known_cards WHERE family = @fam AND uid = @uid;",
            [SqliteParam.Int("@fam", (int)id.Family), SqliteParam.Blob("@uid", uidBytes)], ct).ConfigureAwait(false);
        if (rows.Count == 0) return null;

        var tag = rows[0].GetNullableInt32(0) is { } t ? (TagSpecificType?)t : null;
        if (id.Family == KnownCardFamily.MifareClassic)
        {
            var keys = await GetKnownMifareKeysForUidAsync(uidBytes, ct).ConfigureAwait(false);
            return new KnownCard(id.Family, id.Uid, tag, keys, null);
        }
        var pwd = await GetKnownPasswordAsync(id.Family, uidBytes, ct).ConfigureAwait(false);
        return new KnownCard(id.Family, id.Uid, tag, [], pwd);
    }

    public async Task<IReadOnlyList<KnownCard>> GetAllKnownCardsAsync(CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var cardRows = await _conn.QueryAsync(
            "SELECT family, uid, uid_hex, tag FROM known_cards ORDER BY family ASC, uid_hex ASC;",
            ct: ct).ConfigureAwait(false);
        var keyRows = await _conn.QueryAsync(
            "SELECT uid, key FROM known_mifare_keys WHERE family = 0 ORDER BY uid, position ASC;",
            ct: ct).ConfigureAwait(false);
        var pwdRows = await _conn.QueryAsync(
            "SELECT family, uid, password FROM known_passwords;",
            ct: ct).ConfigureAwait(false);

        var keysByUid = new Dictionary<string, List<byte[]>>(StringComparer.Ordinal);
        foreach (var kr in keyRows)
        {
            var hex = Convert.ToHexString(kr.GetBlob(0));
            if (!keysByUid.TryGetValue(hex, out var list))
                keysByUid[hex] = list = [];
            list.Add(kr.GetBlob(1));
        }
        var pwds = new Dictionary<(int Family, string UidHex), byte[]>();
        foreach (var pr in pwdRows)
            pwds[(pr.GetInt32(0), Convert.ToHexString(pr.GetBlob(1)))] = pr.GetBlob(2);

        var result = new List<KnownCard>(cardRows.Count);
        foreach (var cr in cardRows)
        {
            var family = (KnownCardFamily)cr.GetInt32(0);
            var uidHex = cr.GetString(2);
            var tag = cr.GetNullableInt32(3) is { } t ? (TagSpecificType?)t : null;
            if (family == KnownCardFamily.MifareClassic)
            {
                var keys = keysByUid.TryGetValue(uidHex, out var kl)
                    ? kl.Select(k => (byte[])k.Clone()).ToArray()
                    : [];
                result.Add(new KnownCard(family, uidHex, tag, keys, null));
            }
            else
            {
                var pwd = pwds.TryGetValue(((int)family, uidHex), out var p) ? (byte[])p.Clone() : null;
                result.Add(new KnownCard(family, uidHex, tag, [], pwd));
            }
        }
        return result;
    }

    public async Task<IReadOnlyList<byte[]>> GetKnownMifareKeysForUidAsync(byte[] uid, CancellationToken ct = default)
    {
        if (uid.Length == 0) return [];
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            "SELECT key FROM known_mifare_keys WHERE family = 0 AND uid = @uid ORDER BY position ASC;",
            [SqliteParam.Blob("@uid", uid)], ct).ConfigureAwait(false);
        return rows.Select(r => r.GetBlob(0)).ToArray();
    }

    public async Task<IReadOnlyList<byte[]>> GetKnownMifareKeysPageAsync(byte[] uid, int offset, int limit, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            "SELECT key FROM known_mifare_keys WHERE family = 0 AND uid = @uid ORDER BY position ASC LIMIT @limit OFFSET @offset;",
            [SqliteParam.Blob("@uid", uid), SqliteParam.Int("@limit", Math.Max(0, limit)), SqliteParam.Int("@offset", Math.Max(0, offset))],
            ct).ConfigureAwait(false);
        return rows.Select(r => r.GetBlob(0)).ToArray();
    }

    public async Task<IReadOnlyList<KnownMifareKey>> GetKnownMifarePositionsForUidAsync(byte[] uid, CancellationToken ct = default)
    {
        if (uid.Length == 0) return [];
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            "SELECT sector, key_type, key FROM known_mifare_positions WHERE family = 0 AND uid = @uid ORDER BY sector ASC, key_type ASC;",
            [SqliteParam.Blob("@uid", uid)], ct).ConfigureAwait(false);
        return rows.Select(r => new KnownMifareKey(
            r.GetInt32(0),
            r.GetInt32(1) == 0 ? MfKeyType.A : MfKeyType.B,
            r.GetBlob(2))).ToArray();
    }

    public async Task<byte[]?> GetKnownPasswordAsync(KnownCardFamily family, byte[] uid, CancellationToken ct = default)
    {
        if (uid.Length == 0 || family == KnownCardFamily.MifareClassic) return null;
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            "SELECT password FROM known_passwords WHERE family = @fam AND uid = @uid;",
            [SqliteParam.Int("@fam", (int)family), SqliteParam.Blob("@uid", uid)], ct).ConfigureAwait(false);
        return rows.Count == 1 ? rows[0].GetBlob(0) : null;
    }

    public async Task<IReadOnlyList<byte[]>> GetAllT55xxPasswordsAsync(CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            "SELECT DISTINCT password FROM known_passwords WHERE family = @fam ORDER BY uid;",
            [SqliteParam.Int("@fam", (int)KnownCardFamily.T55xx)], ct).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<byte[]>(rows.Count);
        foreach (var r in rows)
        {
            var p = r.GetBlob(0);
            if (seen.Add(Convert.ToHexString(p))) result.Add(p);
        }
        return result;
    }

    public async Task RememberKnownMifareKeysAsync(byte[] uid, IEnumerable<byte[]> keys, TagSpecificType? tag = null, CancellationToken ct = default)
    {
        if (uid.Length == 0) return;
        var validKeys = keys.Where(k => k.Length == 6).ToList();
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        try
        {
            var validTag = ValidKnownTag(KnownCardFamily.MifareClassic, tag);
            var cardRows = await _conn.QueryAsync("SELECT tag FROM known_cards WHERE family = 0 AND uid = @uid;",
                [SqliteParam.Blob("@uid", uid)], ct).ConfigureAwait(false);
            var existingKeys = (await _conn.QueryAsync(
                "SELECT key, position FROM known_mifare_keys WHERE family = 0 AND uid = @uid ORDER BY position ASC;",
                [SqliteParam.Blob("@uid", uid)], ct).ConfigureAwait(false));
            var seen = existingKeys.Select(r => Convert.ToHexString(r.GetBlob(0))).ToHashSet(StringComparer.Ordinal);
            var nextPos = existingKeys.Count > 0 ? existingKeys[^1].GetInt32(1) + 1 : 0;

            var toAdd = new List<byte[]>();
            foreach (var k in validKeys)
                if (seen.Add(Convert.ToHexString(k))) toAdd.Add((byte[])k.Clone());

            if (cardRows.Count == 0 && toAdd.Count == 0) return;
            var oldTag = cardRows.Count > 0 && cardRows[0].GetNullableInt32(0) is { } ot ? (TagSpecificType?)ot : null;
            var newTag = validTag ?? oldTag;
            if (cardRows.Count > 0 && toAdd.Count == 0 && newTag == oldTag) return;

            var statements = new List<SqliteStatement>
            {
                new(
                    """
                    INSERT INTO known_cards (family, uid, uid_hex, tag) VALUES (0, @uid, @uhex, @tag)
                    ON CONFLICT(family, uid) DO UPDATE SET tag = COALESCE(@tag, known_cards.tag);
                    """,
                    [SqliteParam.Blob("@uid", uid), SqliteParam.Text("@uhex", Convert.ToHexString(uid)), SqliteParam.Int("@tag", newTag is { } nt ? (int)nt : null)]),
            };
            foreach (var k in toAdd)
            {
                statements.Add(new(
                    "INSERT INTO known_mifare_keys (family, uid, key, position) VALUES (0, @uid, @key, @pos);",
                    [SqliteParam.Blob("@uid", uid), SqliteParam.Blob("@key", k), SqliteParam.Int("@pos", nextPos++)]));
            }
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
            changed = true;
        }
        finally { _writeGate.Release(); }

        if (changed) RaiseKnownKeysLocallyChanged();
    }

    public async Task<int> RemoveKnownMifareKeysAsync(byte[] uid, IReadOnlyList<byte[]> keys, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        int count;
        try
        {
            var uidParam = SqliteParam.Blob("@uid", uid);
            var existing = await _conn.QueryAsync(
                "SELECT key FROM known_mifare_keys WHERE family = 0 AND uid = @uid;", [uidParam], ct).ConfigureAwait(false);
            var have = existing.Select(r => Convert.ToHexString(r.GetBlob(0))).ToHashSet(StringComparer.Ordinal);
            var removed = keys.Where(k => have.Remove(Convert.ToHexString(k))).ToArray();
            count = removed.Length;
            if (count == 0) return 0;
            // The foreign key also removes sector positions referring to each deleted key.
            var statements = removed.Select(key => new SqliteStatement(
                "DELETE FROM known_mifare_keys WHERE family = 0 AND uid = @uid AND key = @key;",
                [uidParam, SqliteParam.Blob("@key", key)])).ToArray();
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        RaiseKnownKeysLocallyChanged();
        return count;
    }

    public async Task RememberKnownMifarePositionsAsync(byte[] uid, IEnumerable<KnownMifareKey> positions, TagSpecificType? tag = null, CancellationToken ct = default)
    {
        if (uid.Length == 0) return;
        var validPos = positions
            .Where(p => p.Key.Length == 6 && p.Sector is >= 0 and < 40 && p.KeyType is MfKeyType.A or MfKeyType.B)
            .ToList();
        if (validPos.Count == 0) return;

        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        try
        {
            var validTag = ValidKnownTag(KnownCardFamily.MifareClassic, tag);
            var cardRows = await _conn.QueryAsync("SELECT tag FROM known_cards WHERE family = 0 AND uid = @uid;",
                [SqliteParam.Blob("@uid", uid)], ct).ConfigureAwait(false);
            var existingKeys = await _conn.QueryAsync(
                "SELECT key, position FROM known_mifare_keys WHERE family = 0 AND uid = @uid ORDER BY position ASC;",
                [SqliteParam.Blob("@uid", uid)], ct).ConfigureAwait(false);
            var existingPos = await _conn.QueryAsync(
                "SELECT sector, key_type, key FROM known_mifare_positions WHERE family = 0 AND uid = @uid;",
                [SqliteParam.Blob("@uid", uid)], ct).ConfigureAwait(false);

            var seenKeys = existingKeys.Select(r => Convert.ToHexString(r.GetBlob(0))).ToHashSet(StringComparer.Ordinal);
            var nextPos = existingKeys.Count > 0 ? existingKeys[^1].GetInt32(1) + 1 : 0;
            var posMap = existingPos.ToDictionary(r => (r.GetInt32(0), r.GetInt32(1)), r => Convert.ToHexString(r.GetBlob(2)));

            var newKeys = new List<byte[]>();
            var upsertPos = new Dictionary<(int Sector, int KeyType), byte[]>();
            foreach (var p in validPos)
            {
                var hex = Convert.ToHexString(p.Key);
                if (seenKeys.Add(hex)) newKeys.Add((byte[])p.Key.Clone());
                var kt = p.KeyType == MfKeyType.A ? 0 : 1;
                if (!posMap.TryGetValue((p.Sector, kt), out var prevHex) || prevHex != hex)
                {
                    posMap[(p.Sector, kt)] = hex;
                    upsertPos[(p.Sector, kt)] = (byte[])p.Key.Clone();
                }
            }

            var oldTag = cardRows.Count > 0 && cardRows[0].GetNullableInt32(0) is { } ot ? (TagSpecificType?)ot : null;
            var newTag = validTag ?? oldTag;
            if (cardRows.Count > 0 && newKeys.Count == 0 && upsertPos.Count == 0 && newTag == oldTag) return;

            var statements = new List<SqliteStatement>
            {
                new(
                    """
                    INSERT INTO known_cards (family, uid, uid_hex, tag) VALUES (0, @uid, @uhex, @tag)
                    ON CONFLICT(family, uid) DO UPDATE SET tag = COALESCE(@tag, known_cards.tag);
                    """,
                    [SqliteParam.Blob("@uid", uid), SqliteParam.Text("@uhex", Convert.ToHexString(uid)), SqliteParam.Int("@tag", newTag is { } nt ? (int)nt : null)]),
            };
            foreach (var k in newKeys)
            {
                statements.Add(new(
                    "INSERT INTO known_mifare_keys (family, uid, key, position) VALUES (0, @uid, @key, @pos);",
                    [SqliteParam.Blob("@uid", uid), SqliteParam.Blob("@key", k), SqliteParam.Int("@pos", nextPos++)]));
            }
            foreach (var ((sector, kt), key) in upsertPos)
            {
                statements.Add(new(
                    """
                    INSERT INTO known_mifare_positions (family, uid, sector, key_type, key) VALUES (0, @uid, @sec, @kt, @key)
                    ON CONFLICT(family, uid, sector, key_type) DO UPDATE SET key = excluded.key;
                    """,
                    [SqliteParam.Blob("@uid", uid), SqliteParam.Int("@sec", sector), SqliteParam.Int("@kt", kt), SqliteParam.Blob("@key", key)]));
            }
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
            changed = true;
        }
        finally { _writeGate.Release(); }

        if (changed) RaiseKnownKeysLocallyChanged();
    }

    public async Task RememberKnownPasswordAsync(KnownCardFamily family, byte[] uid, byte[] pwd, TagSpecificType? tag = null, CancellationToken ct = default)
    {
        if (uid.Length == 0 || pwd.Length != 4 || family == KnownCardFamily.MifareClassic) return;
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        try
        {
            var fam = (int)family;
            var validTag = ValidKnownTag(family, tag);
            var cardRows = await _conn.QueryAsync("SELECT tag FROM known_cards WHERE family = @fam AND uid = @uid;",
                [SqliteParam.Int("@fam", fam), SqliteParam.Blob("@uid", uid)], ct).ConfigureAwait(false);
            var pwdRows = await _conn.QueryAsync("SELECT password FROM known_passwords WHERE family = @fam AND uid = @uid;",
                [SqliteParam.Int("@fam", fam), SqliteParam.Blob("@uid", uid)], ct).ConfigureAwait(false);

            var oldTag = cardRows.Count > 0 && cardRows[0].GetNullableInt32(0) is { } ot ? (TagSpecificType?)ot : null;
            var newTag = validTag ?? oldTag;
            if (cardRows.Count > 0 && newTag == oldTag && pwdRows.Count == 1 && pwdRows[0].GetBlob(0).AsSpan().SequenceEqual(pwd))
                return;

            var statements = new List<SqliteStatement>
            {
                new(
                    """
                    INSERT INTO known_cards (family, uid, uid_hex, tag) VALUES (@fam, @uid, @uhex, @tag)
                    ON CONFLICT(family, uid) DO UPDATE SET tag = COALESCE(@tag, known_cards.tag);
                    """,
                    [SqliteParam.Int("@fam", fam), SqliteParam.Blob("@uid", uid), SqliteParam.Text("@uhex", Convert.ToHexString(uid)), SqliteParam.Int("@tag", newTag is { } nt ? (int)nt : null)]),
                new(
                    """
                    INSERT INTO known_passwords (family, uid, password) VALUES (@fam, @uid, @pwd)
                    ON CONFLICT(family, uid) DO UPDATE SET password = excluded.password;
                    """,
                    [SqliteParam.Int("@fam", fam), SqliteParam.Blob("@uid", uid), SqliteParam.Blob("@pwd", pwd)]),
            };
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
            changed = true;
        }
        finally { _writeGate.Release(); }

        if (changed) RaiseKnownKeysLocallyChanged();
    }

    public async Task ForgetKnownPasswordAsync(KnownCardFamily family, byte[] uid, CancellationToken ct = default)
    {
        if (uid.Length == 0 || family == KnownCardFamily.MifareClassic) return;
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        try
        {
            var deleted = await _conn.ExecuteAsync(
                "DELETE FROM known_cards WHERE family = @fam AND uid = @uid;",
                [SqliteParam.Int("@fam", (int)family), SqliteParam.Blob("@uid", uid)], ct).ConfigureAwait(false);
            changed = deleted > 0;
        }
        finally { _writeGate.Release(); }

        if (changed) RaiseKnownKeysLocallyChanged();
    }

    public async Task ApplyKnownCardEditsAsync(IEnumerable<KnownCard> changed, IEnumerable<KnownCardId> removed, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);

        var normalizedRemoved = removed.Select(NormalizeKnownId).ToList();
        var normalizedChanged = new List<(KnownCardId Id, TagSpecificType? Tag, List<byte[]> Keys, byte[]? Password)>();
        foreach (var card in changed)
        {
            var id = NormalizeKnownId(card.Id);
            var tag = ValidKnownTag(id.Family, card.Tag);
            if (id.Family == KnownCardFamily.MifareClassic)
            {
                if (card.Keys.Any(k => k.Length != 6)) throw new FormatException(Strings.Keys_KeyLength);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var keys = new List<byte[]>();
                foreach (var k in card.Keys)
                    if (seen.Add(Convert.ToHexString(k))) keys.Add((byte[])k.Clone());
                normalizedChanged.Add((id, tag, keys, null));
            }
            else
            {
                if (card.Password is not { Length: 4 } pwd) throw new FormatException(Strings.Common_Password4Bytes);
                normalizedChanged.Add((id, tag, [], (byte[])pwd.Clone()));
            }
        }

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var statements = new List<SqliteStatement>();
            foreach (var id in normalizedRemoved)
            {
                statements.Add(new("DELETE FROM known_cards WHERE family = @fam AND uid = @uid;",
                    [SqliteParam.Int("@fam", (int)id.Family), SqliteParam.Blob("@uid", Convert.FromHexString(id.Uid))]));
            }

            foreach (var (id, tag, keys, pwd) in normalizedChanged)
            {
                var uidBytes = Convert.FromHexString(id.Uid);
                var fam = (int)id.Family;
                statements.Add(new(
                    """
                    INSERT INTO known_cards (family, uid, uid_hex, tag) VALUES (@fam, @uid, @uhex, @tag)
                    ON CONFLICT(family, uid) DO UPDATE SET tag = excluded.tag;
                    """,
                    [SqliteParam.Int("@fam", fam), SqliteParam.Blob("@uid", uidBytes), SqliteParam.Text("@uhex", id.Uid), SqliteParam.Int("@tag", tag is { } t ? (int)t : null)]));

                if (id.Family == KnownCardFamily.MifareClassic)
                {
                    // Preserve surviving positions whose keys remain in the edited list.
                    var surviving = keys.Select(Convert.ToHexString).ToHashSet(StringComparer.Ordinal);
                    var curPos = await _conn.QueryAsync(
                        "SELECT sector, key_type, key FROM known_mifare_positions WHERE family = 0 AND uid = @uid;",
                        [SqliteParam.Blob("@uid", uidBytes)], ct).ConfigureAwait(false);

                    statements.Add(new("DELETE FROM known_mifare_keys WHERE family = 0 AND uid = @uid;",
                        [SqliteParam.Blob("@uid", uidBytes)]));
                    for (var i = 0; i < keys.Count; i++)
                    {
                        statements.Add(new(
                            "INSERT INTO known_mifare_keys (family, uid, key, position) VALUES (0, @uid, @key, @pos);",
                            [SqliteParam.Blob("@uid", uidBytes), SqliteParam.Blob("@key", keys[i]), SqliteParam.Int("@pos", i)]));
                    }
                    foreach (var pr in curPos)
                    {
                        var key = pr.GetBlob(2);
                        if (!surviving.Contains(Convert.ToHexString(key))) continue;
                        statements.Add(new(
                            "INSERT INTO known_mifare_positions (family, uid, sector, key_type, key) VALUES (0, @uid, @sec, @kt, @key);",
                            [SqliteParam.Blob("@uid", uidBytes), SqliteParam.Int("@sec", pr.GetInt32(0)), SqliteParam.Int("@kt", pr.GetInt32(1)), SqliteParam.Blob("@key", key)]));
                    }
                }
                else
                {
                    statements.Add(new(
                        """
                        INSERT INTO known_passwords (family, uid, password) VALUES (@fam, @uid, @pwd)
                        ON CONFLICT(family, uid) DO UPDATE SET password = excluded.password;
                        """,
                        [SqliteParam.Int("@fam", fam), SqliteParam.Blob("@uid", uidBytes), SqliteParam.Blob("@pwd", pwd!)]));
                }
            }

            if (statements.Count > 0)
                await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        RaiseKnownKeysLocallyChanged();
    }

    internal Task RememberCardKeysAsync(IEnumerable<CardSave> cards, CancellationToken ct = default)
    {
        var incoming = CollectCardKeys(cards);
        return incoming.Count == 0 ? Task.CompletedTask : MergeKnownCardsAsync(incoming, ct);
    }

    private static Dictionary<KnownCardId, KnownCardKeys.ParsedEntry> CollectCardKeys(IEnumerable<CardSave> cards)
    {
        var incoming = new Dictionary<KnownCardId, KnownCardKeys.ParsedEntry>();
        foreach (var card in cards)
        {
            if (card.Uid.Length == 0) continue;
            var uid = Convert.ToHexString(card.Uid);
            if (card.Tag.IsMifareClassic())
            {
                var positions = KnownCardKeys.DumpPositions(card.ToMifareDump()).ToList();
                if (positions.Count == 0) continue;
                var id = new KnownCardId(KnownCardFamily.MifareClassic, uid);
                if (!incoming.TryGetValue(id, out var entry))
                    incoming[id] = entry = new(card.Tag, [], null, []);
                foreach (var position in positions)
                {
                    var key = Convert.ToHexString(position.Key);
                    if (!entry.Keys.Contains(key)) entry.Keys.Add(key);
                    if (!entry.Positions.Any(p => p.Sector == position.Sector && p.KeyType == position.KeyType))
                        entry.Positions.Add(new(position.Sector, position.KeyType, key));
                }
            }
            else if (card.Tag.IsUltralight() && card.Tag.UltralightCfg0Page() is > 0 and var cfg0
                && card.Data.Count > cfg0 + 2 && card.Data[cfg0 + 2] is { Length: 4 } pwd
                && (card.Extra.UltralightPasswordKnown || pwd.Any(b => b != 0)))
            {
                // Unauthenticated dumps contain zero placeholders in the unreadable password page.
                incoming.TryAdd(new(KnownCardFamily.Ultralight, uid), new(card.Tag, [], Convert.ToHexString(pwd), []));
            }
        }
        return incoming;
    }

    // Called during library initialization, before normal writes or sync can begin.
    // Each batch is idempotent, and the marker is saved only after the entire library is processed.
    private async Task BackfillKnownCardKeysAsync(CancellationToken ct)
    {
        const int batchSize = 100;
        long? before = null;
        while (true)
        {
            var rows = await _conn.QueryAsync(
                """
                SELECT c.rowid, p.payload_json
                FROM cards c JOIN card_payloads p ON p.card_id = c.id
                WHERE c.sense = 2 AND c.has_data = 1 AND (@before IS NULL OR c.rowid < @before)
                ORDER BY c.rowid DESC LIMIT @limit;
                """,
                [SqliteParam.Int("@before", before), SqliteParam.Int("@limit", batchSize)], ct).ConfigureAwait(false);
            if (rows.Count == 0) break;
            var cards = new List<CardSave>(rows.Count);
            foreach (var row in rows)
            {
                try { cards.Add(CardSave.FromJson(row.GetString(1))); }
                catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentException or OverflowException)
                {
                    RecordDiagnostic($"Known keys backfill skipped unreadable card row {row.GetInt64(0)}");
                }
            }
            var incoming = CollectCardKeys(cards);
            await MergeKnownCardsCoreAsync(incoming, ct).ConfigureAwait(false);
            before = rows[^1].GetInt64(0);
            if (rows.Count < batchSize) break;
        }
        await _conn.ExecuteAsync(
            "INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, '1');",
            [SqliteParam.Text("@k", LibraryDatabaseSchema.KnownCardKeysBackfillKey)], ct).ConfigureAwait(false);
    }

    public Task MergeKnownCardsAsync(JsonNode node, CancellationToken ct = default) =>
        MergeKnownCardsAsync(KnownCardKeys.ParseEntriesForMerge(node), ct);

    private async Task MergeKnownCardsAsync(Dictionary<KnownCardId, KnownCardKeys.ParsedEntry> incoming, CancellationToken ct)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        bool changed;
        try
        {
            changed = await MergeKnownCardsCoreAsync(incoming, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        if (changed) RaiseKnownKeysLocallyChanged();
    }

    private async Task<bool> MergeKnownCardsCoreAsync(Dictionary<KnownCardId, KnownCardKeys.ParsedEntry> incoming, CancellationToken ct)
    {
        var changed = false;
        var statements = new List<SqliteStatement>();
        foreach (var (id, (tag, keys, password, positions)) in incoming)
        {
            var uidBytes = Convert.FromHexString(id.Uid);
            var fam = (int)id.Family;
            var cardRows = await _conn.QueryAsync("SELECT tag FROM known_cards WHERE family = @fam AND uid = @uid;",
                [SqliteParam.Int("@fam", fam), SqliteParam.Blob("@uid", uidBytes)], ct).ConfigureAwait(false);
            var exists = cardRows.Count > 0;
            var localTag = exists && cardRows[0].GetNullableInt32(0) is { } lt ? (TagSpecificType?)lt : null;
            var mergedTag = localTag ?? tag;

            if (!exists || mergedTag != localTag)
            {
                changed = true;
                statements.Add(new(
                    """
                    INSERT INTO known_cards (family, uid, uid_hex, tag) VALUES (@fam, @uid, @uhex, @tag)
                    ON CONFLICT(family, uid) DO UPDATE SET tag = COALESCE(known_cards.tag, excluded.tag);
                    """,
                    [SqliteParam.Int("@fam", fam), SqliteParam.Blob("@uid", uidBytes), SqliteParam.Text("@uhex", id.Uid), SqliteParam.Int("@tag", mergedTag is { } mt ? (int)mt : null)]));
            }

            if (id.Family == KnownCardFamily.MifareClassic)
            {
                var localKeys = await _conn.QueryAsync(
                    "SELECT key, position FROM known_mifare_keys WHERE family = 0 AND uid = @uid ORDER BY position ASC;",
                    [SqliteParam.Blob("@uid", uidBytes)], ct).ConfigureAwait(false);
                var seen = localKeys.Select(r => Convert.ToHexString(r.GetBlob(0))).ToHashSet(StringComparer.Ordinal);
                var nextPos = localKeys.Count > 0 ? localKeys[^1].GetInt32(1) + 1 : 0;
                foreach (var kHex in keys)
                {
                    if (!seen.Add(kHex)) continue;
                    changed = true;
                    statements.Add(new(
                        "INSERT INTO known_mifare_keys (family, uid, key, position) VALUES (0, @uid, @key, @pos);",
                        [SqliteParam.Blob("@uid", uidBytes), SqliteParam.Blob("@key", Convert.FromHexString(kHex)), SqliteParam.Int("@pos", nextPos++)]));
                }

                var localPos = (await _conn.QueryAsync(
                    "SELECT sector, key_type FROM known_mifare_positions WHERE family = 0 AND uid = @uid;",
                    [SqliteParam.Blob("@uid", uidBytes)], ct).ConfigureAwait(false))
                    .Select(r => (r.GetInt32(0), r.GetInt32(1))).ToHashSet();
                foreach (var (sector, kt, kHex) in positions)
                {
                    var ktInt = kt == MfKeyType.A ? 0 : 1;
                    if (!localPos.Add((sector, ktInt))) continue;
                    changed = true;
                    statements.Add(new(
                        "INSERT INTO known_mifare_positions (family, uid, sector, key_type, key) VALUES (0, @uid, @sec, @kt, @key);",
                        [SqliteParam.Blob("@uid", uidBytes), SqliteParam.Int("@sec", sector), SqliteParam.Int("@kt", ktInt), SqliteParam.Blob("@key", Convert.FromHexString(kHex))]));
                }
            }
            else if (password is { } pwdHex)
            {
                var hasLocal = (await _conn.QueryAsync(
                    "SELECT 1 FROM known_passwords WHERE family = @fam AND uid = @uid;",
                    [SqliteParam.Int("@fam", fam), SqliteParam.Blob("@uid", uidBytes)], ct).ConfigureAwait(false)).Count > 0;
                if (!hasLocal)
                {
                    changed = true;
                    statements.Add(new(
                        "INSERT INTO known_passwords (family, uid, password) VALUES (@fam, @uid, @pwd);",
                        [SqliteParam.Int("@fam", fam), SqliteParam.Blob("@uid", uidBytes), SqliteParam.Blob("@pwd", Convert.FromHexString(pwdHex))]));
                }
            }
        }

        if (changed && statements.Count > 0)
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        return changed;
    }

    private void RaiseKnownKeysLocallyChanged()
    {
        KnownKeysChanged?.Invoke();
        KnownKeysLocallyChanged?.Invoke();
    }

    public async Task<JsonObject> ExportKnownCardsJsonAsync(CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var cardRows = await _conn.QueryAsync(
            "SELECT family, uid_hex, tag FROM known_cards ORDER BY family ASC, uid_hex ASC;", ct: ct).ConfigureAwait(false);
        var keyRows = await _conn.QueryAsync(
            "SELECT uid, key FROM known_mifare_keys WHERE family = 0 ORDER BY uid, position ASC;", ct: ct).ConfigureAwait(false);
        var posRows = await _conn.QueryAsync(
            "SELECT uid, sector, key_type, key FROM known_mifare_positions WHERE family = 0 ORDER BY uid, sector ASC, key_type ASC;", ct: ct).ConfigureAwait(false);
        var pwdRows = await _conn.QueryAsync(
            "SELECT family, uid, password FROM known_passwords;", ct: ct).ConfigureAwait(false);

        var keysByUid = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var kr in keyRows)
        {
            var uidHex = Convert.ToHexString(kr.GetBlob(0));
            if (!keysByUid.TryGetValue(uidHex, out var list)) keysByUid[uidHex] = list = [];
            list.Add(Convert.ToHexString(kr.GetBlob(1)));
        }
        var posByUid = new Dictionary<string, List<(int Sector, int KeyType, string KeyHex)>>(StringComparer.Ordinal);
        foreach (var pr in posRows)
        {
            var uidHex = Convert.ToHexString(pr.GetBlob(0));
            if (!posByUid.TryGetValue(uidHex, out var list)) posByUid[uidHex] = list = [];
            list.Add((pr.GetInt32(1), pr.GetInt32(2), Convert.ToHexString(pr.GetBlob(3))));
        }
        var pwds = new Dictionary<(int Family, string UidHex), string>();
        foreach (var pr in pwdRows)
            pwds[(pr.GetInt32(0), Convert.ToHexString(pr.GetBlob(1)))] = Convert.ToHexString(pr.GetBlob(2));

        var arr = new JsonArray();
        foreach (var cr in cardRows)
        {
            var family = (KnownCardFamily)cr.GetInt32(0);
            var uidHex = cr.GetString(1);
            var tag = cr.GetNullableInt32(2) is { } t ? (TagSpecificType?)t : null;
            var obj = new JsonObject { ["family"] = family.JsonName(), ["uid"] = uidHex };
            if (tag is { } tg) obj["tag"] = tg.ToString();
            if (family == KnownCardFamily.MifareClassic)
            {
                var keys = keysByUid.GetValueOrDefault(uidHex) ?? [];
                obj["keys"] = new JsonArray(keys.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
                if (posByUid.TryGetValue(uidHex, out var positions) && positions.Count > 0)
                {
                    obj["sectors"] = new JsonArray(positions.Select(p => (JsonNode)new JsonObject
                    {
                        ["sector"] = p.Sector,
                        ["type"] = p.KeyType == 0 ? "A" : "B",
                        ["key"] = p.KeyHex,
                    }).ToArray());
                }
            }
            else if (pwds.TryGetValue(((int)family, uidHex), out var pwd))
            {
                obj["password"] = pwd;
            }
            arr.Add((JsonNode)obj);
        }
        return new JsonObject { ["version"] = 2, ["cards"] = arr };
    }

    private static KnownCardId NormalizeKnownId(KnownCardId id)
    {
        var uid = Convert.ToHexString(Convert.FromHexString(id.Uid));
        if (uid.Length == 0) throw new FormatException(Strings.Keys_InvalidUid);
        return id with { Uid = uid };
    }

    private static TagSpecificType? ValidKnownTag(KnownCardFamily family, TagSpecificType? tag) =>
        tag is { } t && KnownCardFamilies.Of(t) == family ? t : null;
}
