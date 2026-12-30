using System.Diagnostics;
using Lumine.Core;
using NetVips;

namespace Lumine.Image;

internal sealed class ThumbnailGenerator
{
    private const int MetadataMemoryCacheLimit = 4096;

    private readonly ThumbnailCache _cache;
    private readonly ThumbnailStorageMode _storageMode;
    private readonly long _memoryByteLimit;
    private readonly bool _allowColdWitnessOverlap;
    private static int _coldWitnessLane;
    private long _coldWitnessOverlaps;
    private readonly object _memoryGate = new();
    private readonly Dictionary<string, MemoryCacheEntry> _memoryCache =
        new(StringComparer.Ordinal);
    private readonly LinkedList<string> _memoryLru = [];
    private long _memoryCacheBytes;
    private long _memoryCacheHits;
    private readonly Dictionary<string, KeyGate> _keyGates = new(StringComparer.Ordinal);
    private readonly object _keyGatesLock = new();
    private readonly object _metadataGate = new();
    private readonly Dictionary<SourceMetadataKey, MetadataCacheEntry>
        _metadataCache = [];
    private readonly LinkedList<SourceMetadataKey> _metadataLru = [];
    private long _cacheHits;
    private long _cacheMisses;
    private long _generated;
    private long _failed;
    private long _sourceOpens;
    private long _sourceOpenCancellations;
    private long _metadataProbes;
    private long _metadataBytesHashed;
    private long _metadataMemoryHits;
    private long _metadataFastIdentityHits;
    private long _metadataNtfsUsnIdentityHits;
    private long _metadataWindowsFileIdIdentityHits;
    private long _metadataFullHashFallbacks;

