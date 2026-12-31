using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumine.Core;
using Lumine.Viewer;

namespace Lumine.Viewer.Smoke;

internal static class Program
{
    public static async Task Main()
    {
        if (Environment.GetEnvironmentVariable("LUMINE_VIEWER_SOURCE_ADMISSION_GATE") == "1")
        {
            await ViewerSourceAdmissionSmoke.RunAsync();
            return;
        }

        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            $"lumine-viewer-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var thumbnailPath = Path.Combine(tempRoot, "thumb.png");
        await File.WriteAllBytesAsync(
            thumbnailPath,
            Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));

        var lateIdleMode = Environment.GetEnvironmentVariable("LUMINE_LATE_IDLE_PRODUCT_GATE");
        if (lateIdleMode is not null)
        {
            try
            {
                await LateIdleNearestSmoke.RunAsync(thumbnailPath, lateIdleMode);
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            return;
        }

        var mountedBoundaryMode = Environment.GetEnvironmentVariable("LUMINE_MOUNTED_BOUNDARY_GUARD");
        if (mountedBoundaryMode is not null)
        {
            // This opt-in correctness witness runs separately from the
            // historical full-suite cancellation assertion and strict gates.
            try
            {
                await MountedBoundaryGuardProbe.RunAsync(thumbnailPath, mountedBoundaryMode);
                Console.WriteLine("Mounted mirrored boundary control OK");
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            return;
        }

        try
        {
            VerifyCoveredLookaheadEdge();
            VerifyBitmapLookaheadBoundaryHeading();
            VerifyViewportRequestPlanner();
            VerifyViewportRequestCoordinator();
            VerifyResourcePolicyMapping();
            await VerifyCursorPagingAsync();
            await VerifyBackgroundForegroundCoalescingAsync(thumbnailPath);
            await VerifyColdForegroundWorkerReservationAsync(thumbnailPath);
            await VerifyPendingBackgroundForegroundPromotionAsync(thumbnailPath);
            await VerifyAdmittedBackgroundForegroundPromotionAsync(thumbnailPath);
            await VerifyInteractivePromotionAsync(thumbnailPath);
            await VerifyRequestCoalescingAndCancellationAsync(thumbnailPath);
            await ViewerSourceAdmissionSmoke.RunAsync();
            await VerifyViewerSessionShutdownAsync(thumbnailPath);
            await VerifyHeadlessDetailSessionShutdownAsync(thumbnailPath);

            await using var headless = HeadlessUnitTestSession.StartNew(typeof(TestApplication));
            await headless.Dispatch(
                async () =>
                {
                    await ObservationEpochSmoke.RunAsync(thumbnailPath);
                    await VerifyDecodedCacheAsync(tempRoot, thumbnailPath);
                    await VerifyDecodedCacheReleaseOrderAsync(thumbnailPath);
                    await VerifyWarmCacheLeaseAsync(thumbnailPath);
                    await VerifyBoundedViewportDecodingAsync(tempRoot, thumbnailPath);
                    await VerifyDecodedCacheAsyncShutdown(
                        thumbnailPath);
                    await VerifyPrefetchStartsWhileViewportLoadsAsync(
                        thumbnailPath);
                    await VerifyIdleProgressesWithoutScrollingAsync(
                        thumbnailPath);
                    await VerifyOffscreenPrefetchSurvivesDensityChangeAsync(
                        thumbnailPath);
                    await VerifyFarSeekResumesIdlePrefetchAsync(
                        thumbnailPath);
                    await VerifyFarSeekForegroundPrecedesSpeculationAsync(
                        thumbnailPath);
                    await VerifySlowNearSourceDoesNotBlockOtherBitmapsAsync(
                        thumbnailPath);
                    await VerifyHeadlessVirtualizationCoreAsync(thumbnailPath);
                    await VerifyBrowsePresentationParityAsync(thumbnailPath);
                    await VerifyThumbnailFailureRecoveryAsync(thumbnailPath);
                    await VerifyDetailViewerAsync(thumbnailPath);
                    await VerifyDetailObserverIsolationAsync(
                        thumbnailPath);
                    await VerifyDetailSessionShutdownAsync(
                        thumbnailPath);
                    await VerifyOriginalReleaseFenceBlocksAdmissionAsync(
                        thumbnailPath);
                    await VerifyDetailSelectionCallerCancellationAsync(thumbnailPath);
                    await VerifyUnknownMetadataPromotionAsync(thumbnailPath);
                    await VerifyUnknownMetadataPromotionReversalAsync(thumbnailPath);
                    await VerifyOriginalFailureKeepsFitAsync(thumbnailPath);
                    return 0;
                },
                CancellationToken.None);

            Console.WriteLine(
                "Viewer smoke: cursor paging / bitmap bounds / cancellation / 100k virtualization OK");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void VerifyCoveredLookaheadEdge()
    {
        // Initial attachment may record an incomplete edge (1).
        // The delayed geometry snapshot already covers edge 4.
        var forward = ThumbnailViewerControl.ResolveCoveredLookaheadEdgeForSmoke(
            0, 4, 1, true, true);
        Require(forward == 4
            && ThumbnailViewerControl.ShouldRefreshViewportEdgeForSmoke(1, 4, 1, 1)
            && !ThumbnailViewerControl.ShouldRefreshViewportEdgeForSmoke(1, 4, forward.GetValueOrDefault(), 1)
            && ThumbnailViewerControl.ShouldRefreshViewportEdgeForSmoke(1, 5, forward.GetValueOrDefault(), 1),
            "Resolved forward lookahead must avoid a redundant restart without delaying actual progress.");

        var reverse = ThumbnailViewerControl.ResolveCoveredLookaheadEdgeForSmoke(
            6, 10, -1, true, true);
        Require(reverse == 6
            && !ThumbnailViewerControl.ShouldRefreshViewportEdgeForSmoke(-1, 6, reverse.GetValueOrDefault(), -1)
            && ThumbnailViewerControl.ShouldRefreshViewportEdgeForSmoke(-1, 5, reverse.GetValueOrDefault(), -1)
            && ThumbnailViewerControl.ShouldRefreshViewportEdgeForSmoke(1, 10, reverse.GetValueOrDefault(), -1),
            "Resolved reverse lookahead must still respond to actual progress and direction changes.");

        Require(ThumbnailViewerControl.ResolveCoveredLookaheadEdgeForSmoke(0, 4, 1, false, true) is null
            && ThumbnailViewerControl.ResolveCoveredLookaheadEdgeForSmoke(0, 4, 1, true, false) is null
            && ThumbnailViewerControl.ResolveCoveredLookaheadEdgeForSmoke(-1, 4, 1, true, true) is null
            && ThumbnailViewerControl.ResolveCoveredLookaheadEdgeForSmoke(4, 2, -1, true, true) is null
            && ThumbnailViewerControl.ResolveCoveredLookaheadEdgeForSmoke(0, 4, 0, true, true) is null,
            "Far-seek, stale generation, unresolved or invalid geometry must not publish an edge.");
    }

    private static void VerifyBitmapLookaheadBoundaryHeading()
    {
        const int totalRows = 10;

        static long[] Enumerate(long anchor, int heading, int skip, int count) =>
            Enumerable.Range(skip, count)
                .Select(ordinal => ThumbnailViewerControl.ResolveBitmapLookaheadRowForSmoke(
                    anchor, ordinal, heading, totalRows))
                .Where(row => row >= 0)
                .ToArray();

        // Mirror the same three visible rows at the two extremes. With
        // outward wheel intent, the valid side is the primary *and* its
        // signed step applies to near rows and the later idle continuation.
        var top = ThumbnailViewerControl.ResolveBitmapLookaheadHeadingForSmoke(
            beforeRow: -1, afterRow: 3, totalRows, direction: -1);
        var bottom = ThumbnailViewerControl.ResolveBitmapLookaheadHeadingForSmoke(
            beforeRow: 6, afterRow: 10, totalRows, direction: +1);
        var topThree = Enumerate(top.PreferredRow, top.Heading, 0, 3);
        var bottomThree = Enumerate(bottom.PreferredRow, bottom.Heading, 0, 3);
        Require(topThree.SequenceEqual([3L, 4L, 5L])
            && bottomThree.SequenceEqual([6L, 5L, 4L])
            && top.OppositeRow == -1 && bottom.OppositeRow == -1,
            $"Fallback escaped neither viewport: top={string.Join(',', topThree)} "
            + $"bottom={string.Join(',', bottomThree)}.");

        // All bounded plan widths keep the same direction and no
        // budget is transferred from the unavailable side. After the
        // unchanged near cap, idle begins at the very next valid row.
        for (var cap = 0; cap <= totalRows + 2; cap++)
        {
            var topNear = Enumerate(top.PreferredRow, top.Heading, 0, cap);
            var bottomNear = Enumerate(bottom.PreferredRow, bottom.Heading, 0, cap);
            var topIdle = Enumerate(top.PreferredRow, top.Heading, cap, totalRows);
            var bottomIdle = Enumerate(bottom.PreferredRow, bottom.Heading, cap, totalRows);
            Require(topNear.Length == Math.Min(cap, 7)
                && topNear.Concat(topIdle).SequenceEqual([3L, 4L, 5L, 6L, 7L, 8L, 9L])
                && bottomNear.Concat(bottomIdle).SequenceEqual([6L, 5L, 4L, 3L, 2L, 1L, 0L])
                && topNear.Select(row => totalRows - 1 - row).SequenceEqual(bottomNear),
                $"Boundary row planning lost ordering or ignored near cap {cap}.");
        }

        Require(ThumbnailViewerControl.ResolveBitmapLookaheadHeadingForSmoke(
                -1, 3, totalRows, +1) == (3L, -1L, +1)
            && ThumbnailViewerControl.ResolveBitmapLookaheadHeadingForSmoke(
                6, 10, totalRows, -1) == (6L, 10L, -1)
            && ThumbnailViewerControl.ResolveBitmapLookaheadHeadingForSmoke(
                2, 6, totalRows, +1) == (6L, 2L, +1)
            && ThumbnailViewerControl.ResolveBitmapLookaheadHeadingForSmoke(
                2, 6, totalRows, -1) == (2L, 6L, -1)
            && ThumbnailViewerControl.ResolveBitmapLookaheadHeadingForSmoke(
                -1, 10, totalRows, -1) == (-1L, -1L, -1)
            && ThumbnailViewerControl.ResolveBitmapLookaheadHeadingForSmoke(
                -1, 0, 0, +1) == (-1L, -1L, +1),
            "Library-interior, inward-edge, or single-viewport control changed.");
        Require(Enumerate(-1, +1, 0, 16).Length == 0
            && Enumerate(10, -1, 0, 16).Length == 0,
            "An unavailable anchor must not step back into the library.");
    }

    private static void VerifyViewportRequestPlanner()
    {
        // Test exactly the row range that would be requested by a
        // viewport-centric controller; no Avalonia control attachments
        // or variable overscan geometry may expand these ranges.
        var forward = ViewerViewportRequestPlanner.Build(
            assetCount: 10000, columns: 7,
            firstVisibleRow: 100, lastVisibleRow: 103,
            scrollDirection: 1, maxImminentAssets: 7);
        Require(
            forward.VisibleStartIndex == 700
            && forward.VisibleCount == 28
            && forward.VisibleEndExclusive == 728
            && forward.ImminentStartIndex == 728
            && forward.ImminentCount == 7
            && forward.ScrollDirection == 1,
            "Viewport planner failed to select one bounded forward row.");

        var reverse = ViewerViewportRequestPlanner.Build(
            10000, 7, 100, 103, -1, 7);
        Require(
            reverse.VisibleStartIndex == forward.VisibleStartIndex
            && reverse.VisibleCount == forward.VisibleCount
            && reverse.ImminentStartIndex == 693
            && reverse.ImminentEndExclusive == 700
            && reverse.ImminentCount == 7,
            "Viewport planner did not give reverse scrolling the prior row.");

        // #634: next-row source I/O must take scarce Background permits
        // before reverse offscreen I/O in either scroll direction.
        // In particular, forward (down) navigation used to start the
        // row-above range first, potentially occupying both permits.
        var forwardNear =
            ThumbnailViewerControl.ResolvePreferredNearSourceFirstForSmoke(
                1, beforeStart: 70, beforeCount: 7,
                afterStart: 112, afterCount: 7);
        var backwardNear =
            ThumbnailViewerControl.ResolvePreferredNearSourceFirstForSmoke(
                -1, beforeStart: 70, beforeCount: 7,
                afterStart: 112, afterCount: 7);
        var forwardAtLibraryEnd =
            ThumbnailViewerControl.ResolvePreferredNearSourceFirstForSmoke(
                1, beforeStart: 70, beforeCount: 7,
                afterStart: 0, afterCount: 0);
        Require(
            forwardNear.PreferredStart == 112
            && forwardNear.PreferredCount == 7
            && forwardNear.OppositeStart == 70
            && forwardNear.OppositeCount == 7
            && backwardNear.PreferredStart == 70
            && backwardNear.PreferredCount == 7
            && backwardNear.OppositeStart == 112
            && backwardNear.OppositeCount == 7
            && forwardAtLibraryEnd.PreferredCount == 0
            && forwardAtLibraryEnd.OppositeCount == 7,
            "The next offscreen row was not admitted before the opposite direction.");

        // Hard cap independent of the number of rows native Avalonia
        // happens to have pre-realized outside the visible range.
        var budgeted = ViewerViewportRequestPlanner.Build(
            10000, 7, 100, 103, 1, 3);
        var disabled = ViewerViewportRequestPlanner.Build(
            10000, 7, 100, 103, 1, 0);
        Require(
            budgeted.ImminentCount == 3
            && budgeted.ImminentEndExclusive == 731
            && disabled.ImminentCount == 0,
            "Viewport planner failed the explicit imminent I/O budget.");

        var first = ViewerViewportRequestPlanner.Build(
            10000, 7, 0, 3, -1, 7);
        var lastPartial = ViewerViewportRequestPlanner.Build(
            15, 7, 2, 2, 1, 7);
        var lastReverse = ViewerViewportRequestPlanner.Build(
            15, 7, 2, 2, -1, 7);
        Require(
            first.ImminentCount == 0
            && lastPartial.VisibleStartIndex == 14
            && lastPartial.VisibleCount == 1
            && lastPartial.ImminentCount == 0
            && lastReverse.ImminentStartIndex == 7
            && lastReverse.ImminentCount == 7,
            "Viewport planner crossed the first/partial-last row boundary.");

        var stale = ViewerViewportRequestPlanner.Build(
            10000, 7, 100, 2000, 1, 7);
        var missing = ViewerViewportRequestPlanner.Build(
            10000, 7, -1, -1, 1, 7);
        var empty = ViewerViewportRequestPlanner.Build(
            0, 7, 0, 0, 1, 7);
        Require(
            stale.IsEmpty && missing.IsEmpty && empty.IsEmpty,
            "Unstable virtualization geometry triggered speculative I/O.");

        // Extreme counts must not overflow count+columns-1 or the
        // end of a partial last row.
        var extremeRow = (long.MaxValue - 1) / 7;
        var extreme = ViewerViewportRequestPlanner.Build(
            long.MaxValue, 7, extremeRow, extremeRow, 1, 7);
        Require(
            extreme.VisibleCount is > 0 and <= 7
            && extreme.VisibleEndExclusive <= long.MaxValue,
            "Viewport planning overflowed near Int64 maximum asset count.");

        static void RequireArgumentThrows(Action action)
        {
            try
            {
                action();
            }
            catch (ArgumentOutOfRangeException)
            {
                return;
            }

            throw new InvalidOperationException(
                "Viewport planner accepted invalid budget or geometry parameters.");
        }

        RequireArgumentThrows(() =>
            ViewerViewportRequestPlanner.Build(-1, 7, 0, 0, 1, 7));
        RequireArgumentThrows(() =>
            ViewerViewportRequestPlanner.Build(100, 0, 0, 0, 1, 0));
        RequireArgumentThrows(() =>
            ViewerViewportRequestPlanner.Build(100, 7, 0, 0, 0, 7));
        RequireArgumentThrows(() =>
            ViewerViewportRequestPlanner.Build(100, 7, 0, 0, 1, 8));
    }

    private static void VerifyViewportRequestCoordinator()
    {
        var first = ViewerViewportRequestPlanner.Build(
            100000, 7, 100, 103, 1, 7);
        var reversed = ViewerViewportRequestPlanner.Build(
            100000, 7, 100, 103, -1, 7);
        var seek = ViewerViewportRequestPlanner.Build(
            100000, 7, 12000, 12003, -1, 7);

        var coordinator = new ViewerViewportRequestCoordinator();
        var initial = coordinator.Update(first);
        Require(
            initial.Changed && initial.Revision == 1
            && !initial.Token.IsCancellationRequested,
            "Viewport coordinator failed to admit initial bounded work.");

        // A pixel offset within the same visible rows must not restart
        // I/O or cancel a decoded soon-visible image already in flight.
        var duplicate = coordinator.Update(first);
        Require(
            !duplicate.Changed
            && duplicate.Revision == initial.Revision
            && !initial.Token.IsCancellationRequested,
            "Same viewport geometry restarted speculative I/O.");

        var reverseLease = coordinator.Update(reversed);
        Require(
            reverseLease.Changed && reverseLease.Revision == 2
            && initial.Token.IsCancellationRequested
            && !reverseLease.Token.IsCancellationRequested,
            "Direction reversal failed to cancel stale forward work.");

        var jumpLease = coordinator.Update(seek);
        Require(
            jumpLease.Changed && jumpLease.Revision == 3
            && reverseLease.Token.IsCancellationRequested
            && !jumpLease.Token.IsCancellationRequested,
            "Fast seek failed to cancel the previous viewport request.");

        var missing = coordinator.Update(
            ViewerViewportRequestPlan.Empty);
        Require(
            missing.Changed && missing.Revision == 4
            && jumpLease.Token.IsCancellationRequested
            && missing.Token.IsCancellationRequested,
            "Unknown viewport geometry did not cancel speculative I/O.");

        var stillEmpty = coordinator.Update(
            ViewerViewportRequestPlan.Empty);
        Require(
            !stillEmpty.Changed && stillEmpty.Revision == 4,
            "Repeated invalid geometry kept advancing request revisions.");

        var returned = coordinator.Update(first);
        Require(
            returned.Changed && returned.Revision == 5
            && !returned.Token.IsCancellationRequested,
            "Valid geometry did not recover after a seek transition.");

        coordinator.Dispose();
        Require(
            returned.Token.IsCancellationRequested,
            "Shutdown did not cancel the final viewport request.");

        try
        {
            coordinator.Update(first);
            throw new InvalidOperationException(
                "Viewport coordinator accepted new requests after disposal.");
        }
        catch (ObjectDisposedException)
        {
            // Correct: no resurrection of request work after teardown.
        }
    }

    private static void VerifyResourcePolicyMapping()
    {
        var policy = CoreResourcePolicy.Resolve(
            new ResourcePolicySettings
            {
                DecodedThumbnailEntryLimit = 40,
                DecodedThumbnailByteLimit = 72L * 1024 * 1024,
                DetailPreviewEntryLimit = 3,
                DetailPreviewByteLimit = 36L * 1024 * 1024,
                DetailOriginalByteLimit = 320L * 1024 * 1024
            },
            processorCount: 8);

        var viewer = ViewerOptions.FromResourcePolicy(policy);
        var detail = ViewerDetailOptions.FromResourcePolicy(policy);

        var productDefaults = new ViewerOptions();
        Require(
            Math.Abs(
                productDefaults.TileWidth
                - productDefaults.TileHeight) < 0.001,
            "Default product grid is no longer square.");
        Require(
            productDefaults.PrefetchRows >= 2
            && productDefaults.PrefetchRows <= 4
            && productDefaults.PrefetchDelay
                <= TimeSpan.FromMilliseconds(16),
            "Product lookahead lost its small bounded early-start policy.");

        Require(
            viewer.DecodedBitmapEntryLimit
                == policy.DecodedThumbnailEntryLimit
            && viewer.DecodedBitmapByteLimit
                == policy.DecodedThumbnailByteLimit,
            "Viewer resource options drifted from the Core policy.");
        Require(
            detail.PreviewDecodedEntryLimit
                == policy.DetailPreviewEntryLimit
            && detail.PreviewDecodedByteLimit
                == policy.DetailPreviewByteLimit
            && detail.OriginalDecodedByteLimit
                == policy.DetailOriginalByteLimit,
            "Detail resource options drifted from the Core policy.");
    }

    private static async Task VerifyCursorPagingAsync()
    {
        var source = new FixturePageSource(100_000);
        using var provider = new CursorPagedViewerAssetProvider(
            source,
            new ViewerOptions
            {
                MetadataPageSize = 256,
                MetadataPageCacheSize = 8,
                CursorCheckpointStride = 16,
                CursorCheckpointLimit = 32
            });

        var first = await provider.GetAssetAsync(0);
        var last = await provider.GetAssetAsync(99_999);
        var middle = await provider.GetAssetAsync(50_000);
        var back = await provider.GetAssetAsync(10);

        Require(first.Id == 1, "First cursor-paged asset mismatch.");
        Require(last.Id == 100_000, "Last cursor-paged asset mismatch.");
        Require(middle.Id == 50_001, "Middle cursor-paged asset mismatch.");
        Require(back.Id == 11, "Backward cursor-paged lookup mismatch.");

        var batchIds =
            await provider.GetAssetIdsAsync(
                new long[]
                {
                    0,
                    1,
                    255,
                    256,
                    50_000,
                    99_999
                });
        Require(
            batchIds.SequenceEqual(
                new long[]
                {
                    1,
                    2,
                    256,
                    257,
                    50_001,
                    100_000
                }),
            "Cursor-paged batch selection ID resolution lost result order or page boundaries.");

        var diagnostics = provider.Diagnostics;
        Require(diagnostics.CachedPages <= 8, "Metadata page cache exceeded hard limit.");
        Require(diagnostics.CursorCheckpoints <= 32, "Cursor checkpoint cache exceeded hard limit.");
        Require(diagnostics.PagesFetched > 0, "Cursor pager fetched no pages.");
    }

    private static async Task VerifyDecodedCacheAsync(
        string tempRoot,
        string sourceThumbnail)
    {
        using var cache = new DecodedBitmapCache(entryLimit: 4, byteLimit: 16);

        for (var index = 0; index < 12; index++)
        {
            var copy = Path.Combine(tempRoot, $"decoded-{index:D2}.png");
            File.Copy(sourceThumbnail, copy);

            using var lease = await cache.AcquireAsync(copy);
            Require(lease.Bitmap.PixelSize.Width == 1, "Decoded bitmap width mismatch.");

            var diagnostics = cache.Diagnostics;
            Require(diagnostics.EntryCount <= 4, "Decoded bitmap entry hard limit was exceeded.");
            Require(diagnostics.EstimatedBytes <= 16, "Decoded bitmap byte hard limit was exceeded.");
        }

        var pinnedPath = Path.Combine(tempRoot, "decoded-pinned.png");
        File.Copy(sourceThumbnail, pinnedPath);
        var pinned = await cache.AcquireAsync(pinnedPath);
        cache.Dispose();

        Require(
            pinned.Bitmap.PixelSize.Width == 1,
            "Cache disposal invalidated an actively leased bitmap.");

        pinned.Dispose();
        Require(
            cache.Diagnostics.EntryCount == 0
            && cache.Diagnostics.EstimatedBytes == 0,
            "Leased bitmap was not released after disposed-cache lease completion.");

        using (var memoryPayloadCache =
            new DecodedBitmapCache(
                entryLimit: 2,
                byteLimit: 16))
        {
            var encoded =
                await File.ReadAllBytesAsync(
                    sourceThumbnail);
            var thumbnail =
                new ViewerThumbnail(
                    "memory-payload-smoke",
                    string.Empty,
                    1,
                    1,
                    EncodedBytes: encoded);

            using var lease =
                await memoryPayloadCache.AcquireAsync(
                    thumbnail);

            Require(
                lease.Bitmap.PixelSize.Width == 1
                && lease.Bitmap.PixelSize.Height == 1,
                "Decoded bitmap cache could not consume an in-memory thumbnail payload.");
            Require(
                memoryPayloadCache.Diagnostics.EntryCount
                    == 1,
                "In-memory thumbnail payload was not admitted to the decoded bitmap cache.");
        }

        // A memory-led warm pass admits near rows BEFORE distant ones.
        // Without a resident-only LRU touch, the most-needed next
        // viewport becomes the oldest unleased cache entry and is
        // evicted first even though more speculative rows were warmed.
        // Model that pressure with four 1px memory thumbnails and
        // exactly three cache slots: no source request, bitmap decode
        // or extra cache entry is permitted by the promotion.
        using (var nearPriorityCache =
            new DecodedBitmapCache(entryLimit: 3, byteLimit: 12))
        {
            var encoded = await File.ReadAllBytesAsync(sourceThumbnail);
            var thumbs = Enumerable.Range(0, 4)
                .Select(index => new ViewerThumbnail(
                    $"lookahead-priority-{index}",
                    string.Empty, 1, 1,
                    EncodedBytes: encoded))
                .ToArray();
            for (var index = 0; index < 3; index++)
            {
                using var initial =
                    await nearPriorityCache.AcquireAsync(thumbs[index]);
            }

            Require(
                nearPriorityCache.Diagnostics.EntryCount == 3
                && nearPriorityCache.Diagnostics.EstimatedBytes == 12,
                "Nearest-row LRU fixture did not fill the bounded cache.");
            Require(
                ThumbnailViewerControl.PromoteResidentWarmThumbnailForSmoke(
                    nearPriorityCache, thumbs[0])
                && !ThumbnailViewerControl.PromoteResidentWarmThumbnailForSmoke(
                    nearPriorityCache, thumbs[3]),
                "Resident-only nearest lookahead promotion attempted to decode or missed a warm resident.");
            Require(
                nearPriorityCache.Diagnostics.EntryCount == 3
                && nearPriorityCache.Diagnostics.EstimatedBytes == 12,
                "Nearest-row LRU priority touch allocated a new native bitmap.");

            using (var distant = await nearPriorityCache.AcquireAsync(
                       thumbs[3]))
            {
                Require(distant.Bitmap.PixelSize.Width == 1,
                    "Distant lookahead bitmap was not admitted.");
            }

            Require(
                nearPriorityCache.TryAcquireExisting(thumbs[0], out var adjacent)
                && adjacent is not null,
                "Distant predecode evicted a promoted next-viewport bitmap.");
            adjacent!.Dispose();
            Require(
                !nearPriorityCache.TryAcquireExisting(thumbs[1], out var evicted)
                && evicted is null
                && nearPriorityCache.Diagnostics.EntryCount == 3
                && nearPriorityCache.Diagnostics.EstimatedBytes == 12,
                "Nearest-row promotion broke LRU eviction or native cache budgets.");
        }

        using (var oversizeCache = new DecodedBitmapCache(
                   entryLimit: 2,
                   byteLimit: 3))
        {
            try
            {
                using var unexpected = await oversizeCache.AcquireAsync(
                    sourceThumbnail);
                throw new InvalidOperationException(
                    "Per-bitmap byte-limit violation incorrectly entered capacity waiting.");
            }
            catch (InvalidOperationException exception)
                when (exception.Message.Contains(
                    "above cache limit",
                    StringComparison.Ordinal))
            {
            }
        }

        var pressurePaths = Enumerable.Range(0, 5)
            .Select(index =>
            {
                var path = Path.Combine(
                    tempRoot,
                    $"decoded-pressure-{index:D2}.png");
                File.Copy(sourceThumbnail, path);
                return path;
            })
            .ToArray();

        var pressureCache = new DecodedBitmapCache(
            entryLimit: 2,
            byteLimit: 8);

        var firstPinned = await pressureCache.AcquireAsync(
            pressurePaths[0]);
        var secondPinned = await pressureCache.AcquireAsync(
            pressurePaths[1]);

        var waitingForCapacity = pressureCache.AcquireAsync(
            pressurePaths[2]);
        await Task.Delay(40);

        Require(
            !waitingForCapacity.IsCompleted,
            "Fully pinned cache pressure failed immediately instead of waiting for capacity.");

        firstPinned.Dispose();

        var admittedAfterRelease = await waitingForCapacity.WaitAsync(
            TimeSpan.FromSeconds(2));
        Require(
            admittedAfterRelease.Bitmap.PixelSize.Width == 1,
            "Waiting cache admission did not recover after a lease was released.");

        using (var cancellation = new CancellationTokenSource())
        {
            var cancelledWait = pressureCache.AcquireAsync(
                pressurePaths[3],
                cancellation.Token);
            await Task.Delay(40);

            Require(
                !cancelledWait.IsCompleted,
                "Pinned-cache cancellation regression never entered capacity wait.");

            cancellation.Cancel();
            await ExpectCancellationAsync(cancelledWait);
        }

        var disposedWait = pressureCache.AcquireAsync(
            pressurePaths[4]);
        await Task.Delay(40);
        Require(
            !disposedWait.IsCompleted,
            "Pinned-cache disposal regression never entered capacity wait.");

        pressureCache.Dispose();

        try
        {
            _ = await disposedWait;
            throw new InvalidOperationException(
                "Disposed cache left a capacity waiter alive.");
        }
        catch (ObjectDisposedException)
        {
        }

        secondPinned.Dispose();
        admittedAfterRelease.Dispose();

        Require(
            pressureCache.Diagnostics.EntryCount == 0
            && pressureCache.Diagnostics.EstimatedBytes == 0,
            "Disposed pressure cache retained leased bitmap state after release.");
    }

    private static async Task VerifyDecodedCacheReleaseOrderAsync(
        string thumbnailPath)
    {
        var bytes = await File.ReadAllBytesAsync(thumbnailPath);
        ViewerThumbnail Thumb(string key) =>
            new(key, string.Empty, 1, 1, EncodedBytes: bytes);

        using var cache = new DecodedBitmapCache(3, 12);
        using var pinnedA = await cache.AcquireAsync(Thumb("release-a"));
        using var pinnedB = await cache.AcquireAsync(Thumb("release-b"));
        using (await cache.AcquireAsync(Thumb("release-c"))) { }
        pinnedA.Dispose();
        using (await cache.AcquireAsync(Thumb("release-d"))) { }
        Require(!cache.TryAcquireExisting(Thumb("release-c"), out _),
            "Release-time recency did not evict the older unleased C.");

        // Acquisition of an existing case-insensitive identity and its
        // release both make it newer than D, without decoding again.
        Require(cache.TryAcquireExisting(Thumb("RELEASE-A"), out var touched)
            && touched is not null, "Case-insensitive warm A disappeared.");
        touched!.Dispose();
        using (await cache.AcquireAsync(Thumb("release-e"))) { }
        Require(!cache.TryAcquireExisting(Thumb("release-d"), out _),
            "Warm release failed to retain the exact newer entry.");
        Require(pinnedB.Bitmap.PixelSize.Width == 1,
            "LRU eviction invalidated the still-leased entry B.");
        pinnedB.Dispose();

        using (await cache.AcquireAsync(Thumb("release-f"))) { }
        Require(!cache.TryAcquireExisting(Thumb("release-a"), out _),
            "Final release did not make B newer than A.");
        void RequireResident(string key)
        {
            Require(cache.TryAcquireExisting(Thumb(key), out var resident)
                && resident is not null, "Exact LRU resident set differs.");
            resident!.Dispose();
        }
        RequireResident("release-b");
        RequireResident("release-e");
        RequireResident("release-f");
        Require(cache.Diagnostics.EntryCount == 3
            && cache.Diagnostics.EstimatedBytes == 12,
            "LRU refactor exceeded the existing entry/byte budget.");
        Console.WriteLine("[bitmap-lru-order] pinned release order, case-insensitive touch and exact eviction PASS");
    }

    private static async Task VerifyWarmCacheLeaseAsync(string thumbnailPath)
    {
        var bytes = await File.ReadAllBytesAsync(thumbnailPath);
        var thumb = new ViewerThumbnail("warm-fast", string.Empty, 1, 1,
            EncodedBytes: bytes);
        var cache = new DecodedBitmapCache(1, 4);
        using var first = await cache.AcquireAsync(thumb);

        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            await ExpectCancellationAsync(cache.AcquireAsync(thumb, canceled.Token));
        }

        using var second = await cache.AcquireAsync(thumb);
        Require(ReferenceEquals(first.Bitmap, second.Bitmap)
            && cache.Diagnostics.EntryCount == 1
            && cache.Diagnostics.ActiveDecodes == 0,
            "Warm hit lost its resident identity or started a decode.");
        first.Dispose();
        await cache.DisposeAsync();
        Require(second.Bitmap.PixelSize.Width == 1,
            "Disposal invalidated a warm-hit lease.");
        try
        {
            using var unexpected = await cache.AcquireAsync(thumb);
            throw new InvalidOperationException("Disposed cache returned a warm lease.");
        }
        catch (ObjectDisposedException)
        {
        }
        second.Dispose();
        Require(cache.Diagnostics.EntryCount == 0 && cache.Diagnostics.EstimatedBytes == 0,
            "Warm-hit lease retained a disposed bitmap.");
        Console.WriteLine("[bitmap-warm-lease] resident identity, cancellation and disposal PASS");
    }

    private static async Task VerifyBoundedViewportDecodingAsync(
        string tempRoot,
        string sourceThumbnail)
    {
        // Reproduce the 35 attached 512px tiles / 32 MiB stall observed in
        // #634 small-scroll CI. An unscaled 512x512 RGBA tile consumes 1 MiB,
        // making the last three pinned tiles wait indefinitely for capacity.
        var source = Path.Combine(tempRoot, "viewport-512.png");
        using (var input = File.OpenRead(sourceThumbnail))
        using (var bitmap = new Bitmap(input))
        using (var scaled = bitmap.CreateScaledBitmap(
                   new PixelSize(512, 512),
                   BitmapInterpolationMode.LowQuality))
        {
            scaled.Save(source, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }

        var encoded = await File.ReadAllBytesAsync(source);
        using var cache = new DecodedBitmapCache(
            entryLimit: 64,
            byteLimit: 32L * 1024 * 1024,
            maxThumbnailDimension: 384);
        var leases = new List<DecodedBitmapLease>();

        try
        {
            for (var index = 0; index < 35; index++)
            {
                var thumbnail = new ViewerThumbnail(
                    $"viewport-{index}",
                    string.Empty,
                    512,
                    512,
                    EncodedBytes: encoded);
                var lease = await cache.AcquireAsync(thumbnail)
                    .WaitAsync(TimeSpan.FromSeconds(3));
                leases.Add(lease);
                Require(
                    lease.Bitmap.PixelSize.Width == 384
                    && lease.Bitmap.PixelSize.Height == 384,
                    "Viewer bitmap was not decoded to its bounded presentation size.");
            }

            var stats = cache.Diagnostics;
            Require(
                stats.EntryCount == 35
                && stats.EstimatedBytes <= 32L * 1024 * 1024
                && stats.ActiveDecodes == 0,
                "Viewer's mounted 35-tile viewport starved the bounded decoded cache.");
        }
        finally
        {
            foreach (var lease in leases)
            {
                lease.Dispose();
            }
        }
    }

    private static async Task VerifyDecodedCacheAsyncShutdown(
        string sourceThumbnail)
    {
        using var decodeStarted = new ManualResetEventSlim();
        var cache = new DecodedBitmapCache(
            entryLimit: 2,
            byteLimit: 16,
            decodeBitmap:
                (path, cancellationToken) =>
                {
                    decodeStarted.Set();
                    cancellationToken.WaitHandle.WaitOne();
                    cancellationToken.ThrowIfCancellationRequested();

                    using var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read);
                    return new Bitmap(stream);
                });

        var acquire = cache.AcquireAsync(sourceThumbnail);

        Require(
            decodeStarted.Wait(TimeSpan.FromSeconds(2)),
            "Async cache shutdown regression never entered decode work.");

        var dispose = cache.DisposeAsync().AsTask();
        await dispose.WaitAsync(TimeSpan.FromSeconds(2));

        try
        {
            using var unexpected = await acquire;
            throw new InvalidOperationException(
                "Cache shutdown left an active decode admitted.");
        }
        catch (ObjectDisposedException)
        {
        }

        Require(
            cache.Diagnostics.ActiveDecodes == 0,
            "DecodedBitmapCache.DisposeAsync returned before active decode drained.");
    }

    private static async Task VerifyBackgroundForegroundCoalescingAsync(
        string thumbnailPath)
    {
        var assetProvider = new DirectFixtureAssetProvider(100);
        var thumbnailProvider = new DelayedThumbnailProvider(
            thumbnailPath,
            TimeSpan.FromMilliseconds(120));

        await using var session = new ViewerSession(
            assetProvider,
            thumbnailProvider,
            new ViewerOptions
            {
                DecodedBitmapEntryLimit = 8,
                DecodedBitmapByteLimit = 8 * 1024 * 1024,
                PrefetchRows = 0
            });

        var asset = await session.GetAssetAsync(7);
        var background = session.GetThumbnailAsync(
            asset,
            ViewerThumbnailPriority.Background).AsTask();

        await thumbnailProvider.Started.WaitAsync(
            TimeSpan.FromSeconds(2));

        var foreground = session.GetThumbnailAsync(
            asset,
            ViewerThumbnailPriority.Foreground).AsTask();

        var results = await Task.WhenAll(
            background,
            foreground);

        Require(
            string.Equals(
                results[0].CacheKey,
                results[1].CacheKey,
                StringComparison.Ordinal),
            "Background-to-foreground coalescing returned different thumbnail work.");
        Require(
            session.Diagnostics.ThumbnailRequests == 1,
            "Foreground visibility restarted an existing background thumbnail request.");
        Require(
            session.Diagnostics.ThumbnailRequestsCoalesced >= 1,
            "Background-to-foreground coalescing diagnostic was not recorded.");
        Require(
            session.Diagnostics.ThumbnailRequestsCancelled == 0,
            "Background-to-foreground promotion cancelled useful in-flight work.");
        Require(
            thumbnailProvider.Cancelled == 0,
            "Thumbnail provider observed cancellation during background-to-foreground reuse.");
        Require(
            thumbnailProvider.Active == 0,
            "Background-to-foreground coalesced request did not drain.");
    }

    private static async Task VerifyColdForegroundWorkerReservationAsync(
        string thumbnailPath)
    {
        // #634 owner's 4,044-image Cold capture: a far Interactive tile
        // waited up to 2,071ms while source work used 4 native workers.
        // Simulate slow non-preemptible background reads. Background
        // admission may occupy only half the pool, leaving foreground
        // and Interactive work able to start without releasing prefetch.
        var policy = CoreResourcePolicy.Resolve(processorCount: 16);
        var options = ViewerOptions.FromResourcePolicy(policy);
        Require(
            policy.ThumbnailWorkerCount == 4
            && options.BackgroundSourceRequestLimit == 2,
            "Default Viewer background admission must reserve half of the four thumbnail workers.");

        var provider = new BackgroundCapacityThumbnailProvider(thumbnailPath);
        await using var session = new ViewerSession(
            new DirectFixtureAssetProvider(100),
            provider,
            options);

        using var abandon = new CancellationTokenSource();
        var backgroundTasks = new List<Task<ViewerThumbnail>>();
        for (var index = 0; index < 6; index++)
        {
            var asset = await session.GetAssetAsync(index);
            backgroundTasks.Add(session.GetThumbnailAsync(
                asset, ViewerThumbnailPriority.Background,
                abandon.Token).AsTask());
        }

        await provider.TwoBackgroundStarted.WaitAsync(
            TimeSpan.FromSeconds(2));
        await Task.Delay(50);
        Require(
            provider.ActiveBackground == 2
            && provider.MaxBackground == 2
            && provider.BackgroundStarted == 2,
            "Cold speculative prefetch occupied all worker slots rather than reserving foreground capacity.");

        var target = await session.GetAssetAsync(50);
        var interactive = session.GetThumbnailAsync(
            target, ViewerThumbnailPriority.Interactive).AsTask();
        await provider.InteractiveStarted.WaitAsync(TimeSpan.FromSeconds(2));
        Require(
            (await interactive).CacheKey == $"capacity-{target.Id}"
            && provider.ActiveBackground == 2,
            "Cold far-seek Interactive thumbnail waited for non-preemptible background generation.");

        // An abandoned viewport must cancel both active providers and
        // requests still waiting on background admission.
        abandon.Cancel();
        foreach (var task in backgroundTasks)
        {
            try
            {
                _ = await task.WaitAsync(TimeSpan.FromSeconds(2));
                throw new InvalidOperationException(
                    "Cancelled cold lookahead returned a finished thumbnail.");
            }
            catch (OperationCanceledException)
            {
            }
        }

        Require(
            provider.ActiveBackground == 0
            && provider.MaxBackground == 2
            && provider.BackgroundStarted == 2,
            "Cold lookahead cancellation left native source slots occupied or admitted obsolete requests.");

        provider.Release();
        var nextAsset = await session.GetAssetAsync(60);
        var next = await session.GetThumbnailAsync(
            nextAsset, ViewerThumbnailPriority.Background);
        Require(next.CacheKey == $"capacity-{nextAsset.Id}",
            "Background source admission was not available after cancellation.");
    }

    private static async Task VerifyPendingBackgroundForegroundPromotionAsync(
        string thumbnailPath)
    {
        // A pending speculative request must not trap a newly visible tile
        // behind the background source semaphore.
        var provider = new BackgroundCapacityThumbnailProvider(thumbnailPath);
        await using var session = new ViewerSession(
            new DirectFixtureAssetProvider(100),
            provider,
            new ViewerOptions
            {
                BackgroundSourceRequestLimit = 2,
                PrefetchRows = 0
            });

        using var abandon = new CancellationTokenSource();
        var firstAsset = await session.GetAssetAsync(1);
        var secondAsset = await session.GetAssetAsync(2);
        var upcomingAsset = await session.GetAssetAsync(3);
        var first = session.GetThumbnailAsync(
            firstAsset, ViewerThumbnailPriority.Background,
            abandon.Token).AsTask();
        var second = session.GetThumbnailAsync(
            secondAsset, ViewerThumbnailPriority.Background,
            abandon.Token).AsTask();

        await provider.TwoBackgroundStarted.WaitAsync(TimeSpan.FromSeconds(2));
        var background = session.GetThumbnailAsync(
            upcomingAsset, ViewerThumbnailPriority.Background,
            abandon.Token).AsTask();
        Require(
            provider.BackgroundStarted == 2 && !background.IsCompleted,
            "Admission-pressure test did not actually queue the next Background tile.");

        var foreground = session.GetThumbnailAsync(
            upcomingAsset, ViewerThumbnailPriority.Foreground).AsTask();
        await provider.ForegroundStarted.WaitAsync(TimeSpan.FromSeconds(2));
        var results = await Task.WhenAll(
            background.WaitAsync(TimeSpan.FromSeconds(2)),
            foreground.WaitAsync(TimeSpan.FromSeconds(2)));

        Require(
            results[0].CacheKey == results[1].CacheKey
            && provider.ForegroundRequests == 1
            && provider.BackgroundStarted == 2
            && session.Diagnostics.ThumbnailRequests == 3
            && session.Diagnostics.ThumbnailRequestsCoalesced >= 1,
            "A visible tile inherited a blocked Background slot or generated duplicate source work.");

        abandon.Cancel();
        foreach (var task in new[] { first, second })
        {
            try
            {
                _ = await task.WaitAsync(TimeSpan.FromSeconds(2));
                throw new InvalidOperationException(
                    "Obsolete active Background tile completed after cancellation.");
            }
            catch (OperationCanceledException)
            {
            }
        }

        Require(
            provider.ActiveBackground == 0,
            "Foreground promotion left stale source slots occupied.");
    }

    private static async Task VerifyAdmittedBackgroundForegroundPromotionAsync(
        string thumbnailPath)
    {
        var provider = new PromotionSignalThumbnailProvider(thumbnailPath);
        await using var session = new ViewerSession(
            new DirectFixtureAssetProvider(100), provider,
            new ViewerOptions { BackgroundSourceRequestLimit = 1, PrefetchRows = 0 });
        using var lookahead = new CancellationTokenSource();
        var asset = await session.GetAssetAsync(7);
        var background = session.GetThumbnailAsync(
            asset, ViewerThumbnailPriority.Background, lookahead.Token).AsTask();
        await provider.Admitted.WaitAsync(TimeSpan.FromSeconds(2));
        Require(!provider.Promoted.IsCompleted, "Unrequested promotion signal.");
        var foreground = session.GetThumbnailAsync(
            asset, ViewerThumbnailPriority.Foreground).AsTask();
        await provider.Promoted.WaitAsync(TimeSpan.FromSeconds(2));
        lookahead.Cancel();
        try
        {
            _ = await background.WaitAsync(TimeSpan.FromSeconds(2));
            throw new InvalidOperationException("Cancelled lookahead waiter returned a result.");
        }
        catch (OperationCanceledException)
        {
        }
        Require(provider.Requests == 1 && !provider.SourceCancelled,
            "Foreground promotion cancelled or restarted the admitted shared source.");
        provider.Release();
        var result = await foreground.WaitAsync(TimeSpan.FromSeconds(2));
        Require(result.CacheKey == $"promotable-{asset.Id}"
            && session.Diagnostics.ThumbnailRequests == 1
            && session.Diagnostics.ThumbnailRequestsCancelled == 0
            && session.Diagnostics.ThumbnailRequestsCoalesced == 1
            && session.Diagnostics.InFlightThumbnailRequests == 0,
            "The remaining foreground waiter lost its source or left queued state.");
        Console.WriteLine("[viewer-admitted-promotion] one source, separate promotion signal, canceled lookahead PASS");
    }

    private static async Task VerifyInteractivePromotionAsync(
        string thumbnailPath)
    {
        var assetProvider =
            new DirectFixtureAssetProvider(100);
        var thumbnailProvider =
            new PriorityGatedThumbnailProvider(
                thumbnailPath);

        await using var session =
            new ViewerSession(
                assetProvider,
                thumbnailProvider,
                new ViewerOptions
                {
                    DecodedBitmapEntryLimit = 8,
                    DecodedBitmapByteLimit =
                        8 * 1024 * 1024,
                    PrefetchRows = 0
                });

        var asset =
            await session.GetAssetAsync(11);
        var foreground =
            session.GetThumbnailAsync(
                asset,
                ViewerThumbnailPriority.Foreground)
                .AsTask();

        await thumbnailProvider.ForegroundStarted
            .WaitAsync(TimeSpan.FromSeconds(2));

        var interactive =
            session.GetThumbnailAsync(
                asset,
                ViewerThumbnailPriority.Interactive)
                .AsTask();

        await thumbnailProvider.InteractiveStarted
            .WaitAsync(TimeSpan.FromSeconds(2));

        Require(
            session.Diagnostics.ThumbnailRequests == 2,
            "Interactive selection incorrectly inherited the queued Grid request.");
        Require(
            thumbnailProvider.ForegroundRequests == 1
            && thumbnailProvider.InteractiveRequests == 1,
            "ViewerSession did not issue distinct Grid and Interactive provider requests.");

        thumbnailProvider.Release();

        var results =
            await Task.WhenAll(
                foreground,
                interactive);

        Require(
            string.Equals(
                results[0].CacheKey,
                results[1].CacheKey,
                StringComparison.Ordinal),
            "Interactive promotion changed the selected asset thumbnail identity.");
        Require(
            thumbnailProvider.Cancelled == 0,
            "Interactive promotion cancelled useful existing Grid work.");
    }

    private static async Task VerifyRequestCoalescingAndCancellationAsync(
        string thumbnailPath)
    {
        var assetProvider = new DirectFixtureAssetProvider(100);
        // Keep the provider operation cancellable and outstanding until
        // both coalesced callers explicitly cancel it. The old 250ms delay
        // could finish on a contended CI runner between Started and Cancel,
        // falsely reporting that the provider never observed cancellation.
        // This remains bounded if cancellation is broken; no indefinite hang.
        var thumbnailProvider = new DelayedThumbnailProvider(
            thumbnailPath,
            TimeSpan.FromSeconds(10));

        await using var session = new ViewerSession(
            assetProvider,
            thumbnailProvider,
            new ViewerOptions
            {
                DecodedBitmapEntryLimit = 8,
                DecodedBitmapByteLimit = 8 * 1024 * 1024,
                PrefetchRows = 0
            });

        var asset = await session.GetAssetAsync(5);
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();

        var first = session.GetThumbnailAsync(
            asset,
            ViewerThumbnailPriority.Foreground,
            firstCancellation.Token).AsTask();
        var second = session.GetThumbnailAsync(
            asset,
            ViewerThumbnailPriority.Foreground,
            secondCancellation.Token).AsTask();

        await thumbnailProvider.Started.WaitAsync(
            TimeSpan.FromSeconds(2));

        var pending = session.SnapshotInFlightRequests();
        Require(
            pending.Count == 1
            && pending[0].AssetId == asset.Id
            && pending[0].Priority == ViewerThumbnailPriority.Foreground
            && pending[0].Waiters == 2
            && pending[0].AgeMilliseconds >= 0
            && !pending[0].TaskCompleted
            && !pending[0].CancellationRequested,
            "In-flight snapshot did not attribute both coalesced foreground waiters.");

        firstCancellation.Cancel();
        secondCancellation.Cancel();

        await ExpectCancellationAsync(first);
        await ExpectCancellationAsync(second);

        for (var attempt = 0;
             attempt < 100 && session.Diagnostics.InFlightThumbnailRequests != 0;
             attempt++)
        {
            await Task.Delay(5);
        }

        var diagnostics = session.Diagnostics;
        Require(diagnostics.ThumbnailRequests == 1, "Identical visible requests were not coalesced.");
        Require(diagnostics.ThumbnailRequestsCoalesced >= 1, "Coalescing diagnostic was not recorded.");
        Require(diagnostics.ThumbnailRequestsCancelled >= 1, "Stale shared thumbnail request was not cancelled.");
        Require(diagnostics.InFlightThumbnailRequests == 0, "Cancelled thumbnail request remained in-flight.");
        Require(session.SnapshotInFlightRequests().Count == 0,
            "Cancelled shared request remained in the forensic snapshot.");
        Require(thumbnailProvider.Cancelled > 0, "Provider did not observe cancellation.");
    }

    private static async Task VerifyViewerSessionShutdownAsync(
        string thumbnailPath)
    {
        var provider = new DelayedThumbnailProvider(
            thumbnailPath,
            TimeSpan.FromMilliseconds(500));
        var session = new ViewerSession(
            new DirectFixtureAssetProvider(10),
            provider,
            new ViewerOptions
            {
                PrefetchRows = 0,
                DecodedBitmapEntryLimit = 4,
                DecodedBitmapByteLimit = 4 * 1024 * 1024
            });

        var asset = await session.GetAssetAsync(0);
        var first = session.GetThumbnailAsync(
            asset,
            ViewerThumbnailPriority.Foreground).AsTask();
        var second = session.GetThumbnailAsync(
            asset,
            ViewerThumbnailPriority.Foreground).AsTask();

        for (var attempt = 0;
             attempt < 300 && provider.Active == 0;
             attempt++)
        {
            await Task.Delay(1);
        }

        Require(
            provider.Active == 1,
            "Viewer shutdown regression never entered provider work.");

        var firstDispose = session.DisposeAsync().AsTask();
        var secondDispose = session.DisposeAsync().AsTask();
        await Task.WhenAll(firstDispose, secondDispose);

        await ExpectCancellationAsync(first);
        await ExpectCancellationAsync(second);

        Require(
            provider.Active == 0,
            "ViewerSession.DisposeAsync returned before provider work drained.");
        Require(
            session.Diagnostics.InFlightThumbnailRequests == 0,
            "ViewerSession.DisposeAsync left coalesced requests registered.");

        try
        {
            _ = await session.GetThumbnailAsync(
                asset,
                ViewerThumbnailPriority.Foreground);
            throw new InvalidOperationException(
                "Disposed ViewerSession admitted new thumbnail work.");
        }
        catch (ObjectDisposedException)
        {
        }

        var assetProvider = new DelayedAssetProvider(
            count: 4,
            delay: TimeSpan.FromMilliseconds(500));
        var assetSession = new ViewerSession(
            assetProvider,
            new ImmediateThumbnailProvider(thumbnailPath),
            new ViewerOptions
            {
                PrefetchRows = 0,
                DecodedBitmapEntryLimit = 4,
                DecodedBitmapByteLimit = 4 * 1024 * 1024
            });

        var assetLoad = assetSession.GetAssetAsync(0).AsTask();

        for (var attempt = 0;
             attempt < 300 && assetProvider.Active == 0;
             attempt++)
        {
            await Task.Delay(1);
        }

        Require(
            assetProvider.Active == 1,
            "Viewer asset shutdown regression never entered asset work.");

        var assetDisposeA =
            assetSession.DisposeAsync().AsTask();
        var assetDisposeB =
            assetSession.DisposeAsync().AsTask();

        await Task.WhenAll(
            assetDisposeA,
            assetDisposeB);
        await ExpectCancellationAsync(assetLoad);

        Require(
            assetProvider.Active == 0,
            "ViewerSession.DisposeAsync returned before active asset work drained.");
        Require(
            assetProvider.Cancelled > 0,
            "Active asset provider did not observe Viewer shutdown cancellation.");

        try
        {
            _ = await assetSession.GetAssetAsync(1);
            throw new InvalidOperationException(
                "Disposed ViewerSession admitted new asset work.");
        }
        catch (ObjectDisposedException)
        {
        }

        using var decodeStarted = new ManualResetEventSlim();
        using var decodeCancelled = new ManualResetEventSlim();
        var allowDecodeExit =
            new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);

        var shutdownCache = new DecodedBitmapCache(
            entryLimit: 2,
            byteLimit: 4 * 1024 * 1024,
            decodeBitmap:
                (path, cancellationToken) =>
                {
                    decodeStarted.Set();
                    cancellationToken.WaitHandle.WaitOne();
                    decodeCancelled.Set();
                    allowDecodeExit.Task.GetAwaiter().GetResult();
                    cancellationToken.ThrowIfCancellationRequested();

                    using var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read);
                    return new Bitmap(stream);
                });

        var cacheSession = new ViewerSession(
            new DirectFixtureAssetProvider(1),
            new ImmediateThumbnailProvider(thumbnailPath),
            new ViewerOptions
            {
                PrefetchRows = 0,
                DecodedBitmapEntryLimit = 2,
                DecodedBitmapByteLimit = 4 * 1024 * 1024
            },
            shutdownCache);

        var activeDecode =
            cacheSession.BitmapCache.AcquireAsync(thumbnailPath);

        Require(
            decodeStarted.Wait(TimeSpan.FromSeconds(2)),
            "ViewerSession cache shutdown integration never entered decode.");

        var cacheSessionDispose =
            cacheSession.DisposeAsync().AsTask();

        Require(
            decodeCancelled.Wait(TimeSpan.FromSeconds(2)),
            "ViewerSession shutdown did not cancel active bitmap decode.");
        Require(
            !cacheSessionDispose.IsCompleted,
            "ViewerSession.DisposeAsync returned before bitmap decode drained.");

        allowDecodeExit.TrySetResult();
        await cacheSessionDispose.WaitAsync(
            TimeSpan.FromSeconds(2));

        try
        {
            using var unexpected = await activeDecode;
            throw new InvalidOperationException(
                "ViewerSession shutdown admitted a cancelled bitmap decode.");
        }
        catch (ObjectDisposedException)
        {
        }

        Require(
            shutdownCache.Diagnostics.ActiveDecodes == 0,
            "ViewerSession.DisposeAsync did not drain active bitmap decode.");
    }

