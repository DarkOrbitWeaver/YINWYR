import { decodeCborIntMap, encodeCbor, type CborValue } from "./cbor.js";
import { fromHex, toHex } from "./crypto.js";
import { ApiError, type Env, type SessionContext } from "./types.js";

const CALL_RING_SECONDS = 120;
const CALL_LIFETIME_SECONDS = 4 * 3600;
const MAX_INVITEES = 32;
const MAX_OPEN_CALLS = 3;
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

type TrackSessionRow = {
  call_id: string;
  account_id: string;
  device_id: string;
  track_kind: 2 | 3;
  publish_session_id: string | null;
  receive_session_id: string;
  created_at: number;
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
    case "sfu/unpublish":
      return await sfuUnpublish(env, session, body, nowSec);
    case "sfu/rotate-receive":
      return await sfuRotateReceive(env, sfu, session, body, nowSec);
    case "ice-servers":
      return await issueIceServers(env, session, body, nowSec);
    default:
      throw new ApiError(404, "not_found", "Unknown call route.");
  }
}

async function canReturnInitiatorState(
  env: Env, call: CallRow, session: SessionContext, contextHex: string, nowSec: number
): Promise<boolean> {
  if (call.initiator_account_id !== session.accountId || call.initiator_device_id !== session.deviceId ||
      call.context_hash !== contextHex || call.state === "ended" || call.expires_at <= nowSec ||
      (call.state === "ringing" && call.created_at <= nowSec - CALL_RING_SECONDS))
    return false;
  const member = await loadMember(env, call.call_id, session.accountId);
  return member?.role === "initiator" && member.state === "joined" && member.device_id === session.deviceId;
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
    if (seen.has(account)) throw new ApiError(400, "duplicate_invitee", "Duplicate invitee account ID.");
    seen.add(account);
    inviteeHex.push(account);
  }

  const placeholders = inviteeHex.map(() => "?").join(",");
  const available = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT account_id FROM accounts a WHERE a.is_retired = 0
       AND EXISTS (SELECT 1 FROM devices d WHERE d.account_id = a.account_id AND d.is_revoked = 0)
       AND account_id IN (${placeholders})`
  ).bind(...inviteeHex).all<{ account_id: string }>();
  if ((available.results?.length ?? 0) !== inviteeHex.length)
    throw new ApiError(404, "invitee_unavailable", "One or more invitee accounts are unavailable.");

  const callIdHex = toHex(callId);
  const contextHex = toHex(contextHash);
  const existing = await loadCall(env, callIdHex);
  if (existing) {
    if (await canReturnInitiatorState(env, existing, session, contextHex, nowSec))
      return await encodeState(env, existing);
    throw new ApiError(409, "call_exists", "Call ID is already in use.");
  }

  // Cap concurrent open calls per initiator to prevent ringing spam. The count
  // lives inside the INSERT so parallel opens cannot all pass a prior read.
  const expiresAt = nowSec + CALL_LIFETIME_SECONDS;
  const ownsNewSession = "EXISTS (SELECT 1 FROM call_sessions WHERE call_id = ? AND initiator_account_id = ? AND context_hash = ?)";
  const statements: D1PreparedStatement[] = [
    env.YINWYR_ACCOUNTS.prepare(
      `INSERT INTO call_sessions(call_id, context_hash, initiator_account_id, initiator_device_id, state, created_at, expires_at)
       SELECT ?, ?, ?, ?, 'ringing', ?, ?
        WHERE (SELECT COUNT(*) FROM call_sessions
                WHERE initiator_account_id = ? AND expires_at > ?
                  AND (state = 'active' OR (state = 'ringing' AND created_at > ?))) < ${MAX_OPEN_CALLS}`
    ).bind(callIdHex, contextHex, session.accountId, session.deviceId, nowSec, expiresAt,
      session.accountId, nowSec, nowSec - CALL_RING_SECONDS),
    env.YINWYR_ACCOUNTS.prepare(
      `INSERT INTO call_members(call_id, account_id, role, state, device_id, joined_at, updated_at)
       SELECT ?, ?, 'initiator', 'joined', ?, ?, ? WHERE ${ownsNewSession}`
    ).bind(callIdHex, session.accountId, session.deviceId, nowSec, nowSec, callIdHex, session.accountId, contextHex),
  ];
  for (const invitee of inviteeHex) {
    statements.push(env.YINWYR_ACCOUNTS.prepare(
      `INSERT INTO call_members(call_id, account_id, role, state, updated_at)
       SELECT ?, ?, 'invitee', 'invited', ? WHERE ${ownsNewSession}`
    ).bind(callIdHex, invitee, nowSec, callIdHex, session.accountId, contextHex));
  }

  try {
    await env.YINWYR_ACCOUNTS.batch(statements);
  } catch {
    const raced = await loadCall(env, callIdHex);
    if (raced && (await canReturnInitiatorState(env, raced, session, contextHex, nowSec)))
      return await encodeState(env, raced);
    throw new ApiError(409, "call_exists", "Call ID is already in use.");
  }

  const stored = await loadCall(env, callIdHex);
  if (!stored) throw new ApiError(429, "call_limit", "Too many active calls. End an existing call first.", 15);
  if (!(await canReturnInitiatorState(env, stored, session, contextHex, nowSec)))
    throw new ApiError(409, "call_exists", "Call ID is already in use.");
  await wakeAccounts(env, inviteeHex);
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
  // Declined and departed members lose call access entirely; answering like a
  // non-member avoids confirming the call still exists.
  if (!member || member.state === "declined" || member.state === "left")
    throw new ApiError(404, "call_not_found", "Call session was not found.");
  const call = await requireUsableCall(env, callIdHex, nowSec);
  return await encodeState(env, call, member.state === "joined" && member.device_id === session.deviceId);
}

async function declineCall(env: Env, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const callIdHex = readCallId(body, 1);
  await requireUsableCall(env, callIdHex, nowSec);
  const member = await loadMember(env, callIdHex, session.accountId);
  if (!member) throw new ApiError(404, "call_not_found", "Call session was not found.");
  if (member.role !== "invitee") throw new ApiError(403, "call_unavailable", "Only an invitee can decline this call.");
  if (member.state === "declined") return ok();
  if (member.state !== "invited") throw new ApiError(409, "call_unavailable", "This call is no longer ringing.");

  const declined = await env.YINWYR_ACCOUNTS.prepare(
    `UPDATE call_members SET state = 'declined', device_id = ?, updated_at = ?
      WHERE call_id = ? AND account_id = ? AND state = 'invited'`
  ).bind(session.deviceId, nowSec, callIdHex, session.accountId).run();
  if ((declined.meta?.changes ?? 0) !== 1) {
    const current = await loadMember(env, callIdHex, session.accountId);
    if (current?.state === "declined") return ok();
    throw new ApiError(409, "call_unavailable", "This call is no longer ringing.");
  }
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

  const leaveUpdate = member.state === "joined"
    ? await env.YINWYR_ACCOUNTS.prepare(
        `UPDATE call_members SET state = 'left', sfu_session_id = NULL, sfu_receive_session_id = NULL, updated_at = ?
          WHERE call_id = ? AND account_id = ? AND state = 'joined' AND device_id = ?`
      ).bind(nowSec, callIdHex, session.accountId, session.deviceId).run()
    : await env.YINWYR_ACCOUNTS.prepare(
        `UPDATE call_members SET state = 'left', sfu_session_id = NULL, sfu_receive_session_id = NULL, updated_at = ?
          WHERE call_id = ? AND account_id = ? AND state = 'invited'`
      ).bind(nowSec, callIdHex, session.accountId).run();
  if ((leaveUpdate.meta?.changes ?? 0) !== 1)
    throw new ApiError(409, "call_membership_changed", "Call membership changed; refresh and try again.");
  const cleanupDeviceId = member.device_id ?? session.deviceId;
  await env.YINWYR_ACCOUNTS.batch([
    env.YINWYR_ACCOUNTS.prepare(
      "DELETE FROM call_tracks WHERE call_id = ? AND device_id = ?"
    ).bind(callIdHex, cleanupDeviceId),
    env.YINWYR_ACCOUNTS.prepare(
      "DELETE FROM call_track_sessions WHERE call_id = ? AND account_id = ? AND device_id = ?"
    ).bind(callIdHex, session.accountId, cleanupDeviceId),
  ]);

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
  const fields = decodeExact(body, 2);
  const callIdHex = toHex(readBytes(fields.get(1), 32, "call_id"));
  const trackKind = readTrackKind(fields.get(2));
  const call = await requireUsableCall(env, callIdHex, nowSec);
  const member = await requireJoinedMember(env, callIdHex, session, nowSec);
  let publishSessionId: string;
  let receiveSessionId: string;
  if (trackKind === 1) {
    if (member.sfu_session_id && member.sfu_receive_session_id) {
      publishSessionId = member.sfu_session_id;
      receiveSessionId = member.sfu_receive_session_id;
    } else {
      const candidatePublish = member.sfu_session_id ?? readSfuSessionId(await sfuFetch(sfu, "/sessions/new", "POST"));
      const candidateReceive = member.sfu_receive_session_id ?? readSfuSessionId(await sfuFetch(sfu, "/sessions/new", "POST"));
      await env.YINWYR_ACCOUNTS.prepare(
        `UPDATE call_members
            SET sfu_session_id = COALESCE(sfu_session_id, ?),
                sfu_receive_session_id = COALESCE(sfu_receive_session_id, ?)
          WHERE call_id = ? AND account_id = ? AND device_id = ? AND state = 'joined'`
      ).bind(candidatePublish, candidateReceive, callIdHex, session.accountId, session.deviceId).run();
      const fresh = await loadMember(env, callIdHex, session.accountId);
      if (!fresh || fresh.state !== "joined" || fresh.device_id !== session.deviceId ||
          !fresh.sfu_session_id || !fresh.sfu_receive_session_id)
        throw new ApiError(409, "call_membership_changed", "Call membership changed; rejoin before continuing.");
      publishSessionId = fresh.sfu_session_id;
      receiveSessionId = fresh.sfu_receive_session_id;
    }
  } else {
    let row = await loadTrackSession(env, callIdHex, session.accountId, session.deviceId, trackKind);
    if (!row) {
      publishSessionId = readSfuSessionId(await sfuFetch(sfu, "/sessions/new", "POST"));
      receiveSessionId = readSfuSessionId(await sfuFetch(sfu, "/sessions/new", "POST"));
      try {
        await env.YINWYR_ACCOUNTS.prepare(
          `INSERT INTO call_track_sessions(call_id, account_id, device_id, track_kind,
             publish_session_id, receive_session_id, created_at, updated_at)
           VALUES(?, ?, ?, ?, ?, ?, ?, ?)`
        ).bind(callIdHex, session.accountId, session.deviceId, trackKind,
          publishSessionId, receiveSessionId, nowSec, nowSec).run();
      } catch {
        row = await loadTrackSession(env, callIdHex, session.accountId, session.deviceId, trackKind);
        if (!row) throw new ApiError(409, "call_track_changed", "Call track changed; try again.");
        receiveSessionId = row.receive_session_id;
        if (row.publish_session_id === null) {
          publishSessionId = readSfuSessionId(await sfuFetch(sfu, "/sessions/new", "POST"));
          await storeTrackPublishSession(env, callIdHex, session.accountId, session.deviceId, trackKind,
            publishSessionId, nowSec);
        } else publishSessionId = row.publish_session_id;
      }
    } else if (row.publish_session_id === null) {
      publishSessionId = readSfuSessionId(await sfuFetch(sfu, "/sessions/new", "POST"));
      receiveSessionId = row.receive_session_id;
      await storeTrackPublishSession(env, callIdHex, session.accountId, session.deviceId, trackKind,
        publishSessionId, nowSec);
    } else {
      publishSessionId = row.publish_session_id;
      receiveSessionId = row.receive_session_id;
    }
  }
  return encodeCbor(new Map<number, CborValue>([
    [1, publishSessionId],
    [2, receiveSessionId],
    [3, call.expires_at],
  ]));
}

async function loadTrackSession(env: Env, callIdHex: string, accountId: string, deviceId: string,
  trackKind: 2 | 3): Promise<TrackSessionRow | null> {
  return await env.YINWYR_ACCOUNTS.prepare(
    `SELECT call_id, account_id, device_id, track_kind, publish_session_id, receive_session_id, created_at, updated_at
       FROM call_track_sessions
      WHERE call_id = ? AND account_id = ? AND device_id = ? AND track_kind = ?`
  ).bind(callIdHex, accountId, deviceId, trackKind).first<TrackSessionRow>();
}

async function storeTrackPublishSession(env: Env, callIdHex: string, accountId: string, deviceId: string,
  trackKind: 2 | 3, publishSessionId: string, nowSec: number): Promise<void> {
  const updated = await env.YINWYR_ACCOUNTS.prepare(
    `UPDATE call_track_sessions SET publish_session_id = ?, updated_at = ?
      WHERE call_id = ? AND account_id = ? AND device_id = ? AND track_kind = ?`
  ).bind(publishSessionId, nowSec, callIdHex, accountId, deviceId, trackKind).run();
  if ((updated.meta?.changes ?? 0) !== 1)
    throw new ApiError(409, "call_track_changed", "Call track changed; try again.");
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
  if (trackKind === 1) {
    if (member.sfu_session_id !== sessionId)
      throw new ApiError(403, "sfu_session_mismatch", "SFU session does not belong to this device.");
  } else {
    const own = await loadTrackSession(env, callIdHex, session.accountId, session.deviceId, trackKind);
    if (!own || own.publish_session_id !== sessionId)
      throw new ApiError(403, "sfu_session_mismatch", "SFU session does not belong to this device.");
  }

  const trackName = makeTrackName(callIdHex, session.deviceId, trackKind);
  const result = await sfuFetch(sfu, `/sessions/${sessionId}/tracks/new`, "POST", {
    sessionDescription: { type: "offer", sdp: offerSdp },
    tracks: [{ location: "local", mid, trackName }],
  });
  rejectSfuTrackErrors(result, 502, "sfu_rejected", "Realtime service rejected the track.");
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
  if (trackKind === 1) {
    if (member.sfu_receive_session_id !== sessionId)
      throw new ApiError(403, "sfu_session_mismatch", "SFU session does not belong to this device.");
  } else {
    const own = await loadTrackSession(env, callIdHex, session.accountId, session.deviceId, trackKind);
    if (!own || own.receive_session_id !== sessionId)
      throw new ApiError(403, "sfu_session_mismatch", "SFU session does not belong to this device.");
  }
  if (remoteDeviceHex === session.deviceId)
    throw new ApiError(400, "self_subscribe", "A participant cannot subscribe to its own track.");

  const remote = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT account_id, device_id, sfu_session_id FROM call_members
      WHERE call_id = ? AND device_id = ? AND state = 'joined'`
  ).bind(callIdHex, remoteDeviceHex).first<{ account_id: string; device_id: string; sfu_session_id: string | null }>();
  if (!remote)
    throw new ApiError(404, "remote_track_unavailable", "Remote participant session was not found.");
  if (trackKind === 1) {
    if (remote.sfu_session_id !== remoteSessionId)
      throw new ApiError(404, "remote_track_unavailable", "Remote participant session was not found.");
  } else {
    const remoteSessions = await loadTrackSession(env, callIdHex, remote.account_id, remote.device_id, trackKind);
    if (!remoteSessions || remoteSessions.publish_session_id !== remoteSessionId)
      throw new ApiError(404, "remote_track_unavailable", "Remote participant session was not found.");
  }

  const published = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT track_name FROM call_tracks WHERE call_id = ? AND device_id = ? AND track_kind = ?"
  ).bind(callIdHex, remoteDeviceHex, trackKind).first<{ track_name: string }>();
  if (!published || published.track_name !== makeTrackName(callIdHex, remoteDeviceHex, trackKind))
    throw new ApiError(409, "remote_track_unavailable", "The remote track has not been published.");

  const result = await sfuFetch(sfu, `/sessions/${sessionId}/tracks/new`, "POST", {
    tracks: [{ location: "remote", sessionId: remoteSessionId, trackName: published.track_name }],
  });
  rejectSfuTrackErrors(result, 409, "remote_track_unavailable", "The remote track has no media yet.");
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
  let ownsSession = member.sfu_receive_session_id === sessionId;
  if (!ownsSession) {
    const trackSession = await env.YINWYR_ACCOUNTS.prepare(
      `SELECT 1 AS ok FROM call_track_sessions
        WHERE call_id = ? AND account_id = ? AND device_id = ? AND receive_session_id = ?`
    ).bind(callIdHex, session.accountId, session.deviceId, sessionId).first<{ ok: number }>();
    ownsSession = trackSession !== null;
  }
  if (!ownsSession)
    throw new ApiError(403, "sfu_session_mismatch", "SFU session does not belong to this device.");
  await sfuFetch(sfu, `/sessions/${sessionId}/renegotiate`, "PUT", {
    sessionDescription: { type: "answer", sdp: answerSdp },
  });
  return ok();
}

