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
  const maxRequests = Math.max(1000, Number(env.YINWYR_MAX_DAILY_REQUESTS || "45000"));
  const dayUtc = new Date(nowSec * 1000).toISOString().slice(0, 10);

  const row = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT request_count FROM daily_quotas WHERE day_utc = ?"
  ).bind(dayUtc).first<{ request_count: number }>();

  const current = row?.request_count ?? 0;
  const ratio = current / maxRequests;

  // Blueprint Section 8 / EVIDENCE Section 7:
  // Stop admitting new accounts at 80%, shed bulk/sync at 90%, reserve remaining capacity for revocation/deletion.
  if (priority === "registration" && ratio >= 0.8) {
    throw new ApiError(503, "pilot_admission_paused", "Account registration is temporarily paused at pilot capacity.", 300);
  }
  if (priority === "bulk_sync" && ratio >= 0.9) {
    throw new ApiError(503, "sync_shed", "Cloud sync traffic temporarily paused to preserve delivery and revocation.", 120);
  }
  if (priority === "ordinary" && ratio >= 0.95) {
    throw new ApiError(503, "service_busy", "Service busy; retrying shortly.", 60);
  }
  if (current >= maxRequests) {
    throw new ApiError(503, "quota_exhausted", "Daily free-tier ceiling reached.", 300);
  }

  await env.YINWYR_ACCOUNTS.prepare(
    `INSERT INTO daily_quotas(day_utc, request_count, write_count) VALUES(?, 1, 1)
     ON CONFLICT(day_utc) DO UPDATE SET request_count = request_count + 1`
  ).bind(dayUtc).run();
}
