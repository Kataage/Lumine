namespace Lumine.App;

// The caller owns the UI context. The lock also protects cancellation
// lifetime against a finishing task, and permits deterministic smoke tests.
internal sealed class LatestBrowseQueryQueue
{
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;
    private CancellationTokenSource? _latest;

    internal Task Enqueue(Func<CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        Task previous;
        CancellationTokenSource source;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _latest?.Cancel();
            previous = _tail;
            source = new CancellationTokenSource();
            _latest = source;
            _tail = completion.Task;
        }

        _ = RunAsync(previous, source, work, completion);
        return completion.Task;
    }

    internal void Cancel()
    {
        lock (_gate) _latest?.Cancel();
    }

    internal Task DrainAsync()
    {
        lock (_gate)
        {
            _latest?.Cancel();
            return _tail;
        }
    }

    private async Task RunAsync(Task previous, CancellationTokenSource source,
        Func<CancellationToken, Task> work, TaskCompletionSource completion)
    {
        Exception? failure = null;
        try
        {
            try { await previous; }
            catch (Exception) { /* Prior caller owns its error; keep queue usable. */ }

            if (!source.IsCancellationRequested)
                await work(source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            // Expected supersession. The work must finish any commit/rebind.
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_latest, source)) _latest = null;
                source.Dispose();
            }

            if (failure is null) completion.TrySetResult();
            else completion.TrySetException(failure);
        }
    }
}
