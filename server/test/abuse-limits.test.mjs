import { readFileSync, readdirSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import worker from "../src/index.js";
import { handlePackageClaim } from "../src/accounts.js";
import { handleGroupOrder } from "../src/group-order.js";
import { purgeStaleRows } from "../src/retention.js";
import { encodeCbor } from "../src/cbor.js";
import { sha256, sha384, toHex } from "../src/crypto.js";
import { admitGroupAdvance, checkAndIncrementDailyBudget, clientBucket, enforceRouteRateLimit } from "../src/quota.js";

const bytes = n => crypto.getRandomValues(new Uint8Array(n));

function directory(db) {
  return {
    prepare(sql) {
      const statement = db.prepare(sql);
      const bound = (...args) => ({
        first: () => statement.get(...args),
        all: () => ({ results: statement.all(...args) }),
        run: () => ({ meta: statement.run(...args) }),
      });
      return { ...bound(), bind: bound };
    },
  };
}

function open() {
  const db = new DatabaseSync(":memory:");
  const dir = new URL("../migrations/", import.meta.url);
  for (const file of readdirSync(dir).filter(name => name.endsWith(".sql")).sort())
    db.exec(readFileSync(new URL(file, dir), "utf8"));
  return db;
}

function seedAccount(db, handle, now) {
  const account = bytes(32), device = bytes(16);
  db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?, 0)").run(
    toHex(account), handle, bytes(32), bytes(32), now
  );
  db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(
    toHex(device), toHex(account), bytes(32), bytes(32), bytes(32), now
  );
  return { account, device };
}

function seedPackages(db, target, count, now) {
  for (let i = 0; i < count; i++) {
    db.prepare("INSERT INTO key_packages(package_ref, device_id, account_id, package_bytes, expires_at) VALUES (?, ?, ?, ?, ?)")
      .run("pkg-" + i, toHex(target.device), toHex(target.account), new Uint8Array([1, 2, 3]), now + 3600);
  }
}

const claim = (env, targetDevice, claimer, now = 1700000000) =>
  handlePackageClaim(env, { accountId: claimer }, encodeCbor(new Map([[1, targetDevice], [2, bytes(16)]])), now);

it("one claimer cannot drain a device's KeyPackages past its daily limit", async () => {
  const db = open();
  const env = { YINWYR_ACCOUNTS: directory(db) };
  const target = seedAccount(db, "target", 1700000000);
  seedPackages(db, target, 12, 1700000000);
  const claimer = "c".repeat(64);
  for (let i = 0; i < 8; i++) await claim(env, target.device, claimer);
  await expect(claim(env, target.device, claimer)).rejects.toMatchObject({ status: 429, code: "claim_limit" });
  const other = await claim(env, target.device, "d".repeat(64));
  expect(other).toBeInstanceOf(Uint8Array);
});

it("claims against a device with no packages do not spend the daily allowance", async () => {
  const db = open();
  const env = { YINWYR_ACCOUNTS: directory(db) };
  const target = seedAccount(db, "empty", 1700000000);
  const claimer = "e".repeat(64);
  for (let i = 0; i < 9; i++)
    await expect(claim(env, target.device, claimer)).rejects.toMatchObject({ status: 404 });
  seedPackages(db, target, 1, 1700000000);
  expect(await claim(env, target.device, claimer)).toBeInstanceOf(Uint8Array);
});

it("an advance is refused at the slot ceiling while stored and expired slots still read back", async () => {
  const db = open();
  const env = { YINWYR_ACCOUNTS: directory(db), YINWYR_ENABLE_GROUP_ORDERING: "true" };
  const now = 1700000000;
  const insert = db.prepare(`INSERT INTO group_order_slots(slot_id, capability_hash, parent_digest,
      request_id, transition_digest, payload, created_at, expires_at) VALUES (?,?,?,?,?,?,?,?)`);
  for (let i = 0; i < 5000; i++)
    insert.run(i.toString(16).padStart(64, "0"), "a".repeat(64), "b".repeat(96), "c".repeat(32),
      "d".repeat(96), new Uint8Array([1]), now - 10, now + 3600);
  const payload = new Uint8Array([9, 9, 9]);
  const slot = bytes(32);
  const body = encodeCbor(new Map([
    [1, slot], [2, bytes(32)], [3, bytes(48)], [4, bytes(16)], [5, await sha384(payload)], [6, payload],
  ]));
  await expect(handleGroupOrder(env, body, now, true)).rejects.toMatchObject({ status: 503, code: "group_order_full" });
  db.prepare("UPDATE group_order_slots SET expires_at = ? WHERE slot_id = ?").run(now, "0".repeat(64));
  expect(await handleGroupOrder(env, body, now, true)).toBeInstanceOf(Uint8Array);
  // Retrying the stored slot at the ceiling reads the transition back instead of failing.
  expect(await handleGroupOrder(env, body, now, true)).toBeInstanceOf(Uint8Array);
  // An expired requested slot still reports expired instead of reopening.
  db.prepare("UPDATE group_order_slots SET expires_at = ? WHERE slot_id = ?").run(now, toHex(slot));
  await expect(handleGroupOrder(env, body, now, true)).rejects.toMatchObject({ status: 410, code: "group_order_expired" });
});

