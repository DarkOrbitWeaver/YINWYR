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

it("binds assertions to an enrolled credential, consumes challenges once, enforces device PoP and checks revocation", async () => {
  const db = new DatabaseSync(":memory:");
  try {
    for (const file of ["0001_accounts.sql", "0002_credentials.sql", "0003_pop_nonces.sql", "0004_enrollment.sql","0005_link_credentials.sql","0006_mailbox_capabilities.sql","0007_group_order.sql","0008_sibling_capabilities.sql"]) {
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
    const passkey = await pair(), service = await pair(), rogueService = await pair();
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

    const token = result.get(1);
    const reqBody = new Uint8Array([1, 2, 3, 4]);
    const url = "https://" + rp + "/v1/inbox/pull";

    // Missing PoP fails closed
    await expect(requireSession(new Request(url, { method: "POST", headers: { Authorization: "Bearer " + token } }), env, now, true, reqBody))
      .rejects.toMatchObject({ status: 401 });

    // Valid PoP succeeds
    const n1 = toHex(random(16));
    const pop1 = await buildPopHeader(service, "POST", "/v1/inbox/pull", now, n1, reqBody, token);
    await expect(requireSession(new Request(url, {
      method: "POST",
      headers: { Authorization: "Bearer " + token, "X-Yinwyr-Proof": pop1 }
    }), env, now, true, reqBody)).resolves.toMatchObject({ deviceId: toHex(device) });

    // Replay of same nonce fails closed
    await expect(requireSession(new Request(url, {
      method: "POST",
      headers: { Authorization: "Bearer " + token, "X-Yinwyr-Proof": pop1 }
    }), env, now, true, reqBody)).rejects.toMatchObject({ status: 401 });

    // Tampered body or wrong path fails closed
    const n2 = toHex(random(16));
    const pop2 = await buildPopHeader(service, "POST", "/v1/inbox/pull", now, n2, reqBody, token);
    await expect(requireSession(new Request(url, {
      method: "POST",
      headers: { Authorization: "Bearer " + token, "X-Yinwyr-Proof": pop2 }
    }), env, now, true, new Uint8Array([9, 9]))).rejects.toMatchObject({ status: 401 });

    // Wrong key fails closed
    const n3 = toHex(random(16));
    const badPop = await buildPopHeader(rogueService, "POST", "/v1/inbox/pull", now, n3, reqBody, token);
    await expect(requireSession(new Request(url, {
      method: "POST",
      headers: { Authorization: "Bearer " + token, "X-Yinwyr-Proof": badPop }
    }), env, now, true, reqBody)).rejects.toMatchObject({ status: 401 });

    // Stale timestamp fails closed
    const n4 = toHex(random(16));
    const stalePop = await buildPopHeader(service, "POST", "/v1/inbox/pull", now - 120, n4, reqBody, token);
    await expect(requireSession(new Request(url, {
      method: "POST",
      headers: { Authorization: "Bearer " + token, "X-Yinwyr-Proof": stalePop }
    }), env, now, true, reqBody)).rejects.toMatchObject({ status: 401 });

    // Revoked device fails closed even with valid PoP
    db.exec("UPDATE devices SET is_revoked = 1");
    const n5 = toHex(random(16));
    const pop5 = await buildPopHeader(service, "POST", "/v1/inbox/pull", now, n5, reqBody, token);
    await expect(requireSession(new Request(url, {
      method: "POST",
      headers: { Authorization: "Bearer " + token, "X-Yinwyr-Proof": pop5 }
    }), env, now, true, reqBody)).rejects.toMatchObject({ status: 403 });
  } finally {
    db.close();
  }
});