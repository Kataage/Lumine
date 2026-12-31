using Lumine.Core;

namespace Lumine.Viewer;

public enum ViewerThumbnailPriority
{
    Interactive = 0,
    Foreground = 1,
    Background = 2
}

public enum ViewerLayoutMode
{
    Grid = 0,
    List = 1
}

public enum ViewerSelectionMode
{
    Replace = 0,
    Toggle = 1,
    Range = 2
}

public sealed record ViewerSelectionSnapshot(
    IReadOnlyList<long> Indices,
    long PrimaryIndex,
    long AnchorIndex)
{
    public int Count => Indices.Count;
}

public readonly record struct ViewerPageCursor(
    long ModifiedAtUtcTicks,
    long AssetId,
    string? FileName = null,
    long? CreatedAtUtcTicks = null,
    long? FileSize = null,
    int? Rating = null,
    string? StatusLabel = null,
    long? Position = null);

public sealed record ViewerAsset(
    long Id,
    long SourceRevision,
    string RelativePath,
    string DisplayName,
    long FileSize,
    long ModifiedAtUtcTicks,
    int? Width = null,
    int? Height = null,
    string? Format = null,
    string? SourceIdentity = null,
    int? RawWidth = null,
    int? RawHeight = null,
    bool? HasAlpha = null,
    long? CreatedAtUtcTicks = null,
    int? Rating = null,
    bool Favorite = false,
    string? StatusLabel = null,
    string? ColorLabel = null)
{
    public string? VerifiedContentIdentity { get; init; }

    public ViewerSourceTechnicalMetadata? PersistedSourceMetadata =>
        Width is > 0
        && Height is > 0
        && RawWidth is > 0
        && RawHeight is > 0
        && HasAlpha.HasValue
        && !string.IsNullOrWhiteSpace(Format)
        && Lumine.Core.FileSourceIdentityProbe.IsValid(SourceIdentity)
            ? new ViewerSourceTechnicalMetadata(
                SourceRevision,
                Width.Value,
                Height.Value,
                RawWidth.Value,
                RawHeight.Value,
                HasAlpha.Value,
                Format!,
                SourceIdentity!)
            {
                VerifiedContentIdentity = VerifiedContentIdentity
            }
            : null;
}

public sealed record ViewerAssetPage(
    IReadOnlyList<ViewerAsset> Items,
    ViewerPageCursor? NextCursor);

public sealed record ViewerSourceTechnicalMetadata(
    long SourceRevision,
    int Width,
    int Height,
    int RawWidth,
    int RawHeight,
    bool HasAlpha,
    string Format,
    string SourceIdentity)
{
    public string? VerifiedContentIdentity { get; init; }

    public long EstimatedRgbaBytes =>
        checked((long)Width * Height * 4L);
}

// Privacy-safe phase timing propagated to acceptance for one visible tile.
// Nullable for cache hits and non-Image thumbnail providers.
public readonly record struct ViewerThumbnailSourceTimings(
    double QueueAdmissionMilliseconds,
    double WorkerQueueMilliseconds,
    double SourceMetadataMilliseconds,
    double SourceKeyWaitMilliseconds,
    double NativeSetupMilliseconds,
    double RenderEncodeMilliseconds);

public sealed record ViewerThumbnail(
    string CacheKey,
    string CachePath,
    int Width,
    int Height,
    ViewerSourceTechnicalMetadata? SourceMetadata = null,
    byte[]? EncodedBytes = null,
    ViewerThumbnailSourceTimings? SourceTimings = null)
{
    public bool SourceUnavailable { get; init; }
    public long? SessionObservationEpoch { get; init; }
}

public interface IViewerPageSource
{
    long Count { get; }

    ValueTask<ViewerAssetPage> GetPageAsync(
        int limit,
        ViewerPageCursor? cursor = null,
        CancellationToken cancellationToken = default);
}

public interface IViewerAssetProvider
{
    long Count { get; }

    ValueTask<ViewerAsset> GetAssetAsync(
        long index,
        CancellationToken cancellationToken = default);
}

public interface IViewerSelectionIdProvider
{
    ValueTask<IReadOnlyList<long>> GetAssetIdsAsync(
        IReadOnlyList<long> indices,
        CancellationToken cancellationToken = default);
}

