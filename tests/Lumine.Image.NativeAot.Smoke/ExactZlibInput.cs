namespace Lumine.Image.MetadataExperiment;

// Candidate only. ZLibStream does not expose consumed input or StreamEnd publicly.
// A single-byte non-seekable feeder prevents read-ahead swallowing trailing bytes.
// The caller already bounds compressed bytes; this trades CPU for exact framing.
// Deliberately throws instead of EOF when the inflater asks for missing input.
internal sealed class ExactZlibInput(byte[] data,CancellationToken token) : Stream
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
        buffer[0]=data[consumed++];
        return 1;
    }
    public override void Flush()=>throw new NotSupportedException();
    public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
}
