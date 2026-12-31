import { decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { constantTimeEqual } from "./crypto.js";
import { ApiError, type SessionContext } from "./types.js";

export const RECOVERY_WAIT_SECONDS = 7 * 24 * 60 * 60;

export async function requireRecoveryWait(db: D1Database, accountId: string, predecessor: string,
  binding: Uint8Array, now: number): Promise<string> {
  // A changed head can invalidate a waiting proof. It cannot clear a rejection.
  await db.prepare(
    `INSERT INTO recovery_requests(account_id, request_id, predecessor, binding, ready_at)
     SELECT account_id, ?, head_digest, ?, ? FROM accounts
     WHERE account_id = ? AND head_digest = ? AND is_retired = 0
     ON CONFLICT(account_id) DO UPDATE SET request_id=excluded.request_id, predecessor=excluded.predecessor,
       binding=excluded.binding, ready_at=excluded.ready_at
     WHERE recovery_requests.rejected_at IS NULL AND recovery_requests.predecessor != excluded.predecessor`
  ).bind(crypto.randomUUID(), binding, now + RECOVERY_WAIT_SECONDS, accountId, predecessor).run();

  const row = await db.prepare(
    "SELECT request_id, predecessor, binding, ready_at, rejected_at FROM recovery_requests WHERE account_id=?"
  ).bind(accountId).first<{
    request_id: string; predecessor: string; binding: ArrayBuffer; ready_at: number; rejected_at: number | null;
  }>();
  if (row?.rejected_at != null)
    throw new ApiError(409, "recovery_rejected", "An approved device rejected recovery.");
  if (!row || row.predecessor !== predecessor || !constantTimeEqual(new Uint8Array(row.binding), binding))
    throw new ApiError(409, "recovery_conflict", "Recovery request or device list changed.");
  if (row.ready_at > now)
    throw new ApiError(409, "recovery_waiting", "Recovery is waiting for review.", row.ready_at - now);
  return row.request_id;
}

export async function readRecoveryRequest(db: D1Database, session: SessionContext, body: Uint8Array): Promise<Uint8Array> {
  if (decodeCborIntMap(body).size !== 0) throw new ApiError(400, "invalid_recovery", "Expected an empty request.");
  const row = await db.prepare(
    `SELECT r.request_id, r.ready_at, r.rejected_at FROM recovery_requests r
     JOIN accounts a ON a.account_id=r.account_id
     JOIN devices d ON d.account_id=a.account_id
     WHERE a.account_id=? AND a.is_retired=0 AND d.device_id=? AND d.is_revoked=0
       AND (r.rejected_at IS NOT NULL OR r.predecessor=a.head_digest)`
  ).bind(session.accountId, session.deviceId)
    .first<{ request_id: string; ready_at: number; rejected_at: number | null }>();
  return encodeCbor(new Map<number, CborValue>(row?.rejected_at != null ? [[1, "rejected"]]
    : row ? [[1, "waiting"], [2, row.request_id], [3, row.ready_at]] : [[1, "none"]]));
}

export async function rejectRecoveryRequest(db: D1Database, session: SessionContext, body: Uint8Array,
  now: number): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const id = fields.get(1);
  if (fields.size !== 1 || typeof id !== "string" || !/^[0-9a-f-]{36}$/.test(id))
    throw new ApiError(400, "invalid_recovery", "Expected a recovery request ID.");
  // Rejection must survive a head change: the request ID is the key, and the row's
  // predecessor only records what the caller saw when filing. Requiring the account
  // head to still equal that predecessor let any ordinary admin-signed record (rename,
  // discovery mode, sync policy) silently void a pending rejection.
  const result = await db.prepare(
    `UPDATE recovery_requests SET rejected_at=?
     WHERE account_id=? AND request_id=? AND rejected_at IS NULL
       AND EXISTS (SELECT 1 FROM accounts a JOIN devices d ON d.account_id=a.account_id
         WHERE a.account_id=recovery_requests.account_id AND a.is_retired=0
           AND d.device_id=? AND d.is_revoked=0)`
  ).bind(now, session.accountId, id, session.deviceId).run();
  return encodeCbor(new Map<number, CborValue>([[1, (result.meta?.changes ?? 0) === 1]]));
}
