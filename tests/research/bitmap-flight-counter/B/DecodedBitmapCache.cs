using Avalonia.Media.Imaging;

namespace Lumine.Viewer;

public readonly record struct DecodedBitmapCacheDiagnostics(
    int EntryCount,
    long EstimatedBytes,
    int ActiveDecodes,
    int PeakConcurrentDecodes,
    long ActualDecodeCalls = 0,
    long RacedDecodedBitmaps = 0,
    long CapacityDiscardedBitmaps = 0,
    long JoinedDecodeWaiters = 0);

public sealed class DecodedBitmapLease : IDisposable
{
    private DecodedBitmapCache? _owner;
    private readonly string _key;

    internal DecodedBitmapLease(
        DecodedBitmapCache owner,
        string key,
        Bitmap bitmap)
    {
        _owner = owner;
        _key = key;
        Bitmap = bitmap;
    }

    public Bitmap Bitmap { get; }

    public void Dispose()
    {
        var owner = Interlocked.Exchange(ref _owner, null);
        owner?.Release(_key);
    }
}

public sealed class DecodedBitmapCache : IDisposable, IAsyncDisposable
{
    public static int DecodeConcurrencyLimit { get; } =
        Math.Clamp(Environment.ProcessorCount / 2, 1, 2);

    private static readonly SemaphoreSlim DecodeGate =
        new(DecodeConcurrencyLimit, DecodeConcurrencyLimit);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries =
        new(StringComparer.OrdinalIgnoreCase);
    // Null marks the one owner without allocating a completion signal
    // until a second caller actually joins the same cache identity.
    private readonly Dictionary<string, TaskCompletionSource?> _decodeFlights =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Func<string, CancellationToken, Bitmap> _decodeBitmap;
    private readonly int _entryLimit;
    private readonly long _byteLimit;
    private readonly int _maxThumbnailDimension;
    private long _estimatedBytes;
    private long _sequence;
    private TaskCompletionSource _capacityChanged = NewCapacitySignal();
    private TaskCompletionSource _operationsDrained =
        NewCompletedSignal();
    private readonly TaskCompletionSource _disposeCompletion =
        NewCapacitySignal();
    private int _activeOperations;
    private int _activeDecodes;
    private int _peakConcurrentDecodes;
    private long _actualDecodeCalls;
    private long _racedDecodedBitmaps;
    private long _capacityDiscardedBitmaps;
    private long _joinedDecodeWaiters;
    private bool _disposed;

    public DecodedBitmapCache(int entryLimit, long byteLimit)
        : this(entryLimit, byteLimit, DecodeBitmapFromFile, int.MaxValue)
    {
    }

    // Viewer thumbnail bitmaps are presentation surfaces, not originals.
    // Decode at a bounded pixel dimension so the visible leased set does
    // not exhaust the byte budget before the next row can appear.
    public DecodedBitmapCache(
        int entryLimit,
        long byteLimit,
        int maxThumbnailDimension)
        : this(entryLimit, byteLimit, DecodeBitmapFromFile, maxThumbnailDimension)
    {
    }

    internal DecodedBitmapCache(
        int entryLimit,
        long byteLimit,
        Func<string, CancellationToken, Bitmap> decodeBitmap)
        : this(entryLimit, byteLimit, decodeBitmap, int.MaxValue)
    {
    }

    private DecodedBitmapCache(
        int entryLimit,
        long byteLimit,
        Func<string, CancellationToken, Bitmap> decodeBitmap,
        int maxThumbnailDimension)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(entryLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxThumbnailDimension);
        ArgumentNullException.ThrowIfNull(decodeBitmap);

