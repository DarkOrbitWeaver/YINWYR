import { sha256, toHex } from "./crypto.js";
import { ApiError, Env } from "./types.js";

export type TrafficPriority = "critical_revocation" | "ordinary" | "registration" | "bulk_sync" | "unauthenticated";

// Network auth starts are limited per client bucket in D1, keyed by a hash of
// the bucket so a raw client address is not stored. The hash is pseudonymous
// and correlatable, not anonymous. One conditional upsert
// either admits and counts the start or changes nothing, so concurrent
// isolates cannot each spend the same allowance. This keeps the previous
// limit of 30 starts in a fixed 60-second window, now shared across isolates.
// Stale buckets are removed by the bounded retention sweep in retention.ts.
export async function enforceNetworkStartRateLimit(
  env: Env,
  clientIpBucketKey: string,
  nowSec: number
): Promise<void> {
  const bucketHash = toHex(await sha256(
    new TextEncoder().encode(`yinwyr-network-start-v1:${clientIpBucketKey}`)
  ));
  const result = await env.YINWYR_ACCOUNTS.prepare(
    `INSERT INTO network_start_limits(bucket_hash, window_start, attempt_count) VALUES(?1, ?2, 1)
     ON CONFLICT(bucket_hash) DO UPDATE SET
       window_start = CASE WHEN ?2 - network_start_limits.window_start >= 60 THEN ?2 ELSE network_start_limits.window_start END,
       attempt_count = CASE WHEN ?2 - network_start_limits.window_start >= 60 THEN 1 ELSE network_start_limits.attempt_count + 1 END
     WHERE ?2 - network_start_limits.window_start >= 60 OR network_start_limits.attempt_count < 30`
  ).bind(bucketHash, nowSec).run();
  if ((result.meta?.changes ?? 0) !== 1) {
    throw new ApiError(429, "rate_limited", "Too many authentication starts; try again shortly.", 60);
  }
}

export async function checkAndIncrementDailyBudget(
  env: Env,
  priority: TrafficPriority,
  nowSec: number
): Promise<void> {
  const configured = Number(env.YINWYR_MAX_DAILY_REQUESTS || "45000");
  if (!Number.isSafeInteger(configured) || configured < 1000 || configured > 45000)
    throw new ApiError(503,"quota_configuration","Request budget is not configured safely.");
  const dayUtc = new Date(nowSec * 1000).toISOString().slice(0, 10);
  const percent = priority === "registration" ? 80 : priority === "bulk_sync" ? 90 :
    priority === "ordinary" ? 95 : priority === "unauthenticated" ? 10 : 100;
  const ceiling = Math.floor(configured * percent / 100);
  // Unauthenticated requests spend from their own small daily row so junk
  // traffic can never exhaust the budget authorized work depends on.
  const row = priority === "unauthenticated" ? `${dayUtc}:unauthenticated` : dayUtc;

  // The decision and reservation must be one database statement. A separate
  // read allows concurrent requests to spend the same remaining capacity.
  const result = await env.YINWYR_ACCOUNTS.prepare(
    `INSERT INTO daily_quotas(day_utc,request_count,write_count) VALUES(?,1,1)
      ON CONFLICT(day_utc) DO UPDATE SET request_count=request_count+1,write_count=write_count+1
      WHERE daily_quotas.request_count < ?`
  ).bind(row,ceiling).run();
  if ((result.meta?.changes ?? 0) === 1) return;

  if (priority === "registration")
    throw new ApiError(503,"pilot_admission_paused","Account registration is temporarily paused at pilot capacity.",300);
  if (priority === "bulk_sync")
    throw new ApiError(503,"sync_shed","Cloud sync traffic temporarily paused to preserve delivery and revocation.",120);
  if (priority === "unauthenticated")
    throw new ApiError(503,"service_busy","Service busy; retrying shortly.",60);
  if (priority === "ordinary")
    throw new ApiError(503,"service_busy","Service busy; retrying shortly.",60);
  throw new ApiError(503,"quota_exhausted","Service limit reached; try again later.",300);
}
