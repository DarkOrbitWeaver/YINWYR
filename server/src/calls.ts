import { decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { fromHex, toHex } from "./crypto.js";
import { ApiError, type Env, type SessionContext } from "./types.js";

const CALL_RING_SECONDS = 120;
const CALL_LIFETIME_SECONDS = 4 * 3600;
const MAX_INVITEES = 32;
const MAX_SDP_BYTES = 65_536;
const SFU_BASE_URL = "https://rtc.live.cloudflare.com/v1";
const TRACK_NAME_PATTERN = /^w:[0-9a-f]{64}:[0-9a-f]{32}:[123]$/;
const SFU_SESSION_PATTERN = /^[0-9A-Za-z._-]{8,128}$/;

type CallRow = {
  call_id: string;
  context_hash: string;
  initiator_account_id: string;
  initiator_device_id: string;
  state: "ringing" | "active" | "ended";
  created_at: number;
  expires_at: number;
  ended_at: number | null;
};

type MemberRow = {
  call_id: string;
  account_id: string;
  role: "initiator" | "invitee";
  state: "invited" | "joined" | "declined" | "left";
  device_id: string | null;
  sfu_session_id: string | null;
  sfu_receive_session_id: string | null;
  joined_at: number | null;
  updated_at: number;
};

type SfuConfig = { appId: string; secret: string };
type SessionDescription = { type: "offer" | "answer"; sdp: string };

export async function handleCallRoute(
  env: Env,
  session: SessionContext,
  action: string,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  const sfu = requireSfuConfig(env);
  switch (action) {
    case "open":
      return await openCall(env, session, body, nowSec);
    case "pending":
      return await pendingCalls(env, session, body, nowSec);
    case "join":
      return await joinCall(env, session, body, nowSec);
    case "state":
      return await callState(env, session, body, nowSec);
    case "decline":
      return await declineCall(env, session, body, nowSec);
    case "leave":
      return await leaveCall(env, session, body, nowSec);
    case "sfu/session":
      return await sfuSession(env, sfu, session, body, nowSec);
    case "sfu/publish":
      return await sfuPublish(env, sfu, session, body, nowSec);
    case "sfu/subscribe":
      return await sfuSubscribe(env, sfu, session, body, nowSec);
    case "sfu/renegotiate":
      return await sfuRenegotiate(env, sfu, session, body, nowSec);
    default:
      throw new ApiError(404, "not_found", "Unknown call route.");
  }
}

async function openCall(env: Env, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const fields = decodeExact(body, 3);
  const callId = readBytes(fields.get(1), 32, "call_id");
  const contextHash = readBytes(fields.get(2), 32, "context_hash");
  const rawInvitees = fields.get(3);
  if (!Array.isArray(rawInvitees) || rawInvitees.length === 0 || rawInvitees.length > MAX_INVITEES)
    throw new ApiError(400, "invalid_invitees", "Supply 1 to 32 invitee account IDs.");

  const inviteeHex: string[] = [];
  const seen = new Set<string>();
  for (const raw of rawInvitees) {
    const account = toHex(readBytes(raw, 32, "invitee"));
    if (account === session.accountId) throw new ApiError(400, "self_invite", "The call initiator cannot invite itself.");
    if (!seen.add(account)) throw new ApiError(400, "duplicate_invitee", "Duplicate invitee account ID.");
    inviteeHex.push(account);
  }

  const placeholders = inviteeHex.map(() => "?").join(",");
  const available = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT account_id FROM accounts WHERE is_retired = 0 AND account_id IN (${placeholders})`
  ).bind(...inviteeHex).all<{ account_id: string }>();
  if ((available.results?.length ?? 0) !== inviteeHex.length)
    throw new ApiError(404, "invitee_unavailable", "One or more invitee accounts are unavailable.");

  const callIdHex = toHex(callId);
  const existing = await loadCall(env, callIdHex);
  if (existing) {
    if (existing.initiator_account_id === session.accountId &&
        existing.context_hash === toHex(contextHash) && existing.expires_at > nowSec)
      return await encodeState(env, existing);
    throw new ApiError(409, "call_exists", "Call ID is already in use.");
  }

  const expiresAt = nowSec + CALL_LIFETIME_SECONDS;
  const statements: D1PreparedStatement[] = [
    env.YINWYR_ACCOUNTS.prepare(
      "INSERT INTO call_sessions(call_id, context_hash, initiator_account_id, initiator_device_id, state, created_at, expires_at) VALUES(?, ?, ?, ?, 'ringing', ?, ?)"
    ).bind(callIdHex, toHex(contextHash), session.accountId, session.deviceId, nowSec, expiresAt),
    env.YINWYR_ACCOUNTS.prepare(
      "INSERT INTO call_members(call_id, account_id, role, state, device_id, joined_at, updated_at) VALUES(?, ?, 'initiator', 'joined', ?, ?, ?)"
    ).bind(callIdHex, session.accountId, session.deviceId, nowSec, nowSec),
  ];
  for (const invitee of inviteeHex) {
    statements.push(env.YINWYR_ACCOUNTS.prepare(
      "INSERT INTO call_members(call_id, account_id, role, state, updated_at) VALUES(?, ?, 'invitee', 'invited', ?)"
    ).bind(callIdHex, invitee, nowSec));
  }

  try {
    await env.YINWYR_ACCOUNTS.batch(statements);
  } catch {
    const raced = await loadCall(env, callIdHex);
    if (raced && raced.initiator_account_id === session.accountId && raced.context_hash === toHex(contextHash) &&
        raced.expires_at > nowSec)
      return await encodeState(env, raced);
    throw new ApiError(409, "call_exists", "Call ID is already in use.");
  }

  await wakeAccounts(env, inviteeHex);
  const stored = await loadCall(env, callIdHex);
  if (!stored) throw new ApiError(500, "call_not_stored", "Call session could not be stored.");
  return await encodeState(env, stored);
}

async function pendingCalls(env: Env, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  decodeExact(body, 0);
  const result = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT s.call_id, s.context_hash, s.initiator_account_id, s.initiator_device_id, s.created_at, s.expires_at
       FROM call_members m
       JOIN call_sessions s ON s.call_id = m.call_id
      WHERE m.account_id = ? AND m.role = 'invitee' AND m.state = 'invited' AND m.device_id IS NULL
        AND s.state IN ('ringing', 'active') AND s.expires_at > ? AND s.created_at > ?
      ORDER BY s.created_at DESC LIMIT 16`
  ).bind(session.accountId, nowSec, nowSec - CALL_RING_SECONDS)
    .all<{
      call_id: string;
      context_hash: string;
      initiator_account_id: string;
      initiator_device_id: string;
      created_at: number;
      expires_at: number;
    }>();

  const rows: CborValue[] = [];
  for (const row of result.results ?? []) {
    rows.push(new Map<number, CborValue>([
      [1, fromHex(row.call_id)],
      [2, fromHex(row.context_hash)],
      [3, fromHex(row.initiator_account_id)],
      [4, fromHex(row.initiator_device_id)],
      [5, row.created_at],
      [6, row.expires_at],
    ]));
  }
  return encodeCbor(rows);
}

