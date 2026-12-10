using System.Buffers;
using System.Security.Cryptography;
using Lumine.Core;

namespace Lumine.Image.Similarity;

// Direct comparison of encoded bytes, NOT normalized pixels or perceptual
// similarity. SHA-256 is supplemental evidence only after every byte agrees.
public sealed record SimilarityByteEvidence(bool Identical,long ComparedBytesPerSource,string? Sha256);

public static class SimilarityByteVerifier
{
    public const long MaxCombinedBytes=256L*1024*1024;
    private const int ChunkBytes=64*1024;

    // Paths must be resolved from an authorized catalog by the caller.
    // Hold both handles through the awaited final catalog observation.
    public static Task<T> CompareAndObserveAsync<T>(FullResolutionSource left,FullResolutionSource right,
        long combinedBudget,Func<SimilarityByteEvidence,CancellationToken,Task<T>> observe,
        CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(observe);
        token.ThrowIfCancellationRequested();
        ValidateRequest(left);ValidateRequest(right);
        if(combinedBudget<0||combinedBudget>MaxCombinedBytes||
            left.FileSize>combinedBudget||right.FileSize>combinedBudget-left.FileSize)
            throw new ArgumentOutOfRangeException(nameof(combinedBudget),"Combined source-byte budget exceeded.");
        return Task.Run(()=>CompareCoreAsync(left,right,observe,token),token);
    }

    private static void ValidateRequest(FullResolutionSource source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source.SourcePath);
        ArgumentOutOfRangeException.ThrowIfNegative(source.FileSize);
        if(source.SourceIdentity is not string identity||!FileSourceIdentityProbe.IsValid(identity)||
            FileSourceIdentityProbe.GetKind(identity)==FileSourceIdentityKind.Sha256||
            !string.Equals(FileSourceIdentityProbe.Normalize(identity),identity,StringComparison.Ordinal))
            throw new ArgumentException("Canonical fast source identity required.",nameof(source));
    }

    private static FileStream Open(FullResolutionSource source)=>
        new(source.SourcePath,FileMode.Open,FileAccess.Read,FileShare.Read,ChunkBytes,FileOptions.SequentialScan);

    private static void Validate(FileStream stream,FullResolutionSource source,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stat=new FileInfo(source.SourcePath);
        var actual=FileSourceIdentityProbe.ReadFast(stream,token);
        if(!stat.Exists||stat.Length!=source.FileSize||stream.Length!=source.FileSize||
            stat.LastWriteTimeUtc.Ticks!=source.ModifiedAtUtcTicks||actual is null||
            !string.Equals(actual.Value,source.SourceIdentity,StringComparison.Ordinal))
            throw new IOException("Exact-byte source changed or cannot be verified.");
    }

    private static async Task<T> CompareCoreAsync<T>(FullResolutionSource a,FullResolutionSource b,
        Func<SimilarityByteEvidence,CancellationToken,Task<T>> observe,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var left=Open(a);
        using var right=Open(b);
        Validate(left,a,token);Validate(right,b,token);
        SimilarityByteEvidence evidence=a.FileSize!=b.FileSize
            ?new(false,0,null):CompareEqualLength(left,right,a.FileSize,token);
        Validate(left,a,token);Validate(right,b,token);
        token.ThrowIfCancellationRequested();
        return await observe(evidence,token).ConfigureAwait(false);
    }

    private static SimilarityByteEvidence CompareEqualLength(FileStream left,FileStream right,long size,
        CancellationToken token)
    {
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] x=ArrayPool<byte>.Shared.Rent(ChunkBytes);
        byte[]? y=null;
        try
        {
            y=ArrayPool<byte>.Shared.Rent(ChunkBytes);
            long read=0;
            while(read<size)
            {
                token.ThrowIfCancellationRequested();
                int n=(int)Math.Min(ChunkBytes,size-read);
                left.ReadExactly(x.AsSpan(0,n));right.ReadExactly(y.AsSpan(0,n));
                read+=n;
                if(!x.AsSpan(0,n).SequenceEqual(y.AsSpan(0,n)))
                    return new(false,read,null);
                sha.AppendData(x.AsSpan(0,n));
            }
            token.ThrowIfCancellationRequested();
            if(left.ReadByte()!=-1||right.ReadByte()!=-1)
                throw new IOException("Unexpected trailing bytes during exact comparison.");
            return new(true,read,Convert.ToHexString(sha.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(x,clearArray:true);
            if(y is not null)ArrayPool<byte>.Shared.Return(y,clearArray:true);
        }
    }
}
