using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class PendingRetrySchedulingTests
{
    [Fact]
    public void RetryDelayPrefersRetryAfterThenEarliestDueThenGrownFallback()
    {
        Assert.Equal(120_000, MessagingEngine.ComputePendingRetryDelayMs(120, null, 1000, 1500));
        Assert.Equal(300_000, MessagingEngine.ComputePendingRetryDelayMs(10_000, 9999, 1000, 1500));
        Assert.Equal(2_000, MessagingEngine.ComputePendingRetryDelayMs(0, null, 1000, 1500));

        Assert.Equal(60_000, MessagingEngine.ComputePendingRetryDelayMs(null, 1600, 1000, 1500));
        Assert.Equal(45_000, MessagingEngine.ComputePendingRetryDelayMs(null, 1045, 1000, 1500));
        Assert.Equal(2_000, MessagingEngine.ComputePendingRetryDelayMs(null, 1001, 1000, 1500));

        Assert.Equal(1500, MessagingEngine.ComputePendingRetryDelayMs(null, 999, 1000, 1500));
        Assert.Equal(12_000, MessagingEngine.ComputePendingRetryDelayMs(null, null, 1000, 999_999));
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
