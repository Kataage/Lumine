using Lumine.Core;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

namespace Lumine.App;

// Explicit --product-smoke only. The temporary catalog is separate from the caller's
// library and app data. This executes the actual compiled App -> Image -> Library path.
internal static class GenerationMetadataRuntimeSmoke
{
    internal static async Task RunAsync(AppEventLog log, CancellationToken token)
    {
        string root = Path.Combine(Path.GetTempPath(), "lumine-metadata-aot-" + Guid.NewGuid().ToString("N"));
        string libraryPath = Path.Combine(root, "images");
        string dbPath = Path.Combine(root, "catalog", "library.db");
        Directory.CreateDirectory(libraryPath);
        try
        {
            log.Write("product-smoke", "Generation metadata NativeAOT smoke starting.");
            var database = new LibraryDatabase(dbPath);
            await database.InitializeAsync(token).ConfigureAwait(false);
            var repository = new LibraryRepository(database);
            var library = await repository.RegisterLibraryAsync("NativeAOT generation fixture", libraryPath, token).ConfigureAwait(false);
            // Codec-valid #818 standard.png synthetic fixture (8x8, compressed iTXt).
            const string relative = "fixture.png";
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAimlUWHRwYXJhbWV0ZXJzAAEAAAB4nHs2femzOWterJqno1CQX1RSlJhZwuWXmp5YklmWqlBQlJ9bUGKlkJRTWsQVXJJaUGylYGSqoxCcmFuQk1pkpeBaCqR0FJzd3BWKkxNzUq0UzIGyqakpVgqGFiYmZuYmJgbmxuYGlqamhmaGIJ2ZVUBFFhUWAOCRJ91BXAbqAAAAFElEQVR4nGNMMeJiwAaYsIoOWgkAgyIAsJ2y/WAAAAAASUVORK5CYII=");
            string path = Path.Combine(libraryPath, relative);
            await File.WriteAllBytesAsync(path, png, token).ConfigureAwait(false);
            var info = new FileInfo(path);
            await repository.UpsertAssetsAsync(library.Id, [new AssetUpsert(relative, info.Length, new DateTimeOffset(info.LastWriteTimeUtc))], token).ConfigureAwait(false);
            var asset = await repository.GetAssetAsync(library.Id, relative, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("NativeAOT fixture not indexed.");
            FileSourceIdentity identity;
            using (var guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                identity = FileSourceIdentityProbe.ReadFast(guard, token)
                    ?? throw new InvalidOperationException("NativeAOT fixture requires local fast identity.");
                Require(identity.IsFastIdentity && identity.BytesHashed == 0, "fast-only identity");
            }
            Require(await repository.UpdateTechnicalMetadataAsync(library.Id, asset.Id, asset.SourceRevision, asset.FileSize,
                asset.ModifiedAtUtc.UtcDateTime.Ticks, new AssetTechnicalMetadata(8, 8, 8, 8, false, "png", identity.Value), token)
                .ConfigureAwait(false), "technical stamp");
            var stamp = new SourceStamp(library.Id, asset.Id, asset.SourceRevision, asset.FileSize,
                asset.ModifiedAtUtc.UtcDateTime.Ticks, identity.Value);
            var coordinator = new GenerationMetadataCoordinator(repository);
            var stored = await coordinator.LoadAsync(library.Id, relative, token).ConfigureAwait(false);
            Require(stored.Status == GenerationMetadataLoadStatus.Stored && stored.MetadataBytesRead > 0 &&
                stored.Document?.Status == MetadataStatus.Recognized, "actual AOT extraction and storage");
            var first = await repository.GetGenerationMetadataEntryAsync(stamp, token).ConfigureAwait(false);
            Require(first?.CacheRevision == 1 && first.IsCompressed && first.Document.Stages.Single().SeedDecimal == "18446744073709551615" &&
                first.Document.RawText.Single().Text.Contains("日本語", StringComparison.Ordinal), "AOT JSON roundtrip");
            var refreshed = await coordinator.RefreshAsync(library.Id, relative, token).ConfigureAwait(false);
            Require(refreshed.Status == GenerationMetadataLoadStatus.Refreshed && refreshed.MetadataBytesRead > 0, "AOT refresh");
            var second = await repository.GetGenerationMetadataEntryAsync(stamp, token).ConfigureAwait(false);
            Require(second?.CacheRevision == 2 && second.IsCompressed, "AOT compressed refresh");
            // New DB/repository instances and closed pools, not a process restart.
            LibraryDatabase.ClearPools();
            database = new LibraryDatabase(dbPath);
            await database.InitializeAsync(token).ConfigureAwait(false);
            repository = new LibraryRepository(database);
            coordinator = new GenerationMetadataCoordinator(repository);
            var cached = await coordinator.LoadAsync(library.Id, relative, token).ConfigureAwait(false);
            Require(cached.Status == GenerationMetadataLoadStatus.Cached && cached.MetadataBytesRead == 0 &&
                cached.Document?.Stages.Single().SeedDecimal == "18446744073709551615", "AOT reopen and cached read");
            var reopened = await repository.GetGenerationMetadataEntryAsync(stamp, token).ConfigureAwait(false);
            Require(reopened?.CacheRevision == 2 && reopened.IsCompressed, "AOT persisted compressed refresh token");
            Require((await File.ReadAllBytesAsync(path, token).ConfigureAwait(false)).SequenceEqual(png), "original unchanged");
            log.Write("product-smoke", "[metadata-821-aot] actual product extraction, SQLite JSON roundtrip, refresh, reopen and cache passed.");
            log.Write("product-smoke", "[metadata-823-aot] default compressed storage, refresh and cache reopen passed.");
        }
        finally
        {
            LibraryDatabase.ClearPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException("Generation metadata product smoke: " + detail);
    }
}
