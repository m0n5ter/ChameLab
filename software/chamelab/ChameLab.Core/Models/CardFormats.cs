using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ChameLab.Protocol;
using ChameLab.Localization;

namespace ChameLab.Models;

/// <summary>Tag-family helpers used when saving and emulating cards.</summary>
public static class CardTags
{
    public static bool IsMifareClassic(this TagSpecificType t) =>
        t is TagSpecificType.MifareMini or TagSpecificType.Mifare1024
          or TagSpecificType.Mifare2048 or TagSpecificType.Mifare4096;

    public static bool IsUltralight(this TagSpecificType t) =>
        t is >= TagSpecificType.Ntag213 and <= TagSpecificType.Ntag212;

    public static bool IsEm410x(this TagSpecificType t) =>
        t is >= TagSpecificType.Em410x and <= TagSpecificType.Em410xElectra;

    public static int MifareClassicBlocks(this TagSpecificType t) => t switch
    {
        TagSpecificType.MifareMini => 20,
        TagSpecificType.Mifare1024 => 64,
        TagSpecificType.Mifare2048 => 128,
        TagSpecificType.Mifare4096 => 256,
        _ => 0,
    };

    public static int UltralightPages(this TagSpecificType t) => t switch
    {
        TagSpecificType.Mf0Icu1 => 16,
        TagSpecificType.Mf0Icu2 => 48,
        TagSpecificType.Mf0Ul11 => 20,
        TagSpecificType.Mf0Ul21 => 41,
        TagSpecificType.Ntag210 => 20,
        TagSpecificType.Ntag212 => 41,
        TagSpecificType.Ntag213 => 45,
        TagSpecificType.Ntag215 => 135,
        TagSpecificType.Ntag216 => 231,
        _ => 0,
    };

    /// <summary>
    /// First configuration page (CFG0) of Ultralight EV1 / NTAG21x, where CFG0, CFG1, PWD and
    /// PACK close the memory; -1 for the other types.
    /// </summary>
    public static int UltralightCfg0Page(this TagSpecificType t) =>
        t.HasUltralightCounters() ? t.UltralightPages() - 4 : -1;

    /// <summary>Page of the dynamic lock bytes (larger EV1 / NTAG21x, Ultralight C); -1 when there are none.</summary>
    public static int UltralightDynamicLockPage(this TagSpecificType t) => t switch
    {
        TagSpecificType.Mf0Icu2 => 0x28,
        TagSpecificType.Mf0Ul21 or TagSpecificType.Ntag212 or TagSpecificType.Ntag213
            or TagSpecificType.Ntag215 or TagSpecificType.Ntag216 => t.UltralightPages() - 5,
        _ => -1,
    };

    /// <summary>Ultralight C: the 3DES key occupies pages 0x2C-0x2F; AUTH0 / AUTH1 are 0x2A / 0x2B.</summary>
    public const int UlcFirstKeyPage = 0x2C;

    /// <summary>
    /// End (exclusive) of the user memory of an Ultralight type, which starts at page 4: the
    /// dynamic lock bytes, the configuration pages or (Ultralight C) the counter / AUTH pages.
    /// </summary>
    public static int UltralightUserEnd(this TagSpecificType t)
    {
        var end = t.UltralightPages();
        if (t.UltralightDynamicLockPage() is > 0 and var dyn) end = Math.Min(end, dyn);
        if (t.UltralightCfg0Page() is > 0 and var cfg0) end = Math.Min(end, cfg0);
        return end;
    }

    /// <summary>Ultralight EV1 and NTAG21x carry one-way counters.</summary>
    public static bool HasUltralightCounters(this TagSpecificType t) =>
        t is TagSpecificType.Mf0Ul11 or TagSpecificType.Mf0Ul21
          or TagSpecificType.Ntag210 or TagSpecificType.Ntag212
          or TagSpecificType.Ntag213 or TagSpecificType.Ntag215 or TagSpecificType.Ntag216;

