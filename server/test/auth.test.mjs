import { readFileSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import { handleAlphaPasswordReset, handleAuthStart, handlePasswordSignIn, handlePasswordReset, handleDeviceSession, renewalAccount, requireSession } from "../src/auth.js";
import { handlePackagesUpload, handlePackageClaim } from "../src/accounts.js";
import { encodeCbor, decodeCborIntMap } from "../src/cbor.js";
import { sha256, sha384, toHex } from "../src/crypto.js";

function base64UrlEncode(bytes) {
  let bin = "";
  for (let i = 0; i < bytes.length; i++) bin += String.fromCharCode(bytes[i]);
  return btoa(bin).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}
import { PASSWORD_ITERATIONS, PASSWORD_SALT_BYTES, passwordVerifier } from "../src/password.js";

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
    async batch(statements) {
      db.exec("BEGIN");
      try {
        const results = statements.map(statement => statement.run());
        db.exec("COMMIT");
        return results;
      } catch (error) {
        db.exec("ROLLBACK");
        throw error;
      }
    },
  };
}

async function buildPopHeader(serviceKey, method, path, ts, nonceHex, bodyBytes, tokenHex) {
  const tokenBytes = new Uint8Array(32);
  for (let i = 0; i < 32; i++) tokenBytes[i] = parseInt(tokenHex.slice(i * 2, i * 2 + 2), 16);
  const tokenHash = toHex(await sha256(tokenBytes));
  const bodyHash = toHex(await sha256(bodyBytes));
  const transcript = new TextEncoder().encode(
    `YINWYR-POP-V1\n${method.toUpperCase()}\n${path}\n${ts}\n${nonceHex}\n${bodyHash}\n${tokenHash}`
  );
  const sig = new Uint8Array(await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, serviceKey.privateKey, transcript));
  return `${ts}.${nonceHex}.${base64UrlEncode(sig)}`;
}

function loadDirectory(db) {
  for (const file of ["0001_accounts.sql", "0002_credentials.sql", "0003_pop_nonces.sql", "0004_enrollment.sql",
    "0005_link_credentials.sql", "0006_mailbox_capabilities.sql", "0007_group_order.sql",
    "0008_sibling_capabilities.sql", "0009_session_expiry_index.sql", "0010_password_auth.sql", "0011_calls.sql", "0012_call_track_sessions.sql", "0013_rate_limits_retention.sql", "0014_package_claim_limits.sql", "0015_route_rate_limits.sql", "0016_discovery_invites_introductions.sql", "0021_recovery_requests.sql"]) {
    const sql = readFileSync(new URL("../migrations/" + file, import.meta.url), "utf8").replace(/^--.*$/gm, "");
    for (const statement of sql.split(";").map(s => s.trim()).filter(Boolean)) db.exec(statement);
  }
}

