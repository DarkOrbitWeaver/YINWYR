import { decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { allowedWebAuthnOrigins, constantTimeEqual, parseCoseControlStructure, sha256, sha384, toHex,
  verifyP256Signature, verifyWebAuthnAssertion } from "./crypto.js";
import { readCredential } from "./enrollment.js";
import { ApiError, type Env, LIMITS } from "./types.js";

function invalid(): never {
  throw new ApiError(400,"invalid_link","Invalid linked-device enrollment.");
}
function bytes(value: unknown, min: number, max=min): Uint8Array {
  if (!(value instanceof Uint8Array) || value.length<min || value.length>max) invalid();
  return value;
}

export async function completeLinkEnrollment(env: Env, body: Uint8Array, now: number): Promise<Uint8Array> {
  if (env.YINWYR_ENABLE_LINK !== "true" || env.YINWYR_ENABLE_CONTROL !== "true")
    throw new ApiError(503,"link_unavailable","Device enrollment unavailable.");
  const rp = env.YINWYR_RP_ID;
  if (!rp || rp.endsWith(".example")) throw new ApiError(503,"rp_unavailable","Passkey service is not configured.");
  const f=decodeCborIntMap(body), challengeId=f.get(1), originalId=f.get(11);
  if (f.size!==10 && f.size!==11 || typeof challengeId!=="string" || !/^[0-9a-f-]{36}$/.test(challengeId) ||
      (f.size===11 && (typeof originalId!=="string" || !/^[0-9a-f-]{36}$/.test(originalId) || originalId===challengeId))) invalid();
  const account=bytes(f.get(2),32), device=bytes(f.get(3),16), digest=bytes(f.get(4),48);
  const aid=toHex(account), did=toHex(device), head=toHex(digest);
  const binding=await sha384(encodeCbor(["yinwyr-link-enrollment-v1",account,device,digest]));
  const db=env.YINWYR_ACCOUNTS;
  const challenge=await db.prepare("SELECT nonce,registration_binding FROM challenges WHERE challenge_id=? AND ceremony='link' AND account_id=? AND used=0 AND expires_at>?")
    .bind(challengeId,aid,now).first<{nonce:ArrayBuffer;registration_binding:ArrayBuffer|null}>();
  if (!challenge?.registration_binding || !constantTimeEqual(new Uint8Array(challenge.registration_binding),binding))
    throw new ApiError(401,"invalid_challenge","Link challenge unavailable.");
  const approved=await db.prepare(`SELECT d.service_p256_pub,l.cose_bytes FROM devices d
    JOIN accounts a ON a.account_id=d.account_id JOIN control_log l ON l.account_id=a.account_id
    WHERE a.account_id=? AND d.device_id=? AND a.is_retired=0 AND d.is_revoked=0 AND l.digest=?
    AND NOT EXISTS(SELECT 1 FROM linked_credentials WHERE device_id=d.device_id)`)
    .bind(aid,did,head).first<{service_p256_pub:ArrayBuffer;cose_bytes:ArrayBuffer}>();
  if (!approved) throw new ApiError(403,"link_unapproved","Device has no unused signed admission.");
  const record=new Uint8Array(approved.cose_bytes);
  const parsed=parseCoseControlStructure(record);
  if (parsed.operation!==2 || !parsed.targetDevice || !constantTimeEqual(parsed.accountId,account) ||
      !constantTimeEqual(parsed.targetDevice.deviceId,device) ||
      !constantTimeEqual(parsed.targetDevice.servicePub,new Uint8Array(approved.service_p256_pub)) ||
      !constantTimeEqual(await sha384(record),digest)) invalid();

  const nonce=new Uint8Array(challenge.nonce);
  let creationNonce=nonce;
  if (typeof originalId==="string") {
    const original=await db.prepare("SELECT nonce,registration_binding FROM challenges WHERE challenge_id=? AND ceremony='link' AND account_id=? AND used=0")
      .bind(originalId,aid).first<{nonce:ArrayBuffer;registration_binding:ArrayBuffer|null}>();
    if (!original?.registration_binding || !constantTimeEqual(new Uint8Array(original.registration_binding),binding))
      throw new ApiError(401,"invalid_challenge","Original link challenge unavailable.");
    creationNonce=new Uint8Array(original.nonce);
  }
  const credential=await readCredential(bytes(f.get(5),1,8192),bytes(f.get(6),1,4096),creationNonce,rp,allowedWebAuthnOrigins(env));
  const expected=await sha256(encodeCbor(["yinwyr-link-assertion-v1",nonce,binding,credential.credentialId]));
  if (!await verifyWebAuthnAssertion({rpId:rp,allowedOrigins:[credential.origin],expectedChallenge:expected,publicKey:credential.publicKey,
      authenticatorData:bytes(f.get(7),37),clientDataJson:bytes(f.get(8),1,4096),signature:bytes(f.get(9),8,80)}))
    throw new ApiError(401,"invalid_webauthn","New credential proof failed.");
  if (!await verifyP256Signature(parsed.targetDevice.servicePub,
      encodeCbor(["yinwyr-link-device-v1",nonce,binding,credential.credentialId,credential.publicKey]),bytes(f.get(10),64)))
    throw new ApiError(401,"invalid_device_pop","Approved device key proof failed.");

  const token=crypto.getRandomValues(new Uint8Array(32)), tokenHash=toHex(await sha256(token));
  const credHash=toHex(await sha256(credential.credentialId)), expires=now+LIMITS.sessionTtlSeconds;
  try {
    await db.batch([
      // The admission and both challenge bindings must still be valid at the
      // atomic write boundary. Revocation or another enrollment aborts all writes.
      db.prepare(`INSERT INTO linked_credentials(device_id,account_id,credential_hash,control_digest,created_at)
        VALUES((SELECT d.device_id FROM devices d JOIN accounts a ON a.account_id=d.account_id
        JOIN control_log l ON l.account_id=a.account_id JOIN challenges c ON c.account_id=a.account_id
        JOIN challenges o ON o.account_id=a.account_id
        WHERE a.account_id=? AND d.device_id=? AND a.is_retired=0 AND d.is_revoked=0 AND l.digest=?
        AND c.challenge_id=? AND c.ceremony='link' AND c.registration_binding=? AND c.used=0 AND c.expires_at>?
        AND o.challenge_id=? AND o.ceremony='link' AND o.registration_binding=? AND o.used=0),?,?,?,?)`)
        .bind(aid,did,head,challengeId,binding,now,originalId??challengeId,binding,aid,credHash,head,now),
      db.prepare("INSERT INTO passkeys(credential_hash,account_id,public_key,revoked) VALUES(?,?,?,0)")
        .bind(credHash,aid,credential.publicKey),
      db.prepare("INSERT INTO sessions(token_hash,account_id,device_id,scope,expires_at) VALUES(?,?,?,'linked',?)")
        .bind(tokenHash,aid,did,expires),
      db.prepare("UPDATE challenges SET used=1 WHERE challenge_id=? OR challenge_id=?").bind(challengeId,originalId??challengeId)
    ]);
  } catch (error) {
    if (error instanceof Error && /constraint/i.test(error.message))
      throw new ApiError(409,"link_conflict","Admission or credential already changed.");
    throw error;
  }
  return encodeCbor(new Map<number,CborValue>([[1,toHex(token)],[2,"linked"],[3,expires]]));
}
