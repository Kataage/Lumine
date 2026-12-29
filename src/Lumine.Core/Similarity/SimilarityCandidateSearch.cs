using System.Numerics;
using System.Runtime.CompilerServices;

namespace Lumine.Core.Similarity;

// Versioned experimental descriptor contract; the extraction algorithm and
// default radii are not yet selected. Fixed-size value types avoid per-row
// arrays and reference allocations in an explicit query session.
public readonly record struct SimilarityFingerprint(
    ulong D64, ulong P63, ulong P255A, ulong P255B, ulong P255C, ulong P255D)
{
    public bool IsCanonical => (P63 >> 63) == 0 && (P255D >> 63) == 0;
}

// Rows must belong to one explicitly authorized library and one current
// catalog read snapshot. The library layer owns that guard and freshness.
// A row is evidence for a candidate, never proof of identity.
public readonly record struct SimilarityCandidateRow(
    long AssetId, long SourceRevision, SimilarityFingerprint Fingerprint);

// Each radius is explicit; null disables that metric. No hidden defaults.
public readonly record struct SimilarityQueryPolicy(
    int? D64Radius, int? P63Radius, int? P255Radius, int Limit);

public readonly record struct SimilarityDistances(int D64, int P63, int P255);

public readonly record struct SimilarityCandidate(
    long AssetId, long SourceRevision, SimilarityDistances Distances,
    int NormalizedRank, int MatchedMetrics);

// Value-type specializations keep the first-page hot loop independent of
// cursor bookkeeping, while both paths share the exact same scan and ordering.
internal readonly struct SimilarityFirstPage { }
internal readonly struct SimilarityAfterPage { }

public sealed record SimilarityCandidateResult(
    long MatchCount, IReadOnlyList<SimilarityCandidate> Candidates)
{
    public long SkippedCount { get; init; }
    public bool HasMore => MatchCount > SkippedCount + Candidates.Count;
    public SimilarityCandidate? NextAfter => HasMore && Candidates.Count != 0 ? Candidates[^1] : null;
}

/// <summary>
/// CPU-only bounded top-K scan. No persistent state, source I/O, cache,
/// filesystem changes, inferred parentage, or exact-duplicate assertions.
/// Completeness is relative to the supplied eligible rows, not the library.
/// The caller must report missing/stale/unsupported rows separately.
/// </summary>
public static class SimilarityCandidateSearch
{
    // Provisional per-session safety caps, not a limit on catalog size.
    public const int MaxRows = 400_000;
    public const int MaxResults = 256;
    private const int RankScale = 64 * 63 * 255;

    public static SimilarityCandidateResult Search(
        ReadOnlySpan<SimilarityCandidateRow> rows,
        long queryAssetId,
        SimilarityFingerprint query,
        SimilarityQueryPolicy policy,
        CancellationToken cancellationToken = default) =>
        Search(rows, queryAssetId, query, policy, null, cancellationToken);

    public static SimilarityCandidateResult Search(
        ReadOnlySpan<SimilarityCandidateRow> rows,
        long queryAssetId,
        SimilarityFingerprint query,
        SimilarityQueryPolicy policy,
        SimilarityCandidate? after,
        CancellationToken cancellationToken = default) =>
        after is { } cursor
            ? Scan<SimilarityAfterPage>(rows, queryAssetId, query, policy, cursor, cancellationToken)
            : Scan<SimilarityFirstPage>(rows, queryAssetId, query, policy, default, cancellationToken);

    private static SimilarityCandidateResult Scan<TPage>(
        ReadOnlySpan<SimilarityCandidateRow> rows, long queryAssetId, SimilarityFingerprint query,
        SimilarityQueryPolicy policy, SimilarityCandidate after, CancellationToken cancellationToken)
        where TPage : struct
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(queryAssetId);
        if (rows.Length > MaxRows)
            throw new ArgumentOutOfRangeException(nameof(rows), "Explicit session row budget exceeded.");
        if (!query.IsCanonical)
            throw new ArgumentException("Noncanonical fingerprint padding.", nameof(query));
        if (policy.Limit is < 1 or > MaxResults ||
            !ValidRadius(policy.D64Radius, 64) ||
            !ValidRadius(policy.P63Radius, 63) ||
            !ValidRadius(policy.P255Radius, 255) ||
            (policy.D64Radius is null && policy.P63Radius is null && policy.P255Radius is null))
            throw new ArgumentOutOfRangeException(nameof(policy), "Invalid explicit candidate policy.");

