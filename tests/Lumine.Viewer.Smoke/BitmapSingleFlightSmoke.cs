using Avalonia.Media.Imaging;
using Lumine.Viewer;

namespace Lumine.Viewer.Smoke;

internal static class BitmapSingleFlightSmoke
{
    public static async Task RunAsync(string root, string thumbnailPath)
    {
        var encoded = await File.ReadAllBytesAsync(thumbnailPath);
        string Key(string name) => Path.Combine(root, "flight-" + name + ".png");
        await VerifyOneOwnerAsync(Key("one"), Key("other"), encoded);
        await VerifyOwnerFailureAsync(Key("failure"), encoded, cancelOwner: false);
        await VerifyOwnerFailureAsync(Key("cancel"), encoded, cancelOwner: true);
        await VerifyPinnedAsync(Key("pinned"), Key("target"), encoded);
        await VerifyDisposeAsync(Key("dispose"), encoded);
        Console.WriteLine("[bitmap-single-flight] exact shared bitmap, independent waiter/owner cancellation, failure retry, capacity wait, unrelated key and dispose PASS");
    }

    private static Bitmap Decode(byte[] encoded)
    {
        using var stream = new MemoryStream(encoded, writable: false);
        return new Bitmap(stream);
    }

    private static TaskCompletionSource Signal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task VerifyOneOwnerAsync(string key, string otherKey, byte[] encoded)
    {
        var started = Signal();
        using var release = new ManualResetEventSlim();
        var targetCalls = 0;
        await using var cache = new DecodedBitmapCache(4, 16, (path, token) =>
        {
            if (string.Equals(path, key, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref targetCalls);
                started.TrySetResult();
                release.Wait(token);
            }

            return Decode(encoded);
        });

        var owner = cache.AcquireAsync(key);
        Task<DecodedBitmapLease>? survivor = null;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            using var caller = new CancellationTokenSource();
            var cancelled = cache.AcquireAsync(key, caller.Token);
            survivor = cache.AcquireAsync(key);
            // The independent native slot, when present, must still serve
            // a different identity while two same-key waiters join.
            if (DecodedBitmapCache.DecodeConcurrencyLimit >= 2)
            {
                using var other = await cache.AcquireAsync(otherKey)
                    .WaitAsync(TimeSpan.FromSeconds(3));
                Require(other.Bitmap.PixelSize.Width == 1, "Independent key starved.");
            }

            caller.Cancel();
            await ExpectCancelledAsync(cancelled);
            Require(Volatile.Read(ref targetCalls) == 1
                && !owner.IsCompleted && !survivor.IsCompleted,
                "Same-key waiters decoded twice or cancelled the owner.");
        }
        finally
        {
            release.Set();
        }

        using var a = await owner.WaitAsync(TimeSpan.FromSeconds(3));
        using var b = await (survivor ?? throw new InvalidOperationException("No survivor."))
            .WaitAsync(TimeSpan.FromSeconds(3));
        Require(ReferenceEquals(a.Bitmap, b.Bitmap) && targetCalls == 1,
            "Shared successful owner did not yield two independent leases to one bitmap.");
        a.Dispose();
        Require(b.Bitmap.PixelSize.Width == 1, "Releasing one lease destroyed the surviving lease.");
    }

    private static async Task VerifyOwnerFailureAsync(string key, byte[] encoded, bool cancelOwner)
    {
        var firstStarted = Signal();
        var secondStarted = Signal();
        using var firstGate = new ManualResetEventSlim();
        using var secondGate = new ManualResetEventSlim();
        using var caller = new CancellationTokenSource();
        var calls = 0;
        await using var cache = new DecodedBitmapCache(2, 8, (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstStarted.TrySetResult();
                firstGate.Wait(token);
                token.ThrowIfCancellationRequested();
                throw new IOException("Synthetic owner failed.");
            }

            secondStarted.TrySetResult();
            secondGate.Wait(token);
            return Decode(encoded);
        });
        var owner = cache.AcquireAsync(key, caller.Token);
        Task<DecodedBitmapLease>? waiter = null;
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            waiter = cache.AcquireAsync(key);
            if (cancelOwner)
            {
                caller.Cancel();
                await ExpectCancelledAsync(owner);
            }
            else
            {
                firstGate.Set();
                try
                {
                    using var unexpected = await owner.WaitAsync(TimeSpan.FromSeconds(3));
                    throw new InvalidOperationException("Failed source returned a bitmap.");
                }
                catch (IOException)
                {
                }
            }

            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            firstGate.Set();
            secondGate.Set();
        }

        using var recovered = await (waiter ?? throw new InvalidOperationException("No waiter."))
            .WaitAsync(TimeSpan.FromSeconds(3));
        Require(calls == 2 && recovered.Bitmap.PixelSize.Width == 1
            && cache.Diagnostics.EntryCount == 1,
            "Owner failure or cancellation did not permit a surviving waiter to retry.");
    }

    private static async Task VerifyPinnedAsync(string pinnedKey, string targetKey, byte[] encoded)
    {
        var started = Signal();
        var calls = 0;
        await using var cache = new DecodedBitmapCache(1, 4, (path, _) =>
        {
            if (string.Equals(path, targetKey, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref calls);
                started.TrySetResult();
            }
            return Decode(encoded);
        });

        using var pinned = await cache.AcquireAsync(pinnedKey);
        var first = cache.AcquireAsync(targetKey);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = cache.AcquireAsync(targetKey);
        try
        {
            Require(!first.IsCompleted && !second.IsCompleted,
                "Pinned pressure returned a bitmap despite the hard capacity limit.");
        }
        finally
        {
            pinned.Dispose();
        }

        using var a = await first.WaitAsync(TimeSpan.FromSeconds(3));
        using var b = await second.WaitAsync(TimeSpan.FromSeconds(3));
        Require(ReferenceEquals(a.Bitmap, b.Bitmap) && calls <= 2
            && cache.Diagnostics.EntryCount == 1 && cache.Diagnostics.EstimatedBytes == 4,
            "Same-key capacity wait duplicated discarded decodes or exceeded cache bounds.");
    }

    private static async Task VerifyDisposeAsync(string key, byte[] encoded)
    {
        var started = Signal();
        using var hold = new ManualResetEventSlim();
        var cache = new DecodedBitmapCache(2, 8, (_, token) =>
        {
            started.TrySetResult();
            hold.Wait(token);
            return Decode(encoded);
        });
        var owner = cache.AcquireAsync(key);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var waiter = cache.AcquireAsync(key);
        try
        {
            await cache.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            await ExpectDisposedAsync(owner);
            await ExpectDisposedAsync(waiter);
            Require(cache.Diagnostics.ActiveDecodes == 0 && cache.Diagnostics.EntryCount == 0,
                "Shutdown retained a same-key flight or native bitmap.");
        }
        finally
        {
            hold.Set();
            await cache.DisposeAsync();
        }
    }

    private static async Task ExpectDisposedAsync(Task<DecodedBitmapLease> task)
    {
        try
        {
            using var unexpected = await task.WaitAsync(TimeSpan.FromSeconds(3));
            throw new InvalidOperationException("Disposed cache returned a bitmap.");
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static async Task ExpectCancelledAsync(Task<DecodedBitmapLease> task)
    {
        try
        {
            using var unexpected = await task.WaitAsync(TimeSpan.FromSeconds(3));
            throw new InvalidOperationException("Cancelled waiter returned a bitmap.");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void Require(bool ok, string failure)
    {
        if (!ok) throw new InvalidOperationException(failure);
    }
}