it("password login consumes challenges once, enforces device PoP, limits failures and checks revocation", async () => {
  const db = new DatabaseSync(":memory:");
  try {
    loadDirectory(db);
    const now = 1700000000;
    const random = n => crypto.getRandomValues(new Uint8Array(n));
    const account = random(32), device = random(16), salt = random(PASSWORD_SALT_BYTES), passwordKey = random(32);
    const pair = () => crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
    const pub = async key => new Uint8Array(await crypto.subtle.exportKey("raw", key.publicKey));
    const sign = async (key, data) => new Uint8Array(await crypto.subtle.sign(
      { name: "ECDSA", hash: "SHA-256" }, key.privateKey, data
    ));
    const service = await pair(), rogueService = await pair();
    const verifier = await passwordVerifier(salt, PASSWORD_ITERATIONS, passwordKey);
    db.prepare("INSERT INTO accounts VALUES (?, 'alice', ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?, 0)").run(
      toHex(account), random(32), random(32), now
    );
    db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(
      toHex(device), toHex(account), await pub(service), random(32), random(32), now
    );
    db.prepare("INSERT INTO password_credentials VALUES (?, ?, ?, ?, ?)").run(
      toHex(account), salt, PASSWORD_ITERATIONS, verifier, now
    );

    const env = { YINWYR_ACCOUNTS: directory(db) };
    const request = new Request("https://yinwyr.test");

    async function signIn(key, passwordKeyBytes, deviceKey = service) {
      const start = await handleAuthStart(request, env,
        encodeCbor(new Map([[1, "login"], [2, account]])), now);
      const challenge = decodeCborIntMap(start);
      const transcript = encodeCbor(["yinwyr-password-login-v1", challenge.get(2), account, device, challenge.get(1)]);
      return encodeCbor(new Map([
        [1, challenge.get(1)], [2, account], [3, device],
        [4, passwordKeyBytes], [5, await sign(deviceKey, transcript)],
      ]));
    }

    await expect(handlePasswordSignIn(env, await signIn(service, random(32)), now)).rejects.toMatchObject({ status: 401 });
    expect(db.prepare("SELECT count(*) AS n FROM sessions").get().n).toBe(0);
    await expect(handlePasswordSignIn(env, await signIn(service, passwordKey, rogueService), now))
      .rejects.toMatchObject({ status: 401 });
    expect(db.prepare("SELECT count(*) AS n FROM sessions").get().n).toBe(0);

    const body = await signIn(service, passwordKey);
    const result = decodeCborIntMap(await handlePasswordSignIn(env, body, now));
    expect(result.get(2)).toBe("linked");
    expect(db.prepare("SELECT count(*) AS n FROM password_limits WHERE account_id = ?").get(toHex(account)).n).toBe(0);
    await expect(handlePasswordSignIn(env, body, now)).rejects.toMatchObject({ status: 401 });

    const token = result.get(1);
    const reqBody = new Uint8Array([1, 2, 3, 4]);
    const url = "https://yinwyr.test/v1/inbox/pull";

    await expect(requireSession(new Request(url, { method: "POST", headers: { Authorization: "Bearer " + token } }), env, now, true, reqBody))
      .rejects.toMatchObject({ status: 401 });

    const n1 = toHex(random(16));
    const pop1 = await buildPopHeader(service, "POST", "/v1/inbox/pull", now, n1, reqBody, token);
    await expect(requireSession(new Request(url, {
      method: "POST",
      headers: { Authorization: "Bearer " + token, "X-Yinwyr-Proof": pop1 }
    }), env, now, true, reqBody)).resolves.toMatchObject({ deviceId: toHex(device) });

    await expect(requireSession(new Request(url, {
      method: "POST",
      headers: { Authorization: "Bearer " + token, "X-Yinwyr-Proof": pop1 }
    }), env, now, true, reqBody)).rejects.toMatchObject({ status: 401 });

    const n2 = toHex(random(16));
    const pop2 = await buildPopHeader(service, "POST", "/v1/inbox/pull", now, n2, reqBody, token);
    await expect(requireSession(new Request(url, {
      method: "POST",
      headers: { Authorization: "Bearer " + token, "X-Yinwyr-Proof": pop2 }
    }), env, now, true, new Uint8Array([9, 9]))).rejects.toMatchObject({ status: 401 });

    const n3 = toHex(random(16));
    const badPop = await buildPopHeader(rogueService, "POST", "/v1/inbox/pull", now, n3, reqBody, token);
    await expect(requireSession(new Request(url, {
      method: "POST",
      headers: { Authorization: "Bearer " + token, "X-Yinwyr-Proof": badPop }
    }), env, now, true, reqBody)).rejects.toMatchObject({ status: 401 });

    // Device session renewal uses a fresh challenge and the registered device key.
    async function renewalRequest(path, bytes) {
      const proof = await buildPopHeader(service, "POST", path, now, toHex(random(16)), bytes, token);
      return new Request("https://yinwyr.test" + path, {
        method: "POST", headers: { Authorization: "Bearer " + token, "X-Yinwyr-Proof": proof }
      });
    }
    const startBytes = encodeCbor(new Map([[1, "device"], [2, account]]));
    const signedStart = await renewalRequest("/v1/auth/start", startBytes);
    expect(await renewalAccount(signedStart, env, startBytes, now)).toBe(toHex(account));
    expect(await renewalAccount(signedStart, env, startBytes, now)).toBeNull();
    const login = encodeCbor(new Map([[1, "login"], [2, account]]));
    expect(await renewalAccount(await renewalRequest("/v1/auth/start", login), env, login, now)).toBeNull();
    const other = encodeCbor(new Map([[1, "device"], [2, random(32)]]));
    expect(await renewalAccount(await renewalRequest("/v1/auth/start", other), env, other, now)).toBeNull();
    const renewStart = decodeCborIntMap(await handleAuthStart(request, env,
      encodeCbor(new Map([[1, "device"], [2, account]])), now));
    const renewTranscript = encodeCbor(["yinwyr-device-session-v1", renewStart.get(2), account, device, renewStart.get(1)]);
    const renewBody = encodeCbor(new Map([[1, renewStart.get(1)], [2, account], [3, device],
      [4, await sign(service, renewTranscript)]]));
    expect(await renewalAccount(await renewalRequest("/v1/auth/device", renewBody), env, renewBody, now)).toBe(toHex(account));
    expect(decodeCborIntMap(await handleDeviceSession(env, renewBody, now)).get(2)).toBe("linked");
    await expect(handleDeviceSession(env, renewBody, now)).rejects.toMatchObject({ status: 401 });

    // Five wrong passwords lock the account briefly; a correct password after the window works.
    for (let i = 0; i < 5; i++)
      await expect(handlePasswordSignIn(env, await signIn(service, random(32)), now)).rejects.toMatchObject({ status: 401 });
    await expect(handlePasswordSignIn(env, await signIn(service, passwordKey), now)).rejects.toMatchObject({ status: 429 });
    await expect(handlePasswordSignIn(env, await signIn(service, passwordKey), now + 31)).resolves.toBeInstanceOf(Uint8Array);

    db.exec("UPDATE devices SET is_revoked = 1");
    await expect(handlePasswordSignIn(env, await signIn(service, passwordKey), now + 60)).rejects.toMatchObject({ status: 401 });
  } finally {
    db.close();
  }
});
it("recovery key resets the password only with the active device key", async () => {
  const db = new DatabaseSync(":memory:");
  try {
    loadDirectory(db);
    const now = 1700000000;
    const random = n => crypto.getRandomValues(new Uint8Array(n));
    const account = random(32), device = random(16), salt = random(PASSWORD_SALT_BYTES), oldKey = random(32);
    const newSalt = random(PASSWORD_SALT_BYTES), newKey = random(32);
    const pair = () => crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
    const pub = async key => new Uint8Array(await crypto.subtle.exportKey("raw", key.publicKey));
    const sign = async (key, data) => new Uint8Array(await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, key.privateKey, data));
    const service = await pair(), rogue = await pair();
    const recovery = await crypto.subtle.generateKey("ML-DSA-44", true, ["sign", "verify"]);
    const recoveryPub = new Uint8Array(await crypto.subtle.exportKey("raw-public", recovery.publicKey));
    const signRecovery = async data => new Uint8Array(await crypto.subtle.sign("ML-DSA-44", recovery.privateKey, data));

    db.prepare("INSERT INTO accounts VALUES (?, 'alice', ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?, 0)").run(
      toHex(account), recoveryPub, random(32), now
    );
    db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(
      toHex(device), toHex(account), await pub(service), random(32), random(32), now
    );
    db.prepare("INSERT INTO password_credentials VALUES (?, ?, ?, ?, ?)").run(
      toHex(account), salt, PASSWORD_ITERATIONS, await passwordVerifier(salt, PASSWORD_ITERATIONS, oldKey), now
    );

    const env = {
      YINWYR_ACCOUNTS: directory(db), YINWYR_ENABLE_RECOVERY: "true",
      YINWYR_INBOX: { idFromName: name => name, get: () => ({ fetch: async () => new Response(null, { status: 204 }) }) },
    };
    const request = new Request("https://yinwyr.test");
    const binding = await sha384(encodeCbor(["yinwyr-password-reset-v1", account, device, newSalt, PASSWORD_ITERATIONS, newKey]));

    async function resetBody({ recoverySig, deviceSig, deviceKey = service } = {}) {
      const start = decodeCborIntMap(await handleAuthStart(request, env,
        encodeCbor(new Map([[1, "reset"], [2, account], [3, binding]])), now));
      const nonce = start.get(2);
      const rSig = recoverySig ?? await signRecovery(encodeCbor(["yinwyr-password-reset-proof-v1", nonce, binding]));
      const dSig = deviceSig ?? await sign(deviceKey, encodeCbor(["yinwyr-password-reset-device-v1", nonce, binding]));
      return encodeCbor(new Map([[1, start.get(1)], [2, account], [3, device], [4, newKey],
        [5, newSalt], [6, PASSWORD_ITERATIONS], [7, rSig], [8, dSig]]));
    }

    await expect(handlePasswordReset(env, await resetBody({ recoverySig: random(2420) }), now))
      .rejects.toMatchObject({ status: 401 });
    await expect(handlePasswordReset(env, await resetBody({ deviceKey: rogue }), now))
      .rejects.toMatchObject({ status: 401 });

    const body = await resetBody();
    await expect(handlePasswordReset({ ...env, YINWYR_ENABLE_RECOVERY: "false" }, body, now))
      .rejects.toMatchObject({ status: 503, code: "enrollment_unavailable" });
    const reset = decodeCborIntMap(await handlePasswordReset(env, body, now));
    expect(reset.get(2)).toBe("linked");
    await expect(handlePasswordReset(env, body, now)).rejects.toMatchObject({ status: 401 });

    const denied = await resetBody();
    db.prepare("INSERT INTO recovery_requests VALUES (?, ?, 'head', ?, ?, ?)")
      .run(toHex(account), crypto.randomUUID(), binding, now + 60, now);
    const sessions = db.prepare("SELECT COUNT(*) AS n FROM sessions");
    const count = sessions.get().n;
    await expect(handlePasswordReset(env, denied, now)).rejects.toMatchObject({ status: 401, code: "invalid_recovery_key" });
    expect(sessions.get().n).toBe(count);

    async function login(passwordKey) {
      const start = decodeCborIntMap(await handleAuthStart(request, env,
        encodeCbor(new Map([[1, "login"], [2, account]])), now + 1));
      const transcript = encodeCbor(["yinwyr-password-login-v1", start.get(2), account, device, start.get(1)]);
      return encodeCbor(new Map([[1, start.get(1)], [2, account], [3, device],
        [4, passwordKey], [5, await sign(service, transcript)]]));
    }
    await expect(handlePasswordSignIn(env, await login(oldKey), now + 1)).rejects.toMatchObject({ status: 401 });
    expect(decodeCborIntMap(await handlePasswordSignIn(env, await login(newKey), now + 2)).get(2)).toBe("linked");
  } finally {
    db.close();
  }
});
it("serializes concurrent password failures into one lock window", async () => {
  const db = new DatabaseSync(":memory:");
  try {
    loadDirectory(db);
    const now = 1700000000;
    const random = n => crypto.getRandomValues(new Uint8Array(n));
    const account = random(32), device = random(16), salt = random(PASSWORD_SALT_BYTES), passwordKey = random(32);
    const service = await crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
    const pub = new Uint8Array(await crypto.subtle.exportKey("raw", service.publicKey));
    const sign = async data => new Uint8Array(await crypto.subtle.sign(
      { name: "ECDSA", hash: "SHA-256" }, service.privateKey, data
    ));
    const verifier = await passwordVerifier(salt, PASSWORD_ITERATIONS, passwordKey);
    db.prepare("INSERT INTO accounts VALUES (?, 'alice', ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?, 0)").run(
      toHex(account), random(32), random(32), now
    );
    db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(
      toHex(device), toHex(account), pub, random(32), random(32), now
    );
    db.prepare("INSERT INTO password_credentials VALUES (?, ?, ?, ?, ?)").run(
      toHex(account), salt, PASSWORD_ITERATIONS, verifier, now
    );
    const env = { YINWYR_ACCOUNTS: directory(db) };
    const request = new Request("https://yinwyr.test");
    const wrongBodies = [];
    for (let i = 0; i < 5; i++) {
      const start = decodeCborIntMap(await handleAuthStart(request, env,
        encodeCbor(new Map([[1, "login"], [2, account]])), now));
      const transcript = encodeCbor(["yinwyr-password-login-v1", start.get(2), account, device, start.get(1)]);
      wrongBodies.push(encodeCbor(new Map([[1, start.get(1)], [2, account], [3, device],
        [4, random(32)], [5, await sign(transcript)]])));
    }
    const results = await Promise.allSettled(wrongBodies.map(body => handlePasswordSignIn(env, body, now)));
    expect(results.map(result => result.status === "rejected" ? result.reason.status : 200))
      .toEqual([401, 401, 401, 401, 401]);
    expect(db.prepare("SELECT failure_count, window_start, locked_until FROM password_limits WHERE account_id = ?")
      .get(toHex(account))).toEqual({ failure_count: 5, window_start: now, locked_until: now + 30 });
    await expect(handlePasswordSignIn(env, wrongBodies[0], now)).rejects.toMatchObject({ status: 429 });
  } finally {
    db.close();
  }
});

