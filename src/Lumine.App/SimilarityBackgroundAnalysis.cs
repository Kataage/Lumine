namespace Lumine.App;

// Only background workers use this slot; the viewer never waits on it.
internal sealed class BackgroundLibraryWorkSlot
{
    internal static BackgroundLibraryWorkSlot Shared { get; }=new();

    private int _occupied;
    internal IDisposable? TryEnter()=>Interlocked.CompareExchange(ref _occupied,1,0)==0?new Lease(this):null;

    private sealed class Lease(BackgroundLibraryWorkSlot owner):IDisposable
    {
        private BackgroundLibraryWorkSlot? _owner=owner;
        public void Dispose()
        {
            var current=Interlocked.Exchange(ref _owner,null);
            if(current is not null)Volatile.Write(ref current._occupied,0);
        }
    }
}

internal enum SimilarityBackgroundStatus { Idle, Waiting, Running, Pausing, Paused, Completed, Busy, Changed, Failed }
internal sealed record SimilarityBackgroundSnapshot(SimilarityBackgroundStatus Status,int Attempted=0,int Stored=0);
internal sealed record SimilarityBackgroundPlan(SimilarityReviewSource Source,long Version);

internal sealed class SimilarityBackgroundAnalysis(
    Func<bool> foregroundQuiet,Func<long> readCatalogVersion,
    Func<SimilarityBackgroundPlan,SimilarityBatchCursor?,CancellationToken,Task<SimilarityBatchResult>> analyzeOne,
    BackgroundLibraryWorkSlot slot):IAsyncDisposable
{
    private readonly object _gate=new();
    private SimilarityBackgroundSnapshot _snapshot=new(SimilarityBackgroundStatus.Idle);
    private SimilarityBackgroundPlan? _plan;
    private SimilarityBatchCursor? _cursor;
    private CancellationTokenSource? _active;
    private Task _loop=Task.CompletedTask;
    private Task _cancelCallbacks=Task.CompletedTask;
    private bool _disposed,_finishing;
    private static readonly TimeSpan QuietPoll=TimeSpan.FromMilliseconds(100);

    internal SimilarityBackgroundSnapshot Snapshot()
    {
        lock(_gate)
        {
            if(_active is null&&_plan is { } plan&&_snapshot.Status is (SimilarityBackgroundStatus.Paused or
                SimilarityBackgroundStatus.Busy)&&readCatalogVersion()!=plan.Version)
            {
                _cursor=null;_plan=null;
                _snapshot=_snapshot with{Status=SimilarityBackgroundStatus.Changed};
            }
            return _snapshot;
        }
    }

    internal bool TryStart(SimilarityBackgroundPlan plan)
    {
        lock(_gate)
        {
            if(_disposed||_active is not null||readCatalogVersion()!=plan.Version)return false;
            _plan=plan;_cursor=null;
            StartLocked(plan,null,0,0);
            return true;
        }
    }

    internal bool TryResume()
    {
        lock(_gate)
        {
            if(_disposed||_active is not null||_plan is not { } plan||
                _snapshot.Status is not (SimilarityBackgroundStatus.Paused or SimilarityBackgroundStatus.Busy))
                return false;
            if(readCatalogVersion()!=plan.Version)
            {
                _cursor=null;_plan=null;
                _snapshot=_snapshot with {Status=SimilarityBackgroundStatus.Changed};
                return false;
            }
            StartLocked(plan,_cursor,_snapshot.Attempted,_snapshot.Stored);
            return true;
        }
    }

    internal bool TryPause()
    {
        lock(_gate)
        {
            if(_finishing||_active is not {IsCancellationRequested:false} current)return false;
            _snapshot=_snapshot with{Status=SimilarityBackgroundStatus.Pausing};
            _cancelCallbacks=current.CancelAsync();
            return true;
        }
    }

    private void StartLocked(SimilarityBackgroundPlan plan,SimilarityBatchCursor? cursor,int attempted,int stored)
    {
        var cancellation=new CancellationTokenSource();
        _active=cancellation;
        _cancelCallbacks=Task.CompletedTask;
        _snapshot=new(SimilarityBackgroundStatus.Waiting,attempted,stored);
        _loop=Task.Run(()=>RunAsync(plan,cursor,attempted,stored,cancellation));
    }

    private async Task RunAsync(SimilarityBackgroundPlan plan,SimilarityBatchCursor? cursor,
        int attempted,int stored,CancellationTokenSource cancellation)
    {
        SimilarityBatchResult? final=null;
        try
        {
            final=await SimilarityContinuousAnalysis.RunAsync(cursor,readCatalogVersion,plan.Version,
                (c,ct)=>RunAdmittedSliceAsync(plan,c,ct),p=>
                {
                    lock(_gate)_snapshot=_snapshot with{Attempted=attempted+p.Attempted,Stored=stored+p.Stored};
                },cancellation.Token).ConfigureAwait(false);
        }
        catch(Exception error) when(error is not (OutOfMemoryException or AccessViolationException))
        {
            System.Diagnostics.Trace.TraceError(error.ToString());
        }
        finally
        {
            Task callbacks;
            lock(_gate){_finishing=true;callbacks=_cancelCallbacks;}
            try{await callbacks.ConfigureAwait(false);}
            catch(Exception error) when(error is not (OutOfMemoryException or AccessViolationException))
            {
                System.Diagnostics.Trace.TraceError(error.ToString());
                final=null;
            }
            finally
            {
                lock(_gate)
                {
                    _cursor=final?.Cursor;
                    if(final?.Status==SimilarityBatchStatus.CatalogChanged)_plan=null;
                    _snapshot=_snapshot with{Status=final?.Status switch
                    {
                        SimilarityBatchStatus.Completed=>SimilarityBackgroundStatus.Completed,
                        SimilarityBatchStatus.Cancelled=>SimilarityBackgroundStatus.Paused,
                        SimilarityBatchStatus.Busy=>SimilarityBackgroundStatus.Busy,
                        SimilarityBatchStatus.CatalogChanged=>SimilarityBackgroundStatus.Changed,
                        _=>SimilarityBackgroundStatus.Failed
                    }};
                    cancellation.Dispose();
                    _active=null;_finishing=false;
                }
            }
        }
    }

    private async Task<SimilarityBatchResult> RunAdmittedSliceAsync(SimilarityBackgroundPlan plan,
        SimilarityBatchCursor? cursor,CancellationToken token)
    {
        try
        {
            while(true)
            {
                if(readCatalogVersion()!=plan.Version)return Empty(SimilarityBatchStatus.CatalogChanged,null);
                if(token.IsCancellationRequested)return Empty(SimilarityBatchStatus.Cancelled,cursor);
                if(foregroundQuiet())
                {
                    // Recheck after admission: foreground and catalog may have
                    // changed while another background worker owned the slot.
                    using var lease=slot.TryEnter();
                    if(lease is not null&&foregroundQuiet()&&readCatalogVersion()==plan.Version&&!token.IsCancellationRequested)
                    {
                        Publish(SimilarityBackgroundStatus.Running);
                        return await analyzeOne(plan,cursor,token).ConfigureAwait(false);
                    }
                }
                Publish(SimilarityBackgroundStatus.Waiting);
                await Task.Delay(QuietPoll,token).ConfigureAwait(false);
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested)
        {return Empty(SimilarityBatchStatus.Cancelled,cursor);}
    }

    private void Publish(SimilarityBackgroundStatus status)
    {
        lock(_gate)if(_snapshot.Status!=SimilarityBackgroundStatus.Pausing)_snapshot=_snapshot with{Status=status};
    }

    private static SimilarityBatchResult Empty(SimilarityBatchStatus status,SimilarityBatchCursor? cursor)=>
        new(status,new(0,0,0,0,0,0,0,0),cursor,status==SimilarityBatchStatus.Cancelled);

    public async ValueTask DisposeAsync()
    {
        Task wait;
        lock(_gate)
        {
            _disposed=true;
            if(!_finishing&&_active is {IsCancellationRequested:false} stopping)_cancelCallbacks=stopping.CancelAsync();
            wait=_loop;
        }
        await wait.ConfigureAwait(false);
    }
}
