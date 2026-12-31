import { decodeCborIntMap, encodeCbor, CborValue } from "./cbor.js";
import { constantTimeEqual, sha256, sha384, toHex } from "./crypto.js";
import { requireControlLogRoom, verifyControlSuccessor, type CurrentAuthority, type DirectoryDevice } from "./control.js";
import { ApiError, Env, LIMITS, SessionContext } from "./types.js";
import { closeWakeSockets } from "./auth.js";
import { leaveCallsOnRevocation } from "./calls.js";

// POST /v1/control - signed, conditional successor.
export async function handleControlAdvance(env: Env, session: SessionContext, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const account = fields.get(1), head = fields.get(2), cose = fields.get(3), capability = fields.get(5);
  if (!(account instanceof Uint8Array) || account.length !== 32 ||
      !(head instanceof Uint8Array) || head.length !== 48 ||
      !(cose instanceof Uint8Array) || cose.length > LIMITS.maxControlBytes ||
      [...fields.keys()].some(k => ![1,2,3,5].includes(k)))
    throw new ApiError(400, "invalid_control_req", "Malformed control update request.");
  const accountHex = toHex(account), expectedHex = toHex(head);
  if (session.accountId !== accountHex || session.scope !== "linked" || !session.tokenHash)
    throw new ApiError(403, "account_mismatch", "Active account session required.");
  const db = env.YINWYR_ACCOUNTS;
  const current = await db.prepare("SELECT * FROM accounts WHERE account_id=?").bind(accountHex).first<CurrentAuthority>();
  if (!current || current.is_retired !== 0) throw new ApiError(410, "account_unavailable", "Account unavailable.");
  if (current.head_digest !== expectedHex) throw new ApiError(409, "head_conflict", "Fetch latest control head.");
  const roster = await db.prepare(
    "SELECT device_id, service_p256_pub, mls_pub, archive_pub, is_revoked FROM devices WHERE account_id=?"
  ).bind(accountHex).all<DirectoryDevice>();
  const devices = roster.results ?? [];
  const activeDevices = devices.filter(d => (d.is_revoked ?? 0) === 0);
  if (activeDevices.length < 1 || activeDevices.length > 3 || !activeDevices.some(d => d.device_id === session.deviceId))
    throw new ApiError(403, "device_revoked", "Active device required.");
  const p = await verifyControlSuccessor(cose, account, head, current, devices, activeDevices.length);
  await requireControlLogRoom(db, accountHex, cose.length, p.operation);
  if (capability !== undefined && (!p.mailboxCapabilityHash || !(capability instanceof Uint8Array) ||
      !constantTimeEqual(capability, p.mailboxCapabilityHash)))
    throw new ApiError(400, "capability_mismatch", "Capability must match the signed record.");

  // A handle another account released recently stays on hold, so renaming
  // onto it cannot claim it the moment it frees up.
  if (p.operation === 5) {
    const held = await db.prepare(
      "SELECT released_at FROM released_handles WHERE handle = ?"
    ).bind(p.handle).first<{ released_at: number }>();
    if (held && held.released_at + LIMITS.handleCooldownSeconds > nowSec)
      throw new ApiError(409, "handle_on_hold", "That username is not available yet.");
  }

  const digest = await sha384(cose), digestHex = toHex(digest);
  const nextFloor = p.operation === 8 ? Math.max(current.deletion_floor,current.sync_generation+1)
    : Math.max(current.deletion_floor,p.deletionFloor ?? 0);
  const becomesMultiDevice = p.operation === 2 && activeDevices.length + 1 > 1;
  const nextSyncGen = becomesMultiDevice
    ? Math.max(current.sync_generation, current.deletion_floor + 1)
    : Math.max(current.sync_generation,p.syncGeneration ?? 0);
  const nextSyncEnabled = p.operation === 7 || p.operation === 8 ? 0
    : becomesMultiDevice ? 1
    : (p.syncEnabled === undefined ? current.sync_enabled : Number(p.syncEnabled));
  // A missing predecessor or exact live session produces NULL in a NOT NULL
  // column, aborting the entire D1 batch before any roster or account mutation.
  const statements = [
    db.prepare(`INSERT INTO control_log(account_id,recovery_generation,sequence,digest,cose_bytes,created_at)
      VALUES((SELECT a.account_id FROM accounts a JOIN devices d ON d.account_id=a.account_id
      JOIN sessions s ON s.account_id=a.account_id AND s.device_id=d.device_id
      WHERE a.account_id=? AND a.head_digest=? AND a.is_retired=0 AND d.device_id=? AND d.is_revoked=0
      AND s.token_hash=? AND s.scope='linked' AND s.expires_at>?),?,?,?,?,?)`)
      .bind(accountHex,expectedHex,session.deviceId,session.tokenHash,nowSec,p.recoveryGeneration,p.sequence,digestHex,cose,nowSec),
    db.prepare(`UPDATE accounts SET handle=?,admin_pub=?,sequence=?,head_digest=?,deletion_floor=?,
      sync_generation=?,sync_enabled=?,is_retired=?,updated_at=? WHERE account_id=? AND head_digest=?`)
      .bind(p.handle,p.newAdminPub ?? p.adminPub,p.sequence,digestHex,nextFloor,nextSyncGen,nextSyncEnabled,
        Number(p.operation===8),nowSec,accountHex,expectedHex)
  ];
  if (p.operation === 10 && p.discoveryMode !== undefined) {
    // Spliced ahead of the head update so its expected-head guard still holds
    // inside the same batch.
    statements.splice(1, 0, db.prepare(
      "UPDATE accounts SET discovery_mode = ? WHERE account_id = ? AND head_digest = ?"
    ).bind(p.discoveryMode, accountHex, expectedHex));
  } else if (p.operation === 5) {
    statements.push(db.prepare(
      "INSERT INTO released_handles(handle, released_at) VALUES(?, ?)" +
      " ON CONFLICT(handle) DO UPDATE SET released_at = excluded.released_at"
    ).bind(current.handle, nowSec));
  }
  if (p.operation === 2 && p.targetDevice && p.mailboxCapabilityHash) {
    const d = p.targetDevice;
    statements.push(db.prepare(`INSERT INTO devices(device_id,account_id,service_p256_pub,mls_pub,archive_pub,write_cap_hash,is_revoked,added_at)
      VALUES(?,?,?,?,?,?,0,?)`).bind(toHex(d.deviceId),accountHex,d.servicePub,d.mlsPub,d.archivePub,toHex(p.mailboxCapabilityHash),nowSec));
  } else if (p.operation === 4 && p.newAdminDeviceId) {
    const newAlphaHex = toHex(p.newAdminDeviceId);
    if (newAlphaHex !== session.deviceId) {
      statements.push(
        db.prepare("DELETE FROM linked_devices WHERE device_id=? AND account_id=?").bind(newAlphaHex, accountHex),
        db.prepare("INSERT OR REPLACE INTO linked_devices(device_id, account_id, control_digest, created_at) VALUES(?, ?, ?, ?)")
          .bind(session.deviceId, accountHex, digestHex, nowSec)
      );
    }
  } else if (p.operation === 3 && p.revokedDeviceId) {
    const id = toHex(p.revokedDeviceId);
    statements.push(
      db.prepare("UPDATE devices SET is_revoked=1 WHERE device_id=? AND account_id=?").bind(id,accountHex),
      db.prepare("DELETE FROM key_packages WHERE device_id=?").bind(id),
      db.prepare("UPDATE mailbox_capabilities SET is_active=0 WHERE device_id=? OR source_device_id=?").bind(id,id),
      db.prepare("DELETE FROM sessions WHERE device_id=? AND account_id=?").bind(id,accountHex),
      db.prepare("DELETE FROM linked_devices WHERE device_id=? AND account_id=?").bind(id,accountHex),
      ...leaveCallsOnRevocation(env, accountHex, id, nowSec)
    );
  } else if (p.operation === 8) {
    const introSenderHash = toHex(await sha256(new TextEncoder().encode(`yinwyr-intro-sender-v1:${accountHex}`)));
    const introRecipientHash = toHex(await sha256(new TextEncoder().encode(`yinwyr-intro-recipient-v1:${accountHex}`)));
    const dayUtc = new Date(nowSec * 1000).toISOString().slice(0, 10);
    const accountQuotaKey = `${dayUtc}:account:${toHex(await sha256(new TextEncoder().encode(`yinwyr-account-quota-v1:${accountHex}`)))}`;
    const perDeviceRateKeys: string[] = [];
    for (const device of devices) {
      perDeviceRateKeys.push(toHex(await sha256(new TextEncoder().encode(`yinwyr-inbox-put-v1:${device.device_id}`))));
    }
    const groupAdvanceKey = `${dayUtc}:group-advance:${toHex(await sha256(new TextEncoder().encode(`yinwyr-group-advance-v1:${accountHex}`)))}`;
    statements.push(
      db.prepare("INSERT INTO released_handles(handle, released_at) VALUES(?, ?) ON CONFLICT(handle) DO UPDATE SET released_at = excluded.released_at").bind(current.handle, nowSec),
      db.prepare("UPDATE devices SET is_revoked=1 WHERE account_id=?").bind(accountHex),
      db.prepare("DELETE FROM key_packages WHERE account_id=?").bind(accountHex),
      db.prepare("DELETE FROM group_order_slots WHERE capability_hash IN (SELECT capability_hash FROM mailbox_capabilities WHERE device_id IN (SELECT device_id FROM devices WHERE account_id=?) OR source_device_id IN (SELECT device_id FROM devices WHERE account_id=?))").bind(accountHex, accountHex),
      db.prepare("DELETE FROM mailbox_capabilities WHERE device_id IN (SELECT device_id FROM devices WHERE account_id=?) OR source_device_id IN (SELECT device_id FROM devices WHERE account_id=?)").bind(accountHex, accountHex),
      db.prepare("DELETE FROM sessions WHERE account_id=?").bind(accountHex),
      db.prepare("DELETE FROM linked_devices WHERE account_id=?").bind(accountHex),
      db.prepare("DELETE FROM password_credentials WHERE account_id=?").bind(accountHex),
      db.prepare("DELETE FROM password_limits WHERE account_id=?").bind(accountHex),
      db.prepare("DELETE FROM challenges WHERE account_id=?").bind(accountHex),
      db.prepare("DELETE FROM invite_codes WHERE account_id=?").bind(accountHex),
      ...leaveCallsOnRevocation(env, accountHex, null, nowSec),
      ...perDeviceRateKeys.map(key => db.prepare("DELETE FROM route_rate_limits WHERE bucket_hash=?").bind(key)),
      db.prepare("DELETE FROM intro_recipients WHERE sender_hash=? OR recipient_hash=?").bind(introSenderHash, introRecipientHash),
      db.prepare("DELETE FROM daily_quotas WHERE day_utc IN (?, ?)").bind(accountQuotaKey, groupAdvanceKey),
      db.prepare("DELETE FROM devices WHERE account_id=?").bind(accountHex)
    );
    // Outbox: queue Durable Object purges in the same transaction as deletion so
    // an interrupted Worker cannot orphan stored data.
    const targets: Array<[string, string]> = [["intro", accountHex], ["history", accountHex]];
    if (env.YINWYR_MEDIA) targets.push(["media", accountHex]);
    for (const device of devices) targets.push(["inbox", device.device_id], ["inbox_owner", device.device_id]);
    for (const [kind, targetId] of targets) {
      statements.push(db.prepare(
        `INSERT INTO pending_purges(kind, target_id, account_id, attempts, next_attempt_at, created_at)
         VALUES(?, ?, ?, 0, ?, ?) ON CONFLICT(kind, target_id) DO UPDATE SET next_attempt_at=excluded.next_attempt_at,
           history_floor=NULL, attempts=0, dead_lettered=0, last_error=NULL`
      ).bind(kind, targetId, accountHex, nowSec + 60, nowSec));
    }
  }
  try { await db.batch(statements); }
  catch (error) {
    if (error instanceof Error && /constraint/i.test(error.message))
      throw new ApiError(409, "control_conflict", "Control head, session, handle or device changed; fetch latest state.");
    throw error;
  }
  if (p.operation === 3 && p.revokedDeviceId) {
    await closeWakeSockets(env, accountHex, toHex(p.revokedDeviceId));
    try { await db.prepare("DELETE FROM link_drops WHERE approving_device_id=? AND account_id=?").bind(toHex(p.revokedDeviceId), accountHex).run(); } catch (err) { if (!(err instanceof Error && /no such table/i.test(err.message))) throw err; }
  } else if (p.operation === 8) {
    // Use the pre-batch roster because DELETE FROM devices has already removed these rows.
    const deviceIds = devices.map(device => device.device_id);
    const jobs: Array<{ kind: string; targetId: string; run: () => Promise<unknown> }> = [
      {
        kind: "intro", targetId: accountHex,
        run: () => env.YINWYR_INTRODUCTIONS.get(env.YINWYR_INTRODUCTIONS.idFromName(accountHex))
          .fetch(new Request("https://yinwyr-introductions/purge", { method: "POST" })),
      },
      {
        kind: "history", targetId: accountHex,
        run: () => env.YINWYR_HISTORY.get(env.YINWYR_HISTORY.idFromName(accountHex))
          .fetch(new Request("https://yinwyr-history/purge", { method: "POST" })),
      },
    ];
    if (env.YINWYR_MEDIA) {
      jobs.push({
        kind: "media", targetId: accountHex,
        run: () => env.YINWYR_MEDIA!.get(env.YINWYR_MEDIA!.idFromName("bounded-pilot-v1"))
          .fetch(new Request("https://yinwyr-media/purge-account", {
            method: "POST",
            headers: { "X-Account": accountHex },
          })),
      });
    }
    const wakeTasks: Promise<unknown>[] = [];
    for (const deviceId of deviceIds) {
      wakeTasks.push(closeWakeSockets(env, accountHex, deviceId));
      jobs.push({
        kind: "inbox", targetId: deviceId,
        run: () => env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName(deviceId))
          .fetch(new Request("https://yinwyr-inbox/purge", { method: "POST" })),
      });
      jobs.push({
        kind: "inbox_owner", targetId: deviceId,
        run: () => env.YINWYR_INBOX.get(env.YINWYR_INBOX.idFromName("owner:" + deviceId))
          .fetch(new Request("https://yinwyr-inbox/purge", { method: "POST" })),
      });
    }
    wakeTasks.push(env.YINWYR_ACCOUNTS.prepare("DELETE FROM link_drops WHERE account_id=?").bind(accountHex).run());
    const [jobResults] = await Promise.all([
      Promise.allSettled(jobs.map(job => job.run())),
      Promise.allSettled(wakeTasks),
    ]);
    let incomplete = 0;
    for (let i = 0; i < jobResults.length; i++) {
      const result = jobResults[i];
      const job = jobs[i];
      if (!result || !job) continue;
      const ok = result.status === "fulfilled" && !(result.value instanceof Response && !result.value.ok);
      if (!ok) incomplete++;
      try {
        await db.prepare(ok
          ? "DELETE FROM pending_purges WHERE kind = ? AND target_id = ?"
          : "UPDATE pending_purges SET attempts = attempts + 1 WHERE kind = ? AND target_id = ?"
        ).bind(job.kind, job.targetId).run();
      } catch {
        console.error("account_purge_bookkeeping_failed", { kind: job.kind });
      }
    }
    if (incomplete > 0)
      console.error("account_purge_incomplete", { incomplete, total: jobs.length });
  }
  return encodeCbor(new Map<number,Uint8Array>([[1,digest]]));
}

