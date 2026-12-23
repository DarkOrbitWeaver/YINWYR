import { mkdirSync, mkdtempSync, rmSync } from "node:fs";
import { createHash, randomBytes } from "node:crypto";
import { resolve } from "node:path";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";
import { expect, it } from "vitest";
import { decodeCbor, encodeCbor } from "../src/cbor.ts";

it("keeps an introduction mailbox made by an earlier deploy working", async () => {
  const bundle = await build({
    stdin: {
      contents: `
        import { IntroductionMailbox } from "./src/introductions.ts";

        export class OldMailbox extends IntroductionMailbox {
          async fetch(request) {
            if (new URL(request.url).pathname !== "/make-old") return super.fetch(request);
            this.ctx.storage.sql.exec(\`
              CREATE TABLE introductions (delivery_id TEXT PRIMARY KEY, sender_id TEXT NOT NULL, record BLOB NOT NULL,
                digest BLOB NOT NULL, expires_at INTEGER NOT NULL, created_at INTEGER NOT NULL);
              CREATE INDEX introduction_sender ON introductions(sender_id);\`);
            this.ctx.storage.sql.exec("INSERT INTO introductions VALUES(?, ?, ?, ?, ?, ?)",
              "aa".repeat(16), "bb".repeat(32), new Uint8Array(8), new Uint8Array(48), Math.floor(Date.now() / 1000) + 600, 1);
            return new Response("ok");
          }
        }

        export default { fetch() { return new Response("not found", { status: 404 }); } };
      `,
      resolveDir: resolve("."), sourcefile: "introduction-schema-fixture.ts",
    },
    bundle: true, format: "esm", write: false, external: ["cloudflare:workers"],
  });
  mkdirSync(resolve("../artifacts"), { recursive: true });
  const storage = mkdtempSync(resolve("../artifacts/yw-intro-"));
  const options = await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0, workers: [{
      name: "yw-intro", modules: true, script: bundle.outputFiles[0].text,
      compatibilityDate: "2026-12-01",
      durableObjects: { YINWYR_INTRODUCTIONS: { className: "OldMailbox", useSQLite: true, unsafeUniqueKey: "yw-intro" } },
    }],
  });
  const worker = new Miniflare({ ...options, resourcePersistencePath: storage });
  try {
    const namespace = await worker.getDurableObjectNamespace("YINWYR_INTRODUCTIONS", "yw-intro");
    const mailbox = namespace.get(namespace.idFromName("someone"));
    const post = (path, body = new Uint8Array([0xa0]), headers = {}) =>
      mailbox.fetch("https://test" + path, { method: "POST", body, headers });
    expect((await post("/make-old")).status).toBe(200);

    const record = randomBytes(32);
    const put = await post("/put", encodeCbor(new Map([
      [1, randomBytes(32)], [2, randomBytes(16)], [3, createHash("sha384").update(record).digest()],
      [4, Math.floor(Date.now() / 1000) + 600], [5, record],
    ])), { "X-Account": "cc".repeat(32), "X-Device": "dd".repeat(16) });
    expect(put.status).toBe(200);
    const list = await post("/list");
    expect(list.status).toBe(200);
    expect(decodeCbor(new Uint8Array(await list.arrayBuffer()))).toHaveLength(2);
  } finally {
    await worker.dispose();
    rmSync(storage, { recursive: true, force: true });
  }
}, 60_000);
