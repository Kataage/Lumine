using System.Buffers.Binary;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Core.Similarity;

namespace Lumine.Image.Similarity;

public enum SimilarityExtractionStatus
{
    Ready, Unsupported, BudgetExceeded
}

// A normalized raster digest is diagnostic evidence, not proof of byte
// identity. The durable candidate descriptor is the fixed 48-byte fingerprint.
public sealed record SimilarityExtractionResult(
    SimilarityExtractionStatus Status, SimilarityFingerprint? Fingerprint,
    string? RasterSha256, int Width, int Height, string Reason, FullResolutionInfo? TechnicalInfo=null,
    SimilarityRasterGrid? DetailedGrid=null,SimilarityPreviewRaster? Preview=null)
{
    // Optional second optical descriptor; not part of v1 primary storage
    // or exact identity. Null for unrequested or actually opaque sources.
    public SimilarityFingerprint? BlackBackgroundFingerprint { get; init; }
    // Explicit selected-pair comparison only; never durable or default.
    public SimilarityRegistrationRaster? RegistrationRaster { get; init; }
}

/// <summary>
/// Explicit single-source v1 extraction, supported static PNG/BMP/JPEG/WebP. No
/// automatic scan, queue, native model, disk cache, or user metadata mutation.
/// The caller must authorize and resolve the catalog path before entry.
/// A held read guard spans extraction and the awaited publication callback.
/// A transient I/O/native/cancellation error throws; never publish as Invalid.
/// </summary>
public static class SimilarityImageExtractor
{
    public const int DescriptorVersion = 1;
    public const long MaxEncodedBytes = 128L * 1024 * 1024;
    public const long MaxDecodedBytes = 128L * 1024 * 1024;
    public const int MaxDimension = 16384;
    private const int Grid=32, Stripe=16, MaxChunks=65536;
    private static readonly double[,] Cos=BuildCos();

    public static Task<T> ExtractAndPublishAsync<T>(
        FullResolutionSource source, Func<SimilarityExtractionResult,CancellationToken,Task<T>> publish,
        bool includeDetailedGrid=false,bool includePreview=false,bool includeBlackBackgroundFingerprint=false,
        bool includeRegistrationRaster=false,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(publish);
        ArgumentException.ThrowIfNullOrWhiteSpace(source.SourcePath);
        ArgumentOutOfRangeException.ThrowIfNegative(source.FileSize);
        if(source.SourceIdentity is not string identity ||
           !FileSourceIdentityProbe.IsValid(identity) ||
           FileSourceIdentityProbe.GetKind(identity)==FileSourceIdentityKind.Sha256 ||
           !string.Equals(FileSourceIdentityProbe.Normalize(identity),identity,StringComparison.Ordinal))
            throw new ArgumentException("Canonical fast source identity required.",nameof(source));
        return Task.Run(()=>RunAsync(source,publish,token: token,includeDetailedGrid: includeDetailedGrid,includePreview: includePreview,
            includeBlackBackgroundFingerprint: includeBlackBackgroundFingerprint,includeRegistrationRaster: includeRegistrationRaster),token);
    }

