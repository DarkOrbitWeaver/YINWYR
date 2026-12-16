import { decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { toHex } from "./crypto.js";
import { ApiError, type Env, type SessionContext } from "./types.js";

export async function updateMailboxCapability(env: Env, session: SessionContext, body: Uint8Array, now: number): Promise<Uint8Array> {
  const fields=decodeCborIntMap(body);
  const id=fields.get(1), generation=fields.get(2), hash=fields.get(3), active=fields.get(4), source=fields.get(5);
  const sibling=fields.has(5);
  if(fields.size!==(sibling?5:4) || (sibling && (!(source instanceof Uint8Array)||source.length!==16)) || !(id instanceof Uint8Array) || id.length!==16 ||
      typeof generation!=="number" || !Number.isSafeInteger(generation) || generation<1 ||
      !(hash instanceof Uint8Array) || hash.length!==32 || hash.every(x=>x===0) || typeof active!=="boolean")
    throw new ApiError(400,"invalid_capability","Malformed capability update.");
  if(session.scope!=="linked" || !session.tokenHash) throw new ApiError(403,"invalid_session","Linked device required.");
  const db=env.YINWYR_ACCOUNTS;
  const slot=toHex(id), digest=toHex(hash), sourceId=source instanceof Uint8Array?toHex(source):null;
  if(sourceId===session.deviceId)throw new ApiError(400,"invalid_capability","Sibling source must be another device.");
  try {
    // Only the recipient's current device session may alter its opaque slot.
    // Exact retries are idempotent; rotations and revocations advance one generation.
    const result=await db.prepare(`INSERT INTO mailbox_capabilities(device_id,capability_id,generation,capability_hash,is_active,source_device_id)
      SELECT d.device_id,?,?,?,?,? FROM devices d JOIN accounts a ON a.account_id=d.account_id
        JOIN sessions s ON s.account_id=a.account_id AND s.device_id=d.device_id
      WHERE d.device_id=? AND a.account_id=? AND a.is_retired=0 AND d.is_revoked=0
        AND s.token_hash=? AND s.scope='linked' AND s.expires_at>?
        AND (? IS NULL OR EXISTS(SELECT 1 FROM devices source WHERE source.device_id=? AND source.account_id=d.account_id AND source.is_revoked=0 AND source.device_id<>d.device_id))
        AND (EXISTS(SELECT 1 FROM mailbox_capabilities WHERE device_id=d.device_id AND capability_id=?)
          OR (?=1 AND ?=1 AND (SELECT COUNT(*) FROM mailbox_capabilities WHERE device_id=d.device_id)<512))
      ON CONFLICT(device_id,capability_id) DO UPDATE SET generation=excluded.generation,
        capability_hash=excluded.capability_hash,is_active=excluded.is_active
      WHERE excluded.source_device_id IS mailbox_capabilities.source_device_id AND ((excluded.generation=mailbox_capabilities.generation
        AND excluded.capability_hash=mailbox_capabilities.capability_hash AND excluded.is_active=mailbox_capabilities.is_active)
      OR (excluded.generation=mailbox_capabilities.generation+1
        AND ((excluded.is_active=1 AND excluded.capability_hash<>mailbox_capabilities.capability_hash)
          OR (excluded.is_active=0 AND mailbox_capabilities.is_active=1 AND excluded.capability_hash=mailbox_capabilities.capability_hash))))`)
      .bind(slot,generation,digest,Number(active),sourceId,session.deviceId,session.accountId,session.tokenHash,now,sourceId,sourceId,
        slot,generation,Number(active)).run();
    if((result.meta?.changes??0)!==1)
      throw new ApiError(409,"capability_conflict","Capability generation or device session changed.");
  } catch(error) {
    if(error instanceof Error && /constraint/i.test(error.message))
      throw new ApiError(409,"capability_conflict","Capability conflicts with another slot.");
    throw error;
  }
  const reply=new Map<number,CborValue>([[1,id],[2,generation],[3,hash],[4,active]]);
  if(source instanceof Uint8Array)reply.set(5,source);
  return encodeCbor(reply);
}