it("refuses an advance as full when the table has byte room only for a smaller payload", async () => {
  const db = open();
  const env = { YINWYR_ACCOUNTS: directory(db), YINWYR_ENABLE_GROUP_ORDERING: "true" };
  const now = 1700000000;
  db.prepare(`INSERT INTO group_order_slots(slot_id, capability_hash, parent_digest, request_id,
      transition_digest, payload, created_at, expires_at)
      VALUES (?,?,?,?,?,zeroblob(67108860),?,?)`)
    .run("a".repeat(64), "b".repeat(64), "c".repeat(96), "d".repeat(32), "e".repeat(96), now - 10, now + 3600);
  const payload = new Uint8Array(10);
  const body = encodeCbor(new Map([
    [1, bytes(32)], [2, bytes(32)], [3, bytes(48)], [4, bytes(16)], [5, await sha384(payload)], [6, payload],
  ]));
  const failure = await handleGroupOrder(env, body, now, true).catch(error => error);
  expect(failure).toMatchObject({ status: 503, code: "group_order_full" });
});

it("refunds both claim counters when an unexpected database error follows admission", async () => {
  const db = open();
  const base = directory(db);
  const env = { YINWYR_ACCOUNTS: { prepare(sql) {
    if (sql.includes("k.claimed_at IS NULL AND k.expires_at >")) throw new Error("simulated database failure");
    return base.prepare(sql);
  } } };
  const target = seedAccount(db, "boom", 1700000000);
  const claimer = "f".repeat(64);
  await expect(claim(env, target.device, claimer)).rejects.toThrow("simulated database failure");
  const claimerHash = toHex(await sha256(new TextEncoder().encode(`yinwyr-package-claim-v1:${claimer}`)));
  const rows = db.prepare("SELECT claim_count FROM key_package_claim_limits WHERE claimer_hash = ?").all(claimerHash);
  expect(rows.length).toBe(2);
  expect(rows.reduce((sum, row) => sum + row.claim_count, 0)).toBe(0);
});

it("stops many claimers together from draining one device's packages", async () => {
  const db = open();
  const env = { YINWYR_ACCOUNTS: directory(db) };
  const target = seedAccount(db, "popular", 1700000000);
  seedPackages(db, target, 40, 1700000000);
  for (let i = 0; i < 32; i++) await claim(env, target.device, i.toString(16).padStart(64, "0"));
  await expect(claim(env, target.device, "f".repeat(64))).rejects.toMatchObject({ status: 429, code: "claim_limit" });
  expect(db.prepare("SELECT COUNT(*) AS n FROM key_packages WHERE claimed_at IS NULL").get().n).toBe(8);
});

it("daily quota refusals advertise the seconds to UTC midnight", async () => {
  const db = open();
  const env = { YINWYR_ACCOUNTS: directory(db), YINWYR_MAX_DAILY_REQUESTS: "1000" };
  const now = Math.floor(Date.UTC(2023, 10, 14) / 1000) + 86100;
  db.prepare("INSERT INTO daily_quotas(day_utc,request_count,write_count) VALUES (?,?,?)").run("2023-11-14", 900, 900);
  await expect(checkAndIncrementDailyBudget(env, "registration", now))
    .rejects.toMatchObject({ status: 503, code: "pilot_admission_paused", retryAfterSeconds: 300 });
  await expect(checkAndIncrementDailyBudget(env, "bulk_sync", now))
    .rejects.toMatchObject({ status: 503, code: "sync_shed", retryAfterSeconds: 300 });
});

it("keeps one account from filling the shared ordering table", async () => {
  const env = { YINWYR_ACCOUNTS: directory(open()) };
  const now = 1700000000, account = "a".repeat(64);
  for (let i = 0; i < 16; i++) await admitGroupAdvance(env, account, 128 * 1024, now);
  await expect(admitGroupAdvance(env, account, 100, now)).rejects.toMatchObject({ status: 429, code: "group_advance_daily_limit" });
  await admitGroupAdvance(env, "b".repeat(64), 128 * 1024, now);
  await admitGroupAdvance(env, account, 100, now + 86400);
});

it("retention forgets a call once it has expired", async () => {
  const db = open();
  const now = 1700000000;
  for (const [id, expires] of [["a", now - 1], ["b", now + 60]]) {
    db.prepare("INSERT INTO call_sessions VALUES (?, ?, 'caller', 'device', 'ringing', 1, ?, NULL)").run(id.repeat(64), "c".repeat(64), expires);
    db.prepare("INSERT INTO call_members(call_id, account_id, role, state, updated_at) VALUES (?, 'invitee', 'invitee', 'invited', 1)").run(id.repeat(64));
    db.prepare("INSERT INTO call_tracks VALUES (?, 'device', 1, 'track', 1)").run(id.repeat(64));
  }
  await purgeStaleRows({ YINWYR_ACCOUNTS: directory(db) }, now);
  for (const table of ["call_sessions", "call_members", "call_tracks"])
    expect(db.prepare(`SELECT call_id FROM ${table}`).all().map(row => row.call_id)).toEqual(["b".repeat(64)]);
});

