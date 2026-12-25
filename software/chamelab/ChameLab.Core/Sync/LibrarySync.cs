using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Services;
using ChameLab.Services.Sqlite;

namespace ChameLab.Sync;

/// <summary>Which capture this is.</summary>
public enum CaptureMode
{
    Normal,
    Joining,
    Startup,
}

/// <summary>What sync needs from a library of items filed in folders (cards, key dictionaries).</summary>
public interface ISyncedLibrary
{
    string ItemType { get; }
    string FolderType { get; }
    bool IsLoaded { get; }
    IReadOnlyList<string> Folders { get; }
    IEnumerable<(string Id, string Folder, JsonObject Json)> Items();
    void Replace(IReadOnlyList<JsonObject> items, IReadOnlyList<string> folders, Action<string> unreadable);
    event Action? Changed;
    event Action<string, string>? FolderRelocated;
}

internal interface ISqliteSyncedLibrary : ISyncedLibrary
{
    LibraryStore Store { get; }
    int Section { get; }
    int FolderSection { get; }
    Task<IReadOnlyList<string>> GetFoldersAsync(CancellationToken ct = default);
    Task<IReadOnlyList<string>> GetOrderedIdsAsync(CancellationToken ct = default);
    Task<(string Folder, JsonObject Json)?> GetItemAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<(string Id, string Folder, JsonObject Json)>> GetAllItemsAsync(CancellationToken ct = default);
    Task ReplaceAsync(IReadOnlyList<JsonObject> items, IReadOnlyList<string> folders, Action<string> unreadable, CancellationToken ct = default);
}

public sealed class CardLibrarySync(CardLibrary library) : ISqliteSyncedLibrary
{
    public string ItemType => EntityTypes.Card;
    public string FolderType => EntityTypes.CardFolder;
    public bool IsLoaded => library.Store.IsReady && library.LoadError is null;
    public IReadOnlyList<string> Folders => library.Folders;

    LibraryStore ISqliteSyncedLibrary.Store => library.Store;
    int ISqliteSyncedLibrary.Section => 0;
    int ISqliteSyncedLibrary.FolderSection => 2;

    Task<IReadOnlyList<string>> ISqliteSyncedLibrary.GetFoldersAsync(CancellationToken ct) =>
        library.GetFoldersAsync(ct);

    Task<IReadOnlyList<string>> ISqliteSyncedLibrary.GetOrderedIdsAsync(CancellationToken ct) =>
        library.Store.GetOrderedIdsAsync(0, ct);

    async Task<(string Folder, JsonObject Json)?> ISqliteSyncedLibrary.GetItemAsync(string id, CancellationToken ct)
    {
        var card = await library.GetCardAsync(id, ct).ConfigureAwait(false);
        return card is null ? null : (card.Folder, card.ToSyncJson());
    }

    async Task<IReadOnlyList<(string Id, string Folder, JsonObject Json)>> ISqliteSyncedLibrary.GetAllItemsAsync(CancellationToken ct)
    {
        var all = await library.Store.GetAllCardsAsync(ct).ConfigureAwait(false);
        return all.Select(c => (c.Id, c.Folder, c.ToSyncJson())).ToArray();
    }

    public IEnumerable<(string Id, string Folder, JsonObject Json)> Items() =>
        library.Cards.Select(c => (c.Id, c.Folder, c.ToSyncJson()));

    public void Replace(IReadOnlyList<JsonObject> items, IReadOnlyList<string> folders, Action<string> unreadable)
    {
        var cards = ParseCards(items, unreadable);
        library.ReplaceFromSync(cards, folders);
    }

    Task ISqliteSyncedLibrary.ReplaceAsync(IReadOnlyList<JsonObject> items, IReadOnlyList<string> folders, Action<string> unreadable, CancellationToken ct)
    {
        var cards = ParseCards(items, unreadable);
        return library.Store.ReplaceCardsFromSyncAsync(cards, folders, ct);
    }

