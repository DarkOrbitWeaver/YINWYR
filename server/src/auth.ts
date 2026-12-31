import { decodeCborIntMap, encodeCbor } from "./cbor.js";
import { constantTimeEqual, fromHex, sha256, sha384, toHex, verifyMlDsa44, verifyP256Signature } from "./crypto.js";
import { clientBucket, enforceNetworkStartRateLimit } from "./quota.js";
import { purgeStaleRowsIfDue } from "./retention.js";
import { isPasswordIterations, isPasswordKey, isPasswordSalt, passwordVerifier } from "./password.js";
import { leaveCallsOnRevocation } from "./calls.js";
import { ApiError, Env, LIMITS, SessionContext } from "./types.js";

const AUTH_CEREMONIES = new Set(["register", "login", "device", "link", "recover", "reset", "reset-alpha", "revoke-self"]);

export async function handleAuthStart(request: Request, env: Env, body: Uint8Array, nowSec: number,
  admit?: () => Promise<void>): Promise<Uint8Array> {
  await enforceNetworkStartRateLimit(env, clientBucket(request), nowSec);
  await admit?.();
  // Runs at most once every 15 minutes across all isolates (claimed in D1). Expired rows
  // remain replay fences until a sweep removes them in bounded batches.
  await purgeStaleRowsIfDue(env, nowSec);

  const fields = decodeCborIntMap(body);
  const ceremony = fields.get(1);
  if (typeof ceremony !== "string" || !AUTH_CEREMONIES.has(ceremony)) {
    throw new ApiError(400, "invalid_ceremony", "Unsupported auth ceremony.");
  }

  const rawAccountId = fields.get(2);
  const accountIdHex = rawAccountId instanceof Uint8Array && rawAccountId.length === 32 ? toHex(rawAccountId) : null;

  if ((ceremony === "register" && env.YINWYR_ENABLE_ENROLLMENT !== "true") ||
      (ceremony === "link" && (env.YINWYR_ENABLE_LINK !== "true" || env.YINWYR_ENABLE_CONTROL !== "true")) ||
      (ceremony === "recover" && (env.YINWYR_ENABLE_CLEAN_DEVICE_RECOVERY !== "true" || env.YINWYR_ENABLE_CONTROL !== "true")) ||
      (ceremony === "reset" && env.YINWYR_ENABLE_RECOVERY !== "true")) {
    throw new ApiError(503, "enrollment_unavailable", "Enrollment has not been qualified.");
  }
  if (!accountIdHex) throw new ApiError(400, "missing_account", "Account required.");

  const needsBinding = ceremony === "register" || ceremony === "link" || ceremony === "recover" ||
    ceremony === "reset" || ceremony === "reset-alpha";
  const binding = fields.get(3);
  if (needsBinding && (!(binding instanceof Uint8Array) || binding.length !== 48 || fields.size !== 3))
    throw new ApiError(400, "invalid_binding", "Enrollment binding is required.");
  if (!needsBinding && fields.size !== 2)
    throw new ApiError(400, "invalid_auth_start", "Unexpected auth start fields.");

  const challengeId = crypto.randomUUID();
  const nonce = crypto.getRandomValues(new Uint8Array(32));
  const expiresAt = nowSec + LIMITS.challengeTtlSeconds;

  await env.YINWYR_ACCOUNTS.prepare(
    "INSERT INTO challenges(challenge_id, ceremony, account_id, nonce, expires_at, used, registration_binding) VALUES(?, ?, ?, ?, ?, 0, ?)"
  ).bind(challengeId, ceremony, accountIdHex, nonce, expiresAt, needsBinding ? binding : null).run();

  return encodeCbor(
    new Map<number, Uint8Array | string | number>([
      [1, challengeId],
      [2, nonce],
      [3, expiresAt],
    ])
  );
}

