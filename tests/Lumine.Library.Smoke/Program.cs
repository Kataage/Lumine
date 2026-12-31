using System.Globalization;
using System.Reflection;
using Lumine.Library;
using Microsoft.Data.Sqlite;

static void Require(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static async Task CreateLegacyV1DatabaseAsync(string path)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);

    await using var connection = new SqliteConnection(
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());
    await connection.OpenAsync();

    await using var command = connection.CreateCommand();
    command.CommandText =
        """
        PRAGMA journal_mode=WAL;

        CREATE TABLE schema_migrations (
            version INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            applied_at_utc_ticks INTEGER NOT NULL
        );

        INSERT INTO schema_migrations(version, name, applied_at_utc_ticks)
        VALUES (1, 'initial-library-core', 1);

        CREATE TABLE libraries (
            id INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            root_path TEXT NOT NULL,
            root_path_key TEXT NOT NULL UNIQUE,
            created_at_utc_ticks INTEGER NOT NULL,
            updated_at_utc_ticks INTEGER NOT NULL,
            last_scan_completed_at_utc_ticks INTEGER NULL
        );

        CREATE TABLE folders (
            id INTEGER PRIMARY KEY,
            library_id INTEGER NOT NULL,
            relative_path TEXT NOT NULL,
            relative_path_key TEXT NOT NULL,
            created_at_utc_ticks INTEGER NOT NULL,
            UNIQUE(library_id, relative_path_key),
            FOREIGN KEY(library_id) REFERENCES libraries(id) ON DELETE CASCADE
        );

        CREATE TABLE assets (
            id INTEGER PRIMARY KEY,
            library_id INTEGER NOT NULL,
            folder_id INTEGER NULL,
            relative_path TEXT NOT NULL,
            relative_path_key TEXT NOT NULL,
            file_name TEXT NOT NULL,
            extension TEXT NOT NULL,
            file_size INTEGER NOT NULL CHECK(file_size >= 0),
            modified_at_utc_ticks INTEGER NOT NULL,
            width INTEGER NULL CHECK(width IS NULL OR width > 0),
            height INTEGER NULL CHECK(height IS NULL OR height > 0),
            format TEXT NULL,
            created_at_utc_ticks INTEGER NOT NULL,
            updated_at_utc_ticks INTEGER NOT NULL,
            UNIQUE(library_id, relative_path_key),
            FOREIGN KEY(library_id) REFERENCES libraries(id) ON DELETE CASCADE,
            FOREIGN KEY(folder_id) REFERENCES folders(id) ON DELETE SET NULL
        );

        CREATE INDEX idx_assets_library_modified_id
            ON assets(library_id, modified_at_utc_ticks DESC, id DESC);

        CREATE INDEX idx_assets_library_folder
            ON assets(library_id, folder_id);

        INSERT INTO libraries(
            id, name, root_path, root_path_key,
            created_at_utc_ticks, updated_at_utc_ticks,
            last_scan_completed_at_utc_ticks)
        VALUES (1, 'Legacy', 'C:/legacy', 'C:/LEGACY', 1, 1, 1);

        INSERT INTO assets(
            id, library_id, folder_id,
            relative_path, relative_path_key,
            file_name, extension,
            file_size, modified_at_utc_ticks,
            width, height, format,
            created_at_utc_ticks, updated_at_utc_ticks)
        VALUES (
            42, 1, NULL,
            'legacy.jpg', 'LEGACY.JPG',
            'legacy.jpg', 'jpg',
            123, 10,
            640, 480, 'jpeg',
            1, 1);
        """;
    await command.ExecuteNonQueryAsync();
}

static async Task CreateFutureSchemaDatabaseAsync(string path)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);

    await using var connection = new SqliteConnection(
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());
    await connection.OpenAsync();

    await using var command = connection.CreateCommand();
    command.CommandText =
        """
        CREATE TABLE schema_migrations (
            version INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            applied_at_utc_ticks INTEGER NOT NULL
        );

        INSERT INTO schema_migrations(version, name, applied_at_utc_ticks)
        VALUES
            (1, 'initial-library-core', 1),
            (2, 'harden-library-core-invariants', 2),
            (3, 'incremental-filesystem-sync', 3),
            (4, 'persist-source-technical-metadata', 4),
            (5, 'user-metadata-and-local-search', 5),
            (6, 'product-navigation-library-state', 6),
            (7, 'creative-archive-domain', 7),
            (8, 'tag-color-and-management-parity', 8),
            (9, 'publication-destination-and-account-profiles', 9),
            (10, 'lazy-exif-metadata', 10),
            (11, 'asset-generation-metadata', 11),
            (12, 'generation-metadata-storage-encoding', 12),
            (13, 'generation-search-compact-projection', 13),
            (14, 'library-saved-searches', 14),
            (15, 'saved-search-catalog-identity', 15),
            (16, 'asset-similarity-candidate-signatures', 16),
            (17, 'asset-similarity-background-signatures', 17),
            (18, 'technical-content-witness', 18),
            (19, 'future-schema', 19);
        """;
    await command.ExecuteNonQueryAsync();
}

static async Task CreateUntrackedProductDatabaseAsync(string path)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);

    await using var connection = new SqliteConnection(
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());
    await connection.OpenAsync();

    await using var command = connection.CreateCommand();
    command.CommandText =
        """
        CREATE TABLE schema_migrations (
            version INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            applied_at_utc_ticks INTEGER NOT NULL
        );

        CREATE TABLE libraries (
            id INTEGER PRIMARY KEY
        );
        """;
    await command.ExecuteNonQueryAsync();
}

if (args.Length == 2 && args[0] == "--dictionary-pinned-csv")
{
    await PinnedTagDictionarySmoke.RunAsync(args[1]);
    return;
}

var tempRoot = Path.Combine(Path.GetTempPath(), $"lumine-library-smoke-{Guid.NewGuid():N}");
var libraryRoot = Path.Combine(tempRoot, "library");
var databasePath = Path.Combine(tempRoot, "data", "library.db");
var secondaryRoot = Path.Combine(tempRoot, "secondary-library");

Directory.CreateDirectory(Path.Combine(libraryRoot, "nested"));
Directory.CreateDirectory(secondaryRoot);
await File.WriteAllBytesAsync(Path.Combine(libraryRoot, "a.jpg"), [1, 2, 3]);
await File.WriteAllBytesAsync(Path.Combine(libraryRoot, "b.png"), [4, 5]);
await File.WriteAllBytesAsync(Path.Combine(libraryRoot, "nested", "c.webp"), [6]);
await File.WriteAllBytesAsync(Path.Combine(libraryRoot, "custom.jfif"), [7, 8]);
await File.WriteAllBytesAsync(Path.Combine(libraryRoot, "nested", "ignored.txt"), [9]);

