import { decodeCbor } from "./cbor.js";
import { ApiError, type Env } from "./types.js";

export function toHex(bytes: Uint8Array): string {
  let s = "";
  for (let i = 0; i < bytes.length; i++) {
    s += bytes[i]!.toString(16).padStart(2, "0");
  }
  return s;
}

export function fromHex(hex: string): Uint8Array {
  if ((hex.length & 1) !== 0 || !/^[0-9a-fA-F]*$/.test(hex)) {
    throw new ApiError(400, "invalid_hex", "Invalid hex string.");
  }
  const out = new Uint8Array(hex.length / 2);
  for (let i = 0; i < out.length; i++) {
    out[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
  }
  return out;
}

export async function sha256(data: Uint8Array): Promise<Uint8Array> {
  const digest = await crypto.subtle.digest("SHA-256", data);
  return new Uint8Array(digest);
}

export async function sha384(data: Uint8Array): Promise<Uint8Array> {
  const digest = await crypto.subtle.digest("SHA-384", data);
  return new Uint8Array(digest);
}

export function constantTimeEqual(a: Uint8Array, b: Uint8Array): boolean {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) {
    diff |= a[i]! ^ b[i]!;
  }
  return diff === 0;
}

export function base64UrlEncode(bytes: Uint8Array): string {
  let bin = "";
  for (let i = 0; i < bytes.length; i++) bin += String.fromCharCode(bytes[i]!);
  return btoa(bin).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

export async function verifyP256Signature(
  rawPublicKey65OrSpki: Uint8Array,
  message: Uint8Array,
  signature: Uint8Array
): Promise<boolean> {
  try {
    const format = rawPublicKey65OrSpki.length === 65 && rawPublicKey65OrSpki[0] === 0x04 ? "raw" : "spki";
    const key = await crypto.subtle.importKey(
      format,
      rawPublicKey65OrSpki,
      { name: "ECDSA", namedCurve: "P-256" },
      false,
      ["verify"]
    );
    const rawSig = signature.length === 64 ? signature : derEcdsaToRaw64(signature);
    return await crypto.subtle.verify({ name: "ECDSA", hash: "SHA-256" }, key, rawSig, message);
  } catch {
    return false;
  }
}

export function allowedWebAuthnOrigins(env: Env): string[] {
  const origins = ["https://" + env.YINWYR_RP_ID];
  const android = env.YINWYR_ANDROID_ORIGIN;
  if (android !== undefined) {
    if (!/^android:apk-key-hash:[A-Za-z0-9_-]{42}[AEIMQUYcgkosw048]$/.test(android))
      throw new ApiError(503, "rp_unavailable", "Invalid native passkey origin configuration.");
    origins.push(android);
  }
  return origins;
}

export async function verifyWebAuthnAssertion(params: {
  rpId: string;
  allowedOrigins: readonly string[];
  expectedChallenge: Uint8Array;
  publicKey: Uint8Array;
  authenticatorData: Uint8Array;
  clientDataJson: Uint8Array;
  signature: Uint8Array;
}): Promise<boolean> {
  const { rpId, allowedOrigins, expectedChallenge, publicKey, authenticatorData, clientDataJson, signature } = params;
  if (authenticatorData.length !== 37 || clientDataJson.length < 1 || clientDataJson.length > 4096 ||
      signature.length < 8 || signature.length > 80) return false;

  const rpIdHash = await sha256(new TextEncoder().encode(rpId));
  if (!constantTimeEqual(authenticatorData.subarray(0, 32), rpIdHash)) return false;

  const flags = authenticatorData[32]!;
  const userPresent = (flags & 0x01) !== 0;
  const userVerified = (flags & 0x04) !== 0;
  if (!userPresent || !userVerified || (flags & 0xe2) !== 0 || (flags & 0x18) === 0x10) return false;

  let clientData: { type?: string; challenge?: string; origin?: string; crossOrigin?: boolean; topOrigin?: string };
  try {
    clientData = JSON.parse(new TextDecoder("utf-8", { fatal: true, ignoreBOM: false }).decode(clientDataJson));
  } catch {
    return false;
  }

  if (!clientData || (clientData.crossOrigin !== undefined && clientData.crossOrigin !== false) || clientData.topOrigin !== undefined) return false;
  if (clientData.type !== "webauthn.get") return false;
  if (clientData.challenge !== base64UrlEncode(expectedChallenge)) return false;
  if (!clientData.origin || !allowedOrigins.includes(clientData.origin)) return false;

  const clientDataHash = await sha256(clientDataJson);
  const signedData = new Uint8Array(authenticatorData.length + clientDataHash.length);
  signedData.set(authenticatorData, 0);
  signedData.set(clientDataHash, authenticatorData.length);

  return verifyP256Signature(publicKey, signedData, signature);
}

// Converts ASN.1 DER ECDSA signature (from WebAuthn authenticators) to raw 64-byte r||s for Web Crypto.
function derEcdsaToRaw64(der: Uint8Array): Uint8Array {
  if (der.length < 8 || der[0] !== 0x30) throw new Error("Not DER SEQUENCE");
  let idx = 2;
  if (der[1]! > 0x80) idx = 2 + (der[1]! - 0x80);
  if (der[idx++] !== 0x02) throw new Error("Missing R int");
  const rLen = der[idx++]!;
  const r = der.subarray(idx, idx + rLen);
  idx += rLen;
  if (der[idx++] !== 0x02) throw new Error("Missing S int");
  const sLen = der[idx++]!;
  const s = der.subarray(idx, idx + sLen);

  const out = new Uint8Array(64);
  copyScalar(r, out.subarray(0, 32));
  copyScalar(s, out.subarray(32, 64));
  return out;
}

function copyScalar(src: Uint8Array, dst32: Uint8Array): void {
  const trimmed = src.length > 32 && src[0] === 0 ? src.subarray(src.length - 32) : src;
  if (trimmed.length > 32) throw new Error("Scalar overflow");
  dst32.set(trimmed, 32 - trimmed.length);
}

export interface ParsedControlEnvelope {
  operation: number;
  accountId: Uint8Array;
  recoveryGeneration: number;
  sequence: number;
  previousDigest: Uint8Array;
  recoveryPub: Uint8Array;
  adminPub: Uint8Array;
  handle: string;
  targetDevice?: {
    deviceId: Uint8Array;
    servicePub: Uint8Array;
    mlsPub: Uint8Array;
    archivePub: Uint8Array;
    addedAt: number;
  };
  revokedDeviceId?: Uint8Array;
  newAdminPub?: Uint8Array;
  syncEnabled?: boolean;
  syncGeneration?: number;
  deletionFloor?: number;
}

// Extracts structural fields from a canonical COSE_Sign1(payload) record for server indexing/CAS checks.
export function parseCoseControlStructure(coseBytes: Uint8Array): ParsedControlEnvelope {
  if (coseBytes[0] !== 0xd2) throw new ApiError(400, "invalid_cose", "Canonical COSE_Sign1 tag required.");
  const body = coseBytes.subarray(1);
  const arr = decodeCbor(body);
  if (!Array.isArray(arr) || arr.length !== 4) {
    throw new ApiError(400, "invalid_cose", "Expected COSE_Sign1 4-element array.");
  }
  const unprotected = arr[1];
  if (!(unprotected instanceof Map) || unprotected.size !== 0) {
    throw new ApiError(400, "invalid_cose", "COSE unprotected header must be empty.");
  }
  const rawPayload = arr[2];
  if (!(rawPayload instanceof Uint8Array)) {
    throw new ApiError(400, "invalid_cose", "Expected COSE payload bytes.");
  }
  const map = decodeCbor(rawPayload);
  if (!(map instanceof Map)) {
    throw new ApiError(400, "invalid_control", "Expected control payload map.");
  }

  const getBytes = (k: number): Uint8Array => {
    const v = map.get(k);
    if (!(v instanceof Uint8Array)) throw new ApiError(400, "invalid_control", `Missing byte field ${k}.`);
    return v;
  };
  const getNum = (k: number): number => {
    const v = map.get(k);
    if (typeof v !== "number") throw new ApiError(400, "invalid_control", `Missing int field ${k}.`);
    return v;
  };
  const getStr = (k: number): string => {
    const v = map.get(k);
    if (typeof v !== "string") throw new ApiError(400, "invalid_control", `Missing text field ${k}.`);
    return v;
  };

  const op = getNum(1);
  const accountId = getBytes(2);
  const recoveryGeneration = getNum(3);
  const sequence = getNum(4);
  const previousDigest = getBytes(5);
  const recoveryPub = getBytes(7);
  const adminPub = getBytes(8);
  const handle = getStr(9);

  if (accountId.length !== 32) throw new ApiError(400, "invalid_control", "AccountId must be 32 bytes.");
  if (!/^[a-z0-9_]{3,32}$/.test(handle)) throw new ApiError(400, "invalid_handle", "Handle invalid.");

  let targetDevice: ParsedControlEnvelope["targetDevice"];
  const rawDev = map.get(10);
  if (rawDev instanceof Map) {
    const deviceId = rawDev.get(1);
    const servicePub = rawDev.get(3);
    const mlsPub = rawDev.get(4);
    const archivePub = rawDev.get(5);
    const addedAt = rawDev.get(6);
    if (
      !(deviceId instanceof Uint8Array) ||
      !(servicePub instanceof Uint8Array) ||
      !(mlsPub instanceof Uint8Array) ||
      !(archivePub instanceof Uint8Array) ||
      typeof addedAt !== "number"
    ) {
      throw new ApiError(400, "invalid_device", "Incomplete target device in control record.");
    }
    targetDevice = { deviceId, servicePub, mlsPub, archivePub, addedAt };
  }

  const revoked = map.get(11) instanceof Uint8Array ? (map.get(11) as Uint8Array) : undefined;
  const newAdmin = map.get(12) instanceof Uint8Array ? (map.get(12) as Uint8Array) : undefined;
  const syncEnabled = typeof map.get(14) === "boolean" ? (map.get(14) as boolean) : undefined;
  const syncGeneration = typeof map.get(15) === "number" ? (map.get(15) as number) : undefined;
  const deletionFloor = typeof map.get(16) === "number" ? (map.get(16) as number) : undefined;

  return {
    operation: op,
    accountId,
    recoveryGeneration,
    sequence,
    previousDigest,
    recoveryPub,
    adminPub,
    handle,
    targetDevice,
    revokedDeviceId: revoked,
    newAdminPub: newAdmin,
    syncEnabled,
    syncGeneration,
    deletionFloor,
  };
}
