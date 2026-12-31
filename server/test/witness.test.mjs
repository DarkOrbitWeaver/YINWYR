import { expect, it, vi } from "vitest";
import { build } from "esbuild";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { readFileSync } from "node:fs";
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
    expect((await request("192.0.2.2")).status).toBe(502);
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

it("signs eight fresh commitments with their own nonces", async () => {
  const makeKey = () => crypto.subtle.generateKey("ML-DSA-44", true, ["sign", "verify"]);
  const publicBytes = async key => new Uint8Array(await crypto.subtle.exportKey("raw-public", key.publicKey));
  const [recovery, admin, key] = await Promise.all([makeKey(), makeKey(), makeKey()]);
  const seed = Buffer.from(await crypto.subtle.exportKey("raw-seed", key.privateKey)).toString("base64");
  const header = encodeCbor(new Map([[1, -48], [2, [-65537, -65538]], [-65537, 1001], [-65538, 1]]));
  const entries = [];
  const logs = new Map();
  let lookups = 0;
  const script = await build({ entryPoints: ["witness/src/index.ts"], bundle: true, format: "esm", write: false });
  const options = await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0,
    workers: [{
      name: "witness-check", modules: true, script: script.outputFiles[0].text,
      compatibilityDate: "2026-12-01", compatibilityFlags: ["webcrypto_modern_algorithms"],
      bindings: { YINWYR_MAIN_ORIGIN: "https://directory.test", YINWYR_WITNESS_SEED_B64: seed },
      d1Databases: { YINWYR_WITNESS_DB: "witness-check-db" },
      ratelimits: { YINWYR_WITNESS_BURST: { namespace_id: "20261227", simple: { limit: 60, period: 10 } } },
      outboundService: async request => {
        lookups++;
        const fields = decodeCborIntMap(new Uint8Array(await request.arrayBuffer()));
        const record = logs.get(Buffer.from(fields.get(1)).toString("hex"));
        if (!record) return new Response(null, { status: 404 });
        return new Response(encodeCbor(new Map([[1, [record]], [2, 1], [3, 0]])));
      },
    }],
  });
  const worker = new Miniflare(options);
  try {
    const db = await worker.getD1Database("YINWYR_WITNESS_DB", "witness-check");
    const migration = readFileSync(new URL("../witness/migrations/0001_witness.sql", import.meta.url), "utf8");
    await db.prepare(migration.trim()).run();
    for (let i = 1; i <= 8; i++) {
      const account = new Uint8Array(32).fill(i);
      const nonce = new Uint8Array(16).fill(10 + i);
      const payload = encodeCbor(new Map([[1, 1], [2, account], [3, 1], [4, 0], [5, new Uint8Array()],
        [6, 1], [7, await publicBytes(recovery)], [8, await publicBytes(admin)], [14, false], [15, 0], [16, 0]]));
      const aad = Buffer.concat([Buffer.from("yinwyr-control-v1"), account]);
      const signature = new Uint8Array(await crypto.subtle.sign("ML-DSA-44", recovery.privateKey,
        encodeCbor(["Signature1", header, new Uint8Array(aad), payload])));
      const record = new Uint8Array([0xd2, ...encodeCbor([header, new Map(), payload, signature])]);
      const head = new Uint8Array(await crypto.subtle.digest("SHA-384", record));
      entries.push(new Map([[1, account], [2, head], [3, nonce]]));
      logs.set(Buffer.from(account).toString("hex"), record);
    }
    const response = await worker.dispatchFetch("https://witness.test/v1/witness/heads", {
      method: "POST", body: encodeCbor(new Map([[1, entries]])),
      headers: { "Content-Type": "application/cbor", "CF-Connecting-IP": "192.0.2.9" },
    });
    expect(response.status).toBe(200);
    const reply = decodeCborIntMap(new Uint8Array(await response.arrayBuffer())).get(1);
    expect(reply).toHaveLength(8);
    expect(lookups).toBe(8);
    expect((await db.prepare("SELECT COUNT(*) AS n FROM witness_heads").first()).n).toBe(8);
    for (const [i, item] of reply.entries()) {
      expect(item.get(1)).toBe(0);
      const proof = decodeCborIntMap(item.get(3));
      const request = entries[i];
      expect(proof.get(1)).toEqual(request.get(1));
      expect(proof.get(4)).toEqual(request.get(2));
      expect(proof.get(7)).toEqual(request.get(3));
      const counter = value => { const bytes = Buffer.alloc(8); bytes.writeBigUInt64BE(BigInt(value)); return bytes; };
      const body = Buffer.concat([Buffer.from("YINWYR-WITNESS-V1"), proof.get(1), counter(1), counter(0),
        proof.get(4), counter(0), Uint8Array.of(0), proof.get(7), counter(proof.get(8))]);
      expect(await crypto.subtle.verify("ML-DSA-44", key.publicKey, proof.get(9), body)).toBe(true);
    }
  } finally {
    await worker.dispose();
  }
});

it("answers every batch entry in request order and never signs for an account it could not read", async () => {
  const upstream = vi.spyOn(globalThis, "fetch")
    .mockRejectedValueOnce(new DOMException("Timed out", "TimeoutError"))
    .mockResolvedValueOnce(new Response(null, { status: 404 }));
  try {
    const response = await witness.fetch(batchRequest(batchBody([ACCOUNT_A, ACCOUNT_B])), openEnv());
    expect(response.status).toBe(200);
    const reply = decodeCborIntMap(new Uint8Array(await response.arrayBuffer()));
    expect(reply.size).toBe(1);
    const entries = reply.get(1);
    expect(entries).toHaveLength(2);

    const first = entries[0];
    expect(first.get(1)).toBe(4);
    expect(first.get(2)).toEqual(ACCOUNT_A);
    expect(first.has(3)).toBe(false);

    const second = entries[1];
    expect(second.get(1)).toBe(1);
    expect(second.get(2)).toEqual(ACCOUNT_B);
    expect(second.has(3)).toBe(false);
    expect(upstream).toHaveBeenCalledTimes(2);
  } finally {
    upstream.mockRestore();
  }
});

it("keeps at most four upstream lookups in flight", async () => {
  let active = 0;
  let peak = 0;
  const upstream = vi.spyOn(globalThis, "fetch").mockImplementation(async () => {
    active++;
    peak = Math.max(peak, active);
    await Promise.resolve();
    active--;
    return new Response(null, { status: 404 });
  });
  try {
    const accounts = Array.from({ length: 8 }, (_, i) => new Uint8Array(32).fill(i));
    const response = await witness.fetch(batchRequest(batchBody(accounts)), openEnv());
    expect(response.status).toBe(200);
    expect(upstream).toHaveBeenCalledTimes(8);
    expect(peak).toBe(4);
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
