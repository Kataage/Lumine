namespace Lumine.Viewer;

// New thumbnail source requests, not waits or reused in-flight work.
// Keep these independent of overall runtime diagnostics so priority
// provenance can be compared at each 10k scroll-benchmark checkpoint.
public readonly record struct ViewerSourcePriorityDiagnostics(
    long Foreground,
    long Background,
    long Interactive)
{
    public long Total => Foreground + Background + Interactive;
}

// Privacy-safe request attribution for real-library acceptance. No file paths.
public readonly record struct ViewerInFlightRequestSnapshot(
    long AssetId,
    ViewerThumbnailPriority Priority,
    int Waiters,
    long AgeMilliseconds,
    bool TaskCompleted,
    bool CancellationRequested);

public sealed class ViewerSession : IAsyncDisposable
{
    private readonly IViewerAssetProvider _assets;
    private readonly IViewerThumbnailProvider _thumbnails;
    private readonly object _gate = new();
    private readonly Dictionary<long, InFlightRequest> _inFlight = [];
    private readonly HashSet<InFlightRequest> _activeRequests = [];
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _backgroundSourceSlots;
    private TaskCompletionSource _operationsDrained =
        NewCompletedSignal();
    private readonly TaskCompletionSource _disposeCompletion =
        NewSignal();
    private int _activeOperations;
    private long _thumbnailRequests;
    private long _thumbnailRequestsForeground;
    private long _thumbnailRequestsBackground;
    private long _thumbnailRequestsInteractive;
    private long _thumbnailRequestsCoalesced;
    private long _thumbnailRequestsCancelled;
    private long _thumbnailRequestsFailed;
    private long _tileLoadFailures;
    private string? _lastTileLoadError;
    private int _attachedTiles;
    private int _readyTiles;
    private bool _disposed;

    public ViewerSession(
        IViewerAssetProvider assets,
        IViewerThumbnailProvider thumbnails,
        ViewerOptions? options = null)
        : this(
            assets,
            thumbnails,
            options,
            bitmapCache: null)
    {
    }