async function joinCall(env: Env, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const callIdHex = readCallId(body, 1);
  const call = await requireUsableCall(env, callIdHex, nowSec);
  let member = await loadMember(env, callIdHex, session.accountId);
  if (!member) throw new ApiError(404, "call_not_found", "Call session was not found.");
  if (member.state === "joined") {
    if (member.device_id !== session.deviceId)
      throw new ApiError(409, "call_answered_elsewhere", "Another device already joined this call.");
    return await encodeState(env, call);
  }
  if (member.state !== "invited") throw new ApiError(403, "call_unavailable", "This call is no longer available.");
  if (member.device_id !== null && member.device_id !== session.deviceId)
    throw new ApiError(409, "call_answered_elsewhere", "Another device already joined this call.");

  const update = await env.YINWYR_ACCOUNTS.prepare(
    `UPDATE call_members SET state = 'joined', device_id = ?, joined_at = ?, updated_at = ?
      WHERE call_id = ? AND account_id = ? AND state = 'invited' AND (device_id IS NULL OR device_id = ?)`
  ).bind(session.deviceId, nowSec, nowSec, callIdHex, session.accountId, session.deviceId).run();
  if ((update.meta?.changes ?? 0) !== 1) {
    member = await loadMember(env, callIdHex, session.accountId);
    if (!member || member.state !== "joined" || member.device_id !== session.deviceId)
      throw new ApiError(409, "call_join_race", "Call membership changed; refresh and try again.");
  }
  await env.YINWYR_ACCOUNTS.prepare(
    "UPDATE call_sessions SET state = 'active' WHERE call_id = ? AND state = 'ringing'"
  ).bind(callIdHex).run();
  await wakeCallMembers(env, callIdHex, session.accountId);
  return await encodeState(env, (await loadCall(env, callIdHex)) ?? call);
}

