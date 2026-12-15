import { decodeCborIntMap, encodeCbor } from "./cbor.js";
import { sha256, toHex, verifyP256Signature, verifyWebAuthnAssertion } from "./crypto.js";
import { enforceNetworkStartRateLimit } from "./quota.js";
import { ApiError, Env, LIMITS, SessionContext } from "./types.js";

export async function handleAuthStart(request: Request, env: Env, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const ipBucket = request.headers.get("CF-Connecting-IP") ?? "local";
  enforceNetworkStartRateLimit(ipBucket, nowSec);

  const fields = decodeCborIntMap(body);
  const ceremony = fields.get(1);
  if (ceremony !== "register" && ceremony !== "login" && ceremony !== "link") {
    throw new ApiError(400, "invalid_ceremony", "Unsupported auth ceremony.");
  }

  const rawAccountId = fields.get(2);
  const accountIdHex = rawAccountId instanceof Uint8Array && rawAccountId.length === 32 ? toHex(rawAccountId) : null;

  if (ceremony !== "login") {
    throw new ApiError(503, "enrollment_unavailable", "Enrollment has not been qualified.");
  }
  if (!accountIdHex) throw new ApiError(400, "missing_account", "Account required.");

  const challengeId = crypto.randomUUID();
  const nonce = crypto.getRandomValues(new Uint8Array(32));
  const expiresAt = nowSec + LIMITS.challengeTtlSeconds;

  await env.YINWYR_ACCOUNTS.prepare(
    "INSERT INTO challenges(challenge_id, ceremony, account_id, nonce, expires_at, used) VALUES(?, ?, ?, ?, ?, 0)"
  ).bind(challengeId, ceremony, accountIdHex, nonce, expiresAt).run();

  return encodeCbor(
    new Map<number, Uint8Array | string | number>([
      [1, challengeId],
      [2, nonce],
      [3, expiresAt],
    ])
  );
}

export async function handleAuthFinish(env: Env, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const challengeId = fields.get(1);
  const credentialId = fields.get(2);
  // Field 3 formerly carried a claimant-supplied key. Only the enrolled key is authoritative.
  const authData = fields.get(4);
  const clientData = fields.get(5);
  const webauthnSig = fields.get(6);
  const accountIdBytes = fields.get(7);
  const deviceIdBytes = fields.get(8);
  const devicePopSig = fields.get(9);

  if (
    typeof challengeId !== "string" ||
    !(credentialId instanceof Uint8Array) ||
    credentialId.length === 0 || credentialId.length > 1023 ||
    !(accountIdBytes instanceof Uint8Array) || accountIdBytes.length !== 32 ||
    !(deviceIdBytes instanceof Uint8Array) || deviceIdBytes.length !== 16 ||
    !(devicePopSig instanceof Uint8Array) ||
    !(authData instanceof Uint8Array) ||
    !(clientData instanceof Uint8Array) ||
    !(webauthnSig instanceof Uint8Array)
  ) {
    throw new ApiError(400, "invalid_auth_finish", "Missing WebAuthn assertion fields.");
  }

  const acctHex = toHex(accountIdBytes);
  const devHex = toHex(deviceIdBytes);
  const credHex = toHex(await sha256(credentialId));
  const failRow = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT failure_count, window_start, locked_until FROM auth_failures WHERE credential_id = ?"
  ).bind(credHex).first<{ failure_count: number; window_start: number; locked_until: number }>();

  if (failRow && failRow.locked_until > nowSec) {
    throw new ApiError(429, "auth_locked", "Too many failed attempts; wait before retrying.", failRow.locked_until - nowSec);
  }

  // Consume single-use challenge atomically.
  const chRow = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT challenge_id, ceremony, account_id, nonce, expires_at, used FROM challenges WHERE challenge_id = ?"
  ).bind(challengeId).first<{
    challenge_id: string;
    ceremony: string;
    account_id: string | null;
    nonce: ArrayBuffer;
    expires_at: number;
    used: number;
  }>();

  if (!chRow || chRow.used !== 0 || chRow.expires_at <= nowSec || chRow.ceremony !== "login" || chRow.account_id !== acctHex) {
    throw new ApiError(401, "invalid_challenge", "Challenge expired or already consumed.");
  }

  const credential = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT p.public_key, d.service_p256_pub FROM passkeys p
     JOIN accounts a ON a.account_id = p.account_id
     JOIN devices d ON d.account_id = a.account_id
     WHERE p.credential_hash = ? AND p.account_id = ? AND d.device_id = ?
       AND p.revoked = 0 AND a.is_retired = 0 AND d.is_revoked = 0`
  ).bind(credHex, acctHex, devHex).first<{ public_key: ArrayBuffer; service_p256_pub: ArrayBuffer }>();
  if (!credential) throw new ApiError(401, "invalid_assertion", "Authentication failed.");

  const consumeRes = await env.YINWYR_ACCOUNTS.prepare(
    "UPDATE challenges SET used = 1 WHERE challenge_id = ? AND used = 0 AND expires_at > ? AND account_id = ? AND ceremony = 'login'"
  ).bind(challengeId, nowSec, acctHex).run();

  if ((consumeRes.meta?.changes ?? 0) !== 1) {
    throw new ApiError(401, "challenge_race", "Challenge already consumed.");
  }

  const rpId = env.YINWYR_RP_ID;
  if (!rpId || rpId.endsWith(".example")) throw new ApiError(503, "rp_unavailable", "Passkey service is not configured.");
  const allowedOrigins = [`https://${rpId}`];
  const webAuthnOk = await verifyWebAuthnAssertion({
    rpId,
    allowedOrigins,
    expectedChallenge: new Uint8Array(chRow.nonce),
    publicKey: new Uint8Array(credential.public_key),
    authenticatorData: authData,
    clientDataJson: clientData,
    signature: webauthnSig,
  });

  if (!webAuthnOk) {
    await recordAuthFailure(env, credHex, nowSec);
    throw new ApiError(401, "invalid_webauthn", "Passkey assertion failed verification.");
  }

  const popOk = await verifyP256Signature(
    new Uint8Array(credential.service_p256_pub), new Uint8Array(chRow.nonce), devicePopSig
  );
  if (!popOk) {
    await recordAuthFailure(env, credHex, nowSec);
    throw new ApiError(401, "invalid_device_pop", "Device proof failed.");
  }
  const scope = "linked";

  const rawToken = crypto.getRandomValues(new Uint8Array(32));
  const tokenStr = toHex(rawToken);
  const tokenHash = toHex(await sha256(rawToken));
  const expiresAt = nowSec + LIMITS.sessionTtlSeconds;

  await env.YINWYR_ACCOUNTS.prepare(
    "INSERT INTO sessions(token_hash, account_id, device_id, scope, expires_at) VALUES(?, ?, ?, ?, ?)"
  ).bind(tokenHash, acctHex, devHex, scope, expiresAt).run();

  return encodeCbor(
    new Map<number, string | number>([
      [1, tokenStr],
      [2, scope],
      [3, expiresAt],
    ])
  );
}

