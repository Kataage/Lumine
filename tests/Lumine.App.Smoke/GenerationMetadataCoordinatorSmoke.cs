using Lumine.App;
using Lumine.Core;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

internal static class GenerationMetadataCoordinatorSmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Generation metadata coordinator #821: " + detail);
    }

    internal static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Path.GetTempPath(), "lumine-generation-821-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var database = new LibraryDatabase(Path.Combine(root, "catalog.db"));
            await database.InitializeAsync();
            var repository = new LibraryRepository(database);
            var library = await repository.RegisterLibraryAsync("Generation coordinator", root);
            var service = new GenerationMetadataCoordinator(repository);
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAimlUWHRwYXJhbWV0ZXJzAAEAAAB4nHs2femzOWterJqno1CQX1RSlJhZwuWXmp5YklmWqlBQlJ9bUGKlkJRTWsQVXJJaUGylYGSqoxCcmFuQk1pkpeBaCqR0FJzd3BWKkxNzUq0UzIGyqakpVgqGFiYmZuYmJgbmxuYGlqamhmaGIJ2ZVUBFFhUWAOCRJ91BXAbqAAAAFElEQVR4nGNMMeJiwAaYsIoOWgkAgyIAsJ2y/WAAAAAASUVORK5CYII=");
            async Task<AssetInfo> IndexAsync(string relative, byte[] bytes)
            {
                string path = Path.Combine(root, relative);
                File.WriteAllBytes(path, bytes);
                var info = new FileInfo(path);
                await repository.UpsertAssetsAsync(library.Id, [new AssetUpsert(relative, info.Length, new DateTimeOffset(info.LastWriteTimeUtc))]);
                var asset = await repository.GetAssetAsync(library.Id, relative) ?? throw new InvalidOperationException();
                using var handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var identity = FileSourceIdentityProbe.ReadFast(handle);
                Require(identity is not null && identity.BytesHashed == 0, "local fixture requires fast identity");
                Require(await repository.UpdateTechnicalMetadataAsync(library.Id, asset.Id, asset.SourceRevision, asset.FileSize,
                    asset.ModifiedAtUtc.UtcDateTime.Ticks, new AssetTechnicalMetadata(8, 8, 8, 8, false, "png", identity!.Value)), "stamp indexed");
                return (await repository.GetAssetAsync(library.Id, relative))!;
            }
            await IndexAsync("recognized.png", png);
            var stored = await service.LoadAsync(library.Id, "recognized.png");
            Require(stored.Status == GenerationMetadataLoadStatus.Stored &&
                stored.Document?.Stages.Single().SeedDecimal == "18446744073709551615" && stored.MetadataBytesRead > 0,
                "real image -> reader -> catalog commit");
            var cached = await service.LoadAsync(library.Id, "recognized.png");
            Require(cached.Status == GenerationMetadataLoadStatus.Cached && cached.MetadataBytesRead == 0 &&
                cached.Document?.RawText.Single().Text.Contains("日本語", StringComparison.Ordinal) == true, "cached without extraction");
            var refreshed = await service.RefreshAsync(library.Id, "recognized.png");
            Require(refreshed.Status == GenerationMetadataLoadStatus.Refreshed && refreshed.MetadataBytesRead > 0 &&
                refreshed.Document?.Stages.Single().SeedDecimal == "18446744073709551615", "explicit refresh re-extracts");
            Require((await service.LoadAsync(library.Id, "recognized.png")).MetadataBytesRead == 0, "reuse refreshed cache");
            Require(File.ReadAllBytes(Path.Combine(root, "recognized.png")).SequenceEqual(png), "original unchanged");

            await IndexAsync("invalid.png", png[..20]);
            var invalid = await service.LoadAsync(library.Id, "invalid.png");
            Require(invalid.Status == GenerationMetadataLoadStatus.Stored && invalid.Document?.Status == MetadataStatus.Invalid,
                "deterministic invalid cached");
            Require((await service.LoadAsync(library.Id, "invalid.png")).Status == GenerationMetadataLoadStatus.Cached, "invalid cache reuse");
            var refreshedInvalid = await service.RefreshAsync(library.Id, "invalid.png");
            Require(refreshedInvalid.Status == GenerationMetadataLoadStatus.Refreshed && refreshedInvalid.Document?.Status == MetadataStatus.Invalid, "explicit negative refresh");
            await IndexAsync("unsupported.png", [1,2,3,4]);
            Require((await service.LoadAsync(library.Id, "unsupported.png")).Document?.Status == MetadataStatus.Unsupported,
                "unsupported distinct from missing");

            string source = Path.Combine(root, "recognized.png");
            // Change the real file without refreshing the catalog. No stale cache may be returned.
            File.AppendAllText(source, "changed");
            var changed = await service.LoadAsync(library.Id, "recognized.png");
            Require(changed.Status == GenerationMetadataLoadStatus.SourceChanged && changed.Document is null, "changed physical source invalidates cache");
            Require((await service.RefreshAsync(library.Id, "recognized.png")).Status == GenerationMetadataLoadStatus.SourceChanged, "refresh rejects changed physical source");
            File.Delete(source);
            Require((await service.LoadAsync(library.Id, "recognized.png")).Status == GenerationMetadataLoadStatus.SourceChanged, "missing source not negative cached");
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try { await service.LoadAsync(library.Id, "invalid.png", cancel.Token); throw new InvalidOperationException("cancel lost"); }
            catch (OperationCanceledException) { }
            Console.WriteLine("[metadata-821-coordinator] real source, guarded commit, cache, explicit refresh and negative outcomes passed");
        }
        finally
        {
            LibraryDatabase.ClearPools();
            Directory.Delete(root, recursive: true);
        }
    }
}
