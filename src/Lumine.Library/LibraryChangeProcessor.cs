using System.Threading.Channels;

namespace Lumine.Library;

public sealed class LibraryChangeProcessor : IAsyncDisposable
{
    private const int QueueCapacity = 4096;
    private const int CoalesceCapacity = 4096;
    private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(5);

    private readonly long _libraryId;
    private readonly LibraryInfo _library;
    private readonly LibraryRepository _repository;
    private readonly LibraryReconciler _reconciler;
    private readonly LibraryFileTypePolicy _fileTypes;
    private readonly Channel<DirectoryChange> _queue;
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _processorTask;
    private int _disposeStarted;

    private long _eventsObserved;
    private long _eventsApplied;
    private long _eventsCoalesced;
    private long _overflows;
    private long _reconciliations;
    private long _contentObservationEpoch;
    private readonly object _contentObservationGate = new();
    private TaskCompletionSource<long>? _contentObservationWaiter;
    private long _coverageGapVersion;
    private int _canReuseSessionObservation = 1;
    private bool _observationPermanentlyFailed;
    private long _reconcileFailures;
    private long _renameOperations;
    private long _deletes;
    private long _upserts;
    private long _lastLatencyBits;
    private long _maxLatencyBits;
    private int _queueDepth;
    private int _overflowRequested;
    private readonly object _catalogChangeGate = new();
    private long _catalogChangeVersion;
    private TaskCompletionSource<long>? _catalogChangeWaiter;
    private readonly object _contentVerificationGate = new();
    private long _contentVerificationVersion;
    private TaskCompletionSource<long>? _contentVerificationWaiter;

    internal long ContentVerificationVersion => Interlocked.Read(ref _contentVerificationVersion);

    internal Task<long> WaitForContentVerificationRequestAsync(long observedVersion,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<long> signal;
        lock (_contentVerificationGate)
        {
            var current=ContentVerificationVersion;
            if(current!=observedVersion)return Task.FromResult(current);
            _contentVerificationWaiter??=new(TaskCreationOptions.RunContinuationsAsynchronously);
            signal=_contentVerificationWaiter.Task;
        }
        return signal.WaitAsync(token);
    }

    private void SignalContentVerificationRequest()
    {
        TaskCompletionSource<long>? waiter;
        long version;
        lock (_contentVerificationGate)
        {
            version=Interlocked.Increment(ref _contentVerificationVersion);
            waiter=_contentVerificationWaiter;
            _contentVerificationWaiter=null;
        }
        waiter?.TrySetResult(version);
    }

    // Begin and end of a reconciliation each retire session-only raster proof.
    // Ordinary per-path changes retain the existing source revision contract.
    internal long ContentObservationEpoch => Interlocked.Read(ref _contentObservationEpoch);
    internal bool CanReuseSessionObservation => Volatile.Read(ref _canReuseSessionObservation) != 0;

    internal Task<long> WaitForContentObservationChangeAsync(long observedEpoch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<long> signal;
        lock (_contentObservationGate)
        {
            var current = ContentObservationEpoch;
            if (current != observedEpoch) return Task.FromResult(current);
            _contentObservationWaiter ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            signal = _contentObservationWaiter.Task;
        }
        return signal.WaitAsync(token);
    }

    private (TaskCompletionSource<long>? Waiter, long Epoch) AdvanceContentObservationLocked()
    {
        var epoch = Interlocked.Increment(ref _contentObservationEpoch);
        var waiter = _contentObservationWaiter;
        _contentObservationWaiter = null;
        return (waiter, epoch);
    }

    private void RequestOverflowReconciliation()
    {
        TaskCompletionSource<long>? waiter = null;
        long epoch = 0;
        lock (_contentObservationGate)
        {
            // Every reported gap invalidates recovery already in progress,
            // but only a newly requested overflow publishes a wake.
            _coverageGapVersion++;
            Volatile.Write(ref _canReuseSessionObservation, 0);
            if (Interlocked.Exchange(ref _overflowRequested, 1) == 0)
                (waiter, epoch) = AdvanceContentObservationLocked();
        }
        waiter?.TrySetResult(epoch);
    }

