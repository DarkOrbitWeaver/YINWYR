using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Storage;

internal sealed record OwnerGrantEnvelope(byte[] Target,byte[] GroupId,ulong Epoch,byte[] CapabilityId,ulong Generation,
    byte[] DeliveryId,byte[] Ciphertext,byte[] Digest,long Expires,bool Accepted)
{
    internal bool IsCurrent(MlsGroupSession session,SiblingMailboxGrant grant,long now)=>
        GroupId.AsSpan().SequenceEqual(session.GroupContext.GroupId)&&Epoch==session.GroupContext.Epoch&&
        CapabilityId.AsSpan().SequenceEqual(grant.Id)&&Generation==grant.Generation&&Expires>now;
}

public sealed partial class EncryptedVault
{
    internal OwnerGrantEnvelope? LoadOwnerGrantEnvelope(byte[] target)=>RunRead(conn=>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT group_id,epoch,capability_id,capability_generation,delivery_id,ciphertext,digest,expires_at,accepted
            FROM owner_grant_outbox WHERE target_device_id=$target;
            """;
        cmd.Parameters.AddWithValue("$target",target);
        using var r=cmd.ExecuteReader();
        return r.Read()?new OwnerGrantEnvelope(target,(byte[])r[0],checked((ulong)r.GetInt64(1)),(byte[])r[2],
            checked((ulong)r.GetInt64(3)),(byte[])r[4],(byte[])r[5],(byte[])r[6],r.GetInt64(7),r.GetInt64(8)==1):null;
    });

    private static void CheckOwnerGrantEpoch(SqliteConnection conn,SqliteTransaction tx,ControlChainState chain,
        byte[] local,byte[] sibling,MlsGroupSession session)
    {
        CheckSiblingAuthority(conn,tx,chain,local,sibling);
        if(!OwnerGroupAdmission.MatchesRoster(session,chain,local))
            throw new CryptographicException("Owner group roster changed.");
        using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT EXISTS(SELECT 1 FROM mls_groups WHERE group_id_hex=$gid AND epoch=$epoch)
                AND NOT EXISTS(SELECT 1 FROM pending_group_advances WHERE group_id_hex=$gid);
            """;
        cmd.Parameters.AddWithValue("$gid",Convert.ToHexString(session.GroupContext.GroupId));
        cmd.Parameters.AddWithValue("$epoch",checked((long)session.GroupContext.Epoch));
        if(Convert.ToInt64(cmd.ExecuteScalar())!=1)throw new CryptographicException("Owner group epoch changed.");
    }

