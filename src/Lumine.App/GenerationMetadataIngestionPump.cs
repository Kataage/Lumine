using System.Diagnostics;
using Lumine.Library;

namespace Lumine.App;

internal enum GenerationIngestionSliceStatus
{
    Progress, SweepCompleted, Paused, Busy
}

internal readonly record struct GenerationIngestionSlice(
    GenerationIngestionSliceStatus Status, long Horizon, long AfterId,
    int Scanned, int Attempted, int Stored, int Skipped, int Deferred,
    long MetadataBytesRead, TimeSpan Elapsed)
{
    internal bool UsedScopedWindow { get; init; }
}

// One owner, one page and one in-flight extraction. A finite catalog sweep
// replaces a durable or unbounded per-asset queue. A deferred candidate is
// revisited next sweep, never retried in a tight loop.
internal sealed class GenerationMetadataIngestionPump(
    LibraryRepository repository, GenerationMetadataCoordinator coordinator, long? libraryId = null,
    bool adaptiveDiscovery = false, bool cooperativeCandidate = false,
    Action<GenerationIngestionPhase, double>? observePhase = null, bool adaptiveScopedDiscovery = false)
{
    internal const int SlicePageSize = 8;
    internal const int SparseDiscoveryPageSize = LibraryRepository.MaxGenerationMetadataDiscoveryPageSize;
    internal static readonly TimeSpan SoftSliceBudget = TimeSpan.FromMilliseconds(100);
    internal static readonly TimeSpan BetweenSlices = TimeSpan.FromMilliseconds(25);
    internal static readonly TimeSpan PausedDelay = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan BetweenSweeps = TimeSpan.FromSeconds(60);

    // Single-flight admission only: callers never wait on this gate.
    private int _running;
    private long? _horizon;
    private long _afterId;
    private bool _wideNext;
    private int _emptyWidePages;

    // Historical diagnostic comparison only; not the selected product policy.
    // Density is the previous bounded page's actual active share, not a catalog COUNT.
    internal static bool NextScopedWindow(bool previous, GenerationMetadataDiscoveryPage page) =>
        page.Scanned == 0 ? previous : page.Matched * 4 <= page.Scanned ? true :
        page.Matched * 2 >= page.Scanned ? false : previous;

    // Conservative candidate: narrow queries never materialize a window.
    // Require two full empty wide pages before joining only matching rows.
    // Reset on any match, partial page or narrow read; no extra SQL or count.
    internal static int NextEmptyWidePages(int previous,int pageSize,GenerationMetadataDiscoveryPage page) =>
        pageSize == SparseDiscoveryPageSize && page.Scanned == pageSize && page.Matched == 0
            ? Math.Min(2,previous+1) : 0;

    internal static bool UseConservativeWindow(int emptyWidePages,int pageSize) =>
        pageSize == SparseDiscoveryPageSize && emptyWidePages >= 2;

    // The owner supplies a cheap thread-safe predicate. Do not start a new
    // file operation while foreground work is active. An in-flight synchronous
    // SQLite operation cannot be preempted; the budget is cooperative, not an SLA.
    internal async Task<GenerationIngestionSlice> RunSliceAsync(
        Func<bool> canRun, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(canRun);
        token.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            token.ThrowIfCancellationRequested();
            return new(GenerationIngestionSliceStatus.Busy, 0, 0, 0, 0, 0, 0, 0, 0, TimeSpan.Zero);
        }
        try
        {
            return await Task.Run(() => RunCoreAsync(canRun, token), token).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private async Task<GenerationIngestionSlice> RunCoreAsync(Func<bool> canRun, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        int scanned = 0, attempted = 0, stored = 0, skipped = 0, deferred = 0;
        long bytes = 0;
        bool usedWindow = false;
        GenerationIngestionSlice Result(GenerationIngestionSliceStatus status) =>
            new(status, _horizon ?? 0, _afterId, scanned, attempted, stored, skipped, deferred,
                bytes, Stopwatch.GetElapsedTime(started)) { UsedScopedWindow = usedWindow };
        if (!canRun()) return Result(GenerationIngestionSliceStatus.Paused);
        token.ThrowIfCancellationRequested();
        _horizon ??= await repository.GetGenerationMetadataDiscoveryHorizonAsync(token).ConfigureAwait(false);
        // Opt-in comparison: only widen after a page with no in-scope work.
        // On a candidate page fall back to eight rows next time; do not retain
        // a page/queue across slices. Cursor stays at last processed candidate.
        int pageSize = adaptiveDiscovery && _wideNext ? SparseDiscoveryPageSize : SlicePageSize;
        GenerationMetadataDiscoveryPage page;
        if(adaptiveScopedDiscovery && libraryId is { } activeLibrary)
        {
            usedWindow = UseConservativeWindow(_emptyWidePages,pageSize);
            page = await repository.DiscoverScopedGenerationMetadataAsync(activeLibrary, _afterId,
                _horizon.Value, pageSize, usedWindow, token).ConfigureAwait(false);
            _emptyWidePages = NextEmptyWidePages(_emptyWidePages,pageSize,page);
        }
        else
            page = await repository.DiscoverGenerationMetadataAsync(_afterId, _horizon.Value,
                pageSize, token).ConfigureAwait(false);
        observePhase?.Invoke(GenerationIngestionPhase.Discovery, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        scanned = page.Scanned;
        _wideNext = adaptiveDiscovery && !page.Items.Any(item =>
            libraryId is null || item.Source.LibraryId == libraryId.Value);
        foreach (var item in page.Items)
        {
            token.ThrowIfCancellationRequested();
            // The product preview processes only the attached runtime's synced
            // library. The fixed global ID horizon still bounds discovery work.
            if (libraryId is { } scope && item.Source.LibraryId != scope) continue;
            if (!canRun()) return Result(GenerationIngestionSliceStatus.Paused);
            // Permit at least one candidate per active slice to guarantee
            // progress even when discovery itself exceeded the soft budget.
            if (attempted >= SlicePageSize ||
                (attempted > 0 && Stopwatch.GetElapsedTime(started) >= SoftSliceBudget))
                return Result(GenerationIngestionSliceStatus.Progress);
            GenerationMetadataLoadResult outcome;
            try
            {
                outcome = await coordinator.LoadDiscoveredAsync(item, token: token,
                    canContinue: cooperativeCandidate ? canRun : null, observePhase: observePhase).ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                // A document exceeding persistence validation/bounds is not a
                // stable Missing result. Avoid blocking the entire sweep on it.
                token.ThrowIfCancellationRequested();
                attempted++;
                deferred++;
                _afterId = item.Source.AssetId;
                continue;
            }
            attempted++;
            bytes += outcome.MetadataBytesRead;
            if (outcome.Status == GenerationMetadataLoadStatus.ForegroundPaused)
                return Result(GenerationIngestionSliceStatus.Paused);
            if (outcome.Status == GenerationMetadataLoadStatus.Busy)
                return Result(GenerationIngestionSliceStatus.Busy);
            if (outcome.Status == GenerationMetadataLoadStatus.Stored) stored++;
            else if (outcome.Status is GenerationMetadataLoadStatus.NoWork or GenerationMetadataLoadStatus.Cached) skipped++;
            else deferred++;
            // Advance only after a non-busy, non-paused result. Cancellation/exception
            // before this point leaves the item eligible on the next slice.
            _afterId = item.Source.AssetId;
        }
        _afterId = page.NextAfterId;
        if (!page.Completed) return Result(GenerationIngestionSliceStatus.Progress);
        var completed = Result(GenerationIngestionSliceStatus.SweepCompleted);
        _horizon = null;
        _afterId = 0;
        _wideNext = false;
        _emptyWidePages = 0;
        return completed;
    }

    internal static TimeSpan RecommendedDelay(GenerationIngestionSliceStatus status) => status switch
    {
        GenerationIngestionSliceStatus.SweepCompleted => BetweenSweeps,
        GenerationIngestionSliceStatus.Paused or GenerationIngestionSliceStatus.Busy => PausedDelay,
        _ => BetweenSlices
    };
}
