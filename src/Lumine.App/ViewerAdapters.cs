using System.Diagnostics;
using Lumine.Image;
using Lumine.Library;
using Lumine.Viewer;

namespace Lumine.App;

internal sealed class LibraryViewerPageSource : IViewerPageSource
{
    private readonly LibraryService _library;
    private readonly long _libraryId;

    public LibraryViewerPageSource(
        LibraryService library,
        long libraryId,
        long assetCount)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegative(assetCount);

        _libraryId = libraryId;
        Count = assetCount;
    }

    public long Count { get; }

    public async ValueTask<ViewerAssetPage> GetPageAsync(
        int limit,
        ViewerPageCursor? cursor = null,
        CancellationToken cancellationToken = default)
    {
        AssetCursor? libraryCursor = cursor is { } value
            ? new AssetCursor(value.ModifiedAtUtcTicks, value.AssetId)
            : null;

        var page = await _library.GetAssetPageAsync(
            _libraryId,
            limit,
            libraryCursor,
            cancellationToken).ConfigureAwait(false);

        var items = page.Items
            .Select(static asset => new ViewerAsset(
                asset.Id,
                asset.SourceRevision,
                asset.RelativePath,
                asset.FileName,
                asset.FileSize,
                asset.ModifiedAtUtc.UtcDateTime.Ticks,
                asset.Width,
                asset.Height,
                asset.Format,
                asset.SourceIdentity,
                asset.RawWidth,
                asset.RawHeight,
                asset.HasAlpha)
            {
                VerifiedContentIdentity = asset.VerifiedContentIdentity
            })
            .ToArray();

        ViewerPageCursor? next = page.NextCursor is { } nextCursor
            ? new ViewerPageCursor(
                nextCursor.ModifiedAtUtcTicks,
                nextCursor.Id)
            : null;

        return new ViewerAssetPage(items, next);
    }
}

internal sealed class LibraryViewerQueryPageSource : IViewerPageSource, IDisposable
{
    private readonly LibraryService _library;
    private readonly long _libraryId;
    private readonly AssetQuery _query;
    private readonly SemaphoreSlim _orderGate =
        new(1, 1);
    private IReadOnlyList<long>? _orderedIds;
    private int _disposed;

    public LibraryViewerQueryPageSource(
        LibraryService library,
        long libraryId,
        AssetQuery query,
        long assetCount)
    {
        _library = library
            ?? throw new ArgumentNullException(nameof(library));
        _query = query
            ?? throw new ArgumentNullException(nameof(query));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegative(assetCount);

        _libraryId = libraryId;
        Count = assetCount;
    }

    public long Count { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _orderedIds = null;
        _orderGate.Dispose();
    }

    public async ValueTask<ViewerAssetPage> GetPageAsync(
        int limit,
        ViewerPageCursor? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (UsesMaterializedOrder(_query.SortOrder))
        {
            return await GetMaterializedPageAsync(
                limit,
                cursor,
                cancellationToken)
                .ConfigureAwait(false);
        }

        var libraryCursor =
            cursor is { } value
                ? ToLibraryCursor(
                    _query.SortOrder,
                    value)
                : null;

        var page = await _library.GetAssetPageAsync(
            _libraryId,
            _query,
            limit,
            libraryCursor,
            cancellationToken).ConfigureAwait(false);

        return new ViewerAssetPage(
            page.Items
                .Select(ToViewerAsset)
                .ToArray(),
            page.NextCursor is { } nextCursor
                ? ToViewerCursor(nextCursor)
                : (ViewerPageCursor?)null);
    }