async function sfuUnpublish(env: Env, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const fields = decodeExact(body, 2);
  const callIdHex = toHex(readBytes(fields.get(1), 32, "call_id"));
  const trackKind = readTrackKind(fields.get(2));
  if (trackKind === 1)
    throw new ApiError(400, "invalid_track_kind", "The audio track stays active for the call.");
  await requireUsableCall(env, callIdHex, nowSec);
  await requireJoinedMember(env, callIdHex, session, nowSec);
  await env.YINWYR_ACCOUNTS.batch([
    env.YINWYR_ACCOUNTS.prepare(
      "DELETE FROM call_tracks WHERE call_id = ? AND device_id = ? AND track_kind = ?"
    ).bind(callIdHex, session.deviceId, trackKind),
    env.YINWYR_ACCOUNTS.prepare(
      `UPDATE call_track_sessions SET publish_session_id = NULL, updated_at = ?
        WHERE call_id = ? AND account_id = ? AND device_id = ? AND track_kind = ?`
    ).bind(nowSec, callIdHex, session.accountId, session.deviceId, trackKind),
  ]);
  return ok();
}

async function sfuRotateReceive(env: Env, sfu: SfuConfig, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const fields = decodeExact(body, 2);
  const callIdHex = toHex(readBytes(fields.get(1), 32, "call_id"));
  const trackKind = readTrackKind(fields.get(2));
  const call = await requireUsableCall(env, callIdHex, nowSec);
  await requireJoinedMember(env, callIdHex, session, nowSec);
  const receiveSessionId = readSfuSessionId(await sfuFetch(sfu, "/sessions/new", "POST"));
  if (trackKind === 1) {
    const updated = await env.YINWYR_ACCOUNTS.prepare(
      `UPDATE call_members SET sfu_receive_session_id = ?
        WHERE call_id = ? AND account_id = ? AND device_id = ? AND state = 'joined'`
    ).bind(receiveSessionId, callIdHex, session.accountId, session.deviceId).run();
    if ((updated.meta?.changes ?? 0) !== 1)
      throw new ApiError(409, "call_membership_changed", "Call membership changed; rejoin before continuing.");
  } else {
    let updated = await env.YINWYR_ACCOUNTS.prepare(
      `UPDATE call_track_sessions SET receive_session_id = ?, updated_at = ?
        WHERE call_id = ? AND account_id = ? AND device_id = ? AND track_kind = ?`
    ).bind(receiveSessionId, nowSec, callIdHex, session.accountId, session.deviceId, trackKind).run();
    if ((updated.meta?.changes ?? 0) !== 1) {
      await env.YINWYR_ACCOUNTS.prepare(
        `INSERT INTO call_track_sessions(call_id, account_id, device_id, track_kind,
           publish_session_id, receive_session_id, created_at, updated_at)
         VALUES(?, ?, ?, ?, NULL, ?, ?, ?)`
      ).bind(callIdHex, session.accountId, session.deviceId, trackKind,
        receiveSessionId, nowSec, nowSec).run();
    }
  }
  return encodeCbor(new Map<number, CborValue>([
    [1, receiveSessionId],
    [2, call.expires_at],
  ]));
}
async function encodeState(env: Env, call: CallRow, includeMediaKeys = true): Promise<Uint8Array> {
  const members = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT call_id, account_id, role, state, device_id, sfu_session_id, sfu_receive_session_id, joined_at, updated_at
       FROM call_members WHERE call_id = ? AND state = 'joined' ORDER BY joined_at, account_id`
  ).bind(call.call_id).all<MemberRow>();
  const tracks = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT t.device_id, t.track_kind,
            CASE WHEN t.track_kind = 1 THEN m.sfu_session_id ELSE ts.publish_session_id END AS publish_session_id
       FROM call_tracks t
       JOIN call_members m ON m.call_id = t.call_id AND m.device_id = t.device_id AND m.state = 'joined'
       LEFT JOIN call_track_sessions ts ON ts.call_id = t.call_id AND ts.account_id = m.account_id AND ts.device_id = t.device_id AND ts.track_kind = t.track_kind
      WHERE t.call_id = ?`
  ).bind(call.call_id).all<{ device_id: string; track_kind: number; publish_session_id: string | null }>();
  const tracksByDevice = new Map<string, Map<number, string>>();
  for (const track of tracks.results ?? []) {
    if (!track.publish_session_id) continue;
    let list = tracksByDevice.get(track.device_id);
    if (!list) {
      list = new Map();
      tracksByDevice.set(track.device_id, list);
    }
    list.set(track.track_kind, track.publish_session_id);
  }
  const participants: CborValue[] = [];
  for (const member of members.results ?? []) {
    if (!member.device_id) continue;
    // SFU session IDs are media keys for the room: only a joined viewer on the
    // joined device receives them (invited viewers get participant state only).
    const published: CborValue[] = [];
    if (includeMediaKeys) {
      for (const [kind, publishSessionId] of tracksByDevice.get(member.device_id) ?? [])
        published.push(new Map<number, CborValue>([[1, kind], [2, publishSessionId]]));
    }
    participants.push(new Map<number, CborValue>([
      [1, fromHex(member.account_id)],
      [2, fromHex(member.device_id)],
      [3, member.state],
      [4, includeMediaKeys ? (member.sfu_session_id ?? "") : ""],
      [5, published],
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
  if (call.state === "ringing" && call.created_at <= nowSec - CALL_RING_SECONDS) {
    await env.YINWYR_ACCOUNTS.prepare(
      "UPDATE call_sessions SET state = 'ended', ended_at = ? WHERE call_id = ? AND state = 'ringing'"
    ).bind(nowSec, callIdHex).run();
    throw new ApiError(410, "call_ended", "This call has ended.");
  }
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

export function leaveCallsOnRevocation(env: Env, accountId: string, deviceId: string | null, nowSec: number): D1PreparedStatement[] {
  const db = env.YINWYR_ACCOUNTS;
  return [
    db.prepare(
      `UPDATE call_sessions SET state = 'ended', ended_at = ?
        WHERE state != 'ended' AND (
          (initiator_account_id = ? AND (? IS NULL OR initiator_device_id = ?)) OR call_id IN (
          SELECT m.call_id FROM call_members m
          WHERE m.account_id = ? AND (? IS NULL OR m.device_id = ?) AND m.state IN ('joined','invited')
            AND (SELECT COUNT(*) FROM call_members peers WHERE peers.call_id = m.call_id) <= 2
          )
        )`
    ).bind(nowSec, accountId, deviceId, deviceId, accountId, deviceId, deviceId),
    db.prepare(
      `DELETE FROM call_tracks WHERE device_id IN
          (SELECT device_id FROM devices WHERE account_id = ? AND (? IS NULL OR device_id = ?))`
    ).bind(accountId, deviceId, deviceId),
    db.prepare("DELETE FROM call_track_sessions WHERE account_id = ? AND (? IS NULL OR device_id = ?)")
      .bind(accountId, deviceId, deviceId),
    db.prepare(
      `UPDATE call_members SET state = 'left', sfu_session_id = NULL, sfu_receive_session_id = NULL, updated_at = ?
        WHERE account_id = ? AND (? IS NULL OR device_id = ?) AND state IN ('joined','invited')`
    ).bind(nowSec, accountId, deviceId, deviceId),
  ];
}

export async function wakeAccounts(env: Env, accountIds: string[]): Promise<void> {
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
  // Wake is only a latency optimization; the stored record remains durable for reconnect.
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
  let text: string;
  try {
    text = await readBoundedSfuText(response, 131_072);
  } catch (error) {
    if (error instanceof ApiError) throw error;
    throw new ApiError(502, "sfu_unreachable", "Realtime service is unavailable.");
  }
  if (!response.ok)
    throw new ApiError(502, "sfu_rejected", "Realtime service rejected the session request.", response.status === 429 ? 30 : undefined);
  if (text.length === 0) return null;
  try {
    return JSON.parse(text) as unknown;
  } catch {
    throw new ApiError(502, "sfu_invalid_response", "Realtime service returned an invalid response.");
  }
}

async function readBoundedSfuText(response: Response, maxBytes: number): Promise<string> {
  if (!response.body) return "";
  const reader = response.body.getReader();
  const chunks: Uint8Array[] = [];
  let total = 0;
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      if (!value) continue;
      total += value.byteLength;
      if (total > maxBytes) {
        await reader.cancel().catch(() => {});
        throw new ApiError(502, "sfu_response_too_large", "Realtime service returned an oversized response.");
      }
      chunks.push(value);
    }
  } finally {
    reader.releaseLock();
  }
  const bytes = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    bytes.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return new TextDecoder().decode(bytes);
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

function rejectSfuTrackErrors(result: unknown, status: number, code: string, message: string): void {
  if (!isRecord(result) || !Array.isArray(result.tracks)) return;
  for (const track of result.tracks) {
    if (isRecord(track) && typeof track.errorCode === "string" && track.errorCode.length > 0)
      throw new ApiError(status, code, message);
  }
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

async function issueIceServers(
  env: Env,
  session: SessionContext,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  if (fields.size < 1 || fields.size > 2)
    throw new ApiError(400, "invalid_request", "Unexpected ICE server request fields.");
  const callIdHex = toHex(readBytes(fields.get(1), 32, "call_id"));
  let relayOnly = false;
  if (fields.has(2)) {
    const rawRelayOnly = fields.get(2);
    if (typeof rawRelayOnly !== "boolean")
      throw new ApiError(400, "invalid_relay_only", "relay_only must be a boolean.");
    relayOnly = rawRelayOnly;
  }
  await requireUsableCall(env, callIdHex, nowSec);
  await requireJoinedMember(env, callIdHex, session, nowSec);

  const turnKeyId = env.YINWYR_TURN_KEY_ID ?? "";
  const turnToken = env.YINWYR_TURN_API_TOKEN ?? "";
  if (!/^[0-9a-f]{32}$/.test(turnKeyId) || turnToken.length < 32 || turnToken.length > 256 || /[\s\x00-\x1f]/.test(turnToken)) {
    if (relayOnly) {
      throw new ApiError(503, "relay_unavailable", "Private call relay is unavailable.");
    }
    return encodeCbor([
      new Map<number, CborValue>([[1, ["stun:stun.cloudflare.com:3478"]]]),
    ]);
  }

  let response: Response;
  try {
    response = await fetch(`${SFU_BASE_URL}/turn/keys/${turnKeyId}/credentials/generate-ice-servers`, {
      method: "POST",
      headers: {
        Authorization: `Bearer ${turnToken}`,
        "Content-Type": "application/json",
      },
      body: JSON.stringify({ ttl: CALL_LIFETIME_SECONDS }),
      signal: AbortSignal.timeout(10_000),
    });
  } catch {
    throw new ApiError(502, "turn_unreachable", "Realtime relay credential service is unavailable.");
  }
  const text = await readBoundedSfuText(response, 32_768);
  if (!response.ok) {
    throw new ApiError(502, "turn_rejected", "Realtime relay credential request failed.", response.status === 429 ? 30 : undefined);
  }
  let parsed: unknown;
  try {
    parsed = JSON.parse(text) as unknown;
  } catch {
    throw new ApiError(502, "turn_invalid_response", "Realtime relay returned an invalid response.");
  }
  const rawServers = typeof parsed === "object" && parsed !== null && "iceServers" in parsed
    ? (parsed as { iceServers?: unknown }).iceServers
    : undefined;
  if (!Array.isArray(rawServers) || rawServers.length === 0 || rawServers.length > 8) {
    throw new ApiError(502, "turn_invalid_response", "Realtime relay returned no ICE servers.");
  }
  const out: CborValue[] = [];
  for (const entry of rawServers) {
    if (typeof entry !== "object" || entry === null) continue;
    const srv = entry as { urls?: unknown; username?: unknown; credential?: unknown };
    const urlsRaw = Array.isArray(srv.urls) ? srv.urls : typeof srv.urls === "string" ? [srv.urls] : [];
    const urlPattern = relayOnly
      ? /^turns?:[A-Za-z0-9.:\-_?=]+$/
      : /^(stun|turns?):[A-Za-z0-9.:\-_?=]+$/;
    const urls = urlsRaw.filter((u): u is string =>
      typeof u === "string" && u.length <= 256 && urlPattern.test(u)
    );
    if (urls.length === 0) continue;
    const item = new Map<number, CborValue>([[1, urls]]);
    if (typeof srv.username === "string" && srv.username.length > 0 && srv.username.length <= 256)
      item.set(2, srv.username);
    if (typeof srv.credential === "string" && srv.credential.length > 0 && srv.credential.length <= 256)
      item.set(3, srv.credential);
    out.push(item);
  }
  if (out.length === 0) {
    throw new ApiError(502, "turn_invalid_response", "Realtime relay returned no usable ICE URLs.");
  }
  return encodeCbor(out);
}
