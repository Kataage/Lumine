using System.Diagnostics;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Lumine.Library;

internal static class StorageEvidence
{
    // Diagnostic only: reads the existing persisted JSON bytes, never changes the database.
    // Codecs are candidates, not a persisted format or an acceptance threshold.
    internal static async Task RunAsync(string dbPath, int expectedCount, IReadOnlyList<string> expectedProfiles, bool compressed, CancellationToken token)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        await connection.OpenAsync(token);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT substr(a.relative_path, instr(a.relative_path, '/') + 8) AS profile,
                       count(*), sum(length(g.document)), min(length(g.document)), max(length(g.document)), sum(g.storage_encoding)
                FROM asset_generation_metadata AS g JOIN assets AS a ON a.id = g.asset_id
                GROUP BY profile ORDER BY profile;
                """;
            await using var reader = await command.ExecuteReaderAsync(token);
            var profiles = new HashSet<string>(StringComparer.Ordinal);
            long totalRows = 0, totalStoredBytes = 0, compressedRows = 0;
            while (await reader.ReadAsync(token))
            {
                string profile = reader.GetString(0);
                long rows = reader.GetInt64(1);
                if (!expectedProfiles.Contains(profile, StringComparer.Ordinal) || !profiles.Add(profile) ||
                    rows != expectedCount / expectedProfiles.Count)
                    throw new InvalidDataException("Unexpected storage profile or row count.");
                totalRows += rows;
                totalStoredBytes += reader.GetInt64(2);
                compressedRows += reader.GetInt64(5);
                if (profile == "missing.png" && reader.GetInt64(5) != 0) throw new InvalidDataException("Small missing rows must remain raw.");
                Console.WriteLine($"[metadata-821-storage] profile={reader.GetString(0)} count={reader.GetInt64(1)} stored_bytes={reader.GetInt64(2)} min_bytes={reader.GetInt64(3)} max_bytes={reader.GetInt64(4)} compressed_rows={reader.GetInt64(5)}");
            }
            if (profiles.Count != expectedProfiles.Count || totalRows != expectedCount)
                throw new InvalidDataException("Incomplete storage profile coverage.");
            if (compressed ? compressedRows <= 0 : compressedRows != 0)
                throw new InvalidDataException("Unexpected encoding distribution.");
            Console.WriteLine($"[metadata-823-storage] total_rows={totalRows} total_stored_bytes={totalStoredBytes} compressed_rows={compressedRows}");
        }

        // Deterministic 1024-row sample includes 128 of each profile; these contain
        // actual stored source stamps, not a single compressed template reused in memory.
        var samples = new List<(string Profile, byte[] Bytes)>(1024);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT substr(a.relative_path, instr(a.relative_path, '/') + 8) AS profile, g.document, g.storage_encoding
                FROM asset_generation_metadata AS g JOIN assets AS a ON a.id = g.asset_id
                ORDER BY g.asset_id LIMIT 1024;
                """;
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                byte[] payload=reader.GetFieldValue<byte[]>(1);
                payload=reader.GetInt64(2) switch
                {
                    0=>payload,
                    1=>GenerationMetadataStorageCodec.Decode(payload,token),
                    _=>throw new InvalidDataException("Unknown storage encoding.")
                };
                samples.Add((reader.GetString(0),payload));
            }
        }
        if (samples.Count != 1024 || expectedProfiles.Any(profile => samples.Count(s => s.Profile == profile) != 1024 / expectedProfiles.Count))
            throw new InvalidDataException("Expected balanced 1024-row sample.");

        foreach (string codec in new[] { "deflate-fastest", "brotli-fastest" })
        {
            // Warm both encode/decode before measurement; record every sample, no selection.
            byte[] warm = Encode(samples[0].Bytes, codec);
            DecodeAndVerify(samples[0].Bytes, warm, codec);
            var encode = new double[samples.Count];
            var decode = new double[samples.Count];
            long plain = 0, encoded = 0, smaller = 0;
            var byProfile = new Dictionary<string, (long Plain, long Encoded, int Count)>(StringComparer.Ordinal);
            long before = GC.GetTotalAllocatedBytes(true);
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            var wall = Stopwatch.StartNew();
            for (int i = 0; i < samples.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                byte[] source = samples[i].Bytes;
                long t = Stopwatch.GetTimestamp();
                byte[] packed = Encode(source, codec);
                encode[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                t = Stopwatch.GetTimestamp();
                DecodeAndVerify(source, packed, codec);
                decode[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                plain += source.LongLength;
                encoded += packed.LongLength;
                if (packed.Length < source.Length) smaller++;
                byProfile.TryGetValue(samples[i].Profile, out var previous);
                byProfile[samples[i].Profile] = (previous.Plain + source.LongLength, previous.Encoded + packed.LongLength, previous.Count + 1);
            }
            wall.Stop();
            Array.Sort(encode); Array.Sort(decode);
            foreach (var profile in byProfile.OrderBy(x => x.Key, StringComparer.Ordinal))
                Console.WriteLine($"[metadata-821-storage] codec={codec} profile={profile.Key} n={profile.Value.Count} plain_bytes={profile.Value.Plain} encoded_bytes={profile.Value.Encoded}");
            Console.WriteLine($"[metadata-821-storage] codec={codec} n={samples.Count} exact={samples.Count} plain_bytes={plain} encoded_bytes={encoded} smaller_rows={smaller} encode_p50_ms={P(encode,.5):F5} encode_p95_ms={P(encode,.95):F5} encode_max_ms={encode[^1]:F5} decode_verify_p50_ms={P(decode,.5):F5} decode_verify_p95_ms={P(decode,.95):F5} decode_verify_max_ms={decode[^1]:F5} wall_ms={wall.Elapsed.TotalMilliseconds:F3} cpu_ms={(process.TotalProcessorTime-cpu).TotalMilliseconds:F3} managed_alloc_bytes={GC.GetTotalAllocatedBytes(true)-before}");
        }
    }

    private static double P(double[] sorted, double p) => sorted[(int)Math.Ceiling(p*sorted.Length)-1];

    private static byte[] Encode(byte[] source, string codec)
    {
        using var output = new MemoryStream();
        using (Stream encoder = codec == "deflate-fastest"
            ? new DeflateStream(output, CompressionLevel.Fastest, leaveOpen:true)
            : new BrotliStream(output, CompressionLevel.Fastest, leaveOpen:true))
            encoder.Write(source);
        return output.ToArray();
    }

    private static void DecodeAndVerify(byte[] source, byte[] packed, string codec)
    {
        using var input = new MemoryStream(packed, writable:false);
        using Stream decoder = codec == "deflate-fastest"
            ? new DeflateStream(input, CompressionMode.Decompress)
            : new BrotliStream(input, CompressionMode.Decompress);
        byte[] decoded = new byte[source.Length];
        decoder.ReadExactly(decoded);
        if (decoder.ReadByte() != -1 || !decoded.AsSpan().SequenceEqual(source))
            throw new InvalidDataException("Lossless codec comparison failed.");
    }
}