    /// <summary>
    /// Model from an 8-byte GET_VERSION answer: product type (byte 2) and storage size (byte 6).
    /// Clones often put a wrong product type in; their size still tells the model, except that
    /// NTAG210 / NTAG212 share theirs with Ultralight EV1, which is then assumed. Null for an
    /// unknown size, or a larger Ultralight (AES) the app has no type for.
    /// </summary>
    public static TagSpecificType? UltralightFromVersion(byte[] version) => (version[2], version[6]) switch
    {
        (0x04, 0x0B) => TagSpecificType.Ntag210,
        (0x04, 0x0E) => TagSpecificType.Ntag212,
        (_, 0x0B) => TagSpecificType.Mf0Ul11,
        (_, 0x0E) => TagSpecificType.Mf0Ul21,
        (0x03, _) => null,
        (_, 0x0F) => TagSpecificType.Ntag213,
        (_, 0x11) => TagSpecificType.Ntag215,
        (_, 0x13) => TagSpecificType.Ntag216,
        _ => null,
    };

    /// <summary>
    /// Type for an Ultralight-family card whose GET_VERSION answer names no known model, from
    /// that answer (empty without one) and the pages it actually has: product type 0x04 is an
    /// NTAG, anything else up to 41 pages an Ultralight EV1 (which shares its sizes with
    /// NTAG210 / NTAG212); larger cards the smallest NTAG that holds them.
    /// </summary>
    public static TagSpecificType UltralightForUnknownVersion(byte[] version, int pages)
    {
        var ntag = version.Length > 2 && version[2] == 0x04;
        return pages switch
        {
            <= 20 => ntag ? TagSpecificType.Ntag210 : TagSpecificType.Mf0Ul11,
            <= 41 => ntag ? TagSpecificType.Ntag212 : TagSpecificType.Mf0Ul21,
            <= 45 => TagSpecificType.Ntag213,
            <= 135 => TagSpecificType.Ntag215,
            _ => TagSpecificType.Ntag216,
        };
    }

    public static TagSpecificType MifareClassicForBlocks(int blocks) => blocks switch
    {
        <= 20 => TagSpecificType.MifareMini,
        <= 64 => TagSpecificType.Mifare1024,
        <= 128 => TagSpecificType.Mifare2048,
        _ => TagSpecificType.Mifare4096,
    };

    /// <summary>
    /// Types a saved card of this type can be switched to without its data losing meaning:
    /// the other MIFARE Classic sizes, the other Ultralight / NTAG variants, the other
    /// EM410x variants with the same ID length; otherwise just the type itself.
    /// </summary>
    public static IReadOnlyList<TagSpecificType> CompatibleTypes(this TagSpecificType t)
    {
        Func<TagSpecificType, bool>? same =
            t.IsMifareClassic() ? x => x.IsMifareClassic()
            : t.IsUltralight() ? x => x.IsUltralight()
            : t.IsEm410x() ? x => x.IsEm410x() && x.LfIdLength() == t.LfIdLength()
            : null;
        return same is null ? [t] : TagTypeExtensions.All().Where(same).ToArray();
    }

    /// <summary>
    /// Usual SAK and ATQA of a MIFARE Classic or Ultralight type, for a 4- or 7-byte UID;
    /// null for other types. ATQA is in device order (as sent, low byte first), like a scan.
    /// </summary>
    public static (byte Sak, byte[] Atqa)? DefaultSakAtqa(this TagSpecificType t, bool sevenByteUid)
    {
        var uidBit = sevenByteUid ? (byte)0x40 : (byte)0;
        return t switch
        {
            TagSpecificType.MifareMini => (0x09, [(byte)(0x04 | uidBit), 0x00]),
            TagSpecificType.Mifare1024 => (0x08, [(byte)(0x04 | uidBit), 0x00]),
            TagSpecificType.Mifare2048 => (0x19, [(byte)(0x04 | uidBit), 0x00]),
            TagSpecificType.Mifare4096 => (0x18, [(byte)(0x02 | uidBit), 0x00]),
            _ when t.IsUltralight() => (0x00, [0x44, 0x00]),
            _ => null,
        };
    }