async function callState(env: Env, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const callIdHex = readCallId(body, 1);
  const member = await loadMember(env, callIdHex, session.accountId);
  if (!member) throw new ApiError(404, "call_not_found", "Call session was not found.");
  const call = await requireUsableCall(env, callIdHex, nowSec);
  return await encodeState(env, call);
}

async function declineCall(env: Env, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const callIdHex = readCallId(body, 1);
  await requireUsableCall(env, callIdHex, nowSec);
  const member = await loadMember(env, callIdHex, session.accountId);
  if (!member) throw new ApiError(404, "call_not_found", "Call session was not found.");
  if (member.role !== "invitee") throw new ApiError(403, "call_unavailable", "Only an invitee can decline this call.");
  if (member.state === "declined") return ok();
  if (member.state !== "invited") throw new ApiError(409, "call_unavailable", "This call is no longer ringing.");

  await env.YINWYR_ACCOUNTS.prepare(
    `UPDATE call_members SET state = 'declined', device_id = ?, updated_at = ?
      WHERE call_id = ? AND account_id = ? AND state = 'invited'`
  ).bind(session.deviceId, nowSec, callIdHex, session.accountId).run();
  await endIfNobodyCanAnswer(env, callIdHex, nowSec);
  await wakeCallMembers(env, callIdHex, session.accountId);
  return ok();
}

async function leaveCall(env: Env, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const callIdHex = readCallId(body, 1);
  const call = await requireUsableCall(env, callIdHex, nowSec);
  const member = await loadMember(env, callIdHex, session.accountId);
  if (!member) throw new ApiError(404, "call_not_found", "Call session was not found.");
  if (member.state === "left") return ok();
  if (member.state !== "joined" && member.state !== "invited")
    throw new ApiError(403, "call_unavailable", "This participant is not in the call.");
  if (member.state === "joined" && member.device_id !== session.deviceId)
    throw new ApiError(409, "call_device_mismatch", "This call belongs to another device.");

  await env.YINWYR_ACCOUNTS.prepare(
    `UPDATE call_members SET state = 'left', sfu_session_id = NULL, sfu_receive_session_id = NULL, updated_at = ?
      WHERE call_id = ? AND account_id = ?`
  ).bind(nowSec, callIdHex, session.accountId).run();
  if (member.device_id) {
    await env.YINWYR_ACCOUNTS.prepare(
      "DELETE FROM call_tracks WHERE call_id = ? AND device_id = ?"
    ).bind(callIdHex, member.device_id).run();
  }

  const total = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT COUNT(*) AS count FROM call_members WHERE call_id = ?"
  ).bind(callIdHex).first<{ count: number }>();
  if ((total?.count ?? 2) <= 2) {
    await env.YINWYR_ACCOUNTS.prepare(
      "UPDATE call_sessions SET state = 'ended', ended_at = ? WHERE call_id = ? AND state != 'ended'"
    ).bind(nowSec, callIdHex).run();
  } else {
    await endIfNobodyCanAnswer(env, callIdHex, nowSec);
  }
  if (call.state !== "ended") await wakeCallMembers(env, callIdHex, session.accountId);
  return ok();
}

