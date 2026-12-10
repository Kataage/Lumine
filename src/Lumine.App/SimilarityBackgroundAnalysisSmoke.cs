namespace Lumine.App;

internal static class SimilarityBackgroundAnalysisSmoke
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var slot=new BackgroundLibraryWorkSlot();
        int foreground=1,calls=0;
        long generation=1;
        var plan=new SimilarityBackgroundPlan(new("catalog",1,1,1),1);
        var counts=new SimilarityBatchProgress(1,1,1,0,0,0,0,0);
        var start=new SimilarityBatchCursor("catalog",1,"root",1);
        var active=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingObserved=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using(var worker=new SimilarityBackgroundAnalysis(
            ()=>{waitingObserved.TrySetResult();return Volatile.Read(ref foreground)==0;},
            ()=>Interlocked.Read(ref generation),async (p,previous,ct)=>
        {
            Require(p==plan&&slot.TryEnter() is null,"admitted slice owns the background slot");
            int n=Interlocked.Increment(ref calls);
            if(n==1)
            {
                Require(previous is null,"fresh cursor");
                Volatile.Write(ref foreground,1);
                return new(SimilarityBatchStatus.Completed,counts,start,true);
            }
            Require(previous==start,"resume uses committed cursor");
            active.TrySetResult();
            try{await Task.Delay(Timeout.InfiniteTimeSpan,ct).ConfigureAwait(false);}
            catch(OperationCanceledException) when(ct.IsCancellationRequested)
            {
                return new(SimilarityBatchStatus.Cancelled,new(0,0,0,0,0,0,0,0),previous,true);
            }
            throw new InvalidOperationException("Native-like slice was not cancelled.");
        },slot))
        {
            Require(worker.Snapshot().Status==SimilarityBackgroundStatus.Idle&&Volatile.Read(ref calls)==0,
                "no work before explicit start");
            IDisposable? held=slot.TryEnter();
            Require(held is not null,"generation test lease");
            try
            {
                Require(worker.TryStart(plan)&&!worker.TryStart(plan),"one explicit worker");
                await waitingObserved.Task.WaitAsync(TimeSpan.FromSeconds(3),token).ConfigureAwait(false);
                Volatile.Write(ref foreground,0);
                await Task.Delay(225,token).ConfigureAwait(false);
                Require(Volatile.Read(ref calls)==0&&worker.Snapshot().Status==SimilarityBackgroundStatus.Waiting,
                    "cannot overlap generation analysis");
            }
            finally{held?.Dispose();}

            await UntilAsync(()=>worker.Snapshot() is {Status:SimilarityBackgroundStatus.Waiting,Stored:1},token)
                .ConfigureAwait(false);
            Require(Volatile.Read(ref calls)==1,"foreground throttle preserves first commit");
            Require(worker.TryPause(),"manual pause while waiting");
            await UntilAsync(()=>worker.Snapshot().Status==SimilarityBackgroundStatus.Paused,token).ConfigureAwait(false);
            Volatile.Write(ref foreground,0);
            await Task.Delay(125,token).ConfigureAwait(false);
            Require(Volatile.Read(ref calls)==1,"quiet input does not undo explicit pause");
            Require(worker.TryResume(),"explicit resume");
            await active.Task.WaitAsync(TimeSpan.FromSeconds(3),token).ConfigureAwait(false);
            Require(worker.TryPause(),"cancel an active slice");
            await UntilAsync(()=>worker.Snapshot() is {Status:SimilarityBackgroundStatus.Paused,Stored:1},token)
                .ConfigureAwait(false);
            Interlocked.Increment(ref generation);
            Require(!worker.TryResume()&&worker.Snapshot().Status==SimilarityBackgroundStatus.Changed,
                "paused cursor cannot leave its catalog version");
        }
        using(var released=slot.TryEnter())Require(released is not null,"dispose releases shared slot");

        var stopped=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCallback=new ManualResetEventSlim();
        await using(var retire=new SimilarityBackgroundAnalysis(()=>true,()=>2,async (_,_,ct)=>
        {
            var exit=Task.Delay(Timeout.InfiniteTimeSpan,ct);
            using var callback=ct.Register(()=>
            {
                callbackEntered.TrySetResult();
                Require(releaseCallback.Wait(TimeSpan.FromSeconds(4)),"test failed to release cancellation callback");
            });
            stopped.TrySetResult();
            await exit.ConfigureAwait(false);
            throw new InvalidOperationException("Retired worker was not cancelled.");
        },slot))
        {
            Require(retire.TryStart(plan with{Version=2}),"retirement fixture started");
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3),token).ConfigureAwait(false);
            var disposal=retire.DisposeAsync().AsTask();
            try
            {
                await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(3),token).ConfigureAwait(false);
                Require(!disposal.IsCompleted&&!retire.TryResume(),"retirement waits for the old cancellation callback");
            }
            finally{releaseCallback.Set();}
            await disposal.WaitAsync(TimeSpan.FromSeconds(3),token).ConfigureAwait(false);
            using var acquired=slot.TryEnter();
            Require(acquired is not null&&!retire.TryStart(plan with{Version=2}),
                "retirement joins active slice and refuses later starts");
        }
    }

    private static async Task UntilAsync(Func<bool> predicate,CancellationToken token)
    {
        for(int i=0;i<120;i++)
        {
            if(predicate())return;
            await Task.Delay(25,token).ConfigureAwait(false);
        }
        throw new InvalidOperationException("Timed out waiting for similarity worker state.");
    }

    private static void Require(bool ok,string message)
    {
        if(!ok)throw new InvalidOperationException("Background similarity: "+message);
    }
}
