namespace Lumine.App;

internal static class SimilarityContinuousAnalysisSmoke
{
    internal static async Task RunAsync(CancellationToken token)
    {
        int calls=0;
        long version=7;
        var start=new SimilarityBatchCursor("catalog",1,"root",10);
        var first=start with{AfterAssetId=11};
        var saved=new SimilarityBatchProgress(1,1,1,0,0,0,0,0);
        var empty=new SimilarityBatchProgress(0,0,0,0,0,0,0,0);
        using var pause=CancellationTokenSource.CreateLinkedTokenSource(token);
        var paused=await SimilarityContinuousAnalysis.RunAsync(start,()=>version,7,(cursor,ct)=>
        {
            Require(++calls==1&&cursor==start&&!ct.IsCancellationRequested,"bounded initial slice");
            return Task.FromResult(new SimilarityBatchResult(SimilarityBatchStatus.Completed,saved,first,true));
        },_=>pause.Cancel(),pause.Token).ConfigureAwait(false);
        Require(paused is {Status:SimilarityBatchStatus.Cancelled,HasMore:true}&&paused.Cursor==first&&
            paused.Progress==saved&&calls==1,"pause preserves committed receipt and never starts next slice");

        calls=0;
        var finished=await SimilarityContinuousAnalysis.RunAsync(paused.Cursor,()=>version,7,(cursor,ct)=>
        {
            ct.ThrowIfCancellationRequested();
            long last=++calls==1?11:12;
            Require(cursor?.AfterAssetId==last,"continue from retained cursor in order");
            return Task.FromResult(new SimilarityBatchResult(SimilarityBatchStatus.Completed,saved,
                first with{AfterAssetId=last+1},calls==1));
        },token:token).ConfigureAwait(false);
        Require(finished is {Status:SimilarityBatchStatus.Completed,HasMore:false}&&
            finished.Progress is {Stored:2,Attempted:2,Planned:2}&&calls==2,"cumulative counts and natural stop");

        calls=0;
        var stale=await SimilarityContinuousAnalysis.RunAsync(start,()=>version,7,(cursor,_)=>
        {
            Require(++calls==1&&cursor==start,"catalog change stops further slices");
            version++;
            return Task.FromResult(new SimilarityBatchResult(SimilarityBatchStatus.Completed,saved,first,true));
        },token:token).ConfigureAwait(false);
        Require(stale is {Status:SimilarityBatchStatus.CatalogChanged,Cursor:null,HasMore:false}&&
            stale.Progress==saved&&calls==1,"catalog revision invalidates continuation, not completed work");
        var preStale=await SimilarityContinuousAnalysis.RunAsync(start,()=>version,7,(_,_) =>
            throw new InvalidOperationException("stale run acquired analysis"),token:token).ConfigureAwait(false);
        Require(preStale.Status==SimilarityBatchStatus.CatalogChanged,"check generation before any analysis");

        foreach(var stop in new[]{SimilarityBatchStatus.Busy,SimilarityBatchStatus.Faulted,SimilarityBatchStatus.Completed})
        {
            calls=0;
            var result=await SimilarityContinuousAnalysis.RunAsync(start,()=>version,version,(cursor,_)=>
            {
                Require(++calls==1&&cursor==start,"must not spin or retry");
                return Task.FromResult(new SimilarityBatchResult(stop,empty,cursor,true));
            },token:token).ConfigureAwait(false);
            Require(result.Cursor==start&&result.Status==(stop==SimilarityBatchStatus.Busy?stop:SimilarityBatchStatus.Faulted),
                "busy, error and non-advancing page stop without losing cursor");
        }
    }

    private static void Require(bool condition,string message)
    {
        if(!condition)throw new InvalidOperationException("Continuous similarity analysis: "+message);
    }
}
