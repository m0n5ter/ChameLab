import sqlite3InitModule from "./sqlite-wasm/index.mjs";

const textDecoder = new TextDecoder("utf-8");
const textEncoder = new TextEncoder();

let sqlite3 = null;
let poolUtil = null;
let db = null;
let currentLocale = "en";
let textCollator = makeCollator("en");

function makeCollator(locale) {
    try {
        return new Intl.Collator(locale || undefined, { sensitivity: "accent" });
    } catch {
        return new Intl.Collator(undefined, { sensitivity: "accent" });
    }
}

function isAsciiDigit(chCode) {
    return chCode >= 48 && chCode <= 57;
}

function runEnd(s, start, digits) {
    let k = start + 1;
    while (k < s.length && isAsciiDigit(s.charCodeAt(k)) === digits) k++;
    return k;
}

function compareNumbers(a, b) {
    let ia = 0, ib = 0;
    while (ia < a.length && a.charCodeAt(ia) === 48) ia++;
    while (ib < b.length && b.charCodeAt(ib) === 48) ib++;
    const taLen = a.length - ia;
    const tbLen = b.length - ib;
    if (taLen !== tbLen) return taLen < tbLen ? -1 : 1;
    for (let k = 0; k < taLen; k++) {
        const ca = a.charCodeAt(ia + k);
        const cb = b.charCodeAt(ib + k);
        if (ca !== cb) return ca < cb ? -1 : 1;
    }
    if (a.length !== b.length) return a.length < b.length ? -1 : 1;
    return 0;
}

function naturalCompare(x, y) {
    if (x === y) return 0;
    let i = 0, j = 0;
    while (i < x.length && j < y.length) {
        const xDigit = isAsciiDigit(x.charCodeAt(i));
        const yDigit = isAsciiDigit(y.charCodeAt(j));
        const iEnd = runEnd(x, i, xDigit);
        const jEnd = runEnd(y, j, yDigit);
        const a = x.slice(i, iEnd);
        const b = y.slice(j, jEnd);
        const c = (xDigit && yDigit) ? compareNumbers(a, b) : textCollator.compare(a, b);
        if (c !== 0) return c < 0 ? -1 : 1;
        i = iEnd;
        j = jEnd;
    }
    if (i < x.length) return 1;
    if (j < y.length) return -1;
    const tie = textCollator.compare(x, y);
    if (tie !== 0) return tie < 0 ? -1 : 1;
    return x < y ? -1 : x > y ? 1 : 0;
}

function readWasmUtf8(ptr, len) {
    if (!ptr || len <= 0) return "";
    const heap = sqlite3.wasm.heap8u();
    return textDecoder.decode(heap.subarray(ptr, ptr + len));
}

function registerCollation() {
    if (!sqlite3 || !db) return;
    const rc = sqlite3.capi.sqlite3_create_collation_v2(
        db.pointer,
        "CHAMELAB_NAT",
        sqlite3.capi.SQLITE_UTF8,
        0,
        (_pArg, len1, ptr1, len2, ptr2) => {
            const s1 = readWasmUtf8(ptr1, len1);
            const s2 = readWasmUtf8(ptr2, len2);
            return naturalCompare(s1, s2);
        },
        0
    );
    if (rc !== 0) {
        throw new Error(`sqlite3_create_collation_v2 failed with code ${rc}`);
    }
}

function classifyError(err) {
    const name = err?.name || "";
    const msg = String(err?.message || err || "");
    const lower = msg.toLowerCase();
    if (
        name === "NoModificationAllowedError" ||
        lower.includes("nomodificationallowed") ||
        lower.includes("access handle") ||
        lower.includes("already open") ||
        lower.includes("locked")
    ) {
        return { code: "LOCKED_BY_OTHER_TAB", message: msg };
    }
    if (
        name === "QuotaExceededError" ||
        lower.includes("quota") ||
        lower.includes("sqlite_full") ||
        lower.includes("database or disk is full")
    ) {
        return { code: "QUOTA_EXCEEDED", message: msg };
    }
    if (
        name === "NotSupportedError" ||
        name === "SecurityError" ||
        lower.includes("getdirectory") ||
        lower.includes("opfs") ||
        lower.includes("createSyncAccessHandle".toLowerCase()) ||
        lower.includes("not supported")
    ) {
        return { code: "STORAGE_UNAVAILABLE", message: msg };
    }
    if (lower.includes("sqlite_corrupt") || lower.includes("sqlite_notadb") || lower.includes("malformed")) {
        return { code: "CORRUPT_DATABASE", message: msg };
    }
    return { code: "DATABASE_ERROR", message: msg };
}

