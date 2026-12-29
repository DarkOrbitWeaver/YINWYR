import { DurableObject } from "cloudflare:workers";
import { decodeCborIntMap, encodeCbor, CborValue } from "./cbor.js";
import { sha256, sha384, toHex } from "./crypto.js";
import { ApiError, Env, LIMITS } from "./types.js";

interface SocketLease {
  expiresAt: number;
  tokenHash: string;
  accountId: string;
  deviceId: string;
  acceptedAt: number;
}

const maxWakeSockets = 4;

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
    // Pending-cap accounting per write capability (older rows have no hash and
    // age out within the envelope TTL).
    const columns = this.ctx.storage.sql
      .exec<{ name: string }>("SELECT name FROM pragma_table_info('inbox_items')")
      .toArray();
    if (!columns.some(column => column.name === "cap_hash")) {
      this.ctx.storage.sql.exec("ALTER TABLE inbox_items ADD COLUMN cap_hash TEXT");
    }
    const dedupColumns = this.ctx.storage.sql
      .exec<{ name: string }>("SELECT name FROM pragma_table_info('delivery_dedup')")
      .toArray();
    if (!dedupColumns.some(column => column.name === "sequence")) {
      // Older mailboxes deduped without recording the accepted sequence; those
      // rows report 0 until they age out within the envelope TTL.
      this.ctx.storage.sql.exec("ALTER TABLE delivery_dedup ADD COLUMN sequence INTEGER NOT NULL DEFAULT 0");
    }
    this.schemaReady = true;
  }

  override async fetch(request: Request): Promise<Response> {
    this.ensureSchema();
    const url = new URL(request.url);
    const nowSec = Math.floor(Date.now() / 1000);

    try {
      if (url.pathname === "/socket" && request.headers.get("Upgrade") === "websocket") {
        const lease = readSocketLease(request, nowSec);
        if (!lease) return new Response(null, { status: 401, headers: { "Cache-Control": "no-store" } });
        const existing = this.liveSockets(nowSec);
        while (existing.length >= maxWakeSockets) {
          const oldest = existing.shift()!;
          try { oldest.socket.close(1008, "session replaced"); } catch { /* stale socket */ }
        }
        const pair = new WebSocketPair();
        const [client, server] = Object.values(pair) as [WebSocket, WebSocket];
        this.ctx.acceptWebSocket(server);
        server.serializeAttachment(lease);
        await this.armSocketAlarm(lease.expiresAt);
        return new Response(null, { status: 101, webSocket: client });
      }

      // Worker-internal revocation/logout close for this device's wake sockets.
      if (url.pathname === "/disconnect" && request.method === "POST") {
        const accountId = request.headers.get("X-Yinwyr-Account") ?? "";
        const deviceId = request.headers.get("X-Yinwyr-Device") ?? "";
        const tokenHash = request.headers.get("X-Yinwyr-Session-Token") ?? "";
        if (!/^[0-9a-f]{64}$/.test(accountId) || !/^[0-9a-f]{32}$/.test(deviceId) ||
            (tokenHash !== "" && !/^[0-9a-f]{64}$/.test(tokenHash)))
          return new Response(null, { status: 400 });
        for (const ws of this.ctx.getWebSockets()) {
          const lease = readLeaseAttachment(ws);
          if (!lease || lease.accountId !== accountId || lease.deviceId !== deviceId) continue;
          if (tokenHash && lease.tokenHash !== tokenHash) continue;
          try { ws.close(1008, "session revoked"); } catch { /* stale socket */ }
        }
        return new Response(null, { status: 204 });
      }

      // Worker-internal full purge when an account is retired (op 8).
      if (url.pathname === "/purge" && request.method === "POST") {
        for (const ws of this.ctx.getWebSockets()) {
          try { ws.close(1008, "account retired"); } catch { /* stale socket */ }
        }
        this.ctx.storage.sql.exec("DELETE FROM inbox_items");
        this.ctx.storage.sql.exec("DELETE FROM delivery_dedup");
        this.ctx.storage.sql.exec("UPDATE mailbox_meta SET next_sequence = 1, write_cap_hash = NULL, bytes_stored = 0 WHERE id = 1");
        await this.ctx.storage.deleteAlarm();
        return new Response(null, { status: 204, headers: { "Cache-Control": "no-store" } });
      }

      // Worker-internal wake for call invites. No payload or sender metadata.
      if (url.pathname === "/wake" && request.method === "POST") {
        for (const { socket: ws } of this.liveSockets(nowSec)) {
          try { ws.send("wake"); } catch { /* stale socket */ }
        }
        return new Response(null, { status: 204 });
      }

      if (request.method !== "POST") {
        return new Response("Method not allowed", { status: 405 });
      }

      const body = new Uint8Array(await request.arrayBuffer());

      if (url.pathname === "/put" || url.pathname==="/owner-put") {
        const authorizedControl = request.headers.get("X-Yinwyr-Priority") === "control";
        const out = await this.handlePut(body, nowSec, request.headers.get("X-Write-Cap-Hash") ?? "",
          url.pathname === "/owner-put", authorizedControl);
        return new Response(out, { status: 200, headers: { "Content-Type": "application/cbor", "Cache-Control": "no-store" } });
      }

      if (url.pathname === "/pull") {
        const out = this.handlePull(body, nowSec);
        return new Response(out, { status: 200, headers: { "Content-Type": "application/cbor", "Cache-Control": "no-store" } });
      }

      if (url.pathname === "/ack") {
        const out = this.handleAck(body);
        return new Response(out, { status: 200, headers: { "Content-Type": "application/cbor", "Cache-Control": "no-store" } });
      }

      return new Response("Not found", { status: 404, headers: { "Cache-Control": "no-store" } });
    } catch (err) {
      if (err instanceof ApiError) {
        const headers: Record<string, string> = { "Content-Type": "application/json", "Cache-Control": "no-store" };
        if (err.retryAfterSeconds) headers["Retry-After"] = String(err.retryAfterSeconds);
        return new Response(JSON.stringify({ error: err.code, message: err.message }), {
          status: err.status,
          headers,
        });
      }
      return new Response(JSON.stringify({ error: "internal" }), { status: 500, headers: { "Cache-Control": "no-store" } });
    }
  }

  override async alarm(): Promise<void> {
    this.ensureSchema();
    const nowSec = Math.floor(Date.now() / 1000);
    this.liveSockets(nowSec);
    this.ctx.storage.sql.exec("DELETE FROM inbox_items WHERE expires_at <= ?", nowSec);
    this.ctx.storage.sql.exec("DELETE FROM delivery_dedup WHERE expires_at <= ?", nowSec);
    const sumRow = this.ctx.storage.sql
      .exec<{ total: number }>("SELECT COALESCE(SUM(length(ciphertext)), 0) as total FROM inbox_items")
      .one();
    this.ctx.storage.sql.exec("UPDATE mailbox_meta SET bytes_stored = ? WHERE id = 1", sumRow.total);
    // Keep purging as long as anything remains. Without this, a quiet mailbox keeps
    // expired ciphertext until the next put arms another alarm.
    const remaining = this.ctx.storage.sql
      .exec<{ next: number | null }>(
        "SELECT MIN(expires_at) AS next FROM (SELECT expires_at FROM inbox_items UNION ALL SELECT expires_at FROM delivery_dedup)")
      .one();
    let nextAlarm: number | null = null;
    if (remaining.next !== null) {
      // The 60 second floor keeps many short-lived rows from scheduling an alarm storm.
      nextAlarm = Math.max(Date.now() + 60_000, remaining.next * 1000);
    }
    const socketExpiry = this.nextSocketExpiry(nowSec);
    if (socketExpiry !== null) {
      const socketAlarm = Math.max(Date.now() + 1_000, socketExpiry * 1000);
      nextAlarm = nextAlarm === null ? socketAlarm : Math.min(nextAlarm, socketAlarm);
    }
    if (nextAlarm !== null) await this.ctx.storage.setAlarm(nextAlarm);
  }

  private liveSockets(nowSec: number): Array<{ socket: WebSocket; lease: SocketLease }> {
    const list: Array<{ socket: WebSocket; lease: SocketLease }> = [];
    for (const socket of this.ctx.getWebSockets()) {
      const lease = readLeaseAttachment(socket);
      if (!lease || lease.expiresAt <= nowSec) {
        try { socket.close(1008, "session expired"); } catch { /* stale socket */ }
        continue;
      }
      list.push({ socket, lease });
    }
    list.sort((left, right) => left.lease.acceptedAt - right.lease.acceptedAt);
    return list;
  }

  private nextSocketExpiry(nowSec: number): number | null {
    let next: number | null = null;
    for (const socket of this.ctx.getWebSockets()) {
      const lease = readLeaseAttachment(socket);
      if (!lease || lease.expiresAt <= nowSec) continue;
      if (next === null || lease.expiresAt < next) next = lease.expiresAt;
    }
    return next;
  }

  private async armSocketAlarm(expiresAt: number): Promise<void> {
    const candidate = Math.max(Date.now() + 1_000, expiresAt * 1000);
    const existing = await this.ctx.storage.getAlarm();
    if (existing === null || candidate < existing) await this.ctx.storage.setAlarm(candidate);
  }

  override webSocketMessage(_ws: WebSocket, _message: string | ArrayBuffer): void {
    // Sockets are receive-only wake hints; client state changes use HTTPS POST.
  }

  private async handlePut(body: Uint8Array, nowSec: number, expectedCapHash: string, owner = false,
    authorizedControl = false): Promise<Uint8Array> {
    const fields = decodeCborIntMap(body);
    const writeCap = fields.get(2);
    const deliveryIdBytes = fields.get(owner?2:3);
    const ciphertext = fields.get(owner?3:4);
    const digest = fields.get(owner?4:5);
    const expiresAt = fields.get(owner?5:6);
    // The envelope field is submitted by the sender and is not an authority
    // label. Only an authenticated Worker route may request reserved capacity.
    const isControl = owner || authorizedControl;

    if (
      (!owner && (!(writeCap instanceof Uint8Array) || writeCap.length !== 32)) ||
      (owner && fields.size!==5) ||
      !(deliveryIdBytes instanceof Uint8Array) ||
      deliveryIdBytes.length !== 16 ||
      !(ciphertext instanceof Uint8Array) ||
      ciphertext.length > LIMITS.maxEnvelopeBytes ||
      !(digest instanceof Uint8Array) ||
      digest.length !== 48 ||
      typeof expiresAt !== "number" ||
      // NaN/Infinity/fractional expiries would store NULL or a non-integer fence.
      !Number.isSafeInteger(expiresAt)
    ) {
      throw new ApiError(400, "invalid_put", "Invalid inbox envelope fields.");
    }

    if(!owner) {
      if(!(writeCap instanceof Uint8Array)||!/^[0-9a-f]{64}$/.test(expectedCapHash)||toHex(await sha256(writeCap))!==expectedCapHash)
        throw new ApiError(403,"invalid_capability","Mailbox write capability rejected.");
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
      .exec<{ digest: ArrayBuffer; sequence: number }>(
        "SELECT digest, sequence FROM delivery_dedup WHERE delivery_id = ?", deliveryIdHex)
      .toArray();
    if (existingDedup.length > 0) {
      const prevHex = toHex(new Uint8Array(existingDedup[0]!.digest));
      if (prevHex === toHex(digest)) {
        // A duplicate returns the originally accepted sequence, not a fabricated
        // one, so a sender's ordering view stays truthful (0 for legacy rows).
        return encodeCbor(new Map<number, number>([[1, existingDedup[0]!.sequence]]));
      }
      throw new ApiError(409, "delivery_conflict", "Same delivery_id with different ciphertext digest.");
    }

    const meta = this.ctx.storage.sql
      .exec<{ next_sequence: number; bytes_stored: number }>("SELECT next_sequence, bytes_stored FROM mailbox_meta WHERE id = 1")
      .one();
    const countRow = this.ctx.storage.sql
      .exec<{ cnt: number }>("SELECT COUNT(*) as cnt FROM inbox_items")
      .one();

    const ordinaryItemLimit = Math.floor(LIMITS.maxMailboxItems * (1 - LIMITS.controlReserveRatio));
    const ordinaryByteLimit = Math.floor(LIMITS.maxMailboxBytes * (1 - LIMITS.controlReserveRatio));
    const itemLimit = isControl ? LIMITS.maxMailboxItems : ordinaryItemLimit;
    const byteLimit = isControl ? LIMITS.maxMailboxBytes : ordinaryByteLimit;
    if (countRow.cnt >= itemLimit) {
      throw new ApiError(503, "mailbox_full", "Recipient mailbox queue full.", 60);
    }
    if (meta.bytes_stored + ciphertext.length > byteLimit) {
      throw new ApiError(503, "mailbox_bytes_full", "Recipient mailbox byte limit reached.", 60);
    }

    // Per-capability pending cap: one sender (or one leaked capability) cannot
    // fill the recipient's whole mailbox, including with future-epoch
    // envelopes the client cannot acknowledge-process yet.
    if (!owner && /^[0-9a-f]{64}$/.test(expectedCapHash)) {
      const pending = this.ctx.storage.sql
        .exec<{ cnt: number; bytes: number }>(
          "SELECT COUNT(*) AS cnt, COALESCE(SUM(length(ciphertext)),0) AS bytes FROM inbox_items WHERE cap_hash = ? AND expires_at > ?",
          expectedCapHash, nowSec)
        .one();
      if (pending.cnt >= LIMITS.maxPendingPerCapability ||
        pending.bytes + ciphertext.length > LIMITS.maxPendingBytesPerCapability) {
        throw new ApiError(503, "mailbox_sender_full", "Too many undelivered messages from this sender.", 60);
      }
    }

    const seq = meta.next_sequence;
    this.ctx.storage.sql.exec(
      "INSERT INTO inbox_items(sequence, delivery_id, digest, ciphertext, is_control, expires_at, cap_hash) VALUES(?, ?, ?, ?, ?, ?, ?)",
      seq,
      deliveryIdHex,
      digest,
      ciphertext,
      isControl ? 1 : 0,
      boundedExpiry,
      owner ? null : expectedCapHash
    );
    this.ctx.storage.sql.exec(
      "INSERT INTO delivery_dedup(delivery_id, digest, expires_at, sequence) VALUES(?, ?, ?, ?)",
      deliveryIdHex,
      digest,
      nowSec + LIMITS.envelopeTtlSeconds,
      seq
    );
    this.ctx.storage.sql.exec(
      "UPDATE mailbox_meta SET next_sequence = ?, bytes_stored = bytes_stored + ? WHERE id = 1",
      seq + 1,
      ciphertext.length
    );

    // Move the alarm earlier when this item expires sooner than the existing schedule.
    // A later expiry must not push the existing alarm out.
    const candidateAlarm = Math.max(Date.now() + 60_000, boundedExpiry * 1000);
    const existingAlarm = await this.ctx.storage.getAlarm();
    if (existingAlarm === null || candidateAlarm < existingAlarm) {
      await this.ctx.storage.setAlarm(candidateAlarm);
    }

    // Wake connected hibernated sockets with an opaque hint (no metadata).
    for (const { socket: ws } of this.liveSockets(nowSec)) {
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
    let totalBytes = 9; // Reserve the maximum CBOR array header size.
    for (const r of rows) {
      const ct = new Uint8Array(r.ciphertext);

      const delIdBytes = new Uint8Array(r.delivery_id.length / 2);
      for (let i = 0; i < delIdBytes.length; i++) {
        delIdBytes[i] = parseInt(r.delivery_id.slice(i * 2, i * 2 + 2), 16);
      }

      const entry = new Map<number, CborValue>([
          [1, delIdBytes],
          [2, r.sequence],
          [3, ct],
          [4, new Uint8Array(r.digest)],
          [5, r.expires_at],
        ]);
      totalBytes += encodeCbor(entry).length;
      if (totalBytes > LIMITS.maxPullBytes) break;
      list.push(entry);
    }

    return encodeCbor(list);
  }

  private handleAck(body: Uint8Array): Uint8Array {
    const fields = decodeCborIntMap(body);
    const ids = fields.get(2);
    if (!Array.isArray(ids) || ids.length > LIMITS.maxPullItems ||
        ids.some(id => !(id instanceof Uint8Array) || id.length !== 16)) {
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

function readSocketLease(request: Request, nowSec: number): SocketLease | null {
  const expiresAt = Number(request.headers.get("X-Yinwyr-Session-Expires"));
  const tokenHash = request.headers.get("X-Yinwyr-Session-Token") ?? "";
  const accountId = request.headers.get("X-Yinwyr-Account") ?? "";
  const deviceId = request.headers.get("X-Yinwyr-Device") ?? "";
  if (!Number.isSafeInteger(expiresAt) || expiresAt <= nowSec ||
      !/^[0-9a-f]{64}$/.test(tokenHash) || !/^[0-9a-f]{64}$/.test(accountId) ||
      !/^[0-9a-f]{32}$/.test(deviceId))
    return null;
  return { expiresAt, tokenHash, accountId, deviceId, acceptedAt: nowSec };
}

function readLeaseAttachment(socket: WebSocket): SocketLease | null {
  let value: unknown;
  try { value = socket.deserializeAttachment(); } catch { return null; }
  if (!value || typeof value !== "object") return null;
  const lease = value as Partial<SocketLease>;
  if (typeof lease.expiresAt !== "number" || !Number.isSafeInteger(lease.expiresAt) ||
      typeof lease.tokenHash !== "string" || !/^[0-9a-f]{64}$/.test(lease.tokenHash) ||
      typeof lease.accountId !== "string" || !/^[0-9a-f]{64}$/.test(lease.accountId) ||
      typeof lease.deviceId !== "string" || !/^[0-9a-f]{32}$/.test(lease.deviceId) ||
      typeof lease.acceptedAt !== "number")
    return null;
  return lease as SocketLease;
}
