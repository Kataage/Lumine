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
{
    private const int Number = 96;
    private const string Manifest = "lumine-grid-843-solid-v1.sha256";
    private readonly string _root;
    private readonly ViewerAsset[] _assets;
    private readonly ThumbnailPipeline _pipeline;
    private readonly ConcurrentQueue<TraceRow> _trace = new();
    private readonly long _origin = Stopwatch.GetTimestamp();

    private readonly string? _diagnosticCacheRoot;
    private readonly string _persistentMode;

    private HeavyProvider(string root, ViewerAsset[] assets, string mode, string? cacheRoot)
    {
        _root = root;
        _assets = assets;
        _persistentMode = mode;
        _diagnosticCacheRoot = cacheRoot;
        _pipeline = CreatePipeline(cacheRoot ?? Path.Combine(root, "empty-cache"),
            cacheRoot is null ? ThumbnailStorageMode.MemoryOnly : ThumbnailStorageMode.PersistentDisk);
    }

    private static ThumbnailPipeline CreatePipeline(string root, ThumbnailStorageMode mode)
    {
        var policy = CoreResourcePolicy.Default;
        return new ThumbnailPipeline(new ThumbnailCache(root, policy),
            ThumbnailPipelineOptions.FromResourcePolicy(policy, mode));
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
        var assets = await InspectAsync(root, false).ConfigureAwait(false);
        var mode = Environment.GetEnvironmentVariable("LUMINE_DIAGNOSTIC_PERSISTENT_MODE") ?? "memory";
        if (mode == "memory")
            return new HeavyProvider(root, assets, mode, null);
        if (mode is not ("cold" or "half" or "all"))
            throw new ArgumentException("Unknown persistent diagnostic fixture state.");
        var cacheRoot = Path.Combine(root, "persistent-diagnostic-" + Guid.NewGuid().ToString("N"));
        // All persistent arms begin with the same fully persisted technical
        // metadata. This preflight is not timed and does not decode pixels.
        for (var i = 0; i < assets.Length; i++)
        {
            var a = assets[i];
            using var snapshot = await ImageSourceSnapshot.OpenAsync(Path.Combine(root, a.RelativePath),
                a.FileSize, a.ModifiedAtUtcTicks).ConfigureAwait(false);
            var m = snapshot.Metadata;
            assets[i] = a with { Width = m.Width, Height = m.Height, RawWidth = m.RawWidth,
                RawHeight = m.RawHeight, Format = m.Format, HasAlpha = m.HasAlpha, SourceIdentity = m.SourceIdentity };
        }
        if (mode != "cold")
        {
            await using var prime = CreatePipeline(cacheRoot, ThumbnailStorageMode.PersistentDisk);
            var selected = assets.Where(a => mode == "all" || a.Id % 2 == 0).ToArray();
            var result = await Task.WhenAll(selected.Select(a =>
            {
                var m = a.PersistedSourceMetadata!;
                return prime.RequestAsync(new ThumbnailSource(a.Id, a.SourceRevision, Path.Combine(root, a.RelativePath),
                    a.FileSize, a.ModifiedAtUtcTicks, m.Width, m.Height, m.RawWidth, m.RawHeight, m.HasAlpha, m.Format, m.SourceIdentity),
                    ThumbnailProfiles.GridSmall);
            })).ConfigureAwait(false);
            if (result.Length != (mode == "all" ? Number : Number / 2)
                || result.Any(static r => r.CacheHit || r.EncodedBytes is not null || !File.Exists(r.CachePath)))
                throw new InvalidDataException("Persistent fixture prime was not exact.");
        }
        return new HeavyProvider(root, assets, mode, cacheRoot);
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

    private async ValueTask<ViewerThumbnail> RequestCoreAsync(ViewerAsset asset,
        ViewerThumbnailPriority priority, CancellationToken foregroundPromotionToken,
        CancellationToken cancellationToken)
    {
        var known = await GetAssetAsync(asset.Id - 1, cancellationToken).ConfigureAwait(false);
        if (asset.RelativePath != known.RelativePath || asset.SourceRevision != known.SourceRevision
            || asset.FileSize != known.FileSize || asset.ModifiedAtUtcTicks != known.ModifiedAtUtcTicks)
            throw new InvalidDataException("Mismatched synthetic viewer asset.");
        var metadata = asset.PersistedSourceMetadata ?? known.PersistedSourceMetadata;
        var source = new ThumbnailSource(known.Id, known.SourceRevision, Path.Combine(_root, known.RelativePath),
            known.FileSize, known.ModifiedAtUtcTicks, metadata?.Width, metadata?.Height,
            metadata?.RawWidth, metadata?.RawHeight, metadata?.HasAlpha, metadata?.Format,
            metadata?.SourceIdentity);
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
            var validPayload = _pipeline.StorageMode == ThumbnailStorageMode.MemoryOnly
                ? result.EncodedBytes is { Length: > 0 }
                : !string.IsNullOrWhiteSpace(result.CachePath);
            if (m is not { Width: 2400, Height: 2800 } || !validPayload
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
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, timings));
        }
    }

    // Status 0 = generated, 1 = encoded memory hit, -1 = failed, -2 = cancelled.
    // Monotonic stamps are milliseconds relative to OriginTicks, not wall time.
    private sealed record TraceRow(long Id, int Priority, int Status, double StartMs,
        double DurationMs, ThumbnailWorkTimings? Phases);

    public object Diagnostics => new
    {
        OriginTicks = _origin, Frequency = Stopwatch.Frequency, Count,
        MinimumBytes = _assets.Min(a => a.FileSize), MaximumBytes = _assets.Max(a => a.FileSize),
        _pipeline.WorkerCount, _pipeline.QueueCapacity, _pipeline.ReservedInteractiveWorkers,
        StorageMode = (int)_pipeline.StorageMode, PersistentMode = _persistentMode, ThumbnailProfiles.GridSmall.Quality,
        ThumbnailProfiles.GridSmall.MaxWidth, ThumbnailProfiles.GridSmall.MaxHeight,
        Pipeline = _pipeline.Diagnostics, Memory = _pipeline.MemoryCacheStats,
        Queue = _pipeline.QueueSnapshot, Requests = _trace.ToArray()
    };

    public async ValueTask DisposeAsync()
    {
        await _pipeline.DisposeAsync().ConfigureAwait(false);
        if (_diagnosticCacheRoot is not null && Directory.Exists(_diagnosticCacheRoot))
            Directory.Delete(_diagnosticCacheRoot, recursive: true);
    }
}