    private static List<CardSave> ParseCards(IReadOnlyList<JsonObject> items, Action<string> unreadable)
    {
        var cards = new List<CardSave>(items.Count);
        foreach (var json in items)
        {
            try { cards.Add(CardSave.FromJson(json)); }
            catch (Exception) { unreadable((string?)json["id"] ?? ""); }
        }
        return cards;
    }

    public event Action? Changed { add => library.Changed += value; remove => library.Changed -= value; }
    public event Action<string, string>? FolderRelocated { add => library.FolderRelocated += value; remove => library.FolderRelocated -= value; }
}

public sealed class DictionaryLibrarySync(DictionaryLibrary library) : ISqliteSyncedLibrary
{
    public string ItemType => EntityTypes.Dictionary;
    public string FolderType => EntityTypes.DictionaryFolder;
    public bool IsLoaded => library.Store.IsReady && library.LoadError is null;
    public IReadOnlyList<string> Folders => library.Folders;

    LibraryStore ISqliteSyncedLibrary.Store => library.Store;
    int ISqliteSyncedLibrary.Section => 1;
    int ISqliteSyncedLibrary.FolderSection => 3;

    Task<IReadOnlyList<string>> ISqliteSyncedLibrary.GetFoldersAsync(CancellationToken ct) =>
        library.GetFoldersAsync(ct);

    Task<IReadOnlyList<string>> ISqliteSyncedLibrary.GetOrderedIdsAsync(CancellationToken ct) =>
        library.Store.GetOrderedIdsAsync(1, ct);

    async Task<(string Folder, JsonObject Json)?> ISqliteSyncedLibrary.GetItemAsync(string id, CancellationToken ct)
    {
        var dict = await library.GetDictionaryAsync(id, ct).ConfigureAwait(false);
        return dict is null ? null : (dict.Folder, dict.ToJson());
    }

    async Task<IReadOnlyList<(string Id, string Folder, JsonObject Json)>> ISqliteSyncedLibrary.GetAllItemsAsync(CancellationToken ct)
    {
        var all = await library.Store.GetAllDictionariesAsync(ct).ConfigureAwait(false);
        return all.Select(d => (d.Id, d.Folder, d.ToJson())).ToArray();
    }

    public IEnumerable<(string Id, string Folder, JsonObject Json)> Items() =>
        library.Dictionaries.Select(d => (d.Id, d.Folder, d.ToJson()));

    public void Replace(IReadOnlyList<JsonObject> items, IReadOnlyList<string> folders, Action<string> unreadable)
    {
        var dicts = ParseDicts(items, unreadable);
        library.ReplaceFromSync(dicts, folders);
    }

    Task ISqliteSyncedLibrary.ReplaceAsync(IReadOnlyList<JsonObject> items, IReadOnlyList<string> folders, Action<string> unreadable, CancellationToken ct)
    {
        var dicts = ParseDicts(items, unreadable);
        return library.Store.ReplaceDictionariesFromSyncAsync(dicts, folders, ct);
    }

    private static List<KeyDictionary> ParseDicts(IReadOnlyList<JsonObject> items, Action<string> unreadable)
    {
        var dicts = new List<KeyDictionary>(items.Count);
        foreach (var json in items)
        {
            try { dicts.Add(KeyDictionary.FromJson(json)); }
            catch (Exception) { unreadable((string?)json["id"] ?? ""); }
        }
        return dicts;
    }

    public event Action? Changed { add => library.Store.DictionariesChanged += value; remove => library.Store.DictionariesChanged -= value; }
    public event Action<string, string>? FolderRelocated { add => library.FolderRelocated += value; remove => library.FolderRelocated -= value; }
}

/// <summary>
/// Keeps one library and the <see cref="SyncDocument"/> in step: local edits become operations
/// (<see cref="Capture"/> / <see cref="CaptureAsync"/>), merged state becomes the library (<see cref="Materialize"/>).
/// Uses SQLite <c>library_changes</c> revision tracking to capture only modified entities on steady-state edits
/// and avoid full deserialization on clean startups.
/// </summary>
public sealed class LibrarySync
{
    private const string FolderField = "folder";
    private const string OrderField = "order";

