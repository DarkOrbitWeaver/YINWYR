export interface Env {
  YINWYR_ACCOUNTS: D1Database;
  YINWYR_INBOX: DurableObjectNamespace;
  YINWYR_HISTORY: DurableObjectNamespace;
  YINWYR_INTRODUCTIONS: DurableObjectNamespace;
  YINWYR_MEDIA?: DurableObjectNamespace;
  YINWYR_MEDIA_BLOBS?: R2Bucket;
  YINWYR_MAX_DAILY_REQUESTS: string;
  YINWYR_ENABLE_HISTORY: string;
  YINWYR_REQUIRE_PQ_TLS?: string;
  YINWYR_ENABLE_ENROLLMENT?: string;
  YINWYR_ENABLE_CONTROL?: string;
  YINWYR_ENABLE_LINK?: string;
  YINWYR_ENABLE_RECOVERY?: string;
  YINWYR_ENABLE_CLEAN_DEVICE_RECOVERY?: string;
  YINWYR_ENABLE_GROUP_ORDERING?: string;
  YINWYR_ENABLE_OWNER_RELAY?: string;
  YINWYR_ENABLE_ATTACHMENTS?: string;
  YINWYR_ENABLE_CALLS?: string;
  YINWYR_SFU_APP_ID?: string;
  YINWYR_SFU_SECRET?: string;
  YINWYR_TURN_KEY_ID?: string;
  YINWYR_TURN_API_TOKEN?: string;
}

export interface SessionContext {
  accountId: string;
  deviceId: string;
  scope: "linked" | "pending-link";
  expiresAt: number;
  tokenHash?: string;
}

export class ApiError extends Error {
  readonly status: number;
  readonly code: string;
  readonly retryAfterSeconds?: number;
  readonly details?: Record<string, string>;

  constructor(status: number, code: string, message: string, retryAfterSeconds?: number, details?: Record<string, string>) {
    super(message);
    this.status = status;
    this.code = code;
    this.retryAfterSeconds = retryAfterSeconds;
    this.details = details;
  }
}

export const LIMITS = {
  maxBodyBytes: 524_288,
  maxControlBytes: 131_072,
  maxControlLogRecords: 2048,
  maxControlLogBytes: 4 * 1024 * 1024,
  maxEnvelopeBytes: 32_768,
  maxPullItems: 32,
  maxPullBytes: 524_288,
  maxMailboxItems: 1024,
  maxMailboxBytes: 8 * 1024 * 1024,
  maxPendingPerCapability: 256,
  maxPendingBytesPerCapability: 2 * 1024 * 1024,
  controlReserveRatio: 0.1,
  envelopeTtlSeconds: 7 * 24 * 3600,
  challengeTtlSeconds: 120,
  sessionTtlSeconds: 15 * 60,
  popSkewSeconds: 60,
  popNonceTtlSeconds: 180,
  maxPackagesPerDevice: 16,
  historyQuotaBytes: 32 * 1024 * 1024,
  maxIntroductionBytes: 256 * 1024,
  maxIntroductionsPerMailbox: 32,
  // The app reads at most 4 MiB for the whole list, so leave room for the fields around each record.
  maxIntroductionMailboxBytes: 4 * 1024 * 1024 - 64 * 1024,
  introductionTtlSeconds: 7 * 24 * 3600,
  maxNewRecipientsPerDay: 20,
  maxLiveInvites: 20,
  maxIntroductionsPerPairPerDay: 24,
  maxGroupAdvanceUnitsPerDay: 128,
  handleCooldownSeconds: 30 * 24 * 3600,
} as const;
