import { readFileSync, readdirSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import { handlePackageClaim } from "../src/accounts.js";
import { handleGroupOrder } from "../src/group-order.js";
import { purgeStaleRows } from "../src/retention.js";
import { encodeCbor } from "../src/cbor.js";
import { sha384, toHex } from "../src/crypto.js";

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
  db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?)").run(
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
