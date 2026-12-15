import { decodeCborIntMap, encodeCbor, CborValue } from "./cbor.js";
import { parseCoseControlStructure, sha256, sha384, toHex } from "./crypto.js";
import { ApiError, Env, LIMITS, SessionContext } from "./types.js";

// POST /v1/accounts - atomic genesis registration with unique handle check.
export async function handleAccountGenesis(env: Env, body: Uint8Array, nowSec: number): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const coseBytes = fields.get(1);
  const writeCapHashBytes = fields.get(2);

  if (!(coseBytes instanceof Uint8Array) || coseBytes.length > LIMITS.maxControlBytes) {
    throw new ApiError(400, "invalid_genesis", "Missing or oversized genesis COSE record.");
  }
  if (!(writeCapHashBytes instanceof Uint8Array) || writeCapHashBytes.length !== 32) {
    throw new ApiError(400, "invalid_cap_hash", "Missing 32-byte device write capability hash.");
  }

  const parsed = parseCoseControlStructure(coseBytes);
  if (parsed.operation !== 1 || parsed.recoveryGeneration !== 1 || parsed.sequence !== 0 || !parsed.targetDevice) {
    throw new ApiError(400, "invalid_genesis", "Record is not a valid genesis control operation.");
  }

  const accountHex = toHex(parsed.accountId);
  const devHex = toHex(parsed.targetDevice.deviceId);
  const headDigest = toHex(await sha384(coseBytes));
  const capHashHex = toHex(writeCapHashBytes);

  try {
    await env.YINWYR_ACCOUNTS.batch([
      env.YINWYR_ACCOUNTS.prepare(
        `INSERT INTO accounts(account_id, handle, recovery_pub, admin_pub, recovery_generation, sequence, head_digest, deletion_floor, sync_generation, sync_enabled, is_retired, updated_at)
         VALUES(?, ?, ?, ?, 1, 0, ?, 0, 0, 0, 0, ?)`
      ).bind(accountHex, parsed.handle, parsed.recoveryPub, parsed.adminPub, headDigest, nowSec),
      env.YINWYR_ACCOUNTS.prepare(
        `INSERT INTO control_log(account_id, recovery_generation, sequence, digest, cose_bytes, created_at)
         VALUES(?, 1, 0, ?, ?, ?)`
      ).bind(accountHex, headDigest, coseBytes, nowSec),
      env.YINWYR_ACCOUNTS.prepare(
        `INSERT INTO devices(device_id, account_id, service_p256_pub, mls_pub, archive_pub, write_cap_hash, is_revoked, added_at)
         VALUES(?, ?, ?, ?, ?, ?, 0, ?)`
      ).bind(devHex, accountHex, parsed.targetDevice.servicePub, parsed.targetDevice.mlsPub, parsed.targetDevice.archivePub, capHashHex, nowSec),
    ]);
  } catch (err) {
    const msg = err instanceof Error ? err.message : "";
    if (msg.includes("UNIQUE")) {
      throw new ApiError(409, "handle_or_account_taken", "Handle or account ID is already registered.");
    }
    throw err;
  }

  return encodeCbor(new Map<number, Uint8Array>([[1, await sha384(coseBytes)]]));
}

