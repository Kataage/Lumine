using Lumine.Core;
using Lumine.Core.GenerationMetadata;
using Lumine.Image;
using Lumine.Library;
using Lumine.Viewer;

namespace Lumine.App;

internal enum CoreViewerOpenStage
{
    InitializingDatabase = 0,
    RegisteringLibrary = 1,
    SynchronizingLibrary = 2,
    CreatingViewer = 3,
    Ready = 4
}

internal sealed record CoreViewerOpenProgress(
    CoreViewerOpenStage Stage,
    string Message,
    LibraryScanProgress? ScanProgress = null);

internal sealed class InlineLibraryScanProgress(
    Action<LibraryScanProgress> report)
    : IProgress<LibraryScanProgress>
{
    private readonly Action<LibraryScanProgress> _report =
        report ?? throw new ArgumentNullException(nameof(report));

    public void Report(
        LibraryScanProgress value) =>
        _report(value);
}

internal sealed class CoreViewerRuntime : IAsyncDisposable
{
    private readonly WindowsLibrarySyncSession _syncSession;
    private readonly ThumbnailPipeline _thumbnailPipeline;
    private CursorPagedViewerAssetProvider _assetProvider;
    private readonly SemaphoreSlim _queryGate = new(1, 1);
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposeStarted;
    // One worker across overlapping runtime opens/switches in this process.
    private static readonly SemaphoreSlim GenerationOwner = new(1, 1);
    private readonly GenerationIngestionLease _generationLease = new(GenerationOwner);
    private readonly object _generationGate = new();
    private readonly string _databasePath;

    // Same app-private dictionary location as Browse and saved search.
    // Constructing the store does not open files or create a directory.
    internal TagDictionaryStore CreateTagDictionary() => new(Path.Combine(
        Path.GetDirectoryName(_databasePath)!, "tag-dictionary"));
    private readonly object _similarityBackgroundGate=new();
    private SimilarityBackgroundAnalysis? _similarityBackground;
    private GenerationMetadataIngestionWorker? _generationWorker;
    private readonly LibraryRepository _generationRepository;
    private readonly GenerationMetadataCoordinator _generationCoordinator;
    private readonly GenerationReuseService _generationReuse;
    private readonly SemaphoreSlim _generationReuseGate = new(1, 1);
    private readonly CancellationTokenSource _generationReuseShutdown = new();
    private long _generationLastInput = Environment.TickCount64;
    private int _derivativeInteractions;


    private CoreViewerRuntime(
        string libraryRoot,
        string databasePath,
        LibraryInfo library,
        long assetCount,
        LibraryService libraryService,
        WindowsLibrarySyncSession syncSession,
        ThumbnailCache thumbnailCache,
        ThumbnailPipeline thumbnailPipeline,
        CursorPagedViewerAssetProvider assetProvider,
        ViewerSession viewerSession,
        ViewerDetailSession detailSession)
    {
        LibraryRoot = libraryRoot;
        _databasePath = databasePath;
        // These are lightweight owners; no DB open, parser or source I/O
        // until the background worker or an explicit reuse command starts.
        _generationRepository = new LibraryRepository(new LibraryDatabase(databasePath));
        _generationCoordinator = new GenerationMetadataCoordinator(_generationRepository);
        _generationReuse = new GenerationReuseService(_generationRepository, _generationCoordinator);
        Library = library;
        AssetCount = assetCount;
        LibraryService = libraryService;
        SyncSession = syncSession;
        ThumbnailCache = thumbnailCache;
        _syncSession = syncSession;
        _thumbnailPipeline = thumbnailPipeline;
        _assetProvider = assetProvider;
        ViewerSession = viewerSession;
        DetailSession = detailSession;
    }

    internal bool TryStartContentVerification()
    {
        if (Volatile.Read(ref _disposeStarted) != 0) return false;
        MarkGenerationForegroundActivity();
        return _syncSession.TryStartContentVerification(CanRunGenerationIngestion, BackgroundLibraryWorkSlot.Shared.TryEnter);
    }

