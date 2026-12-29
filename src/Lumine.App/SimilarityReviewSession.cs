using Lumine.Core.Similarity;
using Lumine.Library;

namespace Lumine.App;

internal sealed record SimilarityReviewSource(string CatalogIdentity,long LibraryId,long AssetId,long Revision);
internal sealed record SimilarityReviewTarget(long AssetId,long Revision);
internal enum SimilarityRequestCompletion { Applied, Busy, Superseded, Closed, NoSelection }

// An immutable, bounded view of the current review. No live SQLite
// snapshot, full fingerprint array or decoded raster is retained here.
internal sealed record SimilarityReviewState(
    SimilarityReviewSource? Source=null,SimilarityReviewTarget? Target=null,
    SimilarityNearQueryResult? Near=null,SimilarityGeometryQueryResult? Geometry=null,
    SimilarityExactSizePage? ExactPage=null,SimilarityExactPairResult? ExactPair=null,
    SimilarityVisualPairResult? Visual=null,SimilarityBackgroundQueryResult? Background=null)
{
    internal bool HasNextPage=>Near?.Results?.NextAfter is not null||
        Geometry?.Results?.NextAfter is not null||Background?.Results?.NextAfter is not null||
        ExactPage?.NextAfterAssetId is not null;
}

// One request at a time; supersession cancels but does not queue work.
// All public state transitions are owned by the UI context. The same
// contract can be tested without a dispatcher by serially awaiting calls.
// This class is read-only with respect to user data: relation commits and
// their receipts must have a separate lifecycle, never be discarded as
// though a committed write were a superseded read.
internal sealed class SimilarityReviewSession(SimilarityAnalysisCoordinator coordinator)
{
    private readonly object _gate=new();
    private SimilarityReviewState _state=new();
    private CancellationTokenSource? _active;
    private long _epoch;
    private bool _closed;

    internal SimilarityReviewState State {get{lock(_gate)return _state;}}
    internal bool IsBusy {get{lock(_gate)return _active is not null;}}

