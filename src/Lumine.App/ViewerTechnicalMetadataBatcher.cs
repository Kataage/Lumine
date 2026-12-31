using System.Diagnostics;
using System.Runtime.CompilerServices;
using Lumine.Library;

namespace Lumine.App;

/// <summary>
/// Bounded, per-LibraryService coordination for background thumbnail metadata.
/// Interactive and foreground thumbnail writes deliberately bypass this queue:
/// they retain the existing direct, synchronous-on-request persistence path.
/// </summary>
internal readonly record struct ViewerTechnicalMetadataBatchDiagnostics(
    long CommittedBatches,
    long BatchedRows,
    long AcceptedBatchedRows,
    long QueuedWrites,
    long SingleWriteCommits,
    long RejectedWrites,
    long CanceledBeforeWrite,
    long FailedGroups,
    long PeakPendingQueueDepth,
    long CompletedWriteLatencyTicks,
    long MaxCompletedWriteLatencyTicks,
    long[] CompletedWriteLatencyBuckets,
    long BatchGroups2To8Rows,
    long BatchGroups9To32Rows,
    long BatchGroups33To64Rows,
    long QueuedToSqliteServiceTicks,
    long MaxQueuedToSqliteServiceTicks,
    long QueuedToSqliteServiceSamples,
    long SqliteServiceDurationTicks,
    long MaxSqliteServiceDurationTicks,
    long SqliteServiceCalls,
    long BatchedCommitDurationTicks,
    long MaxBatchedCommitDurationTicks,
    long BatchedCommitSamples,
    long PromotedQueuedWrites,
    long PromotedQueueOvertakes);

/// <summary>
/// Fixed memory, exclusive millisecond buckets for successful post-COMMIT
/// background writes. Estimates are upper bounds, not exact percentiles.
/// </summary>
internal static class ViewerTechnicalMetadataLatencyHistogram
{
    internal static readonly int[] UpperBoundsMs =
        [2, 5, 10, 20, 50, 100, 250, 500, 1000];

    internal static int BucketIndex(TimeSpan elapsed)
    {
        var milliseconds = elapsed.TotalMilliseconds;
        for (var index = 0; index < UpperBoundsMs.Length; index++)
        {
            if (milliseconds <= UpperBoundsMs[index])
            {
                return index;
            }
        }

        return UpperBoundsMs.Length;
    }

