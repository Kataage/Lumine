using Lumine.Image;

internal static class ThumbnailAdmissionContractSmoke
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Run()
    {
        var cases = 0;
        foreach (var priority in new[] { ThumbnailPriority.Foreground, ThumbnailPriority.Background, ThumbnailPriority.Interactive })
        for (var count = 0; count <= 8; count++)
        for (var mask = 0; mask < (1 << count); mask++)
        for (var availableSignals = 0; availableSignals <= count; availableSignals++)
        {
            using var signal = new SemaphoreSlim(availableSignals, Math.Max(1, count));
            using var slots = new SemaphoreSlim(0, Math.Max(1, count));
            var items = Enumerable.Range(0, count)
                .Select(i => Item(i + 1, priority, new CancellationToken((mask & (1 << i)) != 0)))
                .ToArray();
            var queue = new Queue<ThumbnailPipeline.WorkItem>(items);
            ThumbnailPipeline.ReclaimCancelledQueueCore(queue, signal, slots);
            var removed = items.Where(static item => item.CancellationToken.IsCancellationRequested).Take(availableSignals).ToArray();
            var remaining = items.Where(item => !removed.Contains(item)).ToArray();
            Require(queue.SequenceEqual(remaining), "Reclamation reordered live or unreserved items.");
            Require(signal.CurrentCount == availableSignals - removed.Length
                && slots.CurrentCount == removed.Length, "Queue or admission permits did not conserve.");
            Require(removed.All(static item => item.Completion.Task.IsCanceled)
                && remaining.All(static item => !item.Completion.Task.IsCompleted), "Completion identity changed.");
            // Simulate previously reserved/unpublished permits being returned
            // by the worker/publication path. Only now may remaining dead
            // requests be reclaimed; live items retain their original order.
            if (count > availableSignals)
                signal.Release(count - availableSignals);
            ThumbnailPipeline.ReclaimCancelledQueueCore(queue, signal, slots);
            var live = items.Where(static item => !item.CancellationToken.IsCancellationRequested).ToArray();
            Require(queue.SequenceEqual(live) && signal.CurrentCount == live.Length
                && slots.CurrentCount == count - live.Length, "Deferred cancellation or permit return lost work.");
            cases++;
        }

        // Shared signal for foreground/background, with one active borrowed
        // request retaining its admission permit and unavailable to reclamation.
        using var sharedSignal = new SemaphoreSlim(3, 4);
        using var sharedSlots = new SemaphoreSlim(0, 4);
        using var promotion = new CancellationTokenSource();
        using var cancellation = new CancellationTokenSource();
        var front = Item(1, ThumbnailPriority.Foreground, CancellationToken.None);
        var backgroundLive = Item(2, ThumbnailPriority.Background, CancellationToken.None);
        var moving = Item(3, ThumbnailPriority.Background, cancellation.Token, promotion.Token);
        var foregroundQueue = new Queue<ThumbnailPipeline.WorkItem>([front]);
        var backgroundQueue = new Queue<ThumbnailPipeline.WorkItem>([backgroundLive, moving]);
        promotion.Cancel();
        ThumbnailPipeline.PromoteQueuedBackgroundCore(backgroundQueue, foregroundQueue, moving.Completion);
        Require(foregroundQueue.Count == 2 && backgroundQueue.Count == 1, "Promotion prerequisite failed.");
        cancellation.Cancel();
        ThumbnailPipeline.ReclaimCancelledQueueCore(foregroundQueue, sharedSignal, sharedSlots);
        ThumbnailPipeline.ReclaimCancelledQueueCore(backgroundQueue, sharedSignal, sharedSlots);
        Require(foregroundQueue.SequenceEqual([front]) && backgroundQueue.SequenceEqual([backgroundLive])
            && moving.Completion.Task.IsCanceled && sharedSignal.CurrentCount == 2
            && sharedSlots.CurrentCount == 1, "Promotion/reclamation or borrowed admission bound changed.");
        // A new waiter consumes the single freed slot; borrowed work can
        // still return without growing the bounded admission total.
        Require(sharedSlots.Wait(0), "Reclaimed admission was unavailable.");
        var borrowed = Item(4, ThumbnailPriority.Background, CancellationToken.None);
        backgroundQueue.Enqueue(borrowed);
        sharedSignal.Release();
        Require(foregroundQueue.Count + backgroundQueue.Count + 1 == 4
            && sharedSignal.CurrentCount == 3 && sharedSlots.CurrentCount == 0, "Borrowed requeue exceeded admission bound.");

        // Shared queued signal is possible with <=3 workers, but admission
        // slots are always separate for Interactive versus generic requests.
        using var mixedSignal = new SemaphoreSlim(2, 2);
        using var interactiveSlots = new SemaphoreSlim(0, 1);
        using var genericSlots = new SemaphoreSlim(0, 1);
        var interactive = Item(5, ThumbnailPriority.Interactive, new CancellationToken(true));
        var generic = Item(6, ThumbnailPriority.Foreground, new CancellationToken(true));
        var iq = new Queue<ThumbnailPipeline.WorkItem>([interactive]);
        var gq = new Queue<ThumbnailPipeline.WorkItem>([generic]);
        ThumbnailPipeline.ReclaimCancelledQueueCore(iq, mixedSignal, interactiveSlots);
        Require(interactiveSlots.CurrentCount == 1 && genericSlots.CurrentCount == 0
            && mixedSignal.CurrentCount == 1 && gq.Count == 1, "Interactive reclaim released a general admission.");
        ThumbnailPipeline.ReclaimCancelledQueueCore(gq, mixedSignal, genericSlots);
        Require(interactiveSlots.CurrentCount == 1 && genericSlots.CurrentCount == 1
            && mixedSignal.CurrentCount == 0 && iq.Count == 0 && gq.Count == 0, "Shared signals were over-released.");

        Console.WriteLine($"[thumbnail-admission-contract] permit conservation/live order/promotion/borrow/shared lane PASS cases={cases}");
    }

    private static ThumbnailPipeline.WorkItem Item(long id, ThumbnailPriority priority, CancellationToken token,
        CancellationToken promotion = default) =>
        new(new ThumbnailSource(id, 1, "synthetic.png", 1, 1), ThumbnailProfiles.GridSmall, priority,
            new TaskCompletionSource<ThumbnailResult>(TaskCreationOptions.RunContinuationsAsynchronously),
            0, 0, promotion, token);
}
