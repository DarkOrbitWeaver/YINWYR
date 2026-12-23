import { test, expect } from "vitest";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";
import { readFileSync, readdirSync, mkdirSync, mkdtempSync, rmSync } from "node:fs";
import { resolve } from "node:path";
import { randomBytes, createHash } from "node:crypto";
import { encodeCbor, decodeCbor } from "../src/cbor.ts";

const bytes = n => new Uint8Array(randomBytes(n));
const hash = (algorithm, value) => new Uint8Array(createHash(algorithm).update(value).digest());
const hex = value => Buffer.from(value).toString("hex");
const fields = (...values) => encodeCbor(new Map(values.map((value, index) => [index + 1, value])));
const pair = () => crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
const pub = async key => new Uint8Array(await crypto.subtle.exportKey("raw", key.publicKey));
const sign = async (key, data) => new Uint8Array(await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, key.privateKey, data));
const encoder = new TextEncoder();

test("discovery privacy, invite IDs, introductions and paged lookup", async () => {
  const bundle = await build({
    stdin: {
      contents: `export { default, InboxMailbox, IntroductionMailbox } from "./src/index.ts";`,
      resolveDir: resolve("."), sourcefile: "discovery-fixture.ts",
    },
    bundle: true, format: "esm", write: false, external: ["cloudflare:workers"],
  });
  mkdirSync(resolve("../artifacts"), { recursive: true });
  const storage = mkdtempSync(resolve("../artifacts/yw-disc-"));
  const options = await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0, workers: [{
      name: "yw-disc", modules: true, script: bundle.outputFiles[0].text,
      compatibilityDate: "2026-12-01", compatibilityFlags: ["webcrypto_modern_algorithms"],
      bindings: { YINWYR_MAX_DAILY_REQUESTS: "45000", YINWYR_ENABLE_HISTORY: "false" },
      d1Databases: { YINWYR_ACCOUNTS: "yw-disc-db" },
      durableObjects: {
        YINWYR_INBOX: { className: "InboxMailbox", useSQLite: true, unsafeUniqueKey: "yw-disc-inbox" },
        YINWYR_INTRODUCTIONS: { className: "IntroductionMailbox", useSQLite: true, unsafeUniqueKey: "yw-disc-intro" },
      },
    }],
  });
  const worker = new Miniflare({ ...options, resourcePersistencePath: storage });
  const url = route => "https://yinwyr.test/v1/" + route;
  const post = (route, body, headers = {}) => worker.dispatchFetch(url(route), {
    method: "POST", body, headers: { "Content-Type": "application/cbor", ...headers },
  });
  const decode = async response => decodeCbor(new Uint8Array(await response.arrayBuffer()));
  const byHandle = handle => encodeCbor(new Map([[2, handle]]));
  const byAccount = account => encodeCbor(new Map([[1, account]]));

  try {
    const db = await worker.getD1Database("YINWYR_ACCOUNTS", "yw-disc");
    const dir = new URL("../migrations/", import.meta.url);
    for (const file of readdirSync(dir).filter(name => name.endsWith(".sql")).sort()) {
      const sql = readFileSync(new URL(file, dir), "utf8").replace(/^--.*$/gm, "");
      for (const statement of sql.split(";").map(s => s.trim()).filter(Boolean)) await db.prepare(statement).run();
    }
    const now = Math.floor(Date.now() / 1000);
    const seed = async (handle, discoveryMode = 0) => {
      const account = bytes(32), device = bytes(16), secret = bytes(32), salt = bytes(16);
      const service = await pair();
      const verifier = hash("sha256", encodeCbor(["yinwyr-password-v1", salt, 600000, secret]));
      await db.batch([
        db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?, ?)")
          .bind(hex(account), handle, bytes(32), bytes(32), now, discoveryMode),
        db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, ?, 0, ?)")
          .bind(hex(device), hex(account), await pub(service), bytes(32), bytes(32), hex(hash("sha256", bytes(32))), now),
        db.prepare("INSERT INTO password_credentials VALUES (?, ?, 600000, ?, ?)")
          .bind(hex(account), salt, verifier, now),
      ]);
      return { account, device, service, secret, salt };
    };
    const login = async person => {
      const start = await post("auth/start", fields("login", person.account));
      expect(start.status).toBe(200);
      const challenge = await decode(start);
      const transcript = encodeCbor(["yinwyr-password-login-v1", challenge.get(2), person.account, person.device, challenge.get(1)]);
      const body = encodeCbor(new Map([[1, challenge.get(1)], [2, person.account], [3, person.device],
        [4, person.secret], [5, await sign(person.service, transcript)]]));
      const finish = await post("auth/finish", body);
      expect(finish.status).toBe(200);
      return (await decode(finish)).get(1);
    };
    const authHeaders = async (person, token, route, body, method = "POST") => {
      const time = Math.floor(Date.now() / 1000), nonce = hex(bytes(16));
      const proof = encoder.encode(["YINWYR-POP-V1", method, "/v1/" + route, time, nonce,
        hex(hash("sha256", body)), hex(hash("sha256", Buffer.from(token, "hex")))].join("\n"));
      const sig = Buffer.from(await sign(person.service, proof)).toString("base64url");
      return { Authorization: "Bearer " + token, "X-Yinwyr-Proof": [time, nonce, sig].join(".") };
    };
    const authorized = async (person, token, route, body) =>
      post(route, body, await authHeaders(person, token, route, body));

    // --- Discovery privacy: hidden handles look exactly like missing ones.
    const visible = await seed("visible_alice", 0);
    const hidden = await seed("hidden_bob", 1);
    expect((await post("lookup", byHandle("visible_alice"))).status).toBe(200);
    expect((await post("lookup", byHandle("hidden_bob"))).status).toBe(404);
    expect((await post("lookup", byHandle("no_such_handle"))).status).toBe(404);
    // Account-ID lookup keeps working for accounts that chose invite-only.
    expect((await post("lookup", byAccount(hidden.account))).status).toBe(200);

    // --- Paged lookup over a long control log.
    for (let seq = 0; seq < 3; seq++) {
      await db.prepare("INSERT INTO control_log(account_id,recovery_generation,sequence,digest,cose_bytes,created_at) VALUES(?,?,?,?,?,?)")
        .bind(hex(visible.account), 1, seq, hex(hash("sha384", bytes(8))), bytes(8), now).run();
    }
    const page1 = await decode(await post("lookup", encodeCbor(new Map([[1, visible.account], [3, 0], [4, 2]]))));
    expect(page1.get(1)).toHaveLength(2);
    expect(page1.get(2)).toBe(2);
    expect(page1.get(3)).toBe(1);
    const page2 = await decode(await post("lookup", encodeCbor(new Map([[1, visible.account], [3, 2], [4, 2]]))));
    expect(page2.get(1)).toHaveLength(1);
    expect(page2.get(3)).toBe(0);
    expect((await post("lookup", encodeCbor(new Map([[1, visible.account], [4, 65]])))).status).toBe(400);
    // Legacy unpaged lookup still returns the whole log in one field.
    const whole = await decode(await post("lookup", byAccount(visible.account)));
    expect(whole.get(1)).toHaveLength(3);

    // --- Invite IDs: hashed at rest, spend uses atomically, uniform 404s.
    const at = await login(visible);
    const created = await authorized(visible, at, "invites/create", fields(3, 2));
    expect(created.status).toBe(200);
    const invite = await decode(created);
    const code = invite.get(1);
    expect(code).toHaveLength(16);
    const stored = await db.prepare("SELECT invite_hash, uses, max_uses FROM invite_codes").all();
    expect(stored.results).toHaveLength(1);
    expect(stored.results[0].invite_hash).toBe(hex(hash("sha256", code)));
    const resolved1 = await post("invites/resolve", fields(code));
    expect(resolved1.status).toBe(200);
    expect((await decode(resolved1)).get(1)).toEqual(visible.account);
    expect((await post("invites/resolve", fields(code))).status).toBe(200);
    expect((await post("invites/resolve", fields(code))).status).toBe(404);
    const second = await decode(await authorized(visible, at, "invites/create", fields(1, 5)));
    expect((await authorized(visible, at, "invites/revoke", fields(second.get(1)))).status).toBe(200);
    expect((await post("invites/resolve", fields(second.get(1)))).status).toBe(404);
    const third = await decode(await authorized(visible, at, "invites/create", fields(1, 5)));
    await db.prepare("UPDATE invite_codes SET expires_at = ? WHERE invite_hash = ?")
      .bind(now - 10, hex(hash("sha256", third.get(1)))).run();
    expect((await post("invites/resolve", fields(third.get(1)))).status).toBe(404);
    expect((await post("invites/resolve", fields(bytes(16)))).status).toBe(404);
    expect((await authorized(visible, at, "invites/create", fields(8, 1))).status).toBe(400);

    // --- Introductions: one pending per sender, list/ack, daily recipient cap.
    const bt = await login(hidden);
    const record = bytes(64), delivery = bytes(16);
    const introBody = (recipient, deliveryId) => encodeCbor(new Map([
      [1, recipient], [2, deliveryId], [3, hash("sha384", record)], [4, now + 3600], [5, record],
    ]));
    expect((await authorized(visible, at, "introductions/put", introBody(hidden.account, delivery))).status).toBe(200);
    // Same sender + same delivery + same record is an idempotent retry.
    expect((await authorized(visible, at, "introductions/put", introBody(hidden.account, delivery))).status).toBe(200);
    // Another record under the same delivery ID is refused.
    const altered = bytes(64);
    expect((await authorized(visible, at, "introductions/put", encodeCbor(new Map([
      [1, hidden.account], [2, delivery], [3, hash("sha384", altered)], [4, now + 3600], [5, altered],
    ])))).status).toBe(409);
    // A newer introduction from the same device replaces the waiting one, so there is never more than one.
    const newer = bytes(16);
    expect((await authorized(visible, at, "introductions/put", introBody(hidden.account, newer))).status).toBe(200);
    // Cannot introduce to yourself; unknown recipients look like missing accounts.
    expect((await authorized(visible, at, "introductions/put", introBody(visible.account, bytes(16)))).status).toBe(400);
    expect((await authorized(visible, at, "introductions/put", introBody(bytes(32), bytes(16)))).status).toBe(404);
    const listed = await decode(await authorized(hidden, bt, "introductions/list", encodeCbor(new Map())));
    expect(Array.isArray(listed)).toBe(true);
    expect(listed).toHaveLength(1);
    expect(listed[0].get(1)).toEqual(record);
    expect(listed[0].get(2)).toEqual(newer);
    expect(listed[0].get(5)).toEqual(visible.account);
    const acked = await decode(await authorized(hidden, bt, "introductions/ack", fields([newer])));
    expect(acked.get(1)).toBe(1);
    const afterAck = await decode(await authorized(hidden, bt, "introductions/list", encodeCbor(new Map())));
    expect(afterAck).toHaveLength(0);
    // After the ack the same sender may introduce again.
    expect((await authorized(visible, at, "introductions/put", introBody(hidden.account, bytes(16)))).status).toBe(200);

    // A stored introduction wakes the recipient, with nothing but the hint.
    const upgrade = await worker.dispatchFetch(url("socket"), {
      headers: { Upgrade: "websocket", ...await authHeaders(hidden, bt, "socket", new Uint8Array(), "GET") },
    });
    expect(upgrade.status).toBe(101);
    const socket = upgrade.webSocket;
    socket.accept();
    const wake = new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error("No introduction wake received")), 3000);
      socket.addEventListener("message", event => { clearTimeout(timer); resolve(event.data); });
    });
    expect((await authorized(visible, at, "introductions/put", introBody(hidden.account, bytes(16)))).status).toBe(200);
    expect(await wake).toBe("wake");
    socket.close(1000);

    // Another device of the same account has its own place, so neither overwrites the other.
    const tablet = { ...visible, device: bytes(16), service: await pair() };
    await db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, ?, 0, ?)")
      .bind(hex(tablet.device), hex(tablet.account), await pub(tablet.service), bytes(32), bytes(32), hex(hash("sha256", bytes(32))), now).run();
    const tabletToken = await login(tablet);
    expect((await authorized(tablet, tabletToken, "introductions/put", introBody(hidden.account, bytes(16)))).status).toBe(200);
    expect(await decode(await authorized(hidden, bt, "introductions/list", encodeCbor(new Map())))).toHaveLength(2);

    const carol = await seed("carol_paging", 0);
    const ct = await login(carol);
    // An account keeps a bounded number of unused invite codes.
    const invites = [];
    for (let i = 0; i < 21; i++) invites.push((await authorized(carol, ct, "invites/create", fields(7, 1))).status);
    expect(invites.slice(0, 20)).toEqual(new Array(20).fill(200));
    expect(invites[20]).toBe(429);
    const statuses = [];
    for (let i = 0; i < 21; i++) {
      const recipient = await seed("cap_target_" + i, 0);
      statuses.push((await authorized(carol, ct, "introductions/put", introBody(recipient.account, bytes(16)))).status);
    }
    expect(statuses.slice(0, 20)).toEqual(new Array(20).fill(200));
    expect(statuses[20]).toBe(429);
    // Answering someone who wrote first is not a new conversation, so it still works at the limit.
    expect((await authorized(visible, at, "introductions/put", introBody(carol.account, bytes(16)))).status).toBe(200);
    expect((await authorized(carol, ct, "introductions/put", introBody(visible.account, bytes(16)))).status).toBe(200);
  } finally {
    await worker.dispose();
    rmSync(storage, { recursive: true, force: true });
  }
}, 60000);