async function sfuSession(env: Env, sfu: SfuConfig, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const callIdHex = readCallId(body, 1);
  const call = await requireUsableCall(env, callIdHex, nowSec);
  const member = await requireJoinedMember(env, callIdHex, session, nowSec);
  let publishSessionId = member.sfu_session_id;
  let receiveSessionId = member.sfu_receive_session_id;
  if (!publishSessionId) publishSessionId = readSfuSessionId(await sfuFetch(sfu, "/sessions/new", "POST"));
  if (!receiveSessionId) receiveSessionId = readSfuSessionId(await sfuFetch(sfu, "/sessions/new", "POST"));

  const updated = await env.YINWYR_ACCOUNTS.prepare(
    `UPDATE call_members SET sfu_session_id = ?, sfu_receive_session_id = ?
      WHERE call_id = ? AND account_id = ? AND device_id = ? AND state = 'joined'`
  ).bind(publishSessionId, receiveSessionId, callIdHex, session.accountId, session.deviceId).run();
  if ((updated.meta?.changes ?? 0) !== 1)
    throw new ApiError(409, "call_membership_changed", "Call membership changed; rejoin before continuing.");
  return encodeCbor(new Map<number, CborValue>([
    [1, publishSessionId],
    [2, receiveSessionId],
    [3, call.expires_at],
  ]));
}

async function sfuPublish(env: Env, sfu: SfuConfig, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const fields = decodeExact(body, 5);
  const callIdHex = toHex(readBytes(fields.get(1), 32, "call_id"));
  const sessionId = readSfuSessionName(fields.get(2));
  const mid = readPattern(fields.get(3), /^[0-9A-Za-z_-]{1,32}$/, "Invalid media section ID.");
  const trackKind = readTrackKind(fields.get(4));
  const offerSdp = readSdp(fields.get(5));
  await requireUsableCall(env, callIdHex, nowSec);
  const member = await requireJoinedMember(env, callIdHex, session, nowSec);
  if (member.sfu_session_id !== sessionId)
    throw new ApiError(403, "sfu_session_mismatch", "SFU session does not belong to this device.");

  const trackName = makeTrackName(callIdHex, session.deviceId, trackKind);
  const result = await sfuFetch(sfu, `/sessions/${sessionId}/tracks/new`, "POST", {
    sessionDescription: { type: "offer", sdp: offerSdp },
    tracks: [{ location: "local", mid, trackName }],
  });
  const description = readSfuDescription(result);
  const requiresRenegotiation = readSfuRenegotiation(result);
  await env.YINWYR_ACCOUNTS.prepare(
    `INSERT INTO call_tracks(call_id, device_id, track_kind, track_name, created_at)
     VALUES(?, ?, ?, ?, ?)
     ON CONFLICT(call_id, device_id, track_kind) DO UPDATE SET track_name = excluded.track_name, created_at = excluded.created_at`
  ).bind(callIdHex, session.deviceId, trackKind, trackName, nowSec).run();

  return encodeCbor(new Map<number, CborValue>([
    [1, description.type],
    [2, description.sdp],
    [3, requiresRenegotiation],
    [4, trackName],
  ]));
}

