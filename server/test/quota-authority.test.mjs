import { readFileSync, readdirSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import api from "../src/index.js";

function directory(db) {
  return {
    prepare(sql) {
      const statement = db.prepare(sql);
      return {
        bind(...args) {
          return {
            first: () => statement.get(...args),
            all: () => ({ results: statement.all(...args) }),
            run: () => ({ meta: statement.run(...args) }),
          };
        },
      };
    },
  };
}

function open() {
  const db = new DatabaseSync(":memory:");
  const dir = new URL("../migrations/", import.meta.url);
  for (const file of readdirSync(dir).filter(name => name.endsWith(".sql")).sort())
    db.exec(readFileSync(new URL(file, dir), "utf8"));
  return { db, env: { YINWYR_ACCOUNTS: directory(db), YINWYR_ENABLE_CONTROL: "true" } };
}

const spent = db => db.prepare("SELECT day_utc, request_count FROM daily_quotas ORDER BY day_utc").all()
  .map(row => ({ row: row.day_utc.endsWith(":unauthenticated") ? "unauthenticated" : "shared", count: row.request_count }));

const post = (path, headers) => new Request("https://api.invalid" + path,
  { method: "POST", headers: { "Content-Type": "application/cbor", ...headers }, body: new Uint8Array([0xa0]) });

it("failed critical authentication never spends the shared budget", async () => {
  const { db, env } = open();
  const response = await api.fetch(post("/v1/control", { Authorization: "Bearer " + "0".repeat(64) }), env);
  expect(response.status).toBe(401);
  expect(spent(db)).toEqual([{ row: "unauthenticated", count: 1 }]);
});

it("an address over its auth-start limit stops spending the unauthenticated row", async () => {
  const { db, env } = open();
  const statuses = [];
  for (let attempt = 0; attempt < 34; attempt++)
    statuses.push((await api.fetch(post("/v1/auth/start", { "CF-Connecting-IP": "203.0.113.7" }), env)).status);
  expect(statuses.slice(30)).toEqual([429, 429, 429, 429]);
  expect(spent(db)).toEqual([{ row: "unauthenticated", count: 30 }]);
});