    /// <summary>
    /// Puts a MIFARE Classic / Ultralight ATQA saved high byte first (00 04, as older cards
    /// entered by hand and some imports have it) back in device order. A valid ATQA of these
    /// types never has a zero low byte, so the swap cannot hit a correct one.
    /// </summary>
    public static byte[] FixSwappedAtqa(TagSpecificType t, byte[] atqa) =>
        atqa is [0x00, not 0x00] && t.DefaultSakAtqa(false) is not null ? [atqa[1], atqa[0]] : atqa;

    /// <summary>
    /// Swaps the two ATQA bytes between device order (low byte first, 04 00, how it is stored,
    /// sent and written into block 0) and the high-byte-first form shown to the user (00 04, as in
    /// ChameleonUltraGUI). A value that is not 2 bytes is returned unchanged.
    /// </summary>
    public static byte[] SwapAtqa(byte[] atqa) =>
        atqa.Length == 2 ? [atqa[1], atqa[0]] : atqa;

    /// <summary>Whether this GUI can write the card type onto a physical tag (T55xx, magic MFC or Ultralight / NTAG user pages).</summary>
    public static bool CanWriteToTag(this TagSpecificType t) =>
        t.IsMifareClassic()
        || t.UltralightPages() > 0
        || t is TagSpecificType.HidProx or TagSpecificType.IoProx or TagSpecificType.Viking
             or TagSpecificType.Pac or TagSpecificType.Jablotron or TagSpecificType.Indala or TagSpecificType.Idteck or TagSpecificType.FarpointePyramid or TagSpecificType.Paradox
        || t.IsEm410x();

    /// <summary>Expected emulator-ID length for an LF tag type (0 = unknown / any).</summary>
    public static int LfIdLength(this TagSpecificType t) => t switch
    {
        TagSpecificType.Em410x or TagSpecificType.Em410x16
            or TagSpecificType.Em410x32 or TagSpecificType.Em410x64 => 5,
        TagSpecificType.Em410xElectra => 13,
        TagSpecificType.HidProx => 13,
        TagSpecificType.IoProx => 16,
        TagSpecificType.Viking => 4,
        TagSpecificType.Pac => 8,
        TagSpecificType.Jablotron => 5,
        TagSpecificType.Indala => 8,
        TagSpecificType.Idteck => 8,
        TagSpecificType.FarpointePyramid => PyramidFrame.Length,
        TagSpecificType.Paradox => ParadoxFrame.Length,
        _ => 0,
    };
}

/// <summary>
/// Builds <see cref="CardSave"/>s from scans, dumps and the file formats
/// ChameleonUltraGUI imports: its own JSON, Proxmark3 JSON, Flipper NFC / RFID,
/// MIFARE Classic Tool, plus raw <c>.bin</c> / <c>.eml</c> dumps.
/// </summary>
public static class CardFormats
{
    public static readonly string[] ImportExtensions = ["json", "nfc", "rfid", "mct", "txt", "bin", "eml", "dump", "mfd"];

    // ---- From device data ---------------------------------------------

    public static CardSave FromHf14a(Hf14aTag tag, string? name = null) => new()
    {
        Name = name ?? $"HF {tag.UidHex}",
        Tag = GuessHfType(tag.Sak, tag.Atqa),
        Uid = tag.Uid,
        Sak = tag.Sak,
        Atqa = tag.Atqa,
        Ats = tag.Ats,
    };

    public static CardSave FromEm410x(Em410xTag tag, string? name = null) => new()
    {
        Name = name ?? $"{tag.Type.DisplayName()} {tag.IdHex}",
        Tag = tag.Type,
        Uid = tag.Id,
    };