    private static async Task VerifyIdleProgressesWithoutScrollingAsync(
        string thumbnailPath)
    {
        // #805: prove the mounted Viewer prepares *additional* bitmap
        // rows while the physical scroll offset never changes. A planner
        // test alone cannot establish that the asynchronous path runs.
        await using var session = new ViewerSession(
            new DirectFixtureAssetProvider(1_000),
            new ImmediateThumbnailProvider(thumbnailPath),
            new ViewerOptions
            {
                TileWidth = 120,
                TileHeight = 120,
                TileSpacing = 8,
                PrefetchRows = 2,
                PrefetchDelay = TimeSpan.FromMilliseconds(1),
                DecodedBitmapEntryLimit = 512,
                DecodedBitmapByteLimit = 512L * 1024 * 1024
            });
        var viewer = new ThumbnailViewerControl(session);
        var window = new Window
        {
            Width = 900,
            Height = 600,
            Content = viewer
        };
        window.Show();
        try
        {
            for (var attempt = 0;
                 attempt < 2_000
                 && (viewer.LookaheadDiagnostics.SourcePrefetchCompleted == 0
                     || viewer.Diagnostics.ReadyTiles
                        < viewer.Diagnostics.AttachedTiles
                     || viewer.Diagnostics.AttachedTiles == 0);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                viewer.Diagnostics.AttachedTiles > 0
                && viewer.Diagnostics.ReadyTiles
                    >= viewer.Diagnostics.AttachedTiles
                && viewer.LookaheadDiagnostics.SourcePrefetchCompleted > 0,
                "Idle progressive test never completed its ordinary visible/nearby lookahead.");
            var visibleBefore = viewer.FirstVisibleAssetIndex;
            var lastBefore = viewer.LastVisibleAssetIndex;
            var scheduleBefore = viewer.LookaheadDiagnostics.Scheduled;

            // A single idle schedule must advance past the previous
            // two-viewport ceiling without another wheel or offset event.
            // Avoid multiplying visual row count by a viewport's columns.
            var firstVisibleRow = (visibleBefore ?? 0) / viewer.Columns;
            var lastVisibleRow = (lastBefore ?? 0) / viewer.Columns;
            var legacyTwoViewportRows = Math.Min(
                96L, 2L * (lastVisibleRow - firstVisibleRow + 1));
            for (var attempt = 0;
                 attempt < 4_500
                 && viewer.IdleProgressiveRowsPreparedForSmoke
                    <= legacyTwoViewportRows;
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                viewer.IdleProgressiveRowsPreparedForSmoke
                    > legacyTwoViewportRows
                && viewer.FirstVisibleAssetIndex == visibleBefore
                && viewer.LastVisibleAssetIndex == lastBefore
                && viewer.LookaheadDiagnostics.Scheduled == scheduleBefore,
                "Idle progressive prefetch stopped at the legacy two-viewport ceiling or unexpectedly changed the viewport.");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task VerifyOffscreenPrefetchSurvivesDensityChangeAsync(
        string thumbnailPath)
    {
        // #634 owner: visible tiles appear to be the only loaded tiles,
        // especially after changing the Grid display size. Inspect the
        // predecoded offscreen DESCRIPTOR, not just a queued Prefetch task.
        // Keep native bounds and priority semantics unchanged.
        await using var session = new ViewerSession(
            new DirectFixtureAssetProvider(1_000),
            new DelayedThumbnailProvider(
                thumbnailPath, TimeSpan.FromMilliseconds(35)),
            new ViewerOptions
            {
                TileWidth = 120,
                TileHeight = 120,
                TileSpacing = 8,
                PrefetchRows = 2,
                PrefetchDelay = TimeSpan.FromMilliseconds(1),
                DecodedBitmapEntryLimit = 512,
                DecodedBitmapByteLimit = 512L * 1024 * 1024
            });
        var viewer = new ThumbnailViewerControl(session);
        var window = new Window
        {
            Width = 900,
            Height = 600,
            Content = viewer
        };
        window.Show();
        try
        {
            for (var attempt = 0;
                 attempt < 2_000
                 && (viewer.Diagnostics.AttachedTiles == 0
                     || viewer.Diagnostics.ReadyTiles
                        < viewer.Diagnostics.AttachedTiles);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                viewer.Diagnostics.AttachedTiles > 0,
                "Offscreen density smoke did not mount its initial tiles.");

            foreach (var density in new[] { 0, 2, 1 })
            {
                var scheduledBefore = viewer.LookaheadDiagnostics.Scheduled;
                viewer.SetLayout(ViewerLayoutMode.Grid, density);

                for (var attempt = 0;
                     attempt < 2_000
                     && (viewer.Diagnostics.ReadyTiles == 0
                         || viewer.LastVisibleAssetIndex is null);
                     attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(1);
                }

                Require(
                    viewer.Diagnostics.ReadyTiles > 0
                    && viewer.LastVisibleAssetIndex is not null,
                    $"Grid density {density} did not mount its visible tiles.");

                var offscreenRow = (viewer.LastVisibleAssetIndex!.Value
                    / viewer.Columns) + 1;
                var offscreenAsset = offscreenRow * viewer.Columns;
                Require(
                    offscreenAsset < viewer.AssetCount,
                    "Offscreen density smoke needs another row.");

                for (var attempt = 0;
                     attempt < 3_000
                     && !viewer.IsAssetWarmForSmoke(offscreenAsset);
                     attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(1);
                }

                Require(
                    viewer.IsAssetWarmForSmoke(offscreenAsset),
                    $"Grid density {density} prepared only visible tiles; "
                    + $"next offscreen asset {offscreenAsset} was not warm. "
                    + $"lookahead={viewer.LookaheadDiagnostics}");
                Require(
                    viewer.LookaheadDiagnostics.Scheduled > scheduledBefore,
                    $"Grid density {density} did not restart offscreen lookahead.");
            }
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task VerifyFarSeekResumesIdlePrefetchAsync(
        string thumbnailPath)
    {
        // A far jump must *not* spend background workers on the old page.
        // Once the destination is visible, its offscreen rows should then
        // continue warming without any second scroll gesture.
        await using var session = new ViewerSession(
            new DirectFixtureAssetProvider(1_000),
            new ImmediateThumbnailProvider(thumbnailPath),
            new ViewerOptions
            {
                TileWidth = 120,
                TileHeight = 120,
                TileSpacing = 8,
                PrefetchRows = 2,
                PrefetchDelay = TimeSpan.FromMilliseconds(1),
                DecodedBitmapEntryLimit = 512,
                DecodedBitmapByteLimit = 512L * 1024 * 1024
            });
        var viewer = new ThumbnailViewerControl(session);
        var window = new Window
        {
            Width = 900,
            Height = 600,
            Content = viewer
        };
        window.Show();
        try
        {
            for (var attempt = 0;
                 attempt < 2_000
                 && (viewer.Diagnostics.AttachedTiles == 0
                     || viewer.Diagnostics.ReadyTiles
                        < viewer.Diagnostics.AttachedTiles);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            const long targetIndex = 800;
            viewer.ScrollToAsset(targetIndex);
            for (var attempt = 0;
                 attempt < 2_000
                 && (!viewer.IsAssetReady(targetIndex)
                     || viewer.LastVisibleAssetIndex is null
                     || viewer.LastVisibleAssetIndex < targetIndex);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                viewer.IsAssetReady(targetIndex)
                && viewer.LastVisibleAssetIndex >= targetIndex,
                "Far seek did not present the requested visible target before background continuation.");

            // Far-seek near-lookahead warms at most two rows. A third
            // *offscreen* row becomes warm only if idle continuation
            // resumes at this destination.
            var targetRow = (viewer.LastVisibleAssetIndex ?? targetIndex)
                / viewer.Columns + 3;
            var offscreenIndex = targetRow * viewer.Columns;
            Require(
                offscreenIndex < viewer.AssetCount,
                "Far-seek smoke needs a destination with a later offscreen row.");

            for (var attempt = 0;
                 attempt < 4_500
                 && !viewer.IsAssetWarmForSmoke(offscreenIndex);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                viewer.IsAssetWarmForSmoke(offscreenIndex),
                "After a large jump, idle lookahead did not prepare a farther row from the NEW viewport.");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task VerifyPrefetchStartsWhileViewportLoadsAsync(
        string thumbnailPath)
    {
        // Gate visible tile requests to make the original regression
        // deterministic. Neighbor rows must start prefetching before
        // the initial viewport has finished loading.
        var provider =
            new GatedPriorityThumbnailProvider(
                thumbnailPath);
        await using var session =
            new ViewerSession(
                new DirectFixtureAssetProvider(1_000),
                provider,
                new ViewerOptions
                {
                    TileWidth = 120,
                    TileHeight = 120,
                    TileSpacing = 8,
                    PrefetchRows = 2,
                    PrefetchDelay =
                        TimeSpan.FromMilliseconds(1),
                    DecodedBitmapEntryLimit = 64,
                    DecodedBitmapByteLimit =
                        32L * 1024 * 1024
                });

        var viewer =
            new ThumbnailViewerControl(session);
        var window =
            new Window
            {
                Width = 900,
                Height = 600,
                Content = viewer
            };

        window.Show();

        for (var attempt = 0;
             attempt < 750
             && (provider.ForegroundRequests == 0
                 || provider.BackgroundRequests == 0);
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            provider.ForegroundRequests > 0,
            "Lookahead smoke never started visible foreground work.");
        Require(
            viewer.Diagnostics.AttachedTiles > 0
            && viewer.Diagnostics.ReadyTiles
                < viewer.Diagnostics.AttachedTiles,
            "Lookahead smoke did not keep visible tiles in flight.");
        Require(
            provider.BackgroundRequests > 0,
            "Lookahead did not start before the viewport finished loading. A short scroll would expose an unloaded thumbnail strip.");

        provider.ReleaseForeground();

        for (var attempt = 0;
             attempt < 1_000
             && (viewer.Diagnostics.AttachedTiles == 0
                 || viewer.Diagnostics.ReadyTiles
                    < viewer.Diagnostics.AttachedTiles);
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            viewer.Diagnostics.AttachedTiles > 0
            && viewer.Diagnostics.ReadyTiles
                >= viewer.Diagnostics.AttachedTiles,
            "Visible tile readiness regressed after background lookahead.");

        // Next-row predecode must run only after the foreground
        // viewport is ready, then return a bitmap immediately when
        // a small scroll realizes the prefetched row.
        var nextRowIndex =
            ((viewer.LastVisibleAssetIndex ?? 0)
                / viewer.Columns + 1) * viewer.Columns;
        Require(
            nextRowIndex < viewer.AssetCount,
            "Lookahead smoke needs a truly offscreen next row.");

        for (var attempt = 0;
             attempt < 500
             && !viewer.IsAssetWarmForSmoke(nextRowIndex);
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        var warmState = viewer.LookaheadDiagnostics;
        Require(
            viewer.IsAssetWarmForSmoke(nextRowIndex),
            $"Decoded bitmap was not prepared for the next offscreen row: "
            + $"firstRealized={viewer.FirstRealizedAssetIndex}, "
            + $"firstVisible={viewer.FirstVisibleAssetIndex}, "
            + $"lastVisible={viewer.LastVisibleAssetIndex}, "
            + $"rows={viewer.RealizedRowCount}, target={nextRowIndex}, "
            + $"lookaheadScheduled={warmState.Scheduled}, "
            + $"cancelled={warmState.CancelledBeforeCompletion}, "
            + $"sourceComplete={warmState.SourcePrefetchCompleted}, "
            + $"predecodeEligible={warmState.EligibleForPredecode}, "
            + $"predecoded={warmState.BitmapsPredecoded}, "
            + $"lastScheduledRow={warmState.LastScheduledRow}, "
            + $"lastPredecodeIndex={warmState.LastPredecodeStartIndex}, "
            + $"direction={warmState.LastScheduledDirection}.");

        // A nearest-row Bitmap deliberately becomes ready BEFORE distant
        // source prefetch completes (PR #645). Assert those stages
        // independently rather than introducing a timing race here.
        var warmDiagnostics = viewer.LookaheadDiagnostics;
        Require(
            warmDiagnostics.Scheduled > 0
            && warmDiagnostics.EligibleForPredecode > 0
            && warmDiagnostics.BitmapsPredecoded > 0
            && warmDiagnostics.LastPredecodeStartIndex >= 0,
            "Lookahead did not record eligible nearest-row Bitmap predecode: "
            + $"scheduled={warmDiagnostics.Scheduled}, "
            + $"sources={warmDiagnostics.SourcePrefetchCompleted}, "
            + $"eligible={warmDiagnostics.EligibleForPredecode}, "
            + $"decoded={warmDiagnostics.BitmapsPredecoded}, "
            + $"last={warmDiagnostics.LastPredecodeStartIndex}.");

        // During an idle viewport, the remaining far source requests
        // must still finish. Check separately after near-row readiness.
        for (var attempt = 0;
             attempt < 500
             && viewer.LookaheadDiagnostics.SourcePrefetchCompleted == 0;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        var completedLookahead = viewer.LookaheadDiagnostics;
        Require(
            completedLookahead.SourcePrefetchCompleted > 0,
            "Adjacent Bitmap was ready but full source prefetch never "
            + $"completed in an idle viewport: scheduled={completedLookahead.Scheduled}, "
            + $"cancelled={completedLookahead.CancelledBeforeCompletion}, "
            + $"eligible={completedLookahead.EligibleForPredecode}, "
            + $"predecoded={completedLookahead.BitmapsPredecoded}.");


        var warmHitsBeforeForward = viewer.WarmTileHitCountForSmoke;
        viewer.ScrollToAsset(nextRowIndex);
        for (var attempt = 0;
             attempt < 150
             && !viewer.IsAssetReady(nextRowIndex);
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            viewer.IsAssetReady(nextRowIndex)
            && viewer.WarmTileHitCountForSmoke
                > warmHitsBeforeForward,
            "Small scroll failed to reuse an already decoded next-row thumbnail.");

        // A virtualized row can attach inside the viewport or even
        // beyond it. Both warm-up targets must be outside the actual
        // visible range, independently of the last offset direction.
        var offscreenRows =
            ThumbnailViewerControl.ResolveOffscreenLookaheadRowsForSmoke(
                attachedRow: 736, firstVisibleRow: 733,
                lastVisibleRow: 736);
        var startRows =
            ThumbnailViewerControl.ResolveOffscreenLookaheadRowsForSmoke(
                attachedRow: 0, firstVisibleRow: 0,
                lastVisibleRow: 4);
        var prelayoutRows =
            ThumbnailViewerControl.ResolveOffscreenLookaheadRowsForSmoke(
                attachedRow: 20, firstVisibleRow: -1,
                lastVisibleRow: -1);
        Require(
            offscreenRows.BeforeRow == 732
            && offscreenRows.AfterRow == 737
            && startRows.BeforeRow == -1
            && startRows.AfterRow == 5
            && prelayoutRows.BeforeRow == 19
            && prelayoutRows.AfterRow == 21,
            "Lookahead prepared an in-viewport row rather than the adjacent offscreen boundary.");

        // With two prefetched rows per side, the nearest row must be
        // queued first while the original source-request set stays exact.
        // For reverse the nearest row is at the TAIL of the source range.
        var ahead = ThumbnailViewerControl.SplitLookaheadRangeForSmoke(
            startIndex: 112, count: 21, columns: 7,
            beforeViewport: false);
        var behind = ThumbnailViewerControl.SplitLookaheadRangeForSmoke(
            startIndex: 84, count: 21, columns: 7,
            beforeViewport: true);
        var single = ThumbnailViewerControl.SplitLookaheadRangeForSmoke(
            startIndex: 7, count: 7, columns: 7,
            beforeViewport: true);
        var empty = ThumbnailViewerControl.SplitLookaheadRangeForSmoke(
            startIndex: 0, count: 0, columns: 7,
            beforeViewport: false);
        Require(
            ahead.NearStart == 112 && ahead.NearCount == 7
            && ahead.FarStart == 119 && ahead.FarCount == 14
            && behind.NearStart == 98 && behind.NearCount == 7
            && behind.FarStart == 84 && behind.FarCount == 14
            && single.NearStart == 7 && single.NearCount == 7
            && single.FarCount == 0
            && empty.NearCount == 0 && empty.FarCount == 0,
            "Adjacent-first lookahead split duplicated or skipped background source rows.");

        // A jump can leave the last observed direction reversed. When the
        // actual viewport plus two adjacent rows fit the strict budget,
        // prepare both sides rather than leaving a cold forward strip.
        var twoSidedOptions = new ViewerOptions
        {
            DecodedBitmapEntryLimit = 64,
            DecodedBitmapByteLimit = 32L * 1024 * 1024,
            DecodedThumbnailMaxDimension = 384
        };
        Require(
            ThumbnailViewerControl.HasSecondaryWarmCapacityForSmoke(
                twoSidedOptions, attachedTiles: 35, nextRowCount: 7)
            && !ThumbnailViewerControl.HasSecondaryWarmCapacityForSmoke(
                twoSidedOptions, attachedTiles: 56, nextRowCount: 7)
            && !ThumbnailViewerControl.HasSecondaryWarmCapacityForSmoke(
                new ViewerOptions
                {
                    DecodedBitmapEntryLimit = 40,
                    DecodedBitmapByteLimit = 32L * 1024 * 1024,
                    DecodedThumbnailMaxDimension = 384
                }, attachedTiles: 35, nextRowCount: 7),
            "Secondary adjacent-row warming ignored the pinned viewport byte/entry budget.");

        Require(
            !ThumbnailViewerControl.CanWarmAheadOfViewportForSmoke(
                attachedTiles: 0, readyTiles: 0, activeBitmapDecodes: 0)
            && !ThumbnailViewerControl.CanWarmAheadOfViewportForSmoke(
                attachedTiles: 35, readyTiles: 32, activeBitmapDecodes: 0)
            && !ThumbnailViewerControl.CanWarmAheadOfViewportForSmoke(
                attachedTiles: 35, readyTiles: 34, activeBitmapDecodes: 1)
            && ThumbnailViewerControl.CanWarmAheadOfViewportForSmoke(
                attachedTiles: 35, readyTiles: 33, activeBitmapDecodes: 0)
            && ThumbnailViewerControl.CanWarmAheadOfViewportForSmoke(
                attachedTiles: 12, readyTiles: 11, activeBitmapDecodes: 0)
            && ThumbnailViewerControl.CanWarmAheadOfViewportForSmoke(
                attachedTiles: 7, readyTiles: 6, activeBitmapDecodes: 0)
            && !ThumbnailViewerControl.CanWarmAheadOfViewportForSmoke(
                attachedTiles: 7, readyTiles: 5, activeBitmapDecodes: 0)
            && !ThumbnailViewerControl.CanWarmAheadOfViewportForSmoke(
                attachedTiles: 7, readyTiles: 6, activeBitmapDecodes: 1)
            && !ThumbnailViewerControl.CanWarmAheadOfViewportForSmoke(
                attachedTiles: 3, readyTiles: 2, activeBitmapDecodes: 0)
            && !ThumbnailViewerControl.CanWarmAheadOfViewportForSmoke(
                attachedTiles: 7, readyTiles: 8, activeBitmapDecodes: 0),
            "Small-view normal scroll did not warm its next row after one slow tile, or speculation stole active foreground decode capacity.");

        // #805: idle work may continue beyond the first lookahead,
        // but only when strict decoded entry/byte headroom remains.
        var idleOptions = new ViewerOptions
        {
            DecodedBitmapEntryLimit = 128,
            DecodedBitmapByteLimit = 128L * 1024 * 1024,
            DecodedThumbnailMaxDimension = 384
        };
        var idlePartial = new ViewerRuntimeDiagnostics(
            0, 0, 0, 0, 0, 0, 35, 35,
            40, 40L * 384 * 384 * 4, 0, 0, null);
        var idleExhausted = idlePartial with
        {
            DecodedBitmapEntries = 128
        };
        Require(
            ThumbnailViewerControl.ResolveIdleProgressiveRowsForSmoke(
                visibleRows: 5,
                columns: 7,
                idleOptions,
                idlePartial) == 7
            && ThumbnailViewerControl.ResolveIdleProgressiveRowsForSmoke(
                visibleRows: 5,
                columns: 7,
                idleOptions,
                idleExhausted) == 0
            && ThumbnailViewerControl.ResolveIdleProgressiveRowsForSmoke(
                visibleRows: 5,
                columns: 7,
                new ViewerOptions
                {
                    DecodedBitmapEntryLimit = 128,
                    DecodedBitmapByteLimit = 16L * 1024 * 1024,
                    DecodedThumbnailMaxDimension = 384
                },
                idlePartial) == 0
            && ThumbnailViewerControl.ResolveIdleProgressiveRowsForSmoke(
                visibleRows: 0,
                columns: 7,
                idleOptions,
                idlePartial) == 0,
            "Idle progressive warmup exceeded the decoded bitmap memory budget or did not use spare capacity.");

        // The enlarged native cache is retained across scrolls, but
        // cold startup must not eagerly enqueue the entire GiB budget.
        // One pass warms at most three viewports, while reserving the
        // next reverse row(s). Far seeks retain original 2/3-row caps.
        var normalGrid =
            ThumbnailViewerControl.ResolveDirectionalLookaheadForSmoke(
                isList: false, configuredRows: 2,
                visibleRows: 5, columns: 7, attachedTiles: 35,
                new ViewerOptions(), isFarSeek: false);
        var smallBudgetGrid =
            ThumbnailViewerControl.ResolveDirectionalLookaheadForSmoke(
                isList: false, configuredRows: 2,
                visibleRows: 5, columns: 7, attachedTiles: 35,
                twoSidedOptions, isFarSeek: false);
        var normalList =
            ThumbnailViewerControl.ResolveDirectionalLookaheadForSmoke(
                isList: true, configuredRows: 2,
                visibleRows: 9, columns: 1, attachedTiles: 12,
                twoSidedOptions, isFarSeek: false);
        var farSeek =
            ThumbnailViewerControl.ResolveDirectionalLookaheadForSmoke(
                isList: false, configuredRows: 2,
                visibleRows: 5, columns: 7, attachedTiles: 35,
                new ViewerOptions(), isFarSeek: true);
        var farSeekList =
            ThumbnailViewerControl.ResolveDirectionalLookaheadForSmoke(
                isList: true, configuredRows: 2,
                visibleRows: 9, columns: 1, attachedTiles: 12,
                twoSidedOptions, isFarSeek: true);
        // Byte/entry budgets bound residency; an independent three-
        // viewport work horizon bounds startup enqueue/CPU. Enlarging
        // the budget permits retention without a cold-task flood.
        var expandedMemory = new ViewerOptions
        {
            DecodedBitmapEntryLimit = 128,
            DecodedBitmapByteLimit = 128L * 1024 * 1024,
            DecodedThumbnailMaxDimension = 384
        };
        var expandedList =
            ThumbnailViewerControl.ResolveDirectionalLookaheadForSmoke(
                isList: true, configuredRows: 2,
                visibleRows: 9, columns: 1, attachedTiles: 12,
                expandedMemory, isFarSeek: false);
        var wideGrid =
            ThumbnailViewerControl.ResolveDirectionalLookaheadForSmoke(
                isList: false, configuredRows: 2,
                visibleRows: 5, columns: 12, attachedTiles: 60,
                expandedMemory, isFarSeek: false);
        var optedOut =
            ThumbnailViewerControl.ResolveDirectionalLookaheadForSmoke(
                isList: true, configuredRows: 0,
                visibleRows: 9, columns: 1, attachedTiles: 12,
                new ViewerOptions(), isFarSeek: false);
        var oneRow =
            ThumbnailViewerControl.ResolveDirectionalLookaheadForSmoke(
                isList: false, configuredRows: 1,
                visibleRows: 5, columns: 7, attachedTiles: 35,
                new ViewerOptions(), isFarSeek: false);
        var exhausted =
            ThumbnailViewerControl.ResolveDirectionalLookaheadForSmoke(
                isList: false, configuredRows: 2,
                visibleRows: 5, columns: 7, attachedTiles: 55,
                twoSidedOptions, isFarSeek: false);
        Require(
            normalGrid.PreferredSourceRows == 14
            && normalGrid.OppositeSourceRows == 2
            && normalGrid.PreferredBitmapRows == 14
            && normalGrid.OppositeBitmapRows == 1
            && normalGrid.PreferredBitmapRows
                + normalGrid.OppositeBitmapRows == 15
            && 35 + (normalGrid.PreferredBitmapRows
                + normalGrid.OppositeBitmapRows) * 7 <=
                    new ViewerOptions().DecodedBitmapEntryLimit
            && smallBudgetGrid.PreferredSourceRows == 6
            && smallBudgetGrid.PreferredBitmapRows == 2
            && smallBudgetGrid.OppositeBitmapRows == 1
            && 35 + (smallBudgetGrid.PreferredBitmapRows
                + smallBudgetGrid.OppositeBitmapRows) * 7 <= 56
            && normalList.PreferredSourceRows == 25
            && normalList.OppositeSourceRows == 2
            && normalList.PreferredBitmapRows == 25
            && normalList.OppositeBitmapRows == 2
            && normalList.PreferredBitmapRows
                + normalList.OppositeBitmapRows == 27
            && expandedList.PreferredSourceRows == 25
            && expandedList.PreferredBitmapRows == 25
            && expandedList.OppositeBitmapRows == 2
            && expandedList.PreferredBitmapRows
                + expandedList.OppositeBitmapRows == 27
            && wideGrid.PreferredBitmapRows == 4
            && wideGrid.OppositeBitmapRows == 1
            && 60 + (wideGrid.PreferredBitmapRows
                + wideGrid.OppositeBitmapRows) * 12 <= 128
            && farSeek.PreferredSourceRows == 2
            && farSeek.OppositeSourceRows == 2
            && farSeekList.PreferredSourceRows == 3
            && farSeekList.OppositeSourceRows == 3
            && farSeekList.PreferredBitmapRows >= 3
            && optedOut.PreferredSourceRows == 0
            && optedOut.PreferredBitmapRows == 0
            && oneRow.PreferredSourceRows == 1
            && oneRow.PreferredBitmapRows <= 1
            && exhausted.PreferredBitmapRows == 0
            && exhausted.OppositeBitmapRows == 0,
            "Directional viewport lookahead regressed: normal forward/reverse, narrow cache, List, far-seek, opt-out or native memory budget.");

        // A 50px List notch (List row height ~68px) often makes the
        // second adjacent row visible before lookahead can run again.
        // Warm two contiguous List rows on BOTH sides only with a
        // proven cache budget; never spend extra Grid source/Bitmap work.
        Require(
            ThumbnailViewerControl.ResolveSecondListWarmRowForSmoke(
                isList: true, prefetchRows: 2,
                nearRow: 100, direction: 1, assetCount: 1000) == 101
            && ThumbnailViewerControl.ResolveSecondListWarmRowForSmoke(
                isList: true, prefetchRows: 2,
                nearRow: 100, direction: -1, assetCount: 1000) == 99
            && ThumbnailViewerControl.ResolveSecondListWarmRowForSmoke(
                isList: true, prefetchRows: 1,
                nearRow: 100, direction: 1, assetCount: 1000) == -1
            && ThumbnailViewerControl.ResolveSecondListWarmRowForSmoke(
                isList: false, prefetchRows: 2,
                nearRow: 100, direction: 1, assetCount: 1000) == -1
            && ThumbnailViewerControl.ResolveSecondListWarmRowForSmoke(
                isList: true, prefetchRows: 2,
                nearRow: 0, direction: -1, assetCount: 1000) == -1
            && ThumbnailViewerControl.ResolveSecondListWarmRowForSmoke(
                isList: true, prefetchRows: 2,
                nearRow: 999, direction: 1, assetCount: 1000) == -1
            && ThumbnailViewerControl.HasSecondaryWarmCapacityForSmoke(
                twoSidedOptions, attachedTiles: 12, nextRowCount: 2)
            && !ThumbnailViewerControl.HasSecondaryWarmCapacityForSmoke(
                new ViewerOptions
                {
                    DecodedBitmapEntryLimit = 14,
                    DecodedBitmapByteLimit = 8L * 1024 * 1024,
                    DecodedThumbnailMaxDimension = 384
                }, attachedTiles: 12, nextRowCount: 2),
            "List second-row warming bypassed viewport/native cache budget or leaked to Grid.");

        // Four 50px List notches cross almost three 68px rows,
        // including one at the lower viewport boundary. Extend the
        // source and Bitmap warm horizon to three List rows ONLY if
        // the attached viewport plus 3 neighbors on both sides fits
        // the unchanged conservative native cache capacity.
        Require(
            ThumbnailViewerControl.ResolveListLookaheadRowsForSmoke(
                isList: true, configuredRows: 2,
                twoSidedOptions, attachedTiles: 12) == 3
            && ThumbnailViewerControl.ResolveListLookaheadRowsForSmoke(
                isList: false, configuredRows: 2,
                twoSidedOptions, attachedTiles: 12) == 2
            && ThumbnailViewerControl.ResolveListLookaheadRowsForSmoke(
                isList: true, configuredRows: 1,
                twoSidedOptions, attachedTiles: 12) == 1
            && ThumbnailViewerControl.ResolveListLookaheadRowsForSmoke(
                isList: true, configuredRows: 0,
                twoSidedOptions, attachedTiles: 12) == 0
            && ThumbnailViewerControl.ResolveListLookaheadRowsForSmoke(
                isList: true, configuredRows: 2,
                new ViewerOptions
                {
                    DecodedBitmapEntryLimit = 16,
                    DecodedBitmapByteLimit = 8L * 1024 * 1024,
                    DecodedThumbnailMaxDimension = 384
                }, attachedTiles: 12) == 2
            && ThumbnailViewerControl.ResolveAdditionalListWarmRowForSmoke(
                isList: true, lookaheadRows: 3,
                nearRow: 100, direction: 1,
                assetCount: 1000, ordinal: 3) == 102
            && ThumbnailViewerControl.ResolveAdditionalListWarmRowForSmoke(
                isList: true, lookaheadRows: 3,
                nearRow: 100, direction: -1,
                assetCount: 1000, ordinal: 3) == 98
            && ThumbnailViewerControl.ResolveAdditionalListWarmRowForSmoke(
                isList: false, lookaheadRows: 3,
                nearRow: 100, direction: 1,
                assetCount: 1000, ordinal: 3) == -1
            && ThumbnailViewerControl.ResolveAdditionalListWarmRowForSmoke(
                isList: true, lookaheadRows: 2,
                nearRow: 100, direction: 1,
                assetCount: 1000, ordinal: 3) == -1
            && ThumbnailViewerControl.ResolveAdditionalListWarmRowForSmoke(
                isList: true, lookaheadRows: 3,
                nearRow: 998, direction: 1,
                assetCount: 1000, ordinal: 3) == -1
            && ThumbnailViewerControl.ResolveAdditionalListWarmRowForSmoke(
                isList: true, lookaheadRows: 3,
                nearRow: 1, direction: -1,
                assetCount: 1000, ordinal: 3) == -1,
            "List third-row warm horizon bypassed source range, memory budget, edge or Grid isolation.");

        // Unlike ScrollToAsset, a small offset adjustment exercises
        // the real inner ScrollViewer's routed ScrollChanged event.
        // This also covers keyboard/scrollbar/touch direction changes,
        // rather than assuming the next scroll is always downward.
        var scrollViewer =
            viewer.GetVisualDescendants()
                .OfType<ScrollViewer>()
                .FirstOrDefault()
            ?? throw new InvalidOperationException(
                "Viewer has no mounted ScrollViewer for wheel-direction smoke.");
        Require(
            viewer.IsScrollTrackingAttachedForSmoke,
            "The virtualized gallery never subscribed to its own ScrollViewer offset.");
        var maxScroll =
            Math.Max(0, scrollViewer.Extent.Height
                - scrollViewer.Viewport.Height);
        var newOffset = Math.Min(
            maxScroll,
            scrollViewer.Offset.Y + 160);
        Require(
            newOffset > 80,
            "Direction test needs sufficient scrollable gallery height.");
        scrollViewer.Offset = new Vector(
            scrollViewer.Offset.X,
            newOffset);
        for (var attempt = 0;
             attempt < 60
             && viewer.LookaheadDirectionForSmoke != 1;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            viewer.LookaheadDirectionForSmoke == 1,
            "A positive ScrollViewer offset failed to select forward lookahead.");

        var scheduledBeforeReverse =
            viewer.LookaheadScheduleCountForSmoke;
        scrollViewer.Offset = new Vector(
            scrollViewer.Offset.X,
            Math.Max(0, newOffset - 100));
        for (var attempt = 0;
             attempt < 100
             && viewer.LookaheadDirectionForSmoke != -1;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            viewer.LookaheadDirectionForSmoke == -1,
            "A reverse ScrollViewer offset did not switch lookahead priority.");
        Require(
            viewer.LookaheadScheduleCountForSmoke
                > scheduledBeforeReverse,
            "Reverse scroll within the same realized viewport failed to supersede stale forward lookahead.");

        // A row attachment for the current visible edge must NOT cancel
        // a previously scheduled source/Bitmap warming task. Test the
        // pure admission gate independently of Avalonia layout timing.
        Require(
            ThumbnailViewerControl.ShouldReuseScheduledLookaheadForSmoke(
                hasScheduledTask: true, visibleEdge: 7,
                direction: 1, lastEdge: 7, lastDirection: 1)
            && ThumbnailViewerControl.ShouldReuseScheduledLookaheadForSmoke(
                hasScheduledTask: true, visibleEdge: 7,
                direction: -1, lastEdge: 7, lastDirection: -1)
            && !ThumbnailViewerControl.ShouldReuseScheduledLookaheadForSmoke(
                hasScheduledTask: false, visibleEdge: 7,
                direction: 1, lastEdge: 7, lastDirection: 1)
            && !ThumbnailViewerControl.ShouldReuseScheduledLookaheadForSmoke(
                hasScheduledTask: true, visibleEdge: -1,
                direction: 1, lastEdge: -1, lastDirection: 1)
            && !ThumbnailViewerControl.ShouldReuseScheduledLookaheadForSmoke(
                hasScheduledTask: true, visibleEdge: 8,
                direction: 1, lastEdge: 7, lastDirection: 1)
            && !ThumbnailViewerControl.ShouldReuseScheduledLookaheadForSmoke(
                hasScheduledTask: true, visibleEdge: 7,
                direction: -1, lastEdge: 7, lastDirection: 1),
            "Duplicate row attachments cancelled valid same-edge lookahead or blocked a required direction/edge refresh.");

        // Rapid ScrollToAsset jumps must not prefetch each transient
        // offscreen range. A 50px wheel notch (including reverse) keeps
        // the short normal delay; a >=viewport jump gets 48ms to coalesce.
        // This must not affect Foreground tile admission or extend the
        // quiet period for small mouse input.
        var normalLookaheadDelay = TimeSpan.FromMilliseconds(8);
        Require(
            ThumbnailViewerControl.LookaheadDelayForScrollForSmoke(
                normalLookaheadDelay, 50, 800)
                == normalLookaheadDelay
            && ThumbnailViewerControl.LookaheadDelayForScrollForSmoke(
                normalLookaheadDelay, -200, 800)
                == normalLookaheadDelay
            && ThumbnailViewerControl.LookaheadDelayForScrollForSmoke(
                normalLookaheadDelay, 800, 800)
                == TimeSpan.FromMilliseconds(48)
            && ThumbnailViewerControl.LookaheadDelayForScrollForSmoke(
                normalLookaheadDelay, -1600, 800)
                == TimeSpan.FromMilliseconds(48)
            && ThumbnailViewerControl.LookaheadDelayForScrollForSmoke(
                TimeSpan.FromMilliseconds(60), 1600, 800)
                == TimeSpan.FromMilliseconds(60)
            && ThumbnailViewerControl.IsFullViewportJumpForSmoke(
                1600, 800)
            && ThumbnailViewerControl.IsFullViewportJumpForSmoke(
                -800, 800)
            && !ThumbnailViewerControl.IsFullViewportJumpForSmoke(
                200, 800)
            && !ThumbnailViewerControl.IsFullViewportJumpForSmoke(
                1600, double.NaN)
            && ThumbnailViewerControl.LookaheadDelayForScrollForSmoke(
                normalLookaheadDelay, 1600, double.NaN)
                == normalLookaheadDelay,
            "Lookahead seek debounce improperly slows small/reverse wheel input or ignores a full-viewport jump.");

        // ScrollToAsset can attach virtualized rows before Offset catches
        // up. Explicit target-distance classification must still detect
        // far direct navigation with stale visible geometry, and must
        // never slow near movement, a mounted initial page, or user wheel.
        Require(
            ThumbnailViewerControl.IsFarProgrammaticTargetForSmoke(
                firstVisibleRow: 100, lastVisibleRow: 105,
                targetRow: 500)
            && ThumbnailViewerControl.IsFarProgrammaticTargetForSmoke(
                firstVisibleRow: 100, lastVisibleRow: 105,
                targetRow: 20)
            && !ThumbnailViewerControl.IsFarProgrammaticTargetForSmoke(
                firstVisibleRow: 100, lastVisibleRow: 105,
                targetRow: 108)
            && !ThumbnailViewerControl.IsFarProgrammaticTargetForSmoke(
                firstVisibleRow: -1, lastVisibleRow: -1,
                targetRow: 500)
            && ThumbnailViewerControl.ProgrammaticSeekLookaheadDelayForSmoke(
                TimeSpan.FromMilliseconds(8), consecutiveFarSeeks: 0)
                == TimeSpan.FromMilliseconds(8)
            && ThumbnailViewerControl.ProgrammaticSeekLookaheadDelayForSmoke(
                TimeSpan.FromMilliseconds(8), consecutiveFarSeeks: 1)
                == TimeSpan.FromMilliseconds(48)
            && ThumbnailViewerControl.ProgrammaticSeekLookaheadDelayForSmoke(
                TimeSpan.FromMilliseconds(8), consecutiveFarSeeks: 2)
                == TimeSpan.FromMilliseconds(96)
            && ThumbnailViewerControl.ProgrammaticSeekLookaheadDelayForSmoke(
                TimeSpan.FromMilliseconds(200), consecutiveFarSeeks: 2)
                == TimeSpan.FromMilliseconds(200),
            "Programmatic far-seek lookahead did not coalesce stale-geometry source work.");

        // A real wheel event after a far seek must immediately replace
        // an *asleep* 48/96ms task when intent stays in the same direction.
        // A reversed wheel is handled by the existing direction change;
        // neither ordinary scrolling nor a completed quiet period should
        // restart otherwise valid lookahead work.
        Require(
            ThumbnailViewerControl.ShouldResumeDelayedSeekForWheelForSmoke(
                pendingTask: true,
                scheduledDelay: TimeSpan.FromMilliseconds(96),
                elapsed: TimeSpan.FromMilliseconds(10),
                normalDelay: normalLookaheadDelay,
                wheelDelta: 1,
                directionChanges: false)
            && ThumbnailViewerControl.ShouldResumeDelayedSeekForWheelForSmoke(
                true, TimeSpan.FromMilliseconds(48),
                TimeSpan.Zero, normalLookaheadDelay, -1, false)
            && !ThumbnailViewerControl.ShouldResumeDelayedSeekForWheelForSmoke(
                false, TimeSpan.FromMilliseconds(96),
                TimeSpan.FromMilliseconds(10), normalLookaheadDelay, 1, false)
            && !ThumbnailViewerControl.ShouldResumeDelayedSeekForWheelForSmoke(
                true, TimeSpan.FromMilliseconds(96),
                TimeSpan.FromMilliseconds(96), normalLookaheadDelay, 1, false)
            && !ThumbnailViewerControl.ShouldResumeDelayedSeekForWheelForSmoke(
                true, normalLookaheadDelay,
                TimeSpan.Zero, normalLookaheadDelay, 1, false)
            && !ThumbnailViewerControl.ShouldResumeDelayedSeekForWheelForSmoke(
                true, TimeSpan.FromMilliseconds(96),
                TimeSpan.Zero, normalLookaheadDelay, 1, true)
            && !ThumbnailViewerControl.ShouldResumeDelayedSeekForWheelForSmoke(
                true, TimeSpan.FromMilliseconds(96),
                TimeSpan.Zero, normalLookaheadDelay, 0, false)
            && !ThumbnailViewerControl.ShouldResumeDelayedSeekForWheelForSmoke(
                true, TimeSpan.FromMilliseconds(96),
                TimeSpan.Zero, normalLookaheadDelay, double.NaN, false),
            "Genuine wheel input retained seek debounce or restarted settled/reversed speculation.");

        // Multiple large seeks separated by <250ms form one burst:
        // cancel old speculative requests and debounce discarded pages.
        // First isolated seeks and all 50px forward/reverse wheel input
        // must preserve their existing short-delay priority.
        Require(
            ThumbnailViewerControl.CountConsecutiveViewportJumpsForSmoke(
                previousCount: 0,
                sincePreviousJump: TimeSpan.MaxValue) == 1
            && ThumbnailViewerControl.CountConsecutiveViewportJumpsForSmoke(
                previousCount: 1,
                sincePreviousJump: TimeSpan.FromMilliseconds(2)) == 2
            && ThumbnailViewerControl.CountConsecutiveViewportJumpsForSmoke(
                previousCount: 2,
                sincePreviousJump: TimeSpan.FromMilliseconds(2)) == 2
            && ThumbnailViewerControl.CountConsecutiveViewportJumpsForSmoke(
                previousCount: 2,
                sincePreviousJump: TimeSpan.FromMilliseconds(250)) == 1
            && ThumbnailViewerControl.LookaheadDelayForScrollForSmoke(
                TimeSpan.FromMilliseconds(8), 1600, 800,
                consecutiveFullViewportJumps: 1)
                == TimeSpan.FromMilliseconds(48)
            && ThumbnailViewerControl.LookaheadDelayForScrollForSmoke(
                TimeSpan.FromMilliseconds(8), 1600, 800,
                consecutiveFullViewportJumps: 2)
                == TimeSpan.FromMilliseconds(96)
            && ThumbnailViewerControl.LookaheadDelayForScrollForSmoke(
                TimeSpan.FromMilliseconds(8), -1600, 800,
                consecutiveFullViewportJumps: 2)
                == TimeSpan.FromMilliseconds(96)
            && ThumbnailViewerControl.LookaheadDelayForScrollForSmoke(
                TimeSpan.FromMilliseconds(8), 50, 800,
                consecutiveFullViewportJumps: 2)
                == TimeSpan.FromMilliseconds(8)
            && ThumbnailViewerControl.LookaheadDelayForScrollForSmoke(
                TimeSpan.FromMilliseconds(220), 1600, 800,
                consecutiveFullViewportJumps: 2)
                == TimeSpan.FromMilliseconds(220),
            "Repeated full-viewport seeks did not debounce obsolete prefetch or slowed normal mouse scroll.");

        // A later same-direction motion may shift the *visible* edge
        // without creating a new virtual row (the overscan already
        // contains it). It must still schedule the new nearest row.
        // Conversely, tiny within-row offsets must not continually
        // restart the same lookahead task.
        var edgeRefreshesBefore =
            viewer.LookaheadViewportEdgeReschedulesForSmoke;
        for (var attempt = 0;
             attempt < 15
             && viewer.LookaheadViewportEdgeReschedulesForSmoke
                == edgeRefreshesBefore;
             attempt++)
        {
            scrollViewer.Offset = new Vector(
                scrollViewer.Offset.X,
                Math.Min(maxScroll, scrollViewer.Offset.Y + 125));
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            viewer.LookaheadViewportEdgeReschedulesForSmoke
                > edgeRefreshesBefore,
            "Repeated same-direction scroll failed to refresh lookahead when the visible boundary advanced.");

        // The offset listener must ignore any transient edge reported
        // *behind* an already scheduled row (layout/recycle jitter).
        // Only a strictly advancing row in the current direction
        // deserves a new speculative source request.
        Require(
            !ThumbnailViewerControl.ShouldRefreshViewportEdgeForSmoke(
                direction: 1, visibleEdge: 5,
                lastScheduledEdge: 5, lastScheduledDirection: 1)
            && !ThumbnailViewerControl.ShouldRefreshViewportEdgeForSmoke(
                direction: 1, visibleEdge: 4,
                lastScheduledEdge: 5, lastScheduledDirection: 1)
            && ThumbnailViewerControl.ShouldRefreshViewportEdgeForSmoke(
                direction: 1, visibleEdge: 6,
                lastScheduledEdge: 5, lastScheduledDirection: 1)
            && !ThumbnailViewerControl.ShouldRefreshViewportEdgeForSmoke(
                direction: -1, visibleEdge: 6,
                lastScheduledEdge: 5, lastScheduledDirection: -1)
            && ThumbnailViewerControl.ShouldRefreshViewportEdgeForSmoke(
                direction: -1, visibleEdge: 4,
                lastScheduledEdge: 5, lastScheduledDirection: -1)
            && !ThumbnailViewerControl.ShouldRefreshViewportEdgeForSmoke(
                direction: 1, visibleEdge: -1,
                lastScheduledEdge: 5, lastScheduledDirection: 1),
            "Lookahead edge refresh did not enforce directional progress.");

        var refreshesAtEdge =
            viewer.LookaheadViewportEdgeReschedulesForSmoke;
        var visibleEdgeAtRest = viewer.LastVisibleAssetIndex;
        var scheduledEdgeAtRest =
            viewer.LastLookaheadOffsetEdgeForSmoke;
        var scheduledDirectionAtRest =
            viewer.LastLookaheadOffsetDirectionForSmoke;
        scrollViewer.Offset = new Vector(
            scrollViewer.Offset.X,
            Math.Min(maxScroll, scrollViewer.Offset.Y + 1));
        Dispatcher.UIThread.RunJobs();
        if (viewer.LastVisibleAssetIndex == visibleEdgeAtRest
            && scheduledDirectionAtRest == 1
            && scheduledEdgeAtRest >=
                (int)((visibleEdgeAtRest ?? -1) / viewer.Columns))
        {
            Require(
                viewer.LookaheadViewportEdgeReschedulesForSmoke
                    == refreshesAtEdge,
                "Small pixel offsets without a progressed visible edge repeatedly scheduled background work.");
        }

        // A 256MiB native Bitmap budget with the existing compiled
        // 512-entry ceiling can keep more than 256 upcoming thumbnails
        // decoded. Descriptor eviction must not discard still-resident
        // images from the instant warm path merely because the old
        // independent descriptor cap was 256. The map is metadata only;
        // actual Bitmap residency remains controlled by the byte/entry
        // bounded native cache.
        Require(
            ThumbnailViewerControl
                .ResolveWarmPresentationDescriptorLimitForSmoke(96) == 192
            && ThumbnailViewerControl
                .ResolveWarmPresentationDescriptorLimitForSmoke(128) == 256
            && ThumbnailViewerControl
                .ResolveWarmPresentationDescriptorLimitForSmoke(256) == 512
            && ThumbnailViewerControl
                .ResolveWarmPresentationDescriptorLimitForSmoke(512) == 1024
            && ThumbnailViewerControl
                .ResolveWarmPresentationDescriptorLimitForSmoke(2048) == 4096
            && ThumbnailViewerControl
                .ResolveWarmPresentationDescriptorLimitForSmoke(4096) == 8192
            && ThumbnailViewerControl
                .ResolveWarmPresentationDescriptorLimitForSmoke(0) == 16
            && viewer.WarmPresentationDescriptorLimitForSmoke == 128,
            "Warm presentation descriptors were truncated below the configured decoded Bitmap cache capacity.");

        // MemoryOnly thumbnails may carry large compressed byte arrays.
        // The warm-descriptor cache stores only the native cache's stable
        // memory/file identity: never retain the source byte[] a second time.
        // This also must match the cache's actual resident lookup key.
        var memoryDescriptor = new ViewerThumbnail(
            "memory-warm-key", string.Empty, 1, 1,
            EncodedBytes: File.ReadAllBytes(thumbnailPath));
        var memoryCache = new DecodedBitmapCache(4, 4 * 1024 * 1024, 384);
        var memoryIdentity = memoryCache.ResolveWarmCacheIdentity(
            memoryDescriptor);
        var fileIdentity = memoryCache.ResolveWarmCacheIdentity(
            new ViewerThumbnail(
                "file-warm-key", thumbnailPath, 1, 1));
        Require(
            memoryIdentity == "memory:memory-warm-key"
            && fileIdentity is not null
            && fileIdentity.StartsWith("thumbnail:", StringComparison.Ordinal)
            && memoryCache.ResolveWarmCacheIdentity(
                new ViewerThumbnail("invalid", string.Empty, 1, 1)) is null
            && !memoryCache.TryAcquireExistingByCacheIdentity(
                memoryIdentity, out _),
            "Warm descriptors failed to retain only bounded native cache identities.");
        using (var originalBitmap = await memoryCache.AcquireAsync(
            memoryDescriptor))
        {
            Require(
                memoryCache.TryAcquireExistingByCacheIdentity(
                    memoryIdentity, out var warmBitmap)
                && warmBitmap is not null
                && ReferenceEquals(originalBitmap.Bitmap, warmBitmap.Bitmap),
                "Key-only MemoryOnly descriptor could not reuse a decoded resident Bitmap.");
            warmBitmap.Dispose();
        }

        await memoryCache.DisposeAsync();

        // Every newly attached tile attempts exactly one warm lookup.
        // Missing speculative descriptors and unavailable decoded Bitmap
        // entries are distinct root causes and must add up with hits.
        var warmLookup = viewer.WarmPresentationDiagnostics;
        Require(
            warmLookup.LookupAttempts > 0
            && warmLookup.Hits > 0
            && warmLookup.MissingDescriptor > 0
            && warmLookup.LookupAttempts
                == warmLookup.Hits
                   + warmLookup.MissingDescriptor
                   + warmLookup.BitmapUnavailable,
            "Warm presentation lookup accounting lost or duplicated a tile attempt.");

        // The user-visible missing-thumbnail regression must be
        // instrumented as UI bitmap-source assignment latency, with
        // metadata / thumbnail source / decoded bitmap stages separate.
        var readiness = viewer.TileReadiness;
        Require(
            readiness.Started >= readiness.Ready
            && readiness.Ready >= viewer.Diagnostics.ReadyTiles
            && readiness.MaxAttachToReadyMilliseconds
                >= readiness.MeanAttachToReadyMilliseconds
            && readiness.MeanThumbnailSourceMilliseconds > 0
            && readiness.MeanBitmapAcquireMilliseconds >= 0
            && readiness.ReadyFromBitmapCache <= readiness.Ready,
            "Tile-readiness diagnostics did not measure actual visible foreground completion.");

        window.Close();
        Dispatcher.UIThread.RunJobs();

        // Real bounded 512-entry decoded-cache setting must allow the
        // matching 1024 lightweight descriptor horizon, rather than
        // silently retaining only the old 256 and sending resident tiles
        // down the slow async foreground source path.
        await using var largeSession = new ViewerSession(
            new DirectFixtureAssetProvider(2_048),
            new ImmediateThumbnailProvider(thumbnailPath),
            new ViewerOptions
            {
                PrefetchRows = 0,
                DecodedBitmapEntryLimit = 512,
                DecodedBitmapByteLimit = 256L * 1024 * 1024
            });
        var largeViewer = new ThumbnailViewerControl(largeSession);
        var descriptorAsset = await largeSession.GetAssetAsync(0);
        for (var index = 0; index < 1_100; index++)
        {
            largeViewer.RegisterWarmPresentationForSmoke(
                index, descriptorAsset,
                new ViewerThumbnail(
                    "descriptor-" + index.ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                    string.Empty, 1, 1,
                    EncodedBytes: [1]));
        }

        Require(
            largeViewer.WarmPresentationDescriptorLimitForSmoke == 1_024
            && largeViewer.WarmTileEntryCountForSmoke == 1_024
            && !largeViewer.IsAssetWarmForSmoke(75)
            && largeViewer.IsAssetWarmForSmoke(76)
            && largeViewer.IsAssetWarmForSmoke(1_099)
            && largeViewer.FirstWarmAssetIndexForSmoke == 76,
            "Large decoded Bitmap capacity did not retain exactly the bounded warm descriptor horizon.");
    }

    private static async Task VerifyFarSeekForegroundPrecedesSpeculationAsync(
        string thumbnailPath)
    {
        // #536: the four non-preemptible image workers must not be spent
        // on a far target's OFFSCREEN neighbors while the requested visible
        // tile remains blocked. Ordinary first-view lookahead still starts
        // during foreground work (#634), tested by the preceding smoke.
        var provider = new GatedPriorityThumbnailProvider(thumbnailPath);
        await using var session = new ViewerSession(
            new DirectFixtureAssetProvider(1_000),
            provider,
            new ViewerOptions
            {
                TileWidth = 120,
                TileHeight = 120,
                TileSpacing = 8,
                PrefetchRows = 2,
                PrefetchDelay = TimeSpan.FromMilliseconds(1),
                DecodedBitmapEntryLimit = 64,
                DecodedBitmapByteLimit = 32L * 1024 * 1024
            });
        var viewer = new ThumbnailViewerControl(session);
        var window = new Window
        {
            Width = 900,
            Height = 600,
            Content = viewer
        };
        window.Show();
        try
        {
            for (var attempt = 0;
                 attempt < 1_000
                 && (provider.ForegroundRequests == 0
                     || provider.BackgroundRequests == 0);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                provider.ForegroundRequests > 0
                && provider.BackgroundRequests > 0,
                "First-viewport normal lookahead no longer starts while visible foreground is loading.");

            var initialForeground = provider.ForegroundRequests;
            var initialBackground = provider.BackgroundRequests;
            var initialInteractive = provider.InteractiveRequests;
            const long targetIndex = 800;
            viewer.ScrollToAsset(targetIndex);

            for (var attempt = 0;
                 attempt < 1_000
                 && !provider.HasInteractiveRequestFor(targetIndex + 1);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                provider.ForegroundRequests > initialForeground
                && provider.HasInteractiveRequestFor(targetIndex + 1)
                && provider.InteractiveRequests == initialInteractive + 1
                && viewer.GetTilePriorityForSmoke(targetIndex)
                    == ViewerThumbnailPriority.Interactive
                && viewer.GetTilePriorityForSmoke(targetIndex + 1)
                    == ViewerThumbnailPriority.Foreground
                && !viewer.IsAssetReady(targetIndex),
                "Far seek did not promote only the exact target tile to Interactive priority before background speculation.");

            // Give the far-seek scheduler far more than its 48/96ms
            // debounce, proving it cannot admit backgrounds just because
            // the timer expired while the actual target remains unready.
            for (var attempt = 0; attempt < 20; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15);
            }

            Require(
                provider.BackgroundRequests == initialBackground,
                "Far seek admitted offscreen background source work ahead of its blocked foreground target.");

            provider.ReleaseForeground();
            for (var attempt = 0;
                 attempt < 2_000
                 && (!viewer.IsAssetReady(targetIndex)
                     || provider.BackgroundRequests == initialBackground);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            var targetTiming =
                viewer.GetReadyTileTiming(targetIndex);
            Require(
                viewer.IsAssetReady(targetIndex)
                && provider.BackgroundRequests > initialBackground
                && targetTiming is { WarmBitmap: false }
                && targetTiming.Value.Index == targetIndex
                && targetTiming.Value.AttachToReadyMilliseconds >= 0
                && targetTiming.Value.MetadataMilliseconds >= 0
                && targetTiming.Value.ThumbnailSourceMilliseconds >= 0
                && targetTiming.Value.BitmapAcquireMilliseconds >= 0,
                "Far-seek target did not become ready with exact per-tile source/bitmap timing before background work resumed.");
        }
        finally
        {
            provider.ReleaseForeground();
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task VerifySlowNearSourceDoesNotBlockOtherBitmapsAsync(
        string thumbnailPath)
    {
        // Reproduce the real #634 failure mode: the first background
        // source in the next row never completes while its neighbors
        // remain usable. Waiting for PrefetchAsync's whole near row,
        // or decoding every tile sequentially, starves all neighbors.
        var provider = new StalledFirstBackgroundThumbnailProvider(
            thumbnailPath);
        await using var session = new ViewerSession(
            new DirectFixtureAssetProvider(1_000),
            provider,
            new ViewerOptions
            {
                TileWidth = 120,
                TileHeight = 120,
                TileSpacing = 8,
                PrefetchRows = 2,
                PrefetchDelay = TimeSpan.FromMilliseconds(1),
                DecodedBitmapEntryLimit = 64,
                DecodedBitmapByteLimit = 32L * 1024 * 1024
            });
        var viewer = new ThumbnailViewerControl(session);
        var window = new Window
        {
            Width = 900,
            Height = 600,
            Content = viewer
        };
        window.Show();
        try
        {
            for (var attempt = 0;
                 attempt < 1_500 && provider.BlockedAssetId == 0;
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            var stalledIndex = provider.BlockedAssetId - 1;
            Require(
                provider.BlockedAssetId > 0
                && stalledIndex + 1 < viewer.AssetCount,
                "Slow-near-source fixture never entered the next row.");

            // The immediately following tile MUST become a resident
            // decoded presentation while the first source stays held.
            // This test fails for either the old all-near-source await
            // or the old sequential per-tile bitmap warm loop.
            for (var attempt = 0;
                 attempt < 2_000
                 && !viewer.IsAssetWarmForSmoke(stalledIndex + 1);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                provider.BackgroundRequests > 1
                && viewer.IsAssetWarmForSmoke(stalledIndex + 1)
                && !viewer.IsAssetWarmForSmoke(stalledIndex)
                && session.BitmapCache.Diagnostics.EntryCount
                    <= session.Options.DecodedBitmapEntryLimit
                && session.BitmapCache.Diagnostics.EstimatedBytes
                    <= session.Options.DecodedBitmapByteLimit
                && session.BitmapCache.Diagnostics.PeakConcurrentDecodes
                    <= DecodedBitmapCache.DecodeConcurrencyLimit,
                "A single delayed near source blocked other decoded next-row images, or the bounded bitmap budget was exceeded.");

            // #788: after scrolling stops, even a permanently stalled
            // OFFSCREEN source must lose its speculative waiter before the
            // existing 10s acceptance gate. Do not cancel visible requests
            // or disable the adjacent-row warmup tested above.
            var idleBudget = Stopwatch.StartNew();
            while (idleBudget.Elapsed < TimeSpan.FromSeconds(8)
                   && (provider.CancelledBackgroundRequests == 0
                       || session.Diagnostics.InFlightThumbnailRequests != 0))
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(20);
            }

            Require(
                provider.CancelledBackgroundRequests > 0
                && session.Diagnostics.InFlightThumbnailRequests == 0
                && viewer.Diagnostics.ReadyTiles > 0,
                "Stalled offscreen lookahead kept background thumbnail waiters "
                + "alive after the bounded speculative-work period.");
        }
        finally
        {
            provider.Release();
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task VerifyHeadlessVirtualizationCoreAsync(string thumbnailPath)
    {
        await using var session = new ViewerSession(
            new DirectFixtureAssetProvider(100_000),
            new ImmediateThumbnailProvider(thumbnailPath),
            new ViewerOptions
            {
                TileWidth = 160,
                TileHeight = 190,
                TileSpacing = 8,
                PrefetchRows = 0,
                DecodedBitmapEntryLimit = 64,
                DecodedBitmapByteLimit = 32L * 1024 * 1024
            });

        var viewer = new ThumbnailViewerControl(session);
        var window = new Window
        {
            Width = 1200,
            Height = 800,
            Content = viewer
        };

        window.Show();

        for (var attempt = 0;
             attempt < 250 && viewer.Diagnostics.ReadyTiles == 0;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(viewer.Diagnostics.ReadyTiles > 0, "Viewer rendered no decoded thumbnail.");
        Require(viewer.Columns >= 4, "Viewer did not adapt columns to viewport width.");
        Require(
            viewer.RealizedRowCount is > 0 and < 64,
            "100k viewer realized an unbounded row count.");
        Require(
            viewer.Diagnostics.AttachedTiles is > 0 and < 512,
            "100k viewer attached an unbounded tile count.");

        Require(viewer.SelectedAssetIndex == -1, "Viewer unexpectedly started with a selection.");

        Require(
            !ThumbnailViewerControl.ResolveTileActionVisibilityForSmoke(
                ViewerLayoutMode.Grid,
                selected: false,
                hovered: false,
                focused: false)
            && !ThumbnailViewerControl.ResolveTileActionVisibilityForSmoke(
                ViewerLayoutMode.Grid,
                selected: true,
                hovered: false,
                focused: false)
            && ThumbnailViewerControl.ResolveTileActionVisibilityForSmoke(
                ViewerLayoutMode.Grid,
                selected: false,
                hovered: true,
                focused: false)
            && ThumbnailViewerControl.ResolveTileActionVisibilityForSmoke(
                ViewerLayoutMode.Grid,
                selected: false,
                hovered: false,
                focused: true)
            && !ThumbnailViewerControl.ResolveTileActionVisibilityForSmoke(
                ViewerLayoutMode.List,
                selected: false,
                hovered: false,
                focused: false)
            && ThumbnailViewerControl.ResolveTileActionVisibilityForSmoke(
                ViewerLayoutMode.List,
                selected: false,
                hovered: true,
                focused: false)
            && ThumbnailViewerControl.ResolveTileActionVisibilityForSmoke(
                ViewerLayoutMode.List,
                selected: false,
                hovered: false,
                focused: true),
            "Thumbnail secondary actions must stay contextual while hover/focus remains discoverable.");

        Require(
            ThumbnailViewerControl.ResolveTileVisualStateForSmoke(
                selected: false,
                hovered: false,
                pressed: false,
                focused: false)
                == "Neutral"
            && ThumbnailViewerControl.ResolveTileVisualStateForSmoke(
                selected: false,
                hovered: true,
                pressed: false,
                focused: false)
                == "Hover"
            && ThumbnailViewerControl.ResolveTileVisualStateForSmoke(
                selected: false,
                hovered: true,
                pressed: true,
                focused: false)
                == "Pressed"
            && ThumbnailViewerControl.ResolveTileVisualStateForSmoke(
                selected: true,
                hovered: false,
                pressed: false,
                focused: false)
                == "Selected"
            && ThumbnailViewerControl.ResolveTileVisualStateForSmoke(
                selected: true,
                hovered: true,
                pressed: false,
                focused: false)
                == "SelectedHover"
            && ThumbnailViewerControl.ResolveTileVisualStateForSmoke(
                selected: false,
                hovered: false,
                pressed: false,
                focused: true)
                == "Focus",
            "Viewer tile interaction-state precedence drifted across neutral/hover/pressed/selected/focus states.");

        // A short scroll away/back must reuse the existing decoded-cache
        // entry instead of showing a blank tile while the full async
        // thumbnail pipeline runs again.
        for (var attempt = 0;
             attempt < 250
             && !viewer.IsAssetReady(0);
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            viewer.IsAssetReady(0)
            && viewer.IsAssetWarmForSmoke(0),
            "Initial first-row thumbnail did not establish a warm-return descriptor.");

        var firstAssetDetached = false;
        for (var rowOffset = 2;
             rowOffset <= 32
             && !firstAssetDetached;
             rowOffset++)
        {
            viewer.ScrollToAsset(
                Math.Min(
                    viewer.AssetCount - 1,
                    checked(
                        (long)viewer.Columns
                        * rowOffset)));

            for (var attempt = 0;
                 attempt < 20;
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                firstAssetDetached =
                    viewer.GetAssetFocusTarget(0)
                    is null;
                if (firstAssetDetached)
                {
                    break;
                }

                await Task.Delay(1);
            }
        }

        Require(
            firstAssetDetached
            && viewer.IsAssetWarmForSmoke(0),
            "Scroll-away acceptance did not actually virtualize the warm first-row thumbnail.");

        var warmHitsBeforeReturn =
            viewer.WarmTileHitCountForSmoke;
        var warmReturnWatch =
            Stopwatch.StartNew();
        viewer.ScrollToAsset(0);

        for (var attempt = 0;
             attempt < 100
             && !viewer.IsAssetReady(0);
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        warmReturnWatch.Stop();
        Require(
            viewer.IsAssetReady(0)
            && viewer.WarmTileHitCountForSmoke
                > warmHitsBeforeReturn
            && warmReturnWatch.Elapsed
                < TimeSpan.FromMilliseconds(150),
            $"Warm scroll-back did not synchronously reuse the decoded thumbnail within the interactive budget: {warmReturnWatch.Elapsed.TotalMilliseconds:N1} ms.");
        Require(
            viewer.TileReadiness.ReadyFromBitmapCache > 0,
            "Warm scroll-back was not recorded as a cache-hit UI-ready thumbnail.");

        var selectAllWatch =
            Stopwatch.StartNew();
        viewer.SelectAll();
        selectAllWatch.Stop();
        Require(
            viewer.SelectedAssetCount == 100_000
            && viewer.SelectionRangeCount == 1
            && viewer.SelectedAssetIndices[0] == 0
            && viewer.SelectedAssetIndices[99_999] == 99_999
            && selectAllWatch.Elapsed
                < TimeSpan.FromMilliseconds(500),
            $"100k Select-All did not remain one fast compact range: {selectAllWatch.Elapsed.TotalMilliseconds:N1} ms.");

        viewer.ClearSelection();
        Require(
            viewer.SelectedAssetCount == 0
            && viewer.SelectionRangeCount == 0,
            "Clearing a compact Select-All did not release selection ranges.");

        viewer.SelectAsset(0);
        var largeRangeWatch =
            Stopwatch.StartNew();
        viewer.SelectAsset(
            99_999,
            scrollIntoView: false,
            ViewerSelectionMode.Range);
        largeRangeWatch.Stop();
        Require(
            viewer.SelectedAssetCount == 100_000
            && viewer.SelectionRangeCount == 1
            && largeRangeWatch.Elapsed
                < TimeSpan.FromMilliseconds(500),
            $"100k Shift-range selection did not remain one fast compact range: {largeRangeWatch.Elapsed.TotalMilliseconds:N1} ms.");
        viewer.ClearSelection();

        var firstTile = viewer.GetVisualDescendants()
            .OfType<Border>()
            .FirstOrDefault(
                border => Math.Abs(border.Width - 160) < 0.1
                    && Math.Abs(border.Height - 190) < 0.1)
            ?? throw new InvalidOperationException("No realized thumbnail tile was available for mouse selection.");

        var actionGeometry =
            viewer.GetRealizedTileActionGeometryForSmoke(0);
        Require(
            actionGeometry.Count == 2,
            "Thumbnail hover overlay did not expose the expected two primary icon actions.");

        var overlayButtons =
            viewer.GetVisualDescendants()
                .OfType<Button>()
                .Where(
                    button =>
                        button.Content
                            is Avalonia.Controls.Shapes.Path)
                .ToArray();
        Require(
            overlayButtons.Length >= 2
            && overlayButtons.All(
                button =>
                    !string.IsNullOrWhiteSpace(
                        AutomationProperties.GetName(
                            button)))
            && overlayButtons.Any(
                button =>
                    string.Equals(
                        AutomationProperties.GetAcceleratorKey(
                            button),
                        "I",
                        StringComparison.Ordinal))
            && overlayButtons.Any(
                button =>
                    string.Equals(
                        AutomationProperties.GetAcceleratorKey(
                            button),
                        "Enter",
                        StringComparison.Ordinal)),
            "Thumbnail icon actions lost accessible names or accelerator metadata.");

        foreach (var geometry in actionGeometry)
        {
            Require(
                geometry.ButtonBounds.Left >= 0
                && geometry.ButtonBounds.Top >= 0
                && geometry.ButtonBounds.Right <= 160
                && geometry.ButtonBounds.Bottom <= 190,
                "Thumbnail action button escaped the tile bounds.");

            var buttonCenterX =
                geometry.ButtonBounds.X
                + (geometry.ButtonBounds.Width / 2);
            var buttonCenterY =
                geometry.ButtonBounds.Y
                + (geometry.ButtonBounds.Height / 2);
            var iconCenterX =
                geometry.IconBounds.X
                + (geometry.IconBounds.Width / 2);
            var iconCenterY =
                geometry.IconBounds.Y
                + (geometry.IconBounds.Height / 2);

            Require(
                Math.Abs(
                    buttonCenterX
                    - iconCenterX) <= 1
                && Math.Abs(
                    buttonCenterY
                    - iconCenterY) <= 1,
                "Thumbnail overlay icon is not visually centered inside its button.");
        }

        Require(
            Math.Abs(
                actionGeometry[0].ButtonBounds.Width
                - actionGeometry[1].ButtonBounds.Width) < 0.1
            && Math.Abs(
                actionGeometry[0].ButtonBounds.Height
                - actionGeometry[1].ButtonBounds.Height) < 0.1
            && Math.Abs(
                actionGeometry[0].ButtonBounds.Y
                - actionGeometry[1].ButtonBounds.Y) < 0.1,
            "Thumbnail action buttons do not share a consistent size/alignment.");

        var tileCenter = new Point(
            firstTile.Bounds.Width / 2,
            firstTile.Bounds.Height / 2);
        var windowPoint = firstTile.TranslatePoint(tileCenter, window)
            ?? throw new InvalidOperationException("Unable to map thumbnail tile to window coordinates.");

        ThumbnailViewerControl.ViewerAssetContextRequestedEventArgs?
            contextRequest = null;
        viewer.AssetContextRequested +=
            (_, request) =>
                contextRequest = request;
        window.MouseDown(windowPoint, MouseButton.Right);
        window.MouseUp(windowPoint, MouseButton.Right);
        Dispatcher.UIThread.RunJobs();
        Require(
            contextRequest is not null
            && contextRequest.Index == 0
            && viewer.SelectedAssetCount == 1
            && viewer.SelectedAssetIndex == 0,
            "Right-click did not preserve the clicked thumbnail as the context action target.");

        window.MouseDown(windowPoint, MouseButton.Left);
        window.MouseUp(windowPoint, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Require(
            viewer.SelectedAssetIndex is >= 0 and < 7,
            "Mouse click did not select a tile in the first realized row.");
        Require(
            viewer.SelectedRealizedTileCount == 1,
            "Mouse selection was not rendered on exactly one realized tile.");

        viewer.ClearSelection();
        Require(viewer.SelectedAssetIndex == -1, "Viewer did not clear selection.");
        RaiseKey(viewer, Key.A);
        Require(
            viewer.SelectedAssetIndex == -1,
            "Non-navigation key unexpectedly created a selection.");
        RaiseKey(viewer, Key.Right);
        Require(
            viewer.SelectedAssetIndex == 0,
            "Keyboard navigation from no selection did not start at the first asset.");

        var wideColumns = viewer.Columns;
        window.Width = 760;
        for (var attempt = 0;
             attempt < 100 && viewer.Columns == wideColumns;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            viewer.Columns < wideColumns,
            "Viewer did not recompute columns after viewport resize.");

        window.Width = 1200;
        for (var attempt = 0;
             attempt < 100 && viewer.Columns != wideColumns;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            viewer.Columns == wideColumns,
            "Viewer did not restore column count after viewport resize.");

        viewer.SelectAsset(0);
        Dispatcher.UIThread.RunJobs();
        Require(viewer.SelectedAssetIndex == 0, "Viewer did not select first asset.");
        Require(
            viewer.SelectedRealizedTileCount == 1,
            "Viewer selection was not rendered on exactly one realized tile.");

        viewer.SelectAsset(
            2,
            scrollIntoView: false,
            ViewerSelectionMode.Toggle);
        Require(
            viewer.SelectedAssetCount == 2
            && viewer.SelectedAssetIndices.SequenceEqual([0L, 2L]),
            "Ctrl-style toggle selection did not preserve the existing selection.");

        viewer.SelectAsset(
            5,
            scrollIntoView: false,
            ViewerSelectionMode.Range);
        Require(
            viewer.SelectedAssetCount == 4
            && viewer.SelectedAssetIndices.SequenceEqual([2L, 3L, 4L, 5L])
            && viewer.SelectedAssetIndex == 5,
            "Shift-style range selection did not follow the current query order/anchor.");

        viewer.ClearSelection();
        Require(
            viewer.SelectedAssetCount == 0
            && viewer.SelectedAssetIndex == -1,
            "Viewer did not clear multi-selection state.");

        viewer.SelectAsset(0);

        long invokedIndex = -1;
        long detailIndex = -1;
        void OnAssetInvoked(object? _, long index) =>
            invokedIndex = index;
        void OnAssetDetailRequested(object? _, long index) =>
            detailIndex = index;
        viewer.AssetInvoked += OnAssetInvoked;
        viewer.AssetDetailRequested += OnAssetDetailRequested;

        RaiseKey(viewer, Key.I);
        Require(
            detailIndex == 0,
            "I did not request details for the selected image.");

        RaiseKey(viewer, Key.Enter);
        Require(
            invokedIndex == 0,
            "Enter did not invoke the selected image.");
        invokedIndex = -1;

        RaiseKey(viewer, Key.Space);
        Require(
            invokedIndex == 0,
            "Space did not invoke the selected image.");

        viewer.AssetInvoked -= OnAssetInvoked;
        viewer.AssetDetailRequested -= OnAssetDetailRequested;

        RaiseKey(viewer, Key.Right);
        Require(viewer.SelectedAssetIndex == 1, "Right-arrow navigation failed.");

        RaiseKey(viewer, Key.Down);
        Require(
            viewer.SelectedAssetIndex == 1 + viewer.Columns,
            "Down-arrow navigation failed.");

        RaiseKey(viewer, Key.Home);
        Require(viewer.SelectedAssetIndex == 0, "Home navigation failed.");

        RaiseKey(viewer, Key.End);
        Require(viewer.SelectedAssetIndex == 99_999, "End navigation failed.");

        viewer.SelectAsset(0);
        viewer.ScrollToAsset(99_900);
        await Task.Delay(75);
        Dispatcher.UIThread.RunJobs();

        Require(
            viewer.RealizedRowCount < 64,
            "Fast scroll caused row virtualization to expand with library size.");
        Require(
            viewer.Diagnostics.AttachedTiles < 512,
            "Fast scroll caused tile count to expand with library size.");
        Require(
            viewer.FirstVisibleAssetIndex is > 99_000,
            "Fast scroll did not move the visible viewport near the requested far asset.");

        window.Width = 760;
        for (var attempt = 0; attempt < 150; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            if (viewer.FirstVisibleAssetIndex is > 99_000)
            {
                break;
            }

            await Task.Delay(1);
        }

        Require(
            viewer.FirstVisibleAssetIndex is > 99_000,
            "Resize jumped from the current far viewport back to an offscreen selection.");

        viewer.SelectAsset(99_900, scrollIntoView: true);
        for (var attempt = 0;
             attempt < 150 && viewer.SelectedRealizedTileCount != 1;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            viewer.SelectedRealizedTileCount == 1,
            "Far selection did not render within the bounded realization window.");

        window.Width = 900;
        for (var attempt = 0; attempt < 150; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            if (viewer.SelectedRealizedTileCount == 1)
            {
                break;
            }

            await Task.Delay(1);
        }

        Require(
            viewer.SelectedAssetIndex == 99_900
            && viewer.SelectedRealizedTileCount == 1,
            "Resize lost the selected viewport anchor near the end of a 100k library.");

        viewer.SelectAsset(99_999);
        Require(
            viewer.SelectedAssetIndex == 99_999,
            "Viewer selection did not reach final 100k asset.");

        viewer.ScrollToAsset(99_999);
        for (var attempt = 0; attempt < 200; attempt++)
        {
            Dispatcher.UIThread.RunJobs();

            if (viewer.FirstVisibleAssetIndex is { } firstVisible
                && viewer.LastVisibleAssetIndex is { } lastVisible
                && firstVisible <= 99_999
                && lastVisible >= 99_999
                && viewer.IsAssetReady(99_999))
            {
                break;
            }

            await Task.Delay(1);
        }

        Require(
            viewer.FirstVisibleAssetIndex is { } finalFirst
            && viewer.LastVisibleAssetIndex is { } finalLast
            && finalFirst <= 99_999
            && finalLast >= 99_999
            && viewer.IsAssetReady(99_999),
            "ScrollIntoView did not make the final asset visible and ready.");

        Require(
            99_999 - viewer.FirstVisibleAssetIndex!.Value
                > (long)viewer.Columns * 3,
            "Final-asset smoke no longer exercises a viewport where the target is more than three rows after the first visible asset.");

        var columnsBeforeDpi = viewer.Columns;
        var selectedBeforeDpi = viewer.SelectedAssetIndex;
        window.SetRenderScaling(2.0);
        Dispatcher.UIThread.RunJobs();

        Require(
            Math.Abs(window.RenderScaling - 2.0) < 0.001,
            "Headless DPI scaling change was not applied.");
        Require(
            viewer.Columns == columnsBeforeDpi,
            "DPI scaling incorrectly changed DIP-based Viewer column count.");
        Require(
            viewer.SelectedAssetIndex == selectedBeforeDpi,
            "DPI scaling changed Viewer selection.");
        Require(
            viewer.FirstVisibleAssetIndex is > 99_000,
            "DPI scaling lost the far viewport anchor in a 100k library.");

        window.SetRenderScaling(1.0);
        Dispatcher.UIThread.RunJobs();
        Require(
            viewer.Columns == columnsBeforeDpi,
            "Restoring DPI scaling changed DIP-based Viewer column count.");

        window.Close();
        Dispatcher.UIThread.RunJobs();

        await viewer.DrainBitmapReleasesAsync()
            .WaitAsync(TimeSpan.FromSeconds(2));

        Require(
            viewer.Diagnostics.AttachedTiles == 0
            && viewer.Diagnostics.ReadyTiles == 0,
            "Viewer close did not detach all thumbnail tiles before visual-release drain completed.");
    }

    private static async Task VerifyBrowsePresentationParityAsync(
        string thumbnailPath)
    {
        await using var session =
            new ViewerSession(
                new DirectFixtureAssetProvider(
                    1,
                    organizationMetadata: true),
                new ImmediateThumbnailProvider(
                    thumbnailPath),
                new ViewerOptions
                {
                    TileWidth = 180,
                    TileHeight = 180,
                    TileSpacing = 8,
                    PrefetchRows = 0
                });

        var viewer =
            new ThumbnailViewerControl(session);
        var window =
            new Window
            {
                Width = 760,
                Height = 500,
                Content = viewer
            };

        window.Show();

        for (var attempt = 0;
             attempt < 250
             && !viewer.IsAssetReady(0);
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        var gridPresentation =
            viewer.GetRealizedTilePresentationForSmoke(0);
        Require(
            gridPresentation.Primary == "asset-000000.jpg"
            && gridPresentation.Secondary.Contains(
                "MB",
                StringComparison.Ordinal)
            && gridPresentation.Organization.Contains(
                '♥',
                StringComparison.Ordinal)
            && gridPresentation.Organization.Contains(
                "★★★★",
                StringComparison.Ordinal)
            && gridPresentation.ActionCount == 2,
            "Grid browse parity lost filename/size/favorite/rating or direct detail/open actions.");

        // Owner's #634 formal 4,063-image review: Grid display density
        // changed from 0 to 1 and subsequent browsing felt slower.
        // This lightweight headless regression cannot measure real GPU
        // present timing, but guards against losing ready decoded bitmaps
        // or regenerating already-resident sources during 1 -> 0 -> 1
        // (and large 2) density transitions.
        var originalThumbnailRequests = session.Diagnostics.ThumbnailRequests;
        foreach (var density in new[] { 0, 1, 2, 1 })
        {
            var beforeHits = viewer.WarmTileHitCountForSmoke;
            viewer.SetLayout(
                ViewerLayoutMode.Grid,
                density);

            for (var attempt = 0;
                 attempt < 250 && !viewer.IsAssetReady(0);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                viewer.IsAssetReady(0),
                $"Grid density {density} did not restore the visible tile.");
            Require(
                session.Diagnostics.ThumbnailRequests == originalThumbnailRequests,
                $"Grid density {density} initiated a redundant thumbnail source generation.");
            Require(
                viewer.WarmTileHitCountForSmoke > beforeHits,
                $"Grid density {density} did not synchronously reuse the decoded bitmap.");
            Require(
                viewer.FirstVisibleAssetIndex == 0,
                $"Grid density {density} lost the current viewport anchor.");
        }

        viewer.SetLayout(
            ViewerLayoutMode.List,
            densityLevel: 1);

        for (var attempt = 0;
             attempt < 250
             && (!viewer.IsAssetReady(0)
                 || viewer.RealizedRowCount == 0);
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        var listPresentation =
            viewer.GetRealizedTilePresentationForSmoke(0);
        Require(
            listPresentation.Primary == "asset-000000.jpg"
            && listPresentation.Secondary.Contains(
                "fixture/organized",
                StringComparison.Ordinal)
            && listPresentation.Secondary.Contains(
                "MB",
                StringComparison.Ordinal)
            && listPresentation.Secondary.Contains(
                '♥',
                StringComparison.Ordinal)
            && listPresentation.Secondary.Contains(
                "★★★★",
                StringComparison.Ordinal)
            && listPresentation.ActionCount == 2,
            "List browse parity lost folder/file-size/organization information or direct detail/open actions.");

        foreach (var width in new[] { 520d, 1200d })
        {
            window.Width = width;
            for (var attempt = 0;
                 attempt < 100
                 && !viewer.IsAssetReady(0);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            var responsivePresentation =
                viewer.GetRealizedTilePresentationForSmoke(0);
            Require(
                responsivePresentation.ActionCount == 2
                && !string.IsNullOrWhiteSpace(
                    responsivePresentation.Secondary),
                $"List browse information/actions were lost at {width:N0} DIP width.");
        }

        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task VerifyThumbnailFailureRecoveryAsync(
        string thumbnailPath)
    {
        foreach (var layoutMode in
                 new[]
                 {
                     ViewerLayoutMode.Grid,
                     ViewerLayoutMode.List
                 })
        {
            var thumbnailProvider =
                new ControlledFailureThumbnailProvider(
                    thumbnailPath);

            await using var session =
                new ViewerSession(
                    new DirectFixtureAssetProvider(1),
                    thumbnailProvider,
                    new ViewerOptions
                    {
                        TileWidth = 180,
                        TileHeight = 180,
                        TileSpacing = 8,
                        PrefetchRows = 0,
                        DecodedBitmapEntryLimit = 8,
                        DecodedBitmapByteLimit =
                            8L * 1024 * 1024
                    });

            var viewer =
                new ThumbnailViewerControl(
                    session,
                    layoutMode,
                    densityLevel: 1);
            var window =
                new Window
                {
                    Width = 760,
                    Height = 500,
                    Content = viewer
                };

            window.Show();

            for (var attempt = 0;
                 attempt < 250
                 && !viewer
                     .IsRealizedTileFailedForSmoke(0);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                viewer.IsRealizedTileFailedForSmoke(0)
                && !viewer.IsAssetReady(0),
                $"{layoutMode} thumbnail failure did not enter an explicit failed state.");

            var failedPresentation =
                viewer.GetRealizedTilePresentationForSmoke(
                    0);
            var failureReason =
                viewer.GetRealizedTileFailureReasonForSmoke(
                    0);

            Require(
                failedPresentation.Secondary.Contains(
                    "読み込めません",
                    StringComparison.Ordinal)
                && string.Equals(
                    failureReason,
                    "画像ファイルを読み込めませんでした。",
                    StringComparison.Ordinal)
                && failureReason is not null
                && !failureReason.Contains(
                    "private",
                    StringComparison.OrdinalIgnoreCase),
                $"{layoutMode} thumbnail failure exposed raw exception detail or lost the user-facing failure label.");

            viewer.SelectAsset(0);
            Require(
                viewer.SelectedAssetIndex == 0,
                $"{layoutMode} failed tile could not remain selectable.");

            var requestsBeforeRetry =
                thumbnailProvider.Requests;
            thumbnailProvider.AllowSuccess();
            viewer.RetryRealizedTileForSmoke(0);

            for (var attempt = 0;
                 attempt < 250
                 && !viewer.IsAssetReady(0);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                viewer.IsAssetReady(0)
                && !viewer
                    .IsRealizedTileFailedForSmoke(0)
                && thumbnailProvider.Requests
                    == requestsBeforeRetry + 1,
                $"{layoutMode} thumbnail retry did not recover through exactly one bounded user retry.");

            var recoveredPresentation =
                viewer.GetRealizedTilePresentationForSmoke(
                    0);
            Require(
                recoveredPresentation.Primary
                    == "asset-000000.jpg"
                && recoveredPresentation.ActionCount == 2,
                $"{layoutMode} thumbnail retry did not restore the normal browse presentation/actions.");

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await viewer.DrainBitmapReleasesAsync()
                .WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    private static async Task VerifyDetailViewerAsync(string previewPath)
    {
        var assets = new DirectFixtureAssetProvider(3);
        var provider = new DelayedDetailProvider(
            previewPath,
            TimeSpan.FromMilliseconds(160));

        await using var detailSession = new ViewerDetailSession(
            assets,
            provider,
            new ViewerDetailOptions
            {
                PreviewDecodedEntryLimit = 2,
                PreviewDecodedByteLimit = 4L * 1024 * 1024,
                OriginalDecodedByteLimit = 8L * 1024 * 1024,
                MinZoom = 0.05,
                MaxZoom = 8,
                ZoomStep = 1.25
            });

        await using var gridSession = new ViewerSession(
            assets,
            new ImmediateThumbnailProvider(previewPath),
            new ViewerOptions
            {
                PrefetchRows = 0,
                DecodedBitmapEntryLimit = 8,
                DecodedBitmapByteLimit = 8L * 1024 * 1024
            });

        var grid = new ThumbnailViewerControl(gridSession);
        var detail = new DetailViewerControl(detailSession);
        detail.BindGrid(grid);

        var layout = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("320,*")
        };
        layout.Children.Add(grid);
        Grid.SetColumn(detail, 1);
        layout.Children.Add(detail);

        var window = new Window
        {
            Width = 1200,
            Height = 800,
            Content = layout
        };

        window.Show();
        Dispatcher.UIThread.RunJobs();

        var fullScreenRequests = 0;
        var closeRequests = 0;
        detail.FullScreenToggleRequested +=
            (_, _) =>
                fullScreenRequests++;
        detail.CloseRequested +=
            (_, _) =>
                closeRequests++;

        RaiseKey(detail, Key.F11);
        Require(
            fullScreenRequests == 1,
            "F11 did not request focused-view full-screen toggle.");

        detail.RequestCloseForSmoke();
        Require(
            closeRequests == 1,
            "Integrated focused-view close command did not raise CloseRequested.");

        await detail.ActualSizeAsync();
        await detail.SetZoomAsync(2);
        Require(
            provider.OriginalRequests == 0,
            "Detail attempted original load with no selection.");

        grid.SelectAsset(1);
        await WaitForDetailAsync(
            detailSession,
            snapshot =>
                snapshot.SelectedIndex == 1
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        Require(
            provider.PreviewRequests == 1,
            "Detail selection did not request exactly one persistent preview.");
        Require(
            provider.OriginalRequests == 0,
            "Detail selection eagerly loaded the original before 1:1/high zoom.");
        Require(
            !detail.IsOriginal,
            "Detail incorrectly reported original residency while preview-only.");
        Require(
            detail.MetadataText.Contains("1024×768", StringComparison.Ordinal)
            && detail.MetadataText.Contains("png", StringComparison.Ordinal)
            && detail.IsMetadataInVisualTreeForSmoke
            && !detail.IsMetadataVisibleForSmoke,
            "Detail preview metadata was not available as hidden viewer UI without opening original.");

        detail.ToggleMetadataForSmoke();
        Dispatcher.UIThread.RunJobs();
        Require(
            detail.IsMetadataVisibleForSmoke
            && detail.MetadataBoundsInControlForSmoke.Width > 0
            && detail.MetadataBoundsInControlForSmoke.Height > 0,
            "Viewer info command did not expose metadata in the visual tree.");
        detail.ToggleMetadataForSmoke();
        Dispatcher.UIThread.RunJobs();
        Require(
            !detail.IsMetadataVisibleForSmoke,
            "Viewer info command did not hide metadata.");

        var densityOriginalBefore = provider.OriginalRequests;
        await detail.SetZoomAsync(0.5);
        Require(
            provider.OriginalRequests == densityOriginalBefore + 1
            && detailSession.Snapshot.IsOriginal,
            "Detail kept stretching a preview after requested source-pixel density exceeded the preview bitmap.");

        var sliderStartZoom = detail.Zoom;
        var sliderStart =
            detail.ZoomSliderValueForSmoke;
        await detail.SetZoomSliderForSmokeAsync(70);
        Dispatcher.UIThread.RunJobs();
        Require(
            Math.Abs(detail.Zoom - sliderStartZoom) > 0.001
            && Math.Abs(
                detail.ZoomSliderValueForSmoke - 70) < 0.5,
            "Viewer zoom slider did not drive the existing zoom pipeline.");

        var sliderBeforeWheel =
            detail.ZoomSliderValueForSmoke;
        await detail.ApplyWheelZoomForSmokeAsync(1);
        Dispatcher.UIThread.RunJobs();
        Require(
            detail.ZoomSliderValueForSmoke > sliderBeforeWheel,
            "Wheel zoom did not synchronize the visible zoom slider.");

        detail.Fit();
        Dispatcher.UIThread.RunJobs();
        Require(
            detail.FitCommandSelectedForSmoke
            && !detail.ActualSizeCommandSelectedForSmoke,
            "Fit did not visibly and accessibly identify the selected zoom mode.");

        await detailSession.SelectAsync(0);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 0
                && snapshot.State == ViewerDetailLoadState.PreviewReady);
        await detailSession.SelectAsync(1);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 1
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        var raceStartZoom = detail.Zoom;
        var raceFirst = detail.ZoomByAsync(detailSession.Options.ZoomStep);
        var raceSecond = detail.ZoomByAsync(detailSession.Options.ZoomStep);
        await Task.WhenAll(raceFirst, raceSecond);

        var expectedRaceZoom = Math.Clamp(
            raceStartZoom
            * detailSession.Options.ZoomStep
            * detailSession.Options.ZoomStep,
            detailSession.Options.MinZoom,
            detailSession.Options.MaxZoom);
        Require(
            Math.Abs(detail.Zoom - expectedRaceZoom) < 0.001,
            $"Concurrent zoom commands collapsed or completed out of order: actual={detail.Zoom}, expected={expectedRaceZoom}.");

        await detail.SelectAsync(0);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 0
                && snapshot.State == ViewerDetailLoadState.PreviewReady);
        await detail.SelectAsync(1);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 1
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        var originalBefore = provider.OriginalRequests;
        var originalFirst = detailSession.EnsureOriginalAsync();
        var originalSecond = detailSession.EnsureOriginalAsync();
        await Task.WhenAll(originalFirst, originalSecond);

        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.State == ViewerDetailLoadState.OriginalReady);

        Require(
            provider.OriginalRequests == originalBefore + 1,
            "Concurrent original requests were not coalesced.");
        Require(detailSession.Snapshot.IsOriginal, "Full-resolution original did not become active.");

        await detail.ActualSizeAsync();
        Require(
            Math.Abs(detail.Zoom - 1) < 0.001,
            "Actual-size command did not set 1:1 zoom.");
        Require(
            detail.ActualSizeCommandSelectedForSmoke
            && !detail.FitCommandSelectedForSmoke,
            "1:1 did not visibly and accessibly identify the selected zoom mode.");

        var twoXDisplay = DetailViewerControl.CalculateDisplaySize(
            new PixelSize(
                detailSession.Snapshot.Metadata!.Width,
                detailSession.Snapshot.Metadata.Height),
            1,
            2);
        Require(
            Math.Abs(twoXDisplay.Width - 512) < 0.001
            && Math.Abs(twoXDisplay.Height - 384) < 0.001,
            "Actual-size DPI conversion did not preserve one source pixel per physical pixel at 200% scaling.");

        await detail.SetZoomAsync(2);
        Dispatcher.UIThread.RunJobs();
        Require(
            Math.Abs(detail.Zoom - 2) < 0.001
            && detail.CanPanForSmoke,
            "Detail zoom command did not create a draggable oversized image.");
        Require(
            detail.UnselectedZoomCommandsForSmoke,
            "Free zoom kept a stale selected Fit or 1:1 button state.");

        Require(
            detail.HasPanCursorForSmoke,
            "Zoomed oversized image did not expose a visible pan affordance.");

        detail.PanBy(80, 60);
        Dispatcher.UIThread.RunJobs();
        Require(
            detail.PanOffset.X > 0 || detail.PanOffset.Y > 0,
            "Detail pan did not change scroll offset at high zoom.");

        RaiseKey(detail, Key.Right);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 2
                && snapshot.State == ViewerDetailLoadState.PreviewReady);
        Dispatcher.UIThread.RunJobs();

        Require(
            detail.Zoom < 2
            && detail.PanOffset.X < 0.001
            && detail.PanOffset.Y < 0.001,
            "Previous/next navigation retained stale zoom or pan instead of fitting the new asset.");

        await detail.SelectAsync(1);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 1
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        detail.Fit();
        Dispatcher.UIThread.RunJobs();
        Require(
            detail.Zoom > 0
            && detail.Zoom <= detailSession.Options.MaxZoom,
            "Detail fit produced an invalid zoom.");

        var wheelStartZoom = detail.Zoom;
        var wheelStartPan = detail.PanOffset;
        await detail.ApplyWheelZoomForSmokeAsync(1);
        Dispatcher.UIThread.RunJobs();
        Require(
            detail.Zoom > wheelStartZoom,
            "Focused-view wheel gesture did not zoom in.");

        var afterZoom = detail.Zoom;
        var afterZoomPan = detail.PanOffset;
        await detail.ApplyWheelZoomForSmokeAsync(0);
        Dispatcher.UIThread.RunJobs();
        Require(
            Math.Abs(detail.Zoom - afterZoom) < 0.001
            && detail.PanOffset == afterZoomPan,
            "A non-vertical wheel gesture mutated focused-view pan/zoom state.");

        detail.Fit();
        Dispatcher.UIThread.RunJobs();
        Require(
            detail.PanOffset.X < 0.001
            && detail.PanOffset.Y < 0.001,
            $"Fit did not clear pan after wheel zoom: before={wheelStartPan}, after={detail.PanOffset}.");

        var keyboardZoomStart =
            detail.Zoom;
        RaiseKey(
            detail,
            Key.OemPlus);
        for (var attempt = 0;
             attempt < 100
             && detail.Zoom <= keyboardZoomStart;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }
        Require(
            detail.Zoom > keyboardZoomStart,
            "Viewer '+' shortcut did not zoom in.");

        var keyboardZoomPeak =
            detail.Zoom;
        RaiseKey(
            detail,
            Key.OemMinus);
        for (var attempt = 0;
             attempt < 100
             && detail.Zoom >= keyboardZoomPeak;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }
        Require(
            detail.Zoom < keyboardZoomPeak,
            "Viewer '-' shortcut did not zoom out.");

        detail.Fit();
        Dispatcher.UIThread.RunJobs();

        var viewportBounds =
            detail.ViewportBoundsInControlForSmoke;
        var imageBounds =
            detail.ImageBoundsInControlForSmoke;
        var imageCenterX =
            imageBounds.X
            + (imageBounds.Width / 2);
        var imageCenterY =
            imageBounds.Y
            + (imageBounds.Height / 2);
        var viewportCenterX =
            viewportBounds.X
            + (viewportBounds.Width / 2);
        var viewportCenterY =
            viewportBounds.Y
            + (viewportBounds.Height / 2);

        Require(
            Math.Abs(
                imageCenterX
                - viewportCenterX) <= 1.5
            && Math.Abs(
                imageCenterY
                - viewportCenterY) <= 1.5,
            "Fit image did not start visually centered in the Viewer viewport.");

        var topChromeBounds =
            detail.TopChromeBoundsInControlForSmoke;
        var toolbarBounds =
            detail.ToolbarBoundsInControlForSmoke;
        var utilityBounds =
            detail.UtilityBoundsInControlForSmoke;
        var previousBounds =
            detail.PreviousBoundsInControlForSmoke;
        var nextBounds =
            detail.NextBoundsInControlForSmoke;
        var closeBounds =
            detail.CloseButtonBoundsInControlForSmoke;
        var zoomSliderBounds =
            detail.ZoomSliderBoundsInControlForSmoke;

        Require(
            detail.UsesLightweightChromeForSmoke,
            "Focused Viewer chrome regressed to heavy bordered command blocks.");

        Require(
            topChromeBounds.Top >= viewportBounds.Top
            && topChromeBounds.Bottom <= viewportBounds.Top + 96
            && topChromeBounds.Left >= viewportBounds.Left
            && topChromeBounds.Right <= viewportBounds.Right
            && toolbarBounds.Left >= topChromeBounds.Left
            && toolbarBounds.Right <= topChromeBounds.Right
            && toolbarBounds.Top >= topChromeBounds.Top
            && toolbarBounds.Bottom <= topChromeBounds.Bottom
            && utilityBounds.Left >= topChromeBounds.Left
            && utilityBounds.Right <= topChromeBounds.Right
            && utilityBounds.Top >= topChromeBounds.Top
            && utilityBounds.Bottom <= topChromeBounds.Bottom
            && toolbarBounds.Right + 4 <= utilityBounds.Left
            && previousBounds.Left >= viewportBounds.Left
            && previousBounds.Right <= viewportBounds.Left + 96
            && previousBounds.Width <= 36.5
            && nextBounds.Right <= viewportBounds.Right
            && nextBounds.Left >= viewportBounds.Right - 96
            && nextBounds.Width <= 36.5
            && closeBounds.Left >= utilityBounds.Left
            && closeBounds.Right <= utilityBounds.Right
            && closeBounds.Top >= utilityBounds.Top
            && closeBounds.Bottom <= utilityBounds.Bottom
            && zoomSliderBounds.Left >= toolbarBounds.Left
            && zoomSliderBounds.Right <= toolbarBounds.Right
            && zoomSliderBounds.Top >= toolbarBounds.Top
            && zoomSliderBounds.Bottom <= toolbarBounds.Bottom,
            "Viewer top chrome lost its single coherent safe-band layout or navigation controls became visually heavy.");

        detail.FocusCloseForSmoke();
        detail.FadeChromeForSmoke();
        Require(
            detail.IsChromeVisibleForSmoke,
            "Viewer chrome auto-hid while a chrome command held keyboard focus.");

        detail.Focus();
        detail.FadeChromeForSmoke();
        Require(
            detail.IsChromeNonBlockingForSmoke,
            "Idle Viewer chrome remained visible or intercepted the image surface.");

        detail.RevealChromeForSmoke();
        Require(
            detail.IsChromeVisibleForSmoke,
            "Viewer chrome did not fully return after interaction.");

        await detailSession.SelectAsync(0);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 0
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        var cancelledBefore = provider.CancelledOriginals;
        var staleOriginal = detailSession.EnsureOriginalAsync();

        for (var attempt = 0;
             attempt < 300 && provider.ActiveOriginalLoads == 0;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            provider.ActiveOriginalLoads > 0,
            "Rapid-navigation test never started original decode.");

        // A user can leave the explicit Info overlay open while the
        // current image loads an original. The loading/error status must
        // remain visible beneath it, rather than occupy the same bottom
        // coordinates. Validate the actual mounted Avalonia geometry.
        detail.ToggleMetadataForSmoke();
        for (var feedbackAttempt = 0;
             feedbackAttempt < 30
             && !detail.IsStatusVisibleForSmoke;
             feedbackAttempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Dispatcher.UIThread.RunJobs();
        var loadingStatus = detail.StatusBoundsInControlForSmoke;
        var expandedMetadata = detail.MetadataBoundsInControlForSmoke;
        var feedbackViewport = detail.ViewportBoundsInControlForSmoke;
        Require(
            detail.IsMetadataVisibleForSmoke
            && detail.IsStatusVisibleForSmoke
            && expandedMetadata.Height > 0
            && loadingStatus.Height > 0
            && expandedMetadata.Bottom + 7
                <= loadingStatus.Top
            && loadingStatus.Bottom
                <= feedbackViewport.Bottom + 0.5,
            "Focused Viewer metadata covered the active loading status instead of sharing a non-overlapping bottom feedback lane.");

        await detailSession.SelectAsync(2);
        await staleOriginal;

        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 2
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        Dispatcher.UIThread.RunJobs();
        var metadataAfterLoad =
            detail.MetadataBoundsInControlForSmoke;
        Require(
            detail.IsMetadataVisibleForSmoke
            && !detail.IsStatusVisibleForSmoke
            && Math.Abs(
                metadataAfterLoad.Bottom
                - (detail.ViewportBoundsInControlForSmoke.Bottom - 16))
                <= 1.5,
            "Viewer Info overlay did not return to its original bottom edge after the loading feedback cleared.");
        detail.ToggleMetadataForSmoke();
        Dispatcher.UIThread.RunJobs();

        Require(
            provider.CancelledOriginals > cancelledBefore,
            "Rapid navigation did not cancel stale original decode.");

        await detailSession.SelectAsync(0);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 0
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        var firstCrossSelectionOriginal = detailSession.EnsureOriginalAsync();
        for (var attempt = 0;
             attempt < 300 && provider.ActiveOriginalLoads == 0;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            provider.ActiveOriginalLoads == 1,
            "Cross-selection admission test never started the first original.");

        await detailSession.SelectAsync(1);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 1
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        var secondCrossSelectionOriginal = detailSession.EnsureOriginalAsync();
        await Task.WhenAll(
            firstCrossSelectionOriginal,
            secondCrossSelectionOriginal);

        Require(
            provider.PeakActiveOriginalLoads == 1,
            $"Full-resolution providers overlapped across selections: peak={provider.PeakActiveOriginalLoads}.");

        // Return to a different preview state before exercising Grid-driven
        // selection. The prior assertion intentionally leaves index 1 in
        // OriginalReady, so selecting index 1 again would be a no-op.
        await detailSession.SelectAsync(0);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 0
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        grid.SelectAsset(1);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 1
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        RaiseKey(detail, Key.Right);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 2
                && snapshot.State == ViewerDetailLoadState.PreviewReady);
        Require(
            grid.SelectedAssetIndex == 2,
            "Detail previous/next navigation did not synchronize Grid selection.");

        await detail.SelectAsync(0);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 0
                && snapshot.State == ViewerDetailLoadState.PreviewReady);
        await detail.SetZoomAsync(2);
        detail.PanBy(80, 60);
        Dispatcher.UIThread.RunJobs();

        await Task.Run(
            async () => await detailSession.SelectAsync(1));
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 1
                && snapshot.State == ViewerDetailLoadState.PreviewReady);
        Dispatcher.UIThread.RunJobs();

        Require(
            detail.Zoom < 2
            && detail.PanOffset.X < 0.001
            && detail.PanOffset.Y < 0.001,
            "External session selection retained stale Detail zoom or pan.");
        Require(
            grid.SelectedAssetIndex == 1,
            "Background session selection did not synchronize Grid on the UI dispatcher.");

        await detail.ActualSizeAsync();
        Require(
            detailSession.Snapshot.IsOriginal,
            "Reattach test did not establish an original before detaching Detail.");

        layout.Children.Remove(detail);
        Dispatcher.UIThread.RunJobs();

        Require(
            detailSession.Snapshot.State == ViewerDetailLoadState.Empty
            && detailSession.Snapshot.Bitmap is null,
            "Temporary Detail detach did not release the active image lifetime.");

        layout.Children.Add(detail);
        Grid.SetColumn(detail, 1);
        Dispatcher.UIThread.RunJobs();

        await WaitForDetailAsync(
            detailSession,
            snapshot =>
                snapshot.SelectedIndex == grid.SelectedAssetIndex
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        grid.SelectAsset(0);
        await WaitForDetailAsync(
            detailSession,
            static snapshot =>
                snapshot.SelectedIndex == 0
                && snapshot.State == ViewerDetailLoadState.PreviewReady);
        Require(
            detail.SelectedAssetIndex == 0,
            "Detail did not restore Grid selection synchronization after reattach.");

        await using (var budgetSession = new ViewerDetailSession(
                         assets,
                         provider,
                         new ViewerDetailOptions
                         {
                             PreviewDecodedEntryLimit = 2,
                             PreviewDecodedByteLimit = 4L * 1024 * 1024,
                             OriginalDecodedByteLimit = 1024
                         }))
        {
            await budgetSession.SelectAsync(0);
            await WaitForDetailAsync(
                budgetSession,
                static snapshot =>
                    snapshot.State == ViewerDetailLoadState.PreviewReady);

            await budgetSession.EnsureOriginalAsync();
            var budgetSnapshot = budgetSession.Snapshot;

            Require(
                budgetSnapshot.State == ViewerDetailLoadState.PreviewReady
                && budgetSnapshot.Bitmap is not null
                && !budgetSnapshot.IsOriginal
                && !string.IsNullOrWhiteSpace(budgetSnapshot.ErrorMessage),
                "Original budget failure did not safely retain preview state.");
        }

        await detail.ActualSizeAsync();
        Require(
            detailSession.Snapshot.IsOriginal,
            "Detail detach test did not establish an original bitmap.");

        detail.UnbindGrid();
        window.Close();
        Dispatcher.UIThread.RunJobs();

        Require(
            detailSession.Snapshot.State == ViewerDetailLoadState.Empty
            && detailSession.Snapshot.Bitmap is null,
            "Detaching Detail did not release the selected bitmap lifetime.");
    }

    private static async Task VerifyOriginalReleaseFenceBlocksAdmissionAsync(
        string previewPath)
    {
        var provider = new DelayedDetailProvider(
            previewPath,
            TimeSpan.Zero);
        await using var session = new ViewerDetailSession(
            new DirectFixtureAssetProvider(2),
            provider,
            new ViewerDetailOptions
            {
                PreviewDecodedEntryLimit = 2,
                PreviewDecodedByteLimit = 4L * 1024 * 1024,
                OriginalDecodedByteLimit = 8L * 1024 * 1024
            });

        var releaseFence =
            new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseObserved =
            new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);

        session.SetOriginalReleaseHandler(
            original =>
            {
                releaseObserved.TrySetResult();
                return original.DisposeAfterAsync(
                    releaseFence.Task);
            });

        await session.SelectAsync(0);
        await session.EnsureOriginalAsync();

        Require(
            provider.OriginalRequests == 1
            && session.Snapshot.IsOriginal,
            "Release-fence test did not establish the first original.");

        await session.SelectAsync(1);
        await releaseObserved.Task.WaitAsync(
            TimeSpan.FromSeconds(2));

        var secondOriginal =
            session.EnsureOriginalAsync();

        Require(
            !secondOriginal.IsCompleted,
            "Second original admission ignored the pending visual release fence.");
        Require(
            provider.OriginalRequests == 1,
            "Second original provider load started before the prior visual release fence completed.");

        releaseFence.TrySetResult();

        await secondOriginal.WaitAsync(
            TimeSpan.FromSeconds(2));

        Require(
            provider.OriginalRequests == 2
            && session.Snapshot.IsOriginal
            && session.Snapshot.SelectedIndex == 1,
            "Second original did not proceed after the visual release fence completed.");
    }

    private static async Task VerifyHeadlessDetailSessionShutdownAsync(
        string previewPath)
    {
        Require(
            Application.Current is null,
            "Headless detail teardown test must execute before Avalonia Application startup.");

        // This is how NativeAOT --product-smoke uses the Viewer Core:
        // the session was opened, but no visual tree, preview decode or
        // dispatcher message loop has ever been created. It must drain
        // without queuing UI-thread work that cannot be pumped.
        var session = new ViewerDetailSession(
            new DirectFixtureAssetProvider(0),
            new DelayedDetailProvider(
                previewPath,
                TimeSpan.Zero));
        await session.DisposeAsync().AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2));
        Require(
            session.PreviewBitmapCache.Diagnostics.EntryCount == 0,
            "Headless Viewer Detail disposal retained preview cache entries.");
    }

    private static async Task VerifyDetailSessionShutdownAsync(
        string previewPath)
    {
        var provider = new BlockingPreviewDetailProvider(
            previewPath);
        var session = new ViewerDetailSession(
            new DirectFixtureAssetProvider(1),
            provider);

        var selection = session.SelectAsync(0);
        await provider.Started.WaitAsync(
            TimeSpan.FromSeconds(2));

        var firstDispose = session.DisposeAsync().AsTask();
        var secondDispose = session.DisposeAsync().AsTask();

        await provider.CancellationObserved.WaitAsync(
            TimeSpan.FromSeconds(2));

        Require(
            !firstDispose.IsCompleted
            && !secondDispose.IsCompleted,
            "Concurrent Detail DisposeAsync returned before active selection work drained.");

        provider.AllowExit();

        await Task.WhenAll(
            firstDispose,
            secondDispose).WaitAsync(
                TimeSpan.FromSeconds(2));
        await selection.WaitAsync(
            TimeSpan.FromSeconds(2));

        Require(
            provider.ActivePreviewLoads == 0,
            "Detail DisposeAsync returned before preview provider work drained.");
        Require(
            session.PreviewBitmapCache.Diagnostics.ActiveDecodes == 0,
            "Detail DisposeAsync returned before preview cache decode drained.");
    }

    private static async Task VerifyDetailObserverIsolationAsync(
        string previewPath)
    {
        var session = new ViewerDetailSession(
            new DirectFixtureAssetProvider(1),
            new DelayedDetailProvider(
                previewPath,
                TimeSpan.FromMilliseconds(10)));

        var stateNotifications = 0;
        var selectionNotifications = 0;

        session.StateChanged += static (_, _) =>
            throw new InvalidOperationException(
                "Synthetic StateChanged observer failure.");
        session.StateChanged += (_, _) =>
            Interlocked.Increment(ref stateNotifications);
        session.SelectedIndexChanged += static (_, _) =>
            throw new InvalidOperationException(
                "Synthetic SelectedIndexChanged observer failure.");
        session.SelectedIndexChanged += (_, _) =>
            Interlocked.Increment(ref selectionNotifications);

        await session.SelectAsync(0);
        await WaitForDetailAsync(
            session,
            static snapshot =>
                snapshot.State == ViewerDetailLoadState.PreviewReady);

        Require(
            stateNotifications >= 2,
            "Throwing StateChanged observer prevented later observers or state publication.");
        Require(
            selectionNotifications == 1,
            "Throwing SelectedIndexChanged observer interrupted selection publication.");

        await session.DisposeAsync();
    }

    private static async Task VerifyDetailSelectionCallerCancellationAsync(
        string previewPath)
    {
        var assets = new DirectFixtureAssetProvider(1);
        var provider = new DelayedDetailProvider(
            previewPath,
            TimeSpan.FromMilliseconds(10),
            previewDelay: TimeSpan.FromMilliseconds(120));

        await using var session = new ViewerDetailSession(
            assets,
            provider);

        using var cancellation = new CancellationTokenSource();
        var cancelledSelection = session.SelectAsync(
            0,
            cancellation.Token);

        for (var attempt = 0;
             attempt < 300 && provider.ActivePreviewLoads == 0;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            provider.ActivePreviewLoads == 1,
            "Caller-cancellation regression never entered preview loading.");

        cancellation.Cancel();
        await ExpectCancellationAsync(cancelledSelection);

        Require(
            session.Snapshot.SelectedIndex == 0
            && session.Snapshot.State == ViewerDetailLoadState.Error
            && session.Snapshot.Bitmap is null,
            $"Caller-cancelled selection was not left retryable: state={session.Snapshot.State}, index={session.Snapshot.SelectedIndex}.");
        Require(
            provider.CancelledPreviews > 0,
            "Preview provider did not observe caller cancellation.");

        await session.SelectAsync(0);
        await WaitForDetailAsync(
            session,
            static snapshot =>
                snapshot.SelectedIndex == 0
                && snapshot.State == ViewerDetailLoadState.PreviewReady
                && snapshot.Bitmap is not null);

        Require(
            provider.PreviewRequests >= 2,
            "Retrying the same asset after caller cancellation was incorrectly short-circuited.");

        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();

        await ExpectCancellationAsync(
            session.SelectAsync(0, preCancelled.Token));

        Require(
            session.Snapshot.State == ViewerDetailLoadState.PreviewReady
            && session.Snapshot.SelectedIndex == 0,
            "A pre-cancelled no-op selection corrupted the existing ready snapshot.");

        using var completedCaller = new CancellationTokenSource();
        session.Clear();
        await session.SelectAsync(0, completedCaller.Token);
        await WaitForDetailAsync(
            session,
            static snapshot =>
                snapshot.SelectedIndex == 0
                && snapshot.State == ViewerDetailLoadState.PreviewReady
                && snapshot.Bitmap is not null);

        completedCaller.Cancel();

        await session.EnsureOriginalAsync();
        await WaitForDetailAsync(
            session,
            static snapshot =>
                snapshot.State == ViewerDetailLoadState.OriginalReady
                && snapshot.IsOriginal);

        Require(
            session.Snapshot.IsOriginal,
            "Cancelling a caller token after SelectAsync completed poisoned the active selection lifetime.");

        session.Clear();
        await session.SelectAsync(0);
        await WaitForDetailAsync(
            session,
            static snapshot =>
                snapshot.State == ViewerDetailLoadState.PreviewReady);

        var originalRequestsBeforeCancelledWait =
            provider.OriginalRequests;
        using (var cancelledOriginalWait =
               new CancellationTokenSource())
        {
            var originalWait = session.EnsureOriginalAsync(
                cancelledOriginalWait.Token);

            for (var attempt = 0;
                 attempt < 300 && provider.ActiveOriginalLoads == 0;
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                provider.ActiveOriginalLoads == 1,
                "Original caller-cancellation matrix never started the shared original load.");

            cancelledOriginalWait.Cancel();
            await ExpectCancellationAsync(originalWait);
        }

        await WaitForDetailAsync(
            session,
            static snapshot =>
                snapshot.State == ViewerDetailLoadState.OriginalReady
                && snapshot.IsOriginal);

        Require(
            provider.OriginalRequests
                == originalRequestsBeforeCancelledWait + 1,
            "Cancelling an EnsureOriginalAsync waiter cancelled or duplicated the shared selection load.");

        session.Clear();
        await session.SelectAsync(0);
        var originalRequestsBeforePreCancelled =
            provider.OriginalRequests;

        using (var preCancelledOriginal =
               new CancellationTokenSource())
        {
            preCancelledOriginal.Cancel();
            await ExpectCancellationAsync(
                session.EnsureOriginalAsync(
                    preCancelledOriginal.Token));
        }

        Require(
            session.Snapshot.State
                == ViewerDetailLoadState.PreviewReady
            && provider.OriginalRequests
                == originalRequestsBeforePreCancelled,
            "Pre-cancelled EnsureOriginalAsync mutated state or started a provider load.");

        using var cancelledCommand = new CancellationTokenSource();
        cancelledCommand.Cancel();

        var detail = new DetailViewerControl(session);
        var zoomBefore = detail.Zoom;

        await ExpectCancellationAsync(
            detail.SetZoomAsync(2, cancelledCommand.Token));
        Require(
            Math.Abs(detail.Zoom - zoomBefore) < 0.001,
            "Pre-cancelled SetZoomAsync mutated zoom.");

        await ExpectCancellationAsync(
            detail.ZoomByAsync(1.25, cancelledCommand.Token));
        Require(
            Math.Abs(detail.Zoom - zoomBefore) < 0.001,
            "Pre-cancelled ZoomByAsync mutated zoom.");

        await ExpectCancellationAsync(
            detail.ActualSizeAsync(cancelledCommand.Token));
        Require(
            Math.Abs(detail.Zoom - zoomBefore) < 0.001,
            "Pre-cancelled ActualSizeAsync mutated zoom.");

        await ExpectCancellationAsync(
            session.EnsureOriginalAsync(cancelledCommand.Token));
        Require(
            session.Snapshot.State == ViewerDetailLoadState.PreviewReady,
            "Pre-cancelled EnsureOriginalAsync mutated the current preview state.");
    }

    private static async Task VerifyUnknownMetadataPromotionAsync(
        string previewPath)
    {
        var assets = new DirectFixtureAssetProvider(
            1,
            width: null,
            height: null);
        var provider = new DelayedDetailProvider(
            previewPath,
            TimeSpan.FromMilliseconds(30),
            originalWidth: 16,
            originalHeight: 16);

        await using var session = new ViewerDetailSession(
            assets,
            provider,
            new ViewerDetailOptions
            {
                PreviewDecodedEntryLimit = 2,
                PreviewDecodedByteLimit = 4L * 1024 * 1024,
                OriginalDecodedByteLimit = 4L * 1024 * 1024,
                MinZoom = 0.05,
                MaxZoom = 1000,
                ZoomStep = 1.25
            });

        var detail = new DetailViewerControl(session);
        var window = new Window
        {
            Width = 800,
            Height = 600,
            Content = detail
        };

        window.Show();
        Dispatcher.UIThread.RunJobs();

        await detail.SelectAsync(0);
        await WaitForDetailAsync(
            session,
            static snapshot =>
                snapshot.SelectedIndex == 0
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        detail.Fit();
        var previewZoom = detail.Zoom;
        var expectedPromotedZoom = Math.Clamp(
            DetailViewerControl.CalculatePromotedZoom(
                session.Snapshot.Bitmap!.PixelSize,
                new PixelSize(16, 16),
                Math.Clamp(
                    previewZoom
                    * session.Options.ZoomStep
                    * session.Options.ZoomStep,
                    session.Options.MinZoom,
                    session.Options.MaxZoom)),
            session.Options.MinZoom,
            session.Options.MaxZoom);

        var firstZoom = detail.ZoomByAsync(session.Options.ZoomStep);
        var secondZoom = detail.ZoomByAsync(session.Options.ZoomStep);
        await Task.WhenAll(firstZoom, secondZoom);

        Require(
            session.Snapshot.IsOriginal,
            "Unknown-metadata zoom did not promote the preview to the original.");
        Require(
            Math.Abs(detail.Zoom - expectedPromotedZoom) < 0.001,
            $"Preview-to-original promotion changed visual scale: actual={detail.Zoom}, expected={expectedPromotedZoom}.");

        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task VerifyUnknownMetadataPromotionReversalAsync(
        string previewPath)
    {
        var assets = new DirectFixtureAssetProvider(
            1,
            width: null,
            height: null);
        var provider = new DelayedDetailProvider(
            previewPath,
            TimeSpan.FromMilliseconds(120),
            originalWidth: 16,
            originalHeight: 16);

        await using var session = new ViewerDetailSession(
            assets,
            provider,
            new ViewerDetailOptions
            {
                PreviewDecodedEntryLimit = 2,
                PreviewDecodedByteLimit = 4L * 1024 * 1024,
                OriginalDecodedByteLimit = 4L * 1024 * 1024,
                MinZoom = 0.01,
                MaxZoom = 1000,
                ZoomStep = 1.25
            });

        var detail = new DetailViewerControl(session);
        var window = new Window
        {
            Width = 800,
            Height = 600,
            Content = detail
        };

        window.Show();
        Dispatcher.UIThread.RunJobs();

        await detail.SelectAsync(0);
        await WaitForDetailAsync(
            session,
            static snapshot =>
                snapshot.SelectedIndex == 0
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        await detail.SetZoomAsync(0.8);
        var previewBasis = session.Snapshot.Bitmap!.PixelSize;

        var promote = detail.ZoomByAsync(session.Options.ZoomStep);

        for (var attempt = 0;
             attempt < 300 && provider.ActiveOriginalLoads == 0;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            provider.ActiveOriginalLoads == 1,
            "Reverse zoom race never started the original decode.");

        await detail.ZoomByAsync(0.5);
        var previewZoomAfterReversal = detail.Zoom;

        Require(
            Math.Abs(previewZoomAfterReversal - 0.5) < 0.001,
            $"Reverse zoom command did not commit in preview space: {previewZoomAfterReversal}.");

        var expectedOriginalZoom = Math.Clamp(
            DetailViewerControl.CalculatePromotedZoom(
                previewBasis,
                new PixelSize(16, 16),
                previewZoomAfterReversal),
            session.Options.MinZoom,
            session.Options.MaxZoom);

        await promote;
        await WaitForDetailAsync(
            session,
            static snapshot =>
                snapshot.State == ViewerDetailLoadState.OriginalReady);

        for (var attempt = 0;
             attempt < 300
             && Math.Abs(detail.Zoom - expectedOriginalZoom) >= 0.001;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }

        Require(
            Math.Abs(detail.Zoom - expectedOriginalZoom) < 0.001,
            $"Late original reinterpreted committed preview zoom: actual={detail.Zoom}, expected={expectedOriginalZoom}.");

        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task VerifyOriginalFailureKeepsFitAsync(
        string previewPath)
    {
        var assets = new DirectFixtureAssetProvider(
            1,
            width: 16,
            height: 12);
        var provider = new DelayedDetailProvider(
            previewPath,
            TimeSpan.FromMilliseconds(10),
            originalWidth: 16,
            originalHeight: 12);

        await using var session = new ViewerDetailSession(
            assets,
            provider,
            new ViewerDetailOptions
            {
                PreviewDecodedEntryLimit = 2,
                PreviewDecodedByteLimit = 4L * 1024 * 1024,
                OriginalDecodedByteLimit = 128,
                MinZoom = 0.05,
                MaxZoom = 100,
                ZoomStep = 1.25
            });

        var detail = new DetailViewerControl(session);
        var window = new Window
        {
            Width = 800,
            Height = 600,
            Content = detail
        };

        window.Show();
        Dispatcher.UIThread.RunJobs();

        await detail.SelectAsync(0);
        await WaitForDetailAsync(
            session,
            static snapshot =>
                snapshot.SelectedIndex == 0
                && snapshot.State == ViewerDetailLoadState.PreviewReady);

        detail.Fit();
        Require(detail.IsFitMode, "Detail did not start the failure test in Fit mode.");

        await detail.SetZoomAsync(1);

        Require(
            session.Snapshot.State == ViewerDetailLoadState.PreviewReady
            && !session.Snapshot.IsOriginal
            && !string.IsNullOrWhiteSpace(session.Snapshot.ErrorMessage),
            "Original failure did not safely retain the preview.");
        Require(
            detail.IsFitMode,
            "Failed original promotion incorrectly disabled Fit mode.");

        var beforeResize = detail.Zoom;
        window.Width = 480;
        window.Height = 360;
        Dispatcher.UIThread.RunJobs();

        Require(
            detail.IsFitMode,
            "Window resize after original failure left Fit mode.");
        Require(
            detail.Zoom < beforeResize,
            $"Fit did not react to resize after original failure: before={beforeResize}, after={detail.Zoom}.");

        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<ViewerDetailSnapshot> WaitForDetailAsync(
        ViewerDetailSession session,
        Func<ViewerDetailSnapshot, bool> predicate)
    {
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            var snapshot = session.Snapshot;

            if (predicate(snapshot))
            {
                return snapshot;
            }

            await Task.Delay(1);
        }

        throw new InvalidOperationException(
            $"Detail viewer did not reach expected state; current={session.Snapshot.State}, index={session.Snapshot.SelectedIndex}.");
    }

    private static void RaiseKey(InputElement viewer, Key key)
    {
        viewer.RaiseEvent(
            new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = key
            });
    }

    private static async Task ExpectCancellationAsync(Task task)
    {
        try
        {
            await task;
            throw new InvalidOperationException("Expected cancellation did not occur.");
        }
        catch (OperationCanceledException)
        {
        }
    }
}

internal sealed class TestApplication : Application
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<TestApplication>()
            .UseHarfBuzz()
            .UseSkia()
            .UseHeadless(
                new AvaloniaHeadlessPlatformOptions
                {
                    UseHeadlessDrawing = false,
                    OverlayPopups = false
                });

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
    }
}

internal sealed class FixturePageSource(long count) : IViewerPageSource
{
    public long Count { get; } = count;

    public ValueTask<ViewerAssetPage> GetPageAsync(
        int limit,
        ViewerPageCursor? cursor = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var start = cursor is { } value
            ? value.AssetId
            : 0;

        if (start >= Count)
        {
            return ValueTask.FromResult(new ViewerAssetPage([], null));
        }

        var take = checked((int)Math.Min(limit, Count - start));
        var items = new ViewerAsset[take];

        for (var offset = 0; offset < take; offset++)
        {
            var index = start + offset;
            items[offset] = Fixture(index);
        }

        ViewerPageCursor? next = start + take < Count
            ? new ViewerPageCursor(Count - (start + take), start + take)
            : null;

        return ValueTask.FromResult(new ViewerAssetPage(items, next));
    }

    private static ViewerAsset Fixture(long index) =>
        new(
            index + 1,
            1,
            $"fixture/{index:D6}.jpg",
            $"asset-{index:D6}.jpg",
            10_000 + index,
            DateTimeOffset.UnixEpoch.AddSeconds(index).UtcDateTime.Ticks);
}

internal sealed class DelayedAssetProvider(
    long count,
    TimeSpan delay) : IViewerAssetProvider
{
    private int _active;
    private int _cancelled;

    public long Count { get; } = count;

    public int Active => Volatile.Read(ref _active);

    public int Cancelled => Volatile.Read(ref _cancelled);

    public async ValueTask<ViewerAsset> GetAssetAsync(
        long index,
        CancellationToken cancellationToken = default)
    {
        if ((ulong)index >= (ulong)Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        Interlocked.Increment(ref _active);
        try
        {
            try
            {
                await Task.Delay(
                    delay,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _cancelled);
                throw;
            }

            return new ViewerAsset(
                index + 1,
                1,
                $"fixture/{index:D6}.jpg",
                $"asset-{index:D6}.jpg",
                10_000 + index,
                DateTimeOffset.UnixEpoch
                    .AddSeconds(index)
                    .UtcDateTime.Ticks);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }
}

internal sealed class DirectFixtureAssetProvider(
    long count,
    int? width = 1024,
    int? height = 768,
    string? format = "png",
    bool organizationMetadata = false) : IViewerAssetProvider
{
    public long Count { get; } = count;

    public ValueTask<ViewerAsset> GetAssetAsync(
        long index,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if ((ulong)index >= (ulong)Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return ValueTask.FromResult(
            new ViewerAsset(
                index + 1,
                1,
                organizationMetadata
                    ? $"fixture/organized/asset-{index:D6}.jpg"
                    : $"fixture/{index:D6}.jpg",
                $"asset-{index:D6}.jpg",
                organizationMetadata
                    ? 5L * 1024 * 1024
                    : 10_000 + index,
                DateTimeOffset.UnixEpoch.AddSeconds(index).UtcDateTime.Ticks,
                width,
                height,
                format,
                CreatedAtUtcTicks:
                    DateTimeOffset.UnixEpoch
                        .AddSeconds(index)
                        .UtcDateTime.Ticks,
                Rating:
                    organizationMetadata
                        ? 4
                        : null,
                Favorite:
                    organizationMetadata));
    }
}

internal sealed class StalledFirstBackgroundThumbnailProvider(
    string path) : IViewerThumbnailProvider
{
    private readonly TaskCompletionSource _release =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _blockedAssetId;
    private int _backgroundRequests;
    private int _cancelledBackgroundRequests;

    public int CancelledBackgroundRequests =>
        Volatile.Read(ref _cancelledBackgroundRequests);

    public long BlockedAssetId =>
        Interlocked.Read(ref _blockedAssetId);

    public int BackgroundRequests =>
        Volatile.Read(ref _backgroundRequests);

    public void Release() => _release.TrySetResult();

    public async ValueTask<ViewerThumbnail> RequestAsync(
        ViewerAsset asset,
        ViewerThumbnailPriority priority,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (priority == ViewerThumbnailPriority.Background)
        {
            Interlocked.Increment(ref _backgroundRequests);
            if (Interlocked.CompareExchange(
                    ref _blockedAssetId, asset.Id, 0) == 0)
            {
                try
                {
                    await _release.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                    when (cancellationToken.IsCancellationRequested)
                {
                    Interlocked.Increment(
                        ref _cancelledBackgroundRequests);
                    throw;
                }
            }
        }

        return new ViewerThumbnail(
            $"stalled-near-{asset.Id}",
            path,
            1,
            1);
    }
}

internal sealed class GatedPriorityThumbnailProvider(
    string path) : IViewerThumbnailProvider
{
    private readonly TaskCompletionSource _foregroundRelease =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _foregroundRequests;
    private int _backgroundRequests;
    private int _interactiveRequests;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte>
        _foregroundAssetIds = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte>
        _interactiveAssetIds = new();

    public bool HasForegroundRequestFor(long assetId) =>
        _foregroundAssetIds.ContainsKey(assetId);

    public bool HasInteractiveRequestFor(long assetId) =>
        _interactiveAssetIds.ContainsKey(assetId);

    public int InteractiveRequests =>
        Volatile.Read(ref _interactiveRequests);

    public int ForegroundRequests =>
        Volatile.Read(ref _foregroundRequests);

    public int BackgroundRequests =>
        Volatile.Read(ref _backgroundRequests);

    public void ReleaseForeground() =>
        _foregroundRelease.TrySetResult();

    public async ValueTask<ViewerThumbnail> RequestAsync(
        ViewerAsset asset,
        ViewerThumbnailPriority priority,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (priority is ViewerThumbnailPriority.Foreground
            or ViewerThumbnailPriority.Interactive)
        {
            if (priority == ViewerThumbnailPriority.Interactive)
            {
                _interactiveAssetIds.TryAdd(asset.Id, 0);
                Interlocked.Increment(ref _interactiveRequests);
            }
            else
            {
                _foregroundAssetIds.TryAdd(asset.Id, 0);
                Interlocked.Increment(ref _foregroundRequests);
            }

            await _foregroundRelease.Task
                .WaitAsync(cancellationToken);
        }
        else
        {
            Interlocked.Increment(ref _backgroundRequests);
        }

        return new ViewerThumbnail(
            $"prefetch-gate-{asset.Id}",
            path,
            1,
            1);
    }
}

internal sealed class ImmediateThumbnailProvider(string path) : IViewerThumbnailProvider
{
    public ValueTask<ViewerThumbnail> RequestAsync(
        ViewerAsset asset,
        ViewerThumbnailPriority priority,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return ValueTask.FromResult(
            new ViewerThumbnail(
                $"fixture-{asset.Id}",
                path,
                1,
                1));
    }
}

internal sealed class ControlledFailureThumbnailProvider(
    string path) : IViewerThumbnailProvider
{
    private int _requests;
    private int _allowSuccess;

    public int Requests =>
        Volatile.Read(ref _requests);

    public void AllowSuccess() =>
        Interlocked.Exchange(
            ref _allowSuccess,
            1);

    public ValueTask<ViewerThumbnail> RequestAsync(
        ViewerAsset asset,
        ViewerThumbnailPriority priority,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _requests);

        if (Volatile.Read(ref _allowSuccess) == 0)
        {
            throw new IOException(
                @"C:\private\fixture\thumbnail.png could not be decoded.");
        }

        return ValueTask.FromResult(
            new ViewerThumbnail(
                $"fixture-{asset.Id}",
                path,
                1,
                1));
    }
}

internal sealed class BackgroundCapacityThumbnailProvider(
    string path) : IViewerThumbnailProvider
{
    private readonly TaskCompletionSource _secondBackground =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _interactiveStarted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _foregroundStarted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _backgroundStarted;
    private int _foregroundRequests;
    private int _activeBackground;
    private int _maxBackground;

    public int BackgroundStarted => Volatile.Read(ref _backgroundStarted);
    public int ForegroundRequests => Volatile.Read(ref _foregroundRequests);
    public int ActiveBackground => Volatile.Read(ref _activeBackground);
    public int MaxBackground => Volatile.Read(ref _maxBackground);
    public Task TwoBackgroundStarted => _secondBackground.Task;
    public Task InteractiveStarted => _interactiveStarted.Task;
    public Task ForegroundStarted => _foregroundStarted.Task;
    public void Release() => _release.TrySetResult();

    public async ValueTask<ViewerThumbnail> RequestAsync(
        ViewerAsset asset,
        ViewerThumbnailPriority priority,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (priority == ViewerThumbnailPriority.Background)
        {
            var active = Interlocked.Increment(ref _activeBackground);
            Interlocked.Increment(ref _backgroundStarted);
            while (true)
            {
                var peak = Volatile.Read(ref _maxBackground);
                if (peak >= active
                    || Interlocked.CompareExchange(
                        ref _maxBackground, active, peak) == peak)
                {
                    break;
                }
            }

            if (active == 2)
            {
                _secondBackground.TrySetResult();
            }

            try
            {
                await _release.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _activeBackground);
            }
        }
        else if (priority == ViewerThumbnailPriority.Interactive)
        {
            _interactiveStarted.TrySetResult();
        }
        else if (priority == ViewerThumbnailPriority.Foreground)
        {
            Interlocked.Increment(ref _foregroundRequests);
            _foregroundStarted.TrySetResult();
        }

        return new ViewerThumbnail(
            $"capacity-{asset.Id}", path, 1, 1);
    }
}

internal sealed class PromotionSignalThumbnailProvider(
    string path) : IPromotableViewerThumbnailProvider
{
    private readonly TaskCompletionSource _admitted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _promoted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _requests;
    private int _sourceCancelled;

    public Task Admitted => _admitted.Task;
    public Task Promoted => _promoted.Task;
    public int Requests => Volatile.Read(ref _requests);
    public bool SourceCancelled => Volatile.Read(ref _sourceCancelled) != 0;
    public void Release() => _release.TrySetResult();

    public ValueTask<ViewerThumbnail> RequestAsync(
        ViewerAsset asset, ViewerThumbnailPriority priority,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Expected one promotable admitted background request.");

    public async ValueTask<ViewerThumbnail> RequestPromotableBackgroundAsync(
        ViewerAsset asset, CancellationToken foregroundPromotionToken,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _requests);
        using var promotion = foregroundPromotionToken.Register(
            () => _promoted.TrySetResult());
        using var cancellation = cancellationToken.Register(
            () => Interlocked.Exchange(ref _sourceCancelled, 1));
        _admitted.TrySetResult();
        await _release.Task.WaitAsync(cancellationToken);
        return new ViewerThumbnail($"promotable-{asset.Id}", path, 1, 1);
    }
}

internal sealed class PriorityGatedThumbnailProvider(
    string path) : IViewerThumbnailProvider
{
    private readonly TaskCompletionSource _foregroundStarted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _interactiveStarted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _foregroundRequests;
    private int _interactiveRequests;
    private int _cancelled;

    public Task ForegroundStarted =>
        _foregroundStarted.Task;

    public Task InteractiveStarted =>
        _interactiveStarted.Task;

    public int ForegroundRequests =>
        Volatile.Read(ref _foregroundRequests);

    public int InteractiveRequests =>
        Volatile.Read(ref _interactiveRequests);

    public int Cancelled =>
        Volatile.Read(ref _cancelled);

    public void Release() =>
        _release.TrySetResult();

    public async ValueTask<ViewerThumbnail> RequestAsync(
        ViewerAsset asset,
        ViewerThumbnailPriority priority,
        CancellationToken cancellationToken = default)
    {
        if (priority == ViewerThumbnailPriority.Interactive)
        {
            Interlocked.Increment(
                ref _interactiveRequests);
            _interactiveStarted.TrySetResult();
        }
        else if (priority == ViewerThumbnailPriority.Foreground)
        {
            Interlocked.Increment(
                ref _foregroundRequests);
            _foregroundStarted.TrySetResult();
        }

        try
        {
            await _release.Task.WaitAsync(
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(
                ref _cancelled);
            throw;
        }

        return new ViewerThumbnail(
            $"priority-gate-{asset.Id}",
            path,
            1,
            1);
    }
}

internal sealed class DelayedThumbnailProvider(
    string path,
    TimeSpan delay) : IViewerThumbnailProvider
{
    private readonly TaskCompletionSource _started =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _cancelled;
    private int _active;

    public int Cancelled => Volatile.Read(ref _cancelled);

    public int Active => Volatile.Read(ref _active);

    public Task Started => _started.Task;

    public async ValueTask<ViewerThumbnail> RequestAsync(
        ViewerAsset asset,
        ViewerThumbnailPriority priority,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _active);
        _started.TrySetResult();

        try
        {
            try
            {
                await Task.Delay(delay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _cancelled);
                throw;
            }

            return new ViewerThumbnail(
                $"fixture-{asset.Id}",
                path,
                1,
                1);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }
}

internal sealed class BlockingPreviewDetailProvider(
    string previewPath) : IViewerDetailProvider
{
    private readonly TaskCompletionSource _started =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _cancellationObserved =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _allowExit =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _activePreviewLoads;

    public Task Started => _started.Task;

    public Task CancellationObserved =>
        _cancellationObserved.Task;

    public int ActivePreviewLoads =>
        Volatile.Read(ref _activePreviewLoads);

    public void AllowExit() =>
        _allowExit.TrySetResult();

    public async ValueTask<ViewerThumbnail> RequestPreviewAsync(
        ViewerAsset asset,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _activePreviewLoads);
        _started.TrySetResult();

        using var registration =
            cancellationToken.Register(
                () => _cancellationObserved.TrySetResult());

        try
        {
            await _allowExit.Task.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            return new ViewerThumbnail(
                $"blocking-preview-{asset.Id}",
                previewPath,
                1,
                1);
        }
        finally
        {
            Interlocked.Decrement(ref _activePreviewLoads);
        }
    }

    public Task<ViewerOriginalBitmap> LoadOriginalAsync(
        ViewerAsset asset,
        long maxDecodedBytes,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException(
            "Blocking preview provider does not support original loading.");
}

internal sealed class DelayedDetailProvider(
    string previewPath,
    TimeSpan originalDelay,
    int originalWidth = 1024,
    int originalHeight = 768,
    TimeSpan? previewDelay = null) : IViewerDetailProvider
{
    private int _previewRequests;
    private int _cancelledPreviews;
    private int _activePreviewLoads;
    private int _originalRequests;
    private int _cancelledOriginals;
    private int _activeOriginalLoads;
    private int _peakActiveOriginalLoads;

    public int PreviewRequests => Volatile.Read(ref _previewRequests);

    public int CancelledPreviews => Volatile.Read(ref _cancelledPreviews);

    public int ActivePreviewLoads => Volatile.Read(ref _activePreviewLoads);

    public int OriginalRequests => Volatile.Read(ref _originalRequests);

    public int CancelledOriginals => Volatile.Read(ref _cancelledOriginals);

    public int ActiveOriginalLoads => Volatile.Read(ref _activeOriginalLoads);

    public int PeakActiveOriginalLoads =>
        Volatile.Read(ref _peakActiveOriginalLoads);

    public async ValueTask<ViewerThumbnail> RequestPreviewAsync(
        ViewerAsset asset,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _previewRequests);
        Interlocked.Increment(ref _activePreviewLoads);

        try
        {
            if (previewDelay is { } delay && delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref _cancelledPreviews);
                    throw;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            return new ViewerThumbnail(
                $"detail-preview-{asset.Id}",
                previewPath,
                1,
                1);
        }
        finally
        {
            Interlocked.Decrement(ref _activePreviewLoads);
        }
    }

    public async Task<ViewerOriginalBitmap> LoadOriginalAsync(
        ViewerAsset asset,
        long maxDecodedBytes,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _originalRequests);
        var active = Interlocked.Increment(ref _activeOriginalLoads);
        UpdatePeakActiveOriginalLoads(active);

        try
        {
            var required = checked(
                (long)originalWidth * originalHeight * 4L);
            if (required > maxDecodedBytes)
            {
                throw new InvalidOperationException(
                    $"Original requires {required:N0} bytes, above detail budget {maxDecodedBytes:N0}.");
            }

            try
            {
                await Task.Delay(originalDelay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _cancelledOriginals);
                await Task.Delay(
                    TimeSpan.FromMilliseconds(80),
                    CancellationToken.None);
                throw;
            }

            var bitmap = await Dispatcher.UIThread.InvokeAsync(
                () => new WriteableBitmap(
                    new PixelSize(originalWidth, originalHeight),
                    new Vector(96, 96),
                    PixelFormats.Rgba8888,
                    AlphaFormat.Unpremul));

            return new ViewerOriginalBitmap(
                bitmap,
                new ViewerDetailMetadata(
                    originalWidth,
                    originalHeight,
                    true,
                    "png",
                    asset.FileSize,
                    required));
        }
        finally
        {
            Interlocked.Decrement(ref _activeOriginalLoads);
        }
    }

    private void UpdatePeakActiveOriginalLoads(int active)
    {
        while (true)
        {
            var current = Volatile.Read(ref _peakActiveOriginalLoads);
            if (active <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(
                    ref _peakActiveOriginalLoads,
                    active,
                    current) == current)
            {
                return;
            }
        }
    }
}