it("keeps concurrent KeyPackage uploads within the device cap and expires claim retries", async () => {
  const db = new DatabaseSync(":memory:");
  try {
    loadDirectory(db);
    const now = 1700000000;
    const random = n => crypto.getRandomValues(new Uint8Array(n));
    const seedDevice = async handle => {
      const account = random(32), device = random(16);
      db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?, 0)").run(
        toHex(account), handle, random(32), random(32), now
      );
      db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(
        toHex(device), toHex(account), random(65), random(32), random(32), now
      );
      return {
        account, device,
        session: { accountId: toHex(account), deviceId: toHex(device), scope: "linked", expiresAt: now + 3600 },
      };
    };
    const alice = await seedDevice("alice"), bob = await seedDevice("bob"), charlie = await seedDevice("charlie");
    const env = { YINWYR_ACCOUNTS: directory(db) };
    const batch = () => Array.from({ length: 8 }, () => new Map([
      [1, random(32)], [2, random(64)], [3, now + 600],
    ]));
    const upload = items => handlePackagesUpload(env, alice.session,
      encodeCbor(new Map([[1, items]])), now);
    const bodies = [batch(), batch(), batch()];
    const results = await Promise.allSettled(bodies.map(upload));
    expect(results.filter(result => result.status === "fulfilled")).toHaveLength(2);
    expect(results.filter(result => result.status === "rejected" && result.reason.status === 409)).toHaveLength(1);
    expect(db.prepare("SELECT COUNT(*) AS cnt FROM key_packages WHERE device_id = ?")
      .get(toHex(alice.device)).cnt).toBe(16);
    const accepted = bodies[results.findIndex(result => result.status === "fulfilled")];
    await expect(upload(accepted)).resolves.toBeInstanceOf(Uint8Array);

    const packageRef = random(32), packageBytes = random(64), requestId = random(16);
    await expect(handlePackagesUpload(env, bob.session, encodeCbor(new Map([[1, [new Map([
      [1, packageRef], [2, packageBytes], [3, now + 60],
    ])]]])), now)).resolves.toBeInstanceOf(Uint8Array);
    const freshRef = random(32);
    await expect(handlePackagesUpload(env, charlie.session, encodeCbor(new Map([[1, [
      new Map([[1, packageRef], [2, random(64)], [3, now + 60]]),
      new Map([[1, freshRef], [2, random(64)], [3, now + 60]]),
    ]]])), now)).rejects.toMatchObject({ status: 409, code: "package_conflict" });
    expect(db.prepare("SELECT COUNT(*) AS cnt FROM key_packages WHERE package_ref = ?")
      .get(toHex(freshRef)).cnt).toBe(0);
    const claimBody = encodeCbor(new Map([[1, bob.device], [2, requestId]]));
    const firstClaim = await handlePackageClaim(env, alice.session, claimBody, now);
    expect(decodeCborIntMap(firstClaim).get(1)).toEqual(packageBytes);
    await expect(handlePackagesUpload(env, bob.session, encodeCbor(new Map([[1, [new Map([
      [1, packageRef], [2, packageBytes], [3, now + 60],
    ])]]])), now)).resolves.toBeInstanceOf(Uint8Array);
    await expect(handlePackagesUpload(env, bob.session, encodeCbor(new Map([[1, [new Map([
      [1, packageRef], [2, random(64)], [3, now + 60],
    ])]]])), now)).rejects.toMatchObject({ status: 409, code: "package_conflict" });
    expect(db.prepare("SELECT COUNT(*) AS cnt FROM key_packages WHERE device_id = ? AND claimed_at IS NULL")
      .get(toHex(bob.device)).cnt).toBe(0);
    const retry = await handlePackageClaim(env, alice.session, claimBody, now + 1);
    expect(decodeCborIntMap(retry).get(1)).toEqual(packageBytes);
    await expect(handlePackageClaim(env, alice.session, claimBody, now + 61))
      .rejects.toMatchObject({ status: 404, code: "no_packages" });
  } finally {
    db.close();
  }
});

