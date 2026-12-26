import { test, expect } from "vitest";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";
import { readFileSync, readdirSync, mkdirSync, mkdtempSync, rmSync } from "node:fs";
import { resolve } from "node:path";
import { randomBytes, createHash } from "node:crypto";
import { encodeCbor, decodeCborIntMap } from "../src/cbor.ts";

const bytes = n => new Uint8Array(randomBytes(n));
const hash = (alg, data) => new Uint8Array(createHash(alg).update(data).digest());
const hex = data => Buffer.from(data).toString("hex");
const encoder = new TextEncoder();
const fields = (...values) => encodeCbor(new Map(values.map((v, i) => [i + 1, v])));
const p256 = () => crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
const publicKey = async key => new Uint8Array(await crypto.subtle.exportKey("raw", key.publicKey));
const sign = async (key, data) => new Uint8Array(await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, key.privateKey, data));
const pq = () => crypto.subtle.generateKey("ML-DSA-44", true, ["sign", "verify"]);
const pqPublic = async key => new Uint8Array(await crypto.subtle.exportKey("raw-public", key.publicKey));

test("a device that revoked itself can still be removed by the signed roster", async () => {
  const secret = hex(bytes(32));
  const bundle = await build({ entryPoints: ["src/staging.ts"], bundle: true, format: "esm", write: false, external: ["cloudflare:workers"] });
  mkdirSync(resolve("../artifacts"), { recursive: true });
  const storage = mkdtempSync(resolve("../artifacts/yw-selfrevoke-"));
  const options = await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0, workers: [{ name: "yw-selfrevoke", modules: true, script: bundle.outputFiles[0].text,
      compatibilityDate: "2026-12-01", compatibilityFlags: ["webcrypto_modern_algorithms"],
      bindings: { YINWYR_STAGING_ACCESS_KEY: secret, YINWYR_ENABLE_ENROLLMENT: "true", YINWYR_ENABLE_CONTROL: "true", YINWYR_ENABLE_LINK: "true",
        YINWYR_MAX_DAILY_REQUESTS: "5000", YINWYR_ENABLE_HISTORY: "false" },
      d1Databases: { YINWYR_ACCOUNTS: "yw-selfrevoke-db" },
      durableObjects: { YINWYR_INBOX: { className: "InboxMailbox", useSQLite: true, unsafeUniqueKey: "yw-sr-in" },
        YINWYR_HISTORY: { className: "HistoryArchive", useSQLite: true, unsafeUniqueKey: "yw-sr-hi" },
        YINWYR_INTRODUCTIONS: { className: "IntroductionMailbox", useSQLite: true, unsafeUniqueKey: "yw-sr-intro" } } }]
  });
  const worker = new Miniflare({ ...options, resourcePersistencePath: storage });
  const post = (path, body, headers = {}) => worker.dispatchFetch("https://yinwyr.test/v1/" + path, { method: "POST", body,
    headers: { "Content-Type": "application/cbor", "X-Yinwyr-Staging": secret, ...headers } });
  const decoded = async r => decodeCborIntMap(new Uint8Array(await r.arrayBuffer()));
  const must = async (r, status) => { if (r.status !== status) throw new Error("Expected " + status + ", received " + r.status + ": " + await r.text()); return r; };
  try {
    const db = await worker.getD1Database("YINWYR_ACCOUNTS", "yw-selfrevoke");
    for (const file of readdirSync(new URL("../migrations/", import.meta.url)).sort()) {
      const sql = readFileSync(new URL("../migrations/" + file, import.meta.url), "utf8").replace(/^\uFEFF/, "").replace(/^--.*$/gm, "");
      for (const statement of sql.split(";").map(s => s.trim()).filter(Boolean)) await db.prepare(statement).run();
    }
    const now = Math.floor(Date.now() / 1000);
    const header = encodeCbor(new Map([[1, -48], [2, [-65537, -65538]], [-65537, 1001], [-65538, 1]]));
    const account = bytes(32), first = bytes(16), second = bytes(16), capHash = hash("sha256", bytes(32));
    const recovery = await pq(), admin = await pq(), service = await p256(), service2 = await p256();
    const salt = bytes(16), passwordKey = bytes(32);
    const record = async (signer, payload) => {
      const aad = new Uint8Array(49); aad.set(encoder.encode("yinwyr-control-v1")); aad.set(account, 17);
      const signature = new Uint8Array(await crypto.subtle.sign("ML-DSA-44", signer.privateKey, encodeCbor(["Signature1", header, aad, payload])));
      return new Uint8Array([0xd2, ...encodeCbor([header, new Map(), payload, signature])]);
    };
    const device = async (id, label, key) => new Map([[1, id], [2, label], [3, await publicKey(key)],
      [4, await pqPublic(await pq())], [5, await pqPublic(await pq())], [6, now]]);
    const genesis = await record(recovery, encodeCbor(new Map([[1, 1], [2, account], [3, 1], [4, 0], [5, new Uint8Array()], [6, 1],
      [7, await pqPublic(recovery)], [8, await pqPublic(admin)], [9, "self_revoker"], [10, await device(first, "Laptop", service)],
      [14, false], [15, 0], [16, 0], [17, now]])));
    const binding = hash("sha384", encodeCbor(["yinwyr-enrollment-v2", genesis, capHash, salt, 600000, passwordKey]));
    const start = await decoded(await must(await post("auth/start", fields("register", account, binding)), 200));
    const session = await decoded(await must(await post("accounts", encodeCbor(new Map([[1, start.get(1)], [2, genesis], [3, capHash],
      [4, passwordKey], [5, salt], [6, 600000], [7, await sign(service, encodeCbor(["yinwyr-enroll-device-v1", start.get(2), binding]))]]))), 200));
    const token = session.get(2);
    const control = async (cose, head) => {
      const body = encodeCbor(new Map([[1, account], [2, head], [3, cose]])), time = Math.floor(Date.now() / 1000), nonce = hex(bytes(16));
      const proof = encoder.encode(["YINWYR-POP-V1", "POST", "/v1/control", time, nonce, hex(hash("sha256", body)),
        hex(hash("sha256", Buffer.from(token, "hex")))].join("\n"));
      return post("control", body, { Authorization: "Bearer " + token,
        "X-Yinwyr-Proof": [time, nonce, Buffer.from(await sign(service, proof)).toString("base64url")].join(".") });
    };
    const next = async (op, seq, head, extras = []) => record(admin, encodeCbor(new Map([[1, op], [2, account], [3, 1], [4, seq], [5, head], [6, 1],
      [7, await pqPublic(recovery)], [8, await pqPublic(admin)], [9, "self_revoker"], [17, now], ...extras])));

    const head0 = hash("sha384", genesis);
    const add = await next(2, 1, head0, [[10, await device(second, "Phone", service2)], [18, bytes(32)]]);
    await must(await control(add, head0), 200);
    const head1 = hash("sha384", add);

    // The second device withdraws its own access, as "Erase this device" does.
    const ch = await decoded(await must(await post("auth/start", fields("revoke-self", account)), 200));
    await must(await post("auth/revoke-self", encodeCbor(new Map([[1, ch.get(1)], [2, account], [3, second],
      [4, await sign(service2, encodeCbor(["yinwyr-revoke-self-v1", ch.get(2), account, second, ch.get(1)]))]]))), 200);
    const roster = async () => (await db.prepare("SELECT device_id,is_revoked FROM devices WHERE account_id=?").bind(hex(account)).all()).results;
    expect((await roster()).find(d => d.device_id === hex(second)).is_revoked).not.toBe(0);

    // The only active device can never remove itself.
    await must(await control(await next(3, 2, head1, [[11, first]]), head1), 400);

    // The approving device now publishes the signed removal.
    const removal = await next(3, 2, head1, [[11, second]]);
    const answer = await control(removal, head1);
    expect({ status: answer.status, body: answer.status === 200 ? "" : await answer.text() }).toEqual({ status: 200, body: "" });
    expect((await db.prepare("SELECT head_digest FROM accounts WHERE account_id=?").bind(hex(account)).first()).head_digest).toBe(hex(hash("sha384", removal)));
    expect((await roster()).find(d => d.device_id === hex(second)).is_revoked).not.toBe(0);
    expect((await roster()).find(d => d.device_id === hex(first)).is_revoked).toBe(0);
  } finally {
    await worker.dispose();
    rmSync(storage, { recursive: true, force: true });
  }
}, 30000);
