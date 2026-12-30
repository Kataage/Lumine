using System.Buffers.Binary;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Library;

internal static class DeferredWitnessSmoke
{
    internal static async Task RunAsync(string root)
    {
        var libraryRoot=Path.Combine(root,"library");
        Directory.CreateDirectory(libraryRoot);
        var path=Path.Combine(libraryRoot,"deferred.bmp");
        const int side=2640;
        const int offset=54+(side/2*side+side/2)*3;
        var bytes=new byte[54+side*side*3];
        new Random(1901).NextBytes(bytes.AsSpan(54));
        bytes[0]=(byte)'B';bytes[1]=(byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2,4),bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10,4),54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14,4),40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18,4),side);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22,4),side);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26,2),1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28,2),24);
        bytes[offset]=17;
        var shaA="sha256:"+Convert.ToHexStringLower(SHA256.HashData(bytes));
        bytes[offset]=213;
        var shaB="sha256:"+Convert.ToHexStringLower(SHA256.HashData(bytes));
        await File.WriteAllBytesAsync(path,bytes);
        var stamp=DateTime.UtcNow.AddMinutes(-5);
        File.SetLastWriteTimeUtc(path,stamp);
        var db=new LibraryDatabase(Path.Combine(root,"catalog.db"));
        await db.InitializeAsync();
        var repo=new LibraryRepository(db);
        var library=await repo.RegisterLibraryAsync("Deferred witness",libraryRoot);
        var reconcile=new LibraryReconciler(repo);
        Require((await reconcile.ReconcileAsync(library.Id)).Completed,"Seed reconcile failed.");
        var seed=await repo.GetAssetAsync(library.Id,"deferred.bmp")??throw new InvalidOperationException("Seed missing.");
        FileSourceIdentity? weak=null;
        for(var trial=0;trial<256;trial++)
        {
            Patch(path,offset,17,stamp);
            var before=FileSourceIdentityProbe.Read(path);
            Patch(path,offset,213,stamp);
            var after=FileSourceIdentityProbe.Read(path);
            if(before.Kind==FileSourceIdentityKind.WindowsFileId && before.Value==after.Value)
            {weak=before;break;}
        }
        Require(weak is not null,"No actual sparse weak collision observed.");
        using(var guard=File.OpenRead(path))
            Require(FileSourceIdentityProbe.ReadContentHash(guard).Value==shaB,"Changed content fixture wrong.");
        var sourceStamp=new AssetTechnicalMetadata(side,side,side,side,false,"bmp",weak!.Value)
            {VerifiedContentIdentity=shaA};
        Require(await repo.UpdateTechnicalMetadataAsync(library.Id,seed.Id,seed.SourceRevision,
            seed.FileSize,seed.ModifiedAtUtc.UtcDateTime.Ticks,sourceStamp),"Witness seed failed.");
        var service=new WindowsLibrarySyncService(repo,reconcile);
        // Session 1: startup must defer content despite exact metadata tuple,
        // and a closed session must leave the pending generation durable.
        long? firstGeneration;
        await using(var first=await service.StartAsync(library.Id))
        {
            firstGeneration=await repo.ReadContentVerificationGenerationAsync(library.Id,CancellationToken.None);
            Require(firstGeneration.HasValue,"Bootstrap did not persist pending content verification.");
            Require((await repo.GetAssetAsync(library.Id,"deferred.bmp"))?.SourceRevision==seed.SourceRevision,
                "Bootstrap eagerly hashed content instead of deferring.");
            Require(first.TryStartContentVerification(static ()=>false,static ()=>new Slot()),
                "Deferred worker did not start.");
            await WaitAsync(()=>first.ContentVerification.State==ContentVerificationState.Waiting);
            Require((await repo.GetAssetAsync(library.Id,"deferred.bmp"))?.SourceRevision==seed.SourceRevision,
                "Foreground busy was ignored.");
        }
        Require(await repo.ReadContentVerificationGenerationAsync(library.Id,CancellationToken.None)==firstGeneration,
            "Closing before verification lost durable pending generation.");
        // Session 2: resume with quiet foreground and bounded shared lease.
        var quiet=0;
        var admitted=0;
        await using(var second=await service.StartAsync(library.Id))
        {
            var pending=await repo.ReadContentVerificationGenerationAsync(library.Id,CancellationToken.None);
            Require(pending.HasValue,"Reopened startup lost deferred state.");
            var candidate=(await repo.ReadContentVerificationPageAsync(library.Id,0,long.MaxValue,16,CancellationToken.None)).Single();
            var version=second.CatalogChangeVersion;
            Require(second.TryStartContentVerification(()=>Volatile.Read(ref quiet)!=0,
                ()=>{Interlocked.Increment(ref admitted);return new Slot();}),"Second worker did not start.");
            await WaitAsync(()=>second.ContentVerification.State==ContentVerificationState.Waiting);
            Require(Volatile.Read(ref admitted)==0,"Busy foreground acquired background slot.");
            Volatile.Write(ref quiet,1);
            await WaitAsync(()=>second.ContentVerification.State==ContentVerificationState.Completed);
            var result=second.ContentVerification;
            var changed=await repo.GetAssetAsync(library.Id,"deferred.bmp");
            Require(result.Checked==1 && result.Invalidated==1 && result.DeferredOrFailed==0
                && changed?.SourceRevision==seed.SourceRevision+1 && changed.SourceIdentity is null
                && changed.VerifiedContentIdentity is null && second.CatalogChangeVersion>version,
                "Actual deferred stale revision was not invalidated and signaled.");
            Require(await repo.ReadContentVerificationGenerationAsync(library.Id,CancellationToken.None) is null,
                "Completed pass retained pending generation.");
            Require(!await repo.InvalidateContentWitnessAsync(library.Id,candidate,seed.FileSize,
                seed.ModifiedAtUtc.UtcDateTime.Ticks,CancellationToken.None),"Stale CAS revised newer catalog row.");
            Require((await repo.GetAssetAsync(library.Id,"deferred.bmp"))?.SourceRevision==seed.SourceRevision+1,
                "Stale background candidate changed newer revision.");
        }
        Console.WriteLine("[deferred-witness] PASS actual 20MB collision, no startup hash, busy pause, durable pending reopen, CAS invalidation and catalog signal.");
    }
    private static void Patch(string path,int offset,byte value,DateTime stamp)
    {
        using(var stream=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.None))
        {stream.Position=offset;stream.WriteByte(value);}
        File.SetLastWriteTimeUtc(path,stamp);
    }
    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline=DateTime.UtcNow.AddSeconds(15);
        while(DateTime.UtcNow<deadline)
        {
            if(condition())return;
            await Task.Delay(20);
        }
        throw new InvalidOperationException("Deferred worker did not reach expected state.");
    }
    private sealed class Slot:IDisposable { public void Dispose() { } }
    private static void Require(bool ok,string message)
    {if(!ok)throw new InvalidOperationException(message);}
}
