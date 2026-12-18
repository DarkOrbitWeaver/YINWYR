import { decodeCborIntMap, encodeCbor } from "./cbor.js";
import { allowedWebAuthnOrigins, sha256, toHex, fromHex, verifyP256Signature, verifyWebAuthnAssertion } from "./crypto.js";
import { enforceNetworkStartRateLimit } from "./quota.js";
import { ApiError, Env, LIMITS, SessionContext } from "./types.js";

export async function handleAuthStart(request: Request, env: Env, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const ipBucket = request.headers.get("CF-Connecting-IP") ?? "local";
  enforceNetworkStartRateLimit(ipBucket, nowSec);

  const fields = decodeCborIntMap(body);
  const ceremony = fields.get(1);
  if (ceremony !== "register" && ceremony !== "login" && ceremony !== "link" && ceremony !== "recover") {
    throw new ApiError(400, "invalid_ceremony", "Unsupported auth ceremony.");
  }

  const rawAccountId = fields.get(2);
  const accountIdHex = rawAccountId instanceof Uint8Array && rawAccountId.length === 32 ? toHex(rawAccountId) : null;

  if ((ceremony === "register" && env.YINWYR_ENABLE_ENROLLMENT !== "true") ||
      (ceremony === "link" && (env.YINWYR_ENABLE_LINK !== "true" || env.YINWYR_ENABLE_CONTROL !== "true")) ||
      (ceremony === "recover" && (env.YINWYR_ENABLE_RECOVERY !== "true" || env.YINWYR_ENABLE_CONTROL !== "true"))) {
    throw new ApiError(503, "enrollment_unavailable", "Enrollment has not been qualified.");
  }
  if (!accountIdHex) throw new ApiError(400, "missing_account", "Account required.");

  const binding = fields.get(3);
  if (ceremony !== "login" && (!(binding instanceof Uint8Array) || binding.length !== 48 || fields.size !== 3))
    throw new ApiError(400, "invalid_binding", "Enrollment binding is required.");

  const challengeId = crypto.randomUUID();
  const nonce = crypto.getRandomValues(new Uint8Array(32));
  const expiresAt = nowSec + LIMITS.challengeTtlSeconds;

  await env.YINWYR_ACCOUNTS.prepare(
    "INSERT INTO challenges(challenge_id, ceremony, account_id, nonce, expires_at, used, registration_binding) VALUES(?, ?, ?, ?, ?, 0, ?)"
  ).bind(challengeId, ceremony, accountIdHex, nonce, expiresAt, ceremony !== "login" ? binding : null).run();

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
  const allowedOrigins = allowedWebAuthnOrigins(env);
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
  await purgeExpiredSessions(env, nowSec);
  const scope = "linked";

  const rawToken = crypto.getRandomValues(new Uint8Array(32));
  const tokenStr = toHex(rawToken);
  const tokenHash = toHex(await sha256(rawToken));
  const expiresAt = nowSec + LIMITS.sessionTtlSeconds;

  const inserted = await env.YINWYR_ACCOUNTS.prepare(
    `INSERT INTO sessions(token_hash, account_id, device_id, scope, expires_at)
     SELECT ?,a.account_id,d.device_id,?,? FROM accounts a JOIN devices d ON d.account_id=a.account_id
     JOIN passkeys p ON p.account_id=a.account_id WHERE a.account_id=? AND d.device_id=? AND p.credential_hash=?
     AND a.is_retired=0 AND d.is_revoked=0 AND p.revoked=0`
  ).bind(tokenHash,scope,expiresAt,acctHex,devHex,credHex).run();
  if ((inserted.meta?.changes ?? 0) !== 1)
    throw new ApiError(401,"invalid_assertion","Authentication failed.");

  return encodeCbor(
    new Map<number, string | number>([
      [1, tokenStr],
      [2, scope],
      [3, expiresAt],
    ])
  );
}

