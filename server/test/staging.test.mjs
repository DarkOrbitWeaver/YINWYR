import { test, expect } from "vitest";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";
import { readFileSync, mkdirSync, mkdtempSync, rmSync } from "node:fs";
import { resolve } from "node:path";
import { randomBytes, createHash } from "node:crypto";
import { encodeCbor, decodeCbor, decodeCborIntMap } from "../src/cbor.ts";

const bytes = n => new Uint8Array(randomBytes(n));
const hash = (algorithm, value) => new Uint8Array(createHash(algorithm).update(value).digest());
const hex = value => Buffer.from(value).toString("hex");
const fields = (...values) => encodeCbor(new Map(values.map((value, index) => [index + 1, value])));
const pair = () => crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
const pub = async key => new Uint8Array(await crypto.subtle.exportKey("raw", key.publicKey));
const sign = async (key, data) => new Uint8Array(await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, key.privateKey, data));
const encoder = new TextEncoder();

test("isolated staging Worker runs real D1 and SQLite mailboxes with authenticated pull and retry", async () => {
  const key = hex(bytes(32));
  const rp = "yinwyr.test";
  const dailyBudget = 45_000;
  const bundle = await build({
    stdin: {
      contents: `
        export { default, InboxMailbox, IntroductionMailbox, HistoryArchive } from "./src/staging.ts";
        import { InboxMailbox } from "./src/inbox.ts";
        import { AttachmentStore } from "./src/attachments.ts";
        export class TestInboxMailbox extends InboxMailbox {
          async fetch(request) {
            const pathname = new URL(request.url).pathname;
            if (pathname === "/seed-ordinary-bytes" || pathname === "/seed-ordinary-count") {
              const sql = this.ctx.storage.sql;
              const meta = sql.exec("SELECT next_sequence, bytes_stored FROM mailbox_meta WHERE id=1").one();
              let seq = meta.next_sequence, bytes = meta.bytes_stored;
              const now = Math.floor(Date.now() / 1000);
              const size = pathname === "/seed-ordinary-bytes" ? 32768 : 1;
              const count = pathname === "/seed-ordinary-bytes" ? 230 : 920;
              this.ctx.storage.transactionSync(() => {
                for (let i = 0; i < count; i++) {
                  const id = (0x100000 + i).toString(16).padStart(32, "0");
                  sql.exec("INSERT INTO inbox_items(sequence, delivery_id, digest, ciphertext, is_control, expires_at) VALUES(?,?,?,?,?,?)",
                    seq++, id, new Uint8Array(48), new Uint8Array(size), 0, now + 3600);
                  bytes += size;
                }
                sql.exec("UPDATE mailbox_meta SET next_sequence=?, bytes_stored=? WHERE id=1", seq, bytes);
              });
              return new Response("seeded");
            }
            return super.fetch(request);
          }
        }
        export class TestAttachmentStore extends AttachmentStore {
          async fetch(request) {
            const pathname = new URL(request.url).pathname;
            if (pathname === "/expire-test") {
              this.ctx.storage.sql.exec("UPDATE attachments SET expires_at=0");
              await this.alarm();
              return new Response("expired");
            }
            if (pathname === "/seed-tombstones" || pathname === "/seed-active" || pathname === "/seed-global-full") {
              const sql = this.ctx.storage.sql;
              const now = Math.floor(Date.now() / 1000);
              const seed = (prefix, count, account, state, byteCount) => {
                const expiry = now + (state === 2 ? 3600 : 7 * 24 * 3600);
                for (let i = 0; i < count; i++) {
                  sql.exec("INSERT INTO attachments VALUES(?,?,?,?,?,?,?)",
                    prefix + i.toString(16).padStart(31, "0"), account, "e".repeat(32),
                    new Uint8Array([1]), byteCount, state, expiry);
                }
              };
              this.ctx.storage.transactionSync(() => {
                sql.exec("DELETE FROM attachment_chunks");
                sql.exec("DELETE FROM attachments");
                sql.exec("DELETE FROM attachment_operations");
                if (pathname === "/seed-tombstones") seed("c", 256, "f".repeat(64), 2, 0);
                else if (pathname === "/seed-active") seed("a", 64, "a".repeat(64), 1, 17);
                else seed("b", 256, "d".repeat(64), 1, 17);
              });
              return new Response("seeded");
            }
            return super.fetch(request);
          }
        }
      `,
      resolveDir: resolve("."), sourcefile: "staging-fixture.ts",
    },
    bundle: true, format: "esm", write: false, external: ["cloudflare:workers"],
  });
  mkdirSync(resolve("../artifacts"), { recursive: true });
  const storage = mkdtempSync(resolve("../artifacts/yw-d1-"));
  const options = await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0, workers: [{
      name: "yw-stage", modules: true, script: bundle.outputFiles[0].text,
      compatibilityDate: "2026-12-01",
      bindings: { YINWYR_STAGING_ACCESS_KEY: key, YINWYR_MAX_DAILY_REQUESTS: String(dailyBudget), YINWYR_ENABLE_HISTORY: "false", YINWYR_ENABLE_CONTROL: "true", YINWYR_ENABLE_GROUP_ORDERING: "true", YINWYR_ENABLE_OWNER_RELAY: "true", YINWYR_ENABLE_ATTACHMENTS: "true" },
      d1Databases: { YINWYR_ACCOUNTS: "yw-stage-db" },
      durableObjects: {
        YINWYR_INBOX: { className: "TestInboxMailbox", useSQLite: true, unsafeUniqueKey: "yw-inbox" },
        YINWYR_HISTORY: { className: "HistoryArchive", useSQLite: true, unsafeUniqueKey: "yw-hist" },
        YINWYR_INTRODUCTIONS: { className: "IntroductionMailbox", useSQLite: true, unsafeUniqueKey: "yw-intro" },
        YINWYR_MEDIA: { className: "TestAttachmentStore", useSQLite: true, unsafeUniqueKey: "yw-media" }
      }
    }]
  });
  const worker = new Miniflare({ ...options, resourcePersistencePath: storage });
  const url = route => "https://" + rp + "/v1/" + route;
  const post = (route, body, headers = {}, secret = key) => worker.dispatchFetch(url(route), {
    method: "POST", body, headers: { "Content-Type": "application/cbor", "X-Yinwyr-Staging": secret, ...headers }
  });
  const decode = async response => decodeCbor(new Uint8Array(await response.arrayBuffer()));
  try {
    const db = await worker.getD1Database("YINWYR_ACCOUNTS", "yw-stage");
    for (const file of ["0001_accounts.sql", "0002_credentials.sql", "0003_pop_nonces.sql", "0004_enrollment.sql","0005_link_credentials.sql","0006_mailbox_capabilities.sql","0007_group_order.sql","0008_sibling_capabilities.sql","0009_session_expiry_index.sql","0010_password_auth.sql", "0011_calls.sql", "0012_call_track_sessions.sql", "0013_rate_limits_retention.sql", "0014_package_claim_limits.sql", "0015_route_rate_limits.sql", "0016_discovery_invites_introductions.sql"]) {
      const sql = readFileSync(new URL("../migrations/" + file, import.meta.url), "utf8").replace(/^--.*$/gm, "");
      for (const statement of sql.split(";").map(s => s.trim()).filter(Boolean)) await db.prepare(statement).run();
    }
    const orderSlot=bytes(32), orderCap=bytes(32), parent=bytes(48), left=bytes(256), right=bytes(256);
    const proposal=(payload)=>fields(orderSlot,orderCap,parent,bytes(16),hash("sha384",payload),payload);
    // Ordering slots now require a signed-in session; anonymous access is 401.
    expect((await post("groups/read",fields(orderSlot,orderCap,parent))).status).toBe(401);
    expect((await post("groups/advance",fields(orderSlot,orderCap,parent,bytes(16),bytes(48),left))).status).toBe(401);
    // Every anonymous ordering attempt is refused before storage is touched.
    const candidates=await Promise.all([post("groups/advance",proposal(left)),post("groups/advance",proposal(right))]);
    expect(candidates.map(r=>r.status)).toEqual([401,401]);
    const anonymous=bodies=>post("groups/" + bodies[0], fields(...bodies.slice(1)));
    expect((await anonymous(["read",orderSlot,bytes(32),parent])).status).toBe(401);
    expect((await anonymous(["read",orderSlot,orderCap,bytes(48)])).status).toBe(401);
    await db.prepare("UPDATE group_order_slots SET expires_at=0 WHERE slot_id=?").bind(hex(orderSlot)).run();
    expect((await post("groups/read",fields(orderSlot,orderCap,parent))).status).toBe(401);
    expect((await post("groups/advance",proposal(left))).status).toBe(401);
    const now = Math.floor(Date.now() / 1000);
    const seed = async (handle, salt = bytes(16)) => {
      const account = bytes(32), device = bytes(16), cap = bytes(32), secret = bytes(32);
      const service = await pair();
      const verifier = hash("sha256", encodeCbor(["yinwyr-password-v1", salt, 600000, secret]));
      await db.batch([
        db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?, 0)").bind(hex(account), handle, bytes(32), bytes(32), now),
        db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, ?, 0, ?)").bind(hex(device), hex(account), await pub(service), bytes(32), bytes(32), hex(hash("sha256", cap)), now),
        db.prepare("INSERT INTO password_credentials VALUES (?, ?, 600000, ?, ?)").bind(hex(account), salt, verifier, now)
      ]);
      return { account, device, cap, service, secret, salt };
    };
    const a = await seed("fixture_alice"), b = await seed("fixture_bob");
    const login = async person => {
      const start = await post("auth/start", fields("login", person.account));
      expect(start.status).toBe(200);
      const challenge = await decode(start);
      const transcript = encodeCbor(["yinwyr-password-login-v1", challenge.get(2), person.account, person.device, challenge.get(1)]);
      const body = encodeCbor(new Map([[1, challenge.get(1)], [2, person.account], [3, person.device],
        [4, person.secret], [5, await sign(person.service, transcript)]]));
      const finish = await post("auth/finish", body);
      expect(finish.status).toBe(200);
      const session = await decode(finish);
      expect((await post("auth/finish", body)).status).toBe(401);
      return session.get(1);
    };
    const authHeaders = async (person, token, route, body, method = "POST") => {
      const time = Math.floor(Date.now() / 1000), nonce = hex(bytes(16));
      const proof = encoder.encode(["YINWYR-POP-V1", method, "/v1/" + route, time, nonce, hex(hash("sha256", body)), hex(hash("sha256", Buffer.from(token, "hex")))].join("\n"));
      const sig = Buffer.from(await sign(person.service, proof)).toString("base64url");
      return { Authorization: "Bearer " + token, "X-Yinwyr-Proof": [time, nonce, sig].join(".") };
    };
    const authorized = async (person, token, route, body) => post(route, body, await authHeaders(person, token, route, body));

    expect((await worker.dispatchFetch(url("health"))).status).toBe(404);
    expect((await worker.dispatchFetch(url("health"), { headers: { "X-Yinwyr-Staging": hex(bytes(32)) } })).status).toBe(404);
    expect((await worker.dispatchFetch(url("health"), { headers: { "X-Yinwyr-Staging": key } })).status).toBe(200);
    expect((await post("accounts", fields(bytes(32)))).status).toBe(503);
    expect((await post("auth/start", fields("register", a.account))).status).toBe(503);

    const at = await login(a), bt = await login(b);
    // Signed in, the first proposal wins the slot and everyone reads the same winner.
    expect((await authorized(a, at, "groups/read", fields(bytes(32), orderCap, parent))).status).toBe(404);
    const advanced = await authorized(a, at, "groups/advance", proposal(left));
    expect(advanced.status).toBe(200);
    expect(await advanced.arrayBuffer()).toEqual(await (await authorized(b, bt, "groups/advance", proposal(right))).arrayBuffer());
    expect((await decode(await authorized(b, bt, "groups/read", fields(orderSlot, orderCap, parent)))).get(5)).toEqual(left);
    const join = (a, b) => new Uint8Array([...a, ...b]);
    const check = fields(join(bytes(32), orderSlot), join(bytes(32), orderCap), join(bytes(48), parent));
    expect((await post("groups/check", check)).status).toBe(401);
    const summary = await decode(await authorized(b, bt, "groups/check", check));
    expect(summary.get(1)).toEqual(hash("sha256", check));
    expect(summary.get(2)).toEqual(new Uint8Array([0, 1]));
    const fullBatch = fields(join(bytes(31 * 32), orderSlot), join(bytes(31 * 32), orderCap), join(bytes(31 * 48), parent));
    const fullSummary = await decode(await authorized(b, bt, "groups/check", fullBatch));
    expect(fullSummary.get(2)).toEqual(new Uint8Array(32).fill(1, 31));
    const duplicate = fields(join(orderSlot, orderSlot), join(orderCap, orderCap), join(parent, parent));
    expect((await authorized(b, bt, "groups/check", duplicate)).status).toBe(400);
    expect((await authorized(b, bt, "groups/check", fields(orderSlot, orderCap, bytes(48)))).status).toBe(403);
    expect((await authorized(b, bt, "groups/check", fields(orderSlot, bytes(32), parent))).status).toBe(403);
    expect((await authorized(b, bt, "groups/check", fields(bytes(33 * 32), bytes(33 * 32), bytes(33 * 48)))).status).toBe(400);
    const mediaId = bytes(16), first = bytes(256 * 1024 + 16), last = bytes(216);
    const mediaSpec = fields(mediaId, 256 * 1024 + 200, [hash("sha384", first), hash("sha384", last)]);
    const media = (person, token, action, body) => authorized(person, token, "attachments/" + action, body);
    expect((await post("attachments/reserve", mediaSpec)).status).toBe(401);
    expect((await media(a, at, "reserve", mediaSpec)).status).toBe(200);
    expect((await media(a, at, "reserve", mediaSpec)).status).toBe(200);
    expect((await media(b, bt, "reserve", mediaSpec)).status).toBe(409);
    expect((await media(b, bt, "put", fields(mediaId, 0, first))).status).toBe(403);
    expect((await media(a, at, "complete", fields(mediaId))).status).toBe(409);
    expect((await media(b, bt, "read", fields(mediaId, 0))).status).toBe(404);
    expect((await media(a, at, "put", fields(mediaId, 0, last))).status).toBe(400);
    expect((await media(a, at, "put", fields(mediaId, 1, last))).status).toBe(200);
    expect((await media(a, at, "put", fields(mediaId, 0, first))).status).toBe(200);
    expect((await media(a, at, "put", fields(mediaId, 0, first))).status).toBe(200);
    expect((await media(a, at, "complete", fields(mediaId))).status).toBe(200);
    expect((await media(a, at, "complete", fields(mediaId))).status).toBe(200);
    expect(new Uint8Array(await (await media(b, bt, "read", fields(mediaId, 0))).arrayBuffer())).toEqual(first);
    expect(new Uint8Array(await (await media(b, bt, "read", fields(mediaId, 1))).arrayBuffer())).toEqual(last);
    expect((await media(a, at, "cancel", fields(mediaId))).status).toBe(409);
    const largeSpec = id => fields(id, 8 * 1024 * 1024, Array.from({ length: 32 }, () => bytes(48)));
    const pendingId = bytes(16), pending = largeSpec(pendingId);
    expect((await media(a, at, "reserve", pending)).status).toBe(200);
    expect((await media(a, at, "reserve", largeSpec(bytes(16)))).status).toBe(507);
    expect((await media(b, bt, "cancel", fields(pendingId))).status).toBe(403);
    expect((await media(a, at, "cancel", fields(pendingId))).status).toBe(200);
    expect((await media(a, at, "cancel", fields(pendingId))).status).toBe(200);
    expect((await media(a, at, "reserve", pending)).status).toBe(409);
    expect((await media(a, at, "reserve", largeSpec(bytes(16)))).status).toBe(200);
    const smallId = bytes(16), small = bytes(32);
    expect((await media(b, bt, "reserve", fields(smallId, 16, [hash("sha384", small)]))).status).toBe(200);
    expect((await media(b, bt, "put", fields(smallId, 0, small))).status).toBe(200);
    expect((await media(b, bt, "complete", fields(smallId))).status).toBe(200);
    // Only the uploader can delete a finished object; a repeat is accepted and the ID stays closed.
    expect((await media(a, at, "delete", fields(smallId))).status).toBe(403);
    expect((await media(b, bt, "delete", fields(smallId))).status).toBe(200);
    expect((await media(b, bt, "delete", fields(smallId))).status).toBe(200);
    expect((await media(b, bt, "read", fields(smallId, 0))).status).toBe(404);
    const id = bytes(16), ciphertext = bytes(1024), digest = hash("sha384", ciphertext);
    const slot=bytes(16), cap=bytes(32), capHash=hash("sha256",cap);
    const update=(generation,hash,active)=>authorized(b,bt,"inbox/capability",fields(slot,generation,hash,active));
    expect((await update(2,capHash,true)).status).toBe(409);
    expect((await update(1,capHash,true)).status).toBe(200);
    expect((await update(1,capHash,true)).status).toBe(200);
    expect((await update(1,hash("sha256",bytes(32)),true)).status).toBe(409);
    const put = (cap, delivery, ct, dig) => post("inbox/put", fields(b.device, cap, delivery, ct, dig, now + 600));
    expect((await put(bytes(32), id, ciphertext, digest)).status).toBe(403);
    expect((await put(b.cap, id, ciphertext, digest)).status).toBe(403);
    expect((await put(cap, bytes(17), ciphertext, digest)).status).toBe(400);
    expect((await put(cap, id, ciphertext, bytes(48))).status).toBe(400);
    const socketHeaders = await authHeaders(b, bt, "socket", new Uint8Array(), "GET");
    const deniedSocket = await worker.dispatchFetch(url("socket"), {
      headers: { Upgrade: "websocket", "X-Yinwyr-Staging": key }
    });
    expect(deniedSocket.status).toBe(401);
    const upgrade = await worker.dispatchFetch(url("socket"), {
      headers: { Upgrade: "websocket", "X-Yinwyr-Staging": key, ...socketHeaders }
    });
    expect(upgrade.status).toBe(101);
    const socket = upgrade.webSocket;
    expect(socket).toBeTruthy();
    socket.accept();
    const wake = new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error("No mailbox wake received")), 3000);
      socket.addEventListener("message", event => {
        clearTimeout(timer);
        resolve(event.data);
      }, { once: true });
    });
    try {
      expect((await put(cap, id, ciphertext, digest)).status).toBe(200);
      expect(await wake).toBe("wake");
    } finally {
      socket.close(1000);
    }
    expect((await put(cap, id, ciphertext, digest)).status).toBe(200);
    const changed = bytes(1024);
    expect((await put(cap, id, changed, hash("sha384", changed))).status).toBe(409);

    const pull = fields(b.device, 0, 32);
    expect((await post("inbox/pull", pull)).status).toBe(401);
    // Claimed device IDs must never choose another device's mailbox.
    expect(await decode(await authorized(a, at, "inbox/pull", pull))).toEqual([]);
    const headers = await authHeaders(b, bt, "inbox/pull", pull);
    const received = await post("inbox/pull", pull, headers);
    expect(received.status).toBe(200);
    expect((await decode(received)).map(row => row.get(1))).toEqual([id]);
    expect((await post("inbox/pull", pull, headers)).status).toBe(401);
    expect((await decode(await authorized(b, bt, "inbox/pull", pull))).length).toBe(1);
    expect((await authorized(b, bt, "inbox/ack", fields(b.device, [id, bytes(17)]))).status).toBe(400);
    expect((await decode(await authorized(b, bt, "inbox/pull", pull))).length).toBe(1);
    expect((await decode(await authorized(a, at, "inbox/ack", fields(b.device, [id])))).get(1)).toBe(0);
    expect((await decode(await authorized(b, bt, "inbox/ack", fields(b.device, [id])))).get(1)).toBe(1);
    expect((await put(cap, id, ciphertext, digest)).status).toBe(200);
    expect(await decode(await authorized(b, bt, "inbox/pull", pull))).toEqual([]);

    for (let i = 0; i < 16; i++) {
      const ct = bytes(32768);
      expect((await put(cap, bytes(16), ct, hash("sha384", ct))).status).toBe(200);
    }
    const page = new Uint8Array(await (await authorized(b, bt, "inbox/pull", pull)).arrayBuffer());
    expect(page.length).toBeLessThanOrEqual(524288);
    expect(decodeCbor(page).length).toBe(15);
    const rotated=bytes(32), rotatedHash=hash("sha256",rotated);
    expect((await update(2,rotatedHash,true)).status).toBe(200);
    expect((await update(1,capHash,true)).status).toBe(409);
    expect((await put(cap,bytes(16),ciphertext,digest)).status).toBe(403);
    expect((await put(rotated,bytes(16),ciphertext,digest)).status).toBe(200);
    expect((await update(3,rotatedHash,false)).status).toBe(200);
    expect((await update(3,rotatedHash,false)).status).toBe(200);
    expect((await put(rotated,bytes(16),ciphertext,digest)).status).toBe(403);
    const sibling=bytes(16), siblingService=await pair();
    await db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, ?, 0, ?)").bind(hex(sibling),hex(b.account),
      await pub(siblingService),bytes(32),bytes(32),hex(hash("sha256",bytes(32))),now).run();
    const siblingPerson={...b,device:sibling,service:siblingService};
    const siblingToken=await login(siblingPerson);
    const siblingSlot=bytes(16),siblingCap=bytes(32),siblingHash=hash("sha256",siblingCap);
    const siblingUpdate=(source,generation=1)=>authorized(b,bt,"inbox/capability",fields(siblingSlot,generation,siblingHash,true,source));
    expect((await siblingUpdate(a.device)).status).toBe(409);
    expect((await siblingUpdate(b.device)).status).toBe(400);
    expect((await siblingUpdate(sibling)).status).toBe(200);
    expect((await siblingUpdate(sibling)).status).toBe(200);
    expect((await authorized(b,bt,"inbox/capability",fields(siblingSlot,1,siblingHash,true))).status).toBe(409);
    const siblingBody=fields(b.device,siblingCap,bytes(16),ciphertext,digest,now+600);
    expect((await post("inbox/put",siblingBody)).status).toBe(403);
    expect((await post("inbox/sibling-put",siblingBody)).status).toBe(401);
    expect((await authorized(a,at,"inbox/sibling-put",siblingBody)).status).toBe(403);
    expect((await authorized(siblingPerson,siblingToken,"inbox/sibling-put",siblingBody)).status).toBe(200);
    const ownerId=bytes(16),ownerBody=fields(b.device,ownerId,ciphertext,digest,now+600);
    expect((await post("owner/put",ownerBody)).status).toBe(401);
    expect((await authorized(a,at,"owner/put",ownerBody)).status).toBe(403);
    expect((await authorized(siblingPerson,siblingToken,"owner/put",ownerBody)).status).toBe(200);
    expect((await authorized(siblingPerson,siblingToken,"owner/put",ownerBody)).status).toBe(200);
    expect(await decode(await authorized(a,at,"owner/pull",pull))).toEqual([]);
    expect((await decode(await authorized(b,bt,"owner/pull",pull))).map(row=>row.get(1))).toEqual([ownerId]);
    expect((await decode(await authorized(b,bt,"owner/ack",fields(b.device,[ownerId])))).get(1)).toBe(1);
    await db.prepare("UPDATE devices SET is_revoked=1 WHERE device_id=?").bind(hex(sibling)).run();
    expect((await authorized(siblingPerson,siblingToken,"inbox/sibling-put",siblingBody)).status).toBe(403);
    expect((await authorized(siblingPerson,siblingToken,"owner/put",ownerBody)).status).toBe(403);
    expect((await put(siblingCap,bytes(16),ciphertext,digest)).status).toBe(403);
    expect((await siblingUpdate(sibling)).status).toBe(409);
    await db.prepare("UPDATE devices SET is_revoked=1 WHERE device_id=?").bind(hex(b.device)).run();
    expect((await media(b, bt, "read", fields(mediaId, 0))).status).toBe(403);
    const mediaNamespace = await worker.getDurableObjectNamespace("YINWYR_MEDIA", "yw-stage");
    const mediaStore = mediaNamespace.get(mediaNamespace.idFromName("bounded-pilot-v1"));
    expect((await mediaStore.fetch("https://test/expire-test")).status).toBe(200);
    expect((await media(a, at, "read", fields(mediaId, 0))).status).toBe(404);

    const quotaStore = id => mediaNamespace.get(mediaNamespace.idFromName(id));
    const quotaHeaders = (account, device) => ({
      "X-Account": hex(account), "X-Device": hex(device), "Content-Type": "application/cbor"
    });
    const quotaReserve = (store, account, device, id = bytes(16)) => store.fetch("https://test/reserve", {
      method: "POST", headers: quotaHeaders(account, device), body: fields(id, 16, [new Uint8Array(48)])
    });
    const accountA = new Uint8Array(32).fill(0xaa), accountB = bytes(32), deviceA = bytes(16);
    const pendingStore = quotaStore("quota-pending");
    const pendingIds = Array.from({ length: 6 }, () => bytes(16));
    for (const pendingId of pendingIds)
      expect((await quotaReserve(pendingStore, accountA, deviceA, pendingId)).status).toBe(200);
    expect((await quotaReserve(pendingStore, accountA, deviceA)).status).toBe(507);
    expect((await quotaReserve(pendingStore, accountA, deviceA, pendingIds[0])).status).toBe(200);
    expect((await pendingStore.fetch("https://test/cancel", {
      method: "POST", headers: quotaHeaders(accountA, deviceA), body: fields(pendingIds[0])
    })).status).toBe(200);
    expect((await quotaReserve(pendingStore, accountA, deviceA, pendingIds[0])).status).toBe(409);
    expect((await quotaReserve(pendingStore, accountA, deviceA)).status).toBe(200);

    const tombstoneStore = quotaStore("quota-tombstones");
    expect((await quotaReserve(tombstoneStore, accountA, deviceA)).status).toBe(200);
    expect((await tombstoneStore.fetch("https://test/seed-tombstones")).status).toBe(200);
    expect((await quotaReserve(tombstoneStore, accountB, deviceA)).status).toBe(200);
    const seededTombstoneId = new Uint8Array(Buffer.from("c" + "0".repeat(31), "hex"));
    expect((await quotaReserve(tombstoneStore, accountB, deviceA, seededTombstoneId)).status).toBe(409);

    const fairStore = quotaStore("quota-fair");
    expect((await quotaReserve(fairStore, accountA, deviceA)).status).toBe(200);
    expect((await fairStore.fetch("https://test/seed-active")).status).toBe(200);
    expect((await quotaReserve(fairStore, accountA, deviceA)).status).toBe(507);
    expect((await quotaReserve(fairStore, accountB, deviceA)).status).toBe(200);

    const fullStore = quotaStore("quota-global-full");
    expect((await quotaReserve(fullStore, accountA, deviceA)).status).toBe(200);
    expect((await fullStore.fetch("https://test/seed-global-full")).status).toBe(200);
    expect((await quotaReserve(fullStore, accountB, deviceA)).status).toBe(507);
    expect((await authorized(b, bt, "inbox/pull", pull)).status).toBe(403);
    expect((await put(cap, bytes(16), ciphertext, digest)).status).toBe(404);
    const inboxNamespace = await worker.getDurableObjectNamespace("YINWYR_INBOX", "yw-stage");
    const inboxHeaders = (cap, priority) => ({
      "Content-Type": "application/cbor", "X-Write-Cap-Hash": hex(hash("sha256", cap)),
      ...(priority ? { "X-Yinwyr-Priority": priority } : {})
    });
    const inboxPutBody = (cap, destination, ciphertext, labelled = false) => {
      const digest = hash("sha384", ciphertext);
      return labelled
        ? fields(destination, cap, bytes(16), ciphertext, digest, now + 600, true)
        : fields(destination, cap, bytes(16), ciphertext, digest, now + 600);
    };
    const directInboxPut = (store, cap, ciphertext, priority = null, labelled = false) => store.fetch("https://test/put", {
      method: "POST", headers: inboxHeaders(cap, priority), body: inboxPutBody(cap, bytes(16), ciphertext, labelled)
    });
    const ordinaryCap = bytes(32);
    const seededId = i => new Uint8Array(Buffer.from((0x100000 + i).toString(16).padStart(32, "0"), "hex"));
    const ackInbox = (store, ids) => store.fetch("https://test/ack", {
      method: "POST", headers: { "Content-Type": "application/cbor" },
      body: encodeCbor(new Map([[2, ids]]))
    });
    const countInbox = inboxNamespace.get(inboxNamespace.idFromName("inbox-count-reserve"));
    expect((await directInboxPut(countInbox, ordinaryCap, bytes(16))).status).toBe(200);
    expect((await countInbox.fetch("https://test/seed-ordinary-count")).status).toBe(200);
    const countFull = await directInboxPut(countInbox, ordinaryCap, bytes(16));
    expect(countFull.status).toBe(503);
    expect((await countFull.json()).error).toBe("mailbox_full");
    const untrustedCount = await directInboxPut(countInbox, ordinaryCap, bytes(16), null, true);
    expect(untrustedCount.status).toBe(503);
    expect((await directInboxPut(countInbox, ordinaryCap, bytes(16), "control")).status).toBe(200);
    // Slow acknowledgements free ordinary slots without touching the control item.
    expect((await ackInbox(countInbox, [seededId(0), seededId(1)])).status).toBe(200);
    expect((await directInboxPut(countInbox, ordinaryCap, bytes(16))).status).toBe(200);
    expect((await directInboxPut(countInbox, ordinaryCap, bytes(16))).status).toBe(503);
    for (let i = 0; i < 103; i++)
      expect((await directInboxPut(countInbox, ordinaryCap, bytes(16), "control")).status).toBe(200);
    const concurrentFull = await Promise.all([
      directInboxPut(countInbox, ordinaryCap, bytes(16), "control"),
      directInboxPut(countInbox, ordinaryCap, bytes(16), "control")
    ]);
    expect(concurrentFull.map(response => response.status)).toEqual([503, 503]);
    for (const response of concurrentFull) expect((await response.json()).error).toBe("mailbox_full");

    const byteInbox = inboxNamespace.get(inboxNamespace.idFromName("inbox-byte-reserve"));
    expect((await directInboxPut(byteInbox, ordinaryCap, bytes(16))).status).toBe(200);
    expect((await byteInbox.fetch("https://test/seed-ordinary-bytes")).status).toBe(200);
    const byteFull = await directInboxPut(byteInbox, ordinaryCap, bytes(16384), null, true);
    expect(byteFull.status).toBe(503);
    expect((await byteFull.json()).error).toBe("mailbox_bytes_full");
    let controlBytes = 0;
    for (; controlBytes < 30; controlBytes++) {
      const response = await directInboxPut(byteInbox, ordinaryCap, bytes(32768), "control");
      if (response.status === 503) {
        expect((await response.json()).error).toBe("mailbox_bytes_full");
        break;
      }
      expect(response.status).toBe(200);
    }
    expect(controlBytes).toBe(25);

    const charlie = await seed("fixture_charlie");
    const charlieToken = await login(charlie);
    const charlieCap = bytes(32), charlieCapHash = hash("sha256", charlieCap);
    expect((await authorized(charlie, charlieToken, "inbox/capability",
      fields(bytes(16), 1, charlieCapHash, true))).status).toBe(200);
    const spoofedHeaders = { "X-Yinwyr-Priority": "control" };
    expect((await post("inbox/put", inboxPutBody(charlieCap, charlie.device, bytes(16), true), spoofedHeaders)).status).toBe(200);
    const charlieInbox = inboxNamespace.get(inboxNamespace.idFromName(hex(charlie.device)));
    expect((await charlieInbox.fetch("https://test/seed-ordinary-bytes")).status).toBe(200);
    const spoofedPut = await post("inbox/put",
      inboxPutBody(charlieCap, charlie.device, bytes(16384), true), spoofedHeaders);
    expect(spoofedPut.status).toBe(503);
    expect((await spoofedPut.json()).error).toBe("mailbox_bytes_full");

    const charlieSibling = bytes(16), charlieSiblingService = await pair();
    await db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, ?, 0, ?)").bind(hex(charlieSibling),
      hex(charlie.account), await pub(charlieSiblingService), bytes(32), bytes(32), hex(hash("sha256", bytes(32))), now).run();
    const charlieSiblingPerson = { ...charlie, device: charlieSibling, service: charlieSiblingService };
    const charlieSiblingToken = await login(charlieSiblingPerson);
    const charlieSiblingCap = bytes(32), charlieSiblingCapHash = hash("sha256", charlieSiblingCap);
    expect((await authorized(charlieSiblingPerson, charlieSiblingToken, "inbox/capability",
      fields(bytes(16), 1, charlieSiblingCapHash, true, charlie.device))).status).toBe(200);
    const charlieSiblingInbox = inboxNamespace.get(inboxNamespace.idFromName(hex(charlieSibling)));
    expect((await directInboxPut(charlieSiblingInbox, charlieSiblingCap, bytes(16))).status).toBe(200);
    expect((await charlieSiblingInbox.fetch("https://test/seed-ordinary-bytes")).status).toBe(200);
    const siblingPayload = bytes(16384);
    expect((await authorized(charlie, charlieToken, "inbox/sibling-put",
      fields(charlieSibling, charlieSiblingCap, bytes(16), siblingPayload,
        hash("sha384", siblingPayload), now + 600))).status).toBe(200);

    const day=new Date().toISOString().slice(0,10);
    const quotaUsed = async () => (await db.prepare("SELECT request_count FROM daily_quotas WHERE day_utc=?").bind(day).first()).request_count;
    const ordinaryCeiling = Math.floor(dailyBudget * 0.95);
    await db.prepare("UPDATE daily_quotas SET request_count=? WHERE day_utc=?").bind(ordinaryCeiling - 2, day).run();
    // Rejected anonymous requests (revoked destination) never reach the shared budget.
    const rejected=await Promise.all(Array.from({length:12},()=>post("inbox/put",fields(b.device,cap,bytes(16),ciphertext,digest,now+600))));
    expect(rejected.every(r=>r.status===404)).toBe(true);
    expect(await quotaUsed()).toBe(ordinaryCeiling - 2);
    // Twelve concurrent authorized pulls still admit exactly the two slots left under the ceiling.
    const race=await Promise.all(Array.from({length:12},()=>authorized(a, at, "inbox/pull", pull)));
    expect(race.filter(r=>r.status===200)).toHaveLength(2);
    expect(race.filter(r=>r.status===503)).toHaveLength(10);
    expect(await quotaUsed()).toBe(ordinaryCeiling);
    const controlBody = fields(bytes(32), bytes(48), bytes(32));
    // A failed critical request proves nothing: it spends the failed-critical row
    // and leaves the shared budget and the sign-in row for their own work.
    const failedRow = async () => (await db.prepare("SELECT request_count FROM daily_quotas WHERE day_utc=?")
      .bind(day + ":failed_critical").first())?.request_count ?? 0;
    const failedBefore = await failedRow();
    expect((await post("control", controlBody)).status).toBe(401);
    expect((await post("control", controlBody)).status).toBe(401);
    expect(await failedRow()).toBe(failedBefore + 2);
    expect(await quotaUsed()).toBe(ordinaryCeiling);
    expect((await post("inbox/put", fields(b.device, cap, bytes(16), ciphertext, digest, now + 600))).status).toBe(404);
    expect((await authorized(charlie, charlieToken, "control", controlBody)).status).toBe(403);
    expect(await quotaUsed()).toBe(ordinaryCeiling + 1);
    await db.prepare("UPDATE daily_quotas SET request_count=? WHERE day_utc=?").bind(dailyBudget - 1, day).run();
    const controlRace = await Promise.all([
      authorized(charlie, charlieToken, "control", controlBody),
      authorized(charlie, charlieToken, "control", controlBody)
    ]);
    expect(controlRace.map(response => response.status).sort()).toEqual([403, 503]);
    expect(await quotaUsed()).toBe(dailyBudget);
    expect((await authorized(charlie, charlieToken, "control", controlBody)).status).toBe(503);
    expect((await post("control", controlBody)).status).toBe(401);
    expect(await quotaUsed()).toBe(dailyBudget);
    // Unauthenticated endpoints have their own small row (20% of the configured budget).
    const unauthRow = day + ":unauthenticated";
    const unauthUsed = Math.floor(dailyBudget * 0.2) - 1;
    await db.prepare("INSERT INTO daily_quotas(day_utc,request_count,write_count) VALUES(?,?,?) ON CONFLICT(day_utc) DO UPDATE SET request_count=excluded.request_count")
      .bind(unauthRow, unauthUsed, unauthUsed).run();
    expect((await post("auth/start", fields("login", b.account))).status).toBe(200);
    expect((await post("auth/start", fields("login", b.account))).status).toBe(503);
    expect(await quotaUsed()).toBe(dailyBudget);
  } finally {
    await worker.dispose();
    rmSync(storage, { recursive: true, force: true });
  }
}, 120000);
