using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Models;

namespace ChameLab.Services;

public enum BackupConflictResolution
{
    Skip,
    Overwrite,
    KeepBoth,
}

public sealed class BackupCardConflict
{
    public BackupCardConflict(CardSave existing, CardSave imported)
    {
        Existing = existing;
        Imported = imported;
    }

    public CardSave Existing { get; }
    public CardSave Imported { get; }
    public BackupConflictResolution Resolution { get; set; } = BackupConflictResolution.Skip;
}

public sealed class BackupDictionaryConflict
{
    public BackupDictionaryConflict(KeyDictionary existing, KeyDictionary imported)
    {
        Existing = existing;
        Imported = imported;
    }

    public KeyDictionary Existing { get; }
    public KeyDictionary Imported { get; }
    public BackupConflictResolution Resolution { get; set; } = BackupConflictResolution.Skip;
}

public sealed class BackupImportPlan
{
    public List<CardSave> NewCards { get; } = new();
    public List<KeyDictionary> NewDictionaries { get; } = new();
    public List<BackupCardConflict> CardConflicts { get; } = new();
    public List<BackupDictionaryConflict> DictionaryConflicts { get; } = new();
    public int SkippedCards { get; set; }
    public int SkippedDictionaries { get; set; }
    public List<string> CardFolders { get; } = new();
    public List<string> DictionaryFolders { get; } = new();
    public JsonNode? KnownCardKeys { get; set; }

    public bool HasConflicts => CardConflicts.Count > 0 || DictionaryConflicts.Count > 0;
}

/// <summary>
/// Exports and imports the app's saved cards, key dictionaries, folders, and learned keys as a single
/// JSON backup. Supports both ChameLab backups (<c>"format": "chamelab-backup"</c>)
/// and ChameleonUltraGUI exports, using streaming export and indexed import matching.
/// </summary>
public static class BackupService
{
    public const string FormatTag = "chamelab-backup";

    public static byte[] Export(CardLibrary cards, DictionaryLibrary dictionaries) =>
        ExportAsync(cards, dictionaries).GetAwaiter().GetResult();

