import { decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { parseCoseControlStructure, sha384, toHex, constantTimeEqual } from "./crypto.js";
import { handleControlAdvance } from "./accounts.js";
import { ApiError, Env, LIMITS, SessionContext } from "./types.js";

type ArchiveAuthority = { sync_enabled:number; sync_generation:number; deletion_floor:number; archive_pub:ArrayBuffer; head_digest:string };
async function current(env:Env,session:SessionContext,now:number):Promise<ArchiveAuthority> {
  const row=await env.YINWYR_ACCOUNTS.prepare(`SELECT a.sync_enabled,a.sync_generation,a.deletion_floor,a.head_digest,d.archive_pub
    FROM accounts a JOIN devices d ON d.account_id=a.account_id JOIN sessions s ON s.device_id=d.device_id AND s.account_id=a.account_id
    WHERE a.account_id=? AND a.is_retired=0 AND d.device_id=? AND d.is_revoked=0 AND s.token_hash=? AND s.expires_at>? AND s.scope='linked'`)
    .bind(session.accountId,session.deviceId,session.tokenHash,now).first<ArchiveAuthority>();
  if(!row)throw new ApiError(403,"archive_authority","Current linked device authority required.");
  return row;
}
function bytes(f:Map<number,CborValue>,id:number,len:number,empty=false):Uint8Array {
  const x=f.get(id);
  if(!(x instanceof Uint8Array)||(x.length!==len&&!(empty&&x.length===0)))throw new ApiError(400,"invalid_archive","Invalid archive field.");
  return x;
}
function uint(f:Map<number,CborValue>,id:number):number {
  const x=f.get(id);
  if(typeof x!=="number"||!Number.isSafeInteger(x)||x<0)throw new ApiError(400,"invalid_archive","Invalid archive number.");
  return x;
}
function u64(n:number):Uint8Array {const b=new Uint8Array(8);new DataView(b.buffer).setBigUint64(0,BigInt(n));return b;}
function vector(b:Uint8Array):Uint8Array { // This profile uses only vectors under 64 bytes.
  if(b.length>=64)throw new ApiError(400,"invalid_archive","Oversized archive vector.");
  return new Uint8Array([b.length,...b]);
}
export async function verifyArchiveManifest(fields:Map<number,CborValue>,authority:ArchiveAuthority,session:SessionContext):Promise<void> {
  if(fields.size!==13||toHex(bytes(fields,1,32))!==session.accountId||toHex(bytes(fields,2,16))!==session.deviceId)
    throw new ApiError(403,"archive_writer","Archive writer mismatch.");
  const generation=uint(fields,3),floor=uint(fields,4),sequence=uint(fields,5),total=uint(fields,11);
  const parent=bytes(fields,6,48,true),wrapped=bytes(fields,7,40),nonce=bytes(fields,8,12),manifest=bytes(fields,9,137),
    digest=bytes(fields,10,48),signature=bytes(fields,12,2420),object=bytes(fields,13,16);
  if(generation!==authority.sync_generation||floor!==authority.deletion_floor||generation<=floor||sequence===0||
    (sequence===1)!==(parent.length===0)||total<16||total>LIMITS.historyQuotaBytes||!constantTimeEqual(await sha384(manifest),digest))
    throw new ApiError(409,"archive_generation","Archive generation or manifest mismatch.");
  const tbs=new Uint8Array([...new TextEncoder().encode("YINWYR-ARCHIVE-COMMIT-V1"),...bytes(fields,1,32),...bytes(fields,2,16),...object,
    ...u64(generation),...u64(floor),...u64(sequence),...vector(parent),...vector(wrapped),...nonce,...vector(digest),...u64(total)]);
  let valid=false;
  try {
    const key=await crypto.subtle.importKey("raw-public",new Uint8Array(authority.archive_pub),"ML-DSA-44",false,["verify"]);
    valid=await crypto.subtle.verify("ML-DSA-44",key,signature,tbs);
  } catch {throw new ApiError(503,"archive_verifier_unavailable","Archive signature verifier unavailable.");}
  if(!valid)throw new ApiError(403,"archive_signature","Archive writer signature rejected.");
}

export async function handleAuthorizedHistory(env:Env,session:SessionContext,path:string,body:Uint8Array,now:number):Promise<Response> {
  const fields=decodeCborIntMap(body),account=bytes(fields,1,32);
  if(toHex(account)!==session.accountId)throw new ApiError(403,"archive_account","Archive account mismatch.");
  const stub=env.YINWYR_HISTORY.get(env.YINWYR_HISTORY.idFromName(session.accountId));
  if(path==="/retire") {
    if(fields.size!==3)throw new ApiError(400,"invalid_retirement","Invalid retirement record.");
    const floor=uint(fields,2),record=fields.get(3);
    if(!(record instanceof Uint8Array)||record.length>LIMITS.maxControlBytes)throw new ApiError(400,"invalid_retirement","Invalid retirement record.");
    const parsed=parseCoseControlStructure(record);
    if(parsed.operation!==7||parsed.deletionFloor!==floor||!constantTimeEqual(parsed.accountId,account))
      throw new ApiError(400,"invalid_retirement","Retirement must bind the exact signed deletion floor.");
    const digest=toHex(await sha384(record));
    const prior=await env.YINWYR_ACCOUNTS.prepare("SELECT cose_bytes FROM control_log WHERE account_id=? AND digest=?").bind(session.accountId,digest).first<{cose_bytes:ArrayBuffer}>();
    if(!prior) {
      await handleControlAdvance(env,session,encodeCbor(new Map<number,CborValue>([[1,account],[2,parsed.previousDigest],[3,record]])),now);
    } else if(!constantTimeEqual(new Uint8Array(prior.cose_bytes),record)) {
      throw new ApiError(409,"retirement_conflict","Stored retirement differs.");
    }
    const authority=await current(env,session,Math.floor(Date.now()/1000));
    if(authority.deletion_floor<floor)throw new ApiError(409,"retirement_conflict","Retirement floor was not committed.");
    // If a later retirement has already advanced the floor, purge through that floor too.
    return stub.fetch(new Request("https://yinwyr-history/retire",{method:"POST",
      body:encodeCbor(new Map<number,CborValue>([[1,account],[2,authority.deletion_floor]]))}));
  }
  let authority=await current(env,session,now);
  if(authority.sync_enabled!==1||authority.sync_generation<=authority.deletion_floor)
    throw new ApiError(403,"archive_disabled","Signed archive policy does not permit access.");
  if(path==="/stage"&&uint(fields,3)!==authority.sync_generation)
    throw new ApiError(409,"archive_generation","Archive generation retired.");
  if(path==="/publish")await verifyArchiveManifest(fields,authority,session);
  const checked=await current(env,session,Math.floor(Date.now()/1000));
  if(checked.head_digest!==authority.head_digest||checked.sync_enabled!==1||
      checked.sync_generation!==authority.sync_generation||checked.deletion_floor!==authority.deletion_floor)
    throw new ApiError(409,"archive_authority_changed","Archive authority changed.");
  const response=await stub.fetch(new Request("https://yinwyr-history"+path,{method:"POST",body,headers:{
    "X-Archive-Generation":String(checked.sync_generation),"X-Archive-Floor":String(checked.deletion_floor)}}));
  // Prevent returning old ciphertext if authority changed during an in-flight call.
  authority=await current(env,session,Math.floor(Date.now()/1000));
  if(authority.head_digest!==checked.head_digest||authority.sync_enabled!==1||
      authority.sync_generation!==checked.sync_generation||authority.deletion_floor!==checked.deletion_floor) {
    await response.body?.cancel();
    throw new ApiError(409,"archive_authority_changed","Archive authority changed.");
  }
  return response;
}
