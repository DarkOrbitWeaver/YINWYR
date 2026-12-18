import { encodeCbor } from "./cbor.js";
import { sha256 } from "./crypto.js";

export const PASSWORD_ITERATIONS = 600_000;
export const PASSWORD_SALT_BYTES = 16;
export const PASSWORD_KEY_BYTES = 32;

export function isPasswordSalt(value: unknown): value is Uint8Array {
  return value instanceof Uint8Array && value.length === PASSWORD_SALT_BYTES;
}

export function isPasswordKey(value: unknown): value is Uint8Array {
  return value instanceof Uint8Array && value.length === PASSWORD_KEY_BYTES;
}

export function isPasswordIterations(value: unknown): value is number {
  return value === PASSWORD_ITERATIONS;
}

// The client does the expensive PBKDF2 work within its own CPU budget. Keeping
// the Worker side to one SHA-256 avoids tripping the free-plan CPU limit.
export async function passwordVerifier(salt: Uint8Array, iterations: number, key: Uint8Array): Promise<Uint8Array> {
  if (!isPasswordSalt(salt) || !isPasswordIterations(iterations) || !isPasswordKey(key))
    throw new Error("Invalid password credential.");
  return sha256(encodeCbor(["yinwyr-password-v1", salt, iterations, key]));
}