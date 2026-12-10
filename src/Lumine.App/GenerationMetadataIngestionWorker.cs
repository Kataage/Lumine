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
    bool WaitingForOwner)
{
    internal long ProjectionPublished { get; init; }
    internal long ProjectionDeferred { get; init; }
    internal long ProjectionCompletedSweeps { get; init; }
    internal long CollectedTerms { get; init; }
}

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
    private long _projectionPublished, _projectionDeferred, _projectionSweeps, _collectedTerms;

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
        !_loop.IsCompleted && _ownership is { IsHeld: false })
        {
            ProjectionPublished=Interlocked.Read(ref _projectionPublished),
            ProjectionDeferred=Interlocked.Read(ref _projectionDeferred),
            ProjectionCompletedSweeps=Interlocked.Read(ref _projectionSweeps),
            CollectedTerms=Interlocked.Read(ref _collectedTerms)
        };

    internal GenerationMetadataIngestionWorker(
        GenerationMetadataIngestionPump pump, Func<bool> canRun,
        GenerationIngestionLease? ownership = null,
        LibraryRepository? searchRepository = null, long? searchLibraryId = null, BackgroundLibraryWorkSlot? backgroundSlot = null)
    {
        ArgumentNullException.ThrowIfNull(pump);
        ArgumentNullException.ThrowIfNull(canRun);
        _ownership = ownership;
        var projection=searchRepository is null?null:new GenerationSearchProjectionPump(searchRepository,searchLibraryId);
        _loop = Task.Run(() => RunAsync(pump, canRun, projection, searchRepository, backgroundSlot, _stop.Token));
    }

    private async Task RunAsync(GenerationMetadataIngestionPump pump, Func<bool> canRun,
        GenerationSearchProjectionPump? projection, LibraryRepository? searchRepository,
        BackgroundLibraryWorkSlot? backgroundSlot,CancellationToken token)
    {
        // One owner and one task; no overlapping acquisition/projection/GC.
        // Each lane has its own due time and failure budget. Acquisition-only
        // diagnostics keep their original cadence and counters.
        long[] due=[0,projection is null?long.MaxValue:0,long.MaxValue];
        int[] failures=new int[3];
        long? termHorizon=null;long termAfter=0;
        try
        {
            if (_ownership is not null)
                await _ownership.AcquireAsync(token).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int lane=0;
                for(int i=1;i<due.Length;i++)if(due[i]<due[lane])lane=i;
                long now=Environment.TickCount64;
                if(due[lane]>now)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(60_000,due[lane]-now)),token).ConfigureAwait(false);
                    continue;
                }
                TimeSpan delay;
                try
                {
                    using var admission=backgroundSlot?.TryEnter();
                    if(backgroundSlot is not null&&admission is null)
                    {
                        due[lane]=Environment.TickCount64+(long)GenerationMetadataIngestionPump.PausedDelay.TotalMilliseconds;
                        continue;
                    }
                    if(lane==0)
                    {
                        var slice = await pump.RunSliceAsync(canRun, token).ConfigureAwait(false);
                        Interlocked.Add(ref _stored, slice.Stored);
                        Interlocked.Add(ref _deferred, slice.Deferred);
                        if (slice.Status == GenerationIngestionSliceStatus.SweepCompleted)
                        {
                            Interlocked.Increment(ref _sweeps);
                            // A projection sweep may have passed assets before
                            // their cache became current. Revisit promptly when
                            // acquisition completes, without resetting a live cursor.
                            if(projection is not null)due[1]=Math.Min(due[1],Environment.TickCount64);
                        }
                        else if (slice.Status == GenerationIngestionSliceStatus.Paused)
                            Interlocked.Increment(ref _pausedSlices);
                        else if (slice.Status == GenerationIngestionSliceStatus.Busy)
                            Interlocked.Increment(ref _busySlices);
                        delay=GenerationMetadataIngestionPump.RecommendedDelay(slice.Status);
                    }
                    else if(lane==1)
                    {
                        var slice=await projection!.RunSliceAsync(canRun,token).ConfigureAwait(false);
                        Interlocked.Add(ref _projectionPublished,slice.Published);
                        Interlocked.Add(ref _projectionDeferred,slice.Deferred);
                        if(slice.Status==GenerationSearchSliceStatus.SweepCompleted)
                        {
                            Interlocked.Increment(ref _projectionSweeps);
                            // Begin at most one dictionary sweep per completed
                            // projection sweep. Never reset an active GC cursor.
                            if(due[2]==long.MaxValue)due[2]=Environment.TickCount64;
                        }
                        delay=slice.Status switch
                        {
                            GenerationSearchSliceStatus.SweepCompleted=>GenerationMetadataIngestionPump.BetweenSweeps,
                            GenerationSearchSliceStatus.Paused or GenerationSearchSliceStatus.Busy=>GenerationMetadataIngestionPump.PausedDelay,
                            _=>GenerationMetadataIngestionPump.BetweenSlices
                        };
                    }
                    else
                    {
                        delay=GenerationMetadataIngestionPump.PausedDelay;
                        if(canRun())
                        {
                            termHorizon??=await searchRepository!.GetGenerationSearchTermHorizonAsync(token).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            if(canRun())
                            {
                                var page=await searchRepository!.CollectGenerationSearchTermsAsync(
                                    termAfter,termHorizon.Value,token:token,canRun:canRun).ConfigureAwait(false);
                                if(page.Paused)
                                {
                                    // Retain the same horizon/cursor; the
                                    // transaction rolled back the entire page.
                                    failures[lane]=0;
                                    due[lane]=Environment.TickCount64+(long)GenerationMetadataIngestionPump.PausedDelay.TotalMilliseconds;
                                    await Task.Delay(GenerationMetadataIngestionPump.BetweenSlices,token).ConfigureAwait(false);
                                    continue;
                                }
                                termAfter=page.NextAfterId;
                                Interlocked.Add(ref _collectedTerms,page.Deleted);
                                if(page.Completed)
                                {
                                    termHorizon=null;termAfter=0;due[2]=long.MaxValue;failures[lane]=0;
                                    await Task.Delay(GenerationMetadataIngestionPump.BetweenSlices,token).ConfigureAwait(false);
                                    continue;
                                }
                                delay=GenerationMetadataIngestionPump.BetweenSlices;
                            }
                        }
                    }
                    failures[lane]=0;
                }
                catch (Exception ex) when (ex is not OperationCanceledException &&
                    ex is not OutOfMemoryException && ex is not AccessViolationException)
                {
                    Interlocked.Increment(ref _sliceFailures);
                    if (++failures[lane] >= 4)
                    {
                        Volatile.Write(ref _terminalFault, ex.GetType().Name);
                        return;
                    }
                    delay = TimeSpan.FromSeconds(1 << (failures[lane] - 1));
                }
                due[lane]=Environment.TickCount64+(long)delay.TotalMilliseconds;
                // Enforce a quiet interval between all lanes, not merely
                // between writes within one lane.
                await Task.Delay(GenerationMetadataIngestionPump.BetweenSlices,token).ConfigureAwait(false);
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