    private async ValueTask<ViewerAssetPage>
        GetMaterializedPageAsync(
            int limit,
            ViewerPageCursor? cursor,
            CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit));
        }

        var orderedIds =
            await EnsureOrderedIdsAsync(
                cancellationToken)
                .ConfigureAwait(false);

        var position =
            cursor?.Position
            ?? 0;
        if (position < 0
            || position >= orderedIds.Count)
        {
            return new ViewerAssetPage(
                [],
                null);
        }

        var take =
            checked(
                (int)Math.Min(
                    limit,
                    orderedIds.Count - position));
        var pageIds =
            new long[take];
        for (var offset = 0; offset < take; offset++)
        {
            pageIds[offset] =
                orderedIds[
                    checked((int)(position + offset))];
        }

        var assets =
            await _library.GetAssetsByIdsAsync(
                _libraryId,
                pageIds,
                cancellationToken)
                .ConfigureAwait(false);

        var nextPosition =
            position + take;
        ViewerPageCursor? next =
            nextPosition < orderedIds.Count
                ? new ViewerPageCursor(
                    0,
                    pageIds[^1],
                    Position: nextPosition)
                : null;

        return new ViewerAssetPage(
            assets.Select(ToViewerAsset).ToArray(),
            next);
    }

    private async Task<IReadOnlyList<long>>
        EnsureOrderedIdsAsync(
            CancellationToken cancellationToken)
    {
        if (_orderedIds is not null)
        {
            return _orderedIds;
        }

        await _orderGate.WaitAsync(
            cancellationToken)
            .ConfigureAwait(false);
        try
        {
            if (_orderedIds is null)
            {
                var ordered =
                    await _library.GetOrderedAssetIdsAsync(
                        _libraryId,
                        _query,
                        cancellationToken)
                        .ConfigureAwait(false);

                if (ordered.Count != Count)
                {
                    throw new InvalidOperationException(
                        "Browse result changed while materializing sort order. "
                        + "Refresh the current view.");
                }

                _orderedIds = ordered;
            }

            return _orderedIds;
        }
        finally
        {
            _orderGate.Release();
        }
    }

    private static bool UsesMaterializedOrder(
        AssetSortOrder sortOrder) =>
        sortOrder is not AssetSortOrder.ModifiedNewest
            and not AssetSortOrder.ModifiedOldest;

    private static ViewerAsset ToViewerAsset(
        AssetInfo asset) =>
        new(
            asset.Id,
            asset.SourceRevision,
            asset.RelativePath,
            asset.FileName,
            asset.FileSize,
            asset.ModifiedAtUtc.UtcDateTime.Ticks,
            asset.Width,
            asset.Height,
            asset.Format,
            asset.SourceIdentity,
            asset.RawWidth,
            asset.RawHeight,
            asset.HasAlpha,
            asset.CreatedAtUtc?.UtcDateTime.Ticks,
            asset.Rating,
            asset.Favorite,
            asset.StatusLabel,
            asset.ColorLabel)
        {
            VerifiedContentIdentity = asset.VerifiedContentIdentity
        };

    private static AssetQueryCursor ToLibraryCursor(
        AssetSortOrder sortOrder,
        ViewerPageCursor cursor) =>
        sortOrder switch
        {
            AssetSortOrder.ModifiedNewest
                or AssetSortOrder.ModifiedOldest =>
                new AssetQueryCursor(
                    sortOrder,
                    cursor.AssetId,
                    ModifiedAtUtcTicks:
                        cursor.ModifiedAtUtcTicks),
            _ => throw new InvalidOperationException(
                "Materialized sort cursor reached keyset path.")
        };

    private static ViewerPageCursor ToViewerCursor(
        AssetQueryCursor cursor) =>
        cursor.SortOrder switch
        {
            AssetSortOrder.ModifiedNewest
                or AssetSortOrder.ModifiedOldest =>
                new ViewerPageCursor(
                    cursor.ModifiedAtUtcTicks
                        ?? throw new InvalidOperationException(
                            "Modified Library query cursor did not carry its timestamp."),
                    cursor.Id),
            _ => throw new InvalidOperationException(
                "Materialized sort cursor reached keyset path.")
        };
}

internal sealed class ImageViewerThumbnailProvider : IPromotableViewerThumbnailProvider, IViewerThumbnailObservationProvider, IResidentViewerThumbnailProvider
{
    private readonly ThumbnailPipeline _pipeline;
    private readonly WindowsLibrarySyncSession? _syncSession;
    private readonly string _libraryRoot;
    private readonly string _libraryRootPrefix;
    private readonly LibraryService? _library;
    private readonly long _libraryId;

    public ImageViewerThumbnailProvider(
        ThumbnailPipeline pipeline,
        string libraryRoot)
        : this(
            pipeline,
            libraryRoot,
            library: null,
            libraryId: 0)
    {
    }

    public ImageViewerThumbnailProvider(
        ThumbnailPipeline pipeline,
        string libraryRoot,
        LibraryService? library,
        long libraryId,
        WindowsLibrarySyncSession? syncSession = null)
    {
        _syncSession = syncSession;
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);

        if (library is not null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        }

