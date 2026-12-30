using System.Diagnostics;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Image;
using NetVips;

internal static class ColdWitnessOverlapProbe
{
    private static readonly int[] Workers = [1, 2, 4];
    private const int Count = 16;
    private static void Require(bool condition,string message)
    {
        if (!condition)throw new InvalidOperationException(message);
    }

    internal static async Task RunAsync(string root,int patch)
    {
        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        Require(global::NetVips.NetVips.Version(0,false)==8 && global::NetVips.NetVips.Version(1,false)==18 && global::NetVips.NetVips.Version(2,false)==patch,"Unexpected native runtime version.");
        Console.WriteLine($"[native-version] 8.18.{patch}");
        Directory.CreateDirectory(root);
        Require(!Directory.EnumerateFileSystemEntries(root).Any(),"Fixture root must be empty.");
        var sources=new ThumbnailSource[Count];
        var content=new string[Count];
        var encoded=new string[Count];
        for(var i=0;i<Count;i++)
        {
            var path=Path.Combine(root,$"input-{i}.png");
            var pixels=new byte[2400*2800*3];new Random(610+i).NextBytes(pixels);
            using(var raw=Image.NewFromMemory<byte>(pixels,2400,2800,3,Enums.BandFormat.Uchar))
            using(var rgb=raw.Copy(interpretation:Enums.Interpretation.Srgb))
                rgb.Pngsave(path,compression:0,keep:Enums.ForeignKeep.None);
            var file=new FileInfo(path);
            Require(file.Length is >19_000_000 and <22_000_000,"Wrong input size.");
            sources[i]=new ThumbnailSource(i+1,1,path,file.Length,file.LastWriteTimeUtc.Ticks);
            using(var guard=File.OpenRead(path))
            {
                Require(FileSourceIdentityProbe.Read(guard).Kind==FileSourceIdentityKind.WindowsFileId,"Expected weak identity.");
                guard.Position=0;
                content[i]="sha256:"+Convert.ToHexStringLower(await SHA256.HashDataAsync(guard).ConfigureAwait(false));
            }
            using var thumb=Image.Thumbnail(path,256,height:256,size:Enums.Size.Down,noRotate:false,linear:false,outputProfile:"srgb",failOn:Enums.FailOn.Error);
            encoded[i]=Convert.ToHexStringLower(SHA256.HashData(thumb.WebpsaveBuffer(q:80,smartSubsample:true,keep:Enums.ForeignKeep.None)));
        }
        var totalBytes=sources.Sum(s=>s.FileSize);
        for(var pass=0;pass<3;pass++)
        {
            var order=Enumerable.Range(0,Workers.Length).Select(i=>Workers[(i+pass)%Workers.Length]);
            foreach(var workers in order)
            {
                await using var pipeline=new ThumbnailPipeline(new ThumbnailCache(Path.Combine(root,$"cache-{workers}-{pass}")),
                    new ThumbnailPipelineOptions{WorkerCount=workers,QueueCapacity=256,StorageMode=ThumbnailStorageMode.MemoryOnly});
                var latencies=new double[Count];
                var allocated=GC.GetTotalAllocatedBytes(true);
                var started=Stopwatch.GetTimestamp();
                var results=await Task.WhenAll(sources.Select(async (s,i)=>
                {
                    var requestStarted=Stopwatch.GetTimestamp();
                    var result=await pipeline.RequestAsync(s,ThumbnailProfiles.GridSmall).ConfigureAwait(false);
                    latencies[i]=Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds;
                    return result;
                })).ConfigureAwait(false);
                var elapsed=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var diagnostic=pipeline.Diagnostics;
                var overlaps=diagnostic.ColdWitnessOverlaps;
                var bytes=GC.GetTotalAllocatedBytes(true)-allocated;
                Require(diagnostic.SourceOpens==Count && diagnostic.MetadataBytesHashed==totalBytes && diagnostic.Generated==Count,"Cold work accounting differs.");
                if(workers<=2 && Environment.ProcessorCount>workers)
                    Require(overlaps>0 && overlaps<=Count,"Bounded hash lane did not activate.");
                else Require(overlaps==0,"Unexpected parallel hash lane.");
                for(var i=0;i<Count;i++)
                    Verify(results[i],i,hit:false);
                Array.Sort(latencies);
                Console.WriteLine(FormattableString.Invariant($"[cold-overlap-product] workers={workers} pass={pass+1} cpu={Environment.ProcessorCount} elapsed_ms={elapsed:F3} p95_ms={latencies[(int)Math.Ceiling(Count*.95)-1]:F3} allocated={bytes} overlaps={overlaps} source_opens={diagnostic.SourceOpens} hashed_bytes={diagnostic.MetadataBytesHashed}"));
                var warm=await Task.WhenAll(sources.Select(s=>pipeline.RequestAsync(s,ThumbnailProfiles.GridSmall))).ConfigureAwait(false);
                for(var i=0;i<Count;i++) Verify(warm[i],i,hit:true);
                Require(pipeline.Diagnostics.SourceOpens==Count && pipeline.Diagnostics.MetadataBytesHashed==totalBytes,"Warm request reopened source.");
            }
        }
        for(var i=0;i<Count;i++)
        {
            // Exclusive read after the pipelines retire proves no guard leaked.
            using var guard=new FileStream(sources[i].SourcePath,FileMode.Open,FileAccess.Read,FileShare.None);
            Require("sha256:"+Convert.ToHexStringLower(await SHA256.HashDataAsync(guard).ConfigureAwait(false))==content[i],"Original changed.");
        }
        Console.WriteLine("[cold-overlap-raster] "+string.Join(",",encoded));

        void Verify(ThumbnailResult result,int index,bool hit)
        {
            Require(result.CacheHit==hit && result.Width==219 && result.Height==256 && result.SourceMetadata?.VerifiedContentIdentity==content[index]
                && result.EncodedBytes is not null && Convert.ToHexStringLower(SHA256.HashData(result.EncodedBytes))==encoded[index],
                "Result content, geometry, witness, or cache hit differed.");
            Require(result.CacheKey==ThumbnailCache.GetCacheKey(sources[index].WithMetadata(result.SourceMetadata!),ThumbnailProfiles.GridSmall),"Unwitnessed cache key.");
        }
    }
}
