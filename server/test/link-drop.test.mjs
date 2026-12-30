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

test("5-minute E2EE link drop supports offer (Steam-Guard) & join (WhatsApp-Web) modes, burns on consume, fails closed on abuse/expiry, and purges on retirement/revocation", async () => {
  const bundle = await build({
    stdin: {
      contents: `export { default, InboxMailbox, IntroductionMailbox, HistoryArchive, AttachmentStore } from "./src/index.ts";`,
      resolveDir: resolve("."), sourcefile: "link-drop-fixture.ts",
    },
    bundle: true, format: "esm", write: false, external: ["cloudflare:workers"],
  });
  mkdirSync(resolve("../artifacts"), { recursive: true });
  const storage = mkdtempSync(resolve("../artifacts/yw-linkdrop-"));
  const options = await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0, workers: [{
      name: "yw-linkdrop", modules: true, script: bundle.outputFiles[0].text,
      compatibilityDate: "2026-12-01", compatibilityFlags: ["webcrypto_modern_algorithms"],
      bindings: {
        YINWYR_MAX_DAILY_REQUESTS: "45000",
        YINWYR_ENABLE_CONTROL: "true",
        YINWYR_ENABLE_LINK: "true",
      },
      d1Databases: { YINWYR_ACCOUNTS: "yw-linkdrop-db" },
      durableObjects: {
        YINWYR_INBOX: { className: "InboxMailbox", useSQLite: true, unsafeUniqueKey: "yw-ld-inbox" },
        YINWYR_INTRODUCTIONS: { className: "IntroductionMailbox", useSQLite: true, unsafeUniqueKey: "yw-ld-intro" },
        YINWYR_HISTORY: { className: "HistoryArchive", useSQLite: true, unsafeUniqueKey: "yw-ld-hist" },
        YINWYR_MEDIA: { className: "AttachmentStore", useSQLite: true, unsafeUniqueKey: "yw-ld-media" },
      },
    }],
  });
  const worker = new Miniflare({ ...options, resourcePersistencePath: storage });
  const url = route => "https://yinwyr.test/v1/" + route;
  const post = (route, body, headers = {}) => worker.dispatchFetch(url(route), {
    method: "POST", body, headers: { "Content-Type": "application/cbor", ...headers },
  });
  const decode = async response => decodeCbor(new Uint8Array(await response.arrayBuffer()));
  const authHeaders = async (deviceKey, token, route, body) => {
    const time = Math.floor(Date.now() / 1000), nonce = hex(bytes(16));
    const proof = encoder.encode(["YINWYR-POP-V1", "POST", "/v1/" + route, time, nonce,
      hex(hash("sha256", body)), hex(hash("sha256", Buffer.from(token, "hex")))].join("\n"));
    const sig = Buffer.from(await sign(deviceKey, proof)).toString("base64url");
    return { Authorization: "Bearer " + token, "X-Yinwyr-Proof": [time, nonce, sig].join(".") };
  };
  const mldsa = () => crypto.subtle.generateKey("ML-DSA-44", true, ["sign", "verify"]);
  const mldsaPub = async key => new Uint8Array(await crypto.subtle.exportKey("raw-public", key.publicKey));
  const header = encodeCbor(new Map([[1, -48], [2, [-65537, -65538]], [-65537, 1001], [-65538, 1]]));
  const coseSeal = async (signingKey, f, account) => {
    const aad = new Uint8Array(49);
    aad.set(encoder.encode("yinwyr-control-v1"));
    aad.set(account, 17);
    const payload = encodeCbor(f);
    const sig = new Uint8Array(await crypto.subtle.sign("ML-DSA-44", signingKey.privateKey, encodeCbor(["Signature1", header, aad, payload])));
    return new Uint8Array([0xd2, ...encodeCbor([header, new Map(), payload, sig])]);
  };

  try {
    const db = await worker.getD1Database("YINWYR_ACCOUNTS", "yw-linkdrop");
    const dir = new URL("../migrations/", import.meta.url);
    for (const file of readdirSync(dir).filter(name => name.endsWith(".sql")).sort()) {
      const sql = readFileSync(new URL(file, dir), "utf8").replace(/^--.*$/gm, "");
      for (const statement of sql.split(";").map(s => s.trim()).filter(Boolean)) await db.prepare(statement).run();
    }

    const now = Math.floor(Date.now() / 1000);
    const account = bytes(32), approvingDevice = bytes(16), linkedDevice = bytes(16);
    const recoveryKey = await mldsa(), adminKey = await mldsa(), mlsKey = await mldsa(), archKey = await mldsa();
    const appService = await pair(), linkedService = await pair();
    const appServicePub = await pub(appService), linkedServicePub = await pub(linkedService);
    const capability = bytes(32);
    const sessionToken = hex(bytes(32)), sessionHash = hex(hash("sha256", Buffer.from(sessionToken, "hex")));
    const linkedToken = hex(bytes(32)), linkedTokenHash = hex(hash("sha256", Buffer.from(linkedToken, "hex")));

    // Seed genesis (approving device) + linked device (in linked_devices) + sessions
    const genesisCose = await coseSeal(recoveryKey, new Map([
      [1, 1], [2, account], [3, 1], [4, 0], [5, new Uint8Array()], [6, 1],
      [7, await mldsaPub(recoveryKey)], [8, await mldsaPub(adminKey)], [9, "linkdrop_user"],
      [10, new Map([[1, approvingDevice], [2, "Phone"], [3, appServicePub], [4, await mldsaPub(mlsKey)], [5, await mldsaPub(archKey)], [6, now]])],
      [14, false], [15, 0], [16, 0], [17, now],
    ]), account);
    const headHex = hex(hash("sha384", genesisCose));

    await db.batch([
      db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, ?, 0, 0, 0, 0, ?, 0)")
        .bind(hex(account), "linkdrop_user", await mldsaPub(recoveryKey), await mldsaPub(adminKey), headHex, now),
      db.prepare("INSERT INTO control_log VALUES (?, 1, 0, ?, ?, ?)")
        .bind(hex(account), headHex, genesisCose, now),
      db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, ?, 0, ?)")
        .bind(hex(approvingDevice), hex(account), appServicePub, await mldsaPub(mlsKey), await mldsaPub(archKey), hex(hash("sha256", capability)), now),
      db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, ?, 0, ?)")
        .bind(hex(linkedDevice), hex(account), linkedServicePub, await mldsaPub(await mldsa()), await mldsaPub(await mldsa()), hex(hash("sha256", bytes(32))), now),
      db.prepare("INSERT INTO linked_devices VALUES (?, ?, ?, ?)")
        .bind(hex(linkedDevice), hex(account), hex(bytes(48)), now),
      db.prepare("INSERT INTO password_credentials VALUES (?, ?, 600000, ?, ?)")
        .bind(hex(account), bytes(16), bytes(32), now),
      db.prepare("INSERT INTO sessions VALUES (?, ?, ?, 'linked', ?)")
        .bind(sessionHash, hex(account), hex(approvingDevice), now + 600),
      db.prepare("INSERT INTO sessions VALUES (?, ?, ?, 'linked', ?)")
        .bind(linkedTokenHash, hex(account), hex(linkedDevice), now + 600),
    ]);

    // 1. Linked (non-approving) device MUST be rejected from creating an offer drop.
    {
      const boxId = bytes(16), authHash = bytes(32);
      const body = fields(boxId, authHash);
      const res = await post("link/drop/create-offer", body, await authHeaders(linkedService, linkedToken, "link/drop/create-offer", body));
      expect(res.status).toBe(403);
    }

    // 2. Offer mode (Steam-Guard): approving device creates 5-min drop -> new device submits E2EE request -> approver reads & submits E2EE reply -> new device consumes (burns).
    {
      const boxId = bytes(16), authToken = bytes(32), authHash = hash("sha256", authToken);
      const createBody = fields(boxId, authHash);
      const createRes = await post("link/drop/create-offer", createBody, await authHeaders(appService, sessionToken, "link/drop/create-offer", createBody));
      expect(createRes.status).toBe(200);
      const created = await decode(createRes);
      const offer = await db.prepare("SELECT created_at, expires_at FROM link_drops WHERE box_id = ?")
        .bind(hex(boxId)).first();
      expect(offer).not.toBeNull();
      expect(offer.expires_at - offer.created_at).toBe(300);
      expect(created.get(1)).toBe(offer.expires_at);

      // New device polls before submitting request -> state 0 + accountId
      const poll0 = await post("link/drop/poll-new", fields(boxId, authToken, 0));
      expect(poll0.status).toBe(200);
      const p0 = await decode(poll0);
      expect(p0.get(1)).toBe(0);
      expect(hex(p0.get(4))).toBe(hex(account));

      // New device submits E2EE request ciphertext
      const reqEnv = bytes(512);
      const subReq = await post("link/drop/submit-request", fields(boxId, authToken, reqEnv));
      expect(subReq.status).toBe(200);
      // Idempotent retry succeeds; different request rejected
      const subReqAgain = await post("link/drop/submit-request", fields(boxId, authToken, reqEnv));
      expect(subReqAgain.status).toBe(200);
      const subReqConflict = await post("link/drop/submit-request", fields(boxId, authToken, bytes(512)));
      expect(subReqConflict.status).toBe(409);

      // Approver polls -> state 1 + exact E2EE request bytes
      const statusBody = fields(boxId, authToken);
      const statusRes = await post("link/drop/status-approver", statusBody, await authHeaders(appService, sessionToken, "link/drop/status-approver", statusBody));
      expect(statusRes.status).toBe(200);
      const st = await decode(statusRes);
      expect(st.get(1)).toBe(1);
      expect(hex(st.get(2))).toBe(hex(reqEnv));

      // Approver posts E2EE reply ciphertext
      const replyEnv = bytes(1024);
      const replyBody = fields(boxId, authToken, replyEnv);
      const replyRes = await post("link/drop/submit-reply", replyBody, await authHeaders(appService, sessionToken, "link/drop/submit-reply", replyBody));
      expect(replyRes.status).toBe(200);

      // New device polls with consumeReply=1 -> receives exact reply & row is burned immediately
      const takeRes = await post("link/drop/poll-new", fields(boxId, authToken, 1));
      expect(takeRes.status).toBe(200);
      const taken = await decode(takeRes);
      expect(taken.get(1)).toBe(3);
      expect(hex(taken.get(2))).toBe(hex(replyEnv));

      // Second poll -> 404 (burned / single-use!)
      const takeAgain = await post("link/drop/poll-new", fields(boxId, authToken, 1));
      expect(takeAgain.status).toBe(404);
    }

    // 3. Join mode (WhatsApp-Web): new device creates join drop -> approving device claims -> new device sends request -> approver replies -> consumed.
    {
      const boxId = bytes(16), authToken = bytes(32), authHash = hash("sha256", authToken);
      const initEnv = bytes(180);
      const joinRes = await post("link/drop/create-join", fields(boxId, authHash, initEnv));
      expect(joinRes.status).toBe(200);

      // Submitting request BEFORE claim fails 409
      const preSub = await post("link/drop/submit-request", fields(boxId, authToken, bytes(256)));
      expect(preSub.status).toBe(409);

      // Approving device claims join drop -> receives accountId + initEnv
      const claimBody = fields(boxId, authToken);
      const claimRes = await post("link/drop/claim", claimBody, await authHeaders(appService, sessionToken, "link/drop/claim", claimBody));
      expect(claimRes.status).toBe(200);
      const claimed = await decode(claimRes);
      expect(hex(claimed.get(1))).toBe(hex(account));
      expect(hex(claimed.get(2))).toBe(hex(initEnv));

      // New device polls -> state 1 (claimed) + accountId
      const pollClaimed = await post("link/drop/poll-new", fields(boxId, authToken, 0));
      const pc = await decode(pollClaimed);
      expect(pc.get(1)).toBe(1);
      expect(hex(pc.get(4))).toBe(hex(account));

      // New device submits E2EE request -> approver reads -> approver posts E2EE reply -> new device burns
      const reqEnv = bytes(400), replyEnv = bytes(900);
      expect((await post("link/drop/submit-request", fields(boxId, authToken, reqEnv))).status).toBe(200);
      const statusRes = await post("link/drop/status-approver", claimBody, await authHeaders(appService, sessionToken, "link/drop/status-approver", claimBody));
      expect((await decode(statusRes)).get(1)).toBe(1);
      const replyBody = fields(boxId, authToken, replyEnv);
      expect((await post("link/drop/submit-reply", replyBody, await authHeaders(appService, sessionToken, "link/drop/submit-reply", replyBody))).status).toBe(200);
      const takeRes = await post("link/drop/poll-new", fields(boxId, authToken, 1));
      expect(takeRes.status).toBe(200);
      expect(hex((await decode(takeRes)).get(2))).toBe(hex(replyEnv));
      expect((await post("link/drop/poll-new", fields(boxId, authToken, 1))).status).toBe(404);
    }

    // 4. Abuse resistance: 5 wrong auth attempts destroy the drop immediately; expired drop returns 410; oversized payload returns 400.
    {
      const boxId = bytes(16), authToken = bytes(32), authHash = hash("sha256", authToken);
      expect((await post("link/drop/create-join", fields(boxId, authHash, bytes(64)))).status).toBe(200);
      // Oversized init rejected 400
      expect((await post("link/drop/create-join", fields(bytes(16), bytes(32), bytes(2049)))).status).toBe(400);
      // 4 wrong tokens still leave drop alive; 5th destroys it
      const wrongToken = bytes(32);
      for (let i = 0; i < 5; i++) {
        const bad = await post("link/drop/poll-new", fields(boxId, wrongToken, 0));
        expect(bad.status).toBe(401);
      }
      expect((await post("link/drop/poll-new", fields(boxId, authToken, 0))).status).toBe(404);

      // Expired drop -> 410 and deleted
      const expBox = bytes(16), expToken = bytes(32);
      await db.prepare(
        "INSERT INTO link_drops(box_id, mode, auth_hash, account_id, approving_device_id, init_envelope, request_envelope, reply_envelope, created_at, expires_at, failed_attempts) VALUES(?, 'join', ?, NULL, NULL, ?, NULL, NULL, ?, ?, 0)"
      ).bind(hex(expBox), hex(hash("sha256", expToken)), bytes(32), now - 400, now - 100).run();
      expect((await post("link/drop/poll-new", fields(expBox, expToken, 0))).status).toBe(410);
      expect(await db.prepare("SELECT box_id FROM link_drops WHERE box_id=?").bind(hex(expBox)).first()).toBeNull();
    }

    // 5. Revocation and op=8 retirement purge active link drops.
    {
      const boxId = bytes(16), authToken = bytes(32), authHash = hash("sha256", authToken);
      const createBody = fields(boxId, authHash);
      expect((await post("link/drop/create-offer", createBody, await authHeaders(appService, sessionToken, "link/drop/create-offer", createBody))).status).toBe(200);
      expect(await db.prepare("SELECT box_id FROM link_drops WHERE box_id=?").bind(hex(boxId)).first()).not.toBeNull();

      // Signed op=8 retirement deletes link_drops
      const retireFields = new Map([
        [1, 8], [2, account], [3, 1], [4, 1], [5, hash("sha384", genesisCose)], [6, 1],
        [7, await mldsaPub(recoveryKey)], [8, await mldsaPub(adminKey)], [9, "linkdrop_user"],
        [17, now],
      ]);
      const retireCose = await coseSeal(adminKey, retireFields, account);
      const retireBody = fields(account, hash("sha384", genesisCose), retireCose);
      const retireRes = await post("control", retireBody, await authHeaders(appService, sessionToken, "control", retireBody));
      expect(retireRes.status).toBe(200);
      expect(await db.prepare("SELECT box_id FROM link_drops WHERE box_id=?").bind(hex(boxId)).first()).toBeNull();
    }
  } finally {
    await worker.dispose();
    rmSync(storage, { recursive: true, force: true });
  }
}, 30000);
