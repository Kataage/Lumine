using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Lumine.Image.MetadataExperiment;

internal static class ExifContainerComparison
{
    private const string Info="日本語, portrait\nNegative prompt: blur\nSteps: 25, Sampler: Euler, CFG scale: 7, Seed: 18446744073709551615, Size: 512x768";
    private const string Graph="{\"s\":{\"class_type\":\"KSampler\",\"inputs\":{}}}";
    private const string Workflow="{\"nodes\":[]}";
    private static void Require(bool ok,string name)
    { if(!ok) throw new InvalidOperationException("Container #818: "+name); }
    private static byte[] Join(params byte[][] data)
    { using var s=new MemoryStream();foreach(var d in data)s.Write(d);return s.ToArray(); }
    private static byte[] Text(string s)=>Encoding.ASCII.GetBytes(s);
    private static byte[] U16(int n,bool little)
    { var a=new byte[2];if(little) BinaryPrimitives.WriteUInt16LittleEndian(a,(ushort)n);else BinaryPrimitives.WriteUInt16BigEndian(a,(ushort)n);return a; }
    private static byte[] U32(int n,bool little)
    { var a=new byte[4];if(little) BinaryPrimitives.WriteInt32LittleEndian(a,n);else BinaryPrimitives.WriteInt32BigEndian(a,n);return a; }

    // Structural fixtures intentionally contain opaque dummy pixels; not decoder-valid images.
    // Exif IFD has one UserComment; IFD0 has the pointer. Offsets relative to TIFF start.
    private static byte[] CommentTiff(byte[] value,bool little)
    {
        var root=Join(U16(1,little),U16(0x8769,little),U16(4,little),U32(1,little),U32(26,little),U32(0,little));
        var exif=Join(U16(1,little),U16(0x9286,little),U16(7,little),U32(value.Length,little),U32(44,little),U32(0,little));
        return Join(Text(little?"II":"MM"),U16(42,little),U32(8,little),root,exif,value);
    }
    private static byte[] Wrappers(bool duplicate=false)
    {
        var first=Text("prompt:"+Graph+"\0");
        var second=Text((duplicate?"prompt:"+Graph:"workflow:"+Workflow)+"\0");
        return Join(Text("II"),U16(42,true),U32(8,true),U16(2,true),
            U16(0x0110,true),U16(2,true),U32(first.Length,true),U32(38,true),
            U16(0x010f,true),U16(2,true),U32(second.Length,true),U32(38+first.Length,true),
            U32(0,true),first,second);
    }
    private static byte[] Segment(byte marker,byte[] payload)=>Join([0xff,marker],U16(payload.Length+2,false),payload);
    private static byte[] Jpeg(byte[] tiff)=>Join([0xff,0xd8],Segment(0xe1,Text("http://xmp.invalid/\0")),
        Segment(0xe1,Join(Text("Exif\0\0"),tiff)),Segment(0xda,[1,1,0,0,63,0]),new byte[200_000]);
    private static byte[] RiffChunk(string name,byte[] bytes)=>Join(Text(name),U32(bytes.Length,true),bytes,
        (bytes.Length&1)==0?[]:[0]);
    private static byte[] WebP(byte[] tiff,bool prefix=false)
    {
        var payload=Join(Text("WEBP"),RiffChunk("VP8 ",new byte[200_001]),
            RiffChunk("EXIF",prefix?Join(Text("Exif\0\0"),tiff):tiff));
        return Join(Text("RIFF"),U32(payload.Length,true),payload);
    }
    private static ExifContainerResult Read(byte[] data)
    { using var s=new MemoryStream(data,writable:false);return ExifContainerCandidate.Read(s); }
    private static void Reject(byte[] data,string label)
    { try{_=Read(data);}catch(InvalidDataException){return;}throw new InvalidOperationException("Accepted "+label); }
    private static byte[] Chunk(string name,byte[] bytes)=>Join(U32(bytes.Length,false),Text(name),bytes,
        U32(unchecked((int)BoundedPngTextReader.Crc(Text(name),bytes)),false));

    private static byte[] Apng()
    {
        byte[] raw=[0,12,34,56];
        using var pixels=new MemoryStream();
        using(var z=new ZLibStream(pixels,CompressionLevel.Optimal,leaveOpen:true))z.Write(raw);
        // Valid one-frame APNG layout, private metadata after IDAT as ComfyUI writes it.
        var ihdr=Join(U32(1,false),U32(1,false),[8,2,0,0,0]);
        var fctl=Join(U32(0,false),U32(1,false),U32(1,false),U32(0,false),U32(0,false),
            U16(1,false),U16(10,false),[0,0]);
        return Join([137,80,78,71,13,10,26,10],Chunk("IHDR",ihdr),Chunk("acTL",Join(U32(1,false),U32(0,false))),
            Chunk("fcTL",fctl),Chunk("IDAT",pixels.ToArray()),Chunk("comf",Text("prompt\0"+Graph)),
            Chunk("comf",Text("workflow\0"+Workflow)),Chunk("IEND",[]));
    }

