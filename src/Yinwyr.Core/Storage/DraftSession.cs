using Microsoft.Data.Sqlite;

namespace Yinwyr.Core.Storage;

public sealed class DraftSession : IAsyncDisposable
{
    private readonly EncryptedVault vault;
    private readonly object gate = new();
    private readonly Dictionary<string, string> committed;
    private readonly Dictionary<string, string> pending = new(StringComparer.Ordinal);
    private Task? writer;
    private bool closed;
    private bool failed;

    private DraftSession(EncryptedVault vault, WorkspaceSnapshot snapshot)
    {
        this.vault = vault;
        committed = snapshot.Conversations.ToDictionary(c => c.Id, c => c.Draft, StringComparer.Ordinal);
    }

    public static (DraftSession Session, WorkspaceSnapshot Snapshot) Open(EncryptedVault vault)
    {
        var snapshot = vault.BuildWorkspaceSnapshot(isOnline: false, hasMissingProof: true, summariesOnly: true);
        return (new DraftSession(vault, snapshot), snapshot);
    }

    // Called on the workspace dispatcher after flushing outstanding edits and
    // reading the transactionally updated draft state from the vault.
    public bool Reconcile(WorkspaceSnapshot snapshot)
    {
        lock (gate)
        {
            if (closed || failed || writer is not null || pending.Count != 0) return false;
            committed.Clear();
            foreach (var chat in snapshot.Conversations) committed[chat.Id] = chat.Draft;
            return true;
        }
    }

    public bool Queue(string chatId, string text)
    {
        lock (gate)
        {
            if (closed || failed || !committed.ContainsKey(chatId)) return false;
            pending[chatId] = text;
            writer ??= Task.Run(Drain);
            return true;
        }
    }

    public async Task<bool> FlushAsync()
    {
        while (true)
        {
            Task current;
            lock (gate)
            {
                if (writer is null) return !failed;
                current = writer;
            }
            await current.ConfigureAwait(false);
        }
    }

    private void Drain()
    {
        while (true)
        {
            string id, text, previous;
            lock (gate)
            {
                if (pending.Count == 0)
                {
                    writer = null;
                    return;
                }
                (id, text) = pending.First();
                pending.Remove(id);
                previous = committed[id];
            }

            bool saved;
            try
            {
                saved = previous == text || vault.WriteDraft(id, text, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), previous);
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException or IOException)
            {
                saved = false;
            }

            lock (gate)
            {
                if (!saved)
                {
                    failed = true;
                    pending.Clear();
                    writer = null;
                    return;
                }
                committed[id] = text;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) closed = true;
        await FlushAsync().ConfigureAwait(false);
        lock (gate) committed.Clear();
    }
}