    private static async Task<T> RunAsync<T>(FullResolutionSource source,
        Func<SimilarityExtractionResult,CancellationToken,Task<T>> publish,bool includeDetailedGrid,bool includePreview,bool includeBlackBackgroundFingerprint,
        bool includeRegistrationRaster,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var guard=new FileStream(source.SourcePath,FileMode.Open,FileAccess.Read,FileShare.Read,
            64*1024,FileOptions.SequentialScan);
        Validate(guard,source,token);
        SimilarityExtractionResult result;
        if(source.FileSize>MaxEncodedBytes)
            result=Unavailable(SimilarityExtractionStatus.BudgetExceeded,"encoded-byte-budget");
        else
        {
            // The existing BMP fallback validates its Windows DIB, masks,
            // dimensions and pixel-data range. It supports a single raster.
            // PNG framing explicitly excludes animation.
            var container=SimilarityStaticContainer.Probe(guard,token);
            string expectedFormat=container.Format;
            string? reason=container.Reason;
            if(reason is null&&expectedFormat=="png")
                reason=CheckStaticPng(guard,token);
            if(reason is not null)
                result=Unavailable(SimilarityExtractionStatus.Unsupported,reason);
            else
            {
                using var prepared=await FullResolutionDecoder.PrepareAsync(source,token).ConfigureAwait(false);
                var info=prepared.Info;
                if(!string.Equals(info.Format,expectedFormat,StringComparison.OrdinalIgnoreCase))
                    result=Unavailable(SimilarityExtractionStatus.Unsupported,"container-format-mismatch");
                else if(info.Width>MaxDimension||info.Height>MaxDimension||info.EstimatedRgbaBytes>MaxDecodedBytes)
                    result=Unavailable(SimilarityExtractionStatus.BudgetExceeded,"decoded-pixel-budget",info.Width,info.Height);
                else if(info.Width<Grid||info.Height<Grid)
                    result=Unavailable(SimilarityExtractionStatus.Unsupported,"minimum-grid-dimension",info.Width,info.Height);
                else
                    result=await ExtractPrepared(prepared,token: token,includeDetailedGrid: includeDetailedGrid,includePreview: includePreview,
                        includeBlackBackgroundFingerprint: includeBlackBackgroundFingerprint,includeRegistrationRaster: includeRegistrationRaster).ConfigureAwait(false);
            }
        }
        Validate(guard,source,token);
        // Do not throw a new cancellation after a successful durable
        // publication. The repository owns the final transaction boundary.
        return await publish(result,token).ConfigureAwait(false);
    }

    private static SimilarityExtractionResult Unavailable(SimilarityExtractionStatus status,string reason,int w=0,int h=0)
        =>new(status,null,null,w,h,reason);

    private static void Validate(FileStream guard,FullResolutionSource source,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stat=new FileInfo(source.SourcePath);
        var identity=FileSourceIdentityProbe.ReadFast(guard,token);
        if(!stat.Exists||stat.Length!=source.FileSize||guard.Length!=source.FileSize||
            stat.LastWriteTimeUtc.Ticks!=source.ModifiedAtUtcTicks||identity is null||
            !string.Equals(identity.Value,source.SourceIdentity,StringComparison.Ordinal))
            throw new IOException("Similarity source changed or cannot be verified.");
    }