    public static CardSave FromMifareDump(MifareDump dump, string? name = null)
    {
        var card = new CardSave
        {
            Name = name ?? $"MFC {dump.UidHex}",
            Tag = MifareClassic.ToSlotTagType(dump.Type),
            Uid = dump.Uid,
            Sak = dump.Sak,
            Atqa = dump.Atqa,
        };
        for (var b = 0; b < dump.BlockCount; b++)
            card.Data.Add(dump.GetBlock(b) ?? []);
        for (var s = 0; s < dump.SectorCount; s++)
        {
            if (dump.GetBlock(MifareClassic.SectorTrailerBlock(s)) is null) continue;
            if (dump.KeyAUnknown[s]) card.Extra.UnknownKeyA.Add(s);
            if (dump.KeyBUnknown[s]) card.Extra.UnknownKeyB.Add(s);
        }
        FillIdentityFromBlock0(card);
        return card;
    }

    /// <summary>Rebuilds a MIFARE Classic dump from a saved card; empty rows stay unread, unknown keys unknown.</summary>
    public static MifareDump ToMifareDump(this CardSave card)
    {
        var dump = new MifareDump(MifareClassic.FromSlotTagType(card.Tag), card.Uid, card.Atqa, card.Sak);
        for (var b = 0; b < Math.Min(card.Data.Count, dump.BlockCount); b++)
            if (card.Data[b].Length == 16) dump.SetBlock(b, card.Data[b]);
        foreach (var s in card.Extra.UnknownKeyA.Where(s => s < dump.SectorCount)) dump.KeyAUnknown[s] = true;
        foreach (var s in card.Extra.UnknownKeyB.Where(s => s < dump.SectorCount)) dump.KeyBUnknown[s] = true;
        return dump;
    }

    /// <summary>
    /// The dump to write onto a card. Block 0 carries the card's UID: built from the identity when the
    /// card has no block 0 (only scanned, or sector 0 never read), and with the UID (and the BCC of a
    /// 4-byte UID) put in when block 0 holds another one, so the UID shown is the UID written.
    /// Optional access conditions replace trailer bytes 6-8 without changing keys or GPB.
    /// </summary>
    public static MifareDump ToMifareWriteDump(this CardSave card, byte[]? accessConditions = null)
    {
        var dump = card.ToMifareDump();
        if (accessConditions is not null) dump.SetAccessConditions(accessConditions);
        var uid = card.Uid;
        if (uid.Length is not (4 or 7 or 10)) return dump;

        var b0 = dump.GetBlock(0) is { Length: 16 } existing ? (byte[])existing.Clone() : null;
        if (b0 is null)
        {
            // UID(4) BCC SAK ATQA(2) and the common magic-card manufacturer bytes 62..69,
            // or UID(7/10) SAK ATQA(2) with the rest zero: what ChameleonUltraGUI writes too.
            b0 = MifareClassic.BlankBlock(0);
            uid.CopyTo(b0, 0);
            var at = uid.Length;
            if (uid.Length == 4)
            {
                b0[at++] = Bcc(uid);
                for (var i = 8; i < 16; i++) b0[i] = (byte)(0x62 + i - 8);
            }
            b0[at++] = card.Sak;
            if (card.Atqa.Length == 2) card.Atqa.CopyTo(b0, at);
        }
        else if (!b0.AsSpan(0, uid.Length).SequenceEqual(uid))
        {
            uid.CopyTo(b0, 0);
            if (uid.Length == 4) b0[4] = Bcc(uid);
        }
        else return dump;

        dump.SetBlock(0, b0);
        return dump;
    }

    private static byte Bcc(byte[] uid) => (byte)(uid[0] ^ uid[1] ^ uid[2] ^ uid[3]);

