import { describe, expect, it } from "vitest";
import { DatabaseSync } from "node:sqlite";
import { readFileSync } from "node:fs";
import { retryPendingPurges } from "../src/retention.js";

function createTestDb() {
  const db = new DatabaseSync(":memory:");
  const sql = readFileSync(new URL("../migrations/0018_pending_purges.sql", import.meta.url), "utf8");
  db.exec(sql);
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
});
