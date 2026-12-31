import { decodeCbor, decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { constantTimeEqual, parseCoseControlStructure, type ParsedControlEnvelope } from "./crypto.js";
import { ApiError } from "./types.js";

const header = encodeCbor(new Map<number, CborValue>([
  [1, -48], [2, [-65537, -65538]], [-65537, 1001], [-65538, 1]
]));

function invalid(): never {
  throw new ApiError(400, "invalid_genesis", "Invalid signed account genesis.");
}

function exactKeys(map: Map<number | string, CborValue>, keys: number[]): boolean {
  return map.size === keys.length && keys.every(key => map.has(key));
}

function keyLength(value: CborValue | undefined, size: number): value is Uint8Array {
  return value instanceof Uint8Array && value.length === size;
}

export async function verifyAccountGenesis(cose: Uint8Array): Promise<ParsedControlEnvelope> {
  return verifyRootRecord(cose, false);
}

// Recovery is deliberately not authorized by an ordinary linked session.
// The caller must compare the verified reset against the current durable authority.
export async function verifyRecoveryReset(cose: Uint8Array): Promise<ParsedControlEnvelope> {
  return verifyRootRecord(cose, true);
}

async function verifyRootRecord(cose: Uint8Array, recovery: boolean): Promise<ParsedControlEnvelope> {
  if (cose.length > 131072 || cose[0] !== 0xd2) invalid();
  const arr = decodeCbor(cose.subarray(1));
  if (!Array.isArray(arr) || arr.length !== 4) invalid();
  const [protectedBytes, unprotected, payload, signature] = arr;
  if (!(protectedBytes instanceof Uint8Array) || !constantTimeEqual(protectedBytes, header) ||
      !(unprotected instanceof Map) || unprotected.size !== 0 ||
      !(payload instanceof Uint8Array) || !keyLength(signature, 2420)) invalid();

  const fields = decodeCborIntMap(payload);
  const noRecovery = fields.get(21) === true;
  if (fields.has(21) && (recovery || !noRecovery)) invalid();
  const expectedKeys = noRecovery ? [1,2,3,4,5,6,7,8,9,10,14,15,16,17,21] : [1,2,3,4,5,6,7,8,9,10,14,15,16,17];
  if (!exactKeys(fields, expectedKeys) ||
      fields.get(1) !== (recovery ? 9 : 1) || fields.get(4) !== 0 ||
      !keyLength(fields.get(5), recovery ? 48 : 0) || fields.get(6) !== 1 ||
      fields.get(14) !== false || fields.get(15) !== 0 ||
      (recovery ? typeof fields.get(3) !== "number" || !Number.isSafeInteger(fields.get(3)) || (fields.get(3) as number) < 2 ||
          typeof fields.get(16) !== "number" || !Number.isSafeInteger(fields.get(16)) || (fields.get(16) as number) < 1 :
          fields.get(3) !== 1 || fields.get(16) !== 0) ||
      typeof fields.get(17) !== "number" || !Number.isSafeInteger(fields.get(17)) || (fields.get(17) as number) < 0 ||
      !keyLength(fields.get(2), 32) || !keyLength(fields.get(7), noRecovery ? 0 : 1312) || !keyLength(fields.get(8), 1312)) invalid();
  const device = fields.get(10);
  if (!(device instanceof Map) || !exactKeys(device, [1,2,3,4,5,6]) ||
      !keyLength(device.get(1), 16) || typeof device.get(2) !== "string" ||
      (device.get(2) as string).length > 64 ||
      !keyLength(device.get(4), 1312) || !keyLength(device.get(5), 1312) ||
      typeof device.get(6) !== "number" || !Number.isSafeInteger(device.get(6))) invalid();
  const service = device.get(3);
  if (!(service instanceof Uint8Array) || service.length > 128 || service.length < 65) invalid();

  const parsed = parseCoseControlStructure(cose);
  const roles = noRecovery
    ? [parsed.adminPub, device.get(4) as Uint8Array, device.get(5) as Uint8Array]
    : [parsed.recoveryPub, parsed.adminPub, device.get(4) as Uint8Array, device.get(5) as Uint8Array];
  for (let i = 0; i < roles.length; i++)
    for (let j = i + 1; j < roles.length; j++)
      if (constantTimeEqual(roles[i]!, roles[j]!)) invalid();

  // Validate the service public key rather than accepting arbitrary bytes of the right length.
  try {
    await crypto.subtle.importKey(service.length === 65 && service[0] === 4 ? "raw" : "spki",
      service, { name: "ECDSA", namedCurve: "P-256" }, false, ["verify"]);
  } catch { invalid(); }

  const aad = new Uint8Array(49);
  aad.set(new TextEncoder().encode("yinwyr-control-v1"));
  aad.set(parsed.accountId, 17);
  const signed = encodeCbor(["Signature1", protectedBytes, aad, payload]);

  let verified: boolean;
  try {
    // Cloudflare Web Crypto implements FIPS 204 pure ML-DSA with the default empty context.
    const signerPub = noRecovery ? parsed.adminPub : parsed.recoveryPub;
    const key = await crypto.subtle.importKey("raw-public", signerPub, "ML-DSA-44", false, ["verify"]);
    verified = await crypto.subtle.verify("ML-DSA-44", key, signature, signed);
  } catch {
    throw new ApiError(503, "genesis_verifier_unavailable", "Account signature verification is unavailable.");
  }
  if (!verified) invalid();
  return parsed;
}