        _entryLimit = entryLimit;
        _byteLimit = byteLimit;
        _maxThumbnailDimension = maxThumbnailDimension;
        _decodeBitmap = decodeBitmap;
    }

    public DecodedBitmapCacheDiagnostics Diagnostics
    {
        get
        {
            lock (_gate)
            {
                return new DecodedBitmapCacheDiagnostics(
                    _entries.Count,
                    _estimatedBytes,
                    Volatile.Read(ref _activeDecodes),
                    Volatile.Read(ref _peakConcurrentDecodes),
                    Interlocked.Read(ref _actualDecodeCalls),
                    Interlocked.Read(ref _racedDecodedBitmaps),
                    Interlocked.Read(ref _capacityDiscardedBitmaps),
                    Interlocked.Read(ref _joinedDecodeWaiters));
            }
        }
    }

    public Task<DecodedBitmapLease> AcquireAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var key = Path.GetFullPath(path);
        return AcquireCoreAsync(
            key,
            token => _decodeBitmap(key, token),
            cancellationToken);
    }

    public Task<DecodedBitmapLease> AcquireAsync(
        ViewerThumbnail thumbnail,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(thumbnail);

        if (thumbnail.EncodedBytes is { Length: > 0 } encoded)
        {
            var key = "memory:" + thumbnail.CacheKey;
            return AcquireCoreAsync(
                key,
                token => DecodeBitmapFromBytes(
                    encoded,
                    cancellationToken: token,
                    width: thumbnail.Width,
                    height: thumbnail.Height,
                    maxThumbnailDimension: _maxThumbnailDimension),
                cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(
                thumbnail.CachePath))
        {
            return AcquireCoreAsync(
                ThumbnailFileKey(thumbnail.CachePath),
                token => DecodeThumbnailBitmapFromFile(
                    thumbnail.CachePath,
                    cancellationToken: token,
                    width: thumbnail.Width,
                    height: thumbnail.Height,
                    maxThumbnailDimension: _maxThumbnailDimension),
                cancellationToken);
        }

        throw new InvalidOperationException(
            "Thumbnail has neither a cache path nor encoded memory payload.");
    }

    public bool TryAcquireExisting(
        ViewerThumbnail thumbnail,
        out DecodedBitmapLease? lease) =>
        TryAcquireExistingByCacheIdentity(
            ResolveWarmCacheIdentity(thumbnail), out lease);

    // A Viewer warm descriptor needs this identity, not the potentially
    // large EncodedBytes byte[] from MemoryOnly thumbnail generation.
    // Reuse the exact same cache keys as actual bitmap admission.
    internal string? ResolveWarmCacheIdentity(ViewerThumbnail thumbnail)
    {
        ArgumentNullException.ThrowIfNull(thumbnail);

        if (thumbnail.EncodedBytes is { Length: > 0 })
        {
            return "memory:" + thumbnail.CacheKey;
        }

        return !string.IsNullOrWhiteSpace(thumbnail.CachePath)
            ? ThumbnailFileKey(thumbnail.CachePath)
            : null;
    }

    internal bool TryAcquireExistingByCacheIdentity(
        string? key,
        out DecodedBitmapLease? lease)
    {
        if (key is null)
        {
            lease = null;
            return false;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(
                _disposed,
                this);

            if (!_entries.TryGetValue(
                    key,
                    out var existing))
            {
                lease = null;
                return false;
            }

            existing.Leases++;
            existing.LastAccess =
                NextSequence();
            lease =
                new DecodedBitmapLease(
                    this,
                    key,
                    existing.Bitmap);
            return true;
        }
    }

    private string ThumbnailFileKey(string path)
    {
        var absolutePath = Path.GetFullPath(path);
        // Raw path consumers may require full-resolution. Keep a separate
        // identity from the bounded Viewer presentation cache.
        return _maxThumbnailDimension == int.MaxValue
            ? absolutePath
            : $"thumbnail:{_maxThumbnailDimension}:{absolutePath}";
    }

    private async Task<DecodedBitmapLease> AcquireCoreAsync(
        string key,
        Func<CancellationToken, Bitmap> decodeBitmap,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(decodeBitmap);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RegisterOperationLocked();
        }

        var ownsFlight = false;
        try
        {
            using var operation =
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    _shutdown.Token);
            var operationToken = operation.Token;

            try
            {
                while (true)
                {
                    operationToken.ThrowIfCancellationRequested();

                    Task? joined;
                    lock (_gate)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);

                        if (_entries.TryGetValue(key, out var existing))
                        {
                            existing.Leases++;
                            existing.LastAccess = NextSequence();
                            return new DecodedBitmapLease(this, key, existing.Bitmap);
                        }

                        // A caller whose decoder has already been admitted
                        // can be joined. Do not elect an owner merely queued
                        // behind the global decode gate.
                        joined = ownsFlight ? null : ObserveDecodeFlightLocked(key);
                    }

                    if (joined is not null)
                    {
                        await joined.WaitAsync(operationToken).ConfigureAwait(false);
                        continue;
                    }

                    await DecodeGate.WaitAsync(operationToken).ConfigureAwait(false);
                    var decodeRegistered = false;
                    AcquireAttempt attempt = default;
                    try
                    {
                        lock (_gate)
                        {
                            ObjectDisposedException.ThrowIf(_disposed, this);

                            if (_entries.TryGetValue(key, out var existing))
                            {
                                existing.Leases++;
                                existing.LastAccess = NextSequence();
                                return new DecodedBitmapLease(this, key, existing.Bitmap);
                            }

                            if (!ownsFlight)
                            {
                                // The gate admission order is unchanged.
                                // Two already queued callers can race here,
                                // but only the admitted owner decodes.
                                joined = ObserveDecodeFlightLocked(key);
                                if (joined is null)
                                {
                                    _decodeFlights.Add(key, null);
                                    ownsFlight = true;
                                }
                            }

                            if (joined is null)
                            {
                                var active = Interlocked.Increment(ref _activeDecodes);
                                UpdatePeakConcurrentDecodes(active);
                                decodeRegistered = true;
                            }
                        }

                        if (joined is null)
                        {
                            attempt = await Task.Run(
                                () => TryAcquire(key, decodeBitmap, operationToken),
                                operationToken).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        if (decodeRegistered)
                        {
                            Interlocked.Decrement(ref _activeDecodes);
                        }

                        DecodeGate.Release();
                    }

                    if (joined is not null)
                    {
                        // Never consume a native lane while waiting for
                        // another owner. Each waiter retains its own token.
                        await joined.WaitAsync(operationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (attempt.Lease is not null)
                    {
                        return attempt.Lease;
                    }

                    // The admitted owner keeps the key across capacity
                    // pressure without holding a native lane or bitmap.
                    var capacityChanged =
                        attempt.CapacityChanged
                        ?? throw new InvalidOperationException(
                            "Decoded bitmap cache returned a blocked admission without a capacity signal.");

                    await capacityChanged.WaitAsync(operationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
                when (_shutdown.IsCancellationRequested
                    && !cancellationToken.IsCancellationRequested)
            {
                throw new ObjectDisposedException(nameof(DecodedBitmapCache));
            }
        }
        finally
        {
            if (ownsFlight)
            {
                TaskCompletionSource? waiters;
                lock (_gate)
                {
                    _decodeFlights.Remove(key, out waiters);
                }

                // Failed/cancelled owner only signals a retry. No shared
                // bitmap ownership or exception is assigned to a waiter.
                waiters?.TrySetResult();
            }

            CompleteOperation();
        }
    }

    private Task? ObserveDecodeFlightLocked(string key)
    {
        if (!_decodeFlights.TryGetValue(key, out var pending))
        {
            return null;
        }

        if (pending is null)
        {
            pending = NewCapacitySignal();
            _decodeFlights[key] = pending;
        }

        Interlocked.Increment(ref _joinedDecodeWaiters);
        return pending.Task;
    }

    public void Dispose() =>
        BeginDispose();

    public ValueTask DisposeAsync()
    {
        BeginDispose();
        return new ValueTask(_disposeCompletion.Task);
    }

    private void BeginDispose()
    {
        List<Bitmap> disposeNow = [];
        Task operationDrain;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            SignalCapacityChangedLocked();
            operationDrain = _operationsDrained.Task;

            foreach (var pair in _entries.ToArray())
            {
                var entry = pair.Value;
                if (entry.Leases == 0)
                {
                    _entries.Remove(pair.Key);
                    _estimatedBytes -= entry.EstimatedBytes;
                    disposeNow.Add(entry.Bitmap);
                }
                else
                {
                    entry.DisposeWhenReleased = true;
                }
            }
        }

        CancelSourceNoThrow(_shutdown);

        foreach (var bitmap in disposeNow)
        {
            bitmap.Dispose();
        }

        _ = FinishDisposeAsync(operationDrain);
    }

    private async Task FinishDisposeAsync(Task operationDrain)
    {
        try
        {
            await operationDrain.ConfigureAwait(false);
            _shutdown.Dispose();
            _disposeCompletion.TrySetResult();
        }
        catch (Exception exception)
        {
            _disposeCompletion.TrySetException(exception);
        }
    }

    internal void Release(string key)
    {
        Bitmap? dispose = null;

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                return;
            }

            if (entry.Leases > 0)
            {
                entry.Leases--;
                entry.LastAccess = NextSequence();

                if (entry.Leases == 0)
                {
                    SignalCapacityChangedLocked();
                }
            }

            if (entry.Leases == 0 && (_disposed || entry.DisposeWhenReleased))
            {
                _entries.Remove(key);
                _estimatedBytes -= entry.EstimatedBytes;
                dispose = entry.Bitmap;
            }
        }

        dispose?.Dispose();
    }

    private AcquireAttempt TryAcquire(
        string key,
        Func<CancellationToken, Bitmap> decodeBitmap,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_entries.TryGetValue(key, out var existing))
            {
                existing.Leases++;
                existing.LastAccess = NextSequence();
                return new AcquireAttempt(
                    new DecodedBitmapLease(
                        this,
                        key,
                        existing.Bitmap),
                    null);
            }
        }

        Interlocked.Increment(ref _actualDecodeCalls);
        var bitmap = decodeBitmap(
            cancellationToken);
        var admitted = false;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var estimatedBytes = checked(
                (long)bitmap.PixelSize.Width
                * bitmap.PixelSize.Height
                * 4L);

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_entries.TryGetValue(key, out var raced))
                {
                    Interlocked.Increment(ref _racedDecodedBitmaps);
                    raced.Leases++;
                    raced.LastAccess = NextSequence();
                    return new AcquireAttempt(
                        new DecodedBitmapLease(
                            this,
                            key,
                            raced.Bitmap),
                        null);
                }

                if (estimatedBytes > _byteLimit)
                {
                    throw new InvalidOperationException(
                        $"Decoded thumbnail requires {estimatedBytes:N0} bytes, above cache limit {_byteLimit:N0}.");
                }

                EvictForLocked(estimatedBytes);

                if (_entries.Count >= _entryLimit
                    || _estimatedBytes + estimatedBytes > _byteLimit)
                {
                    // Every eviction candidate is still leased. This is
                    // transient viewport pressure, not a decode failure.
                    // Capture the signal while holding the same lock so a
                    // lease release cannot be missed between detection and wait.
                    Interlocked.Increment(ref _capacityDiscardedBitmaps);
                    return new AcquireAttempt(
                        null,
                        _capacityChanged.Task);
                }

                var entry = new Entry(
                    bitmap,
                    estimatedBytes,
                    NextSequence())
                {
                    Leases = 1
                };
                _entries[key] = entry;
                _estimatedBytes += estimatedBytes;
                admitted = true;

                return new AcquireAttempt(
                    new DecodedBitmapLease(
                        this,
                        key,
                        bitmap),
                    null);
            }
        }
        finally
        {
            if (!admitted)
            {
                bitmap.Dispose();
            }
        }
    }

    private void EvictForLocked(long incomingBytes)
    {
        while (_entries.Count >= _entryLimit
               || _estimatedBytes + incomingBytes > _byteLimit)
        {
            KeyValuePair<string, Entry>? candidate = null;

            foreach (var pair in _entries)
            {
                if (pair.Value.Leases != 0)
                {
                    continue;
                }

                if (candidate is null
                    || pair.Value.LastAccess
                        < candidate.Value.Value.LastAccess)
                {
                    candidate = pair;
                }
            }

            if (candidate is not { } selected)
            {
                // All resident entries are leased. The caller will capture
                // the capacity-change signal and wait instead of treating
                // temporary viewport pressure as a decode failure.
                return;
            }

            _entries.Remove(selected.Key);
            _estimatedBytes -= selected.Value.EstimatedBytes;
            selected.Value.Bitmap.Dispose();
        }
    }

    private static Bitmap DecodeBitmapFromBytes(
        byte[] encoded,
        int width,
        int height,
        int maxThumbnailDimension,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var stream = new MemoryStream(
            encoded,
            writable: false);
        return DecodeThumbnailStream(
            stream, cancellationToken: cancellationToken, width: width, height: height, maxThumbnailDimension: maxThumbnailDimension);
    }

    private static Bitmap DecodeThumbnailBitmapFromFile(
        string path,
        int width,
        int height,
        int maxThumbnailDimension,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.SequentialScan);
        return DecodeThumbnailStream(
            stream, cancellationToken: cancellationToken, width: width, height: height, maxThumbnailDimension: maxThumbnailDimension);
    }

    private static Bitmap DecodeThumbnailStream(
        Stream stream,
        int width,
        int height,
        int maxThumbnailDimension,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The image service provides the orientation-adjusted thumbnail
        // dimensions. Preserve its aspect ratio and never upscale sources
        // smaller than the requested presentation limit.
        var shrink = width > 0 && height > 0
            && Math.Max(width, height) > maxThumbnailDimension;
        var bitmap = !shrink
            ? new Bitmap(stream)
            : width >= height
                ? Bitmap.DecodeToWidth(stream, maxThumbnailDimension)
                : Bitmap.DecodeToHeight(stream, maxThumbnailDimension);

        if (cancellationToken.IsCancellationRequested)
        {
            bitmap.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }

        return bitmap;
    }

    private static Bitmap DecodeBitmapFromFile(
        string fullPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.SequentialScan);
        var bitmap = new Bitmap(stream);

        if (cancellationToken.IsCancellationRequested)
        {
            bitmap.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }

        return bitmap;
    }

    private void RegisterOperationLocked()
    {
        if (_activeOperations == 0)
        {
            _operationsDrained = NewCapacitySignal();
        }

        _activeOperations++;
    }

    private void CompleteOperation()
    {
        TaskCompletionSource? drained = null;

        lock (_gate)
        {
            _activeOperations--;
            if (_activeOperations == 0)
            {
                drained = _operationsDrained;
            }
        }

        drained?.TrySetResult();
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
            // Decode cancellation callbacks cannot be allowed to abort
            // cache teardown.
        }
    }

    private static TaskCompletionSource NewCapacitySignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource NewCompletedSignal()
    {
        var signal = NewCapacitySignal();
        signal.TrySetResult();
        return signal;
    }

    private void SignalCapacityChangedLocked()
    {
        var previous = _capacityChanged;
        _capacityChanged = NewCapacitySignal();
        previous.TrySetResult();
    }

    private void UpdatePeakConcurrentDecodes(int active)
    {
        while (true)
        {
            var current = Volatile.Read(ref _peakConcurrentDecodes);
            if (active <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(
                    ref _peakConcurrentDecodes,
                    active,
                    current) == current)
            {
                return;
            }
        }
    }

    private long NextSequence() => ++_sequence;

    private readonly record struct AcquireAttempt(
        DecodedBitmapLease? Lease,
        Task? CapacityChanged);

    private sealed class Entry(
        Bitmap bitmap,
        long estimatedBytes,
        long lastAccess)
    {
        public Bitmap Bitmap { get; } = bitmap;

        public long EstimatedBytes { get; } = estimatedBytes;

        public long LastAccess { get; set; } = lastAccess;

        public int Leases { get; set; }

        public bool DisposeWhenReleased { get; set; }
    }
}