    private void MarkDiscardedObservation()
    {
        TaskCompletionSource<long>? waiter;
        long epoch;
        lock (_contentObservationGate)
        {
            _coverageGapVersion++;
            Volatile.Write(ref _canReuseSessionObservation, 0);
            (waiter, epoch) = AdvanceContentObservationLocked();
        }
        waiter?.TrySetResult(epoch);
    }

    private long BeginContentObservationReconciliation()
    {
        TaskCompletionSource<long>? waiter;
        long epoch;
        long coverageGapVersion;
        lock (_contentObservationGate)
        {
            Volatile.Write(ref _canReuseSessionObservation, 0);
            coverageGapVersion = _coverageGapVersion;
            (waiter, epoch) = AdvanceContentObservationLocked();
        }
        waiter?.TrySetResult(epoch);
        return coverageGapVersion;
    }

    private void EndContentObservationReconciliation(long coverageGapVersion, bool completed)
    {
        TaskCompletionSource<long>? waiter;
        long epoch;
        lock (_contentObservationGate)
        {
            var healthy = completed && !_observationPermanentlyFailed
                && coverageGapVersion == _coverageGapVersion
                && Volatile.Read(ref _overflowRequested) == 0;
            (waiter, epoch) = AdvanceContentObservationLocked();
            Volatile.Write(ref _canReuseSessionObservation, healthy ? 1 : 0);
        }
        waiter?.TrySetResult(epoch);
    }

    internal void MarkContentObservationFailed()
    {
        TaskCompletionSource<long>? waiter;
        long epoch;
        lock (_contentObservationGate)
        {
            if (_observationPermanentlyFailed) return;
            _observationPermanentlyFailed = true;
            Volatile.Write(ref _canReuseSessionObservation, 0);
            (waiter, epoch) = AdvanceContentObservationLocked();
        }
        waiter?.TrySetResult(epoch);
    }

    internal long CatalogChangeVersion => Interlocked.Read(ref _catalogChangeVersion);

    internal Task<long> WaitForCatalogChangeAsync(long observedVersion, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<long> change;
        lock (_catalogChangeGate)
        {
            long current = CatalogChangeVersion;
            if (observedVersion != current) return Task.FromResult(current);
            _catalogChangeWaiter ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            change = _catalogChangeWaiter.Task;
        }
        return change.WaitAsync(token);
    }

    private void SignalCatalogChange()
    {
        TaskCompletionSource<long>? waiter;
        long version;
        lock (_catalogChangeGate)
        {
            version = Interlocked.Increment(ref _catalogChangeVersion);
            waiter = _catalogChangeWaiter;
            _catalogChangeWaiter = null;
        }
        waiter?.TrySetResult(version);
    }

