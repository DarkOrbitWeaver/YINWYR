import { readFileSync, mkdirSync, mkdtempSync, rmSync } from "node:fs";
import { createHash, randomBytes } from "node:crypto";
import { resolve } from "node:path";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";
import { expect, it } from "vitest";
import { encodeCbor } from "../src/cbor.ts";

it("re-arms the mailbox alarm and moves it earlier for shorter-lived items", async () => {
  const bundle = await build({
    stdin: {
      contents: `
        import { InboxMailbox } from "./src/inbox.ts";

        export class TestInbox extends InboxMailbox {
          async fetch(request) {
            const url = new URL(request.url);
            if (url.pathname === "/inspect") {
              const alarm = await this.ctx.storage.getAlarm();
              const items = this.ctx.storage.sql.exec("SELECT COUNT(*) AS count FROM inbox_items").one().count;
              const dedup = this.ctx.storage.sql.exec("SELECT COUNT(*) AS count FROM delivery_dedup").one().count;
              return Response.json({ alarm, items, dedup });
            }
            if (url.pathname === "/run-alarm") {
              await this.ctx.storage.deleteAlarm();
              await this.alarm();
              return new Response("ok");
            }
            if (url.pathname === "/expire-items") {
              this.ctx.storage.sql.exec("UPDATE inbox_items SET expires_at = 0");
              return new Response("ok");
            }
            if (url.pathname === "/clear-dedup") {
              this.ctx.storage.sql.exec("DELETE FROM delivery_dedup");
              return new Response("ok");
            }
            return super.fetch(request);
          }
        }

        export default { fetch() { return new Response("not found", { status: 404 }); } };
      `,
      resolveDir: resolve("."),
      sourcefile: "inbox-alarm-fixture.ts",
    },
    bundle: true, format: "esm", write: false, external: ["cloudflare:workers"],
  });
  mkdirSync(resolve("../artifacts"), { recursive: true });
  const storage = mkdtempSync(resolve("../artifacts/yw-inbox-"));
  const options = await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0, workers: [{
      name: "yw-inbox", modules: true, script: bundle.outputFiles[0].text,
      compatibilityDate: "2026-12-01",
      durableObjects: { YINWYR_INBOX: { className: "TestInbox", useSQLite: true, unsafeUniqueKey: "yw-inbox" } },
    }],
  });
  const worker = new Miniflare({ ...options, resourcePersistencePath: storage });
  try {
    const namespace = await worker.getDurableObjectNamespace("YINWYR_INBOX", "yw-inbox");
    const mailbox = namespace.get(namespace.idFromName("device-one"));
    const capability = randomBytes(32);
    const capabilityHash = createHash("sha256").update(capability).digest("hex");
    const ciphertext = randomBytes(64);
    const digest = createHash("sha384").update(ciphertext).digest();
    const now = Math.floor(Date.now() / 1000);
    const put = (expiresAt) => mailbox.fetch("https://test/put", {
      method: "POST",
      headers: { "Content-Type": "application/cbor", "X-Write-Cap-Hash": capabilityHash },
      body: encodeCbor(new Map([
        [1, randomBytes(16)],
        [2, capability],
        [3, randomBytes(16)],
        [4, ciphertext],
        [5, digest],
        [6, expiresAt],
      ])),
    });
    const inspect = async () => (await mailbox.fetch("https://test/inspect")).json();

    const firstExpiry = now + 600;
    expect((await put(firstExpiry)).status).toBe(200);
    let state = await inspect();
    expect(state.items).toBe(1);
    expect(state.alarm).not.toBeNull();
    expect(Math.abs(state.alarm - firstExpiry * 1000)).toBeLessThan(5000);

    const shorterExpiry = now + 120;
    expect((await put(shorterExpiry)).status).toBe(200);
    state = await inspect();
    expect(state.items).toBe(2);
    expect(Math.abs(state.alarm - shorterExpiry * 1000)).toBeLessThan(5000);

    expect((await mailbox.fetch("https://test/expire-items")).status).toBe(200);
    expect((await mailbox.fetch("https://test/run-alarm")).status).toBe(200);
    state = await inspect();
    expect(state.items).toBe(0);
    expect(state.dedup).toBe(2);
    expect(state.alarm).not.toBeNull();
    expect(state.alarm).toBeGreaterThan(Date.now() + 6 * 24 * 3600 * 1000);

    expect((await mailbox.fetch("https://test/clear-dedup")).status).toBe(200);
    expect((await mailbox.fetch("https://test/run-alarm")).status).toBe(200);
    state = await inspect();
    expect(state).toEqual({ alarm: null, items: 0, dedup: 0 });
  } finally {
    await worker.dispose();
    rmSync(storage, { recursive: true, force: true });
  }
}, 30000);