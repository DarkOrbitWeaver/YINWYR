using Microsoft.Data.Sqlite;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    private static void CreateHistoryRevisions(SqliteConnection conn, SqliteTransaction tx)
    {
        using var schema = conn.CreateCommand();
        schema.Transaction = tx;
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS history_revision_clock (
                id INTEGER PRIMARY KEY CHECK(id=1),
                revision INTEGER NOT NULL CHECK(typeof(revision)='integer' AND revision>=0),
                metadata_revision INTEGER NOT NULL
            );
            INSERT OR IGNORE INTO history_revision_clock VALUES(1,1,1);
            CREATE TABLE IF NOT EXISTS history_revisions (
                chat_id TEXT PRIMARY KEY,
                revision INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_events_unread_chat ON events(chat_id)
                WHERE is_unread=1 AND is_deleted_local=0 AND event_type NOT IN ('receipt','control');
            """;
        schema.ExecuteNonQuery();

        // The triggers share the vault transaction, including on rollback and import.
        var chatTables = new (string Table, string Chat)[]
        {
            ("events", "{row}.chat_id"),
            ("conversations", "{row}.chat_id"),
            ("group_meta", "{row}.chat_id"),
            ("group_members", "{row}.chat_id"),
            ("pending_text_sends", "{row}.chat_id"),
            ("pending_attachment_sends", "{row}.chat_id"),
            ("message_edit_drafts", "{row}.chat_id"),
            ("event_reactions", "(SELECT chat_id FROM events WHERE event_id={row}.event_id)"),
            ("message_attachments", "(SELECT chat_id FROM events WHERE event_id={row}.event_id)"),
            ("staged_attachments", "(SELECT chat_id FROM pending_attachment_sends WHERE attachment_id={row}.id)")
        };
        foreach (var (table, chat) in chatTables)
        {
            foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                string[] rows = operation switch
                {
                    "INSERT" => ["NEW"],
                    "DELETE" => ["OLD"],
                    _ => ["OLD", "NEW"]
                };
                string updates = "";
                foreach (string row in rows)
                {
                    string chatId = chat.Replace("{row}", row, StringComparison.Ordinal);
                    string moved = operation == "UPDATE" && row == "OLD"
                        ? $" AND ({chatId}) IS NOT ({chat.Replace("{row}", "NEW", StringComparison.Ordinal)})" : "";
                    updates += $"""
                        INSERT INTO history_revisions(chat_id,revision)
                        SELECT {chatId},revision FROM history_revision_clock WHERE id=1 AND {chatId} IS NOT NULL{moved}
                        ON CONFLICT(chat_id) DO UPDATE SET revision=excluded.revision;
                        """;
                }
                string changed = table == "events" && operation == "UPDATE" ? """
                    WHEN OLD.event_id IS NOT NEW.event_id OR OLD.chat_id IS NOT NEW.chat_id
                        OR OLD.author_account_id IS NOT NEW.author_account_id OR OLD.author_device_id IS NOT NEW.author_device_id
                        OR OLD.logical_seq IS NOT NEW.logical_seq OR OLD.event_type IS NOT NEW.event_type
                        OR OLD.body_text IS NOT NEW.body_text OR OLD.reply_to_id IS NOT NEW.reply_to_id
                        OR OLD.delivery_state IS NOT NEW.delivery_state OR OLD.created_at IS NOT NEW.created_at
                        OR OLD.expires_at IS NOT NEW.expires_at OR OLD.is_unread IS NOT NEW.is_unread
                        OR OLD.is_deleted_local IS NOT NEW.is_deleted_local OR OLD.edited_at IS NOT NEW.edited_at
                        OR OLD.edit_order IS NOT NEW.edit_order OR OLD.edit_mutation_id IS NOT NEW.edit_mutation_id
                        OR OLD.is_withdrawn IS NOT NEW.is_withdrawn
                    """ : "";
                schema.CommandText = $"""
                    CREATE TRIGGER IF NOT EXISTS history_{table}_{operation}
                    AFTER {operation} ON {table} {changed} BEGIN
                        UPDATE history_revision_clock SET revision=revision+1 WHERE id=1;
                        {updates}
                    END;
                    """;
                schema.ExecuteNonQuery();
            }
        }

        // Names and aliases can change the projection of messages in many chats.
        foreach (string table in new[] { "account_meta", "contacts", "contact_aliases", "peer_profiles" })
        {
            foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                string changed = table == "account_meta" && operation == "UPDATE" ? """
                    WHEN OLD.account_id IS NOT NEW.account_id OR OLD.handle IS NOT NEW.handle
                        OR OLD.display_name IS NOT NEW.display_name OR OLD.own_device_id IS NOT NEW.own_device_id
                    """ : "";
                schema.CommandText = $"""
                    CREATE TRIGGER IF NOT EXISTS history_{table}_{operation}
                    AFTER {operation} ON {table} {changed} BEGIN
                        UPDATE history_revision_clock SET revision=revision+1, metadata_revision=revision+1 WHERE id=1;
                    END;
                    """;
                schema.ExecuteNonQuery();
            }
        }

        foreach (string table in new[] { "devices", "sync_state", "drafts", "draft_attachments", "staged_attachments", "receive_gaps",
                     "unsupported_events", "received_mailbox_capabilities" })
        {
            foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                schema.CommandText = $"""
                    CREATE TRIGGER IF NOT EXISTS workspace_{table}_{operation}
                    AFTER {operation} ON {table} BEGIN
                        UPDATE history_revision_clock SET revision=revision+1 WHERE id=1;
                    END;
                    """;
                schema.ExecuteNonQuery();
            }
        }
    }

    private static long ReadWorkspaceRevisionInConnection(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT revision FROM history_revision_clock WHERE id=1;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public long ReadWorkspaceRevision() => RunRead(ReadWorkspaceRevisionInConnection);
}
