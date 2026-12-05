using Lumine.Library;

namespace Lumine.App;

// Explicit lifetime owner. No fire-and-forget task, timer callback, or per-file queue.
// A caller must await DisposeAsync before releasing the catalog/clearing pools.
internal sealed class GenerationMetadataIngestionWorker : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly object _disposeGate = new();
    private readonly Task _loop;
    private Task? _disposeTask;
    private long _stored, _deferred, _sweeps, _sliceFailures;
    private string? _terminalFault;

    internal long Stored => Interlocked.Read(ref _stored);
    internal long Deferred => Interlocked.Read(ref _deferred);
    internal long CompletedSweeps => Interlocked.Read(ref _sweeps);
    internal long SliceFailures => Interlocked.Read(ref _sliceFailures);
    // Type only: never expose source paths, metadata or SQL parameter values.
    internal string? TerminalFault => Volatile.Read(ref _terminalFault);
    internal Task Completion => _loop;

    internal GenerationMetadataIngestionWorker(
        GenerationMetadataIngestionPump pump, Func<bool> canRun)
    {
        ArgumentNullException.ThrowIfNull(pump);
        ArgumentNullException.ThrowIfNull(canRun);
        _loop = Task.Run(() => RunAsync(pump, canRun, _stop.Token));
    }

    private async Task RunAsync(GenerationMetadataIngestionPump pump, Func<bool> canRun,
        CancellationToken token)
    {
        int consecutiveFailures = 0;
        try
        {
            // Do not immediately compete with owner startup.
            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                TimeSpan delay;
                try
                {
                    var slice = await pump.RunSliceAsync(canRun, token).ConfigureAwait(false);
                    Interlocked.Add(ref _stored, slice.Stored);
                    Interlocked.Add(ref _deferred, slice.Deferred);
                    if (slice.Status == GenerationIngestionSliceStatus.SweepCompleted)
                        Interlocked.Increment(ref _sweeps);
                    consecutiveFailures = 0;
                    delay = GenerationMetadataIngestionPump.RecommendedDelay(slice.Status);
                }
                catch (Exception ex) when (ex is not OperationCanceledException &&
                    ex is not OutOfMemoryException && ex is not AccessViolationException)
                {
                    // Unexpected catalog/program failures are not negative cache.
                    // Retry the retained cursor only a bounded number of times.
                    Interlocked.Increment(ref _sliceFailures);
                    if (++consecutiveFailures >= 4)
                    {
                        Volatile.Write(ref _terminalFault, ex.GetType().Name);
                        return;
                    }
                    delay = TimeSpan.FromSeconds(1 << (consecutiveFailures - 1));
                }
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            return new ValueTask(_disposeTask ??= StopAsync());
    }

    private async Task StopAsync()
    {
        try
        {
            _stop.Cancel();
            await _loop.ConfigureAwait(false);
        }
        finally { _stop.Dispose(); }
    }
}
