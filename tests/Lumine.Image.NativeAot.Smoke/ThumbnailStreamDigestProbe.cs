using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Image;
using NetVips;

internal static class ThumbnailStreamDigestProbe
{
    private const int Count=16;
    private static readonly int[] Modes=[0,1,2,3];
    internal static async Task RunAsync(string root)
    {
        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        Directory.CreateDirectory(root);
        var paths=new string[Count];var sourceHashes=new string[Count];var rasterHashes=new string[Count];
        for(var i=0;i<Count;i++)
        {
            var pixels=new byte[2400*2800*3];new Random(1901+i).NextBytes(pixels);
            using var raw=NetVips.Image.NewFromMemory<byte>(pixels,2400,2800,3,Enums.BandFormat.Uchar);
            using var rgb=raw.Copy(interpretation:Enums.Interpretation.Srgb);
            paths[i]=Path.Combine(root,$"input-{i}.png");
            rgb.Pngsave(paths[i],compression:0,keep:Enums.ForeignKeep.None);
            var length=new FileInfo(paths[i]).Length;
            if(length is <19_000_000 or >22_000_000)throw new InvalidOperationException("Incorrect source size.");
            await using var file=File.OpenRead(paths[i]);
            sourceHashes[i]=Convert.ToHexString(await SHA256.HashDataAsync(file).ConfigureAwait(false));
            using var thumbnail=Image.Thumbnail(paths[i],256,height:256,size:Enums.Size.Down,noRotate:false,linear:false,outputProfile:"srgb",failOn:Enums.FailOn.Error);
            rasterHashes[i]=Convert.ToHexString(SHA256.HashData(thumbnail.WebpsaveBuffer(q:80,smartSubsample:true,keep:Enums.ForeignKeep.None)));
        }
        for(var pass=0;pass<8;pass++)
        {
            var order=Enumerable.Range(0,Modes.Length).Select(i=>Modes[(i+pass)%Modes.Length]);
            if((pass&1)!=0) order=order.Reverse();
            foreach(var mode in order)
            {
                long inputRead=0,gapRead=0,seeks=0;var sourceEvidence=0;
                var start=Stopwatch.GetTimestamp();var allocation=GC.GetTotalAllocatedBytes(true);
                for(var i=0;i<Count;i++)
                {
                    using var guard=new FileStream(paths[i],FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.SequentialScan);
                    byte[] webp;string? digest=null;
                    if(mode==0)
                    {
                        using var thumbnail=Image.Thumbnail(paths[i],256,height:256,size:Enums.Size.Down,noRotate:false,linear:false,outputProfile:"srgb",failOn:Enums.FailOn.Error);
                        webp=thumbnail.WebpsaveBuffer(q:80,smartSubsample:true,keep:Enums.ForeignKeep.None);
                    }
                    else if(mode==1)
                    {
                        using var tracker=new HashTracker(guard);
                        digest=tracker.Complete();gapRead+=tracker.GapRead;
                        using var thumbnail=Image.Thumbnail(paths[i],256,height:256,size:Enums.Size.Down,noRotate:false,linear:false,outputProfile:"srgb",failOn:Enums.FailOn.Error);
                        webp=thumbnail.WebpsaveBuffer(q:80,smartSubsample:true,keep:Enums.ForeignKeep.None);
                    }
                    else if(mode==2)
                    {
                        using var tracker=new HashTracker(guard);
                        using(var source=new SourceCustom())
                        {
                            source.OnRead+=(buffer,length)=>tracker.Read(buffer.AsSpan(0,length));
                            source.OnSeek+=tracker.Seek;
                            using var thumbnail=Image.ThumbnailSource(source,256,height:256,size:Enums.Size.Down,noRotate:false,linear:false,outputProfile:"srgb",failOn:Enums.FailOn.Error);
                            webp=thumbnail.WebpsaveBuffer(q:80,smartSubsample:true,keep:Enums.ForeignKeep.None);
                        }
                        digest=tracker.Complete();inputRead+=tracker.DecoderRead;gapRead+=tracker.GapRead;seeks+=tracker.Seeks;
                    }
                    else
                    {
                        var data=GC.AllocateUninitializedArray<byte>(checked((int)guard.Length));
                        guard.ReadExactly(data);
                        digest=Convert.ToHexString(SHA256.HashData(data));inputRead+=data.Length;
                        using var thumbnail=Image.ThumbnailBuffer(data,256,height:256,size:Enums.Size.Down,noRotate:false,linear:false,outputProfile:"srgb",failOn:Enums.FailOn.Error);
                        webp=thumbnail.WebpsaveBuffer(q:80,smartSubsample:true,keep:Enums.ForeignKeep.None);
                    }
                    if(digest is not null)
                    {
                        if(digest!=sourceHashes[i])throw new InvalidOperationException($"Source digest differs mode={mode} fixture={i}.");
                        sourceEvidence++;
                    }
                    if(Convert.ToHexString(SHA256.HashData(webp))!=rasterHashes[i])
                        throw new InvalidOperationException($"Encoded WebP differs mode={mode} fixture={i}.");
                }
                Console.WriteLine(FormattableString.Invariant($"[stream-digest-cost] pass={pass+1} mode={mode} count={Count} elapsed_ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3} allocated={GC.GetTotalAllocatedBytes(true)-allocation} decoder_bytes={inputRead} gap_bytes={gapRead} seeks={seeks} exact_source={sourceEvidence}"));
            }
        }
        RunOverlap(paths,sourceHashes,rasterHashes);
        for(var i=0;i<Count;i++)
        {
            await using var file=File.OpenRead(paths[i]);
            if(Convert.ToHexString(await SHA256.HashDataAsync(file).ConfigureAwait(false))!=sourceHashes[i])
                throw new InvalidOperationException("Source file changed.");
        }
    }
    // Diagnostic only: one bounded opportunistic hash lane, no increase in
    // the number of concurrently decoded images. The guard survives both tasks.
    private static void RunOverlap(string[] paths,string[] sourceHashes,string[] rasterHashes)
    {
        using var hashSlot=new SemaphoreSlim(1,1);
        foreach(var degree in new[]{1,2,4})
        {
            for(var pass=0;pass<6;pass++)
            {
                var order=Enumerable.Range(0,3).Select(i=>(i+pass)%3);
                if((pass&1)!=0)order=order.Reverse();
                foreach(var mode in order)
                {
                    var latencies=new double[Count];int overlaps=0;
                    var started=Stopwatch.GetTimestamp();var allocated=GC.GetTotalAllocatedBytes(true);
                    Parallel.For(0,Count,new ParallelOptions{MaxDegreeOfParallelism=degree},i=>
                    {
                        var itemStarted=Stopwatch.GetTimestamp();
                        using var guard=new FileStream(paths[i],FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.SequentialScan);
                        string? digest=null;Task<string>? hashing=null;
                        string Hash()
                        {
                            using var tracker=new HashTracker(guard);
                            return tracker.Complete();
                        }
                        if(mode==2 && hashSlot.Wait(0))
                        {
                            Interlocked.Increment(ref overlaps);
                            try
                            {
                                hashing=Task.Run(()=>
                                {
                                    try{return Hash();}
                                    finally{hashSlot.Release();}
                                });
                            }
                            catch{hashSlot.Release();throw;}
                        }
                        else if(mode!=0)digest=Hash();
                        byte[] webp;
                        try
                        {
                            using var thumbnail=Image.Thumbnail(paths[i],256,height:256,size:Enums.Size.Down,noRotate:false,linear:false,outputProfile:"srgb",failOn:Enums.FailOn.Error);
                            webp=thumbnail.WebpsaveBuffer(q:80,smartSubsample:true,keep:Enums.ForeignKeep.None);
                        }
                        finally
                        {
                            if(hashing is not null)digest=hashing.GetAwaiter().GetResult();
                        }
                        if(mode!=0 && digest!=sourceHashes[i])throw new InvalidOperationException("Overlap source digest differs.");
                        if(Convert.ToHexString(SHA256.HashData(webp))!=rasterHashes[i])throw new InvalidOperationException("Overlap encoded raster differs.");
                        latencies[i]=Stopwatch.GetElapsedTime(itemStarted).TotalMilliseconds;
                    });
                    Array.Sort(latencies);
                    Console.WriteLine(FormattableString.Invariant($"[overlap-digest-cost] degree={degree} pass={pass+1} mode={mode} count={Count} elapsed_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F3} item_p95_ms={latencies[(int)Math.Ceiling(Count*.95)-1]:F3} allocated={GC.GetTotalAllocatedBytes(true)-allocated} overlap_count={overlaps}"));
                }
            }
        }
    }
    private sealed class HashTracker(FileStream stream):IDisposable
    {
        private readonly object _gate=new();
        private readonly IncrementalHash _hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly byte[] _scratch=ArrayPool<byte>.Shared.Rent(128*1024);
        private long _hashed;
        public long DecoderRead {get;private set;}
        public long GapRead {get;private set;}
        public long Seeks {get;private set;}
        public int Read(Span<byte> buffer)
        {
            lock(_gate)
            {
                var position=stream.Position;
                if(position>_hashed)FillTo(Math.Min(position,stream.Length));
                stream.Position=position;
                var n=stream.Read(buffer);DecoderRead+=n;
                var end=position+n;
                if(end>_hashed && n>0)
                {
                    if(position>_hashed)throw new InvalidOperationException("Hash gap.");
                    var skip=checked((int)(_hashed-position));
                    _hash.AppendData(buffer.Slice(skip,n-skip));_hashed=end;
                }
                return n;
            }
        }
        public long Seek(long offset,SeekOrigin origin)
        {
            lock(_gate){Seeks++;return stream.Seek(offset,origin);}
        }
        private void FillTo(long target)
        {
            stream.Position=_hashed;
            while(_hashed<target)
            {
                var n=stream.Read(_scratch.AsSpan(0,(int)Math.Min(128*1024,target-_hashed)));
                if(n<=0)throw new EndOfStreamException("Hash gap could not be filled.");
                _hash.AppendData(_scratch.AsSpan(0,n));_hashed+=n;GapRead+=n;
            }
        }
        public string Complete()
        {
            lock(_gate){FillTo(stream.Length);return Convert.ToHexString(_hash.GetHashAndReset());}
        }
        public void Dispose(){_hash.Dispose();ArrayPool<byte>.Shared.Return(_scratch,clearArray:true);}
    }
}
