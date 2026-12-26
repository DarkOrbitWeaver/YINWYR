import { expect, it } from "vitest";
import { randomBytes, createHash } from "node:crypto";
import { DatabaseSync } from "node:sqlite";
import { IntroductionMailbox } from "../src/introductions.ts";
import { decodeCbor, encodeCbor } from "../src/cbor.ts";
import { LIMITS } from "../src/types.ts";

// The app reads at most this much for the whole list (YinwyrWireClient.ListIntroductionsAsync).
const clientLimit = 4 * 1024 * 1024;

it("a full introduction mailbox still fits in the list the app will read", async () => {
  const db = new DatabaseSync(":memory:");
  const sql = { exec(query, ...values) {
    if (!values.length && query.includes(";")) { db.exec(query); return { toArray: () => [], one: () => undefined }; }
    const statement = db.prepare(query);
    if (statement.columns().length) { const rows = statement.all(...values); return { toArray: () => rows, one: () => rows[0] }; }
    statement.run(...values);
    return { toArray: () => [], one: () => undefined };
  } };
  const mailbox = new IntroductionMailbox({ storage: { sql, getAlarm: async () => 1, setAlarm: async () => {}, deleteAlarm: async () => {} } }, {});
  const now = Math.floor(Date.now() / 1000);
  let stored = 0;
  for (let i = 0; i < LIMITS.maxIntroductionsPerMailbox; i++) {
    const record = new Uint8Array(randomBytes(LIMITS.maxIntroductionBytes));
    const body = encodeCbor(new Map([[1, new Uint8Array(32).fill(1)], [2, new Uint8Array(randomBytes(16))],
      [3, new Uint8Array(createHash("sha384").update(record).digest())], [4, now + 3600], [5, record]]));
    const answer = await mailbox.fetch(new Request("https://yinwyr-introductions/put", { method: "POST", body,
      headers: { "X-Account": randomBytes(32).toString("hex"), "X-Device": randomBytes(16).toString("hex") } }));
    if (answer.status !== 200) { expect(answer.status).toBe(503); break; }
    stored++;
  }
  expect(stored).toBe(Math.floor(LIMITS.maxIntroductionMailboxBytes / LIMITS.maxIntroductionBytes));
  // Simulate the last row an earlier version admitted before the budget was reduced.
  db.prepare(`INSERT INTO introductions
    SELECT ?, ?, ?, record, digest, expires_at, created_at + 1 FROM introductions LIMIT 1`
  ).run(randomBytes(16).toString("hex"), randomBytes(32).toString("hex"), randomBytes(16).toString("hex"));
  const listPage = async () => {
    const response = await mailbox.fetch(new Request("https://yinwyr-introductions/list", { method: "POST" }));
    expect(response.status).toBe(200);
    const body = new Uint8Array(await response.arrayBuffer());
    expect(body.byteLength).toBeLessThanOrEqual(clientLimit);
    return decodeCbor(body);
  };
  const firstPage = await listPage();
  expect(firstPage).toHaveLength(stored);
  const ack = await mailbox.fetch(new Request("https://yinwyr-introductions/ack", { method: "POST",
    body: encodeCbor(new Map([[1, firstPage.map(item => item.get(2))]])) }));
  expect(ack.status).toBe(200);
  expect(await listPage()).toHaveLength(1);
});
