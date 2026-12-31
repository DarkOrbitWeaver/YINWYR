import { readFileSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { afterEach, expect, it, vi } from "vitest";
import { handleCallRoute } from "../src/calls.js";
import { decodeCbor, decodeCborIntMap, encodeCbor } from "../src/cbor.js";
import { toHex } from "../src/crypto.js";

const fields = (...values) => encodeCbor(new Map(values.map((value, index) => [index + 1, value])));
const bytes = count => crypto.getRandomValues(new Uint8Array(count));

function directory(db, afterRead) {
  return {
    prepare(sql) {
      const statement = db.prepare(sql);
      return {
        bind(...args) {
          return {
            first: async () => {
              const row = statement.get(...args) ?? null;
              if (afterRead) await afterRead(row);
              return row;
            },
            all: async () => ({ results: statement.all(...args) }),
            run: () => ({ meta: statement.run(...args) }),
          };
        },
      };
    },
    async batch(statements) {
      db.exec("BEGIN");
      try {
        const results = statements.map(statement => statement.run());
        db.exec("COMMIT");
        return results;
      } catch (error) {
        db.exec("ROLLBACK");
        throw error;
      }
    },
  };
}

function loadDirectory(db) {
  for (const file of ["0001_accounts.sql", "0002_credentials.sql", "0003_pop_nonces.sql", "0004_enrollment.sql",
    "0005_link_credentials.sql", "0006_mailbox_capabilities.sql", "0007_group_order.sql",
    "0008_sibling_capabilities.sql", "0009_session_expiry_index.sql", "0010_password_auth.sql", "0011_calls.sql", "0012_call_track_sessions.sql", "0013_rate_limits_retention.sql", "0014_package_claim_limits.sql", "0015_route_rate_limits.sql", "0016_discovery_invites_introductions.sql"]) {
    const sql = readFileSync(new URL("../migrations/" + file, import.meta.url), "utf8").replace(/^--.*$/gm, "");
    for (const statement of sql.split(";").map(s => s.trim()).filter(Boolean)) db.exec(statement);
  }
}

function seedPerson(db, handle, now) {
  const account = bytes(32), device = bytes(16);
  db.prepare("INSERT INTO accounts VALUES (?, ?, ?, ?, 1, 0, 'head', 0, 0, 0, 0, ?, 0)").run(
    toHex(account), handle, bytes(32), bytes(32), now
  );
  db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(
    toHex(device), toHex(account), bytes(32), bytes(32), bytes(32), now
  );
  return {
    account,
    device,
    session: { accountId: toHex(account), deviceId: toHex(device), scope: "linked", expiresAt: now + 3600 },
  };
}

function sdp(kind) {
  return `v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\nm=${kind} 9 UDP/TLS/RTP/SAVPF 111\r\n`;
}

let stubActive = false;
afterEach(() => {
  if (stubActive) vi.unstubAllGlobals();
  stubActive = false;
});

it("brokers a device-bound call and keeps SFU credentials server-side", async () => {
  const db = new DatabaseSync(":memory:");
  const now = 1_800_000_000;
  const directoryPort = directory(db);
  const wakes = [];
  const inbox = {
    idFromName: name => name,
    get: id => ({ fetch: async request => { wakes.push({ id, path: new URL(request.url).pathname }); return new Response(null, { status: 204 }); } }),
  };
  const fetchCalls = [];
  const secret = "f".repeat(64);
  const appId = "a".repeat(32);
  let nextSession = 0;
  const sfuFetch = vi.fn(async (url, init = {}) => {
    const body = typeof init.body === "string" ? JSON.parse(init.body) : undefined;
    fetchCalls.push({ url: String(url), method: init.method, headers: init.headers, body });
    if (String(url).endsWith("/sessions/new")) {
      nextSession++;
      return new Response(JSON.stringify({ sessionId: `sfu-session-${nextSession}` }), { status: 200 });
    }
    if (String(url).endsWith("/tracks/new")) {
      return new Response(JSON.stringify({
        sessionDescription: { type: body.tracks?.[0]?.location === "local" ? "answer" : "offer", sdp: sdp(body.tracks?.[0]?.trackName?.endsWith(":2") || body.tracks?.[0]?.trackName?.endsWith(":3") ? "video" : "audio") },
        requiresImmediateRenegotiation: true,
      }), { status: 200 });
    }
    if (String(url).endsWith("/renegotiate")) return new Response(null, { status: 200 });
    return new Response(JSON.stringify({ error: "unexpected" }), { status: 500 });
  });
  vi.stubGlobal("fetch", sfuFetch);
  stubActive = true;

  try {
    loadDirectory(db);
    const alice = seedPerson(db, "alice", now);
    const bob = seedPerson(db, "bob", now);
    const carol = seedPerson(db, "carol", now);
    const env = {
      YINWYR_ACCOUNTS: directoryPort,
      YINWYR_INBOX: inbox,
      YINWYR_ENABLE_CALLS: "true",
      YINWYR_SFU_APP_ID: appId,
      YINWYR_SFU_SECRET: secret,
      YINWYR_MAX_DAILY_REQUESTS: "1000",
      YINWYR_ENABLE_HISTORY: "false",
    };

    await expect(handleCallRoute({ ...env, YINWYR_SFU_SECRET: "" }, alice.session, "pending",
      encodeCbor(new Map()), now)).rejects.toMatchObject({ status: 503, code: "calls_unavailable" });

    const callId = bytes(32), context = bytes(32);
    const callIdHex = toHex(callId), deviceAHex = toHex(alice.device);
    const openBody = fields(callId, context, [bob.account]);
    const open = decodeCborIntMap(await handleCallRoute(env, alice.session, "open", openBody, now));
    expect(open.get(1)).toEqual(callId);
    expect(open.get(3)).toBe("ringing");
    expect(wakes).toContainEqual({ id: toHex(bob.device), path: "/wake" });

    const pending = decodeCbor(await handleCallRoute(env, bob.session, "pending", encodeCbor(new Map()), now));
    expect(pending).toHaveLength(1);
    expect(pending[0].get(1)).toEqual(callId);
    expect(pending[0].get(2)).toEqual(context);
    expect(pending[0].get(3)).toEqual(alice.account);
    expect(pending[0].get(4)).toEqual(alice.device);

    const joined = decodeCborIntMap(await handleCallRoute(env, bob.session, "join", fields(callId), now));
    expect(joined.get(3)).toBe("active");
    expect(joined.get(4)).toHaveLength(2);

    await expect(handleCallRoute(env, carol.session, "join", fields(callId), now))
      .rejects.toMatchObject({ status: 404 });

    const aliceSfu = decodeCborIntMap(await handleCallRoute(env, alice.session, "sfu/session", fields(callId, 1), now));
    const bobSfu = decodeCborIntMap(await handleCallRoute(env, bob.session, "sfu/session", fields(callId, 1), now));
    const aliceSession = aliceSfu.get(1);
    const aliceReceive = aliceSfu.get(2);
    const bobSession = bobSfu.get(1);
    const bobReceive = bobSfu.get(2);
    expect(aliceSession).not.toBe(aliceReceive);
    expect(aliceSession).not.toBe(bobSession);
    expect(bobSession).not.toBe(bobReceive);
    const newSessionCalls = fetchCalls.filter(call => call.url.endsWith("/sessions/new"));
    expect(newSessionCalls).toHaveLength(4);
    expect(newSessionCalls[0].body).toBeUndefined();
    expect(newSessionCalls[0].headers.get("Authorization")).toBe(`Bearer ${secret}`);

    const publish = decodeCborIntMap(await handleCallRoute(env, alice.session, "sfu/publish",
      fields(callId, aliceSession, "0", 1, sdp("audio")), now));
    const expectedTrack = `w:${callIdHex}:${deviceAHex}:1`;
    expect(publish.get(4)).toBe(expectedTrack);
    expect(publish.get(1)).toBe("answer");
    const publishCall = fetchCalls.find(call => call.url.endsWith(`/sessions/${aliceSession}/tracks/new`));
    expect(publishCall.body.tracks[0]).toEqual({ location: "local", mid: "0", trackName: expectedTrack });
    expect(publishCall.body.sessionDescription.type).toBe("offer");

    const subscribe = decodeCborIntMap(await handleCallRoute(env, bob.session, "sfu/subscribe",
      fields(callId, bobReceive, aliceSession, alice.device, 1), now));
    expect(subscribe.get(1)).toBe("offer");
    const subscribeCall = fetchCalls.find(call => call.url.endsWith(`/sessions/${bobReceive}/tracks/new`));
    expect(subscribeCall.body).toEqual({
      tracks: [{ location: "remote", sessionId: aliceSession, trackName: expectedTrack }],
    });

    await expect(handleCallRoute(env, bob.session, "sfu/publish", fields(callId, aliceSession, "0", 1, sdp("audio")), now))
      .rejects.toMatchObject({ status: 403, code: "sfu_session_mismatch" });
    await expect(handleCallRoute(env, bob.session, "sfu/publish", fields(callId, bobReceive, "0", 1, sdp("audio")), now))
      .rejects.toMatchObject({ status: 403, code: "sfu_session_mismatch" });
    await expect(handleCallRoute(env, bob.session, "sfu/subscribe", fields(callId, bobSession, aliceSession, alice.device, 1), now))
      .rejects.toMatchObject({ status: 403, code: "sfu_session_mismatch" });
    await expect(handleCallRoute(env, alice.session, "sfu/subscribe", fields(callId, aliceReceive, bobSession, alice.device, 1), now))
      .rejects.toMatchObject({ status: 400, code: "self_subscribe" });
    await expect(handleCallRoute(env, bob.session, "sfu/subscribe", fields(callId, bobReceive, aliceSession, carol.device, 1), now))
      .rejects.toMatchObject({ status: 404, code: "remote_track_unavailable" });

    const rotatedReceive = decodeCborIntMap(await handleCallRoute(env, alice.session, "sfu/rotate-receive",
      fields(callId, 1), now));
    expect(rotatedReceive.get(1)).not.toBe(aliceReceive);
    expect(rotatedReceive.get(2)).toBe(now + 4 * 3600);
    const renegotiate = decodeCborIntMap(await handleCallRoute(env, bob.session, "sfu/renegotiate",
      fields(callId, bobReceive, sdp("audio")), now));
    expect(renegotiate.get(1)).toBe(true);
    const renegotiateCall = fetchCalls.find(call => call.url.endsWith(`/sessions/${bobReceive}/renegotiate`));
    expect(renegotiateCall.method).toBe("PUT");
    expect(renegotiateCall.body.sessionDescription.type).toBe("answer");

    const aliceVideoSfu = decodeCborIntMap(await handleCallRoute(env, alice.session, "sfu/session", fields(callId, 2), now));
    const bobVideoSfu = decodeCborIntMap(await handleCallRoute(env, bob.session, "sfu/session", fields(callId, 2), now));
    expect(aliceVideoSfu.get(1)).not.toBe(aliceSession);
    expect(aliceVideoSfu.get(2)).not.toBe(aliceVideoSfu.get(1));
    const videoPublish = decodeCborIntMap(await handleCallRoute(env, alice.session, "sfu/publish",
      fields(callId, aliceVideoSfu.get(1), "0", 2, sdp("video")), now));
    const expectedVideoTrack = `w:${callIdHex}:${deviceAHex}:2`;
    expect(videoPublish.get(4)).toBe(expectedVideoTrack);
    const videoSubscribeCall = fetchCalls.filter(call => call.url.endsWith("/tracks/new")).at(-1);
    const videoSubscribe = decodeCborIntMap(await handleCallRoute(env, bob.session, "sfu/subscribe",
      fields(callId, bobVideoSfu.get(2), aliceVideoSfu.get(1), alice.device, 2), now));
    expect(videoSubscribe.get(1)).toBe("offer");
    const latestSubscribeCall = fetchCalls.filter(call => call.url.endsWith("/tracks/new")).at(-1);
    expect(latestSubscribeCall.body.tracks[0]).toEqual({ location: "remote", sessionId: aliceVideoSfu.get(1), trackName: expectedVideoTrack });
    expect(videoSubscribeCall.body.tracks[0].location).toBe("local");

    const withVideo = decodeCborIntMap(await handleCallRoute(env, alice.session, "state", fields(callId), now));
    const aliceState = withVideo.get(4).find(participant => participant.get(1).every((value, index) => value === alice.account[index]));
    expect(aliceState.get(5)).toHaveLength(2);
    await handleCallRoute(env, alice.session, "sfu/unpublish", fields(callId, 2), now);
    const withoutVideo = decodeCborIntMap(await handleCallRoute(env, alice.session, "state", fields(callId), now));
    const aliceAudioOnly = withoutVideo.get(4).find(participant => participant.get(1).every((value, index) => value === alice.account[index]));
    expect(aliceAudioOnly.get(5)).toHaveLength(1);
    const track = db.prepare("SELECT track_kind FROM call_tracks WHERE call_id = ? AND device_id = ?");
    const trackSession = db.prepare("SELECT track_kind FROM call_track_sessions WHERE call_id = ? AND device_id = ?");
    expect(track.get(callIdHex, deviceAHex)).toMatchObject({ track_kind: 1 });
    expect(trackSession.get(callIdHex, deviceAHex)).toMatchObject({ track_kind: 2 });
    await handleCallRoute(env, alice.session, "leave", fields(callId), now);
    expect(track.all(callIdHex, deviceAHex)).toEqual([]);
    expect(trackSession.all(callIdHex, deviceAHex)).toEqual([]);
    expect(trackSession.get(callIdHex, bob.session.deviceId)).toMatchObject({ track_kind: 2 });
    await expect(handleCallRoute(env, bob.session, "state", fields(callId), now))
      .rejects.toMatchObject({ status: 410, code: "call_ended" });
    expect(decodeCbor(await handleCallRoute(env, bob.session, "pending", encodeCbor(new Map()), now))).toEqual([]);

    const secondCall = bytes(32);
    await handleCallRoute(env, alice.session, "open", fields(secondCall, bytes(32), [bob.account]), now + 1);
    const declined = decodeCborIntMap(await handleCallRoute(env, bob.session, "decline", fields(secondCall), now + 1));
    expect(declined.get(1)).toBe(true);
    await expect(handleCallRoute(env, bob.session, "join", fields(secondCall), now + 1))
      .rejects.toMatchObject({ status: 410, code: "call_ended" });
  } finally {
    db.close();
  }
});

it("rejects expired calls and missing device ownership", async () => {
  const db = new DatabaseSync(":memory:");
  const now = 1_800_000_000;
  const directoryPort = directory(db);
  const inbox = { idFromName: name => name, get: () => ({ fetch: async () => new Response(null, { status: 204 }) }) };
  const env = {
    YINWYR_ACCOUNTS: directoryPort,
    YINWYR_INBOX: inbox,
    YINWYR_ENABLE_CALLS: "true",
    YINWYR_SFU_APP_ID: "a".repeat(32),
    YINWYR_SFU_SECRET: "f".repeat(64),
    YINWYR_MAX_DAILY_REQUESTS: "1000",
    YINWYR_ENABLE_HISTORY: "false",
  };
  try {
    loadDirectory(db);
    const alice = seedPerson(db, "alice", now);
    const bob = seedPerson(db, "bob", now);
    const callId = bytes(32);
    db.prepare("INSERT INTO call_sessions VALUES(?, ?, ?, ?, 'ringing', ?, ?, NULL)").run(
      toHex(callId), toHex(bytes(32)), alice.session.accountId, alice.session.deviceId, now - 500, now - 1
    );
    db.prepare("INSERT INTO call_members(call_id, account_id, role, state, device_id, sfu_session_id, sfu_receive_session_id, joined_at, updated_at) VALUES(?, ?, 'initiator', 'joined', ?, NULL, NULL, ?, ?)").run(
      toHex(callId), alice.session.accountId, alice.session.deviceId, now - 500, now - 500
    );
    db.prepare("INSERT INTO call_members(call_id, account_id, role, state, device_id, sfu_session_id, sfu_receive_session_id, joined_at, updated_at) VALUES(?, ?, 'invitee', 'invited', NULL, NULL, NULL, NULL, ?)").run(
      toHex(callId), bob.session.accountId, now - 500
    );
    await expect(handleCallRoute(env, bob.session, "join", fields(callId), now))
      .rejects.toMatchObject({ status: 410, code: "call_ended" });
    expect(decodeCbor(await handleCallRoute(env, bob.session, "pending", encodeCbor(new Map()), now))).toEqual([]);

    const freshCall = bytes(32);
    await handleCallRoute(env, alice.session, "open", fields(freshCall, bytes(32), [bob.account]), now);
    const bobSecondDevice = bytes(16);
    db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(
      toHex(bobSecondDevice), toHex(bob.account), bytes(32), bytes(32), bytes(32), now
    );
    await handleCallRoute(env, bob.session, "join", fields(freshCall), now);
    const secondDeviceSession = { ...bob.session, deviceId: toHex(bobSecondDevice) };
    await expect(handleCallRoute(env, secondDeviceSession, "join", fields(freshCall), now))
      .rejects.toMatchObject({ status: 409, code: "call_answered_elsewhere" });
  } finally {
    db.close();
  }
});

it.each([
  ["leave", "call_membership_changed"],
  ["decline", "call_unavailable"],
])("keeps a sibling's join when %s read the invitation first", async (action, code) => {
  using db = new DatabaseSync(":memory:");
  loadDirectory(db);
  const now = 1_800_000_000;
  const alice = seedPerson(db, "alice", now);
  const bob = seedPerson(db, "bob", now);
  const sibling = { ...bob.session, deviceId: toHex(bytes(16)) };
  db.prepare("INSERT INTO devices VALUES (?, ?, ?, ?, ?, 'cap', 0, ?)").run(
    sibling.deviceId, sibling.accountId, bytes(32), bytes(32), bytes(32), now);
  const callId = bytes(32);
  const membership = fields(callId);
  let joinBeforeUpdate = false;
  const env = {
    YINWYR_ACCOUNTS: directory(db, async row => {
      if (!joinBeforeUpdate || row?.account_id !== bob.session.accountId || row?.state !== "invited") return;
      joinBeforeUpdate = false;
      await handleCallRoute(env, sibling, "join", membership, now);
    }),
    YINWYR_INBOX: { idFromName: name => name, get: () => ({ fetch: async () => new Response(null, { status: 204 }) }) },
    YINWYR_ENABLE_CALLS: "true",
    YINWYR_SFU_APP_ID: "a".repeat(32),
    YINWYR_SFU_SECRET: "f".repeat(64),
  };

  await handleCallRoute(env, alice.session, "open", fields(callId, bytes(32), [bob.account]), now);
  joinBeforeUpdate = true;
  await expect(handleCallRoute(env, bob.session, action, membership, now))
    .rejects.toMatchObject({ status: 409, code });
  const state = decodeCborIntMap(await handleCallRoute(env, sibling, "join", membership, now));
  expect(state.get(3)).toBe("active");
});

it("returns the stored audio sessions to concurrent requests", async () => {
  using db = new DatabaseSync(":memory:");
  loadDirectory(db);
  const now = 1_800_000_000;
  const alice = seedPerson(db, "alice", now);
  const bob = seedPerson(db, "bob", now);
  const env = {
    YINWYR_ACCOUNTS: directory(db),
    YINWYR_INBOX: { idFromName: name => name, get: () => ({ fetch: async () => new Response(null, { status: 204 }) }) },
    YINWYR_ENABLE_CALLS: "true",
    YINWYR_SFU_APP_ID: "a".repeat(32),
    YINWYR_SFU_SECRET: "f".repeat(64),
  };
  const offers = Promise.withResolvers();
  let nextSession = 0;
  vi.stubGlobal("fetch", async () => {
    const sessionId = `sfu-session-${++nextSession}`;
    if (nextSession === 2) offers.resolve();
    await offers.promise;
    return Response.json({ sessionId });
  });
  stubActive = true;

  const callId = bytes(32);
  await handleCallRoute(env, alice.session, "open", fields(callId, bytes(32), [bob.account]), now);
  await handleCallRoute(env, bob.session, "join", fields(callId), now);
  const audio = fields(callId, 1);
  const results = await Promise.all([
    handleCallRoute(env, alice.session, "sfu/session", audio, now),
    handleCallRoute(env, alice.session, "sfu/session", audio, now),
  ]);

  const stored = db.prepare(`SELECT sfu_session_id, sfu_receive_session_id FROM call_members
    WHERE call_id = ? AND account_id = ?`).get(toHex(callId), alice.session.accountId);
  expect(stored.sfu_session_id).toMatch(/^sfu-session-/);
  expect(stored.sfu_receive_session_id).toMatch(/^sfu-session-/);
  expect(stored.sfu_session_id).not.toBe(stored.sfu_receive_session_id);
  for (const result of results) {
    const response = decodeCborIntMap(result);
    expect(response.get(1)).toBe(stored.sfu_session_id);
    expect(response.get(2)).toBe(stored.sfu_receive_session_id);
  }
});

it("bounds streamed SFU responses before buffering them", async () => {
  const db = new DatabaseSync(":memory:");
  const now = 1_800_000_000;
  const wakes = { idFromName: name => name, get: () => ({ fetch: async () => new Response(null, { status: 204 }) }) };
  loadDirectory(db);
  const alice = seedPerson(db, "alice", now), bob = seedPerson(db, "bob", now);
  const env = {
    YINWYR_ACCOUNTS: directory(db), YINWYR_INBOX: wakes, YINWYR_ENABLE_CALLS: "true",
    YINWYR_SFU_APP_ID: "a".repeat(32), YINWYR_SFU_SECRET: "f".repeat(64),
    YINWYR_MAX_DAILY_REQUESTS: "1000", YINWYR_ENABLE_HISTORY: "false",
  };
  let cancelled = false;
  vi.stubGlobal("fetch", vi.fn(async () => new Response(new ReadableStream({
    start(controller) {
      for (let i = 0; i < 16; i++) controller.enqueue(new Uint8Array(16_384));
      controller.close();
    },
    cancel() { cancelled = true; },
  }), { status: 200 })));
  stubActive = true;
  try {
    const callId = bytes(32);
    await handleCallRoute(env, alice.session, "open", fields(callId, bytes(32), [bob.account]), now);
    await handleCallRoute(env, bob.session, "join", fields(callId), now);
    await expect(handleCallRoute(env, alice.session, "sfu/session", fields(callId, 1), now))
      .rejects.toMatchObject({ status: 502, code: "sfu_response_too_large" });
    expect(cancelled).toBe(true);
  } finally {
    db.close();
  }
});

it("names a duplicate invitee instead of reporting it as unavailable", async () => {
  const db = new DatabaseSync(":memory:");
  loadDirectory(db);
  const now = 1700000000;
  const alice = seedPerson(db, "alice", now), bob = seedPerson(db, "bob", now);
  const env = { YINWYR_ACCOUNTS: directory(db), YINWYR_ENABLE_CALLS: "true",
    YINWYR_SFU_APP_ID: "a".repeat(32), YINWYR_SFU_SECRET: "s".repeat(40) };
  await expect(handleCallRoute(env, alice.session, "open",
    fields(bytes(32), bytes(32), [bob.account, bob.account]), now)).rejects.toMatchObject({ status: 400, code: "duplicate_invitee" });
});

it("fails closed on relay_only ICE requests when TURN is unavailable or strips STUN URLs", async () => {
  const db = new DatabaseSync(":memory:");
  loadDirectory(db);
  const now = 1_800_000_000;
  const wakes = { idFromName: name => name, get: () => ({ fetch: async () => new Response(null, { status: 204 }) }) };
  const alice = seedPerson(db, "alice", now), bob = seedPerson(db, "bob", now);
  const baseEnv = {
    YINWYR_ACCOUNTS: directory(db), YINWYR_INBOX: wakes, YINWYR_ENABLE_CALLS: "true",
    YINWYR_SFU_APP_ID: "a".repeat(32), YINWYR_SFU_SECRET: "f".repeat(64),
  };
  const callId = bytes(32);
  await handleCallRoute(baseEnv, alice.session, "open", fields(callId, bytes(32), [bob.account]), now);

  // Without TURN credentials, relay_only must fail closed rather than returning STUN.
  await expect(handleCallRoute(baseEnv, alice.session, "ice-servers", fields(callId, true), now))
    .rejects.toMatchObject({ status: 503, code: "relay_unavailable" });

  // Normal requests keep the STUN fallback when TURN is unconfigured.
  const stunReply = decodeCbor(await handleCallRoute(baseEnv, alice.session, "ice-servers", fields(callId), now));
  expect(stunReply[0].get(1)).toEqual(["stun:stun.cloudflare.com:3478"]);

  // With TURN configured, relay_only strips stun: entries and returns only turn:/turns:.
  vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify({
    iceServers: [{ urls: ["stun:stun.cloudflare.com:3478", "turns:turn.cloudflare.com:443?transport=tcp"], username: "u", credential: "p" }],
  }), { status: 200 })));
  stubActive = true;
  const turnEnv = { ...baseEnv, YINWYR_TURN_KEY_ID: "b".repeat(32), YINWYR_TURN_API_TOKEN: "t".repeat(40) };
  const relayReply = decodeCbor(await handleCallRoute(turnEnv, alice.session, "ice-servers", fields(callId, true), now));
  expect(relayReply[0].get(1)).toEqual(["turns:turn.cloudflare.com:443?transport=tcp"]);
  db.close();
});