// POST /v1/control - conditional CAS successor on (account_id, head_digest).
export async function handleControlAdvance(
  env: Env,
  session: SessionContext,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const accountIdBytes = fields.get(1);
  const expectedHeadBytes = fields.get(2);
  const coseBytes = fields.get(3);
  const newWriteCapHashBytes = fields.get(5);

  if (
    !(accountIdBytes instanceof Uint8Array) ||
    accountIdBytes.length !== 32 ||
    !(expectedHeadBytes instanceof Uint8Array) ||
    !(coseBytes instanceof Uint8Array) ||
    coseBytes.length > LIMITS.maxControlBytes
  ) {
    throw new ApiError(400, "invalid_control_req", "Malformed control update request.");
  }

  const accountHex = toHex(accountIdBytes);
  if (session.accountId !== accountHex) {
    throw new ApiError(403, "account_mismatch", "Session cannot mutate a different account.");
  }

  const parsed = parseCoseControlStructure(coseBytes);
  if (toHex(parsed.accountId) !== accountHex) {
    throw new ApiError(400, "account_mismatch", "COSE payload account mismatch.");
  }

  const current = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT recovery_generation, sequence, head_digest, deletion_floor, sync_generation, sync_enabled, is_retired FROM accounts WHERE account_id = ?"
  ).bind(accountHex).first<{
    recovery_generation: number;
    sequence: number;
    head_digest: string;
    deletion_floor: number;
    sync_generation: number;
    sync_enabled: number;
    is_retired: number;
  }>();

  if (!current) throw new ApiError(404, "account_not_found", "Account not found.");
  if (current.is_retired !== 0) throw new ApiError(410, "account_retired", "Account is retired.");

  const expectedHex = toHex(expectedHeadBytes);
  if (current.head_digest !== expectedHex) {
    throw new ApiError(409, "head_conflict", "Control head changed; fetch latest log before retrying.");
  }

  if (parsed.operation === 9) {
    // RecoveryReset
    if (parsed.recoveryGeneration <= current.recovery_generation || parsed.sequence !== 0 || !parsed.targetDevice) {
      throw new ApiError(400, "invalid_recovery_reset", "RecoveryReset must advance recovery generation and reset sequence to 0.");
    }
  } else {
    if (parsed.recoveryGeneration !== current.recovery_generation || parsed.sequence !== current.sequence + 1) {
      throw new ApiError(400, "invalid_sequence", "Control sequence must advance by exactly 1.");
    }
  }

  const nextDigestBytes = await sha384(coseBytes);
  const nextDigestHex = toHex(nextDigestBytes);
  const nextAdmin = parsed.operation === 4 && parsed.newAdminPub ? parsed.newAdminPub : parsed.adminPub;
  const nextFloor = Math.max(current.deletion_floor, parsed.deletionFloor ?? 0);
  const nextSyncGen = Math.max(current.sync_generation, parsed.syncGeneration ?? 0);
  const nextSyncEnabled = parsed.operation === 7 || parsed.operation === 8 || parsed.operation === 9
    ? 0
    : (parsed.syncEnabled !== undefined ? (parsed.syncEnabled ? 1 : 0) : current.sync_enabled);
  const nextRetired = parsed.operation === 8 ? 1 : 0;

  const statements: D1PreparedStatement[] = [
    env.YINWYR_ACCOUNTS.prepare(
      `UPDATE accounts
       SET handle = ?, admin_pub = ?, recovery_generation = ?, sequence = ?, head_digest = ?,
           deletion_floor = ?, sync_generation = ?, sync_enabled = ?, is_retired = ?, updated_at = ?
       WHERE account_id = ? AND head_digest = ? AND is_retired = 0`
    ).bind(
      parsed.handle,
      nextAdmin,
      parsed.recoveryGeneration,
      parsed.sequence,
      nextDigestHex,
      nextFloor,
      nextSyncGen,
      nextSyncEnabled,
      nextRetired,
      nowSec,
      accountHex,
      expectedHex
    ),
    env.YINWYR_ACCOUNTS.prepare(
      `INSERT INTO control_log(account_id, recovery_generation, sequence, digest, cose_bytes, created_at)
       VALUES(?, ?, ?, ?, ?, ?)`
    ).bind(accountHex, parsed.recoveryGeneration, parsed.sequence, nextDigestHex, coseBytes, nowSec),
  ];

  if (parsed.operation === 2 && parsed.targetDevice) {
    const capHash = newWriteCapHashBytes instanceof Uint8Array && newWriteCapHashBytes.length === 32
      ? toHex(newWriteCapHashBytes)
      : toHex(await sha256(parsed.targetDevice.deviceId));
    statements.push(
      env.YINWYR_ACCOUNTS.prepare(
        `INSERT INTO devices(device_id, account_id, service_p256_pub, mls_pub, archive_pub, write_cap_hash, is_revoked, added_at)
         VALUES(?, ?, ?, ?, ?, ?, 0, ?)`
      ).bind(
        toHex(parsed.targetDevice.deviceId),
        accountHex,
        parsed.targetDevice.servicePub,
        parsed.targetDevice.mlsPub,
        parsed.targetDevice.archivePub,
        capHash,
        nowSec
      )
    );
  } else if (parsed.operation === 3 && parsed.revokedDeviceId) {
    const revHex = toHex(parsed.revokedDeviceId);
    statements.push(
      env.YINWYR_ACCOUNTS.prepare("UPDATE devices SET is_revoked = 1 WHERE device_id = ? AND account_id = ?").bind(revHex, accountHex),
      env.YINWYR_ACCOUNTS.prepare("DELETE FROM key_packages WHERE device_id = ? AND claimed_at IS NULL").bind(revHex),
      env.YINWYR_ACCOUNTS.prepare("DELETE FROM sessions WHERE device_id = ? AND account_id = ?").bind(revHex, accountHex)
    );
  } else if (parsed.operation === 9 && parsed.targetDevice) {
    const capHash = newWriteCapHashBytes instanceof Uint8Array && newWriteCapHashBytes.length === 32
      ? toHex(newWriteCapHashBytes)
      : toHex(await sha256(parsed.targetDevice.deviceId));
    statements.push(
      env.YINWYR_ACCOUNTS.prepare("UPDATE devices SET is_revoked = 1 WHERE account_id = ?").bind(accountHex),
      env.YINWYR_ACCOUNTS.prepare("DELETE FROM key_packages WHERE account_id = ? AND claimed_at IS NULL").bind(accountHex),
      env.YINWYR_ACCOUNTS.prepare("DELETE FROM sessions WHERE account_id = ?").bind(accountHex),
      env.YINWYR_ACCOUNTS.prepare(
        `INSERT INTO devices(device_id, account_id, service_p256_pub, mls_pub, archive_pub, write_cap_hash, is_revoked, added_at)
         VALUES(?, ?, ?, ?, ?, ?, 0, ?)`
      ).bind(
        toHex(parsed.targetDevice.deviceId),
        accountHex,
        parsed.targetDevice.servicePub,
        parsed.targetDevice.mlsPub,
        parsed.targetDevice.archivePub,
        capHash,
        nowSec
      )
    );
  } else if (parsed.operation === 8) {
    statements.push(
      env.YINWYR_ACCOUNTS.prepare("UPDATE devices SET is_revoked = 1 WHERE account_id = ?").bind(accountHex),
      env.YINWYR_ACCOUNTS.prepare("DELETE FROM key_packages WHERE account_id = ?").bind(accountHex),
      env.YINWYR_ACCOUNTS.prepare("DELETE FROM sessions WHERE account_id = ?").bind(accountHex)
    );
  }

  const results = await env.YINWYR_ACCOUNTS.batch(statements);
  if ((results[0]?.meta?.changes ?? 0) !== 1) {
    throw new ApiError(409, "head_conflict", "Concurrent control update won; fetch latest head.");
  }

  return encodeCbor(new Map<number, Uint8Array>([[1, nextDigestBytes]]));
}

