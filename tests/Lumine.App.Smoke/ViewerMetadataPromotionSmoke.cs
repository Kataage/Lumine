using System.Diagnostics;
using Lumine.App;
using Lumine.Core;
using Lumine.Image;
using Lumine.Library;
using Lumine.Viewer;
using Microsoft.Data.Sqlite;

internal static class ViewerMetadataPromotionSmoke
{
    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    internal static async Task RunAsync(string parent, string sourcePath)
    {
        var root = Path.Combine(parent, "metadata-promotion-assets");
        var database = Path.Combine(parent, "metadata-promotion.db");
        Directory.CreateDirectory(root);
        File.Copy(sourcePath, Path.Combine(root, "promoted-before.png"));
        File.Copy(sourcePath, Path.Combine(root, "promoted-active.png"));
        File.Copy(sourcePath, Path.Combine(root, "resident-proof.png"));
        var service = new LibraryService(database);
        await service.InitializeAsync();
        var library = await service.RegisterLibraryAsync("Metadata promotion smoke", root);
        Require((await service.ScanAsync(library.Id)).Completed,
            "Promotion fixture scan incomplete.");
        var page = await service.GetAssetPageAsync(library.Id, 8);
        Require(page.Items.Count == 3, "Promotion fixture count mismatch.");

        await using var pipeline = new ThumbnailPipeline(
            new ThumbnailCache(Path.Combine(parent, "metadata-promotion-cache")),
            new ThumbnailPipelineOptions
            {
                WorkerCount = 2,
                QueueCapacity = 8,
                StorageMode = ThumbnailStorageMode.MemoryOnly
            });
        var provider = new ImageViewerThumbnailProvider(
            pipeline, root, service, library.Id);
        var batcher = ViewerTechnicalMetadataBatcher.For(service);
        try
        {
            // An encoded hit must not outrun the metadata persistence boundary.
            var residentAsset = ToViewerAsset(page.Items.Single(item => item.RelativePath == "resident-proof.png"));
            var residentSource = ViewerImageMetadataBridge.CreateThumbnailSource(residentAsset, Path.Combine(root, residentAsset.RelativePath));
            var residentWarm = await pipeline.RequestAsync(residentSource, ThumbnailProfiles.GridSmall);
            var residentMetadata = residentWarm.SourceMetadata ?? throw new InvalidOperationException("Missing resident metadata.");
            Require(!ViewerImageMetadataBridge.CanUseResidentWithoutWrite(service, library.Id, residentAsset, residentMetadata),
                "Uncommitted raster bypassed metadata durability.");
            Require(provider.TryGetResidentThumbnail(residentAsset) is null,
                "Provider without monitor accepted resident bypass.");
            _ = await provider.RequestAsync(residentAsset, ViewerThumbnailPriority.Foreground);
            Require(ViewerImageMetadataBridge.CanUseResidentWithoutWrite(service, library.Id, residentAsset, residentMetadata)
                && !ViewerImageMetadataBridge.CanUseResidentWithoutWrite(service, library.Id, residentAsset with { SourceRevision = residentAsset.SourceRevision + 1 }, residentMetadata),
                "Committed exact metadata witness did not distinguish source revision.");
            // Actual promotable prefetch request, already visible before the
            // native response. Its original Background classification must
            // not send technical metadata through the background batcher.
            var beforeAsset = ToViewerAsset(page.Items.Single(
                item => item.RelativePath == "promoted-before.png"));
            var beforeBatch = batcher.Diagnostics;
            var beforeDirect = ViewerImageMetadataBridge.DirectWriteDiagnostics;
            var beforeWrites = ViewerImageMetadataBridge.MetadataPersistenceWrites;
            using var promoteBefore = new CancellationTokenSource();
            promoteBefore.Cancel();
            var beforeResult = await provider.RequestPromotableBackgroundAsync(
                beforeAsset, promoteBefore.Token);
            var beforeStored = await service.GetAssetAsync(library.Id, beforeAsset.RelativePath);
            Require(beforeResult.SourceMetadata is not null
                && beforeResult.EncodedBytes is { Length: > 0 }
                && beforeStored?.Width == beforeResult.SourceMetadata.Width
                && beforeStored.Height == beforeResult.SourceMetadata.Height
                && FileSourceIdentityProbe.IsValid(beforeStored.SourceIdentity)
                && beforeStored.SourceRevision == beforeAsset.SourceRevision,
                "Promoted prefetch did not present and persist guarded metadata.");
            Require(batcher.Diagnostics.QueuedWrites == beforeBatch.QueuedWrites
                && ViewerImageMetadataBridge.DirectWriteDiagnostics.SuccessfulCommits
                    == beforeDirect.SuccessfulCommits + 1
                && ViewerImageMetadataBridge.MetadataPersistenceWrites == beforeWrites + 1,
                "Promoted prefetch inherited background SQLite batch admission or duplicated its commit.");
            _ = await provider.RequestPromotableBackgroundAsync(beforeAsset, promoteBefore.Token);
            Require(batcher.Diagnostics.QueuedWrites == beforeBatch.QueuedWrites
                && ViewerImageMetadataBridge.DirectWriteDiagnostics.SuccessfulCommits
                    == beforeDirect.SuccessfulCommits + 1
                && ViewerImageMetadataBridge.MetadataPersistenceWrites == beforeWrites + 1,
                "Repeated promoted prefetch wrote metadata twice.");

            // Conversely, once a background request actually owns an active
            // SQLite commit, promotion cannot steal its write and launch a
            // duplicate direct write. Block a real WAL writer to make this
            // ownership boundary observable without a timing assertion.
            var activeAsset = ToViewerAsset(page.Items.Single(
                item => item.RelativePath == "promoted-active.png"));
            var activeBatch = batcher.Diagnostics;
            var activeDirect = ViewerImageMetadataBridge.DirectWriteDiagnostics;
            var activeWrites = ViewerImageMetadataBridge.MetadataPersistenceWrites;
            using var promoteActive = new CancellationTokenSource();
            Task<ViewerThumbnail> pending;
            await using (var writer = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = database,
                    Pooling = false
                }.ToString()))
            {
                await writer.OpenAsync();
                using var holding = writer.BeginTransaction();
                await using (var command = writer.CreateCommand())
                {
                    command.Transaction = holding;
                    command.CommandText = """
                        UPDATE libraries
                        SET updated_at_utc_ticks = updated_at_utc_ticks
                        WHERE id = $id;
                        """;
                    command.Parameters.AddWithValue("$id", library.Id);
                    Require(await command.ExecuteNonQueryAsync() == 1,
                        "Promotion smoke failed to hold writer.");
                }

                pending = provider.RequestPromotableBackgroundAsync(
                    activeAsset, promoteActive.Token).AsTask();
                var deadline = Stopwatch.StartNew();
                while (!batcher.HasActiveSqliteService
                       && deadline.Elapsed < TimeSpan.FromSeconds(5))
                    await Task.Delay(10);
                Require(batcher.HasActiveSqliteService,
                    "Promotion fixture did not enter actual SQLite service.");
                promoteActive.Cancel();
                Require(!pending.IsCompleted
                    && ViewerImageMetadataBridge.DirectWriteDiagnostics.SuccessfulCommits
                        == activeDirect.SuccessfulCommits,
                    "Late promotion escaped the active SQLite ownership boundary.");
                holding.Commit();
            }
            var activeResult = await pending;
            var activeStored = await service.GetAssetAsync(library.Id, activeAsset.RelativePath);
            Require(activeResult.SourceMetadata is not null
                && activeResult.EncodedBytes is { Length: > 0 }
                && activeStored?.Width == activeResult.SourceMetadata.Width
                && activeStored.Height == activeResult.SourceMetadata.Height
                && FileSourceIdentityProbe.IsValid(activeStored.SourceIdentity)
                && activeStored.SourceRevision == activeAsset.SourceRevision
                && batcher.Diagnostics.QueuedWrites == activeBatch.QueuedWrites + 1
                && batcher.Diagnostics.SingleWriteCommits == activeBatch.SingleWriteCommits + 1
                && ViewerImageMetadataBridge.DirectWriteDiagnostics.SuccessfulCommits
                    == activeDirect.SuccessfulCommits
                && ViewerImageMetadataBridge.MetadataPersistenceWrites == activeWrites + 1,
                "Promotion after active write lost guarded metadata or duplicated commit ownership.");
            Console.WriteLine("[metadata-promotion] PASS live foreground route and active SQLite ownership");
        }
        finally
        {
            await ViewerTechnicalMetadataBatcher.RetireForAsync(service);
        }
        await VerifyWatchedResidentAsync(parent, sourcePath);
    }

    private static async Task VerifyWatchedResidentAsync(string parent, string sourcePath)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(parent, "resident-watched-assets");
        Directory.CreateDirectory(root);
        File.Copy(sourcePath, Path.Combine(root, "warm.png"));
        var service = new LibraryService(Path.Combine(parent, "resident-watched.db"));
        await service.InitializeAsync();
        var library = await service.RegisterLibraryAsync("Resident watched smoke", root);
        await using var sync = await service.StartWindowsSyncAsync(library.Id);
        Require(sync.CanReuseSessionObservation, "Watched resident fixture did not establish live observation.");
        var item = await service.GetAssetAsync(library.Id, "warm.png")
            ?? throw new InvalidOperationException("Watched fixture missing.");
        var asset = ToViewerAsset(item);
        await using var pipeline = new ThumbnailPipeline(
            new ThumbnailCache(Path.Combine(parent, "resident-watched-cache")),
            new ThumbnailPipelineOptions
            {
                WorkerCount = 2, QueueCapacity = 8, StorageMode = ThumbnailStorageMode.MemoryOnly,
                MemoryObservationEpoch = () => sync.ContentObservationEpoch,
                CanReuseSessionObservation = () => sync.CanReuseSessionObservation
            });
        var provider = new ImageViewerThumbnailProvider(pipeline, root, service, library.Id, sync);
        try
        {
            var source = ViewerImageMetadataBridge.CreateThumbnailSource(asset, Path.Combine(root, "warm.png"));
            var raster = await pipeline.RequestAsync(source, ThumbnailProfiles.GridSmall);
            Require(provider.TryGetResidentThumbnail(asset) is null, "Watched uncommitted raster bypassed DB guard.");
            var committed = await provider.RequestAsync(asset, ViewerThumbnailPriority.Foreground);
            var before = pipeline.Diagnostics;
            var beforeWrites = ViewerImageMetadataBridge.MetadataPersistenceWrites;
            var hit = provider.TryGetResidentThumbnail(asset);
            Require(hit is { EncodedBytes.Length: > 0 }
                && hit.EncodedBytes.AsSpan().SequenceEqual(raster.EncodedBytes)
                && hit.CacheKey == committed.CacheKey,
                "Watched exact committed resident did not return exact raster.");
            Require(provider.TryGetResidentThumbnail(asset with { RelativePath = "not-observed.png" }) is null
                && provider.TryGetResidentThumbnail(asset with { SourceRevision = asset.SourceRevision + 1 }) is null,
                "Watched resident accepted alternate path or revision.");
            var after = pipeline.Diagnostics;
            Require(before.SourceOpens == after.SourceOpens && before.MetadataBytesHashed == after.MetadataBytesHashed
                && before.Generated == after.Generated && beforeWrites == ViewerImageMetadataBridge.MetadataPersistenceWrites,
                "Watched resident probe opened, hashed, generated or committed metadata.");
            Console.WriteLine("[resident-watched] PASS actual monitor, exact committed metadata, bytes, negative path/revision, no source/DB work");
        }
        finally
        {
            await ViewerTechnicalMetadataBatcher.RetireForAsync(service);
        }
    }

    private static ViewerAsset ToViewerAsset(AssetInfo asset) => new(
        asset.Id, asset.SourceRevision, asset.RelativePath, asset.FileName,
        asset.FileSize, asset.ModifiedAtUtc.UtcDateTime.Ticks,
        asset.Width, asset.Height, asset.Format, asset.SourceIdentity,
        asset.RawWidth, asset.RawHeight, asset.HasAlpha);
}
