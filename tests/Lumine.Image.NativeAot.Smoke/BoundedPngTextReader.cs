using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Lumine.Image.MetadataExperiment;

// Research only (#818). This is not a PNG image validator or production ingestion API.
internal sealed record PngTextEntry(
    string Keyword, string Text, string ChunkType, long ChunkOffset,
    bool AfterImageData, string Language, string TranslatedKeyword);
internal sealed record PngTextResult(IReadOnlyList<PngTextEntry> Entries, long BytesRead);

internal static class BoundedPngTextReader
{
    internal const int MaxEncodedChunk = 1024 * 1024;
    internal const int MaxDecodedText = 1024 * 1024;
    internal const int MaxTotalText = 4 * 1024 * 1024;
    internal const int MaxEncodedTotal = 8 * 1024 * 1024;
    internal const int MaxChunks = 10_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    internal static PngTextResult Read(Stream source, CancellationToken token = default) => ReadCore(source,token,false);

    internal static PngTextResult ReadSingleByteReference(Stream source, CancellationToken token = default) => ReadCore(source,token,true);

    private static PngTextResult ReadCore(Stream source, CancellationToken token, bool singleByteReference)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead || !source.CanSeek || source.Position != 0)
            throw new ArgumentException("Expected a readable seekable stream at offset zero.", nameof(source));
        var end = source.Length;
        var entries = new List<PngTextEntry>();
        long bytesRead = 0;
        int encodedTotal = 0, decodedTotal = 0;
        Span<byte> header = stackalloc byte[8];
        Span<byte> crcBytes = stackalloc byte[4];
        ReadExactly(source, header, ref bytesRead, token);
        if (!header.SequenceEqual(Signature))
            throw new InvalidDataException("PNG signature mismatch.");
        bool seenIdat = false;
        for (int ordinal = 0; ordinal < MaxChunks; ordinal++)
        {
            token.ThrowIfCancellationRequested();
            long offset = source.Position;
            ReadExactly(source, header, ref bytesRead, token);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (length > int.MaxValue || source.Length != end ||
                end - source.Position < (long)length + 4)
                throw new InvalidDataException("Invalid chunk boundary.");
            var kind = Encoding.ASCII.GetString(header[4..]);
            for (int i = 4; i < 8; i++)
                if (!(header[i] is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z'))
                    throw new InvalidDataException("Invalid chunk type.");
            if (ordinal == 0 && (kind != "IHDR" || length != 13))
                throw new InvalidDataException("IHDR must be first and have length 13.");
            if (ordinal != 0 && kind == "IHDR")
                throw new InvalidDataException("Duplicate IHDR.");
            if (kind == "IEND")
            {
                if (length != 0 || !seenIdat)
                    throw new InvalidDataException("Invalid IEND.");
                ReadExactly(source, crcBytes, ref bytesRead, token);
                if (BinaryPrimitives.ReadUInt32BigEndian(crcBytes) != Crc(header[4..], [], token)
                    || source.Position != end)
                    throw new InvalidDataException("Invalid IEND CRC or trailing bytes.");
                return new PngTextResult(entries.AsReadOnly(), bytesRead);
            }
            if (kind == "IDAT") seenIdat = true;
            if (kind is not ("tEXt" or "zTXt" or "iTXt" or "comf" or "IHDR"))
            {
                // Skips image/ancillary data and its CRC; not full PNG integrity validation.
                source.Seek((long)length + 4, SeekOrigin.Current);
                continue;
            }
            if (length > MaxEncodedChunk || length > MaxEncodedTotal - encodedTotal)
                throw new InvalidDataException("Encoded metadata budget exceeded.");
            encodedTotal += (int)length;
            var payload = new byte[(int)length];
            ReadExactly(source, payload, ref bytesRead, token);
            ReadExactly(source, crcBytes, ref bytesRead, token);
            if (BinaryPrimitives.ReadUInt32BigEndian(crcBytes) != Crc(header[4..], payload, token))
                throw new InvalidDataException("Metadata/header CRC mismatch.");
            if (kind == "IHDR") continue;
            PngTextEntry entry;
            try { entry = Decode(kind, offset, seenIdat, payload, token, singleByteReference); }
            catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid UTF-8 metadata.", e); }
            var size = StrictUtf8.GetByteCount(entry.Text) + StrictUtf8.GetByteCount(entry.Keyword)
                + StrictUtf8.GetByteCount(entry.Language) + StrictUtf8.GetByteCount(entry.TranslatedKeyword);
            if (size > MaxTotalText - decodedTotal)
                throw new InvalidDataException("Total decoded metadata budget exceeded.");
            decodedTotal += size;
            entries.Add(entry);
        }
        throw new InvalidDataException("Chunk count limit exceeded or IEND missing.");
    }

    private static PngTextEntry Decode(string kind, long offset, bool afterIdat, byte[] payload, CancellationToken token, bool singleByteReference)
    {
        var keyEnd = Array.IndexOf(payload, (byte)0);
        if (keyEnd is < 1 or > 79)
            throw new InvalidDataException("Invalid keyword length.");
        for (int i = 0; i < keyEnd; i++)
        {
            byte b = payload[i];
            if (b < 32 || (b > 126 && b < 161)
                || (b == 32 && (i == 0 || i == keyEnd - 1 || payload[i - 1] == 32)))
                throw new InvalidDataException("Invalid PNG keyword.");
        }
        string keyword = Encoding.Latin1.GetString(payload, 0, keyEnd);
        int start = keyEnd + 1;
        string language = "", translated = "";
        byte[] textBytes;
        if (kind is "tEXt" or "comf")
        {
            textBytes = payload[start..];
        }
        else if (kind == "zTXt")
        {
            if (start >= payload.Length || payload[start++] != 0)
                throw new InvalidDataException("Unsupported zTXt compression method.");
            textBytes = Inflate(payload.AsSpan(start), token, singleByteReference);
        }
        else
        {
            if (payload.Length - start < 2)
                throw new InvalidDataException("Truncated iTXt flags.");
            int flag = payload[start++], method = payload[start++];
            if (flag is not (0 or 1) || method != 0)
                throw new InvalidDataException("Invalid iTXt compression flags.");
            int langEnd = Array.IndexOf(payload, (byte)0, start);
            if (langEnd < 0) throw new InvalidDataException("Missing language separator.");
            for (int i = start; i < langEnd; i++)
                if (!(payload[i] is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z'
                    or >= (byte)'0' and <= (byte)'9' or (byte)'-'))
                    throw new InvalidDataException("Invalid iTXt language tag.");
            language = Encoding.ASCII.GetString(payload, start, langEnd - start);
            start = langEnd + 1;
            int translatedEnd = Array.IndexOf(payload, (byte)0, start);
            if (translatedEnd < 0) throw new InvalidDataException("Missing translated keyword separator.");
            translated = StrictUtf8.GetString(payload, start, translatedEnd - start);
            start = translatedEnd + 1;
            textBytes = flag == 1 ? Inflate(payload.AsSpan(start), token, singleByteReference) : payload[start..];
        }
        if (textBytes.Length > MaxDecodedText || Array.IndexOf(textBytes, (byte)0) >= 0)
            throw new InvalidDataException("Invalid or oversized text.");
        string text = (kind == "iTXt" ? StrictUtf8 : Encoding.Latin1).GetString(textBytes);
        return new(keyword, text, kind, offset, afterIdat, language, translated);
    }

    private static byte[] Inflate(ReadOnlySpan<byte> encoded, CancellationToken token, bool singleByteReference)
    {
        if (encoded.Length < 6 || (encoded[0] & 15) != 8 || (encoded[0] >> 4) > 7 ||
            ((encoded[0] << 8) | encoded[1]) % 31 != 0 || (encoded[1] & 32) != 0)
            throw new InvalidDataException("Invalid zlib header.");
        using var input = new ExactZlibInput(encoded.ToArray(), token, singleByteReference);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        Span<byte> buffer = stackalloc byte[8192];
        uint a = 1, b = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int n = zlib.Read(buffer);
            if (n == 0) break;
            if (n > MaxDecodedText - output.Length)
                throw new InvalidDataException("Expanded metadata budget exceeded.");
            output.Write(buffer[..n]);
            for (int i = 0; i < n; i++) { a = (a + buffer[i]) % 65521; b = (b + a) % 65521; }
        }
        // .NET 10 ZLibStream stops at StreamEnd for non-gzip. The feeder isolates
        // the final byte: completion before the final byte is requested means extra
        // input; a request beyond it throws. The independent Adler check is retained.
        // Consumed counts delivered bytes, not internal zlib byte consumption.
        if (input.Consumed != encoded.Length ||
            BinaryPrimitives.ReadUInt32BigEndian(encoded[^4..]) != ((b << 16) | a))
            throw new InvalidDataException("Invalid zlib trailer or trailing member data.");
        return output.ToArray();
    }

    private static void ReadExactly(Stream stream, Span<byte> destination, ref long total, CancellationToken token)
    {
        while (!destination.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int n = stream.Read(destination[..Math.Min(destination.Length, 8192)]);
            if (n == 0) throw new InvalidDataException("Truncated PNG chunk.");
            total += n;
            destination = destination[n..];
        }
    }

    internal static uint Crc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> bytes, CancellationToken token = default)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in type) crc = UpdateCrc(crc, value);
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            crc = UpdateCrc(crc, bytes[i]);
        }
        return ~crc;
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= value;
        for (int bit = 0; bit < 8; bit++)
            crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        return crc;
    }
}