public interface IViewerThumbnailProvider
{
    ValueTask<ViewerThumbnail> RequestAsync(
        ViewerAsset asset,
        ViewerThumbnailPriority priority,
        CancellationToken cancellationToken = default);
}

// Optional cache-only path; no source I/O, native admission or metadata write.
public interface IResidentViewerThumbnailProvider : IViewerThumbnailProvider
{
    ViewerThumbnail? TryGetResidentThumbnail(ViewerAsset asset, CancellationToken cancellationToken = default);
}

// Session-only source observations expire when filesystem coverage is lost.
public interface IViewerThumbnailObservationProvider : IViewerThumbnailProvider
{
    long? ObservationEpoch { get; }
    bool CanObserveChanges { get; }
    Task<long> WaitForObservationChangeAsync(long observedEpoch, CancellationToken token);
}

// Optional capability for providers whose admitted Background work can
// still be waiting in a lower-priority source queue. The promotion token is
// a one-way priority signal, not cancellation of the shared source request.
public interface IPromotableViewerThumbnailProvider : IViewerThumbnailProvider
{
    ValueTask<ViewerThumbnail> RequestPromotableBackgroundAsync(
        ViewerAsset asset,
        CancellationToken foregroundPromotionToken,
        CancellationToken cancellationToken = default);
}

public sealed class ViewerOptions
{
    public double TileWidth { get; init; } = 180;

    public double TileHeight { get; init; } = 180;

    public double TileSpacing { get; init; } = 8;

    // Keep a small bounded lookahead in both directions; the current
    // viewport itself is always loaded at Foreground priority.
    public int PrefetchRows { get; init; } = 2;

    // #634: speculative source requests must never fill every native
    // thumbnail worker. Leave at least one worker available for visible
    // foreground / interactive requests during Cold far seeks. This is
    // an admission limit, not a smaller bitmap/source memory cache.
    public int BackgroundSourceRequestLimit { get; init; } = 2;

    // Give foreground requests a brief chance to enqueue, but do not
    // require all visible tiles to finish before warming adjacent rows.
    public TimeSpan PrefetchDelay { get; init; } = TimeSpan.FromMilliseconds(8);

    public int MetadataPageSize { get; init; } = 256;

    public int MetadataPageCacheSize { get; init; } = 8;

    public int CursorCheckpointStride { get; init; } = 16;

    public int CursorCheckpointLimit { get; init; } = 128;

    public int DecodedBitmapEntryLimit { get; init; } =
        CoreResourcePolicy.Default.DecodedThumbnailEntryLimit;

    public long DecodedBitmapByteLimit { get; init; } =
        CoreResourcePolicy.Default.DecodedThumbnailByteLimit;

    // Decode display thumbnails, not full encoded 512px+ source bitmaps.
    // 384px supports roughly 2x standard grid tiles while avoiding
    // 32 MiB leased-cache stalls on ordinary mounted viewports.
    public int DecodedThumbnailMaxDimension { get; init; } = 384;

    public static ViewerOptions FromResourcePolicy(
        CoreResourcePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        return new ViewerOptions
        {
            BackgroundSourceRequestLimit = Math.Max(
                1, policy.ThumbnailWorkerCount / 2),
            DecodedBitmapEntryLimit =
                policy.DecodedThumbnailEntryLimit,
            DecodedBitmapByteLimit =
                policy.DecodedThumbnailByteLimit
        };
    }
}

public readonly record struct ViewerPagingDiagnostics(
    long PagesFetched,
    int CachedPages,
    int CursorCheckpoints);

public readonly record struct ViewerRuntimeDiagnostics(
    long ThumbnailRequests,
    long ThumbnailRequestsCoalesced,
    long ThumbnailRequestsCancelled,
    long ThumbnailRequestsFailed,
    long TileLoadFailures,
    int InFlightThumbnailRequests,
    int AttachedTiles,
    int ReadyTiles,
    int DecodedBitmapEntries,
    long DecodedBitmapBytes,
    int ActiveBitmapDecodes,
    int PeakConcurrentBitmapDecodes,
    string? LastTileLoadError);