try
{
    var database = new LibraryDatabase(databasePath);
    await database.InitializeAsync();
    await ObservationCoverageSmoke.RunAsync(tempRoot);
    if (Environment.GetEnvironmentVariable("LUMINE_OBSERVATION_COVERAGE_SMOKE") == "1") return;
    Require(LibraryDatabase.SupportedSchemaVersion == 18, "Unexpected Library schema version.");

    await TagDictionaryStoreSmoke.RunAsync(tempRoot);
    await AssignedTagQuerySmoke.RunAsync(tempRoot);
    SimilaritySnapshotDigestSmoke.Run();
    await SimilarityPersistenceSmoke.RunAsync(tempRoot);
    await SimilarityBackgroundPersistenceSmoke.RunAsync(tempRoot);
    await GenerationMetadataPersistenceSmoke.RunAsync(tempRoot);
    await GenerationMetadataDiscoverySmoke.RunAsync(tempRoot);
    await GenerationSearchMigrationSmoke.RunAsync(tempRoot);
    await GenerationSearchQuerySmoke.RunAsync(tempRoot);
    SavedSearchContractSmoke.Run();
    await SavedSearchCodecSmoke.RunAsync(tempRoot);
    await SavedSearchPersistenceSmoke.RunAsync(tempRoot);
    await SavedSearchOverrideSmoke.RunAsync(tempRoot);
    await SavedSearchQuerySmoke.RunAsync(tempRoot);

    // An unsuccessful factory open must not transfer a partially owned
    // SQLite connection. A directory cannot be opened as a database file.
    // Keep the original exception and confirm a healthy real connection
    // can still be opened with the same product connection policy.
    var invalidDatabaseFile = Path.Combine(tempRoot, "database-is-a-directory");
    Directory.CreateDirectory(invalidDatabaseFile);
    var openFailed = false;
    try
    {
        await using var unexpectedConnection =
            await new LibraryDatabase(invalidDatabaseFile)
                .OpenConnectionAsync(CancellationToken.None);
    }
    catch (SqliteException)
    {
        openFailed = true;
    }

    Require(openFailed, "Opening a directory as a SQLite file unexpectedly succeeded.");
    LibraryDatabase.ClearPools();
    Directory.Delete(invalidDatabaseFile);
    await using (var recoveredConnection =
        await database.OpenConnectionAsync(CancellationToken.None))
    {
        await using var policyCheck = recoveredConnection.CreateCommand();
        policyCheck.CommandText = "PRAGMA wal_autocheckpoint;";
        Require(
            Convert.ToInt32(
                await policyCheck.ExecuteScalarAsync(),
                CultureInfo.InvariantCulture) == 1000,
            "A failed connection attempt changed the Library WAL policy.");
    }
    // Production pool connections must restore their own checkpoint policy:
    // 1000(default) -> 512 -> 2048 -> 1000 on the SAME pooled database.
    foreach (var invalidPages in new[] { 0, -1, 127, 8193 })
    {
        try
        {
            _ = new LibraryDatabase(databasePath, invalidPages);
            throw new InvalidOperationException(
                "Invalid WAL auto-checkpoint setting was accepted.");
        }
        catch (ArgumentOutOfRangeException)
        {
        }
    }

    foreach (var pages in new[] { 1000, 512, 2048, 1000 })
    {
        var tuned = new LibraryDatabase(databasePath, pages);
        await using var pooled = await tuned.OpenConnectionAsync(CancellationToken.None);
        await using var check = pooled.CreateCommand();
        check.CommandText = "PRAGMA wal_autocheckpoint;";
        var actual = Convert.ToInt32(
            await check.ExecuteScalarAsync(),
            CultureInfo.InvariantCulture);
        Require(
            actual == pages,
            $"A pooled SQLite connection retained an incorrect WAL auto-checkpoint policy: {actual}, expected {pages}.");
    }


    await using (var walConnection = new SqliteConnection($"Data Source={databasePath};Pooling=False"))
    {
        await walConnection.OpenAsync();
        await using var wal = walConnection.CreateCommand();
        wal.CommandText = "PRAGMA journal_mode;";
        var journalMode = Convert.ToString(await wal.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        Require(
            string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase),
            $"Expected WAL journal mode, found '{journalMode}'.");
    }

    // This SQLite return shape is legitimate when an automatic checkpoint
    // already owns the exclusive checkpoint lock. It must remain visibly
    // busy/unknown, not become a fabricated successful (0,0) checkpoint.
    var competingCheckpoint = LibraryDatabase.ParsePassiveCheckpointResult(1, -1, -1);
    Require(
        competingCheckpoint.Busy
        && competingCheckpoint.WalFrames == -1
        && competingCheckpoint.CheckpointedFrames == -1,
        "PASSIVE must preserve unknown frame progress after SQLITE_BUSY.");

    var validCheckpointProgress = LibraryDatabase.ParsePassiveCheckpointResult(0, 11, 10);
    Require(
        !validCheckpointProgress.Busy
        && validCheckpointProgress.WalFrames == 11
        && validCheckpointProgress.CheckpointedFrames == 10,
        "PASSIVE must preserve valid partial WAL progress.");

    var invalidCheckpointRejected = false;
    try
    {
        _ = LibraryDatabase.ParsePassiveCheckpointResult(0, -1, -1);
    }
    catch (InvalidOperationException)
    {
        invalidCheckpointRejected = true;
    }

    Require(
        invalidCheckpointRejected,
        "PASSIVE must reject unknown WAL frame counts without SQLITE_BUSY.");

    var mixedCheckpointRejected = false;
    try
    {
        _ = LibraryDatabase.ParsePassiveCheckpointResult(1, -1, 0);
    }
    catch (InvalidOperationException)
    {
        mixedCheckpointRejected = true;
    }

    Require(
        mixedCheckpointRejected,
        "PASSIVE must reject mixed known/unknown WAL frame counts.");

    // NOOP is an observational WAL-status query, not a checkpoint. It is
    // safe to run after the initial WAL-mode verification and catches
    // SQLite providers that do not support the diagnostic mode early.
    await using (var noopConnection = new SqliteConnection(
        $"Data Source={databasePath};Pooling=False"))
    {
        await noopConnection.OpenAsync();
        await using var noopCommand = noopConnection.CreateCommand();
        noopCommand.CommandText = "PRAGMA wal_checkpoint(NOOP);";
        await using var noopResult = await noopCommand.ExecuteReaderAsync();
        Require(await noopResult.ReadAsync(),
            "SQLite NOOP WAL checkpoint status returned no row.");
        var noopBusy = Convert.ToInt32(
            noopResult.GetValue(0), CultureInfo.InvariantCulture);
        var noopLog = Convert.ToInt32(
            noopResult.GetValue(1), CultureInfo.InvariantCulture);
        var noopDone = Convert.ToInt32(
            noopResult.GetValue(2), CultureInfo.InvariantCulture);
        Require(
            (noopBusy == 1 && noopLog == -1 && noopDone == -1)
            || (noopBusy is 0 or 1 && noopLog >= 0
                && noopDone >= 0 && noopDone <= noopLog),
            "SQLite NOOP WAL checkpoint returned malformed progress.");
    }

    var passiveCheckpoint = await database.CheckpointPassiveAsync();
    Require(
        passiveCheckpoint.WalFrames >= 0
        && passiveCheckpoint.CheckpointedFrames >= 0
        && passiveCheckpoint.CheckpointedFrames <= passiveCheckpoint.WalFrames,
        "PASSIVE WAL checkpoint did not return valid progress.");
    // The production LibraryService wrapper runs the same bounded PASSIVE
    // checkpoint off the UI thread, not in an on-COMMIT hook.
    var serviceCheckpoint = await new LibraryService(databasePath).CheckpointPassiveAsync();
    Require(
        serviceCheckpoint.WalFrames >= 0
        && serviceCheckpoint.CheckpointedFrames >= 0,
        "LibraryService PASSIVE checkpoint returned invalid progress.");

    using (var cancelledPassiveCheckpoint = new CancellationTokenSource())
    {
        cancelledPassiveCheckpoint.Cancel();
        try
        {
            _ = await database.CheckpointPassiveAsync(cancelledPassiveCheckpoint.Token);
            throw new InvalidOperationException(
                "Cancelled PASSIVE WAL checkpoint unexpectedly executed.");
        }
        catch (OperationCanceledException)
        {
            // An already-cancelled explicit checkpoint never enters SQLite.
        }
    }

    var repository = new LibraryRepository(database);
    var library = await repository.RegisterLibraryAsync("Smoke", libraryRoot);
    var defaultPublicationDestinations =
        await repository.ListPublicationDestinationsAsync(
            library.Id);
    Require(
        LibrarySmokeExpected.DefaultPublicationDestinations
            .All(
                name =>
                    defaultPublicationDestinations.Any(
                        destination =>
                            string.Equals(
                                destination.Name,
                                name,
                                StringComparison.Ordinal))),
        "Publication profile migration/default trigger did not seed the expected local destinations.");
    var scanFileTypes =
        new LibraryFileTypePolicy(
            [".JPG", "webp"]);
    Require(
        scanFileTypes.Extensions is [".jpg", ".webp"],
        "Scan extension policy did not normalize case/leading dots deterministically.");
    var scanner =
        new LibraryScanner(
            repository,
            scanFileTypes);
    var filteredScan =
        await scanner.ScanAsync(
            library.Id,
            batchSize: 2);

    Require(filteredScan.Completed, "Filtered initial scan did not complete.");
    Require(
        filteredScan.Discovered == 2
        && await repository.CountAssetsAsync(library.Id) == 2
        && await repository.GetAssetAsync(
            library.Id,
            "b.png") is null,
        "Scanner did not honor the configured extension policy.");

    Require(
        await repository.GetAssetAsync(
            library.Id,
            "custom.jfif") is null,
        "Scanner indexed a custom extension before it was explicitly enabled.");

    scanFileTypes.Update(
        [".jpg", ".webp", "JFIF"]);
    var customScan =
        await scanner.ScanAsync(
            library.Id,
            batchSize: 2);
    Require(
        customScan.Completed
        && await repository.CountAssetsAsync(library.Id) == 3
        && await repository.GetAssetAsync(
            library.Id,
            "custom.jfif") is not null,
        "Scanner did not honor an explicitly enabled normalized custom extension.");

    var customReconciler =
        new LibraryReconciler(
            repository,
            scanFileTypes);
    scanFileTypes.Update(
        [".jpg", ".webp"]);
    var customRemoval =
        await customReconciler.ReconcileAsync(
            library.Id);
    Require(
        customRemoval.Completed
        && await repository.GetAssetAsync(
            library.Id,
            "custom.jfif") is null
        && File.Exists(
            Path.Combine(
                libraryRoot,
                "custom.jfif")),
        "Reconcile did not remove the custom-extension asset from the index while preserving its source file.");

    scanFileTypes.Update(
        LibraryFileTypes.DefaultExtensions);
    var scan = await scanner.ScanAsync(library.Id, batchSize: 2);

    Require(scan.Completed, "Initial scan did not complete.");
    Require(scan.Skipped == 0 && scan.FailureSamples.Count == 0, "Clean scan reported failures.");
    Require(scan.Discovered == 3, $"Expected 3 image assets, got {scan.Discovered}.");
    Require(await repository.CountAssetsAsync(library.Id) == 3, "Initial asset count mismatch.");

    var policyReconciler =
        new LibraryReconciler(
            repository,
            scanFileTypes);
    scanFileTypes.Update(
        [".jpg", ".webp"]);
    var filteredReconcile =
        await policyReconciler.ReconcileAsync(
            library.Id);
    Require(
        filteredReconcile.Completed
        && await repository.GetAssetAsync(
            library.Id,
            "b.png") is null
        && await repository.GetAssetAsync(
            library.Id,
            "a.jpg") is not null
        && await repository.GetAssetAsync(
            library.Id,
            "nested/c.webp") is not null,
        "Reconcile did not remove an asset excluded by the live extension policy.");

    scanFileTypes.Update(
        LibraryFileTypes.DefaultExtensions);
    var restoredReconcile =
        await policyReconciler.ReconcileAsync(
            library.Id);
    Require(
        restoredReconcile.Completed
        && await repository.GetAssetAsync(
            library.Id,
            "b.png") is not null,
        "Reconcile did not restore a re-enabled extension.");

    var scannedLibrary = await repository.GetLibraryAsync(library.Id)
        ?? throw new InvalidOperationException("Library disappeared after scan.");
    Require(scannedLibrary.ScanState == LibraryScanState.Complete, "Completed scan state was not persisted.");
    Require(scannedLibrary.LastScanCompletedAtUtc is not null, "Completed scan timestamp was not persisted.");

    var first = await repository.GetAssetAsync(library.Id, "a.jpg")
        ?? throw new InvalidOperationException("a.jpg was not indexed.");
    var stableId = first.Id;
    var stableRevision = first.SourceRevision;

    await repository.UpsertAssetsAsync(
        library.Id,
        [
            new AssetUpsert(
                "a.jpg",
                first.FileSize,
                first.ModifiedAtUtc,
                1920,
                1080,
                "jpeg")
        ]);

    var enriched = await repository.GetAssetAsync(library.Id, "a.jpg")
        ?? throw new InvalidOperationException("Enriched a.jpg was not found.");
    Require(enriched.Id == stableId, "Asset identity changed during path-stable metadata enrichment.");
    Require(enriched.SourceRevision == stableRevision, "Metadata enrichment changed source revision.");
    Require(enriched.Width == 1920 && enriched.Height == 1080, "Technical metadata enrichment failed.");

    var sameStat = await repository.GetAssetAsync(library.Id, "b.png")
        ?? throw new InvalidOperationException("b.png was not indexed.");
    var technicalSha = "sha256:" + new string('a', 64);
    TechnicalMetadataWriteTimings? observedTechnicalWriteTiming = null;
    var technicalWriteObservationCount = 0;
    Require(
        await repository.UpdateTechnicalMetadataAsync(
            library.Id,
            sameStat.Id,
            sameStat.SourceRevision,
            sameStat.FileSize,
            sameStat.ModifiedAtUtc.UtcDateTime.Ticks,
            new AssetTechnicalMetadata(
                640,
                480,
                640,
                480,
                true,
                "png",
                technicalSha),
            timingObserver: timing =>
            {
                technicalWriteObservationCount++;
                observedTechnicalWriteTiming = timing;
            }),
        "Technical metadata update was rejected for the current source revision.");
    Require(
        technicalWriteObservationCount == 1
        && observedTechnicalWriteTiming is { } technicalTiming
        && technicalTiming.ConnectionOpenTicks > 0
        && technicalTiming.BeginTransactionTicks >= 0
        && technicalTiming.GuardedAssetUpdateTicks > 0
        && technicalTiming.MetadataUpsertTicks > 0
        && technicalTiming.CommitTicks >= 0,
        "Successful technical metadata write did not expose valid individual transaction phase timings.");

    var technical = await repository.GetAssetAsync(library.Id, "b.png")
        ?? throw new InvalidOperationException("Technical metadata asset disappeared.");
    Require(
        technical.Width == 640
        && technical.Height == 480
        && technical.RawWidth == 640
        && technical.RawHeight == 480
        && technical.HasAlpha == true
        && technical.SourceIdentity == technicalSha,
        "Persistent source technical metadata did not round-trip.");

    Require(
        await repository.GetExifMetadataAsync(
            library.Id,
            technical.Id,
            technical.SourceRevision) is null,
        "Unprobed EXIF metadata unexpectedly had a persisted row.");

    Require(
        await repository.UpsertExifMetadataAsync(
            library.Id,
            technical.Id,
            technical.SourceRevision,
            technical.FileSize,
            technical.ModifiedAtUtc.UtcDateTime.Ticks,
            new AssetExifMetadataUpdate(
                "Lumine Camera X",
                "Lumine Lens 50mm",
                "50.0 mm",
                "f/2.8",
                "1/125 sec.",
                400,
                "2026:10:05 23:45:00",
                "N 35/1 41/1 1234/100",
                "E 139/1 41/1 5678/100")),
        "Current-revision EXIF metadata was not persisted.");

    var persistedExif =
        await repository.GetExifMetadataAsync(
            library.Id,
            technical.Id,
            technical.SourceRevision)
        ?? throw new InvalidOperationException(
            "Persisted EXIF metadata did not round-trip.");
    Require(
        persistedExif.HasValues
        && persistedExif.CameraModel == "Lumine Camera X"
        && persistedExif.LensModel == "Lumine Lens 50mm"
        && persistedExif.Iso == 400
        && persistedExif.GpsLatitude is not null
        && persistedExif.GpsLongitude is not null,
        "Persisted EXIF metadata values changed during round-trip.");

    Require(
        await repository.UpsertExifMetadataAsync(
            library.Id,
            enriched.Id,
            enriched.SourceRevision,
            enriched.FileSize,
            enriched.ModifiedAtUtc.UtcDateTime.Ticks,
            new AssetExifMetadataUpdate()),
        "Empty/probed EXIF state could not be persisted.");
    var emptyExif =
        await repository.GetExifMetadataAsync(
            library.Id,
            enriched.Id,
            enriched.SourceRevision)
        ?? throw new InvalidOperationException(
            "Empty/probed EXIF state was indistinguishable from unprobed state.");
    Require(
        !emptyExif.HasValues,
        "Empty/probed EXIF state fabricated metadata values.");

    LibraryDatabase.ClearPools();
    var exifRestartDatabase =
        new LibraryDatabase(databasePath);
    await exifRestartDatabase.InitializeAsync();
    var exifRestartRepository =
        new LibraryRepository(exifRestartDatabase);
    var exifAfterRestart =
        await exifRestartRepository.GetExifMetadataAsync(
            library.Id,
            technical.Id,
            technical.SourceRevision)
        ?? throw new InvalidOperationException(
            "Persisted EXIF metadata was not reusable after database restart.");
    Require(
        exifAfterRestart.Iso == 400
        && exifAfterRestart.CameraModel == "Lumine Camera X",
        "EXIF metadata changed after database restart.");

    // Exercise the opt-in checkpoint while the existing 16 independent
    // guarded writes and read-only lookups access the same WAL database.
    // Keep all writer/revision/identity assertions unchanged.
    using var concurrentPassiveTimeout =
        new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var concurrentCheckpointTask = Task.Run(
        () => database.CheckpointPassiveAsync(concurrentPassiveTimeout.Token));
    var concurrentTechnicalWrites =
        Enumerable.Range(0, 16)
            .Select(_ =>
                repository.UpdateTechnicalMetadataAsync(
                    library.Id,
                    sameStat.Id,
                    sameStat.SourceRevision,
                    sameStat.FileSize,
                    sameStat.ModifiedAtUtc.UtcDateTime.Ticks,
                    new AssetTechnicalMetadata(
                        640,
                        480,
                        640,
                        480,
                        true,
                        "png",
                        technicalSha)))
            .ToArray();
    var concurrentTechnicalResults =
        await Task.WhenAll(concurrentTechnicalWrites);
    Require(
        concurrentTechnicalResults.All(static updated => updated),
        "Concurrent technical metadata persistence rejected a current source revision.");
    var concurrentCheckpoint = await concurrentCheckpointTask;
    Require(
        concurrentCheckpoint.WalFrames >= 0
        && concurrentCheckpoint.CheckpointedFrames >= 0
        && concurrentCheckpoint.CheckpointedFrames <= concurrentCheckpoint.WalFrames,
        "Concurrent PASSIVE checkpoint returned invalid WAL frame progress.");
    var readersAfterCheckpoint = await Task.WhenAll(
        Enumerable.Range(0, 16).Select(_ =>
            repository.GetAssetAsync(library.Id, "b.png")));
    Require(
        readersAfterCheckpoint.All(asset =>
            asset is { Width: 640, Height: 480, SourceIdentity: var source }
            && source == technicalSha),
        "Concurrent PASSIVE checkpoint corrupted independently committed metadata.");

    // Keep a real WAL read snapshot open while writers make progress.
    // PASSIVE must report incomplete checkpoint work rather than waiting
    // for this reader. Once released, a second PASSIVE should catch up.
    await using (var heldReaderConnection =
                     new SqliteConnection($"Data Source={databasePath};Pooling=False"))
    {
        await heldReaderConnection.OpenAsync();
        using (var heldSnapshot = heldReaderConnection.BeginTransaction(deferred: true))
        {
            await using (var initialRead = heldReaderConnection.CreateCommand())
            {
                initialRead.Transaction = heldSnapshot;
                initialRead.CommandText = "SELECT width FROM assets WHERE id = $id;";
                initialRead.Parameters.AddWithValue("$id", sameStat.Id);
                Require(
                    Convert.ToInt32(await initialRead.ExecuteScalarAsync(),
                        CultureInfo.InvariantCulture) == 640,
                    "Held WAL snapshot did not observe the original metadata.");
            }

            for (var index = 0; index < 16; index++)
            {
                Require(
                    await repository.UpdateTechnicalMetadataAsync(
                        library.Id, sameStat.Id, sameStat.SourceRevision,
                        sameStat.FileSize, sameStat.ModifiedAtUtc.UtcDateTime.Ticks,
                        new AssetTechnicalMetadata(
                            645, 480, 645, 480, true, "png", technicalSha)),
                    "WAL snapshot unexpectedly blocked a guarded metadata commit.");
            }

            var partialCheckpoint = await database.CheckpointPassiveAsync();
            Require(
                partialCheckpoint.WalFrames > 0
                && partialCheckpoint.CheckpointedFrames < partialCheckpoint.WalFrames,
                "PASSIVE checkpoint incorrectly claimed to drain WAL past an active reader.");

            await using (var snapshotRead = heldReaderConnection.CreateCommand())
            {
                snapshotRead.Transaction = heldSnapshot;
                snapshotRead.CommandText = "SELECT width FROM assets WHERE id = $id;";
                snapshotRead.Parameters.AddWithValue("$id", sameStat.Id);
                Require(
                    Convert.ToInt32(await snapshotRead.ExecuteScalarAsync(),
                        CultureInfo.InvariantCulture) == 640,
                    "WAL snapshot lost read isolation during PASSIVE checkpoint.");
            }
        }
    }

    var resumedCheckpoint = await database.CheckpointPassiveAsync();
    Require(
        resumedCheckpoint.WalFrames >= 0
        && resumedCheckpoint.CheckpointedFrames == resumedCheckpoint.WalFrames,
        "PASSIVE checkpoint did not resume to completion after reader release.");
    Require(
        (await repository.GetAssetAsync(library.Id, "b.png")) is
        { Width: 645, Height: 480, SourceIdentity: var snapshotWriteIdentity }
        && snapshotWriteIdentity == technicalSha,
        "WAL snapshot/checkpoint sequence lost committed metadata.");

    // Restore the existing fixture before subsequent rejected-identity,
    // rollback and durable batch coverage; do not alter their assertions.
    Require(
        await repository.UpdateTechnicalMetadataAsync(
            library.Id, sameStat.Id, sameStat.SourceRevision,
            sameStat.FileSize, sameStat.ModifiedAtUtc.UtcDateTime.Ticks,
            new AssetTechnicalMetadata(
                640, 480, 640, 480, true, "png", technicalSha)),
        "Could not restore metadata after reader-starvation smoke.");

    LibraryDatabase.ClearPools();
    var checkpointReopened = new LibraryDatabase(databasePath);
    await checkpointReopened.InitializeAsync();
    var checkpointReopenedRepository = new LibraryRepository(checkpointReopened);
    Require(
        (await checkpointReopenedRepository.GetAssetAsync(library.Id, "b.png")) is
        { Width: 640, Height: 480, SourceIdentity: var reopenedSource }
        && reopenedSource == technicalSha,
        "PASSIVE checkpoint/restart lost independently committed metadata.");

    // Stagger two WAL read snapshots: a second reader must not be mistaken
    // for a reader gap when the first one finishes. Checkpoint recovery
    // should progress in stages, then finish only after both readers exit.
    await using (var staggeredReaderA =
                     new SqliteConnection($"Data Source={databasePath};Pooling=False"))
    await using (var staggeredReaderB =
                     new SqliteConnection($"Data Source={databasePath};Pooling=False"))
    {
        await staggeredReaderA.OpenAsync();
        await staggeredReaderB.OpenAsync();
        using (var olderSnapshot =
                   staggeredReaderA.BeginTransaction(deferred: true))
        {
            await using (var oldRead = staggeredReaderA.CreateCommand())
            {
                oldRead.Transaction = olderSnapshot;
                oldRead.CommandText = "SELECT width FROM assets WHERE id = $id;";
                oldRead.Parameters.AddWithValue("$id", sameStat.Id);
                Require(
                    Convert.ToInt32(await oldRead.ExecuteScalarAsync(),
                        CultureInfo.InvariantCulture) == 640,
                    "Oldest staggered WAL reader lost its initial snapshot.");
            }

            for (var index = 0; index < 16; index++)
            {
                Require(
                    await repository.UpdateTechnicalMetadataAsync(
                        library.Id, sameStat.Id, sameStat.SourceRevision,
                        sameStat.FileSize, sameStat.ModifiedAtUtc.UtcDateTime.Ticks,
                        new AssetTechnicalMetadata(
                            646, 480, 646, 480, true, "png", technicalSha)),
                    "Old WAL snapshot prevented a guarded writer from committing.");
            }

            using (var newerSnapshot =
                       staggeredReaderB.BeginTransaction(deferred: true))
            {
                await using (var newRead = staggeredReaderB.CreateCommand())
                {
                    newRead.Transaction = newerSnapshot;
                    newRead.CommandText = "SELECT width FROM assets WHERE id = $id;";
                    newRead.Parameters.AddWithValue("$id", sameStat.Id);
                    Require(
                        Convert.ToInt32(await newRead.ExecuteScalarAsync(),
                            CultureInfo.InvariantCulture) == 646,
                        "Newer staggered WAL reader did not see the expected snapshot.");
                }

                for (var index = 0; index < 16; index++)
                {
                    Require(
                        await repository.UpdateTechnicalMetadataAsync(
                            library.Id, sameStat.Id, sameStat.SourceRevision,
                            sameStat.FileSize, sameStat.ModifiedAtUtc.UtcDateTime.Ticks,
                            new AssetTechnicalMetadata(
                                647, 480, 647, 480, true, "png", technicalSha)),
                        "Overlapping WAL read snapshots blocked committed metadata writes.");
                }

                var bothReadersActive = await database.CheckpointPassiveAsync();
                Require(
                    bothReadersActive.WalFrames > 0
                    && bothReadersActive.CheckpointedFrames
                        < bothReadersActive.WalFrames,
                    "PASSIVE ignored the earliest active staggered reader.");

                olderSnapshot.Commit();
                var secondReaderOnly = await database.CheckpointPassiveAsync();
                Require(
                    secondReaderOnly.WalFrames > 0
                    && secondReaderOnly.CheckpointedFrames
                        < secondReaderOnly.WalFrames
                    && secondReaderOnly.CheckpointedFrames
                        >= bothReadersActive.CheckpointedFrames,
                    "PASSIVE did not retain incomplete WAL state for a later reader.");

                await using var stillPinned = staggeredReaderB.CreateCommand();
                stillPinned.Transaction = newerSnapshot;
                stillPinned.CommandText = "SELECT width FROM assets WHERE id = $id;";
                stillPinned.Parameters.AddWithValue("$id", sameStat.Id);
                Require(
                    Convert.ToInt32(await stillPinned.ExecuteScalarAsync(),
                        CultureInfo.InvariantCulture) == 646,
                    "Second reader lost its snapshot when the first reader ended.");
            }
        }
    }

    var allReadersReleased = await database.CheckpointPassiveAsync();
    Require(
        allReadersReleased.WalFrames >= 0
        && allReadersReleased.CheckpointedFrames
            == allReadersReleased.WalFrames,
        "PASSIVE failed to catch up after both staggered readers exited.");
    Require(
        (await repository.GetAssetAsync(library.Id, "b.png")) is
        { Width: 647, Height: 480, SourceIdentity: var latestStaggeredIdentity }
        && latestStaggeredIdentity == technicalSha,
        "Overlapping WAL reader snapshots corrupted latest guarded metadata.");

    Require(
        await repository.UpdateTechnicalMetadataAsync(
            library.Id, sameStat.Id, sameStat.SourceRevision,
            sameStat.FileSize, sameStat.ModifiedAtUtc.UtcDateTime.Ticks,
            new AssetTechnicalMetadata(
                640, 480, 640, 480, true, "png", technicalSha)),
        "Could not restore metadata after overlapping-reader smoke.");

    LibraryDatabase.ClearPools();
    var staggeredReopenedDb = new LibraryDatabase(databasePath);
    await staggeredReopenedDb.InitializeAsync();
    var staggeredReopenedRepository = new LibraryRepository(staggeredReopenedDb);
    Require(
        (await staggeredReopenedRepository.GetAssetAsync(library.Id, "b.png")) is
        { Width: 640, Height: 480, SourceIdentity: var restoredStaggeredIdentity }
        && restoredStaggeredIdentity == technicalSha,
        "Two-reader PASSIVE checkpoint recovery lost persisted source identity.");

    // Sustained finite WAL backlog probe. A held read snapshot pins the WAL
    // while 1,024 independently committed production metadata updates run.
    // This is a finite size/progress sanity check, NOT a 24-hour growth bound.
    const int sustainedCommitCount = 1024;
    const long finiteWalSizeLimit = 96L * 1024 * 1024;
    long largestHeldWalBytes = 0;
    int largestHeldWalFrames = 0;
    int largestOutstandingFrames = 0;
    var partialProgressObservations = 0;
    await using (var sustainedReader =
                     new SqliteConnection($"Data Source={databasePath};Pooling=False"))
    {
        await sustainedReader.OpenAsync();
        using (var sustainedSnapshot =
                   sustainedReader.BeginTransaction(deferred: true))
        {
            await using (var original = sustainedReader.CreateCommand())
            {
                original.Transaction = sustainedSnapshot;
                original.CommandText = "SELECT width FROM assets WHERE id = $id;";
                original.Parameters.AddWithValue("$id", sameStat.Id);
                Require(
                    Convert.ToInt32(await original.ExecuteScalarAsync(),
                        CultureInfo.InvariantCulture) == 640,
                    "Sustained WAL reader did not pin the original source snapshot.");
            }

            for (var index = 0; index < sustainedCommitCount; index++)
            {
                var newWidth = 650 + (index % 2);
                Require(
                    await repository.UpdateTechnicalMetadataAsync(
                        library.Id, sameStat.Id, sameStat.SourceRevision,
                        sameStat.FileSize, sameStat.ModifiedAtUtc.UtcDateTime.Ticks,
                        new AssetTechnicalMetadata(
                            newWidth, 480, newWidth, 480, true, "png", technicalSha)),
                    "Sustained WAL reader prevented a guarded independent metadata COMMIT.");

                if ((index + 1) % 128 != 0)
                {
                    continue;
                }

                // PASSIVE must neither wait for this reader to end nor
                // misreport a fully checkpointed WAL. Snapshot the existing
                // WAL size only in this smoke test, not the strict benchmark.
                var state = await database.CheckpointPassiveAsync();
                Require(
                    state.WalFrames > 0
                    && state.CheckpointedFrames < state.WalFrames,
                    "PASSIVE falsely reported complete progress during sustained WAL reader hold.");
                partialProgressObservations++;
                largestHeldWalFrames = Math.Max(largestHeldWalFrames, state.WalFrames);
                largestOutstandingFrames = Math.Max(
                    largestOutstandingFrames, state.WalFrames - state.CheckpointedFrames);
                var walFile = databasePath + "-wal";
                Require(File.Exists(walFile),
                    "SQLite WAL disappeared while an old read snapshot was pinned.");
                var walBytes = new FileInfo(walFile).Length;
                Require(
                    walBytes > 0 && walBytes <= finiteWalSizeLimit,
                    $"Finite held-reader test exceeded its 96 MiB WAL safety bound: {walBytes} bytes.");
                largestHeldWalBytes = Math.Max(largestHeldWalBytes, walBytes);
            }

            await using var unchanged = sustainedReader.CreateCommand();
            unchanged.Transaction = sustainedSnapshot;
            unchanged.CommandText = "SELECT width FROM assets WHERE id = $id;";
            unchanged.Parameters.AddWithValue("$id", sameStat.Id);
            Require(
                Convert.ToInt32(await unchanged.ExecuteScalarAsync(),
                    CultureInfo.InvariantCulture) == 640,
                "Sustained WAL read snapshot changed despite remaining in the same transaction.");
        }
    }

    Require(
        partialProgressObservations == sustainedCommitCount / 128
        && largestHeldWalBytes > 0
        && largestHeldWalFrames >= 1024
        && largestOutstandingFrames >= 1024,
        "Sustained WAL reader did not demonstrate a real accumulating checkpoint backlog.");

    var sustainedDrain = await database.CheckpointPassiveAsync();
    Require(
        sustainedDrain.WalFrames >= 0
        && sustainedDrain.CheckpointedFrames == sustainedDrain.WalFrames,
        "PASSIVE failed to drain finite WAL backlog after sustained reader release.");
    Require(
        (await repository.GetAssetAsync(library.Id, "b.png")) is
        { Width: 651, Height: 480, SourceIdentity: var sustainedLatestIdentity }
        && sustainedLatestIdentity == technicalSha,
        "Sustained WAL checkpoint recovery corrupted latest guarded metadata.");

    LibraryDatabase.ClearPools();
    var sustainedReopenedDb = new LibraryDatabase(databasePath);
    await sustainedReopenedDb.InitializeAsync();
    Require(
        (await new LibraryRepository(sustainedReopenedDb).GetAssetAsync(
            library.Id, "b.png")) is
        { Width: 651, Height: 480, SourceIdentity: var sustainedRestartIdentity }
        && sustainedRestartIdentity == technicalSha,
        "Finite WAL backlog failed to survive an explicit database reopen.");
    Require(
        await repository.UpdateTechnicalMetadataAsync(
            library.Id, sameStat.Id, sameStat.SourceRevision,
            sameStat.FileSize, sameStat.ModifiedAtUtc.UtcDateTime.Ticks,
            new AssetTechnicalMetadata(
                640, 480, 640, 480, true, "png", technicalSha)),
        "Could not restore fixture after sustained WAL backlog smoke.");

    Console.WriteLine(
        $"Sustained WAL reader smoke: {sustainedCommitCount} independent COMMITs, " +
        $"{partialProgressObservations} partial PASSIVE observations, " +
        $"max WAL={largestHeldWalBytes:N0} bytes, " +
        $"max outstanding frames={largestOutstandingFrames:N0}, recovery OK.");

    // The bounded batch is the same guarded SQL path as a single write.
    // A stale revision or same-stat conflicting identity must reject only
    // that row without replacing valid existing technical metadata.
    var batchValid = new TechnicalMetadataBatchItem(
        sameStat.Id,
        sameStat.SourceRevision,
        sameStat.FileSize,
        sameStat.ModifiedAtUtc.UtcDateTime.Ticks,
        new AssetTechnicalMetadata(
            640, 480, 640, 480, true, "png", technicalSha));
    // The actual standalone source-guarded COMMIT observer is shared by
    // foreground/interactive Viewer metadata. Only successful COMMITs may
    // expose timing evidence; stale revisions must not fabricate samples.
    var measuredSingle = await repository.UpdateTechnicalMetadataMeasuredAsync(
        library.Id,
        batchValid.AssetId,
        batchValid.ExpectedSourceRevision,
        batchValid.ExpectedFileSize,
        batchValid.ExpectedModifiedAtUtcTicks,
        batchValid.Metadata);
    Require(
        measuredSingle.Stored
        && measuredSingle.Timings is { CommitTicks: > 0 },
        "Real standalone SQLite metadata COMMIT did not return timing evidence.");
    var rejectedSingle = await repository.UpdateTechnicalMetadataMeasuredAsync(
        library.Id,
        batchValid.AssetId,
        batchValid.ExpectedSourceRevision + 1,
        batchValid.ExpectedFileSize,
        batchValid.ExpectedModifiedAtUtcTicks,
        batchValid.Metadata);
    Require(
        !rejectedSingle.Stored && rejectedSingle.Timings is null,
        "Rejected standalone metadata source revision fabricated a successful COMMIT.");
    var batchRejectedIdentity =
        batchValid with
        {
            Metadata = batchValid.Metadata with
            {
                SourceIdentity = "sha256:" + new string('c', 64)
            }
        };
    var measuredBatch = await repository.UpdateTechnicalMetadataBatchMeasuredAsync(
        library.Id,
        [
            batchValid,
            batchValid with { ExpectedSourceRevision = sameStat.SourceRevision + 1 },
            batchRejectedIdentity,
            batchValid
        ]);
    var batchResults = measuredBatch.Results;
    Require(measuredBatch.CommitTicks > 0,
        "A successful real SQLite metadata batch did not report COMMIT duration.");
    Require(
        batchResults.SequenceEqual([true, false, false, true]),
        "Bounded batch did not preserve per-row revision and source-identity guards.");
    Require(
        (await repository.GetAssetAsync(library.Id, "b.png")) is
        {
            Width: 640,
            Height: 480,
            SourceIdentity: var batchIdentity
        }
        && batchIdentity == technicalSha,
        "Rejected batch rows corrupted persisted metadata.");

    using (var cancelledBatch = new CancellationTokenSource())
    {
        cancelledBatch.Cancel();
        try
        {
            _ = await repository.UpdateTechnicalMetadataBatchAsync(
                library.Id, [batchValid], cancelledBatch.Token);
            throw new InvalidOperationException(
                "Cancelled technical metadata batch unexpectedly committed.");
        }
        catch (OperationCanceledException)
        {
            // Cancellation before BEGIN must never acknowledge a write.
        }
    }

    try
    {
        _ = await repository.UpdateTechnicalMetadataBatchAsync(
            library.Id,
            Enumerable.Repeat(
                batchValid, LibraryRepository.MaxTechnicalMetadataBatchSize + 1)
                .ToArray());
        throw new InvalidOperationException(
            "Oversized technical metadata batch was accepted.");
    }
    catch (ArgumentOutOfRangeException)
    {
        // Hard bound protects SQLite transaction duration and memory.
    }

    // Inject a SQLite failure on the second UPDATE and verify a prior
    // successful UPDATE in the same batch was rolled back.
    await using (var triggerConnection = new SqliteConnection(
                     $"Data Source={databasePath}"))
    {
        await triggerConnection.OpenAsync();
        await using var createTrigger = triggerConnection.CreateCommand();
        createTrigger.CommandText =
            """
            CREATE TRIGGER reject_test_metadata_batch
            BEFORE UPDATE OF width ON assets
            WHEN NEW.width = 641
            BEGIN
                SELECT RAISE(ABORT, 'batch smoke forced rollback');
            END;
            """;
        await createTrigger.ExecuteNonQueryAsync();
    }

    try
    {
        var firstChange = batchValid with
        {
            Metadata = batchValid.Metadata with { Width = 642 }
        };
        var secondChange = batchValid with
        {
            Metadata = batchValid.Metadata with { Width = 641 }
        };
        try
        {
            _ = await repository.UpdateTechnicalMetadataBatchAsync(
                library.Id, [firstChange, secondChange]);
            throw new InvalidOperationException(
                "Injected SQLite error did not abort metadata batch.");
        }
        catch (SqliteException exception)
            when (exception.Message.Contains(
                "batch smoke forced rollback", StringComparison.Ordinal))
        {
            // Failure must roll back both assets and technical metadata.
        }
    }
    finally
    {
        await using var cleanup = new SqliteConnection(
            $"Data Source={databasePath}");
        await cleanup.OpenAsync();
        await using var dropTrigger = cleanup.CreateCommand();
        dropTrigger.CommandText = "DROP TRIGGER IF EXISTS reject_test_metadata_batch;";
        await dropTrigger.ExecuteNonQueryAsync();
    }

    var afterFailedBatch = await repository.GetAssetAsync(
        library.Id, "b.png");
    Require(
        afterFailedBatch?.Width == 640
        && afterFailedBatch.SourceIdentity == technicalSha,
        "Failed metadata batch left partially committed state.");
    LibraryDatabase.ClearPools();
    var durableBatchDb = new LibraryDatabase(databasePath);
    await durableBatchDb.InitializeAsync();
    var durableBatchRepository = new LibraryRepository(durableBatchDb);
    Require(
        (await durableBatchRepository.GetAssetAsync(library.Id, "b.png")) is
        {
            Width: 640,
            SourceIdentity: var durableIdentity
        }
        && durableIdentity == technicalSha,
        "Metadata batch did not survive a fresh database connection.");

    await using (var transactionProbe =
                 new SqliteConnection(
                     "Data Source=:memory:;Pooling=False"))
    {
        await transactionProbe.OpenAsync();
        await using var begin = transactionProbe.CreateCommand();
        begin.CommandText = "BEGIN;";
        await begin.ExecuteNonQueryAsync();

        try
        {
            await using var nestedBegin = transactionProbe.CreateCommand();
            nestedBegin.CommandText = "BEGIN;";
            await nestedBegin.ExecuteNonQueryAsync();
            throw new InvalidOperationException(
                "SQLite unexpectedly accepted a nested BEGIN.");
        }
        catch (SqliteException exception)
        {
            var classifier = typeof(LibraryRepository).GetMethod(
                "IsRecoverableNestedTransactionState",
                BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new InvalidOperationException(
                    "Nested-transaction recovery classifier was not found.");
            Require(
                classifier.Invoke(
                    null,
                    new object?[] { exception }) is true,
                "Transaction-state recovery classifier rejected SQLite's nested-transaction error.");
        }
        finally
        {
            await using var rollback = transactionProbe.CreateCommand();
            rollback.CommandText = "ROLLBACK;";
            await rollback.ExecuteNonQueryAsync();
        }
    }


    var userMetadata = await repository.SetUserMetadataAsync(
        library.Id,
        technical.Id,
        new AssetUserMetadataUpdate(
            Rating: 4,
            Favorite: true,
            Notes: "猫耳 メイド reference note",
            StatusLabel: "reviewed",
            ColorLabel: "blue",
            Tags: ["推し", "blue sky"]));

    Require(
        userMetadata.Rating == 4
        && userMetadata.Favorite
        && userMetadata.Notes.Contains("猫耳", StringComparison.Ordinal)
        && userMetadata.StatusLabel == "reviewed"
        && userMetadata.ColorLabel == "blue"
        && userMetadata.Tags.Count == 2,
        "User metadata write result was incomplete.");

    var persistedUserMetadata =
        await repository.GetUserMetadataAsync(
            library.Id,
            technical.Id)
        ?? throw new InvalidOperationException(
            "User metadata did not persist.");

    Require(
        persistedUserMetadata.Rating == 4
        && persistedUserMetadata.Favorite
        && persistedUserMetadata.Tags.Contains("推し")
        && persistedUserMetadata.Tags.Contains("blue sky"),
        "User metadata did not round-trip.");


    var catalog =
        await repository.ListLibrariesAsync();
    Require(
        catalog.Count == 1
        && catalog[0].Id == library.Id
        && catalog[0].IsEnabled
        && catalog[0].AssetCount == 3,
        "Library catalog did not expose the registered library and asset count.");

    var folders =
        await repository.ListFoldersAsync(
            library.Id);
    Require(
        folders.Count == 1
        && string.Equals(
            folders[0].RelativePath,
            "nested",
            StringComparison.Ordinal)
        && folders[0].Depth == 1
        && folders[0].DirectAssetCount == 1,
        "Folder navigation index did not expose the scanned hierarchy.");

    var nestedScope =
        await repository.GetAssetPageAsync(
            library.Id,
            new AssetQuery(
                FolderPathPrefix: "nested"),
            10);
    Require(
        nestedScope.Items.Count == 1
        && string.Equals(
            nestedScope.Items[0].RelativePath,
            "nested/c.webp",
            StringComparison.Ordinal),
        "Folder scope query did not restrict assets to the selected hierarchy.");

    var standaloneTag =
        await repository.CreateTagAsync(
            library.Id,
            "後で使う",
            "#22aa88");
    var disposableTag =
        await repository.CreateTagAsync(
            library.Id,
            "削除確認",
            "#f04f5f");

    Require(
        standaloneTag.AssetCount == 0
        && standaloneTag.Color == "#22aa88"
        && disposableTag.AssetCount == 0,
        "Explicit tag creation did not preserve color or zero-asset state.");

    var tags =
        await repository.ListTagsAsync(
            library.Id);
    Require(
        tags.Count == 4
        && tags.Any(tag =>
            tag.Name == "推し"
            && tag.AssetCount == 1
            && tag.Color == "#6366f1")
        && tags.Any(tag =>
            tag.Name == "後で使う"
            && tag.AssetCount == 0
            && tag.Color == "#22aa88"),
        "Tag navigation index did not expose managed tags, colors and counts.");

    try
    {
        _ = await repository.CreateTagAsync(
            library.Id,
            " 推し ",
            "#000000");
        throw new InvalidOperationException(
            "Duplicate explicit tag creation unexpectedly succeeded.");
    }
    catch (InvalidOperationException exception)
        when (exception.Message.Contains(
            "already exists",
            StringComparison.Ordinal))
    {
    }

    var afterDuplicateCreate =
        await repository.ListTagsAsync(
            library.Id);
    Require(
        afterDuplicateCreate.Count == 4
        && afterDuplicateCreate.Any(tag =>
            tag.Name == "推し"
            && tag.Color == "#6366f1"
            && tag.AssetCount == 1),
        "Duplicate create mutated the existing tag instead of failing explicitly.");

    Require(
        await repository.DeleteTagAsync(
            library.Id,
            disposableTag.Id),
        "Explicit tag deletion reported no change.");
    Require(
        (await repository.ListTagsAsync(
            library.Id))
            .All(tag =>
                tag.Id != disposableTag.Id)
        && (await repository.ListTagsAsync(
            library.Id))
            .Any(tag =>
                tag.Id == standaloneTag.Id
                && tag.AssetCount == 0),
        "Deleting one tag removed or corrupted another standalone tag.");

    var searchedTags =
        await repository.ListTagsAsync(
            library.Id,
            "推");
    Require(
        searchedTags.Count == 1
        && searchedTags[0].Name == "推し",
        "Tag navigation search did not filter locally persisted tags.");

    var tagOnlySaved =
        await repository.SetAssetTagsAsync(
            library.Id,
            technical.Id,
            ["推し", "後で使う"]);
    var afterTagOnlySave =
        await repository.GetUserMetadataAsync(
            library.Id,
            technical.Id)
        ?? throw new InvalidOperationException(
            "Tag-only assignment lost user metadata.");
    Require(
        tagOnlySaved.Count == 2
        && tagOnlySaved.Contains(
            "推し",
            StringComparer.Ordinal)
        && tagOnlySaved.Contains(
            "後で使う",
            StringComparer.Ordinal),
        "Tag-only assignment did not persist the requested tag set.");
    Require(
        afterTagOnlySave.Rating == 4
        && afterTagOnlySave.Favorite
        && afterTagOnlySave.Notes
            == "猫耳 メイド reference note"
        && afterTagOnlySave.StatusLabel
            == "reviewed"
        && afterTagOnlySave.ColorLabel
            == "blue",
        "Tag-only assignment overwrote unrelated user metadata.");

    var multiTagScope =
        await repository.GetAssetPageAsync(
            library.Id,
            new AssetQuery(
                RequiredTags:
                    ["推し", "後で使う"]),
            10);
    Require(
        multiTagScope.Items.Count == 1
        && multiTagScope.Items[0].Id
            == technical.Id,
        "Multi-tag AND filtering did not preserve v1 tag semantics.");

    var updatedStandaloneTag =
        await repository.UpdateTagAsync(
            library.Id,
            standaloneTag.Id,
            "  あとで使う  ",
            "#ABCDEF80");
    Require(
        updatedStandaloneTag.Id == standaloneTag.Id
        && updatedStandaloneTag.Name == "あとで使う"
        && updatedStandaloneTag.Color == "#abcdef80"
        && updatedStandaloneTag.AssetCount == 1,
        "Explicit tag update did not preserve id/count or normalize name/color.");

    var metadataAfterTagRename =
        await repository.GetUserMetadataAsync(
            library.Id,
            technical.Id)
        ?? throw new InvalidOperationException(
            "Renamed tag asset lost metadata.");
    Require(
        metadataAfterTagRename.Tags.Contains(
            "あとで使う",
            StringComparer.Ordinal)
        && !metadataAfterTagRename.Tags.Contains(
            "後で使う",
            StringComparer.Ordinal),
        "Tag rename did not preserve asset membership under the new name.");

    var renamedTagScope =
        await repository.GetAssetPageAsync(
            library.Id,
            new AssetQuery(
                RequiredTags:
                    ["あとで使う"]),
            10);
    var renamedTagSearch =
        await repository.GetAssetPageAsync(
            library.Id,
            new AssetQuery(
                SearchText:
                    "あとで使う"),
            10);
    Require(
        renamedTagScope.Items.Count == 1
        && renamedTagScope.Items[0].Id
            == technical.Id
        && renamedTagSearch.Items.Any(
            item =>
                item.Id == technical.Id),
        "Tag rename did not refresh filter/search behavior for assigned assets.");

    try
    {
        _ = await repository.UpdateTagAsync(
            library.Id,
            standaloneTag.Id,
            "推し",
            "#111111");
        throw new InvalidOperationException(
            "Colliding tag rename unexpectedly succeeded.");
    }
    catch (InvalidOperationException exception)
        when (exception.Message.Contains(
            "already exists",
            StringComparison.Ordinal))
    {
    }

    var afterRenameCollision =
        await repository.ListTagsAsync(
            library.Id);
    Require(
        afterRenameCollision.Any(tag =>
            tag.Id == standaloneTag.Id
            && tag.Name == "あとで使う"
            && tag.Color == "#abcdef80"
            && tag.AssetCount == 1)
        && afterRenameCollision.Any(tag =>
            tag.Name == "推し"
            && tag.Color == "#6366f1"
            && tag.AssetCount == 1),
        "Collision rollback changed tag identity, color, or membership.");

    _ = await repository.SetAssetTagsAsync(
        library.Id,
        technical.Id,
        ["推し", "blue sky"]);

    var browseFacets =
        await repository.GetBrowseFacetsAsync(
            library.Id);
    Require(
        browseFacets.StatusLabels.SequenceEqual(
            ["reviewed"])
        && browseFacets.ColorLabels.SequenceEqual(
            ["blue"]),
        "Browse status/color facets did not reflect persisted user metadata.");


    Require(
        await repository.SetLibraryEnabledAsync(
            library.Id,
            false),
        "Library disable operation did not update the catalog.");
    var disabledCatalog =
        await repository.ListLibrariesAsync();
    Require(
        disabledCatalog.Count == 1
        && !disabledCatalog[0].IsEnabled,
        "Disabled library state did not persist.");

    library =
        await repository.RegisterLibraryAsync(
            "Smoke",
            libraryRoot);
    Require(
        (await repository.ListLibrariesAsync())[0].IsEnabled,
        "Opening a disabled library did not reactivate its registration.");

    var secondary =
        await repository.RegisterLibraryAsync(
            "Secondary",
            secondaryRoot);
    Require(
        await repository.RemoveLibraryRegistrationAsync(
            secondary.Id)
        && Directory.Exists(secondaryRoot)
        && (await repository.GetLibraryAsync(
            secondary.Id)) is null,
        "Library registration removal touched originals or left database state behind.");

    var japaneseShort = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(SearchText: "猫耳"),
        10);
    Require(
        japaneseShort.Items.Count == 1
        && japaneseShort.Items[0].Id == technical.Id,
        "Two-character Japanese search did not use the CJK bigram index correctly.");

    var japaneseSingle = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(SearchText: "猫"),
        10);
    Require(
        japaneseSingle.Items.Count == 1
        && japaneseSingle.Items[0].Id == technical.Id,
        "Single-character Japanese search fallback failed.");

    var asciiTwoCharacter = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(SearchText: "pn"),
        10);
    Require(
        asciiTwoCharacter.Items.Any(
            asset => asset.Id == technical.Id),
        "Two-character ASCII search fallback failed.");

    var asciiPartial = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(SearchText: "png"),
        10);
    Require(
        asciiPartial.Items.Any(asset => asset.Id == technical.Id),
        "ASCII filename partial search failed.");

    var pathPartial = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(SearchText: "nested"),
        10);
    Require(
        pathPartial.Items.Count == 1
        && string.Equals(
            pathPartial.Items[0].RelativePath,
            "nested/c.webp",
            StringComparison.Ordinal),
        "Relative-path search failed.");

    var mixedSearch = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(SearchText: "猫耳 blue"),
        10);
    Require(
        mixedSearch.Items.Count == 1
        && mixedSearch.Items[0].Id == technical.Id,
        "Mixed Japanese/English search failed.");

    var exactTag = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(RequiredTags: ["推し"]),
        10);
    Require(
        exactTag.Items.Count == 1
        && exactTag.Items[0].Id == technical.Id,
        "Exact tag filter failed.");

    var multiTag = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(
            RequiredTags:
                ["推し", "blue sky"]),
        10);
    Require(
        multiTag.Items.Count == 1
        && multiTag.Items[0].Id == technical.Id,
        "Multi-tag AND filter failed.");

    var impossibleMultiTag = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(
            RequiredTags:
                ["推し", "後で使う"]),
        10);
    Require(
        impossibleMultiTag.Items.Count == 0,
        "Multi-tag AND filter ignored an unassigned required tag.");

    var composedFilter = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(
            SearchText: "reference",
            RequiredTags: ["blue sky"],
            MinRating: 4,
            Favorite: true,
            StatusLabel: "reviewed",
            ColorLabel: "blue"),
        10);
    Require(
        composedFilter.Items.Count == 1
        && composedFilter.Items[0].Id == technical.Id,
        "Composed search/filter query failed.");

    Require(
        await repository.CountAssetsAsync(
            library.Id,
            new AssetQuery(
                SearchText: "猫耳",
                Favorite: true)) == 1,
        "Filtered search count disagreed with the page result.");

    var fileNameSortFirst = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(
            SortOrder: AssetSortOrder.FileNameAscending),
        2);
    Require(
        fileNameSortFirst.Items.Count == 2
        && fileNameSortFirst.NextCursor is not null,
        "Filename keyset sort did not produce a continuation cursor.");

    var fileNameSortSecond = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(
            SortOrder: AssetSortOrder.FileNameAscending),
        2,
        fileNameSortFirst.NextCursor);
    var sortedNames = fileNameSortFirst.Items
        .Concat(fileNameSortSecond.Items)
        .Select(static asset => asset.FileName)
        .ToArray();
    Require(
        sortedNames.SequenceEqual(
            sortedNames.Order(
                StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase),
        "Filename keyset paging was not stably sorted.");


    var rebuiltSearchRows =
        await repository.RebuildSearchIndexAsync(library.Id);
    Require(
        rebuiltSearchRows == 3,
        $"Search index rebuild covered {rebuiltSearchRows} assets; expected 3.");

    var rebuiltJapanese = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(
            SearchText: "猫耳",
            RequiredTags: ["推し"]),
        10);
    Require(
        rebuiltJapanese.Items.Count == 1
        && rebuiltJapanese.Items[0].Id == technical.Id,
        "Search index rebuild did not restore notes/tag search state.");

    // #774: FTS5 is one shared virtual table for all libraries. A future
    // performance optimization must not use a global delete-all and erase
    // another library's complete indexed text.
    var indexedForeignLibrary = await repository.RegisterLibraryAsync(
        "Search Rebuild Isolation",
        secondaryRoot);
    await repository.UpsertAssetsAsync(
        indexedForeignLibrary.Id,
        [
            new AssetUpsert(
                "foreign/isolated-reference.png",
                123,
                DateTimeOffset.UtcNow,
                Format: "png")
        ]);
    var indexedForeignAsset = await repository.GetAssetAsync(
        indexedForeignLibrary.Id,
        "foreign/isolated-reference.png")
        ?? throw new InvalidOperationException(
            "Second library search fixture was not created.");
    _ = await repository.SetUserMetadataAsync(
        indexedForeignLibrary.Id,
        indexedForeignAsset.Id,
        new AssetUserMetadataUpdate(
            Rating: 2,
            Favorite: false,
            Notes: "別館 猫耳 foreign reference",
            StatusLabel: "draft",
            ColorLabel: "green",
            Tags: ["foreign-blue"]));
    Require(
        await repository.RebuildSearchIndexAsync(indexedForeignLibrary.Id) == 1,
        "Second library search index rebuild did not cover its asset.");
    Require(
        await repository.RebuildSearchIndexAsync(library.Id) == 3,
        "First library rebuild lost its three source assets.");

    var foreignAfterPrimaryRebuild = await repository.GetAssetPageAsync(
        indexedForeignLibrary.Id,
        new AssetQuery(
            SearchText: "isolated",
            RequiredTags: ["foreign-blue"]),
        10);
    var foreignJapaneseAfterPrimaryRebuild =
        await repository.GetAssetPageAsync(
            indexedForeignLibrary.Id,
            new AssetQuery(SearchText: "猫耳"),
            10);
    Require(
        foreignAfterPrimaryRebuild.Items.Count == 1
        && foreignAfterPrimaryRebuild.Items[0].Id == indexedForeignAsset.Id
        && foreignJapaneseAfterPrimaryRebuild.Items.Count == 1
        && foreignJapaneseAfterPrimaryRebuild.Items[0].Id
            == indexedForeignAsset.Id,
        "Rebuilding one library removed another library's FTS/CJK postings.");
    Require(
        await repository.RemoveLibraryRegistrationAsync(
            indexedForeignLibrary.Id),
        "Second search-isolation fixture could not be unregistered.");

    // A CJK INSERT error happens after the FTS delete/insert steps. The
    // whole explicit rebuild must roll back, preserving the previously
    // committed search rows, not leave a half-built index.
    await using (var faultConnection =
                     new SqliteConnection(
                         $"Data Source={databasePath};Pooling=False"))
    {
        await faultConnection.OpenAsync();
        await using var install = faultConnection.CreateCommand();
        install.CommandText =
            $"""
            CREATE TRIGGER smoke_rebuild_cjk_abort
            BEFORE INSERT ON asset_search_cjk_bigrams
            WHEN NEW.library_id = {library.Id}
            BEGIN
                SELECT RAISE(ABORT, 'smoke rebuild forced rollback');
            END;
            """;
        await install.ExecuteNonQueryAsync();
    }

    try
    {
        try
        {
            _ = await repository.RebuildSearchIndexAsync(library.Id);
            throw new InvalidOperationException(
                "Forced CJK rebuild error did not abort the transaction.");
        }
        catch (SqliteException exception)
            when (exception.Message.Contains(
                "smoke rebuild forced rollback",
                StringComparison.Ordinal))
        {
            // The source transaction must be disposed and rolled back
            // before the existing index is queried again.
        }
    }
    finally
    {
        await using var cleanupConnection = new SqliteConnection(
            $"Data Source={databasePath};Pooling=False");
        await cleanupConnection.OpenAsync();
        await using var cleanup = cleanupConnection.CreateCommand();
        cleanup.CommandText =
            "DROP TRIGGER IF EXISTS smoke_rebuild_cjk_abort;";
        await cleanup.ExecuteNonQueryAsync();
    }

    var afterFailedRebuild = await repository.GetAssetPageAsync(
        library.Id,
        new AssetQuery(
            SearchText: "猫耳",
            RequiredTags: ["推し"]),
        10);
    Require(
        afterFailedRebuild.Items.Count == 1
        && afterFailedRebuild.Items[0].Id == technical.Id,
        "A failed FTS/CJK rebuild did not atomically restore prior search rows.");

    using (var cancelledSearch = new CancellationTokenSource())
    {
        cancelledSearch.Cancel();
        try
        {
            _ = await repository.GetAssetPageAsync(
                library.Id,
                new AssetQuery(SearchText: "reference"),
                10,
                cancellationToken: cancelledSearch.Token);
            throw new InvalidOperationException(
                "Cancelled search query unexpectedly completed.");
        }
        catch (OperationCanceledException)
        {
        }
    }

    await repository.UpsertAssetsAsync(
        library.Id,
        [
            new AssetUpsert(
                "b.png",
                technical.FileSize,
                technical.ModifiedAtUtc,
                Format: "png",
                ForceSourceRevision: true)
        ]);

    var forcedRevision = await repository.GetAssetAsync(library.Id, "b.png")
        ?? throw new InvalidOperationException("Forced-revision asset disappeared.");
    Require(
        forcedRevision.SourceRevision == technical.SourceRevision + 1,
        "Explicit same-stat source change did not advance source_revision.");
    Require(
        forcedRevision.Width is null
        && forcedRevision.Height is null
        && forcedRevision.RawWidth is null
        && forcedRevision.RawHeight is null
        && forcedRevision.HasAlpha is null
        && forcedRevision.SourceIdentity is null,
        "Explicit same-stat source change retained stale technical metadata.");

    Require(
        await repository.GetExifMetadataAsync(
            library.Id,
            forcedRevision.Id,
            forcedRevision.SourceRevision) is null,
        "Source revision advance reused stale EXIF metadata.");
    Require(
        !await repository.UpsertExifMetadataAsync(
            library.Id,
            forcedRevision.Id,
            technical.SourceRevision,
            forcedRevision.FileSize,
            forcedRevision.ModifiedAtUtc.UtcDateTime.Ticks,
            new AssetExifMetadataUpdate(
                CameraModel: "stale")),
        "Stale source revision was allowed to overwrite EXIF metadata.");

    var userMetadataAfterSourceRevision =
        await repository.GetUserMetadataAsync(
            library.Id,
            forcedRevision.Id)
        ?? throw new InvalidOperationException(
            "User metadata was incorrectly removed by source revision change.");
    Require(
        userMetadataAfterSourceRevision.Favorite
        && userMetadataAfterSourceRevision.Tags.Contains("推し"),
        "User metadata changed when only source technical revision advanced.");
    Require(
        !await repository.UpdateTechnicalMetadataAsync(
            library.Id,
            forcedRevision.Id,
            technical.SourceRevision,
            forcedRevision.FileSize,
            forcedRevision.ModifiedAtUtc.UtcDateTime.Ticks,
            new AssetTechnicalMetadata(
                640,
                480,
                640,
                480,
                true,
                "png",
                technicalSha)),
        "Stale source revision was allowed to overwrite technical metadata.");

    await repository.UpsertAssetsAsync(
        library.Id,
        [
            new AssetUpsert(
                "a.jpg",
                enriched.FileSize + 1,
                enriched.ModifiedAtUtc.AddSeconds(1),
                Format: "jpg")
        ]);

    var sourceChanged = await repository.GetAssetAsync(library.Id, "a.jpg")
        ?? throw new InvalidOperationException("Source-changed a.jpg was not found.");
    Require(sourceChanged.Id == stableId, "Source update replaced stable row identity.");
    Require(sourceChanged.SourceRevision == stableRevision + 1, "Source revision did not advance.");
    Require(sourceChanged.Width is null && sourceChanged.Height is null, "Stale derived dimensions survived source change.");

    var beforeRollback = await repository.CountAssetsAsync(library.Id);
    var rollbackBatch = new List<AssetUpsert>(65);
    for (var index = 0; index < 64; index++)
    {
        rollbackBatch.Add(new AssetUpsert(
            $"rollback/valid-{index:D2}.jpg",
            1,
            DateTimeOffset.UtcNow,
            Format: "jpeg"));
    }

    rollbackBatch.Add(new AssetUpsert(
        "rollback/sql-failure.jpg",
        1,
        DateTimeOffset.UtcNow,
        Format: new string('x', 65)));

    try
    {
        await repository.UpsertAssetsAsync(library.Id, rollbackBatch);
        throw new InvalidOperationException("SQL constraint failure unexpectedly succeeded.");
    }
    catch (SqliteException)
    {
    }

    Require(
        await repository.CountAssetsAsync(library.Id) == beforeRollback,
        "SQL failure after a prior write command left a partial transaction behind.");
    Require(
        await repository.GetAssetAsync(library.Id, "rollback/valid-00.jpg") is null,
        "A row written before SQL failure survived rollback.");

    var firstMetadata =
        await repository.SetUserMetadataAsync(
            library.Id,
            first.Id,
            new AssetUserMetadataUpdate(
                Rating: 2,
                Favorite: false,
                Notes: "preserve-me",
                StatusLabel: "unsorted",
                ColorLabel: "red",
                Tags: ["existing"]));

    Require(
        await repository.PatchUserMetadataAsync(
            library.Id,
            [first.Id, technical.Id],
            new AssetUserMetadataPatch(
                SetRating: true,
                Rating: 5,
                SetFavorite: true,
                Favorite: true,
                SetStatusLabel: true,
                StatusLabel: "candidate",
                AddTags: ["bulk-tag"])) == 2,
        "Bulk metadata patch did not report both selected assets.");

    var patchedFirst =
        await repository.GetUserMetadataAsync(
            library.Id,
            first.Id)
        ?? throw new InvalidOperationException(
            "Bulk-patched first asset metadata disappeared.");
    var patchedTechnical =
        await repository.GetUserMetadataAsync(
            library.Id,
            technical.Id)
        ?? throw new InvalidOperationException(
            "Bulk-patched technical asset metadata disappeared.");

    Require(
        patchedFirst.Rating == 5
        && patchedFirst.Favorite
        && patchedFirst.StatusLabel == "candidate"
        && patchedFirst.ColorLabel == "red"
        && patchedFirst.Notes == "preserve-me"
        && patchedFirst.Tags.Contains("existing")
        && patchedFirst.Tags.Contains("bulk-tag"),
        "Bulk patch overwrote unspecified metadata on the first asset.");

    Require(
        patchedTechnical.Rating == 5
        && patchedTechnical.Favorite
        && patchedTechnical.StatusLabel == "candidate"
        && patchedTechnical.ColorLabel == "blue"
        && patchedTechnical.Notes.Contains("猫耳", StringComparison.Ordinal)
        && patchedTechnical.Tags.Contains("推し")
        && patchedTechnical.Tags.Contains("bulk-tag"),
        "Bulk patch overwrote unspecified metadata on the existing tagged asset.");

    var smokeDestination =
        await repository.CreatePublicationDestinationAsync(
            library.Id,
            new PublicationDestinationCreate(
                "Smoke Social",
                "other"));
    var smokeAccount =
        await repository.CreatePublicationAccountAsync(
            library.Id,
            new PublicationAccountCreate(
                smokeDestination.Id,
                "Smoke Creator",
                "@smoke-profile"));
    var profilePublication =
        await repository.CreatePublicationAsync(
            library.Id,
            new PublicationCreate(
                [first.Id],
                smokeDestination.Name,
                new DateTimeOffset(
                    2026, 10, 4, 0, 0, 0, TimeSpan.Zero),
                Title: "Profile Snapshot",
                Account:
                    $"{smokeAccount.DisplayName} {smokeAccount.AccountIdentifier}"));
    var renamedDestination =
        await repository.UpdatePublicationDestinationAsync(
            library.Id,
            smokeDestination.Id,
            new PublicationDestinationCreate(
                "Renamed Social",
                "other"));
    var renamedAccount =
        await repository.UpdatePublicationAccountAsync(
            library.Id,
            smokeAccount.Id,
            new PublicationAccountCreate(
                smokeDestination.Id,
                "Renamed Creator",
                "@renamed"));
    Require(
        renamedDestination?.Name == "Renamed Social"
        && renamedAccount?.DisplayName == "Renamed Creator",
        "Publication destination/account update did not round-trip.");
    var immutableProfilePublication =
        await repository.GetPublicationAsync(
            library.Id,
            profilePublication.Id)
        ?? throw new InvalidOperationException(
            "Publication profile snapshot disappeared after profile rename.");
    Require(
        immutableProfilePublication.Destination == "Smoke Social"
        && immutableProfilePublication.Account
            == "Smoke Creator @smoke-profile",
        "Publication snapshot was rewritten when its reusable profile changed.");
    Require(
        await repository.DeletePublicationAccountAsync(
            library.Id,
            smokeAccount.Id)
        && await repository.DeletePublicationDestinationAsync(
            library.Id,
            smokeDestination.Id),
        "Reusable publication profile deletion failed.");
    var afterProfileDelete =
        await repository.GetPublicationAsync(
            library.Id,
            profilePublication.Id)
        ?? throw new InvalidOperationException(
            "Publication snapshot was cascaded by profile deletion.");
    Require(
        afterProfileDelete.Destination == "Smoke Social"
        && afterProfileDelete.Account
            == "Smoke Creator @smoke-profile",
        "Deleting a reusable profile modified the immutable Publication snapshot.");
    var firstBeforePublicationDelete =
        await repository.GetUserMetadataAsync(
            library.Id,
            first.Id);
    Require(
        await repository.DeletePublicationAsync(
            library.Id,
            profilePublication.Id),
        "Publication history deletion did not remove the selected snapshot.");
    var firstAfterPublicationDelete =
        await repository.GetUserMetadataAsync(
            library.Id,
            first.Id);
    Require(
        await repository.GetPublicationAsync(
            library.Id,
            profilePublication.Id)
            is null
        && await repository.GetAssetAsync(
            library.Id,
            first.RelativePath)
            is not null
        && firstBeforePublicationDelete is not null
        && firstAfterPublicationDelete is not null
        && firstBeforePublicationDelete.Rating
            == firstAfterPublicationDelete.Rating
        && firstBeforePublicationDelete.Favorite
            == firstAfterPublicationDelete.Favorite
        && firstBeforePublicationDelete.StatusLabel
            == firstAfterPublicationDelete.StatusLabel
        && firstBeforePublicationDelete.ColorLabel
            == firstAfterPublicationDelete.ColorLabel
        && firstBeforePublicationDelete.Notes
            == firstAfterPublicationDelete.Notes
        && firstBeforePublicationDelete.Tags.SequenceEqual(
            firstAfterPublicationDelete.Tags,
            StringComparer.Ordinal),
        "Deleting Publication history touched source assets or user metadata.");
    await using (var publicationDeleteConnection =
                 new SqliteConnection(
                     $"Data Source={databasePath};Pooling=False"))
    {
        await publicationDeleteConnection.OpenAsync();
        await using var deletedMembership =
            publicationDeleteConnection.CreateCommand();
        deletedMembership.CommandText =
            """
            SELECT COUNT(*)
            FROM publication_assets
            WHERE publication_id = $publication_id;
            """;
        deletedMembership.Parameters.AddWithValue(
            "$publication_id",
            profilePublication.Id);
        Require(
            Convert.ToInt32(
                await deletedMembership.ExecuteScalarAsync(),
                CultureInfo.InvariantCulture) == 0,
            "Deleting Publication history left orphaned publication_assets rows.");
    }

    var metadataSummary =
        await repository.GetUserMetadataSelectionSummaryAsync(
            library.Id,
            [first.Id, technical.Id]);

    Require(
        metadataSummary.SelectionCount == 2
        && !metadataSummary.RatingMixed
        && metadataSummary.Rating == 5
        && !metadataSummary.FavoriteMixed
        && metadataSummary.Favorite
        && !metadataSummary.StatusLabelMixed
        && metadataSummary.StatusLabel == "candidate"
        && metadataSummary.ColorLabelMixed
        && metadataSummary.ColorLabel is null
        && metadataSummary.NotesMixed
        && metadataSummary.TagsMixed
        && metadataSummary.CommonTags.SequenceEqual(["bulk-tag"]),
        "Mixed metadata selection summary did not preserve exact common/mixed semantics.");

    var creativeWork =
        await repository.CreateWorkAsync(
            library.Id,
            new WorkCreate(
                "Smoke Work",
                "human-facing creative unit",
                [first.Id, technical.Id]));
    Require(
        creativeWork.Assets.Select(static asset => asset.Id)
            .SequenceEqual([first.Id, technical.Id]),
        "Work did not preserve ordered asset membership.");

    var creativeThird =
        await repository.GetAssetAsync(
            library.Id,
            "nested/c.webp")
        ?? throw new InvalidOperationException(
            "Creative membership fixture disappeared.");
    var expandedWork =
        await repository.AddAssetsToWorkAsync(
            library.Id,
            creativeWork.Id,
            [first.Id, creativeThird.Id]);
    Require(
        expandedWork.Assets
            .Select(static asset => asset.Id)
            .SequenceEqual(
                [first.Id, technical.Id, creativeThird.Id]),
        "Adding assets to an existing Work did not preserve existing order and append only missing assets.");
    var idempotentWork =
        await repository.AddAssetsToWorkAsync(
            library.Id,
            creativeWork.Id,
            [creativeThird.Id, first.Id]);
    Require(
        idempotentWork.Assets
            .Select(static asset => asset.Id)
            .SequenceEqual(
                [first.Id, technical.Id, creativeThird.Id]),
        "Duplicate Work membership changed order or created duplicate rows.");

    var creativeGroup =
        await repository.CreateGenerationGroupAsync(
            library.Id,
            new GenerationGroupCreate(
                "Smoke Generation",
                [technical.Id, first.Id],
                WorkId: creativeWork.Id,
                Prompt: "blue archive style",
                NegativePrompt: "low quality",
                ModelName: "smoke-model",
                Sampler: "euler",
                Scheduler: "normal",
                Steps: 28,
                CfgScale: 5.5,
                WorkflowJson: "{\"node\":1}",
                Notes: "manual group"));
    Require(
        creativeGroup.WorkId == creativeWork.Id
        && creativeGroup.Assets.Select(static asset => asset.Id)
            .SequenceEqual([technical.Id, first.Id])
        && creativeGroup.Prompt == "blue archive style"
        && creativeGroup.Steps == 28
        && Math.Abs(creativeGroup.CfgScale - 5.5) < 0.001,
        "Generation Group lost ordered membership or generation context.");

    var expandedGroup =
        await repository.AddAssetsToGenerationGroupAsync(
            library.Id,
            creativeGroup.Id,
            [technical.Id, creativeThird.Id]);
    Require(
        expandedGroup.Assets
            .Select(static asset => asset.Id)
            .SequenceEqual(
                [technical.Id, first.Id, creativeThird.Id]),
        "Adding assets to an existing Generation Group did not preserve existing order and append only missing assets.");
    var listedGroups =
        await repository.ListGenerationGroupsAsync(
            library.Id);
    Require(
        listedGroups.Any(
            group =>
                group.Id == creativeGroup.Id
                && group.Assets.Select(static asset => asset.Id)
                    .SequenceEqual(
                        [technical.Id, first.Id, creativeThird.Id])),
        "Generation Group listing did not expose updated ordered membership.");

    var relation =
        await repository.CreateAssetRelationAsync(
            library.Id,
            new AssetRelationCreate(
                first.Id,
                technical.Id,
                "img2img",
                "manual lineage"));
    Require(
        relation.Parent.Id == first.Id
        && relation.Child.Id == technical.Id
        && relation.RelationType == "img2img",
        "Directed asset lineage did not preserve direction/type.");

    try
    {
        await repository.CreateAssetRelationAsync(
            library.Id,
            new AssetRelationCreate(
                first.Id,
                first.Id,
                "edit"));
        throw new InvalidOperationException(
            "Self-link lineage unexpectedly succeeded.");
    }
    catch (ArgumentException)
    {
    }

    var publication =
        await repository.CreatePublicationAsync(
            library.Id,
            new PublicationCreate(
                [technical.Id, first.Id],
                "Pixiv",
                new DateTimeOffset(
                    2026, 10, 2, 6, 0, 0, TimeSpan.Zero),
                WorkId: creativeWork.Id,
                Title: "Published Smoke",
                Body: "snapshot body",
                TagsSnapshot: "smoke #archive",
                Account: "@smoke",
                ExternalId: "pixiv-123",
                ExternalUrl: "https://example.invalid/p/123",
                PlatformMetadataJson:
                    "{\"ageRestriction\":\"r18\",\"aiGenerated\":true}"));
    Require(
        publication.Assets.Count == 2
        && publication.Assets[0].AssetId == technical.Id
        && publication.Assets[1].AssetId == first.Id
        && publication.TagsSnapshot == "smoke #archive"
        && publication.Destination == "Pixiv",
        "Publication did not persist its ordered publication snapshot.");

    var creativeContext =
        await repository.GetAssetCreativeContextAsync(
            library.Id,
            technical.Id);
    Require(
        creativeContext.Works.Any(
            work => work.Id == creativeWork.Id)
        && creativeContext.GenerationGroups.Any(
            group => group.Id == creativeGroup.Id)
        && creativeContext.Relations.Any(
            item =>
                item.Id == relation.Id
                && item.Parent.Id == first.Id
                && item.Child.Id == technical.Id)
        && creativeContext.Publications.Any(
            item => item.Id == publication.Id),
        "Asset creative context did not expose Work/Group/lineage/Publication human context.");

    var foreignCreativeLibrary =
        await repository.RegisterLibraryAsync(
            "Creative Foreign",
            secondaryRoot);
    try
    {
        await repository.AddAssetsToWorkAsync(
            foreignCreativeLibrary.Id,
            creativeWork.Id,
            Array.Empty<long>());
        throw new InvalidOperationException(
            "Cross-library Work maintenance unexpectedly succeeded.");
    }
    catch (InvalidOperationException exception)
        when (exception.Message.Contains(
            "does not belong",
            StringComparison.Ordinal))
    {
    }

    try
    {
        await repository.AddAssetsToGenerationGroupAsync(
            foreignCreativeLibrary.Id,
            creativeGroup.Id,
            Array.Empty<long>());
        throw new InvalidOperationException(
            "Cross-library Generation Group maintenance unexpectedly succeeded.");
    }
    catch (InvalidOperationException exception)
        when (exception.Message.Contains(
            "does not belong",
            StringComparison.Ordinal))
    {
    }

    Require(
        !await repository.DeleteAssetRelationAsync(
            foreignCreativeLibrary.Id,
            relation.Id),
        "Lineage deletion crossed library ownership.");
    Require(
        await repository.DeleteAssetRelationAsync(
            library.Id,
            relation.Id),
        "Lineage deletion did not remove the owned relation.");
    var creativeContextAfterRelationDelete =
        await repository.GetAssetCreativeContextAsync(
            library.Id,
            technical.Id);
    Require(
        creativeContextAfterRelationDelete.Relations.All(
            item => item.Id != relation.Id),
        "Deleted lineage remained visible in creative context.");
    Require(
        await repository.RemoveLibraryRegistrationAsync(
            foreignCreativeLibrary.Id),
        "Creative foreign-library fixture could not be removed.");

    var publicationScaleCreated =
        DateTimeOffset.UtcNow.UtcDateTime.Ticks;
    var publicationScaleBase =
        new DateTimeOffset(
            2027,
            1,
            1,
            0,
            0,
            0,
            TimeSpan.Zero)
            .UtcDateTime.Ticks;

    await using (var publicationScaleConnection =
                 new SqliteConnection(
                     $"Data Source={databasePath};Pooling=False"))
    {
        await publicationScaleConnection.OpenAsync();
        using var publicationScaleTransaction =
            publicationScaleConnection.BeginTransaction();

        await using (var insertPublications =
                     publicationScaleConnection.CreateCommand())
        {
            insertPublications.Transaction =
                publicationScaleTransaction;
            insertPublications.CommandText =
                """
                WITH RECURSIVE sequence(value) AS (
                    SELECT 0
                    UNION ALL
                    SELECT value + 1
                    FROM sequence
                    WHERE value < 129
                )
                INSERT INTO publications(
                    library_id,
                    work_id,
                    title,
                    body,
                    tags_snapshot,
                    destination,
                    account,
                    published_at_utc_ticks,
                    external_id,
                    external_url,
                    platform_metadata_json,
                    created_at_utc_ticks,
                    updated_at_utc_ticks)
                SELECT
                    $library_id,
                    NULL,
                    printf('Scale Publication %03d', value),
                    'scale body',
                    'scale',
                    'Pixiv',
                    '@scale',
                    $published_base - value,
                    '',
                    '',
                    '{}',
                    $created,
                    $created
                FROM sequence;
                """;
            insertPublications.Parameters.AddWithValue(
                "$library_id",
                library.Id);
            insertPublications.Parameters.AddWithValue(
                "$published_base",
                publicationScaleBase);
            insertPublications.Parameters.AddWithValue(
                "$created",
                publicationScaleCreated);
            Require(
                await insertPublications
                    .ExecuteNonQueryAsync() == 130,
                "Publication scale fixture did not create 130 history rows.");
        }

        await using (var insertPublicationAssets =
                     publicationScaleConnection.CreateCommand())
        {
            insertPublicationAssets.Transaction =
                publicationScaleTransaction;
            insertPublicationAssets.CommandText =
                """
                INSERT INTO publication_assets(
                    publication_id,
                    asset_id,
                    sort_order,
                    file_name_snapshot,
                    relative_path_snapshot)
                SELECT
                    p.id,
                    $asset_id,
                    0,
                    $file_name,
                    $relative_path
                FROM publications AS p
                WHERE p.library_id = $library_id
                  AND p.created_at_utc_ticks = $created
                  AND p.title LIKE 'Scale Publication %';
                """;
            insertPublicationAssets.Parameters.AddWithValue(
                "$library_id",
                library.Id);
            insertPublicationAssets.Parameters.AddWithValue(
                "$created",
                publicationScaleCreated);
            insertPublicationAssets.Parameters.AddWithValue(
                "$asset_id",
                technical.Id);
            insertPublicationAssets.Parameters.AddWithValue(
                "$file_name",
                technical.FileName);
            insertPublicationAssets.Parameters.AddWithValue(
                "$relative_path",
                technical.RelativePath);
            Require(
                await insertPublicationAssets
                    .ExecuteNonQueryAsync() == 130,
                "Publication scale fixture did not snapshot its asset membership.");
        }

        publicationScaleTransaction.Commit();
    }

    var firstPublicationPage =
        await repository.ListPublicationsPageAsync(
            library.Id);
    Require(
        firstPublicationPage.Items.Count
            == LibraryRepository.PublicationPageSize
        && firstPublicationPage.NextCursor is not null
        && firstPublicationPage.TotalCount >= 131
        && firstPublicationPage.Items[0].Title
            == "Scale Publication 000",
        "Publication history did not expose a bounded first page across the former 100-item cutoff.");

    var secondPublicationPage =
        await repository.ListPublicationsPageAsync(
            library.Id,
            cursor:
                firstPublicationPage.NextCursor);
    Require(
        secondPublicationPage.Items.Count > 0
        && secondPublicationPage.Items.All(
            item =>
                firstPublicationPage.Items.All(
                    first =>
                        first.Id != item.Id))
        && secondPublicationPage.TotalCount
            == firstPublicationPage.TotalCount
        && secondPublicationPage.NextCursor is null,
        "Publication keyset paging did not expose the older history without overlap.");

    var scaleCreativeContext =
        await repository.GetAssetCreativeContextAsync(
            library.Id,
            technical.Id);
    Require(
        scaleCreativeContext.PublicationCount >= 131
        && scaleCreativeContext.Publications.Count
            == LibraryRepository.InspectorPublicationLimit
        && scaleCreativeContext.Publications[0].Title
            == "Scale Publication 000",
        "Inspector creative context did not bound publication work while preserving the full history count.");

    Require(await repository.RemoveAssetAsync(library.Id, "a.jpg"), "Asset removal failed.");
    await repository.UpsertAssetsAsync(
        library.Id,
        [
            new AssetUpsert(
                "a.jpg",
                4,
                DateTimeOffset.UtcNow,
                Format: "jpg")
        ]);

    var readded = await repository.GetAssetAsync(library.Id, "a.jpg")
        ?? throw new InvalidOperationException("Re-added a.jpg was not found.");
    Require(readded.Id > stableId, "Deleted asset row id was reused.");
    Require(readded.SourceRevision == 1, "Re-added asset did not start a fresh source identity.");

    var publicationAfterSourceReplacement =
        await repository.GetPublicationAsync(
            library.Id,
            publication.Id)
        ?? throw new InvalidOperationException(
            "Publication snapshot disappeared after source asset replacement.");
    Require(
        publicationAfterSourceReplacement.Assets.Count == 2
        && publicationAfterSourceReplacement.Assets[1].AssetId is null
        && publicationAfterSourceReplacement.Assets[1].FileName
            == first.FileName
        && publicationAfterSourceReplacement.Assets[1].RelativePath
            == first.RelativePath,
        "Publication history did not preserve file/path snapshot after the original asset row was deleted.");

    Require(
        LibraryRepository.MaxTagListLimit == 10_000,
        "Product tag-list limit drifted from the 10k navigation acceptance contract.");

    await using (var scaleTagConnection =
                 new SqliteConnection(
                     $"Data Source={databasePath};Pooling=False"))
    {
        await scaleTagConnection.OpenAsync();
        await using var scaleTagInsert =
            scaleTagConnection.CreateCommand();
        scaleTagInsert.CommandText =
            """
            WITH RECURSIVE hundred(value) AS (
                SELECT 0
                UNION ALL
                SELECT value + 1
                FROM hundred
                WHERE value < 99
            ),
            sequence(value) AS (
                SELECT high.value * 100 + low.value
                FROM hundred AS high
                CROSS JOIN hundred AS low
                WHERE high.value * 100 + low.value < 9990
            )
            INSERT INTO tags(
                library_id,
                name,
                name_key,
                color,
                created_at_utc_ticks)
            SELECT
                $library_id,
                printf('scale-tag-%04d', value),
                printf('SCALE-TAG-%04d', value),
                '#123456',
                $created
            FROM sequence;
            """;
        scaleTagInsert.Parameters.AddWithValue(
            "$library_id",
            library.Id);
        scaleTagInsert.Parameters.AddWithValue(
            "$created",
            DateTimeOffset.UtcNow.UtcDateTime.Ticks);
        Require(
            await scaleTagInsert.ExecuteNonQueryAsync() == 9_990,
            "High-count tag fixture insert did not create the near-10k production fixture.");
    }

    var productionScaleTags =
        await repository.ListTagsAsync(
            library.Id);
    Require(
        productionScaleTags.Count > 512
        && productionScaleTags.Any(
            static tag =>
                tag.Name == "scale-tag-9989"
                && tag.Color == "#123456"),
        "Default production tag listing did not expose the near-10k production fixture.");

    var tailTagSearch =
        await repository.ListTagsAsync(
            library.Id,
            "scale-tag-9989");
    Require(
        tailTagSearch.Count == 1
        && tailTagSearch[0].Name == "scale-tag-9989",
        "DB-backed tag search could not discover a tag beyond the former 512-tag window.");

    const int fixtureCount = 2500;
    const int batchSize = 250;
    var batch = new List<AssetUpsert>(batchSize);
    var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    for (var index = 0; index < fixtureCount; index++)
    {
        batch.Add(new AssetUpsert(
            $"fixture/{index % 20:D2}/asset-{index:D6}.jpg",
            1000 + index,
            baseTime.AddSeconds(index),
            512 + index % 100,
            512 + index % 80,
            "jpeg"));

        if (batch.Count == batchSize)
        {
            await repository.UpsertAssetsAsync(library.Id, batch);
            batch.Clear();
        }
    }

    if (batch.Count > 0)
    {
        await repository.UpsertAssetsAsync(library.Id, batch);
    }

    var expectedCount = 3L + fixtureCount;
    Require(await repository.CountAssetsAsync(library.Id) == expectedCount, "Fixture insert count mismatch.");

    var publicationSummaryAssets =
        (await repository.GetAssetPageAsync(
            library.Id,
            20))
            .Items;
    Require(
        publicationSummaryAssets.Count == 20,
        "Publication summary fixture could not resolve 20 assets.");

    var largePublication =
        await repository.CreatePublicationAsync(
            library.Id,
            new PublicationCreate(
                publicationSummaryAssets
                    .Select(
                        static asset =>
                            asset.Id)
                    .ToArray(),
                "Pixiv",
                new DateTimeOffset(
                    2028,
                    1,
                    1,
                    0,
                    0,
                    0,
                    TimeSpan.Zero),
                Title:
                    "Large Publication Summary"));

    var largePublicationPage =
        await repository.ListPublicationsPageAsync(
            library.Id);
    var largePublicationSummary =
        largePublicationPage.Items.Single(
            item =>
                item.Id
                    == largePublication.Id);
    Require(
        largePublicationSummary.AssetCount == 20
        && largePublicationSummary.Assets.Count
            == LibraryRepository.PublicationSummaryAssetLimit,
        "Publication history summary did not bound snapshot materialization while preserving the full asset count.");

    var largePublicationDetail =
        await repository.GetPublicationAsync(
            library.Id,
            largePublication.Id)
        ?? throw new InvalidOperationException(
            "Large Publication detail could not be reloaded.");
    Require(
        largePublicationDetail.AssetCount == 20
        && largePublicationDetail.Assets.Count == 20,
        "Publication detail lost the immutable full asset snapshot after summary bounding.");

    var seen = new HashSet<long>();
    AssetCursor? cursor = null;
    var traversed = 0;

    do
    {
        var page = await repository.GetAssetPageAsync(library.Id, 137, cursor);
        foreach (var asset in page.Items)
        {
            Require(seen.Add(asset.Id), "Keyset pagination returned a duplicate asset.");
            traversed++;
        }

        cursor = page.NextCursor;
    }
    while (cursor is not null);

    Require(traversed == expectedCount, $"Keyset traversal returned {traversed}, expected {expectedCount}.");

    var callerThread = Environment.CurrentManagedThreadId;
    var workerThread = LibraryBackgroundExecution.RunAsync(
        _ => Task.FromResult(Environment.CurrentManagedThreadId)).GetAwaiter().GetResult();
    Require(workerThread != callerThread, "Library background boundary executed inline on the caller thread.");

    var service = new LibraryService(databasePath);
    await service.InitializeAsync();
    var servicePage = await service.GetAssetPageAsync(library.Id, 10);
    Require(servicePage.Items.Count == 10, "LibraryService background query boundary failed.");
    var servicePublicationDetail =
        await service.GetPublicationAsync(
            library.Id,
            largePublication.Id)
        ?? throw new InvalidOperationException(
            "LibraryService could not load a full Publication detail.");
    Require(
        servicePublicationDetail.Assets.Count == 20
        && servicePublicationDetail.Assets
            .Select(
                static asset =>
                    asset.SortOrder)
            .SequenceEqual(
                Enumerable.Range(0, 20)),
        "LibraryService full Publication detail did not preserve all ordered snapshot assets.");

    var previousCompletedAt = (await repository.GetLibraryAsync(library.Id))!.LastScanCompletedAtUtc;
    Directory.Delete(libraryRoot, recursive: true);

    var partialScan = await scanner.ScanAsync(library.Id);
    Require(!partialScan.Completed, "Missing library root was incorrectly marked complete.");
    Require(partialScan.Skipped > 0, "Partial scan did not report a filesystem failure.");
    Require(partialScan.FailureSamples.Count > 0, "Partial scan did not retain a bounded failure sample.");

    var partialLibrary = await repository.GetLibraryAsync(library.Id)
        ?? throw new InvalidOperationException("Library disappeared after partial scan.");
    Require(partialLibrary.ScanState == LibraryScanState.Partial, "Partial scan state was not persisted.");
    Require(
        partialLibrary.LastScanCompletedAtUtc == previousCompletedAt,
        "Partial scan destroyed the last known complete scan checkpoint.");

    LibraryDatabase.ClearPools();

    var reopenedDatabase = new LibraryDatabase(databasePath);
    await reopenedDatabase.InitializeAsync();
    var reopenedRepository = new LibraryRepository(reopenedDatabase);
    Require(
        await reopenedRepository.CountAssetsAsync(library.Id) == expectedCount,
        "Reopened database did not expose the existing asset index.");

    var reopenedMetadata =
        await reopenedRepository.GetUserMetadataAsync(
            library.Id,
            technical.Id)
        ?? throw new InvalidOperationException(
            "User metadata disappeared after database reopen.");
    Require(
        reopenedMetadata.Rating == 5
        && reopenedMetadata.Favorite
        && reopenedMetadata.StatusLabel == "candidate"
        && reopenedMetadata.ColorLabel == "blue"
        && reopenedMetadata.Notes.Contains("猫耳", StringComparison.Ordinal)
        && reopenedMetadata.Tags.Contains("推し")
        && reopenedMetadata.Tags.Contains("bulk-tag"),
        "User-owned metadata did not survive database reopen.");

    var reopenedPublication =
        await reopenedRepository.GetPublicationAsync(
            library.Id,
            publication.Id)
        ?? throw new InvalidOperationException(
            "Publication disappeared after database reopen.");
    var reopenedCreativeContext =
        await reopenedRepository.GetAssetCreativeContextAsync(
            library.Id,
            technical.Id);
    Require(
        reopenedPublication.Title == "Published Smoke"
        && reopenedPublication.Assets.Count == 2,
        "Publication detail did not survive database reopen.");
    Require(
        reopenedCreativeContext.Works.Any(
            work => work.Id == creativeWork.Id)
        && reopenedCreativeContext.GenerationGroups.Any(
            group => group.Id == creativeGroup.Id),
        "Work or Generation Group context did not survive database reopen.");
    Require(
        reopenedCreativeContext.PublicationCount >= 131
        && reopenedCreativeContext.Publications.Count
            == LibraryRepository.InspectorPublicationLimit,
        "Bounded Inspector Publication context did not survive database reopen.");

    var legacyPath = Path.Combine(tempRoot, "legacy-v1.db");
    await CreateLegacyV1DatabaseAsync(legacyPath);
    var legacyDatabase = new LibraryDatabase(legacyPath);
    await legacyDatabase.InitializeAsync();

    await using (var legacyConnection = new SqliteConnection($"Data Source={legacyPath};Pooling=False"))
    {
        await legacyConnection.OpenAsync();
        await using var migration = legacyConnection.CreateCommand();
        migration.CommandText = "SELECT MAX(version) FROM schema_migrations;";
        Require(Convert.ToInt32(await migration.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == 18, "v1 database did not migrate to v18.");

        await using var asset = legacyConnection.CreateCommand();
        asset.CommandText = "SELECT id, source_revision, width, height, observed_generation FROM assets WHERE relative_path = 'legacy.jpg';";
        await using var reader = await asset.ExecuteReaderAsync();
        Require(await reader.ReadAsync(), "Legacy asset disappeared during migration.");
        Require(reader.GetInt64(0) == 42, "Migration changed existing stable asset id.");
        Require(reader.GetInt64(1) == 1, "Migrated asset source revision was not initialized.");
        Require(reader.GetInt32(2) == 640 && reader.GetInt32(3) == 480, "Migration lost technical metadata.");
        Require(reader.GetInt64(4) == 0, "Migrated legacy asset should start outside any reconciliation generation.");

        await using var enabled = legacyConnection.CreateCommand();
        enabled.CommandText = "SELECT is_enabled FROM libraries WHERE id = 1;";
        Require(
            Convert.ToInt32(
                await enabled.ExecuteScalarAsync(),
                CultureInfo.InvariantCulture) == 1,
            "Navigation migration did not enable an existing library by default.");

        await using var publicationDefaults =
            legacyConnection.CreateCommand();
        publicationDefaults.CommandText =
            "SELECT COUNT(*) FROM publication_destinations WHERE library_id = 1;";
        Require(
            Convert.ToInt32(
                await publicationDefaults.ExecuteScalarAsync(),
                CultureInfo.InvariantCulture) == 5,
            "Publication profile migration did not seed existing libraries.");
    }

    var v8CompatPath =
        Path.Combine(
            tempRoot,
            "publication-v8-compat.db");
    var v8CompatRoot =
        Path.Combine(
            tempRoot,
            "publication-v8-library");
    Directory.CreateDirectory(v8CompatRoot);
    var v8CompatDatabase =
        new LibraryDatabase(
            v8CompatPath);
    await v8CompatDatabase.InitializeAsync();
    var v8CompatRepository =
        new LibraryRepository(
            v8CompatDatabase);
    var v8CompatLibrary =
        await v8CompatRepository.RegisterLibraryAsync(
            "Publication v8",
            v8CompatRoot);
    long v8PublicationId;
    await using (var v8Connection =
                 new SqliteConnection(
                     $"Data Source={v8CompatPath};Pooling=False"))
    {
        await v8Connection.OpenAsync();
        await using var insert =
            v8Connection.CreateCommand();
        insert.CommandText =
            """
            INSERT INTO publications(
                library_id, work_id,
                title, body, tags_snapshot,
                destination, account,
                published_at_utc_ticks,
                external_id, external_url,
                platform_metadata_json,
                created_at_utc_ticks,
                updated_at_utc_ticks)
            VALUES(
                $library_id, NULL,
                'Legacy v8 Publication',
                'legacy body',
                'legacy-tags',
                'Pixiv',
                'legacy-account',
                638950000000000000,
                'legacy-external',
                'https://example.invalid/legacy-v8',
                '{"legacy":true}',
                638950000000000000,
                638950000000000000)
            RETURNING id;
            """;
        insert.Parameters.AddWithValue(
            "$library_id",
            v8CompatLibrary.Id);
        v8PublicationId =
            Convert.ToInt64(
                await insert.ExecuteScalarAsync(),
                CultureInfo.InvariantCulture);

        await using var downgrade =
            v8Connection.CreateCommand();
        downgrade.CommandText =
            """
            DROP TABLE library_content_verification; ALTER TABLE asset_technical_metadata DROP COLUMN verified_content_identity; DROP TABLE asset_similarity_background_signature;
            DROP TABLE asset_similarity_signature;
            DROP TABLE saved_search_catalog_identity;
            DROP TABLE saved_search_override;
            DROP TABLE saved_search;
            DROP TABLE generation_search_value;
            DROP TABLE generation_search_stage;
            DROP TABLE generation_search_term;
            DROP TABLE generation_search_document;
            DROP TABLE asset_generation_metadata;
            DROP TABLE asset_exif_metadata;
            DROP TRIGGER IF EXISTS libraries_ai_publication_defaults;
            DROP TABLE publication_accounts;
            DROP TABLE publication_destinations;
            DELETE FROM schema_migrations
            WHERE version >= 9;
            """;
        await downgrade.ExecuteNonQueryAsync();
    }

    var migratedV8Database =
        new LibraryDatabase(
            v8CompatPath);
    await migratedV8Database.InitializeAsync();
    var migratedV8Repository =
        new LibraryRepository(
            migratedV8Database);
    var migratedV8Publication =
        await migratedV8Repository.GetPublicationAsync(
            v8CompatLibrary.Id,
            v8PublicationId)
        ?? throw new InvalidOperationException(
            "Existing v8 Publication disappeared during the v9 profile migration.");
    Require(
        migratedV8Publication.Title
            == "Legacy v8 Publication"
        && migratedV8Publication.Destination
            == "Pixiv"
        && migratedV8Publication.Account
            == "legacy-account"
        && (await migratedV8Repository
                .ListPublicationDestinationsAsync(
                    v8CompatLibrary.Id))
            .Count == 5,
        "v9 migration changed an existing Publication snapshot or failed to seed profiles.");

    var futurePath = Path.Combine(tempRoot, "future.db");
    await CreateFutureSchemaDatabaseAsync(futurePath);
    var futureDatabase = new LibraryDatabase(futurePath);
    try
    {
        await futureDatabase.InitializeAsync();
        throw new InvalidOperationException("Future schema was incorrectly accepted.");
    }
    catch (LibrarySchemaException)
    {
    }

    await using (var futureConnection = new SqliteConnection($"Data Source={futurePath};Pooling=False"))
    {
        await futureConnection.OpenAsync();
        await using var journal = futureConnection.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode;";
        var mode = Convert.ToString(await journal.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        Require(
            !string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase),
            "Rejected future schema was modified before fail-closed validation.");
    }

    var untrackedPath = Path.Combine(tempRoot, "untracked.db");
    await CreateUntrackedProductDatabaseAsync(untrackedPath);
    var untrackedDatabase = new LibraryDatabase(untrackedPath);
    try
    {
        await untrackedDatabase.InitializeAsync();
        throw new InvalidOperationException("Existing product tables without migration history were accepted.");
    }
    catch (LibrarySchemaException)
    {
    }



    Console.WriteLine(
        $"Library/search smoke: {expectedCount:N0} assets, metadata/FTS/CJK-bigram/filter/keyset/migration/source-revision OK");
}
finally
{
    LibraryDatabase.ClearPools();
    if (Directory.Exists(tempRoot))
    {
        Directory.Delete(tempRoot, recursive: true);
    }
}

internal static class LibrarySmokeExpected
{
    internal static readonly string[] DefaultPublicationDestinations =
        ["Pixiv", "X", "Misskey", "Bluesky", "その他"];
}