    // Parse only container framing under the guard, seek across chunk payloads.
    // Reject APNG even if a decoder would silently return its first frame.
    // PNG decoder still owns CRC/pixel validation; no claim of full PNG validity.
    private static string? CheckStaticPng(FileStream file,CancellationToken token)
    {
        Span<byte> header=stackalloc byte[8];
        if(file.Length<8)return "not-png";
        file.Position=0;file.ReadExactly(header);
        if(!header.SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))return "not-png";
        bool seenIdat=false;
        for(int i=0;i<MaxChunks;i++)
        {
            token.ThrowIfCancellationRequested();
            if(file.Length-file.Position<12)throw new InvalidDataException("Truncated PNG chunk.");
            file.ReadExactly(header);
            uint length=BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            var type=header[4..];
            if(length>int.MaxValue||file.Length-file.Position<(long)length+4)
                throw new InvalidDataException("Invalid PNG chunk length.");
            if(i==0&&(!type.SequenceEqual("IHDR"u8)||length!=13))
                throw new InvalidDataException("Invalid PNG header.");
            if(type.SequenceEqual("acTL"u8)||type.SequenceEqual("fcTL"u8)||type.SequenceEqual("fdAT"u8))
                return "animated-png";
            if(type.SequenceEqual("IDAT"u8))seenIdat=true;
            file.Position+=(long)length+4;
            if(type.SequenceEqual("IEND"u8))
            {
                if(length!=0||!seenIdat)throw new InvalidDataException("Invalid PNG terminator.");
                return file.Position==file.Length?null:"png-trailing-data";
            }
        }
        return "png-chunk-budget";
    }

    private static async Task<SimilarityExtractionResult> ExtractPrepared(FullResolutionPreparedSource prepared,bool includeDetailedGrid,bool includePreview,bool includeBlackBackgroundFingerprint,
        bool includeRegistrationRaster,CancellationToken token)
    {
        int w=prepared.Info.Width,h=prepared.Info.Height;
        double[] gray=new double[Grid*Grid],dh=new double[72];
        int[] counts=new int[gray.Length],dc=new int[dh.Length];
        bool wantBlack=includeBlackBackgroundFingerprint&&prepared.Info.HasAlpha;
        double[]? blackGray=wantBlack?new double[Grid*Grid]:null;
        double[]? blackDh=wantBlack?new double[72]:null;
        bool hasNonOpaque=false;
        double[]? detailed=includeDetailedGrid?new double[Grid*Grid*4]:null;
        var preview=includePreview?new SimilarityPreviewBuilder(w,h):null;
        // At most 32 MB per explicitly requested raster, no extra native
        // decode or filesystem read. Oversized originals retain ordinary
        // comparison evidence without raw position registration.
        byte[]? registration=includeRegistrationRaster&&(long)w*h<=SimilarityRegistrationRaster.MaximumPixels
            ?new byte[checked(w*h*4)]:null;
        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] shape=new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(shape.AsSpan(0,4),w);
        BinaryPrimitives.WriteInt32LittleEndian(shape.AsSpan(4,4),h);
        digest.AppendData(shape);
        int nextY=0;
        await FullResolutionDecoder.DecodePreparedAsync(prepared,MaxDecodedBytes,stripe=>
        {
            if(stripe.Y!=nextY||stripe.Width!=w||stripe.RowBytes!=w*4||stripe.Height<=0||
                stripe.Height>h-nextY||stripe.RgbaBytes.Length<checked(stripe.Height*stripe.RowBytes))
                throw new InvalidDataException("Invalid decoder stripe.");
            for(int row=0;row<stripe.Height;row++)
            {
                token.ThrowIfCancellationRequested();
                int y=stripe.Y+row;
                digest.AppendData(stripe.RgbaBytes,row*stripe.RowBytes,stripe.RowBytes);
                preview?.AddRow(y,stripe.RgbaBytes.AsSpan(row*stripe.RowBytes,stripe.RowBytes));
                if(registration is not null)
                    stripe.RgbaBytes.AsSpan(row*stripe.RowBytes,stripe.RowBytes)
                        .CopyTo(registration.AsSpan(y*w*4,w*4));
                for(int x=0;x<w;x++)
                {
                    int i=row*stripe.RowBytes+x*4;
                    double a=stripe.RgbaBytes[i+3]/255d;
                    double r=stripe.RgbaBytes[i]*a+255*(1-a);
                    double g=stripe.RgbaBytes[i+1]*a+255*(1-a);
                    double b=stripe.RgbaBytes[i+2]*a+255*(1-a);
                    double l=.2126*r+.7152*g+.0722*b;
                    int c=(y*Grid/h)*Grid+x*Grid/w;
                    gray[c]+=l;counts[c]++;
                    if(detailed is not null)
                    {
                        int j=c*4;detailed[j]+=r;detailed[j+1]+=g;detailed[j+2]+=b;detailed[j+3]+=a;
                    }
                    int d=(y*8/h)*9+x*9/w;
                    dh[d]+=l;dc[d]++;
                    if(blackGray is not null)
                    {
                        int alpha=stripe.RgbaBytes[i+3];
                        double blackLuma=l;
                        if(alpha!=255)
                        {
                            hasNonOpaque=true;
                            // Composite normalized sRGB8 onto opaque black,
                            // round each output channel to nearest byte.
                            // Match a saved opaque PNG rather than an unrounded
                            // floating-point alpha product.
                            int br=(stripe.RgbaBytes[i]*alpha+127)/255;
                            int bg=(stripe.RgbaBytes[i+1]*alpha+127)/255;
                            int bb=(stripe.RgbaBytes[i+2]*alpha+127)/255;
                            blackLuma=.2126*br+.7152*bg+.0722*bb;
                        }
                        blackGray[c]+=blackLuma;
                        blackDh![d]+=blackLuma;
                    }
                }
            }
            nextY+=stripe.Height;
        },stripeHeight:Stripe,cancellationToken:token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if(nextY!=h||counts.Any(x=>x==0)||dc.Any(x=>x==0))
            throw new InvalidDataException("Incomplete similarity raster.");
        for(int i=0;i<gray.Length;i++)
        {
            gray[i]/=counts[i];
            if(detailed is not null)
                for(int ch=0;ch<4;ch++)detailed[i*4+ch]/=counts[i];
        }
        for(int i=0;i<dh.Length;i++)dh[i]/=dc[i];
        ulong d64=0;
        for(int y=0;y<8;y++)for(int x=0;x<8;x++)
            if(dh[y*9+x+1]>dh[y*9+x])d64|=1UL<<(y*8+x);
        var fingerprint=DescribeFrequency(gray,d64);
        SimilarityFingerprint? blackFingerprint=null;
        if(hasNonOpaque&&blackGray is not null&&blackDh is not null)
        {
            for(int i=0;i<blackGray.Length;i++)blackGray[i]/=counts[i];
            for(int i=0;i<blackDh.Length;i++)blackDh[i]/=dc[i];
            ulong blackD64=0;
            for(int y=0;y<8;y++)for(int x=0;x<8;x++)
                if(blackDh[y*9+x+1]>blackDh[y*9+x])blackD64|=1UL<<(y*8+x);
            blackFingerprint=DescribeFrequency(blackGray,blackD64);
        }
        return new(SimilarityExtractionStatus.Ready,fingerprint,
            Convert.ToHexString(digest.GetHashAndReset()),w,h,"static-raster-v1",prepared.Info,
            detailed is null?null:new SimilarityRasterGrid(detailed),preview?.Finish())
            {BlackBackgroundFingerprint=blackFingerprint,
                RegistrationRaster=registration is null?null:new SimilarityRegistrationRaster(w,h,registration)};
    }

    internal static SimilarityFingerprint DescribeFrequency(double[] gray,ulong d64=0)
    {
        if(gray.Length!=Grid*Grid)throw new ArgumentException("Invalid luma grid.",nameof(gray));
        double[,] temp=new double[Grid,16],freq=new double[16,16];
        for(int y=0;y<Grid;y++)for(int k=0;k<16;k++)for(int x=0;x<Grid;x++)
            temp[y,k]+=gray[y*Grid+x]*Cos[k,x];
        for(int ky=0;ky<16;ky++)for(int kx=0;kx<16;kx++)for(int y=0;y<Grid;y++)
            freq[ky,kx]+=temp[y,kx]*Cos[ky,y];
        ulong[] Bits(int side)
        {
            double[] v=new double[side*side-1];int n=0;
            for(int y=0;y<side;y++)for(int x=0;x<side;x++)
                if(x!=0||y!=0)v[n++]=freq[y,x];
            double[] sorted=(double[])v.Clone();Array.Sort(sorted);
            double median=sorted[sorted.Length/2];
            ulong[] bits=new ulong[(v.Length+63)/64];
            for(int i=0;i<v.Length;i++)if(v[i]>median+1e-8)bits[i/64]|=1UL<<(i%64);
            return bits;
        }
        ulong[] p=Bits(16);
        return new SimilarityFingerprint(d64,Bits(8)[0],p[0],p[1],p[2],p[3]);
    }
    private static double[,] BuildCos()
    {
        var c=new double[16,Grid];
        for(int k=0;k<16;k++)for(int x=0;x<Grid;x++)
            c[k,x]=Math.Cos(Math.PI*(x+.5)*k/Grid)*Math.Sqrt((k==0?1d:2d)/Grid);
        return c;
    }
}
