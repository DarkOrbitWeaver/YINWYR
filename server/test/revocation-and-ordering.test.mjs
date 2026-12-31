import { readFileSync, readdirSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import { handleControlAdvance } from "../src/accounts.js";
import { handleRevokeSelf } from "../src/auth.js";
import { handleCallRoute } from "../src/calls.js";
import { decodeCborIntMap, encodeCbor } from "../src/cbor.js";
import { requireControlLogRoom } from "../src/control.js";
import { sha384, toHex } from "../src/crypto.js";
import { completeEnrollment } from "../src/enrollment.js";
import { handleGroupOrder } from "../src/group-order.js";
import { readRecoveryRequest, RECOVERY_WAIT_SECONDS, rejectRecoveryRequest, requireRecoveryWait } from "../src/recovery-delay.js";
import { purgeStaleRows } from "../src/retention.js";
import { LIMITS } from "../src/types.js";

const bytes = count => crypto.getRandomValues(new Uint8Array(count));
const fields = (...values) => encodeCbor(new Map(values.map((value, index) => [index + 1, value])));
const NOW = 1_800_000_000;

function open() {
  const db = new DatabaseSync(":memory:");
  const dir = new URL("../migrations/", import.meta.url);
  for (const file of readdirSync(dir).filter(name => name.endsWith(".sql")).sort())
    db.exec(readFileSync(new URL(file, dir), "utf8").replace(/^\uFEFF/, ""));
  return db;
}

function directory(db) {
  return {
    prepare(sql) {
      const statement = db.prepare(sql);
      return { bind: (...args) => ({
        first: async () => statement.get(...args) ?? null,
        all: async () => ({ results: statement.all(...args) }),
        run: () => ({ meta: statement.run(...args) }),
      }) };
    },
    async batch(statements) {
      db.exec("BEGIN");
      try { const results = statements.map(s => s.run()); db.exec("COMMIT"); return results; }
      catch (error) { db.exec("ROLLBACK"); throw error; }
    },
  };
}

async function person(db, handle) {
  const account = bytes(32), device = bytes(16);
  const key = await crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
  db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?, 0)")
    .run(toHex(account), handle, bytes(32), bytes(32), NOW);
  db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(toHex(device), toHex(account),
    new Uint8Array(await crypto.subtle.exportKey("raw", key.publicKey)), bytes(32), bytes(32), NOW);
  return { account, device, key, session: { accountId: toHex(account), deviceId: toHex(device), scope: "linked", expiresAt: NOW + 900 } };
}

const p256 = () => crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
const signP256 = async (key, data) => new Uint8Array(await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, key.privateKey, data));
const pq = () => crypto.subtle.generateKey("ML-DSA-44", true, ["sign", "verify"]);
const pqPublic = async key => new Uint8Array(await crypto.subtle.exportKey("raw-public", key.publicKey));

async function signedRecord(signer, account, entries) {
  const header = encodeCbor(new Map([[1, -48], [2, [-65537, -65538]], [-65537, 1001], [-65538, 1]]));
  const payload = encodeCbor(new Map(entries)), aad = new Uint8Array(49);
  aad.set(new TextEncoder().encode("yinwyr-control-v1")); aad.set(account, 17);
  const signature = new Uint8Array(await crypto.subtle.sign("ML-DSA-44", signer.privateKey,
    encodeCbor(["Signature1", header, aad, payload])));
  return new Uint8Array([0xd2, ...encodeCbor([header, new Map(), payload, signature])]);
}

async function revokeSelf(env, db, bob) {
  const nonce = bytes(32), id = crypto.randomUUID();
  db.prepare("INSERT INTO challenges(challenge_id, ceremony, account_id, nonce, expires_at, used) VALUES (?, 'revoke-self', ?, ?, ?, 0)")
    .run(id, bob.session.accountId, nonce, NOW + 60);
  const proof = await signP256(bob.key, encodeCbor(["yinwyr-revoke-self-v1", nonce, bob.account, bob.device, id]));
  await handleRevokeSelf(env, fields(id, bob.account, bob.device, proof), NOW);
}

