using Lumine.App;

internal static class LatestBrowseQueryQueueSmoke
{
    internal static async Task RunAsync()
    {
        var queue = new LatestBrowseQueryQueue();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int middle = 0, last = 0, active = 0;
        var first = queue.Enqueue(async token =>
        {
            Interlocked.Increment(ref active);
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
            Interlocked.Decrement(ref active);
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var skipped = queue.Enqueue(_ =>
        {
            Interlocked.Increment(ref middle);
            return Task.CompletedTask;
        });
        var latest = queue.Enqueue(_ =>
        {
            if (Volatile.Read(ref active) != 0) throw new InvalidOperationException("overlapping query transaction");
            Interlocked.Increment(ref last);
            return Task.CompletedTask;
        });
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (latest.IsCompleted) throw new InvalidOperationException("queue did not join previous commit");
        release.TrySetResult();
        await Task.WhenAll(first, skipped, latest).WaitAsync(TimeSpan.FromSeconds(5));
        if (middle != 0 || last != 1) throw new InvalidOperationException("superseded queued query ran");

        var drainEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drainRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drainCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = queue.Enqueue(async token =>
        {
            using var registration = token.Register(() => drainCancelled.TrySetResult());
            drainEntered.TrySetResult();
            await drainRelease.Task;
        });
        await drainEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var drain = queue.DrainAsync();
        await drainCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (drain.IsCompleted) throw new InvalidOperationException("drain abandoned owned work");
        drainRelease.TrySetResult();
        await Task.WhenAll(running, drain).WaitAsync(TimeSpan.FromSeconds(5));
        Console.WriteLine("[metadata-833-query-queue] latest-only serialization and cancel/join passed");
    }
}
