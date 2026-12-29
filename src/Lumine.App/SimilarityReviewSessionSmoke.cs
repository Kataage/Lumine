using Lumine.Library;

namespace Lumine.App;

internal static class SimilarityReviewSessionSmoke
{
    private static void Require(bool ok,string detail)
    {
        if(!ok)throw new InvalidOperationException("#843 review session: "+detail);
    }

    internal static async Task RunAsync(SimilarityAnalysisCoordinator service,
        SimilarityReviewSource source,SimilarityReviewTarget expected,CancellationToken token)
    {
        var session=new SimilarityReviewSession(service);
        session.SetSource(source);
        Require(await session.CompareVisualAsync(token:token)==SimilarityRequestCompletion.NoSelection,
            "no comparison without candidate");
        Require(await session.SearchNearAsync(new(0,0,0,64),token)==SimilarityRequestCompletion.Applied&&
            session.State.Near?.Results?.MatchCount==2,"actual near query through session");
        Require(!session.SelectTarget(expected with{Revision=expected.Revision+1}),"wrong candidate revision");
        Require(session.SelectTarget(expected),"current displayed candidate");
        Require(await session.CompareVisualAsync(token:token)==SimilarityRequestCompletion.Applied&&
            session.State.Visual is {Status:SimilarityVisualPairStatus.Compared,Review:not null},"actual pair review");
        session.Invalidate();
        Require(session.State.Target is null&&session.State.Visual is null&&session.State.Near is null,
            "invalidation clears review and results");
        Require(await session.SearchExactAsync(token:token)==SimilarityRequestCompletion.Applied&&
            session.State.ExactPage?.TotalCandidates==2,"actual exact size query through session");
        Require(session.SelectTarget(expected)&&await session.VerifyExactAsync(token)==SimilarityRequestCompletion.Applied&&
            session.State.ExactPair?.Status==SimilarityExactPairStatus.Identical,"actual exact verification");
        Require(await session.SearchExactAsync(nextPage:true,token:token)==SimilarityRequestCompletion.NoSelection,
            "no continuation beyond final page");

        // Deliberately ignore cancellation inside a slow read to prove
        // stale completions cannot apply even with noncooperative work.
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken seen=default;
        var slow=session.RunCoreAsync(async (state,ct)=>
        {
            seen=ct;entered.TrySetResult();await release.Task.ConfigureAwait(false);return 1;
        },(state,value)=>throw new InvalidOperationException("superseded reducer ran"),false,true,token: token);
        await entered.Task.ConfigureAwait(false);
        session.SetSource(source with{Revision=source.Revision+1});
        Require(seen.IsCancellationRequested&&session.State.Source?.Revision==source.Revision+1&&
            session.State.ExactPage is null&&session.IsBusy,"scope change cancels and clears");
        Require(await session.SearchNearAsync(new(0,0,0,64),token)==SimilarityRequestCompletion.Busy,
            "no queued replacement while old read drains");
        release.TrySetResult();
        Require(await slow.ConfigureAwait(false)==SimilarityRequestCompletion.Superseded&&!session.IsBusy,
            "noncooperative late read discarded");
        session.SetSource(source);
        Require(await session.SearchGeometryAsync(new(0,0,64),token)==SimilarityRequestCompletion.Applied&&
            session.State.Geometry?.Results?.MatchCount==2,"reuse after cancellation");
        Require(await session.CheckObservationAsync(token)==SimilarityRequestCompletion.Applied&&
            session.State.Geometry?.Observation is not null,"explicit current evidence check");

        var closingEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closingRelease=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken closingToken=default;
        var closing=session.RunCoreAsync(async (state,ct)=>
        {
            closingToken=ct;closingEntered.TrySetResult();await closingRelease.Task.ConfigureAwait(false);return 1;
        },(state,value)=>throw new InvalidOperationException("closed reducer ran"),false,false,token: token);
        await closingEntered.Task.ConfigureAwait(false);
        session.Close();
        Require(closingToken.IsCancellationRequested&&session.State.Source is null&&session.State.Geometry is null,
            "close clears and cancels");
        closingRelease.TrySetResult();
        Require(await closing.ConfigureAwait(false)==SimilarityRequestCompletion.Superseded&&
            await session.SearchNearAsync(new(0,0,0,64),token)==SimilarityRequestCompletion.Closed,
            "late completion cannot reopen closed session");
    }
}