    internal static string PercentileUpperBoundMs(
        IReadOnlyList<long> exclusiveBuckets,
        int percentile)
    {
        ArgumentNullException.ThrowIfNull(exclusiveBuckets);
        ArgumentOutOfRangeException.ThrowIfLessThan(percentile, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(percentile, 100);
        if (exclusiveBuckets.Count != UpperBoundsMs.Length + 1)
        {
            throw new ArgumentException(
                "The latency histogram bucket count is invalid.",
                nameof(exclusiveBuckets));
        }

        long total = 0;
        foreach (var count in exclusiveBuckets)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            total = checked(total + count);
        }

        if (total == 0)
        {
            return "no_samples";
        }

        var rank = (long)Math.Ceiling(total * (percentile / 100d));
        long cumulative = 0;
        for (var index = 0; index < exclusiveBuckets.Count; index++)
        {
            cumulative += exclusiveBuckets[index];
            if (cumulative >= rank)
            {
                return index == UpperBoundsMs.Length
                    ? "over_1000"
                    : UpperBoundsMs[index].ToString(
                        System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        throw new InvalidOperationException(
            "Latency histogram rank exceeded the recorded sample count.");
    }
}

internal sealed class ViewerTechnicalMetadataBatcher : IAsyncDisposable
{
    private const int MaxQueuedWrites = 128;
    private static readonly ConditionalWeakTable<
        LibraryService, ViewerTechnicalMetadataBatcher> Writers = new();

    private readonly LibraryService _library;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _slots = new(MaxQueuedWrites, MaxQueuedWrites);
    private readonly Queue<PendingWrite> _pending = new();
    private bool _draining;
    private int _activeCalls;
    private TaskCompletionSource? _retirement;
    private int _activeSqliteService;
    private long _committedBatches;
    private long _batchedRows;
    private long _acceptedBatchedRows;
    private long _queuedWrites;
    private long _singleWriteCommits;
    private long _rejectedWrites;
    private long _canceledBeforeWrite;
    private long _failedGroups;
    private int _peakPendingDepth;
    private long _completedWriteLatencyTicks;
    private long _maxCompletedWriteLatencyTicks;
    private readonly long[] _completedWriteLatencyBuckets =
        new long[ViewerTechnicalMetadataLatencyHistogram.UpperBoundsMs.Length + 1];
    private long _batchGroups2To8;
    private long _batchGroups9To32;
    private long _batchGroups33To64;
    private long _queuedToSqliteServiceTicks;
    private long _maxQueuedToSqliteServiceTicks;
    private long _queuedToSqliteServiceSamples;
    private long _sqliteServiceDurationTicks;
    private long _maxSqliteServiceDurationTicks;
    private long _sqliteServiceCalls;
    private long _batchedCommitDurationTicks;
    private long _maxBatchedCommitDurationTicks;
    private long _batchedCommitSamples;
    private long _promotedQueuedWrites;
    private long _promotedQueueOvertakes;

    private ViewerTechnicalMetadataBatcher(LibraryService library) =>
        _library = library;

    internal static ViewerTechnicalMetadataBatcher For(LibraryService library)
    {
        ArgumentNullException.ThrowIfNull(library);
        return Writers.GetValue(
            library,
            static key => new ViewerTechnicalMetadataBatcher(key));
    }

    // Owner invokes this only after all Viewer/pipeline producers join.
    // A caller cancelled while waiting for COMMIT is not a drained queue.
    internal static ValueTask RetireForAsync(LibraryService library) =>
        Writers.TryGetValue(library, out var writer)
            ? writer.DisposeAsync()
            : ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _retirement ??= new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            CompleteRetirementIfIdleLocked();
            return new ValueTask(_retirement.Task);
        }
    }

    private void CompleteRetirementIfIdleLocked()
    {
        if (_retirement is null || _retirement.Task.IsCompleted
            || _activeCalls != 0 || _draining || _pending.Count != 0)
            return;

        _slots.Dispose();
        _retirement.TrySetResult();
    }

    // Numeric observation used to distinguish a blocked active COMMIT
    // from a merely queued/cancelled request in the lifecycle regression.
    internal bool HasActiveSqliteService =>
        Volatile.Read(ref _activeSqliteService) != 0;

    internal ViewerTechnicalMetadataBatchDiagnostics Diagnostics =>
        new(
            Interlocked.Read(ref _committedBatches),
            Interlocked.Read(ref _batchedRows),
            Interlocked.Read(ref _acceptedBatchedRows),
            Interlocked.Read(ref _queuedWrites),
            Interlocked.Read(ref _singleWriteCommits),
            Interlocked.Read(ref _rejectedWrites),
            Interlocked.Read(ref _canceledBeforeWrite),
            Interlocked.Read(ref _failedGroups),
            Volatile.Read(ref _peakPendingDepth),
            Interlocked.Read(ref _completedWriteLatencyTicks),
            Interlocked.Read(ref _maxCompletedWriteLatencyTicks),
            SnapshotLatencyBuckets(),
            Interlocked.Read(ref _batchGroups2To8),
            Interlocked.Read(ref _batchGroups9To32),
            Interlocked.Read(ref _batchGroups33To64),
            Interlocked.Read(ref _queuedToSqliteServiceTicks),
            Interlocked.Read(ref _maxQueuedToSqliteServiceTicks),
            Interlocked.Read(ref _queuedToSqliteServiceSamples),
            Interlocked.Read(ref _sqliteServiceDurationTicks),
            Interlocked.Read(ref _maxSqliteServiceDurationTicks),
            Interlocked.Read(ref _sqliteServiceCalls),
            Interlocked.Read(ref _batchedCommitDurationTicks),
            Interlocked.Read(ref _maxBatchedCommitDurationTicks),
            Interlocked.Read(ref _batchedCommitSamples),
            Interlocked.Read(ref _promotedQueuedWrites),
            Interlocked.Read(ref _promotedQueueOvertakes));

    /// <summary>
    /// Completing the task means SQLite COMMIT has finished, not that the work
    /// was merely enqueued. Canceled entries are discarded before beginning
    /// the next transaction; individual cancel tokens cannot abort a group
    /// containing independent background thumbnail requests.
    /// </summary>
    internal Task<bool> WriteAsync(
        long libraryId,
        TechnicalMetadataBatchItem item,
        CancellationToken cancellationToken) =>
        WriteAsync(libraryId, item, default, cancellationToken);

    internal async Task<bool> WriteAsync(
        long libraryId,
        TechnicalMetadataBatchItem item,
        CancellationToken foregroundPromotionToken,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_retirement is not null, this);
            _activeCalls++;
        }
        try
        {
            // Unlike an unbounded channel, this gates even callers waiting for
            // scheduling capacity and never launches one Task.Run per image.
            await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            var pending = new PendingWrite(
                libraryId, item, foregroundPromotionToken, cancellationToken);
            try
            {
                lock (_gate)
                {
                    _pending.Enqueue(pending);
                    Interlocked.Increment(ref _queuedWrites);
                    _peakPendingDepth = Math.Max(
                        _peakPendingDepth, _pending.Count);
                    if (!_draining)
                    {
                        _draining = true;
                        // This worker owns all accepted queue positions, including
                        // later callers. An individual caller cannot cancel its
                        // startup or strand other queued writes.
                        _ = Task.Run(DrainAsync, CancellationToken.None);
                    }
                }
            }
            catch
            {
                _slots.Release();
                throw;
            }

            return await pending.Completion.Task.WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _activeCalls--;
                CompleteRetirementIfIdleLocked();
            }
        }
    }

    private async Task DrainAsync()
    {
        // Give concurrent background thumbnail completions a short coalescing
        // window without adding any delay to foreground/interactive rendering.
        await Task.Delay(2).ConfigureAwait(false);

        while (true)
        {
            List<PendingWrite> selected = [];
            lock (_gate)
            {
                if (_pending.Count == 0)
                {
                    _draining = false;
                    CompleteRetirementIfIdleLocked();
                    return;
                }

                // A prefetch may become visible *after* metadata ownership
                // election. Reorder only entries still in the queue. The
                // dequeued/active transaction keeps its original ownership.
                // Normal entries retain their FIFO order, and a promoted
                // group does not include unrelated background rows.
                PendingWrite? firstPromoted = null;
                foreach (var pending in _pending)
                {
                    if (pending.IsPromoted)
                    {
                        firstPromoted = pending;
                        break;
                    }
                }

                if (firstPromoted is not null)
                {
                    var queued = _pending.Count;
                    var deferred = 0;
                    for (var index = 0; index < queued; index++)
                    {
                        var pending = _pending.Dequeue();
                        if (selected.Count < LibraryRepository.MaxTechnicalMetadataBatchSize
                            && pending.LibraryId == firstPromoted.LibraryId
                            && pending.IsPromoted)
                        {
                            selected.Add(pending);
                            Interlocked.Increment(ref _promotedQueuedWrites);
                            Interlocked.Add(ref _promotedQueueOvertakes, deferred);
                        }
                        else
                        {
                            _pending.Enqueue(pending);
                            deferred++;
                        }
                    }
                }

                // A promotion might be cancelled by the caller between
                // observation and selection. Ordinary dequeue then still
                // makes progress and retires all cancelled queue positions.
                if (selected.Count == 0)
                {
                    var libraryId = _pending.Peek().LibraryId;
                    while (selected.Count < LibraryRepository.MaxTechnicalMetadataBatchSize
                           && _pending.Count > 0
                           && _pending.Peek().LibraryId == libraryId)
                    {
                        selected.Add(_pending.Dequeue());
                    }
                }
            }

            try
            {
                var live = new List<PendingWrite>(selected.Count);
                foreach (var pending in selected)
                {
                    if (pending.CancellationToken.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref _canceledBeforeWrite);
                        pending.Completion.TrySetCanceled(pending.CancellationToken);
                    }
                    else
                    {
                        live.Add(pending);
                    }
                }

                if (live.Count != 0)
                    Volatile.Write(ref _activeSqliteService, 1);

                if (live.Count == 1)
                {
                    var one = live[0];
                    var item = one.Item;
                    var sqliteStarted = Stopwatch.GetTimestamp();
                    var updated = await _library.UpdateTechnicalMetadataAsync(
                        one.LibraryId,
                        item.AssetId,
                        item.ExpectedSourceRevision,
                        item.ExpectedFileSize,
                        item.ExpectedModifiedAtUtcTicks,
                        item.Metadata).ConfigureAwait(false);
                    if (updated)
                    {
                        Interlocked.Increment(ref _singleWriteCommits);
                    }
                    RecordSuccessfulSqliteServiceTiming(live, sqliteStarted);
                    RecordCompletedWrite(one, updated);
                    one.Completion.TrySetResult(updated);
                }
                else if (live.Count > 1)
                {
                    var items = live.Select(static write => write.Item).ToArray();
                    var sqliteStarted = Stopwatch.GetTimestamp();
                    var batchResult = await _library.UpdateTechnicalMetadataBatchMeasuredAsync(
                        live[0].LibraryId,
                        items).ConfigureAwait(false);
                    var results = batchResult.Results;

                    if (results.Count != live.Count)
                    {
                        throw new InvalidOperationException(
                            "SQLite technical metadata batch returned a mismatched result count.");
                    }

                    RecordSuccessfulSqliteServiceTiming(live, sqliteStarted);
                    Interlocked.Add(ref _batchedCommitDurationTicks,
                        batchResult.CommitTicks);
                    Interlocked.Increment(ref _batchedCommitSamples);
                    ObserveMax(ref _maxBatchedCommitDurationTicks,
                        batchResult.CommitTicks);
                    Interlocked.Increment(ref _committedBatches);
                    Interlocked.Add(ref _batchedRows, results.Count);
                    // The guarded transaction COMMIT can succeed while one
                    // or more stale-source records are explicitly rejected.
                    // Count accepted rows separately from attempted rows.
                    var acceptedRows = 0L;
                    foreach (var accepted in results)
                    {
                        if (accepted)
                        {
                            acceptedRows++;
                        }
                    }
                    Interlocked.Add(ref _acceptedBatchedRows, acceptedRows);
                    if (results.Count <= 8)
                    {
                        Interlocked.Increment(ref _batchGroups2To8);
                    }
                    else if (results.Count <= 32)
                    {
                        Interlocked.Increment(ref _batchGroups9To32);
                    }
                    else
                    {
                        Interlocked.Increment(ref _batchGroups33To64);
                    }
                    for (var index = 0; index < live.Count; index++)
                    {
                        RecordCompletedWrite(live[index], results[index]);
                        live[index].Completion.TrySetResult(results[index]);
                    }
                }
            }
            catch (Exception exception)
            {
                Interlocked.Increment(ref _failedGroups);
                foreach (var pending in selected)
                {
                    pending.Completion.TrySetException(exception);
                }
            }
            finally
            {
                Volatile.Write(ref _activeSqliteService, 0);
                // Every accepted queue position is returned even after
                // SQLite exception, cancellation, or a conflicting revision.
                foreach (var _ in selected)
                {
                    _slots.Release();
                }
            }

            // Background metadata commits must not monopolize the scheduler
            // while a foreground image request is ready.
            await Task.Yield();
        }
    }

    /// <summary>
    /// Separately capture time admitted writes spent awaiting a SQLite
    /// service call, and the actual async repository service-call wall time.
    /// Failed groups and pre-write cancellations have no completed sample.
    /// A service call includes connection/transaction/continuation overhead:
    /// this is deliberately NOT advertised as raw SQL COMMIT duration.
    /// </summary>
    private void RecordSuccessfulSqliteServiceTiming(
        IReadOnlyList<PendingWrite> selected,
        long serviceStarted)
    {
        var duration = Stopwatch.GetElapsedTime(serviceStarted).Ticks;
        Interlocked.Add(ref _sqliteServiceDurationTicks, duration);
        Interlocked.Increment(ref _sqliteServiceCalls);
        ObserveMax(ref _maxSqliteServiceDurationTicks, duration);

        foreach (var pending in selected)
        {
            var waitTicks = Stopwatch.GetElapsedTime(
                pending.AdmittedAtTimestamp, serviceStarted).Ticks;
            Interlocked.Add(ref _queuedToSqliteServiceTicks, waitTicks);
            Interlocked.Increment(ref _queuedToSqliteServiceSamples);
            ObserveMax(ref _maxQueuedToSqliteServiceTicks, waitTicks);
        }
    }

    private static void ObserveMax(ref long maximum, long next)
    {
        long observed;
        while ((observed = Interlocked.Read(ref maximum)) < next)
        {
            if (Interlocked.CompareExchange(
                    ref maximum, next, observed) == observed)
            {
                break;
            }
        }
    }

    private void RecordCompletedWrite(PendingWrite pending, bool accepted)
    {
        // The clock starts when the request is admitted to the bounded
        // background queue and ends only after SQLite COMMIT has returned.
        // This is production-path wall time (including scheduling), not a
        // pure SQLite COMMIT or a first-raster measurement.
        var elapsedTicks = Stopwatch.GetElapsedTime(
            pending.AdmittedAtTimestamp).Ticks;
        Interlocked.Add(ref _completedWriteLatencyTicks, elapsedTicks);
        Interlocked.Increment(ref _completedWriteLatencyBuckets[
            ViewerTechnicalMetadataLatencyHistogram.BucketIndex(
                TimeSpan.FromTicks(elapsedTicks))]);
        if (!accepted)
        {
            Interlocked.Increment(ref _rejectedWrites);
        }

        long observed;
        while ((observed = Interlocked.Read(
                   ref _maxCompletedWriteLatencyTicks)) < elapsedTicks)
        {
            if (Interlocked.CompareExchange(
                    ref _maxCompletedWriteLatencyTicks,
                    elapsedTicks,
                    observed) == observed)
            {
                break;
            }
        }
    }

    private long[] SnapshotLatencyBuckets()
    {
        // No allocation or per-write log line on the production hot path;
        // only the infrequent diagnostics snapshot makes this small copy.
        var snapshot = new long[_completedWriteLatencyBuckets.Length];
        for (var index = 0; index < snapshot.Length; index++)
        {
            snapshot[index] = Interlocked.Read(
                ref _completedWriteLatencyBuckets[index]);
        }

        return snapshot;
    }

    private sealed class PendingWrite(
        long libraryId,
        TechnicalMetadataBatchItem item,
        CancellationToken foregroundPromotionToken,
        CancellationToken cancellationToken)
    {
        public long LibraryId { get; } = libraryId;
        public TechnicalMetadataBatchItem Item { get; } = item;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public CancellationToken ForegroundPromotionToken { get; } = foregroundPromotionToken;
        public bool IsPromoted =>
            ForegroundPromotionToken.IsCancellationRequested
            && !CancellationToken.IsCancellationRequested;
        public long AdmittedAtTimestamp { get; } = Stopwatch.GetTimestamp();
        public TaskCompletionSource<bool> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
