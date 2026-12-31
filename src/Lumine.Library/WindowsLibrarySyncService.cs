namespace Lumine.Library;

public enum LibrarySyncBootstrapMode
{
    Reconcile = 1,
    UsnDelta = 2,
    ReconcileFallback = 3
}

public sealed class WindowsLibrarySyncSession : IAsyncDisposable
{
    private readonly long _libraryId;
    private readonly LibraryRepository _repository;
    private readonly LibraryChangeProcessor _processor;
    private readonly WindowsDirectoryChangeWatcher _watcher;
    private readonly string _rootPath;
    private readonly Task _watcherMonitor;
    private readonly TaskCompletionSource _disposeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposeStarted;
    private readonly object _verificationGate=new();
    private DeferredContentVerifier? _contentVerifier;
    private readonly bool _initialContentVerificationPending;

    internal WindowsLibrarySyncSession(
        long libraryId,
        LibraryRepository repository,
        LibraryChangeProcessor processor,
        WindowsDirectoryChangeWatcher watcher,
        string rootPath,
        LibrarySyncBootstrapMode bootstrapMode,
        UsnCatchUpResult? catchUp,
        bool contentVerificationPending = false)
    {
        _libraryId = libraryId;
        _repository = repository;
        _processor = processor;
        _watcher = watcher;
        _rootPath = rootPath;
        BootstrapMode = bootstrapMode;
        CatchUp = catchUp;
        _initialContentVerificationPending = contentVerificationPending;
        _watcherMonitor = MonitorWatcherAsync();
    }

    public LibrarySyncBootstrapMode BootstrapMode { get; }

    public UsnCatchUpResult? CatchUp { get; }

    public LibrarySyncDiagnostics Diagnostics => _processor.Diagnostics;

    public Task Completion => _watcherMonitor;

    public ContentVerificationSnapshot ContentVerification
    {
        get
        {
            lock (_verificationGate)
                return _contentVerifier?.Snapshot ?? new(_initialContentVerificationPending
                    ? ContentVerificationState.Waiting : ContentVerificationState.Idle);
        }
    }

    // The attached app supplies its existing foreground activity and shared
    // background slot. The sync session owns cancellation and retirement.
    public bool TryStartContentVerification(Func<bool> foregroundQuiet, Func<IDisposable?> tryEnter)
    {
        ArgumentNullException.ThrowIfNull(foregroundQuiet);
        ArgumentNullException.ThrowIfNull(tryEnter);
        lock (_verificationGate)
        {
            if (Volatile.Read(ref _disposeStarted)!=0 || _contentVerifier is not null) return false;
            _contentVerifier=new DeferredContentVerifier(_libraryId,_rootPath,_repository,_processor,foregroundQuiet,tryEnter);
            return true;
        }
    }

    // Changes are a scope-wide invalidation hint, not a path list or a
    // transaction fence. Existing source-stamp guards still protect writes.
    public long CatalogChangeVersion => _processor.CatalogChangeVersion;

    public long ContentObservationEpoch => _processor.ContentObservationEpoch;

    public bool CanReuseSessionObservation => _processor.CanReuseSessionObservation;

    public Task<long> WaitForContentObservationChangeAsync(long observedEpoch, CancellationToken token) =>
        _processor.WaitForContentObservationChangeAsync(observedEpoch, token);

    public Task<long> WaitForCatalogChangeAsync(long observedVersion, CancellationToken token) =>
        _processor.WaitForCatalogChangeAsync(observedVersion, token);

    // Optional observability for the actual NativeAOT product lifecycle.
    // Normal production callers leave it null; no extra background work.
    public Action<string>? ShutdownProgress { get; set; }

