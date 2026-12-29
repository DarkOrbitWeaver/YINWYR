import { mkdirSync, mkdtempSync, rmSync } from "node:fs";
import { createHash, randomBytes } from "node:crypto";
import { resolve } from "node:path";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";
import { expect, it } from "vitest";
import { encodeCbor, decodeCborIntMap } from "../src/cbor.ts";

// Defensive regression for the mailbox put path: expiries must be safe integers,
// and a duplicate delivery must return the originally accepted sequence (0 for
// legacy dedup rows) rather than a fabricated constant.
it("rejects non-integer expiries and returns the truthful dedup sequence", async () => {
  const bundle = await build({
    stdin: {
      contents: `
        import { InboxMailbox } from "./src/inbox.ts";
        export class TestInbox extends InboxMailbox {
          async fetch(request) {
            const url = new URL(request.url);
            if (url.pathname === "/reset-dedup-sequence") {
              this.ctx.storage.sql.exec("UPDATE delivery_dedup SET sequence = 0");
              return new Response("ok");
            }
            return super.fetch(request);
          }
        }
        export default { fetch() { return new Response("not found", { status: 404 }); } };
      `,
      resolveDir: resolve("."),
      sourcefile: "inbox-put-hardening-fixture.ts",
    },
    bundle: true, format: "esm", write: false, external: ["cloudflare:workers"],
  });
  mkdirSync(resolve("../artifacts"), { recursive: true });
  const storage = mkdtempSync(resolve("../artifacts/yw-inbox-put-"));
  const options = await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0, workers: [{
      name: "yw-inbox-put", modules: true, script: bundle.outputFiles[0].text,
      compatibilityDate: "2026-12-01",
      durableObjects: { YINWYR_INBOX: { className: "TestInbox", useSQLite: true, unsafeUniqueKey: "yw-inbox-put" } },
    }],
  });
  const worker = new Miniflare({ ...options, resourcePersistencePath: storage });
  try {
    const namespace = await worker.getDurableObjectNamespace("YINWYR_INBOX", "yw-inbox-put");
    const mailbox = namespace.get(namespace.idFromName("device-one"));
    const capability = randomBytes(32);
    const capabilityHash = createHash("sha256").update(capability).digest("hex");
    const now = Math.floor(Date.now() / 1000);

    const put = (deliveryId, ciphertext, expiresAt) => mailbox.fetch("https://test/put", {
      method: "POST",
      headers: { "Content-Type": "application/cbor", "X-Write-Cap-Hash": capabilityHash },
      body: encodeCbor(new Map([
        [1, randomBytes(16)],
        [2, capability],
        [3, deliveryId],
        [4, ciphertext],
        [5, createHash("sha384").update(ciphertext).digest()],
        [6, expiresAt],
      ])),
    });
    const seqOf = async (response) =>
      decodeCborIntMap(new Uint8Array(await response.arrayBuffer())).get(1);

    // Unsafe-integer and non-number expiries are rejected as invalid, not stored as
    // NULL fences or surfaced as a 500. (Fractional expiries are additionally blocked
    // upstream by the integer-only CBOR codec, so they cannot be encoded here.)
    for (const badExpiry of [2 ** 53, "soon"]) {
      expect((await put(randomBytes(16), randomBytes(64), badExpiry)).status).toBe(400);
    }

    const deliveryId = randomBytes(16);
    const ciphertext = randomBytes(64);
    const accepted = await put(deliveryId, ciphertext, now + 600);
    expect(accepted.status).toBe(200);
    const acceptedSeq = await seqOf(accepted);
    expect(acceptedSeq).toBeGreaterThanOrEqual(1);

    // Duplicate returns the same accepted sequence, not a fabricated 1.
    const duplicate = await put(deliveryId, ciphertext, now + 600);
    expect(duplicate.status).toBe(200);
    expect(await seqOf(duplicate)).toBe(acceptedSeq);

    // Same delivery_id with different ciphertext is still a conflict.
    expect((await put(deliveryId, randomBytes(64), now + 600)).status).toBe(409);

    // Legacy dedup rows predating the sequence column report 0.
    expect((await mailbox.fetch("https://test/reset-dedup-sequence")).status).toBe(200);
    const legacy = await put(deliveryId, ciphertext, now + 600);
    expect(legacy.status).toBe(200);
    expect(await seqOf(legacy)).toBe(0);
  } finally {
    await worker.dispose();
    rmSync(storage, { recursive: true, force: true });
  }
}, 30000);
