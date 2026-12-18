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
  const bundle = await build({
    stdin: {
      contents: `
        export { default, InboxMailbox, HistoryArchive } from "./src/staging.ts";
        import { AttachmentStore } from "./src/attachments.ts";
        export class TestAttachmentStore extends AttachmentStore {
          async fetch(request) {
            if (new URL(request.url).pathname === "/expire-test") {
              this.ctx.storage.sql.exec("UPDATE attachments SET expires_at=0");
              await this.alarm();
              return new Response("expired");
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
      bindings: { YINWYR_STAGING_ACCESS_KEY: key, YINWYR_RP_ID: rp, YINWYR_MAX_DAILY_REQUESTS: "1000", YINWYR_ENABLE_HISTORY: "false", YINWYR_ENABLE_GROUP_ORDERING: "true", YINWYR_ENABLE_OWNER_RELAY: "true", YINWYR_ENABLE_ATTACHMENTS: "true" },
      d1Databases: { YINWYR_ACCOUNTS: "yw-stage-db" },
      durableObjects: {
        YINWYR_INBOX: { className: "InboxMailbox", useSQLite: true, unsafeUniqueKey: "yw-inbox" },
        YINWYR_HISTORY: { className: "HistoryArchive", useSQLite: true, unsafeUniqueKey: "yw-hist" },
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
    for (const file of ["0001_accounts.sql", "0002_credentials.sql", "0003_pop_nonces.sql", "0004_enrollment.sql","0005_link_credentials.sql","0006_mailbox_capabilities.sql","0007_group_order.sql","0008_sibling_capabilities.sql","0009_session_expiry_index.sql"]) {
      const sql = readFileSync(new URL("../migrations/" + file, import.meta.url), "utf8").replace(/^--.*$/gm, "");
      for (const statement of sql.split(";").map(s => s.trim()).filter(Boolean)) await db.prepare(statement).run();
    }
    const orderSlot=bytes(32), orderCap=bytes(32), parent=bytes(48), left=bytes(256), right=bytes(256);
    const proposal=(payload)=>fields(orderSlot,orderCap,parent,bytes(16),hash("sha384",payload),payload);
    expect((await post("groups/read",fields(orderSlot,orderCap,parent))).status).toBe(404);
    expect((await post("groups/advance",fields(orderSlot,orderCap,parent,bytes(16),bytes(48),left))).status).toBe(400);
    const candidates=await Promise.all([post("groups/advance",proposal(left)),post("groups/advance",proposal(right))]);
    expect(candidates.map(r=>r.status)).toEqual([200,200]);
    const winner=await decode(candidates[0]);
    expect(await decode(candidates[1])).toEqual(winner);
    expect(await decode(await post("groups/read",fields(orderSlot,orderCap,parent)))).toEqual(winner);
    expect((await post("groups/read",fields(orderSlot,bytes(32),parent))).status).toBe(403);
    expect((await post("groups/read",fields(orderSlot,orderCap,bytes(48)))).status).toBe(403);
    await db.prepare("UPDATE group_order_slots SET expires_at=0 WHERE slot_id=?").bind(hex(orderSlot)).run();
    expect((await post("groups/read",fields(orderSlot,orderCap,parent))).status).toBe(410);
    expect((await post("groups/advance",proposal(left))).status).toBe(410);
    const now = Math.floor(Date.now() / 1000);
    const seed = async handle => {
      const account = bytes(32), device = bytes(16), credential = bytes(32), cap = bytes(32);
      const passkey = await pair(), service = await pair();
      await db.batch([
        db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?)").bind(hex(account), handle, bytes(32), bytes(32), now),
        db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, ?, 0, ?)").bind(hex(device), hex(account), await pub(service), bytes(32), bytes(32), hex(hash("sha256", cap)), now),
        db.prepare("INSERT INTO passkeys VALUES (?, ?, ?, 0)").bind(hex(hash("sha256", credential)), hex(account), await pub(passkey))
      ]);
      return { account, device, credential, cap, passkey, service };
    };
    const a = await seed("fixture_alice"), b = await seed("fixture_bob");
    const login = async person => {
      const start = await post("auth/start", fields("login", person.account));
      expect(start.status).toBe(200);
      const challenge = await decode(start), nonce = challenge.get(2);
      const clientData = encoder.encode(JSON.stringify({ type: "webauthn.get", origin: "https://" + rp, challenge: Buffer.from(nonce).toString("base64url") }));
      const auth = new Uint8Array(37);
      auth.set(hash("sha256", encoder.encode(rp)));
      auth[32] = 5;
      const signature = await sign(person.passkey, new Uint8Array([...auth, ...hash("sha256", clientData)]));
      const body = encodeCbor(new Map([[1, challenge.get(1)], [2, person.credential], [4, auth], [5, clientData], [6, signature], [7, person.account], [8, person.device], [9, await sign(person.service, nonce)]]));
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
    expect((await authorized(b, bt, "inbox/pull", pull)).status).toBe(403);
    expect((await put(cap, bytes(16), ciphertext, digest)).status).toBe(404);
    const day=new Date().toISOString().slice(0,10);
    await db.prepare("UPDATE daily_quotas SET request_count=948 WHERE day_utc=?").bind(day).run();
    const race=await Promise.all(Array.from({length:12},()=>post("inbox/put",fields(b.device,cap,bytes(16),ciphertext,digest,now+600))));
    expect(race.filter(r=>r.status===404)).toHaveLength(2);
    expect(race.filter(r=>r.status===503)).toHaveLength(10);
    expect((await db.prepare("SELECT request_count FROM daily_quotas WHERE day_utc=?").bind(day).first()).request_count).toBe(950);
  } finally {
    await worker.dispose();
    rmSync(storage, { recursive: true, force: true });
  }
}, 30000);
