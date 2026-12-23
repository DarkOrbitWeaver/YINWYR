using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class MessageControlOrderingTests
{
    [Fact]
    public void PendingControlsSurviveReopenAndRespectOwnershipOrderAndWithdrawal()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-controls-");
        string path = Path.Combine(directory.FullName, "vault.db");
        byte[] key = RandomNumberGenerator.GetBytes(32), author = RandomNumberGenerator.GetBytes(32);
        byte[] other = RandomNumberGenerator.GetBytes(32);
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.RunWriteTransaction((conn, tx) =>
                {
                    bool Queue(string target, byte[] who, ApplicationEventKind kind, string body, long order, string id) =>
                        EncryptedVault.ApplyMessageControlInTx(conn, tx, "chat", target, who, kind, body, order, id, 100, true);
                    Assert.True(Queue("target", author, ApplicationEventKind.EditMessage, "new", 20, "z"));
                    Assert.True(Queue("target", author, ApplicationEventKind.EditMessage, "old", 19, "y"));
                    Assert.True(Queue("target", author, ApplicationEventKind.EditMessage, "tie loser", 20, "a"));
                    Assert.True(Queue("target", other, ApplicationEventKind.WithdrawMessage, "", 22, "forged"));
                    Assert.True(Queue("target", other, ApplicationEventKind.Reaction, "", 31, "remove"));
                    Assert.True(Queue("target", other, ApplicationEventKind.Reaction, "👍", 30, "add"));
                    Assert.True(Queue("withdrawn", author, ApplicationEventKind.EditMessage, "stale", 40, "edit"));
                    Assert.True(Queue("withdrawn", author, ApplicationEventKind.WithdrawMessage, "", 21, "withdraw"));
                    Assert.True(Queue("withdrawn", other, ApplicationEventKind.Reaction, "👍", 30, "react"));
                });
            }
            using var reopened = EncryptedVault.OpenExisting(path, key);
            reopened.RunWriteTransaction((conn, tx) =>
            {
                using var insert = conn.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at) VALUES($id,'chat',$author,$device,10,'text','original',0,10);
                    """;
                insert.Parameters.AddWithValue("$author", author);
                insert.Parameters.AddWithValue("$device", new byte[16]);
                var id = insert.Parameters.AddWithValue("$id", "target");
                insert.ExecuteNonQuery();
                id.Value = "withdrawn";
                insert.ExecuteNonQuery();
                EncryptedVault.ResolvePendingControlsInTx(conn, tx, "chat", "target");
                EncryptedVault.ResolvePendingControlsInTx(conn, tx, "chat", "withdrawn");
                Assert.False(EncryptedVault.ApplyMessageControlInTx(conn, tx, "other-chat", "target", author,
                    ApplicationEventKind.EditMessage, "bad", 50, "wrong-chat", 100, true));
                Assert.False(EncryptedVault.ApplyMessageControlInTx(conn, tx, "chat", "withdrawn", author,
                    ApplicationEventKind.EditMessage, "resurrect", 50, "late", 100, true));
                using var check = conn.CreateCommand();
                check.Transaction = tx;
                check.CommandText = "SELECT body_text,is_withdrawn FROM events WHERE event_id='target';";
                using (var row = check.ExecuteReader()) { Assert.True(row.Read()); Assert.Equal("new", row.GetString(0)); Assert.Equal(0, row.GetInt32(1)); }
                check.CommandText = "SELECT body_text,is_withdrawn FROM events WHERE event_id='withdrawn';";
                using (var row = check.ExecuteReader()) { Assert.True(row.Read()); Assert.Equal("", row.GetString(0)); Assert.Equal(1, row.GetInt32(1)); }
                check.CommandText = "SELECT reaction_text,updated_at FROM event_reactions WHERE event_id='target';";
                using (var row = check.ExecuteReader()) { Assert.True(row.Read()); Assert.Equal("", row.GetString(0)); Assert.Equal(31, row.GetInt64(1)); }
                check.CommandText = "SELECT COUNT(*) FROM pending_message_controls;";
                Assert.Equal(0L, check.ExecuteScalar());
            });
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }

    [Fact]
    public void FullPendingQueueDropsTheOldestReactionsBeforeAnyWithdrawal()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-control-limit-");
        byte[] key = RandomNumberGenerator.GetBytes(32), author = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            vault.RunWriteTransaction((conn, tx) =>
            {
                void Add(string chat, ApplicationEventKind kind, int first, int count)
                {
                    for (int i = first; i < first + count; i++)
                        Assert.True(EncryptedVault.ApplyMessageControlInTx(conn, tx, chat, $"{kind}-{i}", author,
                            kind, kind == ApplicationEventKind.Reaction ? "+" : "", 10, $"{chat}-{kind}-change-{i}", 100, true));
                }
                (long Count, string? Oldest) Waiting(string chat, ApplicationEventKind kind)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "SELECT COUNT(*),(SELECT target_id FROM pending_message_controls WHERE chat_id=$chat AND kind=$kind ORDER BY rowid LIMIT 1) FROM pending_message_controls WHERE chat_id=$chat AND kind=$kind;";
                    cmd.Parameters.AddWithValue("$chat", chat);
                    cmd.Parameters.AddWithValue("$kind", (int)kind);
                    using var row = cmd.ExecuteReader();
                    Assert.True(row.Read());
                    return (row.GetInt64(0), row.IsDBNull(1) ? null : row.GetString(1));
                }

                Add("chat", ApplicationEventKind.WithdrawMessage, 0, 1);
                Add("chat", ApplicationEventKind.Reaction, 0, 70);
                Assert.Equal((1L, "WithdrawMessage-0"), Waiting("chat", ApplicationEventKind.WithdrawMessage));
                Assert.Equal((63L, "Reaction-7"), Waiting("chat", ApplicationEventKind.Reaction));
                Add("chat", ApplicationEventKind.WithdrawMessage, 1, 70);
                Assert.Equal((64L, "WithdrawMessage-7"), Waiting("chat", ApplicationEventKind.WithdrawMessage));
                Assert.Equal((0L, null), Waiting("chat", ApplicationEventKind.Reaction));

                for (int chat = 0; chat < 4; chat++) Add($"other-{chat}", ApplicationEventKind.WithdrawMessage, 0, 64);
                Assert.Equal((0L, null), Waiting("chat", ApplicationEventKind.WithdrawMessage));
                Assert.Equal((64L, "WithdrawMessage-0"), Waiting("other-0", ApplicationEventKind.WithdrawMessage));
            });
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }
}