    public LibraryChangeProcessor(
        long libraryId,
        LibraryInfo library,
        LibraryRepository repository,
        LibraryReconciler reconciler,
        LibraryFileTypePolicy? fileTypes = null)
    {
        _libraryId = libraryId;
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _reconciler = reconciler ?? throw new ArgumentNullException(nameof(reconciler));
        _fileTypes = fileTypes ?? new LibraryFileTypePolicy();

        _queue = Channel.CreateBounded<DirectoryChange>(
            new BoundedChannelOptions(QueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

        _processorTask = ProcessLoopAsync(_shutdown.Token);
    }

    public Task Completion => _processorTask;

    // Isolated concurrency witness: production leaves this unset. Invoked
    // after taking the overflow flag, immediately before draining old events.
    internal Action? BeforeOverflowDrainForSmoke { get; set; }

    public LibrarySyncDiagnostics Diagnostics =>
        new(
            Interlocked.Read(ref _eventsObserved),
            Interlocked.Read(ref _eventsApplied),
            Interlocked.Read(ref _eventsCoalesced),
            Interlocked.Read(ref _overflows),
            Interlocked.Read(ref _reconciliations),
            Interlocked.Read(ref _reconcileFailures),
            Interlocked.Read(ref _renameOperations),
            Interlocked.Read(ref _deletes),
            Interlocked.Read(ref _upserts),
            BitConverter.Int64BitsToDouble(
                Interlocked.Read(ref _lastLatencyBits)),
            BitConverter.Int64BitsToDouble(
                Interlocked.Read(ref _maxLatencyBits)),
            Volatile.Read(ref _queueDepth));

    // Manual reconciliation shares the same mutation gate as watcher
    // batches so an explicit re-scan cannot race incremental DB updates.
    public async Task<LibraryReconcileResult> ReconcileNowAsync(
        IProgress<LibraryScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposeStarted) != 0,
            this);

        await _mutationGate.WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        try
        {
            return await ReconcileCoreAsync(
                cancellationToken: cancellationToken,
                manualRequest: true,
                progress: progress)
                .ConfigureAwait(false);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    internal async Task<bool> InvalidateContentWitnessAsync(ContentVerificationCandidate candidate,
        long actualSize, long actualModified, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);
        await _mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = await _repository.InvalidateContentWitnessAsync(_libraryId, candidate,
                actualSize, actualModified, cancellationToken).ConfigureAwait(false);
            if (updated) SignalCatalogChange();
            return updated;
        }
        finally { _mutationGate.Release(); }
    }

    public void Publish(IReadOnlyList<DirectoryChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);

        if (Volatile.Read(ref _disposeStarted) != 0)
        {
            return;
        }