// POST /v1/lookup - exact account ID or normalized handle lookup (no prefix search).
export async function handleLookup(env: Env, body: Uint8Array): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const acctBytes = fields.get(1);
  const handle = fields.get(2);

  let row: { account_id: string; head_digest: string } | null = null;
  if (acctBytes instanceof Uint8Array && acctBytes.length === 32) {
    row = await env.YINWYR_ACCOUNTS.prepare(
      "SELECT account_id, head_digest FROM accounts WHERE account_id = ?"
    ).bind(toHex(acctBytes)).first();
  } else if (typeof handle === "string" && /^[a-z0-9_]{3,32}$/.test(handle)) {
    row = await env.YINWYR_ACCOUNTS.prepare(
      "SELECT account_id, head_digest FROM accounts WHERE handle = ?"
    ).bind(handle).first();
  } else {
    throw new ApiError(400, "invalid_lookup", "Supply exact 32-byte account_id or normalized handle.");
  }

  if (!row) {
    throw new ApiError(404, "not_found", "Account not found.");
  }

  const log = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT cose_bytes FROM control_log WHERE account_id = ? ORDER BY recovery_generation ASC, sequence ASC"
  ).bind(row.account_id).all<{ cose_bytes: ArrayBuffer }>();

  const records: Uint8Array[] = (log.results ?? []).map((r) => new Uint8Array(r.cose_bytes));
  return encodeCbor(new Map<number, CborValue>([[1, records]]));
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

  const existing = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT COUNT(*) as cnt FROM key_packages WHERE device_id = ? AND claimed_at IS NULL AND expires_at > ?"
  ).bind(session.deviceId, nowSec).first<{ cnt: number }>();

  if ((existing?.cnt ?? 0) + items.length > LIMITS.maxPackagesPerDevice) {
    throw new ApiError(409, "package_quota", "Outstanding KeyPackage limit reached for device.");
  }

  const stmts: D1PreparedStatement[] = [];
  for (const entry of items) {
    if (!(entry instanceof Map)) throw new ApiError(400, "invalid_package_item", "Malformed KeyPackage entry.");
    const refBytes = entry.get(1);
    const pkgBytes = entry.get(2);
    const expiresAt = entry.get(3);
    if (!(refBytes instanceof Uint8Array) || refBytes.length < 32 || !(pkgBytes instanceof Uint8Array) || typeof expiresAt !== "number") {
      throw new ApiError(400, "invalid_package_item", "Missing KeyPackage fields.");
    }
    stmts.push(
      env.YINWYR_ACCOUNTS.prepare(
        "INSERT OR IGNORE INTO key_packages(package_ref, device_id, account_id, package_bytes, expires_at) VALUES(?, ?, ?, ?, ?)"
      ).bind(toHex(refBytes), session.deviceId, session.accountId, pkgBytes, expiresAt)
    );
  }

  await env.YINWYR_ACCOUNTS.batch(stmts);
  return encodeCbor(new Map<number, number>([[1, stmts.length]]));
}

