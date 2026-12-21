import { readFileSync, readdirSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import { handleAuthStart } from "../src/auth.js";
import { encodeCbor, decodeCborIntMap } from "../src/cbor.js";
import { sha256, toHex } from "../src/crypto.js";
import { enforceNetworkStartRateLimit } from "../src/quota.js";
import { purgeStaleRows, purgeStaleRowsIfDue } from "../src/retention.js";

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

function loadDirectory(db) {
  const dir = new URL("../migrations/", import.meta.url);
  for (const file of readdirSync(dir).filter(name => name.endsWith(".sql")).sort())
    db.exec(readFileSync(new URL(file, dir), "utf8"));
}

function freshDb() {
  const db = new DatabaseSync(":memory:");
  loadDirectory(db);
  return db;
}

const NOW = 1700000000;
const random = n => crypto.getRandomValues(new Uint8Array(n));

it("durable network start limit admits 30 per minute per hashed bucket shared across wrappers", async () => {
  const db = freshDb();
  try {
    const env = { YINWYR_ACCOUNTS: directory(db) };
    // A second wrapper over the same D1 stands in for another isolate. The
    // count must carry over because it lives in the table, not in memory.
    const otherIsolate = { YINWYR_ACCOUNTS: directory(db) };
    const bucket = "203.0.113.7";
    for (let i = 0; i < 15; i++)
      await expect(enforceNetworkStartRateLimit(env, bucket, NOW)).resolves.toBeUndefined();
    for (let i = 0; i < 15; i++)
      await expect(enforceNetworkStartRateLimit(otherIsolate, bucket, NOW)).resolves.toBeUndefined();
    await expect(enforceNetworkStartRateLimit(env, bucket, NOW))
      .rejects.toMatchObject({ status: 429, code: "rate_limited", retryAfterSeconds: 60 });
    await expect(enforceNetworkStartRateLimit(env, "203.0.113.8", NOW)).resolves.toBeUndefined();

    const expectedHash = toHex(await sha256(new TextEncoder().encode("yinwyr-network-start-v1:" + bucket)));
    const rows = db.prepare("SELECT bucket_hash, window_start, attempt_count FROM network_start_limits").all();
    expect(rows).toContainEqual({ bucket_hash: expectedHash, window_start: NOW, attempt_count: 30 });
    for (const row of rows) {
      expect(row.bucket_hash).toHaveLength(64);
      expect(row.bucket_hash).not.toContain(bucket);
    }
    expect(db.prepare("SELECT COUNT(*) AS n FROM network_start_limits WHERE bucket_hash LIKE '%203.0.113.7%'").get().n).toBe(0);

    await expect(enforceNetworkStartRateLimit(env, bucket, NOW + 59))
      .rejects.toMatchObject({ status: 429, code: "rate_limited" });
    await enforceNetworkStartRateLimit(env, bucket, NOW + 60);
    expect(db.prepare("SELECT window_start, attempt_count FROM network_start_limits WHERE bucket_hash = ?")
      .get(expectedHash)).toEqual({ window_start: NOW + 60, attempt_count: 1 });
  } finally {
    db.close();
  }
});

it("concurrent network starts share one allowance of 30", async () => {
  const db = freshDb();
  try {
    const env = { YINWYR_ACCOUNTS: directory(db) };
    const results = await Promise.allSettled(
      Array.from({ length: 40 }, () => enforceNetworkStartRateLimit(env, "198.51.100.23", NOW))
    );
    expect(results.filter(result => result.status === "fulfilled")).toHaveLength(30);
    const denied = results.filter(result => result.status === "rejected");
    expect(denied).toHaveLength(10);
    for (const result of denied)
      expect(result.reason).toMatchObject({ status: 429, code: "rate_limited" });
    expect(db.prepare("SELECT attempt_count FROM network_start_limits").get().attempt_count).toBe(30);
  } finally {
    db.close();
  }
});

it("retention sweep removes only expired rows and keeps live replay and lock fences", async () => {
  const db = freshDb();
  try {
    const challenge = db.prepare(
      "INSERT INTO challenges(challenge_id, ceremony, account_id, nonce, expires_at, used) VALUES(?, 'login', 'acct', ?, ?, ?)"
    );
    challenge.run("expired-unused", random(32), NOW, 0);
    challenge.run("expired-used", random(32), NOW - 5, 1);
    challenge.run("boundary-expired", random(32), NOW, 0);
    challenge.run("live-unused", random(32), NOW + 120, 0);
    challenge.run("live-used", random(32), NOW + 10, 1);

    db.prepare("INSERT INTO pop_nonces VALUES(?, ?)").run("a".repeat(64), NOW);
    db.prepare("INSERT INTO pop_nonces VALUES(?, ?)").run("b".repeat(64), NOW + 60);

    const session = db.prepare("INSERT INTO sessions VALUES(?, 'acct', 'dev', 'linked', ?)");
    session.run("expired-session", NOW - 1);
    session.run("live-session", NOW + 60);

    const pkg = db.prepare(
      "INSERT INTO key_packages(package_ref, device_id, account_id, package_bytes, expires_at, claimed_by_request, claimed_at) VALUES(?, 'dev', 'acct', ?, ?, ?, ?)"
    );
    pkg.run("pkg-expired-free", random(8), NOW - 1, null, null);
    pkg.run("pkg-expired-claimed", random(8), NOW - 1, "req1", NOW - 100);
    pkg.run("pkg-live-claimed", random(8), NOW + 600, "req2", NOW - 10);
    pkg.run("pkg-live-free", random(8), NOW + 600, null, null);

    const limits = db.prepare("INSERT INTO password_limits VALUES(?, ?, ?, ?)");
    limits.run("stale-acct", 7, NOW - 901, NOW - 1);
    limits.run("locked-acct", 10, NOW - 901, NOW + 300);
    limits.run("recent-acct", 3, NOW - 100, 0);

    db.prepare("INSERT INTO network_start_limits VALUES(?, ?, ?)").run("c".repeat(64), NOW - 60, 5);
    db.prepare("INSERT INTO network_start_limits VALUES(?, ?, ?)").run("d".repeat(64), NOW - 59, 2);

    const env = { YINWYR_ACCOUNTS: directory(db) };
    await purgeStaleRows(env, NOW);

    expect(db.prepare("SELECT challenge_id FROM challenges ORDER BY challenge_id").all()
      .map(row => row.challenge_id)).toEqual(["live-unused", "live-used"]);
    expect(db.prepare("SELECT nonce_hash FROM pop_nonces").all()
      .map(row => row.nonce_hash)).toEqual(["b".repeat(64)]);
    expect(db.prepare("SELECT token_hash FROM sessions").all()
      .map(row => row.token_hash)).toEqual(["live-session"]);
    expect(db.prepare("SELECT package_ref FROM key_packages ORDER BY package_ref").all()
      .map(row => row.package_ref)).toEqual(["pkg-live-claimed", "pkg-live-free"]);
    expect(db.prepare("SELECT account_id FROM password_limits ORDER BY account_id").all()
      .map(row => row.account_id)).toEqual(["locked-acct", "recent-acct"]);
    expect(db.prepare("SELECT bucket_hash FROM network_start_limits").all()
      .map(row => row.bucket_hash)).toEqual(["d".repeat(64)]);
  } finally {
    db.close();
  }
});

it("retention sweep deletes one bounded batch at a time", async () => {
  const db = freshDb();
  try {
    const insert = db.prepare(
      "INSERT INTO challenges(challenge_id, ceremony, account_id, nonce, expires_at, used) VALUES(?, 'login', 'acct', ?, ?, 0)"
    );
    for (let i = 0; i < 600; i++) insert.run("stale-" + i, random(32), NOW - 1);
    insert.run("still-live", random(32), NOW + 120);

    const env = { YINWYR_ACCOUNTS: directory(db) };
    await purgeStaleRows(env, NOW);
    expect(db.prepare("SELECT COUNT(*) AS n FROM challenges WHERE expires_at <= ?").get(NOW).n).toBe(88);
    await purgeStaleRows(env, NOW);
    expect(db.prepare("SELECT COUNT(*) AS n FROM challenges WHERE expires_at <= ?").get(NOW).n).toBe(0);
    expect(db.prepare("SELECT challenge_id FROM challenges").all()).toEqual([{ challenge_id: "still-live" }]);
  } finally {
    db.close();
  }
});

it("sweep claim runs once per interval", async () => {
  const db = freshDb();
  try {
    const insertExpired = id => db.prepare(
      "INSERT INTO challenges(challenge_id, ceremony, account_id, nonce, expires_at, used) VALUES(?, 'login', 'acct', ?, ?, 0)"
    ).run(id, random(32), NOW - 1);
    const env = { YINWYR_ACCOUNTS: directory(db) };

    insertExpired("first");
    expect(await purgeStaleRowsIfDue(env, NOW)).toBe(true);
    expect(db.prepare("SELECT COUNT(*) AS n FROM challenges").get().n).toBe(0);

    insertExpired("second");
    expect(await purgeStaleRowsIfDue(env, NOW)).toBe(false);
    expect(await purgeStaleRowsIfDue(env, NOW + 899)).toBe(false);
    expect(db.prepare("SELECT COUNT(*) AS n FROM challenges").get().n).toBe(1);
    expect(await purgeStaleRowsIfDue(env, NOW + 900)).toBe(true);
    expect(db.prepare("SELECT COUNT(*) AS n FROM challenges").get().n).toBe(0);

    insertExpired("third");
    const claims = await Promise.all([
      purgeStaleRowsIfDue(env, NOW + 1800),
      purgeStaleRowsIfDue(env, NOW + 1800),
      purgeStaleRowsIfDue(env, NOW + 1800),
    ]);
    expect(claims.filter(Boolean)).toHaveLength(1);
    expect(db.prepare("SELECT COUNT(*) AS n FROM challenges").get().n).toBe(0);
  } finally {
    db.close();
  }
});

it("auth start uses the durable limit and triggers the due sweep", async () => {
  const db = freshDb();
  try {
    db.prepare(
      "INSERT INTO challenges(challenge_id, ceremony, account_id, nonce, expires_at, used) VALUES('old-stale', 'login', 'acct', ?, ?, 0)"
    ).run(random(32), NOW - 1);
    const env = { YINWYR_ACCOUNTS: directory(db) };
    const account = random(32);
    const body = encodeCbor(new Map([[1, "login"], [2, account]]));
    const request = () => new Request("https://yinwyr.test/v1/auth/start", {
      method: "POST",
      headers: { "CF-Connecting-IP": "192.0.2.44" },
    });

    const first = decodeCborIntMap(await handleAuthStart(request(), env, body, NOW));
    expect(typeof first.get(1)).toBe("string");
    expect(db.prepare("SELECT COUNT(*) AS n FROM challenges WHERE challenge_id = 'old-stale'").get().n).toBe(0);

    for (let i = 1; i < 30; i++)
      await handleAuthStart(request(), env, body, NOW);
    await expect(handleAuthStart(request(), env, body, NOW))
      .rejects.toMatchObject({ status: 429, code: "rate_limited" });
    expect(db.prepare("SELECT COUNT(*) AS n FROM challenges").get().n).toBe(30);
  } finally {
    db.close();
  }
});
