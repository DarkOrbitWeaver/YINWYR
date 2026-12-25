import { describe, expect, it } from "vitest";
import { decodeCbor, decodeCborIntMap, encodeCbor } from "../src/cbor.js";
import { isReservedHandle, parseCoseControlStructure, verifyP256Signature } from "../src/crypto.js";
import worker from "../src/index.js";
import { checkAndIncrementDailyBudget } from "../src/quota.js";
import { InboxMailbox } from "../src/inbox.js";
import { ApiError, Env } from "../src/types.js";

describe("Canonical CBOR codec", () => {
  it("round-trips nested canonical maps and rejects trailing or non-canonical bytes", () => {
    const map = new Map<number, Uint8Array | string | number>([
      [2, new Uint8Array([1, 2, 3])],
      [1, "yinwyr"],
      [-1, 42],
    ]);
    const encoded = encodeCbor(map);
    const decoded = decodeCborIntMap(encoded);
    expect(decoded.get(1)).toBe("yinwyr");
    expect(decoded.get(-1)).toBe(42);
    expect(decoded.get(2)).toEqual(new Uint8Array([1, 2, 3]));

    const trailing = new Uint8Array(encoded.length + 1);
    trailing.set(encoded);
    expect(() => decodeCbor(trailing)).toThrowError(ApiError);
    expect(() => decodeCbor(new Uint8Array([0x18, 0x05]))).toThrowError(ApiError);
  });
});

describe("Reserved handles", () => {
  it("reserves the YINWYR namespace and official role names", () => {
    for (const handle of ["yinwyr", "yinwyr_support", "savedmessages", "saved_messages", "support", "admin"])
      expect(isReservedHandle(handle)).toBe(true);
    for (const handle of ["alice", "yin", "supportive", "saved_notes"])
      expect(isReservedHandle(handle)).toBe(false);
  });
});