    // Call only after a successfully opened runtime has been attached to its owner.
    // Default activation is selected by the attached MainWindow owner.
    internal bool TryStartGenerationIngestion(bool includeSearchProjection=true)
    {
        lock (_generationGate)
        {
            if (Volatile.Read(ref _disposeStarted) != 0 || _generationWorker is not null)
                return false;
            var repository = _generationRepository;
            var coordinator = _generationCoordinator;
            // #827 product integration candidate: retain #825's eight-attempt
            // cap, avoid foreign classification, only use the no-index window
            // after sustained empty wide pages, and recheck foreground before
            // persistence. In-flight synchronous I/O remains non-preemptible.
            var pump = new GenerationMetadataIngestionPump(repository, coordinator, Library.Id,
                adaptiveDiscovery: true, cooperativeCandidate: true, adaptiveScopedDiscovery: true);
            MarkGenerationForegroundActivity();
            // The owned task waits cancellably; never block attachment/UI or
            // abandon a new runtime because an old one is still tearing down.
            _generationWorker = new GenerationMetadataIngestionWorker(pump, CanRunGenerationIngestion,
                _generationLease,includeSearchProjection?repository:null,Library.Id,BackgroundLibraryWorkSlot.Shared);
            return true;
        }
    }

    internal Task<GenerationReuseActionResult> ReadGenerationReuseAsync(
        ViewerAsset asset, GenerationReuseKind kind, CancellationToken token = default) =>
        RunGenerationReuseAsync(t => _generationReuse.ReadAsync(
            GenerationReuseRequest.From(Library.Id, asset), kind, t), token);

    internal Task<GenerationReuseActionResult> ExportGenerationReuseAsync(
        ViewerAsset asset, GenerationReusePayload expected, string destination, CancellationToken token = default) =>
        RunGenerationReuseAsync(t => _generationReuse.ExportAsync(
            GenerationReuseRequest.From(Library.Id, asset), expected, destination, t), token);

    internal Task<GenerationReuseActionResult> CopyEditingImageAsync(
        ViewerAsset asset, string destination, CancellationToken token = default) =>
        RunGenerationReuseAsync(t => _generationReuse.CopyEditingImageAsync(
            GenerationReuseRequest.From(Library.Id, asset), destination, t), token);

    // Caller owns the current UI selection check and dispatcher invocation.
    // The callback returns false without performing the side effect if stale.
    internal Task<GenerationReuseActionResult> CopyGenerationReuseAsync(
        ViewerAsset asset, GenerationReusePayload expected,
        Func<GenerationReusePayload, CancellationToken, Task<bool>> copy,
        CancellationToken token = default) =>
        RunGenerationReuseAsync(t => _generationReuse.CopyAsync(
            GenerationReuseRequest.From(Library.Id, asset), expected, copy, t), token);