        foreach (var change in changes)
        {
            Interlocked.Increment(ref _eventsObserved);

            if (change.Kind == DirectoryChangeKind.Overflow)
            {
                RequestOverflowReconciliation();
                Interlocked.Increment(ref _overflows);

                if (_queue.Writer.TryWrite(change))
                {
                    Interlocked.Increment(ref _queueDepth);
                }

                continue;
            }

            if (_queue.Writer.TryWrite(change))
            {
                Interlocked.Increment(ref _queueDepth);
            }
            else if (Volatile.Read(ref _disposeStarted) == 0)
            {
                RequestOverflowReconciliation();
                Interlocked.Increment(ref _overflows);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(
                ref _disposeStarted,
                1,
                0) != 0)
        {
            await _disposeCompletion.Task.ConfigureAwait(false);
            return;
        }

        _queue.Writer.TryComplete();
        var forced = false;

        try
        {
            try
            {
                await _processorTask
                    .WaitAsync(ShutdownDrainTimeout)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                forced = true;
                _shutdown.Cancel();

                try
                {
                    await _processorTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            if (forced)
            {
                await _repository.MarkReconcileRequiredAsync(
                    _libraryId,
                    "Filesystem event queue did not drain within the shutdown budget; startup reconciliation is required.",
                    CancellationToken.None).ConfigureAwait(false);
            }

            _shutdown.Cancel();
            _shutdown.Dispose();
            _disposeCompletion.TrySetResult();
        }
        catch (Exception exception)
        {
            _shutdown.Cancel();
            _shutdown.Dispose();
            _disposeCompletion.TrySetException(exception);
            throw;
        }
    }

    internal async Task ApplyBootstrapChangesAsync(
        IReadOnlyList<DirectoryChange> changes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);

        var coalesced = new Dictionary<string, DirectoryChange>(
            Math.Min(changes.Count, CoalesceCapacity),
            StringComparer.OrdinalIgnoreCase);

        foreach (var change in changes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (change.Kind == DirectoryChangeKind.Overflow)
            {
                await ReconcileAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            Coalesce(coalesced, change);

            if (coalesced.Count >= CoalesceCapacity)
            {
                await ReconcileAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        foreach (var change in coalesced.Values)
        {
            if (await ApplyWithRecoveryAsync(change, cancellationToken).ConfigureAwait(false))
            {
                await ReconcileAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }
    }

    private async Task ProcessLoopAsync(CancellationToken cancellationToken)
    {
        var coalesced = new Dictionary<string, DirectoryChange>(
            CoalesceCapacity,
            StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            // A second overflow can be published while the first drain
            // removes its sentinel. Consume pending flags even when there
            // are no further queue items to wake WaitToReadAsync.
            if (Interlocked.Exchange(ref _overflowRequested, 0) != 0)
            {
                // Discard events known to precede the overflow, then reconcile.
                // Events arriving while reconciliation runs remain queued and
                // are processed afterward.
                BeforeOverflowDrainForSmoke?.Invoke();
                DrainQueue();
                await ReconcileAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!await _queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                break;
            // A producer may have requested recovery while the reader was
            // asleep. Re-enter the flag path before applying any event.
            if (Volatile.Read(ref _overflowRequested) != 0)
                continue;

            coalesced.Clear();

            while (_queue.Reader.TryRead(out var change))
            {
                Interlocked.Decrement(ref _queueDepth);
                Coalesce(coalesced, change);

                if (coalesced.Count >= CoalesceCapacity)
                {
                    Interlocked.Increment(ref _overflows);
                    MarkDiscardedObservation();
                    coalesced.Clear();
                    DrainQueue();
                    await ReconcileAsync(cancellationToken).ConfigureAwait(false);
                    break;
                }
            }

            if (coalesced.Count == 0)
            {
                continue;
            }

            await Task.Delay(
                TimeSpan.FromMilliseconds(75),
                cancellationToken).ConfigureAwait(false);

            while (_queue.Reader.TryRead(out var change))
            {
                Interlocked.Decrement(ref _queueDepth);
                Coalesce(coalesced, change);

                if (coalesced.Count >= CoalesceCapacity)
                {
                    Interlocked.Increment(ref _overflows);
                    MarkDiscardedObservation();
                    coalesced.Clear();
                    DrainQueue();
                    await ReconcileAsync(cancellationToken).ConfigureAwait(false);
                    break;
                }
            }

            var requiresReconcile =
                await ApplyBatchSerializedAsync(
                    coalesced.Values,
                    cancellationToken)
                    .ConfigureAwait(false);

            if (requiresReconcile)
            {
                MarkDiscardedObservation();
                DrainQueue();
                await ReconcileAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> ApplyBatchSerializedAsync(
        IEnumerable<DirectoryChange> changes,
        CancellationToken cancellationToken)
    {
        await _mutationGate.WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        long before = Interlocked.Read(ref _eventsApplied);
        try
        {
            return await ApplyBatchAsync(
                changes,
                cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            // Wake at most once per applied batch, never one UI item per path.
            // Signal even when a later item failed after committing an earlier one.
            if (before != Interlocked.Read(ref _eventsApplied)) SignalCatalogChange();
            _mutationGate.Release();
        }
    }

    private async Task<bool> ApplyBatchAsync(
        IEnumerable<DirectoryChange> changes,
        CancellationToken cancellationToken)
    {
        var upserts = new List<(AssetUpsert Asset, DirectoryChange Change)>();
        var deletes = new List<(string Path, DirectoryChange Change)>();

        async Task FlushPendingAsync()
        {
            if (upserts.Count > 0)
            {
                try
                {
                    await _repository.UpsertAssetsAsync(
                        _libraryId,
                        upserts.Select(static item => item.Asset).ToArray(),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is IOException
                    or UnauthorizedAccessException
                    or System.Security.SecurityException)
                {
                    await _repository.MarkReconcileRequiredAsync(
                        _libraryId,
                        $"Batched filesystem upsert failed: {exception.GetType().Name}.",
                        cancellationToken).ConfigureAwait(false);
                    throw;
                }

                Interlocked.Add(ref _upserts, upserts.Count);
                foreach (var item in upserts)
                {
                    RecordApplied(item.Change);
                }

                upserts.Clear();
            }

            if (deletes.Count > 0)
            {
                var removed = await _repository.RemoveAssetsAsync(
                    _libraryId,
                    deletes.Select(static item => item.Path).ToArray(),
                    cancellationToken).ConfigureAwait(false);

                Interlocked.Add(ref _deletes, removed);
                foreach (var item in deletes)
                {
                    RecordApplied(item.Change);
                }

                deletes.Clear();
            }
        }

        foreach (var change in changes.OrderBy(static item => item.ObservedAtUtc))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (change.Kind == DirectoryChangeKind.Overflow)
            {
                await FlushPendingAsync().ConfigureAwait(false);
                return true;
            }

            var fullPath = Path.Combine(
                _library.RootPath,
                change.RelativePath.Replace('/', Path.DirectorySeparatorChar));

            switch (change.Kind)
            {
                case DirectoryChangeKind.Added:
                case DirectoryChangeKind.Modified:
                    if (Directory.Exists(fullPath))
                    {
                        if (change.Kind == DirectoryChangeKind.Added)
                        {
                            await FlushPendingAsync().ConfigureAwait(false);
                            return true;
                        }

                        continue;
                    }

                    if (_fileTypes.IsSupportedPath(change.RelativePath)
                        && File.Exists(fullPath))
                    {
                        try
                        {
                            upserts.Add((
                                CreateUpsert(
                                    change.RelativePath,
                                    fullPath,
                                    forceSourceRevision:
                                        change.Kind is DirectoryChangeKind.Added
                                        or DirectoryChangeKind.Modified),
                                change));
                        }
                        catch (Exception exception) when (
                            exception is IOException
                            or UnauthorizedAccessException
                            or System.Security.SecurityException)
                        {
                            await FlushPendingAsync().ConfigureAwait(false);

                            if (await ApplyWithRecoveryAsync(
                                    change,
                                    cancellationToken).ConfigureAwait(false))
                            {
                                return true;
                            }
                        }
                    }

                    break;

                case DirectoryChangeKind.Removed:
                    if (await _repository.HasTrackedFolderAtOrBelowAsync(
                            _libraryId,
                            change.RelativePath,
                            cancellationToken).ConfigureAwait(false))
                    {
                        await FlushPendingAsync().ConfigureAwait(false);
                        return true;
                    }

                    if (_fileTypes.IsSupportedPath(change.RelativePath))
                    {
                        deletes.Add((change.RelativePath, change));
                    }

                    break;

                case DirectoryChangeKind.Renamed:
                    // Rename is an ordering barrier. Flushing file operations
                    // on each side preserves final-state semantics such as
                    // "delete destination, then rename source into it".
                    await FlushPendingAsync().ConfigureAwait(false);

                    if (await ApplyWithRecoveryAsync(
                            change,
                            cancellationToken).ConfigureAwait(false))
                    {
                        return true;
                    }

                    break;

                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(changes),
                        change.Kind,
                        "Unknown filesystem change kind.");
            }
        }

        await FlushPendingAsync().ConfigureAwait(false);
        return false;
    }

    private async Task<bool> ApplyWithRecoveryAsync(
        DirectoryChange change,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return await ApplyAsync(change, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is IOException
                or UnauthorizedAccessException
                or System.Security.SecurityException)
            {
                if (attempt == 2)
                {
                    await _repository.MarkReconcileRequiredAsync(
                        _libraryId,
                        $"Incremental filesystem apply failed for '{change.RelativePath}': {exception.GetType().Name}.",
                        cancellationToken).ConfigureAwait(false);
                    return true;
                }

                await Task.Delay(
                    TimeSpan.FromMilliseconds(50 * (attempt + 1)),
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return true;
    }

    private async Task<bool> ApplyAsync(
        DirectoryChange change,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.Combine(
            _library.RootPath,
            change.RelativePath.Replace('/', Path.DirectorySeparatorChar));

        switch (change.Kind)
        {
            case DirectoryChangeKind.Added:
                if (Directory.Exists(fullPath))
                {
                    return true;
                }

                if (_fileTypes.IsSupportedPath(change.RelativePath)
                    && File.Exists(fullPath))
                {
                    await UpsertPathAsync(
                        change.RelativePath,
                        fullPath,
                        forceSourceRevision: true,
                        cancellationToken).ConfigureAwait(false);
                }

                break;

            case DirectoryChangeKind.Modified:
                if (Directory.Exists(fullPath))
                {
                    break;
                }

                if (_fileTypes.IsSupportedPath(change.RelativePath)
                    && File.Exists(fullPath))
                {
                    await UpsertPathAsync(
                        change.RelativePath,
                        fullPath,
                        forceSourceRevision: true,
                        cancellationToken).ConfigureAwait(false);
                }

                break;

            case DirectoryChangeKind.Removed:
                // A directory may legally end in an image-looking extension.
                // Check structural state before interpreting a vanished path
                // as an individual image file.
                if (await _repository.HasTrackedFolderAtOrBelowAsync(
                        _libraryId,
                        change.RelativePath,
                        cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }

                if (_fileTypes.IsSupportedPath(change.RelativePath))
                {
                    if (await _repository.RemoveAssetAsync(
                            _libraryId,
                            change.RelativePath,
                            cancellationToken).ConfigureAwait(false))
                    {
                        Interlocked.Increment(ref _deletes);
                    }
                }

                break;

            case DirectoryChangeKind.Renamed:
                return await ApplyRenameAsync(
                    change,
                    fullPath,
                    cancellationToken).ConfigureAwait(false);

            case DirectoryChangeKind.Overflow:
                return true;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(change),
                    change.Kind,
                    "Unknown filesystem change kind.");
        }

        RecordApplied(change);
        return false;
    }

    private async Task<bool> ApplyRenameAsync(
        DirectoryChange change,
        string newFullPath,
        CancellationToken cancellationToken)
    {
        var oldPath = change.OldRelativePath;
        if (string.IsNullOrWhiteSpace(oldPath))
        {
            return true;
        }

        if (Directory.Exists(newFullPath))
        {
            return true;
        }

        var oldSupported = _fileTypes.IsSupportedPath(oldPath);
        var newSupported = _fileTypes.IsSupportedPath(change.RelativePath);

        if (newSupported && File.Exists(newFullPath))
        {
            var replacement = CreateUpsert(
                change.RelativePath,
                newFullPath);

            if (oldSupported)
            {
                var renamed = await _repository.RenameAssetAsync(
                    _libraryId,
                    oldPath,
                    replacement,
                    cancellationToken).ConfigureAwait(false);

                if (!renamed)
                {
                    await _repository.UpsertAssetsAsync(
                        _libraryId,
                        [replacement],
                        cancellationToken).ConfigureAwait(false);
                    Interlocked.Increment(ref _upserts);
                }
                else
                {
                    Interlocked.Increment(ref _renameOperations);
                }
            }
            else
            {
                await _repository.UpsertAssetsAsync(
                    _libraryId,
                    [replacement],
                    cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref _upserts);
            }

            RecordApplied(change);
            return false;
        }

        if (oldSupported)
        {
            if (await _repository.RemoveAssetAsync(
                    _libraryId,
                    oldPath,
                    cancellationToken).ConfigureAwait(false))
            {
                Interlocked.Increment(ref _deletes);
            }

            RecordApplied(change);
            return false;
        }

        if (await _repository.HasTrackedFolderAtOrBelowAsync(
                _libraryId,
                oldPath,
                cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        RecordApplied(change);
        return false;
    }

    private async Task UpsertPathAsync(
        string relativePath,
        string fullPath,
        bool forceSourceRevision,
        CancellationToken cancellationToken)
    {
        var upsert = CreateUpsert(
            relativePath,
            fullPath,
            forceSourceRevision);
        await _repository.UpsertAssetsAsync(
            _libraryId,
            [upsert],
            cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _upserts);
    }

    private static AssetUpsert CreateUpsert(
        string relativePath,
        string fullPath,
        bool forceSourceRevision = false)
    {
        var info = new FileInfo(fullPath);
        return new AssetUpsert(
            relativePath,
            info.Length,
            new DateTimeOffset(info.LastWriteTimeUtc),
            Format: LibraryFileTypes.GetFormat(relativePath),
            ForceSourceRevision: forceSourceRevision);
    }

    private async Task ReconcileAsync(
        CancellationToken cancellationToken)
    {
        await _mutationGate.WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        try
        {
            _ = await ReconcileCoreAsync(
                cancellationToken: cancellationToken,
                manualRequest: false,
                progress: null)
                .ConfigureAwait(false);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private async Task<LibraryReconcileResult> ReconcileCoreAsync(
        bool manualRequest,
        IProgress<LibraryScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _reconciliations);
        var coverageGapVersion = BeginContentObservationReconciliation();
        var completed = false;

        try
        {
            var result = manualRequest
                ? await _reconciler.ReconcileAsync(_libraryId, progress, cancellationToken: cancellationToken).ConfigureAwait(false)
                : await _reconciler.ReconcileWithDeferredContentAsync(_libraryId, progress, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!result.Completed)
            {
                throw new InvalidOperationException(
                    "Filesystem reconciliation was incomplete; incremental synchronization cannot safely continue.");
            }

            SignalContentVerificationRequest();
            completed = true;
            return result;
        }
        catch
        {
            Interlocked.Increment(ref _reconcileFailures);
            await _repository.MarkReconcileRequiredAsync(
                _libraryId,
                manualRequest
                    ? "Manual library reconciliation failed."
                    : "Reconciliation failed after watcher overflow or ambiguous directory change.",
                cancellationToken).ConfigureAwait(false);
            throw;
        }
        finally
        {
            // Retire even a render started during this reconciliation.
            EndContentObservationReconciliation(coverageGapVersion, completed);
            // Reconciliation can change catalog rows without any event path.
            SignalCatalogChange();
        }
    }

    private void DrainQueue()
    {
        while (_queue.Reader.TryRead(out _))
        {
            Interlocked.Decrement(ref _queueDepth);
            Interlocked.Increment(ref _eventsCoalesced);
        }
    }

    private void RecordApplied(DirectoryChange change)
    {
        Interlocked.Increment(ref _eventsApplied);

        var latency = Math.Max(
            0,
            (DateTimeOffset.UtcNow - change.ObservedAtUtc).TotalMilliseconds);

        Interlocked.Exchange(
            ref _lastLatencyBits,
            BitConverter.DoubleToInt64Bits(latency));

        while (true)
        {
            var currentBits = Interlocked.Read(ref _maxLatencyBits);
            var current = BitConverter.Int64BitsToDouble(currentBits);
            if (latency <= current)
            {
                break;
            }

            if (Interlocked.CompareExchange(
                    ref _maxLatencyBits,
                    BitConverter.DoubleToInt64Bits(latency),
                    currentBits) == currentBits)
            {
                break;
            }
        }
    }

    private void Coalesce(
        Dictionary<string, DirectoryChange> target,
        DirectoryChange change)
    {
        var key = change.Kind == DirectoryChangeKind.Renamed
            ? $"{change.OldRelativePath}\0{change.RelativePath}"
            : change.RelativePath;

        if (target.ContainsKey(key))
        {
            Interlocked.Increment(ref _eventsCoalesced);
        }

        target[key] = change;
    }
}
