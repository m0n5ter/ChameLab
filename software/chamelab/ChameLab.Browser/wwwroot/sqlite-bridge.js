const connections = new Map();
const textEncoder = new TextEncoder();
const textDecoder = new TextDecoder("utf-8");

let nextConnId = 1;
let nextReqId = 1;
let nextStreamId = 1;
let nextResultId = 1;
const streams = new Map();
const queryResults = new Map();

function getConn(id) {
    const conn = connections.get(id);
    if (!conn) throw new Error("SQLite connection is closed.");
    return conn;
}

function sendRpc(conn, op, payload, transfer = []) {
    return new Promise((resolve, reject) => {
        const id = nextReqId++;
        conn.pending.set(id, { resolve, reject });
        conn.worker.postMessage({ id, op, payload }, transfer);
    });
}

export function createConnection() {
    const id = nextConnId++;
    const worker = new Worker(new URL("./sqlite-worker.js", import.meta.url), { type: "module" });
    const conn = { worker, pending: new Map() };
    worker.onmessage = ({ data }) => {
        const entry = conn.pending.get(data.id);
        if (!entry) return;
        conn.pending.delete(data.id);
        if (data.ok) entry.resolve(data.result);
        else entry.reject(new Error(`${data.errorCode || "DATABASE_ERROR"}|${data.message || "SQLite error"}`));
    };
    worker.onerror = (event) => {
        event.preventDefault();
        const msg = event.message || "SQLite worker failed.";
        for (const entry of conn.pending.values())
            entry.reject(new Error(`DATABASE_ERROR|${msg}`));
        conn.pending.clear();
    };
    connections.set(id, conn);
    return id;
}

export async function open(id, dbName, locale) {
    const conn = getConn(id);
    await sendRpc(conn, "open", { dbName, locale });
}

export async function setLocale(id, locale) {
    const conn = getConn(id);
    await sendRpc(conn, "setLocale", { locale });
}

export async function query(id, sql, packedParams) {
    const conn = getConn(id);
    const copy = packedParams && packedParams.length > 0 ? packedParams.slice() : new Uint8Array(0);
    const transfer = copy.byteLength > 0 ? [copy.buffer] : [];
    const result = await sendRpc(conn, "query", { sql, packedParams: copy }, transfer);
    const handle = nextResultId++;
    queryResults.set(handle, result);
    return handle;
}

export function takeQueryResult(handle) {
    const bytes = queryResults.get(handle) ?? new Uint8Array(0);
    queryResults.delete(handle);
    return bytes;
}

export async function execute(id, sql, packedParams) {
    const conn = getConn(id);
    const copy = packedParams && packedParams.length > 0 ? packedParams.slice() : new Uint8Array(0);
    const transfer = copy.byteLength > 0 ? [copy.buffer] : [];
    return await sendRpc(conn, "execute", { sql, packedParams: copy }, transfer);
}

export async function executeBatch(id, statements, packedParamsFlat, paramOffsets, transactional) {
    const conn = getConn(id);
    const packedParamsList = [];
    const transfer = [];
    for (let i = 0; i < statements.length; i++) {
        const start = paramOffsets[i * 2];
        const len = paramOffsets[i * 2 + 1];
        if (len > 0) {
            const slice = packedParamsFlat.slice(start, start + len);
            packedParamsList.push(slice);
            transfer.push(slice.buffer);
        } else {
            packedParamsList.push(null);
        }
    }
    await sendRpc(conn, "executeBatch", { statements, packedParamsList, transactional }, transfer);
}

export async function bulkInsertCards(id, cardsTable, payloadsTable, packed) {
    const conn = getConn(id);
    const copy = packed.slice();
    await sendRpc(conn, "bulkInsertCards", { cardsTable, payloadsTable, packed: copy }, [copy.buffer]);
}

export async function bulkInsertKeys(id, keysTable, dictionaryId, startPosition, packedKeys, lengths) {
    const conn = getConn(id);
    const keysCopy = packedKeys.slice();
    const lenCopy = lengths.slice();
    await sendRpc(
        conn,
        "bulkInsertKeys",
        { keysTable, dictionaryId, startPosition, packedKeys: keysCopy, lengths: lenCopy },
        [keysCopy.buffer, lenCopy.buffer]
    );
}

export async function close(id) {
    const conn = connections.get(id);
    if (!conn) return;
    connections.delete(id);
    try {
        await sendRpc(conn, "close", {});
    } catch {
        // Ignore close errors.
    } finally {
        conn.worker.terminate();
    }
}

// ---- Chunked localStorage streaming for memory-safe WASM migration --------

export function openLocalStorageStream(key) {
    const text = globalThis.localStorage.getItem("chamelab:" + key);
    if (text === null || text === undefined) return 0;
    const id = nextStreamId++;
    streams.set(id, { text, charPos: 0, pendingUtf8: new Uint8Array(0), pendingOffset: 0 });
    return id;
}

export function readLocalStorageChunk(handle, maxBytes) {
    const state = streams.get(handle);
    if (!state) return new Uint8Array(0);
    if (state.pendingOffset < state.pendingUtf8.length) {
        const avail = state.pendingUtf8.length - state.pendingOffset;
        const take = Math.min(avail, maxBytes);
        const chunk = state.pendingUtf8.slice(state.pendingOffset, state.pendingOffset + take);
        state.pendingOffset += take;
        if (state.pendingOffset >= state.pendingUtf8.length) {
            state.pendingUtf8 = new Uint8Array(0);
            state.pendingOffset = 0;
        }
        return chunk;
    }
    if (state.charPos >= state.text.length) return new Uint8Array(0);

    // Slice ~20k chars at a time so worst-case UTF-8 expansion (3-4 bytes/char) fits comfortably.
    const charSliceLen = Math.max(1024, Math.floor(maxBytes / 3));
    let end = Math.min(state.text.length, state.charPos + charSliceLen);
    // Avoid splitting a UTF-16 surrogate pair across slices.
    if (end < state.text.length) {
        const code = state.text.charCodeAt(end - 1);
        if (code >= 0xD800 && code <= 0xDBFF) end++;
    }
    const slice = state.text.slice(state.charPos, end);
    state.charPos = end;
    const encoded = textEncoder.encode(slice);
    if (encoded.length <= maxBytes) return encoded;

    state.pendingUtf8 = encoded;
    state.pendingOffset = maxBytes;
    return encoded.slice(0, maxBytes);
}

export function closeLocalStorageStream(handle) {
    streams.delete(handle);
}

export function exportLegacyLocalStorageBackup() {
    const keys = ["cards", "cardFolders", "dictionaries", "dictionaryFolders", "known-card-keys"];
    const out = {};
    for (const k of keys) {
        const raw = globalThis.localStorage.getItem("chamelab:" + k);
        if (raw === null) continue;
        try {
            out[k] = JSON.parse(raw);
        } catch {
            out[k] = raw;
        }
    }
    return textEncoder.encode(JSON.stringify({ format: "chamelab-legacy-snapshot", exportedAt: new Date().toISOString(), data: out }, null, 2));
}
