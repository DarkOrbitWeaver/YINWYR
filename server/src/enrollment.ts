import { decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { constantTimeEqual, sha256, sha384, verifyP256Signature, toHex } from "./crypto.js";
import { verifyAccountGenesis, verifyRecoveryReset } from "./genesis.js";
import { isPasswordIterations, isPasswordKey, isPasswordSalt, passwordVerifier } from "./password.js";
import { createSession } from "./auth.js";
import { ApiError, Env, LIMITS } from "./types.js";
import { closeWakeSockets } from "./auth.js";
import { leaveCallsOnRevocation } from "./calls.js";
import { requireControlLogRoom } from "./control.js";
import { requireRecoveryWait } from "./recovery-delay.js";

function invalid(): never {
  throw new ApiError(400, "invalid_enrollment", "Invalid account enrollment proof.");
}

function bytes(value: unknown, min: number, max = min): Uint8Array {
  if (!(value instanceof Uint8Array) || value.length < min || value.length > max) invalid();
  return value;
}

export async function completeEnrollment(env: Env, body: Uint8Array, nowSec: number, recovery = false, admit?: () => Promise<void>): Promise<Uint8Array> {
  const ceremony = recovery ? "recover" : "register";
  if (recovery ? env.YINWYR_ENABLE_CLEAN_DEVICE_RECOVERY !== "true" || env.YINWYR_ENABLE_CONTROL !== "true" : env.YINWYR_ENABLE_ENROLLMENT !== "true")
    throw new ApiError(503, "enrollment_unavailable", "Enrollment is not enabled.");

  const fields = decodeCborIntMap(body);
  const challengeId = fields.get(1);
  const genesis = bytes(fields.get(2), 64, LIMITS.maxControlBytes);
  const capHash = bytes(fields.get(3), 32);
  const passwordKey = fields.get(4);
  const passwordSalt = fields.get(5);
  const passwordIterations = fields.get(6);
  const deviceProof = bytes(fields.get(7), 64);

  if (fields.size !== 7 || typeof challengeId !== "string" || !/^[0-9a-f-]{36}$/.test(challengeId) ||
      !isPasswordKey(passwordKey) || !isPasswordSalt(passwordSalt) || !isPasswordIterations(passwordIterations))
    invalid();

  // Bind the password credential to the enrollment or recovery challenge.
  const bindingV2 = await sha384(encodeCbor([recovery ? "yinwyr-recovery-v2" : "yinwyr-enrollment-v2",
    genesis, capHash, passwordSalt, passwordIterations, passwordKey]));
  const challenge = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT account_id, nonce, registration_binding FROM challenges WHERE challenge_id = ? AND ceremony = ? AND used = 0 AND expires_at > ?"
  ).bind(challengeId, ceremony, nowSec).first<{ account_id: string; nonce: ArrayBuffer; registration_binding: ArrayBuffer | null }>();
  if (!challenge?.registration_binding) {
    throw new ApiError(401, "invalid_challenge", "Enrollment challenge expired or does not match this account.");
  }
  const storedBinding = new Uint8Array(challenge.registration_binding);
  if (!constantTimeEqual(storedBinding, bindingV2)) {
    throw new ApiError(401, "invalid_challenge", "Enrollment challenge expired or does not match this account.");
  }
  const binding = bindingV2;

  const parsed = recovery ? await verifyRecoveryReset(genesis) : await verifyAccountGenesis(genesis);
  const account = toHex(parsed.accountId);
  if (challenge.account_id !== account || !parsed.targetDevice) invalid();
  const device = parsed.targetDevice;
  const deviceHex = toHex(device.deviceId);
  const nonce = new Uint8Array(challenge.nonce);
  const proofMessage = encodeCbor([recovery ? "yinwyr-recovery-device-v1" : "yinwyr-enroll-device-v1", nonce, binding]);
  if (!await verifyP256Signature(device.servicePub, proofMessage, deviceProof))
    throw new ApiError(401, "invalid_device_pop", "Enrollment device proof failed.");

  // The shared enrollment row is charged only after the device proof verifies,
  // so junk submissions spend only their small per-address allowance.
  await admit?.();

  const verifier = await passwordVerifier(passwordSalt, passwordIterations, passwordKey);
  const head = await sha384(genesis);
  const headHex = toHex(head);
  const db = env.YINWYR_ACCOUNTS;

  if (recovery) return completeRecovery(env, db, account, deviceHex, parsed, genesis, capHash, passwordSalt,
    passwordIterations, verifier, headHex, challengeId, nowSec, binding);

  // If the previous registration committed but its reply was lost, the same
  // signed genesis, device key and password can finish the pending enrollment.
  const existing = await db.prepare(
    `SELECT a.handle, a.head_digest, a.is_retired, d.service_p256_pub, d.is_revoked,
            p.salt, p.iterations, p.verifier
     FROM accounts a
     JOIN devices d ON d.account_id = a.account_id
     JOIN password_credentials p ON p.account_id = a.account_id
     WHERE a.account_id = ? AND d.device_id = ?`
  ).bind(account, deviceHex).first<{
    handle: string;
    head_digest: string;
    is_retired: number;
    service_p256_pub: ArrayBuffer;
    is_revoked: number;
    salt: ArrayBuffer;
    iterations: number;
    verifier: ArrayBuffer;
  }>();

  if (existing) {
    const same = existing.handle === parsed.handle && existing.head_digest === headHex &&
      existing.is_retired === 0 && existing.is_revoked === 0 &&
      constantTimeEqual(new Uint8Array(existing.service_p256_pub), device.servicePub) &&
      existing.iterations === passwordIterations &&
      constantTimeEqual(new Uint8Array(existing.salt), passwordSalt) &&
      constantTimeEqual(new Uint8Array(existing.verifier), verifier);
    if (!same) throw new ApiError(409, "enrollment_conflict", "Account enrollment no longer matches this identity.");
    const consumed = await db.prepare(
      "UPDATE challenges SET used = 1 WHERE challenge_id = ? AND ceremony = 'register' AND account_id = ? AND used = 0 AND expires_at > ?"
    ).bind(challengeId, account, nowSec).run();
    if ((consumed.meta?.changes ?? 0) !== 1) throw new ApiError(401, "invalid_challenge", "Challenge already consumed.");
    const session = await createSession(env, account, deviceHex, nowSec);
    return encodeCbor(new Map<number, CborValue>([[1, head], [2, session.token], [3, session.expiresAt]]));
  }

  // A handle released by a rename stays on hold (see handleControlAdvance),
  // so genesis cannot claim it the moment it frees up.
  const held = await db.prepare(
    "SELECT released_at FROM released_handles WHERE handle = ?"
  ).bind(parsed.handle).first<{ released_at: number }>();
  if (held && held.released_at + LIMITS.handleCooldownSeconds > nowSec) {
    throw new ApiError(409, "handle_on_hold", "That username is not available yet.");
  }

  try {
    await db.batch([
      db.prepare(`INSERT INTO accounts(account_id, handle, recovery_pub, admin_pub, recovery_generation, sequence, head_digest,
        deletion_floor, sync_generation, sync_enabled, is_retired, updated_at)
        VALUES(?, (SELECT ? FROM challenges WHERE challenge_id = ? AND ceremony = 'register' AND account_id = ?
          AND registration_binding = ? AND used = 0 AND expires_at > ?), ?, ?, 1, 0, ?, 0, 0, 0, 0, ?)`)
        .bind(account, parsed.handle, challengeId, account, binding, nowSec, parsed.recoveryPub, parsed.adminPub, headHex, nowSec),
      db.prepare("INSERT INTO control_log(account_id,recovery_generation,sequence,digest,cose_bytes,created_at) VALUES(?,1,0,?,?,?)")
        .bind(account, headHex, genesis, nowSec),
      db.prepare("INSERT INTO devices(device_id,account_id,service_p256_pub,mls_pub,archive_pub,write_cap_hash,is_revoked,added_at) VALUES(?,?,?,?,?,?,0,?)")
        .bind(deviceHex, account, device.servicePub, device.mlsPub, device.archivePub, toHex(capHash), nowSec),
      db.prepare("INSERT INTO password_credentials(account_id,salt,iterations,verifier,updated_at) VALUES(?,?,?,?,?)")
        .bind(account, passwordSalt, passwordIterations, verifier, nowSec),
      db.prepare("UPDATE challenges SET used = 1 WHERE challenge_id = ? AND used = 0")
        .bind(challengeId)
    ]);
  } catch (err) {
    const message = err instanceof Error ? err.message : "";
    if (message.includes("UNIQUE") || message.includes("NOT NULL"))
      throw new ApiError(409, "enrollment_conflict", "Account, handle or challenge is no longer available.");
    throw err;
  }

  const session = await createSession(env, account, deviceHex, nowSec);
  return encodeCbor(new Map<number, CborValue>([[1, head], [2, session.token], [3, session.expiresAt]]));
}

