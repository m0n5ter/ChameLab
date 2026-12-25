using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using ChameLab.Protocol;
using ChameLab.Localization;
using Org.BouncyCastle.Crypto.Digests;

namespace ChameLab.Models;

/// <summary>Extras that are not part of the block / page data.</summary>
public sealed class CardSaveExtra
{
    public MifareCardInfo? MifareInfo { get; set; }
    public DesfireSnapshot? Desfire { get; set; }
    public byte[] UltralightVersion { get; set; } = [];
    public byte[] UltralightSignature { get; set; } = [];
    public List<int> UltralightCounters { get; set; } = [];
    /// <summary>The password page contains a confirmed PWD, even when its four bytes are zero.</summary>
    public bool UltralightPasswordKnown { get; set; }

    /// <summary>
    /// MIFARE Classic sectors whose trailer was read but whose key A / key B is not known: the
    /// trailer holds zeros there, not the key. Stored as "unknown" so older cards (without the
    /// lists) keep treating every trailer key as real. ChameLab only (ChameleonUltraGUI ignores them).
    /// </summary>
    public List<int> UnknownKeyA { get; set; } = [];
    public List<int> UnknownKeyB { get; set; } = [];
}

/// <summary>
/// A card saved in the local library: identity (UID/SAK/ATQA/ATS), tag type and
/// optional memory contents (16-byte MIFARE Classic blocks or 4-byte
/// Ultralight pages). For LF tags <see cref="Uid"/> holds the raw emulator ID.
/// The JSON shape matches the ChameleonUltraGUI <c>CardSave</c>, so
/// exports move freely between the two apps.
/// </summary>
public sealed class CardSave
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public TagSpecificType Tag { get; set; } = TagSpecificType.Undefined;
    public byte[] Uid { get; set; } = [];
    public byte Sak { get; set; }
    public byte[] Atqa { get; set; } = [];
    public byte[] Ats { get; set; } = [];
    public List<byte[]> Data { get; set; } = [];
    public CardSaveExtra Extra { get; set; } = new();

    /// <summary>Accent color as <c>#RRGGBB</c>.</summary>
    public string Color { get; set; } = DefaultColor;

    public const string DefaultColor = "#FF4000"; // the palette color nearest ChameleonUltraGUI's Colors.deepOrange

    /// <summary>The path of the folder the card is filed in (see <see cref="FolderPath"/>); empty for none. ChameLab only (ChameleonUltraGUI ignores it).</summary>
    public string Folder { get; set; } = string.Empty;

    public TagSenseType Sense => Tag.SenseType();

    public bool IsDesfireSnapshot => Extra.Desfire is not null;

    public string UidHex => Uid.Length == 0 ? "-" : Hex.Spaced(Uid);

    public CardSave Clone()
    {
        var json = ToJson();
        var copy = FromJson(json);
        copy.Id = Guid.NewGuid().ToString();
        return copy;
    }

    /// <summary>
    /// SHA-256 hex digest of the card's slot-comparable content (slot-normalized tag type, UID/ID,
    /// SAK, ATQA, ATS, memory blocks/pages, and Ultralight version/signature/counters).
    /// Excludes local metadata (<see cref="Id"/>, <see cref="Name"/>, <see cref="Color"/>,
    /// <see cref="Folder"/>) and recovery annotations (<see cref="CardSaveExtra.UnknownKeyA"/>,
    /// <see cref="CardSaveExtra.UnknownKeyB"/>, <see cref="CardSaveExtra.UltralightPasswordKnown"/>)
    /// and inspection results (<see cref="CardSaveExtra.MifareInfo"/>).
    /// </summary>
    public string ContentHash()
    {
        var hash = new Sha256Digest();
        Span<byte> buf = stackalloc byte[4];

        BinaryPrimitives.WriteUInt16BigEndian(buf, (ushort)ChameleonClient.SlotTypeFor(Tag));
        hash.BlockUpdate(buf[..2]);

        AppendBytes(hash, Uid, buf);
        buf[0] = Sak;
        hash.BlockUpdate(buf[..1]);
        AppendBytes(hash, Atqa, buf);
        AppendBytes(hash, Ats, buf);

        BinaryPrimitives.WriteInt32BigEndian(buf, Data.Count);
        hash.BlockUpdate(buf);
        foreach (var block in Data) AppendBytes(hash, block, buf);

        AppendBytes(hash, Extra.UltralightVersion, buf);
        AppendBytes(hash, Extra.UltralightSignature, buf);
        BinaryPrimitives.WriteInt32BigEndian(buf, Extra.UltralightCounters.Count);
        hash.BlockUpdate(buf);
        foreach (var counter in Extra.UltralightCounters)
        {
            BinaryPrimitives.WriteInt32BigEndian(buf, counter);
            hash.BlockUpdate(buf);
        }

        Span<byte> digest = stackalloc byte[32];
        hash.DoFinal(digest);
        return Convert.ToHexString(digest);
    }

    private static void AppendBytes(Sha256Digest hash, byte[] bytes, Span<byte> lenBuf)
    {
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, bytes.Length);
        hash.BlockUpdate(lenBuf);
        if (bytes.Length > 0) hash.BlockUpdate(bytes);
    }

    /// <summary>SHA-256 of slot type, UID and every sector's key A and key B.
    /// Missing or unknown Classic keys cannot establish a key match.</summary>
    public string? IdentityKeysHash()
    {
        if (Uid.Length == 0) return null;
        var hash = new Sha256Digest();
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(buf, (ushort)ChameleonClient.SlotTypeFor(Tag));
        hash.BlockUpdate(buf[..2]);
        AppendBytes(hash, Uid, buf);
        if (Tag.IsMifareClassic())
        {
            var sectors = Tag switch
            {
                TagSpecificType.MifareMini => 5,
                TagSpecificType.Mifare2048 => 32,
                TagSpecificType.Mifare4096 => 40,
                _ => 16,
            };
            for (var sector = 0; sector < sectors; sector++)
            {
                var trailer = MifareClassic.SectorTrailerBlock(sector);
                if (trailer >= Data.Count || Data[trailer].Length != 16
                    || Extra.UnknownKeyA.Contains(sector) || Extra.UnknownKeyB.Contains(sector)) return null;
                hash.BlockUpdate(Data[trailer].AsSpan(0, 6));
                hash.BlockUpdate(Data[trailer].AsSpan(10, 6));
            }
        }
        Span<byte> digest = stackalloc byte[32];
        hash.DoFinal(digest);
        return Convert.ToHexString(digest);
    }

    /// <summary>
    /// Full comparison of two cards' slot-comparable content (matching <see cref="ContentHash"/>).
    /// </summary>
    public static bool ContentEquals(CardSave a, CardSave b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (ChameleonClient.SlotTypeFor(a.Tag) != ChameleonClient.SlotTypeFor(b.Tag)) return false;
        if (a.Sak != b.Sak) return false;
        if (!a.Uid.AsSpan().SequenceEqual(b.Uid)) return false;
        if (!a.Atqa.AsSpan().SequenceEqual(b.Atqa)) return false;
        if (!a.Ats.AsSpan().SequenceEqual(b.Ats)) return false;
        if (a.Data.Count != b.Data.Count) return false;
        for (var i = 0; i < a.Data.Count; i++)
            if (!a.Data[i].AsSpan().SequenceEqual(b.Data[i])) return false;
        if (!a.Extra.UltralightVersion.AsSpan().SequenceEqual(b.Extra.UltralightVersion)) return false;
        if (!a.Extra.UltralightSignature.AsSpan().SequenceEqual(b.Extra.UltralightSignature)) return false;
        if (!a.Extra.UltralightCounters.SequenceEqual(b.Extra.UltralightCounters)) return false;
        return true;
    }

    // ---- JSON ----------------------------------------------------------

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["id"] = Id,
            ["uid"] = Hex.Spaced(Uid),
            ["sak"] = (int)Sak,
            ["atqa"] = ToArray(Atqa),
            ["ats"] = ToArray(Ats),
            ["name"] = Name,
            ["tag"] = (int)Tag,
            ["color"] = Color,
            ["data"] = new JsonArray(Data.Select(d => (JsonNode)ToArray(d)).ToArray()),
        };

        var extra = new JsonObject();
        if (Extra.MifareInfo is { } info) extra["mifareInfo"] = info.ToJson();
        if (Extra.Desfire is { } desfire) extra["desfire"] = desfire.ToJson();
        if (Extra.UltralightSignature.Length > 0) extra["ultralightSignature"] = ToArray(Extra.UltralightSignature);
        if (Extra.UltralightVersion.Length > 0) extra["ultralightVersion"] = ToArray(Extra.UltralightVersion);
        if (Extra.UltralightCounters.Count > 0)
            extra["ultralightCounters"] = new JsonArray(Extra.UltralightCounters.Select(c => (JsonNode)c).ToArray());
        if (Extra.UltralightPasswordKnown) extra["ultralightPasswordKnown"] = true;
        if (Extra.UnknownKeyA.Count > 0) extra["unknownKeyA"] = ToSectors(Extra.UnknownKeyA);
        if (Extra.UnknownKeyB.Count > 0) extra["unknownKeyB"] = ToSectors(Extra.UnknownKeyB);
        o["extra"] = extra;
        if (Folder.Length > 0) o["folder"] = Folder;
        return o;
    }

    /// <summary>
    /// Serializes the card for automatic cross-device sync, omitting sensitive
    /// DESFire transit/application snapshots.
    /// </summary>
    public JsonObject ToSyncJson()
    {
        var o = ToJson();
        if (o["extra"] is JsonObject extra)
            extra.Remove("desfire");
        return o;
    }

    public static CardSave FromJson(JsonNode node)
    {
        if (node is not JsonObject o)
            throw new FormatException(Strings.Import_CardNotObject);

        var card = new CardSave
        {
            Id = (string?)o["id"] ?? Guid.NewGuid().ToString(),
            Name = (string?)o["name"] ?? string.Empty,
            Uid = Hex.Parse((string?)o["uid"] ?? string.Empty),
            Sak = (byte)((int?)o["sak"] ?? 0),
            Atqa = FromArray(o["atqa"]),
            Ats = FromArray(o["ats"]),
            Tag = ParseTag(o["tag"]),
            Color = NormalizeColor((string?)o["color"]),
            Folder = NormalizeFolder((string?)o["folder"]),
        };
        // Older versions saved the ATQA of cards entered by hand high byte first.
        card.Atqa = CardTags.FixSwappedAtqa(card.Tag, card.Atqa);

        if (o["data"] is JsonArray data)
            card.Data = data.Select(FromArray).ToList();

        if (o["extra"] is JsonObject extra)
        {
            card.Extra.MifareInfo = MifareCardInfo.FromJson(extra["mifareInfo"]);
            card.Extra.Desfire = DesfireSnapshot.FromJson(extra["desfire"]);
            card.Extra.UltralightSignature = FromArray(extra["ultralightSignature"]);
            card.Extra.UltralightVersion = FromArray(extra["ultralightVersion"]);
            if (extra["ultralightCounters"] is JsonArray counters)
                card.Extra.UltralightCounters = counters.Select(c => (int?)c ?? 0).ToList();
            card.Extra.UltralightPasswordKnown = (bool?)extra["ultralightPasswordKnown"] ?? false;
            card.Extra.UnknownKeyA = FromSectors(extra["unknownKeyA"]);
            card.Extra.UnknownKeyB = FromSectors(extra["unknownKeyB"]);
        }
        return card;
    }

    public static CardSave FromJson(string json) =>
        FromJson(JsonNode.Parse(json) ?? throw new FormatException(Strings.Import_EmptyJson));

    private static JsonArray ToArray(byte[] bytes) =>
        new(bytes.Select(b => (JsonNode)(int)b).ToArray());

    private static byte[] FromArray(JsonNode? node) => node is JsonArray a
        ? a.Select(v => (byte)((int?)v ?? 0)).ToArray()
        : [];

    private static JsonArray ToSectors(IEnumerable<int> sectors) =>
        new(sectors.Distinct().Order().Select(s => (JsonNode)s).ToArray());

    private static List<int> FromSectors(JsonNode? node) => node is JsonArray a
        ? a.Select(v => (int?)v ?? -1).Where(s => s >= 0).Distinct().Order().ToList()
        : [];

    private static TagSpecificType ParseTag(JsonNode? node)
    {
        // ChameleonUltraGUI writes the numeric tag value; tolerate enum names as well.
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var n) && Enum.IsDefined(typeof(TagSpecificType), (ushort)n))
                return (TagSpecificType)n;
            if (v.TryGetValue<string>(out var s) && Enum.TryParse<TagSpecificType>(s, true, out var t))
                return t;
        }
        return TagSpecificType.Undefined;
    }

    /// <summary>The folder path cleaned up (see <see cref="FolderPath.Normalize"/>).</summary>
    public static string NormalizeFolder(string? folder) => FolderPath.Normalize(folder);

    public static string NormalizeColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color)) return DefaultColor;
        var c = color.Trim().TrimStart('#');
        if (c.Length == 8) c = c[2..]; // AARRGGBB → RRGGBB
        return c.Length == 6 && Hex.IsHex(c) ? "#" + c.ToUpperInvariant() : DefaultColor;
    }
}

/// <summary>Hex string helpers tolerant of spaces, colons and dashes.</summary>
public static class Hex
{
    public static string Spaced(byte[] bytes) =>
        string.Join(' ', bytes.Select(b => b.ToString("X2")));

    public static string Compact(byte[] bytes) => Convert.ToHexString(bytes);

    public static byte[] Parse(string text)
    {
        var clean = Clean(text);
        if (clean.Length % 2 != 0) throw new FormatException(Strings.Import_HexOdd);
        return Convert.FromHexString(clean);
    }

    public static bool TryParse(string? text, out byte[] bytes)
    {
        var clean = Clean(text ?? string.Empty);
        bytes = [];
        if (clean.Length == 0) return true;
        if (clean.Length % 2 != 0) return false;

        var decoded = new byte[clean.Length / 2];
        if (Convert.FromHexString(clean.AsSpan(), decoded, out _, out _) != OperationStatus.Done) return false;
        bytes = decoded;
        return true;
    }

    private static string Clean(string text)
    {
        var clean = new string(text.Where(c => !char.IsWhiteSpace(c) && c != ':' && c != '-').ToArray());
        return clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? clean[2..] : clean;
    }

    public static bool IsHex(string s) => s.All(Uri.IsHexDigit);
}