export async function handlePasswordSignIn(env: Env, body: Uint8Array, nowSec: number, admit?: (accountId: string) => Promise<void>): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const challengeId = fields.get(1);
  const accountId = fields.get(2);
  const deviceId = fields.get(3);
  const passwordKey = fields.get(4);
  const deviceSig = fields.get(5);

  if (typeof challengeId !== "string" || fields.size !== 5 ||
      !(accountId instanceof Uint8Array) || accountId.length !== 32 ||
      !(deviceId instanceof Uint8Array) || deviceId.length !== 16 ||
      !isPasswordKey(passwordKey) || !(deviceSig instanceof Uint8Array) || deviceSig.length !== 64) {
    throw new ApiError(400, "invalid_password_login", "Malformed password sign-in request.");
  }

  const accountHex = toHex(accountId);
  const deviceHex = toHex(deviceId);
  await refuseIfLocked(env, accountHex, nowSec);

  const nonce = await consumeChallenge(env, challengeId, "login", accountHex, nowSec);
  const credential = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT p.salt, p.iterations, p.verifier, d.service_p256_pub, d.is_revoked
     FROM accounts a
     JOIN devices d ON d.account_id = a.account_id
     JOIN password_credentials p ON p.account_id = a.account_id
     WHERE a.account_id = ? AND d.device_id = ? AND a.is_retired = 0`
  ).bind(accountHex, deviceHex).first<{
    salt: ArrayBuffer;
    iterations: number;
    verifier: ArrayBuffer;
    service_p256_pub: ArrayBuffer;
    is_revoked: number;
  }>();

  // Without the registered device key a request cannot sign in and learns nothing
  // about the password, so it does not count toward the account's lock. Counting it
  // would let anyone who knows a username keep its owner out.
  const transcript = encodeCbor(["yinwyr-password-login-v1", nonce, accountId, deviceId, challengeId]);
  if (!credential ||
      !await verifyP256Signature(new Uint8Array(credential.service_p256_pub), transcript, deviceSig))
    throw new ApiError(401, "invalid_credentials", "Incorrect username or password.");
  refuseRemovedDevice(credential);

  // The shared sign-in row is charged only now that the registered device
  // proved itself; junk without the device key spends the failed row instead.
  await admit?.(accountHex);

  // Count the attempt before checking the password. Otherwise parallel guesses all
  // pass the lock check above before any of their failures is recorded.
  const attempt = await reservePasswordAttempt(env, accountHex, nowSec);
  if (!attempt) {
    await refuseIfLocked(env, accountHex, nowSec);
    throw new ApiError(429, "auth_locked", "Too many failed attempts; wait before retrying.", 30);
  }

  const supplied = await passwordVerifier(new Uint8Array(credential.salt), credential.iterations, passwordKey);
  // A password reset on another device also replaces the salt, and this device can't know the new one.
  if (!constantTimeEqual(supplied, new Uint8Array(credential.verifier)))
    throw new ApiError(401, "invalid_credentials", "Incorrect username or password.", undefined,
      { passwordSalt: toHex(new Uint8Array(credential.salt)) });

  // Clear only the attempts counted up to this one, not failures recorded since.
  await env.YINWYR_ACCOUNTS.prepare(
    "DELETE FROM password_limits WHERE account_id = ? AND failure_count = ? AND window_start = ?"
  ).bind(accountHex, attempt.failure_count, attempt.window_start).run();
  return issueSession(env, accountHex, deviceHex, nowSec);
}

// Only after the device proved its key, so nobody else learns that it was removed.
function refuseRemovedDevice(device: { is_revoked: number }): void {
  if (device.is_revoked !== 0) throw new ApiError(401, "device_removed", "This device was removed from the account.");
}

// The recovery seed authorizes a new service password, while the registered
// device key proves this is an active installation of the same account.
export async function handlePasswordReset(env: Env, body: Uint8Array, nowSec: number, admit?: () => Promise<void>): Promise<Uint8Array> {
  if (env.YINWYR_ENABLE_RECOVERY !== "true")
    throw new ApiError(503, "enrollment_unavailable", "Recovery is not enabled.");

  const fields = decodeCborIntMap(body);
  const challengeId = fields.get(1);
  const accountId = fields.get(2);
  const deviceId = fields.get(3);
  const passwordKey = fields.get(4);
  const passwordSalt = fields.get(5);
  const passwordIterations = fields.get(6);
  const recoverySig = fields.get(7);
  const deviceSig = fields.get(8);

  if (typeof challengeId !== "string" || fields.size !== 8 ||
      !(accountId instanceof Uint8Array) || accountId.length !== 32 ||
      !(deviceId instanceof Uint8Array) || deviceId.length !== 16 ||
      !isPasswordKey(passwordKey) || !isPasswordSalt(passwordSalt) || !isPasswordIterations(passwordIterations) ||
      !(recoverySig instanceof Uint8Array) || recoverySig.length !== 2420 ||
      !(deviceSig instanceof Uint8Array) || deviceSig.length !== 64) {
    throw new ApiError(400, "invalid_password_reset", "Malformed password reset request.");
  }

  const accountHex = toHex(accountId);
  const deviceHex = toHex(deviceId);
  const lock = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT locked_until FROM password_limits WHERE account_id = ?"
  ).bind(accountHex).first<{ locked_until: number }>();
  if (lock && lock.locked_until > nowSec) {
    throw new ApiError(429, "auth_locked", "Too many failed attempts; wait before retrying.", lock.locked_until - nowSec);
  }

  const binding = await sha384(encodeCbor([
    "yinwyr-password-reset-v1", accountId, deviceId, passwordSalt, passwordIterations, passwordKey,
  ]));
  const challenge = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT nonce, registration_binding FROM challenges WHERE challenge_id = ? AND ceremony = 'reset' AND account_id = ? AND used = 0 AND expires_at > ?"
  ).bind(challengeId, accountHex, nowSec).first<{ nonce: ArrayBuffer; registration_binding: ArrayBuffer | null }>();
  if (!challenge?.registration_binding || !constantTimeEqual(new Uint8Array(challenge.registration_binding), binding))
    throw new ApiError(401, "invalid_challenge", "Reset challenge expired or already consumed.");

  const consumed = await env.YINWYR_ACCOUNTS.prepare(
    "UPDATE challenges SET used = 1 WHERE challenge_id = ? AND ceremony = 'reset' AND account_id = ? AND used = 0 AND expires_at > ?"
  ).bind(challengeId, accountHex, nowSec).run();
  if ((consumed.meta?.changes ?? 0) !== 1)
    throw new ApiError(401, "challenge_race", "Reset challenge already consumed.");

  const credential = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT a.recovery_pub, d.service_p256_pub, d.is_revoked
     FROM accounts a
     JOIN devices d ON d.account_id = a.account_id
     JOIN password_credentials p ON p.account_id = a.account_id
     WHERE a.account_id = ? AND d.device_id = ? AND a.is_retired = 0`
  ).bind(accountHex, deviceHex).first<{ recovery_pub: ArrayBuffer; service_p256_pub: ArrayBuffer; is_revoked: number }>();
  // As in sign-in, only the registered device can count toward the lock.
  const nonce = new Uint8Array(challenge.nonce);
  if (!credential || !await verifyP256Signature(new Uint8Array(credential.service_p256_pub),
    encodeCbor(["yinwyr-password-reset-device-v1", nonce, binding]), deviceSig))
    throw new ApiError(401, "invalid_recovery_key", "Recovery key or device was not accepted.");
  refuseRemovedDevice(credential);
  await admit?.();

  if (credential.recovery_pub.byteLength === 0)
    throw new ApiError(403, "recovery_disabled", "Recovery is disabled for this account.");
  if (!await verifyMlDsa44(new Uint8Array(credential.recovery_pub), recoverySig,
    encodeCbor(["yinwyr-password-reset-proof-v1", nonce, binding]),
    "recovery_verifier_unavailable", "Recovery verification is unavailable.")) {
    await recordPasswordFailure(env, accountHex, nowSec);
    throw new ApiError(401, "invalid_recovery_key", "Recovery key or device was not accepted.");
  }

  const verifier = await passwordVerifier(passwordSalt, passwordIterations, passwordKey);
  // The same recovery key authorizes password resets. A rejection blocks both
  // routes, including a password reset already in flight.
  const recoveryAllowed = `NOT EXISTS (SELECT 1 FROM recovery_requests WHERE account_id=? AND rejected_at IS NOT NULL)
    AND EXISTS (SELECT 1 FROM devices WHERE account_id=? AND device_id=? AND is_revoked=0)`;
  const [updated] = await env.YINWYR_ACCOUNTS.batch([
    env.YINWYR_ACCOUNTS.prepare(
      `UPDATE password_credentials SET salt=?, iterations=?, verifier=?, updated_at=? WHERE account_id=? AND ${recoveryAllowed}`
    ).bind(passwordSalt, passwordIterations, verifier, nowSec, accountHex, accountHex, accountHex, deviceHex),
    env.YINWYR_ACCOUNTS.prepare(`DELETE FROM password_limits WHERE account_id=? AND ${recoveryAllowed}`)
      .bind(accountHex, accountHex, accountHex, deviceHex),
    env.YINWYR_ACCOUNTS.prepare(`DELETE FROM sessions WHERE account_id=? AND ${recoveryAllowed}`)
      .bind(accountHex, accountHex, accountHex, deviceHex),
  ]);
  if ((updated?.meta?.changes ?? 0) !== 1)
    throw new ApiError(401, "invalid_recovery_key", "Recovery key or device was not accepted.");
  const resetDevices = await env.YINWYR_ACCOUNTS.prepare("SELECT device_id FROM devices WHERE account_id = ?")
    .bind(accountHex).all<{ device_id: string }>();
  await Promise.allSettled((resetDevices.results ?? []).map(device =>
    closeWakeSockets(env, accountHex, device.device_id)));
  return issueSession(env, accountHex, deviceHex, nowSec);
}

