using System.Diagnostics;
using System.Security.Cryptography;
using Lumine.App;
using Lumine.Image;
using Lumine.Viewer;
using NetVips;

internal static class InspectorGridAdmissionProbe
{
    internal static async Task RunAsync(string parent)
    {
        var root = Path.Combine(parent, "inspector-grid-admission");
        Directory.CreateDirectory(root);
        var targetPath = Path.Combine(root, "target.png");
        const int width = 2400, height = 2800, blockerCount = 16;
        var pixels = new byte[width * height * 3];
        new Random(19631).NextBytes(pixels);
        using (var raw = NetVips.Image.NewFromMemory(pixels, width, height, 3, Enums.BandFormat.Uchar))
        using (var image = raw.Copy(interpretation: Enums.Interpretation.Srgb))
            image.Pngsave(targetPath);
        var fileBytes = new FileInfo(targetPath).Length;
        Require(fileBytes >= 19_000_000, "Expected ~20MB random PNG fixture.");
        var assets = new List<ViewerAsset>();
        for (var index = 0; index <= blockerCount; index++)
        {
            var path = index == 0 ? targetPath : Path.Combine(root, FormattableString.Invariant($"fg-{index:D2}.png"));
            if (index != 0) File.Copy(targetPath, path);
            var file = new FileInfo(path);
            assets.Add(new ViewerAsset(index + 1, 1, file.Name, file.Name,
                file.Length, file.LastWriteTimeUtc.Ticks));
        }

        string? expectedRaster = null;
        foreach (var scenario in new[] { "active-retained", "queued-retained", "queued-cancelled" })
        {
            // Balanced order avoids attributing OS cache warm-up to B.
            foreach (var shared in new[] { false, true, true, false })
            {
                await using var pipeline = new ThumbnailPipeline(
                    new ThumbnailCache(Path.Combine(parent, "inspector-admission-cache-" + Guid.NewGuid().ToString("N"))),
                    new ThumbnailPipelineOptions
                    {
                        WorkerCount = 4, QueueCapacity = 32,
                        StorageMode = ThumbnailStorageMode.MemoryOnly
                    });
                var provider = new CountingProvider(new ImageViewerThumbnailProvider(pipeline, root));
                await using var session = new ViewerSession(new Assets(assets), provider,
                    new ViewerOptions { BackgroundSourceRequestLimit = 2 });
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                using var speculative = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                var queued = scenario != "active-retained";
                var cancel = scenario == "queued-cancelled";
                var unrelated = queued
                    ? assets.Skip(1).Select(asset => session.GetThumbnailAsync(asset,
                        ViewerThumbnailPriority.Foreground, deadline.Token).AsTask()).ToArray()
                    : Array.Empty<Task<ViewerThumbnail>>();
                if (queued)
                    await UntilAsync(() => pipeline.QueueSnapshot.ForegroundQueued >= 4, deadline.Token);
                var old = session.GetThumbnailAsync(assets[0], ViewerThumbnailPriority.Background,
                    speculative.Token).AsTask();
                if (queued)
                    await UntilAsync(() => pipeline.QueueSnapshot.BackgroundQueued > 0
                        && pipeline.QueueSnapshot.ForegroundQueued > 0, deadline.Token);
                else
                    await UntilAsync(() => pipeline.SnapshotActiveWork().Any(item => item.AssetId == 1), deadline.Token);
                var before = pipeline.QueueSnapshot;
                var start = Stopwatch.GetTimestamp();
                var request = shared
                    ? session.GetSharedInteractiveGridThumbnailAsync(assets[0], deadline.Token).AsTask()
                    : session.GetThumbnailAsync(assets[0], ViewerThumbnailPriority.Interactive, deadline.Token).AsTask();
                if (cancel) speculative.Cancel();
                var shown = await request;
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Require(shown.EncodedBytes is { Length: > 0 }, "No actual thumbnail bytes.");
                var hash = Convert.ToHexString(SHA256.HashData(shown.EncodedBytes!));
                expectedRaster ??= hash;
                Require(hash == expectedRaster, "Candidate changed actual WebP raster bytes.");
                if (cancel)
                {
                    try
                    {
                        _ = await old;
                        throw new InvalidOperationException("Cancelled speculative waiter unexpectedly completed.");
                    }
                    catch (OperationCanceledException) when (speculative.IsCancellationRequested) { }
                }
                else
                {
                    var previous = await old;
                    Require(previous.EncodedBytes is not null
                        && shown.EncodedBytes!.AsSpan().SequenceEqual(previous.EncodedBytes),
                        "Concurrent same asset returned different raster bytes.");
                }
                await Task.WhenAll(unrelated);
                var diagnostics = pipeline.Diagnostics;
                Require(provider.TargetCalls == (shared ? 1 : 2),
                    "Same-key source request count mismatch.");
                if (shared) Require(provider.Promotions == 1, "Shared source was not promoted.");
                Console.WriteLine(FormattableString.Invariant(
                    $"[inspector-grid-ab] scenario={scenario} variant={(shared ? "B" : "A")} size={fileBytes} pre_fg={before.ForegroundQueued} pre_bg={before.BackgroundQueued} target_calls={provider.TargetCalls} promotions={provider.Promotions} generated={diagnostics.Generated} source_opens={diagnostics.SourceOpens} source_cancel={diagnostics.SourceOpenCancellations} inspector_ms={elapsed:F3} sha256={hash}"));
            }
        }
    }

    private static async Task UntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(1, token);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Assets(IReadOnlyList<ViewerAsset> assets) : IViewerAssetProvider
    {
        public long Count => assets.Count;
        public ValueTask<ViewerAsset> GetAssetAsync(long index, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(assets[checked((int)index)]);
        }
    }

    private sealed class CountingProvider(ImageViewerThumbnailProvider provider) : IPromotableViewerThumbnailProvider
    {
        private int _targetCalls;
        private int _promotions;
        public int TargetCalls => Volatile.Read(ref _targetCalls);
        public int Promotions => Volatile.Read(ref _promotions);

        public ValueTask<ViewerThumbnail> RequestAsync(ViewerAsset asset,
            ViewerThumbnailPriority priority, CancellationToken cancellationToken = default)
        {
            if (asset.Id == 1) Interlocked.Increment(ref _targetCalls);
            return provider.RequestAsync(asset, priority, cancellationToken);
        }

        public async ValueTask<ViewerThumbnail> RequestPromotableBackgroundAsync(ViewerAsset asset,
            CancellationToken foregroundPromotionToken, CancellationToken cancellationToken = default)
        {
            if (asset.Id == 1) Interlocked.Increment(ref _targetCalls);
            using var registration = foregroundPromotionToken.Register(() =>
            {
                if (asset.Id == 1) Interlocked.Increment(ref _promotions);
            });
            return await provider.RequestPromotableBackgroundAsync(
                asset, foregroundPromotionToken, cancellationToken).ConfigureAwait(false);
        }
    }
}