    /// <summary>Best guess of the slot tag type from SAK (and ATQA for Ultralight).</summary>
    public static TagSpecificType GuessHfType(byte sak, byte[] atqa) => sak switch
    {
        0x09 => TagSpecificType.MifareMini,
        0x08 or 0x88 or 0x28 => TagSpecificType.Mifare1024,
        0x10 or 0x19 => TagSpecificType.Mifare2048,
        0x18 or 0x38 => TagSpecificType.Mifare4096,
        0x00 => TagSpecificType.Ntag215, // Ultralight family; exact model needs GET_VERSION
        0x20 or 0x24 => TagSpecificType.Hf14a4,
        _ => TagSpecificType.Hf14a4,
    };

    // ---- File import ---------------------------------------------------

    /// <summary>Parses one or more cards from a file, sniffing its format.</summary>
    public static IReadOnlyList<CardSave> Import(string fileName, byte[] bytes)
    {
        var baseName = System.IO.Path.GetFileNameWithoutExtension(fileName);
        var ext = System.IO.Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();

        if (ext is "bin" or "dump" or "mfd")
            return [Named(FromMifareDump(MifareDump.FromBin(bytes)), baseName)];

        var text = Encoding.UTF8.GetString(bytes).TrimStart('﻿');

        if (ext == "eml")
            return [Named(FromMifareDump(MifareDump.FromEml(text)), baseName)];

        if (text.Contains("Filetype: Flipper NFC device"))
            return [Named(FromFlipperNfc(text), baseName)];
        if (text.Contains("Filetype: Flipper RFID key"))
            return [Named(FromFlipperRfid(text), baseName)];
        if (text.Contains("+Sector:"))
            return [Named(FromMct(text), baseName)];

        var node = JsonNode.Parse(text) ?? throw new FormatException(Strings.Import_EmptyFile);
        if (node is JsonArray list)
            return list.Where(n => n is not null).Select(n => CardSave.FromJson(n!)).ToList();
        if (node["Created"]?.ToString() == "proxmark3" || node["Card"] is not null && node["blocks"] is not null)
            return [Named(FromProxmarkJson(node), baseName)];
        if (node["cards"] is JsonArray wrapped)
            return wrapped.Where(n => n is not null).Select(n => CardSave.FromJson(n!)).ToList();

        var card = CardSave.FromJson(node);
        if (string.IsNullOrWhiteSpace(card.Name)) card.Name = baseName;
        return [card];
    }

    private static CardSave Named(CardSave card, string name)
    {
        if (!string.IsNullOrWhiteSpace(name)) card.Name = name;
        return card;
    }

    public static CardSave FromProxmarkJson(JsonNode root)
    {
        var info = root["Card"] ?? throw new FormatException("Proxmark JSON has no Card section.");
        var card = new CardSave
        {
            Uid = Hex.Parse(info["UID"]?.ToString() ?? string.Empty),
            Sak = FirstByte(info["SAK"]?.ToString()),
            Atqa = SwapAtqa(info["ATQA"]?.ToString()),
            Color = CardSave.DefaultColor,
        };

        var blocks = new List<byte[]>();
        if (root["blocks"] is JsonObject b)
            for (var i = 0; b[i.ToString()] is { } v; i++)
                blocks.Add(Hex.Parse(v.ToString()));

        card.Data = blocks;
        if (root["FileType"]?.ToString() == "mfu" || blocks.Count > 0 && blocks[0].Length == 4)
        {
            // Ultralight / NTAG: 4-byte pages; the model comes from GET_VERSION, else the page count.
            var version = Hex.Parse(info["Version"]?.ToString() ?? string.Empty);
            card.Tag = (version.Length == 8 ? CardTags.UltralightFromVersion(version) : null)
                ?? (version.Length == 0 && blocks.Count <= 16 ? TagSpecificType.Mf0Icu1
                    : version.Length == 0 && blocks.Count == 48 ? TagSpecificType.Mf0Icu2
                    : CardTags.UltralightForUnknownVersion(version, blocks.Count));
            if (version.Length == 8) card.Extra.UltralightVersion = version;
            if (Hex.Parse(info["Signature"]?.ToString() ?? string.Empty) is { Length: 32 } sig)
                card.Extra.UltralightSignature = sig;
            for (var i = 0; info[$"Counter{i}"]?.ToString() is { } hex; i++)
            {
                var c = Hex.Parse(hex);
                if (c.Length < 3) break;
                card.Extra.UltralightCounters.Add(c[0] | (c[1] << 8) | (c[2] << 16));
            }
            // The mfu file has no SAK / ATQA.
            if (card.Atqa.Length == 0 && card.Tag.DefaultSakAtqa(card.Uid.Length == 7) is { } id)
            {
                card.Sak = id.Sak;
                card.Atqa = id.Atqa;
            }
        }
        else
        {
            card.Tag = blocks.Count > 0 && blocks[0].Length > 16
                ? TagSpecificType.Undefined
                : CardTags.MifareClassicForBlocks(blocks.Count);
        }
        card.Name = card.UidHex;
        return card;
    }

