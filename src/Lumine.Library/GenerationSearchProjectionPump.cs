using System.Diagnostics;

namespace Lumine.Library;

public enum GenerationSearchSliceStatus { Progress, SweepCompleted, Paused, Busy }

public readonly record struct GenerationSearchSweepCursor(long Horizon,long AfterId);
public readonly record struct GenerationSearchSlice(
    GenerationSearchSliceStatus Status,GenerationSearchSweepCursor Cursor,
    int Scanned,int Attempted,int Published,int Unchanged,int Deferred);

// The runtime must own and join one loop before catalog disposal. This pump
// does not start a timer, hold a read transaction across calls, or keep a queue.
// Cursor is only advanced after work completes; process restart from zero
// safely skips envelope-current rows. No durable cursor required for correctness.
public sealed class GenerationSearchProjectionPump(LibraryRepository repository,long? libraryId=null)
{
    public const int MaxWritesPerSlice=8;
    public static readonly TimeSpan SoftSliceBudget=TimeSpan.FromMilliseconds(100);
    // Single-flight admission only: callers never wait on this gate.
    private int _running;
    private GenerationSearchSweepCursor? _cursor;

    public async Task<GenerationSearchSlice> RunSliceAsync(Func<bool> canRun,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(canRun);token.ThrowIfCancellationRequested();
        if(Interlocked.CompareExchange(ref _running,1,0)!=0)
        {
            token.ThrowIfCancellationRequested();
            return new(GenerationSearchSliceStatus.Busy,default,0,0,0,0,0);
        }
        try{return await Task.Run(()=>RunCoreAsync(canRun,token),token).ConfigureAwait(false);}
        finally{Volatile.Write(ref _running,0);}
    }

    private async Task<GenerationSearchSlice> RunCoreAsync(Func<bool> canRun,CancellationToken token)
    {
        long started=Stopwatch.GetTimestamp();
        int scanned=0,attempted=0,published=0,unchanged=0,deferred=0;
        GenerationSearchSlice Result(GenerationSearchSliceStatus status)=>
            new(status,_cursor??default,scanned,attempted,published,unchanged,deferred);
        if(!canRun())return Result(GenerationSearchSliceStatus.Paused);
        token.ThrowIfCancellationRequested();
        _cursor??=new GenerationSearchSweepCursor(await repository.GetGenerationMetadataDiscoveryHorizonAsync(token).ConfigureAwait(false),0);
        var cursor=_cursor.Value;
        var page=await repository.DiscoverGenerationSearchAsync(cursor.AfterId,cursor.Horizon,
            LibraryRepository.MaxGenerationSearchDiscoveryPageSize,token).ConfigureAwait(false);
        scanned=page.Scanned;
        foreach(var item in page.Items)
        {
            token.ThrowIfCancellationRequested();
            // Same attached-library policy as acquisition; global keyset remains bounded.
            if(libraryId is { } scope&&item.Source.LibraryId!=scope)continue;
            if(!canRun())return Result(GenerationSearchSliceStatus.Paused);
            if(attempted>=MaxWritesPerSlice||(attempted>0&&Stopwatch.GetElapsedTime(started)>=SoftSliceBudget))
                return Result(GenerationSearchSliceStatus.Progress);
            GenerationSearchPublishOutcome outcome;
            try
            {
                outcome=await repository.PublishGenerationSearchAsync(item.Source,item.RelativePath,cancellationToken: token,canRun: canRun).ConfigureAwait(false);
            }
            catch(InvalidDataException)
            {
                // Invalid payload is not a negative result. Revisit next sweep.
                token.ThrowIfCancellationRequested();outcome=GenerationSearchPublishOutcome.Rejected;
            }
            attempted++;
            if(outcome==GenerationSearchPublishOutcome.Paused)return Result(GenerationSearchSliceStatus.Paused);
            if(outcome==GenerationSearchPublishOutcome.Published)published++;
            else if(outcome==GenerationSearchPublishOutcome.Unchanged)unchanged++;
            else deferred++;
            _cursor=cursor with {AfterId=item.Source.AssetId};
        }
        _cursor=cursor with {AfterId=page.NextAfterId};
        if(!page.Completed)return Result(GenerationSearchSliceStatus.Progress);
        var result=Result(GenerationSearchSliceStatus.SweepCompleted);
        _cursor=null;
        return result;
    }
}
