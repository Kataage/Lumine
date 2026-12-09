using System.Buffers.Binary;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;
using Microsoft.Data.Sqlite;

internal static class SavedSearchCodecSmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Saved search #835 codec: " + detail);
    }

    private static void Reject(byte[] payload, string detail)
    {
        try { _ = SavedSearchCodec.Decode(payload); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Saved search accepted invalid payload: " + detail);
    }

    internal static async Task RunAsync(string tempRoot)
    {
        var q = new AssetQuery("日本語 café", ["共通", "タグ"], 1, 5, false, "Ready", "Blue",
            AssetSortOrder.FileNameDescending, "pick_%/sub")
        {
            GenerationCoverage = GenerationSearchCoverage.Current,
            Generation = new GenerationSearchQuery([
                [new(GenerationSearchField.Positive, " cafe\u0301 日本語 ", GenerationSearchMatch.Contains),
                 new(GenerationSearchField.Seed, "18446744073709551615")],
                [new(GenerationSearchField.Lora, "a/style.safetensors", Role: "positive_clip", Exclude: true)]
            ], SameStage: false, IncludeUnassociated: true,
            Family: MetadataFamily.ComfyGraph, Status: MetadataStatus.Partial)
        };
        byte[] bytes = SavedSearchCodec.Encode(q);
        AssetQuery copy = SavedSearchCodec.Decode(bytes);
        Require(bytes.SequenceEqual(SavedSearchCodec.Encode(copy)), "deterministic complete round trip");
        Require(copy.SearchText == q.SearchText && copy.RequiredTags!.SequenceEqual(q.RequiredTags!) &&
            copy.MinRating == 1 && copy.MaxRating == 5 && copy.Favorite == false &&
            copy.StatusLabel == "Ready" && copy.ColorLabel == "Blue" && copy.FolderPathPrefix == q.FolderPathPrefix &&
            copy.SortOrder == q.SortOrder && copy.GenerationCoverage == q.GenerationCoverage &&
            copy.Generation is { SameStage: false, IncludeUnassociated: true,
                Family: MetadataFamily.ComfyGraph, Status: MetadataStatus.Partial } &&
            copy.Generation.Alternatives[0].SequenceEqual(q.Generation!.Alternatives[0]) &&
            copy.Generation.Alternatives[1].SequenceEqual(q.Generation.Alternatives[1]),
            "every field and literal preserved");
        var empty = SavedSearchCodec.Decode(SavedSearchCodec.Encode(new AssetQuery()));
        Require(empty == new AssetQuery(), "explicit unrestricted query");
        foreach (var coverage in Enum.GetValues<GenerationSearchCoverage>())
        {
            var pending = new AssetQuery { GenerationCoverage = coverage };
            Require(SavedSearchCodec.Decode(SavedSearchCodec.Encode(pending)) == pending, "coverage-only");
        }
        foreach (var sort in Enum.GetValues<AssetSortOrder>())
        {
            var sorted = new AssetQuery(SortOrder: sort);
            Require(SavedSearchCodec.Decode(SavedSearchCodec.Encode(sorted)) == sorted, "all sort values");
        }
        for (int length = 0; length < bytes.Length; length++)
            Reject(bytes[..length], "truncation");
        Reject([.. bytes, 0], "trailing");
        Reject(new byte[SavedSearchCodec.MaxPayloadBytes + 1], "oversized");
        byte[] mutated = bytes.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(mutated, 99);
        Reject(mutated, "unknown version");
        mutated = bytes.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(mutated.AsSpan(4), int.MaxValue);
        Reject(mutated, "malicious string length");
        mutated = bytes.ToArray();
        mutated[8] = 0xff;
        Reject(mutated, "invalid UTF-8");

        // Exercise the real SQLite production connection policy and byte
        // binding across reopen without introducing the product schema yet.
        // This isolated fixture is not the Stage 2b persistence API.
        var db = new LibraryDatabase(Path.Combine(tempRoot, "saved-search-codec-835.db"));
        await db.InitializeAsync();
        await using (var c = await db.OpenConnectionAsync(CancellationToken.None))
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE test_saved_query(payload BLOB NOT NULL); INSERT INTO test_saved_query VALUES ($payload);";
            cmd.Parameters.Add("$payload", SqliteType.Blob).Value = bytes;
            await cmd.ExecuteNonQueryAsync();
        }
        LibraryDatabase.ClearPools();
        await using (var c = await new LibraryDatabase(db.DatabasePath).OpenConnectionAsync(CancellationToken.None))
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT payload FROM test_saved_query;";
            var restored = (byte[])(await cmd.ExecuteScalarAsync() ?? throw new InvalidOperationException());
            Require(restored.SequenceEqual(bytes) && SavedSearchCodec.Encode(SavedSearchCodec.Decode(restored)).SequenceEqual(bytes),
                "SQLite blob reopen byte exact");
        }
        Console.WriteLine("[smart-835-codec] bounded versioned binary, all fields, strict corrupt/unknown/truncated rejection, SQLite fixture reopen passed");
    }
}