// Resets the account password using Alpha's ML-DSA-44 administrator signature
// plus the active registered device key. No recovery phrase is required.
export async function handleAlphaPasswordReset(env: Env, body: Uint8Array, nowSec: number,
  admit?: () => Promise<void>): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const challengeId = fields.get(1);
  const accountId = fields.get(2);
  const deviceId = fields.get(3);
  const passwordKey = fields.get(4);
  const passwordSalt = fields.get(5);
  const passwordIterations = fields.get(6);
  const adminSig = fields.get(7);
  const deviceSig = fields.get(8);

  if (typeof challengeId !== "string" || fields.size !== 8 ||
      !(accountId instanceof Uint8Array) || accountId.length !== 32 ||
      !(deviceId instanceof Uint8Array) || deviceId.length !== 16 ||
      !isPasswordKey(passwordKey) || !isPasswordSalt(passwordSalt) || !isPasswordIterations(passwordIterations) ||
      !(adminSig instanceof Uint8Array) || adminSig.length !== 2420 ||
      !(deviceSig instanceof Uint8Array) || deviceSig.length !== 64) {
    throw new ApiError(400, "invalid_password_reset", "Malformed password reset request.");
  }

  const accountHex = toHex(accountId);
  const deviceHex = toHex(deviceId);
  await refuseIfLocked(env, accountHex, nowSec);

  const binding = await sha384(encodeCbor([
    "yinwyr-alpha-password-reset-v1", accountId, deviceId, passwordSalt, passwordIterations, passwordKey,
  ]));
  const challenge = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT nonce, registration_binding FROM challenges WHERE challenge_id = ? AND ceremony = 'reset-alpha' AND account_id = ? AND used = 0 AND expires_at > ?"
  ).bind(challengeId, accountHex, nowSec).first<{ nonce: ArrayBuffer; registration_binding: ArrayBuffer | null }>();
  if (!challenge?.registration_binding || !constantTimeEqual(new Uint8Array(challenge.registration_binding), binding))
    throw new ApiError(401, "invalid_challenge", "Reset challenge expired or already consumed.");

  const consumed = await env.YINWYR_ACCOUNTS.prepare(
    "UPDATE challenges SET used = 1 WHERE challenge_id = ? AND ceremony = 'reset-alpha' AND account_id = ? AND used = 0 AND expires_at > ?"
  ).bind(challengeId, accountHex, nowSec).run();
  if ((consumed.meta?.changes ?? 0) !== 1)
    throw new ApiError(401, "challenge_race", "Reset challenge already consumed.");

  const credential = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT a.admin_pub, d.service_p256_pub, d.is_revoked
     FROM accounts a
     JOIN devices d ON d.account_id = a.account_id
     JOIN password_credentials p ON p.account_id = a.account_id
     WHERE a.account_id = ? AND d.device_id = ? AND a.is_retired = 0`
  ).bind(accountHex, deviceHex).first<{ admin_pub: ArrayBuffer; service_p256_pub: ArrayBuffer; is_revoked: number }>();

  const nonce = new Uint8Array(challenge.nonce);
  if (!credential || !await verifyP256Signature(new Uint8Array(credential.service_p256_pub),
    encodeCbor(["yinwyr-alpha-password-reset-device-v1", nonce, binding]), deviceSig))
    throw new ApiError(401, "invalid_authority", "Alpha device approval was not accepted.");
  refuseRemovedDevice(credential);
  await admit?.();

  if (!await verifyMlDsa44(new Uint8Array(credential.admin_pub), adminSig,
    encodeCbor(["yinwyr-alpha-password-reset-admin-v1", nonce, binding]),
    "admin_verifier_unavailable", "Administrator verification is unavailable.")) {
    await recordPasswordFailure(env, accountHex, nowSec);
    throw new ApiError(401, "invalid_authority", "Alpha device approval was not accepted.");
  }

  const verifier = await passwordVerifier(passwordSalt, passwordIterations, passwordKey);
  const activeDevice = `EXISTS (SELECT 1 FROM devices WHERE account_id=? AND device_id=? AND is_revoked=0)`;
  const [updated] = await env.YINWYR_ACCOUNTS.batch([
    env.YINWYR_ACCOUNTS.prepare(
      `UPDATE password_credentials SET salt=?, iterations=?, verifier=?, updated_at=? WHERE account_id=? AND ${activeDevice}`
    ).bind(passwordSalt, passwordIterations, verifier, nowSec, accountHex, accountHex, deviceHex),
    env.YINWYR_ACCOUNTS.prepare(`DELETE FROM password_limits WHERE account_id=? AND ${activeDevice}`)
      .bind(accountHex, accountHex, deviceHex),
    env.YINWYR_ACCOUNTS.prepare(`DELETE FROM sessions WHERE account_id=? AND ${activeDevice}`)
      .bind(accountHex, accountHex, deviceHex),
  ]);
  if ((updated?.meta?.changes ?? 0) !== 1)
    throw new ApiError(401, "invalid_authority", "Alpha device approval was not accepted.");

  const resetDevices = await env.YINWYR_ACCOUNTS.prepare("SELECT device_id FROM devices WHERE account_id = ?")
    .bind(accountHex).all<{ device_id: string }>();
  await Promise.allSettled((resetDevices.results ?? []).map(device =>
    closeWakeSockets(env, accountHex, device.device_id)));
  return issueSession(env, accountHex, deviceHex, nowSec);
}

// A registered device renews access by proving possession of its device key.
// Removing a session ends that token. Device revocation also blocks renewal.
export async function handleDeviceSession(env: Env, body: Uint8Array, nowSec: number, admit?: (accountId: string) => Promise<void>): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const challengeId = fields.get(1);
  const accountId = fields.get(2);
  const deviceId = fields.get(3);
  const deviceSig = fields.get(4);

  if (typeof challengeId !== "string" || fields.size !== 4 ||
      !(accountId instanceof Uint8Array) || accountId.length !== 32 ||
      !(deviceId instanceof Uint8Array) || deviceId.length !== 16 ||
      !(deviceSig instanceof Uint8Array) || deviceSig.length !== 64) {
    throw new ApiError(400, "invalid_device_session", "Malformed device session request.");
  }

  const accountHex = toHex(accountId);
  const deviceHex = toHex(deviceId);
  const nonce = await consumeChallenge(env, challengeId, "device", accountHex, nowSec);
  const device = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT d.service_p256_pub, d.is_revoked
     FROM devices d
     JOIN accounts a ON a.account_id = d.account_id
     JOIN password_credentials p ON p.account_id = a.account_id
     WHERE a.account_id = ? AND d.device_id = ? AND a.is_retired = 0`
  ).bind(accountHex, deviceHex).first<{ service_p256_pub: ArrayBuffer; is_revoked: number }>();
  if (!device) throw new ApiError(401, "invalid_device_session", "Device session unavailable.");

  const transcript = encodeCbor(["yinwyr-device-session-v1", nonce, accountId, deviceId, challengeId]);
  if (!await verifyP256Signature(new Uint8Array(device.service_p256_pub), transcript, deviceSig))
    throw new ApiError(401, "invalid_device_session", "Device session unavailable.");
  refuseRemovedDevice(device);

  // Device renewal spends its own daily row, charged per account only after the
  // device signature verifies (B-P1-01), so junk renewals cannot empty the
  // rows sign-in and directory lookups depend on.
  await admit?.(accountHex);

  return issueSession(env, accountHex, deviceHex, nowSec);
}

