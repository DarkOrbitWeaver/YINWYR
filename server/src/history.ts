import { DurableObject } from "cloudflare:workers";
import { decodeCborIntMap, encodeCbor } from "./cbor.js";
import { sha384, toHex } from "./crypto.js";
import { ApiError, Env, LIMITS } from "./types.js";

// Per-account encrypted history archive Durable Object (yinwyr-history).
// Stores opaque encrypted chunks and signed manifests only; enforces CAS head and irreversible deletion floor.
export class HistoryArchive extends DurableObject<Env> {
  private schemaReady = false;

  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env);
  }

  private ensureSchema(): void {
    if (this.schemaReady) return;
    this.ctx.storage.sql.exec(`
      CREATE TABLE IF NOT EXISTS archive_meta (
        id INTEGER PRIMARY KEY CHECK (id = 1),
        deletion_floor INTEGER NOT NULL DEFAULT 0,
        active_generation INTEGER NOT NULL DEFAULT 0,
        writer_sequence INTEGER NOT NULL DEFAULT 0,
        head_digest TEXT NOT NULL DEFAULT '',
        bytes_used INTEGER NOT NULL DEFAULT 0
      );
      INSERT OR IGNORE INTO archive_meta(id, deletion_floor, active_generation, writer_sequence, head_digest, bytes_used)
      VALUES(1, 0, 0, 0, '', 0);

      CREATE TABLE IF NOT EXISTS archive_objects (
        object_id TEXT PRIMARY KEY,
        generation INTEGER NOT NULL,
        digest TEXT NOT NULL,
        ciphertext BLOB NOT NULL,
        is_published INTEGER NOT NULL DEFAULT 0,
        created_at INTEGER NOT NULL
      );

      CREATE TABLE IF NOT EXISTS archive_manifests (
        generation INTEGER NOT NULL,
        writer_sequence INTEGER NOT NULL,
        commit_digest TEXT NOT NULL,
        commit_bytes BLOB NOT NULL,
        PRIMARY KEY (generation, writer_sequence)
      );
    `);
    this.schemaReady = true;
  }

  override async fetch(request: Request): Promise<Response> {
    this.ensureSchema();
    const url = new URL(request.url);
    const nowSec = Math.floor(Date.now() / 1000);

    try {
      if (request.method !== "POST") return new Response("Method not allowed", { status: 405 });
      const body = new Uint8Array(await request.arrayBuffer());

      if (url.pathname === "/purge") {
        this.ctx.storage.transactionSync(() => {
          const sql = this.ctx.storage.sql;
          sql.exec("DELETE FROM archive_objects");
          sql.exec("DELETE FROM archive_manifests");
          sql.exec("UPDATE archive_meta SET active_generation = 0, writer_sequence = 0, head_digest = '', bytes_used = 0 WHERE id = 1");
        });
        return new Response(null, { status: 204, headers: { "Cache-Control": "no-store" } });
      }

      let generation=0;
      if(url.pathname!=="/retire") {
        const gen=request.headers.get("X-Archive-Generation"), floor=request.headers.get("X-Archive-Floor");
        if(gen===null||floor===null||!/^[0-9]+$/.test(gen)||!/^[0-9]+$/.test(floor))throw new ApiError(403,"archive_authority","Archive authority required.");
        generation=Number(gen);const deletionFloor=Number(floor);
        if(!Number.isSafeInteger(generation)||!Number.isSafeInteger(deletionFloor)||generation<=deletionFloor)
          throw new ApiError(403,"archive_generation","Archive generation retired.");
        this.applyDeletionFloor(deletionFloor);
        if(["/stage","/publish"].includes(url.pathname)&&decodeCborIntMap(body).get(3)!==generation)
          throw new ApiError(409,"archive_generation","Archive generation mismatch.");
      }
      if (url.pathname === "/stage") {
        const out = await this.handleStage(body, nowSec);
        return new Response(out, { status: 200, headers: { "Content-Type": "application/cbor" } });
      }
      if (url.pathname === "/publish") {
        const out = await this.handlePublish(body);
        return new Response(out, { status: 200, headers: { "Content-Type": "application/cbor" } });
      }
      if (url.pathname === "/head") {
        const head = this.ctx.storage.sql.exec<{ commit_bytes: ArrayBuffer }>(
          "SELECT m.commit_bytes FROM archive_manifests m JOIN archive_meta a ON m.commit_digest = a.head_digest WHERE a.id = 1 AND m.generation > a.deletion_floor AND m.generation=?",generation
        ).toArray()[0];
        if (!head) throw new ApiError(404, "no_head", "No active manifest.");
        return new Response(head.commit_bytes, { headers: { "Content-Type": "application/cbor", "Cache-Control": "no-store" } });
      }
      if (url.pathname === "/read") {
        const out = this.handleRead(body,generation);
        return new Response(out, { status: 200, headers: { "Content-Type": "application/octet-stream", "Cache-Control": "no-store" } });
      }
      if (url.pathname === "/retire") {
        const out = this.handleRetire(body);
        return new Response(out, { status: 200, headers: { "Content-Type": "application/cbor" } });
      }
      return new Response("Not found", { status: 404 });
    } catch (err) {
      if (err instanceof ApiError) {
        return new Response(JSON.stringify({ error: err.code, message: err.message }), {
          status: err.status,
          headers: { "Content-Type": "application/json" },
        });
      }
      return new Response(JSON.stringify({ error: "internal" }), { status: 500 });
    }
  }

  private async handleStage(body: Uint8Array, nowSec: number): Promise<Uint8Array> {
    const fields = decodeCborIntMap(body);
    const objectId = fields.get(2);
    const generation = fields.get(3);
    const ciphertext = fields.get(4);
    const digest = fields.get(5);

    if (
      !(objectId instanceof Uint8Array) ||
      objectId.length !== 16 ||
      typeof generation !== "number" ||
      !(ciphertext instanceof Uint8Array) ||
      !(digest instanceof Uint8Array) ||
      digest.length !== 48
    ) {
      throw new ApiError(400, "invalid_stage", "Invalid staged chunk.");
    }

    if (!Number.isSafeInteger(generation) || ciphertext.length < 16 || ciphertext.length > 262160)
      throw new ApiError(400, "invalid_chunk", "Invalid chunk size or generation.");
    const actualDigest = toHex(await sha384(ciphertext));
    if (actualDigest !== toHex(digest)) throw new ApiError(400, "digest_mismatch", "Chunk digest mismatch.");

    const sql = this.ctx.storage.sql;
    sql.exec("DELETE FROM archive_objects WHERE is_published = 0 AND created_at <= ?", nowSec - 3600);
    const meta = sql.exec<{ deletion_floor: number; active_generation: number }>(
      "SELECT deletion_floor, active_generation FROM archive_meta WHERE id = 1"
    ).one();
    if (generation <= meta.deletion_floor || generation < meta.active_generation)
      throw new ApiError(409, "generation_retired", "Sync generation retired.");
    const existing = sql.exec<{ digest: string; generation: number }>(
      "SELECT digest, generation FROM archive_objects WHERE object_id = ?", toHex(objectId)
    ).toArray()[0];
    if (existing) {
      if (existing.digest !== actualDigest || existing.generation !== generation)
        throw new ApiError(409, "object_conflict", "Object ID already used.");
      return encodeCbor(new Map([[1, 1]]));
    }
    const usage = sql.exec<{ bytes: number; count: number }>(
      "SELECT COALESCE(SUM(length(ciphertext)), 0) AS bytes, count(*) AS count FROM archive_objects"
    ).one();
    if (usage.bytes + ciphertext.length > LIMITS.historyQuotaBytes || usage.count >= 4096)
      throw new ApiError(507, "archive_full", "Archive quota reached.");

    this.ctx.storage.sql.exec(
      `INSERT INTO archive_objects(object_id, generation, digest, ciphertext, is_published, created_at)
       VALUES(?, ?, ?, ?, 0, ?)
       ON CONFLICT(object_id) DO NOTHING`,
      toHex(objectId),
      generation,
      actualDigest,
      ciphertext,
      nowSec
    );

    return encodeCbor(new Map<number, number>([[1, 1]]));
  }

  private async handlePublish(body: Uint8Array): Promise<Uint8Array> {
    const fields = decodeCborIntMap(body);
    const generation = fields.get(3);
    const writerSeq = fields.get(5);
    const parentDigest = fields.get(6);
    const totalBytes = fields.get(11);

    if (
      typeof generation !== "number" ||
      typeof writerSeq !== "number" ||
      !(parentDigest instanceof Uint8Array) ||
      typeof totalBytes !== "number"
    ) {
      throw new ApiError(400, "invalid_publish", "Invalid archive manifest commit.");
    }

    const objectId = fields.get(13);
    const manifest = fields.get(9);
    const manifestDigest = fields.get(10);
    if (!(objectId instanceof Uint8Array) || objectId.length !== 16 || fields.size !== 13 ||
        !(manifest instanceof Uint8Array) || manifest.length !== 137 || !(manifestDigest instanceof Uint8Array) ||
        body.length > 8192 || ![generation, writerSeq, totalBytes].every(Number.isSafeInteger) ||
        toHex(await sha384(manifest)) !== toHex(manifestDigest))
      throw new ApiError(400, "invalid_manifest", "Invalid manifest.");
    const digest = await sha384(body);
    const commitDigest = toHex(digest);
    // Finish all hashing before the synchronous compare-and-swap.
    this.ctx.storage.transactionSync(() => {
      const sql = this.ctx.storage.sql;
      const meta = sql.exec<{ deletion_floor: number; active_generation: number; writer_sequence: number; head_digest: string; bytes_used: number }>(
        "SELECT * FROM archive_meta WHERE id = 1"
      ).one();
      if (generation <= meta.deletion_floor || fields.get(4) !== meta.deletion_floor || generation < meta.active_generation)
        throw new ApiError(409, "generation_retired", "Invalid archive generation.");
      if (meta.head_digest === commitDigest) return;
      if (meta.head_digest !== toHex(parentDigest) || writerSeq !== meta.writer_sequence + 1)
        throw new ApiError(409, "head_conflict", "Archive head changed.");
      const object = sql.exec<{ bytes: number }>(
        "SELECT length(ciphertext) AS bytes FROM archive_objects WHERE object_id = ? AND generation = ? AND is_published = 0",
        toHex(objectId), generation
      ).toArray()[0];
      if (!object || totalBytes !== meta.bytes_used + object.bytes || totalBytes > LIMITS.historyQuotaBytes)
        throw new ApiError(409, "object_mismatch", "Staged object or byte count mismatch.");
      sql.exec("INSERT INTO archive_manifests VALUES(?, ?, ?, ?)", generation, writerSeq, commitDigest, body);
      sql.exec("UPDATE archive_objects SET is_published = 1 WHERE object_id = ?", toHex(objectId));
      sql.exec("UPDATE archive_meta SET active_generation = ?, writer_sequence = ?, head_digest = ?, bytes_used = ? WHERE id = 1",
        generation, writerSeq, commitDigest, totalBytes);
    });
    return encodeCbor(new Map([[1, digest]]));
  }

  private handleRead(body: Uint8Array,generation:number): Uint8Array {
    const fields = decodeCborIntMap(body);
    const objectId = fields.get(2);
    if (!(objectId instanceof Uint8Array) || objectId.length !== 16) {
      throw new ApiError(400, "invalid_read", "Invalid object_id.");
    }

    const meta = this.ctx.storage.sql
      .exec<{ deletion_floor: number }>("SELECT deletion_floor FROM archive_meta WHERE id = 1")
      .one();

    const row = this.ctx.storage.sql
      .exec<{ generation: number; ciphertext: ArrayBuffer }>(
        "SELECT generation, ciphertext FROM archive_objects WHERE object_id = ? AND is_published = 1",
        toHex(objectId)
      )
      .toArray();

    if (row.length === 0 || row[0]!.generation <= meta.deletion_floor || row[0]!.generation!==generation) {
      throw new ApiError(404, "not_found", "Object absent or retired.");
    }

    return new Uint8Array(row[0]!.ciphertext);
  }

  private handleRetire(body: Uint8Array): Uint8Array {
    const fields = decodeCborIntMap(body);
    const newFloor = fields.get(2);
    if (typeof newFloor !== "number" || !Number.isSafeInteger(newFloor) || newFloor<0) {
      throw new ApiError(400, "invalid_retire", "Invalid deletion floor.");
    }

    this.applyDeletionFloor(newFloor);
    return encodeCbor(new Map<number, number>([[1, 1]]));
  }

  private applyDeletionFloor(newFloor:number):void {
    this.ctx.storage.transactionSync(()=>{
      const sql=this.ctx.storage.sql;
      sql.exec("UPDATE archive_meta SET deletion_floor=MAX(deletion_floor,?) WHERE id=1",newFloor);
      sql.exec("UPDATE archive_meta SET active_generation=MAX(active_generation,?),head_digest='',writer_sequence=0,bytes_used=0 WHERE id=1 AND active_generation<=?",newFloor,newFloor);
      sql.exec("DELETE FROM archive_objects WHERE generation<=?",newFloor);
      sql.exec("DELETE FROM archive_manifests WHERE generation<=?",newFloor);
    });
  }
}
