import {
  handleControlAdvance,
  handleLookup,
  handlePackageClaim,
  handlePackagesUpload,
} from "./accounts.js";
import { completeLinkEnrollment } from "./link.js";
import {
  handleLinkDropCancel,
  handleLinkDropClaim,
  handleLinkDropCreateJoin,
  handleLinkDropCreateOffer,
  handleLinkDropPollNew,
  handleLinkDropStatusApprover,
  handleLinkDropSubmitReply,
  handleLinkDropSubmitRequest,
} from "./link-drop.js";
import { completeEnrollment } from "./enrollment.js";
import { readRecoveryRequest, rejectRecoveryRequest } from "./recovery-delay.js";
import { handleAlphaPasswordReset, handleDeviceSession, handlePasswordReset, handlePasswordSignIn, handleAuthStart, handleAuthLogout, handleRevokeSelf, renewalAccount, requireSession, trySession } from "./auth.js";
import { decodeCborIntMap } from "./cbor.js";
import { sha256, toHex } from "./crypto.js";
import { purgeStaleRowsIfDue } from "./retention.js";
import { updateMailboxCapability } from "./capabilities.js";
import { checkGroupOrders, handleGroupOrder } from "./group-order.js";
import { handleAuthorizedHistory } from "./archive-authority.js";
import { handleCallRoute, wakeAccounts } from "./calls.js";
import { handleInviteCreate, handleInviteResolve, handleInviteRevoke } from "./invites.js";
import { admitAddressDaily, admitGroupAdvance, admitIntroductionRecipient, checkAccountDailyBudget, checkAndIncrementDailyBudget, enforceInboxPutAddressLimit, enforceMailboxPutDailyLimit, enforceMailboxPutRateLimit, enforceRouteBurst, enforceRouteRateLimit, TrafficPriority } from "./quota.js";
import { ApiError, Env, LIMITS, type SessionContext } from "./types.js";

export { InboxMailbox } from "./inbox.js";
export { IntroductionMailbox } from "./introductions.js";
export { HistoryArchive } from "./history.js";
export { AttachmentStore } from "./attachments.js";