    private async Task<GenerationReuseActionResult> RunGenerationReuseAsync(
        Func<CancellationToken, Task<GenerationReuseActionResult>> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposeStarted) != 0)
            return new(GenerationReuseActionStatus.Unavailable);
        if (!await _generationReuseGate.WaitAsync(0, token).ConfigureAwait(false))
            return new(GenerationReuseActionStatus.Busy);
        try
        {
            if (Volatile.Read(ref _disposeStarted) != 0)
                return new(GenerationReuseActionStatus.Unavailable);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                token, _generationReuseShutdown.Token);
            MarkGenerationForegroundActivity();
            return await operation(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            MarkGenerationForegroundActivity();
            _generationReuseGate.Release();
        }
    }

    private async Task StopGenerationReuseAsync()
    {
        // No new command can enter after _disposeStarted is set. Join the
        // accepted operation before retiring the DB or releasing the worker.
        _generationReuseShutdown.Cancel();
        await _generationReuseGate.WaitAsync().ConfigureAwait(false);
        _generationReuseShutdown.Dispose();
        _generationReuseGate.Release();
    }

    internal GenerationIngestionDiagnostics? SnapshotGenerationIngestion()
    {
        lock (_generationGate)
            return _generationWorker?.Snapshot();
    }

    internal void MarkGenerationForegroundActivity() =>
        Interlocked.Exchange(ref _generationLastInput, Environment.TickCount64);

    private bool CanRunGenerationIngestion()
    {
        if (Volatile.Read(ref _disposeStarted) != 0 || Volatile.Read(ref _derivativeInteractions) != 0
            || _queryGate.CurrentCount == 0 ||
            _generationReuseGate.CurrentCount == 0 ||
            Environment.TickCount64 - Interlocked.Read(ref _generationLastInput) < 750)
            return false;
        var queue = _thumbnailPipeline.QueueSnapshot;
        return queue.InteractiveQueued == 0 && queue.ForegroundQueued == 0 &&
            queue.BackgroundQueued == 0 && queue.ActiveWorkers == 0;
    }

    internal SimilarityBackgroundSnapshot SnapshotSimilarityBackground()
    {
        lock(_similarityBackgroundGate)return _similarityBackground?.Snapshot()??new(SimilarityBackgroundStatus.Idle);
    }

    internal bool TryStartSimilarityBackground(SimilarityReviewSource source,long version)
    {
        lock(_similarityBackgroundGate)
        {
            if(Volatile.Read(ref _disposeStarted)!=0||source.LibraryId!=Library.Id||_syncSession.CatalogChangeVersion!=version)
                return false;
            if(_similarityBackground is null)
            {
                var service=new SimilarityAnalysisCoordinator(CreateSavedSearchRepository());
                _similarityBackground=new(CanRunGenerationIngestion,()=>_syncSession.CatalogChangeVersion,
                    (plan,cursor,ct)=>service.AnalyzePendingBatchAsync(plan.Source,cursor,limit:1,token:ct),
                    BackgroundLibraryWorkSlot.Shared);
            }
            return _similarityBackground.TryStart(new(source,version));
        }
    }

    internal bool TryPauseSimilarityBackground()
    {
        lock(_similarityBackgroundGate)return _similarityBackground?.TryPause()==true;
    }

    internal bool TryResumeSimilarityBackground()
    {
        lock(_similarityBackgroundGate)
            return Volatile.Read(ref _disposeStarted)==0&&_similarityBackground?.TryResume()==true;
    }

    private async Task StopSimilarityBackgroundAsync()
    {
        SimilarityBackgroundAnalysis? work;
        lock(_similarityBackgroundGate){work=_similarityBackground;_similarityBackground=null;}
        if(work is not null)await work.DisposeAsync().ConfigureAwait(false);
    }

    private async Task StopGenerationIngestionAsync()
    {
        GenerationMetadataIngestionWorker? worker;
        lock (_generationGate)
        {
            worker = _generationWorker;
            _generationWorker = null;
        }
        if (worker is not null)
            await worker.DisposeAsync().ConfigureAwait(false);
    }

    public string LibraryRoot { get; }

    public LibraryInfo Library { get; }

    public long AssetCount { get; private set; }

    public LibraryService LibraryService { get; }

    // The manager owns its independently leased connections and is joined
    // by MainWindow before this runtime is retired.
    internal LibraryRepository CreateSavedSearchRepository() => new(new LibraryDatabase(_databasePath));

    public WindowsLibrarySyncSession SyncSession { get; }

    public ThumbnailCache ThumbnailCache { get; }

    // Product-smoke-only shutdown boundary callback. The actual sync
    // session reports its native watcher, processor and checkpoint phases.
    internal Action<string>? ShutdownProgress
    {
        set => _syncSession.ShutdownProgress = value;
    }

    internal ThumbnailDiagnosticsSnapshot ThumbnailPipelineDiagnostics =>
        _thumbnailPipeline.Diagnostics;

    internal ThumbnailPipelineQueueSnapshot ThumbnailPipelineQueueSnapshot =>
        _thumbnailPipeline.QueueSnapshot;

    internal int ReservedInteractiveThumbnailWorkers =>
        _thumbnailPipeline.ReservedInteractiveWorkers;

    internal IReadOnlyList<ThumbnailActiveWorkSnapshot> SnapshotActiveThumbnailWork() =>
        _thumbnailPipeline.SnapshotActiveWork();

    internal ThumbnailStorageMode ThumbnailStorageMode =>
        _thumbnailPipeline.StorageMode;

    internal ThumbnailMemoryCacheStats ThumbnailMemoryCacheStats =>
        _thumbnailPipeline.MemoryCacheStats;

    internal ThumbnailCacheMaintenanceDiagnosticsSnapshot
        ThumbnailCacheMaintenanceDiagnostics =>
        _thumbnailPipeline.MaintenanceDiagnostics;

    public ViewerSession ViewerSession { get; private set; }

    public ViewerDetailSession DetailSession { get; private set; }

    public AssetQuery? CurrentQuery { get; private set; }

    public static async Task<CoreViewerRuntime> OpenAsync(
        string libraryRoot,
        AppDataPaths dataPaths,
        CoreResourcePolicy resourcePolicy,
        IProgress<CoreViewerOpenProgress>? progress = null,
        ThumbnailStorageMode thumbnailStorageMode =
            ThumbnailStorageMode.MemoryOnly,
        AssetQuery? initialQuery = null,
        LibraryFileTypePolicy? fileTypePolicy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        ArgumentNullException.ThrowIfNull(dataPaths);
        ArgumentNullException.ThrowIfNull(resourcePolicy);
        cancellationToken.ThrowIfCancellationRequested();

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Lumine v2 Core Viewer is currently Windows-only.");
        }

        var normalizedRoot =
            Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(libraryRoot));

        if (!Directory.Exists(normalizedRoot))
        {
            throw new DirectoryNotFoundException(
                $"Library root does not exist: {normalizedRoot}");
        }

        GuardAgainstAppDataRecursion(
            normalizedRoot,
            dataPaths.RootPath);

        progress?.Report(
            new CoreViewerOpenProgress(
                CoreViewerOpenStage.InitializingDatabase,
                "Initializing Lumine v2 library database…"));

        var libraryService =
            new LibraryService(
                dataPaths.DatabasePath,
                fileTypePolicy);
        await libraryService.InitializeAsync(
            cancellationToken).ConfigureAwait(false);

        progress?.Report(
            new CoreViewerOpenProgress(
                CoreViewerOpenStage.RegisteringLibrary,
                "Registering library…"));

        var name = new DirectoryInfo(normalizedRoot).Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = normalizedRoot;
        }

        var library = await libraryService.RegisterLibraryAsync(
            name,
            normalizedRoot,
            cancellationToken).ConfigureAwait(false);

        progress?.Report(
            new CoreViewerOpenProgress(
                CoreViewerOpenStage.SynchronizingLibrary,
                library.ScanState == LibraryScanState.Unknown
                    ? "Indexing library for first use…"
                    : "Synchronizing library changes…"));

        var fullScanProgress =
            progress is null
                ? null
                : new InlineLibraryScanProgress(
                    scan =>
                        progress.Report(
                            new CoreViewerOpenProgress(
                                CoreViewerOpenStage.SynchronizingLibrary,
                                "Synchronizing library…",
                                scan)));

        WindowsLibrarySyncSession? syncSession = null;
        ThumbnailPipeline? pipeline = null;
        CursorPagedViewerAssetProvider? assetProvider = null;
        IViewerPageSource? candidateSource = null;
        ViewerSession? viewerSession = null;
        ViewerDetailSession? detailSession = null;

        try
        {
            // The same progress channel used by the UI can now show
            // where native filesystem bootstrap is waiting. Report only
            // fixed phase descriptions; never persist source paths.
            Action<string>? reportSyncStage =
                progress is null
                    ? null
                    : stage => progress.Report(
                        new CoreViewerOpenProgress(
                            CoreViewerOpenStage.SynchronizingLibrary,
                            stage));
            syncSession =
                await libraryService.StartWindowsSyncAsync(
                    library.Id,
                    cancellationToken: cancellationToken,
                    progress: fullScanProgress,
                    reportBootstrapStage: reportSyncStage).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            var assetCount =
                initialQuery is null
                    ? await libraryService.CountAssetsAsync(
                        library.Id,
                        cancellationToken).ConfigureAwait(false)
                    : await libraryService.CountAssetsAsync(
                        library.Id,
                        initialQuery,
                        cancellationToken).ConfigureAwait(false);

            progress?.Report(
                new CoreViewerOpenProgress(
                    CoreViewerOpenStage.CreatingViewer,
                    $"Creating viewer for {assetCount:N0} assets…"));

            // Pin the native library BEFORE creating any Viewer workers.
            // A physical WER dump proved a first-viewport callback jumped
            // into libvips after Windows had unloaded its code image (#367).
            // Configuration is process-global and repeated calls are safe
            // only with the same bounded policy.
            VipsRuntimePolicy.EnsureConfigured(resourcePolicy);
            if (!VipsRuntimePolicy.IsProcessLifetimePinned)
            {
                throw new InvalidOperationException(
                    "Windows libvips process-lifetime module pin was not established.");
            }

            Program.Host?.Log.Write(
                "image",
                "libvips permanent Win32 module PIN verified before Viewer creation.");

            var thumbnailCache = new ThumbnailCache(
                dataPaths.ThumbnailCachePath,
                resourcePolicy);

            pipeline = new ThumbnailPipeline(
                thumbnailCache,
                ThumbnailPipelineOptions.FromResourcePolicy(
                    resourcePolicy,
                    thumbnailStorageMode,
                    () => syncSession.ContentObservationEpoch,
                    () => syncSession.CanReuseSessionObservation));

            var viewerOptions =
                ViewerOptions.FromResourcePolicy(
                    resourcePolicy);
            candidateSource =
                initialQuery is null
                    ? new LibraryViewerPageSource(
                        libraryService,
                        library.Id,
                        assetCount)
                    : new LibraryViewerQueryPageSource(
                        libraryService,
                        library.Id,
                        initialQuery,
                        assetCount);
            assetProvider =
                new CursorPagedViewerAssetProvider(
                    candidateSource,
                    viewerOptions,
                    ownsSource: true);

            var thumbnailProvider =
                new ImageViewerThumbnailProvider(
                    pipeline,
                    normalizedRoot,
                    libraryService,
                    library.Id,
                    syncSession);
            var detailProvider =
                new ImageViewerDetailProvider(
                    pipeline,
                    normalizedRoot,
                    libraryService,
                    library.Id);

            viewerSession = new ViewerSession(
                assetProvider,
                thumbnailProvider,
                viewerOptions);
            detailSession = new ViewerDetailSession(
                assetProvider,
                detailProvider,
                ViewerDetailOptions.FromResourcePolicy(
                    resourcePolicy));

            progress?.Report(
                new CoreViewerOpenProgress(
                    CoreViewerOpenStage.Ready,
                    $"{assetCount:N0} assets ready"));

            var runtime =
                new CoreViewerRuntime(
                    normalizedRoot,
                    dataPaths.DatabasePath,
                    library,
                    assetCount,
                    libraryService,
                    syncSession,
                    thumbnailCache,
                    pipeline,
                    assetProvider,
                    viewerSession,
                    detailSession);
            runtime.CurrentQuery = initialQuery;
            return runtime;
        }
        catch
        {
            if (detailSession is not null)
            {
                await detailSession.DisposeAsync()
                    .ConfigureAwait(false);
            }

            if (viewerSession is not null)
            {
                await viewerSession.DisposeAsync()
                    .ConfigureAwait(false);
            }

            if (assetProvider is not null) assetProvider.Dispose();
            else if (candidateSource is IDisposable unownedSource) unownedSource.Dispose();

            if (pipeline is not null)
            {
                await pipeline.DisposeAsync()
                    .ConfigureAwait(false);
            }

            if (syncSession is not null)
            {
                await syncSession.DisposeAsync()
                    .ConfigureAwait(false);
            }

            await ViewerTechnicalMetadataBatcher.RetireForAsync(libraryService)
                .ConfigureAwait(false);
            LibraryDatabase.ClearPools();
            throw;
        }
    }

    public async Task<AssetExifMetadata> GetExifMetadataAsync(
        ViewerAsset asset,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        MarkGenerationForegroundActivity();

        var current =
            await LibraryService.GetAssetAsync(
                Library.Id,
                asset.RelativePath,
                cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "Selected asset no longer exists in the active library.");

        if (current.Id != asset.Id)
        {
            throw new InvalidOperationException(
                "Selected asset identity no longer matches the active library.");
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var persisted =
                await LibraryService.GetExifMetadataAsync(
                    Library.Id,
                    current.Id,
                    current.SourceRevision,
                    cancellationToken).ConfigureAwait(false);
            if (persisted is not null)
            {
                return persisted;
            }

            var sourcePath =
                ResolveLibrarySourcePath(
                    current.RelativePath);
            try
            {
                var exif =
                    await ImageExifMetadataProbe.ProbeAsync(
                        sourcePath,
                        current.FileSize,
                        current.ModifiedAtUtc.UtcDateTime.Ticks,
                        cancellationToken).ConfigureAwait(false);

                var saved =
                    await LibraryService.UpsertExifMetadataAsync(
                        Library.Id,
                        current.Id,
                        current.SourceRevision,
                        current.FileSize,
                        current.ModifiedAtUtc.UtcDateTime.Ticks,
                        new AssetExifMetadataUpdate(
                            exif.CameraModel,
                            exif.LensModel,
                            exif.FocalLength,
                            exif.Aperture,
                            exif.ShutterSpeed,
                            exif.Iso,
                            exif.CapturedAt,
                            exif.GpsLatitude,
                            exif.GpsLongitude),
                        cancellationToken).ConfigureAwait(false);
                if (saved)
                {
                    return new AssetExifMetadata(
                        current.Id,
                        current.SourceRevision,
                        exif.CameraModel,
                        exif.LensModel,
                        exif.FocalLength,
                        exif.Aperture,
                        exif.ShutterSpeed,
                        exif.Iso,
                        exif.CapturedAt,
                        exif.GpsLatitude,
                        exif.GpsLongitude);
                }
            }
            catch (ImageSourceChangedException)
                when (attempt == 0)
            {
                var info =
                    new FileInfo(
                        ResolveLibrarySourcePath(
                            current.RelativePath));
                info.Refresh();
                if (!info.Exists)
                {
                    throw;
                }

                await LibraryService.RefreshAssetSourceAsync(
                    Library.Id,
                    current.RelativePath,
                    info.Length,
                    info.LastWriteTimeUtc.Ticks,
                    cancellationToken).ConfigureAwait(false);
            }

            current =
                await LibraryService.GetAssetAsync(
                    Library.Id,
                    asset.RelativePath,
                    cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    "Selected asset disappeared while EXIF metadata was being refreshed.");

            if (current.Id != asset.Id)
            {
                throw new InvalidOperationException(
                    "Selected asset identity changed while EXIF metadata was being refreshed.");
            }
        }

        throw new ImageSourceChangedException(
            ResolveLibrarySourcePath(asset.RelativePath),
            "Source changed repeatedly before EXIF metadata could be persisted.");
    }

    // User-owned image processing is foreground work. During the modal,
    // existing background workers yield at their normal bounded slice
    // boundary; the viewer never waits on their work slot.
    internal IDisposable BeginDerivativeInteraction()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);
        Interlocked.Increment(ref _derivativeInteractions);
        MarkGenerationForegroundActivity();
        return new DerivativeInteractionLease(this);
    }

    private sealed class DerivativeInteractionLease(CoreViewerRuntime owner) : IDisposable
    {
        private CoreViewerRuntime? _owner = owner;
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _owner, null);
            if (current is null) return;
            current.MarkGenerationForegroundActivity();
            Interlocked.Decrement(ref current._derivativeInteractions);
        }
    }

    internal async Task<FullResolutionSource?> GetDerivativeSourceAsync(
        ViewerAsset asset, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposeStarted) != 0) return null;
        MarkGenerationForegroundActivity();
        var library = await LibraryService.GetLibraryAsync(Library.Id, cancellationToken).ConfigureAwait(false);
        var current = await LibraryService.GetAssetAsync(Library.Id, asset.RelativePath, cancellationToken).ConfigureAwait(false);
        if (Volatile.Read(ref _disposeStarted) != 0 || library is null ||
            !string.Equals(library.RootPath, Library.RootPath, StringComparison.OrdinalIgnoreCase) ||
            current is null || current.Id != asset.Id || current.SourceRevision != asset.SourceRevision ||
            current.FileSize != asset.FileSize || current.ModifiedAtUtc.UtcDateTime.Ticks != asset.ModifiedAtUtcTicks)
            return null;
        return new FullResolutionSource(ResolveLibrarySourcePath(current.RelativePath), current.FileSize,
            current.ModifiedAtUtc.UtcDateTime.Ticks,
            FileSourceIdentityProbe.IsValid(current.SourceIdentity) ? current.SourceIdentity : null);
    }

    private string ResolveLibrarySourcePath(
        string relativePath)
    {
        var relative =
            relativePath.Replace(
                '/',
                Path.DirectorySeparatorChar);
        var sourcePath =
            Path.GetFullPath(
                Path.Combine(
                    LibraryRoot,
                    relative));
        var rootPrefix =
            LibraryRoot.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        if (!sourcePath.StartsWith(
                rootPrefix,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Asset escaped registered library root: {relativePath}");
        }

        return sourcePath;
    }

    public async Task ApplyQueryAsync(
        AssetQuery? query,
        CancellationToken cancellationToken = default)
    {
        _ = await ApplyQueryWithSelectionAsync(query, Array.Empty<long>(), cancellationToken)
            .ConfigureAwait(false);
    }

    // Count and selection rank are cancellable preparation. Once the new
    // sessions are published, finish disposing the previous ones regardless
    // of cancellation; the UI owner must finish rebinding before its next query.
    internal async Task<IReadOnlyDictionary<long, long>> ApplyQueryWithSelectionAsync(
        AssetQuery? query,
        IReadOnlyList<long> selectedIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        MarkGenerationForegroundActivity();

        await _queryGate.WaitAsync(cancellationToken)
            .ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(
                Volatile.Read(ref _disposeStarted) != 0,
                this);

            var nextCount =
                query is null
                    ? await LibraryService.CountAssetsAsync(
                        Library.Id,
                        cancellationToken).ConfigureAwait(false)
                    : await LibraryService.CountAssetsAsync(
                        Library.Id,
                        query,
                        cancellationToken).ConfigureAwait(false);

            IReadOnlyDictionary<long, long> indices = selectedIds.Count == 0
                ? new Dictionary<long, long>()
                : await LibraryService.GetAssetIndicesAsync(Library.Id,
                    query ?? new AssetQuery(), selectedIds, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            // Keep the already-resolved Viewer options. Query changes must
            // replace only paging/session state, never product resource policy.
            var viewerOptions = ViewerSession.Options;

            IViewerPageSource pageSource =
                query is null
                    ? new LibraryViewerPageSource(
                        LibraryService,
                        Library.Id,
                        nextCount)
                    : new LibraryViewerQueryPageSource(
                        LibraryService,
                        Library.Id,
                        query,
                        nextCount);

            var nextProvider =
                new CursorPagedViewerAssetProvider(
                    pageSource,
                    viewerOptions,
                    ownsSource: true);
            var thumbnailProvider =
                new ImageViewerThumbnailProvider(
                    _thumbnailPipeline,
                    LibraryRoot,
                    LibraryService,
                    Library.Id,
                    _syncSession);
            var detailProvider =
                new ImageViewerDetailProvider(
                    _thumbnailPipeline,
                    LibraryRoot,
                    LibraryService,
                    Library.Id);
            var nextViewer =
                new ViewerSession(
                    nextProvider,
                    thumbnailProvider,
                    viewerOptions);
            var nextDetail =
                new ViewerDetailSession(
                    nextProvider,
                    detailProvider,
                    DetailSession.Options);

            var previousProvider = _assetProvider;
            var previousViewer = ViewerSession;
            var previousDetail = DetailSession;

            _assetProvider = nextProvider;
            ViewerSession = nextViewer;
            DetailSession = nextDetail;
            AssetCount = nextCount;
            CurrentQuery = query;

            await RetirePagingStateAsync(previousDetail, previousViewer, previousProvider)
                .ConfigureAwait(false);
            return indices;
        }
        finally
        {
            _queryGate.Release();
        }
    }

    private static async Task RetirePagingStateAsync(
        ViewerDetailSession detail, ViewerSession viewer, CursorPagedViewerAssetProvider provider)
    {
        Exception? failure = null;
        try { await detail.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) { failure = exception; }
        try { await viewer.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception)
        {
            failure = failure is null ? exception : new AggregateException(failure, exception);
        }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        // Release the shared provider only after both session drains succeeded.
        provider.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(
                ref _disposeStarted,
                1,
                0) != 0)
        {
            await _disposeCompletion.Task
                .ConfigureAwait(false);
            return;
        }

        await _queryGate.WaitAsync()
            .ConfigureAwait(false);

        Exception? failure = null;

        try
        {
            // Cancel and join explicit reuse before retiring shared storage.
            try
            {
                await StopGenerationReuseAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            // Cancel idle waits and join before disposing the source generation signal or storage.
            try
            {
                await StopSimilarityBackgroundAsync().ConfigureAwait(false);
            }
            catch(Exception exception)
            {
                failure??=exception;
            }

            // Join generation writer before disposing the sync session, checkpoint
            // or clearing shared SQLite pools.
            try
            {
                await StopGenerationIngestionAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }

            try
            {
                await _syncSession.DisposeAsync()
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }

            try
            {
                await RetirePagingStateAsync(DetailSession, ViewerSession, _assetProvider)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }

            try
            {
                await _thumbnailPipeline.DisposeAsync()
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }

            // Cancelled thumbnail waiters can finish before the shared
            // metadata writer's COMMIT; join after producers have retired
            // and before the catalog checkpoint/pool cleanup.
            try
            {
                await ViewerTechnicalMetadataBatcher.RetireForAsync(LibraryService)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }

            try
            {
                await LibraryService.CheckpointAsync()
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
            finally
            {
                LibraryDatabase.ClearPools();
            }

            // The old generation owner is fully drained, including the
            // checkpoint and shared pool cleanup, before another can ingest.
            _generationLease.Release();
            if (failure is not null)
            {
                throw failure;
            }

            _disposeCompletion.TrySetResult();
        }
        catch (Exception exception)
        {
            _disposeCompletion.TrySetException(exception);
            throw;
        }
        finally
        {
            // Idempotent on exceptional teardown, after the worker join.
            _generationLease.Release();
            _queryGate.Release();
        }
    }

    private static void GuardAgainstAppDataRecursion(
        string libraryRoot,
        string appDataRoot)
    {
        var normalizedAppData =
            Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(appDataRoot));

        var rootWithSeparator =
            libraryRoot + Path.DirectorySeparatorChar;

        if (string.Equals(
                libraryRoot,
                normalizedAppData,
                StringComparison.OrdinalIgnoreCase)
            || normalizedAppData.StartsWith(
                rootWithSeparator,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The selected library contains Lumine's own v2 data/cache directory. Select a narrower image library folder so generated thumbnails cannot index themselves.");
        }
    }
}
