using Lumine.Library;

namespace Lumine.App;

// Ordinary attached libraries ingest by default. Keep an explicit emergency
// opt-out and isolate the two controlled A/B arms from automatic attachment.
internal static class GenerationIngestionActivation
{
    internal static bool ShouldStartOnAttach(string? acceptanceMode, string? setting, string? legacyPreview) =>
        acceptanceMode is not ("baseline" or "preview") &&
        !string.Equals(setting, "0", StringComparison.Ordinal) &&
        !string.Equals(legacyPreview, "0", StringComparison.Ordinal);
}

// A runtime owns the lease through its entire teardown, not merely the
// worker loop. Only the worker acquires it; the runtime releases after join
// and catalog/pool cleanup. A cancelled waiter never releases another owner.
internal sealed class GenerationIngestionLease(SemaphoreSlim gate)
{
    private int _held;
    internal bool IsHeld => Volatile.Read(ref _held) != 0;

    internal async Task AcquireAsync(CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        Volatile.Write(ref _held, 1);
    }

    // Only after the acquiring worker has been joined.
    internal void Release()
    {
        if (Interlocked.Exchange(ref _held, 0) != 0)
            gate.Release();
    }
}

// Diagnostic counters are independent atomic reads, not a transactional snapshot.
internal readonly record struct GenerationIngestionDiagnostics(
    bool Running, long Stored, long Deferred, long CompletedSweeps,
    long PausedSlices, long BusySlices, long SliceFailures, string? TerminalFault,
    bool WaitingForOwner);

// Explicit lifetime owner. No fire-and-forget task, timer callback, or per-file queue.
// A caller must await DisposeAsync before releasing the catalog/clearing pools.
internal sealed class GenerationMetadataIngestionWorker : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly object _disposeGate = new();
    private readonly Task _loop;
    private readonly GenerationIngestionLease? _ownership;
    private Task? _disposeTask;
    private long _stored, _deferred, _sweeps, _sliceFailures, _pausedSlices, _busySlices;
    private string? _terminalFault;

    internal long Stored => Interlocked.Read(ref _stored);
    internal long Deferred => Interlocked.Read(ref _deferred);
    internal long CompletedSweeps => Interlocked.Read(ref _sweeps);
    internal long SliceFailures => Interlocked.Read(ref _sliceFailures);
    // Type only: never expose source paths, metadata or SQL parameter values.
    internal string? TerminalFault => Volatile.Read(ref _terminalFault);
    internal Task Completion => _loop;
    internal GenerationIngestionDiagnostics Snapshot() => new(!_loop.IsCompleted,
        Stored, Deferred, CompletedSweeps, Interlocked.Read(ref _pausedSlices),
        Interlocked.Read(ref _busySlices), SliceFailures,
        TerminalFault ?? (_loop.IsFaulted ? "WorkerTaskFaulted" : null),
        !_loop.IsCompleted && _ownership is { IsHeld: false });

    internal GenerationMetadataIngestionWorker(
        GenerationMetadataIngestionPump pump, Func<bool> canRun,
        GenerationIngestionLease? ownership = null)
    {
        ArgumentNullException.ThrowIfNull(pump);
        ArgumentNullException.ThrowIfNull(canRun);
        _ownership = ownership;
        _loop = Task.Run(() => RunAsync(pump, canRun, _stop.Token));
    }

    private async Task RunAsync(GenerationMetadataIngestionPump pump, Func<bool> canRun,
        CancellationToken token)
    {
        int consecutiveFailures = 0;
        try
        {
            if (_ownership is not null)
                await _ownership.AcquireAsync(token).ConfigureAwait(false);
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
                    else if (slice.Status == GenerationIngestionSliceStatus.Paused)
                        Interlocked.Increment(ref _pausedSlices);
                    else if (slice.Status == GenerationIngestionSliceStatus.Busy)
                        Interlocked.Increment(ref _busySlices);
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
