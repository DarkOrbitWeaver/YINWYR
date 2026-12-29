using Yinwyr.Core.Sync;

namespace Yinwyr.Core.Identity;

// The account sync coordinator chooses only when these run. Each operation keeps its own
// session, directory proof, roster and membership checks.
public sealed partial class AccountLifecycle : IAccountSyncSource
{
    Task IAccountSyncSource.ListenForWakeAsync(Func<CancellationToken, Task> onWake, CancellationToken ct) =>
        ListenForInboxWakeAsync(onWake, ct);

    Task<InboxSyncResult> IAccountSyncSource.SyncInboxAsync(bool pendingOnly, CancellationToken ct) =>
        pendingOnly ? SyncPendingDirectInboxesAsync(ct) : SyncDirectInboxesAsync(ct);

    Task<GroupSendFlushResult> IAccountSyncSource.FlushGroupSendsAsync(CancellationToken ct) =>
        FlushPendingGroupSendsWithResultAsync(ct);

    SyncDueTimes IAccountSyncSource.ReadDueTimes(long nowUnixSeconds) =>
        new(vault.GetEarliestPendingRetryUnixSeconds(nowUnixSeconds), vault.GetEarliestPendingGroupSendUnixSeconds());
}
