using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Sync;
using Yinwyr.Core.Transport;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class PendingRetrySchedulingTests
{
    [Fact]
    public void ServiceWaitHonoursRetryAfterWithinBounds()
    {
        Assert.Equal(120, AccountSyncCoordinator.ServiceWaitSeconds(120, 2));
        Assert.Equal(300, AccountSyncCoordinator.ServiceWaitSeconds(10_000, 2));
        Assert.Equal(2, AccountSyncCoordinator.ServiceWaitSeconds(0, 30));

        // Without a Retry-After header the caller's own backoff applies, inside the same bounds.
        Assert.Equal(15, AccountSyncCoordinator.ServiceWaitSeconds(null, 15));
        Assert.Equal(2, AccountSyncCoordinator.ServiceWaitSeconds(null, 0));
    }

    [Fact]
    public void EarliestPendingRetryTracksAttemptsAndQueuedSends()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-retry-due-");
        byte[] key = RandomNumberGenerator.GetBytes(32), peer = RandomNumberGenerator.GetBytes(32);
        byte[] group = RandomNumberGenerator.GetBytes(32), device = new byte[16];
        long now = 1_700_000_000;
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            Assert.Null(vault.GetEarliestPendingRetryUnixSeconds(now));

            vault.EnsureConversation(new StoredConversation("chat", peer, group, true, false, false, 1));
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at) VALUES('queued','chat',$peer,$device,1,'text','queued text',0,1);
                    INSERT INTO outbox_attempts(attempt_id,event_id,group_id,target_device_id,delivery_id,sealed_bytes,
                        payload_digest,attempt_count,next_retry_at,status) VALUES
                        ('a1','queued',$group,$device,$delivery,$sealed,$digest,1,$later,'Sealed'),
                        ('a2','queued',$group,$device,$delivery2,$sealed,$digest,1,$sooner,'Queued'),
                        ('a3','queued',$group,$device,$delivery3,$sealed,$digest,1,$past,'Accepted');
                    """;
                cmd.Parameters.AddWithValue("$peer", peer);
                cmd.Parameters.AddWithValue("$device", device);
                cmd.Parameters.AddWithValue("$group", group);
                cmd.Parameters.AddWithValue("$delivery", new byte[16]);
                cmd.Parameters.AddWithValue("$delivery2", new byte[16]);
                cmd.Parameters.AddWithValue("$delivery3", new byte[16]);
                cmd.Parameters.AddWithValue("$sealed", new byte[16]);
                cmd.Parameters.AddWithValue("$digest", new byte[48]);
                cmd.Parameters.AddWithValue("$later", now + 300);
                cmd.Parameters.AddWithValue("$sooner", now + 120);
                cmd.Parameters.AddWithValue("$past", now - 900);
                cmd.ExecuteNonQuery();
            });
            Assert.Equal(now + 120, vault.GetEarliestPendingRetryUnixSeconds(now));

            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO pending_text_sends(event_id,chat_id,peer_account_id,body_text,created_at,logical_seq,delivery_state)
                    VALUES('t1','chat',$peer,'hi',$now,9,$queued);
                    """;
                cmd.Parameters.AddWithValue("$peer", peer);
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
                cmd.ExecuteNonQuery();
            });
            Assert.Equal(now, vault.GetEarliestPendingRetryUnixSeconds(now));

            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE pending_text_sends SET delivery_state = $failed;
                    UPDATE outbox_attempts SET status = 'Accepted';
                    """;
                cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
                cmd.ExecuteNonQuery();
            });
            Assert.Null(vault.GetEarliestPendingRetryUnixSeconds(now));
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }

    [Fact]
    public async Task LookupBusyResponsePropagatesRetryAfter()
    {
        using var client = new YinwyrWireClient(
            new Uri("https://api.yinwyr.example"),
            new FixedResponseHandler(HttpStatusCode.ServiceUnavailable, retryAfterSeconds: 120));
        var ex = await Assert.ThrowsAsync<ServiceBusyException>(
            () => client.LookupControlLogAsync(RandomNumberGenerator.GetBytes(32), null));
        Assert.Equal((HttpStatusCode?)HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        Assert.Equal(120, ex.RetryAfterSeconds);
        Assert.IsAssignableFrom<HttpRequestException>(ex);
    }

    [Fact]
    public async Task PullBusyResponsePropagatesRetryAfterDate()
    {
        using var client = new YinwyrWireClient(
            new Uri("https://api.yinwyr.example"),
            new FixedResponseHandler(HttpStatusCode.TooManyRequests,
                retryAfterDate: DateTimeOffset.UtcNow.AddSeconds(120)));
        var ex = await Assert.ThrowsAsync<ServiceBusyException>(
            () => client.PullInboxAsync(RandomNumberGenerator.GetBytes(16), 0, 10));
        Assert.Equal((HttpStatusCode?)HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.NotNull(ex.RetryAfterSeconds);
        Assert.InRange(ex.RetryAfterSeconds!.Value, 110, 121);
    }

    [Fact]
    public async Task NonBusyLookupFailureStaysPlainHttpRequestException()
    {
        using var client = new YinwyrWireClient(
            new Uri("https://api.yinwyr.example"),
            new FixedResponseHandler(HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.LookupControlLogAsync(RandomNumberGenerator.GetBytes(32), null));
        Assert.Equal((HttpStatusCode?)HttpStatusCode.BadRequest, ex.StatusCode);
    }

    [Fact]
    public void OnePendingItemAmongManyChatsScopesPeersAndDueTime()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-retry-scope-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        long now = 1_700_000_000;
        byte[] pendingPeer = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            vault.RunWriteTransaction((conn, tx) =>
            {
                for (int i = 0; i < 1000; i++)
                {
                    byte[] peer = i == 999 ? pendingPeer : RandomNumberGenerator.GetBytes(32);
                    using (var contact = conn.CreateCommand())
                    {
                        contact.Transaction = tx;
                        contact.CommandText = """
                            INSERT INTO contacts(account_id, recovery_pub, handle, display_name, trust_state, inbox_write_cap, inbox_read_cap, fingerprint, added_note, is_friend, updated_at)
                            VALUES($aid, $rpub, $handle, $dname, $trust, NULL, NULL, $fp, NULL, 1, $ts)
                            """;
                        contact.Parameters.AddWithValue("$aid", peer);
                        contact.Parameters.AddWithValue("$rpub", new byte[32]);
                        contact.Parameters.AddWithValue("$handle", $"user{i}");
                        contact.Parameters.AddWithValue("$dname", $"User {i}");
                        contact.Parameters.AddWithValue("$trust", (int)FriendTrustState.Verified);
                        contact.Parameters.AddWithValue("$fp", $"fp-{i}");
                        contact.Parameters.AddWithValue("$ts", now);
                        contact.ExecuteNonQuery();
                    }
                    using var chat = conn.CreateCommand();
                    chat.Transaction = tx;
                    chat.CommandText = """
                        INSERT INTO conversations(chat_id, peer_account_id, group_id_hex, is_pinned, is_muted, is_archived, last_activity, conversation_kind)
                        VALUES($cid, $peer, $gid, 0, 0, 0, $ts, $kind)
                        """;
                    chat.Parameters.AddWithValue("$cid", $"chat-{i}");
                    chat.Parameters.AddWithValue("$peer", peer);
                    chat.Parameters.AddWithValue("$gid", Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant());
                    chat.Parameters.AddWithValue("$ts", now);
                    chat.Parameters.AddWithValue("$kind", (int)ConversationKind.Direct);
                    chat.ExecuteNonQuery();
                }
                using var pending = conn.CreateCommand();
                pending.Transaction = tx;
                pending.CommandText = """
                    INSERT INTO pending_text_sends(event_id,chat_id,peer_account_id,body_text,created_at,logical_seq,delivery_state)
                    VALUES('t-pending','chat-999',$peer,'still here',$now,9,$queued)
                    """;
                pending.Parameters.AddWithValue("$peer", pendingPeer);
                pending.Parameters.AddWithValue("$now", now);
                pending.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
                pending.ExecuteNonQuery();
            });

            var peers = vault.LoadPendingOutboundPeerIds();
            Assert.Single(peers);
            Assert.True(peers[0].AsSpan().SequenceEqual(pendingPeer));

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var snapshot = vault.BuildWorkspaceSnapshot(false, false, summariesOnly: true);
            watch.Stop();
            Assert.True(snapshot.Conversations.Count >= 1000,
                $"Summary snapshot over 1000 chats took {watch.ElapsedMilliseconds} ms for {snapshot.Conversations.Count} conversations.");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5),
                $"Summary snapshot over 1000 chats took {watch.Elapsed}.");
            Assert.Equal(now, vault.GetEarliestPendingRetryUnixSeconds(now));
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }

    [Fact]
    public void SimulatedOutageBoundsRetryAttemptsPerHour()
    {
        // Transport failures double from 2 s to a 30 s ceiling, with jitter over the upper half.
        // A one-hour outage stays between the fastest and slowest cadence, not a spin loop.
        foreach (double jitter in new[] { 0.0, 0.5, 0.999 })
        {
            var backoff = new SyncBackoff(2, 30);
            long elapsedMs = 0;
            int attempts = 0;
            while (elapsedMs < 3_600_000)
            {
                elapsedMs += backoff.NextDelayMilliseconds(jitter);
                attempts++;
            }
            Assert.InRange(attempts, 120, 245);
        }

        // Work the service answered but would not move slows to one try in five minutes.
        var stalled = new SyncBackoff(5, 300);
        long last = 0;
        for (int i = 0; i < 12; i++)
        {
            long next = stalled.NextDelayMilliseconds(0);
            Assert.True(next >= last);
            last = next;
        }
        Assert.Equal(150_000, last);
        Assert.Equal(300_000, stalled.NextDelayMilliseconds(0.999999));

        stalled.Reset();
        Assert.Equal(5_000, stalled.NextDelayMilliseconds(0));
    }

    [Fact]
    public void EarliestGroupSendTracksTheSoonestQueuedRow()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-group-due-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        long now = 1_700_000_000;
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            Assert.Null(vault.GetEarliestPendingGroupSendUnixSeconds());

            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO pending_group_sends(queue_id, chat_id, target_account_id, event_kind, payload, created_at, attempts, next_retry_at)
                    VALUES('later', 'chat', $target, 1, $payload, $now, 2, $later), ('sooner', 'chat', $target, 1, $payload, $now, 1, $sooner);
                    """;
                cmd.Parameters.AddWithValue("$target", new byte[32]);
                cmd.Parameters.AddWithValue("$payload", new byte[8]);
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$later", now + 900);
                cmd.Parameters.AddWithValue("$sooner", now + 30);
                cmd.ExecuteNonQuery();
            });
            Assert.Equal(now + 30, vault.GetEarliestPendingGroupSendUnixSeconds());

            vault.DeletePendingGroupSend("sooner");
            Assert.Equal(now + 900, vault.GetEarliestPendingGroupSendUnixSeconds());
            vault.DeletePendingGroupSend("later");
            Assert.Null(vault.GetEarliestPendingGroupSendUnixSeconds());
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }

    private sealed class FixedResponseHandler(HttpStatusCode status, long? retryAfterSeconds = null,
        DateTimeOffset? retryAfterDate = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(status) { Content = new ByteArrayContent([]) };
            if (retryAfterSeconds is long seconds)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
            if (retryAfterDate is DateTimeOffset date)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(date);
            return Task.FromResult(response);
        }
    }
}
