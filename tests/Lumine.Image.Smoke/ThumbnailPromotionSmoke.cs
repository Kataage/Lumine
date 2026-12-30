using Lumine.Image;

internal static class ThumbnailPromotionSmoke
{
    public static void Run()
    {
        using var promote = new CancellationTokenSource();
        using var canceledRequest = new CancellationTokenSource();
        var source = new ThumbnailSource(1, 1, "fixture-only.png", 100, 100);
        var first = NewItem(ThumbnailPriority.Background, default, default);
        var target = NewItem(ThumbnailPriority.Background, promote.Token, default);
        // Same source/revision/profile, different completion; do not accidentally
        // promote by source identity or start another source request.
        var unrelated = NewItem(ThumbnailPriority.Background, default, default);
        var canceled = NewItem(ThumbnailPriority.Background, promote.Token,
            canceledRequest.Token);
        var olderForeground = NewItem(ThumbnailPriority.Foreground, default, default);
        var background = new Queue<ThumbnailPipeline.WorkItem>(
            [first, target, unrelated, canceled]);
        var foreground = new Queue<ThumbnailPipeline.WorkItem>([olderForeground]);

        ThumbnailPipeline.PromoteQueuedBackgroundCore(
            background, foreground, target.Completion);
        Require(background.Count == 4 && foreground.Count == 1,
            "A missing promotion signal moved queued work.");

        promote.Cancel();
        canceledRequest.Cancel();
        ThumbnailPipeline.PromoteQueuedBackgroundCore(
            background, foreground, target.Completion);
        ThumbnailPipeline.PromoteQueuedBackgroundCore(
            background, foreground, target.Completion);
        ThumbnailPipeline.PromoteQueuedBackgroundCore(
            background, foreground, canceled.Completion);
        ThumbnailPipeline.PromoteQueuedBackgroundCore(
            background, foreground, NewItem(ThumbnailPriority.Background,
                promote.Token, default).Completion);
        Require(foreground.Count == 2 && background.Count == 3,
            "Queued promotion added/removed an item or moved a canceled request.");
        Require(ReferenceEquals(foreground.Dequeue(), olderForeground),
            "Promotion overtook an older foreground request.");
        var moved = foreground.Dequeue();
        Require(moved.Priority == ThumbnailPriority.Foreground
            && ReferenceEquals(moved.Completion, target.Completion)
            && moved.Source == target.Source && moved.Profile == target.Profile
            && moved.QueueAdmissionMilliseconds == target.QueueAdmissionMilliseconds
            && moved.QueuedAtTimestamp == target.QueuedAtTimestamp
            && moved.CancellationToken == target.CancellationToken,
            "Queued promotion did not preserve the exact work and timing.");
        Require(ReferenceEquals(background.Dequeue(), first)
            && ReferenceEquals(background.Dequeue(), unrelated)
            && ReferenceEquals(background.Dequeue(), canceled),
            "Promotion disturbed unrelated background order.");

        Require(NewItem(ThumbnailPriority.Background, promote.Token, default)
                    .WithForegroundPromotion().Priority == ThumbnailPriority.Foreground,
            "A signal before enqueue or during borrowing was lost.");
        Require(canceled.WithForegroundPromotion().Priority == ThumbnailPriority.Background
            && ReferenceEquals(first.WithForegroundPromotion(), first)
            && ReferenceEquals(moved.WithForegroundPromotion(), moved),
            "Canceled, ordinary or already-promoted work changed unexpectedly.");
        Console.WriteLine("[thumbnail-promotion] exact completion identity, FIFO, pre-publication, cancellation and repeat PASS");

        ThumbnailPipeline.WorkItem NewItem(
            ThumbnailPriority priority,
            CancellationToken foregroundPromotionToken,
            CancellationToken cancellationToken) =>
            new(source, ThumbnailProfiles.GridSmall, priority,
                new TaskCompletionSource<ThumbnailResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously),
                QueueAdmissionMilliseconds: 2, QueuedAtTimestamp: 3,
                ForegroundPromotionToken: foregroundPromotionToken,
                CancellationToken: cancellationToken);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
