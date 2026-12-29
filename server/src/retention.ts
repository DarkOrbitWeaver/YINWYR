import { Env, LIMITS } from "./types.js";
import { encodeCbor } from "./cbor.js";

// Expired rows are removed in small batches so cleanup cannot turn into an
// unbounded delete on a request path. Only rows past their expiry (and, for
// password limits, past the lock as well) are eligible, so a row kept until
// the next sweep still works as a replay or lock fence in the meantime.
// Rows beyond one batch wait for the next sweep.
const SWEEP_INTERVAL_SECONDS = 900;
const SWEEP_BATCH_LIMIT = 512;
// Password lockouts use a 900-second failure window (see auth.ts). A limit
// row is stale only once that window and any lock have both passed. Deleting
// it earlier would erase failure history the lockout still relies on.
const PASSWORD_LIMIT_WINDOW_SECONDS = 900;
// Matches the fixed auth-start window in quota.ts.
const NETWORK_START_WINDOW_SECONDS = 60;
export const MAX_PURGE_ATTEMPTS = 20;

export async function purgeStaleRowsIfDue(env: Env, nowSec: number): Promise<boolean> {
  // Read first so ordinary auth starts do not pay for a write. Only when a
  // sweep is due does one isolate claim the interval in a conditional upsert.
  const state = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT last_sweep_at FROM retention_state WHERE id = ?"
  ).bind(1).first<{ last_sweep_at: number }>();
  if (state && nowSec - state.last_sweep_at < SWEEP_INTERVAL_SECONDS) return false;
  const claimed = await env.YINWYR_ACCOUNTS.prepare(
    `INSERT INTO retention_state(id, last_sweep_at) VALUES(1, ?)
     ON CONFLICT(id) DO UPDATE SET last_sweep_at = excluded.last_sweep_at
     WHERE retention_state.last_sweep_at <= ? - ${SWEEP_INTERVAL_SECONDS}`
  ).bind(nowSec, nowSec).run();
  if ((claimed.meta?.changes ?? 0) !== 1) return false;
  await purgeStaleRows(env, nowSec);
  return true;
}

export async function purgeStaleRows(env: Env, nowSec: number): Promise<void> {
  const db = env.YINWYR_ACCOUNTS;
  await db.prepare(
    `DELETE FROM challenges WHERE challenge_id IN
       (SELECT challenge_id FROM challenges WHERE expires_at <= ? LIMIT ${SWEEP_BATCH_LIMIT})`
  ).bind(nowSec).run();
  await db.prepare(
    `DELETE FROM pop_nonces WHERE nonce_hash IN
       (SELECT nonce_hash FROM pop_nonces WHERE expires_at <= ? LIMIT ${SWEEP_BATCH_LIMIT})`
  ).bind(nowSec).run();
  await db.prepare(
    `DELETE FROM sessions WHERE token_hash IN
       (SELECT token_hash FROM sessions WHERE expires_at <= ? LIMIT ${SWEEP_BATCH_LIMIT})`
  ).bind(nowSec).run();
  await db.prepare(
    `DELETE FROM key_packages WHERE package_ref IN
       (SELECT package_ref FROM key_packages WHERE expires_at <= ? LIMIT ${SWEEP_BATCH_LIMIT})`
  ).bind(nowSec).run();
  const claimDayCutoff = new Date(nowSec * 1000).toISOString().slice(0, 10);
  await db.prepare(
    `DELETE FROM key_package_claim_limits WHERE rowid IN
       (SELECT rowid FROM key_package_claim_limits WHERE day_utc < ? LIMIT ${SWEEP_BATCH_LIMIT})`
  ).bind(claimDayCutoff).run();
  await db.prepare(
    `DELETE FROM daily_quotas WHERE day_utc IN
       (SELECT day_utc FROM daily_quotas WHERE substr(day_utc, 1, 10) < ? LIMIT ${SWEEP_BATCH_LIMIT})`
  ).bind(claimDayCutoff).run();
  await db.prepare(
    `DELETE FROM route_rate_limits WHERE bucket_hash IN
       (SELECT bucket_hash FROM route_rate_limits WHERE window_start <= ? - ${NETWORK_START_WINDOW_SECONDS}
        LIMIT ${SWEEP_BATCH_LIMIT})`
  ).bind(nowSec).run();
  await db.prepare(
    `DELETE FROM password_limits WHERE account_id IN
       (SELECT account_id FROM password_limits
        WHERE locked_until <= ? AND window_start <= ? - ${PASSWORD_LIMIT_WINDOW_SECONDS}
        LIMIT ${SWEEP_BATCH_LIMIT})`
  ).bind(nowSec, nowSec).run();
  await db.prepare(
    `DELETE FROM network_start_limits WHERE bucket_hash IN
       (SELECT bucket_hash FROM network_start_limits WHERE window_start <= ? - ${NETWORK_START_WINDOW_SECONDS}
        LIMIT ${SWEEP_BATCH_LIMIT})`
  ).bind(nowSec).run();
  await db.prepare(
    `DELETE FROM invite_codes WHERE invite_hash IN
       (SELECT invite_hash FROM invite_codes WHERE expires_at <= ? LIMIT ${SWEEP_BATCH_LIMIT})`
  ).bind(nowSec).run();
  await db.prepare(
    `UPDATE group_order_slots SET payload = zeroblob(0) WHERE slot_id IN
       (SELECT slot_id FROM group_order_slots WHERE expires_at <= ? AND length(payload) > 0
        ORDER BY expires_at LIMIT ${SWEEP_BATCH_LIMIT})`
  ).bind(nowSec).run();
  // Kept as long as an introduction can wait, so a late answer is still known as one.
  const contactDayCutoff = new Date((nowSec - LIMITS.introductionTtlSeconds) * 1000).toISOString().slice(0, 10);
  await db.prepare(
    `DELETE FROM intro_recipients WHERE rowid IN
       (SELECT rowid FROM intro_recipients WHERE contacted_on < ? LIMIT ${SWEEP_BATCH_LIMIT})`
  ).bind(contactDayCutoff).run();
  // Who called whom is not kept once the call can no longer be joined.
  for (const table of ["call_tracks", "call_track_sessions", "call_members", "call_sessions"]) {
    await db.prepare(
      `DELETE FROM ${table} WHERE call_id IN
         (SELECT call_id FROM call_sessions WHERE expires_at <= ? ORDER BY expires_at LIMIT ${SWEEP_BATCH_LIMIT})`
    ).bind(nowSec).run();
  }
  try {
    await db.prepare(
      `DELETE FROM link_drops WHERE box_id IN
         (SELECT box_id FROM link_drops WHERE expires_at <= ? LIMIT ${SWEEP_BATCH_LIMIT})`
    ).bind(nowSec).run();
  } catch (err) {
    if (!(err instanceof Error && /no such table/i.test(err.message))) throw err;
  }
  // Released handles stay listed until the cooldown plus a day has passed.
  const handleCutoff = nowSec - 31 * 24 * 3600;
  await db.prepare(
    `DELETE FROM released_handles WHERE handle IN
       (SELECT handle FROM released_handles WHERE released_at <= ? LIMIT ${SWEEP_BATCH_LIMIT})`
  ).bind(handleCutoff).run();
  await retryPendingPurges(env, nowSec);
}