async function sfuSubscribe(env: Env, sfu: SfuConfig, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const fields = decodeExact(body, 5);
  const callIdHex = toHex(readBytes(fields.get(1), 32, "call_id"));
  const sessionId = readSfuSessionName(fields.get(2));
  const remoteSessionId = readSfuSessionName(fields.get(3));
  const remoteDeviceHex = toHex(readBytes(fields.get(4), 16, "remote_device_id"));
  const trackKind = readTrackKind(fields.get(5));
  await requireUsableCall(env, callIdHex, nowSec);
  const member = await requireJoinedMember(env, callIdHex, session, nowSec);
  if (member.sfu_receive_session_id !== sessionId)
    throw new ApiError(403, "sfu_session_mismatch", "SFU session does not belong to this device.");
  if (remoteDeviceHex === session.deviceId)
    throw new ApiError(400, "self_subscribe", "A participant cannot subscribe to its own track.");

  const remote = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT device_id, sfu_session_id FROM call_members
      WHERE call_id = ? AND device_id = ? AND state = 'joined'`
  ).bind(callIdHex, remoteDeviceHex).first<{ device_id: string; sfu_session_id: string | null }>();
  if (!remote || remote.sfu_session_id !== remoteSessionId)
    throw new ApiError(404, "remote_track_unavailable", "Remote participant session was not found.");

  const published = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT track_name FROM call_tracks WHERE call_id = ? AND device_id = ? AND track_kind = ?"
  ).bind(callIdHex, remoteDeviceHex, trackKind).first<{ track_name: string }>();
  if (!published || published.track_name !== makeTrackName(callIdHex, remoteDeviceHex, trackKind))
    throw new ApiError(409, "remote_track_unavailable", "The remote track has not been published.");

  const result = await sfuFetch(sfu, `/sessions/${sessionId}/tracks/new`, "POST", {
    tracks: [{ location: "remote", sessionId: remoteSessionId, trackName: published.track_name }],
  });
  const description = readSfuDescription(result);
  return encodeCbor(new Map<number, CborValue>([
    [1, description.type],
    [2, description.sdp],
    [3, readSfuRenegotiation(result)],
  ]));
}

async function sfuRenegotiate(env: Env, sfu: SfuConfig, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const fields = decodeExact(body, 3);
  const callIdHex = toHex(readBytes(fields.get(1), 32, "call_id"));
  const sessionId = readSfuSessionName(fields.get(2));
  const answerSdp = readSdp(fields.get(3));
  await requireUsableCall(env, callIdHex, nowSec);
  const member = await requireJoinedMember(env, callIdHex, session, nowSec);
  if (member.sfu_receive_session_id !== sessionId)
    throw new ApiError(403, "sfu_session_mismatch", "SFU session does not belong to this device.");
  await sfuFetch(sfu, `/sessions/${sessionId}/renegotiate`, "PUT", {
    sessionDescription: { type: "answer", sdp: answerSdp },
  });
  return ok();
}

async function encodeState(env: Env, call: CallRow): Promise<Uint8Array> {
  const members = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT call_id, account_id, role, state, device_id, sfu_session_id, sfu_receive_session_id, joined_at, updated_at
       FROM call_members WHERE call_id = ? AND state = 'joined' ORDER BY joined_at, account_id`
  ).bind(call.call_id).all<MemberRow>();
  const participants: CborValue[] = [];
  for (const member of members.results ?? []) {
    if (!member.device_id) continue;
    participants.push(new Map<number, CborValue>([
      [1, fromHex(member.account_id)],
      [2, fromHex(member.device_id)],
      [3, member.state],
      [4, member.sfu_session_id ?? ""],
    ]));
  }
  return encodeCbor(new Map<number, CborValue>([
    [1, fromHex(call.call_id)],
    [2, fromHex(call.context_hash)],
    [3, call.state],
    [4, participants],
  ]));
}

async function requireUsableCall(env: Env, callIdHex: string, nowSec: number): Promise<CallRow> {
  const call = await loadCall(env, callIdHex);
  if (!call) throw new ApiError(404, "call_not_found", "Call session was not found.");
  if (call.state === "ended" || call.expires_at <= nowSec)
    throw new ApiError(410, "call_ended", "This call has ended.");
  return call;
}

async function requireJoinedMember(env: Env, callIdHex: string, session: SessionContext, nowSec: number): Promise<MemberRow> {
  const member = await loadMember(env, callIdHex, session.accountId);
  if (!member || member.state !== "joined" || member.device_id !== session.deviceId)
    throw new ApiError(403, "call_not_joined", "Join the call on this device first.");
  const call = await loadCall(env, callIdHex);
  if (!call || call.state === "ended" || call.expires_at <= nowSec)
    throw new ApiError(410, "call_ended", "This call has ended.");
  return member;
}

