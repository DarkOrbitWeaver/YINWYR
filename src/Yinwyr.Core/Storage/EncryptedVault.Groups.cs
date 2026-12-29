using Yinwyr.Core.Messaging;
using System.Security.Cryptography;

namespace Yinwyr.Core.Storage;

public sealed record StoredGroupMeta(
    string ChatId,
    string Title,
    byte[] CreatedByAccountId,
    long Revision,
    long CreatedAtUnixSeconds,
    long UpdatedAtUnixSeconds);

public sealed record StoredGroupMember(
    byte[] AccountId,
    string DisplayName,
    string Handle,
    bool IsAdmin,
    long JoinedAtUnixSeconds);

public sealed partial class EncryptedVault
{
    public const int MaxGroupTitleLength = 64;
    public const int MaxGroupMembers = 256;
    private const long MaxGroupRevisionStep = 1024;

    public string CreateLocalGroup(
        string title,
        IReadOnlyList<byte[]> memberAccountIds,
        long nowUnixSeconds,
        byte[]? explicitGroupId = null,
        bool notifyMembers = false)
    {
        string normalizedTitle = NormalizeGroupTitle(title);
        byte[] groupId = explicitGroupId is { Length: 32 } ? explicitGroupId.ToArray() : RandomNumberGenerator.GetBytes(32);
        string chatId = Convert.ToHexString(groupId);

        RunWriteTransaction((conn, tx) =>
        {
            byte[] ownAccountId;
            string ownDisplay;
            string ownHandle;
            using (var meta = conn.CreateCommand())
            {
                meta.Transaction = tx;
                meta.CommandText = "SELECT account_id, display_name, handle FROM account_meta WHERE id = 1;";
                using var r = meta.ExecuteReader();
                if (!r.Read()) throw new InvalidOperationException("Account not initialized.");
                ownAccountId = r.GetFieldValue<byte[]>(0);
                ownDisplay = r.GetString(1);
                ownHandle = r.GetString(2);
            }

            using (var conv = conn.CreateCommand())
            {
                conv.Transaction = tx;
                conv.CommandText = """
                    INSERT INTO conversations(chat_id, peer_account_id, group_id_hex, is_pinned, is_muted, is_archived, last_activity, conversation_kind, is_hidden_local)
                    VALUES($chat, $peer, $gid, 0, 0, 0, $now, $kind, 0)
                    ON CONFLICT(chat_id) DO UPDATE SET last_activity = excluded.last_activity, is_hidden_local = 0;
                    """;
                conv.Parameters.AddWithValue("$chat", chatId);
                conv.Parameters.AddWithValue("$peer", ownAccountId);
                conv.Parameters.AddWithValue("$gid", chatId);
                conv.Parameters.AddWithValue("$now", nowUnixSeconds);
                conv.Parameters.AddWithValue("$kind", (int)ConversationKind.Group);
                conv.ExecuteNonQuery();
            }

            using (var gm = conn.CreateCommand())
            {
                gm.Transaction = tx;
                gm.CommandText = """
                    INSERT INTO group_meta(chat_id, title, created_by, revision, created_at, updated_at)
                    VALUES($chat, $title, $by, 1, $now, $now)
                    ON CONFLICT(chat_id) DO NOTHING;
                    """;
                gm.Parameters.AddWithValue("$chat", chatId);
                gm.Parameters.AddWithValue("$title", normalizedTitle);
                gm.Parameters.AddWithValue("$by", ownAccountId);
                gm.Parameters.AddWithValue("$now", nowUnixSeconds);
                gm.ExecuteNonQuery();
            }

            InsertGroupMemberInTx(conn, tx, chatId, ownAccountId, ownDisplay, ownHandle, isAdmin: true, nowUnixSeconds);

            var seen = new HashSet<string>(StringComparer.Ordinal) { Convert.ToHexString(ownAccountId) };
            foreach (byte[] memberId in memberAccountIds)
            {
                if (memberId.Length != 32 || seen.Count >= MaxGroupMembers) continue;
                string key = Convert.ToHexString(memberId);
                if (!seen.Add(key)) continue;

                string memberDisplay = "Member";
                string memberHandle = key[..8].ToLowerInvariant();
                using (var c = conn.CreateCommand())
                {
                    c.Transaction = tx;
                    c.CommandText = "SELECT display_name, handle FROM contacts WHERE account_id = $aid;";
                    c.Parameters.AddWithValue("$aid", memberId);
                    using var r = c.ExecuteReader();
                    if (r.Read())
                    {
                        memberDisplay = r.GetString(0);
                        memberHandle = r.GetString(1);
                    }
                }
                InsertGroupMemberInTx(conn, tx, chatId, memberId, memberDisplay, memberHandle, isAdmin: false, nowUnixSeconds);
            }
            if (notifyMembers) StageGroupMetaInTx(conn, tx, chatId, null, nowUnixSeconds);
        });
        return chatId;
    }

