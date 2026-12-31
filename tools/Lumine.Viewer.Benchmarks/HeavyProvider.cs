using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Image;

namespace Lumine.Viewer.Benchmarks;

// Diagnostic only. The real Image pipeline sees 96 distinct 2400x2800
// uncompressed RGB PNGs, not pre-encoded thumbnails. Solid ID markers
// disambiguate a stale raster from the expected asset, even at the edge.
// This is a controlled byte-size/geometry workload, NOT high-entropy art.
// No DB bridge or persistent metadata: use the session's normal memory cache.
internal sealed class HeavyProvider : IViewerAssetProvider, IPromotableViewerThumbnailProvider, IAsyncDisposable
#if RESIDENT_PROBE
    , IResidentViewerThumbnailProvider
#endif
{
    private const int Number = 96;
    private const string Manifest = "lumine-grid-843-solid-v1.sha256";
    private readonly string _root;
    private readonly ViewerAsset[] _assets;
    private readonly ThumbnailPipeline _pipeline;
    private readonly ConcurrentQueue<TraceRow> _trace = new();
    private readonly long _origin = Stopwatch.GetTimestamp();
    private long _fullAdmissionObserved;
#if RESIDENT_PROBE
    private long _residentHits;
#endif

    private HeavyProvider(string root, ViewerAsset[] assets)
    {
        _root = root;
        _assets = assets;
        var policy = CoreResourcePolicy.Default;
        var constrained = Environment.GetEnvironmentVariable("LUMINE_DIAGNOSTIC_SOURCE_QUEUE_CAPACITY") == "4";
        var options = constrained
            ? new ThumbnailPipelineOptions { WorkerCount = policy.ThumbnailWorkerCount, QueueCapacity = 4,
                MaxForegroundBurst = policy.ThumbnailForegroundBurst, StorageMode = ThumbnailStorageMode.MemoryOnly,
                EncodedMemoryByteLimit = policy.EncodedThumbnailMemoryByteLimit }
            : ThumbnailPipelineOptions.FromResourcePolicy(policy, ThumbnailStorageMode.MemoryOnly);
        _pipeline = new ThumbnailPipeline(new ThumbnailCache(Path.Combine(root, "empty-cache"), policy), options);
    }

    public long Count => _assets.Length;
    internal ThumbnailPipelineQueueSnapshot Queues => _pipeline.QueueSnapshot;
    internal int Workers => _pipeline.WorkerCount;
    internal int ReservedWorkers => _pipeline.ReservedInteractiveWorkers;
    internal IReadOnlyList<ThumbnailActiveWorkSnapshot> ActiveWork => _pipeline.SnapshotActiveWork();


    public static (byte R, byte G, byte B) ExpectedRgb(long assetId)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(assetId, 1L);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(assetId, (long)Number);
        // Permute markers to avoid long runs of neighbouring colours.
        int n = ((int)assetId - 1) * 43 % 108;
        return ((byte)(30 + 42 * (n % 6)), (byte)(30 + 42 * (n / 6 % 6)),
            (byte)(148 + 44 * (n / 36)));
    }

    private static string Name(int id) => FormattableString.Invariant($"solid-{id:D3}.png");

    public static async Task<HeavyProvider> CreateAsync(string directory)
    {
        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        if (OperatingSystem.IsWindows() && !VipsRuntimePolicy.IsProcessLifetimePinned)
            throw new InvalidOperationException("Windows libvips module must be pinned before the diagnostic.");
        var root = Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        if (!File.Exists(Path.Combine(root, Manifest)))
        {
            if (Directory.EnumerateFileSystemEntries(root).Any())
                throw new InvalidDataException("Require a fresh fixture directory, not partial or unrelated content.");
            var rows = new List<string>(Number);
            using var blank = NetVips.Image.Black(2400, 2800, bands: 3);
            for (int id = 1; id <= Number; ++id)
            {
                var (r, g, b) = ExpectedRgb(id);
                using var values = blank.NewFromImage([r, g, b]);
                using var srgb = values.Copy(interpretation: NetVips.Enums.Interpretation.Srgb);
                var png = srgb.PngsaveBuffer(compression: 0, keep: NetVips.Enums.ForeignKeep.None);
                var path = Path.Combine(root, Name(id));
                await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await stream.WriteAsync(png).ConfigureAwait(false);
                var digest = Convert.ToHexString(SHA256.HashData(png));
                rows.Add(FormattableString.Invariant($"{digest} {id} {png.Length} {File.GetLastWriteTimeUtc(path).Ticks}"));
            }
            await using var output = new FileStream(Path.Combine(root, Manifest), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using var writer = new StreamWriter(output);
            foreach (var row in rows)
                await writer.WriteLineAsync(row).ConfigureAwait(false);
        }
        return new HeavyProvider(root, await InspectAsync(root, false).ConfigureAwait(false));
    }

    // Call once after all matched arms. Do not hash every source before each
    // trial: that would change the OS cache immediately before measurement.
    public static async Task VerifyAsync(string directory) =>
        _ = await InspectAsync(Path.GetFullPath(directory), true).ConfigureAwait(false);

    private static async Task<ViewerAsset[]> InspectAsync(string root, bool verifyBytes)
    {
        string[] rows = await File.ReadAllLinesAsync(Path.Combine(root, Manifest)).ConfigureAwait(false);
        if (rows.Length != Number)
            throw new InvalidDataException("Incomplete marked originals.");
        var assets = new ViewerAsset[Number];
        for (int i = 0; i < Number; i++)
        {
            int id = i + 1;
            var f = new FileInfo(Path.Combine(root, Name(id)));
            var parts = rows[i].Split(' ');
            if (!f.Exists || f.LinkTarget != null || f.Length is < 20_000_000 or > 21_000_000
                || parts.Length != 4 || parts[0].Length != 64
                || !parts[0].All(Uri.IsHexDigit)
                || rows[i] != FormattableString.Invariant($"{parts[0]} {id} {f.Length} {f.LastWriteTimeUtc.Ticks}"))
                throw new InvalidDataException("Missing or changed marked original.");
            if (verifyBytes)
            {
                await using var stream = f.OpenRead();
                if (Convert.ToHexString(await SHA256.HashDataAsync(stream).ConfigureAwait(false)) != parts[0])
                    throw new InvalidDataException("Marked original byte mismatch.");
            }
            assets[i] = new ViewerAsset(id, 1, f.Name, f.Name, f.Length, f.LastWriteTimeUtc.Ticks);
        }
        return assets;
    }

    public ValueTask<ViewerAsset> GetAssetAsync(long index, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
        return ValueTask.FromResult(_assets[index]);
    }

    public ValueTask<ViewerThumbnail> RequestAsync(ViewerAsset asset,
        ViewerThumbnailPriority priority, CancellationToken cancellationToken = default) =>
        RequestCoreAsync(asset, priority, default, cancellationToken);

    public ValueTask<ViewerThumbnail> RequestPromotableBackgroundAsync(ViewerAsset asset,
        CancellationToken foregroundPromotionToken, CancellationToken cancellationToken = default) =>
        RequestCoreAsync(asset, ViewerThumbnailPriority.Background, foregroundPromotionToken,
            cancellationToken);

#if RESIDENT_PROBE
    public ViewerThumbnail? TryGetResidentThumbnail(ViewerAsset asset, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var known = _assets[checked((int)asset.Id - 1)];
        if (asset.RelativePath != known.RelativePath || asset.SourceRevision != known.SourceRevision
            || asset.FileSize != known.FileSize || asset.ModifiedAtUtcTicks != known.ModifiedAtUtcTicks)
            return null;
        var metadata = asset.PersistedSourceMetadata;
        var source = new ThumbnailSource(known.Id, known.SourceRevision, Path.Combine(_root, known.RelativePath),
            known.FileSize, known.ModifiedAtUtcTicks, metadata?.Width, metadata?.Height,
            metadata?.RawWidth, metadata?.RawHeight, metadata?.HasAlpha, metadata?.Format,
            metadata?.SourceIdentity);
        var started = Stopwatch.GetTimestamp();
        var result = _pipeline.TryGetResidentMemoryThumbnail(source, ThumbnailProfiles.GridSmall, cancellationToken);
        if (result is not { SourceMetadata: { Width: 2400, Height: 2800 } m, EncodedBytes.Length: > 0 }
            || result.Width is < 1 or > 256 || result.Height != 256)
            return null;
        Interlocked.Increment(ref _residentHits);
        _trace.Enqueue(new TraceRow(asset.Id, (int)ViewerThumbnailPriority.Background, 1,
            Stopwatch.GetElapsedTime(_origin, started).TotalMilliseconds,
            Stopwatch.GetElapsedTime(started).TotalMilliseconds, null, false));
        return new ViewerThumbnail(result.CacheKey, result.CachePath, result.Width, result.Height,
            new ViewerSourceTechnicalMetadata(asset.SourceRevision, m.Width, m.Height, m.RawWidth,
                m.RawHeight, m.HasAlpha, m.Format, m.SourceIdentity), result.EncodedBytes);
    }

    public static async Task VerifyHeldResidentAsync(string root)
    {
        await using var provider = await CreateAsync(root).ConfigureAwait(false);
        var heldProvider = new HeldProvider(provider);
        await using var session = new ViewerSession(provider, heldProvider,
            new ViewerOptions { BackgroundSourceRequestLimit = 1 });
        var cold = await provider.GetAssetAsync(0).ConfigureAwait(false);
        var warm = await provider.GetAssetAsync(1).ConfigureAwait(false);
        var payload = await provider.RequestAsync(warm, ViewerThumbnailPriority.Foreground).ConfigureAwait(false);
        var before = provider._pipeline.Diagnostics;
        using var heldCancellation = new CancellationTokenSource();
        var held = session.GetThumbnailAsync(cold, ViewerThumbnailPriority.Background, heldCancellation.Token).AsTask();
        try
        {
            if (heldProvider.Starts != 1 || heldProvider.Probes != 0 || held.IsCompleted)
                throw new InvalidOperationException("Held provider did not occupy background source slot.");
            var resident = await session.GetThumbnailAsync(warm, ViewerThumbnailPriority.Background)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (resident.EncodedBytes is not { Length: > 0 }
                || !resident.EncodedBytes.AsSpan().SequenceEqual(payload.EncodedBytes)
                || heldProvider.Starts != 1 || heldProvider.Probes != 1 || held.IsCompleted)
                throw new InvalidOperationException("Real warm encoded source did not bypass held slot with exact pixels.");
            var after = provider._pipeline.Diagnostics;
            if (before.SourceOpens != after.SourceOpens || before.Generated != after.Generated
                || before.MetadataBytesHashed != after.MetadataBytesHashed)
                throw new InvalidOperationException("Resident probe did extra source work.");
            // Separately document the pre-existing ordinary cache behavior:
            // an ID/stat/revision alias with a nonexistent path. The candidate
            // must NOT extend that authority into its new bypass.
            var alias = new ThumbnailSource(warm.Id, warm.SourceRevision,
                Path.Combine(root, "not-observed-path.png"), warm.FileSize, warm.ModifiedAtUtcTicks);
            if (provider._pipeline.TryGetResidentMemoryThumbnail(alias, ThumbnailProfiles.GridSmall) is not null)
                throw new InvalidOperationException("Strict resident path witness accepted alias.");
            var beforeAlias = provider._pipeline.Diagnostics;
            try
            {
                var ordinary = await provider._pipeline.RequestAsync(alias, ThumbnailProfiles.GridSmall).ConfigureAwait(false);
                var afterAlias = provider._pipeline.Diagnostics;
                Console.WriteLine($"[ordinary-existing-path-gap] cache_hit={ordinary.CacheHit} source_opens={afterAlias.SourceOpens - beforeAlias.SourceOpens} path_exists={File.Exists(alias.SourcePath)}");
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                Console.WriteLine("[ordinary-existing-path-gap] rejected");
            }

            using var missCancellation = new CancellationTokenSource();
            var miss = session.GetThumbnailAsync(await provider.GetAssetAsync(2).ConfigureAwait(false),
                ViewerThumbnailPriority.Background, missCancellation.Token).AsTask();
            if (miss.IsCompleted || heldProvider.Starts != 1 || heldProvider.Probes != 2)
                throw new InvalidOperationException("Nonresident source escaped held admission.");
            missCancellation.Cancel();
            try { await miss.ConfigureAwait(false); throw new InvalidOperationException("Miss not cancelled."); }
            catch (OperationCanceledException) { }
        }
        finally
        {
            heldCancellation.Cancel();
            try { await held.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        Console.WriteLine("[resident-held] PASS exact warm bytes, no source work, cold wait, cancellation");
    }

    private sealed class HeldProvider(HeavyProvider inner) : IResidentViewerThumbnailProvider
    {
        public int Starts { get; private set; }
        public int Probes { get; private set; }
        public ViewerThumbnail? TryGetResidentThumbnail(ViewerAsset asset, CancellationToken cancellationToken = default)
        {
            Probes++;
            return inner.TryGetResidentThumbnail(asset, cancellationToken);
        }

        public async ValueTask<ViewerThumbnail> RequestAsync(ViewerAsset asset,
            ViewerThumbnailPriority priority, CancellationToken cancellationToken = default)
        {
            Starts++;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("Unexpected held completion.");
        }
    }
#endif

    private async ValueTask<ViewerThumbnail> RequestCoreAsync(ViewerAsset asset,
        ViewerThumbnailPriority priority, CancellationToken foregroundPromotionToken,
        CancellationToken cancellationToken)
    {
        var known = await GetAssetAsync(asset.Id - 1, cancellationToken).ConfigureAwait(false);
        if (asset.RelativePath != known.RelativePath || asset.SourceRevision != known.SourceRevision
            || asset.FileSize != known.FileSize || asset.ModifiedAtUtcTicks != known.ModifiedAtUtcTicks)
            throw new InvalidDataException("Mismatched synthetic viewer asset.");
        var metadata = asset.PersistedSourceMetadata;
        var source = new ThumbnailSource(known.Id, known.SourceRevision, Path.Combine(_root, known.RelativePath),
            known.FileSize, known.ModifiedAtUtcTicks, metadata?.Width, metadata?.Height,
            metadata?.RawWidth, metadata?.RawHeight, metadata?.HasAlpha, metadata?.Format,
            metadata?.SourceIdentity);
        var queued = _pipeline.QueueSnapshot;
        if (priority != ViewerThumbnailPriority.Interactive && queued.ForegroundQueued + queued.BackgroundQueued >= _pipeline.QueueCapacity)
            Interlocked.Increment(ref _fullAdmissionObserved);
        var started = Stopwatch.GetTimestamp();
        int status = -1;
        ThumbnailWorkTimings? timings = null;
        try
        {
            var result = await (priority == ViewerThumbnailPriority.Background
                && foregroundPromotionToken.CanBeCanceled
                ? _pipeline.RequestPromotableBackgroundAsync(source, ThumbnailProfiles.GridSmall,
                    foregroundPromotionToken, cancellationToken)
                : _pipeline.RequestAsync(source, ThumbnailProfiles.GridSmall, priority switch
                {
                    ViewerThumbnailPriority.Interactive => ThumbnailPriority.Interactive,
                    ViewerThumbnailPriority.Foreground => ThumbnailPriority.Foreground,
                    ViewerThumbnailPriority.Background => ThumbnailPriority.Background,
                    _ => throw new ArgumentOutOfRangeException(nameof(priority))
                }, cancellationToken)).ConfigureAwait(false);

            var m = result.SourceMetadata;
            if (m is not { Width: 2400, Height: 2800 } || result.EncodedBytes is not { Length: > 0 }
                || result.Width is < 1 or > 256 || result.Height != 256)
                throw new InvalidDataException("Unexpected thumbnail dimensions or payload.");
            status = result.CacheHit ? 1 : 0;
            timings = result.WorkTimings;
            return new ViewerThumbnail(result.CacheKey, result.CachePath, result.Width, result.Height,
                new ViewerSourceTechnicalMetadata(asset.SourceRevision, m.Width, m.Height, m.RawWidth,
                    m.RawHeight, m.HasAlpha, m.Format, m.SourceIdentity), result.EncodedBytes,
                timings is { } t ? new ViewerThumbnailSourceTimings(
                    t.QueueAdmissionMilliseconds, t.WorkerQueueMilliseconds, t.SourceMetadataMilliseconds,
                    t.SourceKeyWaitMilliseconds, t.NativeSetupMilliseconds, t.RenderEncodeMilliseconds) : null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            status = -2;
            throw;
        }
        finally
        {
            _trace.Enqueue(new TraceRow(asset.Id, (int)priority, status,
                Stopwatch.GetElapsedTime(_origin, started).TotalMilliseconds,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, timings,
                foregroundPromotionToken.IsCancellationRequested));
        }
    }

    // Status 0 = generated, 1 = encoded memory hit, -1 = failed, -2 = cancelled.
    // Monotonic stamps are milliseconds relative to OriginTicks, not wall time.
    private sealed record TraceRow(long Id, int Priority, int Status, double StartMs,
        double DurationMs, ThumbnailWorkTimings? Phases, bool ForegroundPromoted);

    public object Diagnostics => new
    {
        OriginTicks = _origin, Frequency = Stopwatch.Frequency, Count,
        MinimumBytes = _assets.Min(a => a.FileSize), MaximumBytes = _assets.Max(a => a.FileSize),
        _pipeline.WorkerCount, _pipeline.QueueCapacity, _pipeline.ReservedInteractiveWorkers,
        StorageMode = (int)_pipeline.StorageMode, ThumbnailProfiles.GridSmall.Quality,
        ThumbnailProfiles.GridSmall.MaxWidth, ThumbnailProfiles.GridSmall.MaxHeight,
        FullAdmissionObserved = Interlocked.Read(ref _fullAdmissionObserved),
#if RESIDENT_PROBE
        ResidentHits = Interlocked.Read(ref _residentHits),
#else
        ResidentHits = 0L,
#endif
        Pipeline = _pipeline.Diagnostics, Memory = _pipeline.MemoryCacheStats,
        Queue = _pipeline.QueueSnapshot, Requests = _trace.ToArray()
    };

    public ValueTask DisposeAsync() => _pipeline.DisposeAsync();
}
