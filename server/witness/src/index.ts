import { decodeCbor, decodeCborIntMap, encodeCbor, type CborValue } from "../../src/cbor.js";

interface WitnessEnv {
  YINWYR_WITNESS_BURST: RateLimit;
  YINWYR_WITNESS_DB: D1Database;
  YINWYR_MAIN_ORIGIN: string;
  YINWYR_WITNESS_SEED_B64?: string;
}

interface VerifiedHead {
  accountId: Uint8Array;
  recoveryGeneration: number;
  sequence: number;
  headDigest: Uint8Array;
  deletionFloor: number;
  isRetired: boolean;
}

interface WitnessHeadRow {
  recovery_generation: number;
  sequence: number;
  head_digest: string;
  deletion_floor: number;
  is_retired: number;
}

const MAX_REQUEST_BYTES = 1024;
const MAX_CONTROL_RECORDS = 4096;
const MAX_CONTROL_RECORD_BYTES = 131072;
const MAX_CONTROL_LOG_BYTES = 16_000_000;
const PAGE_LIMIT = 32;
const MAX_PAGES = 128;
const MAX_BATCH_ENTRIES = 8;
const BATCH_LOOKUP_CONCURRENCY = 4;
const BATCH_OK = 0;
const BATCH_ACCOUNT_NOT_FOUND = 1;
const BATCH_LOG_VERIFICATION_FAILED = 2;
const BATCH_HEAD_MISMATCH = 3;
const BATCH_UPSTREAM_UNAVAILABLE = 4;
const BATCH_HIGH_WATER_CONFLICT = 5;

const PROTECTED_HEADER = encodeCbor(new Map<number, CborValue>([
  [1, -48],
  [2, [-65537, -65538]],
  [-65537, 1001],
  [-65538, 1],
]));

const CONTROL_AAD_PREFIX = new TextEncoder().encode("yinwyr-control-v1");
const WITNESS_BODY_PREFIX = new TextEncoder().encode("YINWYR-WITNESS-V1");

// Cache the imported signing key within an isolate.
let cachedSeedB64: string | null = null;
let cachedSigningKey: CryptoKey | null = null;

function toHex(bytes: Uint8Array): string {
  let s = "";
  for (let i = 0; i < bytes.length; i++) s += bytes[i]!.toString(16).padStart(2, "0");
  return s;
}

function equalBytes(a: Uint8Array, b: Uint8Array): boolean {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a[i]! ^ b[i]!;
  return diff === 0;
}

function fromBase64(b64: string): Uint8Array {
  const bin = atob(b64.trim());
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}

function isBytes(value: CborValue | undefined, length: number): value is Uint8Array {
  return value instanceof Uint8Array && value.length === length;
}

function isNatural(value: CborValue | undefined): value is number {
  return typeof value === "number" && Number.isSafeInteger(value) && value >= 0;
}

function writeU64Be(target: Uint8Array, offset: number, value: number): void {
  let v = BigInt(value);
  for (let i = 7; i >= 0; i--) {
    target[offset + i] = Number(v & 0xffn);
    v >>= 8n;
  }
}

async function getSigningKey(env: WitnessEnv): Promise<CryptoKey> {
  const seedB64 = env.YINWYR_WITNESS_SEED_B64?.trim();
  if (!seedB64) throw new Error("Witness signing seed is not configured.");
  if (cachedSigningKey && cachedSeedB64 === seedB64) return cachedSigningKey;

  const seed = fromBase64(seedB64);
  if (seed.length !== 32) throw new Error("Witness signing seed must be 32 bytes.");

  // Try raw-seed first; fall back to RFC 9881/PKCS#8 seed wrapping if required by runtime.
  let key: CryptoKey;
  try {
    key = await crypto.subtle.importKey("raw-seed", seed, "ML-DSA-44", false, ["sign"]);
  } catch {
    const pkcs8Prefix = new Uint8Array([
      0x30, 0x34, 0x02, 0x01, 0x00, 0x30, 0x0b, 0x06, 0x09,
      0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x03, 0x11,
      0x04, 0x22, 0x80, 0x20,
    ]);
    const pkcs8 = new Uint8Array(pkcs8Prefix.length + seed.length);
    pkcs8.set(pkcs8Prefix, 0);
    pkcs8.set(seed, pkcs8Prefix.length);
    key = await crypto.subtle.importKey("pkcs8", pkcs8, "ML-DSA-44", false, ["sign"]);
  }
  cachedSeedB64 = seedB64;
  cachedSigningKey = key;
  return key;
}

