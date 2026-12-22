import { decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { constantTimeEqual, sha256, sha384, toHex } from "./crypto.js";
import { ApiError, type Env } from "./types.js";

const maxCommitBytes = 128 * 1024;
const maxStoredSlots = 5000;
const maxStoredBytes = 64 * 1024 * 1024;
const ttl = 7 * 24 * 3600;

type Slot = { capability_hash:string; parent_digest:string; request_id:string;
  transition_digest:string; payload:ArrayBuffer; expires_at:number };

function bytes(fields:Map<number,CborValue>, id:number, length:number):Uint8Array {
  const value=fields.get(id);
  if(!(value instanceof Uint8Array) || value.length!==length)
    throw new ApiError(400,"invalid_group_order","Invalid ordering field.");
  return value;
}

function unhex(value:string):Uint8Array {
  return Uint8Array.from(value.match(/../g)??[],x=>parseInt(x,16));
}

// Ordering is deliberately not authorization. Members authenticate the private
// MLS Commit and independently verify the resulting roster and consistency.
export async function handleGroupOrder(env:Env, body:Uint8Array, now:number, advance:boolean):Promise<Uint8Array> {
  if(env.YINWYR_ENABLE_GROUP_ORDERING!=="true")
    throw new ApiError(503,"authority_unavailable","Group ordering is unavailable.");
  const f=decodeCborIntMap(body);
  if(f.size!==(advance?6:3))throw new ApiError(400,"invalid_group_order","Invalid ordering request.");
  const slot=bytes(f,1,32), capability=bytes(f,2,32), parent=bytes(f,3,48);
  if(slot.every(x=>x===0)||capability.every(x=>x===0))
    throw new ApiError(400,"invalid_group_order","Invalid ordering authority.");
  const slotHex=toHex(slot), capHash=await sha256(capability), parentHex=toHex(parent);
  const db=env.YINWYR_ACCOUNTS;
  let incomingBytes=0;
  if(advance) {
    const id=bytes(f,4,16), digest=bytes(f,5,48), payload=f.get(6);
    if(!(payload instanceof Uint8Array)||payload.length<1||payload.length>maxCommitBytes ||
        !constantTimeEqual(await sha384(payload),digest))
      throw new ApiError(400,"invalid_group_order","Invalid transition digest or length.");
    incomingBytes=payload.length;
    // Bound anonymous storage before the flag opens: drop expired slots other than the
    // requested one, then insert only when the slot is new and the table is under its
    // slot and byte ceilings. A retry of a stored slot still reads back cleanly.
    await db.prepare("DELETE FROM group_order_slots WHERE expires_at <= ? AND slot_id <> ?").bind(now, slotHex).run();
    await db.prepare(`INSERT INTO group_order_slots(slot_id,capability_hash,parent_digest,request_id,transition_digest,payload,created_at,expires_at)
      SELECT ?,?,?,?,?,?,?,?
      WHERE NOT EXISTS (SELECT 1 FROM group_order_slots WHERE slot_id = ?)
        AND (SELECT COUNT(*) FROM group_order_slots) < ?
        AND (SELECT COALESCE(SUM(length(payload)),0) FROM group_order_slots) + ? <= ?
      ON CONFLICT(slot_id) DO NOTHING`)
      .bind(slotHex,toHex(capHash),parentHex,toHex(id),toHex(digest),payload,now,now+ttl,
        slotHex,maxStoredSlots,payload.length,maxStoredBytes).run();
  }
  const stored=await db.prepare("SELECT capability_hash,parent_digest,request_id,transition_digest,payload,expires_at FROM group_order_slots WHERE slot_id=?")
    .bind(slotHex).first<Slot>();
  if(!stored){
    if (advance) {
      // Only a full table can keep a valid new advance out; otherwise the slot was never stored.
      const usage = await db.prepare("SELECT COUNT(*) AS slots, COALESCE(SUM(length(payload)),0) AS bytes FROM group_order_slots")
        .first<{ slots: number; bytes: number }>();
      if ((usage?.slots ?? 0) >= maxStoredSlots || (usage?.bytes ?? 0) + incomingBytes > maxStoredBytes)
        throw new ApiError(503,"group_order_full","Group ordering storage is full; try again later.");
    }
    throw new ApiError(404,"group_order_missing","No ordered transition.");
  }
  if(!constantTimeEqual(unhex(stored.capability_hash),capHash)||stored.parent_digest!==parentHex)
    throw new ApiError(403,"group_order_authority","Ordering capability rejected.");
  if(stored.expires_at<=now)throw new ApiError(410,"group_order_expired","Ordering slot expired; rejoin required.");
  return encodeCbor(new Map<number,CborValue>([[1,slot],[2,parent],[3,unhex(stored.request_id)],
    [4,unhex(stored.transition_digest)],[5,new Uint8Array(stored.payload)]]));
}
