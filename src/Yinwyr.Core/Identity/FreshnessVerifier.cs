using System.Diagnostics;

namespace Yinwyr.Core.Identity;

public enum FreshnessStatus
{
    Verified = 0,
    MissingWitness = 1,
    StaleOrExpiredProof = 2,
    ConflictingHead = 3,
    FloorRegression = 4,
    ClockRegression = 5,
    Retired = 6
}

public sealed record WitnessHeadCommitment(
    byte[] AccountId,
    ulong RecoveryGeneration,
    ulong Sequence,
    byte[] ControlHeadDigest,
    ulong SyncDeletionFloor,
    byte[]? ArchiveHeadDigest,
    byte[] Nonce,
    long WitnessTimestampUnixSeconds,
    byte[] WitnessSignature);

public sealed class FreshnessDecision
{
    private readonly byte[] accountId;
    private readonly byte[] head;
    private readonly long timestamp;
    private readonly byte[] archiveHead;
    private readonly ulong deletionFloor;
    private readonly long evaluatedAt;
    private readonly long monotonicStart = Stopwatch.GetTimestamp();

    internal FreshnessDecision(FreshnessStatus status, string reason, WitnessHeadCommitment? proof, long evaluatedAt = 0)
    {
        this.evaluatedAt = evaluatedAt;
        Status = status;
        Reason = reason;
        accountId = proof?.AccountId.ToArray() ?? [];
        head = proof?.ControlHeadDigest.ToArray() ?? [];
        archiveHead = proof?.ArchiveHeadDigest?.ToArray() ?? [];
        deletionFloor = proof?.SyncDeletionFloor ?? 0;
        timestamp = proof?.WitnessTimestampUnixSeconds ?? 0;
    }

    internal long WitnessTimestamp => timestamp;
    public FreshnessStatus Status { get; }
    public string Reason { get; }
    public bool AllowsSensitiveOperations => Status == FreshnessStatus.Verified && head.Length != 0;

    public bool IsCurrentFor(ControlChainState chain, long now) =>
        AllowsSensitiveOperations && !chain.IsRetired && ConfirmsControlHead(chain, now);

    internal bool MatchesVerifiedControlHead(ControlChainState chain) =>
        (Status == FreshnessStatus.Verified && !chain.IsRetired || Status == FreshnessStatus.Retired && chain.IsRetired) &&
        !chain.IsFrozenEquivocation &&
        accountId.AsSpan().SequenceEqual(chain.AccountId) && head.AsSpan().SequenceEqual(chain.HeadDigest) &&
        deletionFloor == chain.DeletionFloor;

    internal bool ConfirmsControlHead(ControlChainState chain, long now) =>
        MatchesVerifiedControlHead(chain) && InWindow(now, timestamp) && HasMonotonicTimeRemaining();

    private bool HasMonotonicTimeRemaining()
    {
        double elapsed = Stopwatch.GetElapsedTime(monotonicStart).TotalSeconds;
        // A backward wall-clock adjustment cannot renew a previously verified proof.
        return elapsed <= FreshnessEvaluator.ChallengeWindowSeconds &&
            elapsed <= FreshnessEvaluator.ChallengeWindowSeconds - (evaluatedAt - timestamp);
    }

    public bool ConfirmsArchive(ControlChainState chain, ReadOnlySpan<byte> digest, long now)
    {
        if (!IsCurrentFor(chain, now) || deletionFloor != chain.DeletionFloor || archiveHead.Length != 48)
            return false;
        return digest.IsEmpty
            ? archiveHead.AsSpan().SequenceEqual(FreshnessEvaluator.EmptyArchiveDigest)
            : digest.SequenceEqual(archiveHead);
    }

    internal static bool InWindow(long now, long issued) =>
        now >= 0 && issued >= 0 && Math.Abs(now - issued) <= FreshnessEvaluator.ChallengeWindowSeconds;
}

// One account in a witness batch. The nonce comes from the caller, so a reply entry can only
// answer the request it belongs to.
public sealed record WitnessHeadRequest(byte[] AccountId, byte[] ExpectedControlHeadDigest, byte[] Nonce);

// One entry of a batch reply. The commitment is present only when the entry verified, and it
// carries the same per-account proof and signature the single route returns.
public sealed record WitnessHeadOutcome(byte[] AccountId, WitnessBatchStatus Status, WitnessHeadCommitment? Commitment);

public enum WitnessBatchStatus
{
    Verified = 0,
    AccountNotFound = 1,
    LogVerificationFailed = 2,
    HeadMismatch = 3,
    UpstreamUnavailable = 4,
    HighWaterConflict = 5
}

public interface IFreshnessWitness
{
    Task<WitnessHeadCommitment?> FetchFreshCommitmentAsync(
        ReadOnlyMemory<byte> accountId,
        ReadOnlyMemory<byte> expectedControlHeadDigest,
        ReadOnlyMemory<byte> nonce,
        CancellationToken ct = default);

    // Asks for several accounts in one request. Returns null when the witness does not answer
    // the batch route or the reply cannot be read; the caller then asks per account.
    Task<IReadOnlyList<WitnessHeadOutcome>?> FetchFreshCommitmentsAsync(
        IReadOnlyList<WitnessHeadRequest> requests,
        CancellationToken ct = default);
}

