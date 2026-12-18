import { readFileSync, readdirSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import { purgeExpiredSessions } from "../src/auth.js";

function directory(db) {
  return {
    prepare(sql) {
      const statement = db.prepare(sql);
      return {
        bind(...args) {
          return { run: () => ({ meta: statement.run(...args) }) };
        },
      };
    },
  };
}

it("purges expired sessions in bounded batches without touching live sessions", async () => {
  const db = new DatabaseSync(":memory:");
  try {
    const dir = new URL("../migrations/", import.meta.url);
    for (const file of readdirSync(dir).filter(name => name.endsWith(".sql")).sort())
      db.exec(readFileSync(new URL(file, dir), "utf8"));
    expect(db.prepare("SELECT 1 FROM sqlite_master WHERE type='index' AND name='sessions_expiry'").get()).toBeTruthy();
    const now = 1_700_000_000;
    const insert = db.prepare("INSERT INTO sessions VALUES (?, 'a', 'd', 'linked', ?)");
    for (let i = 0; i < 70; i++) insert.run("expired" + i, now - 1 - i);
    insert.run("live", now + 60);
    const env = { YINWYR_ACCOUNTS: directory(db) };
    await purgeExpiredSessions(env, now);
    expect(db.prepare("SELECT COUNT(*) c FROM sessions WHERE expires_at <= ?").get(now).c).toBe(6);
    await purgeExpiredSessions(env, now);
    expect(db.prepare("SELECT COUNT(*) c FROM sessions WHERE expires_at <= ?").get(now).c).toBe(0);
    expect(db.prepare("SELECT token_hash FROM sessions").all()).toEqual([{ token_hash: "live" }]);
  } finally {
    db.close();
  }
});