async function consumeChallenge(env: Env, challengeId: string, ceremony: string, accountHex: string, nowSec: number): Promise<Uint8Array> {
  const row = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT nonce, expires_at, used, ceremony, account_id FROM challenges WHERE challenge_id = ?"
  ).bind(challengeId).first<{
    nonce: ArrayBuffer;
    expires_at: number;
    used: number;
    ceremony: string;
    account_id: string | null;
  }>();

  if (!row || row.used !== 0 || row.expires_at <= nowSec || row.ceremony !== ceremony || row.account_id !== accountHex) {
    throw new ApiError(401, "invalid_challenge", "Challenge expired or already consumed.");
  }

  const consumed = await env.YINWYR_ACCOUNTS.prepare(
    "UPDATE challenges SET used = 1 WHERE challenge_id = ? AND used = 0 AND expires_at > ? AND account_id = ? AND ceremony = ?"
  ).bind(challengeId, nowSec, accountHex, ceremony).run();
  if ((consumed.meta?.changes ?? 0) !== 1) {
    throw new ApiError(401, "challenge_race", "Challenge already consumed.");
  }
  return new Uint8Array(row.nonce);
}

export async function createSession(env: Env, accountHex: string, deviceHex: string, nowSec: number): Promise<{ token: string; expiresAt: number }> {
  await purgeExpiredSessions(env, nowSec);
  const rawToken = crypto.getRandomValues(new Uint8Array(32));
  const tokenHash = toHex(await sha256(rawToken));
  const expiresAt = nowSec + LIMITS.sessionTtlSeconds;

  const inserted = await env.YINWYR_ACCOUNTS.prepare(
    `INSERT INTO sessions(token_hash, account_id, device_id, scope, expires_at)
     SELECT ?, a.account_id, d.device_id, 'linked', ?
     FROM accounts a JOIN devices d ON d.account_id = a.account_id
     WHERE a.account_id = ? AND d.device_id = ? AND a.is_retired = 0 AND d.is_revoked = 0`
  ).bind(tokenHash, expiresAt, accountHex, deviceHex).run();
  if ((inserted.meta?.changes ?? 0) !== 1) {
    throw new ApiError(401, "invalid_device_session", "Authentication failed.");
  }

  return { token: toHex(rawToken), expiresAt };
}