    public bool RenameLocalGroup(string chatId, string newTitle, long nowUnixSeconds)
    {
        string normalizedTitle = NormalizeGroupTitle(newTitle);
        return RunWriteTransaction((conn, tx) =>
        {
            if (!IsLocalGroupAdmin(conn, tx, chatId)) return false;
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE group_meta SET title = $title, revision = revision + 1, updated_at = $now
                WHERE chat_id = $chat;
                """;
            cmd.Parameters.AddWithValue("$title", normalizedTitle);
            cmd.Parameters.AddWithValue("$now", nowUnixSeconds);
            cmd.Parameters.AddWithValue("$chat", chatId);
            if (cmd.ExecuteNonQuery() != 1) return false;
            StageGroupMetaInTx(conn, tx, chatId, null, nowUnixSeconds);
            return true;
        });
    }

    public int AddLocalGroupMembers(string chatId, IReadOnlyList<byte[]> memberAccountIds, long nowUnixSeconds)
    {
        return RunWriteTransaction((conn, tx) =>
        {
            if (!IsLocalGroupAdmin(conn, tx, chatId)) return 0;
            int added = 0;
            foreach (byte[] memberId in memberAccountIds)
            {
                if (memberId.Length != 32) continue;
                string memberDisplay = "Member";
                string memberHandle = Convert.ToHexString(memberId)[..8].ToLowerInvariant();
                using (var c = conn.CreateCommand())
                {
                    c.Transaction = tx;
                    c.CommandText = "SELECT display_name, handle FROM contacts WHERE account_id = $aid;";
                    c.Parameters.AddWithValue("$aid", memberId);
                    using var r = c.ExecuteReader();
                    if (r.Read())
                    {
                        memberDisplay = r.GetString(0);
                        memberHandle = r.GetString(1);
                    }
                }
                added += InsertGroupMemberInTx(conn, tx, chatId, memberId, memberDisplay, memberHandle, isAdmin: false, nowUnixSeconds);
            }
            if (added > 0)
            {
                using var bump = conn.CreateCommand();
                bump.Transaction = tx;
                bump.CommandText = "UPDATE group_meta SET revision = revision + 1, updated_at = $now WHERE chat_id = $chat;";
                bump.Parameters.AddWithValue("$now", nowUnixSeconds);
                bump.Parameters.AddWithValue("$chat", chatId);
                bump.ExecuteNonQuery();
                StageGroupMetaInTx(conn, tx, chatId, null, nowUnixSeconds);
            }
            return added;
        });
    }

    public bool RemoveLocalGroupMember(string chatId, byte[] memberAccountId, long nowUnixSeconds)
    {
        if (memberAccountId.Length != 32) return false;
        return RunWriteTransaction((conn, tx) =>
        {
            if (!IsLocalGroupAdmin(conn, tx, chatId)) return false;
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM group_members WHERE chat_id = $chat AND account_id = $aid
                  AND account_id <> (SELECT account_id FROM account_meta WHERE id = 1);
                """;
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$aid", memberAccountId);
            int removed = cmd.ExecuteNonQuery();
            if (removed == 1)
            {
                using var purge = conn.CreateCommand();
                purge.Transaction = tx;
                purge.CommandText = """
                    UPDATE events SET delivery_state = $uncertain WHERE chat_id = $chat AND delivery_state = $queued
                        AND EXISTS (SELECT 1 FROM pending_group_sends WHERE chat_id = $chat AND target_account_id = $aid AND event_kind = $kind);
                    DELETE FROM pending_group_sends WHERE chat_id = $chat AND target_account_id = $aid AND event_kind = $kind;
                    """;
                purge.Parameters.AddWithValue("$chat", chatId);
                purge.Parameters.AddWithValue("$aid", memberAccountId);
                purge.Parameters.AddWithValue("$kind", (int)ApplicationEventKind.GroupMessage);
                purge.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
                purge.Parameters.AddWithValue("$uncertain", (int)MessageDeliveryState.Uncertain);
                purge.ExecuteNonQuery();

                using var bump = conn.CreateCommand();
                bump.Transaction = tx;
                bump.CommandText = "UPDATE group_meta SET revision = revision + 1, updated_at = $now WHERE chat_id = $chat;";
                bump.Parameters.AddWithValue("$now", nowUnixSeconds);
                bump.Parameters.AddWithValue("$chat", chatId);
                bump.ExecuteNonQuery();
                StageGroupMetaInTx(conn, tx, chatId, memberAccountId, nowUnixSeconds);
            }
            return removed == 1;
        });
    }

    private static bool IsLocalGroupAdmin(Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction tx, string chatId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM group_members m
            JOIN account_meta a ON a.id = 1 AND m.account_id = a.account_id
            JOIN conversations c ON c.chat_id = m.chat_id AND c.conversation_kind = 2 AND c.is_hidden_local = 0
            WHERE m.chat_id = $chat AND m.role = 1;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        return cmd.ExecuteScalar() is not null;
    }

    // Save the roster notice in the same transaction as the change, including changes made offline.
    private static void StageGroupMetaInTx(Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction tx, string chatId, byte[]? removed, long nowUnixSeconds)
    {
        using var roster = conn.CreateCommand();
        roster.Transaction = tx;
        roster.Parameters.AddWithValue("$chat", chatId);
        roster.CommandText = """
            SELECT g.title, g.revision, m.account_id, m.role, m.account_id = a.account_id
            FROM group_meta g JOIN group_members m ON m.chat_id = g.chat_id JOIN account_meta a ON a.id = 1
            WHERE g.chat_id = $chat ORDER BY m.account_id;
            """;
        string title = "";
        long revision = 0;
        bool ownAdmin = false;
        List<byte[]> members = [], admins = [], targets = [];
        using (var rows = roster.ExecuteReader())
        {
            while (rows.Read())
            {
                title = rows.GetString(0);
                revision = rows.GetInt64(1);
                byte[] member = rows.GetFieldValue<byte[]>(2);
                bool admin = rows.GetInt64(3) != 0, own = rows.GetInt64(4) != 0;
                members.Add(member);
                if (admin) admins.Add(member);
                if (own) ownAdmin = admin;
                else targets.Add(member);
            }
        }
        if (!ownAdmin) return;
        if (removed is not null) targets.Add(removed);
        byte[] payload = new GroupMetaPayload(title, revision, members, admins, nowUnixSeconds, Convert.FromHexString(chatId)).Encode();
        foreach (byte[] target in targets)
        {
            using var replace = conn.CreateCommand();
            replace.Transaction = tx;
            replace.CommandText = "DELETE FROM pending_group_sends WHERE chat_id = $chat AND target_account_id = $target AND event_kind = $kind;";
            replace.Parameters.AddWithValue("$chat", chatId);
            replace.Parameters.AddWithValue("$target", target);
            replace.Parameters.AddWithValue("$kind", (int)ApplicationEventKind.GroupMeta);
            replace.ExecuteNonQuery();
            InsertPendingGroupSendInTx(conn, tx, chatId, target, (int)ApplicationEventKind.GroupMeta, payload, nowUnixSeconds, nowUnixSeconds);
        }
    }

