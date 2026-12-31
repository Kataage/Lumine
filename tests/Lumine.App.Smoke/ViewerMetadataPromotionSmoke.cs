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
        for (var trial = 0; trial < 4; trial++)
            foreach (var name in new[] { "blocked", "ordinary-a", "ordinary-b", "queued-target", "queued-cancel" })
                File.Copy(sourcePath, Path.Combine(root, $"{trial}-{name}.png"));
        var service = new LibraryService(database);
        await service.InitializeAsync();
        var library = await service.RegisterLibraryAsync("Metadata promotion smoke", root);
        Require((await service.ScanAsync(library.Id)).Completed,
            "Promotion fixture scan incomplete.");
        var page = await service.GetAssetPageAsync(library.Id, 32);
        Require(page.Items.Count == 22, "Promotion fixture count mismatch.");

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
            var queuedAssets = page.Items.Select(ToViewerAsset).ToArray();
            // ABBA order with fresh same-byte source files. These small
            // hosted samples measure release-to-result wall time, not raw
            // COMMIT or real-library browsing speed.
            for (var trial = 0; trial < 4; trial++)
                await VerifyQueuedPromotionAsync(provider, service, library.Id, database,
                    queuedAssets, batcher, trial, trial is 1 or 2);
            Console.WriteLine("[metadata-queued-promotion] PASS matched FIFO and promoted queue ownership");
            Console.WriteLine("[metadata-promotion] PASS live foreground route and active SQLite ownership");
        }
        finally
        {
            await ViewerTechnicalMetadataBatcher.RetireForAsync(service);
        }
    }


    private static async Task VerifyQueuedPromotionAsync(
        ImageViewerThumbnailProvider provider,
        LibraryService service,
        long libraryId,
        string database,
        ViewerAsset[] assets,
        ViewerTechnicalMetadataBatcher batcher,
        int trial,
        bool promoteTarget)
    {
        ViewerAsset Asset(string name) => assets.Single(
            item => item.RelativePath == $"{trial}-{name}.png");

        var initial = batcher.Diagnostics;
        var direct = ViewerImageMetadataBridge.DirectWriteDiagnostics;
        var writes = ViewerImageMetadataBridge.MetadataPersistenceWrites;
        using var promotion = new CancellationTokenSource();
        using var cancelledPromotion = new CancellationTokenSource();
        using var cancelledRequest = new CancellationTokenSource();
        Task<ViewerThumbnail> blocked;
        Task<ViewerThumbnail> ordinaryA;
        Task<ViewerThumbnail> ordinaryB;
        Task<ViewerThumbnail> target;
        var release = Stopwatch.StartNew();
        await using (var writer = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = database,
                Pooling = false
            }.ToString()))
        {
            await writer.OpenAsync();
            using var transaction = writer.BeginTransaction();
            await using (var command = writer.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE libraries
                    SET updated_at_utc_ticks = updated_at_utc_ticks
                    WHERE id = $id;
                    """;
                command.Parameters.AddWithValue("$id", libraryId);
                Require(await command.ExecuteNonQueryAsync() == 1,
                    "Queued promotion fixture failed to hold writer.");
            }

            blocked = provider.RequestAsync(Asset("blocked"),
                ViewerThumbnailPriority.Background).AsTask();
            await WaitUntilAsync(() => batcher.HasActiveSqliteService,
                "Queued promotion fixture did not enter active SQLite service.");

            ordinaryA = provider.RequestAsync(Asset("ordinary-a"),
                ViewerThumbnailPriority.Background).AsTask();
            await WaitUntilAsync(() => batcher.Diagnostics.QueuedWrites == initial.QueuedWrites + 2,
                "First normal prefetch did not reach the queue.");
            ordinaryB = provider.RequestAsync(Asset("ordinary-b"),
                ViewerThumbnailPriority.Background).AsTask();
            await WaitUntilAsync(() => batcher.Diagnostics.QueuedWrites == initial.QueuedWrites + 3,
                "Second normal prefetch did not reach the queue.");

            target = provider.RequestPromotableBackgroundAsync(
                Asset("queued-target"), promotion.Token).AsTask();
            await WaitUntilAsync(() => batcher.Diagnostics.QueuedWrites == initial.QueuedWrites + 4,
                "Target prefetch did not reach the queue.");
            if (promoteTarget)
                promotion.Cancel();

            var cancelled = provider.RequestPromotableBackgroundAsync(
                Asset("queued-cancel"), cancelledPromotion.Token, cancelledRequest.Token).AsTask();
            await WaitUntilAsync(() => batcher.Diagnostics.QueuedWrites == initial.QueuedWrites + 5,
                "Cancellation control did not reach the queue.");
            cancelledPromotion.Cancel();
            cancelledRequest.Cancel();
            try
            {
                _ = await cancelled;
                throw new InvalidOperationException("Cancelled queued request returned success.");
            }
            catch (OperationCanceledException) when (cancelledRequest.IsCancellationRequested)
            {
            }

            Require(batcher.HasActiveSqliteService && !target.IsCompleted
                && !ordinaryA.IsCompleted && !ordinaryB.IsCompleted
                && !blocked.IsCompleted
                && batcher.Diagnostics.PromotedQueuedWrites == initial.PromotedQueuedWrites
                && ViewerImageMetadataBridge.DirectWriteDiagnostics.SuccessfulCommits == direct.SuccessfulCommits,
                "Promotion bypassed or changed an existing active SQLite owner.");

            release.Restart();
            transaction.Commit();
        }

        var visible = await target;
        var targetMs = release.Elapsed.TotalMilliseconds;
        await Task.WhenAll(blocked, ordinaryA, ordinaryB);
        await WaitUntilAsync(() => batcher.Diagnostics.CanceledBeforeWrite
            == initial.CanceledBeforeWrite + 1, "Cancelled queued entry was not retired.");

        var end = batcher.Diagnostics;
        var stored = await service.GetAssetAsync(libraryId, Asset("queued-target").RelativePath);
        var cancelledStored = await service.GetAssetAsync(libraryId, Asset("queued-cancel").RelativePath);
        Require(visible.SourceMetadata is not null
            && visible.EncodedBytes is { Length: > 0 }
            && stored?.Width == visible.SourceMetadata.Width
            && stored.Height == visible.SourceMetadata.Height
            && stored.SourceRevision == Asset("queued-target").SourceRevision
            && cancelledStored?.Width is null
            && end.QueuedWrites == initial.QueuedWrites + 5
            && end.PromotedQueuedWrites == initial.PromotedQueuedWrites + (promoteTarget ? 1 : 0)
            && end.PromotedQueueOvertakes == initial.PromotedQueueOvertakes + (promoteTarget ? 2 : 0)
            && end.SingleWriteCommits == initial.SingleWriteCommits + (promoteTarget ? 2 : 1)
            && end.CommittedBatches == initial.CommittedBatches + 1
            && end.AcceptedBatchedRows == initial.AcceptedBatchedRows + (promoteTarget ? 2 : 3)
            && end.FailedGroups == initial.FailedGroups
            && ViewerImageMetadataBridge.DirectWriteDiagnostics.SuccessfulCommits == direct.SuccessfulCommits
            && ViewerImageMetadataBridge.MetadataPersistenceWrites == writes + 4,
            "Queued promotion lost FIFO overtaking proof, cancellation, guarded metadata or one-owner commit.");
        Console.WriteLine(System.FormattableString.Invariant(
            $"[metadata-queued-promotion-sample] trial={trial} promote={promoteTarget} overtakes={end.PromotedQueueOvertakes - initial.PromotedQueueOvertakes} commits={end.SingleWriteCommits - initial.SingleWriteCommits + end.CommittedBatches - initial.CommittedBatches} cancelled=1 accepted=4 direct=0 target_after_release_ms={targetMs:F3} total_after_release_ms={release.Elapsed.TotalMilliseconds:F3}"));
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, string failure)
    {
        var deadline = Stopwatch.StartNew();
        while (!predicate() && deadline.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(10);
        Require(predicate(), failure);
    }

    private static ViewerAsset ToViewerAsset(AssetInfo asset) => new(
        asset.Id, asset.SourceRevision, asset.RelativePath, asset.FileName,
        asset.FileSize, asset.ModifiedAtUtc.UtcDateTime.Ticks,
        asset.Width, asset.Height, asset.Format, asset.SourceIdentity,
        asset.RawWidth, asset.RawHeight, asset.HasAlpha);
}
