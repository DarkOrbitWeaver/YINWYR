import { expect, it } from "vitest";
import { build } from "esbuild";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { readFileSync } from "node:fs";
import { decodeCborIntMap, encodeCbor } from "../src/cbor.ts";

it("rejects a longer forked log signed by a retired admin key after TransferAdmin", async () => {
  const makeKey = () => crypto.subtle.generateKey("ML-DSA-44", true, ["sign", "verify"]);
  const pub = async key => new Uint8Array(await crypto.subtle.exportKey("raw-public", key.publicKey));
  const [recovery, adminA, adminB, witnessKey] = await Promise.all([makeKey(), makeKey(), makeKey(), makeKey()]);
  const [recPub, pubA, pubB] = await Promise.all([pub(recovery), pub(adminA), pub(adminB)]);
  const seed = Buffer.from(await crypto.subtle.exportKey("raw-seed", witnessKey.privateKey)).toString("base64");
  const header = encodeCbor(new Map([[1, -48], [2, [-65537, -65538]], [-65537, 1001], [-65538, 1]]));
  const account = new Uint8Array(32).fill(0x42);
  const aad = Buffer.concat([Buffer.from("yinwyr-control-v1"), account]);

  async function signRecord(signer, entries) {
    const payload = encodeCbor(new Map(entries));
    const sig = new Uint8Array(await crypto.subtle.sign("ML-DSA-44", signer.privateKey,
      encodeCbor(["Signature1", header, new Uint8Array(aad), payload])));
    return new Uint8Array([0xd2, ...encodeCbor([header, new Map(), payload, sig])]);
  }

  const genesis = await signRecord(recovery, [
    [1, 1], [2, account], [3, 1], [4, 0], [5, new Uint8Array()],
    [6, 1], [7, recPub], [8, pubA], [14, false], [15, 0], [16, 0],
  ]);
  const genesisDigest = new Uint8Array(await crypto.subtle.digest("SHA-384", genesis));

  const acceptMsg = encodeCbor(new Map([[1, "yinwyr-admin-accept-v1"], [2, account], [3, 1], [4, 1], [5, genesisDigest]]));
  const acceptSig = new Uint8Array(await crypto.subtle.sign("ML-DSA-44", adminB.privateKey, acceptMsg));
  const transfer = await signRecord(adminA, [
    [1, 4], [2, account], [3, 1], [4, 1], [5, genesisDigest],
    [6, 1], [7, recPub], [8, pubA], [12, pubB], [13, acceptSig],
  ]);
  const transferDigest = new Uint8Array(await crypto.subtle.digest("SHA-384", transfer));

  // Fork signed by old adminA from genesis, intentionally longer (seq 2 > seq 1).
  const fork1 = await signRecord(adminA, [
    [1, 5], [2, account], [3, 1], [4, 1], [5, genesisDigest],
    [6, 1], [7, recPub], [8, pubA],
  ]);
  const fork1Digest = new Uint8Array(await crypto.subtle.digest("SHA-384", fork1));
  const fork2 = await signRecord(adminA, [
    [1, 5], [2, account], [3, 1], [4, 2], [5, fork1Digest],
    [6, 1], [7, recPub], [8, pubA],
  ]);
  const fork2Digest = new Uint8Array(await crypto.subtle.digest("SHA-384", fork2));

  let activeLog = [genesis, transfer];
  const script = await build({ entryPoints: ["witness/src/index.ts"], bundle: true, format: "esm", write: false });
  const options = await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0,
    workers: [{
      name: "witness-fork-check", modules: true, script: script.outputFiles[0].text,
      compatibilityDate: "2026-12-01", compatibilityFlags: ["webcrypto_modern_algorithms"],
      bindings: { YINWYR_MAIN_ORIGIN: "https://directory.test", YINWYR_WITNESS_SEED_B64: seed },
      d1Databases: { YINWYR_WITNESS_DB: "witness-fork-db" },
      ratelimits: { YINWYR_WITNESS_BURST: { namespace_id: "20261227", simple: { limit: 60, period: 10 } } },
      outboundService: async () => new Response(encodeCbor(new Map([[1, activeLog], [2, activeLog.length], [3, 0]]))),
    }],
  });
  const worker = new Miniflare(options);
  try {
    const db = await worker.getD1Database("YINWYR_WITNESS_DB", "witness-fork-check");
    const migration = readFileSync(new URL("../witness/migrations/0001_witness.sql", import.meta.url), "utf8");
    await db.prepare(migration.trim()).run();

    const ask = head => worker.dispatchFetch("https://witness.test/v1/witness/head", {
      method: "POST",
      headers: { "Content-Type": "application/cbor", "CF-Connecting-IP": "192.0.2.5" },
      body: encodeCbor(new Map([[1, account], [2, head], [3, new Uint8Array(16).fill(9)]])),
    });

    // Honest TransferAdmin head is accepted and recorded.
    expect((await ask(transferDigest)).status).toBe(200);

    // Longer fork from genesis signed by retired adminA must be rejected (409 conflict).
    activeLog = [genesis, fork1, fork2];
    const forked = await ask(fork2Digest);
    expect(forked.status).toBe(409);

    const row = await db.prepare("SELECT sequence, head_digest FROM witness_heads WHERE account_id = ?")
      .bind(Buffer.from(account).toString("hex")).first();
    expect(row.sequence).toBe(1);
    expect(row.head_digest).toBe(Buffer.from(transferDigest).toString("hex"));
  } finally {
    await worker.dispose();
  }
});
