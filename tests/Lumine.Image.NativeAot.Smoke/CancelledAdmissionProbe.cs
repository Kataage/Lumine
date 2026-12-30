using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Image;
using NetVips;

internal static class CancelledAdmissionProbe
{
    private const int Sources = 7;

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static ThumbnailPipeline Create(string root, int workers) =>
        new(new ThumbnailCache(root), new ThumbnailPipelineOptions
        {
            WorkerCount = workers,
            QueueCapacity = 4,
            StorageMode = ThumbnailStorageMode.MemoryOnly
        });

    internal static async Task RunAsync(string mode, string root)
    {
        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        if (mode == "prepare")
        {
            Directory.CreateDirectory(root);
            Require(!Directory.EnumerateFileSystemEntries(root).Any(), "Fixture directory must be empty.");
            for (var i = 0; i < Sources; i++)
            {
                var data = new byte[2400 * 2800 * 3];
                new Random(601 + i).NextBytes(data);
                using var raw = NetVips.Image.NewFromMemory<byte>(data, 2400, 2800, 3, Enums.BandFormat.Uchar);
                using var rgb = raw.Copy(interpretation: Enums.Interpretation.Srgb);
                rgb.Pngsave(Path.Combine(root, $"source-{i}.png"), compression: 0, keep: Enums.ForeignKeep.None);
            }
            return;
        }

        Require(mode == "probe", "Unknown mode.");
        var source = new ThumbnailSource[Sources];
        for (var i = 0; i < Sources; i++)
        {
            var info = new FileInfo(Path.Combine(root, $"source-{i}.png"));
            Require(info.Length is > 19_000_000 and < 22_000_000, "Wrong fixture bytes.");
            using var snapshot = await ImageSourceSnapshot.OpenAsync(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks).ConfigureAwait(false);
            source[i] = new ThumbnailSource(i + 1, 1, info.FullName, info.Length, info.LastWriteTimeUtc.Ticks).WithMetadata(snapshot.Metadata);
        }
        string cacheRoot = Path.Combine(root, "memory-cache");
        var baseline = new string[Sources];
        await using (var prime = Create(cacheRoot, 1))
        {
            for (var i = 0; i < Sources; i++)
            {
                var result = await prime.RequestAsync(source[i], ThumbnailProfiles.GridSmall).ConfigureAwait(false);
                baseline[i] = Hash(result);
            }
        }
        Console.WriteLine("[cancelled-admission-input] digest=" + string.Join(",", baseline));

        foreach (var workers in new[] { 1, 2 })
        {
            var eligible = 0;
            for (var trial = 0; trial < 24 && eligible < 8; trial++)
            {
                await using var pipeline = Create(cacheRoot, workers);
                using var deadCancellation = new CancellationTokenSource();
                var active = Enumerable.Range(0, workers).Select(i => pipeline.RequestAsync(source[i],
                    ThumbnailProfiles.GridSmall, ThumbnailPriority.Background)).ToArray();
                var waitStart = Stopwatch.GetTimestamp();
                while (pipeline.QueueSnapshot.ActiveWorkers < workers && Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds < 500)
                    await Task.Yield();
                var liveOlder = new[]
                {
                    pipeline.RequestAsync(source[2], ThumbnailProfiles.GridSmall, ThumbnailPriority.Background),
                    pipeline.RequestAsync(source[3], ThumbnailProfiles.GridSmall, ThumbnailPriority.Background)
                };
                var dead = new[]
                {
                    pipeline.RequestAsync(source[4], ThumbnailProfiles.GridSmall, ThumbnailPriority.Background, deadCancellation.Token),
                    pipeline.RequestAsync(source[5], ThumbnailProfiles.GridSmall, ThumbnailPriority.Background, deadCancellation.Token)
                };
                var full = pipeline.QueueSnapshot;
                deadCancellation.Cancel();
                var pre = pipeline.QueueSnapshot;
                var start = Stopwatch.GetTimestamp();
                var targetTask = pipeline.RequestAsync(source[6], ThumbnailProfiles.GridSmall, ThumbnailPriority.Foreground);
                var immediate = pipeline.QueueSnapshot;
                // Observe completion ordering using the same timestamped waits.
                var target = await targetTask.ConfigureAwait(false);
                var targetMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var olderBeforeTarget = liveOlder.Count(static task => task.IsCompletedSuccessfully);
                Require(Hash(target) == baseline[6] && target.WorkTimings.HasValue && !target.CacheHit, "Target output changed.");
                for (var i = 0; i < active.Length; i++)
                    Require(Hash(await active[i].ConfigureAwait(false)) == baseline[i], "Active output changed.");
                for (var i = 0; i < liveOlder.Length; i++)
                    Require(Hash(await liveOlder[i].ConfigureAwait(false)) == baseline[2 + i], "Live older output changed.");
                foreach (var task in dead)
                {
                    try
                    {
                        _ = await task.ConfigureAwait(false);
                        if (full.BackgroundQueued == 4 && full.ActiveWorkers == workers
                            && pre.BackgroundQueued == 4 && pre.ActiveWorkers == workers)
                            throw new InvalidOperationException("A cancelled queued source completed.");
                    }
                    catch (OperationCanceledException) { }
                }
                var drainStarted = Stopwatch.GetTimestamp();
                while (pipeline.QueueSnapshot.ActiveWorkers > 0 && Stopwatch.GetElapsedTime(drainStarted).TotalMilliseconds < 1000)
                    await Task.Delay(1).ConfigureAwait(false);
                var drained = pipeline.QueueSnapshot;
                Require(drained.ActiveWorkers == 0 && drained.ForegroundQueued == 0 && drained.BackgroundQueued == 0
                    && drained.InteractiveQueued == 0, "Queue failed to drain.");
                if (full.BackgroundQueued != 4 || full.ActiveWorkers != workers || pre.BackgroundQueued != 4 || pre.ActiveWorkers != workers)
                {
                    Console.WriteLine($"[cancelled-admission-excluded] workers={workers} trial={trial} full={full.BackgroundQueued}/{full.ActiveWorkers} pre={pre.BackgroundQueued}/{pre.ActiveWorkers}");
                    continue;
                }
                Require(pipeline.Diagnostics.SourceOpens == workers + 3 && pipeline.Diagnostics.Generated == workers + 3,
                    "Cancelled queued work consumed source decode.");
                eligible++;
                var timings = target.WorkTimings!.Value;
                Console.WriteLine(FormattableString.Invariant($"[cancelled-admission] workers={workers} trial={trial} admitted_fg={immediate.ForegroundQueued} queued_bg={immediate.BackgroundQueued} admission_ms={timings.QueueAdmissionMilliseconds:F3} queue_ms={timings.WorkerQueueMilliseconds:F3} target_ms={targetMs:F3} older_done={olderBeforeTarget} source_opens={pipeline.Diagnostics.SourceOpens} exact=PASS"));
            }
            Require(eligible == 8, "Insufficient predeclared full and active queue trials.");
            Console.WriteLine($"[cancelled-admission-eligible] workers={workers} count={eligible}");
        }
        Console.WriteLine("[cancelled-admission] exact live output, cancelled work and complete drain PASS");
    }

    private static string Hash(ThumbnailResult result)
    {
        Require(result.EncodedBytes is { Length: > 0 } && result.Width == 219 && result.Height == 256, "Bad generated tile.");
        return Convert.ToHexStringLower(SHA256.HashData(result.EncodedBytes!));
    }
}
