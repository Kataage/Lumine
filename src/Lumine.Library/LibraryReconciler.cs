using Lumine.Core;

namespace Lumine.Library;

public sealed class LibraryReconciler
{
    private const int MaxFailureSamples = 32;

    private readonly LibraryRepository _repository;
    private readonly LibraryFileTypePolicy _fileTypes;

    public LibraryReconciler(
        LibraryRepository repository,
        LibraryFileTypePolicy? fileTypes = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _fileTypes = fileTypes ?? new LibraryFileTypePolicy();
    }

    public Task<LibraryReconcileResult> ReconcileAsync(
        long libraryId,
        IProgress<LibraryScanProgress>? progress = null,
        int batchSize = 2048,
        CancellationToken cancellationToken = default)
    {
        return RunReconcileAsync(libraryId, progress, batchSize, false, cancellationToken);
    }

    internal Task<LibraryReconcileResult> ReconcileWithDeferredContentAsync(
        long libraryId, IProgress<LibraryScanProgress>? progress = null,
        int batchSize = 2048, CancellationToken cancellationToken = default) =>
        RunReconcileAsync(libraryId, progress, batchSize, true, cancellationToken);

    private Task<LibraryReconcileResult> RunReconcileAsync(
        long libraryId, IProgress<LibraryScanProgress>? progress, int batchSize,
        bool deferContent, CancellationToken cancellationToken)
    {
        if (batchSize is < 1 or > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize));
        }

        return LibraryBackgroundExecution.RunAsync(
            token => ReconcileCoreAsync(
                libraryId,
                progress,
                batchSize,
                deferContent,
                token),
            cancellationToken);
    }

    private async Task<LibraryReconcileResult> ReconcileCoreAsync(
        long libraryId,
        IProgress<LibraryScanProgress>? progress,
        int batchSize,
        bool deferContent,
        CancellationToken cancellationToken)
    {
        var pendingAtStart = await _repository.ReadContentVerificationGenerationAsync(libraryId, cancellationToken).ConfigureAwait(false);
        var library = await _repository.GetLibraryAsync(
            libraryId,
            cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Library {libraryId} does not exist.");

        var generation = await _repository.BeginReconcileGenerationAsync(
            libraryId,
            cancellationToken).ConfigureAwait(false);

        await using var ingest = await _repository.OpenIngestSessionAsync(
            libraryId,
            cancellationToken).ConfigureAwait(false);

        var batch = new List<AssetUpsert>(batchSize);
        var failures = new List<LibraryScanFailure>(MaxFailureSamples);
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(library.RootPath);

        var discovered = 0;
        var persisted = 0;
        var skipped = 0;
        var deferred = 0;
        string? current = null;

        while (pendingDirectories.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pendingDirectories.Pop();

            try
            {
                WindowsFilesystemSemantics.RequireCaseInsensitiveDirectory(directory);

                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    FileAttributes attributes;
                    try
                    {
                        attributes = File.GetAttributes(entry);
                    }
                    catch (Exception exception) when (IsFilesystemFailure(exception))
                    {
                        skipped++;
                        AddFailureSample(failures, entry, "attributes", exception);
                        continue;
                    }

                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if ((attributes & FileAttributes.ReparsePoint) == 0)
                        {
                            pendingDirectories.Push(entry);
                        }

                        continue;
                    }

                    if (!_fileTypes.IsSupportedPath(entry))
                    {
                        continue;
                    }

                    try
                    {
                        var info = new FileInfo(entry);
                        current = LibraryPaths.NormalizeRelativePath(
                            Path.GetRelativePath(library.RootPath, entry));

                        batch.Add(
                            new AssetUpsert(
                                current,
                                info.Length,
                                new DateTimeOffset(info.LastWriteTimeUtc),
                                Format: LibraryFileTypes.GetFormat(entry),
                                ObservationGeneration: generation));
                        discovered++;

                        if (batch.Count >= batchSize)
                        {
                            var flush = await FlushBatchAsync(
                                libraryId,
                                library.RootPath,
                                ingest,
                                batch,
                                failures,
                                deferContent,
                                cancellationToken).ConfigureAwait(false);
                            persisted += flush.Persisted;
                            skipped += flush.Skipped;
                            deferred += flush.Deferred;
                            batch.Clear();

                            progress?.Report(
                                new LibraryScanProgress(
                                    discovered,
                                    persisted,
                                    skipped,
                                    current));
                        }
                    }
                    catch (Exception exception) when (IsFilesystemFailure(exception))
                    {
                        skipped++;
                        AddFailureSample(failures, entry, "metadata", exception);
                    }
                }
            }
            catch (Exception exception) when (IsFilesystemFailure(exception))
            {
                skipped++;
                AddFailureSample(failures, directory, "enumerate", exception);
            }
        }

        if (batch.Count > 0)
        {
            var flush = await FlushBatchAsync(
                libraryId,
                library.RootPath,
                ingest,
                batch,
                failures,
                deferContent,
                cancellationToken).ConfigureAwait(false);
            persisted += flush.Persisted;
            skipped += flush.Skipped;
            deferred += flush.Deferred;
            batch.Clear();
        }

        var finished = DateTimeOffset.UtcNow;
        long deleted = 0;
        var completed = skipped == 0;

        if (completed)
        {
            // Persist the obligation before declaring enumeration complete.
            // If the app exits or a later startup uses a journal checkpoint,
            // an unfinished content pass is still discoverable.
            if (deferred > 0)
                await _repository.RequestContentVerificationAsync(libraryId, cancellationToken).ConfigureAwait(false);
            else if (!deferContent && pendingAtStart is { } generationToComplete)
                await _repository.CompleteContentVerificationAsync(libraryId, generationToComplete, cancellationToken).ConfigureAwait(false);
            deleted = await _repository.CompleteReconcileAsync(
                libraryId,
                generation,
                finished,
                cancellationToken).ConfigureAwait(false);

            await _repository.RefreshSearchIndexAsync(
                libraryId,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _repository.MarkReconcileRequiredAsync(
                libraryId,
                "Filesystem enumeration or source-identity validation was incomplete; destructive reconciliation was skipped.",
                cancellationToken).ConfigureAwait(false);
        }

        progress?.Report(
            new LibraryScanProgress(
                discovered,
                persisted,
                skipped,
                current));

        return new LibraryReconcileResult(
            generation,
            discovered,
            persisted,
            skipped,
            deleted,
            completed,
            finished,
            failures) { DeferredContentVerifications = deferred };
    }

    private async Task<(int Persisted, int Skipped, int Deferred)> FlushBatchAsync(
        long libraryId,
        string libraryRoot,
        LibraryIngestSession ingest,
        List<AssetUpsert> batch,
        List<LibraryScanFailure> failures,
        bool deferContent,
        CancellationToken cancellationToken)
    {
        var pathKeys = batch
            .Select(static item =>
                LibraryPaths.RelativePathKey(item.RelativePath))
            .ToArray();

        var tracked = await _repository.LoadTrackedSourceIdentitiesAsync(
            libraryId,
            pathKeys,
            cancellationToken).ConfigureAwait(false);

        if (tracked.Count == 0)
        {
            var written = await ingest.WriteBatchAsync(
                batch,
                cancellationToken).ConfigureAwait(false);
            return (written, 0, 0);
        }

        var prepared = new List<AssetUpsert>(batch.Count);
        var skipped = 0;
        var deferred = 0;

        foreach (var item in batch)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var pathKey = LibraryPaths.RelativePathKey(
                item.RelativePath);

            if (!tracked.TryGetValue(pathKey, out var previous)
                || previous.FileSize != item.FileSize
                || previous.ModifiedAtUtcTicks
                    != item.ModifiedAtUtc.UtcDateTime.Ticks)
            {
                prepared.Add(item);
                continue;
            }

            var fullPath = Path.GetFullPath(
                Path.Combine(
                    libraryRoot,
                    item.RelativePath.Replace(
                        '/',
                        Path.DirectorySeparatorChar)));

            try
            {
                // Generation-only evidence retains the original fast-only
                // contract. Technical witnesses are exact, but are read only
                // when the metadata token still matches and could hide a change.
                if (previous.GenerationOnly)
                {
                    if (!OperatingSystem.IsWindows() ||
                        fullPath.StartsWith(@"\\", StringComparison.Ordinal) ||
                        new DriveInfo(Path.GetPathRoot(fullPath)!).DriveType != DriveType.Fixed)
                        throw new IOException("Generation-only source is not on a supported local volume.");
                    for (string? part = fullPath; part is not null; part = Path.GetDirectoryName(part))
                    {
                        if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("Generation-only source uses a reparse point.");
                    }
                }

                using var guard = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, bufferSize: previous.GenerationOnly ? 1 : 4096,
                    previous.GenerationOnly ? FileOptions.RandomAccess : FileOptions.SequentialScan);
                var currentIdentity = previous.GenerationOnly
                    ? FileSourceIdentityProbe.ReadFast(guard, cancellationToken)
                        ?? throw new IOException("Generation-only fast identity unavailable.")
                    : FileSourceIdentityProbe.Read(guard, cancellationToken);
                if (previous.GenerationOnly && (currentIdentity.UsedFullHash || currentIdentity.BytesHashed != 0))
                    throw new IOException("Generation-only identity must be fast.");

                var metadataIdentityChanged = !string.Equals(
                    previous.SourceIdentity, currentIdentity.Value, StringComparison.Ordinal);
                var verifiedIdentityChanged = false;
                if (!metadataIdentityChanged && !previous.GenerationOnly && previous.VerifiedContentIdentity is { } witness)
                {
                    if (deferContent)
                        deferred++;
                    else
                        verifiedIdentityChanged = !string.Equals(witness,
                            FileSourceIdentityProbe.ReadContentHash(guard, cancellationToken).Value,
                            StringComparison.Ordinal);
                }
                var info = new FileInfo(fullPath);
                info.Refresh();

                if (!info.Exists)
                {
                    throw new FileNotFoundException(
                        "Reconciliation source disappeared before identity validation.",
                        fullPath);
                }

                var currentModifiedTicks =
                    info.LastWriteTimeUtc.Ticks;
                var sameStat =
                    previous.FileSize == info.Length
                    && previous.ModifiedAtUtcTicks
                        == currentModifiedTicks;

                prepared.Add(
                    item with
                    {
                        FileSize = info.Length,
                        ModifiedAtUtc = new DateTimeOffset(
                            new DateTime(
                                currentModifiedTicks,
                                DateTimeKind.Utc)),
                        ForceSourceRevision =
                            sameStat
                            && (metadataIdentityChanged || verifiedIdentityChanged)
                    });
            }
            catch (Exception exception)
                when (IsFilesystemFailure(exception))
            {
                skipped++;
                AddFailureSample(
                    failures,
                    fullPath,
                    "source-identity",
                    exception);
            }
        }

        if (prepared.Count == 0)
        {
            return (0, skipped, deferred);
        }

        var persisted = await ingest.WriteBatchAsync(
            prepared,
            cancellationToken).ConfigureAwait(false);
        return (persisted, skipped, deferred);
    }

    private static bool IsFilesystemFailure(Exception exception) =>
        exception is IOException
        or UnauthorizedAccessException
        or System.Security.SecurityException;

    private static void AddFailureSample(
        List<LibraryScanFailure> failures,
        string path,
        string operation,
        Exception exception)
    {
        if (failures.Count >= MaxFailureSamples)
        {
            return;
        }

        failures.Add(
            new LibraryScanFailure(
                path,
                operation,
                exception.GetType().Name));
    }
}
