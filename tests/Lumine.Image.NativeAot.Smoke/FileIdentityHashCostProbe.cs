using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using Lumine.Core;

internal static class FileIdentityHashCostProbe
{
    private const int Count = 16;
    private static readonly int[] Modes = [0, 1, 128 * 1024, -1, -2];
    internal static async Task RunAsync(string root)
    {
        Directory.CreateDirectory(root);
        var paths = new string[Count];
        var expected = new string[Count];
        for (var i = 0; i < Count; i++)
        {
            var bytes = new byte[2640 * 2640 * 3 + 54];
            new Random(1701 + i).NextBytes(bytes.AsSpan(54));
            bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2,4), bytes.Length);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10,4),54);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14,4),40);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18,4),2640);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22,4),2640);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26,2),1);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28,2),24);
            paths[i] = Path.Combine(root, $"file-{i}.bmp");
            expected[i] = Convert.ToHexString(SHA256.HashData(bytes));
            await File.WriteAllBytesAsync(paths[i], bytes).ConfigureAwait(false);
        }
        // All modes share the same already-created fixture set. This is an
        // OS-cache-warm read/hash cost, not physical cold disk throughput.
        for (var pass=0; pass<10; pass++)
        {
            var order = Enumerable.Range(0, Modes.Length)
                .Select(i => Modes[(i + pass) % Modes.Length]);
            if ((pass & 1) != 0) order = order.Reverse();
            foreach (var mode in order)
            {
                long bytesRead=0; var kinds=new Dictionary<FileSourceIdentityKind,int>();
                var start=Stopwatch.GetTimestamp(); var allocated=GC.GetAllocatedBytesForCurrentThread();
                for (var i=0;i<Count;i++)
                {
                    using var stream=new FileStream(paths[i],FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.SequentialScan);
                    if(mode==0)
                    {
                        var identity=FileSourceIdentityProbe.Read(stream);
                        kinds.TryGetValue(identity.Kind,out var prior);kinds[identity.Kind]=prior+1;
                        bytesRead+=identity.BytesHashed;
                        if(identity.UsedFullHash && identity.Value!="sha256:"+expected[i].ToLowerInvariant())
                            throw new InvalidOperationException("Existing hash mismatch.");
                    }
                    else
                    {
                        var actual=mode==1 ? Convert.ToHexString(SHA256.HashData(stream)) : mode<0 ? MappedHash(stream,mode==-2) : PooledHash(stream,mode);
                        if(actual!=expected[i])throw new InvalidOperationException("Content hash differs.");
                        bytesRead+=stream.Length;
                    }
                }
                Console.WriteLine(FormattableString.Invariant($"[identity-hash-cost] pass={pass+1} mode={mode} count={Count} elapsed_ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3} allocated={GC.GetAllocatedBytesForCurrentThread()-allocated} bytes={bytesRead} kinds={string.Join(",", kinds.Select(static kv=>$"{kv.Key}:{kv.Value}"))}"));
            }
        }
        for(var i=0;i<Count;i++)
        {
            using var stream=File.OpenRead(paths[i]);
            if(Convert.ToHexString(SHA256.HashData(stream))!=expected[i])throw new InvalidOperationException("Original source changed.");
        }
    }
    private static unsafe string MappedHash(FileStream stream,bool whole)
    {
        using var mapping=MemoryMappedFile.CreateFromFile(stream,null,0,MemoryMappedFileAccess.Read,
            HandleInheritability.None,leaveOpen:true);
        using var view=mapping.CreateViewAccessor(0,stream.Length,MemoryMappedFileAccess.Read);
        byte* pointer=null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        try
        {
            var start=pointer+view.PointerOffset;
            Span<byte> digest=stackalloc byte[32];
            if(whole)
                SHA256.HashData(new ReadOnlySpan<byte>(start,checked((int)stream.Length)),digest);
            else
            {
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for(long offset=0;offset<stream.Length;)
                {
                    var count=(int)Math.Min(1024*1024,stream.Length-offset);
                    hash.AppendData(new ReadOnlySpan<byte>(start+offset,count));
                    offset+=count;
                }
                if(!hash.TryGetHashAndReset(digest,out var written)||written!=32)
                    throw new InvalidOperationException("Unexpected mapped digest.");
            }
            return Convert.ToHexString(digest);
        }
        finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
    }

    private static string PooledHash(FileStream stream,int size)
    {
        var buffer=ArrayPool<byte>.Shared.Rent(size);
        try
        {
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while(true)
            {
                var read=stream.Read(buffer.AsSpan(0,size));if(read==0)break;
                hash.AppendData(buffer.AsSpan(0,read));
            }
            Span<byte> digest=stackalloc byte[32];
            if(!hash.TryGetHashAndReset(digest,out var written)||written!=32)throw new InvalidOperationException("Unexpected digest size.");
            return Convert.ToHexString(digest);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer,clearArray:true); }
    }
}