export async function requireSession(
  request: Request,
  env: Env,
  nowSec: number,
  requireLinked = true,
  bodyBytes: Uint8Array = new Uint8Array(0)
): Promise<SessionContext> {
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

  const dev = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT d.is_revoked, d.service_p256_pub FROM devices d JOIN accounts a ON a.account_id = d.account_id WHERE d.device_id = ? AND d.account_id = ? AND a.is_retired = 0"
  ).bind(row.device_id, row.account_id).first<{ is_revoked: number; service_p256_pub: ArrayBuffer }>();

  if (!dev || (requireLinked && dev.is_revoked !== 0)) {
    throw new ApiError(403, "device_revoked", "Device has been revoked.");
  }
  if (requireLinked && row.scope !== "linked") {
    throw new ApiError(403, "device_unlinked", "Linked device session required.");
  }

  const popHeader = request.headers.get("X-Yinwyr-Proof");
  if (!popHeader) {
    throw new ApiError(401, "missing_pop", "Device proof-of-possession required.");
  }
  const parts = popHeader.split(".");
  if (parts.length !== 3) {
    throw new ApiError(401, "invalid_pop", "Malformed device proof.");
  }
  const ts = Number(parts[0]);
  const nonceHex = parts[1]!;
  const sigB64u = parts[2]!;
  if (!Number.isSafeInteger(ts) || Math.abs(nowSec - ts) > LIMITS.popSkewSeconds || !/^[0-9a-f]{32}$/.test(nonceHex)) {
    throw new ApiError(401, "stale_pop", "Expired or malformed proof timestamp/nonce.");
  }

  const url = new URL(request.url);
  const bodyHash = toHex(await sha256(bodyBytes));
  const transcript = new TextEncoder().encode(
    `YINWYR-POP-V1\n${request.method.toUpperCase()}\n${url.pathname}\n${ts}\n${nonceHex}\n${bodyHash}\n${tokenHash}`
  );
  const sigBytes = decodeBase64Url(sigB64u);
  const popValid = await verifyP256Signature(new Uint8Array(dev.service_p256_pub), transcript, sigBytes);
  if (!popValid) {
    throw new ApiError(401, "invalid_pop_sig", "Device proof signature failed.");
  }

  const nonceHash = toHex(await sha256(new TextEncoder().encode(`${row.account_id}:${row.device_id}:${nonceHex}`)));
  await env.YINWYR_ACCOUNTS.prepare("DELETE FROM pop_nonces WHERE expires_at <= ?").bind(nowSec).run();
  const nonceInsert = await env.YINWYR_ACCOUNTS.prepare(
    "INSERT OR IGNORE INTO pop_nonces(nonce_hash, expires_at) VALUES(?, ?)"
  ).bind(nonceHash, nowSec + LIMITS.popNonceTtlSeconds).run();
  if ((nonceInsert.meta?.changes ?? 0) !== 1) {
    throw new ApiError(401, "replayed_pop", "Device proof nonce already used.");
  }

  return {
    accountId: row.account_id,
    deviceId: row.device_id,
    scope: row.scope as "linked" | "pending-link",
    expiresAt: row.expires_at,
    tokenHash,
  };
}

function decodeBase64Url(input: string): Uint8Array {
  if (!/^[A-Za-z0-9_-]{1,256}$/.test(input)) {
    throw new ApiError(401, "invalid_pop", "Invalid proof signature encoding.");
  }
  const padded = input.replace(/-/g, "+").replace(/_/g, "/") + "=".repeat((4 - (input.length % 4)) % 4);
  const bin = atob(padded);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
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
export async function handleAuthLogout(request: Request, env: Env, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  if (decodeCborIntMap(body).size !== 0) throw new ApiError(400, "invalid_logout", "Expected empty logout request.");
  const session = await requireSession(request, env, nowSec, true, body);
  const token = request.headers.get("Authorization")!.slice(7).trim();
  const tokenHash = toHex(await sha256(fromHex(token)));
  await env.YINWYR_ACCOUNTS.prepare("DELETE FROM sessions WHERE token_hash = ? AND account_id = ? AND device_id = ?")
    .bind(tokenHash, session.accountId, session.deviceId).run();
  return encodeCbor(new Map([[1, true]]));
}

// Expired sessions are unusable, but they retain account and device pairs until removed.
// Delete a bounded batch during sign-in so anonymous callers cannot drive unbounded deletes.
export async function purgeExpiredSessions(env: Env, nowSec: number): Promise<void> {
  await env.YINWYR_ACCOUNTS.prepare(
    "DELETE FROM sessions WHERE token_hash IN (SELECT token_hash FROM sessions WHERE expires_at <= ? LIMIT 64)"
  ).bind(nowSec).run();
}