// The account's own keys, so the next record can really be signed.
async function takeAuthority(db, bob) {
  const recovery = await pq(), admin = await pq(), head = bytes(48);
  db.prepare("UPDATE accounts SET recovery_pub = ?, admin_pub = ?, head_digest = ? WHERE account_id = ?")
    .run(await pqPublic(recovery), await pqPublic(admin), toHex(head), bob.session.accountId);
  return { recovery, admin, head };
}

async function removeByRoster(env, db, bob) {
  const { recovery, admin, head } = await takeAuthority(db, bob);
  const laptop = bytes(16), token = "9".repeat(64);
  db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(toHex(laptop), bob.session.accountId, bytes(65), bytes(32), bytes(32), NOW);
  db.prepare("INSERT INTO sessions(token_hash, account_id, device_id, scope, expires_at) VALUES (?, ?, ?, 'linked', ?)")
    .run(token, bob.session.accountId, toHex(laptop), NOW + 900);
  const record = await signedRecord(admin, bob.account, [[1, 3], [2, bob.account], [3, 1], [4, 1], [5, head], [6, 1],
    [7, await pqPublic(recovery)], [8, await pqPublic(admin)], [9, "bob"], [11, bob.device], [17, NOW]]);
  await handleControlAdvance(env, { ...bob.session, deviceId: toHex(laptop), tokenHash: token }, fields(bob.account, head, record), NOW);
}

async function recoveryAttempt(env, db, bob, { recovery, head }) {
  const service = await p256(), salt = bytes(16), key = bytes(32), capability = bytes(32);
  const device = new Map([[1, bytes(16)], [2, "New phone"], [3, new Uint8Array(await crypto.subtle.exportKey("raw", service.publicKey))],
    [4, await pqPublic(await pq())], [5, await pqPublic(await pq())], [6, NOW]]);
  const reset = await signedRecord(recovery, bob.account, [[1, 9], [2, bob.account], [3, 2], [4, 0], [5, head], [6, 1],
    [7, await pqPublic(recovery)], [8, await pqPublic(await pq())], [9, "bob"], [10, device], [14, false], [15, 0], [16, 1], [17, NOW]]);
  const binding = await sha384(encodeCbor(["yinwyr-recovery-v2", reset, capability, salt, 600000, key]));
  return async now => {
    const nonce = bytes(32), id = crypto.randomUUID();
    db.prepare("INSERT INTO challenges(challenge_id, ceremony, account_id, nonce, expires_at, used, registration_binding) VALUES (?, 'recover', ?, ?, ?, 0, ?)")
      .run(id, bob.session.accountId, nonce, now + 60, binding);
    return completeEnrollment(env, fields(id, reset, capability, key, salt, 600000,
      await signP256(service, encodeCbor(["yinwyr-recovery-device-v1", nonce, binding]))), now, true);
  };
}

async function recover(env, db, bob) {
  const attempt = await recoveryAttempt(env, db, bob, await takeAuthority(db, bob));
  await expect(attempt(NOW)).rejects.toMatchObject({ code: "recovery_waiting", retryAfterSeconds: RECOVERY_WAIT_SECONDS });
  await expect(attempt(NOW + RECOVERY_WAIT_SECONDS - 1)).rejects.toMatchObject({ code: "recovery_waiting", retryAfterSeconds: 1 });
  await attempt(NOW + RECOVERY_WAIT_SECONDS);
}

