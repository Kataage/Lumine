using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Lumine.App;
using Lumine.Core;
using Lumine.Image;
using Lumine.Library;
using Lumine.Viewer;
using Microsoft.Data.Sqlite;
using NetVips;

// Opt-in synthetic diagnostic using the actual App adapter and guarded SQLite
// metadata path. No special production test hooks or personal library files.
internal static class ProductPromotionProbe
{
    private const int Count = 16;
    private const int Width = 2400;
    private const int Height = 2800;

    public static async Task RunAsync(string[] args)
    {
        var mode = Read(args, "--product-promotion=");
        var fixture = Path.GetFullPath(Read(args, "--product-promotion-root=")
            ?? throw new ArgumentException("Missing synthetic fixture root."));
        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        if (mode == "prepare")
        {
            Directory.CreateDirectory(fixture);
            Require(!Directory.EnumerateFileSystemEntries(fixture).Any(), "Synthetic fixture root must be empty.");
            for (var i = 0; i < Count; i++)
            {
                var pixels = new byte[Width * Height * 3];
                new Random(4100 + i).NextBytes(pixels);
                using var input = NetVips.Image.NewFromMemory<byte>(
                    pixels, Width, Height, 3, Enums.BandFormat.Uchar);
                using var image = input.Copy(interpretation: Enums.Interpretation.Srgb);
                image.Pngsave(Path.Combine(fixture, Name(i)));
            }
        }
        else if (mode == "probe")
        {
            var scratch = Path.Combine(Path.GetTempPath(), "lumine-product-promotion-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            try
            {
                for (var i = 0; i < 4; i++)
                    await TrialAsync(fixture, scratch, i + 1);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(scratch, recursive: true);
            }
            return;
        }
        else if (mode != "verify")
        {
            throw new ArgumentException("Specify prepare, probe or verify.");
        }

        // Only hash before preparing the cohort and once after all trials.
        for (var i = 0; i < Count; i++)
        {
            await using var stream = File.OpenRead(Path.Combine(fixture, Name(i)));
            Require(stream.Length is >= 19_000_000 and <= 24_000_000,
                "Unexpected original fixture size.");
            Console.WriteLine(FormattableString.Invariant(
                $"[product-promotion-input] index={i} size={stream.Length} digest={Convert.ToHexString(await SHA256.HashDataAsync(stream))}"));
        }
    }

    private static async Task TrialAsync(string root, string scratch, int trial)
    {
        var policy = CoreResourcePolicy.Default;
        var database = Path.Combine(scratch, $"trial-{trial:D2}.db");
        var library = new LibraryService(database);
        await library.InitializeAsync();
        var registered = await library.RegisterLibraryAsync("Synthetic product promotion", root);
        try
        {
            var scan = await library.ScanAsync(registered.Id);
            Require(scan.Completed, "Synthetic catalog scan did not complete.");
            var page = await library.GetAssetPageAsync(registered.Id, 64);
            Require(page.Items.Count == Count, "Fixture catalog count changed.");
            var assets = page.Items.OrderBy(static x => x.RelativePath, StringComparer.Ordinal)
                .Select(static item => new ViewerAsset(
                    item.Id, item.SourceRevision, item.RelativePath, item.FileName,
                    item.FileSize, item.ModifiedAtUtc.UtcDateTime.Ticks, item.Width,
                    item.Height, item.Format, item.SourceIdentity, item.RawWidth,
                    item.RawHeight, item.HasAlpha)).ToArray();
            Require(assets.All(static x => x.PersistedSourceMetadata is null),
                "Cold fixture already contains technical metadata.");

            await using var pipeline = new ThumbnailPipeline(new ThumbnailCache(
                Path.Combine(scratch, $"cache-{trial:D2}"), policy),
                ThumbnailPipelineOptions.FromResourcePolicy(policy, ThumbnailStorageMode.MemoryOnly));
            var provider = new ImageViewerThumbnailProvider(pipeline, root, library, registered.Id);
            await using var session = new ViewerSession(new FixtureAssets(assets), provider,
                ViewerOptions.FromResourcePolicy(policy));
            var batcher = ViewerTechnicalMetadataBatcher.For(library);
            var batchBefore = batcher.Diagnostics;
            var directBefore = ViewerImageMetadataBridge.DirectWriteDiagnostics;
            Require(pipeline.WorkerCount <= 4, "Unexpected product worker count for predeclared fixture.");
            var requests = new List<(ViewerAsset Asset, Task<ViewerThumbnail> Work)>(
                pipeline.WorkerCount + 10);
            void Start(ViewerAsset asset, ViewerThumbnailPriority priority) =>
                requests.Add((asset, session.GetThumbnailAsync(asset, priority).AsTask()));
            for (var i = 0; i < pipeline.WorkerCount; i++)
                Start(assets[i], ViewerThumbnailPriority.Foreground);
            var generalWorkers = Math.Max(1, pipeline.WorkerCount - pipeline.ReservedInteractiveWorkers);
            var waitStarted = Stopwatch.GetTimestamp();
            while (pipeline.QueueSnapshot.ActiveWorkers < generalWorkers
                && Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds < 80
                && requests.Any(static x => !x.Work.IsCompleted))
                await Task.Delay(1);

            var target = assets[5];
            Start(target, ViewerThumbnailPriority.Background);
            var background = requests[^1].Work;
            var before = pipeline.QueueSnapshot;
            var beforeActive = pipeline.SnapshotActiveWork();
            var beforeFlight = session.SnapshotInFlightRequests().SingleOrDefault(x => x.AssetId == target.Id);
            var atVisible = Stopwatch.GetTimestamp();
            Start(target, ViewerThumbnailPriority.Foreground);
            var foreground = requests[^1].Work;
            var after = pipeline.QueueSnapshot;
            var afterActive = pipeline.SnapshotActiveWork();
            var afterFlight = session.SnapshotInFlightRequests().SingleOrDefault(x => x.AssetId == target.Id);
            var eligible = before.BackgroundQueued == 1 && before.ActiveWorkers >= generalWorkers
                && !beforeActive.Any(x => x.AssetId == target.Id) && beforeFlight.Waiters == 1
                && afterFlight.Waiters == 2 && !afterActive.Any(x => x.AssetId == target.Id);
            for (var i = 8; i < Count; i++)
                Start(assets[i], ViewerThumbnailPriority.Foreground);

            var visible = await foreground;
            var visibleMs = Stopwatch.GetElapsedTime(atVisible).TotalMilliseconds;
            await Task.WhenAll(requests.Select(static x => x.Work));
            var drainMs = Stopwatch.GetElapsedTime(atVisible).TotalMilliseconds;
            var shared = await background;
            Require(visible.CacheKey == shared.CacheKey
                && visible.EncodedBytes is { } foregroundBytes
                && shared.EncodedBytes is { } backgroundBytes
                && foregroundBytes.AsSpan().SequenceEqual(backgroundBytes),
                "Actual product provider did not share the exact requested thumbnail.");
            Require(visible.SourceTimings is not null, "Missing actual product source timings.");
            var phases = visible.SourceTimings!.Value;

            var expected = requests.Select(static x => x.Asset).DistinctBy(static x => x.Id).ToArray();
            var diagnostics = pipeline.Diagnostics;
            var batchAfter = batcher.Diagnostics;
            var directAfter = ViewerImageMetadataBridge.DirectWriteDiagnostics;
            Require(diagnostics.Generated == expected.Length && diagnostics.SourceOpens == expected.Length
                && session.Diagnostics.ThumbnailRequests == expected.Length
                && session.Diagnostics.ThumbnailRequestsCoalesced == 1
                && session.Diagnostics.ThumbnailRequestsFailed == 0
                && session.Diagnostics.InFlightThumbnailRequests == 0,
                "Product provider duplicated, failed or left source work.");
            Require(batchAfter.QueuedWrites - batchBefore.QueuedWrites == 1
                && batchAfter.CompletedWriteLatencyBuckets.Sum()
                    - batchBefore.CompletedWriteLatencyBuckets.Sum() == 1
                && directAfter.SuccessfulCommits - directBefore.SuccessfulCommits == expected.Length - 1,
                "Original guarded background/foreground metadata routing changed.");
            foreach (var asset in expected.OrderBy(static x => x.RelativePath, StringComparer.Ordinal))
            {
                var persisted = await library.GetAssetAsync(registered.Id, asset.RelativePath);
                Require(persisted is { Width: Width, Height: Height, RawWidth: Width, RawHeight: Height }
                    && persisted.SourceRevision == asset.SourceRevision
                    && FileSourceIdentityProbe.IsValid(persisted.SourceIdentity),
                    "Source revision or durable technical metadata differs.");
                var output = await requests.First(x => x.Asset.Id == asset.Id).Work;
                var bytes = output.EncodedBytes
                    ?? throw new InvalidOperationException("Encoded thumbnail missing.");
                Require(output.Height == 256 && output.Width > 0 && output.Width <= 256,
                    "Thumbnail dimensions changed.");
                Console.WriteLine(FormattableString.Invariant(
                    $"[product-promotion-pixel] trial={trial} file={asset.RelativePath} width={output.Width} height={output.Height} digest={Convert.ToHexString(SHA256.HashData(bytes))}"));
            }
            Console.WriteLine(FormattableString.Invariant(
                $"[product-promotion] trial={trial} eligible={eligible} workers={pipeline.WorkerCount} background_before={before.BackgroundQueued} background_after={after.BackgroundQueued} foreground_before={before.ForegroundQueued} foreground_after={after.ForegroundQueued} waiters={afterFlight.Waiters} queue_ms={phases.WorkerQueueMilliseconds:F3} metadata_ms={phases.SourceMetadataMilliseconds:F3} render_encode_ms={phases.RenderEncodeMilliseconds:F3} visible_ms={visibleMs:F3} drain_ms={drainMs:F3} unique={expected.Length} generated={diagnostics.Generated} batch_wait_ms={(batchAfter.CompletedWriteLatencyTicks - batchBefore.CompletedWriteLatencyTicks) / (double)TimeSpan.TicksPerMillisecond:F3} direct_commits={directAfter.SuccessfulCommits - directBefore.SuccessfulCommits}"));
        }
        finally
        {
            await ViewerTechnicalMetadataBatcher.RetireForAsync(library);
            SqliteConnection.ClearAllPools();
        }
    }

    private static string Name(int id) => id.ToString("D2", CultureInfo.InvariantCulture) + ".png";
    private static string? Read(string[] args, string prefix) =>
        args.FirstOrDefault(arg => arg.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];

    private static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FixtureAssets(ViewerAsset[] assets) : IViewerAssetProvider
    {
        public long Count => assets.Length;

        public ValueTask<ViewerAsset> GetAssetAsync(long index, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
            return ValueTask.FromResult(assets[index]);
        }
    }
}