async function sha384(data: Uint8Array): Promise<Uint8Array> {
  return new Uint8Array(await crypto.subtle.digest("SHA-384", data));
}

async function verifyMlDsa44(pub: Uint8Array, sig: Uint8Array, message: Uint8Array): Promise<boolean> {
  try {
    const key = await crypto.subtle.importKey("raw-public", pub, "ML-DSA-44", false, ["verify"]);
    return await crypto.subtle.verify("ML-DSA-44", key, sig, message);
  } catch {
    return false;
  }
}

async function readBounded(body: ReadableStream<Uint8Array> | null, maxBytes: number): Promise<Uint8Array | null> {
  if (!body) return null;
  const reader = body.getReader();
  const chunks: Uint8Array[] = [];
  let total = 0;
  while (true) {
    const { done, value } = await reader.read();
    if (done) break;
    total += value.byteLength;
    if (total > maxBytes) {
      await reader.cancel();
      return null;
    }
    chunks.push(value);
  }
  const out = new Uint8Array(total);
  let offset = 0;
  for (const c of chunks) {
    out.set(c, offset);
    offset += c.byteLength;
  }
  return out;
}

async function fetchControlLog(origin: string, accountId: Uint8Array): Promise<Uint8Array[] | null> {
  const records: Uint8Array[] = [];
  let totalBytes = 0;
  let after = 0;
  const lookupUrl = `${origin.replace(/\/+$/, "")}/v1/lookup`;

  for (let page = 0; page < MAX_PAGES; page++) {
    const reqBody = encodeCbor(new Map<number, CborValue>([
      [1, accountId],
      [3, after],
      [4, PAGE_LIMIT],
    ]));
    const resp = await fetch(lookupUrl, {
      method: "POST",
      headers: { "Content-Type": "application/cbor" },
      body: reqBody,
      redirect: "manual",
      signal: AbortSignal.timeout(8000),
    });
    if (resp.status !== 200) {
      await resp.body?.cancel();
      return resp.status === 404 && records.length === 0 ? [] : null;
    }

    const raw = await readBounded(resp.body, PAGE_LIMIT * MAX_CONTROL_RECORD_BYTES + 4096);
    if (!raw) return null;
    const map = decodeCborIntMap(raw);
    const items = map.get(1);
    const nextOffset = map.get(2);
    const hasMore = map.get(3);
    if (map.size !== 3 || !Array.isArray(items) || items.length > PAGE_LIMIT ||
        !isNatural(nextOffset) || (hasMore !== 0 && hasMore !== 1)) {
      return null;
    }
    if (nextOffset !== after + items.length || (hasMore === 1 && items.length === 0)) return null;
    if (items.length > MAX_CONTROL_RECORDS - records.length) return null;

    for (const item of items) {
      if (!(item instanceof Uint8Array) || item.length === 0 || item.length > MAX_CONTROL_RECORD_BYTES) return null;
      if (item.length > MAX_CONTROL_LOG_BYTES - totalBytes) return null;
      totalBytes += item.length;
      records.push(item);
    }
    after = nextOffset;
    if (hasMore === 0) return records;
  }
  return null;
}

