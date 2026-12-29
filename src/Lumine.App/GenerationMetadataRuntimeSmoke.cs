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
                asset.ModifiedAtUtc.UtcDateTime.Ticks, new AssetTechnicalMetadata(8, 8, 8, 8, false, "png", identity.Value), cancellationToken: token)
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
                        if (snapshot.CompletedSweeps > 0 && snapshot.ProjectionCompletedSweeps > 0 &&
                            snapshot.ProjectionPublished >= (iteration==0?2:0))
                        {
                            Require(snapshot.Stored == (iteration == 0 ? 2 : 0) &&
                                snapshot.Deferred == 0, "AOT owner first ingest and reopen no-op");
                            Require(snapshot.ProjectionPublished==(iteration==0?2:0)&&snapshot.ProjectionDeferred==0,
                                "AOT owner first projection and reopen no-op");
                            break;
                        }
                        await Task.Delay(25, ownerDeadline.Token).ConfigureAwait(false);
                    }
                    // Verify exact cache contents, not merely worker counters.
                    var runtimeRepository = new LibraryRepository(new LibraryDatabase(runtimePaths.DatabasePath));
                    var projectionPage=await runtimeRepository.DiscoverGenerationSearchAsync(0,
                        await runtimeRepository.GetGenerationMetadataDiscoveryHorizonAsync(token).ConfigureAwait(false),token:token).ConfigureAwait(false);
                    Require(projectionPage.Completed&&projectionPage.Current==2&&projectionPage.Items.Count==0,
                        "AOT actual automatic current projection");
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
            log.Write("product-smoke", "[metadata-831-owner] automatic compact projection, cache-current reopen no-op and joined teardown passed.");

            await VerifyOverlappingOwnersAsync(root, png, resourcePolicy, token).ConfigureAwait(false);
            log.Write("product-smoke", "[metadata-827-runtime-handoff] actual overlapping runtimes, cancelled waiter, retained owner through shutdown, automatic acquisition and guarded cache passed.");
        }
        finally
        {
            LibraryDatabase.ClearPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task VerifyOverlappingOwnersAsync(string root, byte[] png,
        CoreResourcePolicy resourcePolicy, CancellationToken token)
    {
        // Separate source and catalog roots: the process-wide lease is shared,
        // but the test must not depend on concurrent mutation of one catalog.
        async Task<CoreViewerRuntime> OpenAsync(string name)
        {
            string images = Path.Combine(root, "handoff-" + name);
            Directory.CreateDirectory(images);
            await File.WriteAllBytesAsync(Path.Combine(images, "one.png"), png, token).ConfigureAwait(false);
            return await CoreViewerRuntime.OpenAsync(images,
                AppDataPaths.FromRoot(Path.Combine(root, "handoff-data-" + name)),
                resourcePolicy, cancellationToken: token).ConfigureAwait(false);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        async Task WaitForSweepAsync(CoreViewerRuntime runtime)
        {
            while (true)
            {
                var state = runtime.SnapshotGenerationIngestion();
                Require(state is { Running: true, TerminalFault: null, SliceFailures: 0 },
                    "AOT handoff owner healthy");
                if (state!.Value.CompletedSweeps > 0 && state.Value.ProjectionCompletedSweeps > 0 &&
                    state.Value.ProjectionPublished>=1) break;
                await Task.Delay(20, deadline.Token).ConfigureAwait(false);
            }
            Require(runtime.SnapshotGenerationIngestion() is
                { WaitingForOwner: false, Stored: 1, Deferred: 0, ProjectionPublished: 1, ProjectionDeferred: 0 }, "AOT handoff exact store and projection");
        }

        await using var old = await OpenAsync("old").ConfigureAwait(false);
        Require(old.TryStartGenerationIngestion(), "AOT handoff first scheduled");
        await WaitForSweepAsync(old).ConfigureAwait(false);

        await using var cancelled = await OpenAsync("cancelled").ConfigureAwait(false);
        Require(cancelled.TryStartGenerationIngestion() &&
            !cancelled.TryStartGenerationIngestion(), "AOT handoff waiting duplicate refused");
        Require(cancelled.SnapshotGenerationIngestion() is
            { Running: true, WaitingForOwner: true, Stored: 0, CompletedSweeps: 0 },
            "AOT handoff cancelled runtime waits");
        await cancelled.DisposeAsync().AsTask().WaitAsync(deadline.Token).ConfigureAwait(false);
        Require(cancelled.SnapshotGenerationIngestion() is null &&
            !cancelled.TryStartGenerationIngestion(), "AOT cancelled runtime joined and cannot restart");
        Require(old.SnapshotGenerationIngestion() is { Running: true, WaitingForOwner: false },
            "AOT cancelled waiter did not release first owner");

        await using var next = await OpenAsync("next").ConfigureAwait(false);
        Require(next.TryStartGenerationIngestion(), "AOT handoff successor scheduled");
        Require(next.SnapshotGenerationIngestion() is
            { Running: true, WaitingForOwner: true, Stored: 0, CompletedSweeps: 0, ProjectionPublished: 0 },
            "AOT successor initially waits");
        var nextPaths = AppDataPaths.FromRoot(Path.Combine(root, "handoff-data-next"));
        var nextRepository = new LibraryRepository(new LibraryDatabase(nextPaths.DatabasePath));
        var pending = await nextRepository.DiscoverGenerationMetadataAsync(0,
            await nextRepository.GetGenerationMetadataDiscoveryHorizonAsync(token).ConfigureAwait(false),
            token: token).ConfigureAwait(false);
        Require(pending.Items.Count == 1 && pending.Current == 0, "AOT waiting catalog unchanged");

        // Observe actual sync shutdown while the generation worker is already
        // joined. The callback never blocks on a worker or performs database I/O.
        int observedShutdown = 0;
        int violated = 0;
        old.ShutdownProgress = _ =>
        {
            Interlocked.Increment(ref observedShutdown);
            if (next.SnapshotGenerationIngestion() is not
                { WaitingForOwner: true, Stored: 0, CompletedSweeps: 0, ProjectionPublished: 0 })
                Interlocked.Exchange(ref violated, 1);
        };
        await old.DisposeAsync().AsTask().WaitAsync(deadline.Token).ConfigureAwait(false);
        Require(Volatile.Read(ref observedShutdown) > 0 && Volatile.Read(ref violated) == 0,
            "AOT successor stayed pending through real sync shutdown");
        Require(old.SnapshotGenerationIngestion() is null &&
            !old.TryStartGenerationIngestion(), "AOT previous runtime joined");
        await WaitForSweepAsync(next).ConfigureAwait(false);

        var result = await new GenerationMetadataCoordinator(nextRepository)
            .LoadAsync(next.Library.Id, "one.png", token).ConfigureAwait(false);
        Require(result.Status == GenerationMetadataLoadStatus.Cached &&
            result.MetadataBytesRead == 0 &&
            result.Document?.Stages.Single().SeedDecimal == "18446744073709551615",
            "AOT successor guarded cache");
        var entry = await nextRepository.GetGenerationMetadataEntryAsync(result.Document!.Source, token)
            .ConfigureAwait(false);
        Require(entry?.CacheRevision == 1 && entry.IsCompressed, "AOT handoff no duplicate write");
        foreach (string name in new[] { "old", "cancelled", "next" })
        {
            Require((await File.ReadAllBytesAsync(Path.Combine(root, "handoff-" + name, "one.png"), token)
                .ConfigureAwait(false)).SequenceEqual(png), "AOT handoff original unchanged");
        }
        await next.DisposeAsync().AsTask().WaitAsync(deadline.Token).ConfigureAwait(false);
        Require(next.SnapshotGenerationIngestion() is null && !next.TryStartGenerationIngestion(),
            "AOT successor joined");
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException("Generation metadata product smoke: " + detail);
    }
}