        _library = library;
        _libraryId = libraryId;
        _libraryRoot = Path.GetFullPath(libraryRoot);
        _libraryRootPrefix =
            _libraryRoot.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
    }

    public long? ObservationEpoch => _pipeline.StorageMode == ThumbnailStorageMode.MemoryOnly
        ? _pipeline.MemoryObservationEpoch : null;

    public bool CanObserveChanges => ObservationEpoch.HasValue && _syncSession is not null;

    public Task<long> WaitForObservationChangeAsync(long observedEpoch, CancellationToken token) =>
        (_syncSession ?? throw new InvalidOperationException("No observation source."))
            .WaitForContentObservationChangeAsync(observedEpoch, token);

    public ValueTask<ViewerThumbnail> RequestAsync(
        ViewerAsset asset,
        ViewerThumbnailPriority priority,
        CancellationToken cancellationToken = default) =>
        RequestCoreAsync(asset, priority, default, cancellationToken);

    public ValueTask<ViewerThumbnail> RequestPromotableBackgroundAsync(
        ViewerAsset asset,
        CancellationToken foregroundPromotionToken,
        CancellationToken cancellationToken = default) =>
        RequestCoreAsync(asset, ViewerThumbnailPriority.Background,
            foregroundPromotionToken, cancellationToken);

    public ViewerThumbnail? TryGetResidentThumbnail(
        ViewerAsset asset, CancellationToken cancellationToken = default)
    {
        if (_syncSession is null || !_syncSession.CanReuseSessionObservation
            || ObservationEpoch is not { } epoch || _syncSession.ContentObservationEpoch != epoch)
            return null;

        var result = _pipeline.TryGetResidentMemoryThumbnail(
            ViewerImageMetadataBridge.CreateThumbnailSource(asset, ResolveSourcePath(asset)),
            ThumbnailProfiles.GridSmall, cancellationToken);
        if (result is not { SourceUnavailable: false, EncodedBytes.Length: > 0, SourceMetadata: { } metadata }
            || (result.SessionObservationEpoch is { } observed && observed != epoch)
            || !ViewerImageMetadataBridge.CanUseResidentWithoutWrite(_library, _libraryId, asset, metadata)
            || !_syncSession.CanReuseSessionObservation || ObservationEpoch != epoch
            || _syncSession.ContentObservationEpoch != epoch)
            return null;

        cancellationToken.ThrowIfCancellationRequested();
        return ToViewerThumbnail(result, asset);
    }

    private string ResolveSourcePath(ViewerAsset asset)
    {
        var relative = asset.RelativePath.Replace(
            '/',
            Path.DirectorySeparatorChar);
        var sourcePath = Path.GetFullPath(
            Path.Combine(_libraryRoot, relative));

        if (!sourcePath.StartsWith(
                _libraryRootPrefix,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Viewer asset escaped registered library root: {asset.RelativePath}");
        }

        return sourcePath;
    }

    private async ValueTask<ViewerThumbnail> RequestCoreAsync(
        ViewerAsset asset,
        ViewerThumbnailPriority priority,
        CancellationToken foregroundPromotionToken,
        CancellationToken cancellationToken)
    {
        var sourcePath = ResolveSourcePath(asset);

        var (result, effectiveAsset) =
            await ViewerImageMetadataBridge.RequestThumbnailWithRepairAsync(
                _pipeline,
                _library,
                _libraryId,
                asset,
                sourcePath,
                ThumbnailProfiles.GridSmall,
                priority switch
                {
                    ViewerThumbnailPriority.Interactive =>
                        ThumbnailPriority.Interactive,
                    ViewerThumbnailPriority.Foreground =>
                        ThumbnailPriority.Foreground,
                    ViewerThumbnailPriority.Background =>
                        ThumbnailPriority.Background,
                    _ => throw new ArgumentOutOfRangeException(
                        nameof(priority),
                        priority,
                        "Unknown Viewer thumbnail priority.")
                },
                foregroundPromotionToken,
                cancellationToken).ConfigureAwait(false);

        return ToViewerThumbnail(result, effectiveAsset);
    }

    private static ViewerThumbnail ToViewerThumbnail(ThumbnailResult result, ViewerAsset effectiveAsset)
    {
        return new ViewerThumbnail(
            result.CacheKey,
            result.CachePath,
            result.Width,
            result.Height,
            ViewerImageMetadataBridge.ToViewerMetadata(
                result.SourceMetadata,
                effectiveAsset.SourceRevision),
            result.EncodedBytes,
            result.WorkTimings is { } timings
                ? new ViewerThumbnailSourceTimings(
                    timings.QueueAdmissionMilliseconds,
                    timings.WorkerQueueMilliseconds,
                    timings.SourceMetadataMilliseconds,
                    timings.SourceKeyWaitMilliseconds,
                    timings.NativeSetupMilliseconds,
                    timings.RenderEncodeMilliseconds)
                : null)
        {
            SourceUnavailable = result.SourceUnavailable,
            SessionObservationEpoch = result.SessionObservationEpoch
        };
    }
}

internal sealed class ImageViewerDetailProvider : IViewerDetailProvider
{
    private readonly ThumbnailPipeline _thumbnailPipeline;
    private readonly string _libraryRoot;
    private readonly string _libraryRootPrefix;
    private readonly LibraryService? _library;
    private readonly long _libraryId;

    public ImageViewerDetailProvider(
        ThumbnailPipeline thumbnailPipeline,
        string libraryRoot)
        : this(
            thumbnailPipeline,
            libraryRoot,
            library: null,
            libraryId: 0)
    {
    }