    public ThumbnailGenerator(
        ThumbnailCache cache,
        ThumbnailStorageMode storageMode,
        long memoryByteLimit,
        bool allowColdWitnessOverlap = false)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(memoryByteLimit);
        _storageMode = storageMode;
        _memoryByteLimit = memoryByteLimit;
        _allowColdWitnessOverlap = allowColdWitnessOverlap && storageMode == ThumbnailStorageMode.MemoryOnly;
    }

    public ThumbnailMemoryCacheStats MemoryCacheStats
    {
        get
        {
            lock (_memoryGate)
            {
                return new ThumbnailMemoryCacheStats(
                    _memoryCache.Count,
                    _memoryCacheBytes,
                    _memoryByteLimit,
                    Interlocked.Read(ref _memoryCacheHits));
            }
        }
    }

    public ThumbnailDiagnosticsSnapshot SnapshotDiagnostics() =>
        new(
            Interlocked.Read(ref _cacheHits),
            Interlocked.Read(ref _cacheMisses),
            Interlocked.Read(ref _generated),
            Interlocked.Read(ref _failed),
            Interlocked.Read(ref _sourceOpens),
            Interlocked.Read(ref _sourceOpenCancellations),
            Interlocked.Read(ref _metadataProbes),
            Interlocked.Read(ref _metadataBytesHashed),
            Interlocked.Read(ref _metadataMemoryHits),
            Interlocked.Read(ref _metadataFastIdentityHits),
            Interlocked.Read(ref _metadataNtfsUsnIdentityHits),
            Interlocked.Read(ref _metadataWindowsFileIdIdentityHits),
            Interlocked.Read(ref _metadataFullHashFallbacks))
        {
            ColdWitnessOverlaps = Interlocked.Read(ref _coldWitnessOverlaps)
        };

    public ThumbnailResult? TryGetMemoryCached(
        ThumbnailSource source,
        ThumbnailProfile profile,
        CancellationToken cancellationToken)
    {
        if (_storageMode != ThumbnailStorageMode.MemoryOnly)
        {
            return null;
        }

        ThumbnailCache.ValidateSource(source);
        ThumbnailCache.ValidateProfile(profile);
        cancellationToken.ThrowIfCancellationRequested();

        var metadata = source.PersistedMetadata;
        if (metadata is null || IsWeakMetadata(metadata))
        {
            metadata = ResolveRememberedMetadata(source, metadata);
            if (metadata is null)
            {
                return null;
            }

            source = source.WithMetadata(metadata);
        }

        var cacheKey =
            ThumbnailCache.GetCacheKey(
                source,
                profile);
        var cached =
            TryOpenValid(
                cacheKey,
                cancellationToken);
        if (cached is null)
        {
            return null;
        }

        Interlocked.Increment(
            ref _cacheHits);
        return cached with
        {
            SourceMetadata = metadata
        };
    }

    public ThumbnailResult GetOrCreate(
        ThumbnailSource source,
        ThumbnailProfile profile,
        CancellationToken cancellationToken,
        ThumbnailGenerationPhaseProbe? phaseProbe = null)
    {
        ThumbnailCache.ValidateSource(source);
        ThumbnailCache.ValidateProfile(profile);
        cancellationToken.ThrowIfCancellationRequested();

        var expectedMetadata = source.PersistedMetadata;
        var persisted = expectedMetadata;
        if (persisted is null || IsWeakMetadata(persisted))
        {
            persisted = ResolveRememberedMetadata(source, expectedMetadata);
            if (persisted is not null)
            {
                source = source.WithMetadata(persisted);
            }
        }

        if (persisted is not null)
        {
            var cacheKey = ThumbnailCache.GetCacheKey(source, profile);
            var cached = TryOpenValid(cacheKey, cancellationToken);
            if (cached is not null)
            {
                Interlocked.Increment(ref _cacheHits);
                return cached with { SourceMetadata = persisted };
            }

            return GetOrCreateForPreparedSource(
                source,
                persisted,
                profile,
                cacheKey,
                snapshot: null,
                cancellationToken: cancellationToken,
                phaseProbe: phaseProbe);
        }

        // Only a genuinely cold, unwitnessed memory-only input is eligible.
        // Persisted and already-witnessed inputs keep the proof-first cache path.
        // One opportunistic lane across generators; no caller waits for it.
        if (_allowColdWitnessOverlap && expectedMetadata is null
            && source.FileSize >= 8L * 1024 * 1024)
        {
            return GenerateColdWithWitness(source, profile, phaseProbe, cancellationToken);
        }

        ImageSourceSnapshot snapshot;
        try
        {
            snapshot = OpenSnapshot(
                source,
                expectedSourceIdentity: expectedMetadata?.SourceIdentity,
                cancellationToken: cancellationToken,
                phaseProbe: phaseProbe);
        }
        catch (Exception exception) when (expectedMetadata is not null && IsWeakMetadata(expectedMetadata)
            && exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // Preserve offline viewing of a last-known raster, but do not
            // promote it to a verified session witness or a new cache entry.
            // A readable changed source always goes through the SHA guard.
            var offlineSource = source.WithMetadata(expectedMetadata);
            var offline = TryOpenValid(ThumbnailCache.GetCacheKey(offlineSource, profile), cancellationToken);
            if (offline is null) throw;
            Interlocked.Increment(ref _cacheHits);
            return offline with { SourceMetadata = expectedMetadata, SourceUnavailable = true };
        }
        using var ownedSnapshot = snapshot;
        if (expectedMetadata is not null)
            EnsureSameMetadata(source.SourcePath, expectedMetadata, snapshot.Metadata);
        RememberMetadata(source, snapshot.Metadata);
        var prepared = source.WithMetadata(snapshot.Metadata);
        var preparedKey = ThumbnailCache.GetCacheKey(prepared, profile);

        var preparedCached = TryOpenValid(
            preparedKey,
            cancellationToken);
        if (preparedCached is not null)
        {
            Interlocked.Increment(ref _cacheHits);
            return preparedCached with
            {
                SourceMetadata = snapshot.Metadata
            };
        }

        return GetOrCreateForPreparedSource(
            prepared,
            snapshot.Metadata,
            profile,
            preparedKey,
            snapshot,
            cancellationToken: cancellationToken,
            phaseProbe: phaseProbe);
    }

    private ThumbnailResult GenerateColdWithWitness(
        ThumbnailSource source,
        ThumbnailProfile profile,
        ThumbnailGenerationPhaseProbe? phaseProbe,
        CancellationToken cancellationToken)
    {
        using var snapshot = OpenSnapshot(source, expectedSourceIdentity: null,
            phaseProbe, cancellationToken, verifyWeakContent: false);
        var metadata = snapshot.Metadata;
        var prepared = source.WithMetadata(metadata);
        var initialKey = ThumbnailCache.GetCacheKey(prepared, profile);
        if (!IsWeakMetadata(metadata))
        {
            RememberMetadata(source, metadata);
            return GetOrCreateForPreparedSource(prepared, metadata, profile,
                initialKey, snapshot, phaseProbe, cancellationToken);
        }

        // Do not cache or publish anything under the provisional key. It only
        // serializes another overlapping cold attempt for this source/profile.
        phaseProbe?.SetPhase(ThumbnailWorkPhase.KeyGate);
        var keyGate = AcquireKeyGate(initialKey);
        try
        {
            var waitStarted = Stopwatch.GetTimestamp();
            keyGate.Semaphore.Wait(cancellationToken);
            if (phaseProbe is not null)
                phaseProbe.SourceKeyWaitMilliseconds += Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds;
            try
            {
                // A concurrent ordinary cold worker may have established the
                // exact witness while the guarded header was being read.
                var remembered = ResolveRememberedMetadata(source, expected: null);
                if (remembered is not null && remembered.VerifiedContentIdentity is not null)
                {
                    EnsureSameMetadata(source.SourcePath, metadata, remembered);
                    var knownKey = ThumbnailCache.GetCacheKey(source.WithMetadata(remembered), profile);
                    var hit = TryOpenValid(knownKey, cancellationToken);
                    if (hit is not null)
                    {
                        Interlocked.Increment(ref _cacheHits);
                        return hit with { SourceMetadata = remembered };
                    }
                }

                // Claim the single hash lane only after the guarded header
                // and generation gate. If occupied, verify in this existing
                // native worker as usual; no task or additional wait is created.
                if (Interlocked.CompareExchange(ref _coldWitnessLane, 1, 0) != 0)
                {
                    phaseProbe?.SetPhase(ThumbnailWorkPhase.SourceMetadata);
                    var hashStarted = Stopwatch.GetTimestamp();
                    var exact = metadata with
                    {
                        VerifiedContentIdentity = snapshot.GetVerifiedContentIdentity(cancellationToken)
                    };
                    Interlocked.Add(ref _metadataBytesHashed, snapshot.FileSize);
                    if (phaseProbe is not null)
                        phaseProbe.SourceMetadataMilliseconds += Stopwatch.GetElapsedTime(hashStarted).TotalMilliseconds;
                    cancellationToken.ThrowIfCancellationRequested();
                    RememberMetadata(source, exact);
                    var exactSource = source.WithMetadata(exact);
                    var exactKey = ThumbnailCache.GetCacheKey(exactSource, profile);
                    var exactHit = TryOpenValid(exactKey, cancellationToken);
                    if (exactHit is not null)
                    {
                        Interlocked.Increment(ref _cacheHits);
                        return exactHit with { SourceMetadata = exact };
                    }

                    Interlocked.Increment(ref _cacheMisses);
                    return Generate(exactSource, exact, profile, exactKey, snapshot,
                        phaseProbe, cancellationToken);
                }

                Interlocked.Increment(ref _cacheMisses);
                // Hold the guarded snapshot through both operations, but the
                // opportunistic lane owns only the hash, not the entire decode.
                // Releasing it as soon as the hash ends allows another existing
                // native worker to use it without increasing hash concurrency.
                Task<string> witness;
                try
                {
                    witness = Task.Run(() =>
                    {
                        try { return snapshot.GetVerifiedContentIdentity(cancellationToken); }
                        finally { Volatile.Write(ref _coldWitnessLane, 0); }
                    }, CancellationToken.None);
                }
                catch
                {
                    Volatile.Write(ref _coldWitnessLane, 0);
                    throw;
                }
                Interlocked.Increment(ref _coldWitnessOverlaps);
                SourceTechnicalMetadata CompleteWitness()
                {
                    var waitStarted = Stopwatch.GetTimestamp();
                    var exact = metadata with { VerifiedContentIdentity = witness.GetAwaiter().GetResult() };
                    Interlocked.Add(ref _metadataBytesHashed, snapshot.FileSize);
                    if (phaseProbe is not null)
                        phaseProbe.SourceMetadataMilliseconds += Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds;
                    cancellationToken.ThrowIfCancellationRequested();
                    RememberMetadata(source, exact);
                    return exact;
                }

                try
                {
                    return Generate(prepared, metadata, profile, initialKey, snapshot,
                        phaseProbe, cancellationToken, CompleteWitness);
                }
                finally
                {
                    // Always join even if native setup/evaluation fails. Preserve
                    // the original failure rather than replacing it with a second.
                    try { _ = witness.GetAwaiter().GetResult(); }
                    catch (Exception) { }
                }
            }
            finally { keyGate.Semaphore.Release(); }
        }
        finally { ReleaseKeyGate(initialKey, keyGate); }
    }

    private ThumbnailResult GetOrCreateForPreparedSource(
        ThumbnailSource source,
        SourceTechnicalMetadata metadata,
        ThumbnailProfile profile,
        string cacheKey,
        ImageSourceSnapshot? snapshot,
        ThumbnailGenerationPhaseProbe? phaseProbe,
        CancellationToken cancellationToken)
    {
        phaseProbe?.SetPhase(ThumbnailWorkPhase.KeyGate);
        // All paths for a weak source/profile/revision share the same
        // generation gate, regardless of whether its hash is already known.
        // Publication and lookup still use only the actual witnessed key.
        var gateKey = IsWeakMetadata(metadata)
            ? ThumbnailCache.GetCacheKey(source with { VerifiedContentIdentity = null }, profile)
            : cacheKey;
        var keyGate = AcquireKeyGate(gateKey);
        try
        {
            var keyWaitStarted = Stopwatch.GetTimestamp();
            keyGate.Semaphore.Wait(cancellationToken);
            if (phaseProbe is not null)
            {
                phaseProbe.SourceKeyWaitMilliseconds +=
                    Stopwatch.GetElapsedTime(keyWaitStarted).TotalMilliseconds;
            }
            try
            {
                var cached = TryOpenValid(
                    cacheKey,
                    cancellationToken);
                if (cached is not null)
                {
                    Interlocked.Increment(ref _cacheHits);
                    return cached with { SourceMetadata = metadata };
                }

                Interlocked.Increment(ref _cacheMisses);

                if (snapshot is not null)
                {
                    return Generate(
                        source,
                        metadata,
                        profile,
                        cacheKey,
                        snapshot,
                        cancellationToken: cancellationToken,
                        phaseProbe: phaseProbe);
                }

                using var validated = OpenSnapshot(
                    source,
                    metadata.SourceIdentity,
                    cancellationToken: cancellationToken,
                    phaseProbe: phaseProbe);
                EnsureSameMetadata(
                    source.SourcePath,
                    metadata,
                    validated.Metadata);

                return Generate(
                    source,
                    validated.Metadata,
                    profile,
                    cacheKey,
                    validated,
                    cancellationToken: cancellationToken,
                    phaseProbe: phaseProbe);
            }
            finally
            {
                keyGate.Semaphore.Release();
            }
        }
        finally
        {
            ReleaseKeyGate(gateKey, keyGate);
        }
    }

    private ImageSourceSnapshot OpenSnapshot(
        ThumbnailSource source,
        string? expectedSourceIdentity,
        ThumbnailGenerationPhaseProbe? phaseProbe,
        CancellationToken cancellationToken,
        bool verifyWeakContent = true)
    {
        phaseProbe?.SetPhase(ThumbnailWorkPhase.SourceMetadata);
        Interlocked.Increment(ref _metadataProbes);
        var metadataStarted = Stopwatch.GetTimestamp();
        var snapshot = ImageSourceSnapshot.Open(
            source.SourcePath,
            source.FileSize,
            source.ModifiedAtUtcTicks,
            expectedSourceIdentity,
            cancellationToken,
            verifyWeakContent: verifyWeakContent);
        if (phaseProbe is not null)
        {
            phaseProbe.SourceMetadataMilliseconds +=
                Stopwatch.GetElapsedTime(metadataStarted).TotalMilliseconds;
        }

        switch (FileSourceIdentityProbe.GetKind(
                    snapshot.Metadata.SourceIdentity))
        {
            case FileSourceIdentityKind.NtfsUsn:
                Interlocked.Increment(
                    ref _metadataFastIdentityHits);
                Interlocked.Increment(
                    ref _metadataNtfsUsnIdentityHits);
                break;

            case FileSourceIdentityKind.WindowsFileId:
                Interlocked.Increment(
                    ref _metadataFastIdentityHits);
                Interlocked.Increment(
                    ref _metadataWindowsFileIdIdentityHits);
                if (snapshot.Metadata.VerifiedContentIdentity is not null)
                    Interlocked.Add(ref _metadataBytesHashed, snapshot.FileSize);
                break;

            case FileSourceIdentityKind.Sha256:
                Interlocked.Increment(
                    ref _metadataFullHashFallbacks);
                Interlocked.Add(
                    ref _metadataBytesHashed,
                    snapshot.Metadata.BytesHashed);
                break;

            default:
                throw new InvalidOperationException(
                    "Unknown source identity strategy.");
        }

        return snapshot;
    }

    private ThumbnailResult Generate(
        ThumbnailSource source,
        SourceTechnicalMetadata metadata,
        ThumbnailProfile profile,
        string cacheKey,
        ImageSourceSnapshot snapshot,
        ThumbnailGenerationPhaseProbe? phaseProbe,
        CancellationToken cancellationToken,
        Func<SourceTechnicalMetadata>? completeWitness = null)
    {
        var temporaryPath =
            _storageMode == ThumbnailStorageMode.PersistentDisk
                ? _cache.CreateTemporaryPath(cacheKey)
                : string.Empty;
        NetVips.Image? bmpMemory = null;
        NetVips.Image? thumbnail = null;
        var sourceOpened = false;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _sourceOpens);
            sourceOpened = true;
            phaseProbe?.SetPhase(ThumbnailWorkPhase.NativeSetup);
            var nativeSetupStarted = Stopwatch.GetTimestamp();

            if (snapshot.BmpInfo is { } bmp)
            {
                using var bmpStream =
                    snapshot.OpenStableReadStream();
                var decoded =
                    BmpFallbackDecoder.DecodeThumbnail(
                        bmpStream,
                        bmp,
                        profile.MaxWidth,
                        profile.MaxHeight,
                        cancellationToken);

                bmpMemory =
                    NetVips.Image.NewFromMemory<byte>(
                        decoded.Rgba,
                        decoded.Width,
                        decoded.Height,
                        4,
                        Enums.BandFormat.Uchar);
                thumbnail = bmpMemory.Copy(
                    interpretation:
                        Enums.Interpretation.Srgb);
            }
            else
            {
                thumbnail = NetVips.Image.Thumbnail(
                    source.SourcePath,
                    profile.MaxWidth,
                    height: profile.MaxHeight,
                    size: Enums.Size.Down,
                    noRotate: false,
                    linear: profile.LinearLight,
                    outputProfile: "srgb",
                    failOn: Enums.FailOn.Error);
            }

            if (phaseProbe is not null)
            {
                phaseProbe.NativeSetupMilliseconds +=
                    Stopwatch.GetElapsedTime(nativeSetupStarted).TotalMilliseconds;
            }
            cancellationToken.ThrowIfCancellationRequested();

            using var nativeCancellation =
                cancellationToken.Register(
                    static state =>
                        ((NetVips.Image)state!).SetKill(true),
                    thumbnail);

            if (_storageMode == ThumbnailStorageMode.MemoryOnly)
            {
                byte[] encoded;
                try
                {
                    phaseProbe?.SetPhase(ThumbnailWorkPhase.NativeEvaluation);
                    var renderStarted = Stopwatch.GetTimestamp();
                    encoded = thumbnail.WebpsaveBuffer(
                        q: profile.Quality,
                        smartSubsample: true,
                        keep: Enums.ForeignKeep.None);
                    if (phaseProbe is not null)
                    {
                        // Native Thumbnail is lazily evaluated; this includes
                        // disk reads, resize, color conversion and WebP encode.
                        phaseProbe.RenderEncodeMilliseconds +=
                            Stopwatch.GetElapsedTime(renderStarted).TotalMilliseconds;
                    }
                }
                catch (VipsException)
                    when (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(
                        cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();

                var width = thumbnail.Width;
                var height = thumbnail.Height;
                if (completeWitness is not null)
                {
                    metadata = completeWitness();
                    cacheKey = ThumbnailCache.GetCacheKey(source.WithMetadata(metadata), profile);
                    // Never return an unwitnessed raster, even on this cold path.
                    cancellationToken.ThrowIfCancellationRequested();
                }
                StoreMemory(
                    cacheKey,
                    encoded,
                    width,
                    height);

                var memoryResult = new ThumbnailResult(
                    cacheKey,
                    string.Empty,
                    false,
                    width,
                    height,
                    encoded.LongLength,
                    metadata,
                    encoded);

                Interlocked.Increment(ref _generated);
                return memoryResult;
            }

            try
            {
                phaseProbe?.SetPhase(ThumbnailWorkPhase.NativeEvaluation);
                var renderStarted = Stopwatch.GetTimestamp();
                thumbnail.Webpsave(
                    temporaryPath,
                    q: profile.Quality,
                    smartSubsample: true,
                    keep: Enums.ForeignKeep.None);
                if (phaseProbe is not null)
                {
                    phaseProbe.RenderEncodeMilliseconds +=
                        Stopwatch.GetElapsedTime(renderStarted).TotalMilliseconds;
                }
            }
            catch (VipsException)
                when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var cachePath = _cache.CommitTemporaryFile(
                cacheKey,
                temporaryPath);

            using var persisted = NetVips.Image.NewFromFile(
                cachePath,
                access: Enums.Access.Sequential,
                failOn: Enums.FailOn.Error);

            var persistedWidth = persisted.Width;
            var persistedHeight = persisted.Height;
            persisted.Invalidate();

            var result = new ThumbnailResult(
                cacheKey,
                cachePath,
                false,
                persistedWidth,
                persistedHeight,
                new FileInfo(cachePath).Length,
                metadata);

            Interlocked.Increment(ref _generated);
            return result;
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            if (sourceOpened)
            {
                Interlocked.Increment(
                    ref _sourceOpenCancellations);
            }

            if (!string.IsNullOrEmpty(temporaryPath))
            {
                TryDelete(temporaryPath);
            }
            throw;
        }
        catch
        {
            Interlocked.Increment(ref _failed);
            if (!string.IsNullOrEmpty(temporaryPath))
            {
                TryDelete(temporaryPath);
            }
            throw;
        }
        finally
        {
            thumbnail?.Dispose();
            bmpMemory?.Dispose();
        }
    }

    private ThumbnailResult? TryOpenValid(
        string cacheKey,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_storageMode == ThumbnailStorageMode.PersistentDisk)
        {
            return _cache.TryOpenValid(
                cacheKey,
                cancellationToken);
        }

        lock (_memoryGate)
        {
            if (!_memoryCache.TryGetValue(
                    cacheKey,
                    out var entry))
            {
                return null;
            }

            _memoryLru.Remove(entry.Node);
            _memoryLru.AddFirst(entry.Node);
            Interlocked.Increment(ref _memoryCacheHits);

            return new ThumbnailResult(
                cacheKey,
                string.Empty,
                true,
                entry.Width,
                entry.Height,
                entry.Encoded.LongLength,
                EncodedBytes: entry.Encoded);
        }
    }

    private void StoreMemory(
        string cacheKey,
        byte[] encoded,
        int width,
        int height)
    {
        ArgumentNullException.ThrowIfNull(encoded);

        if (encoded.LongLength > _memoryByteLimit)
        {
            return;
        }

        lock (_memoryGate)
        {
            if (_memoryCache.TryGetValue(
                    cacheKey,
                    out var existing))
            {
                _memoryLru.Remove(existing.Node);
                _memoryCache.Remove(cacheKey);
                _memoryCacheBytes -=
                    existing.Encoded.LongLength;
            }

            while (_memoryCache.Count > 0
                   && _memoryCacheBytes
                      + encoded.LongLength
                      > _memoryByteLimit)
            {
                var last =
                    _memoryLru.Last
                    ?? throw new InvalidOperationException(
                        "Thumbnail memory LRU lost its tail node.");
                var evictedKey = last.Value;
                var evicted = _memoryCache[evictedKey];

                _memoryLru.RemoveLast();
                _memoryCache.Remove(evictedKey);
                _memoryCacheBytes -=
                    evicted.Encoded.LongLength;
            }

            var node = _memoryLru.AddFirst(cacheKey);
            _memoryCache.Add(
                cacheKey,
                new MemoryCacheEntry(
                    encoded,
                    width,
                    height,
                    node));
            _memoryCacheBytes += encoded.LongLength;
        }
    }

    private static bool IsWeakMetadata(SourceTechnicalMetadata metadata) =>
        FileSourceIdentityProbe.GetKind(metadata.SourceIdentity) == FileSourceIdentityKind.WindowsFileId;

    private SourceTechnicalMetadata? ResolveRememberedMetadata(
        ThumbnailSource source, SourceTechnicalMetadata? expected)
    {
        var remembered = TryGetRememberedMetadata(source);
        if (expected is null)
            return remembered;
        // The bounded cache establishes verification within this generator's
        // observed revision lifetime. Do not use persisted weak cache content
        // before one actual guarded source read in this session.
        return remembered is not null
            && remembered.VerifiedContentIdentity is not null
            && MetadataMatches(expected, remembered)
                ? remembered : null;
    }

    private static bool MetadataMatches(SourceTechnicalMetadata expected, SourceTechnicalMetadata actual) =>
        string.Equals(expected.SourceIdentity, actual.SourceIdentity, StringComparison.OrdinalIgnoreCase)
        && (expected.VerifiedContentIdentity is null ||
            string.Equals(expected.VerifiedContentIdentity, actual.VerifiedContentIdentity, StringComparison.Ordinal))
        && expected.Width == actual.Width && expected.Height == actual.Height
        && expected.RawWidth == actual.RawWidth && expected.RawHeight == actual.RawHeight
        && expected.HasAlpha == actual.HasAlpha
        && string.Equals(expected.Format, actual.Format, StringComparison.OrdinalIgnoreCase);

    private static void EnsureSameMetadata(
        string sourcePath,
        SourceTechnicalMetadata expected,
        SourceTechnicalMetadata actual)
    {
        if (!MetadataMatches(expected, actual))
        {
            throw new ImageSourceChangedException(
                sourcePath,
                "Persisted technical metadata no longer describes the current source snapshot.");
        }
    }

    private SourceTechnicalMetadata? TryGetRememberedMetadata(
        ThumbnailSource source)
    {
        var key = SourceMetadataKey.From(source);

        lock (_metadataGate)
        {
            if (!_metadataCache.TryGetValue(key, out var entry))
            {
                return null;
            }

            _metadataLru.Remove(entry.Node);
            _metadataLru.AddFirst(entry.Node);
            Interlocked.Increment(ref _metadataMemoryHits);
            return entry.Metadata;
        }
    }

    private void RememberMetadata(
        ThumbnailSource source,
        SourceTechnicalMetadata metadata)
    {
        var key = SourceMetadataKey.From(source);

        lock (_metadataGate)
        {
            if (_metadataCache.TryGetValue(key, out var existing))
            {
                existing.Metadata = metadata;
                _metadataLru.Remove(existing.Node);
                _metadataLru.AddFirst(existing.Node);
                return;
            }

            var node = _metadataLru.AddFirst(key);
            _metadataCache.Add(
                key,
                new MetadataCacheEntry(metadata, node));

            while (_metadataCache.Count > MetadataMemoryCacheLimit)
            {
                var last = _metadataLru.Last;
                if (last is null)
                {
                    break;
                }

                _metadataLru.RemoveLast();
                _metadataCache.Remove(last.Value);
            }
        }
    }

    private readonly record struct SourceMetadataKey(
        long AssetId,
        long SourceRevision,
        long FileSize,
        long ModifiedAtUtcTicks)
    {
        public static SourceMetadataKey From(ThumbnailSource source) =>
            new(
                source.AssetId,
                source.SourceRevision,
                source.FileSize,
                source.ModifiedAtUtcTicks);
    }

    private sealed class MetadataCacheEntry(
        SourceTechnicalMetadata metadata,
        LinkedListNode<SourceMetadataKey> node)
    {
        public SourceTechnicalMetadata Metadata { get; set; } = metadata;

        public LinkedListNode<SourceMetadataKey> Node { get; } = node;
    }

    private KeyGate AcquireKeyGate(string cacheKey)
    {
        lock (_keyGatesLock)
        {
            if (!_keyGates.TryGetValue(cacheKey, out var gate))
            {
                gate = new KeyGate();
                _keyGates.Add(cacheKey, gate);
            }

            gate.Users++;
            return gate;
        }
    }

    private void ReleaseKeyGate(string cacheKey, KeyGate gate)
    {
        lock (_keyGatesLock)
        {
            gate.Users--;

            if (gate.Users == 0
                && _keyGates.TryGetValue(cacheKey, out var current)
                && ReferenceEquals(current, gate))
            {
                _keyGates.Remove(cacheKey);
                gate.Semaphore.Dispose();
            }
        }
    }

    private sealed class KeyGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int Users { get; set; }
    }

    private sealed record MemoryCacheEntry(
        byte[] Encoded,
        int Width,
        int Height,
        LinkedListNode<string> Node);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException)
        {
        }
    }
}

// Current stage is sampled from another thread at idle. Do not attach
// filenames or image bytes to these diagnostics.
public enum ThumbnailWorkPhase
{
    Pending = 0,
    SourceMetadata = 1,
    KeyGate = 2,
    NativeSetup = 3,
    NativeEvaluation = 4,
    Completed = 5
}

// Mutable numeric times on the owning worker; atomic current phase may be
// observed concurrently by acceptance without inspecting native state.
internal sealed class ThumbnailGenerationPhaseProbe
{
    private int _phase;

    public ThumbnailWorkPhase Phase =>
        (ThumbnailWorkPhase)Volatile.Read(ref _phase);

    public void SetPhase(ThumbnailWorkPhase phase) =>
        Volatile.Write(ref _phase, (int)phase);

    public double SourceMetadataMilliseconds { get; set; }
    public double SourceKeyWaitMilliseconds { get; set; }
    public double NativeSetupMilliseconds { get; set; }
    public double RenderEncodeMilliseconds { get; set; }
}