    private readonly ISyncedLibrary _library;
    private readonly Dictionary<string, string> _folderIds = new(StringComparer.CurrentCultureIgnoreCase);
    private readonly Dictionary<string, JsonObject> _baseline = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _folderBaseline = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unreadable = new(StringComparer.Ordinal);
    private List<string> _order = [];
    private long _lastCapturedRev;
    private bool _baselineReady;

    public LibrarySync(ISyncedLibrary library)
    {
        _library = library;
        _library.FolderRelocated += OnFolderRelocated;
    }

    public ISyncedLibrary Library => _library;

    /// <summary>The suffix a conflict copy's name gets, in the user's language.</summary>
    public static Func<string> ConflictSuffix { get; set; } = () => " (conflict)";

    private void OnFolderRelocated(string from, string to)
    {
        foreach (var path in _folderIds.Keys.Where(p => FolderPath.IsWithin(p, from)).ToList())
        {
            var id = _folderIds[path];
            _folderIds.Remove(path);
            _folderIds[FolderPath.Rebase(path, from, to)] = id;
        }
    }

    /// <summary>
    /// Fast startup initialization when SQLite revision and materialized vector match <paramref name="doc"/>:
    /// seeds folder IDs, order, and revision without reading card payloads or dictionary keys.
    /// </summary>
    internal void FastInitializeFromDocument(SyncDocument doc, long confirmedRev)
    {
        var paths = FolderPaths(doc);
        _folderIds.Clear();
        _folderBaseline.Clear();
        AdoptFolders(paths);
        var views = doc.View(_library.ItemType)
            .OrderBy(v => (string?)v.Fields[OrderField] ?? "", StringComparer.Ordinal)
            .ThenBy(v => v.Id, StringComparer.Ordinal)
            .ToList();
        _order = views.Select(v => v.Id).ToList();
        _baseline.Clear();
        _unreadable.Clear();
        _lastCapturedRev = confirmedRev;
        _baselineReady = true;
    }

    public List<SyncOp> Capture(SyncDocument doc, CaptureMode mode = CaptureMode.Normal)
    {
        if (!_library.IsLoaded) return [];
        var folders = _library.Folders.ToList();
        var items = _library.Items().ToList();
        string[] migratedIds = [];
        if (_library is ISqliteSyncedLibrary sql)
        {
            var (rev, confirmedRev, _) = sql.Store.GetSyncStateAsync().GetAwaiter().GetResult();
            migratedIds = GetMigratedCardIdsAsync(sql, mode, confirmedRev).GetAwaiter().GetResult();
            _lastCapturedRev = rev;
        }
        var ops = CaptureFull(doc, mode, folders, items, migratedIds);
        _baselineReady = true;
        return ops;
    }