    public ImageViewerDetailProvider(
        ThumbnailPipeline thumbnailPipeline,
        string libraryRoot,
        LibraryService? library,
        long libraryId)
    {
        _thumbnailPipeline = thumbnailPipeline
            ?? throw new ArgumentNullException(nameof(thumbnailPipeline));
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);

        if (library is not null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        }

        _library = library;
        _libraryId = libraryId;
        _libraryRoot = Path.GetFullPath(libraryRoot);
        _libraryRootPrefix =
            _libraryRoot.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
    }

    public async ValueTask<ViewerThumbnail> RequestPreviewAsync(
        ViewerAsset asset,
        CancellationToken cancellationToken = default)
    {
        var sourcePath = ResolveSourcePath(asset);
        var (result, effectiveAsset) =
            await ViewerImageMetadataBridge.RequestThumbnailWithRepairAsync(
                _thumbnailPipeline,
                _library,
                _libraryId,
                asset,
                sourcePath,
                ThumbnailProfiles.DetailPreview,
                ThumbnailPriority.Interactive,
                cancellationToken).ConfigureAwait(false);

        return new ViewerThumbnail(
            result.CacheKey,
            result.CachePath,
            result.Width,
            result.Height,
            ViewerImageMetadataBridge.ToViewerMetadata(
                result.SourceMetadata,
                effectiveAsset.SourceRevision),
            result.EncodedBytes)
        {
            SourceUnavailable = result.SourceUnavailable
        };
    }

    public async Task<ViewerOriginalBitmap> LoadOriginalAsync(
        ViewerAsset asset,
        long maxDecodedBytes,
        CancellationToken cancellationToken = default)
    {
        var sourcePath = ResolveSourcePath(asset);
        var preparedResult =
            await ViewerImageMetadataBridge.PrepareOriginalWithRepairAsync(
                _library,
                _libraryId,
                asset,
                sourcePath,
                cancellationToken).ConfigureAwait(false);
        using var prepared = preparedResult.Prepared;
        var info = prepared.Info;
        var effectiveAsset = preparedResult.Asset;

        cancellationToken.ThrowIfCancellationRequested();

        if (info.EstimatedRgbaBytes > maxDecodedBytes)
        {
            throw new FullResolutionBudgetExceededException(
                info.Width,
                info.Height,
                info.EstimatedRgbaBytes,
                maxDecodedBytes);
        }

        var bitmap = await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            () => CreateOriginalBitmap(info, cancellationToken));

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            await FullResolutionDecoder.DecodePreparedAsync(
                prepared,
                maxDecodedBytes,
                stripe =>
                {
                    var expectedRowBytes = checked(info.Width * 4);
                    var endY = checked(stripe.Y + stripe.Height);

                    if (stripe.Y < 0
                        || stripe.Height <= 0
                        || stripe.Width != info.Width
                        || stripe.RowBytes != expectedRowBytes
                        || endY > info.Height)
                    {
                        throw new InvalidOperationException(
                            $"Full-resolution stripe escaped the probed bitmap bounds: stripe={stripe.Width}x{stripe.Height}@{stripe.Y}, rowBytes={stripe.RowBytes}; bitmap={info.Width}x{info.Height}, rowBytes={expectedRowBytes}.");
                    }

                    using var framebuffer = bitmap.Lock();
                    if (framebuffer.RowBytes < stripe.RowBytes)
                    {
                        throw new InvalidOperationException(
                            $"Full-resolution framebuffer stride {framebuffer.RowBytes} is smaller than stripe stride {stripe.RowBytes}.");
                    }

                    for (var row = 0; row < stripe.Height; row++)
                    {
                        var destination = IntPtr.Add(
                            framebuffer.Address,
                            checked((stripe.Y + row) * framebuffer.RowBytes));
                        System.Runtime.InteropServices.Marshal.Copy(
                            stripe.RgbaBytes,
                            checked(row * stripe.RowBytes),
                            destination,
                            stripe.RowBytes);
                    }
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return new ViewerOriginalBitmap(
                bitmap,
                new ViewerDetailMetadata(
                    info.Width,
                    info.Height,
                    info.HasAlpha,
                    info.Format
                    ?? effectiveAsset.Format
                    ?? Path.GetExtension(sourcePath).TrimStart('.').ToLowerInvariant(),
                    effectiveAsset.FileSize,
                    info.EstimatedRgbaBytes));
        }
        catch
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                () => bitmap.Dispose());
            throw;
        }
    }

    internal static Avalonia.Media.Imaging.WriteableBitmap CreateOriginalBitmap(
        FullResolutionInfo info,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(info);
        cancellationToken.ThrowIfCancellationRequested();

        return new Avalonia.Media.Imaging.WriteableBitmap(
            new Avalonia.PixelSize(info.Width, info.Height),
            new Avalonia.Vector(96, 96),
            Avalonia.Platform.PixelFormats.Rgba8888,
            Avalonia.Platform.AlphaFormat.Unpremul);
    }

    private string ResolveSourcePath(ViewerAsset asset)
    {
        var relative = asset.RelativePath.Replace(
            '/',
            Path.DirectorySeparatorChar);
        var sourcePath = Path.GetFullPath(
            Path.Combine(_libraryRoot, relative));

        if (!sourcePath.StartsWith(
                _libraryRootPrefix,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Viewer asset escaped registered library root: {asset.RelativePath}");
        }

        return sourcePath;
    }
}


