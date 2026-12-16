import { ApiError, Env } from "./types.js";

export type TrafficPriority = "critical_revocation" | "ordinary" | "registration" | "bulk_sync";

// Volatile per-isolate start-auth buckets (no durable raw IP logs).
const ipBuckets = new Map<string, { count: number; windowStart: number }>();

export function enforceNetworkStartRateLimit(clientIpBucketKey: string, nowSec: number): void {
  const windowSec = 60;
  const existing = ipBuckets.get(clientIpBucketKey);
  if (!existing || nowSec - existing.windowStart >= windowSec) {
    ipBuckets.set(clientIpBucketKey, { count: 1, windowStart: nowSec });
    if (ipBuckets.size > 4096) {
      for (const [k, v] of ipBuckets.entries()) {
        if (nowSec - v.windowStart >= windowSec) ipBuckets.delete(k);
      }
    }
    return;
  }

  if (existing.count >= 30) {
    throw new ApiError(429, "rate_limited", "Too many authentication starts; try again shortly.", 60);
  }
  existing.count++;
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
    priority === "ordinary" ? 95 : 100;
  const ceiling = Math.floor(configured * percent / 100);

  // The decision and reservation must be one database statement. A separate
  // read allows concurrent requests to spend the same remaining capacity.
  const result = await env.YINWYR_ACCOUNTS.prepare(
    `INSERT INTO daily_quotas(day_utc,request_count,write_count) VALUES(?,1,1)
      ON CONFLICT(day_utc) DO UPDATE SET request_count=request_count+1,write_count=write_count+1
      WHERE daily_quotas.request_count < ?`
  ).bind(dayUtc,ceiling).run();
  if ((result.meta?.changes ?? 0) === 1) return;

  if (priority === "registration")
    throw new ApiError(503,"pilot_admission_paused","Account registration is temporarily paused at pilot capacity.",300);
  if (priority === "bulk_sync")
    throw new ApiError(503,"sync_shed","Cloud sync traffic temporarily paused to preserve delivery and revocation.",120);
  if (priority === "ordinary")
    throw new ApiError(503,"service_busy","Service busy; retrying shortly.",60);
  throw new ApiError(503,"quota_exhausted","Daily free-tier ceiling reached.",300);
}