async function seedAccount(db, handle, account, device, servicePub, now) {
  db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?, 0)").run(
    toHex(account), handle, new Uint8Array(32), new Uint8Array(32), now
  );
  db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(
    toHex(device), toHex(account), servicePub, new Uint8Array(32), new Uint8Array(32), now
  );
}

it("parallel guesses stop at the lock instead of all being checked", async () => {
  const db = new DatabaseSync(":memory:");
  try {
    loadDirectory(db);
    const now = 1700000000;
    const random = n => crypto.getRandomValues(new Uint8Array(n));
    const account = random(32), device = random(16), salt = random(PASSWORD_SALT_BYTES), passwordKey = random(32);
    const service = await crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
    await seedAccount(db, "alice", account, device,
      new Uint8Array(await crypto.subtle.exportKey("raw", service.publicKey)), now);
    db.prepare("INSERT INTO password_credentials VALUES (?, ?, ?, ?, ?)").run(
      toHex(account), salt, PASSWORD_ITERATIONS, await passwordVerifier(salt, PASSWORD_ITERATIONS, passwordKey), now
    );
    const env = { YINWYR_ACCOUNTS: directory(db) };
    const attempt = async (key, at) => {
      const start = decodeCborIntMap(await handleAuthStart(new Request("https://yinwyr.test"), env,
        encodeCbor(new Map([[1, "login"], [2, account]])), at));
      const transcript = encodeCbor(["yinwyr-password-login-v1", start.get(2), account, device, start.get(1)]);
      const signature = new Uint8Array(await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, service.privateKey, transcript));
      return encodeCbor(new Map([[1, start.get(1)], [2, account], [3, device], [4, key], [5, signature]]));
    };
    const bodies = [];
    for (let i = 0; i < 12; i++) bodies.push(await attempt(random(32), now));
    const statuses = (await Promise.allSettled(bodies.map(body => handlePasswordSignIn(env, body, now))))
      .map(result => result.status === "rejected" ? result.reason.status : 200);
    expect(statuses.filter(status => status === 401)).toHaveLength(5);
    expect(statuses.filter(status => status === 429)).toHaveLength(7);
    await expect(handlePasswordSignIn(env, await attempt(passwordKey, now + 31), now + 31)).resolves.toBeInstanceOf(Uint8Array);
    expect(db.prepare("SELECT count(*) AS n FROM password_limits").get().n).toBe(0);
  } finally {
    db.close();
  }
});