internal readonly record struct ViewerDirectMetadataWriteDiagnostics(
    long SuccessfulCommits,
    long TotalRepositoryServiceTicks,
    long MaxRepositoryServiceTicks,
    long TotalCommitTicks,
    long MaxCommitTicks);

internal static class ViewerImageMetadataBridge
{
    private const int PersistedMetadataCacheLimit = 8192;
    // Share only identical writes already in flight; when full, preserve
    // the original independently source-guarded write behavior.
    private const int MaxInFlightMetadataKeys = 128;
    private static long _directSuccessfulCommits;
    private static long _directRepositoryServiceTicks;
    private static long _directMaxRepositoryServiceTicks;
    private static long _directCommitTicks;
    private static long _directMaxCommitTicks;

    internal static ViewerDirectMetadataWriteDiagnostics DirectWriteDiagnostics =>
        new(
            Interlocked.Read(ref _directSuccessfulCommits),
            Interlocked.Read(ref _directRepositoryServiceTicks),
            Interlocked.Read(ref _directMaxRepositoryServiceTicks),
            Interlocked.Read(ref _directCommitTicks),
            Interlocked.Read(ref _directMaxCommitTicks));

    private static void RecordDirectWrite(
        long serviceTicks,
        long commitTicks)
    {
        Interlocked.Add(ref _directRepositoryServiceTicks, serviceTicks);
        Interlocked.Add(ref _directCommitTicks, commitTicks);
        Interlocked.Increment(ref _directSuccessfulCommits);
        ObserveMax(ref _directMaxRepositoryServiceTicks, serviceTicks);
        ObserveMax(ref _directMaxCommitTicks, commitTicks);
    }

    private static void ObserveMax(ref long maximum, long next)
    {
        long observed;
        while ((observed = Interlocked.Read(ref maximum)) < next)
        {
            if (Interlocked.CompareExchange(ref maximum, next, observed)
                == observed)
            {
                break;
            }
        }
    }

    private static readonly object PersistedMetadataGate = new();
    // A direct foreground request must never join the background batch queue.
    private static readonly Dictionary<
        (PersistedMetadataKey Key, bool PreferBatch), TaskCompletionSource<bool>>
        InFlightMetadataWrites = [];
    private static long _joinedMetadataRequests;
    private static readonly Dictionary<PersistedMetadataKey, LinkedListNode<PersistedMetadataKey>>
        PersistedMetadata = [];
    private static readonly LinkedList<PersistedMetadataKey> PersistedMetadataLru = [];
    private static long _metadataPersistenceWrites;

    internal static long MetadataPersistenceWrites =>
        Interlocked.Read(ref _metadataPersistenceWrites);

    internal static long JoinedMetadataRequests =>
        Interlocked.Read(ref _joinedMetadataRequests);

    public static ThumbnailSource CreateThumbnailSource(
        ViewerAsset asset,
        string sourcePath)
    {
        var metadata = asset.PersistedSourceMetadata;

        return new ThumbnailSource(
            asset.Id,
            asset.SourceRevision,
            sourcePath,
            asset.FileSize,
            asset.ModifiedAtUtcTicks,
            metadata?.Width,
            metadata?.Height,
            metadata?.RawWidth,
            metadata?.RawHeight,
            metadata?.HasAlpha,
            metadata?.Format,
            metadata?.SourceIdentity)
        {
            VerifiedContentIdentity = metadata?.VerifiedContentIdentity
        };
    }

    public static ViewerSourceTechnicalMetadata? ToViewerMetadata(
        SourceTechnicalMetadata? metadata,
        long sourceRevision) =>
        metadata is null
            ? null
            : new ViewerSourceTechnicalMetadata(
                sourceRevision,
                metadata.Width,
                metadata.Height,
                metadata.RawWidth,
                metadata.RawHeight,
                metadata.HasAlpha,
                metadata.Format,
                metadata.SourceIdentity)
            {
                VerifiedContentIdentity = metadata.VerifiedContentIdentity
            };

