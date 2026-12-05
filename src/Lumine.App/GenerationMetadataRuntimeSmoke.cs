using Lumine.Core;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

namespace Lumine.App;

// Explicit --product-smoke only. The temporary catalog is separate from the caller's
// library and app data. This executes the actual compiled App -> Image -> Library path.
internal static class GenerationMetadataRuntimeSmoke
{
    internal static async Task RunAsync(AppEventLog log, CoreResourcePolicy resourcePolicy, CancellationToken token)
    {
        string root = Path.Combine(Path.GetTempPath(), "lumine-metadata-aot-" + Guid.NewGuid().ToString("N"));
        string libraryPath = Path.Combine(root, "images");
        string dbPath = Path.Combine(root, "catalog", "library.db");
        Directory.CreateDirectory(libraryPath);
        try
        {
            log.Write("product-smoke", "Generation metadata NativeAOT smoke starting.");
            var database = new LibraryDatabase(dbPath);
            await database.InitializeAsync(token).ConfigureAwait(false);
            var repository = new LibraryRepository(database);
            var library = await repository.RegisterLibraryAsync("NativeAOT generation fixture", libraryPath, token).ConfigureAwait(false);
            // Codec-valid #818 standard.png synthetic fixture (8x8, compressed iTXt).
            const string relative = "fixture.png";
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAimlUWHRwYXJhbWV0ZXJzAAEAAAB4nHs2femzOWterJqno1CQX1RSlJhZwuWXmp5YklmWqlBQlJ9bUGKlkJRTWsQVXJJaUGylYGSqoxCcmFuQk1pkpeBaCqR0FJzd3BWKkxNzUq0UzIGyqakpVgqGFiYmZuYmJgbmxuYGlqamhmaGIJ2ZVUBFFhUWAOCRJ91BXAbqAAAAFElEQVR4nGNMMeJiwAaYsIoOWgkAgyIAsJ2y/WAAAAAASUVORK5CYII=");
            string path = Path.Combine(libraryPath, relative);
            await File.WriteAllBytesAsync(path, png, token).ConfigureAwait(false);
            var info = new FileInfo(path);
            await repository.UpsertAssetsAsync(library.Id, [new AssetUpsert(relative, info.Length, new DateTimeOffset(info.LastWriteTimeUtc))], token).ConfigureAwait(false);
            var asset = await repository.GetAssetAsync(library.Id, relative, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("NativeAOT fixture not indexed.");
            FileSourceIdentity identity;
            using (var guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                identity = FileSourceIdentityProbe.ReadFast(guard, token)
                    ?? throw new InvalidOperationException("NativeAOT fixture requires local fast identity.");
                Require(identity.IsFastIdentity && identity.BytesHashed == 0, "fast-only identity");
            }
            Require(await repository.UpdateTechnicalMetadataAsync(library.Id, asset.Id, asset.SourceRevision, asset.FileSize,
                asset.ModifiedAtUtc.UtcDateTime.Ticks, new AssetTechnicalMetadata(8, 8, 8, 8, false, "png", identity.Value), token)
                .ConfigureAwait(false), "technical stamp");
            var stamp = new SourceStamp(library.Id, asset.Id, asset.SourceRevision, asset.FileSize,
                asset.ModifiedAtUtc.UtcDateTime.Ticks, identity.Value);
            var coordinator = new GenerationMetadataCoordinator(repository);
            var stored = await coordinator.LoadAsync(library.Id, relative, token).ConfigureAwait(false);
            Require(stored.Status == GenerationMetadataLoadStatus.Stored && stored.MetadataBytesRead > 0 &&
                stored.Document?.Status == MetadataStatus.Recognized, "actual AOT extraction and storage");
            var first = await repository.GetGenerationMetadataEntryAsync(stamp, token).ConfigureAwait(false);
            Require(first?.CacheRevision == 1 && first.IsCompressed && first.Document.Stages.Single().SeedDecimal == "18446744073709551615" &&
                first.Document.RawText.Single().Text.Contains("日本語", StringComparison.Ordinal), "AOT JSON roundtrip");
            var refreshed = await coordinator.RefreshAsync(library.Id, relative, token).ConfigureAwait(false);
            Require(refreshed.Status == GenerationMetadataLoadStatus.Refreshed && refreshed.MetadataBytesRead > 0, "AOT refresh");
            var second = await repository.GetGenerationMetadataEntryAsync(stamp, token).ConfigureAwait(false);
            Require(second?.CacheRevision == 2 && second.IsCompressed, "AOT compressed refresh");
            // New DB/repository instances and closed pools, not a process restart.
            LibraryDatabase.ClearPools();
            database = new LibraryDatabase(dbPath);
            await database.InitializeAsync(token).ConfigureAwait(false);
            repository = new LibraryRepository(database);
            coordinator = new GenerationMetadataCoordinator(repository);
            var cached = await coordinator.LoadAsync(library.Id, relative, token).ConfigureAwait(false);
            Require(cached.Status == GenerationMetadataLoadStatus.Cached && cached.MetadataBytesRead == 0 &&
                cached.Document?.Stages.Single().SeedDecimal == "18446744073709551615", "AOT reopen and cached read");
            var reopened = await repository.GetGenerationMetadataEntryAsync(stamp, token).ConfigureAwait(false);
            Require(reopened?.CacheRevision == 2 && reopened.IsCompressed, "AOT persisted compressed refresh token");
            Require((await File.ReadAllBytesAsync(path, token).ConfigureAwait(false)).SequenceEqual(png), "original unchanged");
            log.Write("product-smoke", "[metadata-821-aot] actual product extraction, SQLite JSON roundtrip, refresh, reopen and cache passed.");
            log.Write("product-smoke", "[metadata-823-aot] default compressed storage, refresh and cache reopen passed.");

            // Actual NativeAOT worker lifetime, using the same reopened catalog.
            // No technical probe or thumbnail generation for this new fixture.
            const string unvisited = "unvisited.png";
            string unvisitedPath = Path.Combine(libraryPath, unvisited);
            await File.WriteAllBytesAsync(unvisitedPath, png, token).ConfigureAwait(false);
            var unvisitedInfo = new FileInfo(unvisitedPath);
            await repository.UpsertAssetsAsync(library.Id,
                [new AssetUpsert(unvisited, unvisitedInfo.Length, new DateTimeOffset(unvisitedInfo.LastWriteTimeUtc))], token)
                .ConfigureAwait(false);
            var unvisitedAsset = await repository.GetAssetAsync(library.Id, unvisited, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("NativeAOT unvisited asset missing.");
            var pump = new GenerationMetadataIngestionPump(repository, coordinator);
            var firstPause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int allow = 0;
            var worker = new GenerationMetadataIngestionWorker(pump, () =>
            {
                if (Volatile.Read(ref allow) != 0) return true;
                firstPause.TrySetResult();
                return false;
            });
            await using (worker)
            {
                await firstPause.Task.WaitAsync(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                Require(worker.Stored == 0 && worker.CompletedSweeps == 0, "AOT worker foreground pause");
                Volatile.Write(ref allow, 1);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                while (worker.CompletedSweeps == 0)
                {
                    Require(!worker.Completion.IsCompleted, "AOT worker unexpectedly stopped");
                    await Task.Delay(20, deadline.Token).ConfigureAwait(false);
                }
                Require(worker.Stored == 1 && worker.Deferred == 0 && worker.SliceFailures == 0 &&
                    worker.TerminalFault is null, "AOT worker one automatic commit");
            }
            await worker.DisposeAsync().ConfigureAwait(false);
            Require(worker.Completion.IsCompletedSuccessfully, "AOT worker joined on disposal");
            var untouched = await repository.GetAssetAsync(library.Id, unvisited, token).ConfigureAwait(false);
            Require(untouched is not null && untouched.Id == unvisitedAsset.Id &&
                untouched.SourceIdentity is null && untouched.Width is null && untouched.Height is null,
                "AOT unvisited technical fields untouched");
            var independent = await coordinator.LoadAsync(library.Id, unvisited, token).ConfigureAwait(false);
            Require(independent.Status == GenerationMetadataLoadStatus.Cached && independent.MetadataBytesRead == 0 &&
                independent.Document?.Stages.Single().SeedDecimal == "18446744073709551615", "AOT independent cached read");
            Require((await repository.GetDiscoveredGenerationMetadataEntryAsync(independent.Document!.Source, unvisited, token)
                .ConfigureAwait(false))?.IsCompressed == true, "AOT worker persisted compressed cache");
            Require((await File.ReadAllBytesAsync(unvisitedPath, token).ConfigureAwait(false)).SequenceEqual(png),
                "AOT automatic source unchanged");
            log.Write("product-smoke", "[metadata-825-aot] worker foreground pause, automatic independent compressed store, cache read and joined shutdown passed.");

            // Real CoreViewerRuntime lifetime on an isolated app-data catalog,
            // not the caller's product-smoke library. Both starts must acquire
            // the same process-wide owner lease; repeated starts are refused.
            var runtimePaths = AppDataPaths.FromRoot(Path.Combine(root, "runtime-data"));
            for (int iteration = 0; iteration < 2; iteration++)
            {
                var runtime = await CoreViewerRuntime.OpenAsync(libraryPath, runtimePaths, resourcePolicy,
                    cancellationToken: token).ConfigureAwait(false);
                await using (runtime)
                {
                    Require(runtime.TryStartGenerationIngestion(), "AOT runtime owner acquired");
                    Require(!runtime.TryStartGenerationIngestion(), "AOT duplicate owner refused");
                    Require(runtime.AssetCount == 2, "AOT runtime fixture count");
                    using var ownerDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    ownerDeadline.CancelAfter(TimeSpan.FromSeconds(30));
                    if (iteration == 0)
                    {
                        // Exercise the real Runtime foreground predicate rather
                        // than the standalone worker's injected test predicate.
                        while (true)
                        {
                            runtime.MarkGenerationForegroundActivity();
                            var snapshot = runtime.SnapshotGenerationIngestion()
                                ?? throw new InvalidOperationException("Runtime ingestion owner missing.");
                            Require(snapshot.Running && snapshot.TerminalFault is null &&
                                snapshot.Stored == 0, "AOT owner input suppresses new ingestion");
                            if (snapshot.PausedSlices > 0) break;
                            await Task.Delay(50, ownerDeadline.Token).ConfigureAwait(false);
                        }
                    }
                    // Release input pressure and require the actual owner to
                    // complete an automatic sweep of its own synced catalog.
                    while (true)
                    {
                        var snapshot = runtime.SnapshotGenerationIngestion()
                            ?? throw new InvalidOperationException("Runtime ingestion owner missing.");
                        Require(snapshot.Running && snapshot.TerminalFault is null &&
                            snapshot.SliceFailures == 0, "AOT owner healthy");
                        if (snapshot.CompletedSweeps > 0)
                        {
                            Require(snapshot.Stored == (iteration == 0 ? 2 : 0) &&
                                snapshot.Deferred == 0, "AOT owner first ingest and reopen no-op");
                            break;
                        }
                        await Task.Delay(25, ownerDeadline.Token).ConfigureAwait(false);
                    }
                    // Verify exact cache contents, not merely worker counters.
                    var runtimeRepository = new LibraryRepository(new LibraryDatabase(runtimePaths.DatabasePath));
                    var runtimeCoordinator = new GenerationMetadataCoordinator(runtimeRepository);
                    foreach (string name in new[] { relative, unvisited })
                    {
                        var result = await runtimeCoordinator.LoadAsync(runtime.Library.Id, name, token).ConfigureAwait(false);
                        Require(result.Status == GenerationMetadataLoadStatus.Cached && result.MetadataBytesRead == 0 &&
                            result.Document?.Stages.Single().SeedDecimal == "18446744073709551615", "AOT owner guarded cache");
                        var entry = await runtimeRepository.GetGenerationMetadataEntryAsync(result.Document!.Source, token).ConfigureAwait(false);
                        Require(entry?.CacheRevision == 1 && entry.IsCompressed, "AOT owner no duplicate refresh");
                    }
                }
                Require(!runtime.TryStartGenerationIngestion() && runtime.SnapshotGenerationIngestion() is null,
                    "AOT disposed runtime cannot restart");
            }
            log.Write("product-smoke", "[metadata-825-owner] actual Core Viewer ownership, input pause, two automatic stores, guarded cache, joined teardown and reopen no-op passed.");
        }
        finally
        {
            LibraryDatabase.ClearPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException("Generation metadata product smoke: " + detail);
    }
}
