using System.Collections.Generic;

namespace ChameLab.Services.Sqlite;

internal static class LibraryDatabaseSchema
{
    public const int CurrentSchemaVersion = 4;

    public const string MigrationStateKey = "migration_state";
    public const string SchemaVersionKey = "schema_version";
    public const string MigrationErrorKey = "migration_error";
    public const string MigrationCountsKey = "migration_source_counts";
    public const string LibraryRevisionKey = "library_revision";
    public const string SyncConfirmedRevKey = "sync_confirmed_rev";
    public const string SyncMaterializedVectorKey = "sync_materialized_vector";
    public const string KnownCardKeysBackfillKey = "known_card_keys_backfilled";

    public const string StateNone = "none";
    public const string StateStaging = "staging";
    public const string StateReady = "ready";
    public const string StateError = "error";

    public static IReadOnlyList<SqliteStatement> CreateMetadataAndMainSchemaStatements(string prefix = "")
    {
        var folders = prefix + "library_folders";
        var cards = prefix + "cards";
        var payloads = prefix + "card_payloads";
        var dicts = prefix + "dictionaries";
        var dictKeys = prefix + "dictionary_keys";
        var dictLengths = prefix + "dictionary_key_lengths";
        var dictPairs = prefix + "dictionary_hex_pairs";
        var knownCards = prefix + "known_cards";
        var knownKeys = prefix + "known_mifare_keys";
        var knownPositions = prefix + "known_mifare_positions";
        var knownPasswords = prefix + "known_passwords";

        var list = new List<SqliteStatement>();
        if (prefix.Length == 0)
        {
            list.Add(new SqliteStatement("""
                CREATE TABLE IF NOT EXISTS library_metadata (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                """));
            list.Add(new SqliteStatement("""
                CREATE TABLE IF NOT EXISTS library_changes (
                    rev INTEGER PRIMARY KEY AUTOINCREMENT,
                    section INTEGER NOT NULL CHECK (section IN (0, 1, 2, 3)),
                    entity_id TEXT NOT NULL,
                    change_kind INTEGER NOT NULL CHECK (change_kind IN (0, 1, 2, 3)),
                    source INTEGER NOT NULL DEFAULT 0 CHECK (source IN (0, 1)),
                    detail TEXT NULL
                );
                """));
            list.Add(new SqliteStatement(
                "CREATE INDEX IF NOT EXISTS ix_library_changes_rev ON library_changes(rev);"));
        }

        list.Add(new SqliteStatement($"""
            CREATE TABLE IF NOT EXISTS {folders} (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                section INTEGER NOT NULL CHECK (section IN (0, 1)),
                parent_id INTEGER NULL REFERENCES {folders}(id) ON DELETE CASCADE,
                name TEXT NOT NULL CHECK (length(name) > 0 AND length(name) <= 64),
                name_fold TEXT NOT NULL,
                path TEXT NOT NULL,
                path_fold TEXT NOT NULL
            );
            """));

        list.Add(new SqliteStatement($"""
            CREATE TABLE IF NOT EXISTS {cards} (
                id TEXT PRIMARY KEY,
                folder_id INTEGER NULL REFERENCES {folders}(id) ON DELETE SET NULL,
                folder_path TEXT NOT NULL DEFAULT '',
                position INTEGER NOT NULL,
                name TEXT NOT NULL,
                name_fold TEXT NOT NULL,
                color TEXT NOT NULL,
                uid BLOB NOT NULL,
                uid_hex TEXT NOT NULL,
                tag INTEGER NOT NULL,
                slot_tag INTEGER NOT NULL,
                sense INTEGER NOT NULL CHECK (sense IN (0, 1, 2)),
                has_data INTEGER NOT NULL CHECK (has_data IN (0, 1)),
                content_hash TEXT NOT NULL,
                identity_keys_hash TEXT NULL,
                added_at INTEGER NOT NULL DEFAULT 0
            );
            """));

        list.Add(new SqliteStatement($"""
            CREATE TABLE IF NOT EXISTS {payloads} (
                card_id TEXT PRIMARY KEY REFERENCES {cards}(id) ON DELETE CASCADE,
                payload_json TEXT NOT NULL
            );
            """));

        list.Add(new SqliteStatement($"""
            CREATE TABLE IF NOT EXISTS {dicts} (
                id TEXT PRIMARY KEY,
                folder_id INTEGER NULL REFERENCES {folders}(id) ON DELETE SET NULL,
                folder_path TEXT NOT NULL DEFAULT '',
                position INTEGER NOT NULL,
                name TEXT NOT NULL,
                name_fold TEXT NOT NULL,
                color TEXT NOT NULL,
                empty_key_length INTEGER NOT NULL CHECK (empty_key_length BETWEEN 4 AND 16),
                key_count INTEGER NOT NULL CHECK (key_count >= 0),
                key_length INTEGER NOT NULL CHECK (key_length BETWEEN 4 AND 16),
                added_at INTEGER NOT NULL DEFAULT 0
            );
            """));

        list.Add(new SqliteStatement($"""
            CREATE TABLE IF NOT EXISTS {dictKeys} (
                dictionary_id TEXT NOT NULL REFERENCES {dicts}(id) ON DELETE CASCADE,
                position INTEGER NOT NULL,
                key BLOB NOT NULL CHECK (length(key) BETWEEN 4 AND 16),
                key_length INTEGER NOT NULL CHECK (key_length BETWEEN 4 AND 16),
                PRIMARY KEY (dictionary_id, position)
            );
            """));

        list.Add(new SqliteStatement($"""
            CREATE TABLE IF NOT EXISTS {dictLengths} (
                dictionary_id TEXT NOT NULL REFERENCES {dicts}(id) ON DELETE CASCADE,
                key_length INTEGER NOT NULL CHECK (key_length BETWEEN 4 AND 16),
                count INTEGER NOT NULL CHECK (count > 0),
                PRIMARY KEY (dictionary_id, key_length)
            );
            """));

        list.Add(new SqliteStatement($"""
            CREATE TABLE IF NOT EXISTS {dictPairs} (
                pair INTEGER NOT NULL CHECK (pair BETWEEN 0 AND 255),
                dictionary_id TEXT NOT NULL REFERENCES {dicts}(id) ON DELETE CASCADE,
                PRIMARY KEY (pair, dictionary_id)
            );
            """));

        list.Add(new SqliteStatement($"""
            CREATE TABLE IF NOT EXISTS {knownCards} (
                family INTEGER NOT NULL CHECK (family IN (0, 1, 2)),
                uid BLOB NOT NULL CHECK (length(uid) > 0),
                uid_hex TEXT NOT NULL,
                tag INTEGER NULL,
                PRIMARY KEY (family, uid)
            );
            """));

        list.Add(new SqliteStatement($"""
            CREATE TABLE IF NOT EXISTS {knownKeys} (
                family INTEGER NOT NULL CHECK (family = 0),
                uid BLOB NOT NULL,
                key BLOB NOT NULL CHECK (length(key) = 6),
                position INTEGER NOT NULL,
                PRIMARY KEY (family, uid, key),
                FOREIGN KEY (family, uid) REFERENCES {knownCards}(family, uid) ON DELETE CASCADE
            );
            """));

        list.Add(new SqliteStatement($"""
            CREATE TABLE IF NOT EXISTS {knownPositions} (
                family INTEGER NOT NULL CHECK (family = 0),
                uid BLOB NOT NULL,
                sector INTEGER NOT NULL CHECK (sector BETWEEN 0 AND 39),
                key_type INTEGER NOT NULL CHECK (key_type IN (0, 1)),
                key BLOB NOT NULL CHECK (length(key) = 6),
                PRIMARY KEY (family, uid, sector, key_type),
                FOREIGN KEY (family, uid, key) REFERENCES {knownKeys}(family, uid, key) ON DELETE CASCADE
            );
            """));

        list.Add(new SqliteStatement($"""
            CREATE TABLE IF NOT EXISTS {knownPasswords} (
                family INTEGER NOT NULL CHECK (family IN (1, 2)),
                uid BLOB NOT NULL,
                password BLOB NOT NULL CHECK (length(password) = 4),
                PRIMARY KEY (family, uid),
                FOREIGN KEY (family, uid) REFERENCES {knownCards}(family, uid) ON DELETE CASCADE
            );
            """));

        if (prefix.Length == 0)
            list.AddRange(CreateMainIndexesStatements());

        return list;
    }