    internal async Task<List<SyncOp>> CaptureAsync(
        SyncDocument doc,
        CaptureMode mode,
        Func<Func<SyncDocument, List<SyncOp>>, List<SyncOp>> runLocked,
        CancellationToken ct = default)
    {
        if (!_library.IsLoaded) return [];

        if (_library is not ISqliteSyncedLibrary sql)
            return runLocked(d => Capture(d, mode));

        var (currentRev, confirmedRev, _) = await sql.Store.GetSyncStateAsync(ct).ConfigureAwait(false);
        if (_baselineReady && mode == CaptureMode.Normal)
        {
            var changes = await sql.Store.GetLibraryChangesSinceAsync(_lastCapturedRev, ct).ConfigureAwait(false);
            if (changes.Count == 0)
            {
                _lastCapturedRev = currentRev;
                return [];
            }

            var relevant = changes.Where(c => c.Section == sql.Section || c.Section == sql.FolderSection).ToList();
            if (relevant.Count == 0)
            {
                _lastCapturedRev = currentRev;
                return [];
            }

            var needsFull = relevant.Any(c => c.ChangeKind == 3);
            if (!needsFull)
            {
                var localRelevant = relevant.Where(c => c.Source == 0).ToList();
                if (localRelevant.Count == 0)
                {
                    _lastCapturedRev = currentRev;
                    return [];
                }

                var folders = await sql.GetFoldersAsync(ct).ConfigureAwait(false);
                var upsertedIds = localRelevant
                    .Where(c => c.Section == sql.Section && c.ChangeKind == 0)
                    .Select(c => c.EntityId)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var deletedIds = localRelevant
                    .Where(c => c.Section == sql.Section && c.ChangeKind == 1)
                    .Select(c => c.EntityId)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var hasReorder = localRelevant.Any(c => c.Section == sql.Section && c.ChangeKind == 2);

                var loadedItems = new Dictionary<string, (string Folder, JsonObject Json)>(StringComparer.Ordinal);
                foreach (var id in upsertedIds)
                {
                    if (await sql.GetItemAsync(id, ct).ConfigureAwait(false) is { } loaded)
                        loadedItems[id] = loaded;
                    else
                        deletedIds.Add(id);
                }

                IReadOnlyList<string>? orderedIds = (hasReorder || upsertedIds.Count > 0 || deletedIds.Count > 0)
                    ? await sql.GetOrderedIdsAsync(ct).ConfigureAwait(false)
                    : null;

                var deltaOps = runLocked(d => CaptureDelta(d, folders, loadedItems, deletedIds, orderedIds));
                _lastCapturedRev = currentRev;
                return deltaOps;
            }
        }

        var allFolders = await sql.GetFoldersAsync(ct).ConfigureAwait(false);
        var allItems = await sql.GetAllItemsAsync(ct).ConfigureAwait(false);
        var migratedIds = await GetMigratedCardIdsAsync(sql, mode, confirmedRev, ct).ConfigureAwait(false);
        var fullOps = runLocked(d => CaptureFull(d, mode, allFolders, allItems, migratedIds));
        _lastCapturedRev = currentRev;
        _baselineReady = true;
        return fullOps;
    }

    private static async Task<string[]> GetMigratedCardIdsAsync(
        ISqliteSyncedLibrary sql, CaptureMode mode, long confirmedRev, CancellationToken ct = default)
    {
        if (mode != CaptureMode.Startup || sql.Section != 0) return [];
        var changes = await sql.Store.GetLibraryChangesSinceAsync(confirmedRev, ct).ConfigureAwait(false);
        return changes.Where(c => c.Section == 0 && c.ChangeKind == 1 && c.Detail == LibraryStore.CardGuidMigrationDetail)
            .Select(c => c.EntityId).ToArray();
    }

    private List<SyncOp> CaptureDelta(
        SyncDocument doc,
        IReadOnlyList<string> folders,
        Dictionary<string, (string Folder, JsonObject Json)> upserted,
        List<string> deletedIds,
        IReadOnlyList<string>? orderedIds)
    {
        var ops = new List<SyncOp>();
        CaptureFolders(doc, folders, deletes: true, ops);

        var itemsToUpdate = new List<(string Id, JsonObject Fields, Dictionary<string, JsonNode?> Change)>();
        foreach (var (id, (folder, json)) in upserted)
        {
            var fields = Fields(json, folder);
            var before = _baseline.GetValueOrDefault(id) ?? BaselineFromDoc(doc, id);
            var change = Changed(before, fields);
            itemsToUpdate.Add((id, fields, change));
        }

        if (orderedIds is not null)
        {
            var idList = orderedIds.ToList();
            var orders = Orders(doc, idList);
            var updateById = itemsToUpdate.ToDictionary(x => x.Id, StringComparer.Ordinal);
            foreach (var (id, order) in orders)
            {
                if (updateById.TryGetValue(id, out var existing))
                {
                    existing.Change[OrderField] = order;
                }
                else
                {
                    var change = new Dictionary<string, JsonNode?> { [OrderField] = order };
                    Add(ops, doc.Change(_library.ItemType, id, change));
                }
            }
            _order = idList;
        }

        foreach (var (id, fields, change) in itemsToUpdate)
        {
            Add(ops, doc.Change(_library.ItemType, id, change));
            _baseline[id] = fields;
        }

        foreach (var id in deletedIds)
        {
            _baseline.Remove(id);
            Add(ops, doc.Delete(_library.ItemType, id));
        }

        return ops;
    }

