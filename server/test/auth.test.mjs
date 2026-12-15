import { readFileSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import { handleAuthStart, handleAuthFinish, requireSession } from "../src/auth.js";
import { encodeCbor, decodeCborIntMap } from "../src/cbor.js";
import { base64UrlEncode, sha256, toHex } from "../src/crypto.js";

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
  };
}

it("binds assertions to an enrolled credential, consumes challenges once and checks revocation", async () => {
  const db = new DatabaseSync(":memory:");
  try {
    for (const file of ["0001_accounts.sql", "0002_credentials.sql"]) {
      db.exec(readFileSync(new URL("../migrations/" + file, import.meta.url), "utf8"));
    }
    const rp = "yinwyr.test";
    const env = { YINWYR_RP_ID: rp, YINWYR_ACCOUNTS: directory(db) };
    const now = 1700000000;
    const random = n => crypto.getRandomValues(new Uint8Array(n));
    const account = random(32), device = random(16), credential = random(32);
    const pair = () => crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
    const pub = async key => new Uint8Array(await crypto.subtle.exportKey("raw", key.publicKey));
    const sign = async (key, data) => new Uint8Array(await crypto.subtle.sign(
      { name: "ECDSA", hash: "SHA-256" }, key.privateKey, data
    ));
    const passkey = await pair(), service = await pair();
    db.prepare("INSERT INTO accounts VALUES (?, 'alice', ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?)").run(
      toHex(account), random(32), random(32), now
    );
    db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(
      toHex(device), toHex(account), await pub(service), random(32), random(32), now
    );
    db.prepare("INSERT INTO passkeys VALUES (?, ?, ?, 0)").run(
      toHex(await sha256(credential)), toHex(account), await pub(passkey)
    );

    async function assertion(key) {
      const start = await handleAuthStart(new Request("https://" + rp), env,
        encodeCbor(new Map([[1, "login"], [2, account]])), now);
      const challenge = decodeCborIntMap(start);
      const nonce = challenge.get(2);
      const encoder = new TextEncoder();
      const data = encoder.encode(JSON.stringify({
        type: "webauthn.get", origin: "https://" + rp, challenge: base64UrlEncode(nonce)
      }));
      const auth = new Uint8Array(37);
      auth.set(await sha256(encoder.encode(rp)));
      auth[32] = 5;
      const signature = await sign(key, new Uint8Array([...auth, ...await sha256(data)]));
      return encodeCbor(new Map([
        [1, challenge.get(1)], [2, credential], [3, await pub(key)], [4, auth], [5, data],
        [6, signature], [7, account], [8, device], [9, await sign(service, nonce)]
      ]));
    }

    await expect(handleAuthFinish(env, await assertion(await pair()), now)).rejects.toMatchObject({ status: 401 });
    expect(db.prepare("SELECT count(*) AS n FROM sessions").get().n).toBe(0);
    const body = await assertion(passkey);
    const result = decodeCborIntMap(await handleAuthFinish(env, body, now));
    expect(result.get(2)).toBe("linked");
    await expect(handleAuthFinish(env, body, now)).rejects.toMatchObject({ status: 401 });
    const request = new Request("https://" + rp, { headers: { Authorization: "Bearer " + result.get(1) } });
    await expect(requireSession(request, env, now)).resolves.toMatchObject({ deviceId: toHex(device) });
    db.exec("UPDATE devices SET is_revoked = 1");
    await expect(requireSession(request, env, now)).rejects.toMatchObject({ status: 403 });
  } finally {
    db.close();
  }
});
