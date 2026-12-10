using System.Buffers.Binary;

namespace Lumine.Image.Similarity;

// Conservative container eligibility, not a general image validator.
// The existing decoder remains responsible for actual pixel decoding.
// Never treat the first page/frame of a known multi-image container as
// the whole asset. Unsupported and malformed data are distinct outcomes.
internal static class SimilarityStaticContainer
{
    private const int MaxSegments=65536;

    internal static (string Format,string? Reason) Probe(FileStream file,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Span<byte> header=stackalloc byte[12];
        int n=(int)Math.Min(file.Length,header.Length);
        file.Position=0;file.ReadExactly(header[..n]);file.Position=0;
        if(n>=8&&header[..8].SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))
            return ("png",null);
        if(n>=2&&header[0]==(byte)'B'&&header[1]==(byte)'M')
            return ("bmp",null);
        if(n>=2&&header[0]==255&&header[1]==216)
            return ("jpeg",CheckJpeg(file,token));
        if(n==12&&header[..4].SequenceEqual("RIFF"u8)&&header[8..].SequenceEqual("WEBP"u8))
            return ("webp",CheckWebp(file,token));
        return ("","unsupported-container");
    }

    // Google WebP RIFF container: exact declared extent, chunk padding,
    // a single top-level image bitstream; VP8X animation bit / ANIM / ANMF
    // are independently sufficient to exclude the asset.
    private static string? CheckWebp(FileStream file,CancellationToken token)
    {
        Span<byte> header=stackalloc byte[12];
        file.Position=0;file.ReadExactly(header);
        if(8L+BinaryPrimitives.ReadUInt32LittleEndian(header[4..8])!=file.Length)
            return "webp-riff-extent";
        bool extended=false;
        int images=0;
        Span<byte> chunk=stackalloc byte[8];
        for(int i=0;i<MaxSegments;i++)
        {
            token.ThrowIfCancellationRequested();
            if(file.Position==file.Length)
                return images==1?null:"webp-image-count";
            if(file.Length-file.Position<8)throw new InvalidDataException("Truncated WebP chunk.");
            file.ReadExactly(chunk);
            var type=chunk[..4];
            uint size=BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            long padded=(long)size+(size&1U);
            long start=file.Position;
            if(padded>file.Length-start)throw new InvalidDataException("Invalid WebP chunk extent.");
            if(type.SequenceEqual("ANIM"u8)||type.SequenceEqual("ANMF"u8))
                return "animated-webp";
            if(type.SequenceEqual("VP8X"u8))
            {
                if(extended||i!=0||size!=10)
                    return "unsupported-webp-extended-header";
                extended=true;
                int flags=file.ReadByte();
                if((flags&0x02)!=0)return "animated-webp";
            }
            if(type.SequenceEqual("VP8 "u8)||type.SequenceEqual("VP8L"u8))
            {
                if(size==0||++images!=1)return "webp-image-count";
            }
            file.Position=start+padded;
        }
        return "webp-chunk-budget";
    }

    // Read a marker at a segment boundary, or scan the entropy stream.
    // Stuffed FF00 and restart markers do not terminate a scan. The bounded
    // encoded-file budget is enforced by the caller before entering here.
    // ReadByte uses the existing buffered FileStream; cancellation is checked
    // every 4096 bytes even in an unusually long run of fill/entropy bytes.
    private static int Marker(FileStream file,bool entropy,CancellationToken token)
    {
        int work=0;
        int Next()
        {
            if((work++&4095)==0)token.ThrowIfCancellationRequested();
            int b=file.ReadByte();
            if(b<0)throw new InvalidDataException("Truncated JPEG marker or scan.");
            return b;
        }
        while(true)
        {
            int b=Next();
            if(b!=255)
            {
                if(entropy)continue;
                throw new InvalidDataException("Expected JPEG marker.");
            }
            do{b=Next();}while(b==255);
            if(entropy&&(b==0||b is >=0xd0 and <=0xd7))continue;
            if(b==0)throw new InvalidDataException("Unexpected stuffed JPEG byte.");
            return b;
        }
    }

    // Baseline/progressive single-raster JPEG. Reject MPF/MPO and any
    // trailing bytes after the first actual EOI, even a second JPEG.
    // Other coding processes are intentionally unsupported, not decoded
    // as if they were proven single-frame. No claim of full JPEG validity.
    private static string? CheckJpeg(FileStream file,CancellationToken token)
    {
        file.Position=2;
        bool frame=false,scan=false,entropy=false;
        Span<byte> len=stackalloc byte[2],app=stackalloc byte[4];
        for(int i=0;i<MaxSegments;i++)
        {
            token.ThrowIfCancellationRequested();
            int marker=Marker(file,entropy,token);
            entropy=false;
            if(marker==0xd9)
                return !frame||!scan?"jpeg-missing-frame-or-scan":
                    file.Position==file.Length?null:"jpeg-trailing-data";
            if(marker==0xd8)return "jpeg-multiple-images";
            if(marker==0xc0||marker==0xc2)
            {
                if(frame)return "jpeg-multiple-frames";
                frame=true;
            }
            else if(marker!=0xc4&&marker!=0xdb&&marker!=0xdd&&marker!=0xda&&
                marker!=0xfe&&marker is not (>=0xe0 and <=0xef))
                return "unsupported-jpeg-marker";
            file.ReadExactly(len);
            int length=BinaryPrimitives.ReadUInt16BigEndian(len);
            if(length<2||length-2>file.Length-file.Position)
                throw new InvalidDataException("Invalid JPEG segment extent.");
            long end=file.Position+length-2;
            if(marker==0xe2&&length>=6)
            {
                file.ReadExactly(app);
                if(app.SequenceEqual("MPF\0"u8))return "multi-picture-jpeg";
            }
            file.Position=end;
            if(marker==0xda)
            {
                if(!frame)return "jpeg-scan-before-frame";
                scan=true;entropy=true;
            }
        }
        return "jpeg-segment-budget";
    }
}