async function handleOpen({ dbName, locale }) {
    currentLocale = locale || "en";
    textCollator = makeCollator(currentLocale);

    if (db) return;

    if (!globalThis.navigator?.storage?.getDirectory) {
        const err = new Error("OPFS storage is unavailable in this browser context.");
        err.name = "NotSupportedError";
        throw err;
    }

    if (!sqlite3) {
        sqlite3 = await sqlite3InitModule({
            print: () => {},
            printErr: () => {},
        });
    }

    if (!poolUtil) {
        // preserveOnInitFailure + forceReinitIfPreviouslyFailed ensure failed lock checks
        // never delete OPFS data and allow user-triggered RetryAsync() to re-acquire SAH handles.
        poolUtil = await sqlite3.installOpfsSAHPoolVfs({
            name: "opfs-sahpool",
            directory: "/chamelab-sqlite",
            clearOnInit: false,
            preserveOnInitFailure: true,
            forceReinitIfPreviouslyFailed: true,
            initialCapacity: 6,
            verbosity: 0,
        });
    } else if (poolUtil.isPaused()) {
        await poolUtil.unpauseVfs();
    }

    const filename = "/" + (dbName || "library.sqlite3").replace(/^\/+/, "");
    db = new poolUtil.OpfsSAHPoolDb(filename);
    registerCollation();
    db.exec("PRAGMA foreign_keys = ON; PRAGMA temp_store = MEMORY;");
}

function decodeParams(packed) {
    if (!packed || packed.length === 0) return undefined;
    const view = new DataView(packed.buffer, packed.byteOffset, packed.byteLength);
    let offset = 0;
    const count = view.getInt32(offset, true);
    offset += 4;
    if (count === 0) return undefined;
    const bind = Object.create(null);
    for (let i = 0; i < count; i++) {
        const nameLen = view.getInt32(offset, true);
        offset += 4;
        const name = textDecoder.decode(packed.subarray(offset, offset + nameLen));
        offset += nameLen;
        const kind = packed[offset++];
        if (kind === 0) {
            bind[name] = null;
        } else if (kind === 1) {
            const val = view.getBigInt64(offset, true);
            offset += 8;
            bind[name] = (val >= -9007199254740991n && val <= 9007199254740991n) ? Number(val) : val;
        } else if (kind === 2) {
            bind[name] = view.getFloat64(offset, true);
            offset += 8;
        } else if (kind === 3) {
            const strLen = view.getInt32(offset, true);
            offset += 4;
            bind[name] = textDecoder.decode(packed.subarray(offset, offset + strLen));
            offset += strLen;
        } else if (kind === 4) {
            const blobLen = view.getInt32(offset, true);
            offset += 4;
            bind[name] = packed.slice(offset, offset + blobLen);
            offset += blobLen;
        }
    }
    return bind;
}

function bindParameters(stmt, parameters) {
    if (!parameters) return;
    // Shared queries may pass parameters used only by a companion count/page query.
    // Match Microsoft.Data.Sqlite by ignoring names absent from this statement.
    for (const name of Object.keys(parameters)) {
        const index = stmt.getParamIndex(name);
        if (index) stmt.bind(index, parameters[name]);
    }
}