    internal ViewerSession(
        IViewerAssetProvider assets,
        IViewerThumbnailProvider thumbnails,
        ViewerOptions? options,
        DecodedBitmapCache? bitmapCache)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _thumbnails = thumbnails ?? throw new ArgumentNullException(nameof(thumbnails));
        Options = options ?? new ViewerOptions();

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Options.TileWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Options.TileHeight, 0);
        ArgumentOutOfRangeException.ThrowIfNegative(Options.TileSpacing);
        ArgumentOutOfRangeException.ThrowIfNegative(Options.PrefetchRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            Options.BackgroundSourceRequestLimit);
        ArgumentOutOfRangeException.ThrowIfLessThan(Options.PrefetchDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            Options.DecodedThumbnailMaxDimension);

        _backgroundSourceSlots = new SemaphoreSlim(
            Options.BackgroundSourceRequestLimit,
            Options.BackgroundSourceRequestLimit);

        BitmapCache = bitmapCache
            ?? new DecodedBitmapCache(
                Options.DecodedBitmapEntryLimit,
                Options.DecodedBitmapByteLimit,
                Options.DecodedThumbnailMaxDimension);
    }

    public ViewerOptions Options { get; }

    public long Count => _assets.Count;

    public DecodedBitmapCache BitmapCache { get; }

    public long? ObservationEpoch => (_thumbnails as IViewerThumbnailObservationProvider)?.ObservationEpoch;

    internal bool CanObserveChanges => (_thumbnails as IViewerThumbnailObservationProvider)?.CanObserveChanges == true;

    internal bool IsObservationCurrent(long? epoch) => !epoch.HasValue || epoch == ObservationEpoch;

    internal Task<long> WaitForObservationChangeAsync(long observedEpoch, CancellationToken token) =>
        ((IViewerThumbnailObservationProvider)_thumbnails).WaitForObservationChangeAsync(observedEpoch, token);

    public ViewerRuntimeDiagnostics Diagnostics
    {
        get
        {
            lock (_gate)
            {
                var bitmap = BitmapCache.Diagnostics;
                return new ViewerRuntimeDiagnostics(
                    Interlocked.Read(ref _thumbnailRequests),
                    Interlocked.Read(ref _thumbnailRequestsCoalesced),
                    Interlocked.Read(ref _thumbnailRequestsCancelled),
                    Interlocked.Read(ref _thumbnailRequestsFailed),
                    Interlocked.Read(ref _tileLoadFailures),
                    _inFlight.Count,
                    Volatile.Read(ref _attachedTiles),
                    Volatile.Read(ref _readyTiles),
                    bitmap.EntryCount,
                    bitmap.EstimatedBytes,
                    bitmap.ActiveDecodes,
                    bitmap.PeakConcurrentDecodes,
                    _lastTileLoadError);
            }
        }
    }

    // A bounded diagnostic snapshot is sampled only on demand.
    // The acceptance gate still relies on the original _inFlight count.
    public IReadOnlyList<ViewerInFlightRequestSnapshot> SnapshotInFlightRequests()
    {
        lock (_gate)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            return _inFlight.Select(pair =>
                    new ViewerInFlightRequestSnapshot(
                        pair.Key,
                        pair.Value.Priority,
                        pair.Value.Waiters,
                        (long)System.Diagnostics.Stopwatch.GetElapsedTime(
                            pair.Value.StartedAtTimestamp,
                            now).TotalMilliseconds,
                        pair.Value.Task.IsCompleted,
                        pair.Value.CancellationRequested))
                .OrderByDescending(static item => item.AgeMilliseconds)
                .ToArray();
        }
    }

    // Count only newly started source requests by priority. A
    // foreground waiter coalescing onto a background request must NOT
    // be double-counted, and a cancelled request is still real work.
    public ViewerSourcePriorityDiagnostics SourceRequestsByPriority =>
        new(
            Interlocked.Read(ref _thumbnailRequestsForeground),
            Interlocked.Read(ref _thumbnailRequestsBackground),
            Interlocked.Read(ref _thumbnailRequestsInteractive));

    public void NotifyTileAttached() => Interlocked.Increment(ref _attachedTiles);

    public void NotifyTileDetached() => Interlocked.Decrement(ref _attachedTiles);

    public void NotifyTileReady() => Interlocked.Increment(ref _readyTiles);

    public void NotifyTileNotReady() => Interlocked.Decrement(ref _readyTiles);

    public void NotifyTileLoadFailed(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Interlocked.Increment(ref _tileLoadFailures);

        lock (_gate)
        {
            _lastTileLoadError =
                $"{exception.GetType().Name}: {exception.Message}";
        }
    }

    public async ValueTask<ViewerAsset> GetAssetAsync(
        long index,
        CancellationToken cancellationToken = default)
    {
        var operation = BeginOperation(
            cancellationToken);

        try
        {
            return await _assets.GetAssetAsync(
                index,
                operation.Token).ConfigureAwait(false);
        }
        finally
        {
            operation.Dispose();
            CompleteOperation();
        }
    }

    public async ValueTask<IReadOnlyList<long>> GetAssetIdsAsync(
        IReadOnlyList<long> indices,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(indices);

        var operation =
            BeginOperation(
                cancellationToken);

        try
        {
            if (_assets
                is IViewerSelectionIdProvider batch)
            {
                return await batch
                    .GetAssetIdsAsync(
                        indices,
                        operation.Token)
                    .ConfigureAwait(false);
            }

            var result =
                new long[indices.Count];
            for (var position = 0;
                 position < indices.Count;
                 position++)
            {
                operation.Token.ThrowIfCancellationRequested();
                var asset =
                    await _assets.GetAssetAsync(
                        indices[position],
                        operation.Token)
                    .ConfigureAwait(false);
                result[position] =
                    asset.Id;
            }

            return result;
        }
        finally
        {
            operation.Dispose();
            CompleteOperation();
        }
    }


    public ValueTask<ViewerThumbnail> GetThumbnailAsync(
        ViewerAsset asset,
        ViewerThumbnailPriority priority,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        InFlightRequest request;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_inFlight.TryGetValue(asset.Id, out var existing))
            {
                if (priority == ViewerThumbnailPriority.Interactive
                    && existing.Priority
                        != ViewerThumbnailPriority.Interactive)
                {
                    // User-selected preview work must not inherit the queue
                    // position of an older Grid/prefetch request. Keep the
                    // old request alive for its existing waiters, but publish
                    // a new Interactive request as the shared request for
                    // subsequent waiters. Image Core's cache-key gate
                    // prevents duplicate generation for the same profile.
                    request = CreateRequestLocked(
                        asset,
                        priority);
                    _inFlight[asset.Id] = request;
                    return AwaitSharedAsync(
                        asset.Id,
                        request,
                        cancellationToken);
                }

                // Upgrade the same request while waiting for Viewer
                // admission or, for a capable provider, in its native
                // queue. Already-running native work stays untouched.
                if (priority == ViewerThumbnailPriority.Foreground
                    && existing.Priority == ViewerThumbnailPriority.Background)
                {
                    existing.PromotePendingBackground();
                }

                existing.Waiters++;
                Interlocked.Increment(
                    ref _thumbnailRequestsCoalesced);
                request = existing;
                return AwaitSharedAsync(
                    asset.Id,
                    request,
                    cancellationToken);
            }

            request = CreateRequestLocked(
                asset,
                priority);
            _inFlight[asset.Id] = request;
        }

        return AwaitSharedAsync(
            asset.Id,
            request,
            cancellationToken);
    }

    private InFlightRequest CreateRequestLocked(
        ViewerAsset asset,
        ViewerThumbnailPriority priority)
    {
        var requestCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(
                _shutdown.Token);
        // Only Background work needs an upgrade signal. Foreground and
        // Interactive never wait for a speculative admission slot.
        var backgroundPromotion = priority == ViewerThumbnailPriority.Background
            ? new CancellationTokenSource()
            : null;
        var task =
            RequestCoreAsync(
                asset,
                priority,
                requestCancellation.Token,
                backgroundPromotion?.Token ?? CancellationToken.None);
        var request =
            new InFlightRequest(
                requestCancellation,
                task,
                priority,
                backgroundPromotion)
            {
                Waiters = 1
            };
        _activeRequests.Add(request);
        request.CleanupTask =
            ObserveRequestCompletionAsync(
                asset.Id,
                request);
        if (priority == ViewerThumbnailPriority.Background)
        {
            Interlocked.Increment(ref _thumbnailRequestsBackground);
        }
        else if (priority == ViewerThumbnailPriority.Interactive)
        {
            Interlocked.Increment(ref _thumbnailRequestsInteractive);
        }
        else
        {
            Interlocked.Increment(ref _thumbnailRequestsForeground);
        }

        Interlocked.Increment(ref _thumbnailRequests);
        return request;
    }

    public async Task PrefetchAsync(
        long startIndex,
        int count,
        CancellationToken cancellationToken = default)
    {
        var operation = BeginOperation(
            cancellationToken);

        try
        {
            var operationToken = operation.Token;

            if (count <= 0 || Count == 0)
            {
                return;
            }

            var start = Math.Clamp(
                startIndex,
                0,
                Count - 1);
            var endExclusive = Math.Min(
                Count,
                start + count);
            var tasks = new List<Task>(
                checked((int)Math.Min(
                    endExclusive - start,
                    256)));

            for (var index = start;
                 index < endExclusive;
                 index++)
            {
                operationToken.ThrowIfCancellationRequested();
                tasks.Add(PrefetchOneAsync(
                    index,
                    operationToken));
            }

            await Task.WhenAll(tasks)
                .ConfigureAwait(false);
        }
        finally
        {
            operation.Dispose();
            CompleteOperation();
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<InFlightRequest>? requests = null;
        Task? operationDrain = null;
        var ownsShutdown = false;

        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                requests = [.. _activeRequests];
                _inFlight.Clear();
                operationDrain = _operationsDrained.Task;
                ownsShutdown = true;
            }
        }

        if (!ownsShutdown)
        {
            await _disposeCompletion.Task
                .ConfigureAwait(false);
            return;
        }

        var ownedRequests = requests!;
        var ownedOperationDrain = operationDrain!;

        try
        {
            CancelSourceNoThrow(_shutdown);

            foreach (var request in ownedRequests)
            {
                request.Cancel();
            }

            try
            {
                await Task.WhenAll(
                    ownedRequests.Select(
                        static request => request.Task))
                    .ConfigureAwait(false);
            }
            catch
            {
                // Shutdown owns draining, not propagation of individual
                // provider cancellation/failure.
            }

            await ownedOperationDrain
                .ConfigureAwait(false);

            await Task.WhenAll(
                ownedRequests.Select(
                    static request => request.CleanupTask))
                .ConfigureAwait(false);

            foreach (var request in ownedRequests)
            {
                request.DisposeCancellation();
            }

            await BitmapCache.DisposeAsync()
                .ConfigureAwait(false);

            _backgroundSourceSlots.Dispose();
            _shutdown.Dispose();
            _disposeCompletion.TrySetResult();
        }
        catch (Exception exception)
        {
            _disposeCompletion.TrySetException(exception);
            throw;
        }
    }

    private async Task PrefetchOneAsync(long index, CancellationToken cancellationToken)
    {
        try
        {
            var asset = await _assets.GetAssetAsync(index, cancellationToken).ConfigureAwait(false);
            _ = await GetThumbnailAsync(
                asset,
                ViewerThumbnailPriority.Background,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Background prefetch is disposable when its row detaches or the
            // session shuts down. A foreground waiter for the same asset is
            // coalesced onto the shared request and keeps it alive.
        }
        catch
        {
            // Background prefetch is opportunistic. A visible tile will retry
            // and surface the failure if/when the asset enters the viewport.
        }
    }

    private CancellationTokenSource BeginOperation(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_activeOperations == 0)
            {
                _operationsDrained = NewSignal();
            }

            _activeOperations++;

            try
            {
                return CancellationTokenSource
                    .CreateLinkedTokenSource(
                        cancellationToken,
                        _shutdown.Token);
            }
            catch
            {
                var drained = CompleteOperationLocked();
                drained?.TrySetResult();
                throw;
            }
        }
    }

    private void CompleteOperation()
    {
        TaskCompletionSource? drained;

        lock (_gate)
        {
            drained = CompleteOperationLocked();
        }

        drained?.TrySetResult();
    }

    private TaskCompletionSource? CompleteOperationLocked()
    {
        _activeOperations--;
        return _activeOperations == 0
            ? _operationsDrained
            : null;
    }

    private static void CancelSourceNoThrow(
        CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch
        {
            // Cancellation callbacks are external to lifecycle ownership.
            // Cleanup continues and #293 will own diagnostic logging.
        }
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource NewCompletedSignal()
    {
        var signal = NewSignal();
        signal.TrySetResult();
        return signal;
    }

    private async Task<ViewerThumbnail> RequestCoreAsync(
        ViewerAsset asset,
        ViewerThumbnailPriority priority,
        CancellationToken cancellationToken,
        CancellationToken backgroundPromotionToken)
    {
        var ownsBackgroundSlot = false;
        try
        {
            if (priority == ViewerThumbnailPriority.Background)
            {
                // The Image worker pool gives queued Interactive/Fg
                // requests priority, but cannot preempt up to four
                // already-running native background thumbnail decodes.
                // Limit speculative source work at the Viewer boundary
                // so foreground requests can enter idle worker capacity
                // even when the Cold library contains expensive images.
                // Cancellation remains linked to the owning lookahead,
                // and the released permit cannot strand a shutdown.
                // Foreground promotion cancels the Background semaphore
                // wait and signals capable providers to promote queued
                // work. It never cancels the shared source request.
                using var slotWaitCancellation =
                    CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken, backgroundPromotionToken);
                try
                {
                    await _backgroundSourceSlots.WaitAsync(
                        slotWaitCancellation.Token).ConfigureAwait(false);
                    ownsBackgroundSlot = true;
                }
                catch (OperationCanceledException)
                    when (backgroundPromotionToken.IsCancellationRequested
                        && !cancellationToken.IsCancellationRequested)
                {
                    priority = ViewerThumbnailPriority.Foreground;
                }
            }

            if (priority == ViewerThumbnailPriority.Background
                && _thumbnails is IPromotableViewerThumbnailProvider promotable)
            {
                return await promotable.RequestPromotableBackgroundAsync(
                    asset,
                    backgroundPromotionToken,
                    cancellationToken).ConfigureAwait(false);
            }

            return await _thumbnails.RequestAsync(
                asset,
                priority,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            Interlocked.Increment(ref _thumbnailRequestsFailed);
            throw;
        }
        finally
        {
            if (ownsBackgroundSlot)
            {
                _backgroundSourceSlots.Release();
            }
        }
    }

    private async Task ObserveRequestCompletionAsync(
        long assetId,
        InFlightRequest request)
    {
        try
        {
            await request.Task.ConfigureAwait(false);
        }
        catch
        {
            // Individual waiters observe the actual result. This task owns
            // request lifetime cleanup only.
        }
        finally
        {
            lock (_gate)
            {
                _activeRequests.Remove(request);

                if (request.Waiters == 0
                    && _inFlight.TryGetValue(
                        assetId,
                        out var current)
                    && ReferenceEquals(current, request))
                {
                    _inFlight.Remove(assetId);
                }
            }

            request.DisposeCancellation();
        }
    }

    private async ValueTask<ViewerThumbnail> AwaitSharedAsync(
        long assetId,
        InFlightRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await request.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                request.Waiters--;

                if (request.Waiters == 0)
                {
                    if (!request.Task.IsCompleted)
                    {
                        request.Cancel();
                        Interlocked.Increment(
                            ref _thumbnailRequestsCancelled);
                    }

                    if (_inFlight.TryGetValue(assetId, out var current)
                        && ReferenceEquals(current, request))
                    {
                        _inFlight.Remove(assetId);
                    }
                }
            }
        }
    }

    private sealed class InFlightRequest(
        CancellationTokenSource cancellation,
        Task<ViewerThumbnail> task,
        ViewerThumbnailPriority priority,
        CancellationTokenSource? backgroundPromotion)
    {
        private int _cancellationDisposed;

        public Task<ViewerThumbnail> Task { get; } = task;

        public long StartedAtTimestamp { get; } =
            System.Diagnostics.Stopwatch.GetTimestamp();

        public bool CancellationRequested => cancellation.IsCancellationRequested;

        public ViewerThumbnailPriority Priority { get; } = priority;

        public Task CleanupTask { get; set; } =
            System.Threading.Tasks.Task.CompletedTask;

        public int Waiters { get; set; }

        public void PromotePendingBackground()
        {
            if (Volatile.Read(ref _cancellationDisposed) != 0)
            {
                return;
            }

            try
            {
                backgroundPromotion?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The already completed request may be cleaned up
                // concurrently. The foreground waiter observes its
                // completed result without a duplicate provider call.
            }
        }

        public void Cancel()
        {
            if (Volatile.Read(ref _cancellationDisposed) != 0)
            {
                return;
            }

            try
            {
                cancellation.Cancel();
            }
            catch
            {
                // Cancellation callbacks are outside ViewerSession ownership.
                // Shutdown must still continue; #293 owns later diagnostics.
            }
        }

        public void DisposeCancellation()
        {
            if (Interlocked.Exchange(
                    ref _cancellationDisposed,
                    1) != 0)
            {
                return;
            }

            cancellation.Dispose();
            backgroundPromotion?.Dispose();
        }
    }
}
