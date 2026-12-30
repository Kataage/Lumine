using System.Diagnostics;
using Avalonia.Media.Imaging;
using Lumine.Viewer;

namespace Lumine.Viewer.Smoke;

// Isolated source of exact decode counts; no hook in production code.
// A 1px file limits the effect of native decode on the LRU measurement.
internal static class BitmapCacheWitness
{
    public static async Task RunAsync(string root, string thumbnailPath, string mode)
    {
        var encoded = await File.ReadAllBytesAsync(thumbnailPath);
        if (mode == "witness")
        {
            await DuplicateAsync(root, encoded);
            await PinnedPressureAsync(root, encoded);
        }
        else if (mode == "lru")
        {
            await LruAsync(root, encoded, 64);
            await LruAsync(root, encoded, 2048);
        }
        else if (mode == "warm")
        {
            await WarmAsync(encoded, 64);
            await WarmAsync(encoded, 2048);
        }
        else throw new ArgumentException("Unknown bitmap cache witness mode.");
    }

    private static Bitmap Decode(byte[] encoded)
    {
        using var stream = new MemoryStream(encoded, writable: false);
        return new Bitmap(stream);
    }

    private static async Task DuplicateAsync(string root, byte[] encoded)
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var calls = 0;
        await using var cache = new DecodedBitmapCache(4, 16, (_, token) =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1) firstStarted.TrySetResult();
            else if (call == 2) secondStarted.TrySetResult();
            release.Wait(token);
            return Decode(encoded);
        });
        var path = Path.Combine(root, "duplicate-probe.png");
        var first = cache.AcquireAsync(path);
        Task<DecodedBitmapLease>? second = null;
        var overlapped = false;
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            second = cache.AcquireAsync(path);
            var winner = await Task.WhenAny(secondStarted.Task, Task.Delay(300));
            overlapped = ReferenceEquals(winner, secondStarted.Task);
            Require(!first.IsCompleted && !second.IsCompleted, "Duplicate control did not overlap.");
        }
        finally
        {
            release.Set();
        }
        using var a = await first.WaitAsync(TimeSpan.FromSeconds(3));
        using var b = await (second ?? throw new InvalidOperationException("Second caller missing."))
            .WaitAsync(TimeSpan.FromSeconds(3));
        Require(ReferenceEquals(a.Bitmap, b.Bitmap) && cache.Diagnostics.EntryCount == 1,
            "Concurrent callers did not get one final resident identity.");
        Console.WriteLine(FormattableString.Invariant(
            $"[bitmap-duplicate] limit={DecodedBitmapCache.DecodeConcurrencyLimit} overlapped={overlapped} calls={calls} entries={cache.Diagnostics.EntryCount} bytes={cache.Diagnostics.EstimatedBytes}"));
    }

    private static async Task PinnedPressureAsync(string root, byte[] encoded)
    {
        var pinnedPath = Path.Combine(root, "pinned-probe.png");
        var targetPath = Path.Combine(root, "pinned-target.png");
        var targetCalls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cache = new DecodedBitmapCache(1, 4, (path, _) =>
        {
            if (string.Equals(path, targetPath, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref targetCalls);
                started.TrySetResult();
            }
            return Decode(encoded);
        });
        using var pinned = await cache.AcquireAsync(pinnedPath);
        var target = cache.AcquireAsync(targetPath);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var timer = Stopwatch.StartNew();
        while (cache.Diagnostics.ActiveDecodes != 0 && timer.Elapsed < TimeSpan.FromSeconds(3))
            await Task.Delay(1);
        Require(cache.Diagnostics.ActiveDecodes == 0 && !target.IsCompleted, "Target did not wait for pinned capacity.");
        var before = Volatile.Read(ref targetCalls);
        pinned.Dispose();
        using var admitted = await target.WaitAsync(TimeSpan.FromSeconds(3));
        Require(cache.Diagnostics.EntryCount == 1 && cache.Diagnostics.EstimatedBytes == 4,
            "Pinned pressure hard limits changed.");
        Console.WriteLine(FormattableString.Invariant(
            $"[bitmap-pinned] before_release={before} total_decodes={targetCalls} entries={cache.Diagnostics.EntryCount} bytes={cache.Diagnostics.EstimatedBytes}"));
    }

    private static async Task LruAsync(string root, byte[] encoded, int capacity)
    {
        const int Misses = 12000;
        const int Pins = 28;
        var calls = 0;
        await using var cache = new DecodedBitmapCache(capacity, capacity * 4L, (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Decode(encoded);
        });
        string Key(int i) => Path.Combine(root, i.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".png");
        var pinned = new List<DecodedBitmapLease>(Pins);
        try
        {
            for (var i = 0; i < capacity; i++)
            {
                var lease = await cache.AcquireAsync(Key(i));
                if (i < Pins) pinned.Add(lease);
                else lease.Dispose();
            }
            var before = GC.GetTotalAllocatedBytes(true);
            var started = Stopwatch.GetTimestamp();
            for (var i = capacity; i < capacity + Misses; i++)
            {
                using var lease = await cache.AcquireAsync(Key(i));
            }
            var total = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var allocated = GC.GetTotalAllocatedBytes(true) - before;
            Require(calls == capacity + Misses && cache.Diagnostics.EntryCount == capacity
                && cache.Diagnostics.EstimatedBytes == capacity * 4L
                && pinned.All(static x => x.Bitmap.PixelSize.Width == 1),
                "Cache limits, decode count or pinned leases changed.");
            var oldest = new ViewerThumbnail("unused", Key(Pins), 1, 1);
            var newest = new ViewerThumbnail("unused", Key(capacity + Misses - 1), 1, 1);
            Require(!cache.TryAcquireExisting(oldest, out _),
                "Oldest unleased entry was not evicted.");
            Require(cache.TryAcquireExisting(newest, out var recent) && recent is not null,
                "Newest resident entry was lost.");
            recent!.Dispose();
            Console.WriteLine(FormattableString.Invariant(
                $"[bitmap-lru] capacity={capacity} pins={Pins} misses={Misses} total_ms={total:F3} allocated={allocated} calls={calls} entries={cache.Diagnostics.EntryCount}"));
        }
        finally
        {
            foreach (var lease in pinned) lease.Dispose();
        }
    }

    private static async Task WarmAsync(byte[] encoded, int capacity)
    {
        const int Hits = 100000;
        await using var cache = new DecodedBitmapCache(capacity, capacity * 4L);
        var assets = Enumerable.Range(0, capacity).Select(index =>
            new ViewerThumbnail($"warm-{index}", string.Empty, 1, 1, EncodedBytes: encoded))
            .ToArray();
        foreach (var asset in assets)
        {
            using var first = await cache.AcquireAsync(asset);
        }

        using var anchor = await cache.AcquireAsync(assets[0]);
        var before = GC.GetTotalAllocatedBytes(true);
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < Hits; i++)
        {
            using var lease = await cache.AcquireAsync(assets[i % capacity]);
            if (i % capacity == 0)
            {
                Require(ReferenceEquals(anchor.Bitmap, lease.Bitmap), "Warm hit changed bitmap identity.");
            }
        }
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Require(cache.Diagnostics.EntryCount == capacity
            && cache.Diagnostics.EstimatedBytes == capacity * 4L
            && cache.Diagnostics.ActiveDecodes == 0,
            "Warm acquisition lost entries or changed capacity.");
        Console.WriteLine(FormattableString.Invariant(
            $"[bitmap-warm] capacity={capacity} hits={Hits} elapsed_ms={elapsed:F3} allocated={allocated} entries={cache.Diagnostics.EntryCount}"));
    }

    private static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