function encodeRows(stmt) {
    const colCount = stmt.columnCount;
    const cells = [];
    let rowCount = 0;
    let totalBytes = 8; // rowCount + colCount

    while (stmt.step()) {
        rowCount++;
        for (let c = 0; c < colCount; c++) {
            const v = stmt.get(c);
            if (v === null || v === undefined) {
                cells.push(0, null);
                totalBytes += 1;
            } else if (typeof v === "bigint") {
                cells.push(1, v);
                totalBytes += 9;
            } else if (typeof v === "number") {
                if (Number.isInteger(v)) {
                    cells.push(1, BigInt(v));
                    totalBytes += 9;
                } else {
                    cells.push(2, v);
                    totalBytes += 9;
                }
            } else if (typeof v === "string") {
                const utf8 = textEncoder.encode(v);
                cells.push(3, utf8);
                totalBytes += 5 + utf8.byteLength;
            } else if (v instanceof Uint8Array) {
                cells.push(4, v);
                totalBytes += 5 + v.byteLength;
            } else {
                const utf8 = textEncoder.encode(String(v));
                cells.push(3, utf8);
                totalBytes += 5 + utf8.byteLength;
            }
        }
    }

    const out = new Uint8Array(totalBytes);
    const view = new DataView(out.buffer);
    let offset = 0;
    view.setInt32(offset, rowCount, true); offset += 4;
    view.setInt32(offset, colCount, true); offset += 4;
    for (let i = 0; i < cells.length; i += 2) {
        const kind = cells[i];
        const val = cells[i + 1];
        out[offset++] = kind;
        if (kind === 1) {
            view.setBigInt64(offset, val, true);
            offset += 8;
        } else if (kind === 2) {
            view.setFloat64(offset, val, true);
            offset += 8;
        } else if (kind === 3 || kind === 4) {
            view.setInt32(offset, val.byteLength, true);
            offset += 4;
            out.set(val, offset);
            offset += val.byteLength;
        }
    }
    return out;
}

function handleQuery({ sql, packedParams }) {
    const bind = decodeParams(packedParams);
    const stmt = db.prepare(sql);
    try {
        bindParameters(stmt, bind);
        return encodeRows(stmt);
    } finally {
        stmt.finalize();
    }
}

function handleExecute({ sql, packedParams }) {
    const bind = decodeParams(packedParams);
    const stmt = db.prepare(sql);
    try {
        bindParameters(stmt, bind);
        while (stmt.step()) {}
        return db.changes();
    } finally {
        stmt.finalize();
    }
}

function handleExecuteBatch({ statements, packedParamsList, transactional }) {
    const run = () => {
        for (let i = 0; i < statements.length; i++) {
            const stmt = db.prepare(statements[i]);
            try {
                const bind = packedParamsList[i] ? decodeParams(packedParamsList[i]) : undefined;
                bindParameters(stmt, bind);
                while (stmt.step()) {}
            } finally {
                stmt.finalize();
            }
        }
    };
    if (transactional) db.transaction(run);
    else run();
}