it("retention removes yesterday's daily quota and claim-limit rows", async () => {
  const db = open();
  const env = { YINWYR_ACCOUNTS: directory(db) };
  const now = 1700000000;
  db.prepare("INSERT INTO daily_quotas(day_utc,request_count,write_count) VALUES (?,?,?)").run("2023-11-13:account:abc", 1, 1);
  db.prepare("INSERT INTO daily_quotas(day_utc,request_count,write_count) VALUES (?,?,?)").run("2023-11-14:account:abc", 1, 1);
  db.prepare("INSERT INTO key_package_claim_limits(claimer_hash,target_device_id,day_utc,claim_count) VALUES ('a','b','2023-11-13',1)").run();
  db.prepare("INSERT INTO key_package_claim_limits(claimer_hash,target_device_id,day_utc,claim_count) VALUES ('a','b','2023-11-14',1)").run();
  await purgeStaleRows(env, now);
  const count = sql => db.prepare(sql).get().n;
  expect(count("SELECT COUNT(*) AS n FROM daily_quotas WHERE day_utc LIKE '2023-11-13%'")).toBe(0);
  expect(count("SELECT COUNT(*) AS n FROM daily_quotas WHERE day_utc LIKE '2023-11-14%'")).toBe(1);
  expect(count("SELECT COUNT(*) AS n FROM key_package_claim_limits WHERE day_utc='2023-11-13'")).toBe(0);
  expect(count("SELECT COUNT(*) AS n FROM key_package_claim_limits WHERE day_utc='2023-11-14'")).toBe(1);
});

const from = address => new Request("https://yinwyr.test/v1/lookup", { headers: { "CF-Connecting-IP": address } });

it("addresses in one IPv6 /64 map to the same bucket however they are written", () => {
  expect(clientBucket(from("2001:db8:abcd:12:1:2:3:4"))).toBe("2001:db8:abcd:12::/64");
  expect(clientBucket(from("2001:0DB8:abcd:0012::1"))).toBe("2001:db8:abcd:12::/64");
  expect(clientBucket(from("2001:db8::"))).toBe("2001:db8:0:0::/64");
  expect(clientBucket(from("::1"))).toBe("0:0:0:0::/64");
  expect(clientBucket(from("2001:db8:abcd:13::1"))).toBe("2001:db8:abcd:13::/64");
});

it("IPv4 addresses and requests without an address keep their own bucket", () => {
  expect(clientBucket(from("203.0.113.7"))).toBe("203.0.113.7");
  // Dotted-quad IPv6 is expanded first, so it shares one /64 bucket instead of
  // keeping a separate one per written form.
  expect(clientBucket(from("::ffff:203.0.113.7"))).toBe("0:0:0:0::/64");
  expect(clientBucket(new Request("https://yinwyr.test/"))).toBe("local");
});

it("a client cannot dodge the per-address limit by changing address inside its /64", async () => {
  const env = { YINWYR_ACCOUNTS: directory(open()), YINWYR_MAX_DAILY_REQUESTS: "1000" };
  await enforceRouteRateLimit(env, from("2001:db8:1:2::1"), "directory", 1700000000, 2);
  await enforceRouteRateLimit(env, from("2001:db8:1:2:ffff::9"), "directory", 1700000000, 2);
  await expect(enforceRouteRateLimit(env, from("2001:db8:1:2:a:b:c:d"), "directory", 1700000000, 2))
    .rejects.toMatchObject({ status: 429, code: "rate_limited" });
  await enforceRouteRateLimit(env, from("2001:db8:1:3::1"), "directory", 1700000000, 2);
});

it("sign-up attempts from one address stop at its own limit, not at the shared budget", async () => {
  const db = open();
  const env = { YINWYR_ACCOUNTS: directory(db), YINWYR_ENABLE_ENROLLMENT: "true" };
  const create = address => worker.fetch(new Request("https://yinwyr.test/v1/accounts", {
    method: "POST", headers: { "Content-Type": "application/cbor", "CF-Connecting-IP": address }, body: encodeCbor(new Map([[1, 1]])),
  }), env);
  for (let i = 0; i < 20; i++) expect((await create("192.0.2.1")).status).toBe(400);
  const refused = await create("192.0.2.1");
  expect(refused.status).toBe(429);
  expect(refused.headers.get("Retry-After")).toBe("60");
  const shared = () => db.prepare("SELECT SUM(request_count) AS n FROM daily_quotas WHERE length(day_utc) = 10").get().n;
  // Junk submissions never reach the shared enrollment charge, so the shared
  // row stays empty; only the per-address allowance was spent.
  expect(shared() ?? 0).toBe(0);
  expect((await create("192.0.2.2")).status).toBe(400);
});
