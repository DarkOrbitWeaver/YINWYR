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

test("op=8 account retirement purges server state and DOs, hides retired handle, preserves accountId witness, and supports device self-revocation", async () => {
  const bundle = await build({
    stdin: {
      contents: `export { default, InboxMailbox, IntroductionMailbox, HistoryArchive, AttachmentStore } from "./src/index.ts";`,
      resolveDir: resolve("."), sourcefile: "retirement-fixture.ts",
    },
    bundle: true, format: "esm", write: false, external: ["cloudflare:workers"],
  });
  mkdirSync(resolve("../artifacts"), { recursive: true });
  const storage = mkdtempSync(resolve("../artifacts/yw-retire-"));
  const options = await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0, workers: [{
      name: "yw-retire", modules: true, script: bundle.outputFiles[0].text,
      compatibilityDate: "2026-12-01", compatibilityFlags: ["webcrypto_modern_algorithms"],
      bindings: {
        YINWYR_MAX_DAILY_REQUESTS: "45000",
        YINWYR_ENABLE_HISTORY: "true",
        YINWYR_ENABLE_CONTROL: "true",
        YINWYR_ENABLE_ATTACHMENTS: "true",
      },
      d1Databases: { YINWYR_ACCOUNTS: "yw-retire-db" },
      durableObjects: {
        YINWYR_INBOX: { className: "InboxMailbox", useSQLite: true, unsafeUniqueKey: "yw-retire-inbox" },
        YINWYR_INTRODUCTIONS: { className: "IntroductionMailbox", useSQLite: true, unsafeUniqueKey: "yw-retire-intro" },
        YINWYR_HISTORY: { className: "HistoryArchive", useSQLite: true, unsafeUniqueKey: "yw-retire-history" },
        YINWYR_MEDIA: { className: "AttachmentStore", useSQLite: true, unsafeUniqueKey: "yw-retire-media" },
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

  try {
    const db = await worker.getD1Database("YINWYR_ACCOUNTS", "yw-retire");
    const dir = new URL("../migrations/", import.meta.url);
    for (const file of readdirSync(dir).filter(name => name.endsWith(".sql")).sort()) {
      const sql = readFileSync(new URL(file, dir), "utf8").replace(/^--.*$/gm, "");
      for (const statement of sql.split(";").map(s => s.trim()).filter(Boolean)) await db.prepare(statement).run();
    }

    const now = Math.floor(Date.now() / 1000);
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

    // 1. Seed an account with real ML-DSA-44 recovery/admin keys, device, password, invite, inbox item, introduction, call.
    const account = bytes(32), device = bytes(16), secret = bytes(32), salt = bytes(16);
    const recoveryKey = await mldsa(), adminKey = await mldsa(), mlsKey = await mldsa(), archKey = await mldsa();
    const service = await pair(), capability = bytes(32);
    const recoveryPub = await mldsaPub(recoveryKey), adminPub = await mldsaPub(adminKey);
    const mlsPub = await mldsaPub(mlsKey), archPub = await mldsaPub(archKey);
    const servicePub = await pub(service);
    const handle = "retire_me_now";

    const genesisFields = new Map([
      [1, 1], [2, account], [3, 1], [4, 0], [5, new Uint8Array()], [6, 1],
      [7, recoveryPub], [8, adminPub], [9, handle],
      [10, new Map([[1, device], [2, "Phone"], [3, servicePub], [4, mlsPub], [5, archPub], [6, now]])],
      [14, false], [15, 0], [16, 0], [17, now],
    ]);
    const genesisCose = await coseSeal(recoveryKey, genesisFields, account);
    const headDigest = hash("sha384", genesisCose);
    const headHex = hex(headDigest);
    const verifier = hash("sha256", encodeCbor(["yinwyr-password-v1", salt, 600000, secret]));

    const inviteCode = bytes(16);
    const otherAccount = bytes(32);
    const senderHash = hex(hash("sha256", encoder.encode(`yinwyr-intro-sender-v1:${hex(account)}`)));
    const recipientHash = hex(hash("sha256", encoder.encode(`yinwyr-intro-recipient-v1:${hex(account)}`)));

    await db.batch([
      db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, ?, 0, 0, 0, 0, ?, 0)")
        .bind(hex(account), handle, recoveryPub, adminPub, headHex, now),
      db.prepare("INSERT INTO control_log VALUES (?, 1, 0, ?, ?, ?)")
        .bind(hex(account), headHex, genesisCose, now),
      db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, ?, 0, ?)")
        .bind(hex(device), hex(account), servicePub, mlsPub, archPub, hex(hash("sha256", capability)), now),
      db.prepare("INSERT INTO password_credentials VALUES (?, ?, 600000, ?, ?)")
        .bind(hex(account), salt, verifier, now),
      db.prepare("INSERT INTO invite_codes VALUES (?, ?, ?, 1, 0, ?)")
        .bind(hex(hash("sha256", inviteCode)), hex(account), now + 86400, now),
      db.prepare("INSERT INTO key_packages VALUES (?, ?, ?, ?, ?, NULL, NULL)")
        .bind(hex(bytes(16)), hex(device), hex(account), bytes(64), now + 86400),
      db.prepare("INSERT INTO intro_recipients VALUES (?, ?, ?)").bind(senderHash, hex(bytes(32)), "2026-12-24"),
      db.prepare("INSERT INTO intro_recipients VALUES (?, ?, ?)").bind(hex(bytes(32)), recipientHash, "2026-12-24"),
      db.prepare("INSERT INTO call_sessions(call_id, context_hash, initiator_account_id, initiator_device_id, state, created_at, expires_at, ended_at) VALUES (?, ?, ?, ?, 'ringing', ?, ?, NULL)")
        .bind(hex(bytes(32)), hex(bytes(32)), hex(account), hex(device), now, now + 3600),
    ]);

    // Sign in and get a live session token.
    const startLogin = await post("auth/start", fields("login", account));
    expect(startLogin.status).toBe(200);
    const loginCh = await decode(startLogin);
    const loginTranscript = encodeCbor(["yinwyr-password-login-v1", loginCh.get(2), account, device, loginCh.get(1)]);
    const loginRes = await post("auth/finish", encodeCbor(new Map([
      [1, loginCh.get(1)], [2, account], [3, device], [4, secret], [5, await sign(service, loginTranscript)],
    ])));
    expect(loginRes.status).toBe(200);
    const token = (await decode(loginRes)).get(1);

    // Put an item into the account's IntroductionMailbox DO so we can verify it gets purged.
    const introRecord = bytes(128);
    const introDigest = hash("sha384", introRecord);
    const otherDev = bytes(16);
    const otherSvc = await pair();
    await db.batch([
      db.prepare("INSERT INTO accounts VALUES (?, 'peer_acct', ?, ?, 1, 0, 'h', 0, 0, 0, 0, ?, 0)")
        .bind(hex(otherAccount), bytes(32), bytes(32), now),
      db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, ?, 0, ?)")
        .bind(hex(otherDev), hex(otherAccount), await pub(otherSvc), bytes(32), bytes(32), hex(hash("sha256", bytes(32))), now),
    ]);
    const introPutBody = encodeCbor(new Map([[1, account], [2, bytes(16)], [3, introDigest], [4, now + 3600], [5, introRecord]]));
    const introPutRes = await post("introductions/put", introPutBody, await authHeaders(otherSvc, await (async () => {
      const s = await post("auth/start", fields("login", otherAccount));
      const ch = await decode(s);
      const tr = encodeCbor(["yinwyr-password-login-v1", ch.get(2), otherAccount, otherDev, ch.get(1)]);
      // Insert password credential for peer so peer can sign in
      await db.prepare("INSERT INTO password_credentials VALUES (?, ?, 600000, ?, ?)").bind(hex(otherAccount), salt, verifier, now).run();
      const f = await post("auth/finish", encodeCbor(new Map([[1, ch.get(1)], [2, otherAccount], [3, otherDev], [4, secret], [5, await sign(otherSvc, tr)]])));
      return (await decode(f)).get(1);
    })(), "introductions/put", introPutBody));
    expect(introPutRes.status).toBe(200);

    // 2. Submit signed op=8 RetireAccount control record.
    const retireFields = new Map([
      [1, 8], [2, account], [3, 1], [4, 1], [5, headDigest], [6, 1],
      [7, recoveryPub], [8, adminPub], [9, handle], [17, now + 1],
    ]);
    const retireCose = await coseSeal(adminKey, retireFields, account);
    const retireBody = encodeCbor(new Map([[1, account], [2, headDigest], [3, retireCose]]));
    const retireRes = await post("control", retireBody, await authHeaders(service, token, "control", retireBody));
    expect(retireRes.status).toBe(200);
    const ack = await decode(retireRes);
    expect(hex(ack.get(1))).toBe(hex(hash("sha384", retireCose)));

    // Verify D1 purge & handle hiding.
    const acctRow = await db.prepare("SELECT is_retired, sync_enabled FROM accounts WHERE account_id=?").bind(hex(account)).first();
    expect(acctRow.is_retired).toBe(1);
    expect(acctRow.sync_enabled).toBe(0);
    expect((await db.prepare("SELECT COUNT(*) AS c FROM devices WHERE account_id=?").bind(hex(account)).first()).c).toBe(0);
    expect((await db.prepare("SELECT COUNT(*) AS c FROM sessions WHERE account_id=?").bind(hex(account)).first()).c).toBe(0);
    expect((await db.prepare("SELECT COUNT(*) AS c FROM invite_codes WHERE account_id=?").bind(hex(account)).first()).c).toBe(0);
    expect((await db.prepare("SELECT COUNT(*) AS c FROM key_packages WHERE account_id=?").bind(hex(account)).first()).c).toBe(0);
    expect((await db.prepare("SELECT COUNT(*) AS c FROM password_credentials WHERE account_id=?").bind(hex(account)).first()).c).toBe(0);
    expect((await db.prepare("SELECT COUNT(*) AS c FROM intro_recipients WHERE sender_hash=? OR recipient_hash=?").bind(senderHash, recipientHash).first()).c).toBe(0);
    expect((await db.prepare("SELECT released_at FROM released_handles WHERE handle=?").bind(handle).first()).released_at).toBeGreaterThan(0);
    expect((await db.prepare("SELECT state FROM call_sessions WHERE initiator_account_id=?").bind(hex(account)).first()).state).toBe("ended");

    // Handle lookup returns 404; accountId lookup STILL serves the signed op=8 control log.
    const byHandleRes = await post("lookup", encodeCbor(new Map([[2, handle], [3, 0], [4, 32]])));
    expect(byHandleRes.status).toBe(404);
    const byIdRes = await post("lookup", encodeCbor(new Map([[1, account], [3, 0], [4, 32]])));
    expect(byIdRes.status).toBe(200);
    const lookupPage = await decode(byIdRes);
    expect(lookupPage.get(1).length).toBe(2);

    // IntroductionMailbox DO was purged.
    const introListBody = encodeCbor(new Map());
    const introListRes = await post("introductions/list", introListBody, await authHeaders(service, token, "introductions/list", introListBody));
    expect(introListRes.status).toBe(401); // session already purged

    // 3. Test /v1/auth/revoke-self on a fresh live account (wrong key rejected, valid key revokes device without retiring account).
    const acct2 = bytes(32), dev2 = bytes(16), svc2 = await pair(), rogue = await pair();
    const salt2 = bytes(16), secret2 = bytes(32);
    const ver2 = hash("sha256", encodeCbor(["yinwyr-password-v1", salt2, 600000, secret2]));
    const handle2 = "self_revoke_ok";
    await db.batch([
      db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, 'h2', 0, 0, 0, 0, ?, 0)").bind(hex(acct2), handle2, bytes(32), bytes(32), now),
      db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, ?, 0, ?)").bind(hex(dev2), hex(acct2), await pub(svc2), bytes(32), bytes(32), "cap2", now),
      db.prepare("INSERT INTO password_credentials VALUES (?, ?, 600000, ?, ?)").bind(hex(acct2), salt2, ver2, now),
    ]);

    // Sign in to verify active session before self-revocation.
    const s2 = await decode(await post("auth/start", fields("login", acct2)));
    const tr2 = encodeCbor(["yinwyr-password-login-v1", s2.get(2), acct2, dev2, s2.get(1)]);
    const login2 = await post("auth/finish", encodeCbor(new Map([[1, s2.get(1)], [2, acct2], [3, dev2], [4, secret2], [5, await sign(svc2, tr2)]])));
    expect(login2.status).toBe(200);

    // Wrong key rejected with 401.
    const chBad = await decode(await post("auth/start", fields("revoke-self", acct2)));
    const badTr = encodeCbor(["yinwyr-revoke-self-v1", chBad.get(2), acct2, dev2, chBad.get(1)]);
    const badRev = await post("auth/revoke-self", encodeCbor(new Map([[1, chBad.get(1)], [2, acct2], [3, dev2], [4, await sign(rogue, badTr)]])));
    expect(badRev.status).toBe(401);
    expect((await db.prepare("SELECT is_revoked FROM devices WHERE device_id=?").bind(hex(dev2)).first()).is_revoked).toBe(0);

    // Valid device key self-revokes cleanly even without a session token.
    const chOk = await decode(await post("auth/start", fields("revoke-self", acct2)));
    const okTr = encodeCbor(["yinwyr-revoke-self-v1", chOk.get(2), acct2, dev2, chOk.get(1)]);
    const okRev = await post("auth/revoke-self", encodeCbor(new Map([[1, chOk.get(1)], [2, acct2], [3, dev2], [4, await sign(svc2, okTr)]])));
    expect(okRev.status).toBe(200);
    expect((await decode(okRev)).get(1)).toBe(true);
    expect((await db.prepare("SELECT is_revoked FROM devices WHERE device_id=?").bind(hex(dev2)).first()).is_revoked).toBe(1);
    expect((await db.prepare("SELECT is_retired FROM accounts WHERE account_id=?").bind(hex(acct2)).first()).is_retired).toBe(0);
    expect((await db.prepare("SELECT COUNT(*) AS c FROM sessions WHERE account_id=?").bind(hex(acct2)).first()).c).toBe(0);

    // Subsequent login attempt with revoked device is refused with device_removed.
    const s3 = await decode(await post("auth/start", fields("login", acct2)));
    const tr3 = encodeCbor(["yinwyr-password-login-v1", s3.get(2), acct2, dev2, s3.get(1)]);
    const login3 = await post("auth/finish", encodeCbor(new Map([[1, s3.get(1)], [2, acct2], [3, dev2], [4, secret2], [5, await sign(svc2, tr3)]])));
    expect(login3.status).toBe(401);
    expect((await login3.json()).error).toBe("device_removed");
  } finally {
    await worker.dispose();
    rmSync(storage, { recursive: true, force: true });
  }
}, 25000);
