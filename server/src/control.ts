import { decodeCbor, decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { constantTimeEqual, parseCoseControlStructure, toHex, verifyMlDsa44, type ParsedControlEnvelope } from "./crypto.js";
import { ApiError, LIMITS } from "./types.js";

const header = encodeCbor(new Map<number, CborValue>([
  [1,-48], [2,[-65537,-65538]], [-65537,1001], [-65538,1]
]));

export async function requireControlLogRoom(db: D1Database, accountId: string, recordLength: number,
  operation: number): Promise<void> {
  const usage = await db.prepare(
    "SELECT COUNT(*) AS records, COALESCE(SUM(length(cose_bytes)),0) AS bytes FROM control_log WHERE account_id = ?"
  ).bind(accountId).first<{ records: number; bytes: number }>();
  if (!usage) throw new ApiError(503, "control_unavailable", "Could not check control history.");
  // Keep room for recovery, device removals and closure. Removal and recovery can spend
  // that reserve, but they still leave space for a final retirement record.
  const reserve = operation === 8 ? 0 : operation === 3 || operation === 9 ? 1 : 5;
  if (usage.records + 1 + reserve > LIMITS.maxControlLogRecords ||
      usage.bytes + recordLength + reserve * LIMITS.maxControlBytes > LIMITS.maxControlLogBytes)
    throw new ApiError(409, "control_history_full", "Account control history is full.");
}

export interface CurrentAuthority {
  recovery_pub: ArrayBuffer;
  admin_pub: ArrayBuffer;
  handle: string;
  recovery_generation: number;
  sequence: number;
  head_digest: string;
  deletion_floor: number;
  sync_generation: number;
  sync_enabled: number;
  is_retired: number;
  discovery_mode: number;
}

export interface DirectoryDevice {
  device_id: string;
  service_p256_pub: ArrayBuffer;
  mls_pub: ArrayBuffer;
  archive_pub: ArrayBuffer;
  is_revoked?: number;
}

function invalid(): never {
  throw new ApiError(400, "invalid_control", "Invalid signed control transition.");
}

function bytes(value: CborValue | undefined, length: number): value is Uint8Array {
  return value instanceof Uint8Array && value.length === length;
}

function natural(value: CborValue | undefined): value is number {
  return typeof value === "number" && Number.isSafeInteger(value) && value >= 0;
}

export async function verifyControlSuccessor(
  cose: Uint8Array, accountId: Uint8Array, expectedHead: Uint8Array,
  current: CurrentAuthority, devices: DirectoryDevice[], activeDeviceCount = devices.length
): Promise<ParsedControlEnvelope & { mailboxCapabilityHash?: Uint8Array; discoveryMode?: number; newAdminDeviceId?: Uint8Array }> {
  if (cose.length > 131072 || cose[0] !== 0xd2 || accountId.length !== 32 || expectedHead.length !== 48) invalid();
  const arr = decodeCbor(cose.subarray(1));
  if (!Array.isArray(arr) || arr.length !== 4) invalid();
  const [protectedBytes, unprotected, payload, signature] = arr;
  if (!(protectedBytes instanceof Uint8Array) || !constantTimeEqual(protectedBytes, header) ||
      !(unprotected instanceof Map) || unprotected.size !== 0 ||
      !(payload instanceof Uint8Array) || !bytes(signature, 2420)) invalid();
  const f = decodeCborIntMap(payload);
  const op = f.get(1);
  // Recovery requires a distinct ceremony that proves possession of the new
  // device and registers a replacement device key. A linked session cannot substitute.
  if (op === 9) throw new ApiError(503, "recovery_unavailable", "Recovery ceremony unavailable.");
  if (!natural(op) || op < 2 || (op > 8 && op !== 10)) invalid();

  const required: Record<number, number[]> = {
    2:[10,18], 3:[11], 4:[12,13], 5:[], 6:[14,15], 7:[14,15,16], 8:[], 10:[19]
  };
  const base = [1,2,3,4,5,6,7,8,9,17];
  const noRecovery = current.recovery_pub.byteLength === 0;
  const needed = [...base, ...required[op]!, ...(noRecovery ? [21] : [])];
  const allowed = new Set([...needed, ...(op === 6 ? [16] : []), ...(op === 3 ? [20] : []), ...(op === 4 ? [22] : [])]);
  if (needed.some(k => !f.has(k)) || [...f.keys()].some(k => !allowed.has(k))) invalid();
  if (noRecovery && f.get(21) !== true) invalid();
  if (!noRecovery && f.has(21)) invalid();
  if (!bytes(f.get(2),32) || !bytes(f.get(5),48) || !bytes(f.get(7), noRecovery ? 0 : 1312) || !bytes(f.get(8),1312) ||
      !natural(f.get(3)) || !natural(f.get(4)) || !natural(f.get(17)) || f.get(6) !== 1) invalid();

  const parsed = parseCoseControlStructure(cose);
  const admin = new Uint8Array(current.admin_pub), recovery = new Uint8Array(current.recovery_pub);
  if (!constantTimeEqual(parsed.accountId, accountId) || !constantTimeEqual(parsed.previousDigest, expectedHead) ||
      current.head_digest !== toHex(expectedHead) || parsed.recoveryGeneration !== current.recovery_generation ||
      parsed.sequence !== current.sequence + 1 || !Number.isSafeInteger(parsed.sequence) ||
      !constantTimeEqual(parsed.adminPub, admin) || !constantTimeEqual(parsed.recoveryPub, recovery) ||
      (op !== 5 && parsed.handle !== current.handle)) invalid();

  const aad = new Uint8Array(49);
  aad.set(new TextEncoder().encode("yinwyr-control-v1")); aad.set(accountId,17);
  if (!await verifyMlDsa44(admin, signature, encodeCbor(["Signature1", protectedBytes, aad, payload]), "control_verifier_unavailable", "Control signature verification unavailable."))
    throw new ApiError(403, "invalid_control_signature", "Administrator signature rejected.");

  const roleKeys = noRecovery
    ? [admin, ...devices.flatMap(d => [new Uint8Array(d.mls_pub), new Uint8Array(d.archive_pub)])]
    : [admin, recovery, ...devices.flatMap(d => [new Uint8Array(d.mls_pub), new Uint8Array(d.archive_pub)])];
  switch (op) {
    case 2: {
      const d = f.get(10), cap = f.get(18);
      if (!(d instanceof Map) || d.size !== 6 || [1,2,3,4,5,6].some(k => !d.has(k)) ||
          !bytes(d.get(1),16) || typeof d.get(2) !== "string" || (d.get(2) as string).length > 64 ||
          !bytes(d.get(4),1312) || !bytes(d.get(5),1312) || !natural(d.get(6)) || !bytes(cap,32) ||
          cap.every(x => x === 0) || activeDeviceCount >= 3 || !parsed.targetDevice) invalid();
      const target = parsed.targetDevice;
      if (devices.some(x => x.device_id === toHex(target.deviceId)) ||
          constantTimeEqual(target.mlsPub,target.archivePub) ||
          roleKeys.some(k => constantTimeEqual(k,target.mlsPub) || constantTimeEqual(k,target.archivePub))) invalid();
      // Compare normalized public keys so raw and SPKI encodings cannot bypass uniqueness.
      const normalize = async (key: Uint8Array): Promise<Uint8Array> => {
        try {
          const k = await crypto.subtle.importKey(key.length === 65 && key[0] === 4 ? "raw" : "spki",
            key, { name:"ECDSA", namedCurve:"P-256" }, true, ["verify"]);
          return new Uint8Array(await crypto.subtle.exportKey("raw",k) as ArrayBuffer);
        } catch { return invalid(); }
      };
      if (target.servicePub.length < 65 || target.servicePub.length > 128) invalid();
      const targetKey = await normalize(target.servicePub);
      for (const d of devices)
        if (constantTimeEqual(targetKey, await normalize(new Uint8Array(d.service_p256_pub)))) invalid();
      if (activeDeviceCount + 1 > 1 && !Number.isSafeInteger(Math.max(current.sync_generation, current.deletion_floor + 1)))
        invalid();
      return { ...parsed, mailboxCapabilityHash:cap };
    }
    case 3: {
      if (!bytes(f.get(11),16) || !parsed.revokedDeviceId) invalid();
      if (f.has(20) && typeof f.get(20) !== "boolean") invalid();
      // The device may have withdrawn its own access already (auth/revoke-self). It still has to come off
      // the signed roster, so what counts is that another active device stays.
      const target = toHex(parsed.revokedDeviceId);
      if (!devices.some(d => d.device_id === target) ||
          !devices.some(d => d.device_id !== target && (d.is_revoked ?? 0) === 0)) invalid();
      break;
    }
    case 4: {
      const next = f.get(12), acceptance = f.get(13), nextDevice = f.get(22);
      if (!bytes(next,1312) || !bytes(acceptance,2420) || roleKeys.some(k => constantTimeEqual(k,next))) invalid();
      if (f.has(22) && (!bytes(nextDevice,16) || !devices.some(d => d.device_id === toHex(nextDevice) && (d.is_revoked ?? 0) === 0))) invalid();
      const message = encodeCbor(new Map<number,CborValue>([
        [1,"yinwyr-admin-accept-v1"],[2,accountId],[3,parsed.recoveryGeneration],
        [4,parsed.sequence],[5,expectedHead]
      ]));
      if (!await verifyMlDsa44(next, acceptance, message, "control_verifier_unavailable", "Control signature verification unavailable.")) invalid();
      return bytes(nextDevice,16) ? { ...parsed, newAdminDeviceId: nextDevice } : parsed;
    }
    case 6:
      if (typeof f.get(14) !== "boolean" || !natural(f.get(15)) ||
          (f.has(16) && f.get(16) !== current.deletion_floor) ||
          parsed.syncGeneration! < current.sync_generation ||
          (parsed.syncEnabled && parsed.syncGeneration! <= current.deletion_floor) ||
          (!parsed.syncEnabled && activeDeviceCount > 1)) invalid();
      break;
    case 7:
      if (f.get(14) !== false || !natural(f.get(15)) || !natural(f.get(16)) ||
          parsed.deletionFloor! <= current.deletion_floor || parsed.deletionFloor! < current.sync_generation ||
          parsed.syncGeneration !== parsed.deletionFloor ||
          activeDeviceCount > 1) invalid();
      break;
    case 8:
      if (!Number.isSafeInteger(current.sync_generation+1)) invalid();
      break;
    case 10: {
      const mode = f.get(19);
      if (mode !== 0 && mode !== 1) invalid();
      return { ...parsed, discoveryMode: mode as number };
    }
  }
  return parsed;
}
