using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Lumine.Image.MetadataExperiment;

// Metadata-only research reader, not a JPEG/WebP/TIFF validator.
// The PngTextEntry adapter is a temporary transport to reuse the existing format candidates.
internal sealed record ExifRawField(ushort Tag, ushort Type, string Ifd, long Offset, byte[] Bytes);
internal sealed record ExifContainerResult(
    string Format, IReadOnlyList<PngTextEntry> Entries,
    IReadOnlyList<ExifRawField> RawFields, IReadOnlyList<string> Issues,
    long BytesRead, bool HeaderOnly);

internal static class ExifContainerCandidate
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly UnicodeEncoding StrictBe = new(true, false, true);
    private static readonly UnicodeEncoding StrictLe = new(false, false, true);
    private const int MaxIfdEntries = 512;
    private const int MaxExifSegments = 16;

    internal static ExifContainerResult Read(Stream source, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead || !source.CanSeek || source.Position != 0)
            throw new ArgumentException("Expected readable seekable stream at offset zero.", nameof(source));
        var state = new Scan(source, token);
        Span<byte> first = stackalloc byte[2];
        state.Read(first);
        string format;
        bool headerOnly;
        if (first[0] == 0xff && first[1] == 0xd8)
        {
            format = "jpeg"; headerOnly = true; state.Jpeg();
        }
        else if (first.SequenceEqual("RI"u8))
        {
            format = "webp"; headerOnly = false; state.WebP();
        }
        else throw new InvalidDataException("Unsupported container signature.");
        return new(format, state.Entries.AsReadOnly(), state.Raw.AsReadOnly(),
            state.Issues.AsReadOnly(), state.BytesRead, headerOnly);
    }

    private sealed class Scan(Stream source, CancellationToken token)
    {
        private readonly long length = source.Length;
        private int encodedTotal, rawTotal, textTotal, segments;
        internal long BytesRead { get; private set; }
        internal List<PngTextEntry> Entries { get; } = [];
        internal List<ExifRawField> Raw { get; } = [];
        internal List<string> Issues { get; } = [];

        internal void Read(Span<byte> buffer)
        {
            while (!buffer.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                int n = source.Read(buffer[..Math.Min(buffer.Length,8192)]);
                if (n == 0) throw new InvalidDataException("Truncated container.");
                BytesRead += n; buffer = buffer[n..];
            }
        }

        private byte Byte()
        {
            Span<byte> b = stackalloc byte[1]; Read(b); return b[0];
        }

        private void Check(long n)
        {
            token.ThrowIfCancellationRequested();
            if (n < 0 || source.Length != length || source.Position > length ||
                n > length - source.Position)
                throw new InvalidDataException("Container length/boundary changed or invalid.");
        }

        private void Skip(long n)
        { Check(n); source.Seek(n, SeekOrigin.Current); }

        private byte[] ReadExif(int size)
        {
            Check(size);
            if (++segments > MaxExifSegments || size > BoundedPngTextReader.MaxEncodedChunk ||
                size > BoundedPngTextReader.MaxEncodedTotal - encodedTotal)
                throw new InvalidDataException("EXIF segment budget exceeded.");
            encodedTotal += size;
            byte[] data = new byte[size]; Read(data); return data;
        }

        internal void Jpeg()
        {
            Span<byte> sizeBytes = stackalloc byte[2];
            Span<byte> signature = stackalloc byte[6];
            for (int count = 0; count < BoundedPngTextReader.MaxChunks; count++)
            {
                if (Byte() != 0xff) throw new InvalidDataException("Invalid JPEG marker prefix.");
                byte marker = Byte();
                int fill = 0;
                while (marker == 0xff)
                {
                    if (++fill > 1024) throw new InvalidDataException("JPEG marker fill budget exceeded.");
                    marker = Byte();
                }
                if (marker == 0xd9) return;
                if (marker == 0x00 || marker == 0xd8 || marker is >= 0xd0 and <= 0xd7)
                    throw new InvalidDataException("Invalid JPEG marker before image scan.");
                if (marker == 0x01) continue;
                Read(sizeBytes);
                int size = BinaryPrimitives.ReadUInt16BigEndian(sizeBytes)-2;
                Check(size);
                if (marker == 0xda)
                {
                    // Stop at the first scan. No claim about later APP1 or entropy integrity.
                    Skip(size); return;
                }
                if (marker != 0xe1 || size < 6) { Skip(size); continue; }
                long offset = source.Position;
                Read(signature);
                if (!signature.SequenceEqual("Exif\0\0"u8)) { Skip(size-6); continue; }
                ParseTiff(ReadExif(size-6), offset+6, "jpeg-exif");
            }
            throw new InvalidDataException("JPEG segment limit exceeded.");
        }

        internal void WebP()
        {
            Span<byte> rest = stackalloc byte[10]; Read(rest);
            uint declared = BinaryPrimitives.ReadUInt32LittleEndian(rest[2..6]);
            if (!rest[..2].SequenceEqual("FF"u8) || !rest[6..].SequenceEqual("WEBP"u8) ||
                declared < 4 || (declared & 1) != 0 || (long)declared + 8 != length)
                throw new InvalidDataException("Invalid RIFF WebP header/length.");
            Span<byte> chunk = stackalloc byte[8];
            bool image = false;
            for (int count = 0; source.Position < length; count++)
            {
                if (count >= BoundedPngTextReader.MaxChunks)
                    throw new InvalidDataException("WebP chunk limit exceeded.");
                Check(8); Read(chunk);
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                Check((long)size+(size&1));
                var kind = chunk[..4];
                if (kind.SequenceEqual("VP8 "u8) || kind.SequenceEqual("VP8L"u8) ||
                    kind.SequenceEqual("ANMF"u8)) image = true;
                if (kind.SequenceEqual("EXIF"u8))
                {
                    if (size > BoundedPngTextReader.MaxEncodedChunk)
                        throw new InvalidDataException("WebP EXIF chunk too large.");
                    long offset = source.Position;
                    byte[] data = ReadExif((int)size);
                    int prefix = data.AsSpan().StartsWith("Exif\0\0"u8) ? 6 : 0;
                    ParseTiff(data.AsSpan(prefix).ToArray(),offset+prefix,"webp-exif");
                }
                else Skip(size);
                if ((size & 1)!=0 && Byte()!=0)
                    throw new InvalidDataException("Invalid WebP RIFF pad byte.");
            }
            if (!image) throw new InvalidDataException("No WebP image chunk.");
        }

        private void ParseTiff(byte[] data,long offset,string origin)
        {
            if (data.Length < 8) throw new InvalidDataException("Short TIFF header.");
            bool little = data.AsSpan(0,2).SequenceEqual("II"u8);
            if (!little && !data.AsSpan(0,2).SequenceEqual("MM"u8))
                throw new InvalidDataException("Invalid TIFF byte order.");
            ushort U16(int i) => little ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(i,2))
                : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i,2));
            uint U32(int i) => little ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i,4))
                : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(i,4));
            if (U16(2)!=42) throw new InvalidDataException("Unsupported TIFF magic.");
            uint root=U32(4);
            var visited=new HashSet<uint>();
            void Ifd(uint address,string name,bool allowPointer)
            {
                token.ThrowIfCancellationRequested();
                if (address < 8 || address > data.Length-2 || !visited.Add(address))
                    throw new InvalidDataException("Invalid/cyclic TIFF IFD offset.");
                int start=(int)address;
                int count=U16(start);
                if (count>MaxIfdEntries || 2L+12L*count+4>data.Length-start)
                    throw new InvalidDataException("TIFF IFD table bound exceeded.");
                uint? next=null;
                for(int i=0;i<count;i++)
                {
                    token.ThrowIfCancellationRequested();
                    int pos=start+2+12*i;
                    ushort tag=U16(pos),type=U16(pos+2);
                    uint items=U32(pos+4);
                    if (tag==0x8769 && allowPointer)
                    {
                        if (next is not null || type!=4 || items!=1)
                            throw new InvalidDataException("Invalid/duplicate Exif IFD pointer.");
                        next=U32(pos+8); continue;
                    }
                    // Ordinary ASCII fields are inspected only for explicit generation wrappers.
                    // UserComment normally uses UNDEFINED (7); Pillow also emits BYTE (1).
                    // Accept BYTE only for UserComment, with the same explicit encoding prefix
                    // validation and limits. Other BYTE tags remain excluded.
                    if (type!=2 && !(tag==0x9286 && type is 1 or 7)) continue;
                    if (items==0) continue;
                    if (items>BoundedPngTextReader.MaxEncodedChunk ||
                        items>BoundedPngTextReader.MaxEncodedTotal-rawTotal)
                        throw new InvalidDataException("TIFF text budget exceeded.");
                    uint value=items<=4?(uint)(pos+8):U32(pos+8);
                    if (value>data.Length || items>data.Length-value)
                        throw new InvalidDataException("TIFF value offset outside segment.");
                    int n=(int)items; rawTotal+=n;
                    var field=new ExifRawField(tag,type,name,offset+value,data.AsSpan((int)value,n).ToArray());
                    Raw.Add(field);
                    if (Raw.Count>BoundedPngTextReader.MaxChunks)
                        throw new InvalidDataException("TIFF raw field count exceeded.");
                    Decode(field,origin);
                }
                if (next is uint child) Ifd(child,"ExifIFD",false);
            }
            Ifd(root,"IFD0",true);
        }

        private void Decode(ExifRawField field,string origin)
        {
            string? value=null;
            bool explicitComment=field.Tag==0x9286;
            try
            {
                var bytes=field.Bytes.AsSpan();
                if (explicitComment && bytes.StartsWith("UNICODE\0"u8))
                {
                    // Explicit BOM wins. Without BOM use piexif UTF-16BE candidate only;
                    // a generic little-endian comment is not inferred from arbitrary bytes.
                    var body=bytes[8..];
                    if (body.StartsWith(new byte[]{0xff,0xfe})) value=StrictLe.GetString(body[2..]);
                    else if(body.StartsWith(new byte[]{0xfe,0xff})) value=StrictBe.GetString(body[2..]);
                    else value=StrictBe.GetString(body);
                }
                else if (explicitComment && bytes.StartsWith("ASCII\0\0\0"u8))
                {
                    var body=bytes[8..];
                    foreach(byte b in body) if(b>127) { Issues.Add("Non-ASCII UserComment; raw retained."); return; }
                    value=Encoding.ASCII.GetString(body);
                }
                else if (explicitComment)
                {
                    Issues.Add("Unsupported UserComment encoding; raw retained."); return;
                }
                else if (field.Type==2) value=StrictUtf8.GetString(bytes);
            }
            catch(DecoderFallbackException)
            { Issues.Add("Invalid EXIF text encoding; raw retained."); return; }
            if (value is null) return;
            value=value.TrimEnd('\0');
            if (value.Contains('\0')) { Issues.Add("Embedded NUL; raw retained."); return; }
            int colon=value.IndexOf(':');
            if (colon>0 && colon<=32)
            {
                string key=value[..colon];
                if (key is "prompt" or "workflow")
                {
                    string json=value[(colon+1)..];
                    try
                    {
                        using var doc=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=64});
                        if (doc.RootElement.ValueKind==JsonValueKind.Object)
                        { Add(key,json,field,origin); return; }
                    }
                    catch(JsonException) { }
                    Issues.Add("Invalid ComfyUI wrapper; raw retained."); return;
                }
            }
            if (explicitComment || field.Tag==0x010e)
            {
                // Use the already bounded final-line recognition, not ordinary photo descriptions.
                var candidate=new PngTextEntry("parameters",value,origin,field.Offset,false,"","");
                var flat=FlatMetadataCandidate.Parse([candidate],token);
                if(flat.Fields.Count!=0) Add("parameters",value,field,origin);
            }
        }

        private void Add(string key,string value,ExifRawField field,string origin)
        {
            int n=StrictUtf8.GetByteCount(key)+StrictUtf8.GetByteCount(value);
            if(n>BoundedPngTextReader.MaxTotalText-textTotal)
                throw new InvalidDataException("EXIF decoded text budget exceeded.");
            textTotal+=n;
            Entries.Add(new(key,value,origin,field.Offset,false,"",""));
        }
    }
}