    public Task<LibraryReconcileResult> ReconcileNowAsync(
        IProgress<LibraryScanProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        _processor.ReconcileNowAsync(
            cancellationToken: cancellationToken,
            progress: progress);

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

        try
        {
            // Capture a conservative journal boundary while the watcher is still
            // active. Events after this USN may also be applied before shutdown;
            // replaying them next start is idempotent and safer than skipping a gap.
            ShutdownProgress?.Invoke("Querying final USN checkpoint");
            var checkpoint = WindowsUsnJournal.Query(_rootPath);
            ShutdownProgress?.Invoke("Final USN checkpoint query completed");
            Exception? shutdownFailure = null;
            DeferredContentVerifier? verifier;
            lock (_verificationGate) { verifier=_contentVerifier; _contentVerifier=null; }
            try
            {
                if (verifier is not null)
                {
                    ShutdownProgress?.Invoke("Stopping deferred content verification");
                    await verifier.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception) { shutdownFailure=exception; }

            try
            {
                ShutdownProgress?.Invoke("Stopping native directory watcher");
                await _watcher.DisposeAsync().ConfigureAwait(false);
                ShutdownProgress?.Invoke("Native directory watcher stopped");
            }
            catch (Exception exception)
            {
                shutdownFailure ??= exception;
            }

            try
            {
                ShutdownProgress?.Invoke("Stopping filesystem change processor");
                await _processor.DisposeAsync().ConfigureAwait(false);
                ShutdownProgress?.Invoke("Filesystem change processor stopped");
            }
            catch (Exception exception)
            {
                shutdownFailure ??= exception;
            }

            try
            {
                ShutdownProgress?.Invoke("Joining filesystem monitor");
                await _watcherMonitor.ConfigureAwait(false);
                ShutdownProgress?.Invoke("Filesystem monitor joined");
            }
            catch (Exception exception)
            {
                // A monitor failure is itself a shutdown failure. Continue
                // through checkpoint persistence before surfacing it so the
                // next startup cannot mistake this session for clean.
                shutdownFailure ??= exception;
            }

            ShutdownProgress?.Invoke("Persisting final sync state");
            var state = await _repository.GetOrCreateSyncStateAsync(
                _libraryId).ConfigureAwait(false);

            await _repository.UpdateUsnCheckpointAsync(
                _libraryId,
                checkpoint.Available ? checkpoint.JournalId : null,
                checkpoint.Available ? checkpoint.NextUsn : null,
                state.ReconcileRequired || shutdownFailure is not null,
                DateTimeOffset.UtcNow,
                shutdownFailure is not null
                    ? $"Filesystem synchronization shutdown failed: {shutdownFailure.GetType().Name}."
                    : checkpoint.Available
                        ? state.LastError
                        : checkpoint.UnavailableReason).ConfigureAwait(false);

            if (shutdownFailure is not null)
            {
                throw shutdownFailure;
            }

            ShutdownProgress?.Invoke("Filesystem sync session closed");
            _disposeCompletion.TrySetResult();
        }
        catch (Exception exception)
        {
            _disposeCompletion.TrySetException(exception);
            throw;
        }
    }

    private async Task MonitorWatcherAsync()
    {
        try
        {
            var completed = await Task.WhenAny(
                _watcher.Completion,
                _processor.Completion).ConfigureAwait(false);

            await completed.ConfigureAwait(false);

            if (Volatile.Read(ref _disposeStarted) == 0)
            {
                throw new InvalidOperationException(
                    "Filesystem synchronization worker stopped unexpectedly.");
            }
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposeStarted) != 0)
        {
        }
        catch (Exception exception)
        {
            // Stop admitting ephemeral proof before awaiting durable recovery state.
            _processor.MarkContentObservationFailed();
            await _repository.MarkReconcileRequiredAsync(
                _libraryId,
                $"Filesystem synchronization failed: {exception.GetType().Name}: {exception.Message}")
                .ConfigureAwait(false);
            throw;
        }
    }
}

public sealed class WindowsLibrarySyncService
{
    private readonly LibraryRepository _repository;
    private readonly LibraryReconciler _reconciler;
    private readonly LibraryFileTypePolicy _fileTypes;

    public WindowsLibrarySyncService(
        LibraryDatabase database,
        LibraryFileTypePolicy? fileTypes = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        _fileTypes = fileTypes ?? new LibraryFileTypePolicy();
        _repository = new LibraryRepository(database);
        _reconciler = new LibraryReconciler(
            _repository,
            _fileTypes);
    }

    public async Task<WindowsLibrarySyncSession> StartAsync(
        long libraryId,
        IProgress<LibraryScanProgress>? progress = null,
        Action<string>? reportBootstrapStage = null,
        CancellationToken cancellationToken = default)
    {
        reportBootstrapStage?.Invoke("Checking Windows platform");
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Incremental Windows filesystem synchronization is Windows-only.");
        }

