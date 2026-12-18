import { readFileSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import { handleAuthStart, handlePasswordSignIn, handlePasswordReset, handleDeviceSession, requireSession } from "../src/auth.js";
import { encodeCbor, decodeCborIntMap } from "../src/cbor.js";
import { base64UrlEncode, sha256, sha384, toHex } from "../src/crypto.js";
import { PASSWORD_ITERATIONS, PASSWORD_SALT_BYTES, passwordVerifier } from "../src/password.js";

function directory(db) {
  return {
    prepare(sql) {
      const statement = db.prepare(sql);
      return {
        bind(...args) {
          return {
            first: () => statement.get(...args),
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
    "0008_sibling_capabilities.sql", "0009_session_expiry_index.sql", "0010_password_auth.sql", "0011_calls.sql"]) {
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
    db.prepare("INSERT INTO accounts VALUES (?, 'alice', ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?)").run(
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
    const renewStart = decodeCborIntMap(await handleAuthStart(request, env,
      encodeCbor(new Map([[1, "device"], [2, account]])), now));
    const renewTranscript = encodeCbor(["yinwyr-device-session-v1", renewStart.get(2), account, device, renewStart.get(1)]);
    const renewBody = encodeCbor(new Map([[1, renewStart.get(1)], [2, account], [3, device],
      [4, await sign(service, renewTranscript)]]));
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

    db.prepare("INSERT INTO accounts VALUES (?, 'alice', ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?)").run(
      toHex(account), recoveryPub, random(32), now
    );
    db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(
      toHex(device), toHex(account), await pub(service), random(32), random(32), now
    );
    db.prepare("INSERT INTO password_credentials VALUES (?, ?, ?, ?, ?)").run(
      toHex(account), salt, PASSWORD_ITERATIONS, await passwordVerifier(salt, PASSWORD_ITERATIONS, oldKey), now
    );

    const env = { YINWYR_ACCOUNTS: directory(db), YINWYR_ENABLE_RECOVERY: "true" };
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
    const reset = decodeCborIntMap(await handlePasswordReset(env, body, now));
    expect(reset.get(2)).toBe("linked");
    await expect(handlePasswordReset(env, body, now)).rejects.toMatchObject({ status: 401 });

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