    public static CardSave FromFlipperNfc(string text)
    {
        var card = new CardSave
        {
            Uid = Hex.Parse(Match(text, @"UID:\s*([0-9A-Fa-f ]+)") ?? throw new FormatException(Strings.Import_FlipperNoUid)),
            Sak = FirstByte(Match(text, @"SAK:\s*([0-9A-Fa-f ]+)")),
            Atqa = Hex.Parse(Match(text, @"ATQA:\s*([0-9A-Fa-f ]+)") ?? string.Empty),
        };

        var device = Match(text, @"Device type:\s*(.+)")?.Trim() ?? string.Empty;
        var lines = text.Split('\n').Select(l => l.Trim()).ToArray();

        var pages = lines.Where(l => l.StartsWith("Page ", StringComparison.Ordinal)).ToList();
        if (pages.Count > 0)
        {
            card.Tag = FlipperUltralightType(device);
            card.Data = pages.Select(l => Hex.Parse(l[(l.IndexOf(':') + 1)..].Replace("??", "00"))).ToList();
            if (card.Tag.UltralightCfg0Page() is > 0 and var cfg0 && pages.Count > cfg0 + 2
                && pages[cfg0 + 2].Contains("??", StringComparison.Ordinal))
                card.Data[cfg0 + 2] = [];
            if (Match(text, @"Signature:\s*([0-9A-Fa-f ]+)") is { } sig) card.Extra.UltralightSignature = Hex.Parse(sig);
            if (Match(text, @"Mifare version:\s*([0-9A-Fa-f ]+)") is { } ver) card.Extra.UltralightVersion = Hex.Parse(ver);
            foreach (Match m in Regex.Matches(text, @"Counter \d+:\s*(\d+)"))
                card.Extra.UltralightCounters.Add(int.Parse(m.Groups[1].Value));
        }
        else
        {
            var rawBlocks = lines.Where(l => l.StartsWith("Block ", StringComparison.Ordinal))
                .Select(l => l[(l.IndexOf(':') + 1)..]).ToList();
            var blocks = rawBlocks.Select(l => Hex.Parse(l.Replace("??", "00"))).ToList();
            card.Data = blocks;
            card.Tag = blocks.Count > 0
                ? CardTags.MifareClassicForBlocks(blocks.Count)
                : GuessHfType(card.Sak, card.Atqa);
            if (card.Tag.IsMifareClassic())
            {
                for (var block = 0; block < rawBlocks.Count; block++)
                {
                    if (!MifareClassic.IsTrailer(block)) continue;
                    var hex = string.Concat(rawBlocks[block].Where(c => !char.IsWhiteSpace(c)));
                    if (hex.Length != 32) continue;
                    var sector = MifareClassic.SectorOfBlock(block);
                    if (hex[..12].Contains('?')) card.Extra.UnknownKeyA.Add(sector);
                    if (hex[20..].Contains('?')) card.Extra.UnknownKeyB.Add(sector);
                }
            }
        }

        // Older Flipper files write ATQA high byte first, newer ones as sent.
        card.Atqa = CardTags.FixSwappedAtqa(card.Tag, card.Atqa);
        card.Name = card.UidHex;
        return card;
    }

