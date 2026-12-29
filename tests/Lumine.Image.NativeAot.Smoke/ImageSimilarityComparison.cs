using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using Lumine.Image;

namespace Lumine.Image.SimilarityExperiment;

// Research-only. No production feature or threshold is approved by this test.
internal static class ImageSimilarityComparison
{
    private const int Side = 128, Grid = 32;
    private const long Budget = 2L * 1024 * 1024;
    private sealed record Features(string Pixels, ulong DHash, ulong P63, ulong[] P255,
        double[] Color, double[] Alpha, int Width, int Height);
    private sealed record Fixture(string Path, byte[] Rgb, int Width, int Height);
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("#843 comparison: " + detail);
    }
    private static readonly double[,] Cos = BuildCos();
    private static double[,] BuildCos()
    {
        var c = new double[16, Grid];
        for (int k = 0; k < 16; k++)
            for (int x = 0; x < Grid; x++)
                c[k,x] = Math.Cos(Math.PI*(x+.5)*k/Grid)*Math.Sqrt((k==0?1d:2d)/Grid);
        return c;
    }

    private static Fixture Make(string path, int width, int height, Func<int,int,(byte R,byte G,byte B)> sample)
    {
        var data = new byte[width*height*3];
        for (int y=0;y<height;y++) for(int x=0;x<width;x++)
        {
            var c=sample(x,y); int off=(y*width+x)*3;
            data[off]=c.R; data[off+1]=c.G; data[off+2]=c.B;
        }
        WritePng(path,width,height,data);
        return new(path,data,width,height);
    }

    private static (byte R,byte G,byte B) Pixel(Fixture f,int x,int y)
    {
        int i=(y*f.Width+x)*3;
        return (f.Rgb[i],f.Rgb[i+1],f.Rgb[i+2]);
    }
    private static (byte R,byte G,byte B) Scene(int id,int x,int y)
    {
        // Same silhouette/pose, with scene-specific background and motifs.
        // Deliberately difficult negatives use the same source with a local edit.
        int q=(x/16+3*(y/16)+id*5)%9;
        var bg=((byte)(24+q*21),(byte)(40+((q+id)%8)*22),(byte)(55+((2*q+id)%7)*24));
        int dx=x-64,dy=y-42;
        if(dx*dx+dy*dy<27*27)
        {
            if(y<29 || Math.Abs(dx)>22) return (46,34,63);
            if(y>=40 && y<44 && (x is >=48 and <55 || x is >=73 and <80)) return (20,24,33);
            if(y>=54 && y<56 && Math.Abs(dx)<7) return (130,57,65);
            return (235,186,154);
        }
        if(y>=67 && y<117 && Math.Abs(dx)<(y-47)/2) return ((byte)(56+id*13),94,147);
        return bg;
    }
    private static void WritePng(string path,int w,int h,byte[] rgb,int bands=3)
    {
        using var output=File.Create(path);
        output.Write(new byte[]{137,80,78,71,13,10,26,10});
        byte[] header=new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0,4),w);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4,4),h);
        Require(bands is 3 or 4 && rgb.Length==checked(w*h*bands),"PNG fixture shape");
        header[8]=8; header[9]=(byte)(bands==4?6:2);
        Chunk(output,"IHDR"u8,header);
        using var compressed=new MemoryStream();
        using(var z=new ZLibStream(compressed,CompressionLevel.Fastest,leaveOpen:true))
            for(int y=0;y<h;y++){z.WriteByte(0);z.Write(rgb,y*w*bands,w*bands);}
        Chunk(output,"IDAT"u8,compressed.ToArray());
        Chunk(output,"IEND"u8,ReadOnlySpan<byte>.Empty);
    }
    private static void Chunk(Stream s,ReadOnlySpan<byte> type,ReadOnlySpan<byte> data)
    {
        Span<byte> b=stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b,data.Length);s.Write(b);s.Write(type);s.Write(data);
        uint crc=0xffffffff;
        foreach(byte x in type) crc=Update(crc,x);
        foreach(byte x in data) crc=Update(crc,x);
        BinaryPrimitives.WriteUInt32BigEndian(b,~crc);s.Write(b);
    }
    private static uint Update(uint crc,byte x)
    {
        crc^=x;
        for(int i=0;i<8;i++)crc=(crc>>1)^((crc&1)!=0?0xedb88320u:0);
        return crc;
    }
    private static void WriteBmp(string path,Fixture f)
    {
        int stride=(f.Width*3+3)&~3;
        byte[] b=new byte[54+stride*f.Height];
        b[0]=66;b[1]=77;
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(2),b.Length);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(10),54);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(14),40);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(18),f.Width);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(22),f.Height);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(26),1);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(28),24);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(34),stride*f.Height);
        for(int y=0;y<f.Height;y++)for(int x=0;x<f.Width;x++)
        {
            var c=Pixel(f,x,y);int o=54+(f.Height-1-y)*stride+x*3;
            b[o]=c.B;b[o+1]=c.G;b[o+2]=c.R;
        }
        File.WriteAllBytes(path,b);
    }

    // Decode using the actual shipped source guard and normalized RGBA stripe
    // path. Accumulate small grids, never retain a full decoded source.
    // Nearest bin assignment is an experimental baseline, not final resize policy.
    private static async Task<Features> Extract(string path,Action<int>? onStripe=null, CancellationToken token=default)
    {
        var info=new FileInfo(path);
        using var prepared=await FullResolutionDecoder.PrepareAsync(
            new FullResolutionSource(path,info.Length,info.LastWriteTimeUtc.Ticks),token);
        int w=prepared.Info.Width,h=prepared.Info.Height;
        Require(w>=Grid&&h>=Grid&&prepared.Info.EstimatedRgbaBytes<=Budget,"fixture decode budget");
        double[] gray=new double[Grid*Grid],rgb=new double[Grid*Grid*3],alpha=new double[Grid*Grid];
        int[] counts=new int[Grid*Grid];
        double[] dh=new double[72];int[] dc=new int[72];
        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Shape is part of pixel equality; equal byte sequences at different
        // dimensions must not share the normalized raster digest contract.
        byte[] shape=new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(shape.AsSpan(0,4),w);
        BinaryPrimitives.WriteInt32LittleEndian(shape.AsSpan(4,4),h);
        digest.AppendData(shape);
        int nextY=0;
        await FullResolutionDecoder.DecodePreparedAsync(prepared,Budget,stripe=>
        {
            Require(stripe.Y==nextY&&stripe.Width==w&&stripe.RowBytes==w*4,"stripe shape/order");
            for(int row=0;row<stripe.Height;row++)
            {
                token.ThrowIfCancellationRequested();
                int y=stripe.Y+row;
                digest.AppendData(stripe.RgbaBytes,row*stripe.RowBytes,stripe.RowBytes);
                for(int x=0;x<w;x++)
                {
                    int i=row*stripe.RowBytes+x*4;
                    double a=stripe.RgbaBytes[i+3]/255d;
                    double r=stripe.RgbaBytes[i]*a+255*(1-a);
                    double g=stripe.RgbaBytes[i+1]*a+255*(1-a);
                    double b=stripe.RgbaBytes[i+2]*a+255*(1-a);
                    double l=.2126*r+.7152*g+.0722*b;
                    int c=(y*Grid/h)*Grid+x*Grid/w;
                    gray[c]+=l;rgb[c*3]+=r;rgb[c*3+1]+=g;rgb[c*3+2]+=b;alpha[c]+=a;counts[c]++;
                    int d=(y*8/h)*9+x*9/w;dh[d]+=l;dc[d]++;
                }
            }
            nextY+=stripe.Height;
            onStripe?.Invoke(nextY);
            token.ThrowIfCancellationRequested();
        },stripeHeight:16,cancellationToken:token);
        token.ThrowIfCancellationRequested();
        Require(nextY==h&&counts.All(x=>x>0)&&dc.All(x=>x>0),"all pixels and bins");
        for(int i=0;i<counts.Length;i++)
        {
            gray[i]/=counts[i];alpha[i]/=counts[i];
            for(int c=0;c<3;c++)rgb[i*3+c]/=counts[i];
        }
        for(int i=0;i<dh.Length;i++)dh[i]/=dc[i];
        ulong dHash=0;
        for(int y=0;y<8;y++)for(int x=0;x<8;x++)
            if(dh[y*9+x+1]>dh[y*9+x])dHash|=1UL<<(y*8+x);
        var frequency=FrequencyBits(gray);
        return new(Convert.ToHexString(digest.GetHashAndReset()),dHash,frequency.P63,frequency.P255,rgb,alpha,w,h);
    }

    private static (ulong P63,ulong[] P255) FrequencyBits(double[] gray)
    {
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
        return (Bits(8)[0],Bits(16));
    }
    private static string Hash(string path)
    {
        using var f=File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f));
    }
    private static double[] Metrics(Features a,Features b)
    {
        double sum=0,max=0,alphaMax=0,blackMax=0;
        for(int i=0;i<a.Color.Length;i+=3)
        {
            double d=(Math.Abs(a.Color[i]-b.Color[i])+Math.Abs(a.Color[i+1]-b.Color[i+1])+
                Math.Abs(a.Color[i+2]-b.Color[i+2]))/3;
            sum+=d;max=Math.Max(max,d);
            double alphaDelta=255*(a.Alpha[i/3]-b.Alpha[i/3]);
            alphaMax=Math.Max(alphaMax,Math.Abs(alphaDelta));
            // Black composite = white composite - 255*(1-alpha).
            double black=(Math.Abs(a.Color[i]-b.Color[i]+alphaDelta)+
                Math.Abs(a.Color[i+1]-b.Color[i+1]+alphaDelta)+
                Math.Abs(a.Color[i+2]-b.Color[i+2]+alphaDelta))/3;
            blackMax=Math.Max(blackMax,black);
        }
        return [BitOperations.PopCount(a.DHash^b.DHash),BitOperations.PopCount(a.P63^b.P63),
            a.P255.Zip(b.P255,(x,y)=>BitOperations.PopCount(x^y)).Sum(),sum/(a.Color.Length/3),max,alphaMax,blackMax];
    }
    private static void Log(string label,List<double[]> rows)
    {
        string Stats(int col)
        {
            double[] a=rows.Select(x=>x[col]).Order().ToArray();
            return FormattableString.Invariant($"{a[(a.Length-1)/2]:F3}/{a[(int)Math.Ceiling(.95*a.Length)-1]:F3}/{a[^1]:F3}");
        }
        Console.WriteLine($"[similarity-843-fixture] {label} n={rows.Count} median/p95/max d64={Stats(0)} p63={Stats(1)} p255={Stats(2)} color={Stats(3)} local_max={Stats(4)} alpha_max={Stats(5)} black_local_max={Stats(6)}");
    }
    internal static async Task Run(string root)
    {
        string dir=Path.Combine(root,"similarity-843");Directory.CreateDirectory(dir);
        var results=new Dictionary<string,List<double[]>>(StringComparer.Ordinal);
        void Add(string name,Features a,Features b)
        {
            if(!results.TryGetValue(name,out var list))results[name]=list=[];
            list.Add(Metrics(a,b));
        }
        var originals=new List<Features>();
        var sw=Stopwatch.StartNew();
        for(int id=0;id<8;id++)
        {
            string Name(string label,string extension=".png")=>Path.Combine(dir,$"{id}-{label}{extension}");
            var source=Make(Name("base"),Side,Side,(x,y)=>Scene(id,x,y));
            var a=await Extract(source.Path);originals.Add(a);
            string copy=Name("copy");File.Copy(source.Path,copy);
            string bmp=Name("same",".bmp");WriteBmp(bmp,source);
            var b=await Extract(bmp);
            Require(Hash(source.Path)==Hash(copy)&&Hash(source.Path)!=Hash(bmp)&&a.Pixels==b.Pixels,
                "same bytes vs same decoded pixels in different containers");
            Require(Metrics(a,b).All(x=>x==0),"identical pixels identical features");
            Require(a.Pixels==(await Extract(copy)).Pixels,"repeat deterministic");
            var resize=Make(Name("resize"),Side*2,Side*2,(x,y)=>Pixel(source,x/2,y/2));
            var enlarged=await Extract(resize.Path);
            Require(a.Pixels!=enlarged.Pixels&&a.Width!=enlarged.Width,"resize not exact pixel equality");
            // Grid-aligned nearest-neighbor enlargement has the same normalized samples.
            // The 9-column dHash grid is not aligned to the 128-pixel
            // source, so nearest-neighbor enlargement can split a source
            // pixel across a bin boundary. Record dHash rather than
            // requiring it to match. The divisible 32-grid is exact.
            Require(Metrics(a,enlarged).Skip(1).All(x=>x==0),"aligned 32-grid resize feature parity");
            Add("resize",a,enlarged);
            var eye=Make(Name("eye"),Side,Side,(x,y)=>x>=48&&x<55&&y>=40&&y<44
                ? ((byte)75,(byte)130,(byte)185):Pixel(source,x,y));
            var edit=await Extract(eye.Path);
            Require(a.Pixels!=edit.Pixels&&Metrics(a,edit)[4]>0,"meaningful local edit not equality");
            Add("hard_negative_eye",a,edit);
            var color=Make(Name("color"),Side,Side,(x,y)=>{var c=Pixel(source,x,y);return(c.B,c.G,c.R);});
            Add("hard_negative_color",a,await Extract(color.Path));
            var crop=Make(Name("crop"),96,96,(x,y)=>Pixel(source,x+16,y+16));
            Add("crop",a,await Extract(crop.Path));
            var flip=Make(Name("flip"),Side,Side,(x,y)=>Pixel(source,Side-1-x,y));
            Add("flip",a,await Extract(flip.Path));
            string jpeg=Name("reencode",".jpg");
            using(var image=NetVips.Image.NewFromFile(source.Path))image.Jpegsave(jpeg,q:55);
            Add("jpeg55",a,await Extract(jpeg));
        }
        for(int i=0;i<originals.Count;i++)for(int j=0;j<i;j++)Add("same_composition_other_scene",originals[i],originals[j]);
        foreach(var kv in results)Log(kv.Key,kv.Value);
        Console.WriteLine(FormattableString.Invariant($"[similarity-843-decoder] fixtures=8 elapsed_ms={sw.Elapsed.TotalMilliseconds:F3} includes_generate_encode_decode_features=true"));
        using(var cancel=new CancellationTokenSource())
        {
            cancel.Cancel();
            try{_ = await Extract(Path.Combine(dir,"0-base.png"),token: cancel.Token);throw new InvalidOperationException("pre-cancel ignored");}
            catch(OperationCanceledException) when(cancel.IsCancellationRequested){}
        }
        await CompareSourceContracts(dir);
        await CompareDerivatives(dir);
        ExactByteComparison.Run(dir);
        SimilarityCandidateContractSmoke.Run();
        await CompareProductExtractor(dir);
        await CompareProductLocalDifferences(dir);
        await ComparePreviewRaster(dir);
        await CompareProductGeometry(dir);
        await CompareGeometrySearch(dir);
        CompareIndex();
        Console.WriteLine("[similarity-843-suite] PASS stable decoder fixtures, byte/pixel distinction, deterministic features, cancellation and exact Hamming parity");
    }


    private static async Task CompareSourceContracts(string dir)
    {
        string PathFor(string name)=>Path.Combine(dir,name);
        byte[] Rgba(Func<int,int,(byte R,byte G,byte B,byte A)> sample)
        {
            byte[] data=new byte[Side*Side*4];
            for(int y=0;y<Side;y++)for(int x=0;x<Side;x++)
            {
                var p=sample(x,y);int i=(y*Side+x)*4;
                data[i]=p.R;data[i+1]=p.G;data[i+2]=p.B;data[i+3]=p.A;
            }
            return data;
        }
        // White on a transparent surface and opaque white are visually
        // identical on a white canvas, not interchangeable artwork.
        string transparent=PathFor("transparent.png"),opaque=PathFor("opaque.png"),hidden=PathFor("hidden.png");
        WritePng(transparent,Side,Side,Rgba((x,y)=>(255,255,255,(byte)(x<64?0:255))),4);
        WritePng(opaque,Side,Side,Rgba((x,y)=>(255,255,255,255)),4);
        WritePng(hidden,Side,Side,Rgba((x,y)=>x<64?((byte)12,(byte)80,(byte)140,(byte)0):((byte)255,(byte)255,(byte)255,(byte)255)),4);
        var a=await Extract(transparent);var b=await Extract(opaque);var h=await Extract(hidden);
        var difference=Metrics(a,b);
        Require(a.Pixels!=b.Pixels&&difference[3]==0&&difference[4]==0&&
            difference[5]==255&&difference[6]==255,"alpha differs despite identical white composite");
        Require(Hash(transparent)!=Hash(hidden)&&Metrics(a,h).All(x=>x==0),
            "hidden RGB differs in encoded bytes, visible composites and alpha equal");
        Log("alpha_white_collision",[difference]);
        Log("hidden_rgb",[Metrics(a,h)]);
        Console.WriteLine($"[similarity-843-alpha] PASS white composite collision distinguished; hidden_normalized_pixels_equal={a.Pixels==h.Pixels}");

        // Inject a valid EXIF orientation=6 into a JPEG without reencoding.
        // Compare the actual oriented RGBA bytes with an independent 90-degree
        // clockwise permutation of the exact same decoded JPEG samples.
        var raw=Make(PathFor("orientation-source.png"),128,96,(x,y)=>Scene(0,x,y));
        string jpeg=PathFor("orientation-plain.jpg"),rotated=PathFor("orientation-exif6.jpg");
        using(var image=NetVips.Image.NewFromFile(raw.Path))
            image.Jpegsave(jpeg,q:95,keep:NetVips.Enums.ForeignKeep.None);
        byte[] encoded=File.ReadAllBytes(jpeg);
        Require(encoded.Length>2&&encoded[0]==255&&encoded[1]==216,"JPEG SOI");
        byte[] exif=[255,225,0,34,69,120,105,102,0,0,
            73,73,42,0,8,0,0,0,1,0,18,1,3,0,1,0,0,0,6,0,0,0,0,0,0,0];
        using(var output=File.Create(rotated))
        {output.Write(encoded,0,2);output.Write(exif);output.Write(encoded,2,encoded.Length-2);}
        async Task<(int W,int H,byte[] Pixels)> ReadRaster(string path)
        {
            var f=new FileInfo(path);
            using var prepared=await FullResolutionDecoder.PrepareAsync(new FullResolutionSource(path,f.Length,f.LastWriteTimeUtc.Ticks));
            int w=prepared.Info.Width,height=prepared.Info.Height;
            Require(prepared.Info.EstimatedRgbaBytes<=Budget,"orientation fixture budget");
            byte[] pixels=new byte[checked(w*height*4)];int next=0;
            await FullResolutionDecoder.DecodePreparedAsync(prepared,Budget,stripe=>
            {
                Require(stripe.Y==next&&stripe.Width==w&&stripe.RowBytes==w*4,"orientation stripe order");
                Array.Copy(stripe.RgbaBytes,0,pixels,stripe.Y*w*4,stripe.Height*w*4);
                next+=stripe.Height;
            });
            Require(next==height,"orientation complete raster");
            return(w,height,pixels);
        }
        var original=await ReadRaster(jpeg);var turned=await ReadRaster(rotated);
        Require(original.W==128&&original.H==96&&turned.W==96&&turned.H==128,"EXIF dimensions");
        byte[] expected=new byte[original.Pixels.Length];
        for(int y=0;y<original.H;y++)for(int x=0;x<original.W;x++)
            Array.Copy(original.Pixels,(y*original.W+x)*4,expected,(x*turned.W+(original.H-1-y))*4,4);
        Require(turned.Pixels.SequenceEqual(expected),"actual EXIF normalization matches independent pixel rotation");
        Require((await Extract(jpeg)).Pixels!=(await Extract(rotated)).Pixels,"orientation changes shape-bound digest");
        Console.WriteLine("[similarity-843-orientation] PASS actual EXIF6 rotation and shape-bound normalized digest");

        // Existing production color management is used; lossy gamut/rounding
        // changes are measured rather than asserted to be equal.
        string srgb=PathFor("profile-srgb.png"),p3=PathFor("profile-p3.png");
        using(var input=NetVips.Image.NewFromFile(raw.Path))
        {
            input.Pngsave(srgb,keep:NetVips.Enums.ForeignKeep.None);
            using var converted=input.IccTransform("p3",inputProfile:"srgb");
            converted.Pngsave(p3,keep:NetVips.Enums.ForeignKeep.Icc);
        }
        Log("icc_p3_roundtrip",[Metrics(await Extract(srgb),await Extract(p3))]);

        // Verify real decoder budget/guard and mid-stripe cancellation, not
        // just our experimental fixture size check.
        var stat=new FileInfo(raw.Path);
        var source=new FullResolutionSource(raw.Path,stat.Length,stat.LastWriteTimeUtc.Ticks);
        using(var prepared=await FullResolutionDecoder.PrepareAsync(source))
        {
            int rows=0;
            try
            {
                await FullResolutionDecoder.DecodePreparedAsync(prepared,1024,s=>rows+=s.Height);
                throw new InvalidOperationException("decoder budget ignored");
            }
            catch(FullResolutionBudgetExceededException){Require(rows==0,"budget rejection before rows");}
        }
        try
        {
            using var stale=await FullResolutionDecoder.PrepareAsync(source with{FileSize=source.FileSize+1});
            throw new InvalidOperationException("stale size accepted");
        }
        catch(FullResolutionSourceChangedException){}
        using(var stop=new CancellationTokenSource())
        {
            int rows=0;
            try
            {
                _=await Extract(raw.Path,token: stop.Token,onStripe: n=>{rows=n;stop.Cancel();});
                throw new InvalidOperationException("mid-decode cancellation ignored");
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested)
            {Require(rows>0&&rows<raw.Height,"cancellation after actual partial stripe");}
        }
        Require((await Extract(raw.Path)).Width==raw.Width,"retry after cancel");
        Console.WriteLine("[similarity-843-source] PASS real decoder budget, stale size rejection, mid-stripe cancellation and retry");
    }


    // Explicit derivative-mode research. Use only a previously decoded RGB
    // grid, not eight additional native decodes or persisted variant hashes.
    // These are hypothesis labels, never an assertion of parentage/equality.
    private sealed record Variant(string Label, ulong P63, ulong[] P255, double[] Rgb);

    private static Variant Describe(string label,double[] rgb)
    {
        double[] gray=new double[Grid*Grid];
        for(int i=0;i<gray.Length;i++)gray[i]=.2126*rgb[3*i]+.7152*rgb[3*i+1]+.0722*rgb[3*i+2];
        var bits=FrequencyBits(gray);
        return new(label,bits.P63,bits.P255,rgb);
    }
    private static (int X,int Y) MapSquare(int x,int y,int side,int turn,bool mirror)
    {
        // Output coordinates -> input coordinates. Mirror output horizontally
        // after clockwise quarter-turn. This is the complete 8-element D4 set.
        if(mirror)x=side-1-x;
        return turn switch
        {
            0=>(x,y),1=>(y,side-1-x),2=>(side-1-x,side-1-y),3=>(side-1-y,x),
            _=>throw new ArgumentOutOfRangeException(nameof(turn))
        };
    }
    private static Variant Transform(double[] source,int turn,bool mirror)
    {
        double[] rgb=new double[source.Length];
        for(int y=0;y<Grid;y++)for(int x=0;x<Grid;x++)
        {
            var p=MapSquare(x,y,Grid,turn,mirror);
            Array.Copy(source,(p.Y*Grid+p.X)*3,rgb,(y*Grid+x)*3,3);
        }
        return Describe($"r{turn*90}-mirror{mirror}",rgb);
    }
    // Area-average a rectangular subset of the coarse source grid. This
    // cannot reconstruct within-cell detail lost during original downsampling.
    private static Variant CropGrid(double[] source,int left,int top,int side)
    {
        Require(left>=0&&top>=0&&side>0&&left+side<=Grid&&top+side<=Grid,"crop grid bounds");
        var rgb=new double[Grid*Grid*3];
        double step=side/(double)Grid;
        for(int y=0;y<Grid;y++)for(int x=0;x<Grid;x++)
        {
            double x0=left+x*step,x1=left+(x+1)*step,y0=top+y*step,y1=top+(y+1)*step;
            for(int sy=(int)Math.Floor(y0);sy<Math.Ceiling(y1);sy++)
            for(int sx=(int)Math.Floor(x0);sx<Math.Ceiling(x1);sx++)
            {
                double area=Math.Max(0,Math.Min(x1,sx+1)-Math.Max(x0,sx))*
                    Math.Max(0,Math.Min(y1,sy+1)-Math.Max(y0,sy));
                if(area<=0)continue;
                for(int ch=0;ch<3;ch++)rgb[(y*Grid+x)*3+ch]+=source[(sy*Grid+sx)*3+ch]*area/(step*step);
            }
        }
        return Describe($"crop-{left}-{top}-{side}",rgb);
    }
    private static double[] VariantMetrics(Variant a,Variant b)
    {
        double mean=0,max=0;
        for(int i=0;i<a.Rgb.Length;i+=3)
        {
            double d=(Math.Abs(a.Rgb[i]-b.Rgb[i])+Math.Abs(a.Rgb[i+1]-b.Rgb[i+1])+Math.Abs(a.Rgb[i+2]-b.Rgb[i+2]))/3;
            mean+=d;max=Math.Max(max,d);
        }
        return [BitOperations.PopCount(a.P63^b.P63),
            a.P255.Zip(b.P255,(x,y)=>BitOperations.PopCount(x^y)).Sum(),mean/(Grid*Grid),max];
    }
    private static (Variant Variant,double[] Metrics) Best(IReadOnlyList<Variant> variants,Variant query)
    {
        // Rank by the p63 candidate distance, p255 for ties, then grid mean;
        // stable hypothesis label is only a final tie-break, not proof.
        return variants.Select(v=>(Variant:v,Metrics:VariantMetrics(v,query)))
            .OrderBy(x=>x.Metrics[0]).ThenBy(x=>x.Metrics[1]).ThenBy(x=>x.Metrics[2])
            .ThenBy(x=>x.Variant.Label,StringComparer.Ordinal).First();
    }
    private static async Task CompareDerivatives(string dir)
    {
        var originals=new List<(Variant Plain,Variant[] D4,Variant[] Crops)>();
        var rotatedStats=new List<double[]>();var cropStats=new List<double[]>();
        double variantMs=0;
        int transforms=0,crops=0;
        for(int id=0;id<8;id++)
        {
            var source=Make(Path.Combine(dir,$"derivative-{id}.png"),Side,Side,(x,y)=>Scene(id,x,y));
            var a=await Extract(source.Path);
            var plain=Describe("plain",a.Color);
            var watch=Stopwatch.StartNew();
            var d4=new List<Variant>();var regions=new List<Variant>();
            for(int turn=0;turn<4;turn++)foreach(bool mirror in new[]{false,true})
                d4.Add(Transform(a.Color,turn,mirror));
            // Fixed 75% windows; no general arbitrary-crop recall claim.
            foreach(int top in new[]{0,4,8})foreach(int left in new[]{0,4,8})
                regions.Add(CropGrid(a.Color,left,top,24));
            variantMs+=watch.Elapsed.TotalMilliseconds;
            originals.Add((plain,d4.ToArray(),regions.ToArray()));
            for(int turn=0;turn<4;turn++)foreach(bool mirror in new[]{false,true})
            {
                var t=Make(Path.Combine(dir,$"derivative-{id}-r{turn}-{mirror}.png"),Side,Side,
                    (x,y)=>
                    {
                        // Independent fixture geometry: rotate input coordinates
                        // forward, with the inverse written explicitly here.
                        int u=mirror?Side-1-x:x;
                        return turn switch
                        {
                            0=>Pixel(source,u,y),
                            1=>Pixel(source,y,Side-1-u),
                            2=>Pixel(source,Side-1-u,Side-1-y),
                            _=>Pixel(source,Side-1-y,u)
                        };
                    });
                var q=Describe("query",(await Extract(t.Path)).Color);
                var match=d4.Single(v=>v.Label==$"r{turn*90}-mirror{mirror}");
                Require(match.Rgb.SequenceEqual(q.Rgb),"D4 coarse-grid geometric parity");
                var best=Best(d4,q);
                Require(best.Metrics.All(v=>v==0),"D4 exact transformed-grid candidate parity");
                var baseline=VariantMetrics(plain,q);
                rotatedStats.Add([baseline[0],best.Metrics[0],baseline[1],best.Metrics[1],baseline[2],best.Metrics[2]]);
                transforms++;
            }
            // Center, corners, and an off-grid crop not represented exactly by
            // any fixed-window hypothesis. Report failures as well as successes.
            foreach(var pos in new[]{(X:16,Y:16),(X:0,Y:0),(X:32,Y:32),(X:7,Y:23)})
            {
                var t=Make(Path.Combine(dir,$"derivative-{id}-crop-{pos.X}-{pos.Y}.png"),96,96,
                    (x,y)=>Pixel(source,x+pos.X,y+pos.Y));
                var q=Describe("query",(await Extract(t.Path)).Color);
                var baseline=VariantMetrics(plain,q);var best=Best(regions,q);
                cropStats.Add([baseline[0],best.Metrics[0],baseline[1],best.Metrics[1],baseline[2],best.Metrics[2]]);
                Console.WriteLine(FormattableString.Invariant($"[similarity-843-crop] fixture={id} x={pos.X} y={pos.Y} best={best.Variant.Label} p63_plain={baseline[0]:F0} p63_best={best.Metrics[0]:F0} p255_plain={baseline[1]:F0} p255_best={best.Metrics[1]:F0} mean_plain={baseline[2]:F3} mean_best={best.Metrics[2]:F3}"));
                crops++;
            }
        }
        // Additional hypotheses can reduce unrelated-image distances too.
        // Measure the same-silhouette negatives rather than assuming recall
        // improvements are free of precision cost.
        var negatives=new List<double[]>();
        for(int i=0;i<originals.Count;i++)for(int j=0;j<originals.Count;j++)
        {
            if(i==j)continue;
            var a=originals[i];var q=originals[j].Plain;
            var baseline=VariantMetrics(a.Plain,q);
            var best=Best(a.D4.Concat(a.Crops).ToArray(),q).Metrics;
            negatives.Add([baseline[0],best[0],baseline[1],best[1],baseline[2],best[2]]);
        }
        static void Summary(string label,List<double[]> rows)
        {
            string Stat(int col)
            {
                double[] a=rows.Select(x=>x[col]).Order().ToArray();
                return FormattableString.Invariant($"{a[0]:F3}/{a[(a.Length-1)/2]:F3}/{a[(int)Math.Ceiling(.95*a.Length)-1]:F3}");
            }
            Console.WriteLine($"[similarity-843-derivative] {label} n={rows.Count} min/median/p95 p63_plain={Stat(0)} p63_best={Stat(1)} p255_plain={Stat(2)} p255_best={Stat(3)} mean_plain={Stat(4)} mean_best={Stat(5)} within6_plain={rows.Count(x=>x[0]<=6)} within6_best={rows.Count(x=>x[1]<=6)}");
        }
        Summary("d4",rotatedStats);Summary("crop",cropStats);Summary("negative",negatives);
        Require(transforms==64&&crops==32&&negatives.Count==56,"derivative fixture coverage");
        Console.WriteLine(FormattableString.Invariant($"[similarity-843-derivative] PASS transforms={transforms} crops_measured={crops} negative_pairs={negatives.Count} variants=17 compute_ms_total={variantMs:F3} includes_grid_and_dct_excludes_decode=true"));
    }


    private static async Task CompareProductExtractor(string dir)
    {
        // Compare exact production output against the independently retained
        // research implementation, not a second invocation of the same code.
        for(int i=0;i<8;i++)
        {
            string path=Path.Combine(dir,$"product-extractor-{i}.png");
            var fixture=Make(path,Side,Side,(x,y)=>Scene(i,x,y));
            var reference=await Extract(path);
            var stat=new FileInfo(path);
            var identity=Lumine.Core.FileSourceIdentityProbe.Read(path);
            Require(identity.IsFastIdentity,"fixture requires fast identity");
            var source=new FullResolutionSource(path,stat.Length,stat.LastWriteTimeUtc.Ticks,identity.Value);
            bool published=false;
            var result=await Lumine.Image.Similarity.SimilarityImageExtractor.ExtractAndPublishAsync(source,
                async (value,token)=>
                {
                    await Task.Yield();
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var writer=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);
                        throw new InvalidOperationException("publication guard released");
                    }
                    catch(IOException){}
                    published=true;
                    return value;
                });
            Require(published&&result.Status==Lumine.Image.Similarity.SimilarityExtractionStatus.Ready&&
                result.Fingerprint is { } fp&&fp.D64==reference.DHash&&fp.P63==reference.P63&&
                new[]{fp.P255A,fp.P255B,fp.P255C,fp.P255D}.SequenceEqual(reference.P255)&&
                result.RasterSha256==reference.Pixels&&result.Width==reference.Width&&result.Height==reference.Height,
                "production descriptor and raster digest parity");
        }
        // The supported BMP fallback must produce identical descriptors
        // and normalized raster digest for the same source pixels.
        string bmpPath=Path.Combine(dir,"product-extractor-bmp.bmp");
        var bmpFixture=Make(Path.Combine(dir,"product-extractor-bmp-source.png"),Side,Side,(x,y)=>Scene(3,x,y));
        WriteBmp(bmpPath,bmpFixture);
        var bmpRef=await Extract(bmpFixture.Path);
        var bmpStat=new FileInfo(bmpPath);
        var bmpSource=new FullResolutionSource(bmpPath,bmpStat.Length,bmpStat.LastWriteTimeUtc.Ticks,
            Lumine.Core.FileSourceIdentityProbe.Read(bmpPath).Value);
        var bmpResult=await Lumine.Image.Similarity.SimilarityImageExtractor.ExtractAndPublishAsync(
            bmpSource,(x,_)=>Task.FromResult(x));
        Require(bmpResult.Status==Lumine.Image.Similarity.SimilarityExtractionStatus.Ready&&
            bmpResult.Fingerprint is { } bmpFp&&bmpFp.D64==bmpRef.DHash&&bmpFp.P63==bmpRef.P63&&
            new[]{bmpFp.P255A,bmpFp.P255B,bmpFp.P255C,bmpFp.P255D}.SequenceEqual(bmpRef.P255)&&
            bmpResult.RasterSha256==bmpRef.Pixels,"product BMP/PNG raster and descriptor parity");
        string apng=Path.Combine(dir,"product-extractor-apng.png");
        byte[] original=File.ReadAllBytes(Path.Combine(dir,"product-extractor-0.png"));
        using(var stream=File.Create(apng))
        {
            // Insert a CRC-valid animation control chunk. This is a framing
            // rejection fixture, not a complete playable APNG animation.
            stream.Write(original,0,33);
            byte[] control=new byte[8];BinaryPrimitives.WriteUInt32BigEndian(control,2);
            Chunk(stream,"acTL"u8,control);
            stream.Write(original,33,original.Length-33);
        }
        FullResolutionSource Source(string path)
        {
            var s=new FileInfo(path);
            return new(path,s.Length,s.LastWriteTimeUtc.Ticks,Lumine.Core.FileSourceIdentityProbe.Read(path).Value);
        }
        var animation=await Lumine.Image.Similarity.SimilarityImageExtractor.ExtractAndPublishAsync(Source(apng),(x,_)=>Task.FromResult(x));
        Require(animation.Status==Lumine.Image.Similarity.SimilarityExtractionStatus.Unsupported&&
            animation.Fingerprint is null&&animation.Reason=="animated-png","APNG first-frame rejection");
        string jpeg=Path.Combine(dir,"0-reencode.jpg");

        // Baseline + progressive JPEG, EXIF orientation, and independent
        // Pillow-generated static / actual two-frame WebP fixtures.
        string progressive=Path.Combine(dir,"product-progressive.jpg");
        string webp=Path.Combine(dir,"product-static.webp");
        string animatedWebp=Path.Combine(dir,"product-animated.webp");
        File.WriteAllBytes(progressive,Convert.FromBase64String("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wgARCABAAEADASIAAhEBAxEB/8QAGwABAAIDAQEAAAAAAAAAAAAAAAMGAQIFBwT/xAAYAQADAQEAAAAAAAAAAAAAAAACAwQFAf/aAAwDAQACEAMQAAABr7sWog89ehFM89WGvWzAwOxaqrasfRGJKK/XutxdqGRjNMvYtVG+/PrtVT24gUxipqaGRku4bntdnCgT4XZHKHN//8QAIRAAAAUEAgMAAAAAAAAAAAAAAQIDBRAABCA0FTAREjH/2gAIAQEAAQUC6G3Yl0wbdiXTBt2IEfAOFwmqb2lt2IcbkTKYILmQPyS1cktRzCdSQ+SISAdX/8QAIREAAgICAgEFAAAAAAAAAAAAAQIAAxARBBIxFCEyUWH/2gAIAQMBAT8Bro7rvc9J+yxOjdccb4YupdnJAhBHmU3Kq6MrtVz7Y5SjrvCsVOxBy/sSy02eZ//EACARAAAGAwADAQAAAAAAAAAAAAABAgMEEBESExQxM2L/2gAIAQIBAT8Bel81a4Hn/kNOdEbVN+tRj1aIjqTGW4vJBqMpB5VSPdGWRzBJwP/EACYQAAECAwcFAQAAAAAAAAAAAAIBEQAgcgMQEjEygZETISIwQGH/2gAIAQEABj8C9BUyWW8hUyWW8hU3uuUCgK+F5Cpv6Ir4pn+rLiFnZu8aQ4jSHEES5qr/AC//xAAlEAABAgMIAwEAAAAAAAAAAAABABEQILEhMDFBYXGh8IHR8VH/2gAIAQEAAT8huOdqJOnxJztRJ0+JOdqIgMQAA5JyWaPhGHbFsQIMOdqIkWj/AEsrHBAuERDMkPsva+y9poJ0Ta3E5umaBDtOw/I//9oADAMBAAIAAwAAABAsEEGoIwGxgOUEOYL/xAAeEQACAgICAwAAAAAAAAAAAAABEQAQQeEhMYGx8P/aAAgBAwEBPxDHXjc+VuMGar2muCJqFUCMychIKmCfYNDffArJDz4AYn//xAAgEQABBAIBBQAAAAAAAAAAAAABABARITFx4UGBsdHw/9oACAECAQE/EOtvfhfU8KIjE+4bJoMKim/JQIOFReIUb9bYzRgBBRtRQsV//8QAIRABAAEDBAIDAAAAAAAAAAAAAREAITEQIEFRcZFAYYH/2gAIAQEAAT8Q+WrVWqtL6koAZV4KmvYjZqEDz9i1yFoE3s81hX82q45keLshRuWWtYzgjQVSMNRb7pPKkFSFHhOjV06I0DWAqbe9hjydkeTClKEh0VFt2oIAMG1BISSgGQD41//Z"));
        File.WriteAllBytes(webp,Convert.FromBase64String("UklGRo4AAABXRUJQVlA4TIEAAAAvP8APABcgEEhDFIFst0AggQ1zi4nEgonSMPLX6Zn/oMUPjiPbbZuvHO5sglWgBAWgSKlNAV/B8RjR/wmwz7/t/v+nwcRlAEqVAITJOCoxOhNROkLAj3Kgl43BdFkZyCu4xeOaYLosBXqZBRYXjhCNMxHJUcIKAGJsAqCUNZjsIwMA"));
        File.WriteAllBytes(animatedWebp,Convert.FromBase64String("UklGRsQBAABXRUJQVlA4WAoAAAASAAAAPwAAPwAAQU5JTQYAAAAAAAAAAABBTk1GxgAAAAAAAAAAAD8AAD8AAGQAAAJWUDhMrgAAAC8/wA8AFyAQSOxynWY9gUBiks14OwsEEqAExxxp/oPeGriqbVtVJhaBPkTQpxFIxrgtn5yDy2dE/xW2bduou066+wQAAAAAAAAAAAAAAAAAAACAaymllFL+P/bVJudSVdUipa6qajsjllOR0E8M8kRsT82EqprFiaDMhbsIlnPDuwiec8fnEw77/HT2cd93s4vndpt4u8m5R8foGQ2jZRSCkjXn7awIZSYP+kd+e0FOTUbKAAAAAgAABAAANgAAMAAAZAAAAFZQOEyxAAAALzYADBAfIBAg1HlVY08gQChxI8+zQIDwY1CmpPkPgPbWguPattXkJsHnNEETUIJrNRQBc7dXRUpKAZ7ci9swov8K3DZqwuY2/GI4Go1GIyBJkiRp/xkcbH6NlZm5vnIxs1YoZOt1DgWNQMjO16+tQM2WJAHCu9iTJhDcxZksAf9ldIrnbT7GWursFpRvsZD3oV9ybgF5V/lANmRLgBVZE2CBSPIjwed8oWtZczFVXcgBAA=="));
        foreach(string supported in new[]{jpeg,progressive,Path.Combine(dir,"orientation-exif6.jpg"),webp})
        {
            var reference=await Extract(supported);
            var actual=await Lumine.Image.Similarity.SimilarityImageExtractor.ExtractAndPublishAsync(
                Source(supported),(x,_)=>Task.FromResult(x));
            Require(actual.Status==Lumine.Image.Similarity.SimilarityExtractionStatus.Ready&&
                actual.Fingerprint is {} fp&&fp.D64==reference.DHash&&fp.P63==reference.P63&&
                new[]{fp.P255A,fp.P255B,fp.P255C,fp.P255D}.SequenceEqual(reference.P255)&&
                actual.RasterSha256==reference.Pixels&&actual.Width==reference.Width&&actual.Height==reference.Height,
                "JPEG/WebP reference parity");
        }
        byte[] j=File.ReadAllBytes(jpeg);
        string multi=Path.Combine(dir,"product-multi.jpg"),trailing=Path.Combine(dir,"product-trailing.jpg");
        using(var output=File.Create(multi))
        {
            output.Write(j,0,2);
            // MPF signature-only rejection fixture, not a playable MPO.
            output.Write(new byte[]{255,226,0,6,77,80,70,0});
            output.Write(j,2,j.Length-2);
        }
        using(var output=File.Create(trailing)){output.Write(j);output.Write(j);}
        foreach(var pair in new[]{(animatedWebp,"animated-webp"),(multi,"multi-picture-jpeg"),(trailing,"jpeg-trailing-data")})
        {
            var rejected=await Lumine.Image.Similarity.SimilarityImageExtractor.ExtractAndPublishAsync(
                Source(pair.Item1),(x,_)=>Task.FromResult(x));
            Require(rejected.Status==Lumine.Image.Similarity.SimilarityExtractionStatus.Unsupported&&
                rejected.Fingerprint is null&&rejected.Reason==pair.Item2,"multi-image or trailing data rejected");
        }
        Console.WriteLine("[similarity-843-static-formats] PASS baseline/progressive/EXIF JPEG, static WebP, actual animated WebP, MPF and concatenated JPEG rejection");
        var stale=Source(Path.Combine(dir,"product-extractor-0.png"));
        bool called=false;
        try
        {
            _=await Lumine.Image.Similarity.SimilarityImageExtractor.ExtractAndPublishAsync(stale with{FileSize=stale.FileSize+1},
                (x,_)=>{called=true;return Task.FromResult(x);});
            throw new InvalidOperationException("stale source published");
        }
        catch(IOException){Require(!called,"no stale publication");}
        using(var stop=new CancellationTokenSource())
        {
            stop.Cancel();
            try
            {
                _=await Lumine.Image.Similarity.SimilarityImageExtractor.ExtractAndPublishAsync(stale,
                    (x,_)=>{called=true;return Task.FromResult(x);},token: stop.Token);
                throw new InvalidOperationException("pre-cancel published");
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested){Require(!called,"no cancelled publication");}
        }
        Require(File.ReadAllBytes(stale.SourcePath).SequenceEqual(original),"source bytes unchanged");
        Console.WriteLine("[similarity-843-product-extractor] PASS static PNG/BMP/JPEG/WebP parity, publication guard, multi-image rejection, stale/cancel and source preservation");
    }

    private static async Task CompareProductLocalDifferences(string dir)
    {
        async Task<Lumine.Image.Similarity.SimilarityExtractionResult> Detailed(string name)
        {
            string path=Path.Combine(dir,name);var f=new FileInfo(path);
            var identity=Lumine.Core.FileSourceIdentityProbe.Read(path);
            return await Lumine.Image.Similarity.SimilarityImageExtractor.ExtractAndPublishAsync(
                new FullResolutionSource(path,f.Length,f.LastWriteTimeUtc.Ticks,identity.Value),
                (value,_)=>Task.FromResult(value),includeDetailedGrid:true);
        }
        var a=await Detailed("0-base.png");
        foreach(string name in new[]{"0-copy.png","0-same.bmp","0-eye.png","0-color.png","0-resize.png","0-reencode.jpg"})
        {
            var b=await Detailed(name);
            var evidence=Lumine.Image.Similarity.SimilarityVisualComparer.Compare(a,b);
            var expected=Metrics(await Extract(Path.Combine(dir,"0-base.png")),await Extract(Path.Combine(dir,name)));
            var local=evidence.Local;
            double[] actual=[evidence.Distances.D64,evidence.Distances.P63,evidence.Distances.P255,
                local.MeanWhiteRgb,local.MaxWhiteRgb,local.MaxAlpha,local.MaxBlackRgb];
            Require(actual.Zip(expected,(x,y)=>Math.Abs(x-y)<1e-8).All(x=>x),"production local evidence independent reference parity");
            Require(local.TopFourMeanWhiteRgb>=local.MeanWhiteRgb-1e-8&&local.TopFourMeanWhiteRgb<=local.MaxWhiteRgb+1e-8,
                "top-four difference bounds");
            if(name is "0-copy.png" or "0-same.bmp")
                Require(evidence.NormalizedRasterDigestMatches&&local.MaxWhiteRgb==0,"equal raster");
            if(name=="0-eye.png")Require(!evidence.NormalizedRasterDigestMatches&&local.MaxWhiteRgb>0,"eye edit visible");
            if(name=="0-color.png")Require(local.MeanWhiteRgb>0,"recolor visible");
            if(name=="0-resize.png")Require(!evidence.NormalizedRasterDigestMatches&&local.MaxWhiteRgb==0,"coarse resize not raster equality");
            Console.WriteLine(FormattableString.Invariant($"[similarity-843-product-local] fixture={name} mean={local.MeanWhiteRgb:F3} max={local.MaxWhiteRgb:F3} top4={local.TopFourMeanWhiteRgb:F3} alpha={local.MaxAlpha:F3} black={local.MaxBlackRgb:F3}"));
        }
        var transparent=await Detailed("transparent.png");
        var opaque=await Detailed("opaque.png");
        var hidden=await Detailed("hidden.png");
        var alpha=Lumine.Image.Similarity.SimilarityVisualComparer.Compare(transparent,opaque);
        Require(alpha.Local.MaxWhiteRgb==0&&alpha.Local.MaxAlpha==255&&alpha.Local.MaxBlackRgb==255&&
            !alpha.NormalizedRasterDigestMatches,"white composite collision distinguished");
        var invisible=Lumine.Image.Similarity.SimilarityVisualComparer.Compare(transparent,hidden);
        Require(invisible.Local.MaxWhiteRgb==0&&invisible.Local.MaxAlpha==0&&invisible.Local.MaxBlackRgb==0,
            "invisible RGB not a visible difference");
        var stat=new FileInfo(Path.Combine(dir,"0-base.png"));
        var plain=await Lumine.Image.Similarity.SimilarityImageExtractor.ExtractAndPublishAsync(
            new FullResolutionSource(stat.FullName,stat.Length,stat.LastWriteTimeUtc.Ticks,Lumine.Core.FileSourceIdentityProbe.Read(stat.FullName).Value),
            (value,_)=>Task.FromResult(value));
        Require(plain.DetailedGrid is null&&plain.Fingerprint==a.Fingerprint,"normal extraction no detailed grid allocation");
        Console.WriteLine("[similarity-843-product-local] PASS independent reference parity, copy/resize/edit/color/alpha and opt-in grid");
    }

    private static async Task ComparePreviewRaster(string dir)
    {
        var fixture=Make(Path.Combine(dir,"preview-wide.png"),1024,64,
            (x,y)=>((byte)(x%251),(byte)(y*3),(byte)((x+y)%253)));
        async Task<Lumine.Image.Similarity.SimilarityExtractionResult> Read(string path,bool preview)
        {
            var f=new FileInfo(path);
            return await Lumine.Image.Similarity.SimilarityImageExtractor.ExtractAndPublishAsync(
                new FullResolutionSource(path,f.Length,f.LastWriteTimeUtc.Ticks,Lumine.Core.FileSourceIdentityProbe.Read(path).Value),
                (value,_)=>Task.FromResult(value),includePreview:preview);
        }
        var normal=await Read(fixture.Path,false);var opt=await Read(fixture.Path,true);
        var raster=opt.Preview??throw new InvalidOperationException("Missing preview.");
        Require(normal.Preview is null&&normal.Fingerprint==opt.Fingerprint&&normal.RasterSha256==opt.RasterSha256,
            "preview opt-in does not change signature");
        Require(raster.Width==512&&raster.Height==32&&raster.ByteCount==512*32*4,"aspect and memory cap");
        byte[] row=new byte[raster.Width*4];
        for(int y=0;y<raster.Height;y++)
        {
            raster.CopyRowTo(y,row);
            for(int x=0;x<raster.Width;x++)
            {
                var pixel=Pixel(fixture,x*2+1,y*2+1);
                int i=x*4;
                Require(row[i]==pixel.B&&row[i+1]==pixel.G&&row[i+2]==pixel.R&&row[i+3]==255,
                    "independent nearest-center BGRA oracle");
            }
        }
        var transparent=(await Read(Path.Combine(dir,"transparent.png"),true)).Preview!;
        var hidden=(await Read(Path.Combine(dir,"hidden.png"),true)).Preview!;
        Require(transparent.Width==Side&&transparent.Height==Side,"no upscale");
        byte[] alpha=new byte[Side*4],other=new byte[Side*4];
        transparent.CopyRowTo(0,alpha);hidden.CopyRowTo(0,other);
        Require(alpha.SequenceEqual(other)&&alpha.Take(64*4).All(v=>v==0)&&alpha.Skip(64*4).All(v=>v==255),
            "premultiplied hidden RGB and alpha");
        Console.WriteLine("[similarity-843-preview-raster] PASS bounded aspect/no upscale, independent BGRA oracle, alpha and unchanged descriptor");
    }

    private static async Task CompareProductGeometry(string dir)
    {
        async Task<Lumine.Image.Similarity.SimilarityExtractionResult> Detailed(string name)
        {
            string path=Path.Combine(dir,name);var f=new FileInfo(path);
            return await Lumine.Image.Similarity.SimilarityImageExtractor.ExtractAndPublishAsync(
                new FullResolutionSource(path,f.Length,f.LastWriteTimeUtc.Ticks,Lumine.Core.FileSourceIdentityProbe.Read(path).Value),
                (value,_)=>Task.FromResult(value),includeDetailedGrid:true);
        }
        var a=await Detailed("derivative-0.png");
        int rotations=0,crops=0;
        var watch=Stopwatch.StartNew();
        for(int turn=0;turn<4;turn++)foreach(bool mirror in new[]{false,true})
        {
            var b=await Detailed($"derivative-0-r{turn}-{mirror}.png");
            var rows=Lumine.Image.Similarity.SimilarityGeometryComparer.Compare(a,b);
            Require(rows.Count==26&&rows.Count(x=>x.Kind==Lumine.Image.Similarity.SimilarityGeometryKind.RotateMirror)==8,
                "bounded geometry coverage");
            var match=rows.Single(x=>x.Kind==Lumine.Image.Similarity.SimilarityGeometryKind.RotateMirror&&
                x.ClockwiseQuarterTurns==turn&&x.MirrorAfterRotation==mirror);
            Require(match.Local.MaxWhiteRgb==0&&match.Local.MaxAlpha==0&&match.Local.MaxBlackRgb==0&&
                match.RelativeAspectError==0,"actual transformed raster grid parity");
            rotations++;
        }
        var reference=await Extract(Path.Combine(dir,"derivative-0.png"));
        foreach(var pos in new[]{(X:16,Y:16),(X:0,Y:0),(X:32,Y:32),(X:7,Y:23)})
        {
            string name=$"derivative-0-crop-{pos.X}-{pos.Y}.png";
            var b=await Detailed(name);
            var expected=Describe("query",(await Extract(Path.Combine(dir,name))).Color);
            var rows=Lumine.Image.Similarity.SimilarityGeometryComparer.Compare(a,b);
            var reverse=Lumine.Image.Similarity.SimilarityGeometryComparer.Compare(b,a);
            foreach(var row in rows.Where(x=>x.Kind==Lumine.Image.Similarity.SimilarityGeometryKind.CropLeft))
            {
                var metric=VariantMetrics(CropGrid(reference.Color,row.CropX,row.CropY,row.CropSide),expected);
                Require(Math.Abs(metric[2]-row.Local.MeanWhiteRgb)<1e-8&&
                    Math.Abs(metric[3]-row.Local.MaxWhiteRgb)<1e-8,"independent crop-grid reference parity");
                var other=reverse.Single(x=>x.Kind==Lumine.Image.Similarity.SimilarityGeometryKind.CropRight&&
                    x.CropX==row.CropX&&x.CropY==row.CropY);
                Require(other.Local==row.Local,"both crop directions symmetric evidence");
            }
            crops++;
        }
        var transparent=await Detailed("transparent.png");
        var opaque=await Detailed("opaque.png");
        var alpha=Lumine.Image.Similarity.SimilarityGeometryComparer.Compare(transparent,opaque);
        Require(alpha[0].Local.MaxWhiteRgb==0&&alpha[0].Local.MaxAlpha==255&&alpha[0].Local.MaxBlackRgb==255,
            "geometry preserves alpha distinction");
        using(var stop=new CancellationTokenSource())
        {
            stop.Cancel();
            try
            {
                _=Lumine.Image.Similarity.SimilarityGeometryComparer.Compare(a,a,stop.Token);
                throw new InvalidOperationException("geometry pre-cancel ignored");
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested){}
        }
        Console.WriteLine(FormattableString.Invariant($"[similarity-843-product-geometry] PASS rotations={rotations} crops={crops} hypotheses=26 independent crop parity, both directions, alpha and cancellation; elapsed_ms={watch.Elapsed.TotalMilliseconds:F3} includes_decode_and_reference=true"));
    }

    private static async Task CompareGeometrySearch(string dir)
    {
        async Task<Lumine.Image.Similarity.SimilarityExtractionResult> Detailed(string name)
        {
            string path=Path.Combine(dir,name);var f=new FileInfo(path);
            return await Lumine.Image.Similarity.SimilarityImageExtractor.ExtractAndPublishAsync(
                new FullResolutionSource(path,f.Length,f.LastWriteTimeUtc.Ticks,Lumine.Core.FileSourceIdentityProbe.Read(path).Value),
                (value,_)=>Task.FromResult(value),includeDetailedGrid:true);
        }
        var source=await Detailed("derivative-0.png");
        var variants=Lumine.Image.Similarity.SimilarityGeometryComparer.BuildQueryVariants(source).ToArray();
        Require(variants.Length==17&&variants[0]==source.Fingerprint,"original and bounded hypotheses");
        int rotations=0;
        for(int turn=0;turn<4;turn++)foreach(bool mirror in new[]{false,true})
        {
            var transformed=await Detailed($"derivative-0-r{turn}-{mirror}.png");
            var f=transformed.Fingerprint!.Value;
            var row=new Lumine.Core.Similarity.SimilarityCandidateRow(2,1,f);
            var result=Lumine.Core.Similarity.SimilarityGeometrySearch.Search([row],1,variants,new(0,0,64));
            Require(result.MatchCount==1&&result.Candidates[0].NormalizedRank==0,"actual D4 retrieval");
            rotations++;
        }
        // A disabled distance must never provide eligibility, including on a
        // continuation that has already consumed the all-zero match.
        var zero=default(Lumine.Core.Similarity.SimilarityFingerprint);
        Lumine.Core.Similarity.SimilarityCandidateRow[] disabledRows=
            [new(2,1,zero with {P63=1}),new(3,1,zero with {P255A=1}),new(4,1,zero)];
        foreach(bool pEnabled in new[]{true,false})
        {
            var disabledPolicy=new Lumine.Core.Similarity.SimilarityGeometryQueryPolicy(pEnabled?0:null,pEnabled?null:0,1);
            var first=Lumine.Core.Similarity.SimilarityGeometrySearch.Search(disabledRows,1,[zero],disabledPolicy);
            Require(first.MatchCount==2&&first.Candidates.Single().AssetId==4&&first.NextAfter is not null,
                "geometry disabled metric first-page eligibility");
            var second=Lumine.Core.Similarity.SimilarityGeometrySearch.Search(disabledRows,1,[zero],disabledPolicy,first.NextAfter);
            Require(second.MatchCount==2&&second.SkippedCount==1&&!second.HasMore&&
                second.Candidates.Single().AssetId==(pEnabled?3:2)&&second.Candidates.Single().MatchedMetrics==(pEnabled?1:2),
                "geometry disabled metric continuation eligibility and evidence");
        }
        // Large mixed keys, independent full-sort oracle built by grouping
        // all matched hypotheses for each row, then distinct asset ranking.
        const int n=400000;
        var random=new Random(843);byte[] bytes=new byte[8];
        ulong Next(){random.NextBytes(bytes);return BinaryPrimitives.ReadUInt64LittleEndian(bytes);}
        var rows=new Lumine.Core.Similarity.SimilarityCandidateRow[n];
        for(int i=0;i<n;i++)
        {
            var f=i%4==0?variants[i%17] with {P63=variants[i%17].P63^(1UL<<(i%63))}:
                new Lumine.Core.Similarity.SimilarityFingerprint(Next(),Next()>>1,Next(),Next(),Next(),Next()>>1);
            rows[i]=new(i+1,1,f);
        }
        var expected=new List<Lumine.Core.Similarity.SimilarityGeometryCandidate>();
        foreach(var row in rows)
        {
            if(row.AssetId==1)continue;
            var matches=new List<Lumine.Core.Similarity.SimilarityGeometryCandidate>();
            for(int j=0;j<variants.Length;j++)
            {
                var d=Lumine.Core.Similarity.SimilarityCandidateSearch.Distances(row.Fingerprint,variants[j]);
                int mask=(d.P63<=6?1:0)|(d.P255<=10?2:0);
                if(mask!=0)matches.Add(new(row.AssetId,row.SourceRevision,j,d.P63,d.P255,
                    Math.Min((mask&1)!=0?d.P63*255:int.MaxValue,(mask&2)!=0?d.P255*63:int.MaxValue),mask));
            }
            if(matches.Count!=0)expected.Add(matches.OrderBy(x=>x.NormalizedRank).ThenBy(x=>x.P255Distance)
                .ThenBy(x=>x.P63Distance).ThenBy(x=>x.HypothesisId).First());
        }
        var top=expected.OrderBy(x=>x.NormalizedRank).ThenBy(x=>x.P255Distance)
            .ThenBy(x=>x.P63Distance).ThenBy(x=>x.HypothesisId).ThenBy(x=>x.AssetId)
            .ToArray();
        var watch=Stopwatch.StartNew();
        var actual=Lumine.Core.Similarity.SimilarityGeometrySearch.Search(rows,1,variants,new(6,10,64));
        double ms=watch.Elapsed.TotalMilliseconds;
        Require(actual.MatchCount==expected.Count&&actual.Candidates.SequenceEqual(top.Take(64)),"400k distinct union and topK oracle");
        Console.WriteLine(FormattableString.Invariant($"[similarity-843-geometry-search] PASS rotations={rotations} rows={n} hypotheses=17 matches={actual.MatchCount} scan_ms={ms:F3} excludes_decode_and_oracle=true"));
        var preferredTop=expected.OrderBy(x=>x.HypothesisId==0).ThenBy(x=>x.NormalizedRank).ThenBy(x=>x.P255Distance)
            .ThenBy(x=>x.P63Distance).ThenBy(x=>x.HypothesisId).ThenBy(x=>x.AssetId)
            .ToArray();
        var preferredBase=Lumine.Core.Similarity.SimilarityGeometrySearch.Search(rows,1,variants,
            new Lumine.Core.Similarity.SimilarityGeometryQueryPolicy(6,10,64){PreferTransformedHypotheses=true});
        Require(preferredBase.MatchCount==expected.Count&&preferredBase.Candidates.SequenceEqual(preferredTop.Take(64)),
            "400k default transformed preference oracle");
        foreach(int limit in new[]{128,Lumine.Core.Similarity.SimilarityCandidateSearch.MaxResults})
        {
            watch.Restart();
            var expanded=Lumine.Core.Similarity.SimilarityGeometrySearch.Search(rows,1,variants,new(6,10,limit));
            double normalMs=watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            var preferred=Lumine.Core.Similarity.SimilarityGeometrySearch.Search(rows,1,variants,
                new Lumine.Core.Similarity.SimilarityGeometryQueryPolicy(6,10,limit){PreferTransformedHypotheses=true});
            double preferredMs=watch.Elapsed.TotalMilliseconds;
            Require(expanded.MatchCount==expected.Count&&expanded.Candidates.SequenceEqual(top.Take(limit))&&
                expanded.Candidates.Take(64).SequenceEqual(actual.Candidates),"400k expanded geometry oracle and unchanged prefix");
            Require(preferred.MatchCount==expected.Count&&preferred.Candidates.SequenceEqual(preferredTop.Take(limit))&&
                preferred.Candidates.Take(64).SequenceEqual(preferredBase.Candidates),"400k expanded transformed preference oracle and unchanged prefix");
            Console.WriteLine(FormattableString.Invariant($"[similarity-843-geometry-expanded] PASS rows={n} matches={expanded.MatchCount} top={expanded.Candidates.Count} normal_ms={normalMs:F3} preferred_ms={preferredMs:F3} excludes_decode_and_oracle=true"));
        }
        foreach(bool prefer in new[]{false,true})
        {
            var ordered=prefer?preferredTop:top;
            long consumed=0;
            Lumine.Core.Similarity.SimilarityGeometryCandidate? cursor=null;
            foreach(int limit in new[]{64,128,256,64})
            {
                watch.Restart();
                var page=Lumine.Core.Similarity.SimilarityGeometrySearch.Search(rows,1,variants,
                    new Lumine.Core.Similarity.SimilarityGeometryQueryPolicy(6,10,limit){PreferTransformedHypotheses=prefer},after:cursor);
                double pageMs=watch.Elapsed.TotalMilliseconds;
                Require(page.MatchCount==expected.Count&&page.SkippedCount==consumed&&
                    page.Candidates.SequenceEqual(ordered.Skip((int)consumed).Take(limit))&&page.HasMore,
                    "400k geometry cursor pages with full evidence");
                consumed+=page.Candidates.Count;cursor=page.NextAfter;
                Console.WriteLine(FormattableString.Invariant($"[similarity-843-geometry-page] PASS rows={n} prefer={prefer} consumed={consumed} scan_ms={pageMs:F3}"));
            }
            var tail=Lumine.Core.Similarity.SimilarityGeometrySearch.Search(rows,1,variants,
                new Lumine.Core.Similarity.SimilarityGeometryQueryPolicy(6,10,256){PreferTransformedHypotheses=prefer},
                after:ordered[^4]);
            Require(tail.SkippedCount==ordered.Length-3&&tail.Candidates.SequenceEqual(ordered.TakeLast(3))&&
                !tail.HasMore&&tail.NextAfter is null,"geometry deep cursor tail");
            bool rejected=false;
            try{_=Lumine.Core.Similarity.SimilarityGeometrySearch.Search(rows,1,variants,
                new Lumine.Core.Similarity.SimilarityGeometryQueryPolicy(6,10,64){PreferTransformedHypotheses=prefer},
                after:cursor!.Value with{SourceRevision=999});}
            catch(InvalidOperationException){rejected=true;}
            Require(rejected,"geometry changed cursor revision rejected");
            using var cancelPage=new CancellationTokenSource();cancelPage.Cancel();
            bool cancelled=false;
            try{_=Lumine.Core.Similarity.SimilarityGeometrySearch.Search(rows,1,variants,
                new Lumine.Core.Similarity.SimilarityGeometryQueryPolicy(6,10,64){PreferTransformedHypotheses=prefer},cursor,cancelPage.Token);}
            catch(OperationCanceledException){cancelled=true;}
            Require(cancelled,"geometry cancelled cursor request");
        }
    }

    // Eight disjoint 8-bit slices: any <=6-bit neighbor has at least two
    // untouched slices. Union exact slice hits then verify full Hamming.
    // CSR postings are O(8*N) integers; dense clusters intentionally expose
    // the worst-case candidate set. This is a research in-memory index only.
    private sealed class SliceIndex
    {
        private readonly ulong[] _keys;
        private readonly int[] _offsets=new int[8*257];
        private readonly int[] _postings;
        internal SliceIndex(ulong[] keys)
        {
            _keys=keys;_postings=new int[checked(8*keys.Length)];
            for(int s=0;s<8;s++)
            {
                int start=s*257;
                for(int i=0;i<keys.Length;i++)_offsets[start+1+(int)((keys[i]>>(s*8))&255)]++;
                for(int i=1;i<=256;i++)_offsets[start+i]+=_offsets[start+i-1];
                int[] next=_offsets.AsSpan(start,256).ToArray();
                for(int i=0;i<keys.Length;i++)_postings[s*keys.Length+next[(int)((keys[i]>>(s*8))&255)]++]=i;
            }
        }
        internal long PostingBytes=>4L*(_postings.Length+_offsets.Length);
        internal (int[] Hits,int Candidates) Find(ulong key,int radius)
        {
            Require(radius is >=0 and <8,"index exact radius contract");
            bool[] seen=new bool[_keys.Length];var found=new List<int>();int candidates=0;
            for(int s=0;s<8;s++)
            {
                int b=(int)((key>>(s*8))&255),o=s*257+b;
                for(int j=_offsets[o];j<_offsets[o+1];j++)
                {
                    int i=_postings[s*_keys.Length+j];if(seen[i])continue;
                    seen[i]=true;candidates++;
                    if(BitOperations.PopCount(key^_keys[i])<=radius)found.Add(i);
                }
            }
            found.Sort();return(found.ToArray(),candidates);
        }
    }
    private static int[] Scan(ulong[] keys,ulong query,int radius)
    {
        var hits=new List<int>();
        for(int i=0;i<keys.Length;i++)if(BitOperations.PopCount(keys[i]^query)<=radius)hits.Add(i);
        return hits.ToArray();
    }
    private static void CompareIndex()
    {
        foreach(int n in new[]{4000,10000,100000,400000})foreach(bool dense in new[]{false,true})
        {
            var random=new Random(843);var keys=new ulong[n];byte[] bytes=new byte[8];
            for(int i=0;i<n;i++)
            {
                random.NextBytes(bytes);keys[i]=BinaryPrimitives.ReadUInt64LittleEndian(bytes);
                if(dense&&i%4==0)keys[i]&=0x000000000000ffffUL;
            }
            keys[0]=dense?0UL:0x3784a9501d2c63efUL;
            for(int i=1;i<=20;i++)keys[i]=keys[0]^(1UL<<(i-1));
            keys[21]=keys[0]^0x0101010101010000UL; // exactly six bits, inclusive radius
            keys[22]=keys[0]^0x0101010101010100UL; // seven bits, outside radius
            var watch=Stopwatch.StartNew();var index=new SliceIndex(keys);double build=watch.Elapsed.TotalMilliseconds;
            int[] expected=Scan(keys,keys[0],6);
            Require(expected.Contains(21)&&!expected.Contains(22)&&Enumerable.Range(0,21).All(expected.Contains),"radius fixtures");
            double[] scan=new double[5],indexed=new double[5];int candidates=0;
            for(int i=0;i<5;i++)
            {
                watch.Restart();var a=Scan(keys,keys[0],6);scan[i]=watch.Elapsed.TotalMilliseconds;
                watch.Restart();var b=index.Find(keys[0],6);indexed[i]=watch.Elapsed.TotalMilliseconds;candidates=b.Candidates;
                Require(a.SequenceEqual(expected)&&b.Hits.SequenceEqual(expected),"full ordered oracle parity");
            }
            Array.Sort(scan);Array.Sort(indexed);
            Console.WriteLine(FormattableString.Invariant($"[similarity-843-index] n={n} dense={dense} hits={expected.Length} candidates={candidates} keys_bytes={8L*n} postings_bytes={index.PostingBytes} build_ms={build:F3} scan_median_ms={scan[2]:F3} scan_max_ms={scan[4]:F3} index_median_ms={indexed[2]:F3} index_max_ms={indexed[4]:F3}"));
        }
    }
}
