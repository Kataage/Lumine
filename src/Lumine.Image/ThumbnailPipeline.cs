using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace Lumine.Image;

// Sampled on demand to distinguish queued thumbnail work from active generation.
public readonly record struct ThumbnailPipelineQueueSnapshot(
    int InteractiveQueued,
    int ForegroundQueued,
    int BackgroundQueued,
    int ActiveWorkers);

// No source paths or names; visible only in owner acceptance diagnostics.
public readonly record struct ThumbnailActiveWorkSnapshot(
    long AssetId,
    ThumbnailPriority Priority,
    ThumbnailWorkPhase Phase,
    bool BorrowedInteractiveWorker,
    bool CancellationRequested,
    double AgeMilliseconds,
    double SourceMiB);

public sealed class ThumbnailPipeline : IAsyncDisposable
{
    private readonly ThumbnailGenerator _generator;
    private readonly ThumbnailCacheMaintenance? _maintenance;
    private readonly object _queueGate = new();
    private readonly Queue<WorkItem> _interactive = new();
    private readonly Queue<WorkItem> _foreground = new();
    private readonly Queue<WorkItem> _background = new();
    private readonly SemaphoreSlim _queuedItems = new(0);
    private readonly SemaphoreSlim _interactiveQueuedItems = new(0);
    private readonly Dictionary<int, ActiveWorkState> _activeByWorker = [];
    private CancellationTokenSource? _interactiveLoanCancellation;
    private static readonly TimeSpan InteractiveBorrowProbe =
        TimeSpan.FromMilliseconds(100);
    private readonly SemaphoreSlim _queueSlots;
    private readonly SemaphoreSlim _interactiveQueueSlots;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task[] _workers;
    private int _activeWorkItems;
    private int _admissionsInFlight;
    private TaskCompletionSource? _admissionsDrained;
    private bool _disposed;