    internal void SetSource(SimilarityReviewSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(source.CatalogIdentity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(source.LibraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(source.AssetId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(source.Revision);
        lock(_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            InvalidateLocked(new(Source:source));
        }
    }

    // Only candidates from the currently displayed bounded result are
    // selectable. A candidate ID alone is insufficient; revision matters.
    internal bool SelectTarget(SimilarityReviewTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock(_gate)
        {
            if(_closed||_state.Source is null||target.AssetId==_state.Source.AssetId)return false;
            bool present=(_state.Near?.Results?.Candidates.Any(c=>c.AssetId==target.AssetId&&c.SourceRevision==target.Revision)??false)
                ||(_state.Geometry?.Results?.Candidates.Any(c=>c.AssetId==target.AssetId&&c.SourceRevision==target.Revision)??false)
                ||(_state.ExactPage?.Candidates.Any(c=>c.AssetId==target.AssetId&&c.SourceRevision==target.Revision)??false)
                ||(_state.Background?.Results?.Candidates.Any(c=>c.AssetId==target.AssetId&&c.SourceRevision==target.Revision)??false);
            if(!present)return false;
            InvalidateLocked(_state with{Target=target,ExactPair=null,Visual=null});
            return true;
        }
    }

    // Invoked on selection/scope change, explicit refresh, or a watcher/UI
    // invalidation signal. Does not itself subscribe to a global watcher.
    internal void Invalidate()
    {
        lock(_gate)if(!_closed)InvalidateLocked(new(Source:_state.Source));
    }

    internal void Close()
    {
        lock(_gate)
        {
            if(_closed)return;
            _closed=true;
            InvalidateLocked(new());
        }
    }

    private void InvalidateLocked(SimilarityReviewState next)
    {
        _epoch++;
        _state=next;
        // The active request owns disposal. Cancel while ownership is
        // protected by the same gate, as in LatestBrowseQueryQueue.
        _active?.Cancel();
    }

    internal Task<SimilarityRequestCompletion> SearchNearAsync(SimilarityQueryPolicy policy,CancellationToken token=default)
        =>RunAsync((s,ct)=>coordinator.FindNearCandidatesAsync(s.Source!.CatalogIdentity,s.Source.LibraryId,
            s.Source.AssetId,s.Source.Revision,policy,ct),
            (s,r)=>new(Source:s.Source,Near:r),false,true,token);

    internal Task<SimilarityRequestCompletion> SearchGeometryAsync(SimilarityGeometryQueryPolicy policy,CancellationToken token=default)
        =>RunAsync((s,ct)=>coordinator.FindGeometryCandidatesAsync(s.Source!.CatalogIdentity,s.Source.LibraryId,
            s.Source.AssetId,s.Source.Revision,policy,ct),
            (s,r)=>new(Source:s.Source,Geometry:r),false,true,token);

    internal Task<SimilarityRequestCompletion> SearchBackgroundAsync(SimilarityQueryPolicy policy,CancellationToken token=default)
        =>RunAsync((s,ct)=>coordinator.FindBackgroundCandidatesAsync(s.Source!.CatalogIdentity,s.Source.LibraryId,
            s.Source.AssetId,s.Source.Revision,policy,ct),
            (s,r)=>new(Source:s.Source,Background:r),false,true,token);

    internal Task<SimilarityRequestCompletion> SearchExactAsync(int limit=64,bool nextPage=false,CancellationToken token=default)
        =>RunAsync((s,ct)=>coordinator.FindExactSizeCandidatesAsync(s.Source!.CatalogIdentity,s.Source.LibraryId,
            s.Source.AssetId,s.Source.Revision,limit,nextPage?s.ExactPage!.NextAfterAssetId!.Value:0,ct),
            (s,r)=>new(Source:s.Source,ExactPage:r),false,!nextPage,token,
            canStart:s=>!nextPage||s.ExactPage?.NextAfterAssetId is not null);

    // The page belongs to the last explicit query, not the controls' current
    // edits. Each coordinator revalidates its prior observation and cursor.
    internal Task<SimilarityRequestCompletion> SearchNextAsync(CancellationToken token=default)
    {
        var current=State;
        if(current.Near?.Results?.NextAfter is not null)
            return RunAsync((s,ct)=>coordinator.FindNearCandidatesAsync(s.Source!.CatalogIdentity,s.Source.LibraryId,
                s.Source.AssetId,s.Source.Revision,s.Near!.Policy!.Value,s.Near,ct),
                (s,r)=>new(Source:s.Source,Near:r),false,true,token,
                canStart:s=>s.Near?.Results?.NextAfter is not null&&s.Near.Policy is not null);
        if(current.Geometry?.Results?.NextAfter is not null)
            return RunAsync((s,ct)=>coordinator.FindGeometryCandidatesAsync(s.Source!.CatalogIdentity,s.Source.LibraryId,
                s.Source.AssetId,s.Source.Revision,s.Geometry!.Policy!.Value,s.Geometry,ct),
                (s,r)=>new(Source:s.Source,Geometry:r),false,true,token,
                canStart:s=>s.Geometry?.Results?.NextAfter is not null&&s.Geometry.Policy is not null);
        if(current.Background?.Results?.NextAfter is not null)
            return RunAsync((s,ct)=>coordinator.FindBackgroundCandidatesAsync(s.Source!.CatalogIdentity,s.Source.LibraryId,
                s.Source.AssetId,s.Source.Revision,s.Background!.Policy!.Value,s.Background,ct),
                (s,r)=>new(Source:s.Source,Background:r),false,true,token,
                canStart:s=>s.Background?.Results?.NextAfter is not null&&s.Background.Policy is not null);
        return SearchExactAsync(nextPage:true,token:token);
    }

    internal Task<SimilarityRequestCompletion> VerifyExactAsync(CancellationToken token=default)
        =>RunAsync((s,ct)=>coordinator.VerifyExactPairAsync(s.Source!.CatalogIdentity,s.Source.LibraryId,
            s.Source.AssetId,s.Source.Revision,s.Target!.AssetId,s.Target.Revision,ct),
            (s,r)=>s with{ExactPair=r,Visual=null},true,false,token);

    internal Task<SimilarityRequestCompletion> CompareVisualAsync(bool geometry=false,bool includePreview=false,bool includeRegistration=false,CancellationToken token=default)
        =>RunAsync((s,ct)=>coordinator.CompareVisualPairAsync(s.Source!.CatalogIdentity,s.Source.LibraryId,
            s.Source.AssetId,s.Source.Revision,s.Target!.AssetId,s.Target.Revision,token: ct,includeGeometry:geometry,includePreview:includePreview,includeRegistration:includeRegistration),
            (s,r)=>s with{Visual=r,ExactPair=null},true,false,token);

    internal SimilarityPreviewPair? TakePreviews()
    {
        lock(_gate)
        {
            var visual=_state.Visual;
            if(visual?.Previews is not { } pair)return null;
            _state=_state with{Visual=visual with{Previews=null}};
            return pair;
        }
    }

    internal Task<SimilarityRequestCompletion> CheckObservationAsync(CancellationToken token=default)
        =>RunAsync((s,ct)=>s.Background?.Observation is { } background
                ?coordinator.CheckBackgroundObservationAsync(background,ct)
                :coordinator.CheckObservationAsync((s.Near?.Observation??s.Geometry?.Observation)!,ct),
            (s,r)=>r==SimilarityObservationStatus.MatchesCatalogEvidence?s with{ExactPair=null,Visual=null}:new(Source:s.Source),
            false,false,token,canStart:s=>s.Background?.Observation is not null||
                (s.Near?.Observation??s.Geometry?.Observation) is not null);

    private Task<SimilarityRequestCompletion> RunAsync<T>(Func<SimilarityReviewState,CancellationToken,Task<T>> work,
        Func<SimilarityReviewState,T,SimilarityReviewState> apply,bool needsTarget,bool clearSearch,CancellationToken token,
        Func<SimilarityReviewState,bool>? canStart=null)
        =>RunCoreAsync(work,apply,needsTarget,clearSearch,token: token,canStart: canStart);

    // Also exercised directly by deterministic request-lifecycle smoke.
    // Work and state reducer are internal only; never use for writes.
    internal async Task<SimilarityRequestCompletion> RunCoreAsync<T>(
        Func<SimilarityReviewState,CancellationToken,Task<T>> work,
        Func<SimilarityReviewState,T,SimilarityReviewState> apply,
        bool needsTarget,bool clearSearch,Func<SimilarityReviewState,bool>? canStart=null,
        CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        CancellationTokenSource request;
        SimilarityReviewState captured;
        long epoch;
        lock(_gate)
        {
            if(_closed)return SimilarityRequestCompletion.Closed;
            if(_active is not null)return SimilarityRequestCompletion.Busy;
            if(_state.Source is null||(needsTarget&&_state.Target is null)||
                (canStart is not null&&!canStart(_state)))return SimilarityRequestCompletion.NoSelection;
            captured=_state;
            if(clearSearch)_state=new(Source:captured.Source);
            else _state=_state with{ExactPair=null,Visual=null};
            request=CancellationTokenSource.CreateLinkedTokenSource(token);
            _active=request;
            epoch=++_epoch;
        }
        try
        {
            var result=await work(captured,request.Token).ConfigureAwait(false);
            lock(_gate)
            {
                if(_closed||epoch!=_epoch||request.IsCancellationRequested)
                    return SimilarityRequestCompletion.Superseded;
                _state=apply(captured,result);
                return SimilarityRequestCompletion.Applied;
            }
        }
        catch(OperationCanceledException) when(request.IsCancellationRequested)
        {
            return SimilarityRequestCompletion.Superseded;
        }
        finally
        {
            lock(_gate)
            {
                if(ReferenceEquals(_active,request))_active=null;
                request.Dispose();
            }
        }
    }
}
