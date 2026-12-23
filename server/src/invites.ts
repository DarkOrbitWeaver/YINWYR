import { decodeCborIntMap, encodeCbor } from "./cbor.js";
import { sha256, toHex } from "./crypto.js";
import { ApiError, type Env, LIMITS, type SessionContext } from "./types.js";

// Invite IDs: 128 random bits. The server stores only the SHA-256 hash, an
// expiry (1 to 7 days) and a use count. The code a user shares also carries a
// checksum and the owner's recovery fingerprint (client-side encoding), so a
// contact made from it pins the right key. Resolving spends one use atomically
// and answers exactly like an unknown account lookup on any failure.
export async function handleInviteCreate(env: Env, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const days = fields.get(1);
  const maxUses = fields.get(2);
  if (fields.size !== 2 || typeof days !== "number" || !Number.isSafeInteger(days) || days < 1 || days > 7 ||
    typeof maxUses !== "number" || !Number.isSafeInteger(maxUses) || maxUses < 1 || maxUses > 1000) {
    throw new ApiError(400, "invalid_invite", "Supply expiry 1 to 7 days and a use count of 1 to 1000.");
  }
  const code = crypto.getRandomValues(new Uint8Array(16));
  const hashHex = toHex(await sha256(code));
  const expiresAt = nowSec + days * 24 * 3600;
  const stored = await env.YINWYR_ACCOUNTS.prepare(
    `INSERT INTO invite_codes(invite_hash, account_id, expires_at, max_uses, uses, created_at)
     SELECT ?, ?, ?, ?, 0, ?
     WHERE (SELECT COUNT(*) FROM invite_codes WHERE account_id = ? AND expires_at > ? AND uses < max_uses) < ?`
  ).bind(hashHex, session.accountId, expiresAt, maxUses, nowSec, session.accountId, nowSec, LIMITS.maxLiveInvites).run();
  if ((stored.meta?.changes ?? 0) !== 1)
    throw new ApiError(429, "invite_limit", "Too many unused invite codes; wait until one is used or expires.", 24 * 3600);
  return encodeCbor(new Map<number, Uint8Array | number>([[1, code], [2, expiresAt]]));
}

export async function handleInviteRevoke(env: Env, session: SessionContext, body: Uint8Array): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const code = fields.get(1);
  if (fields.size !== 1 || !(code instanceof Uint8Array) || code.length !== 16) {
    throw new ApiError(400, "invalid_invite", "Supply the 16-byte invite code.");
  }
  const hashHex = toHex(await sha256(code));
  const rows = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT COUNT(*) AS cnt FROM invite_codes WHERE invite_hash = ? AND account_id = ?"
  ).bind(hashHex, session.accountId).first<{ cnt: number }>();
  if ((rows?.cnt ?? 0) > 0) {
    await env.YINWYR_ACCOUNTS.prepare(
      "DELETE FROM invite_codes WHERE invite_hash = ? AND account_id = ?"
    ).bind(hashHex, session.accountId).run();
  }
  return encodeCbor(new Map<number, number>([[1, 1]]));
}

export async function handleInviteResolve(env: Env, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const code = fields.get(1);
  if (fields.size !== 1 || !(code instanceof Uint8Array) || code.length !== 16) {
    throw new ApiError(400, "invalid_invite", "Supply the 16-byte invite code.");
  }
  const hashHex = toHex(await sha256(code));
  // One conditional update spends a use only when the invite is live, the
  // account is active, and uses remain. Any failure is the same 404 a missing
  // account gets, so invites do not become an existence oracle.
  const spent = await env.YINWYR_ACCOUNTS.prepare(
    `UPDATE invite_codes SET uses = uses + 1
     WHERE invite_hash = ?
       AND expires_at > ? AND uses < max_uses
       AND EXISTS (SELECT 1 FROM accounts a WHERE a.account_id = invite_codes.account_id AND a.is_retired = 0)`
  ).bind(hashHex, nowSec).run();
  if ((spent.meta?.changes ?? 0) !== 1) {
    throw new ApiError(404, "not_found", "Account not found.");
  }
  const row = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT account_id FROM invite_codes WHERE invite_hash = ?"
  ).bind(hashHex).first<{ account_id: string }>();
  if (!row) throw new ApiError(404, "not_found", "Account not found.");
  const accountId = Uint8Array.from(row.account_id.match(/../g) ?? [], x => parseInt(x, 16));
  return encodeCbor(new Map<number, Uint8Array>([[1, accountId]]));
}