async function verifyControlLog(accountId: Uint8Array, records: Uint8Array[], expectedPrior?: WitnessHeadRow | null): Promise<VerifiedHead | null> {
  if (records.length === 0) return null;

  let recoveryPub: Uint8Array | null = null;
  let adminPub: Uint8Array | null = null;
  let noRecovery = false;
  let gen = 0;
  let seq = 0;
  let prevDigest: Uint8Array = new Uint8Array(0);
  let floor = 0;
  let retired = false;
  let matchedPrior = !expectedPrior;

  const aad = new Uint8Array(CONTROL_AAD_PREFIX.length + 32);
  aad.set(CONTROL_AAD_PREFIX, 0);
  aad.set(accountId, CONTROL_AAD_PREFIX.length);

  for (let i = 0; i < records.length; i++) {
    if (retired) return null;
    const cose = records[i]!;
    if (cose.length < 64 || cose.length > MAX_CONTROL_RECORD_BYTES || cose[0] !== 0xd2) return null;

    let arr: CborValue;
    try {
      arr = decodeCbor(cose.subarray(1));
    } catch {
      return null;
    }
    if (!Array.isArray(arr) || arr.length !== 4) return null;
    const [protectedBytes, unprotected, payload, signature] = arr;
    if (!(protectedBytes instanceof Uint8Array) || !equalBytes(protectedBytes, PROTECTED_HEADER) ||
        !(unprotected instanceof Map) || unprotected.size !== 0 ||
        !(payload instanceof Uint8Array) || !isBytes(signature, 2420)) {
      return null;
    }

    let f: Map<number, CborValue>;
    try {
      f = decodeCborIntMap(payload);
    } catch {
      return null;
    }

    const op = f.get(1);
    const recAccount = f.get(2);
    const recGen = f.get(3);
    const recSeq = f.get(4);
    const recPrev = f.get(5);
    const recFloorProto = f.get(6);
    const recRecovery = f.get(7);
    const recAdmin = f.get(8);
    const recDeletionFloor = f.get(16);

    const recNoRecovery = f.get(21);
    if (recNoRecovery !== undefined && recNoRecovery !== true) return null;
    const isNoRecovery: boolean = i === 0 ? recNoRecovery === true : noRecovery;
    if (i > 0 && isNoRecovery !== (recNoRecovery === true)) return null;
    if (!isNatural(op) || op < 1 || op > 10 || !isBytes(recAccount, 32) || !equalBytes(recAccount, accountId) ||
        !isNatural(recGen) || !isNatural(recSeq) || !(recPrev instanceof Uint8Array) || recFloorProto !== 1 ||
        !isBytes(recRecovery, isNoRecovery ? 0 : 1312) || !isBytes(recAdmin, 1312)) {
      return null;
    }

    const sigStructure = encodeCbor(["Signature1", protectedBytes, aad, payload]);

    if (i === 0) {
      if (op !== 1 || recGen !== 1 || recSeq !== 0 || recPrev.length !== 0 || (!isNoRecovery && equalBytes(recRecovery, recAdmin))) {
        return null;
      }
      const genFloor = f.get(16);
      if (genFloor !== 0 || f.get(14) !== false || f.get(15) !== 0) return null;
      const genesisSigner = isNoRecovery ? recAdmin : recRecovery;
      if (!await verifyMlDsa44(genesisSigner, signature, sigStructure)) return null;
      noRecovery = isNoRecovery;
      recoveryPub = recRecovery;
      adminPub = recAdmin;
      gen = 1;
      seq = 0;
      floor = 0;
    } else {
      if (!recoveryPub || !adminPub || !equalBytes(recPrev, prevDigest) || !equalBytes(recRecovery, recoveryPub)) {
        return null;
      }
      if (op === 1) return null;

      if (op === 9) {
        if (noRecovery) return null;
        if (recGen !== gen + 1 || recSeq !== 0 || equalBytes(recAdmin, recoveryPub)) return null;
        if (!await verifyMlDsa44(recoveryPub, signature, sigStructure)) return null;
        if (recDeletionFloor !== undefined) {
          if (!isNatural(recDeletionFloor) || recDeletionFloor < floor) return null;
          floor = recDeletionFloor;
        }
        adminPub = recAdmin;
        gen = recGen;
        seq = 0;
      } else {
        if (recGen !== gen || recSeq !== seq + 1 || !equalBytes(recAdmin, adminPub)) return null;
        if (!await verifyMlDsa44(adminPub, signature, sigStructure)) return null;

        if (op === 4) {
          const nextAdmin = f.get(12);
          const acceptance = f.get(13);
          if (!isBytes(nextAdmin, 1312) || !isBytes(acceptance, 2420) || (!noRecovery && equalBytes(nextAdmin, recoveryPub))) {
            return null;
          }
          const acceptMsg = encodeCbor(new Map<number, CborValue>([
            [1, "yinwyr-admin-accept-v1"],
            [2, accountId],
            [3, recGen],
            [4, recSeq],
            [5, prevDigest],
          ]));
          if (!await verifyMlDsa44(nextAdmin, acceptance, acceptMsg)) return null;
          adminPub = nextAdmin;
        }

        if (recDeletionFloor !== undefined) {
          if (!isNatural(recDeletionFloor) || recDeletionFloor < floor) return null;
          floor = recDeletionFloor;
        } else if (op === 7) {
          return null;
        }

        seq = recSeq;
        if (op === 8) retired = true;
      }
    }

    prevDigest = await sha384(cose);
    if (expectedPrior && gen === expectedPrior.recovery_generation && seq === expectedPrior.sequence) {
      if (toHex(prevDigest) !== expectedPrior.head_digest) return null;
      matchedPrior = true;
    }
  }

  if (!matchedPrior) return null;

  return {
    accountId,
    recoveryGeneration: gen,
    sequence: seq,
    headDigest: prevDigest,
    deletionFloor: floor,
    isRetired: retired,
  };
}

