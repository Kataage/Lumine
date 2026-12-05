namespace Lumine.Image.GenerationMetadata;

// Strict metadata framing. ZLibStream does not expose consumed input or StreamEnd publicly.
// Hold back the final byte from every bulk read. .NET 10's zlib inflater asks for
// input only before StreamEnd and with no input remaining. A valid member must
// consume the last Adler byte; an earlier StreamEnd never requests that byte.
// Single-byte mode is retained solely as the previously tested reference.
// Deliberately throws instead of EOF when the inflater asks for missing input.
internal sealed class ExactZlibInput(byte[] data,CancellationToken token,bool singleByteReference=false) : Stream
{
    private int consumed;
    internal int Consumed=>consumed;
    public override bool CanRead=>true;
    public override bool CanSeek=>false;
    public override bool CanWrite=>false;
    public override long Length=>throw new NotSupportedException();
    public override long Position
    {
        get=>throw new NotSupportedException();
        set=>throw new NotSupportedException();
    }
    public override int Read(byte[] buffer,int offset,int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Read(buffer.AsSpan(offset,count));
    }
    public override int Read(Span<byte> buffer)
    {
        token.ThrowIfCancellationRequested();
        if(buffer.IsEmpty)return 0;
        if(consumed>=data.Length)
            throw new InvalidDataException("Truncated zlib member.");
        int remaining=data.Length-consumed;
        int count=singleByteReference || remaining==1 ? 1 : Math.Min(Math.Min(buffer.Length,8192),remaining-1);
        data.AsSpan(consumed,count).CopyTo(buffer);
        consumed+=count;
        return count;
    }
    public override void Flush()=>throw new NotSupportedException();
    public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
}
