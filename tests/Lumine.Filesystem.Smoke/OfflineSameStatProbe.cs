using System.Buffers.Binary;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Library;

internal static class OfflineSameStatProbe
{
    internal static async Task RunAsync(string root)
    {
        var libraryRoot = Path.Combine(root, "library");
        Directory.CreateDirectory(libraryRoot);
        var path = Path.Combine(libraryRoot, "same-stat.bmp");
        const int side = 2640;
        const int pixelOffset = 54 + (side / 2 * side + side / 2) * 3;
        var bytes = new byte[54 + side * side * 3];
        new Random(1701).NextBytes(bytes.AsSpan(54));
        bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2,4), bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10,4),54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14,4),40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18,4),side);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22,4),side);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26,2),1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28,2),24);
        bytes[pixelOffset]=17;
        var digestA=Convert.ToHexString(SHA256.HashData(bytes));
        bytes[pixelOffset]=213;
        var digestB=Convert.ToHexString(SHA256.HashData(bytes));
        if (digestA==digestB) throw new InvalidOperationException("Invalid fixture.");
        await File.WriteAllBytesAsync(path, bytes);
        var timestamp=DateTime.UtcNow.AddMinutes(-5);
        File.SetLastWriteTimeUtc(path,timestamp);
        var database=new LibraryDatabase(Path.Combine(root,"catalog.db"));
        await database.InitializeAsync();
        var repo=new LibraryRepository(database);
        var library=await repo.RegisterLibraryAsync("Synthetic identity witness",libraryRoot);
        var reconciler=new LibraryReconciler(repo);
        if (!(await reconciler.ReconcileAsync(library.Id)).Completed)
            throw new InvalidOperationException("Catalog seed failed.");
        var seed=await repo.GetAssetAsync(library.Id,"same-stat.bmp")
            ?? throw new InvalidOperationException("Source missing from catalog.");
        FileSourceIdentity? collision=null;
        var collisions=0;
        for (var trial=0;trial<128;trial++)
        {
            Patch(path,pixelOffset,17,timestamp);
            var before=FileSourceIdentityProbe.Read(path);
            Patch(path,pixelOffset,213,timestamp);
            var after=FileSourceIdentityProbe.Read(path);
            using (var current=File.OpenRead(path))
            {
                if(Convert.ToHexString(SHA256.HashData(current))!=digestB)
                    throw new InvalidOperationException("Sparse content patch wrong.");
            }
            var stat=new FileInfo(path);
            if(stat.Length!=seed.FileSize || stat.LastWriteTimeUtc.Ticks!=seed.ModifiedAtUtc.UtcDateTime.Ticks)
                throw new InvalidOperationException("Patch altered size or mtime.");
            if (before.Value==after.Value)
            {
                if(before.Kind!=FileSourceIdentityKind.WindowsFileId)
                    throw new InvalidOperationException("Unexpected collision kind.");
                collision=before;
                collisions++;
            }
        }
        Console.WriteLine($"[offline-identity] bytes={bytes.Length} sparse_trials=128 collisions={collisions}");
        if(collision is null)
        {
            Console.WriteLine("[offline-identity] No same-stat collision observed; reconciliation witness unavailable.");
            return;
        }
        // Repeat immediately until the current source is the B mutation of a
        // colliding A token. Persist the captured old token after the mutation
        // (same catalog state as before the change; avoids a DB scheduling
        // delay between the two filesystem operations).
        FileSourceIdentity? oldStamp=null;
        for(var trial=0;trial<128;trial++)
        {
            Patch(path,pixelOffset,17,timestamp);
            var before=FileSourceIdentityProbe.Read(path);
            Patch(path,pixelOffset,213,timestamp);
            var after=FileSourceIdentityProbe.Read(path);
            if(before.Value==after.Value) { oldStamp=before; break; }
        }
        if(oldStamp is null) throw new InvalidOperationException("Collision did not repeat.");
        if(!await repo.UpdateTechnicalMetadataAsync(library.Id,seed.Id,seed.SourceRevision,seed.FileSize,
               seed.ModifiedAtUtc.UtcDateTime.Ticks,new AssetTechnicalMetadata(side,side,side,side,false,"bmp",oldStamp.Value)))
            throw new InvalidOperationException("Could not persist captured pre-change metadata.");
        if(!(await reconciler.ReconcileAsync(library.Id)).Completed)
            throw new InvalidOperationException("Offline reconciliation failed.");
        var offline=await repo.GetAssetAsync(library.Id,"same-stat.bmp")
            ?? throw new InvalidOperationException("Offline source missing.");
        var stale=offline.SourceRevision==seed.SourceRevision && offline.SourceIdentity==oldStamp.Value;
        Console.WriteLine($"[offline-identity] old_revision={seed.SourceRevision} after_offline={offline.SourceRevision} stale={stale} contentDifferent=True");
        var info=await repo.GetLibraryAsync(library.Id)??throw new InvalidOperationException("Library missing.");
        await using(var processor=new LibraryChangeProcessor(library.Id,info,repo,reconciler))
        {
            processor.Publish([new DirectoryChange(DirectoryChangeKind.Modified,"same-stat.bmp",null,DateTimeOffset.UtcNow)]);
            var deadline=DateTime.UtcNow.AddSeconds(10);
            while(DateTime.UtcNow<deadline)
            {
                var asset=await repo.GetAssetAsync(library.Id,"same-stat.bmp");
                if(asset is not null && asset.SourceRevision>offline.SourceRevision)
                {
                    Console.WriteLine($"[offline-identity] active_event_revision={asset.SourceRevision} invalidated={asset.SourceIdentity is null}");
                    return;
                }
                await Task.Delay(10);
            }
        }
        throw new InvalidOperationException("Existing watcher modification path did not invalidate source.");
    }
    private static void Patch(string path,int offset,byte value,DateTime stamp)
    {
        using(var stream=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.None))
        {
            stream.Position=offset;
            stream.WriteByte(value);
        }
        File.SetLastWriteTimeUtc(path,stamp);
    }
}