    private JsonObject? BaselineFromDoc(SyncDocument doc, string id)
    {
        var entity = doc.Find(_library.ItemType, id);
        if (entity is null || entity.IsDeleted || entity.Fields.Count == 0) return null;
        var obj = entity.Values();
        obj.Remove(OrderField);
        if (!obj.ContainsKey(FolderField)) obj[FolderField] = "";
        return obj;
    }

    private List<SyncOp> CaptureFull(
        SyncDocument doc,
        CaptureMode mode,
        IReadOnlyList<string> folders,
        IReadOnlyList<(string Id, string Folder, JsonObject Json)> allItems,
        IReadOnlyList<string> migratedIds)
    {
        var ops = new List<SyncOp>();
        if (!_library.IsLoaded) return ops;
        var joining = mode == CaptureMode.Joining;
        var deletes = mode == CaptureMode.Normal;
        if (mode != CaptureMode.Normal) MapFolders(doc);
        if (mode == CaptureMode.Startup) Build(doc);

        CaptureFolders(doc, folders, deletes, ops);

        var known = joining
            ? doc.View(_library.ItemType).Select(v => v.Id).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<(string Id, JsonObject Fields, Dictionary<string, JsonNode?> Change)>();
        foreach (var (id, folder, json) in allItems)
        {
            if (!seen.Add(id) || known.Contains(id)) continue;
            var fields = Fields(json, folder);
            var change = Changed(_baseline.GetValueOrDefault(id), fields);
            if (change.Count == 0 && doc.Find(_library.ItemType, id) is { IsDeleted: true }) continue;
            items.Add((id, fields, change));
        }
        var orders = Orders(doc, items.Select(i => i.Id).ToList());
        foreach (var (id, fields, change) in items)
        {
            if (orders.TryGetValue(id, out var order)) change[OrderField] = order;
            Add(ops, doc.Change(_library.ItemType, id, change));
            _baseline[id] = fields;
        }
        foreach (var id in _baseline.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            _baseline.Remove(id);
            if (deletes) Add(ops, doc.Delete(_library.ItemType, id));
        }
        // Startup normally keeps missing remote items, but a migrated ID was explicitly replaced.
        foreach (var oldId in migratedIds)
            if (!seen.Contains(oldId)) Add(ops, doc.Delete(_library.ItemType, oldId));
        _order = items.Select(i => i.Id).ToList();
        return ops;
    }

    private void CaptureFolders(SyncDocument doc, IReadOnlyList<string> folders, bool deletes, List<SyncOp> ops)
    {
        foreach (var path in folders)
        {
            if (!_folderIds.TryGetValue(path, out var id)) _folderIds[path] = id = Guid.NewGuid().ToString();
            var parent = FolderPath.Parent(path);
            var fields = new JsonObject
            {
                ["name"] = FolderPath.Name(path),
                ["parent"] = parent.Length == 0 ? "" : _folderIds.GetValueOrDefault(parent, ""),
            };
            Add(ops, doc.Change(_library.FolderType, id, Changed(_folderBaseline.GetValueOrDefault(id), fields)));
            _folderBaseline[id] = fields;
        }
        var live = folders.ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        foreach (var (path, id) in _folderIds.Where(p => !live.Contains(p.Key)).ToList())
        {
            _folderIds.Remove(path);
            if (_folderBaseline.Remove(id) && deletes) Add(ops, doc.Delete(_library.FolderType, id));
        }
    }

    private static void Add(List<SyncOp> ops, SyncOp? op)
    {
        if (op is not null) ops.Add(op);
    }

    private static Dictionary<string, JsonNode?> Changed(JsonObject? before, JsonObject now)
    {
        var changed = new Dictionary<string, JsonNode?>();
        foreach (var (name, value) in now)
            if (before is null || !before.TryGetPropertyValue(name, out var old) || !JsonNode.DeepEquals(old, value))
                changed[name] = value?.DeepClone();
        return changed;
    }

    private JsonObject Fields(JsonObject json, string folder)
    {
        var fields = new JsonObject();
        foreach (var (name, value) in json)
            if (name is not ("id" or FolderField)) fields[name] = value?.DeepClone();
        fields[FolderField] = folder.Length == 0 ? "" : _folderIds.GetValueOrDefault(folder, "");
        return fields;
    }