    public static IReadOnlyList<SqliteStatement> CreateMainIndexesStatements() =>
    [
        new("CREATE UNIQUE INDEX IF NOT EXISTS ix_library_folders_sibling ON library_folders(section, COALESCE(parent_id, 0), name_fold);"),
        new("CREATE UNIQUE INDEX IF NOT EXISTS ix_library_folders_path ON library_folders(section, path_fold);"),
        new("CREATE INDEX IF NOT EXISTS ix_library_folders_parent ON library_folders(section, parent_id);"),
        new("CREATE INDEX IF NOT EXISTS ix_cards_folder_pos ON cards(folder_path, position, id);"),
        new("CREATE INDEX IF NOT EXISTS ix_cards_pos ON cards(position, id);"),
        new("CREATE INDEX IF NOT EXISTS ix_cards_sense_tag ON cards(sense, tag, position);"),
        new("CREATE INDEX IF NOT EXISTS ix_cards_uid ON cards(uid);"),
        new("CREATE INDEX IF NOT EXISTS ix_cards_uid_hex ON cards(uid_hex);"),
        new("CREATE INDEX IF NOT EXISTS ix_cards_content_hash ON cards(content_hash, position, id);"),
        new("CREATE INDEX IF NOT EXISTS ix_cards_identity_keys_hash ON cards(identity_keys_hash, position, id);"),
        new("CREATE INDEX IF NOT EXISTS ix_cards_slot_uid ON cards(slot_tag, uid, position, id);"),
        new("CREATE INDEX IF NOT EXISTS ix_cards_name_fold ON cards(name_fold);"),
        new("CREATE INDEX IF NOT EXISTS ix_cards_added_at ON cards(folder_path, added_at, id);"),
        new("CREATE INDEX IF NOT EXISTS ix_dictionaries_folder_pos ON dictionaries(folder_path, position, id);"),
        new("CREATE INDEX IF NOT EXISTS ix_dictionaries_pos ON dictionaries(position, id);"),
        new("CREATE INDEX IF NOT EXISTS ix_dictionaries_name_fold ON dictionaries(name_fold);"),
        new("CREATE INDEX IF NOT EXISTS ix_dictionaries_key_count ON dictionaries(key_count, id);"),
        new("CREATE INDEX IF NOT EXISTS ix_dictionaries_added_at ON dictionaries(folder_path, added_at, id);"),
        new("CREATE INDEX IF NOT EXISTS ix_dict_keys_len ON dictionary_keys(dictionary_id, key_length, position);"),
        new("CREATE INDEX IF NOT EXISTS ix_dict_keys_val ON dictionary_keys(dictionary_id, key);"),
        new("CREATE INDEX IF NOT EXISTS ix_dict_key_lengths_len ON dictionary_key_lengths(key_length, dictionary_id);"),
        new("CREATE INDEX IF NOT EXISTS ix_dict_hex_pairs_dict ON dictionary_hex_pairs(dictionary_id);"),
        new("CREATE INDEX IF NOT EXISTS ix_known_cards_uid_hex ON known_cards(uid_hex);"),
        new("CREATE INDEX IF NOT EXISTS ix_known_mifare_keys_order ON known_mifare_keys(family, uid, position);"),
    ];