async function endIfNobodyCanAnswer(env: Env, callIdHex: string, nowSec: number): Promise<void> {
  const counts = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT COALESCE(SUM(CASE WHEN state = 'joined' THEN 1 ELSE 0 END), 0) AS joined,
            COALESCE(SUM(CASE WHEN state = 'invited' THEN 1 ELSE 0 END), 0) AS invited
       FROM call_members WHERE call_id = ?`
  ).bind(callIdHex).first<{ joined: number; invited: number }>();
  if ((counts?.joined ?? 0) <= 1 && (counts?.invited ?? 0) === 0) {
    await env.YINWYR_ACCOUNTS.prepare(
      "UPDATE call_sessions SET state = 'ended', ended_at = ? WHERE call_id = ? AND state != 'ended'"
    ).bind(nowSec, callIdHex).run();
  }
}

async function loadCall(env: Env, callIdHex: string): Promise<CallRow | null> {
  return await env.YINWYR_ACCOUNTS.prepare(
    `SELECT call_id, context_hash, initiator_account_id, initiator_device_id, state, created_at, expires_at, ended_at
       FROM call_sessions WHERE call_id = ?`
  ).bind(callIdHex).first<CallRow>();
}

async function loadMember(env: Env, callIdHex: string, accountId: string): Promise<MemberRow | null> {
  return await env.YINWYR_ACCOUNTS.prepare(
    `SELECT call_id, account_id, role, state, device_id, sfu_session_id, sfu_receive_session_id, joined_at, updated_at
       FROM call_members WHERE call_id = ? AND account_id = ?`
  ).bind(callIdHex, accountId).first<MemberRow>();
}

async function wakeCallMembers(env: Env, callIdHex: string, excludeAccountId: string): Promise<void> {
  const members = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT account_id FROM call_members WHERE call_id = ? AND account_id != ? AND state IN ('invited', 'joined')"
  ).bind(callIdHex, excludeAccountId).all<{ account_id: string }>();
  await wakeAccounts(env, (members.results ?? []).map(row => row.account_id));
}

async function wakeAccounts(env: Env, accountIds: string[]): Promise<void> {
  if (accountIds.length === 0) return;
  const placeholders = accountIds.map(() => "?").join(",");
  const devices = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT device_id FROM devices WHERE is_revoked = 0 AND account_id IN (${placeholders}) LIMIT 64`
  ).bind(...accountIds).all<{ device_id: string }>();
  const wakes: Promise<unknown>[] = [];
  for (const device of devices.results ?? []) {
    const stub = env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName(device.device_id));
    wakes.push(stub.fetch(new Request("https://yinwyr-inbox/wake", { method: "POST" })));
  }
  // Wake is only a latency optimization; the call record remains durable for reconnect.
  await Promise.allSettled(wakes);
}

function requireSfuConfig(env: Env): SfuConfig {
  const appId = env.YINWYR_SFU_APP_ID ?? "";
  const secret = env.YINWYR_SFU_SECRET ?? "";
  if (env.YINWYR_ENABLE_CALLS !== "true" || !/^[0-9a-f]{32}$/.test(appId) ||
      secret.length < 32 || secret.length > 256 || /[\s\x00-\x1f]/.test(secret))
    throw new ApiError(503, "calls_unavailable", "Calls are unavailable.");
  return { appId, secret };
}

