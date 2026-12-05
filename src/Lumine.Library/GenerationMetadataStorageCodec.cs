using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Lumine.Library;

// #823 experimental codec. Not used by the repository until end-to-end evidence
// and a compatible schema migration are available. Encoding id is external to this frame.
internal static class GenerationMetadataStorageCodec
{
    internal const int HeaderSize = 40;
    internal const int MinimumInputBytes = 1024;
    private const int MaxBytes = LibraryRepository.MaxGenerationMetadataDocumentBytes;
    private static ReadOnlySpan<byte> Magic => "LMZ1"u8;

    // Null means retain the original JSON. Include framing in the savings calculation.
    // SHA-256 covers only the already serialized metadata, never the source image.
    internal static byte[]? TryEncode(byte[] json, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(json);
        token.ThrowIfCancellationRequested();
        ValidateLength(json.Length);
        if (json.Length < MinimumInputBytes) return null;
        int limit = json.Length - Math.Max(128, json.Length / 8);
        try
        {
            using var output = new BoundedOutput(limit, token);
            Span<byte> header = stackalloc byte[HeaderSize];
            Magic.CopyTo(header);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..8], json.Length);
            SHA256.HashData(json, header[8..]);
            output.Write(header);
            using (var encoder = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen:true))
            {
                for (int offset=0; offset<json.Length;)
                {
                    token.ThrowIfCancellationRequested();
                    int n=Math.Min(8192,json.Length-offset);
                    encoder.Write(json.AsSpan(offset,n));
                    offset+=n;
                }
            }
            token.ThrowIfCancellationRequested();
            return output.ToArray();
        }
        catch (NotWorthCompressingException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal static byte[] Decode(byte[] frame, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        token.ThrowIfCancellationRequested();
        if (frame.Length <= HeaderSize || frame.Length > MaxBytes ||
            !frame.AsSpan(0,4).SequenceEqual(Magic))
            throw new InvalidDataException("Unknown or invalid metadata storage frame.");
        int length = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(4,4));
        ValidateLength(length);
        // Reject noncanonical frames outside the encoder's admission rule before allocating.
        if (length < MinimumInputBytes || frame.Length > length - Math.Max(128,length/8))
            throw new InvalidDataException("Invalid compressed metadata length.");
        byte[] json = new byte[length];
        using var source = new ExactInput(frame, HeaderSize, token);
        using (var decoder = new ZLibStream(source, CompressionMode.Decompress, leaveOpen:true))
        {
            int offset=0;
            while (offset<json.Length)
            {
                token.ThrowIfCancellationRequested();
                int n=decoder.Read(json.AsSpan(offset,Math.Min(8192,json.Length-offset)));
                if(n==0) throw new InvalidDataException("Truncated metadata output.");
                offset+=n;
            }
            token.ThrowIfCancellationRequested();
            if(decoder.ReadByte()!=-1 || source.Consumed!=frame.Length)
                throw new InvalidDataException("Extra compressed metadata input or output.");
        }
        Span<byte> digest=stackalloc byte[32];
        SHA256.HashData(json,digest);
        if(!CryptographicOperations.FixedTimeEquals(digest,frame.AsSpan(8,32)))
            throw new InvalidDataException("Metadata storage checksum mismatch.");
        token.ThrowIfCancellationRequested();
        return json;
    }

    private static void ValidateLength(int length)
    {
        if(length<=0 || length>MaxBytes) throw new InvalidDataException("Invalid metadata document length.");
    }

    private sealed class NotWorthCompressingException : IOException { }

    private sealed class BoundedOutput(int limit,CancellationToken token) : MemoryStream
    {
        private void Check(int count)
        {
            token.ThrowIfCancellationRequested();
            if(count<0 || Position>limit-(long)count) throw new NotWorthCompressingException();
        }
        public override void Write(byte[] buffer,int offset,int count) { Check(count);base.Write(buffer,offset,count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length);base.Write(buffer); }
        public override void WriteByte(byte value) { Check(1);base.WriteByte(value); }
    }

    // Same tested .NET 10 inflater behavior as #818 ExactZlibInput: reserve the
    // last byte and throw on premature EOF. No claim of portability to untested
    // runtimes; strict boundary regression must be repeated after runtime changes.
    private sealed class ExactInput(byte[] data,int start,CancellationToken token) : Stream
    {
        private int consumed=start;
        internal int Consumed=>consumed;
        public override bool CanRead=>true;
        public override bool CanSeek=>false;
        public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position {get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override int Read(byte[] buffer,int offset,int count)=>Read(buffer.AsSpan(offset,count));
        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            if(buffer.IsEmpty)return 0;
            if(consumed>=data.Length)throw new InvalidDataException("Truncated metadata zlib member.");
            int remaining=data.Length-consumed;
            int n=remaining==1?1:Math.Min(Math.Min(buffer.Length,8192),remaining-1);
            data.AsSpan(consumed,n).CopyTo(buffer);
            consumed+=n;
            return n;
        }
        public override void Flush()=>throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }
}