        // A disabled radius is less than every valid Hamming distance.
        int r64 = policy.D64Radius ?? -1, r63 = policy.P63Radius ?? -1, r255 = policy.P255Radius ?? -1;
        var queue = new PriorityQueue<SimilarityCandidate, (int, int, int, int, long)>(policy.Limit);
        long lastId = 0, count = 0, skipped = 0;
        bool hasCursor = typeof(TPage) == typeof(SimilarityAfterPage);
        bool cursorFound = !hasCursor;
        var afterPriority = hasCursor ? Priority(after.NormalizedRank, after.Distances, after.AssetId) : default;
        for (int i = 0; i < rows.Length; i++)
        {
            if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            var row = rows[i];
            if (row.AssetId <= lastId || row.SourceRevision <= 0 || !row.Fingerprint.IsCanonical)
                throw new ArgumentException("Rows must be canonical, current-revision candidates in strictly increasing positive asset-ID order.", nameof(rows));
            lastId = row.AssetId;
            if (row.AssetId == queryAssetId) continue;

            var d = DistancesCanonical(query, row.Fingerprint);
            int rank = int.MaxValue;
            int matched = 0;
            if (d.D64 <= r64)
            { rank = Math.Min(rank, d.D64 * (RankScale / 64)); matched |= 1; }
            if (d.P63 <= r63)
            { rank = Math.Min(rank, d.P63 * (RankScale / 63)); matched |= 2; }
            if (d.P255 <= r255)
            { rank = Math.Min(rank, d.P255 * (RankScale / 255)); matched |= 4; }
            if (matched == 0) continue;
            count++;
            var candidate = new SimilarityCandidate(row.AssetId, row.SourceRevision, d, rank, matched);

            // Negative tuple: the lexicographically worst candidate is the
            // min-heap root. Only enabled, matched metrics affect normalized
            // rank; remaining raw distances are deterministic tie-breaks.
            var priority = Priority(rank, d, row.AssetId);
            if (hasCursor && priority.CompareTo(afterPriority) >= 0)
            {
                skipped++;
                if (candidate == after) cursorFound = true;
                continue;
            }
            if (queue.Count < policy.Limit) queue.Enqueue(candidate, priority);
            else if (queue.TryPeek(out _, out var worst) && priority.CompareTo(worst) > 0)
            {
                queue.Dequeue();
                queue.Enqueue(candidate, priority);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!cursorFound)
            throw new InvalidOperationException("Candidate page cursor is no longer eligible.");
        var result = new SimilarityCandidate[queue.Count];
        for (int i = result.Length - 1; i >= 0; i--) result[i] = queue.Dequeue();
        return new(count, Array.AsReadOnly(result)) { SkippedCount = skipped };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int, int, int, int, long) Priority(int rank, SimilarityDistances distances, long id) =>
        (-rank, -distances.P255, -distances.P63, -distances.D64, -id);

    private static bool ValidRadius(int? radius, int max) =>
        radius is null || (radius.Value >= 0 && radius.Value <= max);

    public static SimilarityDistances Distances(SimilarityFingerprint a, SimilarityFingerprint b)
    {
        if (!a.IsCanonical || !b.IsCanonical)
            throw new ArgumentException("Noncanonical fingerprint padding.");
        return DistancesCanonical(a, b);
    }

    // Scan has already validated the query and each row's canonical padding.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SimilarityDistances DistancesCanonical(SimilarityFingerprint a, SimilarityFingerprint b) =>
        new(
            BitOperations.PopCount(a.D64 ^ b.D64),
            BitOperations.PopCount(a.P63 ^ b.P63),
            BitOperations.PopCount(a.P255A ^ b.P255A) +
            BitOperations.PopCount(a.P255B ^ b.P255B) +
            BitOperations.PopCount(a.P255C ^ b.P255C) +
            BitOperations.PopCount(a.P255D ^ b.P255D));
}
