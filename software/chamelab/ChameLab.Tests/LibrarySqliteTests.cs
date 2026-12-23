using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.Services.Sqlite;
using ChameLab.Sqlite;
using ChameLab.Sync;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

public sealed class LibrarySqliteTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp WAL files.
            }
        }
    }

    private string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "chamelab-sqlite-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static CardSave MakeCard(string id, string name, TagSpecificType tag, byte[] uid, string folder = "") =>
        new()
        {
            Id = id,
            Name = name,
            Folder = folder,
            Tag = tag,
            Uid = uid,
            Data = [[0x01, 0x02, 0x03, 0x04]],
        };

    private sealed class FaultingSqliteConnection : ISqliteConnection
    {
        private readonly ISqliteConnection _inner;

        public FaultingSqliteConnection(ISqliteConnection inner)
        {
            _inner = inner;
        }

        public Exception? OpenFault { get; set; }
        public TaskCompletionSource<bool>? OpenGate { get; set; }
        public Func<string, Task>? BeforeQuery { get; set; }
        public bool IsInMemory => _inner.IsInMemory;

        public async Task OpenAsync(string locale, CancellationToken ct = default)
        {
            if (OpenGate is { } gate)
                await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            if (OpenFault is { } ex)
                throw ex;
            await _inner.OpenAsync(locale, ct).ConfigureAwait(false);
        }

        public Task SetLocaleAsync(string locale, CancellationToken ct = default) =>
            _inner.SetLocaleAsync(locale, ct);

        public async Task<IReadOnlyList<SqliteRow>> QueryAsync(string sql, IReadOnlyList<SqliteParam>? parameters = null, CancellationToken ct = default)
        {
            if (BeforeQuery is { } before) await before(sql).ConfigureAwait(false);
            return await _inner.QueryAsync(sql, parameters, ct).ConfigureAwait(false);
        }

        public Task<int> ExecuteAsync(string sql, IReadOnlyList<SqliteParam>? parameters = null, CancellationToken ct = default) =>
            _inner.ExecuteAsync(sql, parameters, ct);

        public Task ExecuteBatchAsync(IReadOnlyList<SqliteStatement> statements, bool transactional = true, CancellationToken ct = default) =>
            _inner.ExecuteBatchAsync(statements, transactional, ct);

        public Task BulkInsertCardsAsync(string cardsTable, string payloadsTable, IReadOnlyList<CardBulkInsertRow> rows, CancellationToken ct = default) =>
            _inner.BulkInsertCardsAsync(cardsTable, payloadsTable, rows, ct);

        public Task BulkInsertDictionaryKeysAsync(string keysTable, string dictionaryId, int startPosition, IReadOnlyList<byte[]> keys, CancellationToken ct = default) =>
            _inner.BulkInsertDictionaryKeysAsync(keysTable, dictionaryId, startPosition, keys, ct);

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    [Fact]
    public async Task DiscardingContinuousScanCardDuringLookupLeavesTheFormClosed()
    {
        var kv = new MemoryKeyValueStore();
        var conn = new FaultingSqliteConnection(new NativeSqliteConnectionFactory().Create(kv));
        await using var store = new LibraryStore(kv, conn);
        await store.OpenAndMigrateAsync();
        var page = new CardsViewModel(new DeviceService([]), new CardLibrary(store, ensureReadySync: false),
            new DictionaryLibrary(store, ensureReadySync: false));
        await page.ContinuousScan.StartAsync(CardBand.Hf);
        typeof(CardsViewModel).GetProperty(nameof(CardsViewModel.Pane))!.SetValue(page, CardsPane.Scan);

        var lookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.BeforeQuery = sql =>
        {
            if (!sql.Contains("c.uid = @uid", StringComparison.Ordinal)) return Task.CompletedTask;
            lookupStarted.TrySetResult();
            return releaseLookup.Task;
        };
        var row = new CardItemViewModel(new CardSave { Name = "Scanned card", Tag = TagSpecificType.Mifare1024, Uid = [1, 2, 3, 4] });
        var open = ((ReactiveUI.ReactiveCommand<CardItemViewModel, ReactiveUI.Primitives.RxVoid>)page.OpenContinuousCardCommand)
            .Execute(row).ToTask();
        try
        {
            await lookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(page.Form);
            page.CancelAddCommand.Execute(null);
        }
        finally { releaseLookup.TrySetResult(); }

        await open.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(page.Form);
        Assert.Null(page.FormSource);
        Assert.Empty(page.ScanMatches);
    }

    [Fact]
    public async Task Scale_TenThousandCards_HalfMillionKeys_TenThousandKnownCards_StartupAndQueriesAreLazy()
    {
        var kv = new MemoryKeyValueStore();
        var conn = AppServices.SqliteFactory!.Create(kv);
        await using var store = new LibraryStore(kv, conn);
        await store.OpenAndMigrateAsync();
        Assert.Equal(LibraryStoreState.Ready, store.State);

        // Bulk-populate 10,000 cards cleanly through SQLite.
        const int cardCount = 10_000;
        var cardRows = new List<CardBulkInsertRow>(cardCount);
        var uidBytes = new byte[4];
        for (var i = 0; i < cardCount; i++)
        {
            uidBytes[0] = (byte)(i >> 16);
            uidBytes[1] = (byte)(i >> 8);
            uidBytes[2] = (byte)i;
            uidBytes[3] = 0xAA;
            var uid = (byte[])uidBytes.Clone();
            var name = $"Scale Card {i:D5}";
            var id = $"card-{i:D5}";
            var payload = $$"""{"id":"{{id}}","name":"{{name}}","tag":1001,"uid":"{{Hex.Compact(uid)}}","data":["01020304"]}""";
            cardRows.Add(new CardBulkInsertRow(
                Id: id,
                FolderId: null,
                FolderPath: string.Empty,
                Position: i,
                Name: name,
                NameFold: name.ToLowerInvariant(),
                Color: CardSave.DefaultColor,
                Uid: uid,
                UidHex: Hex.Compact(uid),
                Tag: (int)TagSpecificType.Mifare1024,
                SlotTag: (int)TagSpecificType.Mifare1024,
                Sense: (int)TagSenseType.Hf,
                HasData: 1,
                ContentHash: $"hash-{i}",
                PayloadJson: payload));
        }
        await conn.BulkInsertCardsAsync("cards", "card_payloads", cardRows);

        // Bulk-populate 1 dictionary with 500,000 keys (6-byte keys).
        const int keyCount = 500_000;
        const string bigDictId = "big-dict";
        var hexPairs = new ulong[4];
        var keys = new List<byte[]>(keyCount);
        for (var i = 0; i < keyCount; i++)
        {
            var k = new byte[6];
            k[0] = (byte)(i >> 16);
            k[1] = (byte)(i >> 8);
            k[2] = (byte)i;
            k[3] = 0x12;
            k[4] = 0x34;
            k[5] = 0x56;
            LibraryHelpers.AccumulateHexPairs(hexPairs, k);
            keys.Add(k);
        }

        var metaStatements = new List<SqliteStatement>
        {
            new("""
                INSERT INTO dictionaries (id, folder_id, folder_path, position, name, name_fold, color, empty_key_length, key_count, key_length)
                VALUES (@id, NULL, '', 0, @name, @fold, @color, 6, @cnt, 6);
                """,
                [
                    SqliteParam.Text("@id", bigDictId),
                    SqliteParam.Text("@name", "Half Million Keys"),
                    SqliteParam.Text("@fold", "half million keys"),
                    SqliteParam.Text("@color", CardSave.DefaultColor),
                    SqliteParam.Int("@cnt", keyCount),
                ]),
            new("INSERT INTO dictionary_key_lengths (dictionary_id, key_length, count) VALUES (@id, 6, @cnt);",
                [SqliteParam.Text("@id", bigDictId), SqliteParam.Int("@cnt", keyCount)]),
        };
        for (var pair = 0; pair < 256; pair++)
        {
            if (((hexPairs[pair >> 6] >> (pair & 63)) & 1UL) != 0)
            {
                metaStatements.Add(new SqliteStatement(
                    "INSERT INTO dictionary_hex_pairs (pair, dictionary_id) VALUES (@p, @id);",
                    [SqliteParam.Int("@p", pair), SqliteParam.Text("@id", bigDictId)]));
            }
        }
        await conn.ExecuteBatchAsync(metaStatements, transactional: true);
        await conn.BulkInsertDictionaryKeysAsync("dictionary_keys", bigDictId, 0, keys);

        // Bulk-populate 10,000 known cards.
        const int knownCount = 10_000;
        var knownStatements = new List<SqliteStatement>(knownCount);
        for (var i = 0; i < knownCount; i++)
        {
            var kuid = new byte[] { (byte)(i >> 16), (byte)(i >> 8), (byte)i, 0x55 };
            knownStatements.Add(new SqliteStatement(
                "INSERT INTO known_cards (family, uid, uid_hex, tag) VALUES (0, @uid, @hex, 1001);",
                [SqliteParam.Blob("@uid", kuid), SqliteParam.Text("@hex", Hex.Compact(kuid))]));
        }
        await conn.ExecuteBatchAsync(knownStatements, transactional: true);

        // Now verify startup, filtering, sorting, and paging never read card payloads or materialize the 500k keys.
        store.ResetDiagnosticCounters();

        var cardLib = new CardLibrary(store, ensureReadySync: false);
        var dictLib = new DictionaryLibrary(store, ensureReadySync: false);
        var knownLib = dictLib.KnownKeys;
        var device = new DeviceService([]);

        var cardsVm = new CardsViewModel(device, cardLib, dictLib);
        await cardsVm.PendingRefresh;
        Assert.Equal(cardCount, cardsVm.Cards.Count);

        cardsVm.Filter = "09999";
        await cardsVm.PendingRefresh;
        Assert.Single(cardsVm.Cards);
        Assert.Equal("card-09999", cardsVm.Cards[0].Id);

        var dictsVm = new DictionariesViewModel(dictLib, cardLib);
        await dictsVm.PendingRefresh;
        Assert.Single(dictsVm.Dictionaries);
        Assert.Equal(keyCount, dictsVm.Dictionaries[0].DictionarySummary.KeyCount);

        var knownVm = new KnownKeysEditorViewModel(knownLib, cardLib);
        await knownVm.PendingRefresh;
        Assert.Equal(knownCount, knownVm.Cards.Count);

        Assert.Equal(0, store.PayloadReadsCount);
        Assert.Equal(0, store.MaterializedKeysCount);

        // Selecting one card loads exactly one payload.
        cardsVm.Selected = cardsVm.Cards[0];
        Assert.Equal(1, store.PayloadReadsCount);
        Assert.Equal(0, store.MaterializedKeysCount);

        // Selecting the 500,000-key dictionary loads only the first page (<= 500 keys).
        dictsVm.Selected = dictsVm.Dictionaries[0];
        Assert.InRange(store.MaterializedKeysCount, 1, DictionaryEditorViewModel.DefaultPageSize);
    }

    [Fact]
    public async Task ExistingLibraryBackfillsKnownCardKeysOnlyOnce()
    {
        var kv = new MemoryKeyValueStore();
        byte[] uid = [1, 2, 3, 4];
        byte[] oldKey = [1, 1, 1, 1, 1, 1];
        byte[] currentKey = [2, 2, 2, 2, 2, 2];
        var mfcId = new KnownCardId(KnownCardFamily.MifareClassic, Convert.ToHexString(uid));
        var card = new CardSave
        {
            Tag = TagSpecificType.Mifare1024,
            Uid = uid,
            Data = [[], [], [], [.. oldKey, 0xFF, 0x07, 0x80, 0x69, .. new byte[6]]],
        };
        card.Extra.UnknownKeyB.Add(0);
        var ntag = new CardSave
        {
            Tag = TagSpecificType.Ntag213,
            Uid = [4, 1, 2, 3, 4, 5, 6],
            Data = Enumerable.Range(0, TagSpecificType.Ntag213.UltralightPages()).Select(_ => new byte[4]).ToList(),
        };
        ntag.Data[TagSpecificType.Ntag213.UltralightCfg0Page() + 2] = [1, 2, 3, 4];
        var ntagId = new KnownCardId(KnownCardFamily.Ultralight, Convert.ToHexString(ntag.Uid));

        await using (var seed = new LibraryStore(kv))
        {
            await seed.OpenAndMigrateAsync();
            await seed.AddCardsAsync([card, ntag]);
            // Reproduce a library from before saved cards automatically contributed their keys.
            await seed.ApplyKnownCardEditsAsync([], [mfcId, ntagId]);
            await seed.RememberKnownMifarePositionsAsync(uid, [new(0, MfKeyType.A, currentKey)], card.Tag);
        }

        var conn = new NativeSqliteConnectionFactory().Create(kv);
        await conn.OpenAsync("en-US");
        await conn.ExecuteAsync("DELETE FROM library_metadata WHERE key = @k;",
            [SqliteParam.Text("@k", LibraryDatabaseSchema.KnownCardKeysBackfillKey)]);
        await using (var upgraded = new LibraryStore(kv, conn))
        {
            await upgraded.OpenAndMigrateAsync();
            Assert.True(upgraded.IsReady, upgraded.ErrorMessage);
            var keys = await upgraded.GetKnownMifareKeysForUidAsync(uid);
            Assert.Equal(2, keys.Count);
            Assert.Contains(keys, k => k.SequenceEqual(oldKey));
            Assert.Contains(keys, k => k.SequenceEqual(currentKey));
            Assert.Equal(currentKey, Assert.Single(await upgraded.GetKnownMifarePositionsForUidAsync(uid)).Key);
            Assert.Equal(new byte[] { 1, 2, 3, 4 },
                await upgraded.GetKnownPasswordAsync(KnownCardFamily.Ultralight, ntag.Uid));

            await upgraded.ApplyKnownCardEditsAsync([], [mfcId, ntagId]);
        }

        // A later explicit deletion must survive the next start of the application.
        await using var reopened = new LibraryStore(kv);
        await reopened.OpenAndMigrateAsync();
        Assert.True(reopened.IsReady, reopened.ErrorMessage);
        Assert.Empty(await reopened.GetKnownMifareKeysForUidAsync(uid));
        Assert.Null(await reopened.GetKnownPasswordAsync(KnownCardFamily.Ultralight, ntag.Uid));
        Assert.Equal(2, (await reopened.GetAllCardsAsync()).Count);
    }

    [Fact]
    public async Task VersionOneUpgradeBackfillsIdentityKeyHashWithoutReimportingLegacyData()
    {
        var kv = new MemoryKeyValueStore();
        var card = new CardSave
        {
            Name = "Current saved card", Tag = TagSpecificType.Mifare4096, Uid = [1, 2, 3, 4],
            Data = Enumerable.Range(0, 256).Select(i => Enumerable.Repeat((byte)i, 16).ToArray()).ToList(),
        };
        long revision;
        await using (var seed = new LibraryStore(kv))
        {
            await seed.OpenAndMigrateAsync();
            await seed.AddCardsAsync([card]);
            revision = (await seed.GetSyncStateAsync()).LibraryRev;
        }
        // Reproduce the previous on-disk schema, with stale legacy data still present.
        var conn = new NativeSqliteConnectionFactory().Create(kv);
        await conn.OpenAsync("en-US");
        await conn.ExecuteBatchAsync([
            new("DROP INDEX ix_cards_identity_keys_hash;"),
            new("ALTER TABLE cards DROP COLUMN identity_keys_hash;"),
            new("UPDATE library_metadata SET value = '1' WHERE key = 'schema_version';"),
        ]);
        kv.Write("cards", "[]");
        await using var upgraded = new LibraryStore(kv, conn);
        await upgraded.OpenAndMigrateAsync();
        Assert.True(upgraded.IsReady, upgraded.ErrorMessage);
        Assert.Equal(revision, (await upgraded.GetSyncStateAsync()).LibraryRev);
        Assert.Equal(card.Id, Assert.Single(await upgraded.GetAllCardsAsync()).Id);
        var slot = card.Clone();
        slot.Data[1][0] ^= 1;
        var match = await upgraded.FindSlotCardMatchAsync(slot);
        Assert.Equal(card.Id, match.Card?.Id);
        Assert.Equal(SlotCardMatchKind.DataChanged, match.Kind);
        var hashes = await conn.QueryAsync("SELECT identity_keys_hash FROM cards;");
        Assert.Equal(card.IdentityKeysHash(), Assert.Single(hashes).GetString(0));
    }

    [Fact]
    public async Task DictionaryHexSearch_MatchesTwoCharPairsAndSubstringsAndFallsBackSafely()
    {
        var kv = new MemoryKeyValueStore();
        await using var store = new LibraryStore(kv);
        await store.OpenAndMigrateAsync();
        var dicts = new DictionaryLibrary(store, ensureReadySync: false);

        var d1 = new KeyDictionary
        {
            Name = "Gate",
            Keys =
            [
                [0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0xF6],
                [0x00, 0x11, 0x22, 0x33, 0x44, 0x55],
            ],
        };
        var d2 = new KeyDictionary
        {
            Name = "Office",
            Keys =
            [
                [0x99, 0x88, 0x77, 0x66, 0x55, 0x44],
            ],
        };
        dicts.Add(d1);
        dicts.Add(d2);

        // Two-char hex query matches via dictionary_hex_pairs.
        var pairMatch = await store.QueryDictionariesPageAsync(new DictionaryQuery(Filter: "12"), 0, 50);
        Assert.Single(pairMatch.Items);
        Assert.Equal(d1.Id, pairMatch.Items[0].Id);

        // Longer hex query spanning nibbles across adjacent bytes.
        var midMatch = await store.QueryDictionariesPageAsync(new DictionaryQuery(Filter: "B2C3D"), 0, 50);
        Assert.Single(midMatch.Items);
        Assert.Equal(d1.Id, midMatch.Items[0].Id);

        // Single hex character or non-hex falls back safely without SQL errors (name match only).
        var singleChar = await store.QueryDictionariesPageAsync(new DictionaryQuery(Filter: "G"), 0, 50);
        Assert.Single(singleChar.Items);
        Assert.Equal(d1.Id, singleChar.Items[0].Id);

        var nonHex = await store.QueryDictionariesPageAsync(new DictionaryQuery(Filter: "Office"), 0, 50);
        Assert.Single(nonHex.Items);
        Assert.Equal(d2.Id, nonHex.Items[0].Id);
    }

    [Fact]
    public async Task DictionaryEditor_PagedEditAcrossPages_PreservesUnvisitedPagesAndSavesDelta()
    {
        var kv = new MemoryKeyValueStore();
        await using var store = new LibraryStore(kv);
        await store.OpenAndMigrateAsync();
        var dicts = new DictionaryLibrary(store, ensureReadySync: false);

        const int totalKeys = 1200;
        var initial = Enumerable.Range(0, totalKeys)
            .Select(i => new byte[] { (byte)(i >> 8), (byte)i, 0x10, 0x20, 0x30, 0x40 })
            .ToArray();
        var source = new KeyDictionary
        {
            Name = "Large Paged",
            Keys = initial.ToList(),
        };
        dicts.Add(source);

        var summary = Assert.Single((await dicts.QueryPageAsync(new DictionaryQuery(), 0, 10)).Items);
        var page0 = await dicts.GetKeysPageAsync(source.Id, 0, DictionaryEditorViewModel.DefaultPageSize);

        var editor = new DictionaryEditorViewModel(summary, dicts, page0, DictionaryEditorViewModel.DefaultPageSize);
        Assert.True(editor.HasMultiplePages);
        Assert.Equal(3, editor.TotalPages);

        // Edit row 0 on page 0.
        editor.Keys.Write(0, [0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01]);
        Assert.True(editor.IsDirty);

        // Navigate to page 1 and edit its row 0 (overall index 500) without visiting page 2.
        await editor.GoToPageAsync(1);
        Assert.Equal(1, editor.CurrentPage);
        editor.Keys.Write(0, [0xCA, 0xFE, 0xBA, 0xBE, 0x00, 0x02]);
        Assert.Equal(totalKeys, editor.EffectiveTotalCount);

        await editor.SavePagedAsync(dicts);

        var saved = await dicts.GetKeysPageAsync(source.Id, 0, totalKeys + 10);
        Assert.Equal(totalKeys, saved.Count);
        Assert.Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01 }, saved[0]);
        Assert.Equal(new byte[] { 0xCA, 0xFE, 0xBA, 0xBE, 0x00, 0x02 }, saved[500]);
        // Unvisited page 2 key remains untouched.
        Assert.Equal(initial[1199], saved[1199]);
    }

    [Fact]
    public async Task PagedDictionaryEditorInvalidKeyReportsErrorInsteadOfThrowingFromPageCommand()
    {
        var kv = new MemoryKeyValueStore();
        await using var store = new LibraryStore(kv, new NativeSqliteConnectionFactory().Create(kv));
        await store.OpenAndMigrateAsync();
        var dicts = new DictionaryLibrary(store, ensureReadySync: false);
        var keys = Enumerable.Range(0, DictionaryEditorViewModel.DefaultPageSize + 5)
            .Select(i => new byte[] { 0xA0, 0x00, 0x00, 0x00, (byte)(i >> 8), (byte)i })
            .ToList();
        var source = new KeyDictionary { Name = "Paged Validation", Keys = keys };
        await dicts.AddAsync(source);
        var summary = Assert.Single((await dicts.QueryPageAsync(new DictionaryQuery(), 0, 10)).Items);
        var page0 = await dicts.GetKeysPageAsync(source.Id, 0, DictionaryEditorViewModel.DefaultPageSize);

        string? error = null;
        var editor = new DictionaryEditorViewModel(summary, dicts, page0, DictionaryEditorViewModel.DefaultPageSize,
            reportError: msg => error = msg, clearError: () => error = null);
        // Replace row 0 with a 2-byte key (below KeyDictionary.MinKeyLength).
        editor.Keys.RemoveRows(0, 1);
        editor.Keys.InsertRows(0, 1);
        editor.Keys.Write(0, [0x11, 0x22]);

        await ((ReactiveUI.ReactiveCommand<ReactiveUI.Primitives.RxVoid, ReactiveUI.Primitives.RxVoid>)editor.NextPageCommand).Execute().ToTask();
        Assert.NotNull(error);
        Assert.Equal(0, editor.CurrentPage);
    }

    [Fact]
    public async Task Migration_LegacyJson_RoundTrip_FoldersPositionsKnownKeysAndLeftoverStagingRecovery()
    {
        var dir = CreateTempDir();
        var fileStore = new FileKeyValueStore(dir);

        var c1 = MakeCard("c1", "Карта Alpha", TagSpecificType.Mifare1024, [1, 2, 3, 4], "Work/Doors");
        var c2 = MakeCard("c2", "Gate Tag", TagSpecificType.Em410x, [0xAA, 0xBB, 0xCC, 0xDD, 0xEE]);
        var d1 = new KeyDictionary
        {
            Name = "Custom Keys",
            Folder = "Work/Keys",
            Keys = [[0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]],
        };

        fileStore.Write("cardFolders", """["Work/Doors","Empty/Sub"]""");
        fileStore.Write("cards", new JsonArray(c1.ToJson(), c2.ToJson()).ToJsonString());
        fileStore.Write("dictionaryFolders", """["Work/Keys"]""");
        fileStore.Write("dictionaries", new JsonArray(d1.ToJson()).ToJsonString());
        fileStore.Write(KnownCardKeys.Id, """
            {
              "version": 2,
              "cards": [
                {
                  "family": "mifareClassic",
                  "uid": "01020304",
                  "tag": "Mifare1024",
                  "keys": ["A0A1A2A3A4A5"],
                  "sectors": [{ "sector": 0, "type": "A", "key": "A0A1A2A3A4A5" }]
                },
                {
                  "family": "t55xx",
                  "uid": "AABBCCDDEE",
                  "password": "12345678"
                }
              ]
            }
            """);

        // Pre-seed interrupted staging artifacts directly into library.sqlite3 to simulate an aborted prior migration.
        var seedConn = AppServices.SqliteFactory!.Create(fileStore);
        await seedConn.OpenAsync("en");
        await seedConn.ExecuteBatchAsync(
        [
            new("CREATE TABLE library_metadata (key TEXT PRIMARY KEY, value TEXT NOT NULL);"),
            new("INSERT INTO library_metadata (key, value) VALUES ('migration_state', 'staging');"),
            new("CREATE TABLE stg_cards (bogus INTEGER);"),
            new("INSERT INTO stg_cards (bogus) VALUES (42);"),
        ], transactional: true);
        await seedConn.DisposeAsync();

        await using var store = new LibraryStore(fileStore);
        await store.OpenAndMigrateAsync();
        Assert.Null(store.ErrorMessage);
        Assert.Equal(LibraryStoreState.Ready, store.State);

        var cardFolders = await store.GetFoldersAsync(0);
        Assert.Equal(["Empty", "Empty/Sub", "Work", "Work/Doors"], cardFolders);

        var cards = await store.GetAllCardsAsync();
        Assert.Equal(2, cards.Count);
        Assert.All(cards, card => Assert.True(Guid.TryParse(card.Id, out var guid) && guid != Guid.Empty));
        Assert.Equal("Work/Doors", cards[0].Folder);

        var dictKeys = await store.GetDictionaryKeysPageAsync(d1.Id, 0, 10);
        Assert.Single(dictKeys);

        var mfcPos = await store.GetKnownMifarePositionsForUidAsync([1, 2, 3, 4]);
        Assert.Single(mfcPos);
        Assert.Equal(0, mfcPos[0].Sector);
        Assert.Equal(MfKeyType.A, mfcPos[0].KeyType);

        var t55Pwd = await store.GetKnownPasswordAsync(KnownCardFamily.T55xx, [0xAA, 0xBB, 0xCC, 0xDD, 0xEE]);
        Assert.Equal(new byte[] { 0x12, 0x34, 0x56, 0x78 }, t55Pwd);
    }

    [Fact]
    public async Task Migration_CorruptJson_EntersErrorWithoutModifyingSource_AndRetryRecovers()
    {
        var kv = new MemoryKeyValueStore();
        const string corruptPayload = "{not valid json";
        kv.Write("cards", corruptPayload);
        kv.Write("dictionaries", "[]");

        await using var store = new LibraryStore(kv);
        await store.OpenAndMigrateAsync();

        Assert.Equal(LibraryStoreState.Error, store.State);
        Assert.Equal(LibraryDatabaseErrorCode.CorruptSource, store.ErrorCode);
        Assert.Equal(corruptPayload, kv.Read("cards"));

        var validCard = MakeCard("recovered", "Recovered Card", TagSpecificType.Mifare1024, [0x11, 0x22, 0x33, 0x44]);
        kv.Write("cards", new JsonArray(validCard.ToJson()).ToJsonString());

        await store.RetryAsync();
        Assert.Equal(LibraryStoreState.Ready, store.State);
        var loaded = await store.GetAllCardsAsync();
        Assert.Single(loaded);
        Assert.True(Guid.TryParse(loaded[0].Id, out var guid) && guid != Guid.Empty);
    }

    [Theory]
    [InlineData(LibraryDatabaseErrorCode.LockedByOtherTab)]
    [InlineData(LibraryDatabaseErrorCode.QuotaExceeded)]
    [InlineData(LibraryDatabaseErrorCode.StorageUnavailable)]
    public async Task StoreErrors_LockedQuotaUnavailable_ExposeErrorStateAndRetryRecovers(LibraryDatabaseErrorCode faultCode)
    {
        var kv = new MemoryKeyValueStore();
        var conn = new FaultingSqliteConnection(AppServices.SqliteFactory!.Create(kv))
        {
            OpenFault = new LibraryDatabaseException(faultCode, $"Simulated {faultCode}"),
        };

        await using var store = new LibraryStore(kv, conn);
        var cardLib = new CardLibrary(store, ensureReadySync: false);
        var dictLib = new DictionaryLibrary(store, ensureReadySync: false);
        var vm = new CardsViewModel(new DeviceService([]), cardLib, dictLib);

        await store.OpenAndMigrateAsync();
        Assert.Equal(LibraryStoreState.Error, store.State);
        Assert.Equal(faultCode, store.ErrorCode);
        Assert.False(store.IsReady);
        Assert.Empty(vm.Cards);

        conn.OpenFault = null;
        await store.RetryAsync();
        await vm.PendingRefresh;
        Assert.Equal(LibraryStoreState.Ready, store.State);
        Assert.True(store.IsReady);
    }

    [Fact]
    public async Task NonBlockingUi_EarlySearchBeforeReady_ExecutesLatestFilterAfterOpenAndStaleDoesNotOverride()
    {
        var dir = CreateTempDir();
        var fileStore = new FileKeyValueStore(dir);

        // Pre-populate cards in a real database on disk first.
        await using (var seed = new LibraryStore(fileStore))
        {
            await seed.OpenAndMigrateAsync();
            var cards = new CardLibrary(seed, ensureReadySync: false);
            cards.Add(MakeCard("a1", "Alpha Door", TagSpecificType.Mifare1024, [1, 1, 1, 1]));
            cards.Add(MakeCard("b1", "Beta Gate", TagSpecificType.Mifare1024, [2, 2, 2, 2]));
        }

        // Open a second store instance gated by OpenGate so ViewModel starts while Opening.
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatedConn = new FaultingSqliteConnection(AppServices.SqliteFactory!.Create(fileStore))
        {
            OpenGate = gate,
        };

        await using var store = new LibraryStore(fileStore, gatedConn);
        var cardLib = new CardLibrary(store, ensureReadySync: false);
        var dictLib = new DictionaryLibrary(store, ensureReadySync: false);
        var vm = new CardsViewModel(new DeviceService([]), cardLib, dictLib);

        var openTask = store.OpenAndMigrateAsync();

        // Issue early filters while still Opening; only the latest filter ("Beta") should win after Ready.
        vm.Filter = "Alpha";
        Assert.Empty(vm.Cards);
        vm.Filter = "Beta";
        Assert.Empty(vm.Cards);

        gate.SetResult(true);
        await openTask;
        await vm.PendingRefresh;

        Assert.Single(vm.Cards);
        Assert.Equal("b1", vm.Cards[0].Id);
    }

    [Fact]
    public async Task NaturalCollation_OrdersNumbersAndCyrillicCorrectly()
    {
        var kv = new MemoryKeyValueStore();
        await using var store = new LibraryStore(kv);
        await store.OpenAndMigrateAsync();
        var cards = new CardLibrary(store, ensureReadySync: false);

        cards.Add(MakeCard("c10", "Card 10", TagSpecificType.Mifare1024, [1, 2, 3, 10]));
        cards.Add(MakeCard("c2", "Card 2", TagSpecificType.Mifare1024, [1, 2, 3, 2]));
        cards.Add(MakeCard("r10", "Карта 10", TagSpecificType.Mifare1024, [1, 2, 4, 10]));
        cards.Add(MakeCard("r2", "Карта 2", TagSpecificType.Mifare1024, [1, 2, 4, 2]));

        await store.SetLocaleAsync("en-US");
        var page = await store.QueryCardsPageAsync(new CardQuery(Sort: CardSortOrder.Name), 0, 20);
        var names = page.Items.Select(c => c.Name).ToArray();
        Assert.True(Array.IndexOf(names, "Card 2") < Array.IndexOf(names, "Card 10"));
        Assert.True(Array.IndexOf(names, "Карта 2") < Array.IndexOf(names, "Карта 10"));
    }

    [Fact]
    public async Task BackupService_StreamingExportPlanAndApply_WithConflictResolution()
    {
        var sourceKv = new MemoryKeyValueStore();
        await using var sourceStore = new LibraryStore(sourceKv);
        await sourceStore.OpenAndMigrateAsync();
        var srcCards = new CardLibrary(sourceStore, ensureReadySync: false);
        var srcDicts = new DictionaryLibrary(sourceStore, ensureReadySync: false);

        srcCards.AddFolder("Work");
        srcCards.Add(MakeCard("c1", "Updated Card", TagSpecificType.Mifare1024, [1, 2, 3, 4], "Work"));
        srcDicts.Add(new KeyDictionary
        {
            Name = "Shared Dict",
            Keys = [[0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF]],
        });
        await srcDicts.KnownKeys.RememberPasswordAsync([0x04, 0x05, 0x06, 0x07], [0xDE, 0xAD, 0xBE, 0xEF], TagSpecificType.Ntag213);

        var bytes = await BackupService.ExportAsync(srcCards, srcDicts);

        var destKv = new MemoryKeyValueStore();
        await using var destStore = new LibraryStore(destKv);
        await destStore.OpenAndMigrateAsync();
        var dstCards = new CardLibrary(destStore, ensureReadySync: false);
        var dstDicts = new DictionaryLibrary(destStore, ensureReadySync: false);

        // Seed conflicting records with same IDs but different contents.
        dstCards.Add(MakeCard("c1", "Original Card", TagSpecificType.Mifare1024, [1, 2, 3, 4]));
        var existingDict = new KeyDictionary
        {
            Id = srcDicts.Dictionaries[0].Id,
            Name = "Shared Dict",
            Keys = [[0x11, 0x22, 0x33, 0x44, 0x55, 0x66]],
        };
        dstDicts.Add(existingDict);

        var plan = await BackupService.PlanImportAsync(bytes, dstCards, dstDicts);
        Assert.Single(plan.CardConflicts);
        Assert.Single(plan.DictionaryConflicts);

        plan.CardConflicts[0].Resolution = BackupConflictResolution.Overwrite;
        plan.DictionaryConflicts[0].Resolution = BackupConflictResolution.KeepBoth;

        var applied = await BackupService.ApplyImportAsync(plan, dstCards, dstDicts);
        Assert.Equal(1, applied.cards);
        Assert.Equal(1, applied.dictionaries);

        Assert.Equal("Updated Card", dstCards.Cards.Single(c => c.Id == "c1").Name);
        Assert.Equal(2, dstDicts.Dictionaries.Count);
        Assert.Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, dstDicts.KnownKeys.PasswordForUid([0x04, 0x05, 0x06, 0x07]));
    }

    [Fact]
    public async Task SyncService_CrashBeforeConfirm_ReplaysLibraryChangesIdempotently()
    {
        var dir = CreateTempDir();
        var fileStore = new FileKeyValueStore(dir);

        long expectedRev;
        await using (var store1 = new LibraryStore(fileStore))
        {
            await store1.OpenAndMigrateAsync();
            var cards = new CardLibrary(store1, ensureReadySync: false);
            var dicts = new DictionaryLibrary(store1, ensureReadySync: false);

            cards.AddFolder("Office");
            cards.Add(MakeCard("c1", "Badge 1", TagSpecificType.Mifare1024, [0x01, 0x02, 0x03, 0x04], "Office"));
            dicts.Add(new KeyDictionary
            {
                Name = "Office Keys",
                Keys = [[0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]],
            });

            var syncState = await store1.GetSyncStateAsync();
            Assert.True(syncState.LibraryRev > 0);
            Assert.Equal(0, syncState.SyncConfirmedRev);
            expectedRev = syncState.LibraryRev;

            // Intentionally crash/close BEFORE calling ConfirmSyncRevisionAsync.
        }

        await using var store2 = new LibraryStore(fileStore);
        await store2.OpenAndMigrateAsync();
        var state2 = await store2.GetSyncStateAsync();
        Assert.Equal(expectedRev, state2.LibraryRev);
        Assert.Equal(0, state2.SyncConfirmedRev);

        var unconfirmed = await store2.GetLibraryChangesSinceAsync(state2.SyncConfirmedRev);
        Assert.Equal(3, unconfirmed.Count);

        var doc1 = new SyncDocument("dev-A");
        var doc2 = new SyncDocument("dev-A");
        var cards2 = new CardLibrary(store2, ensureReadySync: false);
        var dicts2 = new DictionaryLibrary(store2, ensureReadySync: false);
        var cardSync1 = new LibrarySync(new CardLibrarySync(cards2));
        var dictSync1 = new LibrarySync(new DictionaryLibrarySync(dicts2));
        cardSync1.Capture(doc1);
        dictSync1.Capture(doc1);

        var cardSync2 = new LibrarySync(new CardLibrarySync(cards2));
        var dictSync2 = new LibrarySync(new DictionaryLibrarySync(dicts2));
        cardSync2.Capture(doc2);
        dictSync2.Capture(doc2);

        // Confirming advances sync_confirmed_rev and prunes confirmed change journal rows.
        await store2.ConfirmSyncRevisionAsync(state2.LibraryRev, doc1.Vector.ToString());
        var afterConfirm = await store2.GetSyncStateAsync();
        Assert.Equal(expectedRev, afterConfirm.SyncConfirmedRev);
        Assert.Empty(await store2.GetLibraryChangesSinceAsync(afterConfirm.SyncConfirmedRev));

        var replayKv = new MemoryKeyValueStore();
        await using var replayStore = new LibraryStore(replayKv);
        await replayStore.OpenAndMigrateAsync();
        var replayCards = new CardLibrary(replayStore, ensureReadySync: false);
        var replayDicts = new DictionaryLibrary(replayStore, ensureReadySync: false);
        new LibrarySync(new CardLibrarySync(replayCards)).Materialize(doc2);
        new LibrarySync(new DictionaryLibrarySync(replayDicts)).Materialize(doc2);

        Assert.Equal(["Office"], replayCards.Folders);
        Assert.Single(replayCards.Cards);
        Assert.Equal("Badge 1", replayCards.Cards[0].Name);
        Assert.Single(replayDicts.Dictionaries);
        Assert.Equal("Office Keys", replayDicts.Dictionaries[0].Name);
    }

    [Fact]
    public async Task CardsViewModel_DiscardOnSummaryBackedLfCard_RestoresOriginalIdWithoutThrowing()
    {
        var dir = CreateTempDir();
        await using var store = new LibraryStore(new FileKeyValueStore(dir));
        await store.OpenAndMigrateAsync();
        var cards = new CardLibrary(store, ensureReadySync: false);
        var dicts = new DictionaryLibrary(store, ensureReadySync: false);

        cards.Add(MakeCard("lf1", "Office Keyfob", TagSpecificType.Em410x, [0xAA, 0xBB, 0xCC, 0xDD, 0xEE]));

        var vm = new CardsViewModel(new DeviceService([]), cards, dicts);
        if (vm.PendingRefresh is { } refresh) await refresh;

        var row = Assert.Single(vm.Cards);
        Assert.Null(row.LoadedCard);

        vm.Selected = row;
        Assert.NotNull(vm.Form);
        Assert.Equal("AA BB CC DD EE", vm.Form!.Uid);

        vm.Form.Uid = "11 22 33 44 55";
        Assert.True(vm.Form.IsDirty);
        Assert.True(vm.IsCardDirty);

        vm.DiscardCommand.Execute(null);
        Assert.NotNull(vm.Form);
        Assert.Equal("AA BB CC DD EE", vm.Form!.Uid);
        Assert.False(vm.Form.IsDirty);
    }

    [Fact]
    public async Task AddedAtSorting_CardsAndDictionaries_OrdersNewestAndOldestAndPreservesOnEditAndReorder()
    {
        var dir = CreateTempDir();
        await using var store = new LibraryStore(new FileKeyValueStore(dir));
        await store.OpenAndMigrateAsync();
        var cards = new CardLibrary(store, ensureReadySync: false);
        var dicts = new DictionaryLibrary(store, ensureReadySync: false);

        cards.Add(MakeCard("c1", "Bravo", TagSpecificType.Mifare1024, [1, 2, 3, 1]));
        cards.Add(MakeCard("c2", "Alpha", TagSpecificType.Mifare1024, [1, 2, 3, 2]));
        cards.Add(MakeCard("c3", "Charlie", TagSpecificType.Mifare1024, [1, 2, 3, 3]));

        dicts.Add(new KeyDictionary { Id = "d1", Name = "Zulu", Keys = [[1, 2, 3, 4, 5, 1]] });
        dicts.Add(new KeyDictionary { Id = "d2", Name = "Alpha", Keys = [[1, 2, 3, 4, 5, 2]] });
        dicts.Add(new KeyDictionary { Id = "d3", Name = "Mike", Keys = [[1, 2, 3, 4, 5, 3]] });

        var cardsVm = new CardsViewModel(new DeviceService([]), cards, dicts);
        await cardsVm.PendingRefresh;
        cardsVm.Sort = CardSort.AddedDesc;
        await cardsVm.PendingRefresh;
        Assert.Equal(["c3", "c2", "c1"], cardsVm.Cards.Select(c => c.Id));

        cardsVm.Sort = CardSort.AddedAsc;
        await cardsVm.PendingRefresh;
        Assert.Equal(["c1", "c2", "c3"], cardsVm.Cards.Select(c => c.Id));

        // Manual reorder and updating a card must not alter added_at order.
        await cards.ReorderAsync(["c2", "c3", "c1"]);
        var c1 = cards.Cards.Single(c => c.Id == "c1");
        c1.Name = "Updated Bravo";
        await cards.UpdateAsync(c1);

        cardsVm.Sort = CardSort.AddedDesc;
        await cardsVm.PendingRefresh;
        Assert.Equal(["c3", "c2", "c1"], cardsVm.Cards.Select(c => c.Id));

        var dictsVm = new DictionariesViewModel(dicts, cards);
        await dictsVm.PendingRefresh;
        dictsVm.Sort = DictionarySort.AddedDesc;
        await dictsVm.PendingRefresh;
        Assert.Equal(["d3", "d2", "d1"], dictsVm.Dictionaries.Select(d => d.Id));

        dictsVm.Sort = DictionarySort.AddedAsc;
        await dictsVm.PendingRefresh;
        Assert.Equal(["d1", "d2", "d3"], dictsVm.Dictionaries.Select(d => d.Id));

        // Manual reorder, updating, and appending keys must not alter added_at order.
        await dicts.ReorderAsync(["d2", "d3", "d1"]);
        var d1 = dicts.Dictionaries.Single(d => d.Id == "d1");
        d1.Name = "Updated Zulu";
        await dicts.UpdateAsync(d1);
        await dicts.AppendKeysAsync("d1", [[0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF]]);

        dictsVm.Sort = DictionarySort.AddedDesc;
        await dictsVm.PendingRefresh;
        Assert.Equal(["d3", "d2", "d1"], dictsVm.Dictionaries.Select(d => d.Id));
    }

    [Fact]
    public async Task VersionTwoUpgradeAddsAddedAtFromRowOrderAndPreservesSyncRevision()
    {
        var kv = new MemoryKeyValueStore();
        var firstId = Guid.NewGuid().ToString();
        var secondId = Guid.NewGuid().ToString();
        var thirdId = Guid.NewGuid().ToString();
        long revision;
        await using (var seed = new LibraryStore(kv))
        {
            await seed.OpenAndMigrateAsync();
            await seed.AddCardsAsync([
                MakeCard(firstId, "First", TagSpecificType.Mifare1024, [1, 2, 3, 1]),
                MakeCard(secondId, "Second", TagSpecificType.Mifare1024, [1, 2, 3, 2]),
            ]);
            await seed.AddDictionariesAsync([
                new KeyDictionary { Id = "d1", Name = "First Dict", Keys = [[1, 2, 3, 4, 5, 1]] },
                new KeyDictionary { Id = "d2", Name = "Second Dict", Keys = [[1, 2, 3, 4, 5, 2]] },
            ]);
            revision = (await seed.GetSyncStateAsync()).LibraryRev;
        }

        var conn = new NativeSqliteConnectionFactory().Create(kv);
        await conn.OpenAsync("en-US");
        await conn.ExecuteBatchAsync([
            new("DROP INDEX ix_cards_added_at;"),
            new("ALTER TABLE cards DROP COLUMN added_at;"),
            new("DROP INDEX ix_dictionaries_added_at;"),
            new("ALTER TABLE dictionaries DROP COLUMN added_at;"),
            new("UPDATE library_metadata SET value = '2' WHERE key = 'schema_version';"),
        ]);

        await using var upgraded = new LibraryStore(kv, conn);
        await upgraded.OpenAndMigrateAsync();
        Assert.True(upgraded.IsReady, upgraded.ErrorMessage);
        Assert.Equal(revision, (await upgraded.GetSyncStateAsync()).LibraryRev);

        var cardsOldest = await upgraded.QueryCardsPageAsync(new CardQuery(Sort: CardSortOrder.AddedAsc), 0, 10);
        Assert.Equal([firstId, secondId], cardsOldest.Items.Select(c => c.Id));

        var dictsOldest = await upgraded.QueryDictionariesPageAsync(new DictionaryQuery(Sort: DictionarySortOrder.AddedAsc), 0, 10);
        Assert.Equal(["d1", "d2"], dictsOldest.Items.Select(d => d.Id));

        await upgraded.AddCardsAsync([MakeCard(thirdId, "Third", TagSpecificType.Mifare1024, [1, 2, 3, 3])]);
        await upgraded.AddDictionariesAsync([new KeyDictionary { Id = "d3", Name = "Third Dict", Keys = [[1, 2, 3, 4, 5, 3]] }]);

        var cardsNewest = await upgraded.QueryCardsPageAsync(new CardQuery(Sort: CardSortOrder.AddedDesc), 0, 10);
        Assert.Equal([thirdId, secondId, firstId], cardsNewest.Items.Select(c => c.Id));

        var dictsNewest = await upgraded.QueryDictionariesPageAsync(new DictionaryQuery(Sort: DictionarySortOrder.AddedDesc), 0, 10);
        Assert.Equal(["d3", "d2", "d1"], dictsNewest.Items.Select(d => d.Id));
    }

    [Fact]
    public async Task VersionThreeUpgradeBackfillsCardGuidsAndSyncsReplacedIds()
    {
        var kv = new MemoryKeyValueStore();
        var original = new[]
        {
            MakeCard("old-card", "Legacy", TagSpecificType.Mifare1024, [1, 2, 3, 4], "Work"),
            MakeCard(string.Empty, "Empty ID", TagSpecificType.Em410x, [1, 2, 3, 4, 5]),
            MakeCard(Guid.Empty.ToString(), "Zero GUID", TagSpecificType.Em410x, [1, 2, 3, 4, 6]),
            MakeCard(Guid.NewGuid().ToString(), "Valid GUID", TagSpecificType.Mifare1024, [1, 2, 3, 7]),
        };
        var doc = new SyncDocument("device-A");
        await using (var seed = new LibraryStore(kv))
        {
            await seed.OpenAndMigrateAsync();
            await seed.AddCardsAsync(original);
            var library = new CardLibrary(seed, ensureReadySync: false);
            new LibrarySync(new CardLibrarySync(library)).Capture(doc);
            var (revision, _, _) = await seed.GetSyncStateAsync();
            await seed.ConfirmSyncRevisionAsync(revision, SyncDocument.VectorJson(doc.Vector).ToJsonString());
        }

        var conn = new NativeSqliteConnectionFactory().Create(kv);
        await conn.OpenAsync("en-US");
        await conn.ExecuteBatchAsync([
            new("UPDATE library_metadata SET value = '3' WHERE key = 'schema_version';"),
            new("UPDATE card_payloads SET payload_json = json_remove(payload_json, '$.id') WHERE card_id = @id;",
                [SqliteParam.Text("@id", original[3].Id)]),
        ]);

        string[] migratedIds;
        long migratedRevision;
        await using (var upgraded = new LibraryStore(kv, conn))
        {
            await upgraded.OpenAndMigrateAsync();
            Assert.True(upgraded.IsReady, upgraded.ErrorMessage);
            var cards = await upgraded.GetAllCardsAsync();
            migratedIds = cards.Select(c => c.Id).ToArray();
            Assert.Equal(original.Length, migratedIds.Distinct().Count());
            Assert.All(migratedIds, id => Assert.True(Guid.TryParse(id, out var guid) && guid != Guid.Empty));
            Assert.Equal(original[3].Id, cards[3].Id);
            Assert.Equal(original.Select(c => c.Name), cards.Select(c => c.Name));
            Assert.Equal(original.Select(c => c.Folder), cards.Select(c => c.Folder));
            Assert.Equal(original.Select(c => c.ContentHash()), cards.Select(c => c.ContentHash()));
            Assert.Equal(migratedIds, (await upgraded.GetAllCardSummariesAsync()).Select(c => c.Id));
            Assert.Empty(await conn.QueryAsync("PRAGMA foreign_key_check;"));

            var library = new CardLibrary(upgraded, ensureReadySync: false);
            var match = await library.FindSlotMatchByIdAsync(Guid.Parse(cards[0].Id), original[0]);
            Assert.Equal(cards[0].Id, match.Card?.Id);
            var sync = new LibrarySync(new CardLibrarySync(library));
            await sync.CaptureAsync(doc, CaptureMode.Startup, action => action(doc));
            Assert.Equal(migratedIds.Order(), doc.View(EntityTypes.Card).Select(c => c.Id).Order());
            (migratedRevision, _, _) = await upgraded.GetSyncStateAsync();
        }

        await using var reopened = new LibraryStore(kv);
        await reopened.OpenAndMigrateAsync();
        Assert.True(reopened.IsReady, reopened.ErrorMessage);
        Assert.Equal(migratedIds, (await reopened.GetAllCardsAsync()).Select(c => c.Id));
        Assert.Equal(migratedRevision, (await reopened.GetSyncStateAsync()).LibraryRev);
    }

    [Fact]
    public async Task SyncReplacePreservesAddedAtForExistingCardsAndDictionaries()
    {
        var kv = new MemoryKeyValueStore();
        await using var store = new LibraryStore(kv);
        await store.OpenAndMigrateAsync();

        var c1 = MakeCard("c1", "Card 1", TagSpecificType.Mifare1024, [1, 2, 3, 1]);
        var c2 = MakeCard("c2", "Card 2", TagSpecificType.Mifare1024, [1, 2, 3, 2]);
        await store.AddCardsAsync([c1, c2]);

        var d1 = new KeyDictionary { Id = "d1", Name = "Dict 1", Keys = [[1, 2, 3, 4, 5, 1]] };
        var d2 = new KeyDictionary { Id = "d2", Name = "Dict 2", Keys = [[1, 2, 3, 4, 5, 2]] };
        await store.AddDictionariesAsync([d1, d2]);

        var c1Modified = c1.Clone();
        c1Modified.Id = c1.Id;
        c1Modified.Name = "Card 1 Synced";
        var c3 = MakeCard("c3", "Card 3", TagSpecificType.Mifare1024, [1, 2, 3, 3]);
        await store.ReplaceCardsFromSyncAsync([c2, c1Modified, c3], []);

        var d1Modified = d1.Clone();
        d1Modified.Id = d1.Id;
        d1Modified.Name = "Dict 1 Synced";
        var d3 = new KeyDictionary { Id = "d3", Name = "Dict 3", Keys = [[1, 2, 3, 4, 5, 3]] };
        await store.ReplaceDictionariesFromSyncAsync([d2, d1Modified, d3], []);

        var cardsOldest = await store.QueryCardsPageAsync(new CardQuery(Sort: CardSortOrder.AddedAsc), 0, 10);
        Assert.Equal(["c1", "c2", "c3"], cardsOldest.Items.Select(c => c.Id));

        var dictsOldest = await store.QueryDictionariesPageAsync(new DictionaryQuery(Sort: DictionarySortOrder.AddedAsc), 0, 10);
        Assert.Equal(["d1", "d2", "d3"], dictsOldest.Items.Select(d => d.Id));
    }
}