async function sfuFetch(sfu: SfuConfig, path: string, method: string, payload?: unknown): Promise<unknown> {
  const headers = new Headers({ Authorization: `Bearer ${sfu.secret}` });
  let body: string | undefined;
  if (payload !== undefined) {
    headers.set("Content-Type", "application/json");
    body = JSON.stringify(payload);
  }
  let response: Response;
  try {
    response = await fetch(`${SFU_BASE_URL}/apps/${sfu.appId}${path}`, {
      method, headers, body, signal: AbortSignal.timeout(10_000),
    });
  } catch {
    throw new ApiError(502, "sfu_unreachable", "Realtime service is unavailable.");
  }
  const text = await response.text();
  if (text.length > 131_072)
    throw new ApiError(502, "sfu_response_too_large", "Realtime service returned an oversized response.");
  if (!response.ok)
    throw new ApiError(502, "sfu_rejected", "Realtime service rejected the session request.", response.status === 429 ? 30 : undefined);
  if (text.length === 0) return null;
  try {
    return JSON.parse(text) as unknown;
  } catch {
    throw new ApiError(502, "sfu_invalid_response", "Realtime service returned an invalid response.");
  }
}

function decodeExact(body: Uint8Array, fieldCount: number): Map<number, CborValue> {
  const fields = decodeCborIntMap(body);
  if (fields.size !== fieldCount) throw new ApiError(400, "invalid_request", "Unexpected call request fields.");
  return fields;
}

function readCallId(body: Uint8Array, fieldCount: number): string {
  const fields = decodeExact(body, fieldCount);
  return toHex(readBytes(fields.get(1), 32, "call_id"));
}

function readBytes(value: CborValue | undefined, length: number, label: string): Uint8Array {
  if (!(value instanceof Uint8Array) || value.length !== length)
    throw new ApiError(400, "invalid_" + label, `Invalid ${label}.`);
  return value;
}

function readTrackKind(value: CborValue | undefined): 1 | 2 | 3 {
  if (value !== 1 && value !== 2 && value !== 3)
    throw new ApiError(400, "invalid_track_kind", "Unsupported call track kind.");
  return value;
}

function readSfuSessionName(value: CborValue | undefined): string {
  return readPattern(value, SFU_SESSION_PATTERN, "Invalid SFU session ID.");
}

function readSdp(value: CborValue | undefined): string {
  if (typeof value !== "string" || value.length < 32 || value.length > MAX_SDP_BYTES ||
      !value.startsWith("v=0") || (!value.includes("\n") && !value.includes("\r\n")))
    throw new ApiError(400, "invalid_sdp", "Invalid session description.");
  return value;
}

function readPattern(value: CborValue | undefined, pattern: RegExp, message: string): string {
  if (typeof value !== "string" || !pattern.test(value)) throw new ApiError(400, "invalid_field", message);
  return value;
}

function readSfuSessionId(result: unknown): string {
  if (!isRecord(result) || typeof result.sessionId !== "string" || !SFU_SESSION_PATTERN.test(result.sessionId))
    throw new ApiError(502, "sfu_invalid_response", "Realtime service did not return a valid session.");
  return result.sessionId;
}

function readSfuDescription(result: unknown): SessionDescription {
  if (!isRecord(result) || !isRecord(result.sessionDescription))
    throw new ApiError(502, "sfu_invalid_response", "Realtime service did not return a session description.");
  const type = result.sessionDescription.type;
  const sdp = result.sessionDescription.sdp;
  if ((type !== "offer" && type !== "answer") || typeof sdp !== "string" || sdp.length < 32 || sdp.length > MAX_SDP_BYTES)
    throw new ApiError(502, "sfu_invalid_response", "Realtime service returned an invalid session description.");
  return { type, sdp };
}

function readSfuRenegotiation(result: unknown): boolean {
  if (!isRecord(result)) return false;
  return result.requiresImmediateRenegotiation === true;
}

function makeTrackName(callIdHex: string, deviceHex: string, trackKind: 1 | 2 | 3): string {
  const name = `w:${callIdHex}:${deviceHex}:${trackKind}`;
  if (!TRACK_NAME_PATTERN.test(name)) throw new ApiError(500, "track_name_invalid", "Track name could not be constructed.");
  return name;
}

function ok(): Uint8Array {
  return encodeCbor(new Map<number, CborValue>([[1, true]]));
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null;
}