    internal void StageOwnerGrantEnvelope(ControlChainState chain,FreshnessDecision proof,byte[] local,
        OwnerGrantEnvelope envelope,MlsGroupSession updated,long now)
    {
        if(!proof.IsCurrentFor(chain,now)||envelope.Accepted||envelope.Epoch!=updated.GroupContext.Epoch||
            !envelope.GroupId.AsSpan().SequenceEqual(updated.GroupContext.GroupId)||envelope.Expires<=now||
            envelope.DeliveryId.Length!=16||envelope.Digest.Length!=48||
            !SHA384.HashData(envelope.Ciphertext).AsSpan().SequenceEqual(envelope.Digest))
            throw new CryptographicException("Invalid owner grant envelope.");
        byte[] snapshot=updated.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn,tx)=>
            {
                CheckOwnerGrantEpoch(conn,tx,chain,local,envelope.Target,updated);
                using var check=conn.CreateCommand();check.Transaction=tx;
                check.CommandText="""
                    SELECT EXISTS(SELECT 1 FROM issued_sibling_capabilities WHERE source_device_id=$target
                    AND recovery_generation=$recovery AND capability_id=$id AND generation=$gen AND is_confirmed=1);
                    """;
                check.Parameters.AddWithValue("$target",envelope.Target);
                check.Parameters.AddWithValue("$recovery",checked((long)chain.RecoveryGeneration));
                check.Parameters.AddWithValue("$id",envelope.CapabilityId);
                check.Parameters.AddWithValue("$gen",checked((long)envelope.Generation));
                if(Convert.ToInt64(check.ExecuteScalar())!=1)throw new CryptographicException("Issued grant changed.");
                using var cmd=conn.CreateCommand();cmd.Transaction=tx;
                cmd.CommandText="""
                    INSERT INTO owner_grant_outbox VALUES($target,$gid,$epoch,$id,$gen,$delivery,$ct,$digest,$expires,0)
                    ON CONFLICT(target_device_id) DO UPDATE SET group_id=excluded.group_id,epoch=excluded.epoch,
                      capability_id=excluded.capability_id,capability_generation=excluded.capability_generation,
                      delivery_id=excluded.delivery_id,ciphertext=excluded.ciphertext,digest=excluded.digest,
                      expires_at=excluded.expires_at,accepted=0;
                    """;
                cmd.Parameters.AddWithValue("$target",envelope.Target);cmd.Parameters.AddWithValue("$gid",envelope.GroupId);
                cmd.Parameters.AddWithValue("$epoch",checked((long)envelope.Epoch));
                cmd.Parameters.AddWithValue("$id",envelope.CapabilityId);cmd.Parameters.AddWithValue("$gen",checked((long)envelope.Generation));
                cmd.Parameters.AddWithValue("$delivery",envelope.DeliveryId);cmd.Parameters.AddWithValue("$ct",envelope.Ciphertext);
                cmd.Parameters.AddWithValue("$digest",envelope.Digest);cmd.Parameters.AddWithValue("$expires",envelope.Expires);
                cmd.ExecuteNonQuery();
                PersistMlsSessionInTx(conn,tx,updated,snapshot,null,1,now,proof.WitnessTimestamp,null,requireNoPendingAdvance:true);
            });
        }
        finally{CryptographicOperations.ZeroMemory(snapshot);}
    }

    internal void ConfirmOwnerGrantEnvelope(OwnerGrantEnvelope envelope)=>RunWriteTransaction((conn,tx)=>
    {
        using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            UPDATE owner_grant_outbox SET accepted=1 WHERE target_device_id=$target AND delivery_id=$delivery AND digest=$digest;
            """;
        cmd.Parameters.AddWithValue("$target",envelope.Target);
        cmd.Parameters.AddWithValue("$delivery",envelope.DeliveryId);cmd.Parameters.AddWithValue("$digest",envelope.Digest);
        if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Owner grant envelope changed.");
    });

    internal void CommitOwnerGrant(ControlChainState chain,FreshnessDecision proof,byte[] local,RelayEnvelope envelope,
        SiblingMailboxGrant grant,MlsGroupSession updated,long now,MlsReceiveMetadata? metadata=null,MlsSessionToken? token=null)
    {
        if(!proof.IsCurrentFor(chain,now)||!grant.Source.AsSpan().SequenceEqual(local))
            throw new CryptographicException("Current owner grant authority required.");
        string gid=Convert.ToHexString(updated.GroupContext.GroupId),delivery=Convert.ToHexString(envelope.DeliveryId);
        byte[] snapshot=updated.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn,tx)=>
            {
                CheckOwnerGrantEpoch(conn,tx,chain,local,grant.Issuer,updated);
                if(CheckDedupInTx(conn,tx,delivery,gid,envelope.Digest)!=DeliveryDedupStatus.New)return;
                bool applied=ApplySiblingGrantInTx(conn,tx,chain,local,grant,now);
                TryInsertDedupInternal(conn,tx,delivery,gid,envelope.Digest,envelope.Sequence,
                    applied?"owner_grant":"stale_owner_grant",now);
                PersistMlsSessionInTx(conn,tx,updated,snapshot,null,0,now,proof.WitnessTimestamp,token,requireNoPendingAdvance:true);
                if(metadata is { } meta)ApplyReceiveMetadataGapsInTx(conn,tx,gid,meta,now);
            });
        }
        finally{CryptographicOperations.ZeroMemory(snapshot);}
    }

    internal sealed record OwnerSyncOutboxRow(
        string EventId, byte[] TargetDeviceId, ApplicationEventKind Kind, string BodyText,
        string? TargetEventId, long LogicalSequence, long CreatedAt,
        byte[]? DeliveryId, byte[]? SealedBytes, byte[]? PayloadDigest, long? ExpiresAt, byte[]? BinaryPayload);

    internal bool HasPendingOwnerSync() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM owner_sync_outbox o JOIN devices d ON d.device_id=o.target_device_id
                          WHERE o.accepted=0 AND d.pending_removal=0);
            """;
        return Convert.ToInt64(cmd.ExecuteScalar()) != 0;
    });

    internal List<OwnerSyncOutboxRow> LoadPendingOwnerSyncRows(long now) => RunRead(conn =>
    {
        var list = new List<OwnerSyncOutboxRow>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT o.event_id,o.target_device_id,o.kind,o.body_text,o.target_event_id,o.logical_sequence,o.created_at,
                   o.delivery_id,o.sealed_bytes,o.payload_digest,o.expires_at,o.binary_payload
            FROM owner_sync_outbox o JOIN devices d ON d.device_id=o.target_device_id
            WHERE o.accepted=0 AND d.pending_removal=0 AND o.next_retry_at<=$now
            ORDER BY o.created_at, o.logical_sequence, o.event_id, o.target_device_id
            LIMIT 64;
            """;
        cmd.Parameters.AddWithValue("$now", now);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new OwnerSyncOutboxRow(
                r.GetString(0), (byte[])r[1], (ApplicationEventKind)r.GetInt32(2), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.GetInt64(5), r.GetInt64(6),
                r.IsDBNull(7) ? null : (byte[])r[7], r.IsDBNull(8) ? null : (byte[])r[8],
                r.IsDBNull(9) ? null : (byte[])r[9], r.IsDBNull(10) ? null : r.GetInt64(10),
                r.IsDBNull(11) ? null : (byte[])r[11]));
        }
        return list;
    });

    internal void DeferOwnerSyncRow(OwnerSyncOutboxRow row, long retryAt) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE owner_sync_outbox SET next_retry_at=$retry
            WHERE event_id=$event AND target_device_id=$target AND accepted=0;
            """;
        cmd.Parameters.AddWithValue("$retry", retryAt);
        cmd.Parameters.AddWithValue("$event", row.EventId);
        cmd.Parameters.AddWithValue("$target", row.TargetDeviceId);
        cmd.ExecuteNonQuery();
    });

    internal void StageOwnerSyncEnvelope(ControlChainState chain, FreshnessDecision proof, byte[] local,
        OwnerSyncOutboxRow row, byte[] deliveryId, byte[] sealedBytes, byte[] digest, long expiresAt,
        MlsGroupSession updated, long now)
    {
        if (!proof.IsCurrentFor(chain, now) || deliveryId.Length != 16 || digest.Length != 48 ||
            expiresAt <= now || !SHA384.HashData(sealedBytes).AsSpan().SequenceEqual(digest))
            throw new CryptographicException("Invalid saved sync envelope.");
        byte[] snapshot = updated.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn, tx) =>
            {
                CheckOwnerGrantEpoch(conn, tx, chain, local, row.TargetDeviceId, updated);
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE owner_sync_outbox
                    SET delivery_id=$delivery, sealed_bytes=$ct, payload_digest=$digest, expires_at=$exp
                    WHERE event_id=$eid AND target_device_id=$target AND accepted=0;
                    """;
                cmd.Parameters.AddWithValue("$delivery", deliveryId);
                cmd.Parameters.AddWithValue("$ct", sealedBytes);
                cmd.Parameters.AddWithValue("$digest", digest);
                cmd.Parameters.AddWithValue("$exp", expiresAt);
                cmd.Parameters.AddWithValue("$eid", row.EventId);
                cmd.Parameters.AddWithValue("$target", row.TargetDeviceId);
                if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Saved sync row changed.");
                PersistMlsSessionInTx(conn, tx, updated, snapshot, null, 1, now, proof.WitnessTimestamp, null, requireNoPendingAdvance: true);
            });
        }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
    }

    internal void ConfirmOwnerSyncEnvelope(string eventId, byte[] targetDeviceId, byte[] deliveryId, byte[] digest,
        IReadOnlyCollection<byte[]> activeOtherDevices) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE owner_sync_outbox SET accepted=1, sealed_bytes=NULL, body_text='', binary_payload=NULL
            WHERE event_id=$eid AND target_device_id=$target AND delivery_id=$delivery AND payload_digest=$digest;
            """;
        cmd.Parameters.AddWithValue("$eid", eventId);
        cmd.Parameters.AddWithValue("$target", targetDeviceId);
        cmd.Parameters.AddWithValue("$delivery", deliveryId);
        cmd.Parameters.AddWithValue("$digest", digest);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Owner sync envelope changed.");
        cmd.CommandText = """
            DELETE FROM owner_sync_outbox WHERE event_id=$eid AND target_device_id=$target AND accepted=1
                AND kind IN ($preference,$read);
            """;
        cmd.Parameters.AddWithValue("$preference", (int)ApplicationEventKind.ConversationPreference);
        cmd.Parameters.AddWithValue("$read", (int)ApplicationEventKind.ConversationRead);
        if (cmd.ExecuteNonQuery() != 0) return;

        if (activeOtherDevices.Count == 0) return;
        using var remaining = conn.CreateCommand();
        remaining.Transaction = tx;
        remaining.CommandText = "SELECT target_device_id FROM owner_sync_outbox WHERE event_id=$eid AND accepted=0;";
        remaining.Parameters.AddWithValue("$eid", eventId);
        bool stillPending = false;
        using (var r = remaining.ExecuteReader())
        {
            while (r.Read())
            {
                byte[] pending = (byte[])r[0];
                if (activeOtherDevices.Any(d => d.AsSpan().SequenceEqual(pending)))
                {
                    stillPending = true;
                    break;
                }
            }
        }
        if (stillPending) return;
        using var promote = conn.CreateCommand();
        promote.Transaction = tx;
        promote.CommandText = """
            UPDATE events SET delivery_state=$synced
            WHERE event_id=$eid AND delivery_state IN ($queued, $sending, $saved);
            """;
        promote.Parameters.AddWithValue("$synced", (int)MessageDeliveryState.Synced);
        promote.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
        promote.Parameters.AddWithValue("$sending", (int)MessageDeliveryState.Sending);
        promote.Parameters.AddWithValue("$saved", (int)MessageDeliveryState.Saved);
        promote.Parameters.AddWithValue("$eid", eventId);
        promote.ExecuteNonQuery();
    });

    internal void CommitOwnerSyncEvent(ControlChainState chain, FreshnessDecision proof, byte[] local,
        byte[] senderDevice, RelayEnvelope envelope, AuthenticatedAppEvent savedEvent,
        MlsGroupSession updated, long now, MlsReceiveMetadata? metadata = null, MlsSessionToken? token = null)
    {
        if (!proof.IsCurrentFor(chain, now))
            throw new CryptographicException("Current owner authority required.");
        string gid = Convert.ToHexString(updated.GroupContext.GroupId);
        string delivery = Convert.ToHexString(envelope.DeliveryId);
        byte[] snapshot = updated.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn, tx) =>
            {
                CheckOwnerGrantEpoch(conn, tx, chain, local, senderDevice, updated);
                if (CheckDedupInTx(conn, tx, delivery, gid, envelope.Digest) != DeliveryDedupStatus.New) return;
                if (savedEvent.Kind is ApplicationEventKind.ConversationPreference or ApplicationEventKind.ConversationRead)
                {
                    ValidateConversationSync(savedEvent);
                    string target = savedEvent.TargetEventId!;
                    byte[] contents = savedEvent.BinaryPayload!;
                    if (savedEvent.Kind == ApplicationEventKind.ConversationPreference)
                        ApplyConversationPreference(conn, tx, savedEvent, target, contents[0], contents[1]);
                    else
                        ApplyConversationRead(conn, tx, target, contents, now);
                }
                else if (savedEvent.Kind is ApplicationEventKind.TextMessage or ApplicationEventKind.FileAttachment)
                {
                    var savedChat = EnsureSavedConversationInTx(conn, tx)
                        ?? throw new InvalidOperationException("Saved messages unavailable.");
                    var manifest = savedEvent.BinaryPayload;
                    string type = manifest is null ? "text" : "attachment";
                    string body = savedEvent.BodyText;
                    if (manifest is not null)
                    {
                        var info = AttachmentManifest.Describe(manifest, savedChat.GroupId).Info;
                        body = info.Kind == AttachmentKind.Text ? "Text file" : info.Name;
                    }
                    var stored = new StoredChatEvent(savedEvent.EventId, savedChat.ChatId, chain.AccountId,
                        senderDevice, savedEvent.LogicalSequence, type, body,
                        savedEvent.TargetEventId, MessageDeliveryState.Synced, savedEvent.CreatedAtUnixSeconds,
                        null, false, false);
                    if (InsertEventInternal(conn, tx, stored))
                    {
                        if (manifest is not null)
                        {
                            using var visible = conn.CreateCommand();
                            visible.Transaction = tx;
                            visible.CommandText = "SELECT 1 FROM events WHERE event_id=$id AND is_withdrawn=0 AND is_deleted_local=0;";
                            visible.Parameters.AddWithValue("$id", savedEvent.EventId);
                            if (visible.ExecuteScalar() is not null)
                                InsertMessageAttachmentInTx(conn, tx, savedEvent.EventId, savedChat.GroupId, manifest);
                        }
                        TouchConversationInternal(conn, tx, savedChat.ChatId, savedEvent.CreatedAtUnixSeconds);
                    }
                }
                else if (savedEvent.Kind is ApplicationEventKind.EditMessage or ApplicationEventKind.WithdrawMessage &&
                    savedEvent.TargetEventId is { Length: > 0 } targetId)
                {
                    var savedChat = EnsureSavedConversationInTx(conn, tx)
                        ?? throw new InvalidOperationException("Saved messages unavailable.");
                    if (ApplyMessageControlInTx(conn, tx, savedChat.ChatId, targetId, chain.AccountId,
                        savedEvent.Kind, savedEvent.BodyText, savedEvent.LogicalSequence,
                        savedEvent.EventId, savedEvent.CreatedAtUnixSeconds, deferMissing: true))
                        TouchConversationInternal(conn, tx, savedChat.ChatId, savedEvent.CreatedAtUnixSeconds);
                }
                TryInsertDedupInternal(conn, tx, delivery, gid, envelope.Digest, envelope.Sequence, "owner_saved", now);
                PersistMlsSessionInTx(conn, tx, updated, snapshot, null, 0, now, proof.WitnessTimestamp, token, requireNoPendingAdvance: true);
                if (metadata is { } meta) ApplyReceiveMetadataGapsInTx(conn, tx, gid, meta, now);
            });
        }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
    }
}
