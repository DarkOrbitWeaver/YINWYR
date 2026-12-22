import { sha256, toHex } from "./crypto.js";
import { ApiError, Env } from "./types.js";

export type TrafficPriority =
  | "critical_revocation"
  | "ordinary"
  | "registration"
  | "bulk_sync"
  | "unauthenticated"
  | "failed_critical"
  | "directory"
  | "recovery";

// One IPv6 customer usually holds a whole /64, so every address in it shares a
// bucket. Counting each address alone would let a client pick a fresh one per request.
export function clientBucket(request: Request): string {
  const address = request.headers.get("CF-Connecting-IP") ?? "local";
  if (!address.includes(":") || address.includes(".")) return address;
  const [head, tail] = address.toLowerCase().split("::");
  const groups = head ? head.split(":") : [];
  if (tail !== undefined) {
    const rest = tail ? tail.split(":") : [];
    groups.push(...Array(Math.max(0, 8 - groups.length - rest.length)).fill("0"), ...rest);
  }
  return groups.slice(0, 4).map(group => group.replace(/^0+(?=.)/, "")).join(":") + "::/64";
}

function utcDay(nowSec: number): string {
  return new Date(nowSec * 1000).toISOString().slice(0, 10);
}

function secondsUntilUtcMidnight(nowSec: number): number {
  return Math.max(1, 86400 - (nowSec % 86400));
}

function configuredBudget(env: Env): number {
  const configured = Number(env.YINWYR_MAX_DAILY_REQUESTS || "45000");
  if (!Number.isSafeInteger(configured) || configured < 1000 || configured > 45000)
    throw new ApiError(503, "quota_configuration", "Request budget is not configured safely.");
  return configured;
}

async function admitWindow(
  env: Env,
  table: "network_start_limits" | "route_rate_limits",
  bucketKey: string,
  nowSec: number,
  limit: number,
  message: string
): Promise<void> {
  const bucketHash = toHex(await sha256(new TextEncoder().encode(bucketKey)));
  const result = await env.YINWYR_ACCOUNTS.prepare(
    `INSERT INTO ${table}(bucket_hash, window_start, attempt_count) VALUES(?1, ?2, 1)
     ON CONFLICT(bucket_hash) DO UPDATE SET
       window_start = CASE WHEN ?2 - ${table}.window_start >= 60 THEN ?2 ELSE ${table}.window_start END,
       attempt_count = CASE WHEN ?2 - ${table}.window_start >= 60 THEN 1 ELSE ${table}.attempt_count + 1 END
     WHERE ?2 - ${table}.window_start >= 60 OR ${table}.attempt_count < ?3`
  ).bind(bucketHash, nowSec, limit).run();
  if ((result.meta?.changes ?? 0) !== 1) throw new ApiError(429, "rate_limited", message, 60);
}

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
  await admitWindow(env, "network_start_limits", `yinwyr-network-start-v1:${clientIpBucketKey}`, nowSec, 30,
    "Too many authentication starts; try again shortly.");
}

async function reserveDailyRow(env: Env, row: string, ceiling: number): Promise<boolean> {
  const result = await env.YINWYR_ACCOUNTS.prepare(
    `INSERT INTO daily_quotas(day_utc,request_count,write_count) VALUES(?,1,1)
      ON CONFLICT(day_utc) DO UPDATE SET request_count=request_count+1,write_count=write_count+1
      WHERE daily_quotas.request_count < ?`
  ).bind(row, ceiling).run();
  return (result.meta?.changes ?? 0) === 1;
}

// A single address or small network gets a daily allowance well under the shared
// row, so pacing requests through the minute window cannot spend the whole day.
export async function admitAddressDaily(env: Env, request: Request, family: string, nowSec: number): Promise<void> {
  const configured = configuredBudget(env);
  const percent = family === "auth" ? 3 : family === "recovery" ? 1 : family === "directory" ? 4 : 2;
  const minimum = family === "auth" ? 30 : family === "recovery" ? 10 : family === "directory" ? 60 : 20;
  const ceiling = Math.max(minimum, Math.floor(configured * percent / 100));
  const address = clientBucket(request);
  const addressHash = toHex(await sha256(new TextEncoder().encode(`yinwyr-address-daily-v1:${family}:${address}`)));
  if (await reserveDailyRow(env, `${utcDay(nowSec)}:address:${family}:${addressHash}`, ceiling)) return;
  throw new ApiError(429, "rate_limited", "Too many requests from this network today; try again tomorrow.",
    secondsUntilUtcMidnight(nowSec));
}