export async function retryPendingPurges(env: Env, nowSec: number): Promise<number> {
  let rows: Array<{ id: number; kind: string; target_id: string; account_id: string; attempts: number;
    history_floor: number | null; created_at: number }>;
  try {
    const res = await env.YINWYR_ACCOUNTS.prepare(
      `SELECT id, kind, target_id, account_id, attempts, history_floor, created_at FROM pending_purges
       WHERE dead_lettered = 0 AND next_attempt_at <= ? ORDER BY next_attempt_at LIMIT 16`
    ).bind(nowSec).all<typeof rows[number]>();
    rows = res.results ?? [];
  } catch (err) {
    if (err instanceof Error && /no such table|no such column/i.test(err.message)) return 0;
    throw err;
  }
  let cleared = 0;
  let exhausted = 0;
  let oldestExhaustedSeconds = 0;
  for (const row of rows) {
    let ok = false;
    let errorReason = "unknown";
    try {
      let resp: Response | null = null;
      if (row.kind === "intro") {
        resp = await env.YINWYR_INTRODUCTIONS.get(env.YINWYR_INTRODUCTIONS.idFromName(row.target_id))
          .fetch(new Request("https://yinwyr-introductions/purge", { method: "POST" }));
      } else if (row.kind === "history") {
        const request = row.history_floor === null
          ? new Request("https://yinwyr-history/purge", { method: "POST" })
          : new Request("https://yinwyr-history/retire", {
              method: "POST", body: encodeCbor(new Map([[2, row.history_floor]])),
            });
        resp = await env.YINWYR_HISTORY.get(env.YINWYR_HISTORY.idFromName(row.target_id))
          .fetch(request);
      } else if (row.kind === "media") {
        if (!env.YINWYR_MEDIA) { errorReason = "media_binding_missing"; }
        else {
          resp = await env.YINWYR_MEDIA.get(env.YINWYR_MEDIA.idFromName("bounded-pilot-v1"))
            .fetch(new Request("https://yinwyr-media/purge-account", {
              method: "POST", headers: { "X-Account": row.account_id },
            }));
        }
      } else if (row.kind === "inbox") {
        resp = await env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName(row.target_id))
          .fetch(new Request("https://yinwyr-inbox/purge", { method: "POST" }));
      } else if (row.kind === "inbox_owner") {
        resp = await env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName("owner:" + row.target_id))
          .fetch(new Request("https://yinwyr-inbox/purge", { method: "POST" }));
      }
      if (resp && resp.ok) ok = true;
      else if (resp) errorReason = "http_" + resp.status;
    } catch (err) {
      ok = false;
      errorReason = err instanceof Error ? err.name : "fetch_error";
    }

    if (ok) {
      const removed = await env.YINWYR_ACCOUNTS.prepare("DELETE FROM pending_purges WHERE id = ? AND history_floor IS ?")
        .bind(row.id, row.history_floor).run();
      cleared += removed.meta?.changes ?? 0;
    } else {
      const nextAttempts = row.attempts + 1;
      const deadLettered = nextAttempts >= MAX_PURGE_ATTEMPTS ? 1 : 0;
      const delay = Math.min(86400, 60 * (2 ** Math.min(nextAttempts, 10)));
      const updated = await env.YINWYR_ACCOUNTS.prepare(
        `UPDATE pending_purges SET attempts = ?, next_attempt_at = ?, dead_lettered = ?, last_error = ?
         WHERE id = ? AND history_floor IS ? AND attempts = ?`
      ).bind(nextAttempts, nowSec + delay, deadLettered, errorReason.slice(0, 64), row.id, row.history_floor, row.attempts).run();
      if (deadLettered === 1 && (updated.meta?.changes ?? 0) === 1) {
        exhausted++;
        oldestExhaustedSeconds = Math.max(oldestExhaustedSeconds, nowSec - row.created_at);
      }
    }
  }
  if (exhausted > 0) console.error("pending_purge_dead_letter", { exhausted, oldestExhaustedSeconds });
  return cleared;
}
