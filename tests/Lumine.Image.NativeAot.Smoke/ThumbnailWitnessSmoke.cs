using System.Buffers.Binary;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Image;

internal static class ThumbnailWitnessSmoke
{
    internal static async Task RunAsync(string root)
    {
        Directory.CreateDirectory(root);
        const int side=2640;
        const int offset=54+(side/2*side+side/2)*3;
        var bytes=new byte[54+side*side*3];
        new Random(1802).NextBytes(bytes.AsSpan(54));
        bytes[0]=(byte)'B';bytes[1]=(byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2,4),bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10,4),54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14,4),40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18,4),side);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22,4),side);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26,2),1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28,2),24);
        bytes[offset]=17;
        var expectedA="sha256:"+Convert.ToHexStringLower(SHA256.HashData(bytes));
        var path=Path.Combine(root,"source.bmp");
        await File.WriteAllBytesAsync(path,bytes);
        var stamp=DateTime.UtcNow.AddMinutes(-5);
        File.SetLastWriteTimeUtc(path,stamp);
        var file=new FileInfo(path);
        var source=new ThumbnailSource(1,1,path,file.Length,file.LastWriteTimeUtc.Ticks);
        var cacheRoot=Path.Combine(root,"persistent");
        var options=new ThumbnailPipelineOptions{WorkerCount=1,StorageMode=ThumbnailStorageMode.PersistentDisk};
        ThumbnailResult cold;
        await using(var prime=new ThumbnailPipeline(new ThumbnailCache(cacheRoot),options))
        {
            cold=await prime.RequestAsync(source,ThumbnailProfiles.GridSmall);
            Require(!cold.CacheHit && cold.SourceMetadata is not null,"Cold thumbnail missing.");
            Require(FileSourceIdentityProbe.GetKind(cold.SourceMetadata!.SourceIdentity)==FileSourceIdentityKind.WindowsFileId
                && cold.SourceMetadata.VerifiedContentIdentity==expectedA,"Hosted weak source lacks exact content witness.");
            var witnessed=source.WithMetadata(cold.SourceMetadata);
            var before=prime.Diagnostics;
            for(var i=0;i<12;i++)
            {
                var hit=await prime.RequestAsync(witnessed,ThumbnailProfiles.GridSmall);
                Require(hit.CacheHit && hit.CacheKey==cold.CacheKey,"In-session verified thumbnail did not reuse cache.");
            }
            Require(prime.Diagnostics.SourceOpens==before.SourceOpens && prime.Diagnostics.MetadataProbes==before.MetadataProbes
                && prime.Diagnostics.MetadataBytesHashed==before.MetadataBytesHashed,"Repeated session hit reopened source.");
        }
        var persisted=source.WithMetadata(cold.SourceMetadata!);
        await using(var restarted=new ThumbnailPipeline(new ThumbnailCache(cacheRoot),options))
        {
            var hit=await restarted.RequestAsync(persisted,ThumbnailProfiles.GridSmall);
            Require(hit.CacheHit && hit.CacheKey==cold.CacheKey && restarted.Diagnostics.SourceOpens==0
                && restarted.Diagnostics.MetadataBytesHashed==file.Length,"Restart did not verify weak witness then reuse encoded cache.");
            var verified=restarted.Diagnostics;
            var again=await restarted.RequestAsync(persisted,ThumbnailProfiles.GridSmall);
            Require(again.CacheHit && restarted.Diagnostics.MetadataBytesHashed==verified.MetadataBytesHashed,
                "Second restart-session hit repeated verification.");
        }
        var oldMetadata=persisted with { VerifiedContentIdentity=null };
        await using(var legacy=new ThumbnailPipeline(new ThumbnailCache(cacheRoot),options))
        {
            var hit=await legacy.RequestAsync(oldMetadata,ThumbnailProfiles.GridSmall);
            Require(hit.CacheHit && hit.SourceMetadata?.VerifiedContentIdentity==expectedA && hit.CacheKey==cold.CacheKey,
                "Legacy metadata did not lazily establish a new verified key.");
        }
        var memoryOptions=new ThumbnailPipelineOptions{WorkerCount=1,StorageMode=ThumbnailStorageMode.MemoryOnly};
        await using(var memory=new ThumbnailPipeline(new ThumbnailCache(Path.Combine(root,"memory")),memoryOptions))
        {
            await memory.RequestAsync(persisted,ThumbnailProfiles.GridSmall);
            var before=memory.Diagnostics;
            for(var i=0;i<12;i++)
            {
                var hit=await memory.RequestAsync(persisted,ThumbnailProfiles.GridSmall);
                Require(hit.CacheHit,"Warm memory hit missed.");
            }
            Require(memory.Diagnostics.MetadataBytesHashed==before.MetadataBytesHashed,"Memory hit rehashed source.");
        }

        FileSourceIdentity? weak=null;
        for(var trial=0;trial<256;trial++)
        {
            Patch(path,offset,17,stamp);
            var before=FileSourceIdentityProbe.Read(path);
            Patch(path,offset,213,stamp);
            var after=FileSourceIdentityProbe.Read(path);
            if(before.Value==after.Value && before.Kind==FileSourceIdentityKind.WindowsFileId)
            { weak=before;break; }
        }
        Require(weak is not null,"No actual same-stat sparse collision observed.");
        // Pre-existing valid raster of A is placed at the precise witnessed
        // A cache key captured before the weak-token collision. The guarded
        // source is now B, so returning A from cache must be impossible.
        var stale=persisted with { SourceIdentity=weak!.Value };
        var key=ThumbnailCache.GetCacheKey(stale,ThumbnailProfiles.GridSmall);
        var cache=new ThumbnailCache(cacheRoot);
        var cachePath=cache.GetCachePath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        if(cachePath!=cold.CachePath) File.Copy(cold.CachePath,cachePath,overwrite:false);
        await using(var restarted=new ThumbnailPipeline(cache,options))
        {
            try
            {
                _=await restarted.RequestAsync(stale,ThumbnailProfiles.GridSmall);
                throw new InvalidOperationException("Stale raster returned despite content witness mismatch.");
            }
            catch(ImageSourceChangedException) { }
            Require(restarted.Diagnostics.CacheHits==0 && restarted.Diagnostics.Generated==0,
                "Stale cache was opened or regenerated before mismatch.");
        }
        Console.WriteLine("[thumbnail-witness] PASS real 20MB legacy upgrade, disk restart verification, warm hit reuse and stale persistent collision rejected.");
    }

    private static void Patch(string path,int offset,byte value,DateTime stamp)
    {
        using(var stream=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.None))
        {stream.Position=offset;stream.WriteByte(value);}
        File.SetLastWriteTimeUtc(path,stamp);
    }
    private static void Require(bool ok,string message)
    {if(!ok)throw new InvalidOperationException(message);}
}
