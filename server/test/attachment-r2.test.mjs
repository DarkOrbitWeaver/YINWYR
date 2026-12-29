import { createHash } from "node:crypto";
import { DatabaseSync } from "node:sqlite";
import { expect, it } from "vitest";
import { AttachmentStore } from "../src/attachments.ts";
import { encodeCbor } from "../src/cbor.ts";

function store(db, bucket) {
  let alarm = null;
  const storage = {
    sql: {
      exec(sql, ...args) {
        if (!args.length && sql.trim().startsWith("CREATE")) {
          db.exec(sql);
          return;
        }
        const statement = db.prepare(sql);
        const rows = statement.all(...args.map(value =>
          value instanceof ArrayBuffer ? new Uint8Array(value) : value));
        return { toArray: () => rows, one: () => rows[0] };
      },
    },
    transactionSync(action) {
      db.exec("BEGIN");
      try {
        const result = action();
        db.exec("COMMIT");
        return result;
      } catch (error) {
        db.exec("ROLLBACK");
        throw error;
      }
    },
    async getAlarm() { return alarm; },
    async setAlarm(value) { alarm = value; },
  };
  const ctx = { storage, blockConcurrencyWhile: action => action() };
  return new AttachmentStore(ctx, { YINWYR_MEDIA_BLOBS: bucket });
}

it("retains R2 cleanup work across a lost write reply and a failed delete", async () => {
  using db = new DatabaseSync(":memory:");
  const blobs = new Map();
  let loseReply = true;
  let failDelete = false;
  const bucket = {
    async put(key, value, options) {
      expect(options.storageClass).toBe("Standard");
      blobs.set(key, value.slice());
      if (loseReply) throw new Error("R2 write response lost");
    },
    async get(key) {
      const data = blobs.get(key);
      return data ? { size: data.length, arrayBuffer: async () => data.buffer } : null;
    },
    async delete(keys) {
      if (failDelete && keys.some(key => key.includes("/" + "07".repeat(16) + "/")))
        throw new Error("R2 delete failed");
      for (const key of keys) blobs.delete(key);
    },
  };
  let media = store(db, bucket);
  const account = "a".repeat(64);
  const device = "b".repeat(32);
  const id = new Uint8Array(16).fill(7);
  const ciphertext = new Uint8Array(17).fill(3);
  const digest = createHash("sha384").update(ciphertext).digest();
  const send = (route, fields = [], asAccount = account, asDevice = device) =>
    media.fetch(new Request(`https://test/${route}`, {
      method: "POST",
      headers: { "X-Account": asAccount, "X-Device": asDevice },
      body: encodeCbor(new Map([[1, id], ...fields])),
    }));

  expect((await send("reserve", [[2, 1], [3, [digest]]])).status).toBe(200);
  expect((await send("put", [[2, 0], [3, ciphertext]])).status).toBe(500);
  expect((await send("complete")).status).toBe(409);
  expect(blobs.size).toBe(1);

  media = store(db, bucket);
  loseReply = false;
  expect((await send("put", [[2, 0], [3, ciphertext]])).status).toBe(200);
  expect((await send("complete")).status).toBe(200);
  expect(db.prepare("SELECT COUNT(*) AS count FROM attachment_chunks").get().count).toBe(0);
  expect((await send("read", [[2, 1]])).status).toBe(404);
  const read = await send("read", [[2, 0]], "c".repeat(64));
  expect(new Uint8Array(await read.arrayBuffer())).toEqual(ciphertext);
  expect((await send("delete", [], account, "d".repeat(32))).status).toBe(403);

  failDelete = true;
  expect((await send("delete")).status).toBe(500);
  expect((await send("read", [[2, 0]])).status).toBe(404);
  expect(blobs.size).toBe(1);
  media = store(db, bucket);

  id[0] = 8;
  expect((await send("reserve", [[2, 1], [3, [digest]]])).status).toBe(200);
  expect((await send("put", [[2, 0], [3, ciphertext]])).status).toBe(200);
  db.prepare("UPDATE attachments SET expires_at=0 WHERE id=?").run(Buffer.from(id).toString("hex"));
  await media.alarm();
  expect(blobs.size).toBe(1);
  expect(db.prepare("SELECT retry_after FROM attachment_r2_objects").get().retry_after).toBeGreaterThan(0);

  failDelete = false;
  db.exec("UPDATE attachment_r2_objects SET retry_after=0");
  await media.alarm();
  expect(blobs.size).toBe(0);
  id[0] = 7;
  expect((await send("reserve", [[2, 1], [3, [digest]]])).status).toBe(409);

  id[0] = 9;
  expect((await send("reserve", [[2, 1], [3, [digest]]])).status).toBe(200);
  expect((await send("put", [[2, 0], [3, ciphertext]])).status).toBe(200);
  expect((await send("purge-account")).status).toBe(204);
  expect(blobs.size).toBe(0);
  id[0] = 10;
  expect((await send("reserve", [[2, 1], [3, [digest]]])).status).toBe(403);
});

it("charges the existing attachment quota before reserving R2 storage", async () => {
  using db = new DatabaseSync(":memory:");
  const media = store(db, {});
  const account = "a".repeat(64);
  const device = "b".repeat(32);
  const digests = Array.from({ length: 32 }, () => new Uint8Array(48));
  const reserve = (value) => media.fetch(new Request("https://test/reserve", {
    method: "POST",
    headers: { "X-Account": account, "X-Device": device },
    body: encodeCbor(new Map([[1, new Uint8Array(16).fill(value)], [2, 8 * 1024 * 1024], [3, digests]])),
  }));
  expect((await reserve(1)).status).toBe(200);
  expect((await reserve(2)).status).toBe(507);
  expect(db.prepare("SELECT COUNT(*) AS count FROM attachment_r2_objects").get().count).toBe(1);
});