    public static IReadOnlyList<SqliteStatement> DropStagingStatements() =>
    [
        new("DROP TABLE IF EXISTS stg_known_passwords;"),
        new("DROP TABLE IF EXISTS stg_known_mifare_positions;"),
        new("DROP TABLE IF EXISTS stg_known_mifare_keys;"),
        new("DROP TABLE IF EXISTS stg_known_cards;"),
        new("DROP TABLE IF EXISTS stg_dictionary_hex_pairs;"),
        new("DROP TABLE IF EXISTS stg_dictionary_key_lengths;"),
        new("DROP TABLE IF EXISTS stg_dictionary_keys;"),
        new("DROP TABLE IF EXISTS stg_dictionaries;"),
        new("DROP TABLE IF EXISTS stg_card_payloads;"),
        new("DROP TABLE IF EXISTS stg_cards;"),
        new("DROP TABLE IF EXISTS stg_library_folders;"),
    ];

    public static IReadOnlyList<SqliteStatement> DropMainTablesStatements() =>
    [
        new("DROP TABLE IF EXISTS known_passwords;"),
        new("DROP TABLE IF EXISTS known_mifare_positions;"),
        new("DROP TABLE IF EXISTS known_mifare_keys;"),
        new("DROP TABLE IF EXISTS known_cards;"),
        new("DROP TABLE IF EXISTS dictionary_hex_pairs;"),
        new("DROP TABLE IF EXISTS dictionary_key_lengths;"),
        new("DROP TABLE IF EXISTS dictionary_keys;"),
        new("DROP TABLE IF EXISTS dictionaries;"),
        new("DROP TABLE IF EXISTS card_payloads;"),
        new("DROP TABLE IF EXISTS cards;"),
        new("DROP TABLE IF EXISTS library_folders;"),
    ];

    public static IReadOnlyList<SqliteStatement> RenameStagingToMainStatements() =>
    [
        new("ALTER TABLE stg_library_folders RENAME TO library_folders;"),
        new("ALTER TABLE stg_cards RENAME TO cards;"),
        new("ALTER TABLE stg_card_payloads RENAME TO card_payloads;"),
        new("ALTER TABLE stg_dictionaries RENAME TO dictionaries;"),
        new("ALTER TABLE stg_dictionary_keys RENAME TO dictionary_keys;"),
        new("ALTER TABLE stg_dictionary_key_lengths RENAME TO dictionary_key_lengths;"),
        new("ALTER TABLE stg_dictionary_hex_pairs RENAME TO dictionary_hex_pairs;"),
        new("ALTER TABLE stg_known_cards RENAME TO known_cards;"),
        new("ALTER TABLE stg_known_mifare_keys RENAME TO known_mifare_keys;"),
        new("ALTER TABLE stg_known_mifare_positions RENAME TO known_mifare_positions;"),
        new("ALTER TABLE stg_known_passwords RENAME TO known_passwords;"),
    ];
}