// Witness heads fetched for a group of peers in one request and evaluated as soon as the reply
// arrives. Each account is handed out once, so a later peer cannot reuse an older proof.
internal sealed class FreshnessBatch(Dictionary<string, FreshnessProof> entries)
{
    private readonly Dictionary<string, FreshnessProof> remaining = entries;

    internal int Count => remaining.Count;

    internal FreshnessProof? Take(byte[] accountId) =>
        remaining.Remove(Convert.ToHexString(accountId), out FreshnessProof? proof) ? proof : null;
}

// The chain a batch entry was verified against, and the decision reached from it.
internal sealed record FreshnessProof(ControlChainState Chain, FreshnessDecision Decision);

public static class FreshnessEvaluator
{
    public const int ChallengeWindowSeconds = 30;
    // One witness request carries at most this many accounts. Each account costs the witness a
    // log fetch, a high-water write and a signature, so the cap keeps one call inside its limits.
    public const int MaxAccountsPerBatch = 8;
    private static readonly byte[] EmptyArchive =
        System.Security.Cryptography.SHA384.HashData("YINWYR-ARCHIVE-EMPTY-V1"u8);

    // An explicit empty checkpoint needs its own signed digest.
    internal static ReadOnlySpan<byte> EmptyArchiveDigest => EmptyArchive;

    public static FreshnessDecision Evaluate(
        ControlChainState chain,
        WitnessHeadCommitment? proof,
        ReadOnlySpan<byte> expectedNonce,
        ReadOnlySpan<byte> witnessPublicKey,
        long localNowUnixSeconds,
        long lastSeenWitnessTimestamp,
        ulong localHighWaterDeletionFloor)
    {
        if (chain.IsFrozenEquivocation)
            return new FreshnessDecision(FreshnessStatus.ConflictingHead, "Account retired or control log has competing siblings.", null);

        if (proof is null)
            return new FreshnessDecision(FreshnessStatus.MissingWitness, "Independent consistency witness unavailable.", null);

        if (proof.ControlHeadDigest.Length != 48 || proof.ArchiveHeadDigest is { Length: not 48 } ||
            expectedNonce.Length != 16 || !proof.AccountId.AsSpan().SequenceEqual(chain.AccountId) ||
            !proof.Nonce.AsSpan().SequenceEqual(expectedNonce))
            return new FreshnessDecision(FreshnessStatus.StaleOrExpiredProof, "Witness response nonce or account mismatch.", null);

        if (!FreshnessDecision.InWindow(localNowUnixSeconds, proof.WitnessTimestampUnixSeconds))
            return new FreshnessDecision(FreshnessStatus.StaleOrExpiredProof, "Witness proof outside 30-second freshness window.", null);

        if (proof.WitnessTimestampUnixSeconds < lastSeenWitnessTimestamp)
            return new FreshnessDecision(FreshnessStatus.ClockRegression, "Witness timestamp regressed relative to durable checkpoint.", null);

        if (proof.SyncDeletionFloor < localHighWaterDeletionFloor || proof.SyncDeletionFloor < chain.DeletionFloor)
            return new FreshnessDecision(FreshnessStatus.FloorRegression, "Witness deletion floor regressed.", null);

        byte[] signedBody = EncodeWitnessCommitmentBody(proof);
        if (!Crypto.SignaturePrimitives.Verify(
                Crypto.SignatureAlgorithmKind.MlDsa44, witnessPublicKey, signedBody, proof.WitnessSignature))
            return new FreshnessDecision(FreshnessStatus.MissingWitness, "Witness signature verification failed.", null);

        if (proof.RecoveryGeneration != chain.RecoveryGeneration ||
            proof.Sequence != chain.Sequence ||
            proof.SyncDeletionFloor != chain.DeletionFloor ||
            !proof.ControlHeadDigest.AsSpan().SequenceEqual(chain.HeadDigest))
            return new FreshnessDecision(FreshnessStatus.ConflictingHead, "Witness head disagrees with local control chain.", proof);

        return chain.IsRetired
            ? new FreshnessDecision(FreshnessStatus.Retired, "Witnessed permanent account retirement.", proof, localNowUnixSeconds)
            : new FreshnessDecision(FreshnessStatus.Verified, "Verified fresh control commitment.", proof, localNowUnixSeconds);
    }

    public static byte[] EncodeWitnessCommitmentBody(WitnessHeadCommitment c)
    {
        using var w = new Encoding.TlsWriter(256);
        w.WriteBytes("YINWYR-WITNESS-V1"u8);
        w.WriteBytes(c.AccountId);
        w.WriteUint64(c.RecoveryGeneration);
        w.WriteUint64(c.Sequence);
        w.WriteBytes(c.ControlHeadDigest);
        w.WriteUint64(c.SyncDeletionFloor);
        w.WriteVector(c.ArchiveHeadDigest ?? []);
        w.WriteBytes(c.Nonce);
        w.WriteUint64(checked((ulong)c.WitnessTimestampUnixSeconds));
        return w.ToArray();
    }
}
