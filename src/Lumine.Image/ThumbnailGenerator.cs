using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Lumine.Core;
using NetVips;

namespace Lumine.Image;

internal sealed class ThumbnailGenerator
{
    private const int MetadataMemoryCacheLimit = 4096;

    private readonly ThumbnailCache _cache;
    private readonly ThumbnailStorageMode _storageMode;
    private readonly long _memoryByteLimit;
    private readonly Func<long>? _memoryObservationEpoch;
    private readonly Func<bool>? _canReuseSessionObservation;
    private bool CanReuseSessionObservation => _canReuseSessionObservation?.Invoke() ?? true;
    public long MemoryObservationEpoch => _memoryObservationEpoch?.Invoke() ?? 0;
    private readonly string _sessionNonce = Guid.NewGuid().ToString("N");
    private long _nextSessionEpoch;
    private long _nextRasterEpoch;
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
        Func<long>? memoryObservationEpoch = null,
        Func<bool>? canReuseSessionObservation = null)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(memoryByteLimit);
        _storageMode = storageMode;
        _memoryByteLimit = memoryByteLimit;
        _memoryObservationEpoch = memoryObservationEpoch;
        _canReuseSessionObservation = canReuseSessionObservation;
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
            Interlocked.Read(ref _metadataFullHashFallbacks));

    public ThumbnailResult? TryGetMemoryCached(
        ThumbnailSource source,
        ThumbnailProfile profile,
        bool requireObservedPath,
        CancellationToken cancellationToken)
    {
        if (_storageMode != ThumbnailStorageMode.MemoryOnly || !CanReuseSessionObservation)
        {
            return null;
        }

        ThumbnailCache.ValidateSource(source);
        ThumbnailCache.ValidateProfile(profile);
        cancellationToken.ThrowIfCancellationRequested();

        var metadata = source.PersistedMetadata;
        if (requireObservedPath)
        {
            // A stable persisted identity alone is not an observed path/epoch
            // witness. Only metadata established by a guarded source read at
            // this exact path can authorize bypassing viewer admission.
            var remembered = TryGetRememberedMetadata(source, requireObservedPath: true);
            if (remembered is null || remembered.MemoryObservationEpoch != MemoryObservationEpoch
                || (metadata is not null && !MetadataMatches(metadata, remembered)))
                return null;
            metadata = remembered;
            source = source.WithMetadata(metadata);
        }
        else if (metadata is null || IsWeakMetadata(metadata))
        {
            metadata = ResolveRememberedMetadata(source, metadata);
            if (metadata is null)
            {
                return null;
            }

            source = source.WithMetadata(metadata);
        }

        if (metadata.MemorySessionEpoch != 0 && RequiresWeakProof(metadata, profile))
            return null;

        var cacheKey =
            GetLookupKey(source, profile, metadata);
        var cached =
            TryOpenValid(
                cacheKey,
                cancellationToken);
        if (cached is null || !IsRememberedProofCurrent(metadata)
            || (requireObservedPath && metadata.MemoryObservationEpoch != MemoryObservationEpoch)
            || (cached.SessionObservationEpoch is { } observed && observed != MemoryObservationEpoch))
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

        // Capture the observation boundary before opening any source bytes.
        var observationEpoch = MemoryObservationEpoch;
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

        // A boundary can move between resolving metadata and reading memory.
        // A session-only result carries its captured epoch through publication.
        if (persisted is { MemorySessionEpoch: not 0 }
            && (persisted.MemoryObservationEpoch != MemoryObservationEpoch
                || RequiresWeakProof(persisted, profile)))
            persisted = null;

        // A lost monitor never authorizes a fast in-session cache hit.
        // Open and verify the actual source before reusing a durable key.
        if (!CanReuseSessionObservation) persisted = null;

        if (persisted is not null)
        {
            var cacheKey = GetLookupKey(source, profile, persisted);
            var cached = TryOpenValid(cacheKey, cancellationToken);
            if (cached is not null && IsRememberedProofCurrent(persisted)
                && (cached.SessionObservationEpoch is not { } observed || observed == MemoryObservationEpoch))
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

        ImageSourceSnapshot snapshot;
        try
        {
            snapshot = OpenSnapshot(
                source,
                expectedSourceIdentity: expectedMetadata?.SourceIdentity,
                cancellationToken: cancellationToken,
                phaseProbe: phaseProbe,
                verifyWeakContent: RequiresWeakProof(expectedMetadata, profile));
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
        var actual = snapshot.Metadata with { MemoryObservationEpoch = observationEpoch };
        if (expectedMetadata is not null)
            EnsureSameMetadata(source.SourcePath, expectedMetadata, actual);

        // Coverage can be lost while the guarded header was read. Never
        // establish a transient proof during an already known gap.
        if (IsWeakMetadata(actual) && actual.VerifiedContentIdentity is null && !CanReuseSessionObservation)
        {
            var started = Stopwatch.GetTimestamp();
            actual = actual with { VerifiedContentIdentity = snapshot.GetVerifiedContentIdentity(cancellationToken) };
            Interlocked.Add(ref _metadataBytesHashed, snapshot.FileSize);
            if (phaseProbe is not null)
                phaseProbe.SourceMetadataMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        if (_storageMode == ThumbnailStorageMode.MemoryOnly
            && IsWeakMetadata(actual) && actual.VerifiedContentIdentity is null)
        {
            // A freshly decoded in-session raster is not durable content
            // evidence. The exact bytes will still be required before using
            // a persistent cache, a prior witness, or a detached edit.
            var remembered = RememberFreshMemoryMetadata(source, actual, observationEpoch);
            if (remembered.VerifiedContentIdentity is not null)
            {
                // An exact proof arrived concurrently. Do not publish this
                // raster under that proof without checking the guarded bytes.
                var started = Stopwatch.GetTimestamp();
                actual = actual with
                {
                    VerifiedContentIdentity = snapshot.GetVerifiedContentIdentity(cancellationToken)
                };
                Interlocked.Add(ref _metadataBytesHashed, snapshot.FileSize);
                if (phaseProbe is not null)
                    phaseProbe.SourceMetadataMilliseconds += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                EnsureSameMetadata(source.SourcePath, remembered, actual);
                RememberMetadata(source, actual);
            }
            else actual = remembered;
        }
        else RememberMetadata(source, actual);

        var prepared = source.WithMetadata(actual);
        var preparedKey = GetLookupKey(prepared, profile, actual);

        var preparedCached = TryOpenValid(
            preparedKey,
            cancellationToken);
        if (preparedCached is not null)
        {
            Interlocked.Increment(ref _cacheHits);
            return preparedCached with
            {
                SourceMetadata = actual
            };
        }

        return GetOrCreateForPreparedSource(
            prepared,
            actual,
            profile,
            preparedKey,
            snapshot,
            cancellationToken: cancellationToken,
            phaseProbe: phaseProbe);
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
        // A transient lookup epoch and an exact content key must not create
        // distinct native generation gates for the same source/profile.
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
                // A current guarded snapshot can authorize its current
                // exact key. Otherwise revalidate remembered proof again
                // after acquiring the generation gate; an observation gap
                // may have occurred while this request waited.
                if (cached is not null && (snapshot is not null || IsRememberedProofCurrent(metadata)))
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
                    phaseProbe: phaseProbe,
                    verifyWeakContent: RequiresWeakProof(metadata, profile));
                EnsureSameMetadata(
                    source.SourcePath,
                    metadata,
                    validated.Metadata);

                // When encoded memory is evicted, a fresh actual decode gets
                // a new presentation key even if the weak token is unchanged.
                // A decoded viewer bitmap from the old render cannot collide.
                var validatedMetadata = validated.Metadata with
                {
                    MemorySessionEpoch = metadata.MemorySessionEpoch,
                    MemoryObservationEpoch = metadata.MemoryObservationEpoch
                };
                return Generate(
                    source,
                    validatedMetadata,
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
        CancellationToken cancellationToken)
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
                var presentationKey = GetPresentationKey(cacheKey, metadata);
                StoreMemory(
                    cacheKey,
                    presentationKey,
                    metadata.MemorySessionEpoch != 0 ? metadata.MemoryObservationEpoch : null,
                    encoded,
                    width,
                    height);

                var memoryResult = new ThumbnailResult(
                    presentationKey,
                    string.Empty,
                    false,
                    width,
                    height,
                    encoded.LongLength,
                    metadata,
                    encoded)
                {
                    SessionOnlyRaster = metadata.MemorySessionEpoch != 0,
                    SessionObservationEpoch = metadata.MemorySessionEpoch != 0 ? metadata.MemoryObservationEpoch : null
                };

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

            if (entry.SessionObservationEpoch is { } observed
                && (!CanReuseSessionObservation || observed != MemoryObservationEpoch))
                return null;

            _memoryLru.Remove(entry.Node);
            _memoryLru.AddFirst(entry.Node);
            Interlocked.Increment(ref _memoryCacheHits);

            return new ThumbnailResult(
                entry.PresentationKey,
                string.Empty,
                true,
                entry.Width,
                entry.Height,
                entry.Encoded.LongLength,
                EncodedBytes: entry.Encoded)
            {
                SessionOnlyRaster = entry.SessionObservationEpoch.HasValue,
                SessionObservationEpoch = entry.SessionObservationEpoch
            };
        }
    }

    private void StoreMemory(
        string cacheKey,
        string presentationKey,
        long? sessionObservationEpoch,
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
                    presentationKey,
                    sessionObservationEpoch,
                    encoded,
                    width,
                    height,
                    node));
            _memoryCacheBytes += encoded.LongLength;
        }
    }

    private bool IsRememberedProofCurrent(SourceTechnicalMetadata metadata) =>
        CanReuseSessionObservation
        && (!IsWeakMetadata(metadata) || metadata.MemoryObservationEpoch == MemoryObservationEpoch);

    private bool RequiresWeakProof(SourceTechnicalMetadata? expected, ThumbnailProfile profile) =>
        _storageMode == ThumbnailStorageMode.PersistentDisk
        || expected?.VerifiedContentIdentity is not null
        || !CanReuseSessionObservation
        || string.Equals(profile.Id, ThumbnailProfiles.DetailPreview.Id, StringComparison.Ordinal);

    private string GetLookupKey(
        ThumbnailSource source, ThumbnailProfile profile, SourceTechnicalMetadata metadata)
    {
        var key = ThumbnailCache.GetCacheKey(source, profile);
        return metadata.MemorySessionEpoch == 0 ? key :
            string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{key}|memory:{_sessionNonce}:{metadata.MemorySessionEpoch}");
    }

    private string GetPresentationKey(string lookupKey, SourceTechnicalMetadata metadata)
    {
        if (metadata.MemorySessionEpoch == 0) return lookupKey;
        var payload = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{lookupKey}|raster:{Interlocked.Increment(ref _nextRasterEpoch)}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private SourceTechnicalMetadata RememberFreshMemoryMetadata(
        ThumbnailSource source, SourceTechnicalMetadata actual, long observationEpoch)
    {
        var key = SourceMetadataKey.From(source);
        lock (_metadataGate)
        {
            if (_metadataCache.TryGetValue(key, out var existing))
            {
                if (existing.Metadata.VerifiedContentIdentity is not null
                    || (existing.Metadata.MemorySessionEpoch != 0
                        && existing.Metadata.MemoryObservationEpoch == observationEpoch))
                {
                    EnsureSameMetadata(source.SourcePath, actual, existing.Metadata);
                    _metadataLru.Remove(existing.Node);
                    _metadataLru.AddFirst(existing.Node);
                    return existing.Metadata;
                }
            }

            var transient = actual with
            {
                MemorySessionEpoch = Interlocked.Increment(ref _nextSessionEpoch),
                MemoryObservationEpoch = observationEpoch
            };
            // Never let an older in-flight snapshot replace a new epoch.
            // Its actual raster may finish, but its old observation label is
            // not reusable or eligible to attach after the boundary moves.
            if (observationEpoch == MemoryObservationEpoch)
                RememberMetadata(source, transient);
            return transient;
        }
    }

    private static bool IsWeakMetadata(SourceTechnicalMetadata metadata) =>
        FileSourceIdentityProbe.GetKind(metadata.SourceIdentity) == FileSourceIdentityKind.WindowsFileId;

    private SourceTechnicalMetadata? ResolveRememberedMetadata(
        ThumbnailSource source, SourceTechnicalMetadata? expected)
    {
        var remembered = TryGetRememberedMetadata(source);
        if (!CanReuseSessionObservation || (remembered is not null && IsWeakMetadata(remembered)
            && remembered.MemoryObservationEpoch != MemoryObservationEpoch))
            return null;
        if (expected is null)
            return remembered;
        // The bounded cache establishes verification within this generator's
        // observed revision lifetime. Do not use persisted weak cache content
        // before one actual guarded source read in this session.
        return remembered is not null
            && (remembered.VerifiedContentIdentity is not null
                || (_storageMode == ThumbnailStorageMode.MemoryOnly
                    && expected.VerifiedContentIdentity is null
                    && remembered.MemorySessionEpoch != 0))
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
        ThumbnailSource source, bool requireObservedPath = false)
    {
        var key = SourceMetadataKey.From(source);

        lock (_metadataGate)
        {
            if (!_metadataCache.TryGetValue(key, out var entry)
                || (requireObservedPath && !string.Equals(entry.ObservedPath, source.SourcePath, StringComparison.Ordinal)))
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
            // Do not allow an older guarded completion to replace a newer
            // observation's remembered proof after lock contention.
            if (IsWeakMetadata(metadata) && metadata.MemoryObservationEpoch != MemoryObservationEpoch)
                return;

            if (_metadataCache.TryGetValue(key, out var existing))
            {
                existing.Metadata = metadata;
                existing.ObservedPath = source.SourcePath;
                _metadataLru.Remove(existing.Node);
                _metadataLru.AddFirst(existing.Node);
                return;
            }

            var node = _metadataLru.AddFirst(key);
            _metadataCache.Add(
                key,
                new MetadataCacheEntry(metadata, source.SourcePath, node));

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
        string observedPath,
        LinkedListNode<SourceMetadataKey> node)
    {
        public SourceTechnicalMetadata Metadata { get; set; } = metadata;

        public string ObservedPath { get; set; } = observedPath;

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
        string PresentationKey,
        long? SessionObservationEpoch,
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