    public bool LeaveLocalGroup(string chatId, long nowUnixSeconds) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$now", nowUnixSeconds);
        cmd.CommandText = "SELECT 1 FROM conversations WHERE chat_id = $chat AND conversation_kind = 2 AND is_hidden_local = 0;";
        if (cmd.ExecuteScalar() is null) return false;
        using var roster = conn.CreateCommand();
        roster.Transaction = tx;
        roster.Parameters.AddWithValue("$chat", chatId);
        roster.CommandText = """
            SELECT g.title, g.revision, m.account_id, m.role
            FROM group_meta g JOIN group_members m ON m.chat_id = g.chat_id
            JOIN account_meta a ON a.id = 1 AND m.account_id <> a.account_id
            WHERE g.chat_id = $chat ORDER BY m.account_id;
            """;
        var members = new List<byte[]>();
        var admins = new List<byte[]>();
        string? title = null;
        long revision = 0;
        using (var rows = roster.ExecuteReader())
        {
            while (rows.Read())
            {
                title ??= rows.GetString(0);
                revision = rows.GetInt64(1);
                byte[] member = rows.GetFieldValue<byte[]>(2);
                members.Add(member);
                if (rows.GetInt64(3) != 0) admins.Add(member);
            }
        }

        cmd.CommandText = "SELECT role FROM group_members WHERE chat_id=$chat AND account_id=(SELECT account_id FROM account_meta WHERE id=1);";
        bool ownAdmin = cmd.ExecuteScalar() is long role && role != 0;
        if (ownAdmin && members.Count > 0 && admins.Count == 0)
            admins.Add(members[0]);

