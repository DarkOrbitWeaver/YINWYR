using Microsoft.Data.Sqlite;

namespace Yinwyr.Core.Storage;

public sealed class DraftSession : IAsyncDisposable
{
    private readonly EncryptedVault vault;
    private readonly object gate = new();
    private readonly Dictionary<string, string> committed;
    private readonly Dictionary<string, long> committedRevisions;
    private readonly Dictionary<string, (string Text, long Revision)> pending = new(StringComparer.Ordinal);
    private long nextRevision = 1;
    private Task? writer;
    private bool closed;
    private bool failed;

    private DraftSession(EncryptedVault vault, WorkspaceSnapshot snapshot)
    {
        this.vault = vault;
        committed = snapshot.Conversations.ToDictionary(c => c.Id, c => c.Draft, StringComparer.Ordinal);
        committedRevisions = snapshot.Conversations.ToDictionary(c => c.Id, c => c.DraftRevision, StringComparer.Ordinal);
        foreach (long revision in committedRevisions.Values)
            nextRevision = Math.Max(nextRevision, revision + 1);
    }

    public static (DraftSession Session, WorkspaceSnapshot Snapshot) Open(EncryptedVault vault)
    {
        var snapshot = vault.BuildWorkspaceSnapshot(isOnline: false, hasMissingProof: true, summariesOnly: true);
        return (new DraftSession(vault, snapshot), snapshot);
    }

    // Read this before a snapshot: an edit with this revision or a later one may be missing from it.
    public long NextRevision { get { lock (gate) return nextRevision; } }

    // Called on the workspace dispatcher after flushing outstanding edits and
    // reading the transactionally updated draft state from the vault. Text typed
    // while the vault was read is newer than the snapshot, so the returned one
    // keeps it. Null means an edit is still being written.
    public WorkspaceSnapshot? Reconcile(WorkspaceSnapshot snapshot, long nextRevisionBefore)
    {
        lock (gate)
        {
            if (closed || failed || writer is not null || pending.Count != 0) return null;
            snapshot = snapshot with { Conversations = [.. snapshot.Conversations.Select(chat =>
                committedRevisions.TryGetValue(chat.Id, out long revision) && revision >= nextRevisionBefore && revision > chat.DraftRevision
                    ? chat with { Draft = committed[chat.Id], DraftRevision = revision }
                    : chat)] };
            committed.Clear();
            committedRevisions.Clear();
            foreach (var chat in snapshot.Conversations)
            {
                committed[chat.Id] = chat.Draft;
                committedRevisions[chat.Id] = chat.DraftRevision;
                nextRevision = Math.Max(nextRevision, chat.DraftRevision + 1);
            }
            return snapshot;
        }
    }

    public bool Queue(string chatId, string text) => Queue(chatId, text, out _);

    public bool Queue(string chatId, string text, out long revision)
    {
        lock (gate)
        {
            revision = 0;
            if (closed || failed || !committed.ContainsKey(chatId)) return false;
            if (pending.TryGetValue(chatId, out var queued))
            {
                if (queued.Text == text)
                {
                    revision = queued.Revision;
                    return true;
                }
            }
            else if (committed[chatId] == text)
            {
                revision = committedRevisions[chatId];
                return true;
            }
            revision = nextRevision++;
            pending[chatId] = (text, revision);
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
            string id, text;
            long revision;
            lock (gate)
            {
                if (pending.Count == 0)
                {
                    writer = null;
                    return;
                }
                var next = pending.First();
                id = next.Key;
                text = next.Value.Text;
                revision = next.Value.Revision;
                pending.Remove(id);
            }

            bool saved;
            try
            {
                saved = committed[id] == text && committedRevisions[id] == revision ||
                    vault.WriteDraftRevision(id, text, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), revision);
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
                committedRevisions[id] = revision;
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