it("a KeyPackage claim retry belongs to the account that made it", async () => {
  const db = new DatabaseSync(":memory:");
  try {
    loadDirectory(db);
    const now = 1700000000;
    const random = n => crypto.getRandomValues(new Uint8Array(n));
    const session = async handle => {
      const account = random(32), device = random(16);
      await seedAccount(db, handle, account, device, random(65), now);
      return { device, session: { accountId: toHex(account), deviceId: toHex(device), scope: "linked", expiresAt: now + 3600 } };
    };
    const alice = await session("alice"), bob = await session("bob"), mallory = await session("mallory");
    const env = { YINWYR_ACCOUNTS: directory(db) };
    const packageBytes = random(64), requestId = random(16);
    await handlePackagesUpload(env, bob.session,
      encodeCbor(new Map([[1, [new Map([[1, random(32)], [2, packageBytes], [3, now + 600]])]]])), now);
    const body = encodeCbor(new Map([[1, bob.device], [2, requestId]]));
    expect(decodeCborIntMap(await handlePackageClaim(env, alice.session, body, now)).get(1)).toEqual(packageBytes);
    expect(decodeCborIntMap(await handlePackageClaim(env, alice.session, body, now + 1)).get(1)).toEqual(packageBytes);
    await expect(handlePackageClaim(env, mallory.session, body, now + 1))
      .rejects.toMatchObject({ status: 404, code: "no_packages" });
    await expect(handlePackageClaim(env, alice.session, encodeCbor(new Map([[1, bob.device], [2, random(8)]])), now + 1))
      .rejects.toMatchObject({ status: 400 });
  } finally {
    db.close();
  }
});

