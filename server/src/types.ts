export interface Env {
  YINWYR_ACCOUNTS: D1Database;
  YINWYR_INBOX: DurableObjectNamespace;
  YINWYR_HISTORY: DurableObjectNamespace;
  YINWYR_MAX_DAILY_REQUESTS: string;
  YINWYR_ENABLE_HISTORY: string;
  YINWYR_RP_ID: string;
}

export interface SessionContext {
  accountId: string;
  deviceId: string;
  scope: "linked" | "pending-link";
  expiresAt: number;
}

export class ApiError extends Error {
  readonly status: number;
  readonly code: string;
  readonly retryAfterSeconds?: number;

  constructor(status: number, code: string, message: string, retryAfterSeconds?: number) {
    super(message);
    this.status = status;
    this.code = code;
    this.retryAfterSeconds = retryAfterSeconds;
  }
}

export const LIMITS = {
  maxBodyBytes: 524_288,
  maxControlBytes: 131_072,
  maxEnvelopeBytes: 32_768,
  maxPullItems: 32,
  maxPullBytes: 524_288,
  maxMailboxItems: 1024,
  maxMailboxBytes: 8 * 1024 * 1024,
  controlReserveRatio: 0.1,
  envelopeTtlSeconds: 7 * 24 * 3600,
  challengeTtlSeconds: 120,
  sessionTtlSeconds: 15 * 60,
  maxPackagesPerDevice: 16,
  historyQuotaBytes: 32 * 1024 * 1024,
} as const;