async function issueSession(env: Env, accountHex: string, deviceHex: string, nowSec: number): Promise<Uint8Array> {
  const session = await createSession(env, accountHex, deviceHex, nowSec);
  return encodeCbor(new Map<number, string | number>([
    [1, session.token],
    [2, "linked"],
    [3, session.expiresAt],
  ]));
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
  // Drop this caller's own expired nonce first so a fresh proof may reuse
  // the nonce value, then clear one bounded batch of other expired nonces.
  // Unexpired rows stay, so the insert below still rejects live replays.
  await env.YINWYR_ACCOUNTS.prepare(
    "DELETE FROM pop_nonces WHERE nonce_hash = ? AND expires_at <= ?"
  ).bind(nonceHash, nowSec).run();
  await env.YINWYR_ACCOUNTS.prepare(
    "DELETE FROM pop_nonces WHERE nonce_hash IN (SELECT nonce_hash FROM pop_nonces WHERE expires_at <= ? LIMIT 64)"
  ).bind(nowSec).run();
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

// This selects a quota only. The full device challenge is still mandatory.
export async function renewalAccount(request: Request, env: Env, body: Uint8Array, nowSec: number): Promise<string | null> {
  const session = await trySession(request, env, nowSec, body);
  if (!session) return null;
  const fields = decodeCborIntMap(body);
  const account = fields.get(2);
  if (!(account instanceof Uint8Array) || account.length !== 32 || toHex(account) !== session.accountId) return null;
  const path = new URL(request.url).pathname;
  if (path === "/v1/auth/start") return fields.get(1) === "device" && fields.size === 2 ? session.accountId : null;
  const device = fields.get(3);
  return path === "/v1/auth/device" && device instanceof Uint8Array && device.length === 16 &&
    toHex(device) === session.deviceId ? session.accountId : null;
}

// Optional session for routes that work anonymously but charge a signed-in
// caller to their account row (directory lookups, invite resolution). Any
// failure means anonymous: the caller falls back to the small anonymous row.
export async function trySession(
  request: Request,
  env: Env,
  nowSec: number,
  bodyBytes: Uint8Array = new Uint8Array(0)
): Promise<SessionContext | null> {
  if (!request.headers.get("Authorization")) return null;
  try {
    return await requireSession(request, env, nowSec, true, bodyBytes);
  } catch {
    return null;
  }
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

async function refuseIfLocked(env: Env, accountHex: string, nowSec: number): Promise<void> {
  const lock = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT locked_until FROM password_limits WHERE account_id = ?"
  ).bind(accountHex).first<{ locked_until: number }>();
  if (lock && lock.locked_until > nowSec)
    throw new ApiError(429, "auth_locked", "Too many failed attempts; wait before retrying.", lock.locked_until - nowSec);
}

// One SQLite upsert serializes concurrent attempts for the same account.
// Reading the old count in a separate statement lets concurrent attempts overwrite each other.
function passwordAttemptSql(): string {
  const nextCount =
    "CASE WHEN ?2 - password_limits.window_start < 900 THEN password_limits.failure_count + 1 ELSE 1 END";
  const lockDelay = `CASE
    WHEN (${nextCount}) >= 10 THEN 900
    WHEN (${nextCount}) >= 9 THEN 480
    WHEN (${nextCount}) >= 8 THEN 240
    WHEN (${nextCount}) >= 7 THEN 120
    WHEN (${nextCount}) >= 6 THEN 60
    WHEN (${nextCount}) >= 5 THEN 30
    ELSE 0 END`;
  return `INSERT INTO password_limits(account_id, failure_count, window_start, locked_until)
     VALUES(?1, 1, ?2, 0)
     ON CONFLICT(account_id) DO UPDATE SET
       failure_count = ${nextCount},
       window_start = CASE WHEN ?2 - password_limits.window_start < 900
                           THEN password_limits.window_start ELSE ?2 END,
       locked_until = CASE WHEN (${lockDelay}) > 0 THEN ?2 + (${lockDelay}) ELSE 0 END`;
}

async function recordPasswordFailure(env: Env, accountHex: string, nowSec: number): Promise<void> {
  await env.YINWYR_ACCOUNTS.prepare(passwordAttemptSql()).bind(accountHex, nowSec).run();
}

// Counts an attempt unless the account is locked. Null means it was refused.
async function reservePasswordAttempt(env: Env, accountHex: string, nowSec: number):
  Promise<{ failure_count: number; window_start: number } | null> {
  return env.YINWYR_ACCOUNTS.prepare(
    `${passwordAttemptSql()}
     WHERE password_limits.locked_until <= ?2
     RETURNING failure_count, window_start`
  ).bind(accountHex, nowSec).first<{ failure_count: number; window_start: number }>();
}

export async function handleAuthLogout(request: Request, env: Env, body: Uint8Array, nowSec: number, admit?: (accountId: string) => Promise<void>): Promise<Uint8Array> {
  if (decodeCborIntMap(body).size !== 0) throw new ApiError(400, "invalid_logout", "Expected empty logout request.");
  const session = await requireSession(request, env, nowSec, true, body);
  await admit?.(session.accountId);
  const token = request.headers.get("Authorization")!.slice(7).trim();
  const tokenHash = toHex(await sha256(fromHex(token)));
  await env.YINWYR_ACCOUNTS.prepare("DELETE FROM sessions WHERE token_hash = ? AND account_id = ? AND device_id = ?")
    .bind(tokenHash, session.accountId, session.deviceId).run();
  try { await env.YINWYR_ACCOUNTS.prepare("DELETE FROM link_drops WHERE approving_device_id = ? AND account_id = ?").bind(session.deviceId, session.accountId).run(); } catch (err) { if (!(err instanceof Error && /no such table/i.test(err.message))) throw err; }
  await closeWakeSockets(env, session.accountId, session.deviceId, tokenHash);
  return encodeCbor(new Map([[1, true]]));
}

// Lets a device revoke its own server access directly using a fresh single-use
// challenge signed by its registered ECDSA P-256 device key. Works even when the
// user is locked out of an expired session. Never retires the online account.
export async function handleRevokeSelf(env: Env, body: Uint8Array, nowSec: number, admit?: () => Promise<void>): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const challengeId = fields.get(1);
  const accountId = fields.get(2);
  const deviceId = fields.get(3);
  const deviceSig = fields.get(4);
  if (typeof challengeId !== "string" || fields.size !== 4 ||
      !(accountId instanceof Uint8Array) || accountId.length !== 32 ||
      !(deviceId instanceof Uint8Array) || deviceId.length !== 16 ||
      !(deviceSig instanceof Uint8Array) || deviceSig.length !== 64) {
    throw new ApiError(400, "invalid_revoke_self", "Malformed self-revocation request.");
  }

  const accountHex = toHex(accountId);
  const deviceHex = toHex(deviceId);
  const nonce = await consumeChallenge(env, challengeId, "revoke-self", accountHex, nowSec);
  const row = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT d.service_p256_pub, d.is_revoked, a.is_retired
     FROM devices d JOIN accounts a ON a.account_id = d.account_id
     WHERE a.account_id = ? AND d.device_id = ?`
  ).bind(accountHex, deviceHex).first<{
    service_p256_pub: ArrayBuffer;
    is_revoked: number;
    is_retired: number;
  }>();
  if (!row || row.is_retired !== 0) {
    throw new ApiError(404, "not_found", "Account unavailable.");
  }
  const transcript = encodeCbor(["yinwyr-revoke-self-v1", nonce, accountId, deviceId, challengeId]);
  if (!await verifyP256Signature(new Uint8Array(row.service_p256_pub), transcript, deviceSig)) {
    throw new ApiError(401, "invalid_device_proof", "Device proof failed.");
  }
  await admit?.();

  const inboxRateLimitKey = toHex(await sha256(new TextEncoder().encode(`yinwyr-inbox-put-v1:${deviceHex}`)));
  await env.YINWYR_ACCOUNTS.batch([
    env.YINWYR_ACCOUNTS.prepare("UPDATE devices SET is_revoked = 1 WHERE device_id = ? AND account_id = ?").bind(deviceHex, accountHex),
    env.YINWYR_ACCOUNTS.prepare("DELETE FROM key_packages WHERE device_id = ? AND account_id = ?").bind(deviceHex, accountHex),
    env.YINWYR_ACCOUNTS.prepare("UPDATE mailbox_capabilities SET is_active = 0 WHERE device_id = ? OR source_device_id = ?").bind(deviceHex, deviceHex),
    env.YINWYR_ACCOUNTS.prepare("DELETE FROM sessions WHERE device_id = ? AND account_id = ?").bind(deviceHex, accountHex),
    env.YINWYR_ACCOUNTS.prepare("DELETE FROM linked_devices WHERE device_id = ? AND account_id = ?").bind(deviceHex, accountHex),
    env.YINWYR_ACCOUNTS.prepare("DELETE FROM route_rate_limits WHERE bucket_hash = ?").bind(inboxRateLimitKey),
    ...leaveCallsOnRevocation(env, accountHex, deviceHex, nowSec),
  ]);
  try { await env.YINWYR_ACCOUNTS.prepare("DELETE FROM link_drops WHERE approving_device_id = ? AND account_id = ?").bind(deviceHex, accountHex).run(); } catch (err) { if (!(err instanceof Error && /no such table/i.test(err.message))) throw err; }
  await closeWakeSockets(env, accountHex, deviceHex);
  return encodeCbor(new Map([[1, true]]));
}

export async function closeWakeSockets(env: Env, accountId: string, deviceId: string,
  tokenHash?: string): Promise<void> {
  const headers: Record<string, string> = {
    "X-Yinwyr-Account": accountId,
    "X-Yinwyr-Device": deviceId,
  };
  if (tokenHash) headers["X-Yinwyr-Session-Token"] = tokenHash;
  try {
    const stub = env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName(deviceId));
    await stub.fetch(new Request("https://yinwyr-inbox/disconnect", { method: "POST", headers }));
  } catch {
    // A missed close is bounded by the socket's session-expiry lease.
  }
}

// Expired sessions are unusable, but they retain account and device pairs until removed.
// Delete a bounded batch during sign-in so anonymous callers cannot drive unbounded deletes.
export async function purgeExpiredSessions(env: Env, nowSec: number): Promise<void> {
  await env.YINWYR_ACCOUNTS.prepare(
    "DELETE FROM sessions WHERE token_hash IN (SELECT token_hash FROM sessions WHERE expires_at <= ? LIMIT 64)"
  ).bind(nowSec).run();
}