async function completeRecovery(
  env: Env,
  db: D1Database,
  account: string,
  deviceHex: string,
  parsed: Awaited<ReturnType<typeof verifyRecoveryReset>>,
  genesis: Uint8Array,
  capHash: Uint8Array,
  passwordSalt: Uint8Array,
  passwordIterations: number,
  verifier: Uint8Array,
  headHex: string,
  challengeId: string,
  nowSec: number,
  binding: Uint8Array
): Promise<Uint8Array> {
  const device = parsed.targetDevice!;
  const existing = await db.prepare(
    `SELECT a.head_digest, a.recovery_generation, a.admin_pub, a.is_retired,
            d.service_p256_pub, d.is_revoked, p.salt, p.iterations, p.verifier
     FROM accounts a
     JOIN devices d ON d.account_id = a.account_id
     JOIN password_credentials p ON p.account_id = a.account_id
     WHERE a.account_id = ? AND d.device_id = ?`
  ).bind(account, deviceHex).first<{
    head_digest: string;
    recovery_generation: number;
    admin_pub: ArrayBuffer;
    is_retired: number;
    service_p256_pub: ArrayBuffer;
    is_revoked: number;
    salt: ArrayBuffer;
    iterations: number;
    verifier: ArrayBuffer;
  }>();
  if (existing && existing.head_digest === headHex && existing.is_retired === 0 && existing.is_revoked === 0 &&
      existing.recovery_generation === parsed.recoveryGeneration &&
      constantTimeEqual(new Uint8Array(existing.admin_pub), parsed.adminPub) &&
      constantTimeEqual(new Uint8Array(existing.service_p256_pub), device.servicePub) &&
      existing.iterations === passwordIterations &&
      constantTimeEqual(new Uint8Array(existing.salt), passwordSalt) &&
      constantTimeEqual(new Uint8Array(existing.verifier), verifier)) {
    const consumed = await db.prepare(
      "UPDATE challenges SET used = 1 WHERE challenge_id = ? AND ceremony = 'recover' AND account_id = ? AND used = 0 AND expires_at > ? AND registration_binding IS NOT NULL"
    ).bind(challengeId, account, nowSec).run();
    if ((consumed.meta?.changes ?? 0) !== 1) throw new ApiError(401, "invalid_challenge", "Challenge already consumed.");
    const session = await createSession(env, account, deviceHex, nowSec);
    return encodeCbor(new Map<number, CborValue>([[1, new Uint8Array(await sha384(genesis))], [2, session.token], [3, session.expiresAt]]));
  }

  const current = await db.prepare(
    "SELECT recovery_pub,admin_pub,handle,recovery_generation,head_digest,deletion_floor,sync_generation,is_retired FROM accounts WHERE account_id=?"
  ).bind(account).first<{
    recovery_pub: ArrayBuffer;
    admin_pub: ArrayBuffer;
    handle: string;
    recovery_generation: number;
    head_digest: string;
    deletion_floor: number;
    sync_generation: number;
    is_retired: number;
  }>();

  if (!current || current.is_retired || current.handle !== parsed.handle ||
      !constantTimeEqual(new Uint8Array(current.recovery_pub), parsed.recoveryPub) ||
      constantTimeEqual(new Uint8Array(current.admin_pub), parsed.adminPub) ||
      parsed.recoveryGeneration !== current.recovery_generation + 1 ||
      toHex(parsed.previousDigest) !== current.head_digest ||
      parsed.deletionFloor! <= Math.max(current.deletion_floor, current.sync_generation))
    throw new ApiError(409, "recovery_conflict", "Recovery authority or predecessor changed.");
  await requireControlLogRoom(db, account, genesis.length, parsed.operation);

  const history = await db.prepare("SELECT device_id,service_p256_pub,mls_pub,archive_pub FROM devices WHERE account_id=?")
    .bind(account).all<{ device_id: string; service_p256_pub: ArrayBuffer; mls_pub: ArrayBuffer; archive_pub: ArrayBuffer }>();
  const normalizeService = async (key: Uint8Array) => new Uint8Array(await crypto.subtle.exportKey("raw",
    await crypto.subtle.importKey(key.length === 65 && key[0] === 4 ? "raw" : "spki", key,
      { name: "ECDSA", namedCurve: "P-256" }, true, ["verify"])) as ArrayBuffer);
  const nextService = await normalizeService(device.servicePub);
  for (const old of history.results) {
    if (old.device_id === deviceHex ||
        constantTimeEqual(await normalizeService(new Uint8Array(old.service_p256_pub)), nextService) ||
        [new Uint8Array(old.mls_pub), new Uint8Array(old.archive_pub), new Uint8Array(current.admin_pub)].some(k =>
          [parsed.adminPub, device.mlsPub, device.archivePub].some(n => constantTimeEqual(k, n))))
      throw new ApiError(409, "recovery_conflict", "Recovery requires fresh device and administrator keys.");
  }

  const requestId = await requireRecoveryWait(db, account, current.head_digest, binding, nowSec);
  try {
    await db.batch([
      // This insert fails the entire transaction if cancellation won the race.
      db.prepare(`INSERT INTO control_log(account_id,recovery_generation,sequence,digest,cose_bytes,created_at)
        VALUES((SELECT a.account_id FROM accounts a JOIN challenges c ON c.account_id=a.account_id
          JOIN recovery_requests r ON r.account_id=a.account_id
          WHERE a.account_id=? AND a.head_digest=? AND a.is_retired=0 AND c.challenge_id=?
          AND c.ceremony='recover' AND c.used=0 AND c.expires_at>? AND c.registration_binding=?
          AND r.request_id=? AND r.predecessor=a.head_digest AND r.binding=c.registration_binding
          AND r.ready_at<=? AND r.rejected_at IS NULL),?,0,?,?,?)`)
        .bind(account, current.head_digest, challengeId, nowSec, binding,
          requestId, nowSec, parsed.recoveryGeneration, headHex, genesis, nowSec),
      db.prepare("UPDATE accounts SET admin_pub=?,recovery_generation=?,sequence=0,head_digest=?,deletion_floor=?,sync_enabled=0,updated_at=? WHERE account_id=? AND head_digest=?")
        .bind(parsed.adminPub, parsed.recoveryGeneration, headHex, parsed.deletionFloor, nowSec, account, current.head_digest),
      db.prepare("UPDATE devices SET is_revoked=1 WHERE account_id=?").bind(account),
      db.prepare("DELETE FROM sessions WHERE account_id=?").bind(account),
      db.prepare("DELETE FROM key_packages WHERE account_id=?").bind(account),
      db.prepare("UPDATE mailbox_capabilities SET is_active=0 WHERE device_id IN (SELECT device_id FROM devices WHERE account_id=?)").bind(account),
      db.prepare("DELETE FROM linked_devices WHERE account_id=?").bind(account),
      db.prepare("DELETE FROM password_limits WHERE account_id=?").bind(account),
      db.prepare("DELETE FROM password_credentials WHERE account_id=?").bind(account),
      ...leaveCallsOnRevocation(env, account, null, nowSec),
      db.prepare(
        `INSERT INTO pending_purges(kind, target_id, account_id, next_attempt_at, created_at, history_floor)
         VALUES('history', ?, ?, ?, ?, ?)
         ON CONFLICT(kind, target_id) DO UPDATE SET history_floor=excluded.history_floor,
           next_attempt_at=excluded.next_attempt_at, attempts=0, dead_lettered=0, last_error=NULL
         WHERE pending_purges.history_floor < excluded.history_floor`
      ).bind(account, account, nowSec, nowSec, parsed.deletionFloor),
      db.prepare("UPDATE challenges SET used=1 WHERE account_id=? OR challenge_id=?").bind(account, challengeId),
      db.prepare("DELETE FROM recovery_requests WHERE account_id=? AND request_id=?").bind(account, requestId),
      db.prepare("INSERT INTO devices(device_id,account_id,service_p256_pub,mls_pub,archive_pub,write_cap_hash,is_revoked,added_at) VALUES(?,?,?,?,?,?,0,?)")
        .bind(deviceHex, account, device.servicePub, device.mlsPub, device.archivePub, toHex(capHash), nowSec),
      db.prepare("INSERT INTO password_credentials(account_id,salt,iterations,verifier,updated_at) VALUES(?,?,?,?,?)")
        .bind(account, passwordSalt, passwordIterations, verifier, nowSec)
    ]);
  } catch (err) {
    if (err instanceof Error && /constraint/i.test(err.message))
      throw new ApiError(409, "recovery_conflict", "Recovery authority, challenge or device changed.");
    throw err;
  }

  await Promise.allSettled((history.results ?? []).map(old =>
    closeWakeSockets(env, account, old.device_id)));
  const session = await createSession(env, account, deviceHex, nowSec);
  return encodeCbor(new Map<number, CborValue>([[1, new Uint8Array(await sha384(genesis))], [2, session.token], [3, session.expiresAt]]));
}
