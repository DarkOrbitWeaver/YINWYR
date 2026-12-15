import { ApiError } from "./types.js";

export type CborValue =
  | number
  | bigint
  | boolean
  | string
  | Uint8Array
  | CborValue[]
  | Map<number | string, CborValue>;

const textDecoder = new TextDecoder("utf-8", { fatal: true, ignoreBOM: false });
const textEncoder = new TextEncoder();

export function encodeCbor(value: CborValue): Uint8Array {
  const chunks: Uint8Array[] = [];
  writeValue(chunks, value, 0);
  let total = 0;
  for (const c of chunks) total += c.length;
  const out = new Uint8Array(total);
  let offset = 0;
  for (const c of chunks) {
    out.set(c, offset);
    offset += c.length;
  }
  return out;
}

function writeValue(chunks: Uint8Array[], value: CborValue, depth: number): void {
  if (depth > 8) throw new ApiError(400, "cbor_depth", "CBOR nesting depth exceeded.");

  if (typeof value === "boolean") {
    chunks.push(new Uint8Array([value ? 0xf5 : 0xf4]));
    return;
  }

  if (typeof value === "number") {
    if (!Number.isInteger(value)) throw new ApiError(400, "cbor_float", "Floats disallowed.");
    writeInt(chunks, BigInt(value));
    return;
  }

  if (typeof value === "bigint") {
    writeInt(chunks, value);
    return;
  }

  if (value instanceof Uint8Array) {
    writeHead(chunks, 2, BigInt(value.length));
    chunks.push(value);
    return;
  }

  if (typeof value === "string") {
    const utf8 = textEncoder.encode(value);
    writeHead(chunks, 3, BigInt(utf8.length));
    chunks.push(utf8);
    return;
  }

  if (Array.isArray(value)) {
    writeHead(chunks, 4, BigInt(value.length));
    for (const item of value) writeValue(chunks, item, depth + 1);
    return;
  }

  if (value instanceof Map) {
    const entries: { kb: Uint8Array; vb: Uint8Array }[] = [];
    for (const [k, v] of value.entries()) {
      entries.push({ kb: encodeCbor(k), vb: encodeCbor(v) });
    }
    entries.sort((a, b) => compareBytes(a.kb, b.kb));
    for (let i = 1; i < entries.length; i++) {
      if (compareBytes(entries[i - 1]!.kb, entries[i]!.kb) === 0) {
        throw new ApiError(400, "cbor_dup_key", "Duplicate CBOR map key.");
      }
    }
    writeHead(chunks, 5, BigInt(entries.length));
    for (const e of entries) {
      chunks.push(e.kb, e.vb);
    }
    return;
  }

  throw new ApiError(400, "cbor_type", "Unsupported CBOR value.");
}

function writeInt(chunks: Uint8Array[], v: bigint): void {
  if (v >= 0n) {
    writeHead(chunks, 0, v);
  } else {
    writeHead(chunks, 1, -1n - v);
  }
}

function writeHead(chunks: Uint8Array[], mt: number, arg: bigint): void {
  const major = mt << 5;
  if (arg < 24n) {
    chunks.push(new Uint8Array([major | Number(arg)]));
  } else if (arg <= 0xffn) {
    chunks.push(new Uint8Array([major | 24, Number(arg)]));
  } else if (arg <= 0xffffn) {
    const b = new Uint8Array(3);
    b[0] = major | 25;
    new DataView(b.buffer).setUint16(1, Number(arg), false);
    chunks.push(b);
  } else if (arg <= 0xffffffffn) {
    const b = new Uint8Array(5);
    b[0] = major | 26;
    new DataView(b.buffer).setUint32(1, Number(arg), false);
    chunks.push(b);
  } else {
    const b = new Uint8Array(9);
    b[0] = major | 27;
    new DataView(b.buffer).setBigUint64(1, arg, false);
    chunks.push(b);
  }
}

export function decodeCbor(bytes: Uint8Array): CborValue {
  const state = { offset: 0 };
  const val = readValue(bytes, state, 0);
  if (state.offset !== bytes.length) {
    throw new ApiError(400, "cbor_trailing", "Trailing bytes after CBOR root.");
  }
  return val;
}

export function decodeCborIntMap(bytes: Uint8Array): Map<number, CborValue> {
  const val = decodeCbor(bytes);
  if (!(val instanceof Map)) {
    throw new ApiError(400, "cbor_expected_map", "Expected CBOR map.");
  }
  const out = new Map<number, CborValue>();
  for (const [k, v] of val.entries()) {
    if (typeof k !== "number") throw new ApiError(400, "cbor_key_type", "Expected integer CBOR map key.");
    out.set(k, v);
  }
  return out;
}

