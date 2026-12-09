using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lumine.Core;
using Lumine.Core.GenerationMetadata;
using Lumine.Image.GenerationMetadata;
using Lumine.Library;

// Standalone NativeAOT diagnostic; exact Image/Library assemblies, not the App coordinator.
// Measures explicit guarded single-asset operations, never the existing technical-metadata gate.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
if (args.Length == 2 && args[1] == "assigned-tags")
{
    await AssignedTagBenchmark.RunAsync(args[0]);
    return;
}
if (args.Length == 2 && args[1] is "ingestion" or "search" or "compact" or "product")
{
    GenerationSearchContractSmoke.Run();
    await AutomaticIngestionBenchmark.RunAsync(args[0],searchOnly:args[1]!="ingestion",compactOnly:args[1]=="compact",productOnly:args[1]=="product");
    return;
}
if (!OperatingSystem.IsWindows() || args.Length is < 1 or > 4 ||
    !int.TryParse(args[0], out int count) || count is not (4000 or 10000 or 100000) ||
    (args.Length >= 2 && args[1] is not ("raw" or "compressed")) ||
    (args.Length >= 3 && args[2] is not ("original" or "varied")))
    throw new ArgumentException("Expected count, optional raw/compressed, original/varied, and checkpoint pages.");
bool compressed = args.Length >= 2 && args[1] == "compressed";
bool varied = args.Length >= 3 && args[2] == "varied";
int checkpointPages = 1000;
if (args.Length == 4 && (!int.TryParse(args[3], out checkpointPages) || checkpointPages is not (256 or 1000 or 4096)))
    throw new ArgumentException("Expected 256, 1000 or 4096 checkpoint pages.");
Console.WriteLine($"[metadata-823-bench] mode={(compressed ? "compressed" : "raw")} count={count} corpus={(varied?"varied":"original")} checkpoint_pages={checkpointPages}");

