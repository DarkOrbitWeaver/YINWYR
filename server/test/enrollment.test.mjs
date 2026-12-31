import { test, expect } from "vitest";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";
import { readFileSync, mkdirSync, mkdtempSync, rmSync } from "node:fs";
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

test("password enrollment verifies genesis and device proof, retries cleanly and links a new device", async () => {
  const secret = hex(bytes(32));
  const bundle = await build({ entryPoints: ["src/staging.ts"], bundle: true, format: "esm", write: false, external: ["cloudflare:workers"] });
  mkdirSync(resolve("../artifacts"), { recursive: true });
  const storage = mkdtempSync(resolve("../artifacts/yw-enroll-"));
  const options = await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0, workers: [{ name: "yw-enroll", modules: true, script: bundle.outputFiles[0].text,
      compatibilityDate: "2026-12-01", compatibilityFlags: ["webcrypto_modern_algorithms"],
      bindings: { YINWYR_STAGING_ACCESS_KEY: secret, YINWYR_ENABLE_ENROLLMENT: "true", YINWYR_ENABLE_CONTROL: "true", YINWYR_ENABLE_LINK: "true", YINWYR_ENABLE_RECOVERY: "true",
        YINWYR_MAX_DAILY_REQUESTS: "5000", YINWYR_ENABLE_HISTORY: "false" },
      d1Databases: { YINWYR_ACCOUNTS: "yw-enroll-db" },
      durableObjects: { YINWYR_INBOX: { className: "InboxMailbox", useSQLite: true, unsafeUniqueKey: "yw-enr-in" },
        YINWYR_HISTORY: { className: "HistoryArchive", useSQLite: true, unsafeUniqueKey: "yw-enr-hi" },
        YINWYR_INTRODUCTIONS: { className: "IntroductionMailbox", useSQLite: true, unsafeUniqueKey: "yw-enr-intro" } } }]
  });
  const worker = new Miniflare({ ...options, resourcePersistencePath: storage });
  const post = (path, body, headers = {}) => worker.dispatchFetch("https://yinwyr.test/v1/" + path, { method: "POST", body,
    headers: { "Content-Type": "application/cbor", "X-Yinwyr-Staging": secret, ...headers } });
  const decoded = async r => decodeCborIntMap(new Uint8Array(await r.arrayBuffer()));
  const must = async (r, status) => { if (r.status !== status) throw new Error("Expected " + status + ", received " + r.status + ": " + await r.text()); return r; };
  try {
    const db = await worker.getD1Database("YINWYR_ACCOUNTS", "yw-enroll");
    for (const file of ["0001_accounts.sql", "0002_credentials.sql", "0003_pop_nonces.sql", "0004_enrollment.sql",
      "0005_link_credentials.sql", "0006_mailbox_capabilities.sql", "0007_group_order.sql",
      "0008_sibling_capabilities.sql", "0009_session_expiry_index.sql", "0010_password_auth.sql", "0011_calls.sql", "0012_call_track_sessions.sql", "0013_rate_limits_retention.sql", "0014_package_claim_limits.sql", "0015_route_rate_limits.sql", "0016_discovery_invites_introductions.sql"]) {
      const sql = readFileSync(new URL("../migrations/" + file, import.meta.url), "utf8").replace(/^--.*$/gm, "");
      for (const statement of sql.split(";").map(s => s.trim()).filter(Boolean)) await db.prepare(statement).run();
    }
    const now = Math.floor(Date.now() / 1000);
    const count = async table => (await db.prepare("SELECT COUNT(*) AS n FROM " + table).first()).n;

    const make = async (handle, bindingMode = "v2") => {
      const account = bytes(32), device = bytes(16), cap = bytes(32), capHash = hash("sha256", cap);
      const recovery = await pq(), admin = await pq(), mls = await pq(), archive = await pq(), service = await p256();
      const salt = bytes(16), passwordKey = bytes(32);
      const header = encodeCbor(new Map([[1, -48], [2, [-65537, -65538]], [-65537, 1001], [-65538, 1]]));
      const dev = new Map([[1, device], [2, "Laptop"], [3, await publicKey(service)], [4, await pqPublic(mls)], [5, await pqPublic(archive)], [6, now]]);
      const payload = encodeCbor(new Map([[1, 1], [2, account], [3, 1], [4, 0], [5, new Uint8Array()], [6, 1],
        [7, await pqPublic(recovery)], [8, await pqPublic(admin)], [9, handle], [10, dev], [14, false], [15, 0], [16, 0], [17, now]]));
      const aad = new Uint8Array(49); aad.set(encoder.encode("yinwyr-control-v1")); aad.set(account, 17);
      const signature = new Uint8Array(await crypto.subtle.sign("ML-DSA-44", recovery.privateKey, encodeCbor(["Signature1", header, aad, payload])));
      const genesis = new Uint8Array([0xd2, ...encodeCbor([header, new Map(), payload, signature])]);
      const binding = bindingMode === "v2"
        ? hash("sha384", encodeCbor(["yinwyr-enrollment-v2", genesis, capHash, salt, 600000, passwordKey]))
        : hash("sha384", encodeCbor([genesis, capHash]));

      const proofFor = async (start) => {
        const nonce = start.get(2);
        const deviceSig = await sign(service, encodeCbor(["yinwyr-enroll-device-v1", nonce, binding]));
        return new Map([[1, start.get(1)], [2, genesis], [3, capHash], [4, passwordKey],
          [5, salt], [6, 600000], [7, deviceSig]]);
      };
      const start = async () => decoded(await must(await post("auth/start", fields("register", account, binding)), 200));
      return { account, device, cap, capHash, service, genesis, salt, passwordKey, admin, recovery, header, binding, start, proofFor, makeBody: async () => proofFor(await start()) };
    };

    const a = await make("real_alice");
    await must(await post("auth/start", fields("recover", a.account, a.binding)), 503);
    await must(await post("recovery/reset", fields()), 503);
    await must(await post("auth/start", fields("reset", a.account, a.binding)), 200);
    const attempt = (f, k, v) => post("accounts", encodeCbor(new Map(f.body).set(k, v)));
    a.body = await a.makeBody();
    await must(await attempt(a, 7, bytes(64)), 401);
    await must(await attempt(a, 6, 100000), 400);
    await must(await attempt(a, 5, bytes(15)), 400);
    expect(await count("accounts")).toBe(0);
    expect(await count("password_credentials")).toBe(0);

    const first = await post("accounts", encodeCbor(a.body));
    const session = await decoded(await must(first, 200));
    expect(session.get(1)).toEqual(hash("sha384", a.genesis));
    expect(session.get(2)).toMatch(/^[a-f0-9]{64}$/);
    expect(await count("accounts")).toBe(1);
    expect(await count("devices")).toBe(1);
    expect(await count("control_log")).toBe(1);
    expect(await count("password_credentials")).toBe(1);
    expect(await count("sessions")).toBe(1);
    await must(await post("accounts", encodeCbor(a.body)), 401);

    // A lost registration reply is recoverable with a fresh challenge and the same signed identity.
    const resumedBody = await a.makeBody();
    const resumed = await decoded(await must(await post("accounts", encodeCbor(resumedBody)), 200));
    expect(resumed.get(1)).toEqual(hash("sha384", a.genesis));
    expect(await count("accounts")).toBe(1);

    const duplicate = await make("real_alice");
    duplicate.body = await duplicate.makeBody();
    await must(await post("accounts", encodeCbor(new Map(duplicate.body).set(3, a.capHash).set(7, a.body.get(7)))), 401);
    await must(await post("accounts", encodeCbor(duplicate.body)), 409);
    expect(await count("accounts")).toBe(1);

    const expired = await make("expired_user");
    expired.body = await expired.makeBody();
    await db.prepare("UPDATE challenges SET expires_at=0 WHERE challenge_id=?").bind(expired.body.get(1)).run();
    await must(await post("accounts", encodeCbor(expired.body)), 401);

    const b = await make("real_bob");
    b.body = await b.makeBody();
    const results = await Promise.all([post("accounts", encodeCbor(b.body)), post("accounts", encodeCbor(b.body))]);
    expect(results.filter(r => r.status === 200)).toHaveLength(1);
    expect(results.filter(r => r.status === 401 || r.status === 409)).toHaveLength(1);
    expect(await count("accounts")).toBe(2);

    const loginB = async () => {
      const ch = await decoded(await must(await post("auth/start", fields("login", b.account)), 200));
      const transcript = encodeCbor(["yinwyr-password-login-v1", ch.get(2), b.account, b.device, ch.get(1)]);
      return post("auth/finish", encodeCbor(new Map([[1, ch.get(1)], [2, b.account], [3, b.device],
        [4, b.passwordKey], [5, await sign(b.service, transcript)]])));
    };
    expect((await decoded(await must(await loginB(), 200))).get(2)).toBe("linked");

    const aid = hex(a.account), token = session.get(2);
    const control = async (record, head, cap) => {
      const f = new Map([[1, a.account], [2, head], [3, record]]);
      if (cap) f.set(5, cap);
      const body = encodeCbor(f), time = Math.floor(Date.now() / 1000), nonce = hex(bytes(16));
      const proof = encoder.encode(["YINWYR-POP-V1", "POST", "/v1/control", time, nonce, hex(hash("sha256", body)),
        hex(hash("sha256", Buffer.from(token, "hex")))].join("\n"));
      return post("control", body, { Authorization: "Bearer " + token,
        "X-Yinwyr-Proof": [time, nonce, Buffer.from(await sign(a.service, proof)).toString("base64url")].join(".") });
    };
    const readHead = async () => (await db.prepare("SELECT head_digest,sequence,handle,sync_enabled,sync_generation,deletion_floor FROM accounts WHERE account_id=?").bind(aid).first());
    const roster = async () => (await db.prepare("SELECT device_id,is_revoked,write_cap_hash FROM devices WHERE account_id=?").bind(aid).all()).results;
    const next = async (op, seq, head, extras = [], signer = a.admin, admin = a.admin, handle = "real_alice") => {
      const payload = encodeCbor(new Map([[1, op], [2, a.account], [3, 1], [4, seq], [5, head], [6, 1],
        [7, await pqPublic(a.recovery)], [8, await pqPublic(admin)], [9, handle], [17, now], ...extras]));
      const aad = new Uint8Array(49); aad.set(encoder.encode("yinwyr-control-v1")); aad.set(a.account, 17);
      const signature = new Uint8Array(await crypto.subtle.sign("ML-DSA-44", signer.privateKey,
        encodeCbor(["Signature1", a.header, aad, payload])));
      return new Uint8Array([0xd2, ...encodeCbor([a.header, new Map(), payload, signature])]);
    };
    const head0 = hash("sha384", a.genesis), cap2 = bytes(32);
    const newDevice = bytes(16), service2 = await p256();
    const dev2 = new Map([[1, newDevice], [2, "Phone"], [3, await publicKey(service2)],
      [4, await pqPublic(await pq())], [5, await pqPublic(await pq())], [6, now]]);
    const add = await next(2, 1, head0, [[10, dev2], [18, cap2]]);
    await must(await control(await next(2, 1, head0, [[10, dev2], [18, cap2]], a.recovery), head0), 403);
    await must(await control(await next(2, 1, head0, [[10, dev2]]), head0), 400);
    await must(await control(add, head0, bytes(32)), 400);
    await must(await control(await next(3, 1, head0, [[11, a.device]]), head0), 400);
    expect((await readHead()).sequence).toBe(0);
    expect(await roster()).toHaveLength(1);
    expect((await decoded(await must(await control(add, head0), 200))).get(1)).toEqual(hash("sha384", add));
    expect((await roster()).find(d => d.device_id === hex(newDevice)).write_cap_hash).toBe(hex(cap2));
    const head1 = hash("sha384", add);
    // multi-device automatically enables online sync and blocks turning it off
    expect((await readHead()).sync_enabled).toBe(1);
    expect((await readHead()).sync_generation).toBe(1);
    await must(await control(await next(6, 2, head1, [[14, false], [15, 1]]), head1), 400);
    await must(await control(await next(7, 2, head1, [[14, false], [15, 2], [16, 2]]), head1), 400);

    const linkBinding = hash("sha384", encodeCbor(["yinwyr-link-enrollment-v1", a.account, newDevice, head1]));
    const linkChallenge = await decoded(await must(await post("auth/start", fields("link", a.account, linkBinding)), 200));
    const linkProof = async ch => new Map([[1, ch.get(1)], [2, a.account], [3, newDevice], [4, head1],
      [5, await sign(service2, encodeCbor(["yinwyr-link-device-v1", ch.get(2), linkBinding]))]]);
    const initialLink = await linkProof(linkChallenge);
    await must(await post("link/enroll", encodeCbor(new Map(initialLink).set(5, bytes(64)))), 401);
    expect(await count("linked_devices")).toBe(0);
    await db.prepare("UPDATE challenges SET expires_at=0 WHERE challenge_id=?").bind(linkChallenge.get(1)).run();
    await must(await post("link/enroll", encodeCbor(initialLink)), 401);
    const freshLink = await decoded(await must(await post("auth/start", fields("link", a.account, linkBinding)), 200));
    const linkedSession = await decoded(await must(await post("link/enroll", encodeCbor(await linkProof(freshLink))), 200));
    expect(linkedSession.get(2)).toBe("linked");
    expect(new Uint8Array(linkedSession.get(4))).toEqual(a.salt);
    expect(linkedSession.get(5)).toBe(600000);
    expect(await count("linked_devices")).toBe(1);

    const loginNew = async (passwordKey = a.passwordKey, key = service2) => {
      const ch = await decoded(await must(await post("auth/start", fields("login", a.account)), 200));
      const transcript = encodeCbor(["yinwyr-password-login-v1", ch.get(2), a.account, newDevice, ch.get(1)]);
      return post("auth/finish", encodeCbor(new Map([[1, ch.get(1)], [2, a.account], [3, newDevice],
        [4, passwordKey], [5, await sign(key, transcript)]])));
    };
    await must(await loginNew(), 200);

    // A device whose saved salt is out of date gets the current one, but only after it proved its key.
    const wrongPassword = await must(await loginNew(bytes(32)), 401);
    expect((await wrongPassword.json()).passwordSalt).toBe(hex(a.salt));
    const wrongKey = await must(await loginNew(a.passwordKey, a.service), 401);
    expect(await wrongKey.json()).toEqual({ error: "invalid_credentials", message: "Incorrect username or password." });

    await must(await control(add, head0), 409);
    const otherAdmin = await pq(), otherPub = await pqPublic(otherAdmin);
    const acceptMessage = encodeCbor(new Map([[1, "yinwyr-admin-accept-v1"], [2, a.account], [3, 1], [4, 2], [5, head1]]));
    const acceptance = new Uint8Array(await crypto.subtle.sign("ML-DSA-44", otherAdmin.privateKey, acceptMessage));
    await must(await control(await next(4, 2, head1, [[12, otherPub], [13, bytes(2420)]]), head1), 400);
    const transfer = await next(4, 2, head1, [[12, otherPub], [13, acceptance]]);
    await must(await control(transfer, head1), 200);
    const head2 = hash("sha384", transfer);
    await must(await control(await next(3, 3, head2, [[11, newDevice]], a.admin, otherAdmin), head2), 403);
    const revoke = await next(3, 3, head2, [[11, newDevice]], otherAdmin, otherAdmin);
    const rename = await next(5, 3, head2, [], otherAdmin, otherAdmin, "alice_renamed");
    const competing = await Promise.all([control(revoke, head2), control(rename, head2)]);
    expect(competing.map(r => r.status).sort()).toEqual([200, 409]);
    const winner = await readHead();
    expect(winner.sequence).toBe(3);
    if (winner.head_digest === hex(hash("sha384", revoke))) {
      expect((await roster()).find(d => d.device_id === hex(newDevice)).is_revoked).toBe(1);
      expect(winner.handle).toBe("real_alice");
      expect(await count("linked_devices")).toBe(0);
    } else {
      expect(winner.head_digest).toBe(hex(hash("sha384", rename)));
      expect((await roster()).find(d => d.device_id === hex(newDevice)).is_revoked).toBe(0);
      expect(winner.handle).toBe("alice_renamed");
    }
    expect((await db.prepare("SELECT COUNT(*) AS n FROM control_log WHERE account_id=?").bind(aid).first()).n).toBe(4);
    if (winner.handle === "alice_renamed") {
      const head3 = hash("sha384", rename);
      await must(await control(await next(3, 4, head3, [[11, newDevice]], otherAdmin, otherAdmin, "alice_renamed"), head3), 200);
    }
    expect((await db.prepare("SELECT COUNT(*) AS n FROM sessions WHERE device_id=?").bind(hex(newDevice)).first()).n).toBe(0);
    expect((await (await must(await loginNew(), 401)).json()).error).toBe("device_removed");
    expect((await (await must(await loginNew(a.passwordKey, a.service), 401)).json()).error).toBe("invalid_credentials");
    const renewal = await decoded(await must(await post("auth/start", fields("device", a.account)), 200));
    const renewed = await post("auth/device", encodeCbor(new Map([[1, renewal.get(1)], [2, a.account], [3, newDevice],
      [4, await sign(service2, encodeCbor(["yinwyr-device-session-v1", renewal.get(2), a.account, newDevice, renewal.get(1)]))]])));
    expect((await (await must(renewed, 401)).json()).error).toBe("device_removed");

    // Binding v2 covers the password fields: a challenge started for one
    // password cannot be completed with a different one.
    const v2user = await make("v2_user", "v2");
    v2user.body = await v2user.makeBody();
    await must(await post("accounts", encodeCbor(new Map(v2user.body).set(4, bytes(32)))), 401);
    v2user.body = await v2user.makeBody();
    await must(await post("accounts", encodeCbor(v2user.body)), 200);

    // Binding v1 (which does not cover the password fields) is no longer accepted.
    const v1user = await make("v1_user", "v1");
    v1user.body = await v1user.makeBody();
    await must(await post("accounts", encodeCbor(v1user.body)), 401);

    // A released handle stays on hold at genesis until the cooldown passes.
    await db.prepare("INSERT INTO released_handles(handle,released_at) VALUES(?,?)").bind("held_handle", now).run();
    const held = await make("held_handle");
    held.body = await held.makeBody();
    await must(await post("accounts", encodeCbor(held.body)), 409);
    await db.prepare("UPDATE released_handles SET released_at=? WHERE handle=?").bind(now - 31 * 86400, "held_handle").run();
    held.body = await held.makeBody();
    await must(await post("accounts", encodeCbor(held.body)), 200);
  } finally { await worker.dispose(); rmSync(storage, { recursive: true, force: true }); }
}, 30000);
