import {
  handleAccountGenesis,
  handleControlAdvance,
  handleGroupAdvance,
  handleLookup,
  handlePackageClaim,
  handlePackagesUpload,
} from "./accounts.js";
import { handleAuthFinish, handleAuthStart, requireSession } from "./auth.js";
import { decodeCborIntMap } from "./cbor.js";
import { toHex } from "./crypto.js";
import { checkAndIncrementDailyBudget, TrafficPriority } from "./quota.js";
import { ApiError, Env, LIMITS } from "./types.js";

export { InboxMailbox } from "./inbox.js";
export { HistoryArchive } from "./history.js";

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    const url = new URL(request.url);
    const nowSec = Math.floor(Date.now() / 1000);

    try {
      // Never put credentials or capabilities in query parameters; block browser CORS by default.
      if (request.method === "OPTIONS") {
        return new Response(null, { status: 403 });
      }

      if (url.pathname === "/v1/health" && request.method === "GET") {
        return new Response(JSON.stringify({ status: "ok", historyEnabled: env.YINWYR_ENABLE_HISTORY === "true" }), {
          status: 200,
          headers: { "Content-Type": "application/json" },
        });
      }

      if (url.pathname === "/v1/socket" && request.method === "GET") {
        await checkAndIncrementDailyBudget(env, "ordinary", nowSec);
        const session = await requireSession(request, env, nowSec, true);
        const stub = env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName(session.deviceId));
        return stub.fetch(new Request("https://yinwyr-inbox/socket", request));
      }

      if (request.method !== "POST") {
        throw new ApiError(405, "method_not_allowed", "POST required.");
      }

      const contentType = request.headers.get("Content-Type") ?? "";
      if (contentType.split(";", 1)[0]?.trim().toLowerCase() !== "application/cbor") {
        throw new ApiError(415, "unsupported_media_type", "application/cbor required.");
      }

      if (url.search) throw new ApiError(400, "unexpected_query", "Query parameters are not supported.");
      // Structural COSE parsing cannot authorize a directory change or history deletion.
      if (["/v1/accounts", "/v1/control", "/v1/groups/advance", "/v1/history/retire"].includes(url.pathname)) {
        throw new ApiError(503, "authority_unavailable", "Signed state transitions are unavailable.");
      }
      if (url.pathname.startsWith("/v1/auth/") && (!env.YINWYR_RP_ID || env.YINWYR_RP_ID.endsWith(".example"))) {
        throw new ApiError(503, "rp_unavailable", "Passkey service is not configured.");
      }

      const body = await readBoundedBody(request, LIMITS.maxBodyBytes);
      const priority = classifyPriority(url.pathname);
      await checkAndIncrementDailyBudget(env, priority, nowSec);

      let responseBytes: Uint8Array;

      switch (url.pathname) {
        case "/v1/auth/start":
          responseBytes = await handleAuthStart(request, env, body, nowSec);
          break;
        case "/v1/auth/finish":
          responseBytes = await handleAuthFinish(env, body, nowSec);
          break;
        case "/v1/accounts":
          responseBytes = await handleAccountGenesis(env, body, nowSec);
          break;
        case "/v1/control": {
          const session = await requireSession(request, env, nowSec, true);
          responseBytes = await handleControlAdvance(env, session, body, nowSec);
          break;
        }
        case "/v1/lookup":
          responseBytes = await handleLookup(env, body);
          break;
        case "/v1/packages/upload": {
          const session = await requireSession(request, env, nowSec, true);
          responseBytes = await handlePackagesUpload(env, session, body, nowSec);
          break;
        }
        case "/v1/packages/claim": {
          const session = await requireSession(request, env, nowSec, true);
          responseBytes = await handlePackageClaim(env, session, body, nowSec);
          break;
        }
        case "/v1/groups/advance": {
          const session = await requireSession(request, env, nowSec, true);
          responseBytes = await handleGroupAdvance(env, session, body, nowSec);
          break;
        }
        case "/v1/inbox/put": {
          const fields = decodeCborIntMap(body);
          const destDev = fields.get(1);
          if (!(destDev instanceof Uint8Array) || destDev.length !== 16) {
            throw new ApiError(400, "invalid_target", "Missing 16-byte destination_device_id.");
          }
          const destHex = toHex(destDev);
          const devRow = await env.YINWYR_ACCOUNTS.prepare(
            "SELECT write_cap_hash, is_revoked FROM devices WHERE device_id = ?"
          ).bind(destHex).first<{ write_cap_hash: string; is_revoked: number }>();

          if (!devRow || devRow.is_revoked !== 0) {
            throw new ApiError(404, "unknown_or_revoked_device", "Destination device unavailable.");
          }

          const stub = env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName(destHex));
          return stub.fetch(
            new Request("https://yinwyr-inbox/put", {
              method: "POST",
              headers: {
                "Content-Type": "application/cbor",
                "X-Write-Cap-Hash": devRow.write_cap_hash,
              },
              body,
            })
          );
        }
        case "/v1/inbox/pull": {
          const session = await requireSession(request, env, nowSec, true);
          const stub = env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName(session.deviceId));
          return stub.fetch(new Request("https://yinwyr-inbox/pull", { method: "POST", body }));
        }
        case "/v1/inbox/ack": {
          const session = await requireSession(request, env, nowSec, true);
          const stub = env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName(session.deviceId));
          return stub.fetch(new Request("https://yinwyr-inbox/ack", { method: "POST", body }));
        }
        case "/v1/history/stage":
        case "/v1/history/publish":
        case "/v1/history/read":
        case "/v1/history/head":
        case "/v1/history/retire": {
          if (env.YINWYR_ENABLE_HISTORY !== "true" && url.pathname !== "/v1/history/retire") {
            throw new ApiError(503, "history_disabled", "Cloud history sync is disabled pending qualification.");
          }
          const session = await requireSession(request, env, nowSec, true);
          const fields = decodeCborIntMap(body);
          const account = fields.get(1);
          if (!(account instanceof Uint8Array) || toHex(account) !== session.accountId)
            throw new ApiError(403, "archive_account", "Archive account mismatch.");
          if (url.pathname === "/v1/history/publish") {
            const writer = fields.get(2);
            if (!(writer instanceof Uint8Array) || toHex(writer) !== session.deviceId)
              throw new ApiError(403, "archive_writer", "Archive writer mismatch.");
          }
          const stub = env.YINWYR_HISTORY.get(env.YINWYR_HISTORY.idFromName(session.accountId));
          const subPath = url.pathname.replace("/v1/history", "");
          return stub.fetch(new Request(`https://yinwyr-history${subPath}`, { method: "POST", body }));
        }
        default:
          throw new ApiError(404, "not_found", "Unknown route.");
      }

      return new Response(responseBytes, {
        status: 200,
        headers: {
          "Content-Type": "application/cbor",
          "Cache-Control": "no-store",
        },
      });
    } catch (err) {
      if (err instanceof ApiError) {
        const headers: Record<string, string> = { "Content-Type": "application/json", "Cache-Control": "no-store" };
        if (err.retryAfterSeconds) headers["Retry-After"] = String(err.retryAfterSeconds);
        return new Response(JSON.stringify({ error: err.code, message: err.message }), {
          status: err.status,
          headers,
        });
      }
      return new Response(JSON.stringify({ error: "internal_error" }), {
        status: 500,
        headers: { "Content-Type": "application/json" },
      });
    }
  },
};

function classifyPriority(pathname: string): TrafficPriority {
  if (pathname === "/v1/control" || pathname === "/v1/history/retire") return "critical_revocation";
  if (pathname === "/v1/accounts") return "registration";
  if (pathname.startsWith("/v1/history/")) return "bulk_sync";
  return "ordinary";
}

async function readBoundedBody(request: Request, maxBytes: number): Promise<Uint8Array> {
  const declared = Number(request.headers.get("Content-Length") ?? "0");
  if (declared > maxBytes) {
    throw new ApiError(413, "payload_too_large", "Request body exceeds limit.");
  }
  const reader = request.body?.getReader();
  if (!reader) return new Uint8Array(0);

  const chunks: Uint8Array[] = [];
  let total = 0;
  while (true) {
    const { done, value } = await reader.read();
    if (done) break;
    if (value) {
      total += value.length;
      if (total > maxBytes) {
        await reader.cancel();
        throw new ApiError(413, "payload_too_large", "Request stream exceeded limit.");
      }
      chunks.push(value);
    }
  }
  const out = new Uint8Array(total);
  let offset = 0;
  for (const c of chunks) {
    out.set(c, offset);
    offset += c.length;
  }
  return out;
}