    private Dictionary<string, JsonNode?> Orders(SyncDocument doc, List<string> ids)
    {
        var keys = ids.Select(id => doc.Find(_library.ItemType, id) is { IsDeleted: false } e
                                    && (string?)e.Value(OrderField) is { } k && FractionalIndex.IsValid(k) ? k : null).ToList();
        var before = _order.ToHashSet(StringComparer.Ordinal);
        var now = ids.Where(before.Contains).ToList();
        var still = now.ToHashSet(StringComparer.Ordinal);
        if (now.SequenceEqual(_order.Where(still.Contains)))
        {
            var appended = new Dictionary<string, JsonNode?>();
            var last = doc.View(_library.ItemType).Select(v => (string?)v.Fields[OrderField])
                .Where(k => k is not null && FractionalIndex.IsValid(k)).DefaultIfEmpty(null)
                .Max(StringComparer.Ordinal);
            for (var i = 0; i < ids.Count; i++)
                if (keys[i] is null) appended[ids[i]] = last = FractionalIndex.Between(last, null);
            return appended;
        }
        var keep = LongestIncreasing(ids, keys);
        var result = new Dictionary<string, JsonNode?>();
        string? previous = null;
        for (var i = 0; i < ids.Count; i++)
        {
            if (keep.Contains(i)) { previous = keys[i]; continue; }
            var next = Enumerable.Range(i + 1, ids.Count - i - 1).Where(keep.Contains).Select(j => keys[j]).FirstOrDefault();
            if (previous is not null && next is not null && string.CompareOrdinal(previous, next) >= 0)
                return Renumber(ids);
            previous = FractionalIndex.Between(previous, next);
            result[ids[i]] = previous;
        }
        return result;
    }

    private static Dictionary<string, JsonNode?> Renumber(List<string> ids)
    {
        var result = new Dictionary<string, JsonNode?>();
        string? previous = null;
        foreach (var id in ids) result[id] = previous = FractionalIndex.Between(previous, null);
        return result;
    }

