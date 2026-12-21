import { mkdirSync, mkdtempSync, rmSync } from "node:fs";
import { resolve } from "node:path";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";
import { expect, it } from "vitest";

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const waitForAsync = async (predicate, timeoutMs) => {
  const end = Date.now() + timeoutMs;
  while (Date.now() < end) {
    if (await predicate()) return true;
    await sleep(20);
  }
  return await predicate();
};

it("bounds wake sockets by session lease and closes them on disconnect", async () => {
  const bundle = await build({
    stdin: {
      contents: `
        import { InboxMailbox } from "./src/inbox.ts";
        export class TestInbox extends InboxMailbox {
          async fetch(request) {
            if (new URL(request.url).pathname === "/inspect") {
              const sockets = this.ctx.getWebSockets();
              return Response.json({ count: sockets.length, states: sockets.map(socket => socket.readyState) });
            }
            return super.fetch(request);
          }
        }
        export default { fetch() { return new Response("not found", { status: 404 }); } };
      `,
      resolveDir: resolve("."),
      sourcefile: "socket-lease-fixture.ts",
    },
    bundle: true, format: "esm", write: false, external: ["cloudflare:workers"],
  });
  mkdirSync(resolve("../artifacts"), { recursive: true });
  const storage = mkdtempSync(resolve("../artifacts/yw-socket-"));
  const options = await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0, workers: [{
      name: "yw-socket", modules: true, script: bundle.outputFiles[0].text,
      compatibilityDate: "2026-12-01",
      durableObjects: { YINWYR_INBOX: { className: "TestInbox", useSQLite: true, unsafeUniqueKey: "yw-socket" } },
    }],
  });
  const worker = new Miniflare({ ...options, resourcePersistencePath: storage });
  try {
    const namespace = await worker.getDurableObjectNamespace("YINWYR_INBOX", "yw-socket");
    const mailbox = namespace.get(namespace.idFromName("device-one"));
    expect((await mailbox.fetch("https://test/socket", { headers: { Upgrade: "websocket" } })).status).toBe(401);

    let expires = Math.floor(Date.now() / 1000) + 1;
    while (expires * 1000 - Date.now() < 600) expires++;
    const lease = (seconds, token = "aa".repeat(32)) => ({
      Upgrade: "websocket",
      "X-Yinwyr-Session-Expires": String(seconds),
      "X-Yinwyr-Session-Token": token,
      "X-Yinwyr-Account": "bb".repeat(32),
      "X-Yinwyr-Device": "cc".repeat(16),
    });
    const first = await mailbox.fetch("https://test/socket", { headers: lease(expires) });
    expect(first.status).toBe(101);
    const socket = first.webSocket;
    let messages = 0;
    socket.accept();
    socket.addEventListener("message", () => messages++);
    expect((await mailbox.fetch("https://test/wake", { method: "POST" })).status).toBe(204);
    await sleep(80);
    expect(messages).toBe(1);

    await sleep(Math.max(0, expires * 1000 - Date.now() + 150));
    expect((await mailbox.fetch("https://test/wake", { method: "POST" })).status).toBe(204);
    const emptyAfterExpiry = await waitForAsync(async () => {
      const state = await (await mailbox.fetch("https://test/inspect")).json();
      return state.count === 0;
    }, 1000);
    expect(emptyAfterExpiry).toBe(true);
    expect(messages).toBe(1);

    const token = "ab".repeat(32);
    const second = await mailbox.fetch("https://test/socket", {
      headers: lease(Math.floor(Date.now() / 1000) + 60, token),
    });
    expect(second.status).toBe(101);
    const live = second.webSocket;
    live.accept();
    expect((await mailbox.fetch("https://test/disconnect", {
      method: "POST",
      headers: {
        "X-Yinwyr-Account": "bb".repeat(32),
        "X-Yinwyr-Device": "cc".repeat(16),
        "X-Yinwyr-Session-Token": token,
      },
    })).status).toBe(204);
    expect(await waitForAsync(async () => {
      const state = await (await mailbox.fetch("https://test/inspect")).json();
      return state.count === 0;
    }, 1000)).toBe(true);
  } finally {
    await worker.dispose();
    rmSync(storage, { recursive: true, force: true });
  }
}, 30000);
