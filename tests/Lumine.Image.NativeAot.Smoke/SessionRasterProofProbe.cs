using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Image;
using NetVips;

internal static class SessionRasterProofProbe
{
    private static void Require(bool condition,string message)
    {
        if(!condition)throw new InvalidOperationException(message);
    }
    internal static async Task RunAsync(string root)
    {
        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        Directory.CreateDirectory(root);
        var path=Path.Combine(root,"large.bmp");
        const int size=2640,rowStride=size*3;
        const int offset=54+rowStride*(size/2);
        var bytes=new byte[54+rowStride*size];
        bytes.AsSpan(54).Fill(30);
        bytes[0]=(byte)'B';bytes[1]=(byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2,4),bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10,4),54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14,4),40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18,4),size);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22,4),size);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26,2),1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28,2),24);
        var patchA=new byte[64*rowStride];Array.Fill(patchA,(byte)30);
        var patchB=new byte[patchA.Length];Array.Fill(patchB,(byte)230);
        var digestA="sha256:"+Convert.ToHexStringLower(SHA256.HashData(bytes));
        patchB.CopyTo(bytes.AsSpan(offset));var digestB="sha256:"+Convert.ToHexStringLower(SHA256.HashData(bytes));
        patchA.CopyTo(bytes.AsSpan(offset));
        await File.WriteAllBytesAsync(path,bytes).ConfigureAwait(false);
        var timestamp=DateTime.UtcNow.AddMinutes(-5);
        File.SetLastWriteTimeUtc(path,timestamp);
        var info=new FileInfo(path);
        var identity=FileSourceIdentityProbe.Read(path);
        Require(identity.Kind==FileSourceIdentityKind.WindowsFileId,"Requires actual weak Windows source identity.");
        var source=new ThumbnailSource(1,1,path,info.Length,info.LastWriteTimeUtc.Ticks);
        var profile=ThumbnailProfiles.GridSmall;
        var generator=new ThumbnailGenerator(new ThumbnailCache(Path.Combine(root,"memory")),ThumbnailStorageMode.MemoryOnly,64L*1024*1024);
        var first=generator.GetOrCreate(source,profile,CancellationToken.None);
        Require(first.SessionOnlyRaster && first.SourceMetadata?.VerifiedContentIdentity is null
            && first.CacheKey!=ThumbnailCache.GetCacheKey(source.WithMetadata(first.SourceMetadata!),profile)
            && generator.SnapshotDiagnostics().MetadataBytesHashed==0,"Casual first browse used durable proof.");
        var warm=generator.GetOrCreate(source,profile,CancellationToken.None);
        Require(warm.CacheHit && warm.CacheKey==first.CacheKey && generator.SnapshotDiagnostics().SourceOpens==1,"Warm session raster changed.");
        var digestRasterA=Digest(first);
        long epoch=1;
        var observed=new ThumbnailGenerator(new ThumbnailCache(Path.Combine(root,"observed")),ThumbnailStorageMode.MemoryOnly,
            64L*1024*1024,()=>Interlocked.Read(ref epoch));
        var epochOne=observed.GetOrCreate(source,profile,CancellationToken.None);
        Require(epochOne.SessionObservationEpoch==1 && epochOne.SessionOnlyRaster,"Observation epoch not captured.");
        Require(observed.TryGetMemoryCached(source,profile,CancellationToken.None)?.CacheKey==epochOne.CacheKey,"Fresh epoch warm hit missing.");
        Interlocked.Increment(ref epoch);
        Require(observed.TryGetMemoryCached(source,profile,CancellationToken.None) is null,"Old observation reused after boundary.");
        var epochTwo=observed.GetOrCreate(source,profile,CancellationToken.None);
        Require(epochTwo.SessionObservationEpoch==2 && !epochTwo.CacheHit && epochTwo.CacheKey!=epochOne.CacheKey
            && Digest(epochTwo)==Digest(epochOne) && observed.SnapshotDiagnostics().MetadataBytesHashed==0,
            "Boundary did not force a fresh actual render.");
        var detail=observed.GetOrCreate(source,ThumbnailProfiles.DetailPreview,CancellationToken.None);
        Require(!detail.SessionOnlyRaster && detail.SessionObservationEpoch is null
            && detail.SourceMetadata?.VerifiedContentIdentity==digestA
            && observed.SnapshotDiagnostics().MetadataBytesHashed==info.Length,
            "Detail preview accepted provisional grid evidence.");
        Console.WriteLine("[session-raster] PASS observation epoch retires memory raster; detail retains exact proof.");
        long healthEpoch=10;
        int healthy=1;
        var health=new ThumbnailGenerator(new ThumbnailCache(Path.Combine(root,"health")),ThumbnailStorageMode.MemoryOnly,
            64L*1024*1024,()=>Interlocked.Read(ref healthEpoch),()=>Volatile.Read(ref healthy)!=0);
        var healthyRaster=health.GetOrCreate(source,profile,CancellationToken.None);
        Require(healthyRaster.SessionOnlyRaster,"Healthy cold browse did not use session-only path.");
        Volatile.Write(ref healthy,0);
        Interlocked.Increment(ref healthEpoch);
        Require(health.TryGetMemoryCached(source,profile,CancellationToken.None) is null,"Unhealthy monitor returned a fast cached raster.");
        var strictDuringGap=health.GetOrCreate(source,profile,CancellationToken.None);
        Require(!strictDuringGap.SessionOnlyRaster && strictDuringGap.SourceMetadata?.VerifiedContentIdentity==digestA
            && health.SnapshotDiagnostics().MetadataBytesHashed==info.Length,
            "Missing coverage did not force actual exact proof.");
        Require(health.TryGetMemoryCached(source,profile,CancellationToken.None) is null,"Unhealthy monitor reused a remembered exact proof.");
        var strictAgain=health.GetOrCreate(source.WithMetadata(strictDuringGap.SourceMetadata!),profile,CancellationToken.None);
        Require(strictAgain.CacheHit && strictAgain.CacheKey==strictDuringGap.CacheKey
            && health.SnapshotDiagnostics().MetadataBytesHashed==2*info.Length,
            "Unhealthy reads reused durable bytes without current exact proof.");
        Volatile.Write(ref healthy,1);
        Interlocked.Increment(ref healthEpoch);
        Require(health.TryGetMemoryCached(source.WithMetadata(strictAgain.SourceMetadata!),profile,CancellationToken.None) is null,
            "New observation interval reused old remembered exact proof.");
        var recovered=health.GetOrCreate(source.WithMetadata(strictAgain.SourceMetadata!),profile,CancellationToken.None);
        Require(recovered.CacheHit && health.SnapshotDiagnostics().MetadataBytesHashed==3*info.Length
            && recovered.SourceMetadata?.VerifiedContentIdentity==digestA,
            "Recovered observation reused unverified exact content.");
        Console.WriteLine("[session-raster] PASS coverage loss blocks immediate hits, exact revalidation while unhealthy and after recovery.");
        long raceEpoch=20;
        int raceReads=0;
        bool advanceOnSecondRead=false;
        long ReadEpoch()
        {
            if (advanceOnSecondRead && Interlocked.Increment(ref raceReads)==2)
                Interlocked.Increment(ref raceEpoch);
            return Interlocked.Read(ref raceEpoch);
        }
        var race=new ThumbnailGenerator(new ThumbnailCache(Path.Combine(root,"epoch-race")),ThumbnailStorageMode.MemoryOnly,
            64L*1024*1024,ReadEpoch);
        var raceOne=race.GetOrCreate(source,profile,CancellationToken.None);
        Require(raceOne.SessionObservationEpoch==20,"Race fixture not transient.");
        advanceOnSecondRead=true;
        Require(race.TryGetMemoryCached(source,profile,CancellationToken.None) is null,
            "Transient memory hit crossed a racing epoch change.");
        advanceOnSecondRead=false;
        var raceDetail=race.GetOrCreate(source,ThumbnailProfiles.DetailPreview,CancellationToken.None);
        Require(raceDetail.SourceMetadata?.VerifiedContentIdentity==digestA,"Exact race control absent.");
        raceReads=0;advanceOnSecondRead=true;
        Require(race.TryGetMemoryCached(source.WithMetadata(raceDetail.SourceMetadata!),ThumbnailProfiles.DetailPreview,CancellationToken.None) is null,
            "Remembered exact weak proof crossed a racing epoch change.");
        advanceOnSecondRead=false;
        Console.WriteLine("[session-raster] PASS racing observation boundary rejects old transient and exact weak fast hits.");



        var small=Path.Combine(root,"tiny.png");
        using(var raw=Image.Black(8,8,bands:3))
        using(var rgb=raw.Copy(interpretation:Enums.Interpretation.Srgb))rgb.Pngsave(small);
        var tiny=new FileInfo(small);
        // Evict only the bounded metadata record; encoded entries remain.
        for(var i=0;i<4096;i++)
            _=generator.GetOrCreate(new ThumbnailSource(10+i,1,small,tiny.Length,tiny.LastWriteTimeUtc.Ticks),profile,CancellationToken.None);
        Require(generator.MemoryCacheStats.EntryCount>=4097,"Encoded entry eviction invalidates this test.");
        var refreshed=generator.GetOrCreate(source,profile,CancellationToken.None);
        Require(!refreshed.CacheHit && refreshed.SessionOnlyRaster && refreshed.CacheKey!=first.CacheKey
            && Digest(refreshed)==digestRasterA,"Metadata eviction resurrected an old session key.");
        Console.WriteLine("[session-raster] PASS metadata eviction with encoded entry retained; fresh render and new presentation key.");

        var smallCache=new ThumbnailGenerator(new ThumbnailCache(Path.Combine(root,"encoded-eviction")),ThumbnailStorageMode.MemoryOnly,first.CacheFileBytes);
        var before=smallCache.GetOrCreate(source,profile,CancellationToken.None);
        _=smallCache.GetOrCreate(source with {AssetId=2},profile,CancellationToken.None);
        Require(smallCache.MemoryCacheStats.EntryCount==1,"Encoded eviction fixture did not evict.");
        var after=smallCache.GetOrCreate(source,profile,CancellationToken.None);
        Require(!after.CacheHit && after.CacheKey!=before.CacheKey && Digest(after)==digestRasterA,"Fresh render reused old decoded bitmap key.");
        Console.WriteLine("[session-raster] PASS encoded eviction creates new presentation key without proof or extra persistent state.");

        FileSourceIdentity? collision=null;
        for(var attempt=0;attempt<256;attempt++)
        {
            Patch(patchA);
            var old=FileSourceIdentityProbe.Read(path);
            Patch(patchB);
            var next=FileSourceIdentityProbe.Read(path);
            if(old.Kind==FileSourceIdentityKind.WindowsFileId && old.Value==next.Value)
            {collision=old;break;}
        }
        Require(collision is not null,"No observed weak same-stat collision for actual changed pixels.");
        using(var guard=File.OpenRead(path))
            Require("sha256:"+Convert.ToHexStringLower(await SHA256.HashDataAsync(guard).ConfigureAwait(false))==digestB,"Changed fixture mismatch.");
        var weakSource=source with {SourceIdentity=collision!.Value,SourceWidth=size,SourceHeight=size,RawWidth=size,RawHeight=size,HasAlpha=false,Format="bmp"};
        var later=new ThumbnailGenerator(new ThumbnailCache(Path.Combine(root,"new-session")),ThumbnailStorageMode.MemoryOnly,64L*1024*1024);
        var actual= later.GetOrCreate(weakSource,profile,CancellationToken.None);
        Require(actual.SessionOnlyRaster && actual.SourceMetadata?.VerifiedContentIdentity is null
            && actual.CacheKey!=first.CacheKey && Digest(actual)!=digestRasterA && later.SnapshotDiagnostics().MetadataBytesHashed==0,
            "New session displayed the old raster after a weak collision.");
        try
        {
            _=later.GetOrCreate(weakSource with {VerifiedContentIdentity=digestA},profile,CancellationToken.None);
            throw new InvalidOperationException("Prior content proof mismatch was accepted.");
        }
        catch(ImageSourceChangedException){}
        var diskCache=new ThumbnailCache(Path.Combine(root,"disk"));
        var disk=new ThumbnailGenerator(diskCache,ThumbnailStorageMode.PersistentDisk,64L*1024*1024);
        try
        {
            _=disk.GetOrCreate(weakSource with {VerifiedContentIdentity=digestA},profile,CancellationToken.None);
            throw new InvalidOperationException("Persistent prior proof mismatch accepted.");
        }
        catch(ImageSourceChangedException){}
        var saved=disk.GetOrCreate(weakSource,profile,CancellationToken.None);
        Require(!saved.SessionOnlyRaster && saved.SourceMetadata?.VerifiedContentIdentity==digestB
            && Digest(saved)==Digest(actual),"Durable raster not verified from actual bytes.");
        var diskRestart=new ThumbnailGenerator(diskCache,ThumbnailStorageMode.PersistentDisk,64L*1024*1024);
        var reused=diskRestart.GetOrCreate(weakSource.WithMetadata(saved.SourceMetadata!),profile,CancellationToken.None);
        Require(reused.CacheHit && reused.CacheKey==saved.CacheKey && diskRestart.SnapshotDiagnostics().MetadataBytesHashed==info.Length
            && diskRestart.SnapshotDiagnostics().SourceOpens==0,"Durable restart skipped proof or unnecessarily decoded.");
        var priorProof=new ThumbnailGenerator(new ThumbnailCache(Path.Combine(root,"memory-proof")),ThumbnailStorageMode.MemoryOnly,64L*1024*1024);
        var proven=priorProof.GetOrCreate(weakSource.WithMetadata(saved.SourceMetadata!),profile,CancellationToken.None);
        Require(!proven.SessionOnlyRaster && proven.SourceMetadata?.VerifiedContentIdentity==digestB
            && priorProof.SnapshotDiagnostics().MetadataBytesHashed==info.Length && Digest(proven)==Digest(actual),"Previously established proof was not preserved.");
        Console.WriteLine("[session-raster] PASS actual changed same-stat weak collision, exact persisted restart, previous witness rejected/retained, no durable proof fabricated.");
        void Patch(byte[] patch)
        {
            using(var stream=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.None))
            {stream.Position=offset;stream.Write(patch);}
            File.SetLastWriteTimeUtc(path,timestamp);
        }
    }
    private static string Digest(ThumbnailResult result)=>Convert.ToHexStringLower(SHA256.HashData(result.EncodedBytes??File.ReadAllBytes(result.CachePath)));
}
