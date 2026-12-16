import { decodeCbor, decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { allowedWebAuthnOrigins, base64UrlEncode, constantTimeEqual, sha256, sha384, verifyWebAuthnAssertion, verifyP256Signature, toHex } from "./crypto.js";
import { verifyAccountGenesis, verifyRecoveryReset } from "./genesis.js";
import { ApiError, Env, LIMITS } from "./types.js";

function invalid(): never {
  throw new ApiError(400, "invalid_enrollment", "Invalid account enrollment proof.");
}

function bytes(value: unknown, min: number, max = min): Uint8Array {
  if (!(value instanceof Uint8Array) || value.length < min || value.length > max) invalid();
  return value;
}

export async function readCredential(attestation: Uint8Array, clientData: Uint8Array, challenge: Uint8Array, rpId: string, allowedOrigins: readonly string[]) {
  let data: { type?: string; challenge?: string; origin?: string; crossOrigin?: boolean; topOrigin?: string };
  try {
    data = JSON.parse(new TextDecoder("utf-8", { fatal: true, ignoreBOM: false }).decode(clientData));
  } catch { invalid(); }
  if (!data || data.type !== "webauthn.create" || data.challenge !== base64UrlEncode(challenge) ||
      typeof data.origin !== "string" || !allowedOrigins.includes(data.origin) || (data.crossOrigin !== undefined && data.crossOrigin !== false) ||
      data.topOrigin !== undefined) invalid();

  // Request "none" attestation to avoid disclosing authenticator identity. It does not attest hardware.
  const obj = decodeCbor(attestation);
  if (!(obj instanceof Map) || obj.size !== 3 || obj.get("fmt") !== "none" ||
      !(obj.get("attStmt") instanceof Map) || (obj.get("attStmt") as Map<unknown, unknown>).size !== 0) invalid();
  const auth = bytes(obj.get("authData"), 56, 4096);
  if (!constantTimeEqual(auth.subarray(0, 32), await sha256(new TextEncoder().encode(rpId)))) invalid();
  const flags = auth[32]!;
  if ((flags & 0x45) !== 0x45 || (flags & 0xa2) !== 0 || (flags & 0x18) === 0x10) invalid();
  const length = new DataView(auth.buffer, auth.byteOffset, auth.byteLength).getUint16(53, false);
  if (length < 1 || length > 1023 || 55 + length >= auth.length) invalid();
  const credentialId = auth.slice(55, 55 + length);
  const cose = decodeCborIntMap(auth.subarray(55 + length));
  if (cose.size !== 5 || cose.get(1) !== 2 || cose.get(3) !== -7 || cose.get(-1) !== 1) invalid();
  const publicKey = new Uint8Array(65);
  publicKey[0] = 4;
  publicKey.set(bytes(cose.get(-2), 32), 1);
  publicKey.set(bytes(cose.get(-3), 32), 33);
  return { credentialId, publicKey, origin: data.origin };
}

export async function completeEnrollment(env: Env, body: Uint8Array, nowSec: number, recovery = false): Promise<Uint8Array> {
  const ceremony = recovery ? "recover" : "register";
  if (recovery ? env.YINWYR_ENABLE_RECOVERY !== "true" || env.YINWYR_ENABLE_CONTROL !== "true" : env.YINWYR_ENABLE_ENROLLMENT !== "true") throw new ApiError(503, "enrollment_unavailable", "Enrollment is not enabled.");
  const rpId = env.YINWYR_RP_ID;
  if (!rpId || rpId.endsWith(".example")) throw new ApiError(503, "rp_unavailable", "Passkey service is not configured.");
  const fields = decodeCborIntMap(body);
  const challengeId = fields.get(1);
  const originalChallengeId = fields.get(10);
  if ((fields.size !== 9 && fields.size !== 10) || typeof challengeId !== "string" ||
      !/^[0-9a-f-]{36}$/.test(challengeId) ||
      (fields.size === 10 && (typeof originalChallengeId !== "string" ||
        !/^[0-9a-f-]{36}$/.test(originalChallengeId) || originalChallengeId === challengeId))) invalid();
  const genesis = bytes(fields.get(2), 64, LIMITS.maxControlBytes);
  const capHash = bytes(fields.get(3), 32);
  const attestation = bytes(fields.get(4), 1, 8192);
  const createData = bytes(fields.get(5), 1, 4096);
  const authData = bytes(fields.get(6), 37);
  const getData = bytes(fields.get(7), 1, 4096);
  const assertion = bytes(fields.get(8), 8, 80);
  const deviceProof = bytes(fields.get(9), 64);

  const binding = await sha384(encodeCbor(recovery ? ["yinwyr-recovery-v1", genesis, capHash] : [genesis, capHash]));
  const challenge = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT account_id, nonce, registration_binding FROM challenges WHERE challenge_id = ? AND ceremony = ? AND used = 0 AND expires_at > ?"
  ).bind(challengeId, ceremony, nowSec).first<{ account_id: string; nonce: ArrayBuffer; registration_binding: ArrayBuffer | null }>();
  if (!challenge?.registration_binding || !constantTimeEqual(new Uint8Array(challenge.registration_binding), binding))
    throw new ApiError(401, "invalid_challenge", "Enrollment challenge expired or does not match this account.");

  const parsed = recovery ? await verifyRecoveryReset(genesis) : await verifyAccountGenesis(genesis);
  const account = toHex(parsed.accountId);
  if (challenge.account_id !== account || !parsed.targetDevice) invalid();
  const device = parsed.targetDevice;
  const nonce = new Uint8Array(challenge.nonce);
  // After an interrupted enrollment, keep the original credential. Its creation data
  // is checked against the original server challenge; possession is proved anew below.
  let creationNonce = nonce;
  if (typeof originalChallengeId === "string") {
    const original = await env.YINWYR_ACCOUNTS.prepare(
      "SELECT account_id, nonce, registration_binding FROM challenges WHERE challenge_id = ? AND ceremony = ? AND used = 0"
    ).bind(originalChallengeId, ceremony).first<{ account_id: string; nonce: ArrayBuffer; registration_binding: ArrayBuffer | null }>();
    if (!original?.registration_binding || original.account_id !== account ||
        !constantTimeEqual(new Uint8Array(original.registration_binding), binding))
      throw new ApiError(401, "invalid_challenge", "Original enrollment challenge does not match this account.");
    creationNonce = new Uint8Array(original.nonce);
  }
  const credential = await readCredential(attestation, createData, creationNonce, rpId, allowedWebAuthnOrigins(env));

  // None attestation is not proof of possession. Verify a separate assertion from the newly created key.
  const assertionChallenge = await sha256(encodeCbor([recovery ? "yinwyr-recovery-assertion-v1" : "yinwyr-enroll-assertion-v1", nonce, binding, credential.credentialId]));
  if (!await verifyWebAuthnAssertion({ rpId, allowedOrigins: [credential.origin],
      expectedChallenge: assertionChallenge, publicKey: credential.publicKey,
      authenticatorData: authData, clientDataJson: getData, signature: assertion }))
    throw new ApiError(401, "invalid_webauthn", "Enrollment credential proof failed.");

  const deviceMessage = encodeCbor([recovery ? "yinwyr-recovery-device-v1" : "yinwyr-enroll-device-v1", nonce, binding, credential.credentialId, credential.publicKey]);
  if (!await verifyP256Signature(device.servicePub, deviceMessage, deviceProof))
    throw new ApiError(401, "invalid_device_pop", "Enrollment device proof failed.");

  const db = env.YINWYR_ACCOUNTS;
  const dev = toHex(device.deviceId);
  const head = await sha384(genesis);
  const token = crypto.getRandomValues(new Uint8Array(32));
  const tokenHash = toHex(await sha256(token));
  const expires = nowSec + LIMITS.sessionTtlSeconds;
  const credHash = toHex(await sha256(credential.credentialId));
  if (recovery) {
    // The signed reset must extend the exact current authority. Never overwrite an
    // existing device identity, even if its service credential was revoked.
    const current = await db.prepare("SELECT recovery_pub,admin_pub,handle,recovery_generation,head_digest,deletion_floor,sync_generation,is_retired FROM accounts WHERE account_id=?")
      .bind(account).first<{recovery_pub:ArrayBuffer;admin_pub:ArrayBuffer;handle:string;recovery_generation:number;head_digest:string;deletion_floor:number;sync_generation:number;is_retired:number}>();
    if (!current || current.is_retired || current.handle !== parsed.handle ||
        !constantTimeEqual(new Uint8Array(current.recovery_pub),parsed.recoveryPub) ||
        constantTimeEqual(new Uint8Array(current.admin_pub),parsed.adminPub) ||
        parsed.recoveryGeneration !== current.recovery_generation + 1 ||
        toHex(parsed.previousDigest) !== current.head_digest ||
        parsed.deletionFloor! <= Math.max(current.deletion_floor,current.sync_generation))
      throw new ApiError(409,"recovery_conflict","Recovery authority or predecessor changed.");
    const history = await db.prepare("SELECT device_id,service_p256_pub,mls_pub,archive_pub FROM devices WHERE account_id=?")
      .bind(account).all<{device_id:string;service_p256_pub:ArrayBuffer;mls_pub:ArrayBuffer;archive_pub:ArrayBuffer}>();
    const normalizeService = async (key: Uint8Array) => new Uint8Array(await crypto.subtle.exportKey("raw",
      await crypto.subtle.importKey(key.length===65&&key[0]===4?"raw":"spki",key,{name:"ECDSA",namedCurve:"P-256"},true,["verify"])) as ArrayBuffer);
    const nextService=await normalizeService(device.servicePub);
    for(const old of history.results) {
      if(old.device_id===dev || constantTimeEqual(await normalizeService(new Uint8Array(old.service_p256_pub)),nextService) ||
         [new Uint8Array(old.mls_pub),new Uint8Array(old.archive_pub),new Uint8Array(current.admin_pub)].some(k=>
           [parsed.adminPub,device.mlsPub,device.archivePub].some(n=>constantTimeEqual(k,n))))
        throw new ApiError(409,"recovery_conflict","Recovery requires fresh device and administrator keys.");
    }
    try {
      // A failed predecessor or challenge check produces a NULL account_id in the
      // NOT NULL log insert; D1 rolls back the entire reset, including revocations.
      await db.batch([
        db.prepare(`INSERT INTO control_log(account_id,recovery_generation,sequence,digest,cose_bytes,created_at)
          VALUES((SELECT a.account_id FROM accounts a JOIN challenges c ON c.account_id=a.account_id
            JOIN challenges o ON o.account_id=a.account_id
            WHERE a.account_id=? AND a.head_digest=? AND a.is_retired=0 AND c.challenge_id=?
            AND c.ceremony='recover' AND c.used=0 AND c.expires_at>? AND c.registration_binding=?
            AND o.challenge_id=? AND o.ceremony='recover' AND o.used=0 AND o.registration_binding=?),?,0,?,?,?)`)
          .bind(account,current.head_digest,challengeId,nowSec,binding,originalChallengeId??challengeId,binding,
            parsed.recoveryGeneration,toHex(head),genesis,nowSec),
        db.prepare("UPDATE accounts SET admin_pub=?,recovery_generation=?,sequence=0,head_digest=?,deletion_floor=?,sync_enabled=0,updated_at=? WHERE account_id=? AND head_digest=?")
          .bind(parsed.adminPub,parsed.recoveryGeneration,toHex(head),parsed.deletionFloor,nowSec,account,current.head_digest),
        db.prepare("UPDATE devices SET is_revoked=1 WHERE account_id=?").bind(account),
        db.prepare("UPDATE passkeys SET revoked=1 WHERE account_id=?").bind(account),
        db.prepare("DELETE FROM sessions WHERE account_id=?").bind(account),
        db.prepare("DELETE FROM key_packages WHERE account_id=?").bind(account),
        db.prepare("UPDATE mailbox_capabilities SET is_active=0 WHERE device_id IN (SELECT device_id FROM devices WHERE account_id=?)").bind(account),
        db.prepare("UPDATE challenges SET used=1 WHERE account_id=?").bind(account),
        db.prepare("INSERT INTO devices(device_id,account_id,service_p256_pub,mls_pub,archive_pub,write_cap_hash,is_revoked,added_at) VALUES(?,?,?,?,?,?,0,?)")
          .bind(dev,account,device.servicePub,device.mlsPub,device.archivePub,toHex(capHash),nowSec),
        db.prepare("INSERT INTO passkeys(credential_hash,account_id,public_key,revoked) VALUES(?,?,?,0)")
          .bind(credHash,account,credential.publicKey),
        db.prepare("INSERT INTO sessions(token_hash,account_id,device_id,scope,expires_at) VALUES(?,?,?,'linked',?)")
          .bind(tokenHash,account,dev,expires)
      ]);
    } catch (err) {
      if (err instanceof Error && /constraint/i.test(err.message))
        throw new ApiError(409,"recovery_conflict","Recovery authority, challenge or credential changed.");
      throw err;
    }
    return encodeCbor(new Map<number,CborValue>([[1,head],[2,toHex(token)],[3,expires]]));
  }
  try {
    // D1 batches are transactional. A missing/consumed challenge makes the NOT NULL handle expression fail,
    // so a competing completion cannot create an account, credential, or session after the first succeeds.
    await db.batch([
      db.prepare(`INSERT INTO accounts(account_id, handle, recovery_pub, admin_pub, recovery_generation, sequence, head_digest,
        deletion_floor, sync_generation, sync_enabled, is_retired, updated_at)
        VALUES(?, (SELECT ? FROM challenges WHERE challenge_id = ? AND ceremony = 'register' AND account_id = ?
          AND registration_binding = ? AND used = 0 AND expires_at > ?), ?, ?, 1, 0, ?, 0, 0, 0, 0, ?)`)
        .bind(account, parsed.handle, challengeId, account, binding, nowSec, parsed.recoveryPub, parsed.adminPub, toHex(head), nowSec),
      db.prepare("INSERT INTO control_log(account_id,recovery_generation,sequence,digest,cose_bytes,created_at) VALUES(?,1,0,?,?,?)")
        .bind(account, toHex(head), genesis, nowSec),
      db.prepare("INSERT INTO devices(device_id,account_id,service_p256_pub,mls_pub,archive_pub,write_cap_hash,is_revoked,added_at) VALUES(?,?,?,?,?,?,0,?)")
        .bind(dev, account, device.servicePub, device.mlsPub, device.archivePub, toHex(capHash), nowSec),
      db.prepare("INSERT INTO passkeys(credential_hash,account_id,public_key,revoked) VALUES(?,?,?,0)")
        .bind(credHash, account, credential.publicKey),
      db.prepare("INSERT INTO sessions(token_hash,account_id,device_id,scope,expires_at) VALUES(?,?,?,'linked',?)")
        .bind(tokenHash, account, dev, expires),
      db.prepare("UPDATE challenges SET used = 1 WHERE challenge_id = ? OR challenge_id = ?")
        .bind(challengeId, originalChallengeId ?? challengeId)
    ]);
  } catch (err) {
    const message = err instanceof Error ? err.message : "";
    if (message.includes("UNIQUE") || message.includes("NOT NULL"))
      throw new ApiError(409, "enrollment_conflict", "Account, handle, credential or challenge is no longer available.");
    throw err;
  }
  return encodeCbor(new Map<number, CborValue>([[1, head], [2, toHex(token)], [3, expires]]));
}
