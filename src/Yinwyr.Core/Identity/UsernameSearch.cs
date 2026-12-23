using System.Net;
using System.Security.Cryptography;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

public enum UsernameSearchStatus
{
    Found,
    NotFound,
    OwnAccount,
    Closed,
    Offline,
    InsecureConnection,
    RateLimited,
    Busy,
    ServiceError,
    InvalidResponse
}

public sealed record UsernameSearchResult(UsernameSearchStatus Status, byte[]? AccountId = null,
    byte[]? Fingerprint = null, string? Handle = null, long? RetryAfterSeconds = null);

public static class UsernameSearch
{
    // The directory is untrusted. A reply only matches when its signed log replays
    // and currently carries the username that was asked for. An invite has no username
    // to ask for; its caller compares the identity the invite carries instead.
    public static ControlChainState? Match(IReadOnlyList<byte[]> log, string? handle)
    {
        if (log.Count == 0) return null;
        var chain = ControlChainState.ReplayLog(log);
        if (handle is not null && !string.Equals(chain.Handle, handle, StringComparison.Ordinal))
            throw new InvalidDataException("The directory answered with a different username.");
        return chain;
    }

    // Every failure becomes its own status so the caller can say what happened.
    // Cancelling ct is the only way this throws.
    public static async Task<UsernameSearchResult> RunAsync(
        Func<CancellationToken, Task<IReadOnlyList<byte[]>>> lookup, string? handle, byte[] ownAccountId,
        CancellationToken ct)
    {
        try
        {
            var chain = Match(await lookup(ct).ConfigureAwait(false), handle);
            if (chain is null) return new(UsernameSearchStatus.NotFound);
            if (chain.AccountId.AsSpan().SequenceEqual(ownAccountId)) return new(UsernameSearchStatus.OwnAccount);
            if (chain.IsRetired) return new(UsernameSearchStatus.Closed);
            return new(UsernameSearchStatus.Found, chain.AccountId.ToArray(),
                RecoveryKeyCodec.ComputeRootFingerprint(chain.RecoveryPublicKey), chain.Handle);
        }
        catch (ServiceBusyException ex)
        {
            return new(ex.StatusCode == HttpStatusCode.TooManyRequests
                ? UsernameSearchStatus.RateLimited : UsernameSearchStatus.Busy, RetryAfterSeconds: ex.RetryAfterSeconds);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            return new(UsernameSearchStatus.InsecureConnection);
        }
        catch (HttpRequestException ex)
        {
            return new(ex.StatusCode is null ? UsernameSearchStatus.Offline : UsernameSearchStatus.ServiceError);
        }
        catch (Exception ex) when (ex is IOException && ex is not InvalidDataException ||
            ex is OperationCanceledException or TimeoutException && !ct.IsCancellationRequested)
        {
            return new(UsernameSearchStatus.Offline);
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException or FormatException or
            OverflowException or InvalidOperationException or ArgumentException)
        {
            return new(UsernameSearchStatus.InvalidResponse);
        }
    }
}