// A failed warm lookup is not always an evicted decoded Bitmap:
// most misses have no speculative descriptor at all. Keep the two
// causes separate before choosing a memory/retention policy.
public readonly record struct ViewerWarmPresentationDiagnostics(
    long LookupAttempts,
    long Hits,
    long MissingDescriptor,
    long BitmapUnavailable);

public enum ViewerDetailLoadState
{
    Empty = 0,
    LoadingPreview = 1,
    PreviewReady = 2,
    LoadingOriginal = 3,
    OriginalReady = 4,
    Error = 5
}

public sealed record ViewerDetailMetadata(
    int Width,
    int Height,
    bool HasAlpha,
    string? Format,
    long FileSize,
    long EstimatedRgbaBytes);

public sealed class ViewerOriginalBitmap : IDisposable, IAsyncDisposable
{
    private Avalonia.Media.Imaging.Bitmap? _bitmap;
    private readonly TaskCompletionSource _disposed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ViewerOriginalBitmap(
        Avalonia.Media.Imaging.Bitmap bitmap,
        ViewerDetailMetadata metadata)
    {
        _bitmap = bitmap ?? throw new ArgumentNullException(nameof(bitmap));
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
    }

    public Avalonia.Media.Imaging.Bitmap Bitmap =>
        _bitmap ?? throw new ObjectDisposedException(nameof(ViewerOriginalBitmap));

    public ViewerDetailMetadata Metadata { get; }

    public bool IsDisposePending =>
        _bitmap is null && !_disposed.Task.IsCompleted;

    public Task DisposalCompletion => _disposed.Task;

    public void Dispose() =>
        _ = BeginDispose();

    public ValueTask DisposeAsync() =>
        new(BeginDispose());

    public Task BeginDispose() =>
        DisposeAfterAsync(Task.CompletedTask);

    public Task DisposeAfterAsync(Task releaseFence)
    {
        ArgumentNullException.ThrowIfNull(releaseFence);

        var bitmap = Interlocked.Exchange(ref _bitmap, null);
        if (bitmap is null)
        {
            return _disposed.Task;
        }

        _ = DisposeAfterFenceCoreAsync(
            bitmap,
            releaseFence);

        return _disposed.Task;
    }

    private async Task DisposeAfterFenceCoreAsync(
        Avalonia.Media.Imaging.Bitmap bitmap,
        Task releaseFence)
    {
        try
        {
            await releaseFence.ConfigureAwait(false);

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                bitmap.Dispose);

            _disposed.TrySetResult();
        }
        catch (Exception exception)
        {
            _disposed.TrySetException(exception);
        }
    }
}

public interface IViewerDetailProvider
{
    ValueTask<ViewerThumbnail> RequestPreviewAsync(
        ViewerAsset asset,
        CancellationToken cancellationToken = default);

    Task<ViewerOriginalBitmap> LoadOriginalAsync(
        ViewerAsset asset,
        long maxDecodedBytes,
        CancellationToken cancellationToken = default);
}

public sealed class ViewerDetailOptions
{
    public long PreviewDecodedByteLimit { get; init; } =
        CoreResourcePolicy.Default.DetailPreviewByteLimit;

    public int PreviewDecodedEntryLimit { get; init; } =
        CoreResourcePolicy.Default.DetailPreviewEntryLimit;

    public long OriginalDecodedByteLimit { get; init; } =
        CoreResourcePolicy.Default.DetailOriginalByteLimit;

    public double MinZoom { get; init; } = 0.05;

    public double MaxZoom { get; init; } = 16;

    public double ZoomStep { get; init; } = 1.25;

    public static ViewerDetailOptions FromResourcePolicy(
        CoreResourcePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        return new ViewerDetailOptions
        {
            PreviewDecodedByteLimit =
                policy.DetailPreviewByteLimit,
            PreviewDecodedEntryLimit =
                policy.DetailPreviewEntryLimit,
            OriginalDecodedByteLimit =
                policy.DetailOriginalByteLimit
        };
    }
}

public sealed record ViewerDetailSnapshot(
    long SelectedIndex,
    ViewerAsset? Asset,
    ViewerDetailMetadata? Metadata,
    ViewerDetailLoadState State,
    Avalonia.Media.Imaging.Bitmap? Bitmap,
    bool IsOriginal,
    string? ErrorMessage,
    long SelectionVersion);
