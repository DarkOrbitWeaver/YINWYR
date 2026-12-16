import { test, expect } from "vitest";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";
import { randomBytes } from "node:crypto";
import { encodeCbor } from "../src/cbor.ts";

test("Worker verifies the actual signed genesis before accepting account authority", async () => {
  const bundle = await build({
    stdin: { contents: `
      import { verifyAccountGenesis } from "./src/genesis.ts";
      export default { async fetch(request) {
        try {
          await verifyAccountGenesis(new Uint8Array(await request.arrayBuffer()));
          return new Response(null, { status: 204 });
        } catch (e) {
          return new Response(e.code ?? "internal_error", { status: e.status ?? 500 });
        }
      } };`, resolveDir: process.cwd() },
    bundle: true, format: "esm", write: false
  });
  const worker = new Miniflare(await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0, workers: [{ name: "yw-genesis", modules: true,
      script: bundle.outputFiles[0].text, compatibilityDate: "2026-12-01", compatibilityFlags: ["webcrypto_modern_algorithms"] }]
  }));
  try {
    const pair = await crypto.subtle.generateKey("ML-DSA-44", true, ["sign", "verify"]);
    const pub = new Uint8Array(await crypto.subtle.exportKey("raw-public", pair.publicKey));
    const otherKey = async () => new Uint8Array(await crypto.subtle.exportKey("raw-public",
      (await crypto.subtle.generateKey("ML-DSA-44", true, ["sign", "verify"])).publicKey));
    const service = await crypto.subtle.generateKey({name: "ECDSA", namedCurve: "P-256"}, true, ["sign", "verify"]);
    const servicePub = new Uint8Array(await crypto.subtle.exportKey("raw", service.publicKey));
    const account = new Uint8Array(randomBytes(32));
    const header = encodeCbor(new Map([[1,-48],[2,[-65537,-65538]],[-65537,1001],[-65538,1]]));
    const device = new Map([[1,new Uint8Array(randomBytes(16))],[2,"Laptop"],[3,servicePub],[4,await otherKey()],[5,await otherKey()],[6,1700000000]]);
    const fields = new Map([[1,1],[2,account],[3,1],[4,0],[5,new Uint8Array()],[6,1],[7,pub],[8,await otherKey()],
      [9,"alice_test"],[10,device],[14,false],[15,0],[16,0],[17,1700000000]]);
    const aad = new Uint8Array(49); aad.set(new TextEncoder().encode("yinwyr-control-v1")); aad.set(account,17);
    const seal = async (f, h = header, a = aad) => {
      const payload = encodeCbor(f);
      const sig = new Uint8Array(await crypto.subtle.sign("ML-DSA-44", pair.privateKey, encodeCbor(["Signature1",h,a,payload])));
      return new Uint8Array([0xd2,...encodeCbor([h,new Map(),payload,sig])]);
    };
    const check = async body => {
      const r = await worker.dispatchFetch("https://yinwyr.invalid/", {method:"POST", body});
      if (r.status !== 204 && r.status !== 400) throw new Error(r.status + " " + await r.text());
      return r.status;
    };
    const valid = await seal(fields);
    expect(await check(valid)).toBe(204);
    expect(await check(new Uint8Array([0xd8,0x12,...valid.subarray(1)]))).toBe(400);
    const altered = valid.slice(); altered[altered.length-1] ^= 1;
    expect(await check(altered)).toBe(400);
    expect(await check(await seal(fields,header,new Uint8Array(49)))).toBe(400);
    expect(await check(await seal(new Map(fields).set(4,1)))).toBe(400);
    expect(await check(await seal(new Map(fields).set(8,pub)))).toBe(400);
    expect(await check(await seal(new Map(fields).set(14,true)))).toBe(400);
    expect(await check(await seal(new Map(fields).set(18,1)))).toBe(400);
    expect(await check(await seal(fields,encodeCbor(new Map([[1,-48],[2,[-65537,-65538]],[-65537,1001],[-65538,2]]))))).toBe(400);
  } finally { await worker.dispose(); }
}, 20000);
