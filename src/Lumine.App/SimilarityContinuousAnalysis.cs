namespace Lumine.App;

// Explicit opt-in only. A continuous run releases the shared analysis lease
// after each image and leaves a cancellable interval for other work. It never
// retries a busy/faulted slice or wraps around its historical cursor.
internal static class SimilarityContinuousAnalysis
{
    internal static readonly TimeSpan SliceInterval=TimeSpan.FromMilliseconds(50);
    internal static async Task<SimilarityBatchResult> RunAsync(
        SimilarityBatchCursor? cursor, Func<long> readCatalogVersion, long expectedVersion,
        Func<SimilarityBatchCursor?,CancellationToken,Task<SimilarityBatchResult>> analyzeOne,
        Action<SimilarityBatchProgress>? progress=null,CancellationToken token=default)
    {
        var total=new SimilarityBatchProgress(0,0,0,0,0,0,0,0);
        var current=cursor;
        while(true)
        {
            if(readCatalogVersion()!=expectedVersion)
                return new(SimilarityBatchStatus.CatalogChanged,total,null,false);
            if(token.IsCancellationRequested)
                return new(SimilarityBatchStatus.Cancelled,total,current,true);
            var slice=await analyzeOne(current,token).ConfigureAwait(false);
            var p=slice.Progress;
            total=new(total.Planned+p.Planned,total.Attempted+p.Attempted,total.Stored+p.Stored,
                total.Unsupported+p.Unsupported,total.BudgetExceeded+p.BudgetExceeded,
                total.Unavailable+p.Unavailable,total.Conflict+p.Conflict,total.Failed+p.Failed);
            progress?.Invoke(total);
            if(readCatalogVersion()!=expectedVersion||slice.Status==SimilarityBatchStatus.CatalogChanged)
                return new(SimilarityBatchStatus.CatalogChanged,total,null,false);
            if(slice.Status!=SimilarityBatchStatus.Completed||!slice.HasMore)
                return slice with{Progress=total};
            if(p.Attempted==0||slice.Cursor is null||slice.Cursor.AfterAssetId<=(current?.AfterAssetId??0))
                return new(SimilarityBatchStatus.Faulted,total,current,true);
            current=slice.Cursor;
            try{await Task.Delay(SliceInterval,token).ConfigureAwait(false);}
            catch(OperationCanceledException) when(token.IsCancellationRequested)
            {
                return readCatalogVersion()==expectedVersion
                    ?new(SimilarityBatchStatus.Cancelled,total,current,true)
                    :new(SimilarityBatchStatus.CatalogChanged,total,null,false);
            }
        }
    }
}