it("an approved device can permanently reject recovery before the reset transaction", async () => {
  using db = open();
  const binding = directory(db);
  const env = { YINWYR_ACCOUNTS: binding, YINWYR_ENABLE_CONTROL: "true", YINWYR_ENABLE_CLEAN_DEVICE_RECOVERY: "true" };
  const bob = await person(db, "bob");
  const authority = await takeAuthority(db, bob);
  const attempt = await recoveryAttempt(env, db, bob, authority);
  const alternate = await recoveryAttempt(env, db, bob, authority);
  await expect(attempt(NOW)).rejects.toMatchObject({ code: "recovery_waiting" });
  const status = decodeCborIntMap(await readRecoveryRequest(binding, bob.session, fields()));
  expect(status.get(1)).toBe("waiting");
  expect(status.get(3)).toBe(NOW + RECOVERY_WAIT_SECONDS);
  const id = status.get(2);
  const sessionFromUnlistedDevice = { ...bob.session, deviceId: toHex(bytes(16)) };
  expect(decodeCborIntMap(await rejectRecoveryRequest(binding, sessionFromUnlistedDevice, fields(id), NOW)).get(1)).toBe(false);

  const batch = binding.batch.bind(binding);
  binding.batch = async statements => {
    binding.batch = batch;
    const rejected = await rejectRecoveryRequest(binding, bob.session, fields(id), NOW + RECOVERY_WAIT_SECONDS);
    expect(decodeCborIntMap(rejected).get(1)).toBe(true);
    return batch(statements);
  };
  await expect(attempt(NOW + RECOVERY_WAIT_SECONDS)).rejects.toMatchObject({ code: "recovery_conflict" });
  expect(db.prepare("SELECT is_revoked FROM devices WHERE device_id=?").get(bob.session.deviceId).is_revoked).toBe(0);
  expect(db.prepare("SELECT COUNT(*) AS n FROM control_log").get().n).toBe(0);
  expect(db.prepare("SELECT COUNT(*) AS n FROM sessions").get().n).toBe(0);
  expect(decodeCborIntMap(await readRecoveryRequest(binding, bob.session, fields())).get(1)).toBe("rejected");
  await expect(attempt(NOW + RECOVERY_WAIT_SECONDS + 1)).rejects.toMatchObject({ code: "recovery_rejected" });
  await expect(alternate(NOW + RECOVERY_WAIT_SECONDS + 2)).rejects.toMatchObject({ code: "recovery_rejected" });
});

it.each([
  ["gives up its access", revokeSelf],
  ["is removed by the signed roster", removeByRoster],
  ["is replaced by a recovery", recover],
])("a device that %s also leaves its calls", async (_, loseAccess) => {
  using db = open();
  const env = {
    YINWYR_ACCOUNTS: directory(db), YINWYR_ENABLE_CALLS: "true", YINWYR_MAX_DAILY_REQUESTS: "1000",
    YINWYR_ENABLE_CONTROL: "true", YINWYR_ENABLE_CLEAN_DEVICE_RECOVERY: "true",
    YINWYR_SFU_APP_ID: "a".repeat(32), YINWYR_SFU_SECRET: "f".repeat(64),
    YINWYR_INBOX: { idFromName: name => name, get: () => ({ fetch: async () => new Response(null, { status: 204 }) }) },
  };
  const alice = await person(db, "alice"), bob = await person(db, "bob");
  const call = bytes(32);
  await handleCallRoute(env, alice.session, "open", fields(call, bytes(32), [bob.account]), NOW);
  await handleCallRoute(env, bob.session, "join", fields(call), NOW);
  db.prepare("INSERT INTO call_tracks VALUES (?, ?, 1, 'track', ?)").run(toHex(call), bob.session.deviceId, NOW);
  const participants = async () => decodeCborIntMap(await handleCallRoute(env, alice.session, "state", fields(call), NOW))
    .get(4).map(p => toHex(p.get(2)));
  expect(await participants()).toContain(bob.session.deviceId);

  await loseAccess(env, db, bob);
  expect(db.prepare("SELECT is_revoked FROM devices WHERE device_id = ?").get(bob.session.deviceId).is_revoked).toBe(1);
  if (loseAccess === recover) {
    const job = db.prepare("SELECT history_floor FROM pending_purges WHERE kind = 'history' AND account_id = ?")
      .get(bob.session.accountId);
    const account = db.prepare("SELECT deletion_floor FROM accounts WHERE account_id = ?").get(bob.session.accountId);
    expect(job.history_floor).toBe(account.deletion_floor);
  }

  await expect(participants()).rejects.toMatchObject({ status: 410, code: "call_ended" });
  expect(db.prepare("SELECT state FROM call_members WHERE device_id = ?").get(bob.session.deviceId).state).toBe("left");
  expect(db.prepare("SELECT COUNT(*) AS n FROM call_tracks WHERE device_id = ?").get(bob.session.deviceId).n).toBe(0);
});