function isRowCompatible(existing: WitnessHeadRow, next: VerifiedHead, nextHex: string): boolean {
  if (existing.is_retired === 1) {
    return next.isRetired &&
      existing.recovery_generation === next.recoveryGeneration &&
      existing.sequence === next.sequence &&
      existing.deletion_floor === next.deletionFloor &&
      existing.head_digest === nextHex;
  }
  if (next.deletionFloor < existing.deletion_floor) return false;
  if (next.recoveryGeneration < existing.recovery_generation) return false;
  if (next.recoveryGeneration === existing.recovery_generation) {
    if (next.sequence < existing.sequence) return false;
    if (next.sequence === existing.sequence && existing.head_digest !== nextHex) return false;
  }
  return true;
}

async function advanceHighWater(db: D1Database, head: VerifiedHead, nowSec: number): Promise<boolean> {
  const accountHex = toHex(head.accountId);
  const headHex = toHex(head.headDigest);
  const retiredFlag = head.isRetired ? 1 : 0;

  await db.prepare(
    `INSERT INTO witness_heads (account_id, recovery_generation, sequence, head_digest, deletion_floor, is_retired, updated_at)
     VALUES (?, ?, ?, ?, ?, ?, ?)
     ON CONFLICT(account_id) DO UPDATE SET
       recovery_generation = excluded.recovery_generation,
       sequence = excluded.sequence,
       head_digest = excluded.head_digest,
       deletion_floor = excluded.deletion_floor,
       is_retired = excluded.is_retired,
       updated_at = excluded.updated_at
     WHERE witness_heads.is_retired = 0
       AND excluded.deletion_floor >= witness_heads.deletion_floor
       AND (
         excluded.recovery_generation > witness_heads.recovery_generation
         OR (excluded.recovery_generation = witness_heads.recovery_generation AND excluded.sequence > witness_heads.sequence)
         OR (excluded.recovery_generation = witness_heads.recovery_generation AND excluded.sequence = witness_heads.sequence
             AND excluded.head_digest = witness_heads.head_digest AND excluded.is_retired >= witness_heads.is_retired)
       )`
  ).bind(accountHex, head.recoveryGeneration, head.sequence, headHex, head.deletionFloor, retiredFlag, nowSec).run();

  const current = await db.prepare(
    "SELECT recovery_generation, sequence, head_digest, deletion_floor, is_retired FROM witness_heads WHERE account_id = ?"
  ).bind(accountHex).first<WitnessHeadRow>();
  if (!current) return false;
  return isRowCompatible(current, head, headHex) &&
    current.recovery_generation === head.recoveryGeneration &&
    current.sequence === head.sequence &&
    current.head_digest === headHex &&
    current.deletion_floor === head.deletionFloor;
}

function encodeWitnessBody(head: VerifiedHead, nonce: Uint8Array, timestampSec: number): Uint8Array {
  // The archive head stays empty until it can be verified independently.
  const out = new Uint8Array(17 + 32 + 8 + 8 + 48 + 8 + 1 + 16 + 8);
  let off = 0;
  out.set(WITNESS_BODY_PREFIX, off); off += 17;
  out.set(head.accountId, off); off += 32;
  writeU64Be(out, off, head.recoveryGeneration); off += 8;
  writeU64Be(out, off, head.sequence); off += 8;
  out.set(head.headDigest, off); off += 48;
  writeU64Be(out, off, head.deletionFloor); off += 8;
  out[off++] = 0; // empty archiveHeadDigest TLS varint vector
  out.set(nonce, off); off += 16;
  writeU64Be(out, off, timestampSec);
  return out;
}

function cborResponse(status: number, body: Uint8Array): Response {
  return new Response(body, {
    status,
    headers: { "Content-Type": "application/cbor", "Cache-Control": "no-store" },
  });
}