export async function requireSession(request: Request, env: Env, nowSec: number, requireLinked = true): Promise<SessionContext> {
  const auth = request.headers.get("Authorization");
  if (!auth || !auth.startsWith("Bearer ")) {
    throw new ApiError(401, "missing_auth", "Authorization Bearer header required.");
  }
  const tokenHex = auth.slice(7).trim();
  if (!/^[0-9a-fA-F]{64}$/.test(tokenHex)) {
    throw new ApiError(401, "invalid_token", "Malformed bearer token.");
  }

  const tokenBytes = new Uint8Array(32);
  for (let i = 0; i < 32; i++) {
    tokenBytes[i] = parseInt(tokenHex.slice(i * 2, i * 2 + 2), 16);
  }
  const tokenHash = toHex(await sha256(tokenBytes));

  const row = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT account_id, device_id, scope, expires_at FROM sessions WHERE token_hash = ?"
  ).bind(tokenHash).first<{ account_id: string; device_id: string; scope: string; expires_at: number }>();

  if (!row || row.expires_at <= nowSec) {
    throw new ApiError(401, "session_expired", "Session invalid or expired.");
  }

  if (requireLinked) {
    if (row.scope !== "linked") {
      throw new ApiError(403, "device_unlinked", "Linked device session required.");
    }
    const dev = await env.YINWYR_ACCOUNTS.prepare(
      "SELECT d.is_revoked FROM devices d JOIN accounts a ON a.account_id = d.account_id WHERE d.device_id = ? AND d.account_id = ? AND a.is_retired = 0"
    ).bind(row.device_id, row.account_id).first<{ is_revoked: number }>();
    if (!dev || dev.is_revoked !== 0) {
      throw new ApiError(403, "device_revoked", "Device has been revoked.");
    }
  }

  return {
    accountId: row.account_id,
    deviceId: row.device_id,
    scope: row.scope as "linked" | "pending-link",
    expiresAt: row.expires_at,
  };
}

async function recordAuthFailure(env: Env, credHex: string, nowSec: number): Promise<void> {
  const existing = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT failure_count, window_start FROM auth_failures WHERE credential_id = ?"
  ).bind(credHex).first<{ failure_count: number; window_start: number }>();

  const windowSec = 15 * 60;
  let count = 1;
  let windowStart = nowSec;
  if (existing && nowSec - existing.window_start < windowSec) {
    count = existing.failure_count + 1;
    windowStart = existing.window_start;
  }

  const lockDelay = count >= 5 ? Math.min(900, 30 * (1 << Math.min(count - 5, 5))) : 0;
  const lockedUntil = lockDelay > 0 ? nowSec + lockDelay : 0;

  await env.YINWYR_ACCOUNTS.prepare(
    `INSERT INTO auth_failures(credential_id, failure_count, window_start, locked_until) VALUES(?, ?, ?, ?)
     ON CONFLICT(credential_id) DO UPDATE SET failure_count = ?, window_start = ?, locked_until = ?`
  ).bind(credHex, count, windowStart, lockedUntil, count, windowStart, lockedUntil).run();
}