    private static TagSpecificType FlipperUltralightType(string device) => device.ToUpperInvariant() switch
    {
        "NTAG210" => TagSpecificType.Ntag210,
        "NTAG212" => TagSpecificType.Ntag212,
        "NTAG213" => TagSpecificType.Ntag213,
        "NTAG215" => TagSpecificType.Ntag215,
        "NTAG216" => TagSpecificType.Ntag216,
        "MIFARE ULTRALIGHT C" => TagSpecificType.Mf0Icu2,
        "MIFARE ULTRALIGHT 11" => TagSpecificType.Mf0Ul11,
        "MIFARE ULTRALIGHT 21" => TagSpecificType.Mf0Ul21,
        _ => TagSpecificType.Mf0Icu1,
    };

    public static CardSave FromFlipperRfid(string text)
    {
        var type = Match(text, @"Key type:\s*(.+)")?.Trim() ?? string.Empty;
        var data = Hex.Parse(Match(text, @"Data:\s*([0-9A-Fa-f ]+)") ?? throw new FormatException(Strings.Import_FlipperNoData));

        var card = new CardSave();
        switch (type)
        {
            case "EM4100": card.Tag = TagSpecificType.Em410x64; card.Uid = data; break;
            case "EM4100/32": card.Tag = TagSpecificType.Em410x32; card.Uid = data; break;
            case "EM4100/16": card.Tag = TagSpecificType.Em410x16; card.Uid = data; break;
            case "H10301":
                // [hidType=1][FC u32][card number 5 bytes][issue level][OEM u16]
                if (data.Length < 3) throw new FormatException(Strings.Import_H10301Length);
                card.Tag = TagSpecificType.HidProx;
                card.Uid = [1, 0, 0, 0, data[0], 0, 0, 0, data[1], data[2], 0, 0, 0];
                break;
            default:
                throw new FormatException(string.Format(Strings.Import_FlipperRfidUnsupported, type));
        }
        card.Name = card.UidHex;
        return card;
    }