it("alpha device resets the password without a recovery phrase and rejects bad proofs or revoked devices", async () => {
  const db = new DatabaseSync(":memory:");
  try {
    loadDirectory(db);
    const now = 1700000000;
    const random = n => crypto.getRandomValues(new Uint8Array(n));
    const account = random(32), device = random(16), salt = random(PASSWORD_SALT_BYTES), oldKey = random(32);
    const newSalt = random(PASSWORD_SALT_BYTES), newKey = random(32);
    const pair = () => crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
    const pub = async key => new Uint8Array(await crypto.subtle.exportKey("raw", key.publicKey));
    const sign = async (key, data) => new Uint8Array(await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, key.privateKey, data));
    const service = await pair(), rogue = await pair();
    const admin = await crypto.subtle.generateKey("ML-DSA-44", true, ["sign", "verify"]);
    const adminPub = new Uint8Array(await crypto.subtle.exportKey("raw-public", admin.publicKey));
    const signAdmin = async data => new Uint8Array(await crypto.subtle.sign("ML-DSA-44", admin.privateKey, data));

    db.prepare("INSERT INTO accounts VALUES (?, 'alice', ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?, 0)").run(
      toHex(account), random(32), adminPub, now
    );
    db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(
      toHex(device), toHex(account), await pub(service), random(32), random(32), now
    );
    db.prepare("INSERT INTO password_credentials VALUES (?, ?, ?, ?, ?)").run(
      toHex(account), salt, PASSWORD_ITERATIONS, await passwordVerifier(salt, PASSWORD_ITERATIONS, oldKey), now
    );

    const closed = [];
    const env = {
      YINWYR_ACCOUNTS: directory(db),
      YINWYR_INBOX: { idFromName: name => name, get: id => ({ fetch: async () => { closed.push(id); return new Response(null, { status: 204 }); } }) },
    };
    const request = new Request("https://yinwyr.test");
    const binding = await sha384(encodeCbor(["yinwyr-alpha-password-reset-v1", account, device, newSalt, PASSWORD_ITERATIONS, newKey]));

    async function resetBody({ adminSig, deviceSig, deviceKey = service } = {}) {
      const start = decodeCborIntMap(await handleAuthStart(request, env,
        encodeCbor(new Map([[1, "reset-alpha"], [2, account], [3, binding]])), now));
      const nonce = start.get(2);
      const aSig = adminSig ?? await signAdmin(encodeCbor(["yinwyr-alpha-password-reset-admin-v1", nonce, binding]));
      const dSig = deviceSig ?? await sign(deviceKey, encodeCbor(["yinwyr-alpha-password-reset-device-v1", nonce, binding]));
      return encodeCbor(new Map([[1, start.get(1)], [2, account], [3, device], [4, newKey],
        [5, newSalt], [6, PASSWORD_ITERATIONS], [7, aSig], [8, dSig]]));
    }

    await expect(handleAlphaPasswordReset(env, await resetBody({ adminSig: random(2420) }), now))
      .rejects.toMatchObject({ status: 401 });
    await expect(handleAlphaPasswordReset(env, await resetBody({ deviceKey: rogue }), now))
      .rejects.toMatchObject({ status: 401 });

    // Seed an existing session that must be invalidated by the reset.
    db.prepare("INSERT INTO sessions VALUES ('old-session', ?, ?, 'linked', ?)").run(
      toHex(account), toHex(device), now + 900
    );
    const valid = await resetBody();
    const session = decodeCborIntMap(await handleAlphaPasswordReset(env, valid, now));
    expect(session.get(2)).toBe("linked");
    expect(db.prepare("SELECT COUNT(*) AS n FROM sessions WHERE token_hash = 'old-session'").get().n).toBe(0);
    expect(closed.length).toBeGreaterThan(0);

    // Challenge replay fails.
    await expect(handleAlphaPasswordReset(env, valid, now)).rejects.toMatchObject({ status: 401 });

    // New password signs in; old password fails.
    async function signInBody(keyBytes) {
      const start = decodeCborIntMap(await handleAuthStart(request, env,
        encodeCbor(new Map([[1, "login"], [2, account]])), now));
      const transcript = encodeCbor(["yinwyr-password-login-v1", start.get(2), account, device, start.get(1)]);
      return encodeCbor(new Map([[1, start.get(1)], [2, account], [3, device], [4, keyBytes], [5, await sign(service, transcript)]]));
    }
    await expect(handlePasswordSignIn(env, await signInBody(oldKey), now)).rejects.toMatchObject({ status: 401 });
    await expect(handlePasswordSignIn(env, await signInBody(newKey), now)).resolves.toBeInstanceOf(Uint8Array);

    // Revoked device cannot reset the password even with the admin key.
    db.exec("UPDATE devices SET is_revoked = 1");
    await expect(handleAlphaPasswordReset(env, await resetBody(), now)).rejects.toMatchObject({ status: 401 });
  } finally {
    db.close();
  }
});
