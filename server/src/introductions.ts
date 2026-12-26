import { DurableObject } from "cloudflare:workers";
import { decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { fromHex, sha384, toHex } from "./crypto.js";
import { ApiError, type Env, LIMITS } from "./types.js";

// One pending introduction per sending device and recipient, in a mailbox
// separate from ordinary chat delivery so strangers cannot starve existing
// conversations. A newer record from the same device replaces the one still
// waiting, so an out-of-date request never blocks its replacement or a reply.
// Records are opaque signed client bytes; this store only bounds size, count,
// duplicates and expiry (7 days).
export class IntroductionMailbox extends DurableObject<Env> {
  private schemaReady = false;

  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env);
  }

  private ensureSchema(): void {
    if (this.schemaReady) return;
    this.ctx.storage.sql.exec(`
      CREATE TABLE IF NOT EXISTS introductions (
        delivery_id TEXT PRIMARY KEY,
        sender_id TEXT NOT NULL,
        sender_device TEXT NOT NULL,
        record BLOB NOT NULL,
        digest BLOB NOT NULL,
        expires_at INTEGER NOT NULL,
        created_at INTEGER NOT NULL
      );
      CREATE INDEX IF NOT EXISTS introduction_sender ON introductions(sender_id);
    `);
    // Mailboxes made by an earlier deploy don't know the device yet.
    const columns = this.ctx.storage.sql
      .exec<{ name: string }>("SELECT name FROM pragma_table_info('introductions')")
      .toArray();
    if (!columns.some(column => column.name === "sender_device")) {
      this.ctx.storage.sql.exec("ALTER TABLE introductions ADD COLUMN sender_device TEXT NOT NULL DEFAULT ''");
    }
    this.schemaReady = true;
  }

  override async fetch(request: Request): Promise<Response> {
    this.ensureSchema();
    const url = new URL(request.url);
    const nowSec = Math.floor(Date.now() / 1000);
    try {
      if (request.method !== "POST") {
        return new Response("Method not allowed", { status: 405, headers: { "Cache-Control": "no-store" } });
      }
      const body = new Uint8Array(await request.arrayBuffer());
      let out: Uint8Array;
      if (url.pathname === "/put") {
        const senderId = request.headers.get("X-Account") ?? "";
        const senderDevice = request.headers.get("X-Device") ?? "";
        if (!/^[0-9a-f]{64}$/.test(senderId) || !/^[0-9a-f]{32}$/.test(senderDevice)) throw new ApiError(403, "introduction_authority", "Signed-in sender required.");
        out = await this.handlePut(body, nowSec, senderId, senderDevice);
      } else if (url.pathname === "/list") {
        out = this.handleList(nowSec);
      } else if (url.pathname === "/ack") {
        out = this.handleAck(body);
      } else if (url.pathname === "/purge") {
        this.ctx.storage.sql.exec("DELETE FROM introductions");
        await this.ctx.storage.deleteAlarm();
        return new Response(null, { status: 204, headers: { "Cache-Control": "no-store" } });
      } else {
        return new Response("Not found", { status: 404, headers: { "Cache-Control": "no-store" } });
      }
      await this.scheduleExpiry();
      return new Response(out, { status: 200, headers: { "Content-Type": "application/cbor", "Cache-Control": "no-store" } });
    } catch (err) {
      if (err instanceof ApiError) {
        const headers: Record<string, string> = { "Content-Type": "application/json", "Cache-Control": "no-store" };
        if (err.retryAfterSeconds) headers["Retry-After"] = String(err.retryAfterSeconds);
        return new Response(JSON.stringify({ error: err.code, message: err.message }), { status: err.status, headers });
      }
      return new Response(JSON.stringify({ error: "internal" }), { status: 500, headers: { "Cache-Control": "no-store" } });
    }
  }

  override async alarm(): Promise<void> {
    this.ensureSchema();
    const nowSec = Math.floor(Date.now() / 1000);
    this.ctx.storage.sql.exec("DELETE FROM introductions WHERE expires_at <= ?", nowSec);
    await this.scheduleExpiry();
  }

  private async scheduleExpiry(): Promise<void> {
    const next = this.ctx.storage.sql
      .exec<{ next: number | null }>("SELECT MIN(expires_at) AS next FROM introductions")
      .one().next;
    if (next === null) return;
    const candidate = Math.max(Date.now() + 60_000, next * 1000);
    const existing = await this.ctx.storage.getAlarm();
    if (existing === null || candidate < existing) await this.ctx.storage.setAlarm(candidate);
  }

  private async handlePut(body: Uint8Array, nowSec: number, senderId: string, senderDevice: string): Promise<Uint8Array> {
    const fields = decodeCborIntMap(body);
    const deliveryId = fields.get(2);
    const digest = fields.get(3);
    const expiresAt = fields.get(4);
    const record = fields.get(5);
    if (fields.size !== 5 ||
      !(deliveryId instanceof Uint8Array) || deliveryId.length !== 16 ||
      !(digest instanceof Uint8Array) || digest.length !== 48 ||
      typeof expiresAt !== "number" ||
      !(record instanceof Uint8Array) || record.length < 1 || record.length > LIMITS.maxIntroductionBytes) {
      throw new ApiError(400, "invalid_introduction", "Invalid introduction fields.");
    }
    if (toHex(await sha384(record)) !== toHex(digest)) {
      throw new ApiError(400, "digest_mismatch", "Introduction digest mismatch.");
    }
    const boundedExpiry = Math.min(expiresAt, nowSec + LIMITS.introductionTtlSeconds);
    if (boundedExpiry <= nowSec) {
      throw new ApiError(400, "expired", "Introduction already expired.");
    }

    const sql = this.ctx.storage.sql;
    sql.exec("DELETE FROM introductions WHERE expires_at <= ?", nowSec);
    const deliveryHex = toHex(deliveryId);
    const existing = sql.exec<{ digest: ArrayBuffer; sender_id: string }>(
      "SELECT digest, sender_id FROM introductions WHERE delivery_id = ?", deliveryHex).toArray()[0];
    if (existing) {
      if (existing.sender_id === senderId && toHex(new Uint8Array(existing.digest)) === toHex(digest)) {
        return encodeCbor(new Map<number, number>([[1, 1]]));
      }
      throw new ApiError(409, "delivery_conflict", "Same delivery_id with different content.");
    }

    const totals = sql.exec<{ cnt: number; bytes: number }>(
      "SELECT COUNT(*) AS cnt, COALESCE(SUM(length(record)), 0) AS bytes FROM introductions WHERE sender_id <> ? OR sender_device <> ?",
      senderId, senderDevice).one();
    if (totals.cnt >= LIMITS.maxIntroductionsPerMailbox ||
      totals.bytes + record.length > LIMITS.maxIntroductionMailboxBytes) {
      throw new ApiError(503, "introduction_mailbox_full", "Recipient introduction queue is full.", 3600);
    }

    sql.exec("DELETE FROM introductions WHERE sender_id = ? AND sender_device = ?", senderId, senderDevice);
    sql.exec(
      "INSERT INTO introductions(delivery_id, sender_id, sender_device, record, digest, expires_at, created_at) VALUES(?, ?, ?, ?, ?, ?, ?)",
      deliveryHex, senderId, senderDevice, record, digest, boundedExpiry, nowSec);
    return encodeCbor(new Map<number, number>([[1, 1]]));
  }

  private handleList(nowSec: number): Uint8Array {
    const rows = this.ctx.storage.sql.exec<{
      delivery_id: string; sender_id: string; record: ArrayBuffer; digest: ArrayBuffer; expires_at: number;
    }>("SELECT delivery_id, sender_id, record, digest, expires_at FROM introductions WHERE expires_at > ? ORDER BY created_at ASC, delivery_id ASC LIMIT ?",
      nowSec, LIMITS.maxIntroductionsPerMailbox).toArray();
    const list: CborValue[] = [];
    let bytes = 0;
    for (const row of rows) {
      bytes += row.record.byteLength;
      // Older mailboxes can exceed the current budget. Keep the rest for the next poll.
      if (bytes > LIMITS.maxIntroductionMailboxBytes) break;
      list.push(new Map<number, CborValue>([
        [1, new Uint8Array(row.record)],
        [2, fromHex(row.delivery_id)],
        [3, new Uint8Array(row.digest)],
        [4, row.expires_at],
        [5, fromHex(row.sender_id)],
      ]));
    }
    return encodeCbor(list);
  }

  private handleAck(body: Uint8Array): Uint8Array {
    const fields = decodeCborIntMap(body);
    const ids = fields.get(1);
    if (!Array.isArray(ids) || ids.length > LIMITS.maxIntroductionsPerMailbox ||
      ids.some(id => !(id instanceof Uint8Array) || id.length !== 16)) {
      throw new ApiError(400, "invalid_ack", "Invalid delivery ID list.");
    }
    let removed = 0;
    for (const id of ids) {
      if (!(id instanceof Uint8Array)) continue;
      const hex = toHex(id);
      const row = this.ctx.storage.sql.exec<{ cnt: number }>(
        "SELECT COUNT(*) AS cnt FROM introductions WHERE delivery_id = ?", hex).toArray()[0];
      if (row && row.cnt > 0) {
        this.ctx.storage.sql.exec("DELETE FROM introductions WHERE delivery_id = ?", hex);
        removed++;
      }
    }
    return encodeCbor(new Map<number, number>([[1, removed]]));
  }
}
