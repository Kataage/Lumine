using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Lumine.Core;

internal static class FileIdentityHashCostProbe
{
    private const int Count = 16;
    private static readonly int[] Modes = [0, 128 * 1024, -32768, -131072, -524288];
    internal static async Task RunAsync(string root)
    {
        VerifyOfficialVectors();
        Directory.CreateDirectory(root);
        var paths = new string[Count];
        var expected = new string[Count];
        var expectedBlake = new string[Count];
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
            expectedBlake[i] = Blake3.Hasher.Hash(bytes).ToString();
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
                        var actual=mode<0 ? BlakeHash(stream,-mode) : PooledHash(stream,mode);
                        if(actual!=(mode<0?expectedBlake[i]:expected[i]))throw new InvalidOperationException("Content hash differs.");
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
    private static void VerifyOfficialVectors()
    {
        // BLAKE3-team/BLAKE3 test_vectors/test_vectors.json first 32 bytes.
        (int Size,string Expected)[] vectors=[
            (0,"af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262"),
            (1,"2d3adedff11b61f14c886e35afa036736dcd87a74d27b5c1510225d0f592e213c3"),
            (1023,"10108970eeda3eb932baac1428c7a2163b0e924c9a9e25b35bba72b28f70bd11a"),
            (1024,"42214739f095a406f3fc83deb889744ac00df831c10daa55189b5d121c855af71"),
            (1025,"d00278ae47eb27b34faecf67b4fe263f82d5412916c1ffd97c8cb7fb814b8444"),
            (102400,"bc3e3d41a1146b069abffad3c0d44860cf664390afce4d9661f7902e7943e085e")];
        foreach(var (size,expected) in vectors)
        {
            var data=new byte[size];
            for(var i=0;i<data.Length;i++)data[i]=(byte)(i%251);
            if(Blake3.Hasher.Hash(data).ToString()!=expected)
                throw new InvalidOperationException($"BLAKE3 official one-shot vector failed: {size}");
            using var hasher=Blake3.Hasher.New();
            for(var i=0;i<data.Length;i+=37)hasher.Update(data.AsSpan(i,Math.Min(37,data.Length-i)));
            if(hasher.Finalize().ToString()!=expected)
                throw new InvalidOperationException($"BLAKE3 official streaming vector failed: {size}");
        }
        Console.WriteLine("[blake3-vectors] PASS official vectors and uneven streaming chunks");
    }

    private static string BlakeHash(FileStream stream,int size)
    {
        var buffer=ArrayPool<byte>.Shared.Rent(size);
        try
        {
            using var hash=Blake3.Hasher.New();
            while(true)
            {
                var read=stream.Read(buffer.AsSpan(0,size));if(read==0)break;
                hash.Update(buffer.AsSpan(0,read));
            }
            return hash.Finalize().ToString();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer,clearArray:true); }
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
