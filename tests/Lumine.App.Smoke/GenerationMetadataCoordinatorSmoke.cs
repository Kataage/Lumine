using Lumine.App;
using Lumine.Core;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;
using Lumine.Image;
using Lumine.Image.GenerationMetadata;

internal static class GenerationMetadataCoordinatorSmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Generation metadata coordinator #821: " + detail);
    }

    private static async Task VerifyNonWaitingGateAsync<T>(
        Func<Action, CancellationToken, Task<T>> invoke,
        Func<T, bool> isBusy, string label)
    {
        using var ownerCancellation = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var active = invoke(() =>
        {
            entered.TrySetResult();
            Require(release.Wait(TimeSpan.FromSeconds(15)), label + ": owner release timeout");
        }, ownerCancellation.Token);
        Exception? contenderFailure = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var contender = await invoke(
                () => throw new InvalidOperationException(label + ": contender entered owner work"),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Require(isBusy(contender), label + ": contender must return Busy without waiting");

            using var cancelledContender = new CancellationTokenSource();
            cancelledContender.Cancel();
            try
            {
                await invoke(
                    () => throw new InvalidOperationException(label + ": cancelled contender entered"),
                    cancelledContender.Token).WaitAsync(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException(label + ": pre-cancelled contender returned");
            }
            catch (OperationCanceledException ex)
            {
                Require(ex.CancellationToken == cancelledContender.Token,
                    label + ": original contender token");
            }
        }
        catch (Exception exception)
        {
            contenderFailure = exception;
        }
        finally
        {
            ownerCancellation.Cancel();
            release.Set();
        }

        Exception? ownerFailure = null;
        try
        {
            await active.WaitAsync(TimeSpan.FromSeconds(10));
            ownerFailure = new InvalidOperationException(label + ": active owner ignored cancellation");
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == ownerCancellation.Token)
        {
        }
        catch (Exception exception)
        {
            ownerFailure = exception;
        }
        if (contenderFailure is not null && ownerFailure is not null)
            throw new AggregateException(label + ": contender and owner both failed", contenderFailure, ownerFailure);
        if (contenderFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(contenderFailure).Throw();
        if (ownerFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ownerFailure).Throw();
    }

    internal static async Task RunAsync()
    {
        GenerationReuseSelectionSmoke.Run();
        GenerationSearchDraftSmoke.Run();
        await LatestBrowseQueryQueueSmoke.RunAsync();
        Require(GenerationIngestionActivation.ShouldStartOnAttach(null, null, null), "default generation activation");
        Require(GenerationIngestionActivation.ShouldStartOnAttach("default", null, null), "default acceptance activation");
        Require(!GenerationIngestionActivation.ShouldStartOnAttach("baseline", null, null) &&
            !GenerationIngestionActivation.ShouldStartOnAttach("preview", null, null), "controlled A/B attachment");
        Require(!GenerationIngestionActivation.ShouldStartOnAttach(null, "0", null) &&
            !GenerationIngestionActivation.ShouldStartOnAttach(null, null, "0"), "emergency opt-out");
        Console.WriteLine("[metadata-825-activation] default, A/B isolation and emergency opt-out passed");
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
            var reuse = GenerationReuseSelection.Select(cached.Document!, cached.Document!.Source,
                GenerationReuseKind.ForgeParameters);
            Require(reuse.Status == GenerationReuseStatus.Ready &&
                reuse.Payload?.Text == cached.Document.RawText.Single().Text &&
                reuse.Payload.Text.Contains("日本語", StringComparison.Ordinal) &&
                reuse.Payload.Text.Contains("18446744073709551615", StringComparison.Ordinal),
                "real PNG Forge parameters reuse retains decoded original text");
            Console.WriteLine("[reuse-839-real] guarded cache Forge parameters exact text passed");
            var selectedAsset = (await repository.GetAssetAsync(library.Id, "recognized.png"))!;
            var reuseRequest = new GenerationReuseRequest(library.Id, selectedAsset.Id,
                selectedAsset.SourceRevision, selectedAsset.FileSize, selectedAsset.ModifiedAtUtc.UtcDateTime.Ticks,
                selectedAsset.RelativePath, selectedAsset.SourceIdentity);
            var reuseService = new GenerationReuseService(repository, service);
            var prepared = await reuseService.ReadAsync(reuseRequest, GenerationReuseKind.ForgeParameters);
            Require(prepared.Status == GenerationReuseActionStatus.Ready && prepared.Payload == reuse.Payload,
                "explicit guarded read matches raw payload");
            string output = Path.Combine(root, "再利用 パラメーター.txt");
            var exported = await reuseService.ExportAsync(reuseRequest, prepared.Payload!, output);
            Require(exported.Status == GenerationReuseActionStatus.Ready &&
                File.ReadAllBytes(output).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(prepared.Payload!.Text)),
                "UTF8 exact text no BOM Japanese path");
            File.WriteAllText(output, "keep existing");
            Require((await reuseService.ExportAsync(reuseRequest, prepared.Payload!, output)).Status
                == GenerationReuseActionStatus.DestinationExists && File.ReadAllText(output) == "keep existing",
                "existing destination preserved");
            Require((await reuseService.ExportAsync(reuseRequest, prepared.Payload!, Path.Combine(root, "wrong.json"))).Status
                == GenerationReuseActionStatus.DestinationInvalid, "wrong extension rejected");
            Require((await reuseService.ExportAsync(reuseRequest, prepared.Payload! with { Text = "tampered" },
                Path.Combine(root, "tampered.txt"))).Status == GenerationReuseActionStatus.Stale &&
                !File.Exists(Path.Combine(root, "tampered.txt")), "changed expected text rejected");
            int copies = 0;
            Require((await reuseService.CopyAsync(reuseRequest, prepared.Payload!, (p, t) =>
            {
                t.ThrowIfCancellationRequested();
                Require(p == prepared.Payload, "copy preserves selected payload");
                copies++;
                return Task.FromResult(true);
            })).Status == GenerationReuseActionStatus.Ready && copies == 1, "guarded copy callback");
            Require((await reuseService.CopyAsync(reuseRequest with { AssetId = selectedAsset.Id + 1 },
                prepared.Payload!, (_, _) => { copies++; return Task.FromResult(true); })).Status
                == GenerationReuseActionStatus.Stale && copies == 1, "foreign selection does not copy");
            Require((await reuseService.CopyAsync(reuseRequest, prepared.Payload!,
                (_, _) => Task.FromResult(false))).Status == GenerationReuseActionStatus.Stale,
                "UI rejected publication");
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try
                {
                    await reuseService.ExportAsync(reuseRequest, prepared.Payload!, Path.Combine(root, "cancelled.txt"), cancelled.Token);
                    throw new InvalidOperationException("Cancelled export accepted");
                }
                catch (OperationCanceledException) { }
            }
            Require(!File.Exists(Path.Combine(root, "cancelled.txt")) &&
                !Directory.EnumerateFiles(root, ".lumine-reuse-*.tmp").Any() &&
                File.ReadAllBytes(Path.Combine(root, "recognized.png")).SequenceEqual(png),
                "cancellation, no temporary remnants, unchanged original");
            File.Delete(output);
            string editingCopy = Path.Combine(root, "編集用 複製.png");
            Require((await reuseService.CopyEditingImageAsync(reuseRequest, editingCopy)).Status
                == GenerationReuseActionStatus.Ready && File.ReadAllBytes(editingCopy).SequenceEqual(png),
                "editing copy byte-for-byte, Japanese path");
            // Same actual Japanese Forge PNG: the established editing copy
            // preserves all original bytes, while explicit processed copies
            // are flattened images without the original generation metadata.
            var originalPath = Path.Combine(root, "recognized.png");
            var derivativeSource = new FullResolutionSource(originalPath, selectedAsset.FileSize,
                selectedAsset.ModifiedAtUtc.UtcDateTime.Ticks, selectedAsset.SourceIdentity);
            var mosaicFolder = Directory.CreateDirectory(Path.Combine(root, "mosaic-output")).FullName;
            var watermarkFolder = Directory.CreateDirectory(Path.Combine(root, "watermark-output")).FullName;
            var mosaic = await ImageDerivativeExporter.ExportMosaicAsync(derivativeSource,
                Path.Combine(mosaicFolder, "recognized-mosaic.png"), [new ImagePixelRegion(0, 0, 4, 4)], 2, 4096);
            var watermark = await ImageDerivativeExporter.ExportWatermarkAsync(derivativeSource,
                Path.Combine(watermarkFolder, "recognized-watermark.png"), new ImagePixelRegion(0, 0, 1, 1),
                [255, 255, 255, 180], 255, 4096);
            foreach (var derivative in new[] { mosaic, watermark })
            {
                var derivativeInfo = new FileInfo(derivative);
                using var opened = new FileStream(derivative, FileMode.Open, FileAccess.Read, FileShare.Read);
                var identity = FileSourceIdentityProbe.ReadFast(opened);
                Require(identity is not null, "derivative fast identity unavailable");
                var stamp = new SourceStamp(library.Id, selectedAsset.Id, selectedAsset.SourceRevision,
                    derivativeInfo.Length, derivativeInfo.LastWriteTimeUtc.Ticks, identity!.Value);
                var read = GenerationMetadataReader.Read(derivative, stamp);
                Require(read.Outcome == MetadataReadOutcome.Ready && read.Document is { } parsed
                    && parsed.RawText.Count == 0 && parsed.RawExif.Count == 0 && parsed.Stages.Count == 0,
                    "processed PNG retained original generation metadata");
            }
            Require(File.ReadAllBytes(originalPath).SequenceEqual(png) && File.ReadAllBytes(editingCopy).SequenceEqual(png),
                "processed output altered the original or editing copy");
            Console.WriteLine("[image-derivative-metadata] PASS actual Japanese Forge source and byte-exact editing copy preserved, both derivatives stripped");

            File.WriteAllText(editingCopy, "preserve");
            Require((await reuseService.CopyEditingImageAsync(reuseRequest, editingCopy)).Status
                == GenerationReuseActionStatus.DestinationExists && File.ReadAllText(editingCopy) == "preserve",
                "editing copy no overwrite");
            Require((await reuseService.CopyEditingImageAsync(reuseRequest, Path.Combine(root, "wrong.jpg"))).Status
                == GenerationReuseActionStatus.DestinationInvalid, "editing copy cannot silently convert");
            Require((await reuseService.CopyEditingImageAsync(reuseRequest, Path.Combine(root, "recognized.png"))).Status
                == GenerationReuseActionStatus.DestinationExists && File.ReadAllBytes(Path.Combine(root, "recognized.png")).SequenceEqual(png),
                "editing copy cannot overwrite original");
            string raceOutput = Path.Combine(root, "race.txt");
            try
            {
                reuseService.BeforePublicationForSmoke = _ =>
                {
                    File.WriteAllText(raceOutput, "racing destination");
                    return Task.CompletedTask;
                };
                Require((await reuseService.ExportAsync(reuseRequest, prepared.Payload!, raceOutput)).Status
                    == GenerationReuseActionStatus.DestinationExists && File.ReadAllText(raceOutput) == "racing destination",
                    "no clobber even if destination appears after temp write");
                using var midCancel = new CancellationTokenSource();
                string midOutput = Path.Combine(root, "mid-cancel.png");
                reuseService.BeforePublicationForSmoke = _ =>
                {
                    Require(Directory.EnumerateFiles(root, ".lumine-reuse-*.tmp").Any(),
                        "actual temporary copy exists before cancellation");
                    midCancel.Cancel();
                    return Task.CompletedTask;
                };
                try
                {
                    await reuseService.CopyEditingImageAsync(reuseRequest, midOutput, midCancel.Token);
                    throw new InvalidOperationException("Canceled mid-publication copy accepted");
                }
                catch (OperationCanceledException) { }
                Require(!File.Exists(midOutput), "no canceled destination");
            }
            finally { reuseService.BeforePublicationForSmoke = null; }
            Require(!Directory.EnumerateFiles(root, ".lumine-reuse-*.tmp").Any() &&
                File.ReadAllBytes(Path.Combine(root, "recognized.png")).SequenceEqual(png),
                "publication race and cancellation cleanup, original unchanged");
            File.Delete(editingCopy);
            File.Delete(raceOutput);
            Console.WriteLine("[reuse-839-editing-copy] exact original bytes, no clobber, race and mid-copy cancellation passed");
            Console.WriteLine("[reuse-839-publication] exact UTF8, no overwrite, stale/foreign, copy guard and cancellation passed");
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
            string staleOutput = Path.Combine(root, "stale.txt");
            Require((await reuseService.ExportAsync(reuseRequest, prepared.Payload!, staleOutput)).Status
                == GenerationReuseActionStatus.Stale && !File.Exists(staleOutput),
                "physical source change after preview blocks publication");
            Require((await reuseService.CopyEditingImageAsync(reuseRequest, Path.Combine(root, "stale-image.png"))).Status
                == GenerationReuseActionStatus.Stale && !File.Exists(Path.Combine(root, "stale-image.png")),
                "physical source change blocks editing copy");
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

            // Automatic single-candidate path. These files deliberately never receive
            // technical dimensions or a Viewer probe.
            async Task<GenerationMetadataDiscoveryItem> DiscoverFile(string relative, byte[] bytes)
            {
                string file = Path.Combine(root, relative);
                File.WriteAllBytes(file, bytes);
                var info = new FileInfo(file);
                await repository.UpsertAssetsAsync(library.Id, [new AssetUpsert(relative, info.Length, new DateTimeOffset(info.LastWriteTimeUtc))]);
                var asset = await repository.GetAssetAsync(library.Id, relative) ?? throw new InvalidOperationException();
                var page = await repository.DiscoverGenerationMetadataAsync(asset.Id - 1, asset.Id, 1);
                var item = page.Items.Single();
                Require(item.Source.AssetId == asset.Id && item.Source.Identity is null &&
                    item.Kind == GenerationMetadataDiscoveryKind.NeedsIdentity, "unvisited discovery");
                return item;
            }
            var unvisited = await DiscoverFile("unvisited.png", png);
            var automatic = await service.LoadDiscoveredAsync(unvisited);
            Require(automatic.Status == GenerationMetadataLoadStatus.Stored && automatic.MetadataBytesRead > 0 &&
                automatic.Document?.Stages.Single().SeedDecimal == "18446744073709551615", "actual independent extraction");
            var document = automatic.Document!;
            Require(FileSourceIdentityProbe.IsValid(document.Source.Identity) &&
                FileSourceIdentityProbe.GetKind(document.Source.Identity!) != FileSourceIdentityKind.Sha256, "fast stamp");
            Require((await repository.GetGenerationMetadataEntryAsync(document.Source))?.IsCompressed == true, "independent compressed persistence");
            var untouched = await repository.GetAssetAsync(library.Id, "unvisited.png");
            Require(untouched is not null && untouched.SourceIdentity is null && untouched.Width is null && untouched.Height is null,
                "no fabricated technical metadata");
            var repeat = await service.LoadDiscoveredAsync(unvisited);
            Require(repeat.Status == GenerationMetadataLoadStatus.NoWork && repeat.MetadataBytesRead == 0 && repeat.Document is null,
                "current envelope avoids source and payload reads");
            Require(File.ReadAllBytes(Path.Combine(root, "unvisited.png")).SequenceEqual(png), "unvisited original unchanged");

            var unvisitedInvalid = await DiscoverFile("unvisited-invalid.png", png[..20]);
            var invalidAutomatic = await service.LoadDiscoveredAsync(unvisitedInvalid);
            Require(invalidAutomatic.Status == GenerationMetadataLoadStatus.Stored && invalidAutomatic.Document?.Status == MetadataStatus.Invalid,
                "stable independent negative");
            Require((await service.LoadDiscoveredAsync(unvisitedInvalid)).Status == GenerationMetadataLoadStatus.NoWork, "negative skip");

            var changedCandidate = await DiscoverFile("late-change.png", png);
            File.WriteAllBytes(Path.Combine(root, "late-change.png"), [1,2,3,4]);
            Require((await service.LoadDiscoveredAsync(changedCandidate)).Status == GenerationMetadataLoadStatus.SourceChanged,
                "physical change before catalog update");
            var updatedCandidate = await DiscoverFile("late-change.png", [1,2,3,4]);
            Require(updatedCandidate.Source.Revision > changedCandidate.Source.Revision, "catalog revision advanced");
            Require((await service.LoadDiscoveredAsync(changedCandidate)).Status == GenerationMetadataLoadStatus.SourceChanged,
                "old discovery revision rejected");
            var replacement = await service.LoadDiscoveredAsync(updatedCandidate);
            Require(replacement.Status == GenerationMetadataLoadStatus.Stored && replacement.Document?.Status == MetadataStatus.Unsupported,
                "new source parsed");

            var disabledCandidate = await DiscoverFile("disabled.png", png);
            Require(await repository.SetLibraryEnabledAsync(library.Id, false), "disable before work");
            Require((await service.LoadDiscoveredAsync(disabledCandidate)).Status == GenerationMetadataLoadStatus.SourceChanged,
                "disabled candidate rejected");
            Require(await repository.SetLibraryEnabledAsync(library.Id, true), "enable again");
            Require((await service.LoadDiscoveredAsync(disabledCandidate)).Status == GenerationMetadataLoadStatus.Stored,
                "enabled retry succeeds");

            var deletedCandidate = await DiscoverFile("deleted.png", png);
            File.Delete(Path.Combine(root, "deleted.png"));
            Require((await service.LoadDiscoveredAsync(deletedCandidate)).Status == GenerationMetadataLoadStatus.SourceChanged,
                "missing physical source not cached");
            Require(await repository.RemoveAssetAsync(library.Id, "deleted.png"), "catalog remove");
            Require((await service.LoadDiscoveredAsync(deletedCandidate)).Status == GenerationMetadataLoadStatus.SourceChanged,
                "deleted catalog candidate rejected");
            var lockedCandidate = await DiscoverFile("locked.png", png);
            using (var locked = new FileStream(Path.Combine(root,"locked.png"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Require((await service.LoadDiscoveredAsync(lockedCandidate)).Status == GenerationMetadataLoadStatus.IoFailure,
                    "sharing violation remains transient");
            Require((await service.LoadDiscoveredAsync(lockedCandidate)).Status == GenerationMetadataLoadStatus.Stored,
                "retry after lock released");
            var cancelCandidate = await DiscoverFile("cancel.png", png);
            try { await service.LoadDiscoveredAsync(cancelCandidate, token: cancel.Token); throw new InvalidOperationException("automatic cancel lost"); }
            catch (OperationCanceledException) { }
            await VerifyNonWaitingGateAsync(
                (hold, token) => service.LoadDiscoveredAsync(cancelCandidate, token: token,
                    observePhase: (phase, _) =>
                    {
                        if (phase == GenerationIngestionPhase.Catalog) hold();
                    }),
                result => result.Status == GenerationMetadataLoadStatus.Busy, "coordinator gate");
            Require((await service.LoadDiscoveredAsync(cancelCandidate)).Status == GenerationMetadataLoadStatus.Stored, "cancel did not poison gate");
            Console.WriteLine("[metadata-825-coordinator] real unvisited extraction, compressed save, stable negative skip, changed/disabled/deleted/locked source and cancellation passed");

            var explicitCached = await service.LoadAsync(library.Id, "unvisited.png");
            Require(explicitCached.Status == GenerationMetadataLoadStatus.Cached && explicitCached.MetadataBytesRead == 0 &&
                explicitCached.Document?.Source == document.Source, "independent explicit cache read");
            var explicitRefresh = await service.RefreshAsync(library.Id, "unvisited.png");
            Require(explicitRefresh.Status == GenerationMetadataLoadStatus.Refreshed && explicitRefresh.MetadataBytesRead > 0 &&
                explicitRefresh.Document?.Source == document.Source, "independent explicit refresh");
            var revision = await repository.GetDiscoveredGenerationMetadataEntryAsync(document.Source, "unvisited.png");
            Require(revision?.CacheRevision == 2, "independent refresh CAS token");
            Require(!await repository.RefreshDiscoveredGenerationMetadataAsync(document,"unvisited.png",1), "stale independent refresh");
            Require(await repository.SetLibraryEnabledAsync(library.Id,false), "disable independent library");
            Require((await service.LoadAsync(library.Id,"unvisited.png")).Document is null &&
                await repository.GetDiscoveredGenerationMetadataEntryAsync(document.Source,"unvisited.png") is null &&
                !await repository.RefreshDiscoveredGenerationMetadataAsync(document,"unvisited.png",2), "disabled read and refresh");
            Require(await repository.SetLibraryEnabledAsync(library.Id,true), "enable independent library");

            // Simulate missed watcher event: rewrite content while keeping stat.
            // Reconciler must use generation-only fast identity, without needing
            // a technical row. Change the container signature to an unsupported
            // one without changing size or modification time.
            string independentPath = Path.Combine(root,"unvisited.png");
            DateTime oldTime = File.GetLastWriteTimeUtc(independentPath);
            byte[] replacementBytes = new byte[png.Length];
            replacementBytes[0] = 42;
            File.WriteAllBytes(independentPath,replacementBytes);
            File.SetLastWriteTimeUtc(independentPath,oldTime);
            var stat = new FileInfo(independentPath);
            Require(stat.Length == document.Source.Size && stat.LastWriteTimeUtc.Ticks == document.Source.ModifiedUtcTicks,
                "same stat fixture");
            using (var handle = new FileStream(independentPath,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                var changedIdentity = FileSourceIdentityProbe.ReadFast(handle);
                Require(changedIdentity is not null && changedIdentity.BytesHashed == 0 &&
                    changedIdentity.Value != document.Source.Identity, "same-stat changed fast identity");
            }
            Require((await service.LoadAsync(library.Id,"unvisited.png")).Document is null, "same-stat old cache hidden before reconcile");
            var reconciled = await new LibraryReconciler(repository).ReconcileAsync(library.Id);
            Require(reconciled.Completed,"actual reconcile");
            var revised = await repository.GetAssetAsync(library.Id,"unvisited.png") ?? throw new InvalidOperationException();
            Require(revised.SourceRevision > document.Source.Revision && revised.SourceIdentity is null,"independent source revision advanced");
            Require(await repository.GetGenerationMetadataAsync(document.Source) is null,"old independent cache no longer current");
            var next = (await repository.DiscoverGenerationMetadataAsync(revised.Id-1,revised.Id,1)).Items.Single();
            var reparsed = await service.LoadDiscoveredAsync(next);
            Require(reparsed.Status == GenerationMetadataLoadStatus.Stored && reparsed.Document?.Status == MetadataStatus.Unsupported,
                "same-stat change reprocessed");
            Console.WriteLine("[metadata-825-reconcile] independent explicit cache/refresh, enabled CAS and same-stat reconciliation passed");

            // Separate catalog isolates pump tests from other smoke fixtures.
            string pumpRoot=Path.Combine(root,"pump");
            Directory.CreateDirectory(pumpRoot);
            var pumpDb=new LibraryDatabase(Path.Combine(pumpRoot,"catalog.db"));
            await pumpDb.InitializeAsync();
            var pumpRepo=new LibraryRepository(pumpDb);
            var pumpLibrary=await pumpRepo.RegisterLibraryAsync("Pump",pumpRoot);
            var pump=new GenerationMetadataIngestionPump(pumpRepo,new GenerationMetadataCoordinator(pumpRepo));
            async Task<AssetInfo> AddPumpFile(string name)
            {
                string file=Path.Combine(pumpRoot,name);
                File.WriteAllBytes(file,png);
                var info=new FileInfo(file);
                await pumpRepo.UpsertAssetsAsync(pumpLibrary.Id,[new AssetUpsert(name,info.Length,new DateTimeOffset(info.LastWriteTimeUtc))]);
                return await pumpRepo.GetAssetAsync(pumpLibrary.Id,name)??throw new InvalidOperationException();
            }
            var first=await AddPumpFile("first.png");
            var blocked=await AddPumpFile("blocked.png");
            for(int i=0;i<9;i++) await AddPumpFile($"extra-{i:D2}.png");
            await VerifyNonWaitingGateAsync(
                (hold, token) => pump.RunSliceAsync(() => { hold(); return true; }, token),
                result => result.Status == GenerationIngestionSliceStatus.Busy, "ingestion gate");
            var projectionGate = new GenerationSearchProjectionPump(pumpRepo, pumpLibrary.Id);
            await VerifyNonWaitingGateAsync(
                (hold, token) => projectionGate.RunSliceAsync(() => { hold(); return true; }, token),
                result => result.Status == GenerationSearchSliceStatus.Busy, "projection gate");
            Require((await projectionGate.RunSliceAsync(() => false)).Status
                    == GenerationSearchSliceStatus.Paused,
                "projection gate recovered after owner cancellation");
            Console.WriteLine("[warning-audit-nonwaiting-gates] PASS contender Busy, cancellation token isolation, owner recovery");
            var paused=await pump.RunSliceAsync(()=>false);
            Require(paused.Status==GenerationIngestionSliceStatus.Paused&&paused.Scanned==0&&paused.Attempted==0,"paused before discovery");
            int checks=0;
            var partial=await pump.RunSliceAsync(()=>++checks<=2);
            Require(partial.Status==GenerationIngestionSliceStatus.Paused&&partial.Attempted==1&&partial.Stored==1&&
                partial.AfterId==first.Id&&partial.Scanned<=GenerationMetadataIngestionPump.SlicePageSize,"pause preserves cursor");
            var late=await AddPumpFile("late.png");
            int totalStored=partial.Stored,totalDeferred=0,slices=0;
            using(var locked=new FileStream(Path.Combine(pumpRoot,"blocked.png"),FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            {
                while(true)
                {
                    var slice=await pump.RunSliceAsync(()=>true);
                    Require(slice.Scanned<=8&&slice.Attempted<=8&&slice.Horizon<late.Id,"bounded fixed horizon");
                    totalStored+=slice.Stored;totalDeferred+=slice.Deferred;
                    Require(++slices<20,"finite sweep");
                    if(slice.Status==GenerationIngestionSliceStatus.SweepCompleted)break;
                }
            }
            Require(totalStored==10&&totalDeferred==1,"one locked candidate deferred, late outside horizon");
            // New pump represents loss of the in-memory cursor on restart:
            // completed caches persist, deferred and late candidates remain eligible.
            pump=new GenerationMetadataIngestionPump(pumpRepo,new GenerationMetadataCoordinator(pumpRepo));
            int nextStored=0;slices=0;
            while(true)
            {
                var slice=await pump.RunSliceAsync(()=>true);
                nextStored+=slice.Stored;
                Require(slice.Scanned<=8&&slice.Attempted<=8&&slice.Deferred==0,"restart sweep");
                Require(++slices<20,"finite restart sweep");
                if(slice.Status==GenerationIngestionSliceStatus.SweepCompleted)break;
            }
            Require(nextStored==2,"restart processes only deferred and late");
            var finalPage=await pumpRepo.DiscoverGenerationMetadataAsync(0,await pumpRepo.GetGenerationMetadataDiscoveryHorizonAsync());
            Require(finalPage.Current==12&&finalPage.Items.Count==0,"all current after restart");
            try { await pump.RunSliceAsync(()=>true,cancel.Token);throw new InvalidOperationException("pump cancel lost"); }
            catch(OperationCanceledException){}
            Require(GenerationMetadataIngestionPump.RecommendedDelay(GenerationIngestionSliceStatus.SweepCompleted)>TimeSpan.Zero&&
                GenerationMetadataIngestionPump.RecommendedDelay(GenerationIngestionSliceStatus.Busy)>TimeSpan.Zero,"bounded retry delay");
            Console.WriteLine("[metadata-825-pump] bounded slices, pause/resume cursor, deferred lock, finite horizon, restart and cancellation passed");

            string otherRoot=Path.Combine(root,"other-pump");
            Directory.CreateDirectory(otherRoot);
            var otherLibrary=await pumpRepo.RegisterLibraryAsync("Other",otherRoot);
            string otherPath=Path.Combine(otherRoot,"other.png");
            File.WriteAllBytes(otherPath,png);
            var otherInfo=new FileInfo(otherPath);
            await pumpRepo.UpsertAssetsAsync(otherLibrary.Id,[new AssetUpsert("other.png",otherInfo.Length,new DateTimeOffset(otherInfo.LastWriteTimeUtc))]);
            var scoped=new GenerationMetadataIngestionPump(pumpRepo,new GenerationMetadataCoordinator(pumpRepo),pumpLibrary.Id);
            int scopedStored=0;slices=0;
            while(true)
            {
                var slice=await scoped.RunSliceAsync(()=>true);
                scopedStored+=slice.Stored;
                Require(++slices<20,"finite scoped sweep");
                if(slice.Status==GenerationIngestionSliceStatus.SweepCompleted)break;
            }
            Require(scopedStored==0,"inactive library untouched");
            var other=await pumpRepo.GetAssetAsync(otherLibrary.Id,"other.png")??throw new InvalidOperationException();
            Require((await pumpRepo.DiscoverGenerationMetadataAsync(other.Id-1,other.Id,1)).Items.Count==1,"inactive work remains eligible");
            Console.WriteLine("[metadata-825-scope] attached library scope preserves inactive candidates");

            // Existing 12 current assets precede a dense tail of new files.
            // A wide discovery page must not turn into a wide extraction slice.
            for(int i=0;i<20;i++) await AddPumpFile($"adaptive-{i:D2}.png");
            var adaptive=new GenerationMetadataIngestionPump(pumpRepo,new GenerationMetadataCoordinator(pumpRepo),
                pumpLibrary.Id,adaptiveDiscovery:true);
            var headPage=await adaptive.RunSliceAsync(()=>true);
            Require(headPage.Scanned==8&&headPage.Attempted==0&&
                headPage.Status==GenerationIngestionSliceStatus.Progress,"adaptive initial narrow page");
            var widePage=await adaptive.RunSliceAsync(()=>true);
            Require(widePage.Scanned>8&&widePage.Scanned<=128&&widePage.Attempted is >=1 and <=8&&
                widePage.Stored==widePage.Attempted&&widePage.Status==GenerationIngestionSliceStatus.Progress,
                "wide read bounded extraction");
            long last=widePage.AfterId;
            var pausedWide=await adaptive.RunSliceAsync(()=>false);
            Require(pausedWide.AfterId==last&&pausedWide.Attempted==0,"wide cursor retained on pause");
            int adaptiveStored=widePage.Stored;slices=0;
            while(true)
            {
                var slice=await adaptive.RunSliceAsync(()=>true);
                Require(slice.Scanned<=128&&slice.Attempted<=8&&slice.Deferred==0,"adaptive bounds");
                adaptiveStored+=slice.Stored;
                Require(++slices<30,"adaptive finite sweep");
                if(slice.Status==GenerationIngestionSliceStatus.SweepCompleted)break;
            }
            Require(adaptiveStored==20,"wide page did not lose candidates");
            var remaining=await pumpRepo.DiscoverGenerationMetadataAsync(0,await pumpRepo.GetGenerationMetadataDiscoveryHorizonAsync());
            Require(remaining.Current==32&&remaining.Items.Count==1&&remaining.Items[0].Source.LibraryId==otherLibrary.Id,
                "adaptive scope and all active rows current");
            Console.WriteLine("[metadata-825-adaptive] sparse-to-dense wide discovery, eight-attempt cap, pause cursor and no lost candidates passed");

            // Candidate phase-boundary yield: the inactive-library fixture is
            // deliberately still unprocessed. Retain the same cursor across all
            // three yields, and commit only after the foreground gate opens.
            var phaseService=new GenerationMetadataCoordinator(pumpRepo);
            bool allowPhase=true;
            GenerationIngestionPhase? stopAt=null;
            var phasePump=new GenerationMetadataIngestionPump(pumpRepo,phaseService,otherLibrary.Id,
                adaptiveDiscovery:true,cooperativeCandidate:true,
                observePhase:(phase,ms)=>{if(phase==stopAt)allowPhase=false;},adaptiveScopedDiscovery:true);
            var firstNarrow=await phasePump.RunSliceAsync(()=>allowPhase);
            Require(firstNarrow.Status==GenerationIngestionSliceStatus.Progress&&firstNarrow.Attempted==0,
                "phase pump inactive prefix");
            Require(!firstNarrow.UsedScopedWindow,"adaptive scope begins global");
            // Exact selected-policy state transitions, including narrow and
            // partial-page reset. Actual window SQL parity is tested separately.
            GenerationMetadataDiscoveryPage EmptyWide(int scanned,int current=0) =>
                new(0,false,scanned,current,0,0,0,[]);
            int emptyWide=GenerationMetadataIngestionPump.NextEmptyWidePages(0,128,EmptyWide(128));
            Require(emptyWide==1&&!GenerationMetadataIngestionPump.UseConservativeWindow(emptyWide,128),
                "one empty wide page insufficient");
            emptyWide=GenerationMetadataIngestionPump.NextEmptyWidePages(emptyWide,128,EmptyWide(128));
            Require(emptyWide==2&&GenerationMetadataIngestionPump.UseConservativeWindow(emptyWide,128)&&
                !GenerationMetadataIngestionPump.UseConservativeWindow(emptyWide,8),"two empty wide pages, wide only");
            Require(GenerationMetadataIngestionPump.NextEmptyWidePages(emptyWide,128,EmptyWide(128,1))==0&&
                GenerationMetadataIngestionPump.NextEmptyWidePages(emptyWide,128,EmptyWide(127))==0&&
                GenerationMetadataIngestionPump.NextEmptyWidePages(emptyWide,8,EmptyWide(8))==0,
                "matched, partial and narrow reset");
            long retained=firstNarrow.AfterId;
            foreach(var phase in new[]{GenerationIngestionPhase.Catalog,GenerationIngestionPhase.IdentityGuard,GenerationIngestionPhase.Parse})
            {
                stopAt=phase;allowPhase=true;
                var yielded=await phasePump.RunSliceAsync(()=>allowPhase);
                Require(!yielded.UsedScopedWindow&&yielded.Status==GenerationIngestionSliceStatus.Paused&&yielded.Stored==0&&
                    yielded.Deferred==0&&yielded.Attempted==1&&yielded.AfterId==retained,
                    "phase yield preserves cursor "+phase);
                Require((await pumpRepo.DiscoverGenerationMetadataAsync(other.Id-1,other.Id,1)).Items.Count==1,
                    "phase yield never persisted "+phase);
                if(phase==GenerationIngestionPhase.Parse)
                    Require(yielded.MetadataBytesRead>0,"discarded parse bytes accounted");
                // Opening exclusively proves that the read guard was released on yield.
                using var exclusive=new FileStream(otherPath,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            }
            stopAt=null;allowPhase=true;
            int resumedStores=0;
            for(int i=0;;i++)
            {
                Require(i<30,"phase retry finite");
                var resumed=await phasePump.RunSliceAsync(()=>allowPhase);
                resumedStores+=resumed.Stored;
                Require(resumed.Deferred==0,"phase retry no deferred");
                if(resumed.Status==GenerationIngestionSliceStatus.SweepCompleted)break;
            }
            Require(resumedStores==1,"phase retry exactly one store");
            var phaseCached=await phaseService.LoadAsync(otherLibrary.Id,"other.png");
            Require(phaseCached.Status==GenerationMetadataLoadStatus.Cached&&
                phaseCached.Document is not null&&
                (await pumpRepo.GetGenerationMetadataEntryAsync(phaseCached.Document.Source))?.CacheRevision==1&&
                File.ReadAllBytes(otherPath).SequenceEqual(png),"phase retry original and cache revision");
            Console.WriteLine("[metadata-827-phase-yield] catalog/identity/parse pause, cursor and guard release, exactly one resumed store passed");

            // Fault injection at the real worker's eligibility callback: no
            // fake successful store, no DB corruption, and real retry delays.
            var pendingFault=await AddPumpFile("worker-fault.png");
            var faultPump=new GenerationMetadataIngestionPump(pumpRepo,new GenerationMetadataCoordinator(pumpRepo),pumpLibrary.Id,true);
            int faultCalls=0;
            var faultWorker=new GenerationMetadataIngestionWorker(faultPump,()=>
            {
                Interlocked.Increment(ref faultCalls);
                throw new InvalidOperationException("fixture private message must not escape diagnostics");
            });
            await using(faultWorker)
            {
                await faultWorker.Completion.WaitAsync(TimeSpan.FromSeconds(30));
                var snapshot=faultWorker.Snapshot();
                Require(!snapshot.Running&&snapshot.SliceFailures==4&&snapshot.Stored==0&&
                    snapshot.CompletedSweeps==0&&snapshot.TerminalFault==nameof(InvalidOperationException)&&
                    Volatile.Read(ref faultCalls)==4,"worker bounded terminal fault and sanitized diagnostics");
            }
            await faultWorker.DisposeAsync();
            Require(faultWorker.Completion.IsCompletedSuccessfully,"terminal worker joined twice");
            var pendingPage=await pumpRepo.DiscoverGenerationMetadataAsync(pendingFault.Id-1,pendingFault.Id,1);
            Require(pendingPage.Items.Count==1&&pendingPage.Current==0,"terminal fault leaves pending asset eligible");

            // A transient exception does not poison the gate or become a
            // negative cache. The same worker can resume and commit.
            int recoverCalls=0;
            var recovering=new GenerationMetadataIngestionWorker(faultPump,()=>
            {
                if(Interlocked.Increment(ref recoverCalls)==1)throw new IOException("transient fixture");
                return true;
            });
            await using(recovering)
            {
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while(recovering.CompletedSweeps==0)
                {
                    Require(!recovering.Completion.IsCompleted,"recoverable worker stopped");
                    await Task.Delay(20,deadline.Token);
                }
                var snapshot=recovering.Snapshot();
                Require(snapshot.Running&&snapshot.Stored==1&&snapshot.Deferred==0&&
                    snapshot.SliceFailures==1&&snapshot.TerminalFault is null,"transient fault recovered");
            }
            Require(recovering.Completion.IsCompletedSuccessfully,"recovered worker joined");
            Require((await pumpRepo.DiscoverGenerationMetadataAsync(pendingFault.Id-1,pendingFault.Id,1)).Current==1,
                "recovered worker actually committed");

            // Dispose during real retry backoff. No new attempts after join.
            var backoffEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int backoffCalls=0;
            var backoffWorker=new GenerationMetadataIngestionWorker(faultPump,()=>
            {
                Interlocked.Increment(ref backoffCalls);
                backoffEntered.TrySetResult();
                throw new IOException("backoff fixture");
            });
            await using(backoffWorker)
            {
                await backoffEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await backoffWorker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                Require(backoffWorker.Completion.IsCompletedSuccessfully&&
                    backoffWorker.SliceFailures==1&&backoffWorker.TerminalFault is null&&
                    Volatile.Read(ref backoffCalls)==1,"cancellation during retry joins without another attempt");
            }
            Console.WriteLine("[metadata-825-worker-fault] four-failure stop, sanitized diagnostics, transient recovery and cancellation during backoff passed");

            // #827: hold the old owner's lease after its worker has joined,
            // exactly as Runtime does through catalog teardown. A cancelled
            // contender must not release it; a surviving contender must wait.
            using var ownerGate=new SemaphoreSlim(1,1);
            var firstLease=new GenerationIngestionLease(ownerGate);
            var oldWorker=new GenerationMetadataIngestionWorker(
                new GenerationMetadataIngestionPump(pumpRepo,new GenerationMetadataCoordinator(pumpRepo),pumpLibrary.Id,true),
                ()=>true,firstLease);
            try
            {
                await using(oldWorker)
                {
                    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    while(oldWorker.CompletedSweeps==0)
                        await Task.Delay(20,deadline.Token);
                    Require(firstLease.IsHeld&&ownerGate.CurrentCount==0,"old worker acquired owner");
                }
                Require(oldWorker.Completion.IsCompletedSuccessfully&&firstLease.IsHeld,
                    "old owner retained through teardown after worker join");
                var newAsset=await AddPumpFile("owner-handoff.png");
                var cancelledLease=new GenerationIngestionLease(ownerGate);
                var cancelledWorker=new GenerationMetadataIngestionWorker(
                    new GenerationMetadataIngestionPump(pumpRepo,new GenerationMetadataCoordinator(pumpRepo),pumpLibrary.Id,true),
                    ()=>throw new InvalidOperationException("cancelled waiter executed work"),cancelledLease);
                await using(cancelledWorker)
                {
                    Require(cancelledWorker.Snapshot().WaitingForOwner,"contender waiting");
                    await cancelledWorker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                }
                cancelledLease.Release();
                Require(cancelledWorker.Completion.IsCompletedSuccessfully&&!cancelledLease.IsHeld&&
                    cancelledWorker.SliceFailures==0&&ownerGate.CurrentCount==0,"cancelled contender did not release owner");

                var nextLease=new GenerationIngestionLease(ownerGate);
                var nextWorker=new GenerationMetadataIngestionWorker(
                    new GenerationMetadataIngestionPump(pumpRepo,new GenerationMetadataCoordinator(pumpRepo),pumpLibrary.Id,true),
                    ()=>true,nextLease);
                try
                {
                    await using(nextWorker)
                    {
                        Require(nextWorker.Snapshot().WaitingForOwner&&nextWorker.Stored==0&&
                            !nextLease.IsHeld,"new worker waits without processing");
                        var beforeHandoff=await pumpRepo.DiscoverGenerationMetadataAsync(newAsset.Id-1,newAsset.Id,1);
                        Require(beforeHandoff.Items.Count==1,"new asset pending before handoff");
                        firstLease.Release();
                        firstLease.Release(); // idempotent, cannot release next owner
                        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        while(nextWorker.CompletedSweeps==0)
                        {
                            Require(!nextWorker.Completion.IsCompleted,"next worker stopped while acquiring owner");
                            await Task.Delay(20,deadline.Token);
                        }
                        Require(nextLease.IsHeld&&!nextWorker.Snapshot().WaitingForOwner&&
                            nextWorker.Stored==1&&nextWorker.SliceFailures==0&&
                            (await pumpRepo.DiscoverGenerationMetadataAsync(newAsset.Id-1,newAsset.Id,1)).Current==1,
                            "surviving contender took owner and stored exact pending asset");
                    }
                    Require(nextWorker.Completion.IsCompletedSuccessfully&&nextLease.IsHeld,
                        "next owner retained until teardown");
                }
                finally
                {
                    await nextWorker.DisposeAsync();
                    nextLease.Release();
                }
            }
            finally
            {
                await oldWorker.DisposeAsync();
                firstLease.Release();
            }
            Require(ownerGate.CurrentCount==1,"all owner leases released exactly once");
            Console.WriteLine("[metadata-827-handoff] retained owner after join, cancelled waiter isolation, automatic handoff and real store passed");
        }
        finally
        {
            LibraryDatabase.ClearPools();
            Directory.Delete(root, recursive: true);
        }
    }
}
