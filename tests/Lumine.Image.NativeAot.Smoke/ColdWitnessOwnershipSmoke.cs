using System.Diagnostics;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Image;
using NetVips;

internal static class ColdWitnessOwnershipSmoke
{
    private static void Require(bool ok,string message)
    {
        if(!ok)throw new InvalidOperationException(message);
    }
    internal static async Task RunAsync(string parent)
    {
        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        // The bounded overlap is disabled on <=2 logical CPUs; other smoke
        // cases exercise normal source ownership independently.
        if (!OperatingSystem.IsWindows() || Environment.ProcessorCount <=2)
        {
            Console.WriteLine("[cold-witness-ownership] overlap unavailable on this runtime.");
            return;
        }
        var root=Path.Combine(parent,"cold-witness-ownership");
        Directory.CreateDirectory(root);
        var path=Path.Combine(root,"fixture.png");
        var pixels=new byte[2400*2800*3];
        new Random(6004).NextBytes(pixels);
        using(var raw=Image.NewFromMemory<byte>(pixels,2400,2800,3,Enums.BandFormat.Uchar))
        using(var rgb=raw.Copy(interpretation:Enums.Interpretation.Srgb))
            rgb.Pngsave(path,compression:0,keep:Enums.ForeignKeep.None);
        var info=new FileInfo(path);
        var source=new ThumbnailSource(1,1,path,info.Length,info.LastWriteTimeUtc.Ticks);
        Require(info.Length is >19_000_000 and <22_000_000,"Wrong fixture size.");
        string hash;
        using(var guard=File.OpenRead(path))
        {
            if (FileSourceIdentityProbe.Read(guard).Kind!=FileSourceIdentityKind.WindowsFileId)
            {
                Console.WriteLine("[cold-witness-ownership] weak Windows file identity unavailable.");
                return;
            }
            guard.Position=0;
            hash="sha256:"+Convert.ToHexStringLower(await SHA256.HashDataAsync(guard).ConfigureAwait(false));
        }
        string raster;
        using(var thumb=Image.Thumbnail(path,256,height:256,size:Enums.Size.Down,noRotate:false,linear:false,outputProfile:"srgb",failOn:Enums.FailOn.Error))
            raster=Convert.ToHexStringLower(SHA256.HashData(thumb.WebpsaveBuffer(q:80,smartSubsample:true,keep:Enums.ForeignKeep.None)));
        int duplicates=0;
        for(var trial=0;trial<24;trial++)
        {
            await using var pipeline=Create(root,trial,2);
            var first=pipeline.RequestAsync(source,ThumbnailProfiles.GridSmall,ThumbnailPriority.Background);
            var second=pipeline.RequestAsync(source,ThumbnailProfiles.GridSmall,ThumbnailPriority.Foreground);
            var values=await Task.WhenAll(first,second).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            foreach(var value in values)Verify(value);
            var d=pipeline.Diagnostics;
            Require(d.ColdWitnessOverlaps>0 && d.SourceOpens is >=1 and <=2,"Unexpected lane/decode count.");
            if(d.SourceOpens>1)duplicates++;
            Require(d.SourceOpens==1 && d.Generated==1 && values.Count(x=>x.CacheHit)==1,"Duplicate same-source native decode.");
            Console.WriteLine($"[cold-witness-duplicate] trial={trial} source_opens={d.SourceOpens} overlaps={d.ColdWitnessOverlaps}");
        }
        var cancelled=0;
        for(var trial=0;trial<12;trial++)
        {
            await using var pipeline=Create(root,100+trial,1);
            using var stop=new CancellationTokenSource();
            var pending=pipeline.RequestAsync(source,ThumbnailProfiles.GridSmall,ThumbnailPriority.Foreground,stop.Token);
            if(await ObserveNativeAsync(pipeline,pending).ConfigureAwait(false))
            {
                stop.Cancel();
                try{_ = await pending.ConfigureAwait(false);}
                catch(OperationCanceledException) when(stop.IsCancellationRequested){cancelled++;}
            }
            else Verify(await pending.ConfigureAwait(false));
            await DrainAsync(pipeline).ConfigureAwait(false);
            // A new request must obtain a valid exact thumbnail even if the
            // prior request was retired while its hash/native tasks overlapped.
            Verify(await pipeline.RequestAsync(source,ThumbnailProfiles.GridSmall).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false));
        }
        Require(cancelled>=4,"Did not exercise enough actual in-flight cancellations.");
        var disposed=0;
        for(var trial=0;trial<6;trial++)
        {
            await using var pipeline=Create(root,200+trial,1);
            var pending=pipeline.RequestAsync(source,ThumbnailProfiles.GridSmall);
            if(await ObserveNativeAsync(pipeline,pending).ConfigureAwait(false))
            {
                await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                try{Verify(await pending.ConfigureAwait(false));}
                catch(ObjectDisposedException){disposed++;}
            }
            else Verify(await pending.ConfigureAwait(false));
            await pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            using var guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None);
            Require("sha256:"+Convert.ToHexStringLower(await SHA256.HashDataAsync(guard).ConfigureAwait(false))==hash,"Guard leaked or input changed.");
        }
        Require(disposed>=2,"Did not exercise enough actual active shutdowns.");
        Console.WriteLine($"[cold-witness-ownership] PASS duplicates={duplicates}/24 cancelled={cancelled}/12 disposed={disposed}/6 exact witness and source bytes unchanged");

        void Verify(ThumbnailResult value)
        {
            Require(value.SourceMetadata?.VerifiedContentIdentity==hash && value.EncodedBytes is not null
                && Convert.ToHexStringLower(SHA256.HashData(value.EncodedBytes))==raster
                && value.CacheKey==ThumbnailCache.GetCacheKey(source.WithMetadata(value.SourceMetadata!),ThumbnailProfiles.GridSmall),
                "Wrong raster or unwitnessed cache key.");
        }
    }
    private static ThumbnailPipeline Create(string root,int trial,int workers)=>
        new(new ThumbnailCache(Path.Combine(root,$"cache-{trial}")),new ThumbnailPipelineOptions
            {WorkerCount=workers,QueueCapacity=32,StorageMode=ThumbnailStorageMode.MemoryOnly});
    private static async Task<bool> ObserveNativeAsync(ThumbnailPipeline pipeline,Task pending)
    {
        var start=Stopwatch.GetTimestamp();
        while(!pending.IsCompleted && Stopwatch.GetElapsedTime(start)<TimeSpan.FromSeconds(3))
        {
            if(pipeline.SnapshotActiveWork().Any(w=>w.Phase is ThumbnailWorkPhase.NativeSetup or ThumbnailWorkPhase.NativeEvaluation))
                return true;
            await Task.Delay(1).ConfigureAwait(false);
        }
        return false;
    }
    private static async Task DrainAsync(ThumbnailPipeline pipeline)
    {
        var start=Stopwatch.GetTimestamp();
        while(pipeline.QueueSnapshot.ActiveWorkers!=0 && Stopwatch.GetElapsedTime(start)<TimeSpan.FromSeconds(5))
            await Task.Delay(1).ConfigureAwait(false);
        Require(pipeline.QueueSnapshot.ActiveWorkers==0,"Worker did not retire.");
    }
}
