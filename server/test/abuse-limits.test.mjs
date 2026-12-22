import { readFileSync, readdirSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import { handlePackageClaim } from "../src/accounts.js";
import { handleGroupOrder } from "../src/group-order.js";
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

function seedTarget(db, now) {
  const account = bytes(32), device = bytes(16);
  db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?)").run(
    toHex(account), "target", bytes(32), bytes(32), now
  );
  db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(
    toHex(device), toHex(account), bytes(32), bytes(32), bytes(32), now
  );
  for (let i = 0; i < 12; i++) {
    db.prepare("INSERT INTO key_packages(package_ref, device_id, account_id, package_bytes, expires_at) VALUES (?, ?, ?, ?, ?)")
      .run("pkg-" + i, toHex(device), toHex(account), new Uint8Array([1, 2, 3]), now + 3600);
  }
  return { device };
}

const claim = (env, targetDevice, claimer) =>
  handlePackageClaim(env, { accountId: claimer }, encodeCbor(new Map([
    [1, targetDevice], [2, bytes(16)],
  ])), 1700000000);

it("one claimer cannot drain a device's KeyPackages past its daily limit", async () => {
  const db = open();
  const env = { YINWYR_ACCOUNTS: directory(db), YINWYR_MAX_DAILY_REQUESTS: "45000" };
  const { device } = seedTarget(db, 1700000000);
  const claimer = "c".repeat(64);
  for (let i = 0; i < 8; i++) await claim(env, device, claimer);
  await expect(claim(env, device, claimer)).rejects.toMatchObject({ status: 429, code: "claim_limit" });
  const other = await claim(env, device, "d".repeat(64));
  expect(other).toBeInstanceOf(Uint8Array);
});

it("an advance is refused when the group ordering table is at its slot ceiling", async () => {
  const db = open();
  const env = { YINWYR_ACCOUNTS: directory(db), YINWYR_ENABLE_GROUP_ORDERING: "true" };
  const now = 1700000000;
  const insert = db.prepare(`INSERT INTO group_order_slots(slot_id, capability_hash, parent_digest,
      request_id, transition_digest, payload, created_at, expires_at) VALUES (?,?,?,?,?,?,?,?)`);
  for (let i = 0; i < 5000; i++)
    insert.run(i.toString(16).padStart(64, "0"), "a".repeat(64), "b".repeat(96), "c".repeat(32),
      "d".repeat(96), new Uint8Array([1]), now - 10, now + 3600);
  const payload = new Uint8Array([9, 9, 9]);
  const digest = await sha384(payload);
  const body = () => encodeCbor(new Map([
    [1, bytes(32)], [2, bytes(32)], [3, bytes(48)], [4, bytes(16)], [5, digest], [6, payload],
  ]));
  await expect(handleGroupOrder(env, await body(), now, true)).rejects.toMatchObject({ status: 503, code: "group_order_full" });
  db.prepare("UPDATE group_order_slots SET expires_at = ? WHERE slot_id = ?").run(now, "0".repeat(64));
  const out = await handleGroupOrder(env, await body(), now, true);
  expect(out).toBeInstanceOf(Uint8Array);
});