    public ThumbnailPipeline(
        ThumbnailCache cache,
        ThumbnailPipelineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(cache);

        options ??= new ThumbnailPipelineOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.WorkerCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.QueueCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            options.InteractiveQueueCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxForegroundBurst);
        if (options.CacheMaintenanceQuietPeriod < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.CacheMaintenanceQuietPeriod,
                "Cache maintenance quiet period cannot be negative.");
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            options.EncodedMemoryByteLimit);

        WorkerCount = options.WorkerCount;
        QueueCapacity = options.QueueCapacity;
        InteractiveQueueCapacity =
            options.InteractiveQueueCapacity;
        MaxForegroundBurst = options.MaxForegroundBurst;
        StorageMode = options.StorageMode;
        EncodedMemoryByteLimit = options.EncodedMemoryByteLimit;
        _queueSlots =
            new SemaphoreSlim(
                options.QueueCapacity,
                options.QueueCapacity);
        _interactiveQueueSlots =
            new SemaphoreSlim(
                options.InteractiveQueueCapacity,
                options.InteractiveQueueCapacity);
        _generator = new ThumbnailGenerator(
            cache,
            options.StorageMode,
            options.EncodedMemoryByteLimit,
            options.MemoryObservationEpoch,
            options.CanReuseSessionObservation);
        _maintenance = options.StorageMode == ThumbnailStorageMode.PersistentDisk
            ? new ThumbnailCacheMaintenance(
                cache,
                options.CacheMaintenanceQuietPeriod)
            : null;

        // #634: do not let an ordinary visible PNG decode occupy the
        // last worker while an Interactive target waits for 874ms.
        // Reserve capacity INSIDE the existing native worker budget.
        ReservedInteractiveWorkers = options.WorkerCount >= 4 ? 1 : 0;
        _workers = Enumerable.Range(0, options.WorkerCount)
            .Select(index => Task.Run(() => WorkerLoopAsync(
                index,
                interactiveOnly: index < ReservedInteractiveWorkers)))
            .ToArray();
    }

    public int WorkerCount { get; }

    // Zero for constrained 1-3-worker configurations; never an extra worker.
    public int ReservedInteractiveWorkers { get; }

    public int QueueCapacity { get; }

    public int InteractiveQueueCapacity { get; }

    public int MaxForegroundBurst { get; }

    public ThumbnailStorageMode StorageMode { get; }

    public long EncodedMemoryByteLimit { get; }

    public long MemoryObservationEpoch => _generator.MemoryObservationEpoch;

    public ThumbnailMemoryCacheStats MemoryCacheStats =>
        _generator.MemoryCacheStats;

    public ThumbnailDiagnosticsSnapshot Diagnostics =>
        _generator.SnapshotDiagnostics();

    public ThumbnailPipelineQueueSnapshot QueueSnapshot
    {
        get
        {
            lock (_queueGate)
            {
                return new ThumbnailPipelineQueueSnapshot(
                    _interactive.Count,
                    _foreground.Count,
                    _background.Count,
                    _activeWorkItems);
            }
        }
    }

    public ThumbnailCacheMaintenanceDiagnosticsSnapshot MaintenanceDiagnostics =>
        _maintenance?.Diagnostics ?? default;

    // Safe snapshot of exact running native jobs, sampled only at idle.
    public IReadOnlyList<ThumbnailActiveWorkSnapshot> SnapshotActiveWork()
    {
        lock (_queueGate)
        {
            return _activeByWorker.OrderBy(static pair => pair.Key)
                .Select(static pair => new ThumbnailActiveWorkSnapshot(
                    pair.Value.Item.Source.AssetId,
                    pair.Value.Item.Priority,
                    pair.Value.Probe.Phase,
                    pair.Value.Borrowed,
                    pair.Value.Item.CancellationToken.IsCancellationRequested,
                    Stopwatch.GetElapsedTime(
                        pair.Value.StartedAtTimestamp).TotalMilliseconds,
                    pair.Value.Item.Source.FileSize / 1_048_576.0))
                .ToArray();
        }
    }

    public Task<ThumbnailResult> RequestAsync(
        ThumbnailSource source,
        ThumbnailProfile profile,
        ThumbnailPriority priority = ThumbnailPriority.Foreground,
        CancellationToken cancellationToken = default) =>
        RequestCoreAsync(source, profile, priority, default, cancellationToken);

    // This is a priority upgrade for the existing request, not a second
    // request or a cancellation signal for a native decode already running.
    public Task<ThumbnailResult> RequestPromotableBackgroundAsync(
        ThumbnailSource source,
        ThumbnailProfile profile,
        CancellationToken foregroundPromotionToken,
        CancellationToken cancellationToken = default) =>
        RequestCoreAsync(source, profile, ThumbnailPriority.Background,
            foregroundPromotionToken, cancellationToken);

    // Existing exact in-memory authority; no source/disk access or worker admission.
    public ThumbnailResult? TryGetResidentMemoryThumbnail(
        ThumbnailSource source, ThumbnailProfile profile, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        return _generator.TryGetMemoryCached(source, profile, requireObservedPath: true, cancellationToken);
    }

    private async Task<ThumbnailResult> RequestCoreAsync(
        ThumbnailSource source,
        ThumbnailProfile profile,
        ThumbnailPriority priority,
        CancellationToken foregroundPromotionToken,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var immediate =
            _generator.TryGetMemoryCached(
                source,
                profile,
                requireObservedPath: false,
                cancellationToken);
        if (immediate is not null)
        {
            return immediate;
        }

        if (_maintenance is not null)
        {
            await _maintenance.PauseForRequestAsync(
                priority is ThumbnailPriority.Interactive
                    or ThumbnailPriority.Foreground)
                .ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        CancellationTokenRegistration promotionRegistration = default;
        try
        {
            BeginAdmissionOperation();
            TaskCompletionSource<ThumbnailResult> completion;
            try
            {
                using var enqueueCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    _shutdown.Token);

                var admissionSlots =
                    priority == ThumbnailPriority.Interactive
                        ? _interactiveQueueSlots
                        : _queueSlots;

                var admissionStarted = Stopwatch.GetTimestamp();
                try
                {
                    await admissionSlots
                        .WaitAsync(enqueueCancellation.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (
                    _shutdown.IsCancellationRequested
                    && !cancellationToken.IsCancellationRequested)
                {
                    throw new ObjectDisposedException(nameof(ThumbnailPipeline));
                }

                var admissionMilliseconds =
                    Stopwatch.GetElapsedTime(admissionStarted).TotalMilliseconds;
                completion = new TaskCompletionSource<ThumbnailResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var item =
                    new WorkItem(
                        source,
                        profile,
                        priority,
                        completion,
                        CancellationToken: cancellationToken,
                        QueueAdmissionMilliseconds: admissionMilliseconds,
                        QueuedAtTimestamp: Stopwatch.GetTimestamp(),
                        ForegroundPromotionToken: foregroundPromotionToken);

                // Register before enqueue, then check the signal inside the queue
                // lock. A promotion racing either side of publication is not lost.
                // No callback or registration is allocated for ordinary requests.
                promotionRegistration = foregroundPromotionToken.CanBeCanceled
                    ? foregroundPromotionToken.UnsafeRegister(
                        static state =>
                        {
                            var registration = (ForegroundPromotionRegistration)state!;
                            registration.Pipeline.PromoteQueuedBackground(registration.Completion);
                        },
                        new ForegroundPromotionRegistration(this, completion))
                    : default;
                CancellationTokenSource? loanToPreempt = null;
                lock (_queueGate)
                {
                    if (_disposed)
                    {
                        admissionSlots.Release();
                        throw new ObjectDisposedException(nameof(ThumbnailPipeline));
                    }

                    item = item.WithForegroundPromotion();
                    switch (item.Priority)
                    {
                        case ThumbnailPriority.Interactive:
                            _interactive.Enqueue(item);
                            break;
                        case ThumbnailPriority.Foreground:
                            _foreground.Enqueue(item);
                            break;
                        case ThumbnailPriority.Background:
                            _background.Enqueue(item);
                            break;
                        default:
                            admissionSlots.Release();
                            throw new ArgumentOutOfRangeException(
                                nameof(priority),
                                priority,
                                "Unknown thumbnail priority.");
                    }

                    if (priority == ThumbnailPriority.Interactive)
                    {
                        loanToPreempt = _interactiveLoanCancellation;
                    }
                }

                // Native libvips kill callbacks must run outside the queue lock.
                if (loanToPreempt is not null)
                {
                    try
                    {
                        loanToPreempt.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The borrowed operation finished concurrently.
                    }
                    catch (AggregateException)
                    {
                        // An external native SetKill callback can fail; do not
                        // strand the queued Interactive request or its permit.
                        // The borrowed worker still owns its completion/cleanup.
                    }
                }

                if (priority == ThumbnailPriority.Interactive
                    && ReservedInteractiveWorkers > 0)
                {
                    _interactiveQueuedItems.Release();
                }
                else
                {
                    _queuedItems.Release();
                }
            }
            finally
            {
                // Admission only owns the linked shutdown token and queue
                // publication. Neither is needed while awaiting the result.
                EndAdmissionOperation();
            }

            return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Promotion is tied to the external token. Its callback checks
            // disposed under the queue lock and never accesses retired permits.
            promotionRegistration.Dispose();
        }
    }

    private void PromoteQueuedBackground(
        TaskCompletionSource<ThumbnailResult> completion)
    {
        lock (_queueGate)
        {
            if (_disposed)
            {
                return;
            }

            PromoteQueuedBackgroundCore(_background, _foreground, completion);
        }
    }

    // Called under the queue lock. Bounded single pass, preserving the
    // order of every other queued item. Both priorities share the SAME
    // admission and queued-item permits, so no permit changes are needed.
    internal static void PromoteQueuedBackgroundCore(
        Queue<WorkItem> background,
        Queue<WorkItem> foreground,
        TaskCompletionSource<ThumbnailResult> completion)
    {
        var count = background.Count;
        for (var index = 0; index < count; index++)
        {
            var pending = background.Dequeue();
            if (ReferenceEquals(pending.Completion, completion))
            {
                pending = pending.WithForegroundPromotion();
            }

            if (pending.Priority == ThumbnailPriority.Foreground)
            {
                foreground.Enqueue(pending);
            }
            else
            {
                background.Enqueue(pending);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<WorkItem>? abandoned = null;
        var ownsShutdown = false;
        Task admissionDrain = Task.CompletedTask;

        lock (_queueGate)
        {
            if (!_disposed)
            {
                _disposed = true;
                ownsShutdown = true;
                if (Volatile.Read(ref _admissionsInFlight) != 0)
                {
                    _admissionsDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    admissionDrain = _admissionsDrained.Task;
                }
                abandoned = new List<WorkItem>(
                    _interactive.Count
                    + _foreground.Count
                    + _background.Count);

                while (_interactive.TryDequeue(out var interactive))
                {
                    abandoned.Add(interactive);
                }

                while (_foreground.TryDequeue(out var foreground))
                {
                    abandoned.Add(foreground);
                }

                while (_background.TryDequeue(out var background))
                {
                    abandoned.Add(background);
                }
            }
        }

        if (!ownsShutdown)
        {
            await _disposeCompletion.Task.ConfigureAwait(false);
            return;
        }

        Exception? failure = null;
        try
        {
            if (_maintenance is not null)
            {
                await _maintenance.StopBackgroundAsync()
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        try
        {
            _shutdown.Cancel();
        }
        catch (Exception exception)
        {
            failure = CombineShutdownErrors(failure, exception);
        }

        foreach (var item in abandoned!)
        {
            try
            {
                ReleaseAdmissionSlot(item.Priority);
            }
            catch (Exception exception)
            {
                failure = CombineShutdownErrors(failure, exception);
            }
            item.Completion.TrySetException(
                new ObjectDisposedException(nameof(ThumbnailPipeline)));
        }

        try
        {
            await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            failure = CombineShutdownErrors(failure, exception);
        }

        // Workers are not the only users of admission and queue semaphores.
        // An admitted caller can still be publishing, releasing its slot,
        // or disposing its linked token after shutdown drained the queues.
        // Do not retire these objects until those callers have unwound.
        await admissionDrain.ConfigureAwait(false);

        try
        {
            if (_maintenance is not null)
            {
                await _maintenance.FinalizeAsync()
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            failure = CombineShutdownErrors(failure, exception);
        }

        _shutdown.Dispose();
        _queuedItems.Dispose();
        _interactiveQueuedItems.Dispose();
        _queueSlots.Dispose();
        _interactiveQueueSlots.Dispose();

        if (failure is not null)
        {
            _disposeCompletion.TrySetException(failure);
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        _disposeCompletion.TrySetResult();
    }

    private static Exception CombineShutdownErrors(Exception? first, Exception next) =>
        first is null ? next : new AggregateException(first, next);

    private void BeginAdmissionOperation()
    {
        lock (_queueGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Interlocked.Increment(ref _admissionsInFlight);
        }
    }

    private void EndAdmissionOperation()
    {
        // Memory-only immediate hits never enter this cold/admission scope.
        // Only the last departing caller needs to rendezvous with disposal.
        if (Interlocked.Decrement(ref _admissionsInFlight) == 0 && Volatile.Read(ref _disposed))
        {
            lock (_queueGate)
            {
                _admissionsDrained?.TrySetResult();
            }
        }
    }

    private async Task WorkerLoopAsync(
        int workerIndex,
        bool interactiveOnly)
    {
        var foregroundBurst = 0;

        while (true)
        {
            var borrowed = false;
            if (interactiveOnly)
            {
                // #634: the reserved lane must not stay idle for >10s
                // while three Foreground workers are saturated. It may
                // borrow a queued generic request during Interactive
                // quiet time; a new target preempts that native attempt.
                var gotInteractive = await _interactiveQueuedItems.WaitAsync(
                    InteractiveBorrowProbe,
                    _shutdown.Token).ConfigureAwait(false);
                if (!gotInteractive)
                {
                    if (!_queuedItems.Wait(0))
                    {
                        continue;
                    }

                    borrowed = true;
                }
            }
            else
            {
                await _queuedItems.WaitAsync(
                    _shutdown.Token).ConfigureAwait(false);
            }

            WorkItem item;
            CancellationTokenSource? loanCancellation = null;
            var phaseProbe = new ThumbnailGenerationPhaseProbe();

            lock (_queueGate)
            {
                if (borrowed && _interactive.Count > 0)
                {
                    // An Interactive request raced with borrowing.
                    // Restore the general queue's semaphore permit.
                    _queuedItems.Release();
                    continue;
                }

                var nextPriority = SelectNextPriorityForWorker(
                    interactiveOnly && !borrowed,
                    ReservedInteractiveWorkers > 0,
                    _interactive.Count,
                    _foreground.Count,
                    _background.Count,
                    foregroundBurst,
                    MaxForegroundBurst);

                switch (nextPriority)
                {
                    case ThumbnailPriority.Interactive:
                        item = _interactive.Dequeue();
                        break;
                    case ThumbnailPriority.Foreground:
                        item = _foreground.Dequeue();
                        foregroundBurst++;
                        break;
                    case ThumbnailPriority.Background:
                        item = _background.Dequeue();
                        foregroundBurst = 0;
                        break;
                    case null:
                        continue;
                    default:
                        throw new InvalidOperationException(
                            $"Unknown thumbnail queue priority: {nextPriority}.");
                }

                if (borrowed)
                {
                    loanCancellation = new CancellationTokenSource();
                    _interactiveLoanCancellation = loanCancellation;
                }

                _activeWorkItems++;
                _activeByWorker.Add(
                    workerIndex,
                    new ActiveWorkState(
                        item,
                        Stopwatch.GetTimestamp(),
                        phaseProbe,
                        borrowed));
            }

            // A borrowed work item retains its existing queue capacity
            // permit while active, so a preemption can requeue that same
            // item without growing the configured bounded queue.
            if (!borrowed)
            {
                ReleaseAdmissionSlot(item.Priority);
            }

            var workerQueueMilliseconds =
                Stopwatch.GetElapsedTime(
                    item.QueuedAtTimestamp).TotalMilliseconds;
            ThumbnailResult? result = null;
            var requeued = false;

            try
            {
                if (item.CancellationToken.IsCancellationRequested)
                {
                    item.Completion.TrySetCanceled(item.CancellationToken);
                    continue;
                }

                using var activeCancellation = loanCancellation is null
                    ? CancellationTokenSource.CreateLinkedTokenSource(
                        item.CancellationToken,
                        _shutdown.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(
                        item.CancellationToken,
                        _shutdown.Token,
                        loanCancellation.Token);

                result = _generator.GetOrCreate(
                    item.Source,
                    item.Profile,
                    activeCancellation.Token,
                    phaseProbe);
                if (!result.CacheHit)
                {
                    result = result with
                    {
                        WorkTimings = new ThumbnailWorkTimings(
                            item.QueueAdmissionMilliseconds,
                            workerQueueMilliseconds,
                            phaseProbe.SourceMetadataMilliseconds,
                            phaseProbe.SourceKeyWaitMilliseconds,
                            phaseProbe.NativeSetupMilliseconds,
                            phaseProbe.RenderEncodeMilliseconds)
                    };
                }

                phaseProbe.SetPhase(ThumbnailWorkPhase.Completed);
                item.Completion.TrySetResult(result);
            }
            catch (OperationCanceledException)
                when (borrowed
                    && loanCancellation?.IsCancellationRequested == true
                    && !item.CancellationToken.IsCancellationRequested
                    && !_shutdown.IsCancellationRequested)
            {
                // This is only an INTERNAL loan preemption, not caller
                // cancellation. Preserve the existing completion task,
                // source identity, priority and bounded queue permit.
                lock (_queueGate)
                {
                    if (!_disposed)
                    {
                        // A signal received while this loan was running
                        // does not preempt it. If Interactive independently
                        // interrupts the loan, retain its upgraded priority.
                        var pending = item.WithForegroundPromotion() with
                        {
                            QueuedAtTimestamp = Stopwatch.GetTimestamp()
                        };
                        if (pending.Priority == ThumbnailPriority.Foreground)
                        {
                            _foreground.Enqueue(pending);
                        }
                        else
                        {
                            _background.Enqueue(pending);
                        }

                        requeued = true;
                    }
                }

                if (requeued)
                {
                    _queuedItems.Release();
                }
                else
                {
                    item.Completion.TrySetException(
                        new ObjectDisposedException(nameof(ThumbnailPipeline)));
                }
            }
            catch (OperationCanceledException)
                when (item.CancellationToken.IsCancellationRequested)
            {
                item.Completion.TrySetCanceled(item.CancellationToken);
            }
            catch (OperationCanceledException)
                when (_shutdown.IsCancellationRequested)
            {
                item.Completion.TrySetException(
                    new ObjectDisposedException(nameof(ThumbnailPipeline)));
            }
            catch (Exception exception)
            {
                item.Completion.TrySetException(exception);
            }
            finally
            {
                lock (_queueGate)
                {
                    _activeWorkItems--;
                    _activeByWorker.Remove(workerIndex);
                    if (loanCancellation is not null
                        && ReferenceEquals(
                            _interactiveLoanCancellation,
                            loanCancellation))
                    {
                        _interactiveLoanCancellation = null;
                    }
                }

                if (borrowed && !requeued)
                {
                    ReleaseAdmissionSlot(item.Priority);
                }

                loanCancellation?.Dispose();
                _maintenance?.NotifyRequestCompleted(
                    result,
                    IsIdleForMaintenance);
            }
        }
    }

    // Dedicated lane sees only Interactive; generic workers see
    // Foreground/Background. The fallback shared queue (<=3 workers)
    // retains the original Interactive -> Foreground -> Background order.
    private static ThumbnailPriority? SelectNextPriorityForWorker(
        bool interactiveOnly,
        bool reservedInteractiveWorker,
        int interactiveCount,
        int foregroundCount,
        int backgroundCount,
        int foregroundBurst,
        int maxForegroundBurst) =>
        SelectNextPriority(
            interactiveOnly || !reservedInteractiveWorker
                ? interactiveCount
                : 0,
            interactiveOnly ? 0 : foregroundCount,
            interactiveOnly ? 0 : backgroundCount,
            foregroundBurst,
            maxForegroundBurst);

    private static ThumbnailPriority? SelectNextPriority(
        int interactiveCount,
        int foregroundCount,
        int backgroundCount,
        int foregroundBurst,
        int maxForegroundBurst)
    {
        if (interactiveCount > 0)
        {
            return ThumbnailPriority.Interactive;
        }

        if (foregroundCount > 0
            && (backgroundCount == 0
                || foregroundBurst < maxForegroundBurst))
        {
            return ThumbnailPriority.Foreground;
        }

        if (backgroundCount > 0)
        {
            return ThumbnailPriority.Background;
        }

        if (foregroundCount > 0)
        {
            return ThumbnailPriority.Foreground;
        }

        return null;
    }

    private void ReleaseAdmissionSlot(
        ThumbnailPriority priority)
    {
        if (priority == ThumbnailPriority.Interactive)
        {
            _interactiveQueueSlots.Release();
            return;
        }

        _queueSlots.Release();
    }

    private bool IsIdleForMaintenance()
    {
        lock (_queueGate)
        {
            return !_disposed
                && _activeWorkItems == 0
                && _interactive.Count == 0
                && _foreground.Count == 0
                && _background.Count == 0;
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_queueGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
    }

    private sealed record ActiveWorkState(
        WorkItem Item,
        long StartedAtTimestamp,
        ThumbnailGenerationPhaseProbe Probe,
        bool Borrowed);

    private sealed record ForegroundPromotionRegistration(
        ThumbnailPipeline Pipeline,
        TaskCompletionSource<ThumbnailResult> Completion);

    internal sealed record WorkItem(
        ThumbnailSource Source,
        ThumbnailProfile Profile,
        ThumbnailPriority Priority,
        TaskCompletionSource<ThumbnailResult> Completion,
        double QueueAdmissionMilliseconds,
        long QueuedAtTimestamp,
        CancellationToken ForegroundPromotionToken,
        CancellationToken CancellationToken)
    {
        public WorkItem WithForegroundPromotion() =>
            Priority == ThumbnailPriority.Background
            && ForegroundPromotionToken.IsCancellationRequested
            && !CancellationToken.IsCancellationRequested
                ? this with { Priority = ThumbnailPriority.Foreground }
                : this;
    }
}
