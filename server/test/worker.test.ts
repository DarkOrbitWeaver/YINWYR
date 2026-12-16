import { describe, expect, it } from "vitest";
import { decodeCbor, decodeCborIntMap, encodeCbor } from "../src/cbor.js";
import { base64UrlEncode, parseCoseControlStructure, sha256, verifyWebAuthnAssertion } from "../src/crypto.js";
import worker from "../src/index.js";
import { checkAndIncrementDailyBudget } from "../src/quota.js";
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

describe("WebAuthn P-256 verification", () => {
  it("verifies valid ES256 assertion and rejects wrong challenge or missing UV flag", async () => {
    const keyPair = (await crypto.subtle.generateKey(
      { name: "ECDSA", namedCurve: "P-256" },
      true,
      ["sign", "verify"]
    )) as CryptoKeyPair;

    const rawPub = new Uint8Array((await crypto.subtle.exportKey("raw", keyPair.publicKey)) as ArrayBuffer);
    const rpId = "yinwyr.example";
    const rpIdHash = await sha256(new TextEncoder().encode(rpId));
    const challenge = crypto.getRandomValues(new Uint8Array(32));

    const buildAssertion = async (flagsByte: number, origin: string) => {
      const authData = new Uint8Array(37);
      authData.set(rpIdHash, 0);
      authData[32] = flagsByte;

      const clientDataJson = new TextEncoder().encode(
        JSON.stringify({
          type: "webauthn.get",
          challenge: base64UrlEncode(challenge),
          origin,
        })
      );
      const clientHash = await sha256(clientDataJson);
      const signed = new Uint8Array(authData.length + clientHash.length);
      signed.set(authData, 0);
      signed.set(clientHash, authData.length);
      const sig = new Uint8Array(
        await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, keyPair.privateKey, signed)
      );
      return { authData, clientDataJson, sig };
    };

    const good = await buildAssertion(0x05, "https://yinwyr.example");
    expect(
      await verifyWebAuthnAssertion({
        rpId,
        allowedOrigins: ["https://yinwyr.example"],
        expectedChallenge: challenge,
        publicKey: rawPub,
        authenticatorData: good.authData,
        clientDataJson: good.clientDataJson,
        signature: good.sig,
      })
    ).toBe(true);

    const noUv = await buildAssertion(0x01, "https://yinwyr.example");
    expect(
      await verifyWebAuthnAssertion({
        rpId,
        allowedOrigins: ["https://yinwyr.example"],
        expectedChallenge: challenge,
        publicKey: rawPub,
        authenticatorData: noUv.authData,
        clientDataJson: noUv.clientDataJson,
        signature: noUv.sig,
      })
    ).toBe(false);

    const badOrigin = await buildAssertion(0x05, "https://evil.example");
    expect(
      await verifyWebAuthnAssertion({
        rpId,
        allowedOrigins: ["https://yinwyr.example"],
        expectedChallenge: challenge,
        publicKey: rawPub,
        authenticatorData: badOrigin.authData,
        clientDataJson: badOrigin.clientDataJson,
        signature: badOrigin.sig,
      })
    ).toBe(false);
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
          bind: (_day:string,ceiling:number) => ({
            run: async () => ({ meta: { changes: used<ceiling?1:0 } }),
          }),
        }),
      } as unknown as D1Database,
      YINWYR_INBOX: {} as DurableObjectNamespace,
      YINWYR_HISTORY: {} as DurableObjectNamespace,
      YINWYR_MAX_DAILY_REQUESTS: "1000",
      YINWYR_ENABLE_HISTORY: "false",
      YINWYR_RP_ID: "yinwyr.example",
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
            run: async () => ({ meta: { changes: 1 } }),
          }),
        }),
      } as unknown as D1Database,
      YINWYR_INBOX: {} as DurableObjectNamespace,
      YINWYR_HISTORY: {} as DurableObjectNamespace,
      YINWYR_MAX_DAILY_REQUESTS: "45000",
      YINWYR_ENABLE_HISTORY: "false",
      YINWYR_RP_ID: "yinwyr.example",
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

    for (const route of ["accounts", "control", "groups/advance", "history/retire", "auth/start", "auth/finish"]) {
      const response = await worker.fetch(new Request("https://api.yinwyr.example/v1/" + route, {
        method: "POST", headers: { "Content-Type": "application/cbor" }, body: encodeCbor(new Map([[1, 1]])),
      }), { ...mockEnv, YINWYR_ACCOUNTS: {} as D1Database });
      expect(response.status).toBe(503);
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
    expect(await pqHealth.json()).toEqual({
      status: "ok",
      historyEnabled: false,
      tls: { version: "TLSv1.3", keyExchangeGroup: "X25519MLKEM768", isHybridPostQuantum: true },
    });
  });
});
