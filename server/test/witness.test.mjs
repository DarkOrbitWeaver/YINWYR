import { expect, it, vi } from "vitest";
import { decodeCborIntMap, encodeCbor } from "../src/cbor.ts";
import witness from "../witness/src/index.ts";

it("limits witness work before the upstream lookup and fails closed when the limiter is unavailable", async () => {
  const upstream = vi.spyOn(globalThis, "fetch")
    .mockResolvedValueOnce(new Response(null, { status: 404 }))
    .mockRejectedValueOnce(new DOMException("Timed out", "TimeoutError"));
  const limit = vi.fn()
    .mockResolvedValueOnce({ success: true })
    .mockResolvedValueOnce({ success: false })
    .mockResolvedValueOnce({ success: true })
    .mockRejectedValueOnce(new Error("Limiter unavailable"));
  const env = { YINWYR_WITNESS_BURST: { limit }, YINWYR_MAIN_ORIGIN: "https://directory.test" };
  const request = (ip) => witness.fetch(new Request("https://witness.test/v1/witness/head", {
    method: "POST",
    headers: { "Content-Type": "application/cbor", ...(ip ? { "CF-Connecting-IP": ip } : {}) },
    body: encodeCbor(new Map([[1, new Uint8Array(32)], [2, new Uint8Array(48)], [3, new Uint8Array(16)]])),
  }), env);
  try {
    expect((await request("192.0.2.1")).status).toBe(404);
    const blocked = await request("192.0.2.1");
    expect(blocked.status).toBe(429);
    expect(blocked.headers.get("Retry-After")).toBe("10");
    expect((await request("192.0.2.2")).status).toBe(503);
    expect((await request("192.0.2.2")).status).toBe(503);
    expect((await request(null)).status).toBe(503);
    expect(limit.mock.calls.map(([value]) => value.key)).toEqual(
      ["192.0.2.1", "192.0.2.1", "192.0.2.2", "192.0.2.2"]);
    expect(upstream).toHaveBeenCalledTimes(2);
  } finally {
    upstream.mockRestore();
  }
});

const ACCOUNT_A = new Uint8Array(32).fill(0xa1);
const ACCOUNT_B = new Uint8Array(32).fill(0xb2);

function batchBody(accounts) {
  return encodeCbor(new Map([[1, accounts.map((account) => new Map([
    [1, account],
    [2, new Uint8Array(48).fill(3)],
    [3, new Uint8Array(16).fill(4)],
  ]))]]));
}

function batchRequest(body, ip = "192.0.2.9") {
  return new Request("https://witness.test/v1/witness/heads", {
    method: "POST",
    headers: { "Content-Type": "application/cbor", "CF-Connecting-IP": ip },
    body,
  });
}

function openEnv() {
  return { YINWYR_WITNESS_BURST: { limit: vi.fn().mockResolvedValue({ success: true }) }, YINWYR_MAIN_ORIGIN: "https://directory.test" };
}

it("answers every batch entry in request order and never signs for an account it could not read", async () => {
  const upstream = vi.spyOn(globalThis, "fetch")
    .mockResolvedValueOnce(new Response(null, { status: 404 }))
    .mockResolvedValueOnce(new Response(null, { status: 503 }));
  try {
    const response = await witness.fetch(batchRequest(batchBody([ACCOUNT_A, ACCOUNT_B])), openEnv());
    expect(response.status).toBe(200);
    const reply = decodeCborIntMap(new Uint8Array(await response.arrayBuffer()));
    expect(reply.size).toBe(1);
    const entries = reply.get(1);
    expect(entries).toHaveLength(2);

    const first = entries[0];
    expect(first.get(1)).toBe(1);
    expect(first.get(2)).toEqual(ACCOUNT_A);
    expect(first.has(3)).toBe(false);

    const second = entries[1];
    expect(second.get(1)).toBe(4);
    expect(second.get(2)).toEqual(ACCOUNT_B);
    expect(second.has(3)).toBe(false);
    expect(upstream).toHaveBeenCalledTimes(2);
  } finally {
    upstream.mockRestore();
  }
});

it("refuses a batch that is empty, oversized, or names one account twice", async () => {
  const env = openEnv();
  expect((await witness.fetch(batchRequest(batchBody([])), env)).status).toBe(400);

  const tooMany = Array.from({ length: 9 }, (_, index) => new Uint8Array(32).fill(index + 1));
  expect((await witness.fetch(batchRequest(batchBody(tooMany)), env)).status).toBe(400);

  expect((await witness.fetch(batchRequest(batchBody([ACCOUNT_A, ACCOUNT_A])), env)).status).toBe(400);
});

it("refuses a batch entry that is not an account, head and nonce", async () => {
  const env = openEnv();
  const shortNonce = encodeCbor(new Map([[1, [new Map([
    [1, ACCOUNT_A],
    [2, new Uint8Array(48)],
    [3, new Uint8Array(8)],
  ])]]]));
  expect((await witness.fetch(batchRequest(shortNonce), env)).status).toBe(400);

  const missingNonce = encodeCbor(new Map([[1, [new Map([[1, ACCOUNT_A], [2, new Uint8Array(48)]])]]]));
  expect((await witness.fetch(batchRequest(missingNonce), env)).status).toBe(400);
});

it("charges one rate limit to the batch route and to the single route alike", async () => {
  const limit = vi.fn().mockResolvedValue({ success: false });
  const env = { YINWYR_WITNESS_BURST: { limit }, YINWYR_MAIN_ORIGIN: "https://directory.test" };
  const batched = await witness.fetch(batchRequest(batchBody([ACCOUNT_A])), env);
  expect(batched.status).toBe(429);
  expect(batched.headers.get("Retry-After")).toBe("10");

  const single = await witness.fetch(new Request("https://witness.test/v1/witness/head", {
    method: "POST",
    headers: { "Content-Type": "application/cbor", "CF-Connecting-IP": "192.0.2.9" },
    body: encodeCbor(new Map([[1, ACCOUNT_A], [2, new Uint8Array(48)], [3, new Uint8Array(16)]])),
  }), env);
  expect(single.status).toBe(429);
  expect(limit.mock.calls.map(([value]) => value.key)).toEqual(["192.0.2.9", "192.0.2.9"]);
});

it("refuses a batch that does not declare CBOR", async () => {
  const response = await witness.fetch(new Request("https://witness.test/v1/witness/heads", {
    method: "POST",
    headers: { "Content-Type": "application/json", "CF-Connecting-IP": "192.0.2.9" },
    body: batchBody([ACCOUNT_A]),
  }), openEnv());
  expect(response.status).toBe(415);
});