function textResponse(status: number, message: string): Response {
  return new Response(message, {
    status,
    headers: { "Content-Type": "text/plain; charset=utf-8", "Cache-Control": "no-store" },
  });
}

interface HeadOutcome {
  status: number;
  head?: VerifiedHead;
  nowSec?: number;
}

// One account, verified from the operator's own control log. The batch route runs this once
// per entry, so an entry that fails never stands in for an entry that passed.
async function verifyAccountHead(env: WitnessEnv, accountId: Uint8Array, expectedHead: Uint8Array): Promise<HeadOutcome> {
  let records: Uint8Array[] | null;
  try {
    records = await fetchControlLog(env.YINWYR_MAIN_ORIGIN, accountId);
  } catch {
    return { status: BATCH_UPSTREAM_UNAVAILABLE };
  }
  if (records === null) return { status: BATCH_UPSTREAM_UNAVAILABLE };
  if (records.length === 0) return { status: BATCH_ACCOUNT_NOT_FOUND };
  const accountHex = toHex(accountId);
  const existing = await env.YINWYR_WITNESS_DB.prepare(
    "SELECT recovery_generation, sequence, head_digest, deletion_floor, is_retired FROM witness_heads WHERE account_id = ?"
  ).bind(accountHex).first<WitnessHeadRow>();
  const head = await verifyControlLog(accountId, records, existing);
  if (!head) return { status: existing ? BATCH_HIGH_WATER_CONFLICT : BATCH_LOG_VERIFICATION_FAILED };

  const nowSec = Math.floor(Date.now() / 1000);
  // The recorded head moves even when the caller expected something else, so a stale caller
  // cannot hold the witness row back.
  if (!await advanceHighWater(env.YINWYR_WITNESS_DB, head, nowSec)) return { status: BATCH_HIGH_WATER_CONFLICT };
  if (!equalBytes(head.headDigest, expectedHead)) return { status: BATCH_HEAD_MISMATCH };
  return { status: BATCH_OK, head, nowSec };
}

async function signHead(env: WitnessEnv, head: VerifiedHead, nonce: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const signingKey = await getSigningKey(env);
  return new Uint8Array(await crypto.subtle.sign("ML-DSA-44", signingKey, encodeWitnessBody(head, nonce, nowSec)));
}

// The single-account commitment. A batch entry carries these exact bytes, so a client checks
// every entry with the same decoder and the same signature test.
function encodeHeadCommitment(head: VerifiedHead, nonce: Uint8Array, nowSec: number, sig: Uint8Array): Uint8Array {
  return encodeCbor(new Map<number, CborValue>([
    [1, head.accountId],
    [2, head.recoveryGeneration],
    [3, head.sequence],
    [4, head.headDigest],
    [5, head.deletionFloor],
    [7, nonce],
    [8, nowSec],
    [9, sig],
  ]));
}

async function handleSingleHead(request: Request, env: WitnessEnv): Promise<Response> {
  const raw = await readBounded(request.body, MAX_REQUEST_BYTES);
  if (!raw) return textResponse(400, "Invalid request");

  let reqMap: Map<number, CborValue>;
  try {
    reqMap = decodeCborIntMap(raw);
  } catch {
    return textResponse(400, "Invalid CBOR");
  }

  const accountId = reqMap.get(1);
  const expectedHead = reqMap.get(2);
  const nonce = reqMap.get(3);
  if (reqMap.size !== 3 || !isBytes(accountId, 32) || !isBytes(expectedHead, 48) || !isBytes(nonce, 16)) {
    return textResponse(400, "Invalid witness request");
  }

  const outcome = await verifyAccountHead(env, accountId, expectedHead);
  if (outcome.status === BATCH_ACCOUNT_NOT_FOUND) return textResponse(404, "Account not found");
  if (outcome.status === BATCH_UPSTREAM_UNAVAILABLE) return textResponse(502, "Upstream unavailable");
  if (outcome.status === BATCH_HEAD_MISMATCH) return textResponse(409, "Expected head mismatch");
  if (outcome.status === BATCH_HIGH_WATER_CONFLICT) return textResponse(409, "Control log conflict or rollback detected");
  if (outcome.status !== BATCH_OK || !outcome.head) return textResponse(409, "Control log verification failed");

  const nowSec = outcome.nowSec as number;
  const sig = await signHead(env, outcome.head, nonce, nowSec);
  return cborResponse(200, encodeHeadCommitment(outcome.head, nonce, nowSec, sig));
}

