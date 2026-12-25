import { readFileSync, readdirSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import { handleCallRoute } from "../src/calls.js";
import { handleLinkDropCreateOffer } from "../src/link-drop.js";
import { encodeCbor } from "../src/cbor.js";
import { toHex } from "../src/crypto.js";

const fields = (...values) => encodeCbor(new Map(values.map((value, index) => [index + 1, value])));
const bytes = count => crypto.getRandomValues(new Uint8Array(count));
const now = 1_800_000_000;

function setup() {
  const db = new DatabaseSync(":memory:");
  const dir = new URL("../migrations/", import.meta.url);
  for (const file of readdirSync(dir).sort()) db.exec(readFileSync(new URL(file, dir), "utf8"));
  const port = {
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
      try { const r = statements.map(s => s.run()); db.exec("COMMIT"); return r; }
      catch (error) { db.exec("ROLLBACK"); throw error; }
    },
  };
  const person = handle => {
    const account = bytes(32), device = bytes(16);
    db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?, 0)").run(toHex(account), handle, bytes(32), bytes(32), now);
    db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(toHex(device), toHex(account), bytes(32), bytes(32), bytes(32), now);
    return { account, session: { accountId: toHex(account), deviceId: toHex(device), scope: "linked", tokenHash: "t", expiresAt: now + 3600 } };
  };
  const inbox = { idFromName: n => n, get: () => ({ fetch: async () => new Response(null, { status: 204 }) }) };
  const env = { YINWYR_ACCOUNTS: port, YINWYR_INBOX: inbox, YINWYR_ENABLE_LINK: "true", YINWYR_ENABLE_CONTROL: "true",
    YINWYR_ENABLE_CALLS: "true", YINWYR_SFU_APP_ID: "a".repeat(32), YINWYR_SFU_SECRET: "f".repeat(64) };
  return { db, env, person };
}

it("holds the 3-call cap when opens race, leaving no orphan members", async () => {
  const { db, env, person } = setup();
  const caller = person("caller"), callee = person("callee");
  const results = await Promise.allSettled(Array.from({ length: 8 }, () =>
    handleCallRoute(env, caller.session, "open", fields(bytes(32), bytes(32), [callee.account]), now)));
  expect(results.filter(r => r.status === "fulfilled")).toHaveLength(3);
  for (const r of results.filter(r => r.status === "rejected")) expect(r.reason.code).toBe("call_limit");
  expect(db.prepare("SELECT COUNT(*) AS n FROM call_sessions").get().n).toBe(3);
  expect(db.prepare("SELECT COUNT(*) AS n FROM call_members").get().n).toBe(6);
});

it("holds the link-offer cap when concurrent offers race", async () => {
  const { db, env, person } = setup();
  const caller = person("linker");
  const results = await Promise.allSettled(Array.from({ length: 8 }, () =>
    handleLinkDropCreateOffer(env, caller.session, fields(bytes(16), bytes(32)), now)));
  expect(results.filter(r => r.status === "fulfilled")).toHaveLength(3);
  for (const r of results.filter(r => r.status === "rejected")) expect(r.reason.code).toBe("too_many_link_drops");
  expect(db.prepare("SELECT COUNT(*) AS n FROM link_drops").get().n).toBe(3);
});