    private static HashSet<int> LongestIncreasing(List<string> ids, List<string?> keys)
    {
        var tails = new List<int>();
        var parent = new int[ids.Count];
        int Compare(int a, int b)
        {
            var c = string.CompareOrdinal(keys[a], keys[b]);
            return c != 0 ? c : string.CompareOrdinal(ids[a], ids[b]);
        }
        for (var i = 0; i < ids.Count; i++)
        {
            if (keys[i] is null) continue;
            int lo = 0, hi = tails.Count;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (Compare(tails[mid], i) < 0) lo = mid + 1; else hi = mid;
            }
            parent[i] = lo > 0 ? tails[lo - 1] : -1;
            if (lo == tails.Count) tails.Add(i); else tails[lo] = i;
        }
        var keep = new HashSet<int>();
        for (var i = tails.Count > 0 ? tails[^1] : -1; i >= 0; i = parent[i]) keep.Add(i);
        return keep;
    }

    public void Materialize(SyncDocument doc)
    {
        if (!_library.IsLoaded) return;
        var (items, folders) = Build(doc);
        _library.Replace(items, folders, id => _unreadable.Add(id));
        foreach (var id in _unreadable) _baseline.Remove(id);
        if (_library is ISqliteSyncedLibrary sql)
        {
            var (rev, _, _) = sql.Store.GetSyncStateAsync().GetAwaiter().GetResult();
            _lastCapturedRev = rev;
        }
        _baselineReady = true;
    }

    internal async Task MaterializeAsync(
        SyncDocument doc,
        Func<Func<SyncDocument, (List<JsonObject> Items, List<string> Folders)>, (List<JsonObject> Items, List<string> Folders)> buildLocked,
        CancellationToken ct = default)
    {
        if (!_library.IsLoaded) return;
        var (items, folders) = buildLocked(Build);
        if (_library is ISqliteSyncedLibrary sql)
        {
            await sql.ReplaceAsync(items, folders, id => _unreadable.Add(id), ct).ConfigureAwait(false);
            foreach (var id in _unreadable) _baseline.Remove(id);
            var (rev, _, _) = await sql.Store.GetSyncStateAsync(ct).ConfigureAwait(false);
            _lastCapturedRev = rev;
        }
        else
        {
            _library.Replace(items, folders, id => _unreadable.Add(id));
            foreach (var id in _unreadable) _baseline.Remove(id);
        }
        _baselineReady = true;
    }

    private (List<JsonObject> Items, List<string> Folders) Build(SyncDocument doc)
    {
        var paths = FolderPaths(doc);
        _folderIds.Clear();
        _folderBaseline.Clear();
        AdoptFolders(paths);

        var views = doc.View(_library.ItemType)
            .OrderBy(v => (string?)v.Fields[OrderField] ?? "", StringComparer.Ordinal)
            .ThenBy(v => v.Id, StringComparer.Ordinal)
            .ToList();
        var items = new List<JsonObject>();
        _baseline.Clear();
        _unreadable.Clear();
        foreach (var view in views)
        {
            var fields = (JsonObject)view.Fields.DeepClone();
            if (view.CopyOf is not null && doc.Find(_library.ItemType, view.Id)?.Fields.ContainsKey("name") != true)
                fields["name"] = ((string?)fields["name"] ?? "") + ConflictSuffix();
            var json = (JsonObject)fields.DeepClone();
            json.Remove(OrderField);
            json["id"] = view.Id;
            var folderId = (string?)fields[FolderField] ?? "";
            var path = paths.GetValueOrDefault(folderId, "");
            if (path.Length > 0) json[FolderField] = path; else json.Remove(FolderField);
            items.Add(json);
            fields.Remove(OrderField);
            if (path.Length == 0) fields[FolderField] = "";
            _baseline[view.Id] = fields;
        }
        _order = views.Select(v => v.Id).Where(id => !_unreadable.Contains(id)).ToList();
        return (items, paths.Values.OrderBy(p => p, FolderPath.TreeOrder).ToList());
    }

    private Dictionary<string, string> FolderPaths(SyncDocument doc)
    {
        var folders = doc.View(_library.FolderType)
            .ToDictionary(v => v.Id, v => (Name: FolderPath.NormalizeName((string?)v.Fields["name"]), Parent: (string?)v.Fields["parent"] ?? ""));
        var parents = new Dictionary<string, string>();
        foreach (var (id, folder) in folders)
            parents[id] = folders.ContainsKey(folder.Parent) && folder.Parent != id ? folder.Parent : "";
        foreach (var id in folders.Keys.OrderBy(i => i, StringComparer.Ordinal))
        {
            var seen = new HashSet<string> { id };
            for (var at = parents[id]; at.Length > 0; at = parents[at])
            {
                if (!seen.Add(at)) { parents[id] = ""; break; }
            }
        }
        var names = new Dictionary<string, string>();
        foreach (var siblings in folders.Keys.GroupBy(id => parents[id]))
        {
            var taken = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            foreach (var id in siblings.OrderBy(i => i, StringComparer.Ordinal))
            {
                var name = folders[id].Name.Length > 0 ? folders[id].Name : "Folder";
                var unique = name;
                for (var n = 2; !taken.Add(unique); n++) unique = $"{name} ({n})";
                names[id] = unique;
            }
        }
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        string PathOf(string id) =>
            paths.TryGetValue(id, out var p) ? p
                : paths[id] = FolderPath.Combine(parents[id].Length == 0 ? "" : PathOf(parents[id]), names[id]);
        foreach (var id in folders.Keys) PathOf(id);
        return paths;
    }

    private void MapFolders(SyncDocument doc) => AdoptFolders(FolderPaths(doc));

    private void AdoptFolders(Dictionary<string, string> paths)
    {
        foreach (var (id, path) in paths) _folderIds[path] = id;
        foreach (var (id, path) in paths)
        {
            var parent = FolderPath.Parent(path);
            _folderBaseline[id] = new JsonObject
            {
                ["name"] = FolderPath.Name(path),
                ["parent"] = parent.Length == 0 ? "" : _folderIds.GetValueOrDefault(parent, ""),
            };
        }
    }
}