const MAX_LOOKUP_RESPONSE_BYTES = 524_288;

function encodeLookupWhole(records: Uint8Array[]): Uint8Array {
  const response = encodeCbor(new Map<number, CborValue>([[1, records]]));
  if (response.length > MAX_LOOKUP_RESPONSE_BYTES)
    throw new ApiError(413, "lookup_too_large", "Lookup response exceeds the client limit; use paged lookup.");
  return response;
}

function encodeLookupPage(records: Uint8Array[], offset: number, hasMore: boolean): Uint8Array {
  let pageRecords = records;
  let more = hasMore;
  while (true) {
    const response = encodeCbor(new Map<number, CborValue>([
      [1, pageRecords], [2, offset + pageRecords.length], [3, more ? 1 : 0],
    ]));
    if (response.length <= MAX_LOOKUP_RESPONSE_BYTES) return response;
    if (pageRecords.length <= 1)
      throw new ApiError(413, "lookup_too_large", "Lookup page exceeds the client limit.");
    // The removed records remain available at the returned next offset.
    pageRecords = pageRecords.slice(0, -1);
    more = true;
  }
}

// POST /v1/lookup - exact account ID or normalized handle lookup (no prefix search).
export async function handleLookup(env: Env, body: Uint8Array): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const acctBytes = fields.get(1);
  const handle = fields.get(2);
  // Optional paging for long control logs: field 3 is how many records the
  // caller already holds, field 4 the page size (1..64). The caller still
  // verifies the returned records form a prefix chain.
  const after = fields.get(3);
  const limitField = fields.get(4);
  if (after !== undefined && (typeof after !== "number" || !Number.isSafeInteger(after) || after < 0) ||
      limitField !== undefined && (typeof limitField !== "number" || !Number.isSafeInteger(limitField) || limitField < 1 || limitField > 64))
    throw new ApiError(400, "invalid_lookup", "Invalid lookup paging fields.");

  let row: { account_id: string; head_digest: string; discovery_mode: number; is_retired: number } | null = null;
  let byHandle = false;
  if (acctBytes instanceof Uint8Array && acctBytes.length === 32) {
    row = await env.YINWYR_ACCOUNTS.prepare(
      "SELECT account_id, head_digest, discovery_mode, is_retired FROM accounts WHERE account_id = ?"
    ).bind(toHex(acctBytes)).first();
  } else if (typeof handle === "string" && /^[a-z0-9_]{3,32}$/.test(handle)) {
    byHandle = true;
    row = await env.YINWYR_ACCOUNTS.prepare(
      "SELECT account_id, head_digest, discovery_mode, is_retired FROM accounts WHERE handle = ?"
    ).bind(handle).first();
  } else {
    throw new ApiError(400, "invalid_lookup", "Supply exact 32-byte account_id or normalized handle.");
  }

  // "Only people with my invite" and retired accounts answer handle lookups
  // exactly like a missing handle. Account-ID lookups still return the signed
  // control log so existing contacts witness retirement cryptographically.
  if (!row || (byHandle && (row.discovery_mode === 1 || row.is_retired !== 0))) {
    throw new ApiError(404, "not_found", "Account not found.");
  }

  if (after !== undefined || limitField !== undefined) {
    const offset = typeof after === "number" ? after : 0;
    const limit = typeof limitField === "number" ? limitField : 32;
    const page = await env.YINWYR_ACCOUNTS.prepare(
      "SELECT cose_bytes FROM control_log WHERE account_id = ? ORDER BY recovery_generation ASC, sequence ASC LIMIT ? OFFSET ?"
    ).bind(row.account_id, limit + 1, offset).all<{ cose_bytes: ArrayBuffer }>();
    const fetched: Uint8Array[] = (page.results ?? []).map((r) => new Uint8Array(r.cose_bytes));
    const hasMore = fetched.length > limit;
    const records = hasMore ? fetched.slice(0, limit) : fetched;
    return encodeLookupPage(records, offset, hasMore);
  }

  // Preserve the legacy whole-log shape only for a bounded small result.
  // Longer logs must use the paging fields above instead of allocating an
  // unbounded D1 result and exceeding the client's 512 KiB response cap.
  const log = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT cose_bytes FROM control_log WHERE account_id = ? ORDER BY recovery_generation ASC, sequence ASC LIMIT 33"
  ).bind(row.account_id).all<{ cose_bytes: ArrayBuffer }>();

  const fetched = (log.results ?? []).map((r) => new Uint8Array(r.cose_bytes));
  if (fetched.length > 32)
    throw new ApiError(413, "lookup_too_large", "Lookup log is too large; use paged lookup.");
  return encodeLookupWhole(fetched);
}