export default {
  // Retention and purge retries must not depend on someone signing in.
  async scheduled(controller: { scheduledTime: number }, env: Env): Promise<void> {
    await purgeStaleRowsIfDue(env, Math.floor(controller.scheduledTime / 1000));
  },

  async fetch(request: Request, env: Env): Promise<Response> {
    const url = new URL(request.url);
    const nowSec = Math.floor(Date.now() / 1000);

    try {
      // Never put credentials or capabilities in query parameters; block browser CORS by default.
      if (request.method === "OPTIONS") {
        return new Response(null, { status: 403 });
      }

      const cfTls = (request as Request & {
        cf?: { tlsVersion?: string; tlsCipher?: string; tlsClientKeyExchangeGroup?: string };
      }).cf;
      if (env.YINWYR_REQUIRE_PQ_TLS === "true") {
        if (cfTls?.tlsVersion !== "TLSv1.3" || cfTls.tlsClientKeyExchangeGroup !== "X25519MLKEM768") {
          throw new ApiError(426, "pq_tls_required", "TLS 1.3 with X25519MLKEM768 hybrid key exchange is required.");
        }
      }

      if (url.pathname === "/v1/health" && request.method === "GET") {
        const healthPayload: Record<string, unknown> = {
          status: "ok",
          historyEnabled: env.YINWYR_ENABLE_HISTORY === "true",
        };
        if (cfTls?.tlsVersion || cfTls?.tlsClientKeyExchangeGroup) {
          healthPayload.tls = {
            version: cfTls.tlsVersion ?? null,
            keyExchangeGroup: cfTls.tlsClientKeyExchangeGroup ?? null,
            isHybridPostQuantum: cfTls.tlsClientKeyExchangeGroup === "X25519MLKEM768",
          };
        }
        return withSecurityHeaders(new Response(JSON.stringify(healthPayload), {
          status: 200,
          headers: { "Content-Type": "application/json", "Cache-Control": "no-store" },
        }));
      }

      if (url.pathname === "/v1/socket" && request.method === "GET") {
        const session = await requireSession(request, env, nowSec, true, new Uint8Array(0));
        if (!session.tokenHash) throw new ApiError(401, "session_expired", "Session invalid or expired.");
        await checkAccountDailyBudget(env, session.accountId, nowSec);
        await checkAndIncrementDailyBudget(env, "ordinary", nowSec);
        const headers = new Headers(request.headers);
        headers.delete("Authorization");
        headers.delete("X-Yinwyr-Proof");
        headers.set("X-Yinwyr-Session-Expires", String(session.expiresAt));
        headers.set("X-Yinwyr-Session-Token", session.tokenHash);
        headers.set("X-Yinwyr-Account", session.accountId);
        headers.set("X-Yinwyr-Device", session.deviceId);
        const stub = env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName(session.deviceId));
        return stub.fetch(new Request("https://yinwyr-inbox/socket", { method: "GET", headers }));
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
      if ((url.pathname.startsWith("/v1/calls/") && env.YINWYR_ENABLE_CALLS !== "true") ||
          (url.pathname.startsWith("/v1/groups/") && env.YINWYR_ENABLE_GROUP_ORDERING !== "true") ||
          (url.pathname.startsWith("/v1/attachments/") && (env.YINWYR_ENABLE_ATTACHMENTS !== "true" || !env.YINWYR_MEDIA)) ||
          (["/v1/control","/v1/history/retire"].includes(url.pathname) && env.YINWYR_ENABLE_CONTROL !== "true") ||
          (url.pathname === "/v1/accounts" && env.YINWYR_ENABLE_ENROLLMENT !== "true") ||
          (url.pathname === "/v1/link/enroll" && (env.YINWYR_ENABLE_LINK !== "true" || env.YINWYR_ENABLE_CONTROL !== "true")) ||
          (url.pathname.startsWith("/v1/recovery/") && (env.YINWYR_ENABLE_CLEAN_DEVICE_RECOVERY !== "true" || env.YINWYR_ENABLE_CONTROL !== "true")) ||
          (url.pathname.startsWith("/v1/link/drop/") && (env.YINWYR_ENABLE_LINK !== "true" || env.YINWYR_ENABLE_CONTROL !== "true")) ||
          ((url.pathname.startsWith("/v1/owner/") || url.pathname==="/v1/inbox/sibling-put") && env.YINWYR_ENABLE_OWNER_RELAY!=="true")) {
        throw new ApiError(503, "authority_unavailable", "This feature is not enabled.");
      }
      const body = await readBoundedBody(request, LIMITS.maxBodyBytes);
      const priority = classifyPriority(url.pathname);
      // Shared capacity is charged only after a request proves it may spend it:
      // a verified session or a validated capability. Unauthenticated endpoints
      // draw from their own small daily row instead.
      const charge = (p: TrafficPriority = priority) => checkAndIncrementDailyBudget(env, p, nowSec);
      // Authorized work also spends a per-account daily row, so one signed-in account
      // cannot drain the shared ordinary budget for everyone.
      const chargeSession = async (accountId: string, kind: "ordinary" | "receive" = "ordinary") => {
        // Charge the per-account row first so a capped account cannot keep spending
        // the shared row on requests that will be refused anyway.
        await checkAccountDailyBudget(env, accountId, nowSec, kind);
        await charge();
      };

      let responseBytes: Uint8Array;

      switch (url.pathname) {
        case "/v1/auth/start":
          // The per-address limit runs first, so an address over its limit stops
          // spending the row that every other sign-in shares.
          responseBytes = await handleAuthStart(request, env, body, nowSec, async () => {
            const owner = await renewalAccount(request, env, body, nowSec);
            if (owner) {
              await checkAccountDailyBudget(env, owner, nowSec, "renewal");
              await charge("device_renewal");
            } else {
              await admitAddressDaily(env, request, "auth", nowSec);
              await charge("unauthenticated");
            }
          });
          break;
        case "/v1/auth/finish": {
          await enforceRouteRateLimit(env, request, "auth", nowSec);
          try {
            responseBytes = await handlePasswordSignIn(env, body, nowSec, async () => { await charge("unauthenticated"); });
          } catch (error) {
            // Junk that never proves the registered device must not spend the
            // sign-in row other people need; it spends the failed row instead.
            if (error instanceof ApiError && error.status === 401) {
              try { await checkAndIncrementDailyBudget(env, "failed_critical", nowSec); } catch { /* keep the 401 */ }
            }
            throw error;
          }
          break;
        }
        case "/v1/auth/device": {
          await enforceRouteBurst(env, request, "auth", nowSec);
          const owner = await renewalAccount(request, env, body, nowSec);
          if (owner) await checkAccountDailyBudget(env, owner, nowSec, "renewal");
          else await admitAddressDaily(env, request, "auth", nowSec);
          try {
            responseBytes = await handleDeviceSession(env, body, nowSec, async (accountId) => {
              if (!owner) await checkAccountDailyBudget(env, accountId, nowSec, "renewal");
              await charge("device_renewal");
            });
          } catch (error) {
            if (error instanceof ApiError && error.status === 401) {
              try { await checkAndIncrementDailyBudget(env, "failed_critical", nowSec); } catch { /* keep the 401 */ }
            }
            throw error;
          }
          break;
        }
        case "/v1/auth/password/reset":
          await enforceRouteRateLimit(env, request, "auth", nowSec);
          try {
            responseBytes = await handlePasswordReset(env, body, nowSec, async () => { await charge("unauthenticated"); });
          } catch (error) {
            if (error instanceof ApiError && error.status === 401) {
              try { await checkAndIncrementDailyBudget(env, "failed_critical", nowSec); } catch { /* keep the 401 */ }
            }
            throw error;
          }
          break;
        case "/v1/auth/password/reset-alpha":
          await enforceRouteRateLimit(env, request, "auth", nowSec);
          try {
            responseBytes = await handleAlphaPasswordReset(env, body, nowSec, async () => { await charge("unauthenticated"); });
          } catch (error) {
            if (error instanceof ApiError && error.status === 401) {
              try { await checkAndIncrementDailyBudget(env, "failed_critical", nowSec); } catch { /* keep the 401 */ }
            }
            throw error;
          }
          break;
        case "/v1/auth/logout": {
          await enforceRouteRateLimit(env, request, "auth", nowSec);
          responseBytes = await handleAuthLogout(request, env, body, nowSec, async (accountId) => {
            await checkAccountDailyBudget(env, accountId, nowSec);
            await charge();
          });
          break;
        }
        case "/v1/auth/revoke-self": {
          await enforceRouteRateLimit(env, request, "auth", nowSec, 20);
          try {
            responseBytes = await handleRevokeSelf(env, body, nowSec, async () => { await charge("unauthenticated"); });
          } catch (error) {
            if (error instanceof ApiError && error.status === 401) {
              try { await checkAndIncrementDailyBudget(env, "failed_critical", nowSec); } catch { /* keep the 401 */ }
            }
            throw error;
          }
          break;
        }
        case "/v1/recovery/reset":
          await enforceRouteRateLimit(env, request, "recovery", nowSec, 20);
          responseBytes = await completeEnrollment(env, body, nowSec, true, async () => { await charge("recovery"); });
          break;
        case "/v1/recovery/status": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          responseBytes = await readRecoveryRequest(env.YINWYR_ACCOUNTS, session, body);
          break;
        }
        case "/v1/recovery/reject": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          responseBytes = await rejectRecoveryRequest(env.YINWYR_ACCOUNTS, session, body, nowSec);
          break;
        }
        case "/v1/link/enroll":
          await enforceRouteRateLimit(env, request, "recovery", nowSec, 20);
          responseBytes = await completeLinkEnrollment(env, body, nowSec, async () => { await charge("recovery"); });
          break;
        case "/v1/link/drop/create-offer": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          responseBytes = await handleLinkDropCreateOffer(env, session, body, nowSec);
          break;
        }
        case "/v1/link/drop/create-join":
          await enforceRouteRateLimit(env, request, "link_drop_join", nowSec, 15);
          responseBytes = await handleLinkDropCreateJoin(env, body, nowSec, async () => { await charge("unauthenticated"); });
          break;
        case "/v1/link/drop/claim": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          responseBytes = await handleLinkDropClaim(env, session, body, nowSec);
          break;
        }
        case "/v1/link/drop/submit-request":
          await enforceRouteRateLimit(env, request, "link_drop_poll", nowSec, 60);
          await charge("unauthenticated");
          responseBytes = await handleLinkDropSubmitRequest(env, body, nowSec);
          break;
        case "/v1/link/drop/status-approver": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          responseBytes = await handleLinkDropStatusApprover(env, session, body, nowSec);
          break;
        }
        case "/v1/link/drop/submit-reply": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          responseBytes = await handleLinkDropSubmitReply(env, session, body, nowSec);
          break;
        }
        case "/v1/link/drop/poll-new":
          await enforceRouteRateLimit(env, request, "link_drop_poll", nowSec, 60);
          await charge("unauthenticated");
          responseBytes = await handleLinkDropPollNew(env, body, nowSec);
          break;
        case "/v1/link/drop/cancel": {
          await enforceRouteRateLimit(env, request, "link_drop_poll", nowSec, 60);
          const cancelSession = await trySession(request, env, nowSec, body);
          if (cancelSession) await chargeSession(cancelSession.accountId);
          else await charge("unauthenticated");
          responseBytes = await handleLinkDropCancel(env, cancelSession, body, nowSec);
          break;
        }
        case "/v1/accounts":
          // One address gets a small allowance first (the route limit above);
          // the shared registration row is charged inside enrollment only
          // after the device proof verifies, so junk submissions from many
          // addresses cannot empty it.
          await enforceRouteRateLimit(env, request, "registration", nowSec, 20);
          responseBytes = await completeEnrollment(env, body, nowSec, false, async () => { await charge(); });
          break;
        case "/v1/control": {
          const session = await requireCriticalSession(request, env, nowSec, body);
          responseBytes = await handleControlAdvance(env, session, body, nowSec);
          break;
        }
        case "/v1/lookup": {
          await enforceRouteRateLimit(env, request, "directory", nowSec, 120);
          // Our client looks people up without a session, so the service can't
          // tell who asked. Those lookups spend the directory row; one that
          // does carry a session charges its account instead.
          const lookupSession = await trySession(request, env, nowSec, body);
          if (lookupSession) await chargeSession(lookupSession.accountId);
          else await charge("directory");
          responseBytes = await handleLookup(env, body);
          break;
        }
        case "/v1/invites/create": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          responseBytes = await handleInviteCreate(env, session, body, nowSec);
          break;
        }
        case "/v1/invites/revoke": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          responseBytes = await handleInviteRevoke(env, session, body);
          break;
        }
        case "/v1/invites/resolve": {
          await enforceRouteRateLimit(env, request, "directory", nowSec, 120);
          const inviteSession = await trySession(request, env, nowSec, body);
          if (inviteSession) await chargeSession(inviteSession.accountId);
          else await charge("directory");
          responseBytes = await handleInviteResolve(env, body, nowSec);
          break;
        }
        case "/v1/introductions/put": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          const introFields = decodeCborIntMap(body);
          const recipient = introFields.get(1);
          if (introFields.size !== 5 || !(recipient instanceof Uint8Array) || recipient.length !== 32) {
            throw new ApiError(400, "invalid_introduction", "Missing recipient account.");
          }
          const recipientHex = toHex(recipient);
          if (recipientHex === session.accountId) {
            throw new ApiError(400, "invalid_introduction", "Cannot introduce to yourself.");
          }
          const target = await env.YINWYR_ACCOUNTS.prepare(
            "SELECT account_id FROM accounts WHERE account_id = ? AND is_retired = 0"
          ).bind(recipientHex).first();
          if (!target) throw new ApiError(404, "not_found", "Account not found.");
          await admitIntroductionRecipient(env, session.accountId, recipientHex, nowSec);
          const introStub = env.YINWYR_INTRODUCTIONS.get(env.YINWYR_INTRODUCTIONS.idFromName(recipientHex));
          const stored = await introStub.fetch(new Request("https://yinwyr-introductions/put", {
            method: "POST", body,
            headers: { "Content-Type": "application/cbor", "X-Account": session.accountId, "X-Device": session.deviceId },
          }));
          if (stored.ok) await wakeAccounts(env, [recipientHex]);
          return withSecurityHeaders(stored);
        }
        case "/v1/introductions/list":
        case "/v1/introductions/ack": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          const introStub = env.YINWYR_INTRODUCTIONS.get(env.YINWYR_INTRODUCTIONS.idFromName(session.accountId));
          return withSecurityHeaders(await introStub.fetch(new Request("https://yinwyr-introductions/" + url.pathname.split("/").at(-1), {
            method: "POST", body,
          })));
        }
        case "/v1/packages/upload": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          responseBytes = await handlePackagesUpload(env, session, body, nowSec);
          break;
        }
        case "/v1/packages/claim": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          responseBytes = await handlePackageClaim(env, session, body, nowSec);
          break;
        }
        case "/v1/groups/check": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId, "receive");
          responseBytes = await checkGroupOrders(env, body);
          break;
        }
        case "/v1/groups/advance":
        case "/v1/groups/read": {
          // Ordering slots are no longer anonymous: a signed-in session is
          // required and each advance spends the caller's per-account daily
          // row, so slots cannot be filled by unauthenticated requests. Every
          // sync reads each chat's slot, so this stays off the per-address
          // allowance for lookups.
          const session = await requireSession(request, env, nowSec, true, body);
          const advance = url.pathname === "/v1/groups/advance";
          await chargeSession(session.accountId, advance ? "ordinary" : "receive");
          if (advance) await admitGroupAdvance(env, session.accountId, body.length, nowSec);
          responseBytes=await handleGroupOrder(env,body,nowSec,advance);
          break;
        }
        case "/v1/inbox/capability": {
          const session=await requireSession(request,env,nowSec,true,body);
          await chargeSession(session.accountId);
          responseBytes=await updateMailboxCapability(env,session,body,nowSec);
          break;
        }
        case "/v1/inbox/put":
        case "/v1/inbox/sibling-put": {
          const source=url.pathname==="/v1/inbox/sibling-put"?await requireSession(request,env,nowSec,true,body):null;
          const fields = decodeCborIntMap(body);
          const destDev = fields.get(1);
          const capability=fields.get(2);
          if(!(capability instanceof Uint8Array) || capability.length!==32)
            throw new ApiError(400,"invalid_capability","Invalid mailbox write capability.");
          if (!(destDev instanceof Uint8Array) || destDev.length !== 16) {
            throw new ApiError(400, "invalid_target", "Missing 16-byte destination_device_id.");
          }
          const destHex = toHex(destDev);
          // Count the attempt per address before the capability D1 read, so a
          // wrong-capability flood is bounded without paying the read each time.
          await enforceInboxPutAddressLimit(env, request, nowSec);
          const devRow = await env.YINWYR_ACCOUNTS.prepare(
            "SELECT d.is_revoked,a.is_retired,c.capability_hash FROM devices d JOIN accounts a ON a.account_id=d.account_id LEFT JOIN mailbox_capabilities c ON c.device_id=d.device_id AND c.capability_hash=? AND c.is_active=1 AND ((? IS NULL AND c.source_device_id IS NULL) OR (c.source_device_id=? AND EXISTS(SELECT 1 FROM devices source JOIN sessions s ON s.device_id=source.device_id AND s.account_id=source.account_id WHERE source.device_id=c.source_device_id AND source.account_id=d.account_id AND source.is_revoked=0 AND s.token_hash=? AND s.scope='linked' AND s.expires_at>?))) WHERE d.device_id=?"
          ).bind(toHex(await sha256(capability)),source?.deviceId??null,source?.deviceId??null,source?.tokenHash??null,nowSec,destHex).first<{ capability_hash: string|null; is_revoked: number; is_retired:number }>();

          if (!devRow || devRow.is_revoked !== 0 || devRow.is_retired!==0) {
            throw new ApiError(404, "unknown_or_revoked_device", "Destination device unavailable.");
          }

          if(!devRow.capability_hash) throw new ApiError(403,"invalid_capability","Mailbox write capability rejected.");
          if (source) await checkAccountDailyBudget(env, source.accountId, nowSec);
          // Per-destination daily row: one mailbox cannot be filled within a
          // day by many capabilities, only by the destination itself draining.
          await enforceMailboxPutDailyLimit(env, destHex, nowSec);
          await enforceMailboxPutRateLimit(env, destHex, nowSec);
          await charge();
          const stub = env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName(destHex));
          return withSecurityHeaders(await stub.fetch(
            new Request("https://yinwyr-inbox/put", {
              method: "POST",
              headers: {
                "Content-Type": "application/cbor",
                "X-Write-Cap-Hash": devRow.capability_hash,
                "X-Yinwyr-Priority": url.pathname === "/v1/inbox/sibling-put" ? "control" : "ordinary",
              },
              body,
            })
          ));
        }
        case "/v1/inbox/pull": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId, "receive");
          const stub = env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName(session.deviceId));
          return withSecurityHeaders(await stub.fetch(new Request("https://yinwyr-inbox/pull", { method: "POST", body })));
        }
        case "/v1/inbox/ack": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          const stub = env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName(session.deviceId));
          return withSecurityHeaders(await stub.fetch(new Request("https://yinwyr-inbox/ack", { method: "POST", body })));
        }
        case "/v1/owner/put": {
          const session=await requireSession(request,env,nowSec,true,body);
          const f=decodeCborIntMap(body), target=f.get(1);
          if(f.size!==5 || !(target instanceof Uint8Array)||target.length!==16||toHex(target)===session.deviceId)
            throw new ApiError(400,"invalid_owner_target","Invalid owner mailbox target.");
          const dest=toHex(target);
          const allowed=await env.YINWYR_ACCOUNTS.prepare(`SELECT 1 AS ok FROM devices d
            JOIN accounts a ON a.account_id=d.account_id
            JOIN devices source ON source.account_id=a.account_id
            JOIN sessions s ON s.device_id=source.device_id AND s.account_id=a.account_id
            WHERE d.device_id=? AND source.device_id=? AND a.account_id=? AND a.is_retired=0 AND d.is_revoked=0
              AND source.is_revoked=0 AND s.token_hash=? AND s.scope='linked' AND s.expires_at>?`)
            .bind(dest,session.deviceId,session.accountId,session.tokenHash??null,nowSec).first();
          if(!allowed)throw new ApiError(403,"owner_target_denied","Active same-account device required.");
          await chargeSession(session.accountId);
          const stub=env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName("owner:"+dest));
          const response = await stub.fetch(new Request("https://yinwyr-inbox/owner-put",{
            method:"POST", headers:{"X-Yinwyr-Priority":"control"}, body
          }));
          if (response.ok) {
            const wake = env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName(dest));
            try {
              await wake.fetch(new Request("https://yinwyr-inbox/wake", { method: "POST" }));
            } catch {
              // Reconnect still drains the owner mailbox.
            }
          }
          return withSecurityHeaders(response);
        }
        case "/v1/owner/pull":
        case "/v1/owner/ack": {
          const session=await requireSession(request,env,nowSec,true,body);
          await chargeSession(session.accountId);
          const stub=env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName("owner:"+session.deviceId));
          return withSecurityHeaders(await stub.fetch(new Request("https://yinwyr-inbox/"+(url.pathname.endsWith("/pull")?"pull":"ack"),{method:"POST",body})));
        }
        case "/v1/attachments/reserve":
        case "/v1/attachments/put":
        case "/v1/attachments/complete":
        case "/v1/attachments/read":
        case "/v1/attachments/cancel":
        case "/v1/attachments/delete": {
          const session = await requireSession(request, env, nowSec, true, body);
          await chargeSession(session.accountId);
          const media = env.YINWYR_MEDIA!;
          const stub = media.get(media.idFromName("bounded-pilot-v1"));
          return withSecurityHeaders(await stub.fetch(new Request("https://yinwyr-media/" + url.pathname.split("/").at(-1), {
            method: "POST", body,
            headers: { "X-Account": session.accountId, "X-Device": session.deviceId },
          })));
        }
        case "/v1/history/stage":
        case "/v1/history/publish":
        case "/v1/history/read":
        case "/v1/history/head":
        case "/v1/history/retire": {
          if (url.pathname !== "/v1/history/retire" && env.YINWYR_ENABLE_HISTORY !== "true") {
            throw new ApiError(503, "history_disabled", "Cloud history sync is disabled pending qualification.");
          }
          const session = url.pathname === "/v1/history/retire"
            ? await requireCriticalSession(request, env, nowSec, body)
            : await requireSession(request, env, nowSec, true, body);
          if (url.pathname !== "/v1/history/retire") await chargeSession(session.accountId);
          return withSecurityHeaders(await handleAuthorizedHistory(env,session,url.pathname.replace("/v1/history",""),body,nowSec));
        }
        default:
          if (url.pathname.startsWith("/v1/calls/")) {
            const session = await requireSession(request, env, nowSec, true, body);
            await chargeSession(session.accountId);
            responseBytes = await handleCallRoute(env, session, url.pathname.slice("/v1/calls/".length), body, nowSec);
            break;
          }
          throw new ApiError(404, "not_found", "Unknown route.");
      }

      return new Response(responseBytes, {
        status: 200,
        headers: {
          "Content-Type": "application/cbor",
          "Cache-Control": "no-store",
          "X-Content-Type-Options": "nosniff",
          "Referrer-Policy": "no-referrer",
        },
      });
    } catch (err) {
      if (err instanceof ApiError) {
        const headers: Record<string, string> = {
          "Content-Type": "application/json",
          "Cache-Control": "no-store",
          "X-Content-Type-Options": "nosniff",
          "Referrer-Policy": "no-referrer",
        };
        if (err.retryAfterSeconds) headers["Retry-After"] = String(err.retryAfterSeconds);
        return new Response(JSON.stringify({ error: err.code, message: err.message, ...err.details }), {
          status: err.status,
          headers,
        });
      }
      return new Response(JSON.stringify({ error: "internal_error" }), {
        status: 500,
        headers: {
          "Content-Type": "application/json",
          "Cache-Control": "no-store",
          "X-Content-Type-Options": "nosniff",
          "Referrer-Policy": "no-referrer",
        },
      });
    }
  },
};