    internal static void Run()
    {
        var unicode=Join(Text("UNICODE\0"),Encoding.BigEndianUnicode.GetBytes(Info));
        var j=Read(Jpeg(CommentTiff(unicode,false)));
        Require(j.Format=="jpeg" && j.HeaderOnly && j.Entries.Single().Text==Info &&
            j.RawFields.Single().Ifd=="ExifIFD" && j.RawFields.Single().Bytes.SequenceEqual(unicode),"JPEG piexif BE");
        Require(FlatMetadataCandidate.Parse(j.Entries).Seed==ulong.MaxValue,"JPEG to flat parser");
        // Pillow codec-valid JPEG regression: same tag/prefix but TIFF type BYTE (1).
        var byteComment=CommentTiff(unicode,true);
        BinaryPrimitives.WriteUInt16LittleEndian(byteComment.AsSpan(30,2),1);
        var byteResult=Read(Jpeg(byteComment));
        Require(byteResult.Entries.Single().Text==Info && byteResult.RawFields.Single().Type==1,"BYTE UserComment");
        var otherByte=(byte[])byteComment.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(otherByte.AsSpan(28,2),0x9287);
        Require(Read(Jpeg(otherByte)).RawFields.Count==0 && Read(Jpeg(otherByte)).Entries.Count==0,"unrelated BYTE tag ignored");
        var badPrefix=CommentTiff(Join(Text("UNKNOWN!"),Text(Info)),true);
        BinaryPrimitives.WriteUInt16LittleEndian(badPrefix.AsSpan(30,2),1);
        var unknownByte=Read(Jpeg(badPrefix));
        Require(unknownByte.Entries.Count==0 && unknownByte.RawFields.Single().Type==1 &&
            unknownByte.Issues.Count>0,"BYTE unknown encoding raw only");
        Require(j.BytesRead<4096,"JPEG scan skipped");
        var little=Join(Text("UNICODE\0"),[0xff,0xfe],Encoding.Unicode.GetBytes(Info));
        Require(Read(Jpeg(CommentTiff(little,true))).Entries.Single().Text==Info,"BOM little-endian");
        string ascii=Info.Replace("日本語, ","",StringComparison.Ordinal);
        Require(Read(Jpeg(CommentTiff(Join(Text("ASCII\0\0\0"),Text(ascii)),true))).Entries.Single().Text==ascii,"ASCII comment");
        var unknown=Read(Jpeg(CommentTiff(Join(Text("JIS\0\0\0\0\0"),[1,2]),true)));
        Require(unknown.Entries.Count==0 && unknown.RawFields.Count==1 && unknown.Issues.Count>0,"unsupported encoding raw retained");
        var photo=Read(Jpeg(CommentTiff(Join(Text("ASCII\0\0\0"),Text("ordinary camera photo")),true)));
        Require(photo.Entries.Count==0 && photo.RawFields.Count==1,"ordinary EXIF not generation");
        var w=Read(WebP(Wrappers()));
        Require(w.Format=="webp" && w.Entries.Select(e=>e.Keyword).SequenceEqual(["prompt","workflow"]) &&
            w.Entries[0].Text==Graph && w.Entries[1].Text==Workflow && w.BytesRead<4096,"WebP wrappers after image");
        Require(Read(WebP(Wrappers(),true)).Entries.Count==2,"WebP Exif prefix");
        var duplicate=Read(WebP(Wrappers(true)));
        Require(ComfyGraphCandidate.Parse(duplicate.Entries).Status=="ambiguous","duplicate prompt wrapper");
        var cycle=CommentTiff(unicode,true);
        BinaryPrimitives.WriteUInt32LittleEndian(cycle.AsSpan(18,4),8);
        Reject(Jpeg(cycle),"cyclic IFD");
        var offset=CommentTiff(unicode,true);
        BinaryPrimitives.WriteUInt32LittleEndian(offset.AsSpan(36,4),uint.MaxValue);
        Reject(Jpeg(offset),"bad value offset");
        Reject(WebP(Wrappers())[..^1],"RIFF truncation");
        var pad=WebP(Wrappers());pad[12+8+200_001]=1;Reject(pad,"nonzero RIFF padding");
        Reject([0xff,0xd8,0xff,0xe1,0,1],"bad JPEG length");
        using var apng=new MemoryStream(Apng(),writable:false);
        var p=BoundedPngTextReader.Read(apng);
        Require(p.Entries.Select(e=>e.Keyword).SequenceEqual(["prompt","workflow"]) &&
            p.Entries.All(e=>e.ChunkType=="comf" && e.AfterImageData),"APNG private comf chunks");
        var graph=ComfyGraphCandidate.Parse(p.Entries);
        Require(graph.RawPrompt==Graph && graph.RawWorkflows.Single()==Workflow,"APNG to graph parser");
        byte[] corrupt=Apng();
        // Locate comf type; flip the first metadata byte, CRC must reject.
        int pos=corrupt.AsSpan().IndexOf("comf"u8);corrupt[pos+4]^=1;
        try{using var bad=new MemoryStream(corrupt,writable:false);_=BoundedPngTextReader.Read(bad);throw new InvalidOperationException("Bad comf CRC accepted.");}
        catch(InvalidDataException){}
        using var cts=new CancellationTokenSource();cts.Cancel();
        try{using var s=new MemoryStream(Jpeg(CommentTiff(unicode,false)));_=ExifContainerCandidate.Read(s,cts.Token);throw new InvalidOperationException("Cancellation lost.");}
        catch(OperationCanceledException){}
        Console.WriteLine("[metadata-818-container] structural golden assertions passed; JPEG/WebP fixture pixel validity not asserted");
    }
}
