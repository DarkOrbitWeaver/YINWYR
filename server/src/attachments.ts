import { DurableObject } from "cloudflare:workers";
import { decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { constantTimeEqual, sha384, toHex } from "./crypto.js";
import { ApiError, type Env } from "./types.js";

const chunkBytes = 256 * 1024;
const tagBytes = 16;
const maxFileBytes = 8 * 1024 * 1024;
const maxStoredBytes = 32 * 1024 * 1024;
const maxAccountBytes = 10 * 1024 * 1024;
const maxObjectCount = 256;
const maxAccountObjects = 64;
const maxPendingObjects = 6;
const pendingSeconds = 30 * 60;
const cleanupIntervalMs = 15 * 60 * 1000;
const deliverySeconds = 7 * 24 * 3600;
const daySeconds = 24 * 3600;
const maxOperations = 4000;
const maxAccountOperations = maxOperations / 20;
const maxDailyAccountBytes = 32 * 1024 * 1024;

type ObjectRow = {
  account_id: string;
  device_id: string;
  descriptor: ArrayBuffer;
  byte_count: number;
  state: number;
  expires_at: number;
};

// One bounded pilot store. The random attachment ID is a read capability carried
// inside MLS. The store never receives the manifest, chunk keys or conversation ID.
export class AttachmentStore extends DurableObject<Env> {
  private schemaReady = false;

  private ensureSchema(): void {
    if (this.schemaReady) return;
    this.ctx.storage.sql.exec(`
      CREATE TABLE IF NOT EXISTS attachments (
        id TEXT PRIMARY KEY, account_id TEXT NOT NULL, device_id TEXT NOT NULL,
        descriptor BLOB NOT NULL, byte_count INTEGER NOT NULL,
        state INTEGER NOT NULL, expires_at INTEGER NOT NULL
      );
      CREATE INDEX IF NOT EXISTS attachment_expiry ON attachments(expires_at);
      CREATE TABLE IF NOT EXISTS attachment_chunks (
        id TEXT NOT NULL, chunk_index INTEGER NOT NULL, ciphertext BLOB NOT NULL,
        PRIMARY KEY(id, chunk_index)
      );
      CREATE TABLE IF NOT EXISTS attachment_r2_objects (
        id TEXT PRIMARY KEY, chunk_count INTEGER NOT NULL, retry_after INTEGER NOT NULL DEFAULT 0
      );
      CREATE TABLE IF NOT EXISTS attachment_r2_chunks (
        id TEXT NOT NULL, chunk_index INTEGER NOT NULL, byte_count INTEGER NOT NULL,
        PRIMARY KEY(id, chunk_index)
      );
      CREATE TABLE IF NOT EXISTS attachment_closed_accounts (account_id TEXT PRIMARY KEY);
      CREATE TABLE IF NOT EXISTS attachment_operations (
        account_id TEXT PRIMARY KEY, count INTEGER NOT NULL
      );
      CREATE TABLE IF NOT EXISTS attachment_budget (
        id INTEGER PRIMARY KEY CHECK(id=1), day INTEGER NOT NULL, count INTEGER NOT NULL
      );
      CREATE TABLE IF NOT EXISTS attachment_daily_bytes (
        account_id TEXT PRIMARY KEY, day INTEGER NOT NULL, bytes INTEGER NOT NULL
      );
      INSERT OR IGNORE INTO attachment_budget VALUES(1, 0, 0);
    `);
    if (!this.ctx.storage.sql.exec<{ name: string }>("PRAGMA table_info(attachment_r2_objects)")
      .toArray().some(column => column.name === "retry_after"))
      this.ctx.storage.sql.exec("ALTER TABLE attachment_r2_objects ADD COLUMN retry_after INTEGER NOT NULL DEFAULT 0");
    this.schemaReady = true;
  }

  override async fetch(request: Request): Promise<Response> {
    this.ensureSchema();
    try {
      const route = new URL(request.url).pathname;
      const account = request.headers.get("X-Account");
      const device = request.headers.get("X-Device");
      if (route === "/purge-account" && request.method === "POST" && account && /^[0-9a-f]{64}$/.test(account)) {
        await this.purgeAccount(account);
        return new Response(null, { status: 204, headers: { "Cache-Control": "no-store" } });
      }
      if (request.method !== "POST" || !account || !/^[0-9a-f]{64}$/.test(account) ||
          !device || !/^[0-9a-f]{32}$/.test(device) ||
          !["/reserve", "/put", "/complete", "/read", "/cancel", "/delete"].includes(route))
        throw new ApiError(403, "attachment_authority", "Linked device required.");

      const now = Math.floor(Date.now() / 1000);
      this.charge(account, now, route === "/cancel" || route === "/delete");
      const fields = decodeCborIntMap(new Uint8Array(await request.arrayBuffer()));
      const id = fieldBytes(fields, 1, 16);
      if (id.every(b => b === 0)) throw new ApiError(400, "attachment_id", "Invalid attachment ID.");
      const objectId = toHex(id);
      let result: Uint8Array;
      switch (route) {
        case "/reserve":
          this.reserve(objectId, account, device, fields, now);
          break;
        case "/put": {
          if (fields.size !== 3) throw new ApiError(400, "attachment_chunk", "Invalid chunk.");
          const index = fieldIndex(fields);
          const ciphertext = fields.get(3);
          if (!(ciphertext instanceof Uint8Array) || ciphertext.length <= tagBytes ||
              ciphertext.length > chunkBytes + tagBytes)
            throw new ApiError(400, "attachment_chunk", "Invalid chunk length.");
          const digest = await sha384(ciphertext);
          await this.put(objectId, account, device, index, ciphertext, digest, now);
          break;
        }
        case "/complete":
          if (fields.size !== 1) throw new ApiError(400, "attachment_request", "Invalid request.");
          this.complete(objectId, account, device, now);
          break;
        case "/read":
          if (fields.size !== 2) throw new ApiError(400, "attachment_request", "Invalid request.");
          result = await this.read(objectId, fieldIndex(fields), now);
          return new Response(result, { headers: { "Content-Type": "application/octet-stream", "Cache-Control": "no-store" } });
        case "/cancel":
          if (fields.size !== 1) throw new ApiError(400, "attachment_request", "Invalid request.");
          await this.removeOwned(objectId, account, device, now, true);
          break;
        case "/delete":
          if (fields.size !== 1) throw new ApiError(400, "attachment_request", "Invalid request.");
          await this.removeOwned(objectId, account, device, now, false);
          break;
      }
      await this.scheduleExpiry();
      return new Response(encodeCbor(new Map<number, CborValue>([[1, 1]])), {
        headers: { "Content-Type": "application/cbor", "Cache-Control": "no-store" },
      });
    } catch (error) {
      if (error instanceof ApiError) return new Response(JSON.stringify({ error: error.code }), {
        status: error.status, headers: { "Content-Type": "application/json", "Cache-Control": "no-store" },
      });
      return new Response(JSON.stringify({ error: "internal_error" }), { status: 500, headers: { "Cache-Control": "no-store" } });
    }
  }

  private charge(account: string, now: number, cancellation: boolean): void {
    const sql = this.ctx.storage.sql;
    this.ctx.storage.transactionSync(() => {
      if (sql.exec("SELECT 1 FROM attachment_closed_accounts WHERE account_id=?", account).toArray().length)
        throw new ApiError(403, "attachment_authority", "Account closed.");
      const day = Math.floor(now / daySeconds);
      const budget = sql.exec<{ day: number; count: number }>("SELECT day,count FROM attachment_budget WHERE id=1").one();
      if (day < budget.day) throw new ApiError(503, "attachment_clock", "Attachment service unavailable.");
      if (day !== budget.day) {
        sql.exec("DELETE FROM attachment_operations");
        sql.exec("UPDATE attachment_budget SET day=?,count=0 WHERE id=1", day);
      }
      const count = day === budget.day ? budget.count : 0;
      const accountCount = sql.exec<{ count: number }>(
        "SELECT count FROM attachment_operations WHERE account_id=?", account).toArray()[0]?.count ?? 0;
      // Leave a small allowance for cancelling incomplete uploads.
      if (count >= (cancellation ? maxOperations : maxOperations - 200) ||
          accountCount >= (cancellation ? maxAccountOperations : maxAccountOperations - 16))
        throw new ApiError(429, "attachment_budget", "Attachment operation budget reached.");
      sql.exec("UPDATE attachment_budget SET count=count+1 WHERE id=1");
      sql.exec(`INSERT INTO attachment_operations VALUES(?,1)
        ON CONFLICT(account_id) DO UPDATE SET count=count+1`, account);
    });
  }

  private reserve(id: string, account: string, device: string, fields: Map<number, CborValue>, now: number): void {
    const size = fields.get(2);
    const digests = fields.get(3);
    if (fields.size !== 3 || typeof size !== "number" || !Number.isSafeInteger(size) ||
        size < 1 || size > maxFileBytes || !Array.isArray(digests) ||
        digests.length !== Math.ceil(size / chunkBytes) ||
        digests.some(d => !(d instanceof Uint8Array) || d.length !== 48))
      throw new ApiError(400, "attachment_descriptor", "Invalid attachment descriptor.");

    const descriptor = encodeCbor(fields);
    const storedBytes = size + digests.length * tagBytes;
    const sql = this.ctx.storage.sql;
    this.ctx.storage.transactionSync(() => {
      if (sql.exec("SELECT 1 FROM attachment_closed_accounts WHERE account_id=?", account).toArray().length)
        throw new ApiError(403, "attachment_authority", "Account closed.");
      this.purgeSqlite(now);
      const existing = this.find(id);
      if (existing) {
        if (existing.account_id !== account || existing.device_id !== device ||
            existing.state === 2 || !constantTimeEqual(new Uint8Array(existing.descriptor), descriptor))
          throw new ApiError(409, "attachment_conflict", "Attachment ID already used.");
        return;
      }
      const usage = sql.exec<{ bytes: number; count: number }>(
        `SELECT COALESCE(SUM(byte_count),0) AS bytes,COUNT(*) AS count FROM attachments
         WHERE state<>2 OR id IN (SELECT id FROM attachment_r2_objects)`).one();
      const owned = sql.exec<{ bytes: number; count: number }>(
        `SELECT COALESCE(SUM(byte_count),0) AS bytes,COUNT(*) AS count FROM attachments
         WHERE account_id=? AND (state<>2 OR id IN (SELECT id FROM attachment_r2_objects))`,
        account).one();
      const pending = sql.exec<{ count: number }>(
        "SELECT COUNT(*) AS count FROM attachments WHERE account_id=? AND state=0", account).one();
      if (usage.bytes + storedBytes > maxStoredBytes || usage.count >= maxObjectCount ||
          owned.bytes + storedBytes > maxAccountBytes || owned.count >= maxAccountObjects ||
          pending.count >= maxPendingObjects)
        throw new ApiError(507, "attachment_full", "Attachment storage quota reached.");
      // Per-account daily byte allowance, separate from the standing storage
      // caps, so one account cannot churn the whole store every day.
      const day = Math.floor(now / daySeconds);
      const daily = sql.exec<{ day: number; bytes: number }>(
        "SELECT day,bytes FROM attachment_daily_bytes WHERE account_id=?", account).toArray()[0];
      const dailyBytes = daily && daily.day === day ? daily.bytes : 0;
      if (dailyBytes + storedBytes > maxDailyAccountBytes)
        throw new ApiError(429, "attachment_daily_limit", "Daily attachment byte limit reached for this account.");
      sql.exec(`INSERT INTO attachment_daily_bytes VALUES(?,?,?)
        ON CONFLICT(account_id) DO UPDATE SET day=excluded.day, bytes=excluded.bytes`, account, day, dailyBytes + storedBytes);
      sql.exec("INSERT INTO attachments VALUES(?,?,?,?,?,0,?)",
        id, account, device, descriptor.buffer, storedBytes, now + pendingSeconds);
      if (this.env.YINWYR_MEDIA_BLOBS)
        sql.exec("INSERT INTO attachment_r2_objects(id,chunk_count) VALUES(?,?)", id, digests.length);
    });
  }

  private async put(id: string, account: string, device: string, index: number,
    ciphertext: Uint8Array, digest: Uint8Array, now: number): Promise<void> {
    const sql = this.ctx.storage.sql;
    if (this.r2ChunkCount(id) !== undefined) {
      await this.scheduleExpiry();
      // Finish the write before a delete can remove this object's cleanup record.
      await this.writeBlob(async () => {
        const row = this.owner(id, account, device, Math.floor(Date.now() / 1000));
        this.validateChunk(row, index, ciphertext.length, digest);
        const prior = sql.exec("SELECT 1 FROM attachment_r2_chunks WHERE id=? AND chunk_index=?", id, index).toArray()[0];
        if (prior) return;
        if (row.state !== 0) throw new ApiError(409, "attachment_complete", "Attachment already complete.");
        if (this.r2ChunkCount(id) === undefined)
          throw new ApiError(409, "attachment_conflict", "Attachment changed.");
        await this.bucket().put(blobKey(id, index), ciphertext, { storageClass: "Standard", sha384: digest });
        sql.exec("INSERT INTO attachment_r2_chunks VALUES(?,?,?)", id, index, ciphertext.length);
      });
      return;
    }
    this.ctx.storage.transactionSync(() => {
      const row = this.owner(id, account, device, now);
      this.validateChunk(row, index, ciphertext.length, digest);
      const prior = sql.exec<{ ciphertext: ArrayBuffer }>(
        "SELECT ciphertext FROM attachment_chunks WHERE id=? AND chunk_index=?", id, index).toArray()[0];
      if (prior) {
        if (!constantTimeEqual(new Uint8Array(prior.ciphertext), ciphertext))
          throw new ApiError(409, "attachment_conflict", "Chunk is immutable.");
        return;
      }
      if (row.state !== 0) throw new ApiError(409, "attachment_complete", "Attachment already complete.");
      sql.exec("INSERT INTO attachment_chunks VALUES(?,?,?)", id, index, ciphertext.buffer.slice(
        ciphertext.byteOffset, ciphertext.byteOffset + ciphertext.byteLength));
    });
  }

  private validateChunk(row: ObjectRow, index: number, bytes: number, digest: Uint8Array): void {
    const descriptor = decodeCborIntMap(new Uint8Array(row.descriptor));
    const size = descriptor.get(2) as number;
    const digests = descriptor.get(3) as Uint8Array[];
    if (index >= digests.length || bytes !== Math.min(chunkBytes, size - index * chunkBytes) + tagBytes ||
        !constantTimeEqual(digest, digests[index]!))
      throw new ApiError(400, "attachment_chunk", "Chunk does not match the reservation.");
  }

  private complete(id: string, account: string, device: string, now: number): void {
    const sql = this.ctx.storage.sql;
    this.ctx.storage.transactionSync(() => {
      const row = this.owner(id, account, device, now);
      if (row.state === 1) return;
      const descriptor = decodeCborIntMap(new Uint8Array(row.descriptor));
      const count = (descriptor.get(3) as Uint8Array[]).length;
      const chunks = this.r2ChunkCount(id) === undefined
        ? "SELECT COUNT(*) AS count,COALESCE(SUM(length(ciphertext)),0) AS bytes FROM attachment_chunks WHERE id=?"
        : "SELECT COUNT(*) AS count,COALESCE(SUM(byte_count),0) AS bytes FROM attachment_r2_chunks WHERE id=?";
      const stored = sql.exec<{ count: number; bytes: number }>(chunks, id).one();
      if (stored.count !== count || stored.bytes !== row.byte_count)
        throw new ApiError(409, "attachment_incomplete", "Attachment is incomplete.");
      sql.exec("UPDATE attachments SET state=1,expires_at=? WHERE id=?", now + deliverySeconds, id);
    });
  }

  private async read(id: string, index: number, now: number): Promise<Uint8Array> {
    const row = this.find(id);
    if (!row || row.state !== 1 || row.expires_at <= now)
      throw new ApiError(404, "attachment_missing", "Attachment unavailable.");
    if (this.r2ChunkCount(id) !== undefined) {
      const chunk = this.ctx.storage.sql.exec<{ byte_count: number }>(
        "SELECT byte_count FROM attachment_r2_chunks WHERE id=? AND chunk_index=?", id, index).toArray()[0];
      if (!chunk) throw new ApiError(404, "attachment_missing", "Attachment chunk unavailable.");
      const object = await this.bucket().get(blobKey(id, index));
      if (!object || object.size !== chunk.byte_count) {
        await object?.body.cancel();
        throw new ApiError(503, "attachment_blob", "Attachment storage unavailable.");
      }
      const ciphertext = new Uint8Array(await object.arrayBuffer());
      const digest = await sha384(ciphertext);
      const current = this.find(id);
      if (!current || current.state !== 1 || current.expires_at <= Date.now() / 1000)
        throw new ApiError(404, "attachment_missing", "Attachment unavailable.");
      this.validateChunk(current, index, ciphertext.length, digest);
      return ciphertext;
    }
    const chunk = this.ctx.storage.sql.exec<{ ciphertext: ArrayBuffer }>(
      "SELECT ciphertext FROM attachment_chunks WHERE id=? AND chunk_index=?", id, index).toArray()[0];
    if (!chunk) throw new ApiError(404, "attachment_missing", "Attachment chunk unavailable.");
    return new Uint8Array(chunk.ciphertext);
  }

  private async removeOwned(id: string, account: string, device: string, now: number, pendingOnly: boolean): Promise<void> {
    const sql = this.ctx.storage.sql;
    this.ctx.storage.transactionSync(() => {
      const row = this.owner(id, account, device, now, true);
      if (row.state === 2) return;
      if (pendingOnly && row.state !== 0)
        throw new ApiError(409, "attachment_complete", "Completed attachments cannot be cancelled.");
      sql.exec("DELETE FROM attachment_chunks WHERE id=?", id);
      sql.exec("UPDATE attachments SET state=2,descriptor=X'',expires_at=? WHERE id=?", now + 3600, id);
    });
    if (this.r2ChunkCount(id) === undefined) return;
    await this.scheduleExpiry();
    await this.deleteR2(id);
  }

  private async purgeAccount(account: string): Promise<void> {
    const sql = this.ctx.storage.sql;
    const objects = this.ctx.storage.transactionSync(() => {
      sql.exec("INSERT OR IGNORE INTO attachment_closed_accounts VALUES(?)", account);
      sql.exec("DELETE FROM attachment_chunks WHERE id IN (SELECT id FROM attachments WHERE account_id=?)", account);
      sql.exec("DELETE FROM attachments WHERE account_id=? AND id NOT IN (SELECT id FROM attachment_r2_objects)", account);
      sql.exec("UPDATE attachments SET state=2,descriptor=X'',expires_at=0 WHERE account_id=?", account);
      sql.exec("DELETE FROM attachment_operations WHERE account_id=?", account);
      sql.exec("DELETE FROM attachment_daily_bytes WHERE account_id=?", account);
      return sql.exec<{ id: string }>("SELECT id FROM attachments WHERE account_id=?", account).toArray();
    });
    if (objects.length === 0) return;
    await this.scheduleExpiry();
    for (const { id } of objects) await this.deleteR2(id);
    this.ctx.storage.transactionSync(() => this.purgeSqlite(Math.floor(Date.now() / 1000)));
  }

  private r2ChunkCount(id: string): number | undefined {
    return this.ctx.storage.sql.exec<{ chunk_count: number }>(
      "SELECT chunk_count FROM attachment_r2_objects WHERE id=?", id).toArray()[0]?.chunk_count;
  }

  private bucket(): R2Bucket {
    const bucket = this.env.YINWYR_MEDIA_BLOBS;
    if (!bucket) throw new ApiError(503, "attachment_blob", "Attachment storage unavailable.");
    return bucket;
  }

  private async deleteR2(id: string): Promise<void> {
    await this.writeBlob(async () => {
      const row = this.find(id);
      const count = this.r2ChunkCount(id);
      if (count === undefined || !row || (row.state !== 2 && row.expires_at > Date.now() / 1000)) return;
      await this.bucket().delete(Array.from({ length: count }, (_, index) => blobKey(id, index)));
      this.ctx.storage.transactionSync(() => {
        this.ctx.storage.sql.exec("DELETE FROM attachment_r2_chunks WHERE id=?", id);
        this.ctx.storage.sql.exec("DELETE FROM attachment_r2_objects WHERE id=?", id);
      });
    });
  }

  private async writeBlob(write: () => Promise<void>): Promise<void> {
    const failure = await this.ctx.blockConcurrencyWhile(async () => {
      try {
        await write();
        return null;
      } catch (error) {
        // An ordinary R2 or request failure must not reset the Durable Object.
        return { error };
      }
    });
    if (failure) throw failure.error;
  }

  private find(id: string): ObjectRow | undefined {
    return this.ctx.storage.sql.exec<ObjectRow>(
      "SELECT account_id,device_id,descriptor,byte_count,state,expires_at FROM attachments WHERE id=?", id).toArray()[0];
  }

  private owner(id: string, account: string, device: string, now: number, allowCancelled = false): ObjectRow {
    const row = this.find(id);
    if (!row || row.expires_at <= now) throw new ApiError(404, "attachment_missing", "Attachment unavailable.");
    if (row.account_id !== account || row.device_id !== device)
      throw new ApiError(403, "attachment_owner", "Attachment belongs to another device.");
    if (row.state === 2 && !allowCancelled) throw new ApiError(409, "attachment_cancelled", "Attachment cancelled.");
    return row;
  }

  private purgeSqlite(now: number): void {
    const sql = this.ctx.storage.sql;
    sql.exec("DELETE FROM attachment_chunks WHERE id IN (SELECT id FROM attachments WHERE expires_at<=?)", now);
    sql.exec("DELETE FROM attachments WHERE expires_at<=? AND id NOT IN (SELECT id FROM attachment_r2_objects)", now);
  }

  private async scheduleExpiry(): Promise<void> {
    const next = this.ctx.storage.sql.exec<{ next: number | null }>(
      `SELECT MIN(MAX(COALESCE(r.retry_after,0), CASE WHEN a.state=2 AND r.id IS NOT NULL
                       THEN 0 ELSE a.expires_at END)) AS next
         FROM attachments a LEFT JOIN attachment_r2_objects r ON a.id=r.id`).one().next;
    if (next === null) return;
    const alarm = next * 1000 <= Date.now() ? Date.now() + cleanupIntervalMs : next * 1000;
    const current = await this.ctx.storage.getAlarm();
    if (current === null || current > alarm) await this.ctx.storage.setAlarm(alarm);
  }

  override async alarm(): Promise<void> {
    this.ensureSchema();
    const now = Math.floor(Date.now() / 1000);
    const sql = this.ctx.storage.sql;
    const due = this.ctx.storage.transactionSync(() => {
      this.purgeSqlite(now);
      return sql.exec<{ id: string }>(
        `SELECT a.id FROM attachments a JOIN attachment_r2_objects r ON r.id=a.id
         WHERE (a.state=2 OR a.expires_at<=?) AND r.retry_after<=?
         ORDER BY a.expires_at LIMIT 16`, now, now).toArray();
    });
    let failed = 0;
    try {
      for (const { id } of due) {
        try { await this.deleteR2(id); }
        catch {
          failed++;
          sql.exec("UPDATE attachment_r2_objects SET retry_after=? WHERE id=?",
            now + cleanupIntervalMs / 1000, id);
        }
      }
      this.ctx.storage.transactionSync(() => this.purgeSqlite(now));
    } finally {
      if (failed > 0) console.warn("attachment_cleanup_retry", { failed });
      await this.scheduleExpiry();
    }
  }
}

function blobKey(id: string, index: number): string {
  return `attachments/${id}/${index}`;
}

function fieldBytes(fields: Map<number, CborValue>, field: number, length: number): Uint8Array {
  const value = fields.get(field);
  if (!(value instanceof Uint8Array) || value.length !== length)
    throw new ApiError(400, "attachment_request", "Invalid attachment field.");
  return value;
}

function fieldIndex(fields: Map<number, CborValue>): number {
  const index = fields.get(2);
  if (typeof index !== "number" || !Number.isSafeInteger(index) || index < 0 || index >= 32)
    throw new ApiError(400, "attachment_index", "Invalid chunk index.");
  return index;
}
