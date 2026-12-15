import { DurableObject } from "cloudflare:workers";
import { decodeCborIntMap, encodeCbor, CborValue } from "./cbor.js";
import { sha256, sha384, toHex } from "./crypto.js";
import { ApiError, Env, LIMITS } from "./types.js";

// Per-device SQLite Durable Object mailbox (yinwyr-inbox).
// Uses WebSocket Hibernation API and never stores plaintext sender columns.
export class InboxMailbox extends DurableObject<Env> {
  private schemaReady = false;

  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env);
  }

  private ensureSchema(): void {
    if (this.schemaReady) return;
    this.ctx.storage.sql.exec(`
      CREATE TABLE IF NOT EXISTS mailbox_meta (
        id INTEGER PRIMARY KEY CHECK (id = 1),
        next_sequence INTEGER NOT NULL DEFAULT 1,
        write_cap_hash TEXT NULL,
        bytes_stored INTEGER NOT NULL DEFAULT 0
      );
      INSERT OR IGNORE INTO mailbox_meta(id, next_sequence, write_cap_hash, bytes_stored) VALUES(1, 1, NULL, 0);

      CREATE TABLE IF NOT EXISTS inbox_items (
        sequence INTEGER PRIMARY KEY,
        delivery_id TEXT NOT NULL UNIQUE,
        digest BLOB NOT NULL,
        ciphertext BLOB NOT NULL,
        is_control INTEGER NOT NULL DEFAULT 0,
        expires_at INTEGER NOT NULL
      );

      CREATE TABLE IF NOT EXISTS delivery_dedup (
        delivery_id TEXT PRIMARY KEY,
        digest BLOB NOT NULL,
        expires_at INTEGER NOT NULL
      );
    `);
    this.schemaReady = true;
  }

  override async fetch(request: Request): Promise<Response> {
    this.ensureSchema();
    const url = new URL(request.url);
    const nowSec = Math.floor(Date.now() / 1000);

    try {
      if (url.pathname === "/socket" && request.headers.get("Upgrade") === "websocket") {
        const pair = new WebSocketPair();
        const [client, server] = Object.values(pair) as [WebSocket, WebSocket];
        this.ctx.acceptWebSocket(server);
        return new Response(null, { status: 101, webSocket: client });
      }

      if (request.method !== "POST") {
        return new Response("Method not allowed", { status: 405 });
      }

      const body = new Uint8Array(await request.arrayBuffer());

      if (url.pathname === "/put") {
        const out = await this.handlePut(body, nowSec, request.headers.get("X-Write-Cap-Hash") ?? "");
        return new Response(out, { status: 200, headers: { "Content-Type": "application/cbor" } });
      }

      if (url.pathname === "/pull") {
        const out = this.handlePull(body, nowSec);
        return new Response(out, { status: 200, headers: { "Content-Type": "application/cbor" } });
      }

      if (url.pathname === "/ack") {
        const out = this.handleAck(body);
        return new Response(out, { status: 200, headers: { "Content-Type": "application/cbor" } });
      }

      return new Response("Not found", { status: 404 });
    } catch (err) {
      if (err instanceof ApiError) {
        const headers: Record<string, string> = { "Content-Type": "application/json" };
        if (err.retryAfterSeconds) headers["Retry-After"] = String(err.retryAfterSeconds);
        return new Response(JSON.stringify({ error: err.code, message: err.message }), {
          status: err.status,
          headers,
        });
      }
      return new Response(JSON.stringify({ error: "internal" }), { status: 500 });
    }
  }

  override async alarm(): Promise<void> {
    this.ensureSchema();
    const nowSec = Math.floor(Date.now() / 1000);
    this.ctx.storage.sql.exec("DELETE FROM inbox_items WHERE expires_at <= ?", nowSec);
    this.ctx.storage.sql.exec("DELETE FROM delivery_dedup WHERE expires_at <= ?", nowSec);
    const sumRow = this.ctx.storage.sql
      .exec<{ total: number }>("SELECT COALESCE(SUM(length(ciphertext)), 0) as total FROM inbox_items")
      .one();
    this.ctx.storage.sql.exec("UPDATE mailbox_meta SET bytes_stored = ? WHERE id = 1", sumRow.total);
  }

  override webSocketMessage(_ws: WebSocket, _message: string | ArrayBuffer): void {
    // Sockets are receive-only wake hints; client state changes use HTTPS POST.
  }

  private async handlePut(body: Uint8Array, nowSec: number, expectedCapHash: string): Promise<Uint8Array> {
    const fields = decodeCborIntMap(body);
    const writeCap = fields.get(2);
    const deliveryIdBytes = fields.get(3);
    const ciphertext = fields.get(4);
    const digest = fields.get(5);
    const expiresAt = fields.get(6);
    const isControl = fields.get(7) === true;

    if (
      !(writeCap instanceof Uint8Array) ||
      writeCap.length !== 32 ||
      !(deliveryIdBytes instanceof Uint8Array) ||
      deliveryIdBytes.length < 16 ||
      !(ciphertext instanceof Uint8Array) ||
      ciphertext.length > LIMITS.maxEnvelopeBytes ||
      !(digest instanceof Uint8Array) ||
      digest.length !== 48 ||
      typeof expiresAt !== "number"
    ) {
      throw new ApiError(400, "invalid_put", "Invalid inbox envelope fields.");
    }

    const suppliedCapHash = toHex(await sha256(writeCap));
    if (expectedCapHash && suppliedCapHash !== expectedCapHash) {
      throw new ApiError(403, "invalid_capability", "Mailbox write capability rejected.");
    }

    const actualDigest = await sha384(ciphertext);
    if (toHex(actualDigest) !== toHex(digest)) {
      throw new ApiError(400, "digest_mismatch", "Envelope digest mismatch.");
    }

    const deliveryIdHex = toHex(deliveryIdBytes);
    const boundedExpiry = Math.min(expiresAt, nowSec + LIMITS.envelopeTtlSeconds);
    if (boundedExpiry <= nowSec) {
      throw new ApiError(400, "expired", "Envelope already expired.");
    }

    // Deduplicate against prior accepted deliveries.
    const existingDedup = this.ctx.storage.sql
      .exec<{ digest: ArrayBuffer }>("SELECT digest FROM delivery_dedup WHERE delivery_id = ?", deliveryIdHex)
      .toArray();
    if (existingDedup.length > 0) {
      const prevHex = toHex(new Uint8Array(existingDedup[0]!.digest));
      if (prevHex === toHex(digest)) {
        return encodeCbor(new Map<number, number>([[1, 1]]));
      }
      throw new ApiError(409, "delivery_conflict", "Same delivery_id with different ciphertext digest.");
    }

    const meta = this.ctx.storage.sql
      .exec<{ next_sequence: number; bytes_stored: number }>("SELECT next_sequence, bytes_stored FROM mailbox_meta WHERE id = 1")
      .one();
    const countRow = this.ctx.storage.sql
      .exec<{ cnt: number }>("SELECT COUNT(*) as cnt FROM inbox_items")
      .one();

    const reserveThreshold = Math.floor(LIMITS.maxMailboxItems * (1 - LIMITS.controlReserveRatio));
    if ((!isControl && countRow.cnt >= reserveThreshold) || countRow.cnt >= LIMITS.maxMailboxItems) {
      throw new ApiError(503, "mailbox_full", "Recipient mailbox queue full.", 60);
    }
    if (meta.bytes_stored + ciphertext.length > LIMITS.maxMailboxBytes) {
      throw new ApiError(503, "mailbox_bytes_full", "Recipient mailbox byte limit reached.", 60);
    }

    const seq = meta.next_sequence;
    this.ctx.storage.sql.exec(
      "INSERT INTO inbox_items(sequence, delivery_id, digest, ciphertext, is_control, expires_at) VALUES(?, ?, ?, ?, ?, ?)",
      seq,
      deliveryIdHex,
      digest,
      ciphertext,
      isControl ? 1 : 0,
      boundedExpiry
    );
    this.ctx.storage.sql.exec(
      "INSERT INTO delivery_dedup(delivery_id, digest, expires_at) VALUES(?, ?, ?)",
      deliveryIdHex,
      digest,
      nowSec + LIMITS.envelopeTtlSeconds
    );
    this.ctx.storage.sql.exec(
      "UPDATE mailbox_meta SET next_sequence = ?, bytes_stored = bytes_stored + ? WHERE id = 1",
      seq + 1,
      ciphertext.length
    );

    const existingAlarm = await this.ctx.storage.getAlarm();
    if (existingAlarm === null) {
      await this.ctx.storage.setAlarm(Date.now() + 3600_000);
    }

    // Wake connected hibernated sockets with an opaque hint (no metadata).
    for (const ws of this.ctx.getWebSockets()) {
      try {
        ws.send("wake");
      } catch {
        // Ignore stale socket
      }
    }

    return encodeCbor(new Map<number, number>([[1, seq]]));
  }

  private handlePull(body: Uint8Array, nowSec: number): Uint8Array {
    const fields = decodeCborIntMap(body);
    const afterSeq = typeof fields.get(2) === "number" ? (fields.get(2) as number) : 0;
    const requestedLimit = typeof fields.get(3) === "number" ? (fields.get(3) as number) : LIMITS.maxPullItems;
    const limit = Math.max(1, Math.min(LIMITS.maxPullItems, requestedLimit));

    const rows = this.ctx.storage.sql
      .exec<{ sequence: number; delivery_id: string; digest: ArrayBuffer; ciphertext: ArrayBuffer; expires_at: number }>(
        "SELECT sequence, delivery_id, digest, ciphertext, expires_at FROM inbox_items WHERE sequence > ? AND expires_at > ? ORDER BY sequence ASC LIMIT ?",
        afterSeq,
        nowSec,
        limit
      )
      .toArray();

    const list: CborValue[] = [];
    let totalBytes = 0;
    for (const r of rows) {
      const ct = new Uint8Array(r.ciphertext);
      if (totalBytes + ct.length > LIMITS.maxPullBytes && list.length > 0) break;
      totalBytes += ct.length;

      const delIdBytes = new Uint8Array(r.delivery_id.length / 2);
      for (let i = 0; i < delIdBytes.length; i++) {
        delIdBytes[i] = parseInt(r.delivery_id.slice(i * 2, i * 2 + 2), 16);
      }

      list.push(
        new Map<number, CborValue>([
          [1, delIdBytes],
          [2, r.sequence],
          [3, ct],
          [4, new Uint8Array(r.digest)],
          [5, r.expires_at],
        ])
      );
    }

    return encodeCbor(list);
  }

  private handleAck(body: Uint8Array): Uint8Array {
    const fields = decodeCborIntMap(body);
    const ids = fields.get(2);
    if (!Array.isArray(ids) || ids.length > LIMITS.maxPullItems) {
      throw new ApiError(400, "invalid_ack", "Invalid delivery ID list.");
    }

    let removed = 0;
    for (const id of ids) {
      if (!(id instanceof Uint8Array)) continue;
      const hex = toHex(id);
      const row = this.ctx.storage.sql
        .exec<{ len: number }>("SELECT length(ciphertext) as len FROM inbox_items WHERE delivery_id = ?", hex)
        .toArray();
      if (row.length > 0) {
        this.ctx.storage.sql.exec("DELETE FROM inbox_items WHERE delivery_id = ?", hex);
        this.ctx.storage.sql.exec(
          "UPDATE mailbox_meta SET bytes_stored = MAX(0, bytes_stored - ?) WHERE id = 1",
          row[0]!.len
        );
        removed++;
      }
    }

    return encodeCbor(new Map<number, number>([[1, removed]]));
  }
}