    public static ValueTask<(ThumbnailResult Result, ViewerAsset Asset)>
        RequestThumbnailWithRepairAsync(
            ThumbnailPipeline pipeline,
            LibraryService? library,
            long libraryId,
            ViewerAsset asset,
            string sourcePath,
            ThumbnailProfile profile,
            ThumbnailPriority priority,
            CancellationToken cancellationToken) =>
        RequestThumbnailWithRepairAsync(pipeline, library, libraryId, asset,
            sourcePath, profile, priority, default, cancellationToken);

    public static async ValueTask<(ThumbnailResult Result, ViewerAsset Asset)>
        RequestThumbnailWithRepairAsync(
            ThumbnailPipeline pipeline,
            LibraryService? library,
            long libraryId,
            ViewerAsset asset,
            string sourcePath,
            ThumbnailProfile profile,
            ThumbnailPriority priority,
            CancellationToken foregroundPromotionToken,
            CancellationToken cancellationToken)
    {
        var current = asset;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var source = CreateThumbnailSource(current, sourcePath);
                var result = await (priority == ThumbnailPriority.Background
                    && foregroundPromotionToken.CanBeCanceled
                    ? pipeline.RequestPromotableBackgroundAsync(
                        source, profile, foregroundPromotionToken, cancellationToken)
                    : pipeline.RequestAsync(source, profile, priority, cancellationToken))
                    .ConfigureAwait(false);

                if (!result.SourceUnavailable)
                    await PersistAsync(
                    library,
                    libraryId,
                    current,
                    sourcePath,
                    result.SourceMetadata,
                    preferBatch: priority == ThumbnailPriority.Background,
                    foregroundPromotionToken: foregroundPromotionToken,
                    cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                return (result, current);
            }
            catch (ImageSourceChangedException)
                when (library is not null && attempt < 2)
            {
                current = await RefreshChangedSourceAsync(
                    library,
                    libraryId,
                    current,
                    sourcePath,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        throw new ImageSourceChangedException(
            sourcePath,
            "Source identity changed repeatedly after DB catch-up and source-revision repair.");
    }

    public static async Task<(
        FullResolutionPreparedSource Prepared,
        ViewerAsset Asset)> PrepareOriginalWithRepairAsync(
            LibraryService? library,
            long libraryId,
            ViewerAsset asset,
            string sourcePath,
            CancellationToken cancellationToken)
    {
        var current = asset;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            FullResolutionPreparedSource? prepared = null;
            try
            {
                var source = new FullResolutionSource(
                    sourcePath,
                    current.FileSize,
                    current.ModifiedAtUtcTicks,
                    current.SourceIdentity);

                prepared = await FullResolutionDecoder.PrepareAsync(
                    source,
                    cancellationToken).ConfigureAwait(false);
                var info = prepared.Info;

                if (library is not null
                    && info.SourceIdentity is not null
                    && info.RawWidth is > 0
                    && info.RawHeight is > 0
                    && !string.IsNullOrWhiteSpace(info.Format))
                {
                    await PersistAsync(
                        library,
                        libraryId,
                        current,
                        sourcePath,
                        new SourceTechnicalMetadata(
                            info.Width,
                            info.Height,
                            info.RawWidth.Value,
                            info.RawHeight.Value,
                            info.HasAlpha,
                            info.Format,
                            info.SourceIdentity,
                            false,
                            0),
                        cancellationToken).ConfigureAwait(false);
                }

                return (prepared, current);
            }
            catch (Exception exception)
                when (library is not null
                      && attempt < 2
                      && exception is FullResolutionSourceChangedException
                          or ImageSourceChangedException)
            {
                prepared?.Dispose();
                current = await RefreshChangedSourceAsync(
                    library,
                    libraryId,
                    current,
                    sourcePath,
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                prepared?.Dispose();
                throw;
            }
        }

        throw new FullResolutionSourceChangedException(
            sourcePath,
            "Source identity changed repeatedly after DB catch-up and source-revision repair.");
    }

    public static ValueTask PersistAsync(
        LibraryService? library,
        long libraryId,
        ViewerAsset asset,
        string sourcePath,
        SourceTechnicalMetadata? metadata,
        CancellationToken cancellationToken,
        bool preferBatch = false) =>
        PersistAsync(library, libraryId, asset, sourcePath, metadata,
            preferBatch, default, cancellationToken);

    // The same exact witness that makes PersistAsync a no-op.
    // Never bypass an uncommitted or joined batch/foreground write.
    internal static bool CanUseResidentWithoutWrite(
        LibraryService? library, long libraryId, ViewerAsset asset, SourceTechnicalMetadata metadata)
    {
        if (library is null)
            return true;
        if (MatchesPersistedMetadata(asset, metadata))
        {
            RememberPersisted(library.DatabasePath, libraryId, asset, metadata);
            return true;
        }
        var key = PersistedMetadataKey.From(library.DatabasePath, libraryId, asset, metadata);
        lock (PersistedMetadataGate)
            return IsRememberedLocked(key);
    }

    private static bool MatchesPersistedMetadata(ViewerAsset asset, SourceTechnicalMetadata metadata)
    {
        var existing = asset.PersistedSourceMetadata;
        return existing is not null
            && existing.Width == metadata.Width
            && existing.Height == metadata.Height
            && existing.RawWidth == metadata.RawWidth
            && existing.RawHeight == metadata.RawHeight
            && existing.HasAlpha == metadata.HasAlpha
            && string.Equals(
                existing.Format,
                metadata.Format,
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                existing.SourceIdentity,
                metadata.SourceIdentity,
                StringComparison.Ordinal)
            && (metadata.VerifiedContentIdentity is null ||
                string.Equals(existing.VerifiedContentIdentity, metadata.VerifiedContentIdentity, StringComparison.Ordinal));
    }

    private static async ValueTask PersistAsync(
        LibraryService? library,
        long libraryId,
        ViewerAsset asset,
        string sourcePath,
        SourceTechnicalMetadata? metadata,
        bool preferBatch,
        CancellationToken foregroundPromotionToken,
        CancellationToken cancellationToken)
    {
        if (library is null || metadata is null)
        {
            return;
        }

        if (MatchesPersistedMetadata(asset, metadata))
        {
            RememberPersisted(
                library.DatabasePath,
                libraryId,
                asset,
                metadata);
            return;
        }

        var key = PersistedMetadataKey.From(
            library.DatabasePath,
            libraryId,
            asset,
            metadata);

        // The LRU read and in-flight election are atomic, preventing two
        // same-source requests from crossing the check/start-write gap.
        // Partition by route so foreground does not await batch coalescing.
        var technical = new AssetTechnicalMetadata(
            metadata.Width,
            metadata.Height,
            metadata.RawWidth,
            metadata.RawHeight,
            metadata.HasAlpha,
            metadata.Format,
            metadata.SourceIdentity)
        {
            VerifiedContentIdentity = metadata.VerifiedContentIdentity
        };

        while (true)
        {
            Task<bool>? joining = null;
            TaskCompletionSource<bool>? owner = null;
            (PersistedMetadataKey Key, bool PreferBatch) flightKey;
            lock (PersistedMetadataGate)
            {
                if (IsRememberedLocked(key))
                {
                    return;
                }

                // The same source request may have become visible while the
                // native thumbnail was pending. Decide at ownership election,
                // not from the original admission priority. Once a route owns
                // a write (or a waiter joins it), keep that route through
                // completion; a late promotion cannot start a second COMMIT.
                flightKey = (key, preferBatch && !foregroundPromotionToken.IsCancellationRequested);
                if (InFlightMetadataWrites.TryGetValue(flightKey, out var pending))
                {
                    joining = pending.Task;
                    Interlocked.Increment(ref _joinedMetadataRequests);
                }
                else if (InFlightMetadataWrites.Count < MaxInFlightMetadataKeys)
                {
                    owner = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    InFlightMetadataWrites.Add(flightKey, owner);
                }
            }

            if (joining is not null)
            {
                // Waiter cancellation never cancels another request's COMMIT.
                // A failed owner lets survivors make a fresh guarded attempt.
                if (await joining.WaitAsync(cancellationToken)
                    .ConfigureAwait(false))
                {
                    return;
                }

                continue;
            }

            var ownerSucceeded = false;
            try
            {
                bool persisted;
                if (flightKey.PreferBatch)
                {
                    persisted = await ViewerTechnicalMetadataBatcher.For(library)
                        .WriteAsync(
                            libraryId,
                            new TechnicalMetadataBatchItem(
                                asset.Id,
                                asset.SourceRevision,
                                asset.FileSize,
                                asset.ModifiedAtUtcTicks,
                                technical),
                            cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // Preserve immediate direct-write path and COMMIT telemetry.
                    var serviceStarted = Stopwatch.GetTimestamp();
                    var write = await library.UpdateTechnicalMetadataMeasuredAsync(
                        libraryId,
                        asset.Id,
                        asset.SourceRevision,
                        asset.FileSize,
                        asset.ModifiedAtUtcTicks,
                        technical,
                        cancellationToken).ConfigureAwait(false);
                    persisted = write.Stored;
                    if (persisted)
                    {
                        RecordDirectWrite(
                            Stopwatch.GetElapsedTime(serviceStarted).Ticks,
                            write.Timings!.Value.CommitTicks);
                    }
                }

                if (!persisted)
                {
                    throw new ImageSourceChangedException(
                        sourcePath,
                        "Library source revision advanced before technical metadata could be committed.");
                }

                Interlocked.Increment(ref _metadataPersistenceWrites);
                RememberPersisted(key);
                ownerSucceeded = true;
                return;
            }
            finally
            {
                if (owner is not null)
                {
                    lock (PersistedMetadataGate)
                    {
                        InFlightMetadataWrites.Remove(flightKey);
                    }

                    // Remove before notifying so a failure cannot trap waiters
                    // retrying the same already-completed task forever.
                    owner.TrySetResult(ownerSucceeded);
                }
            }
        }
    }

    private static async Task<ViewerAsset> RefreshChangedSourceAsync(
        LibraryService library,
        long libraryId,
        ViewerAsset stale,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        var current = await library.GetAssetAsync(
            libraryId,
            stale.RelativePath,
            cancellationToken).ConfigureAwait(false);

        if (current is not null
            && current.SourceRevision != stale.SourceRevision)
        {
            return ToViewerAsset(current);
        }

        var info = new FileInfo(sourcePath);
        info.Refresh();

        if (!info.Exists)
        {
            throw new FileNotFoundException(
                "Image source disappeared while repairing its source revision.",
                sourcePath);
        }

        await library.RefreshAssetSourceAsync(
            libraryId,
            stale.RelativePath,
            info.Length,
            info.LastWriteTimeUtc.Ticks,
            cancellationToken).ConfigureAwait(false);

        var refreshed = await library.GetAssetAsync(
            libraryId,
            stale.RelativePath,
            cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "Library source disappeared while refreshing its source revision.");

        if (refreshed.SourceRevision <= stale.SourceRevision)
        {
            throw new ImageSourceChangedException(
                sourcePath,
                "Source refresh did not advance the persisted source revision.");
        }

        return ToViewerAsset(refreshed);
    }

    private static ViewerAsset ToViewerAsset(AssetInfo asset) =>
        new(
            asset.Id,
            asset.SourceRevision,
            asset.RelativePath,
            asset.FileName,
            asset.FileSize,
            asset.ModifiedAtUtc.UtcDateTime.Ticks,
            asset.Width,
            asset.Height,
            asset.Format,
            asset.SourceIdentity,
            asset.RawWidth,
            asset.RawHeight,
            asset.HasAlpha)
        {
            VerifiedContentIdentity = asset.VerifiedContentIdentity
        };

    // Always called under PersistedMetadataGate, jointly with write election.
    private static bool IsRememberedLocked(PersistedMetadataKey key)
    {
        if (!PersistedMetadata.TryGetValue(key, out var node))
        {
            return false;
        }

        PersistedMetadataLru.Remove(node);
        PersistedMetadataLru.AddFirst(node);
        return true;
    }

    private static void RememberPersisted(
        string databasePath,
        long libraryId,
        ViewerAsset asset,
        SourceTechnicalMetadata metadata) =>
        RememberPersisted(
            PersistedMetadataKey.From(
                databasePath,
                libraryId,
                asset,
                metadata));

    private static void RememberPersisted(PersistedMetadataKey key)
    {
        lock (PersistedMetadataGate)
        {
            if (PersistedMetadata.TryGetValue(key, out var existing))
            {
                PersistedMetadataLru.Remove(existing);
                PersistedMetadataLru.AddFirst(existing);
                return;
            }

            var node = PersistedMetadataLru.AddFirst(key);
            PersistedMetadata.Add(key, node);

            while (PersistedMetadata.Count > PersistedMetadataCacheLimit)
            {
                var last = PersistedMetadataLru.Last;
                if (last is null)
                {
                    break;
                }

                PersistedMetadataLru.RemoveLast();
                PersistedMetadata.Remove(last.Value);
            }
        }
    }

    private readonly record struct PersistedMetadataKey(
        string DatabasePath,
        long LibraryId,
        long AssetId,
        long SourceRevision,
        long FileSize,
        long ModifiedAtUtcTicks,
        string SourceIdentity,
        string? VerifiedContentIdentity,
        int Width,
        int Height,
        int RawWidth,
        int RawHeight,
        bool HasAlpha,
        string Format)
    {
        public static PersistedMetadataKey From(
            string databasePath,
            long libraryId,
            ViewerAsset asset,
            SourceTechnicalMetadata metadata) =>
            new(
                databasePath,
                libraryId,
                asset.Id,
                asset.SourceRevision,
                asset.FileSize,
                asset.ModifiedAtUtcTicks,
                metadata.SourceIdentity,
                metadata.VerifiedContentIdentity,
                metadata.Width,
                metadata.Height,
                metadata.RawWidth,
                metadata.RawHeight,
                metadata.HasAlpha,
                metadata.Format.ToLowerInvariant());
    }
}