// POST /v1/packages/upload - upload signed public KeyPackages (max 16 unclaimed per device).
export async function handlePackagesUpload(
  env: Env,
  session: SessionContext,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const items = fields.get(1);
  if (!Array.isArray(items) || items.length === 0 || items.length > LIMITS.maxPackagesPerDevice) {
    throw new ApiError(400, "invalid_packages", "Supply 1..16 KeyPackages.");
  }

  const unique = new Map<string, { refHex: string; pkgBytes: Uint8Array; expiresAt: number }>();
  for (const entry of items) {
    if (!(entry instanceof Map)) throw new ApiError(400, "invalid_package_item", "Malformed KeyPackage entry.");
    const refBytes = entry.get(1);
    const pkgBytes = entry.get(2);
    const expiresAt = entry.get(3);
    if (!(refBytes instanceof Uint8Array) || refBytes.length < 32 || !(pkgBytes instanceof Uint8Array) || typeof expiresAt !== "number") {
      throw new ApiError(400, "invalid_package_item", "Missing KeyPackage fields.");
    }
    const refHex = toHex(refBytes);
    const boundedExpiry = Math.min(expiresAt, nowSec + 30 * 24 * 3600);
    unique.set(refHex, { refHex, pkgBytes, expiresAt: boundedExpiry });
  }
  const rows = [...unique.values()];
  const valuesSql = rows.map(() => "(?, ?, ?)").join(", ");
  const bindings: unknown[] = [];
  for (const row of rows) bindings.push(row.refHex, row.pkgBytes, row.expiresAt);
  bindings.push(session.deviceId, nowSec, session.deviceId, nowSec, LIMITS.maxPackagesPerDevice,
    session.deviceId, session.accountId);
  // Capacity, ownership and insert are one statement. The count excludes refs already in
  // this batch so an exact retry stays idempotent while concurrent uploads cannot exceed 16.
  const inserted = await env.YINWYR_ACCOUNTS.prepare(
    `WITH input(package_ref, package_bytes, expires_at) AS (VALUES ${valuesSql}),
     guarded AS (
       SELECT * FROM input
       WHERE NOT EXISTS (
               SELECT 1 FROM key_packages k JOIN input i ON i.package_ref = k.package_ref
               WHERE k.device_id != ? OR k.package_bytes != i.package_bytes OR k.claimed_at IS NOT NULL OR k.expires_at <= ?)
         AND (SELECT COUNT(*) FROM key_packages
              WHERE device_id = ? AND claimed_at IS NULL AND expires_at > ?
                AND package_ref NOT IN (SELECT package_ref FROM input)) +
             (SELECT COUNT(*) FROM input) <= ?
     )
     INSERT OR IGNORE INTO key_packages(package_ref, device_id, account_id, package_bytes, expires_at)
     SELECT package_ref, ?, ?, package_bytes, expires_at FROM guarded`
  ).bind(...bindings).run();
  const changes = inserted.meta?.changes ?? 0;
  if (changes !== rows.length) {
    // A lost reply can be retried after a package was claimed. Confirm the original
    // upload without making the package claimable again.
    const existing = await env.YINWYR_ACCOUNTS.prepare(
      `WITH input(package_ref, package_bytes, expires_at) AS (VALUES ${valuesSql})
       SELECT COUNT(*) AS cnt FROM key_packages k
       JOIN input i ON i.package_ref = k.package_ref AND i.package_bytes = k.package_bytes
       WHERE k.device_id = ? AND k.expires_at > ?`
    ).bind(...rows.flatMap(row => [row.refHex, row.pkgBytes, row.expiresAt]), session.deviceId, nowSec)
      .first<{ cnt: number }>();
    if ((existing?.cnt ?? 0) !== rows.length) {
      throw new ApiError(409, "package_conflict", "KeyPackage reference is unavailable or the device quota is full.");
    }
  }
  return encodeCbor(new Map<number, number>([[1, rows.length]]));
}

