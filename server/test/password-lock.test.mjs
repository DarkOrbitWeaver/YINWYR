import { readFileSync, readdirSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import { handleAuthStart, handlePasswordReset, handlePasswordSignIn } from "../src/auth.js";
import { decodeCborIntMap, encodeCbor } from "../src/cbor.js";
import { sha384, toHex } from "../src/crypto.js";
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
  };
}

it("a stranger without the device key cannot lock an account out", async () => {
  const db = new DatabaseSync(":memory:");
  const dir = new URL("../migrations/", import.meta.url);
  for (const file of readdirSync(dir).filter(name => name.endsWith(".sql")).sort())
    db.exec(readFileSync(new URL(file, dir), "utf8"));
  const now = 1700000000;
  const random = n => crypto.getRandomValues(new Uint8Array(n));
  const account = random(32), device = random(16), salt = random(PASSWORD_SALT_BYTES), passwordKey = random(32);
  const service = await crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
  db.prepare("INSERT INTO accounts VALUES (?, 'alice', ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?, 0)")
    .run(toHex(account), random(1312), random(32), now);
  db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(toHex(device), toHex(account),
    new Uint8Array(await crypto.subtle.exportKey("raw", service.publicKey)), random(32), random(32), now);
  db.prepare("INSERT INTO password_credentials VALUES (?, ?, ?, ?, ?)").run(toHex(account), salt, PASSWORD_ITERATIONS,
    await passwordVerifier(salt, PASSWORD_ITERATIONS, passwordKey), now);
  const env = { YINWYR_ACCOUNTS: directory(db), YINWYR_ENABLE_RECOVERY: "true" };
  const start = async (...fields) => decodeCborIntMap(await handleAuthStart(
    new Request("https://yinwyr.test", { headers: { "CF-Connecting-IP": toHex(random(4)) } }), env,
    encodeCbor(new Map(fields.map((value, index) => [index + 1, value]))), now));

  for (let i = 0; i < 12; i++) {
    // Half of the guesses even name the right device; none can sign for it.
    const challenge = await start("login", account);
    const guess = new Map([[1, challenge.get(1)], [2, account], [3, i % 2 ? device : random(16)], [4, random(32)], [5, random(64)]]);
    await expect(handlePasswordSignIn(env, encodeCbor(guess), now)).rejects.toMatchObject({ status: 401 });

    const newSalt = random(PASSWORD_SALT_BYTES), newKey = random(32);
    const binding = await sha384(encodeCbor(["yinwyr-password-reset-v1", account, device, newSalt, PASSWORD_ITERATIONS, newKey]));
    const reset = await start("reset", account, binding);
    await expect(handlePasswordReset(env, encodeCbor(new Map([[1, reset.get(1)], [2, account], [3, device], [4, newKey],
      [5, newSalt], [6, PASSWORD_ITERATIONS], [7, random(2420)], [8, random(64)]])), now)).rejects.toMatchObject({ status: 401 });
  }

  const challenge = await start("login", account);
  const proof = new Uint8Array(await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, service.privateKey,
    encodeCbor(["yinwyr-password-login-v1", challenge.get(2), account, device, challenge.get(1)])));
  const session = await handlePasswordSignIn(env, encodeCbor(new Map([[1, challenge.get(1)], [2, account], [3, device],
    [4, passwordKey], [5, proof]])), now);
  expect(decodeCborIntMap(session).get(2)).toBe("linked");
});
