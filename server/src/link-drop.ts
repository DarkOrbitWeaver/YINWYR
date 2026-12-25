import { decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { constantTimeEqual, sha256, toHex } from "./crypto.js";
import type { Env, SessionContext } from "./types.js";
import { ApiError } from "./types.js";

export const LINK_DROP_TTL_SECONDS = 300;
export const MAX_LINK_DROP_INIT_BYTES = 2_048;
export const MAX_LINK_DROP_REQUEST_BYTES = 24_576;
export const MAX_LINK_DROP_REPLY_BYTES = 49_152;
const MAX_ACTIVE_DROPS_PER_ACCOUNT = 3;
const MAX_FAILED_DROP_ATTEMPTS = 5;
const MAX_DROP_LIFETIME_GRACE_SECONDS = 300;

interface LinkDropRow {
  box_id: string;
  mode: "offer" | "join";
  auth_hash: string;
  account_id: string | null;
  approving_device_id: string | null;
  init_envelope: ArrayBuffer | null;
  request_envelope: ArrayBuffer | null;
  reply_envelope: ArrayBuffer | null;
  created_at: number;
  expires_at: number;
  failed_attempts: number;
}

function assertLinkDropEnabled(env: Env): void {
  if (env.YINWYR_ENABLE_LINK !== "true" || env.YINWYR_ENABLE_CONTROL !== "true") {
    throw new ApiError(503, "link_unavailable", "Device linking is unavailable.");
  }
}

function assertExactKeys(fields: Map<number | string, CborValue>, keys: number[]): void {
  if (fields.size !== keys.length || keys.some(k => !fields.has(k))) {
    throw new ApiError(400, "invalid_link_drop", "Malformed link drop request.");
  }
}

function exactBytes(value: CborValue | undefined, length: number): Uint8Array {
  if (!(value instanceof Uint8Array) || value.length !== length) {
    throw new ApiError(400, "invalid_link_drop", "Malformed link drop field.");
  }
  return value;
}

function boundedBytes(value: CborValue | undefined, maxLength: number, minLength = 1): Uint8Array {
  if (!(value instanceof Uint8Array) || value.length < minLength || value.length > maxLength) {
    throw new ApiError(400, "invalid_link_drop", "Link drop payload out of bounds.");
  }
  return value;
}

function toBytes(value: ArrayBuffer): Uint8Array {
  return new Uint8Array(value);
}

async function assertApprovingDevice(env: Env, session: SessionContext, nowSec: number): Promise<void> {
  if (session.scope !== "linked" || !session.tokenHash) {
    throw new ApiError(403, "approving_device_required", "Approving device session required.");
  }
  const row = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT 1 AS ok
     FROM accounts a
     JOIN devices d ON d.account_id = a.account_id
     WHERE a.account_id = ? AND d.device_id = ? AND a.is_retired = 0 AND d.is_revoked = 0
       AND NOT EXISTS (SELECT 1 FROM linked_devices ld WHERE ld.device_id = d.device_id AND ld.account_id = a.account_id)`
  ).bind(session.accountId, session.deviceId).first<{ ok: number }>();
  if (!row || row.ok !== 1) {
    throw new ApiError(403, "approving_device_required", "Only the approving device can link another device.");
  }
  await purgeExpiredLinkDrops(env, nowSec, session.accountId);
}

async function loadAndAuthorizeDrop(
  env: Env,
  boxIdHex: string,
  authToken: Uint8Array,
  nowSec: number
): Promise<LinkDropRow> {
  const drop = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT * FROM link_drops WHERE box_id = ?"
  ).bind(boxIdHex).first<LinkDropRow>();
  if (!drop) {
    throw new ApiError(404, "drop_not_found", "Link code not found or already used.");
  }
  if (drop.expires_at <= nowSec || drop.expires_at - drop.created_at > MAX_DROP_LIFETIME_GRACE_SECONDS) {
    await env.YINWYR_ACCOUNTS.prepare("DELETE FROM link_drops WHERE box_id = ?").bind(boxIdHex).run();
    throw new ApiError(410, "drop_expired", "Link code has expired.");
  }
  const suppliedHash = await sha256(authToken);
  const expectedHash = fromHex(drop.auth_hash);
  if (!constantTimeEqual(suppliedHash, expectedHash)) {
    const bumped = await env.YINWYR_ACCOUNTS.prepare(
      "UPDATE link_drops SET failed_attempts = failed_attempts + 1 WHERE box_id = ? AND failed_attempts < ? RETURNING failed_attempts"
    ).bind(boxIdHex, MAX_FAILED_DROP_ATTEMPTS).first<{ failed_attempts: number }>();
    if (!bumped || bumped.failed_attempts >= MAX_FAILED_DROP_ATTEMPTS) {
      await env.YINWYR_ACCOUNTS.prepare("DELETE FROM link_drops WHERE box_id = ?").bind(boxIdHex).run();
    }
    throw new ApiError(401, "invalid_drop_auth", "Invalid link drop credentials.");
  }
  return drop;
}

function fromHex(hex: string): Uint8Array {
  const out = new Uint8Array(hex.length / 2);
  for (let i = 0; i < out.length; i++) out[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
  return out;
}

export async function purgeExpiredLinkDrops(env: Env, nowSec: number, accountHex?: string): Promise<void> {
  try {
    if (accountHex) {
      await env.YINWYR_ACCOUNTS.prepare(
        "DELETE FROM link_drops WHERE account_id = ? AND expires_at <= ?"
      ).bind(accountHex, nowSec).run();
    } else {
      await env.YINWYR_ACCOUNTS.prepare(
        "DELETE FROM link_drops WHERE box_id IN (SELECT box_id FROM link_drops WHERE expires_at <= ? LIMIT 256)"
      ).bind(nowSec).run();
    }
  } catch (err) {
    if (!(err instanceof Error && /no such table/i.test(err.message))) throw err;
  }
}

// POST /v1/link/drop/create-offer - approving device opens a 5-min encrypted drop.
export async function handleLinkDropCreateOffer(
  env: Env,
  session: SessionContext,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  assertLinkDropEnabled(env);
  const fields = decodeCborIntMap(body);
  assertExactKeys(fields, [1, 2]);
  const boxId = exactBytes(fields.get(1), 16);
  const authHash = exactBytes(fields.get(2), 32);
  await assertApprovingDevice(env, session, nowSec);

  const boxIdHex = toHex(boxId);
  const authHashHex = toHex(authHash);
  const expiresAt = nowSec + LINK_DROP_TTL_SECONDS;
  let inserted = 0;
  try {
    // The cap is part of the INSERT so parallel offers cannot all pass a prior read.
    const result = await env.YINWYR_ACCOUNTS.prepare(
      `INSERT INTO link_drops(box_id, mode, auth_hash, account_id, approving_device_id,
        init_envelope, request_envelope, reply_envelope, created_at, expires_at, failed_attempts)
       SELECT ?, 'offer', ?, ?, ?, NULL, NULL, NULL, ?, ?, 0
        WHERE (SELECT COUNT(*) FROM link_drops WHERE account_id = ? AND expires_at > ?) < ${MAX_ACTIVE_DROPS_PER_ACCOUNT}`
    ).bind(boxIdHex, authHashHex, session.accountId, session.deviceId, nowSec, expiresAt,
      session.accountId, nowSec).run();
    inserted = Number(result.meta?.changes ?? 0);
  } catch (err) {
    if (err instanceof Error && /constraint|unique/i.test(err.message)) {
      throw new ApiError(409, "drop_conflict", "Link code already exists.");
    }
    throw err;
  }
  if (inserted !== 1) {
    throw new ApiError(429, "too_many_link_drops", "Too many active link codes; cancel an existing one first.", 30);
  }
  return encodeCbor(new Map<number, CborValue>([[1, expiresAt]]));
}

// POST /v1/link/drop/create-join - new device opens a 5-min encrypted drop before sign-in.
export async function handleLinkDropCreateJoin(
  env: Env,
  body: Uint8Array,
  nowSec: number,
  admit?: () => Promise<void>
): Promise<Uint8Array> {
  assertLinkDropEnabled(env);
  const fields = decodeCborIntMap(body);
  assertExactKeys(fields, [1, 2, 3]);
  const boxId = exactBytes(fields.get(1), 16);
  const authHash = exactBytes(fields.get(2), 32);
  const initEnvelope = boundedBytes(fields.get(3), MAX_LINK_DROP_INIT_BYTES, 1);
  await admit?.();

  const boxIdHex = toHex(boxId);
  const authHashHex = toHex(authHash);
  const expiresAt = nowSec + LINK_DROP_TTL_SECONDS;
  try {
    await env.YINWYR_ACCOUNTS.prepare(
      `INSERT INTO link_drops(box_id, mode, auth_hash, account_id, approving_device_id,
        init_envelope, request_envelope, reply_envelope, created_at, expires_at, failed_attempts)
       VALUES(?, 'join', ?, NULL, NULL, ?, NULL, NULL, ?, ?, 0)`
    ).bind(boxIdHex, authHashHex, initEnvelope, nowSec, expiresAt).run();
  } catch (err) {
    if (err instanceof Error && /constraint|unique/i.test(err.message)) {
      throw new ApiError(409, "drop_conflict", "Link code already exists.");
    }
    throw err;
  }
  return encodeCbor(new Map<number, CborValue>([[1, expiresAt]]));
}

// POST /v1/link/drop/claim - Approving device scans/enters a join drop and binds it to its account.
export async function handleLinkDropClaim(
  env: Env,
  session: SessionContext,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  assertLinkDropEnabled(env);
  const fields = decodeCborIntMap(body);
  assertExactKeys(fields, [1, 2]);
  const boxIdHex = toHex(exactBytes(fields.get(1), 16));
  const authToken = exactBytes(fields.get(2), 32);
  await assertApprovingDevice(env, session, nowSec);

  const drop = await loadAndAuthorizeDrop(env, boxIdHex, authToken, nowSec);
  if (drop.mode !== "join") {
    throw new ApiError(400, "invalid_drop_mode", "This code expects a new device to join it.");
  }
  if (drop.account_id !== null && drop.account_id !== session.accountId) {
    throw new ApiError(409, "drop_already_claimed", "This link code was already claimed.");
  }
  if (drop.account_id === null) {
    const activeCount = await env.YINWYR_ACCOUNTS.prepare(
      "SELECT COUNT(*) AS n FROM link_drops WHERE account_id = ? AND expires_at > ?"
    ).bind(session.accountId, nowSec).first<{ n: number }>();
    if ((activeCount?.n ?? 0) >= MAX_ACTIVE_DROPS_PER_ACCOUNT) {
      throw new ApiError(429, "too_many_link_drops", "Too many active link codes; cancel an existing one first.", 30);
    }
    const bound = await env.YINWYR_ACCOUNTS.prepare(
      `UPDATE link_drops SET account_id = ?, approving_device_id = ?
       WHERE box_id = ? AND mode = 'join' AND (account_id IS NULL OR account_id = ?) AND expires_at > ?
         AND (SELECT COUNT(*) FROM link_drops WHERE account_id = ? AND expires_at > ?) < ${MAX_ACTIVE_DROPS_PER_ACCOUNT}`
    ).bind(session.accountId, session.deviceId, boxIdHex, session.accountId, nowSec, session.accountId, nowSec).run();
    if ((bound.meta?.changes ?? 0) !== 1) {
      throw new ApiError(409, "drop_already_claimed", "This link code was already claimed.");
    }
  } else if (drop.approving_device_id !== session.deviceId) {
    throw new ApiError(403, "approving_device_required", "This link code is bound to another approving device.");
  }

  const result = new Map<number, CborValue>([
    [1, fromHex(session.accountId)],
    [3, drop.expires_at],
  ]);
  if (drop.init_envelope) result.set(2, toBytes(drop.init_envelope));
  return encodeCbor(result);
}

// POST /v1/link/drop/submit-request - New device posts its E2EE-encrypted LinkRequestPayload.
export async function handleLinkDropSubmitRequest(
  env: Env,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  assertLinkDropEnabled(env);
  const fields = decodeCborIntMap(body);
  assertExactKeys(fields, [1, 2, 3]);
  const boxIdHex = toHex(exactBytes(fields.get(1), 16));
  const authToken = exactBytes(fields.get(2), 32);
  const requestEnvelope = boundedBytes(fields.get(3), MAX_LINK_DROP_REQUEST_BYTES, 1);

  const drop = await loadAndAuthorizeDrop(env, boxIdHex, authToken, nowSec);
  if (drop.reply_envelope) {
    throw new ApiError(409, "drop_already_replied", "This link drop already received an approval.");
  }
  if (drop.mode === "join" && !drop.account_id) {
    throw new ApiError(409, "drop_not_claimed", "Waiting for the approving device to connect.");
  }
  if (drop.request_envelope) {
    if (constantTimeEqual(toBytes(drop.request_envelope), requestEnvelope)) {
      return encodeCbor(new Map<number, CborValue>([[1, drop.expires_at]]));
    }
    throw new ApiError(409, "drop_request_exists", "A link request was already submitted for this code.");
  }
  const updated = await env.YINWYR_ACCOUNTS.prepare(
    `UPDATE link_drops SET request_envelope = ?
     WHERE box_id = ? AND request_envelope IS NULL AND reply_envelope IS NULL AND expires_at > ?`
  ).bind(requestEnvelope, boxIdHex, nowSec).run();
  if ((updated.meta?.changes ?? 0) !== 1) {
    throw new ApiError(409, "drop_state_changed", "Link drop state changed; start again.");
  }
  return encodeCbor(new Map<number, CborValue>([[1, drop.expires_at]]));
}

// POST /v1/link/drop/status-approver - Approving device polls for incoming E2EE request envelope.
export async function handleLinkDropStatusApprover(
  env: Env,
  session: SessionContext,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  assertLinkDropEnabled(env);
  const fields = decodeCborIntMap(body);
  assertExactKeys(fields, [1, 2]);
  const boxIdHex = toHex(exactBytes(fields.get(1), 16));
  const authToken = exactBytes(fields.get(2), 32);
  await assertApprovingDevice(env, session, nowSec);

  const drop = await loadAndAuthorizeDrop(env, boxIdHex, authToken, nowSec);
  if (drop.account_id !== session.accountId || drop.approving_device_id !== session.deviceId) {
    throw new ApiError(403, "drop_scope_mismatch", "Link code does not belong to this approving device.");
  }
  // state: 0 = waiting for new device's request, 1 = request ready, 2 = reply already submitted
  const state = drop.reply_envelope ? 2 : drop.request_envelope ? 1 : 0;
  const result = new Map<number, CborValue>([
    [1, state],
    [3, drop.expires_at],
  ]);
  if (drop.request_envelope) result.set(2, toBytes(drop.request_envelope));
  return encodeCbor(result);
}

// POST /v1/link/drop/submit-reply - Approving device posts E2EE-encrypted ApprovalReturn + OwnerGroupWelcome.
export async function handleLinkDropSubmitReply(
  env: Env,
  session: SessionContext,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  assertLinkDropEnabled(env);
  const fields = decodeCborIntMap(body);
  assertExactKeys(fields, [1, 2, 3]);
  const boxIdHex = toHex(exactBytes(fields.get(1), 16));
  const authToken = exactBytes(fields.get(2), 32);
  const replyEnvelope = boundedBytes(fields.get(3), MAX_LINK_DROP_REPLY_BYTES, 1);
  await assertApprovingDevice(env, session, nowSec);

  const drop = await loadAndAuthorizeDrop(env, boxIdHex, authToken, nowSec);
  if (drop.account_id !== session.accountId || drop.approving_device_id !== session.deviceId) {
    throw new ApiError(403, "drop_scope_mismatch", "Link code does not belong to this approving device.");
  }
  if (!drop.request_envelope) {
    throw new ApiError(409, "drop_missing_request", "No device link request received yet.");
  }
  if (drop.reply_envelope) {
    if (constantTimeEqual(toBytes(drop.reply_envelope), replyEnvelope)) {
      return encodeCbor(new Map<number, CborValue>([[1, drop.expires_at]]));
    }
    throw new ApiError(409, "drop_reply_exists", "An approval reply was already submitted.");
  }
  const updated = await env.YINWYR_ACCOUNTS.prepare(
    `UPDATE link_drops SET reply_envelope = ?
     WHERE box_id = ? AND reply_envelope IS NULL AND expires_at > ?`
  ).bind(replyEnvelope, boxIdHex, nowSec).run();
  if ((updated.meta?.changes ?? 0) !== 1) {
    throw new ApiError(409, "drop_state_changed", "Link drop state changed; start again.");
  }
  return encodeCbor(new Map<number, CborValue>([[1, drop.expires_at]]));
}

// POST /v1/link/drop/poll-new - New device polls for claim or E2EE approval reply (burns drop on consume).
export async function handleLinkDropPollNew(
  env: Env,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  assertLinkDropEnabled(env);
  const fields = decodeCborIntMap(body);
  assertExactKeys(fields, [1, 2, 3]);
  const boxIdHex = toHex(exactBytes(fields.get(1), 16));
  const authToken = exactBytes(fields.get(2), 32);
  const consumeFlag = fields.get(3);
  if (typeof consumeFlag !== "number" || (consumeFlag !== 0 && consumeFlag !== 1)) {
    throw new ApiError(400, "invalid_link_drop", "Invalid consume flag.");
  }

  const drop = await loadAndAuthorizeDrop(env, boxIdHex, authToken, nowSec);
  const result = new Map<number, CborValue>([[3, drop.expires_at]]);

  if (drop.reply_envelope) {
    if (consumeFlag === 1) {
      const deleted = await env.YINWYR_ACCOUNTS.prepare(
        "DELETE FROM link_drops WHERE box_id = ? AND reply_envelope IS NOT NULL AND expires_at > ?"
      ).bind(boxIdHex, nowSec).run();
      if ((deleted.meta?.changes ?? 0) !== 1) {
        throw new ApiError(410, "drop_expired", "Link code has expired or was already consumed.");
      }
    }
    result.set(1, 3); // reply_ready
    result.set(2, toBytes(drop.reply_envelope));
    if (drop.account_id) result.set(4, fromHex(drop.account_id));
    return encodeCbor(result);
  }

  if (drop.mode === "join" && drop.account_id) {
    result.set(1, 1); // claimed_ready_for_request
    result.set(4, fromHex(drop.account_id));
    return encodeCbor(result);
  }

  if (drop.mode === "offer" && !drop.request_envelope) {
    result.set(1, 0); // waiting_for_new_device (safe to return opaque 32B accountId after proving authToken)
    if (drop.account_id) result.set(4, fromHex(drop.account_id));
    return encodeCbor(result);
  }

  result.set(1, 2); // waiting_for_approval
  if (drop.mode === "offer" && drop.account_id) result.set(4, fromHex(drop.account_id));
  return encodeCbor(result);
}

// POST /v1/link/drop/cancel - Either side cancels and deletes the 5-min drop immediately.
export async function handleLinkDropCancel(
  env: Env,
  session: SessionContext | null,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  assertLinkDropEnabled(env);
  const fields = decodeCborIntMap(body);
  assertExactKeys(fields, [1, 2]);
  const boxIdHex = toHex(exactBytes(fields.get(1), 16));
  const authToken = exactBytes(fields.get(2), 32);

  const drop = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT * FROM link_drops WHERE box_id = ?"
  ).bind(boxIdHex).first<LinkDropRow>();
  if (!drop) {
    return encodeCbor(new Map<number, CborValue>([[1, true]]));
  }
  if (drop.expires_at <= nowSec) {
    await env.YINWYR_ACCOUNTS.prepare("DELETE FROM link_drops WHERE box_id = ?").bind(boxIdHex).run();
    return encodeCbor(new Map<number, CborValue>([[1, true]]));
  }
  const suppliedHash = await sha256(authToken);
  const authMatches = constantTimeEqual(suppliedHash, fromHex(drop.auth_hash));
  const sessionMatches = session !== null && drop.account_id !== null &&
    drop.account_id === session.accountId && drop.approving_device_id === session.deviceId;
  if (!authMatches && !sessionMatches) {
    // Count wrong tokens like loadAndAuthorizeDrop so cancel cannot be used as an unlimited guessing oracle.
    const bumped = await env.YINWYR_ACCOUNTS.prepare(
      "UPDATE link_drops SET failed_attempts = failed_attempts + 1 WHERE box_id = ? AND failed_attempts < ? RETURNING failed_attempts"
    ).bind(boxIdHex, MAX_FAILED_DROP_ATTEMPTS).first<{ failed_attempts: number }>();
    if (!bumped || bumped.failed_attempts >= MAX_FAILED_DROP_ATTEMPTS) {
      await env.YINWYR_ACCOUNTS.prepare("DELETE FROM link_drops WHERE box_id = ?").bind(boxIdHex).run();
    }
    throw new ApiError(401, "invalid_drop_auth", "Invalid link drop credentials.");
  }
  await env.YINWYR_ACCOUNTS.prepare("DELETE FROM link_drops WHERE box_id = ?").bind(boxIdHex).run();
  return encodeCbor(new Map<number, CborValue>([[1, true]]));
}