async function handleHeadBatch(request: Request, env: WitnessEnv): Promise<Response> {
  const raw = await readBounded(request.body, MAX_REQUEST_BYTES);
  if (!raw) return textResponse(400, "Invalid request");

  let reqMap: Map<number, CborValue>;
  try {
    reqMap = decodeCborIntMap(raw);
  } catch {
    return textResponse(400, "Invalid CBOR");
  }

  const listed = reqMap.get(1);
  if (reqMap.size !== 1 || !Array.isArray(listed) || listed.length === 0 || listed.length > MAX_BATCH_ENTRIES) {
    return textResponse(400, "Invalid witness batch");
  }

  const entries: Array<{ accountId: Uint8Array; expectedHead: Uint8Array; nonce: Uint8Array }> = [];
  const seen = new Set<string>();
  for (const item of listed) {
    if (!(item instanceof Map) || item.size !== 3) return textResponse(400, "Invalid witness batch entry");
    const accountId = item.get(1);
    const expectedHead = item.get(2);
    const nonce = item.get(3);
    if (!isBytes(accountId, 32) || !isBytes(expectedHead, 48) || !isBytes(nonce, 16)) {
      return textResponse(400, "Invalid witness batch entry");
    }
    // Two entries for one account would move the same row twice and let reply order decide.
    const accountHex = toHex(accountId);
    if (seen.has(accountHex)) return textResponse(400, "Duplicate account in batch");
    seen.add(accountHex);
    entries.push({ accountId, expectedHead, nonce });
  }

  const results: CborValue[] = [];
  // Leave room below the Worker's open-connection limit. Reply in request order.
  for (let start = 0; start < entries.length; start += BATCH_LOOKUP_CONCURRENCY) {
    const group = entries.slice(start, start + BATCH_LOOKUP_CONCURRENCY);
    const outcomes = await Promise.all(group.map(entry =>
      verifyAccountHead(env, entry.accountId, entry.expectedHead)));
    for (const [index, entry] of group.entries()) {
      const outcome = outcomes[index]!;
      if (outcome.status !== BATCH_OK || !outcome.head) {
        results.push(new Map<number, CborValue>([[1, outcome.status], [2, entry.accountId]]));
        continue;
      }
      const nowSec = outcome.nowSec as number;
      const sig = await signHead(env, outcome.head, entry.nonce, nowSec);
      results.push(new Map<number, CborValue>([
        [1, BATCH_OK],
        [2, entry.accountId],
        [3, encodeHeadCommitment(outcome.head, entry.nonce, nowSec, sig)],
      ]));
    }
  }
  return cborResponse(200, encodeCbor(new Map<number, CborValue>([[1, results]])));
}

export default {
  async fetch(request: Request, env: WitnessEnv): Promise<Response> {
    try {
      const url = new URL(request.url);
      if (request.method === "GET" && url.pathname === "/v1/health") {
        return new Response(JSON.stringify({ ok: true, service: "yinwyr-witness" }), {
          status: 200,
          headers: { "Content-Type": "application/json", "Cache-Control": "no-store" },
        });
      }

      const isSingle = url.pathname === "/v1/witness/head";
      const isBatch = url.pathname === "/v1/witness/heads";
      if (!isSingle && !isBatch) {
        return textResponse(404, "Not found");
      }
      if (request.method !== "POST") {
        return textResponse(405, "Method not allowed");
      }
      const ip = request.headers.get("CF-Connecting-IP");
      if (!ip) return textResponse(503, "Witness unavailable");
      // A batch spends one request. MAX_BATCH_ENTRIES bounds the work behind that request.
      const { success } = await env.YINWYR_WITNESS_BURST.limit({ key: ip });
      if (!success) {
        const response = textResponse(429, "Too many requests");
        response.headers.set("Retry-After", "10");
        return response;
      }
      const contentType = request.headers.get("content-type")?.split(";", 1)[0]?.trim().toLowerCase();
      if (contentType !== "application/cbor") {
        return textResponse(415, "Unsupported media type");
      }
      return isBatch ? await handleHeadBatch(request, env) : await handleSingleHead(request, env);
    } catch {
      return textResponse(503, "Witness unavailable");
    }
  },
};