        cmd.CommandText = """
            DELETE FROM pending_group_sends WHERE chat_id = $chat;
            DELETE FROM group_leave_tombstones WHERE chat_id = $chat;
            DELETE FROM chat_wallpaper_overrides WHERE chat_id = $chat;
            DELETE FROM group_members WHERE chat_id = $chat;
            DELETE FROM group_meta WHERE chat_id = $chat;
            DELETE FROM drafts WHERE chat_id = $chat;
            UPDATE conversations SET is_hidden_local = 1, is_pinned = 0, last_activity = $now WHERE chat_id = $chat;
            """;
        cmd.ExecuteNonQuery();
        if (title is not null && admins.Count > 0)
        {
            // Stage the leave with the local change so an offline exit still reaches the group.
            byte[] payload = new GroupMetaPayload(title, checked(revision + 1), members, admins, nowUnixSeconds,
                Convert.FromHexString(chatId)).Encode();
            foreach (byte[] member in members)
                InsertPendingGroupSendInTx(conn, tx, chatId, member, (int)ApplicationEventKind.GroupMeta,
                    payload, nowUnixSeconds, nowUnixSeconds);
        }
        return true;
    });

    public StoredGroupMeta? LoadGroupMeta(string chatId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT chat_id, title, created_by, revision, created_at, updated_at FROM group_meta WHERE chat_id = $chat;";
        cmd.Parameters.AddWithValue("$chat", chatId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new StoredGroupMeta(r.GetString(0), r.GetString(1), r.GetFieldValue<byte[]>(2),
            r.GetInt64(3), r.GetInt64(4), r.GetInt64(5));
    });

    public IReadOnlyList<StoredGroupMember> LoadGroupMembers(string chatId) => RunRead(conn =>
    {
        var list = new List<StoredGroupMember>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT account_id, display_name, handle, role, joined_at
            FROM group_members WHERE chat_id = $chat
            ORDER BY role DESC, display_name COLLATE NOCASE, handle COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new StoredGroupMember(r.GetFieldValue<byte[]>(0), r.GetString(1),
                r.GetString(2), r.GetInt32(3) != 0, r.GetInt64(4)));
        }
        return list;
    });

    // Applies a group metadata snapshot from a member only when its revision is strictly newer.
    public bool UpsertRemoteGroupMeta(
        byte[] groupId,
        string title,
        long revision,
        IReadOnlyList<byte[]> memberAccountIds,
        IReadOnlyList<byte[]> adminAccountIds,
        byte[] senderAccountId,
        long nowUnixSeconds) =>
        RunWriteTransaction((conn, tx) =>
            UpsertRemoteGroupMetaInTx(conn, tx, groupId, title, revision, memberAccountIds, adminAccountIds, senderAccountId, nowUnixSeconds));

    internal bool UpsertRemoteGroupMetaInTx(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction tx,
        byte[] groupId,
        string title,
        long revision,
        IReadOnlyList<byte[]> memberAccountIds,
        IReadOnlyList<byte[]> adminAccountIds,
        byte[] senderAccountId,
        long nowUnixSeconds)
    {
        if (groupId.Length != 32 || senderAccountId.Length != 32 || revision <= 0) return false;
        string normalizedTitle = NormalizeGroupTitle(title);
        string chatId = Convert.ToHexString(groupId);
        var leftAtThisRevision = new HashSet<string>(StringComparer.Ordinal);
        var adminSet = new HashSet<string>(adminAccountIds.Where(a => a.Length == 32).Select(Convert.ToHexString), StringComparer.Ordinal);
        {
            var memberSet = new HashSet<string>(memberAccountIds.Where(m => m.Length == 32).Select(Convert.ToHexString), StringComparer.Ordinal);
            if (memberSet.Count is 0 or > MaxGroupMembers || !adminSet.IsSubsetOf(memberSet))
                return false;

            using (var convCheck = conn.CreateCommand())
            {
                convCheck.Transaction = tx;
                convCheck.CommandText = "SELECT conversation_kind, is_hidden_local FROM conversations WHERE chat_id = $chat;";
                convCheck.Parameters.AddWithValue("$chat", chatId);
                using var cr = convCheck.ExecuteReader();
                if (cr.Read())
                {
                    // Never let a group metadata frame collide with a direct/saved chat or resurrect a left group.
                    if (cr.GetInt32(0) != (int)ConversationKind.Group || cr.GetInt32(1) != 0)
                        return false;
                }
            }

            long currentRev = 0;
            using (var check = conn.CreateCommand())
            {
                check.Transaction = tx;
                check.CommandText = "SELECT revision FROM group_meta WHERE chat_id = $chat;";
                check.Parameters.AddWithValue("$chat", chatId);
                object? val = check.ExecuteScalar();
                if (val is not null && val is not DBNull)
                    currentRev = Convert.ToInt64(val);
            }
            if (currentRev > revision) return false;
            string senderKey = Convert.ToHexString(senderAccountId);
            bool senderListed = memberSet.Contains(senderKey);
            if (currentRev == 0)
            {
                if (!senderListed || !adminSet.Contains(senderKey)) return false;
            }
            else
            {
                if (revision - currentRev > MaxGroupRevisionStep) return false;
                using var auth = conn.CreateCommand();
                auth.Transaction = tx;
                auth.CommandText = "SELECT role FROM group_members WHERE chat_id = $chat AND account_id = $sender;";
                auth.Parameters.AddWithValue("$chat", chatId);
                auth.Parameters.AddWithValue("$sender", senderAccountId);
                object? role = auth.ExecuteScalar();
                if (role is null or DBNull) return false;
                if (Convert.ToInt32(role) == 0)
                {
                    // A non-admin member may only remove itself (leave). The group keeps its revision, because an admin
                    // change made at the same time carries the next one and still has to apply.
                    if (senderListed) return false;
                    using var leaveCmd = conn.CreateCommand();
                    leaveCmd.Transaction = tx;
                    leaveCmd.Parameters.AddWithValue("$chat", chatId);
                    leaveCmd.Parameters.AddWithValue("$aid", senderAccountId);
                    leaveCmd.Parameters.AddWithValue("$now", nowUnixSeconds);
                    leaveCmd.CommandText = """
                        UPDATE events SET delivery_state = $uncertain WHERE chat_id = $chat AND delivery_state = $queued
                            AND EXISTS (SELECT 1 FROM pending_group_sends WHERE chat_id = $chat AND target_account_id = $aid AND event_kind = $kind);
                        DELETE FROM group_members WHERE chat_id = $chat AND account_id = $aid;
                        DELETE FROM pending_group_sends WHERE chat_id = $chat AND target_account_id = $aid;
                        INSERT INTO group_leave_tombstones(chat_id, account_id, revision) VALUES($chat,$aid,$rev)
                            ON CONFLICT(chat_id,account_id) DO UPDATE SET revision=MAX(revision,excluded.revision);
                        UPDATE group_meta SET updated_at = $now WHERE chat_id = $chat;
                        """;
                    leaveCmd.Parameters.AddWithValue("$rev", revision);
                    leaveCmd.Parameters.AddWithValue("$kind", (int)ApplicationEventKind.GroupMessage);
                    leaveCmd.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
                    leaveCmd.Parameters.AddWithValue("$uncertain", (int)MessageDeliveryState.Uncertain);
                    leaveCmd.ExecuteNonQuery();
                    return true;
                }
                if (currentRev == revision) return false;
            }

            using (var leaves = conn.CreateCommand())
            {
                leaves.Transaction = tx;
                leaves.Parameters.AddWithValue("$chat", chatId);
                leaves.Parameters.AddWithValue("$rev", revision);
                leaves.CommandText = "SELECT account_id FROM group_leave_tombstones WHERE chat_id=$chat AND revision>=$rev;";
                using (var rows = leaves.ExecuteReader())
                    while (rows.Read()) leftAtThisRevision.Add(Convert.ToHexString(rows.GetFieldValue<byte[]>(0)));
                if (adminSet.IsSubsetOf(leftAtThisRevision)) return false;
                leaves.CommandText = "DELETE FROM group_leave_tombstones WHERE chat_id=$chat AND revision<$rev;";
                leaves.ExecuteNonQuery();
            }

            using (var conv = conn.CreateCommand())
            {
                conv.Transaction = tx;
                conv.CommandText = """
                    INSERT INTO conversations(chat_id, peer_account_id, group_id_hex, is_pinned, is_muted, is_archived, last_activity, conversation_kind, is_hidden_local)
                    VALUES($chat, $peer, $chat, 0, 0, 0, $now, $kind, 0)
                    ON CONFLICT(chat_id) DO UPDATE SET last_activity = MAX(conversations.last_activity, excluded.last_activity)
                    WHERE conversations.conversation_kind = 2 AND conversations.is_hidden_local = 0;
                    """;
                conv.Parameters.AddWithValue("$chat", chatId);
                conv.Parameters.AddWithValue("$peer", senderAccountId);
                conv.Parameters.AddWithValue("$now", nowUnixSeconds);
                conv.Parameters.AddWithValue("$kind", (int)ConversationKind.Group);
                conv.ExecuteNonQuery();
            }

            using (var gm = conn.CreateCommand())
            {
                gm.Transaction = tx;
                gm.CommandText = """
                    INSERT INTO group_meta(chat_id, title, created_by, revision, created_at, updated_at)
                    VALUES($chat, $title, $by, $rev, $now, $now)
                    ON CONFLICT(chat_id) DO UPDATE SET
                        title = excluded.title,
                        revision = excluded.revision,
                        updated_at = excluded.updated_at;
                    """;
                gm.Parameters.AddWithValue("$chat", chatId);
                gm.Parameters.AddWithValue("$title", normalizedTitle);
                gm.Parameters.AddWithValue("$by", senderAccountId);
                gm.Parameters.AddWithValue("$rev", revision);
                gm.Parameters.AddWithValue("$now", nowUnixSeconds);
                gm.ExecuteNonQuery();
            }

            using (var clear = conn.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM group_members WHERE chat_id = $chat;";
                clear.Parameters.AddWithValue("$chat", chatId);
                clear.ExecuteNonQuery();
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (byte[] memberId in memberAccountIds)
            {
                if (memberId.Length != 32 || seen.Count >= MaxGroupMembers) continue;
                string key = Convert.ToHexString(memberId);
                if (leftAtThisRevision.Contains(key) || !seen.Add(key)) continue;
                string display = "Member";
                string handle = key[..8].ToLowerInvariant();
                using (var own = conn.CreateCommand())
                {
                    own.Transaction = tx;
                    own.CommandText = "SELECT display_name, handle FROM account_meta WHERE id = 1 AND account_id = $aid;";
                    own.Parameters.AddWithValue("$aid", memberId);
                    using var r = own.ExecuteReader();
                    if (r.Read())
                    {
                        display = r.GetString(0);
                        handle = r.GetString(1);
                    }
                }
                if (display == "Member")
                {
                    using var c = conn.CreateCommand();
                    c.Transaction = tx;
                    c.CommandText = "SELECT display_name, handle FROM contacts WHERE account_id = $aid;";
                    c.Parameters.AddWithValue("$aid", memberId);
                    using var r = c.ExecuteReader();
                    if (r.Read())
                    {
                        display = r.GetString(0);
                        handle = r.GetString(1);
                    }
                }
                InsertGroupMemberInTx(conn, tx, chatId, memberId, display, handle, adminSet.Contains(key), nowUnixSeconds);
            }
            using (var purge = conn.CreateCommand())
            {
                purge.Transaction = tx;
                purge.CommandText = """
                    UPDATE events SET delivery_state = $uncertain WHERE chat_id = $chat AND delivery_state = $queued
                        AND EXISTS (SELECT 1 FROM pending_group_sends WHERE chat_id = $chat AND event_kind = $kind
                            AND target_account_id NOT IN (SELECT account_id FROM group_members WHERE chat_id = $chat));
                    DELETE FROM pending_group_sends WHERE chat_id = $chat AND event_kind = $kind
                        AND target_account_id NOT IN (SELECT account_id FROM group_members WHERE chat_id = $chat);
                    """;
                purge.Parameters.AddWithValue("$chat", chatId);
                purge.Parameters.AddWithValue("$kind", (int)ApplicationEventKind.GroupMessage);
                purge.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
                purge.Parameters.AddWithValue("$uncertain", (int)MessageDeliveryState.Uncertain);
                purge.ExecuteNonQuery();
            }
            return true;
        }
    }

    internal static bool IsGroupConversationInTx(Microsoft.Data.Sqlite.SqliteConnection conn, Microsoft.Data.Sqlite.SqliteTransaction tx, string chatId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM conversations WHERE chat_id = $chat AND conversation_kind = 2 AND is_hidden_local = 0;";
        cmd.Parameters.AddWithValue("$chat", chatId);
        return cmd.ExecuteScalar() is not null;
    }

    internal static bool IsGroupMemberInTx(Microsoft.Data.Sqlite.SqliteConnection conn, Microsoft.Data.Sqlite.SqliteTransaction tx, string chatId, byte[] accountId)
    {
        if (accountId.Length != 32) return false;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM group_members WHERE chat_id = $chat AND account_id = $aid;";
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$aid", accountId);
        return cmd.ExecuteScalar() is not null;
    }

    public bool IsGroupMember(string chatId, byte[] accountId)
    {
        if (accountId.Length != 32) return false;
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM group_members WHERE chat_id = $chat AND account_id = $aid;";
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$aid", accountId);
            return cmd.ExecuteScalar() is not null;
        });
    }

    internal bool CanUseGroupTyping(GroupTypingSignal signal, byte[] ownAccountId, byte[] peerAccountId) =>
        RunRead(conn => CanUseGroupTyping(conn, null, signal, ownAccountId, peerAccountId));

    internal static bool CanUseGroupTyping(Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction? tx, GroupTypingSignal signal, byte[] ownAccountId, byte[] peerAccountId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM group_meta g
            JOIN conversations c ON c.chat_id = g.chat_id AND c.conversation_kind = $kind AND c.is_hidden_local = 0
            JOIN local_privacy p ON p.id = 1 AND p.show_typing_indicators = 1 AND p.show_group_typing_indicators = 1
            JOIN contacts peer ON peer.account_id = $peer AND peer.trust_state = $verified
            WHERE g.chat_id = $chat AND g.revision = $revision AND $own <> $peer
              AND EXISTS (SELECT 1 FROM group_members WHERE chat_id = g.chat_id AND account_id = $own)
              AND EXISTS (SELECT 1 FROM group_members WHERE chat_id = g.chat_id AND account_id = $peer);
            """;
        cmd.Parameters.AddWithValue("$kind", (int)ConversationKind.Group);
        cmd.Parameters.AddWithValue("$verified", (int)FriendTrustState.Verified);
        cmd.Parameters.AddWithValue("$chat", signal.ChatId);
        cmd.Parameters.AddWithValue("$revision", signal.Revision);
        cmd.Parameters.AddWithValue("$own", ownAccountId);
        cmd.Parameters.AddWithValue("$peer", peerAccountId);
        return cmd.ExecuteScalar() is not null;
    }

    public string AppendLocalGroupTextMessage(string chatId, byte[] authorAccountId, string bodyText,
        string? replyToId, long nowUnixSeconds, bool isOwn, string? explicitEventId = null)
    {
        string normalized = MessageText.Normalize(bodyText);
        if (string.IsNullOrEmpty(normalized)) throw new ArgumentException("Message cannot be empty.", nameof(bodyText));
        string eventId = !string.IsNullOrWhiteSpace(explicitEventId) ? explicitEventId : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        RunWriteTransaction((conn, tx) =>
            AppendLocalGroupTextMessageInTx(conn, tx, chatId, authorAccountId, bodyText, replyToId, nowUnixSeconds, isOwn, eventId));
        return eventId;
    }

    public void QueueLocalGroupTextMessage(string chatId, string bodyText, string? replyToId, long nowUnixSeconds,
        long draftRevision = 0)
    {
        string text = MessageText.Normalize(bodyText);
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("Message cannot be empty.", nameof(bodyText));
        byte[] groupId = Convert.FromHexString(chatId);
        if (groupId.Length != 32) throw new ArgumentException("Invalid group ID.", nameof(chatId));
        string eventId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        byte[] payload = new GroupMessagePayload(groupId, eventId, text, replyToId, nowUnixSeconds).Encode();
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.CommandText = """
                SELECT a.account_id FROM account_meta a JOIN group_members m ON m.account_id = a.account_id
                JOIN conversations c ON c.chat_id = m.chat_id AND c.is_hidden_local = 0
                WHERE a.id = 1 AND m.chat_id = $chat;
                """;
            if (cmd.ExecuteScalar() is not byte[] ownId) throw new InvalidOperationException("Group membership unavailable.");
            cmd.CommandText = "SELECT account_id FROM group_members WHERE chat_id = $chat AND account_id <> $own LIMIT $limit;";
            cmd.Parameters.AddWithValue("$own", ownId);
            cmd.Parameters.AddWithValue("$limit", MaxGroupMembers);
            var recipients = new List<byte[]>();
            using (var rows = cmd.ExecuteReader())
                while (rows.Read()) recipients.Add(rows.GetFieldValue<byte[]>(0));
            if (recipients.Count == 0) throw new InvalidOperationException("There is no one to send this message to.");

            AppendLocalGroupTextMessageInTx(conn, tx, chatId, ownId, text, replyToId, nowUnixSeconds, true, eventId);
            foreach (byte[] recipient in recipients)
                InsertPendingGroupSendInTx(conn, tx, chatId, recipient, (int)ApplicationEventKind.GroupMessage,
                    payload, nowUnixSeconds, nowUnixSeconds);
            ClearMatchingDraftInTx(conn, tx, chatId, text, draftRevision);
        });
    }

    internal static bool AppendLocalGroupTextMessageInTx(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction tx,
        string chatId, byte[] authorAccountId, string bodyText,
        string? replyToId, long nowUnixSeconds, bool isOwn, string? explicitEventId = null)
    {
        string normalized = MessageText.Normalize(bodyText);
        if (string.IsNullOrEmpty(normalized)) throw new ArgumentException("Message cannot be empty.", nameof(bodyText));
        string eventId = !string.IsNullOrWhiteSpace(explicitEventId) ? explicitEventId : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        {
            long seq = 1;
            using (var seqCmd = conn.CreateCommand())
            {
                seqCmd.Transaction = tx;
                seqCmd.CommandText = "SELECT COALESCE(MAX(logical_seq), 0) + 1 FROM events WHERE chat_id = $chat;";
                seqCmd.Parameters.AddWithValue("$chat", chatId);
                seq = Convert.ToInt64(seqCmd.ExecuteScalar());
            }

            byte[] ownDevice = new byte[16];
            using (var dev = conn.CreateCommand())
            {
                dev.Transaction = tx;
                dev.CommandText = "SELECT own_device_id FROM account_meta WHERE id = 1;";
                if (dev.ExecuteScalar() is byte[] d && d.Length == 16) ownDevice = d;
            }

            using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT OR IGNORE INTO events(event_id, chat_id, author_account_id, author_device_id,
                        logical_seq, event_type, body_text, reply_to_id, delivery_state, created_at, is_unread, is_deleted_local)
                    VALUES($id, $chat, $author, $device, $seq, 'text', $body, $reply, $state, $now, $unread, 0);
                    """;
                ins.Parameters.AddWithValue("$id", eventId);
                ins.Parameters.AddWithValue("$chat", chatId);
                ins.Parameters.AddWithValue("$author", authorAccountId);
                ins.Parameters.AddWithValue("$device", ownDevice);
                ins.Parameters.AddWithValue("$seq", seq);
                ins.Parameters.AddWithValue("$body", normalized);
                ins.Parameters.AddWithValue("$reply", (object?)replyToId ?? DBNull.Value);
                ins.Parameters.AddWithValue("$now", nowUnixSeconds);
                ins.Parameters.AddWithValue("$own", isOwn ? 1 : 0);
                ins.Parameters.AddWithValue("$unread", isOwn ? 0 : 1);
                ins.Parameters.AddWithValue("$state", (int)(isOwn ? MessageDeliveryState.Queued : MessageDeliveryState.Delivered));
                if (ins.ExecuteNonQuery() != 1) return false;
            }

            using var touch = conn.CreateCommand();
            touch.Transaction = tx;
            touch.CommandText = "UPDATE conversations SET last_activity = $now, is_hidden_local = 0 WHERE chat_id = $chat;";
            touch.Parameters.AddWithValue("$now", nowUnixSeconds);
            touch.Parameters.AddWithValue("$chat", chatId);
            touch.ExecuteNonQuery();
        }
        return true;
    }

    private static int InsertGroupMemberInTx(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction tx,
        string chatId, byte[] accountId, string displayName, string handle, bool isAdmin, long joinedAt)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO group_members(chat_id, account_id, display_name, handle, role, joined_at)
            SELECT $chat, $aid, $name, $handle, $role, $now
            WHERE (SELECT COUNT(*) FROM group_members WHERE chat_id=$chat) < $limit;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$aid", accountId);
        cmd.Parameters.AddWithValue("$name", displayName);
        cmd.Parameters.AddWithValue("$handle", handle);
        cmd.Parameters.AddWithValue("$role", isAdmin ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", joinedAt);
        cmd.Parameters.AddWithValue("$limit", MaxGroupMembers);
        return cmd.ExecuteNonQuery();
    }

    public sealed record PendingGroupSendRecord(
        string QueueId,
        string ChatId,
        byte[] TargetAccountId,
        int EventKind,
        byte[] Payload,
        long CreatedAtUnixSeconds,
        int Attempts,
        long NextRetryAtUnixSeconds);

    public const int MaxPendingGroupSendAttempts = 12;

    public string EnqueuePendingGroupSend(string chatId, byte[] targetAccountId, int eventKind, byte[] payload, long nowUnixSeconds)
    {
        if (targetAccountId.Length != 32) throw new ArgumentException("Target account ID must be 32 bytes.", nameof(targetAccountId));
        if (payload.Length == 0 || payload.Length > 32_768) throw new ArgumentException("Payload size out of bounds.", nameof(payload));
        return RunWriteTransaction((conn, tx) => InsertPendingGroupSendInTx(conn, tx, chatId, targetAccountId,
            eventKind, payload, nowUnixSeconds, nowUnixSeconds + 15));
    }

    private static string InsertPendingGroupSendInTx(Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction tx, string chatId, byte[] targetAccountId, int eventKind,
        byte[] payload, long nowUnixSeconds, long nextRetryAt)
    {
        string queueId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO pending_group_sends(queue_id, chat_id, target_account_id, event_kind, payload, created_at, attempts, next_retry_at)
            VALUES($id, $chat, $target, $kind, $payload, $now, 1, $next);
            """;
        cmd.Parameters.AddWithValue("$id", queueId);
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$target", targetAccountId);
        cmd.Parameters.AddWithValue("$kind", eventKind);
        cmd.Parameters.AddWithValue("$payload", payload);
        cmd.Parameters.AddWithValue("$now", nowUnixSeconds);
        cmd.Parameters.AddWithValue("$next", nextRetryAt);
        cmd.ExecuteNonQuery();
        return queueId;
    }

    public IReadOnlyList<PendingGroupSendRecord> LoadDuePendingGroupSends(long nowUnixSeconds, int limit = 32) => RunRead(conn =>
    {
        var list = new List<PendingGroupSendRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT queue_id, chat_id, target_account_id, event_kind, payload, created_at, attempts, next_retry_at
            FROM pending_group_sends
            WHERE next_retry_at <= $now
            ORDER BY created_at ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$now", nowUnixSeconds);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 128));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new PendingGroupSendRecord(
                r.GetString(0), r.GetString(1), r.GetFieldValue<byte[]>(2),
                r.GetInt32(3), r.GetFieldValue<byte[]>(4),
                r.GetInt64(5), r.GetInt32(6), r.GetInt64(7)));
        }
        return list;
    });

    // Earliest time a queued group send wants another try, or null when none is queued. The sync
    // coordinator reads this, so a deferred row is retried on time without waiting for a user action.
    public long? GetEarliestPendingGroupSendUnixSeconds() => RunRead<long?>(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT MIN(next_retry_at) FROM pending_group_sends;";
        object? due = cmd.ExecuteScalar();
        return due is null || due == DBNull.Value ? null : Convert.ToInt64(due);
    });

    public void DeletePendingGroupSend(string queueId) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM pending_group_sends WHERE queue_id = $id;";
        cmd.Parameters.AddWithValue("$id", queueId);
        cmd.ExecuteNonQuery();
    });

    internal void CompletePendingGroupSend(PendingGroupSendRecord pending, bool accepted)
    {
        GroupMessagePayload? message = null;
        if (pending.EventKind == (int)ApplicationEventKind.GroupMessage)
        {
            try { message = GroupMessagePayload.Decode(pending.Payload); }
            catch (InvalidDataException) { }
        }

        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM pending_group_sends WHERE queue_id = $id;";
            cmd.Parameters.AddWithValue("$id", pending.QueueId);
            if (cmd.ExecuteNonQuery() == 0 || message?.Action != GroupMessageAction.Text) return;
            SettleGroupTextDeliveryInTx(conn, tx, pending.ChatId, message.EventId, pending.EventKind, pending.Payload, accepted);
        });
    }

    // A fan-out row that will not be delivered again still has to settle the visible
    // event. The last row for a text marks it Sent/Uncertain; while siblings wait it
    // stays Queued. Shared so no removal path can silently drop a pending text.
    private static void SettleGroupTextDeliveryInTx(Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction tx, string chatId, string eventId, int eventKind, byte[] payload, bool accepted)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE events SET delivery_state = $state
            WHERE chat_id = $chat AND event_id = $event AND delivery_state = $queued
                AND author_account_id = (SELECT account_id FROM account_meta WHERE id=1)
                AND ($accepted = 0 OR NOT EXISTS (
                    SELECT 1 FROM pending_group_sends WHERE chat_id = $chat AND event_kind = $kind AND payload = $payload));
            """;
        cmd.Parameters.AddWithValue("$state", (int)(accepted ? MessageDeliveryState.Sent : MessageDeliveryState.Uncertain));
        cmd.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$event", eventId);
        cmd.Parameters.AddWithValue("$accepted", accepted ? 1 : 0);
        cmd.Parameters.AddWithValue("$kind", eventKind);
        cmd.Parameters.AddWithValue("$payload", payload);
        cmd.ExecuteNonQuery();
    }

    public void ReschedulePendingGroupSend(string queueId, int currentAttempts, long nowUnixSeconds) => RunWriteTransaction((conn, tx) =>
    {
        int next = currentAttempts + 1;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (next > MaxPendingGroupSendAttempts)
        {
            // Exhaustion settles the event rather than silently dropping the work.
            string? chatId = null; int eventKind = 0; byte[]? payload = null;
            cmd.CommandText = "SELECT chat_id, event_kind, payload FROM pending_group_sends WHERE queue_id = $id;";
            cmd.Parameters.AddWithValue("$id", queueId);
            using (var row = cmd.ExecuteReader())
                if (row.Read()) { chatId = row.GetString(0); eventKind = row.GetInt32(1); payload = row.GetFieldValue<byte[]>(2); }
            cmd.CommandText = "DELETE FROM pending_group_sends WHERE queue_id = $id;";
            cmd.ExecuteNonQuery();
            if (chatId is null || payload is null || eventKind != (int)ApplicationEventKind.GroupMessage) return;
            GroupMessagePayload? message = null;
            try { message = GroupMessagePayload.Decode(payload); } catch (InvalidDataException) { }
            if (message?.Action == GroupMessageAction.Text)
                SettleGroupTextDeliveryInTx(conn, tx, chatId, message.EventId, eventKind, payload, accepted: false);
            return;
        }
        long delay = Math.Min(900L, 15L << Math.Min(6, currentAttempts));
        cmd.CommandText = "UPDATE pending_group_sends SET attempts = $attempts, next_retry_at = $next WHERE queue_id = $id;";
        cmd.Parameters.AddWithValue("$attempts", next);
        cmd.Parameters.AddWithValue("$next", nowUnixSeconds + delay);
        cmd.Parameters.AddWithValue("$id", queueId);
        cmd.ExecuteNonQuery();
    });

    private static string NormalizeGroupTitle(string title)
    {
        string trimmed = (title ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxGroupTitleLength)
            throw new ArgumentException($"Group name must be 1 to {MaxGroupTitleLength} characters.", nameof(title));
        return trimmed;
    }

    public bool IsGroupConversation(string chatId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT conversation_kind FROM conversations WHERE chat_id = $chat;";
        cmd.Parameters.AddWithValue("$chat", chatId);
        var val = cmd.ExecuteScalar();
        return val is not null && val != DBNull.Value && Convert.ToInt32(val) == (int)ConversationKind.Group;
    });

    public (bool Applied, long RevisionOrder) EditLocalGroupMessage(
        string chatId, string targetEventId, string bodyText, MessageRevision expectedRevision, long nowUnixSeconds)
    {
        string normalized = MessageText.Normalize(bodyText);
        if (string.IsNullOrWhiteSpace(normalized)) return (false, 0);
        return RunWriteTransaction((conn, tx) =>
        {
            using var acctCmd = conn.CreateCommand();
            acctCmd.Transaction = tx;
            acctCmd.CommandText = "SELECT account_id FROM account_meta WHERE id = 1;";
            if (acctCmd.ExecuteScalar() is not byte[] ownAccountId || ownAccountId.Length != 32) return (false, 0);
            var current = ReadEditRevisionInTx(conn, tx, chatId, targetEventId, ownAccountId);
            if (current != expectedRevision) return (false, 0);
            long order = Math.Max(nowUnixSeconds, expectedRevision.Order + 1);
            string mutationId = NewLocalEventId();
            bool ok = ApplyMessageControlInTx(conn, tx, chatId, targetEventId, ownAccountId,
                ApplicationEventKind.EditMessage, normalized, order, mutationId, nowUnixSeconds, deferMissing: false);
            if (ok) TouchConversationInternal(conn, tx, chatId, nowUnixSeconds);
            return (ok, order);
        });
    }

    public bool DeleteLocalGroupMessage(string chatId, string targetEventId, long nowUnixSeconds) =>
        RunWriteTransaction((conn, tx) =>
        {
            using var acctCmd = conn.CreateCommand();
            acctCmd.Transaction = tx;
            acctCmd.CommandText = "SELECT account_id FROM account_meta WHERE id = 1;";
            if (acctCmd.ExecuteScalar() is not byte[] ownAccountId || ownAccountId.Length != 32) return false;
            string mutationId = NewLocalEventId();
            bool ok = ApplyMessageControlInTx(conn, tx, chatId, targetEventId, ownAccountId,
                ApplicationEventKind.WithdrawMessage, "", nowUnixSeconds, mutationId, nowUnixSeconds, deferMissing: false);
            if (ok) TouchConversationInternal(conn, tx, chatId, nowUnixSeconds);
            return ok;
        });

    public bool ApplyRemoteGroupMessageControl(
        string chatId, byte[] authorAccountId, string targetEventId, GroupMessageAction action,
        string bodyText, long revisionOrder, string mutationEventId, long nowUnixSeconds) =>
        action != GroupMessageAction.Text && !string.IsNullOrWhiteSpace(targetEventId) &&
        RunWriteTransaction((conn, tx) =>
            ApplyRemoteGroupMessageControlInTx(conn, tx, chatId, authorAccountId, targetEventId, action, bodyText, revisionOrder, mutationEventId, nowUnixSeconds));

    internal bool ApplyRemoteGroupMessageControlInTx(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction tx,
        string chatId, byte[] authorAccountId, string targetEventId, GroupMessageAction action,
        string bodyText, long revisionOrder, string mutationEventId, long nowUnixSeconds)
    {
        if (action == GroupMessageAction.Text || string.IsNullOrWhiteSpace(targetEventId)) return false;
        var kind = action == GroupMessageAction.Edit ? ApplicationEventKind.EditMessage : ApplicationEventKind.WithdrawMessage;
        string payload = action == GroupMessageAction.Edit ? MessageText.Normalize(bodyText) : "";
        if (action == GroupMessageAction.Edit && string.IsNullOrWhiteSpace(payload)) return false;
        bool ok = ApplyMessageControlInTx(conn, tx, chatId, targetEventId, authorAccountId,
            kind, payload, Math.Max(1, revisionOrder), mutationEventId, nowUnixSeconds, deferMissing: false);
        if (ok) TouchConversationInternal(conn, tx, chatId, nowUnixSeconds);
        return ok;
    }
}
