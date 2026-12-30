import { sha256, toHex } from "./crypto.js";
import { ApiError, Env, LIMITS } from "./types.js";

export type TrafficPriority =
  | "critical_revocation"
  | "ordinary"
  | "registration"
  | "bulk_sync"
  | "unauthenticated"
  | "failed_critical"
  | "directory"
  | "device_renewal"
  | "recovery";

// One IPv6 customer usually holds a whole /64, so every address in it shares a
// bucket. Counting each address alone would let a client pick a fresh one per request.
export function clientBucket(request: Request): string {
  const address = request.headers.get("CF-Connecting-IP") ?? "local";
  if (!address.includes(":")) return address;
  // Expand a dotted-quad IPv6 form (::ffff:203.0.113.7) into hex groups first,
  // so the same host cannot keep a separate bucket per written form.
  let normalized = address;
  if (address.includes(".")) {
    const dotted = address.slice(address.lastIndexOf(":") + 1).split(".");
    if (dotted.length === 4 && dotted.every(part => /^[0-9]+$/.test(part) && Number(part) <= 255)) {
      const hi = ((Number(dotted[0]) << 8) | Number(dotted[1])).toString(16);
      const lo = ((Number(dotted[2]) << 8) | Number(dotted[3])).toString(16);
      normalized = address.slice(0, address.lastIndexOf(":") + 1) + hi + ":" + lo;
    }
  }
  const [head, tail] = normalized.toLowerCase().split("::");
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

async function reserveDailyRow(env: Env, row: string, ceiling: number, cost = 1): Promise<boolean> {
  const result = await env.YINWYR_ACCOUNTS.prepare(
    `INSERT INTO daily_quotas(day_utc,request_count,write_count) VALUES(?,?,1)
      ON CONFLICT(day_utc) DO UPDATE SET request_count=request_count+excluded.request_count,write_count=write_count+1
      WHERE daily_quotas.request_count + excluded.request_count <= ?`
  ).bind(row, cost, ceiling).run();
  return (result.meta?.changes ?? 0) === 1;
}

// A single address or small network gets a daily allowance well under the shared
// row, so pacing requests through the minute window cannot spend the whole day.
export async function admitAddressDaily(env: Env, request: Request, family: string, nowSec: number): Promise<void> {
  const configured = configuredBudget(env);
  // Keep per-IP auth daily allowance tight (0.5% of budget, min 30) so a handful of IPs cannot exhaust the shared row.
  const percent = family === "auth" ? 0.5 : family === "recovery" ? 1 : family === "directory" ? 4 : 2;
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
  await enforceRouteBurst(env, request, family, nowSec, limit);
  await admitAddressDaily(env, request, family, nowSec);
}

export async function enforceRouteBurst(env: Env, request: Request, family: string, nowSec: number, limit = 30): Promise<void> {
  const address = clientBucket(request);
  await admitWindow(env, "route_rate_limits", `yinwyr-route-limit-v1:${family}:${address}`, nowSec, limit,
    "Too many requests; try again shortly.");
}

// Mailbox writes come from many addresses, so the destination device gets its own
// generous burst window instead of touching the shared budget through one sender.
export async function enforceMailboxPutRateLimit(env: Env, destDeviceHex: string, nowSec: number): Promise<void> {
  await admitWindow(env, "route_rate_limits", `yinwyr-inbox-put-v1:${destDeviceHex}`, nowSec, 300,
    "Too many mailbox writes; try again shortly.");
}

// A wrong capability used to cost a D1 read with nothing charged first. One window
// row per client bucket bounds that before any capability lookup happens.
export async function enforceInboxPutAddressLimit(env: Env, request: Request, nowSec: number): Promise<void> {
  await admitWindow(env, "route_rate_limits", `yinwyr-inbox-put-addr-v1:${clientBucket(request)}`, nowSec, 300,
    "Too many mailbox write attempts; try again shortly.");
}

async function reserveHashedDailyRow(env: Env, domain: string, keyMaterial: string, ceiling: number, nowSec: number): Promise<boolean> {
  const configured = configuredBudget(env);
  const boundedCeiling = Math.min(ceiling, configured);
  const keyHash = toHex(await sha256(new TextEncoder().encode(`${domain}:${keyMaterial}`)));
  return reserveDailyRow(env, `${utcDay(nowSec)}:${domain}:${keyHash}`, boundedCeiling);
}

// Per-destination daily cap on mailbox writes, so no single recipient mailbox can
// be filled for the whole day from many senders (the old 300/minute window alone
// allowed roughly the entire ordinary mailbox in a few hours). The row holds a
// hash of the destination device id, never the raw id.
export async function enforceMailboxPutDailyLimit(env: Env, destDeviceHex: string, nowSec: number): Promise<void> {
  if (await reserveHashedDailyRow(env, "mailbox-daily", destDeviceHex, 10_000, nowSec)) return;
  throw new ApiError(429, "mailbox_daily_limit", "This mailbox reached its daily delivery limit; try again tomorrow.",
    secondsUntilUtcMidnight(nowSec));
}

// Ordering slots share one table of 64 MiB, kept for a week. A daily total per
// account, counted in 16 KiB steps, keeps one account from filling it and
// stopping device changes for everyone.
export async function admitGroupAdvance(env: Env, accountHex: string, bodyBytes: number, nowSec: number): Promise<void> {
  const accountHash = toHex(await sha256(new TextEncoder().encode(`yinwyr-group-advance-v1:${accountHex}`)));
  const cost = Math.max(1, Math.ceil(bodyBytes / 16384));
  if (await reserveDailyRow(env, `${utcDay(nowSec)}:group-advance:${accountHash}`, LIMITS.maxGroupAdvanceUnitsPerDay, cost)) return;
  throw new ApiError(429, "group_advance_daily_limit", "You have changed devices in too many chats today; try again tomorrow.",
    secondsUntilUtcMidnight(nowSec));
}

async function introductionHash(role: "sender" | "recipient", accountHex: string): Promise<string> {
  return toHex(await sha256(new TextEncoder().encode(`yinwyr-intro-${role}-v1:${accountHex}`)));
}

// Daily cap on *new recipients* per sender for first-contact introductions,
// keyed on hashes of both account IDs so the quota table learns nothing about
// who is starting conversations with whom. A repeat recipient the sender
// already contacted today is not charged again, and neither is an answer to
// someone who wrote first, so strangers cannot use up the sender's allowance.
// Each put wakes the recipient's devices, so one pair also has a daily total.
export async function admitIntroductionRecipient(
  env: Env, senderAccountHex: string, recipientAccountHex: string, nowSec: number
): Promise<void> {
  const day = utcDay(nowSec);
  const senderHash = await introductionHash("sender", senderAccountHex);
  const recipientHash = await introductionHash("recipient", recipientAccountHex);
  if (!await reserveHashedDailyRow(env, "intro-pair", `${senderHash}:${recipientHash}`, LIMITS.maxIntroductionsPerPairPerDay, nowSec)) {
    throw new ApiError(429, "introduction_daily_limit",
      "You have reached today's limit for this conversation.", secondsUntilUtcMidnight(nowSec));
  }
  const seen = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT 1 AS present FROM intro_recipients
     WHERE (contacted_on = ? AND sender_hash = ? AND recipient_hash = ?)
        OR (sender_hash = ? AND recipient_hash = ?) LIMIT 1`
  ).bind(day, senderHash, recipientHash,
    await introductionHash("sender", recipientAccountHex), await introductionHash("recipient", senderAccountHex)).first();
  if (seen) return;
  const admitted = await reserveHashedDailyRow(env, "intro-sender", senderHash, LIMITS.maxNewRecipientsPerDay, nowSec);
  if (!admitted) {
    throw new ApiError(429, "introduction_daily_limit",
      "You have reached today's limit for starting new conversations.", secondsUntilUtcMidnight(nowSec));
  }
  await env.YINWYR_ACCOUNTS.prepare(
    "INSERT OR IGNORE INTO intro_recipients(contacted_on, sender_hash, recipient_hash) VALUES(?, ?, ?)"
  ).bind(day, senderHash, recipientHash).run();
}

export async function checkAndIncrementDailyBudget(
  env: Env,
  priority: TrafficPriority,
  nowSec: number
): Promise<void> {
  const configured = configuredBudget(env);
  const dayUtc = utcDay(nowSec);
  const percent = priority === "registration" ? 80 : priority === "bulk_sync" ? 90 :
    priority === "ordinary" ? 95 : priority === "unauthenticated" ? 20 : priority === "failed_critical" ? 10 :
    priority === "directory" ? 30 : priority === "device_renewal" ? 25 : priority === "recovery" ? 5 : 100;
  const ceiling = Math.floor(configured * percent / 100);
  // Each kind of traffic spends its own row: junk traffic, failed critical probes,
  // directory lookups and recovery cannot exhaust the budget for the others.
  // The unauthenticated row is sized at 20% so the per-address auth allowance
  // (30/day at pilot size) needs about seven addresses to empty it, not four.
  // Device renewal has its own 25% row, charged after device proof. The
  // directory row carries every lookup our client makes, because it asks without
  // a session. One address may spend 4%, so 30% also takes about seven to empty.
  const row = priority === "unauthenticated" ? `${dayUtc}:unauthenticated` :
    priority === "failed_critical" ? `${dayUtc}:failed_critical` :
    priority === "directory" ? `${dayUtc}:directory` :
    priority === "device_renewal" ? `${dayUtc}:device_renewal` :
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
export async function checkAccountDailyBudget(env: Env, accountId: string, nowSec: number,
  kind: "ordinary" | "critical" | "receive" | "renewal" = "ordinary"): Promise<void> {
  const configured = configuredBudget(env);
  const dayUtc = utcDay(nowSec);
  // Reads fan out per conversation. They still spend the shared ordinary allowance.
  const ceiling = kind === "critical" ? Math.max(16, Math.floor(configured / 1000))
    : kind === "receive" ? Math.max(40, Math.floor(configured / 10))
    : Math.max(40, Math.floor(configured / 50));
  const row = kind === "critical" ? "account-critical" : kind === "ordinary" ? "account" : `account-${kind}`;
  const accountHash = toHex(await sha256(new TextEncoder().encode(`yinwyr-account-quota-v1:${accountId}`)));
  if (await reserveDailyRow(env, `${dayUtc}:${row}:${accountHash}`, ceiling)) return;
  throw new ApiError(503, "service_busy", "This account reached its daily request limit; try again later.",
    secondsUntilUtcMidnight(nowSec));
}