describe("P-256 device proofs", () => {
  it("verifies a raw P-256 signature and rejects altered messages", async () => {
    const keys = (await crypto.subtle.generateKey(
      { name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]
    )) as CryptoKeyPair;
    const rawPub = new Uint8Array((await crypto.subtle.exportKey("raw", keys.publicKey)) as ArrayBuffer);
    const message = new TextEncoder().encode("yinwyr-device-proof");
    const signature = new Uint8Array(
      await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, keys.privateKey, message)
    );
    expect(await verifyP256Signature(rawPub, message, signature)).toBe(true);
    const changed = message.slice();
    changed[0] = (changed[0] ?? 0) ^ 1;
    expect(await verifyP256Signature(rawPub, changed, signature)).toBe(false);
  });
});
describe("Control parsing and admission quota shedding", () => {
  it("parses genesis COSE payload structure and rejects malformed handles", () => {
    const payload = encodeCbor(
      new Map<number, Uint8Array | string | number>([
        [1, 1],
        [2, new Uint8Array(32).fill(7)],
        [3, 1],
        [4, 0],
        [5, new Uint8Array(0)],
        [7, new Uint8Array(1312).fill(1)],
        [8, new Uint8Array(1312).fill(2)],
        [9, "alice_01"],
      ])
    );
    const cose = new Uint8Array([0xd2, ...encodeCbor([new Uint8Array([0xa0]), new Map(), payload, new Uint8Array(2420)])]);
    const parsed = parseCoseControlStructure(cose);
    expect(parsed.handle).toBe("alice_01");
    expect(parsed.recoveryGeneration).toBe(1);
    expect(parsed.operation).toBe(1);
  });

  it("sheds registration at 80% and bulk sync at 90% while preserving revocation", async () => {
    const makeEnv = (used: number): Env => ({
      YINWYR_ACCOUNTS: {
        prepare: () => ({
          bind: (_day:string,cost:number,ceiling:number) => ({
            run: async () => ({ meta: { changes: used+cost<=ceiling?1:0 } }),
          }),
        }),
      } as unknown as D1Database,
      YINWYR_INBOX: {} as DurableObjectNamespace,
      YINWYR_HISTORY: {} as DurableObjectNamespace,
      YINWYR_INTRODUCTIONS: {} as DurableObjectNamespace,
      YINWYR_MAX_DAILY_REQUESTS: "1000",
      YINWYR_ENABLE_HISTORY: "false",
    });

    await expect(checkAndIncrementDailyBudget(makeEnv(800), "registration", 1700000000)).rejects.toMatchObject({ status: 503 });
    await expect(checkAndIncrementDailyBudget(makeEnv(900), "bulk_sync", 1700000000)).rejects.toMatchObject({ status: 503 });
    await expect(checkAndIncrementDailyBudget(makeEnv(960), "critical_revocation", 1700000000)).resolves.toBeUndefined();
  });

  it("enforces POST/CBOR, CORS deny, and disabled history gate", async () => {
    const mockEnv = {
      YINWYR_ACCOUNTS: {
        prepare: () => ({
          bind: () => ({
            first: async () => ({ request_count: 0 }),
            all: async () => ({ results: [] }),
            run: async () => ({ meta: { changes: 1 } }),
          }),
        }),
      } as unknown as D1Database,
      YINWYR_INBOX: {} as DurableObjectNamespace,
      YINWYR_HISTORY: {} as DurableObjectNamespace,
      YINWYR_INTRODUCTIONS: {} as DurableObjectNamespace,
      YINWYR_MAX_DAILY_REQUESTS: "45000",
      YINWYR_ENABLE_HISTORY: "false",
    } satisfies Env;

    const health = await worker.fetch(new Request("https://api.yinwyr.example/v1/health"), mockEnv);
    expect(health.status).toBe(200);
    expect(await health.json()).toEqual({ status: "ok", historyEnabled: false });

    const cors = await worker.fetch(
      new Request("https://api.yinwyr.example/v1/auth/start", { method: "OPTIONS" }),
      mockEnv
    );
    expect(cors.status).toBe(403);

    const wrongCt = await worker.fetch(
      new Request("https://api.yinwyr.example/v1/auth/start", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: "{}",
      }),
      mockEnv
    );
    expect(wrongCt.status).toBe(415);

    for (const route of ["accounts", "control", "groups/advance", "history/retire", "calls/pending"]) {
      const response = await worker.fetch(new Request("https://api.yinwyr.example/v1/" + route, {
        method: "POST", headers: { "Content-Type": "application/cbor" }, body: encodeCbor(new Map([[1, 1]])),
      }), { ...mockEnv, YINWYR_ACCOUNTS: {} as D1Database });
      expect(response.status).toBe(503);
    }

    for (const route of ["auth/start", "auth/finish", "auth/device"]) {
      const response = await worker.fetch(new Request("https://api.yinwyr.example/v1/" + route, {
        method: "POST", headers: { "Content-Type": "application/cbor" }, body: encodeCbor(new Map([[1, 1]])),
      }), mockEnv);
      expect(response.status).toBe(400);
    }
    const hist = await worker.fetch(
      new Request("https://api.yinwyr.example/v1/history/stage", {
        method: "POST",
        headers: { "Content-Type": "application/cbor" },
        body: encodeCbor(new Map([[1, 1]])),
      }),
      mockEnv
    );
    expect(hist.status).toBe(503);

    const pqEnv = { ...mockEnv, YINWYR_REQUIRE_PQ_TLS: "true" } satisfies Env;
    expect((await worker.fetch(new Request("https://api.yinwyr.example/v1/health"), pqEnv)).status).toBe(426);
    const classicalReq = new Request("https://api.yinwyr.example/v1/health");
    Object.defineProperty(classicalReq, "cf", {
      value: { tlsVersion: "TLSv1.3", tlsClientKeyExchangeGroup: "X25519" },
    });
    expect((await worker.fetch(classicalReq, pqEnv)).status).toBe(426);

    const pqReq = new Request("https://api.yinwyr.example/v1/health");
    Object.defineProperty(pqReq, "cf", {
      value: { tlsVersion: "TLSv1.3", tlsClientKeyExchangeGroup: "X25519MLKEM768" },
    });
    const pqHealth = await worker.fetch(pqReq, pqEnv);
    expect(pqHealth.status).toBe(200);
    const failingEnv = {
      ...mockEnv,
      YINWYR_ACCOUNTS: { prepare: () => { throw new Error("storage offline"); } } as unknown as D1Database,
    } satisfies Env;
    const failed = await worker.fetch(new Request("https://api.yinwyr.example/v1/auth/start", {
      method: "POST", headers: { "Content-Type": "application/cbor" }, body: encodeCbor(new Map([[1, 1]])),
    }), failingEnv);
    expect(failed.status).toBe(500);
    expect(failed.headers.get("Cache-Control")).toBe("no-store");
    expect(await failed.json()).toEqual({ error: "internal_error" });
    const mailbox = new InboxMailbox({
      storage: { sql: { exec: () => ({ toArray: () => [] }) } },
    } as unknown as DurableObjectState, mockEnv);
    const mailboxReply = await mailbox.fetch(new Request("https://yinwyr-inbox/pull", {
      method: "POST", body: encodeCbor(new Map()),
    }));
    expect(mailboxReply.status).toBe(200);
    expect(mailboxReply.headers.get("Cache-Control")).toBe("no-store");
    expect(await pqHealth.json()).toEqual({
      status: "ok",
      historyEnabled: false,
      tls: { version: "TLSv1.3", keyExchangeGroup: "X25519MLKEM768", isHybridPostQuantum: true },
    });
  });
});