function handleBulkInsertCards({ cardsTable, payloadsTable, packed }) {
    const view = new DataView(packed.buffer, packed.byteOffset, packed.byteLength);
    let offset = 0;
    const count = view.getInt32(offset, true); offset += 4;
    const readStr = () => {
        const len = view.getInt32(offset, true); offset += 4;
        const s = textDecoder.decode(packed.subarray(offset, offset + len)); offset += len;
        return s;
    };
    const readBlob = () => {
        const len = view.getInt32(offset, true); offset += 4;
        const b = packed.slice(offset, offset + len); offset += len;
        return b;
    };

    db.transaction(() => {
        const cardStmt = db.prepare(
            `INSERT INTO ${cardsTable} (id, folder_id, folder_path, position, name, name_fold, color, uid, uid_hex, tag, slot_tag, sense, has_data, content_hash, identity_keys_hash, added_at) ` +
            `VALUES (@id, @fid, @fpath, @pos, @name, @nfold, @color, @uid, @uhex, @tag, @stag, @sense, @hdata, @hash, @khash, @added_at);`
        );
        const payloadStmt = db.prepare(
            `INSERT INTO ${payloadsTable} (card_id, payload_json) VALUES (@id, @json);`
        );
        try {
            for (let i = 0; i < count; i++) {
                const id = readStr();
                const hasFid = packed[offset++];
                const fid = hasFid ? Number(view.getBigInt64(offset, true)) : null;
                if (hasFid) offset += 8;
                const fpath = readStr();
                const pos = view.getInt32(offset, true); offset += 4;
                const name = readStr();
                const nfold = readStr();
                const color = readStr();
                const uid = readBlob();
                const uhex = readStr();
                const tag = view.getInt32(offset, true); offset += 4;
                const stag = view.getInt32(offset, true); offset += 4;
                const sense = view.getInt32(offset, true); offset += 4;
                const hdata = view.getInt32(offset, true); offset += 4;
                const hash = readStr();
                const keysHash = readStr();
                const addedAtRaw = view.getBigInt64(offset, true); offset += 8;
                const addedAt = (addedAtRaw >= -9007199254740991n && addedAtRaw <= 9007199254740991n)
                    ? Number(addedAtRaw)
                    : addedAtRaw;
                const payloadJson = readStr();

                cardStmt.bind({
                    "@id": id,
                    "@fid": fid,
                    "@fpath": fpath,
                    "@pos": pos,
                    "@name": name,
                    "@nfold": nfold,
                    "@color": color,
                    "@uid": uid,
                    "@uhex": uhex,
                    "@tag": tag,
                    "@stag": stag,
                    "@sense": sense,
                    "@hdata": hdata,
                    "@hash": hash,
                    "@khash": keysHash || null,
                    "@added_at": addedAt,
                });
                while (cardStmt.step()) {}
                cardStmt.reset();

                payloadStmt.bind({ "@id": id, "@json": payloadJson });
                while (payloadStmt.step()) {}
                payloadStmt.reset();
            }
        } finally {
            cardStmt.finalize();
            payloadStmt.finalize();
        }
    });
}

function handleBulkInsertKeys({ keysTable, dictionaryId, startPosition, packedKeys, lengths }) {
    db.transaction(() => {
        const stmt = db.prepare(
            `INSERT INTO ${keysTable} (dictionary_id, position, key, key_length) VALUES (@did, @pos, @key, @len);`
        );
        try {
            let offset = 0;
            for (let i = 0; i < lengths.length; i++) {
                const len = lengths[i];
                const key = packedKeys.subarray(offset, offset + len);
                offset += len;
                stmt.bind({
                    "@did": dictionaryId,
                    "@pos": startPosition + i,
                    "@key": key,
                    "@len": len,
                });
                while (stmt.step()) {}
                stmt.reset();
            }
        } finally {
            stmt.finalize();
        }
    });
}

function handleClose() {
    if (db) {
        try { db.close(); } catch {}
        db = null;
    }
    if (poolUtil) {
        try { poolUtil.pauseVfs(); } catch {}
        poolUtil = null;
    }
}

self.onmessage = async (event) => {
    const { id, op, payload } = event.data;
    try {
        let result = null;
        let transfer = [];
        switch (op) {
            case "open":
                await handleOpen(payload);
                break;
            case "setLocale":
                currentLocale = payload.locale || "en";
                textCollator = makeCollator(currentLocale);
                registerCollation();
                break;
            case "query": {
                const bytes = handleQuery(payload);
                result = bytes;
                transfer = [bytes.buffer];
                break;
            }
            case "execute":
                result = handleExecute(payload);
                break;
            case "executeBatch":
                handleExecuteBatch(payload);
                break;
            case "bulkInsertCards":
                handleBulkInsertCards(payload);
                break;
            case "bulkInsertKeys":
                handleBulkInsertKeys(payload);
                break;
            case "close":
                handleClose();
                break;
            default:
                throw new Error(`Unknown SQLite worker op: ${op}`);
        }
        self.postMessage({ id, ok: true, result }, transfer);
    } catch (err) {
        const classified = classifyError(err);
        self.postMessage({ id, ok: false, errorCode: classified.code, message: classified.message });
    }
};
