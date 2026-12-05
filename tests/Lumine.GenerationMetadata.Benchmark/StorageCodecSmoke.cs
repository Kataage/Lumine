using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Lumine.Library;

internal static class StorageCodecSmoke
{
    internal static void RunLarge(CancellationToken token)
    {
        // Codec byte boundary, not a claim that the DTO/parser accepts a 64MiB field.
        int max=LibraryRepository.MaxGenerationMetadataDocumentBytes;
        byte[] source=new byte[max];
        for(int i=0;i<source.Length;i+=8192)
        {
            token.ThrowIfCancellationRequested();
            source[i]=(byte)(i/8192%251);
        }
        byte[] frame=GenerationMetadataStorageCodec.TryEncode(source,token)??throw new InvalidOperationException("large frame not encoded");
        byte[] restored=GenerationMetadataStorageCodec.Decode(frame,token);
        if(!restored.AsSpan().SequenceEqual(source))throw new InvalidOperationException("64MiB roundtrip mismatch");
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4,4),max+1);
        try { _=GenerationMetadataStorageCodec.Decode(frame,token);throw new InvalidOperationException("above-limit header accepted"); }
        catch(InvalidDataException){}
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4,4),max-1);
        try { _=GenerationMetadataStorageCodec.Decode(frame,token);throw new InvalidOperationException("excess decoded bytes accepted"); }
        catch(InvalidDataException){}
        Console.WriteLine($"[metadata-823-codec-large] exact={max} framed={frame.Length} oversized_header_and_output_rejected=true");
    }

    internal static void Run(CancellationToken token)
    {
        static void Require(bool ok,string name)
        { if(!ok)throw new InvalidOperationException("Storage codec #823: "+name); }
        static void Reject(byte[] value,string name,CancellationToken token)
        {
            try { _=GenerationMetadataStorageCodec.Decode(value,token); }
            catch(InvalidDataException){return;}
            throw new InvalidOperationException("Storage codec accepted: "+name);
        }
        byte[] json=Encoding.UTF8.GetBytes("{\"prompt\":\""+string.Concat(Enumerable.Repeat("日本語, varied prompt, 12345; ",512))+"\"}");
        byte[] frame=GenerationMetadataStorageCodec.TryEncode(json,token)??throw new InvalidOperationException("compressible fixture not encoded");
        Require(GenerationMetadataStorageCodec.Decode(frame,token).AsSpan().SequenceEqual(json),"exact roundtrip");
        Require(GenerationMetadataStorageCodec.TryEncode(new byte[1023],token) is null,"small bypass");
        var random=new byte[65536];
        new Random(823).NextBytes(random);
        Require(GenerationMetadataStorageCodec.TryEncode(random,token) is null,"incompressible bypass");
        for(int i=0;i<frame.Length;i++)Reject(frame[..i],"truncated at "+i,token);
        foreach(int length in new[]{0,-1,int.MaxValue,LibraryRepository.MaxGenerationMetadataDocumentBytes+1,json.Length-1,json.Length+1})
        {
            byte[] wrong=(byte[])frame.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(wrong.AsSpan(4,4),length);
            Reject(wrong,"length "+length,token);
        }
        foreach(int pos in new[]{0,3,8,39,frame.Length-1,frame.Length-2})
        {
            byte[] wrong=(byte[])frame.Clone();wrong[pos]^=1;
            Reject(wrong,"corruption "+pos,token);
        }
        foreach(int extra in new[]{1,2,17,8192})
        {
            byte[] wrong=new byte[frame.Length+extra];frame.CopyTo(wrong,0);
            Reject(wrong,"trailing "+extra,token);
        }
        byte[] concatenated=new byte[frame.Length*2-GenerationMetadataStorageCodec.HeaderSize];
        frame.CopyTo(concatenated,0);
        frame.AsSpan(GenerationMetadataStorageCodec.HeaderSize).CopyTo(concatenated.AsSpan(frame.Length));
        Reject(concatenated,"concatenated member",token);
        using var cancel=new CancellationTokenSource();cancel.Cancel();
        try { _=GenerationMetadataStorageCodec.TryEncode(json,cancel.Token);throw new InvalidOperationException("encode cancel lost"); }
        catch(OperationCanceledException){}
        try { _=GenerationMetadataStorageCodec.Decode(frame,cancel.Token);throw new InvalidOperationException("decode cancel lost"); }
        catch(OperationCanceledException){}
        Console.WriteLine($"[metadata-823-codec] strict frame smoke passed truncated_cases={frame.Length} original={json.Length} framed={frame.Length}");
    }
}