// Per-address burst limit plus daily cap for an unauthenticated route family.
export async function enforceRouteRateLimit(
  env: Env,
  request: Request,
  family: string,
  nowSec: number,
  limit = 30
): Promise<void> {
  const address = clientBucket(request);
  await admitWindow(env, "route_rate_limits", `yinwyr-route-limit-v1:${family}:${address}`, nowSec, limit,
    "Too many requests; try again shortly.");
  await admitAddressDaily(env, request, family, nowSec);
}

// Mailbox writes come from many addresses, so the destination device gets its own
// generous burst window instead of touching the shared budget through one sender.
export async function enforceMailboxPutRateLimit(env: Env, destDeviceHex: string, nowSec: number): Promise<void> {
  await admitWindow(env, "route_rate_limits", `yinwyr-inbox-put-v1:${destDeviceHex}`, nowSec, 300,
    "Too many mailbox writes; try again shortly.");
}

export async function checkAndIncrementDailyBudget(
  env: Env,
  priority: TrafficPriority,
  nowSec: number
): Promise<void> {
  const configured = configuredBudget(env);
  const dayUtc = utcDay(nowSec);
  const percent = priority === "registration" ? 80 : priority === "bulk_sync" ? 90 :
    priority === "ordinary" ? 95 : priority === "unauthenticated" ? 10 : priority === "failed_critical" ? 10 :
    priority === "directory" ? 20 : priority === "recovery" ? 5 : 100;
  const ceiling = Math.floor(configured * percent / 100);
  // Each kind of traffic spends its own row: junk traffic, failed critical probes,
  // directory lookups and recovery cannot exhaust the budget for the others.
  const row = priority === "unauthenticated" ? `${dayUtc}:unauthenticated` :
    priority === "failed_critical" ? `${dayUtc}:failed_critical` :
    priority === "directory" ? `${dayUtc}:directory` :
    priority === "recovery" ? `${dayUtc}:recovery` : dayUtc;

  // The decision and reservation must be one database statement. A separate
  // read allows concurrent requests to spend the same remaining capacity.
  if (await reserveDailyRow(env, row, ceiling)) return;

  if (priority === "registration")
    throw new ApiError(503, "pilot_admission_paused", "Account registration is temporarily paused at pilot capacity.", secondsUntilUtcMidnight(nowSec));
  if (priority === "bulk_sync")
    throw new ApiError(503, "sync_shed", "Cloud sync traffic temporarily paused to preserve delivery and revocation.", secondsUntilUtcMidnight(nowSec));
  if (priority === "critical_revocation")
    throw new ApiError(503, "quota_exhausted", "Service limit reached; try again later.", secondsUntilUtcMidnight(nowSec));
  throw new ApiError(503, "service_busy", "Service busy; retrying shortly.", secondsUntilUtcMidnight(nowSec));
}

// Authorized work also gets a per-account daily cap so one signed-in account in a
// retry loop cannot spend the shared ordinary row for everyone. The row is keyed by
// a hash of the account ID so the quota table holds no raw account identifier.
export async function checkAccountDailyBudget(env: Env, accountId: string, nowSec: number): Promise<void> {
  const configured = configuredBudget(env);
  const dayUtc = utcDay(nowSec);
  const ceiling = Math.max(50, Math.floor(configured * 25 / 100));
  const accountHash = toHex(await sha256(new TextEncoder().encode(`yinwyr-account-quota-v1:${accountId}`)));
  if (await reserveDailyRow(env, `${dayUtc}:account:${accountHash}`, ceiling)) return;
  throw new ApiError(503, "service_busy", "This account reached its daily request limit; try again later.",
    secondsUntilUtcMidnight(nowSec));
}
