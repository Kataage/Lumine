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
        double[] Color, int Width, int Height);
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
    private static void WritePng(string path,int w,int h,byte[] rgb)
    {
        using var output=File.Create(path);
        output.Write(new byte[]{137,80,78,71,13,10,26,10});
        byte[] header=new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0,4),w);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4,4),h);
        header[8]=8; header[9]=2;
        Chunk(output,"IHDR"u8,header);
        using var compressed=new MemoryStream();
        using(var z=new ZLibStream(compressed,CompressionLevel.Fastest,leaveOpen:true))
            for(int y=0;y<h;y++){z.WriteByte(0);z.Write(rgb,y*w*3,w*3);}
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
    private static async Task<Features> Extract(string path,CancellationToken token=default)
    {
        var info=new FileInfo(path);
        using var prepared=await FullResolutionDecoder.PrepareAsync(
            new FullResolutionSource(path,info.Length,info.LastWriteTimeUtc.Ticks),token);
        int w=prepared.Info.Width,h=prepared.Info.Height;
        Require(w>=Grid&&h>=Grid&&prepared.Info.EstimatedRgbaBytes<=Budget,"fixture decode budget");
        double[] gray=new double[Grid*Grid],rgb=new double[Grid*Grid*3];
        int[] counts=new int[Grid*Grid];
        double[] dh=new double[72];int[] dc=new int[72];
        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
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
                    gray[c]+=l;rgb[c*3]+=r;rgb[c*3+1]+=g;rgb[c*3+2]+=b;counts[c]++;
                    int d=(y*8/h)*9+x*9/w;dh[d]+=l;dc[d]++;
                }
            }
            nextY+=stripe.Height;
        },stripeHeight:16,cancellationToken:token);
        Require(nextY==h&&counts.All(x=>x>0)&&dc.All(x=>x>0),"all pixels and bins");
        for(int i=0;i<counts.Length;i++)
        {
            gray[i]/=counts[i];
            for(int c=0;c<3;c++)rgb[i*3+c]/=counts[i];
        }
        for(int i=0;i<dh.Length;i++)dh[i]/=dc[i];
        ulong dHash=0;
        for(int y=0;y<8;y++)for(int x=0;x<8;x++)
            if(dh[y*9+x+1]>dh[y*9+x])dHash|=1UL<<(y*8+x);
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
        return new(Convert.ToHexString(digest.GetHashAndReset()),dHash,Bits(8)[0],Bits(16),rgb,w,h);
    }
    private static string Hash(string path)
    {
        using var f=File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f));
    }
    private static double[] Metrics(Features a,Features b)
    {
        double sum=0,max=0;
        for(int i=0;i<a.Color.Length;i+=3)
        {
            double d=(Math.Abs(a.Color[i]-b.Color[i])+Math.Abs(a.Color[i+1]-b.Color[i+1])+
                Math.Abs(a.Color[i+2]-b.Color[i+2]))/3;
            sum+=d;max=Math.Max(max,d);
        }
        return [BitOperations.PopCount(a.DHash^b.DHash),BitOperations.PopCount(a.P63^b.P63),
            a.P255.Zip(b.P255,(x,y)=>BitOperations.PopCount(x^y)).Sum(),sum/(a.Color.Length/3),max];
    }
    private static void Log(string label,List<double[]> rows)
    {
        string Stats(int col)
        {
            double[] a=rows.Select(x=>x[col]).Order().ToArray();
            return FormattableString.Invariant($"{a[(a.Length-1)/2]:F3}/{a[(int)Math.Ceiling(.95*a.Length)-1]:F3}/{a[^1]:F3}");
        }
        Console.WriteLine($"[similarity-843-fixture] {label} n={rows.Count} median/p95/max d64={Stats(0)} p63={Stats(1)} p255={Stats(2)} color={Stats(3)} local_max={Stats(4)}");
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
            try{_ = await Extract(Path.Combine(dir,"0-base.png"),cancel.Token);throw new InvalidOperationException("pre-cancel ignored");}
            catch(OperationCanceledException) when(cancel.IsCancellationRequested){}
        }
        CompareIndex();
        Console.WriteLine("[similarity-843-suite] PASS stable decoder fixtures, byte/pixel distinction, deterministic features, cancellation and exact Hamming parity");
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