it("an expired ordering slot still says so after another chat advances", async () => {
  using db = open();
  const env = { YINWYR_ACCOUNTS: directory(db), YINWYR_ENABLE_GROUP_ORDERING: "true" };
  const advance = async () => {
    const payload = bytes(64);
    return { slot: bytes(32), capability: bytes(32), parent: bytes(48), id: bytes(16), digest: await sha384(payload), payload };
  };
  const submit = (s, now) => handleGroupOrder(env, fields(s.slot, s.capability, s.parent, s.id, s.digest, s.payload), now, true);
  const read = (s, now) => handleGroupOrder(env, fields(s.slot, s.capability, s.parent), now, false);
  const first = await advance();
  await submit(first, NOW);
  const later = NOW + 7 * 24 * 3600 + 1;
  await expect(read(first, later)).rejects.toMatchObject({ status: 410, code: "group_order_expired" });

  await submit(await advance(), later);

  await expect(read(first, later)).rejects.toMatchObject({ status: 410, code: "group_order_expired" });
  const other = { ...await advance(), slot: first.slot, capability: first.capability, parent: first.parent };
  await expect(submit(other, later)).rejects.toMatchObject({ status: 410, code: "group_order_expired" });
  await purgeStaleRows(env, later);
  expect(db.prepare("SELECT length(payload) AS n FROM group_order_slots WHERE slot_id = ?").get(toHex(first.slot)).n).toBe(0);
});

it("the scheduled sweep frees expired ordering payloads and keeps their slots reserved", async () => {
  using db = open();
  const env = { YINWYR_ACCOUNTS: directory(db), YINWYR_ENABLE_GROUP_ORDERING: "true" };
  const payload = bytes(64);
  await handleGroupOrder(env, fields(bytes(32), bytes(32), bytes(48), bytes(16), await sha384(payload), payload), NOW, true);
  const row = () => db.prepare("SELECT length(payload) AS n FROM group_order_slots").get();
  const expiry = NOW + 7 * 24 * 3600;
  await purgeStaleRows(env, expiry - 1);
  expect(row().n).toBe(64);
  await purgeStaleRows(env, expiry);
  expect(row().n).toBe(0);
  await purgeStaleRows(env, expiry + 90 * 24 * 3600);
  expect(row().n).toBe(0);
});

it("routine control changes cannot use the space reserved for account closure", async () => {
  using db = open();
  const { session } = await person(db, "alice");
  const add = db.prepare(`INSERT INTO control_log(account_id, recovery_generation, sequence, digest, cose_bytes, created_at)
      VALUES(?, 1, ?, ?, zeroblob(?), ?)`);
  for (let i = 0; i < 31; i++)
    add.run(session.accountId, i, i.toString(16).padStart(96, "0"), LIMITS.maxControlBytes, NOW);
  await expect(requireControlLogRoom(directory(db), session.accountId, LIMITS.maxControlBytes, 10))
    .rejects.toMatchObject({ status: 409, code: "control_history_full" });
  await expect(requireControlLogRoom(directory(db), session.accountId, LIMITS.maxControlBytes, 9))
    .rejects.toMatchObject({ status: 409, code: "control_history_full" });
  await expect(requireControlLogRoom(directory(db), session.accountId, LIMITS.maxControlBytes, 8))
    .resolves.toBeUndefined();
});

it("recovery rejection still succeeds after the account head advances", async () => {
  using db = open();
  const alice = await person(db, "alice");
  const binding = bytes(48);
  await expect(requireRecoveryWait(directory(db), alice.session.accountId, "head", binding, NOW))
    .rejects.toMatchObject({ status: 409, code: "recovery_waiting" });
  const reqId = db.prepare("SELECT request_id FROM recovery_requests WHERE account_id = ?")
    .get(alice.session.accountId).request_id;
  // Advance account head as happens on any normal rename, AddDevice, or discovery toggle.
  db.prepare("UPDATE accounts SET head_digest = 'head-moved' WHERE account_id = ?").run(alice.session.accountId);
  const reply = decodeCborIntMap(await rejectRecoveryRequest(directory(db), alice.session, fields(reqId), NOW + 5));
  expect(reply.get(1)).toBe(true);
  await expect(requireRecoveryWait(directory(db), alice.session.accountId, "head-moved", binding, NOW + RECOVERY_WAIT_SECONDS + 10))
    .rejects.toMatchObject({ status: 409, code: "recovery_rejected" });
});