    public static async Task<byte[]> ExportAsync(
        CardLibrary cards,
        DictionaryLibrary dictionaries,
        CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await ExportToStreamAsync(ms, cards, dictionaries, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    /// <summary>
    /// Streams a large backup incrementally without building a full in-memory JSON DOM.
    /// </summary>
    public static async Task ExportToStreamAsync(
        Stream destination,
        CardLibrary cards,
        DictionaryLibrary dictionaries,
        CancellationToken ct = default)
    {
        await using var writer = new Utf8JsonWriter(destination, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteString("format", FormatTag);
        writer.WriteNumber("version", 1);

        writer.WritePropertyName("cards");
        writer.WriteStartArray();
        var cardSummaries = await cards.GetAllSummariesAsync(ct).ConfigureAwait(false);
        foreach (var summary in cardSummaries)
        {
            var card = await cards.GetCardAsync(summary.Id, ct).ConfigureAwait(false);
            if (card is null) continue;
            card.ToJson().WriteTo(writer);
            if (writer.BytesPending > 64 * 1024)
                await writer.FlushAsync(ct).ConfigureAwait(false);
        }
        writer.WriteEndArray();

        writer.WritePropertyName("dictionaries");
        writer.WriteStartArray();
        var dictSummaries = await dictionaries.GetAllSummariesAsync(null, ct).ConfigureAwait(false);
        foreach (var ds in dictSummaries)
        {
            writer.WriteStartObject();
            writer.WriteString("id", ds.Id);
            writer.WriteString("name", ds.Name);
            writer.WriteString("color", ds.Color);
            writer.WriteString("type", ds.Type.ToString());
            writer.WriteNumber("keyLength", ds.KeyLength * 2);
            if (ds.Folder.Length > 0)
                writer.WriteString("folder", ds.Folder);

            writer.WritePropertyName("keys");
            writer.WriteStartArray();
            const int keyPageSize = 2000;
            for (var offset = 0; offset < ds.KeyCount; offset += keyPageSize)
            {
                var keysPage = await dictionaries.GetKeysPageAsync(ds.Id, offset, keyPageSize, ct).ConfigureAwait(false);
                if (keysPage.Count == 0) break;
                foreach (var k in keysPage)
                {
                    writer.WriteStartArray();
                    foreach (var b in k) writer.WriteNumberValue(b);
                    writer.WriteEndArray();
                }
                if (writer.BytesPending > 64 * 1024)
                    await writer.FlushAsync(ct).ConfigureAwait(false);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WritePropertyName("cardFolders");
        writer.WriteStartArray();
        foreach (var f in await cards.GetFoldersAsync(ct).ConfigureAwait(false))
            writer.WriteStringValue(f);
        writer.WriteEndArray();

        writer.WritePropertyName("dictionaryFolders");
        writer.WriteStartArray();
        foreach (var f in await dictionaries.GetFoldersAsync(ct).ConfigureAwait(false))
            writer.WriteStringValue(f);
        writer.WriteEndArray();

        writer.WritePropertyName("knownCardKeys");
        var knownJson = await dictionaries.KnownKeys.ToJsonAsync(ct).ConfigureAwait(false);
        knownJson.WriteTo(writer);

        writer.WriteEndObject();
        await writer.FlushAsync(ct).ConfigureAwait(false);
    }

    public static BackupImportPlan PlanImport(byte[] data, CardLibrary cards, DictionaryLibrary dictionaries) =>
        PlanImportAsync(data, cards, dictionaries).GetAwaiter().GetResult();

    public static async Task<BackupImportPlan> PlanImportAsync(
        byte[] data,
        CardLibrary cards,
        DictionaryLibrary dictionaries,
        CancellationToken ct = default)
    {
        var text = Encoding.UTF8.GetString(data).TrimStart('\uFEFF');
        if (JsonNode.Parse(text) is not JsonObject o)
            throw new FormatException(Strings.Backup_Invalid);

        var plan = new BackupImportPlan();
        IReadOnlyList<CardSave> importedCards;
        IReadOnlyList<KeyDictionary> importedDicts;

        if ((string?)o["format"] == FormatTag)
        {
            importedCards = o["cards"] is JsonArray ca
                ? ca.Where(n => n is not null).Select(n => CardSave.FromJson(n!)).ToList()
                : new List<CardSave>();
            importedDicts = o["dictionaries"] is JsonArray da
                ? da.Where(n => n is not null).Select(n => KeyDictionary.FromJson(n!)).ToList()
                : new List<KeyDictionary>();
            plan.KnownCardKeys = o["knownCardKeys"];
            plan.CardFolders.AddRange(Names(o["cardFolders"]));
            plan.DictionaryFolders.AddRange(Names(o["dictionaryFolders"]));
        }
        else if (ChameleonGuiImport.TryRead(o) is { } gui)
        {
            importedCards = gui.Cards;
            importedDicts = gui.Dictionaries;
            plan.CardFolders.AddRange(gui.Folders);
        }
        else
        {
            throw new FormatException(Strings.Backup_NotChameLab);
        }

        foreach (var card in importedCards)
        {
            var match = await cards.Store.FindBackupCardMatchAsync(card, CardsEqual, ct).ConfigureAwait(false);
            if (match is null)
                plan.NewCards.Add(card);
            else if (CardsEqual(match, card))
                plan.SkippedCards++;
            else
                plan.CardConflicts.Add(new BackupCardConflict(match, card));
        }

        foreach (var dict in importedDicts)
        {
            var match = await dictionaries.Store.FindBackupDictionaryMatchAsync(dict, DictionariesEqual, ct).ConfigureAwait(false);
            if (match is null)
                plan.NewDictionaries.Add(dict);
            else if (DictionariesEqual(match, dict))
                plan.SkippedDictionaries++;
            else
                plan.DictionaryConflicts.Add(new BackupDictionaryConflict(match, dict));
        }

        return plan;
    }

    public static (int cards, int dictionaries) ApplyImport(
        BackupImportPlan plan, CardLibrary cards, DictionaryLibrary dictionaries) =>
        ApplyImportAsync(plan, cards, dictionaries).GetAwaiter().GetResult();

    public static async Task<(int cards, int dictionaries)> ApplyImportAsync(
        BackupImportPlan plan,
        CardLibrary cards,
        DictionaryLibrary dictionaries,
        CancellationToken ct = default)
    {
        if (plan.KnownCardKeys is { } knownKeys)
            await dictionaries.KnownKeys.MergeAsync(knownKeys, ct).ConfigureAwait(false);
        if (plan.CardFolders.Count > 0)
            await cards.AddFoldersAsync(plan.CardFolders, ct).ConfigureAwait(false);
        if (plan.DictionaryFolders.Count > 0)
            await dictionaries.AddFoldersAsync(plan.DictionaryFolders, ct).ConfigureAwait(false);

        var addedCards = 0;
        if (plan.NewCards.Count > 0)
        {
            await cards.AddRangeAsync(plan.NewCards, ct).ConfigureAwait(false);
            addedCards += plan.NewCards.Count;
        }
        foreach (var conflict in plan.CardConflicts)
        {
            switch (conflict.Resolution)
            {
                case BackupConflictResolution.Overwrite:
                    conflict.Imported.Id = conflict.Existing.Id;
                    await cards.UpdateAsync(conflict.Imported, ct).ConfigureAwait(false);
                    addedCards++;
                    break;
                case BackupConflictResolution.KeepBoth:
                    conflict.Imported.Id = Guid.NewGuid().ToString();
                    conflict.Imported.Name = await cards.FreeNameAsync(conflict.Imported.Name, ct).ConfigureAwait(false);
                    await cards.AddAsync(conflict.Imported, ct).ConfigureAwait(false);
                    addedCards++;
                    break;
            }
        }

        var addedDicts = 0;
        if (plan.NewDictionaries.Count > 0)
        {
            await dictionaries.AddRangeAsync(plan.NewDictionaries, ct).ConfigureAwait(false);
            addedDicts += plan.NewDictionaries.Count;
        }
        foreach (var conflict in plan.DictionaryConflicts)
        {
            switch (conflict.Resolution)
            {
                case BackupConflictResolution.Overwrite:
                    conflict.Imported.Id = conflict.Existing.Id;
                    await dictionaries.UpdateAsync(conflict.Imported, ct).ConfigureAwait(false);
                    addedDicts++;
                    break;
                case BackupConflictResolution.KeepBoth:
                    conflict.Imported.Id = Guid.NewGuid().ToString();
                    conflict.Imported.Name = await dictionaries.FreeNameAsync(conflict.Imported.Name, ct).ConfigureAwait(false);
                    await dictionaries.AddAsync(conflict.Imported, ct).ConfigureAwait(false);
                    addedDicts++;
                    break;
            }
        }

        return (addedCards, addedDicts);
    }

    public static (int cards, int dictionaries) Import(byte[] data, CardLibrary cards, DictionaryLibrary dictionaries) =>
        ImportAsync(data, cards, dictionaries).GetAwaiter().GetResult();

    public static async Task<(int cards, int dictionaries)> ImportAsync(
        byte[] data,
        CardLibrary cards,
        DictionaryLibrary dictionaries,
        CancellationToken ct = default)
    {
        var plan = await PlanImportAsync(data, cards, dictionaries, ct).ConfigureAwait(false);
        return await ApplyImportAsync(plan, cards, dictionaries, ct).ConfigureAwait(false);
    }

    internal static bool CardsEqual(CardSave a, CardSave b) =>
        string.Equals(a.Name, b.Name, StringComparison.Ordinal)
        && a.Tag == b.Tag
        && a.Uid.AsSpan().SequenceEqual(b.Uid)
        && a.Sak == b.Sak
        && a.Atqa.AsSpan().SequenceEqual(b.Atqa)
        && a.Ats.AsSpan().SequenceEqual(b.Ats)
        && string.Equals(CardSave.NormalizeColor(a.Color), CardSave.NormalizeColor(b.Color), StringComparison.OrdinalIgnoreCase)
        && string.Equals(CardSave.NormalizeFolder(a.Folder), CardSave.NormalizeFolder(b.Folder), StringComparison.CurrentCultureIgnoreCase)
        && ByteListsEqual(a.Data, b.Data)
        && a.Extra.UltralightVersion.AsSpan().SequenceEqual(b.Extra.UltralightVersion)
        && a.Extra.UltralightSignature.AsSpan().SequenceEqual(b.Extra.UltralightSignature)
        && a.Extra.UltralightCounters.SequenceEqual(b.Extra.UltralightCounters)
        && a.Extra.UnknownKeyA.SequenceEqual(b.Extra.UnknownKeyA)
        && a.Extra.UnknownKeyB.SequenceEqual(b.Extra.UnknownKeyB);

    internal static bool DictionariesEqual(KeyDictionary a, KeyDictionary b) =>
        string.Equals(a.Name, b.Name, StringComparison.Ordinal)
        && string.Equals(CardSave.NormalizeColor(a.Color), CardSave.NormalizeColor(b.Color), StringComparison.OrdinalIgnoreCase)
        && string.Equals(FolderPath.Normalize(a.Folder), FolderPath.Normalize(b.Folder), StringComparison.CurrentCultureIgnoreCase)
        && a.KeyLength == b.KeyLength
        && ByteListsEqual(a.Keys, b.Keys);

    private static bool ByteListsEqual(IReadOnlyList<byte[]> a, IReadOnlyList<byte[]> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!a[i].AsSpan().SequenceEqual(b[i])) return false;
        return true;
    }

    private static List<string> Names(JsonNode? node) => node is JsonArray list
        ? list.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList()
        : new();
}
