import { readFileSync, readdirSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import api from "../src/index.js";
import { admitAddressDaily, checkAccountDailyBudget, checkAndIncrementDailyBudget } from "../src/quota.js";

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
  .filter(row => !row.day_utc.includes(":address:") && !row.day_utc.includes(":account:"))
  .map(row => ({ row: row.day_utc.includes(":") ? row.day_utc.slice(row.day_utc.indexOf(":") + 1) : "shared", count: row.request_count }));

const post = (path, headers) => new Request("https://api.invalid" + path,
  { method: "POST", headers: { "Content-Type": "application/cbor", ...headers }, body: new Uint8Array([0xa0]) });

it("failed critical authentication never spends the shared budget", async () => {
  const { db, env } = open();
  const response = await api.fetch(post("/v1/control", { Authorization: "Bearer " + "0".repeat(64) }), env);
  expect(response.status).toBe(401);
  expect(spent(db)).toEqual([{ row: "failed_critical", count: 1 }]);
});

it("an address over its auth-start limit stops spending the unauthenticated row", async () => {
  const { db, env } = open();
  const statuses = [];
  for (let attempt = 0; attempt < 34; attempt++)
    statuses.push((await api.fetch(post("/v1/auth/start", { "CF-Connecting-IP": "203.0.113.7" }), env)).status);
  expect(statuses.slice(30)).toEqual([429, 429, 429, 429]);
  expect(spent(db)).toEqual([{ row: "unauthenticated", count: 30 }]);
});

it("lookup draws from the directory row instead of the sign-in row", async () => {
  const { db, env } = open();
  const response = await api.fetch(post("/v1/lookup"), env);
  expect(response.status).not.toBe(500);
  expect(spent(db)).toEqual([{ row: "directory", count: 1 }]);
});

it("reading group order leaves an address its allowance for lookups", async () => {
  const { db, env } = open();
  const address = { "CF-Connecting-IP": "203.0.113.51" };
  for (let i = 0; i < 121; i++)
    expect((await api.fetch(post("/v1/groups/read", address), { ...env, YINWYR_ENABLE_GROUP_ORDERING: "true" })).status).toBe(401);
  expect(db.prepare("SELECT COUNT(*) AS n FROM daily_quotas WHERE day_utc LIKE '%:address:directory:%'").get().n).toBe(0);
  expect((await api.fetch(post("/v1/lookup", address), env)).status).not.toBe(429);
});

it("a few addresses cannot use up every lookup of the day", async () => {
  const { db, env } = open();
  const allowed = address => admitAddressDaily(env, new Request("https://api.invalid", { headers: { "CF-Connecting-IP": address } }), "directory", 1700000000);
  let addresses = 0, total = 0;
  try {
    for (; ; addresses++)
      for (let spent = 0; ; spent++) {
        try { await allowed(`203.0.113.${addresses}`); } catch { break; }
        await checkAndIncrementDailyBudget(env, "directory", 1700000000);
        total++;
      }
  } catch (error) { expect(error).toMatchObject({ status: 503 }); }
  expect(addresses).toBeGreaterThanOrEqual(7);
  expect(total).toBe(13_500);
});

it("recovery draws from its own row only after the device proof verifies", async () => {
  const { db, env } = open();
  const response = await api.fetch(post("/v1/recovery/reset"), env);
  expect(response.status).not.toBe(500);
  // A malformed body never proves the device key, so nothing is charged.
  expect(spent(db)).toEqual([]);
});

it("one account's daily cap blocks only that account", async () => {
  const { db, env } = open();
  const limited = { ...env, YINWYR_MAX_DAILY_REQUESTS: "1000" };
  const now = 1700000000;
  const account = n => n.toString(16).padStart(64, "0");
  for (let n = 1; n <= 10; n++) {
    for (let i = 0; i < 40; i++) {
      await checkAccountDailyBudget(limited, account(n), now);
      await checkAndIncrementDailyBudget(limited, "ordinary", now);
    }
    await expect(checkAccountDailyBudget(limited, account(n), now)).rejects.toMatchObject({ status: 503 });
  }
  await checkAccountDailyBudget(limited, account(11), now);
  await checkAndIncrementDailyBudget(limited, "ordinary", now);
  await checkAccountDailyBudget(limited, account(1), now, "critical");
  await checkAndIncrementDailyBudget(limited, "critical_revocation", now);
});

it("three active devices can renew and receive without spending send or removal capacity", async () => {
  const { env, db } = open();
  const pilot = { ...env, YINWYR_MAX_DAILY_REQUESTS: "45000" };
  const now = 1700000000, account = "ab".repeat(32);
  try {
    for (let i = 0; i < 3 * 100 * 2; i++)
      await checkAccountDailyBudget(pilot, account, now, "renewal");
    for (let i = 0; i < 4500; i++)
      await checkAccountDailyBudget(pilot, account, now, "receive");
    await expect(checkAccountDailyBudget(pilot, account, now, "receive")).rejects.toMatchObject({ status: 503 });
    await checkAccountDailyBudget(pilot, account, now);
    await checkAccountDailyBudget(pilot, account, now, "critical");
  } finally {
    db.close();
  }
}, 30000);

it("a busy unauthenticated route is rate limited per address", async () => {
  const { db, env } = open();
  const statuses = [];
  for (let i = 0; i < 31; i++)
    statuses.push((await api.fetch(post("/v1/auth/finish", { "CF-Connecting-IP": "203.0.113.9" }), env)).status);
  expect(statuses[30]).toBe(429);
  // Junk that never proves the registered device spends only the per-address
  // allowance; neither shared row is charged for malformed bodies, and the
  // one 401 that parses spends the failed row (asserted elsewhere).
  expect(spent(db).filter(row => row.row === "unauthenticated")).toEqual([]);
});

it("directory bursts past the per-address minute limit get 429 instead of a constraint error", async () => {
  const { env } = open();
  const statuses = [];
  for (let i = 0; i < 121; i++)
    statuses.push((await api.fetch(post("/v1/lookup", { "CF-Connecting-IP": "203.0.113.50" }), env)).status);
  expect(statuses.slice(0, 120).every(status => status !== 429 && status !== 500)).toBe(true);
  expect(statuses[120]).toBe(429);
});
