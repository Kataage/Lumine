using System.Collections.Concurrent;
using Lumine.Viewer;

namespace Lumine.Viewer.Smoke;

internal static class ViewerSourceAdmissionSmoke
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly ViewerAsset Original = new(1, 1, "old.png",
        "old.png", 20_000_000, 123);

    public static async Task RunAsync()
    {
        await VerifyResidentBypassesOnlyHeldBackgroundAsync();
        await VerifyExactSourceAsync();
        await VerifyStartedPrefetchDrainsAsync();
        await VerifyCancellationOutsideLockAsync();
        Console.WriteLine("Viewer source admission controls OK");
    }

    private static async Task VerifyResidentBypassesOnlyHeldBackgroundAsync()
    {
        var provider = new HeldThumbnails { Resident = Original with { Id = 2 } };
        await using var session = new ViewerSession(new Assets(), provider,
            new ViewerOptions { BackgroundSourceRequestLimit = 1 });
        using var cancel = new CancellationTokenSource();
        var held = session.GetThumbnailAsync(Original, ViewerThumbnailPriority.Background).AsTask();
        Require(provider.ResidentProbes == 0 && provider.Calls.Count == 1,
            "Immediately admitted background request invoked redundant resident probe.");
        var warm = session.GetThumbnailAsync(provider.Resident!, ViewerThumbnailPriority.Background).AsTask();
        Require((await warm.WaitAsync(Timeout)).CacheKey == "resident"
            && provider.Calls.Count == 1 && provider.ResidentProbes == 1 && !held.IsCompleted,
            "Resident result did not bypass only held source admission.");
        var changed = provider.Resident! with { SourceRevision = 2 };
        var miss = session.GetThumbnailAsync(changed, ViewerThumbnailPriority.Background, cancel.Token).AsTask();
        Require(!miss.IsCompleted && provider.Calls.Count == 1 && provider.ResidentProbes == 2, "Stale result bypassed admission.");
        var foreground = session.GetThumbnailAsync(changed, ViewerThumbnailPriority.Foreground).AsTask();
        try
        {
            var deadline = DateTime.UtcNow + Timeout;
            while (provider.Calls.Count < 2 && DateTime.UtcNow < deadline)
                await Task.Delay(1);
            Require(provider.Calls.Count == 2 && !held.IsCompleted, "Visible request did not promote past held background.");
            cancel.Cancel();
            await RequireCancelledAsync(miss);
            provider.Calls.Single(c => c.Asset == changed).Result.TrySetResult(new ViewerThumbnail("visible", "", 1, 1));
            Require((await foreground.WaitAsync(Timeout)).CacheKey == "visible", "Visible promoted result lost.");
        }
        finally
        {
            foreach (var call in provider.Calls)
                call.Result.TrySetResult(new ViewerThumbnail("held", "", 1, 1));
        }
        await held.WaitAsync(Timeout);
        Console.WriteLine("Resident source admission exact hit/miss, promotion and cancellation OK");
    }

    private static async Task VerifyExactSourceAsync()
    {
        var provider = new HeldThumbnails();
        await using var session = new ViewerSession(new Assets(), provider);
        using var speculative = new CancellationTokenSource();

        var background = session.GetThumbnailAsync(Original,
            ViewerThumbnailPriority.Background, speculative.Token).AsTask();
        var foreground = session.GetThumbnailAsync(Original,
            ViewerThumbnailPriority.Foreground).AsTask();
        Require(provider.Calls.Count == 1, "Exact source did not coalesce");
        var old = provider.Calls.Single();
        Require(old.Promotion.IsCancellationRequested, "Exact source was not promoted");
        speculative.Cancel();
        await RequireCancelledAsync(background);
        Require(!old.Cancellation.IsCancellationRequested,
            "Detaching speculative waiter cancelled visible source");

        ViewerAsset[] changed =
        [
            Original with { SourceRevision = 2 },
            Original with { FileSize = Original.FileSize + 1 },
            Original with { ModifiedAtUtcTicks = Original.ModifiedAtUtcTicks + 1 },
            Original with { RelativePath = "new.png" },
            Original with { SourceIdentity = "new-identity" },
            Original with { VerifiedContentIdentity = "new-proof" }
        ];

        foreach (var asset in changed)
        {
            var countBefore = provider.Calls.Count;
            using var changedCancellation = new CancellationTokenSource();
            var next = session.GetThumbnailAsync(asset,
                ViewerThumbnailPriority.Foreground, changedCancellation.Token).AsTask();
            Require(provider.Calls.Count == countBefore + 1, "Different source joined old request");
            var call = provider.Calls.Last();
            Require(call.Asset == asset, "Incorrect source admitted");
            changedCancellation.Cancel();
            await RequireCancelledAsync(next);
            Require(call.Cancellation.IsCancellationRequested, "Changed-source cancellation lost");
            Require(!old.Cancellation.IsCancellationRequested && !foreground.IsCompleted,
                "Different-source cancellation affected old visible waiter");
            call.Result.TrySetCanceled(call.Cancellation);
        }

        old.Result.SetResult(new ViewerThumbnail("old-result", "", 1, 1));
        Require((await foreground.WaitAsync(Timeout)).CacheKey == "old-result",
            "Original waiter received a different source result");
        Console.WriteLine("Exact-source promotion, six source distinctions, independent cancellation OK");
    }

    private static async Task VerifyStartedPrefetchDrainsAsync()
    {
        using var source = new CancellationTokenSource();
        var assets = new CancelDuringEnumerationAssets(source);
        var provider = new HeldThumbnails();
        var session = new ViewerSession(assets, provider);
        var prefetch = session.PrefetchAsync(0, 2, source.Token);
        var dispose = session.DisposeAsync().AsTask();
        try
        {
            Require(!prefetch.IsCompleted, "Prefetch retired before launched asset lookup drained");
            Require(!dispose.IsCompleted, "Dispose overtook launched asset lookup");
        }
        finally
        {
            assets.Release.TrySetResult(Original);
            await RequireCancelledAsync(prefetch);
            await dispose.WaitAsync(Timeout);
        }

        Require(assets.Calls == 1 && provider.Calls.IsEmpty,
            "Cancelled enumeration admitted another source");
        Console.WriteLine("Prefetch cancellation and shutdown drain OK");
    }

    private static async Task VerifyCancellationOutsideLockAsync()
    {
        var provider = new HeldThumbnails();
        await using var session = new ViewerSession(new Assets(), provider);
        using var cancel = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = session.GetThumbnailAsync(Original,
            ViewerThumbnailPriority.Foreground, cancel.Token).AsTask();
        var old = provider.Calls.Single();
        using var registration = old.Cancellation.Register(() =>
        {
            entered.TrySetResult();
            _ = release.Wait(TimeSpan.FromSeconds(30));
        });
        var cancelling = Task.Run(cancel.Cancel);
        Task<ViewerThumbnail>? next = null;
        try
        {
            await entered.Task.WaitAsync(Timeout);
            var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            next = Task.Run(async () =>
            {
                var request = session.GetThumbnailAsync(Original,
                    ViewerThumbnailPriority.Foreground);
                admitted.TrySetResult();
                return await request;
            });
            // A pending native cancellation callback cannot hold the
            // session gate or leave the cancelled request published.
            await admitted.Task.WaitAsync(Timeout);
            Require(provider.Calls.Count == 2, "New waiter joined unowned cancelled request");
            provider.Calls.Last().Result.TrySetResult(new ViewerThumbnail("next", "", 1, 1));
            Require((await next.WaitAsync(Timeout)).CacheKey == "next", "New request result lost");
        }
        finally
        {
            release.Set();
            old.Result.TrySetCanceled(old.Cancellation);
            await cancelling.WaitAsync(Timeout);
            await RequireCancelledAsync(original);
            if (next is not null)
            {
                foreach (var call in provider.Calls)
                    call.Result.TrySetResult(new ViewerThumbnail("cleanup", "", 1, 1));
                await next.WaitAsync(Timeout);
            }
        }
        Console.WriteLine("Cancellation callback outside session gate OK");
    }

    private static async Task RequireCancelledAsync(Task task)
    {
        try
        {
            await task.WaitAsync(Timeout);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        throw new InvalidOperationException("Expected cancellation");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class Assets : IViewerAssetProvider
    {
        public long Count => 2;

        public ValueTask<ViewerAsset> GetAssetAsync(long index, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Original);
        }
    }

    private sealed class CancelDuringEnumerationAssets(CancellationTokenSource cancel) : IViewerAssetProvider
    {
        public long Count => 2;
        public int Calls { get; private set; }
        public TaskCompletionSource<ViewerAsset> Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<ViewerAsset> GetAssetAsync(long index, CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;
            Calls++;
            cancel.Cancel();
            return new ValueTask<ViewerAsset>(Release.Task);
        }
    }

    private sealed record Call(ViewerAsset Asset, CancellationToken Promotion, CancellationToken Cancellation)
    {
        public TaskCompletionSource<ViewerThumbnail> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class HeldThumbnails : IPromotableViewerThumbnailProvider, IResidentViewerThumbnailProvider
    {
        public ViewerAsset? Resident { get; init; }
        public int ResidentProbes { get; private set; }
        public ViewerThumbnail? TryGetResidentThumbnail(ViewerAsset asset, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ResidentProbes++;
            return Resident == asset ? new ViewerThumbnail("resident", "", 1, 1) : null;
        }

        public ConcurrentQueue<Call> Calls { get; } = new();

        public ValueTask<ViewerThumbnail> RequestAsync(ViewerAsset asset,
            ViewerThumbnailPriority priority, CancellationToken cancellationToken = default) =>
            Start(asset, CancellationToken.None, cancellationToken);

        public ValueTask<ViewerThumbnail> RequestPromotableBackgroundAsync(ViewerAsset asset,
            CancellationToken foregroundPromotionToken, CancellationToken cancellationToken = default) =>
            Start(asset, foregroundPromotionToken, cancellationToken);

        private ValueTask<ViewerThumbnail> Start(ViewerAsset asset,
            CancellationToken promotion, CancellationToken cancellation)
        {
            var call = new Call(asset, promotion, cancellation);
            Calls.Enqueue(call);
            return new ValueTask<ViewerThumbnail>(call.Result.Task.WaitAsync(cancellation));
        }
    }
}
