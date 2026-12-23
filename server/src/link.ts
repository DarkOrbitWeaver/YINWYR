import { decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { constantTimeEqual, parseCoseControlStructure, sha384, toHex, verifyP256Signature } from "./crypto.js";
import { createSession } from "./auth.js";
import { ApiError, type Env } from "./types.js";

export async function completeLinkEnrollment(env: Env, body: Uint8Array, now: number, admit?: () => Promise<void>): Promise<Uint8Array> {
  if (env.YINWYR_ENABLE_LINK !== "true" || env.YINWYR_ENABLE_CONTROL !== "true")
    throw new ApiError(503, "link_unavailable", "Device enrollment unavailable.");

  const fields = decodeCborIntMap(body);
  const challengeId = fields.get(1);
  const account = fields.get(2);
  const device = fields.get(3);
  const digest = fields.get(4);
  const deviceProof = fields.get(5);

  if (typeof challengeId !== "string" || !/^[0-9a-f-]{36}$/.test(challengeId) || fields.size !== 5 ||
      !(account instanceof Uint8Array) || account.length !== 32 ||
      !(device instanceof Uint8Array) || device.length !== 16 ||
      !(digest instanceof Uint8Array) || digest.length !== 48 ||
      !(deviceProof instanceof Uint8Array) || deviceProof.length !== 64)
    throw new ApiError(400, "invalid_link", "Invalid linked-device enrollment.");

  const accountHex = toHex(account);
  const deviceHex = toHex(device);
  const digestHex = toHex(digest);
  const binding = await sha384(encodeCbor(["yinwyr-link-enrollment-v1", account, device, digest]));
  const db = env.YINWYR_ACCOUNTS;

  const challenge = await db.prepare(
    "SELECT nonce, registration_binding FROM challenges WHERE challenge_id = ? AND ceremony = 'link' AND account_id = ? AND used = 0 AND expires_at > ?"
  ).bind(challengeId, accountHex, now).first<{ nonce: ArrayBuffer; registration_binding: ArrayBuffer | null }>();
  if (!challenge?.registration_binding || !constantTimeEqual(new Uint8Array(challenge.registration_binding), binding))
    throw new ApiError(401, "invalid_challenge", "Link challenge unavailable.");

  const approved = await db.prepare(
    `SELECT d.service_p256_pub, l.cose_bytes
     FROM devices d
     JOIN accounts a ON a.account_id = d.account_id
     JOIN control_log l ON l.account_id = a.account_id
     WHERE a.account_id = ? AND d.device_id = ? AND a.is_retired = 0 AND d.is_revoked = 0 AND l.digest = ?`
  ).bind(accountHex, deviceHex, digestHex).first<{ service_p256_pub: ArrayBuffer; cose_bytes: ArrayBuffer }>();
  if (!approved) throw new ApiError(403, "link_unapproved", "Device has no unused signed admission.");

  const record = new Uint8Array(approved.cose_bytes);
  const parsed = parseCoseControlStructure(record);
  if (parsed.operation !== 2 || !parsed.targetDevice ||
      !constantTimeEqual(parsed.accountId, account) ||
      !constantTimeEqual(parsed.targetDevice.deviceId, device) ||
      !constantTimeEqual(parsed.targetDevice.servicePub, new Uint8Array(approved.service_p256_pub)) ||
      !constantTimeEqual(await sha384(record), digest))
    throw new ApiError(400, "invalid_link", "Linked device admission does not match this request.");

  const nonce = new Uint8Array(challenge.nonce);
  if (!await verifyP256Signature(parsed.targetDevice.servicePub,
      encodeCbor(["yinwyr-link-device-v1", nonce, binding]), deviceProof))
    throw new ApiError(401, "invalid_device_pop", "Approved device key proof failed.");
  await admit?.();

  const password = await db.prepare(
    "SELECT salt, iterations FROM password_credentials WHERE account_id = ?"
  ).bind(accountHex).first<{ salt: ArrayBuffer; iterations: number }>();
  if (!password) throw new ApiError(409, "password_unavailable", "Account password credential is unavailable.");

  const existing = await db.prepare(
    "SELECT account_id, control_digest FROM linked_devices WHERE device_id = ?"
  ).bind(deviceHex).first<{ account_id: string; control_digest: string }>();
  if (existing) {
    if (existing.account_id !== accountHex || existing.control_digest !== digestHex)
      throw new ApiError(409, "link_conflict", "Device link already belongs to another admission.");
  } else {
    try {
      const inserted = await db.prepare(
        `INSERT INTO linked_devices(device_id, account_id, control_digest, created_at)
         SELECT ?, ?, ?, ?
         WHERE EXISTS (
           SELECT 1 FROM devices d
           JOIN accounts a ON a.account_id = d.account_id
           JOIN challenges c ON c.account_id = a.account_id
           WHERE a.account_id = ? AND d.device_id = ? AND a.is_retired = 0 AND d.is_revoked = 0
             AND c.challenge_id = ? AND c.ceremony = 'link' AND c.registration_binding = ?
             AND c.used = 0 AND c.expires_at > ?
         )`
      ).bind(deviceHex, accountHex, digestHex, now, accountHex, deviceHex, challengeId, binding, now).run();
      if ((inserted.meta?.changes ?? 0) !== 1)
        throw new ApiError(401, "invalid_challenge", "Link challenge unavailable.");
    } catch (error) {
      if (error instanceof ApiError) throw error;
      if (error instanceof Error && /constraint/i.test(error.message))
        throw new ApiError(409, "link_conflict", "Admission or device link already changed.");
      throw error;
    }
  }

  const consumed = await db.prepare(
    "UPDATE challenges SET used = 1 WHERE challenge_id = ? AND ceremony = 'link' AND account_id = ? AND used = 0 AND expires_at > ?"
  ).bind(challengeId, accountHex, now).run();
  if ((consumed.meta?.changes ?? 0) !== 1)
    throw new ApiError(401, "invalid_challenge", "Link challenge already consumed.");

  const session = await createSession(env, accountHex, deviceHex, now);
  return encodeCbor(new Map<number, CborValue>([
    [1, session.token],
    [2, "linked"],
    [3, session.expiresAt],
    [4, new Uint8Array(password.salt)],
    [5, password.iterations],
  ]));
}