function readValue(bytes: Uint8Array, state: { offset: number }, depth: number): CborValue {
  if (depth > 8) throw new ApiError(400, "cbor_depth", "CBOR nesting limit exceeded.");
  const { mt, arg } = readHead(bytes, state);

  switch (mt) {
    case 0:
      return arg <= BigInt(Number.MAX_SAFE_INTEGER) ? Number(arg) : arg;
    case 1: {
      const signed = -1n - arg;
      return signed >= BigInt(Number.MIN_SAFE_INTEGER) ? Number(signed) : signed;
    }
    case 2: {
      const len = toSafeLen(arg, bytes.length - state.offset);
      const slice = bytes.slice(state.offset, state.offset + len);
      state.offset += len;
      return slice;
    }
    case 3: {
      const len = toSafeLen(arg, bytes.length - state.offset);
      const slice = bytes.subarray(state.offset, state.offset + len);
      state.offset += len;
      try {
        return textDecoder.decode(slice);
      } catch {
        throw new ApiError(400, "cbor_utf8", "Malformed UTF-8 in CBOR string.");
      }
    }
    case 4: {
      const len = toSafeLen(arg, 1024);
      const arr: CborValue[] = [];
      for (let i = 0; i < len; i++) arr.push(readValue(bytes, state, depth + 1));
      return arr;
    }
    case 5: {
      const len = toSafeLen(arg, 256);
      const map = new Map<number | string, CborValue>();
      let prevKeyRaw: Uint8Array | null = null;
      for (let i = 0; i < len; i++) {
        const keyStart = state.offset;
        const k = readValue(bytes, state, depth + 1);
        const keyRaw = bytes.subarray(keyStart, state.offset);
        if (prevKeyRaw !== null && compareBytes(prevKeyRaw, keyRaw) >= 0) {
          throw new ApiError(400, "cbor_order", "Non-canonical CBOR map key order or duplicate key.");
        }
        prevKeyRaw = keyRaw;
        if (typeof k !== "number" && typeof k !== "string") {
          throw new ApiError(400, "cbor_map_key", "Unsupported CBOR map key type.");
        }
        const v = readValue(bytes, state, depth + 1);
        map.set(k, v);
      }
      return map;
    }
    case 7:
      if (arg === 20n) return false;
      if (arg === 21n) return true;
      throw new ApiError(400, "cbor_simple", "Unsupported CBOR simple/float value.");
    default:
      throw new ApiError(400, "cbor_major", "Unsupported CBOR major type.");
  }
}

function readHead(bytes: Uint8Array, state: { offset: number }): { mt: number; arg: bigint } {
  if (state.offset >= bytes.length) throw new ApiError(400, "cbor_eof", "Unexpected EOF in CBOR.");
  const initial = bytes[state.offset++]!;
  const mt = initial >> 5;
  const ai = initial & 0x1f;

  if (ai < 24) return { mt, arg: BigInt(ai) };
  if (ai === 31) throw new ApiError(400, "cbor_indef", "Indefinite-length CBOR rejected.");
  if (ai > 27 || mt === 7) throw new ApiError(400, "cbor_head", "Invalid CBOR additional info.");

  if (ai === 24) {
    if (state.offset + 1 > bytes.length) throw new ApiError(400, "cbor_eof", "Truncated uint8.");
    const v = bytes[state.offset++]!;
    if (v < 24) throw new ApiError(400, "cbor_noncanon", "Non-canonical uint8.");
    return { mt, arg: BigInt(v) };
  }
  if (ai === 25) {
    if (state.offset + 2 > bytes.length) throw new ApiError(400, "cbor_eof", "Truncated uint16.");
    const v = new DataView(bytes.buffer, bytes.byteOffset + state.offset, 2).getUint16(0, false);
    state.offset += 2;
    if (v <= 0xff) throw new ApiError(400, "cbor_noncanon", "Non-canonical uint16.");
    return { mt, arg: BigInt(v) };
  }
  if (ai === 26) {
    if (state.offset + 4 > bytes.length) throw new ApiError(400, "cbor_eof", "Truncated uint32.");
    const v = new DataView(bytes.buffer, bytes.byteOffset + state.offset, 4).getUint32(0, false);
    state.offset += 4;
    if (v <= 0xffff) throw new ApiError(400, "cbor_noncanon", "Non-canonical uint32.");
    return { mt, arg: BigInt(v) };
  }
  if (state.offset + 8 > bytes.length) throw new ApiError(400, "cbor_eof", "Truncated uint64.");
  const v = new DataView(bytes.buffer, bytes.byteOffset + state.offset, 8).getBigUint64(0, false);
  state.offset += 8;
  if (v <= 0xffffffffn) throw new ApiError(400, "cbor_noncanon", "Non-canonical uint64.");
  return { mt, arg: v };
}

function toSafeLen(arg: bigint, max: number): number {
  if (arg > BigInt(max)) throw new ApiError(413, "cbor_oversize", "CBOR item exceeds size limit.");
  return Number(arg);
}

function compareBytes(a: Uint8Array, b: Uint8Array): number {
  const n = Math.min(a.length, b.length);
  for (let i = 0; i < n; i++) {
    if (a[i]! !== b[i]!) return a[i]! - b[i]!;
  }
  return a.length - b.length;
}