        reportBootstrapStage?.Invoke("Loading library registration");
        var library = await _repository.GetLibraryAsync(
            libraryId,
            cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Library {libraryId} does not exist.");

        reportBootstrapStage?.Invoke("Checking filesystem identity");
        WindowsFilesystemSemantics.RequireCaseInsensitiveDirectory(library.RootPath);

        reportBootstrapStage?.Invoke("Loading sync checkpoint");
        var state = await _repository.GetOrCreateSyncStateAsync(
            libraryId,
            cancellationToken).ConfigureAwait(false);

        var processor = new LibraryChangeProcessor(
            libraryId,
            library,
            _repository,
            _reconciler,
            _fileTypes);
        var watcher = new WindowsDirectoryChangeWatcher(library.RootPath);
        var router = new BootstrapChangeRouter();

        try
        {
            // Start watching first. Bootstrap work can take hundreds of
            // milliseconds; changes that occur during it are buffered and
            // replayed after the baseline is established.
            reportBootstrapStage?.Invoke("Arming native directory watcher");
            await watcher.StartAsync(
                router.Publish,
                cancellationToken).ConfigureAwait(false);

            reportBootstrapStage?.Invoke("Querying NTFS change journal");
            var journalAtStart = WindowsUsnJournal.Query(library.RootPath);
            UsnCatchUpResult? catchUp = null;
            LibrarySyncBootstrapMode bootstrapMode;

            var canUseCheckpoint =
                !state.ReconcileRequired
                && journalAtStart.Available
                && state.UsnJournalId is not null
                && state.NextUsn is not null;

            if (canUseCheckpoint)
            {
                reportBootstrapStage?.Invoke("Replaying NTFS journal changes");
                catchUp = WindowsUsnJournal.ReadChanges(
                    library.RootPath,
                    state.UsnJournalId!,
                    state.NextUsn!.Value,
                    journalAtStart.NextUsn,
                    _fileTypes,
                    cancellationToken);

                if (catchUp.RequiresReconcile)
                {
                    await RequireCompleteReconcileAsync(
                        libraryId,
                        progress,
                        cancellationToken).ConfigureAwait(false);
                    bootstrapMode = LibrarySyncBootstrapMode.ReconcileFallback;
                }
                else
                {
                    await processor.ApplyBootstrapChangesAsync(
                        catchUp.Changes,
                        cancellationToken).ConfigureAwait(false);
                    bootstrapMode = LibrarySyncBootstrapMode.UsnDelta;
                }
            }
            else
            {
                reportBootstrapStage?.Invoke("Reconciling library contents");
                await RequireCompleteReconcileAsync(
                    libraryId,
                    progress,
                    cancellationToken).ConfigureAwait(false);

                bootstrapMode = journalAtStart.Available
                    ? LibrarySyncBootstrapMode.Reconcile
                    : LibrarySyncBootstrapMode.ReconcileFallback;
            }

            reportBootstrapStage?.Invoke("Persisting sync checkpoint");
            await _repository.UpdateUsnCheckpointAsync(
                libraryId,
                journalAtStart.Available ? journalAtStart.JournalId : null,
                journalAtStart.Available ? journalAtStart.NextUsn : null,
                false,
                null,
                journalAtStart.Available
                    ? null
                    : journalAtStart.UnavailableReason,
                cancellationToken).ConfigureAwait(false);

            // Preserve watcher ordering: buffered events are queued before the
            // router begins forwarding newly arriving events directly.
            reportBootstrapStage?.Invoke("Starting buffered filesystem events");
            _ = router.Activate(processor);

            var contentVerificationPending = await _repository.ReadContentVerificationGenerationAsync(
                libraryId, cancellationToken).ConfigureAwait(false) is not null;
            reportBootstrapStage?.Invoke(contentVerificationPending
                ? "Library sync ready; deferred content verification pending" : "Library sync ready");
            return new WindowsLibrarySyncSession(
                libraryId,
                _repository,
                processor,
                watcher,
                library.RootPath,
                bootstrapMode,
                catchUp,
                contentVerificationPending);
        }
        catch
        {
            await watcher.DisposeAsync().ConfigureAwait(false);
            await processor.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task RequireCompleteReconcileAsync(
        long libraryId,
        IProgress<LibraryScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        var reconcile = await _reconciler.ReconcileWithDeferredContentAsync(
            libraryId,
            progress,
            cancellationToken:
                cancellationToken).ConfigureAwait(false);

        if (!reconcile.Completed)
        {
            throw new InvalidOperationException(
                "Library reconciliation was incomplete; incremental watcher was not started.");
        }
    }
}