// Only an authenticated session can spend the critical reserve. A failed attempt
// proves nothing, so it spends its own failed-critical row: junk requests must not
// use up the budget that authorized delivery or sign-in depends on.
async function requireCriticalSession(request: Request, env: Env, nowSec: number,
  body: Uint8Array): Promise<SessionContext> {
  let session: SessionContext;
  try {
    session = await requireSession(request, env, nowSec, true, body);
  } catch (error) {
    await checkAndIncrementDailyBudget(env, "failed_critical", nowSec).catch(() => undefined);
    throw error;
  }
  await checkAccountDailyBudget(env, session.accountId, nowSec, "critical");
  await checkAndIncrementDailyBudget(env, "critical_revocation", nowSec);
  return session;
}

function classifyPriority(pathname: string): TrafficPriority {
  if (pathname === "/v1/control" || pathname === "/v1/history/retire") return "critical_revocation";
  if (pathname === "/v1/accounts") return "registration";
  if (pathname.startsWith("/v1/history/")) return "bulk_sync";
  if (pathname.startsWith("/v1/attachments/") && !/\/(cancel|delete)$/.test(pathname)) return "bulk_sync";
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

function withSecurityHeaders(response: Response): Response {
  if (response.status === 101) return response;
  const headers = new Headers(response.headers);
  if (!headers.has("Cache-Control")) headers.set("Cache-Control", "no-store");
  headers.set("X-Content-Type-Options", "nosniff");
  headers.set("Referrer-Policy", "no-referrer");
  return new Response(response.body, {
    status: response.status,
    statusText: response.statusText,
    headers,
  });
}
