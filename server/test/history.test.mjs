import { test, expect } from "vitest";
import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { build } from "esbuild";
import { randomBytes, createHash } from "node:crypto";
import { encodeCbor, decodeCborIntMap } from "../src/cbor.ts";

const digest = data => new Uint8Array(createHash("sha384").update(data).digest());
const fields = (...values) => encodeCbor(new Map(values.map((value, index) => [index + 1, value])));

test("archive storage publishes only the referenced object and retires the whole generation", async () => {
  const bundle = await build({
    stdin: { contents: `
      export { HistoryArchive } from "./src/history.ts";
      export default { async fetch(request, env) {
        return env.HISTORY.get(env.HISTORY.idFromName("yinwyr-test")).fetch(request);
      } };`, resolveDir: process.cwd() },
    bundle: true, format: "esm", write: false, external: ["cloudflare:workers"]
  });
  const worker = new Miniflare(await convertV4MiniflareOptions({
    host: "127.0.0.1", port: 0, workers: [{ name: 'yinwyr-test', modules: true, script: bundle.outputFiles[0].text,
    compatibilityDate: "2026-12-01",
    durableObjects: { HISTORY: { className: "HistoryArchive", useSQLite: true, unsafeUniqueKey: 'yw-test' } } }]
  }));
  const post = (route, body, generation = 1, floor = 0) => worker.dispatchFetch("https://yinwyr.invalid/" + route,
    { method: "POST", body, headers: { "X-Archive-Generation": String(generation), "X-Archive-Floor": String(floor) } });
  const account = randomBytes(32), writer = randomBytes(16);
  const id = randomBytes(16), other = randomBytes(16), bytes = randomBytes(256);
  const stage = object => post("stage", fields(account, object, 1, bytes, digest(bytes)));
  const read = object => post("read", fields(account, object));
  const manifest = randomBytes(137);
  const commit = fields(account, writer, 1, 0, 1, new Uint8Array(), randomBytes(48), randomBytes(12),
    manifest, digest(manifest), bytes.length, randomBytes(2420), id);
  try {
    expect((await stage(id)).status).toBe(200);
    expect((await stage(other)).status).toBe(200);
    expect((await read(id)).status).toBe(404);
    for (let i = 0; i < 2; i++) {
      const ack = await post("publish", commit);
      expect(ack.status).toBe(200);
      expect(decodeCborIntMap(new Uint8Array(await ack.arrayBuffer())).get(1)).toEqual(digest(commit));
    }
    expect(new Uint8Array(await (await post("head", fields(account))).arrayBuffer())).toEqual(commit);
    expect(new Uint8Array(await (await read(id)).arrayBuffer())).toEqual(new Uint8Array(bytes));
    expect((await read(other)).status).toBe(404);
    expect((await post("retire", fields(account, 2))).status).toBe(200);
    expect((await read(id)).status).toBe(404);
    expect((await stage(other)).status).toBe(409);
    expect((await post("head", fields(account))).status).toBe(404);
    const stageNext = () => post("stage", fields(account, other, 3, bytes, digest(bytes)), 3, 2);
    expect((await stageNext()).status).toBe(200);
    expect((await post("retire", fields(account, 2))).status).toBe(200);
    expect((await stageNext()).status).toBe(200);
    expect((await post("purge")).status).toBe(204);
    expect((await stageNext()).status).toBe(409);
  } finally {
    await worker.dispose();
  }
}, 20000);