string root = Path.Combine(Path.GetTempPath(), "lumine-generation-bench-" + Guid.NewGuid().ToString("N"));
string images = Path.Combine(root, "images");
string dbPath = Path.Combine(root, "catalog", "library.db");
Directory.CreateDirectory(images);
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(40));
var token = timeout.Token;
try
{
    StorageCodecSmoke.Run(token);
    var fixtures = Fixtures.Create();
    var variants = varied ? Fixtures.CreateVariants(fixtures) : null;
    Fixture At(int i) => variants is null ? fixtures[i % fixtures.Length] : variants[i % fixtures.Length][(i / fixtures.Length) % 32];
    var database = new LibraryDatabase(dbPath, checkpointPages);
    await database.InitializeAsync(token);
    var repository = new LibraryRepository(database, compressed);
    var library = await repository.RegisterLibraryAsync("Synthetic benchmark", images, token);
    string Relative(int i) => $"set-{i / 1000:D3}/{i:D6}-{fixtures[i % fixtures.Length].Name}";
    string Full(int i) => Path.Combine(images, Relative(i));
    long sourceBytes = 0;
    var setup = Stopwatch.StartNew();
    for (int start = 0; start < count; start += LibraryRepository.MaxTechnicalMetadataBatchSize)
    {
        token.ThrowIfCancellationRequested();
        int end = Math.Min(start + LibraryRepository.MaxTechnicalMetadataBatchSize, count);
        var upserts = new List<AssetUpsert>(end - start);
        for (int i = start; i < end; i++)
        {
            string path = Full(i);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var fixture = At(i);
            File.WriteAllBytes(path, fixture.Bytes);
            var info = new FileInfo(path);
            sourceBytes += info.Length;
            upserts.Add(new AssetUpsert(Relative(i), info.Length, new DateTimeOffset(info.LastWriteTimeUtc)));
        }
        await repository.UpsertAssetsAsync(library.Id, upserts, token);
        var batch = new List<TechnicalMetadataBatchItem>(end - start);
        for (int i = start; i < end; i++)
        {
            var asset = await repository.GetAssetAsync(library.Id, Relative(i), token) ?? throw new InvalidOperationException("setup missing asset");
            using var guard = GenerationMetadataReader.OpenReadGuard(Full(i));
            var identity = FileSourceIdentityProbe.ReadFast(guard, token);
            Require(identity is not null && identity.IsFastIdentity && identity.BytesHashed == 0, "setup requires fast identity");
            string format = Path.GetExtension(Full(i)).ToLowerInvariant() switch { ".jpg" => "jpeg", ".webp" => "webp", _ => "png" };
            batch.Add(new TechnicalMetadataBatchItem(asset.Id, asset.SourceRevision, asset.FileSize, asset.ModifiedAtUtc.UtcDateTime.Ticks,
                new AssetTechnicalMetadata(8, 8, 8, 8, false, format, identity!.Value)));
        }
        Require((await repository.UpdateTechnicalMetadataBatchAsync(library.Id, batch, token)).All(x => x), "setup technical stamp");
        if (start % 6400 == 0) Console.WriteLine($"[metadata-821-bench] setup={end}/{count}");
    }
    Require(await repository.CountAssetsAsync(library.Id, token) == count, "setup count");
    await database.CheckpointAsync(token);
    setup.Stop();
    long baselineDb = Size(dbPath);
    Console.WriteLine($"[metadata-821-bench] count={count} fixtures={fixtures.Length} source_bytes={sourceBytes} setup_ms={setup.Elapsed.TotalMilliseconds:F3} baseline_db={baselineDb} baseline_wal={Size(dbPath+"-wal")}");

    async Task<SourceStamp> Stamp(int i)
    {
        var asset = await repository.GetAssetAsync(library.Id, Relative(i), token) ?? throw new InvalidOperationException("asset missing");
        Require(asset.SourceIdentity is not null, "identity missing");
        return new SourceStamp(library.Id, asset.Id, asset.SourceRevision, asset.FileSize, asset.ModifiedAtUtc.UtcDateTime.Ticks, asset.SourceIdentity);
    }

    // Warm up all fixture parsing paths, without writing the generation cache.
    for (int i = 0; i < fixtures.Length; i++)
    {
        var stamp = await Stamp(i);
        var read = GenerationMetadataReader.Read(Full(i), stamp, token);
        Require(read.Outcome == MetadataReadOutcome.Ready && read.Document is not null, "warmup parse "+fixtures[i].Name);
        CheckDocument(read.Document!, stamp, At(i));
    }

    // Representative foreground proxy: actual first 64-row catalog page query.
    // Not Avalonia render/frame latency. Keep identical query and cadence.
    var idle = new double[100];
    for (int i = 0; i < idle.Length; i++)
    {
        long t = Stopwatch.GetTimestamp();
        Require((await repository.GetAssetPageAsync(library.Id, 64, cancellationToken: token)).Items.Count == 64, "idle catalog page");
        idle[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        await Task.Delay(20, token);
    }
    Report("foreground_idle_page64", idle);

    var ingest = new double[count];
    var parse = new double[count];
    var save = new double[count];
    var commit = new double[count];
    var cached = new double[count];
    var foreground = new List<double>(4096);
    var slowCommits = new List<(int Index, string Profile, double Milliseconds, long WalBytesAfter)>(64);
    using var probeStop = new CancellationTokenSource();
    using var process = Process.GetCurrentProcess();
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    var resources = new Resources(process, dbPath);
    long extracted = 0;
    var wall = Stopwatch.StartNew();
    var probe = Task.Run(async () =>
    {
        while (!probeStop.IsCancellationRequested)
        {
            long t = Stopwatch.GetTimestamp();
            Require((await repository.GetAssetPageAsync(library.Id, 64, cancellationToken: token)).Items.Count == 64, "concurrent catalog page");
            if (foreground.Count < 100_000) foreground.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            try { await Task.Delay(20, probeStop.Token); }
            catch (OperationCanceledException) when (probeStop.IsCancellationRequested) { break; }
        }
    });
    try
    {
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            long begin = Stopwatch.GetTimestamp();
            var stamp = await Stamp(i);
            using var guard = GenerationMetadataReader.OpenReadGuard(Full(i));
            long t = Stopwatch.GetTimestamp();
            var read = GenerationMetadataReader.ReadGuarded(guard, stamp, token);
            parse[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            Require(read.Outcome == MetadataReadOutcome.Ready && read.Document is not null, "guarded parse "+i);
            CheckDocument(read.Document!, stamp, At(i));
            extracted += read.MetadataBytesRead;
            Require(GenerationMetadataReader.ValidateGuard(guard, stamp, token) is null, "precommit source guard");
            t = Stopwatch.GetTimestamp();
            var result = await repository.StoreGenerationMetadataMeasuredAsync(read.Document!, token);
            save[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            Require(result.Stored, "guarded store "+i);
            commit[i] = TimeSpan.FromTicks(result.CommitTicks).TotalMilliseconds;
            ingest[i] = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            // Collect only exceptional samples after timing. WAL length alone does not establish checkpoint causality.
            if (commit[i] >= 10 && slowCommits.Count < 64)
                slowCommits.Add((i, fixtures[i % fixtures.Length].Name, commit[i], Size(dbPath + "-wal")));
            if ((i & 255) == 0 || i == count - 1) resources.Sample();
            if ((i + 1) % 10000 == 0) Console.WriteLine($"[metadata-821-bench] stored={i+1}/{count}");
        }
    }
    finally
    {
        probeStop.Cancel();
        await probe;
    }
    wall.Stop();
    resources.Sample();
    resources.Print("ingest_with_page_probe", wall.Elapsed.TotalMilliseconds);
    Report("full_guarded_ingest", ingest);
    Report("reader_extraction_normalization", parse);
    Report("sqlite_save_including_serialization", save);
    Console.WriteLine($"[metadata-821-tail] n={count} ge_1ms={commit.Count(x=>x>=1)} ge_10ms={commit.Count(x=>x>=10)} ge_100ms={commit.Count(x=>x>=100)} ge_1000ms={commit.Count(x=>x>=1000)}");
    foreach (var slow in slowCommits)
        Console.WriteLine($"[metadata-821-tail] index={slow.Index} profile={slow.Profile} commit_ms={slow.Milliseconds:F5} wal_bytes_after={slow.WalBytesAfter}");
    Report("sqlite_commit_only", commit);
    Require(foreground.Count > 0, "foreground probe did not execute");
    Report("foreground_concurrent_page64", foreground.ToArray());
    Console.WriteLine($"[metadata-821-bench] extracted_metadata_stream_bytes={extracted} (not physical I/O)");

    // Observe real checkpoint counters only AFTER the timed ingest; PASSIVE itself
    // performs work, so it cannot be interpreted as a passive in-loop observer.
    if (varied)
    {
        await using var observation = await database.OpenConnectionAsync(token);
        await using var command = observation.CreateCommand();
        command.CommandText = "PRAGMA wal_autocheckpoint;";
        long actual = Convert.ToInt64(await command.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
        Require(actual == checkpointPages, "actual checkpoint policy");
        command.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
        long started = Stopwatch.GetTimestamp();
        await using var result = await command.ExecuteReaderAsync(token);
        Require(await result.ReadAsync(token), "checkpoint counters");
        Console.WriteLine($"[metadata-823-checkpoint] configured_pages={actual} busy={result.GetInt64(0)} log_frames={result.GetInt64(1)} checkpointed_frames={result.GetInt64(2)} post_ingest_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F5}");
    }
    // Checkpoint growth before cached readback. A fresh repository/pool, OS cache not reset.
    await database.CheckpointAsync(token);
    long checkpointed = Size(dbPath);
    Console.WriteLine($"[metadata-821-bench] checkpointed_db={checkpointed} db_growth={checkpointed-baselineDb} wal_after_checkpoint={Size(dbPath+"-wal")}");
    LibraryDatabase.ClearPools();
    database = new LibraryDatabase(dbPath, checkpointPages);
    await database.InitializeAsync(token);
    repository = new LibraryRepository(database, compressed);
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    resources = new Resources(process, dbPath);
    wall.Restart();
    for (int i = 0; i < count; i++)
    {
        token.ThrowIfCancellationRequested();
        long t = Stopwatch.GetTimestamp();
        var stamp = await Stamp(i);
        using var guard = GenerationMetadataReader.OpenReadGuard(Full(i));
        Require(GenerationMetadataReader.ValidateGuard(guard, stamp, token) is null, "cache before guard");
        var entry = await repository.GetGenerationMetadataEntryAsync(stamp, token);
        Require(entry is not null && entry.CacheRevision == 1, "cache token/readback");
        CheckDocument(entry!.Document, stamp, At(i));
        Require(GenerationMetadataReader.ValidateGuard(guard, stamp, token) is null, "cache after guard");
        cached[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        if ((i & 255) == 0 || i == count - 1) resources.Sample();
    }
    wall.Stop();
    resources.Print("guarded_cached_readback", wall.Elapsed.TotalMilliseconds);
    Report("guarded_cached_readback", cached);
    // Run after timed phases; storage diagnostics never affect recorded ingest/readback metrics.
    await StorageEvidence.RunAsync(dbPath, count, fixtures.Select(f=>f.Name).ToArray(), compressed, token);
    // Expensive fault/boundary checks run outside measured phases on a distinct
    // catalog, only in the original 4k raw trials, so they cannot bias the comparison.
    if(count==4000 && !compressed && !varied)
    {
        await GenerationStorageIntegrationSmoke.RunAsync(root);
        StorageCodecSmoke.RunLarge(token);
    }
    Console.WriteLine($"[metadata-821-bench] PASS stored={count} readback={count} no_metadata={Enumerable.Range(0,count).Count(i=>fixtures[i%fixtures.Length].Positive is null)}");
}
finally
{
    LibraryDatabase.ClearPools();
    Directory.Delete(root, recursive: true);
}

static long Size(string path) => File.Exists(path) ? new FileInfo(path).Length : 0L;
static void Require(bool ok, string detail) { if (!ok) throw new InvalidOperationException("Metadata benchmark: " + detail); }
static void CheckDocument(MetadataDocument doc, SourceStamp stamp, Fixture fixture)
{
    Require(doc.IsCurrent(stamp, GenerationMetadataVersions.ParserVersion), "source stamp");
    if (fixture.Positive is null)
    {
        Require(doc.Status == MetadataStatus.Missing && doc.Stages.Count == 0 && doc.RawText.Count == 0, "negative cache");
        return;
    }
    Require(doc.Status is MetadataStatus.Recognized or MetadataStatus.Partial, "recognized evidence "+fixture.Name);
    var stage = doc.Stages.Single();
    Require(stage.SeedDecimal == "18446744073709551615" && stage.Prompts.Any(p => p.Role == "positive" && p.Text == fixture.Positive) &&
        stage.Prompts.Any(p => p.Role == "negative" && p.Text == "blur"), "exact typed values "+fixture.Name);
    Require(doc.RawText.Count > 0, "raw evidence");
}
static void Report(string mode, double[] times)
{
    Array.Sort(times);
    double P(double p) => times[Math.Clamp((int)Math.Ceiling(p * times.Length) - 1, 0, times.Length - 1)];
    Console.WriteLine($"[metadata-821-bench] mode={mode} n={times.Length} mean_ms={times.Average():F5} p50_ms={P(.50):F5} p95_ms={P(.95):F5} p99_ms={P(.99):F5} max_ms={times[^1]:F5}");
}

internal sealed record Fixture(string Name, byte[] Bytes, string? Positive);
internal static class Fixtures
{
    // Exact codec-valid #818 synthetic inputs. Hash validation is fixture setup only.
    private static readonly (string Name,string Sha256,string Base64)[] Encoded =
    [
        ("baseline.jpg", "e37faa6f3d68a57517eb27918f9b013e6111158e1ad35eb6316e9b55d16ae0af", "/9j/4AAQSkZJRgABAQAAAQABAAD/4QEgRXhpZgAATU0AKgAAAAgAAYdpAAQAAAABAAAAGgAAAAAAAZKGAAEAAADsAAAALAAAAABVTklDT0RFAGXlZyyKngAsACAAcABvAHIAdAByAGEAaQB0AAoATgBlAGcAYQB0AGkAdgBlACAAcAByAG8AbQBwAHQAOgAgAGIAbAB1AHIACgBTAHQAZQBwAHMAOgAgADIANQAsACAAUwBhAG0AcABsAGUAcgA6ACAARQB1AGwAZQByACwAIABDAEYARwAgAHMAYwBhAGwAZQA6ACAANwAsACAAUwBlAGUAZAA6ACAAMQA4ADQANAA2ADcANAA0ADAANwAzADcAMAA5ADUANQAxADYAMQA1ACwAIABTAGkAegBlADoAIAA4AHgAOP/bAEMAAwICAwICAwMDAwQDAwQFCAUFBAQFCgcHBggMCgwMCwoLCw0OEhANDhEOCwsQFhARExQVFRUMDxcYFhQYEhQVFP/bAEMBAwQEBQQFCQUFCRQNCw0UFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFP/AABEIAAgACAMBIgACEQEDEQH/xAAfAAABBQEBAQEBAQAAAAAAAAAAAQIDBAUGBwgJCgv/xAC1EAACAQMDAgQDBQUEBAAAAX0BAgMABBEFEiExQQYTUWEHInEUMoGRoQgjQrHBFVLR8CQzYnKCCQoWFxgZGiUmJygpKjQ1Njc4OTpDREVGR0hJSlNUVVZXWFlaY2RlZmdoaWpzdHV2d3h5eoOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4eLj5OXm5+jp6vHy8/T19vf4+fr/xAAfAQADAQEBAQEBAQEBAAAAAAAAAQIDBAUGBwgJCgv/xAC1EQACAQIEBAMEBwUEBAABAncAAQIDEQQFITEGEkFRB2FxEyIygQgUQpGhscEJIzNS8BVictEKFiQ04SXxFxgZGiYnKCkqNTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqCg4SFhoeIiYqSk5SVlpeYmZqio6Slpqeoqaqys7S1tre4ubrCw8TFxsfIycrS09TV1tfY2dri4+Tl5ufo6ery8/T19vf4+fr/2gAMAwEAAhEDEQA/APkqiiivzQ/Sz//Z"),
        ("progressive.jpg", "276d7b155794cd1cc7650cbf3f9256f5ffd0f2ca88657c0bd53d12226114a2b0", "/9j/4AAQSkZJRgABAQAAAQABAAD/4QEgRXhpZgAATU0AKgAAAAgAAYdpAAQAAAABAAAAGgAAAAAAAZKGAAEAAADsAAAALAAAAABVTklDT0RFAGXlZyyKngAsACAAcABvAHIAdAByAGEAaQB0AAoATgBlAGcAYQB0AGkAdgBlACAAcAByAG8AbQBwAHQAOgAgAGIAbAB1AHIACgBTAHQAZQBwAHMAOgAgADIANQAsACAAUwBhAG0AcABsAGUAcgA6ACAARQB1AGwAZQByACwAIABDAEYARwAgAHMAYwBhAGwAZQA6ACAANwAsACAAUwBlAGUAZAA6ACAAMQA4ADQANAA2ADcANAA0ADAANwAzADcAMAA5ADUANQAxADYAMQA1ACwAIABTAGkAegBlADoAIAA4AHgAOP/bAEMAAwICAwICAwMDAwQDAwQFCAUFBAQFCgcHBggMCgwMCwoLCw0OEhANDhEOCwsQFhARExQVFRUMDxcYFhQYEhQVFP/bAEMBAwQEBQQFCQUFCRQNCw0UFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFP/CABEIAAgACAMBIgACEQEDEQH/xAAVAAEBAAAAAAAAAAAAAAAAAAAAB//EABQBAQAAAAAAAAAAAAAAAAAAAAb/2gAMAwEAAhADEAAAAZIDKX//xAAUEAEAAAAAAAAAAAAAAAAAAAAA/9oACAEBAAEFAn//xAAUEQEAAAAAAAAAAAAAAAAAAAAA/9oACAEDAQE/AX//xAAUEQEAAAAAAAAAAAAAAAAAAAAA/9oACAECAQE/AX//xAAUEAEAAAAAAAAAAAAAAAAAAAAA/9oACAEBAAY/An//xAAUEAEAAAAAAAAAAAAAAAAAAAAA/9oACAEBAAE/IX//2gAMAwEAAgADAAAAEP8A/8QAFBEBAAAAAAAAAAAAAAAAAAAAAP/aAAgBAwEBPxB//8QAFBEBAAAAAAAAAAAAAAAAAAAAAP/aAAgBAgEBPxB//8QAFBABAAAAAAAAAAAAAAAAAAAAAP/aAAgBAQABPxB//9k="),
        ("static.webp", "809a51a82710b44e48c37c5f3e75d58c8d52be3067ff7e346b46cb13afc919d6", "UklGRioDAABXRUJQVlA4WAoAAAAIAAAABwAABwAAVlA4TBEAAAAvB8ABAAdQmZJVof+BiOh/AABFWElG8gIAAE1NACoAAAAIAAIBDwACAAAAFgAAACYBEAACAAACtQAAADwAAAAAd29ya2Zsb3c6eyJub2RlcyI6W119AHByb21wdDp7ImNrIjp7ImNsYXNzX3R5cGUiOiJDaGVja3BvaW50TG9hZGVyU2ltcGxlIiwiaW5wdXRzIjp7ImNrcHRfbmFtZSI6InRlc3Quc2FmZXRlbnNvcnMifX0sInAiOnsiY2xhc3NfdHlwZSI6IkNMSVBUZXh0RW5jb2RlIiwiaW5wdXRzIjp7InRleHQiOiJcdTY1ZTVcdTY3MmNcdThhOWUiLCJjbGlwIjpbImNrIiwxXX19LCJuIjp7ImNsYXNzX3R5cGUiOiJDTElQVGV4dEVuY29kZSIsImlucHV0cyI6eyJ0ZXh0IjoiYmx1ciIsImNsaXAiOlsiY2siLDFdfX0sImwiOnsiY2xhc3NfdHlwZSI6IkVtcHR5TGF0ZW50SW1hZ2UiLCJpbnB1dHMiOnsid2lkdGgiOjgsImhlaWdodCI6OH19LCJzIjp7ImNsYXNzX3R5cGUiOiJLU2FtcGxlciIsImlucHV0cyI6eyJtb2RlbCI6WyJjayIsMF0sInBvc2l0aXZlIjpbInAiLDBdLCJuZWdhdGl2ZSI6WyJuIiwwXSwibGF0ZW50X2ltYWdlIjpbImwiLDBdLCJzZWVkIjoxODQ0Njc0NDA3MzcwOTU1MTYxNSwic3RlcHMiOjI1LCJjZmciOjcsInNhbXBsZXJfbmFtZSI6ImV1bGVyIiwic2NoZWR1bGVyIjoibm9ybWFsIiwiZGVub2lzZSI6MX19LCJkIjp7ImNsYXNzX3R5cGUiOiJWQUVEZWNvZGUiLCJpbnB1dHMiOnsic2FtcGxlcyI6WyJzIiwwXSwidmFlIjpbImNrIiwyXX19LCJzYXZlIjp7ImNsYXNzX3R5cGUiOiJTYXZlSW1hZ2UiLCJpbnB1dHMiOnsiaW1hZ2VzIjpbImQiLDBdfX19AAA="),
        ("animated.webp", "a685925c6983b254cadadf844232cedb2d9007c408da572a5d844515504c8574", "UklGRogDAABXRUJQVlA4WAoAAAAKAAAABwAABwAAQU5JTQYAAAAAAAAAAABBTk1GKgAAAAAAAAAAAAcAAAcAAGQAAAJWUDhMEQAAAC8HwAEAB1CZklWh/4GI6H8AAEFOTUYqAAAAAAAAAAAABwAABwAAZAAAAFZQOEwRAAAALwfAAQAHULIqVKb/gYjofwAARVhJRvgCAABFeGlmAABNTQAqAAAACAACAQ8AAgAAABYAAAAmARAAAgAAArUAAAA8AAAAAHdvcmtmbG93Onsibm9kZXMiOltdfQBwcm9tcHQ6eyJjayI6eyJjbGFzc190eXBlIjoiQ2hlY2twb2ludExvYWRlclNpbXBsZSIsImlucHV0cyI6eyJja3B0X25hbWUiOiJ0ZXN0LnNhZmV0ZW5zb3JzIn19LCJwIjp7ImNsYXNzX3R5cGUiOiJDTElQVGV4dEVuY29kZSIsImlucHV0cyI6eyJ0ZXh0IjoiXHU2NWU1XHU2NzJjXHU4YTllIiwiY2xpcCI6WyJjayIsMV19fSwibiI6eyJjbGFzc190eXBlIjoiQ0xJUFRleHRFbmNvZGUiLCJpbnB1dHMiOnsidGV4dCI6ImJsdXIiLCJjbGlwIjpbImNrIiwxXX19LCJsIjp7ImNsYXNzX3R5cGUiOiJFbXB0eUxhdGVudEltYWdlIiwiaW5wdXRzIjp7IndpZHRoIjo4LCJoZWlnaHQiOjh9fSwicyI6eyJjbGFzc190eXBlIjoiS1NhbXBsZXIiLCJpbnB1dHMiOnsibW9kZWwiOlsiY2siLDBdLCJwb3NpdGl2ZSI6WyJwIiwwXSwibmVnYXRpdmUiOlsibiIsMF0sImxhdGVudF9pbWFnZSI6WyJsIiwwXSwic2VlZCI6MTg0NDY3NDQwNzM3MDk1NTE2MTUsInN0ZXBzIjoyNSwiY2ZnIjo3LCJzYW1wbGVyX25hbWUiOiJldWxlciIsInNjaGVkdWxlciI6Im5vcm1hbCIsImRlbm9pc2UiOjF9fSwiZCI6eyJjbGFzc190eXBlIjoiVkFFRGVjb2RlIiwiaW5wdXRzIjp7InNhbXBsZXMiOlsicyIsMF0sInZhZSI6WyJjayIsMl19fSwic2F2ZSI6eyJjbGFzc190eXBlIjoiU2F2ZUltYWdlIiwiaW5wdXRzIjp7ImltYWdlcyI6WyJkIiwwXX19fQAA"),
        ("animated.png", "87487cf3a1184b8ac01675da44e8acd2a64f2331a58ddd5417616413aa103bcd", "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAACGFjVEwAAAACAAAAAPONk3AAAAAaZmNUTAAAAAAAAAAIAAAACAAAAAAAAAAAAAEACgAA8k66YgAAABRJREFUeJxjTDHiYsAGmLCKDloJAIMiALCdsv1gAAAAGmZjVEwAAAABAAAACAAAAAgAAAAAAAAAAAABAAoAAGk9ULYAAAAYZmRBVAAAAAJ4nGPkSjFiwAaYsIoOWgkAgqAAsDzk9SUAAAK0Y29tZnByb21wdAB7ImNrIjp7ImNsYXNzX3R5cGUiOiJDaGVja3BvaW50TG9hZGVyU2ltcGxlIiwiaW5wdXRzIjp7ImNrcHRfbmFtZSI6InRlc3Quc2FmZXRlbnNvcnMifX0sInAiOnsiY2xhc3NfdHlwZSI6IkNMSVBUZXh0RW5jb2RlIiwiaW5wdXRzIjp7InRleHQiOiJcdTY1ZTVcdTY3MmNcdThhOWUiLCJjbGlwIjpbImNrIiwxXX19LCJuIjp7ImNsYXNzX3R5cGUiOiJDTElQVGV4dEVuY29kZSIsImlucHV0cyI6eyJ0ZXh0IjoiYmx1ciIsImNsaXAiOlsiY2siLDFdfX0sImwiOnsiY2xhc3NfdHlwZSI6IkVtcHR5TGF0ZW50SW1hZ2UiLCJpbnB1dHMiOnsid2lkdGgiOjgsImhlaWdodCI6OH19LCJzIjp7ImNsYXNzX3R5cGUiOiJLU2FtcGxlciIsImlucHV0cyI6eyJtb2RlbCI6WyJjayIsMF0sInBvc2l0aXZlIjpbInAiLDBdLCJuZWdhdGl2ZSI6WyJuIiwwXSwibGF0ZW50X2ltYWdlIjpbImwiLDBdLCJzZWVkIjoxODQ0Njc0NDA3MzcwOTU1MTYxNSwic3RlcHMiOjI1LCJjZmciOjcsInNhbXBsZXJfbmFtZSI6ImV1bGVyIiwic2NoZWR1bGVyIjoibm9ybWFsIiwiZGVub2lzZSI6MX19LCJkIjp7ImNsYXNzX3R5cGUiOiJWQUVEZWNvZGUiLCJpbnB1dHMiOnsic2FtcGxlcyI6WyJzIiwwXSwidmFlIjpbImNrIiwyXX19LCJzYXZlIjp7ImNsYXNzX3R5cGUiOiJTYXZlSW1hZ2UiLCJpbnB1dHMiOnsiaW1hZ2VzIjpbImQiLDBdfX19iEFaYAAAABVjb21md29ya2Zsb3cAeyJub2RlcyI6W119NUyFBgAAAABJRU5ErkJggg=="),
        ("standard.png", "b621dfa3adc6f573c61a2a32c203d56fc7c8f23d5e4e3d6779296e5706d6d6c2", "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAimlUWHRwYXJhbWV0ZXJzAAEAAAB4nHs2femzOWterJqno1CQX1RSlJhZwuWXmp5YklmWqlBQlJ9bUGKlkJRTWsQVXJJaUGylYGSqoxCcmFuQk1pkpeBaCqR0FJzd3BWKkxNzUq0UzIGyqakpVgqGFiYmZuYmJgbmxuYGlqamhmaGIJ2ZVUBFFhUWAOCRJ91BXAbqAAAAFElEQVR4nGNMMeJiwAaYsIoOWgkAgyIAsJ2y/WAAAAAASUVORK5CYII=")
    ];
    internal static Fixture[] Create()
    {
        var result = new List<Fixture>();
        foreach (var f in Encoded)
        {
            byte[] bytes = Convert.FromBase64String(f.Base64);
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Fixture hash mismatch.");
            result.Add(new(f.Name, bytes, f.Name.EndsWith(".jpg", StringComparison.Ordinal) || f.Name == "standard.png" ? "日本語, portrait" : "日本語"));
        }
        // Strip the text chunk, retaining exactly the original valid image chunks.
        byte[] source = result.Single(x => x.Name == "standard.png").Bytes;
        using var clean = new MemoryStream();
        clean.Write(source.AsSpan(0,8));
        for (int pos = 8; pos < source.Length;)
        {
            int length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(pos,4)));
            int size = checked(length + 12);
            if (!source.AsSpan(pos+4,4).SequenceEqual("iTXt"u8)) clean.Write(source.AsSpan(pos,size));
            pos += size;
        }
        byte[] empty = clean.ToArray();
        result.Add(new("missing.png", empty, null));
        string positive = "portrait, " + new string('x',4096);
        byte[] payload = Encoding.ASCII.GetBytes("parameters\0"+positive+"\nNegative prompt: blur\nSteps: 25, Sampler: Euler, CFG scale: 7, Seed: 18446744073709551615, Size: 8x8");
        // Insert a CRC-valid tEXt chunk immediately before IEND.
        using var large = new MemoryStream();
        large.Write(empty.AsSpan(0,empty.Length-12));
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word,(uint)payload.Length); large.Write(word);
        large.Write("tEXt"u8); large.Write(payload);
        uint crc = 0xffffffff;
        foreach (byte value in "tEXt"u8) crc = Crc(crc,value);
        foreach (byte value in payload) crc = Crc(crc,value);
        BinaryPrimitives.WriteUInt32BigEndian(word,~crc); large.Write(word);
        large.Write(empty.AsSpan(empty.Length-12));
        result.Add(new("large-text.png",large.ToArray(),positive));
        return result.ToArray();
    }
    // 32 deterministic variants per selected profile: fresh varied prompts and
    // opaque high-entropy workflow content, not a representative real-world mix.
    // Reuse image pixels, maintain 8 profile names and exact typed assertions.
    internal static Fixture[][] CreateVariants(Fixture[] originals)
    {
        byte[] empty=originals.Single(x=>x.Name=="missing.png").Bytes;
        var result=new Fixture[originals.Length][];
        string[] subjects=["street at dusk","forest path","quiet library","ocean waves","mountain village","city skyline","sunlit garden","winter landscape"];
        string[] japanese=["夕暮れの街","森の小道","静かな図書館","海の波","山の村","街の景色","庭の光","冬の風景"];
        for(int p=0;p<originals.Length;p++)
        {
            var f=originals[p];
            result[p]=new Fixture[32];
            for(int v=0;v<32;v++)
            {
                if(f.Name is not ("standard.png" or "large-text.png" or "animated.png")) { result[p][v]=f;continue; }
                var rng=new Random(82300+p*100+v);
                int bytes=f.Name=="large-text.png" ? new[]{256,1024,4096,16384}[v%4] : new[]{16,64,256,1024}[v%4];
                byte[] random=new byte[bytes];rng.NextBytes(random);
                string positive=$"{japanese[v%8]}, {subjects[(v/4)%8]}, detail {v:D2}, "+Convert.ToBase64String(random);
                if(f.Name=="animated.png")
                {
                    // Rewrite the pinned APNG's two private comf chunks. The workflow
                    // remains valid JSON but deliberately contains opaque varied data.
                    using var output=new MemoryStream();
                    output.Write(f.Bytes.AsSpan(0,8));
                    for(int pos=8;pos<f.Bytes.Length;)
                    {
                        int n=checked((int)BinaryPrimitives.ReadUInt32BigEndian(f.Bytes.AsSpan(pos,4)));
                        var type=f.Bytes.AsSpan(pos+4,4);
                        var data=f.Bytes.AsSpan(pos+8,n);
                        if(type.SequenceEqual("comf"u8)&&data.StartsWith("prompt\0"u8))
                        {
                            string graph=Encoding.UTF8.GetString(data);
                            string old=@"\u65e5\u672c\u8a9e";
                            if(!graph.Contains(old,StringComparison.Ordinal))throw new InvalidDataException("Expected pinned graph literal.");
                            string escaped=System.Text.Json.JsonEncodedText.Encode(positive).ToString();
                            WriteChunk(output,"comf"u8,Encoding.UTF8.GetBytes(graph.Replace(old,escaped,StringComparison.Ordinal)));
                        }
                        else if(type.SequenceEqual("comf"u8)&&data.StartsWith("workflow\0"u8))
                            WriteChunk(output,"comf"u8,Encoding.UTF8.GetBytes("workflow\0{\"nodes\":[],\"extra\":{\"note\":\""+Convert.ToBase64String(random)+"\"}}"));
                        else output.Write(f.Bytes.AsSpan(pos,n+12));
                        pos+=n+12;
                    }
                    result[p][v]=new(f.Name,output.ToArray(),positive);
                }
                else
                {
                    // iTXt keyword terminator, compression flag/method, language and
                    // translated keyword terminators; uncompressed UTF-8 text follows.
                    byte[] data=Encoding.UTF8.GetBytes("parameters\0\0\0\0\0"+positive+"\nNegative prompt: blur\nSteps: 25, Sampler: Euler, CFG scale: 7, Seed: 18446744073709551615, Size: 8x8");
                    using var output=new MemoryStream();
                    output.Write(empty.AsSpan(0,empty.Length-12));
                    WriteChunk(output,"iTXt"u8,data);
                    output.Write(empty.AsSpan(empty.Length-12));
                    result[p][v]=new(f.Name,output.ToArray(),positive);
                }
            }
        }
        return result;
    }

    internal static byte[] WithProductMetadata(byte[] empty,params (string Key,string Text)[] entries)
    {
        using var output=new MemoryStream();
        output.Write(empty.AsSpan(0,empty.Length-12));
        foreach(var entry in entries)
            WriteChunk(output,"iTXt"u8,Encoding.UTF8.GetBytes(entry.Key+"\0\0\0\0\0"+entry.Text));
        output.Write(empty.AsSpan(empty.Length-12));
        return output.ToArray();
    }

    internal static Fixture CreateUniqueProductFixture(byte[] empty,int index)
    {
        byte[] random=new byte[384];new Random(83100+index).NextBytes(random);
        string positive="日本語, unique-"+index.ToString("D6",CultureInfo.InvariantCulture)+", "+
            (index%1000==0?"rare-831, ":"")+Convert.ToBase64String(random);
        string seed=((ulong)index).ToString(CultureInfo.InvariantCulture);
        byte[] data=Encoding.UTF8.GetBytes("parameters\0\0\0\0\0"+positive+
            "\nNegative prompt: blur\nSteps: 25, Sampler: Euler, CFG scale: 7, Seed: "+seed+", Size: 8x8, Model: unique-model.safetensors");
        using var output=new MemoryStream();
        output.Write(empty.AsSpan(0,empty.Length-12));WriteChunk(output,"iTXt"u8,data);
        output.Write(empty.AsSpan(empty.Length-12));
        return new("unique.png",output.ToArray(),positive);
    }

    private static void WriteChunk(Stream output,ReadOnlySpan<byte> type,ReadOnlySpan<byte> data)
    {
        Span<byte> word=stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word,(uint)data.Length);output.Write(word);
        output.Write(type);output.Write(data);
        uint crc=0xffffffff;
        foreach(byte b in type)crc=Crc(crc,b);
        foreach(byte b in data)crc=Crc(crc,b);
        BinaryPrimitives.WriteUInt32BigEndian(word,~crc);output.Write(word);
    }

    private static uint Crc(uint c,byte value)
    {
        c ^= value;
        for(int i=0;i<8;i++) c=(c&1)!=0 ? (c>>1)^0xedb88320u : c>>1;
        return c;
    }
}
internal sealed class Resources
{
    private readonly Process process;
    private readonly string db;
    private readonly long allocated;
    private readonly TimeSpan cpu;
    private readonly long baselineWs, baselinePrivate;
    private long peakWs, peakPrivate, peakWal;
    internal Resources(Process process, string db)
    {
        this.process = process; this.db = db;
        process.Refresh();
        peakWs = baselineWs = process.WorkingSet64;
        peakPrivate = baselinePrivate = process.PrivateMemorySize64;
        allocated = GC.GetTotalAllocatedBytes(true); cpu = process.TotalProcessorTime;
        Sample();
    }
    internal void Sample()
    {
        process.Refresh();
        peakWs = Math.Max(peakWs, process.WorkingSet64);
        peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
        peakWal = Math.Max(peakWal, File.Exists(db+"-wal") ? new FileInfo(db+"-wal").Length : 0);
    }
    internal void Print(string mode,double wallMs)
    {
        Sample();
        Console.WriteLine($"[metadata-821-bench] resources={mode} wall_ms={wallMs:F3} cpu_ms={(process.TotalProcessorTime-cpu).TotalMilliseconds:F3} managed_alloc_bytes={GC.GetTotalAllocatedBytes(true)-allocated} baseline_ws={baselineWs} sampled_peak_ws={peakWs} lifetime_peak_ws={process.PeakWorkingSet64} baseline_private={baselinePrivate} sampled_peak_private={peakPrivate} sampled_peak_wal={peakWal} db_bytes={new FileInfo(db).Length}");
    }
}