// POST /v1/packages/claim - atomic single-use conditional KeyPackage claim with idempotency.
export async function handlePackageClaim(
  env: Env,
  session: SessionContext,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const targetDeviceBytes = fields.get(1);
  const requestIdBytes = fields.get(2);
  if (!(targetDeviceBytes instanceof Uint8Array) || targetDeviceBytes.length !== 16 ||
      !(requestIdBytes instanceof Uint8Array) || requestIdBytes.length < 16 || requestIdBytes.length > 64) {
    throw new ApiError(400, "invalid_claim", "Missing target_device_id or request_id.");
  }

  const targetDevHex = toHex(targetDeviceBytes);
  // A request ID is only a retry key for the account that made it. Without the claimer
  // in it, another account reusing the ID would get the same single-use package.
  const reqHex = toHex(await sha256(encodeCbor(["yinwyr-claim-request-v1", session.accountId, requestIdBytes])));

  // A retry replays the same package only while it is still valid and its device is active.
  const prior = await env.YINWYR_ACCOUNTS.prepare(
    `SELECT k.package_ref, k.package_bytes
     FROM key_packages k
     JOIN devices d ON d.device_id = k.device_id
     JOIN accounts a ON a.account_id = d.account_id
     WHERE k.device_id = ? AND k.claimed_by_request = ? AND k.claimed_at IS NOT NULL
       AND k.expires_at > ? AND d.is_revoked = 0 AND a.is_retired = 0`
  ).bind(targetDevHex, reqHex, nowSec).first<{ package_ref: string; package_bytes: ArrayBuffer }>();

  if (prior) {
    return encodeCbor(new Map<number, CborValue>([[1, new Uint8Array(prior.package_bytes)]]));
  }

  // One account must not be able to drain another device's KeyPackages: each claimer
  // gets a small daily allowance per target device and a wider daily total.
  const claimerHash = toHex(await sha256(new TextEncoder().encode(`yinwyr-package-claim-v1:${session.accountId}`)));
  const dayUtc = new Date(nowSec * 1000).toISOString().slice(0, 10);
  const admitClaim = async (claimer: string, targetKey: string, limit: number) => {
    const result = await env.YINWYR_ACCOUNTS.prepare(
      `INSERT INTO key_package_claim_limits(claimer_hash, target_device_id, day_utc, claim_count)
       VALUES(?, ?, ?, 1)
       ON CONFLICT(claimer_hash, target_device_id, day_utc) DO UPDATE SET claim_count = claim_count + 1
       WHERE key_package_claim_limits.claim_count < ?`
    ).bind(claimer, targetKey, dayUtc, limit).run();
    if ((result.meta?.changes ?? 0) !== 1)
      throw new ApiError(429, "claim_limit", "Too many KeyPackage claims today; try again tomorrow.",
        Math.max(1, 86400 - (nowSec % 86400)));
  };
  const refundClaim = async (claimer: string, targetKey: string) => {
    await env.YINWYR_ACCOUNTS.prepare(
      "UPDATE key_package_claim_limits SET claim_count = MAX(claim_count - 1, 0) WHERE claimer_hash = ? AND target_device_id = ? AND day_utc = ?"
    ).bind(claimer, targetKey, dayUtc).run();
  };
  // A per-target daily total as well, so many claimers together still cannot
  // drain one device's packages in a day. All claimers share this row, keyed by
  // a hash of the device id. It is admitted only once an unspent package was
  // actually selected, so probing a device with no packages spends none of the
  // three counters.
  const targetHash = toHex(await sha256(new TextEncoder().encode(`yinwyr-package-target-v1:${targetDevHex}`)));
  await admitClaim(claimerHash, targetDevHex, 8);
  try { await admitClaim(claimerHash, "*", 200); } catch (error) { await refundClaim(claimerHash, targetDevHex); throw error; }
  let targetAdmitted = false;
  // Both counters were admitted above. Any later failure, including an unexpected
  // database error, returns them before the error leaves this function.
  try {
    const candidate = await env.YINWYR_ACCOUNTS.prepare(
      `SELECT k.package_ref, k.package_bytes
       FROM key_packages k
       JOIN devices d ON d.device_id = k.device_id
       JOIN accounts a ON a.account_id = d.account_id
       WHERE k.device_id = ? AND k.claimed_at IS NULL AND k.expires_at > ?
         AND d.is_revoked = 0 AND a.is_retired = 0
       ORDER BY k.expires_at ASC LIMIT 1`
    ).bind(targetDevHex, nowSec).first<{ package_ref: string; package_bytes: ArrayBuffer }>();

    if (!candidate) throw new ApiError(404, "no_packages", "No unspent KeyPackages available for device.");

    await admitClaim("*", targetHash, 32);
    targetAdmitted = true;

    const claimRes = await env.YINWYR_ACCOUNTS.prepare(
      `UPDATE key_packages SET claimed_by_request = ?, claimed_at = ?
       WHERE package_ref = ? AND claimed_at IS NULL AND expires_at > ?
         AND EXISTS (
           SELECT 1 FROM devices d JOIN accounts a ON a.account_id = d.account_id
           WHERE d.device_id = key_packages.device_id AND d.account_id = key_packages.account_id
             AND d.is_revoked = 0 AND a.is_retired = 0)`
    ).bind(reqHex, nowSec, candidate.package_ref, nowSec).run();

    if ((claimRes.meta?.changes ?? 0) !== 1)
      throw new ApiError(409, "claim_race", "KeyPackage claimed concurrently; retry.");

    return encodeCbor(new Map<number, CborValue>([[1, new Uint8Array(candidate.package_bytes)]]));
  } catch (error) {
    await refundClaim(claimerHash, targetDevHex);
    await refundClaim(claimerHash, "*");
    if (targetAdmitted) await refundClaim("*", targetHash);
    throw error;
  }
}