    /// <summary>
    /// MIFARE Classic Tool dump: "+Sector: n" headers, each followed by that sector's blocks.
    /// Sectors MCT could not read are left out of the file and blocks it could not read are
    /// all dashes; both stay unread. Each block lands at its sector's place, so a missing
    /// sector does not shift the ones after it. A key MCT did not find (dashes) is kept as unknown.
    /// </summary>
    public static CardSave FromMct(string text)
    {
        var blocks = new Dictionary<int, byte[]>();
        var unknownA = new List<int>();
        var unknownB = new List<int>();
        var sector = -1;
        var index = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("+Sector", StringComparison.Ordinal))
            {
                if (!int.TryParse(line[(line.IndexOf(':') + 1)..].Trim(), out sector) || sector is < 0 or >= 40)
                    throw new FormatException(string.Format(Strings.Import_BadSectorHeader, line));
                index = 0;
                continue;
            }
            if (sector < 0) throw new FormatException(Strings.Import_DataBeforeSector);
            if (index >= MifareClassic.BlocksInSector(sector))
                throw new FormatException(string.Format(Strings.Import_SectorTooManyBlocks, sector, MifareClassic.BlocksInSector(sector)));
            var block = MifareClassic.SectorFirstBlock(sector) + index++;
            // A key MCT did not find is dashes (zeros here, flagged unknown); a block of only dashes was not read.
            if (line.Trim('-').Length == 0) continue;
            var data = Hex.Parse(line.Replace('-', '0'));
            if (data.Length != 16) throw new FormatException(string.Format(Strings.Import_BlockNot16, block));
            blocks[block] = data;
            if (MifareClassic.IsTrailer(block))
            {
                if (line[..12].Contains('-')) unknownA.Add(sector);
                if (line[20..].Contains('-')) unknownB.Add(sector);
            }
        }
        if (!blocks.TryGetValue(0, out var b0))
            throw new FormatException(Strings.Import_MctNoBlock0);

        var count = blocks.Keys.Max() + 1;
        var tag = CardTags.MifareClassicForBlocks(count);
        var card = new CardSave
        {
            Uid = b0[..4],
            Sak = b0[5],
            Atqa = b0[6..8],
            Data = Enumerable.Range(0, tag.MifareClassicBlocks())
                .Select(b => blocks.TryGetValue(b, out var d) ? d : []).ToList(),
            Tag = tag,
        };
        card.Extra.UnknownKeyA = unknownA;
        card.Extra.UnknownKeyB = unknownB;
        card.Name = card.UidHex;
        return card;
    }

    /// <summary>Takes UID/SAK/ATQA from block 0 when the dump came without them.</summary>
    private static void FillIdentityFromBlock0(CardSave card)
    {
        if (card.Data.Count == 0 || MifareClassic.DecodeBlock0(card.Data[0]) is not (var uid, var sak, var atqa)) return;
        if (card.Uid.Length == 0) card.Uid = uid;
        if (card.Sak == 0) card.Sak = sak;
        if (card.Atqa.Length == 0) card.Atqa = atqa;
    }

    private static string? Match(string text, string pattern)
    {
        var m = Regex.Match(text, pattern);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    private static byte FirstByte(string? hex) =>
        Hex.TryParse(hex, out var b) && b.Length > 0 ? b[0] : (byte)0;

    /// <summary>Proxmark / MCT write ATQA as a big-endian word; the device sends it LSB first.</summary>
    private static byte[] SwapAtqa(string? hex) =>
        Hex.TryParse(hex, out var b) && b.Length == 2 ? [b[1], b[0]] : b;

    // ---- File export ---------------------------------------------------

    public static byte[] ExportJson(CardSave card) =>
        Encoding.UTF8.GetBytes(card.ToJson().ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

    /// <summary>Exports known MIFARE Classic sector keys in Metrodroid's card-specific JSON format.</summary>
    public static byte[] ExportMetrodroidKeys(CardSave card)
    {
        if (!card.Tag.IsMifareClassic()) throw new ArgumentException("Expected a MIFARE Classic card.", nameof(card));

        var dump = card.ToMifareDump();
        var keys = new JsonArray();
        for (var sector = 0; sector < dump.SectorCount; sector++)
        {
            if (dump.GetBlock(MifareClassic.SectorTrailerBlock(sector)) is not { Length: 16 } trailer) continue;
            if (!dump.KeyAUnknown[sector])
                keys.Add((JsonNode)new JsonObject
                {
                    ["type"] = "KeyA",
                    ["key"] = Convert.ToHexStringLower(trailer.AsSpan(0, 6)),
                    ["sector"] = sector,
                });
            if (!dump.KeyBUnknown[sector])
                keys.Add((JsonNode)new JsonObject
                {
                    ["type"] = "KeyB",
                    ["key"] = Convert.ToHexStringLower(trailer.AsSpan(10, 6)),
                    ["sector"] = sector,
                });
        }

        var json = new JsonObject
        {
            ["KeyType"] = "MifareClassic",
            ["Description"] = card.Name,
            ["keys"] = keys,
        };
        if (card.Uid.Length > 0) json["TagId"] = Convert.ToHexStringLower(card.Uid);
        return Encoding.UTF8.GetBytes(json.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
}
