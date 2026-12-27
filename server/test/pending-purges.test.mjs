import { describe, expect, it } from "vitest";
import { DatabaseSync } from "node:sqlite";
import { readFileSync } from "node:fs";
import { retryPendingPurges, MAX_PURGE_ATTEMPTS } from "../src/retention.js";
import { decodeCborIntMap } from "../src/cbor.js";
import worker from "../src/index.js";

function createTestDb() {
  const db = new DatabaseSync(":memory:");
  db.exec(readFileSync(new URL("../migrations/0018_pending_purges.sql", import.meta.url), "utf8"));
  db.exec(readFileSync(new URL("../migrations/0019_pending_purges_dead_letter.sql", import.meta.url), "utf8"));
  db.exec(readFileSync(new URL("../migrations/0020_history_purge_floor.sql", import.meta.url), "utf8"));
  return {
    prepare(query) {
      const stmt = db.prepare(query);
      return {
        bind(...args) {
          return {
            async run() {
              const info = stmt.run(...args);
              return { meta: { changes: Number(info.changes ?? 0) } };
            },
            async all() {
              return { results: stmt.all(...args) };
            },
            async first() {
              return stmt.get(...args) ?? null;
            },
          };
        },
      };
    },
    raw: db,
  };
}

describe("retryPendingPurges", () => {
  it("a completed recovery purge cannot remove a newer account closure job", async () => {
    const db = createTestDb();
    db.raw.prepare(`INSERT INTO pending_purges(kind, target_id, account_id, next_attempt_at, created_at, history_floor)
      VALUES('history', 'acct', 'acct', 1000, 1000, 7)`).run();
    let path;
    const env = {
      YINWYR_ACCOUNTS: db,
      YINWYR_HISTORY: { idFromName: name => name, get: () => ({
        async fetch(request) {
          path = new URL(request.url).pathname;
          if (path === "/retire") {
            expect(decodeCborIntMap(new Uint8Array(await request.arrayBuffer())).get(2)).toBe(7);
            db.raw.prepare("UPDATE pending_purges SET history_floor = NULL WHERE target_id = 'acct'").run();
          }
          return new Response(null, { status: 204 });
        }
      }) },
    };
    expect(await retryPendingPurges(env, 1000)).toBe(0);
    expect(path).toBe("/retire");
    expect(await retryPendingPurges(env, 1000)).toBe(1);
    expect(path).toBe("/purge");
  });

  it("retries failed DO purges with backoff and deletes rows once purge succeeds", async () => {
    const db = createTestDb();
    await db.prepare(
      "INSERT INTO pending_purges(kind, target_id, account_id, attempts, next_attempt_at, created_at) VALUES(?, ?, ?, 1, 1000, 940)"
    ).bind("inbox", "dev-1", "acct-1").run();

    let status = 503;
    const makeNs = () => ({
      idFromName: (name) => name,
      get: () => ({ fetch: async () => new Response("err", { status }) }),
    });
    const env = {
      YINWYR_ACCOUNTS: db,
      YINWYR_INTRODUCTIONS: makeNs(),
      YINWYR_HISTORY: makeNs(),
      YINWYR_INBOX: makeNs(),
    };

    const firstCleared = await retryPendingPurges(env, 1000);
    expect(firstCleared).toBe(0);
    const failedRow = db.raw.prepare("SELECT attempts, next_attempt_at FROM pending_purges WHERE target_id = 'dev-1'").get();
    expect(failedRow.attempts).toBe(2);
    expect(failedRow.next_attempt_at).toBe(1000 + 240);

    status = 200;
    const secondCleared = await retryPendingPurges(env, 1240);
    expect(secondCleared).toBe(1);
    const remaining = db.raw.prepare("SELECT COUNT(*) AS c FROM pending_purges").get();
    expect(remaining.c).toBe(0);
  });

  it("dead-letters permanently failing purges at MAX_PURGE_ATTEMPTS and stops retrying", async () => {
    const db = createTestDb();
    await db.prepare(
      "INSERT INTO pending_purges(kind, target_id, account_id, attempts, next_attempt_at, created_at) VALUES(?, ?, ?, ?, 1000, 900)"
    ).bind("inbox", "dev-dead", "acct-dead", MAX_PURGE_ATTEMPTS - 1).run();
    const makeNs = () => ({ idFromName: (n) => n, get: () => ({ fetch: async () => new Response("err", { status: 500 }) }) });
    const env = { YINWYR_ACCOUNTS: db, YINWYR_INTRODUCTIONS: makeNs(), YINWYR_HISTORY: makeNs(), YINWYR_INBOX: makeNs() };

    await retryPendingPurges(env, 1000);
    const row = db.raw.prepare("SELECT attempts, dead_lettered, last_error FROM pending_purges WHERE target_id = 'dev-dead'").get();
    expect(row.attempts).toBe(MAX_PURGE_ATTEMPTS);
    expect(row.dead_lettered).toBe(1);
    expect(row.last_error).toBe("http_500");

    // Must not retry once dead-lettered.
    await retryPendingPurges(env, 99999999);
    const still = db.raw.prepare("SELECT attempts FROM pending_purges WHERE target_id = 'dev-dead'").get();
    expect(still.attempts).toBe(MAX_PURGE_ATTEMPTS);
  });
});

describe("scheduled handler", () => {
  it("runs the retention sweep without waiting for anyone to sign in", async () => {
    const sweeps = [];
    const env = {
      YINWYR_ACCOUNTS: {
        prepare: sql => ({ bind: () => ({
          first: async () => null,
          all: async () => ({ results: [] }),
          run: async () => { sweeps.push(sql); return { meta: { changes: 1 } }; },
        }) }),
      },
    };
    await worker.scheduled({ scheduledTime: 1_800_000_000_000, cron: "*/15 * * * *" }, env);
    expect(sweeps.some(sql => sql.includes("retention_state"))).toBe(true);
  });
});