// POST /v1/packages/claim - atomic single-use conditional KeyPackage claim with idempotency.
export async function handlePackageClaim(
  env: Env,
  _session: SessionContext,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const targetDeviceBytes = fields.get(1);
  const requestIdBytes = fields.get(2);
  if (!(targetDeviceBytes instanceof Uint8Array) || targetDeviceBytes.length !== 16 || !(requestIdBytes instanceof Uint8Array)) {
    throw new ApiError(400, "invalid_claim", "Missing target_device_id or request_id.");
  }

  const targetDevHex = toHex(targetDeviceBytes);
  const reqHex = toHex(requestIdBytes);

  // Idempotent retry check for same claim request.
  const prior = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT package_ref, package_bytes FROM key_packages WHERE device_id = ? AND claimed_by_request = ?"
  ).bind(targetDevHex, reqHex).first<{ package_ref: string; package_bytes: ArrayBuffer }>();

  if (prior) {
    return encodeCbor(new Map<number, CborValue>([[1, new Uint8Array(prior.package_bytes)]]));
  }

  const candidate = await env.YINWYR_ACCOUNTS.prepare(
    "SELECT package_ref, package_bytes FROM key_packages WHERE device_id = ? AND claimed_at IS NULL AND expires_at > ? ORDER BY expires_at ASC LIMIT 1"
  ).bind(targetDevHex, nowSec).first<{ package_ref: string; package_bytes: ArrayBuffer }>();

  if (!candidate) {
    throw new ApiError(404, "no_packages", "No unspent KeyPackages available for device.");
  }

  const claimRes = await env.YINWYR_ACCOUNTS.prepare(
    "UPDATE key_packages SET claimed_by_request = ?, claimed_at = ? WHERE package_ref = ? AND claimed_at IS NULL"
  ).bind(reqHex, nowSec, candidate.package_ref).run();

  if ((claimRes.meta?.changes ?? 0) !== 1) {
    throw new ApiError(409, "claim_race", "KeyPackage claimed concurrently; retry.");
  }

  return encodeCbor(new Map<number, CborValue>([[1, new Uint8Array(candidate.package_bytes)]]));
}

// POST /v1/groups/advance - single ordering winner per (group_id, parent_commitment).
export async function handleGroupAdvance(
  env: Env,
  _session: SessionContext,
  body: Uint8Array,
  nowSec: number
): Promise<Uint8Array> {
  const fields = decodeCborIntMap(body);
  const groupId = fields.get(1);
  const parentCommitment = fields.get(2);
  const transitionDigest = fields.get(3);
  const epoch = fields.get(4);
  const payload = fields.get(5);

  if (
    !(groupId instanceof Uint8Array) ||
    !(parentCommitment instanceof Uint8Array) ||
    !(transitionDigest instanceof Uint8Array) ||
    typeof epoch !== "number" ||
    !(payload instanceof Uint8Array)
  ) {
    throw new ApiError(400, "invalid_group_advance", "Missing group commit ordering fields.");
  }

  const gidHex = toHex(groupId);
  const parentHex = toHex(parentCommitment);
  const transHex = toHex(transitionDigest);

  const res = await env.YINWYR_ACCOUNTS.prepare(
    "INSERT OR IGNORE INTO group_commits(group_id, parent_commitment, transition_digest, epoch, payload, created_at) VALUES(?, ?, ?, ?, ?, ?)"
  ).bind(gidHex, parentHex, transHex, epoch, payload, nowSec).run();

  if ((res.meta?.changes ?? 0) !== 1) {
    const winner = await env.YINWYR_ACCOUNTS.prepare(
      "SELECT transition_digest, payload FROM group_commits WHERE group_id = ? AND parent_commitment = ?"
    ).bind(gidHex, parentHex).first<{ transition_digest: string; payload: ArrayBuffer }>();

    if (winner && winner.transition_digest === transHex) {
      return encodeCbor(new Map<number, number>([[1, 1]])); // Idempotent echo
    }
    throw new ApiError(409, "commit_conflict", "Another commit already advanced this parent commitment.");
  }

  return encodeCbor(new Map<number, number>([[1, 1]]));
}
