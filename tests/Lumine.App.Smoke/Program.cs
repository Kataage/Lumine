using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumine.App;
using Lumine.Core;
using Lumine.Diagnostics;
using Lumine.Image;
using Lumine.Library;
using Lumine.Viewer;
using NetVips;
using Microsoft.Data.Sqlite;

static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static bool DetailImageHasSource(
    DetailViewerControl detail)
{
    var field =
        typeof(DetailViewerControl).GetField(
            "_image",
            BindingFlags.Instance
            | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException(
            "DetailViewerControl._image was not found.");

    var image =
        field.GetValue(detail)
            as Avalonia.Controls.Image
        ?? throw new InvalidOperationException(
            "DetailViewerControl._image was not an Avalonia Image.");

    return image.Source is not null;
}

static IEnumerable<Control> EnumeratePanelTree(
    Control root)
{
    yield return root;

    if (root is not Panel panel)
    {
        yield break;
    }

    foreach (var child in panel.Children
                 .OfType<Control>())
    {
        foreach (var descendant in
                 EnumeratePanelTree(child))
        {
            yield return descendant;
        }
    }
}


static double RelativeLuminance(Color color)
{
    static double Channel(byte value)
    {
        var normalized = value / 255d;
        return normalized <= 0.04045
            ? normalized / 12.92
            : Math.Pow(
                (normalized + 0.055) / 1.055,
                2.4);
    }

    return
        (0.2126 * Channel(color.R))
        + (0.7152 * Channel(color.G))
        + (0.0722 * Channel(color.B));
}

static double ContrastRatio(
    Color foreground,
    Color background)
{
    var first = RelativeLuminance(foreground);
    var second = RelativeLuminance(background);
    var lighter = Math.Max(first, second);
    var darker = Math.Min(first, second);
    return (lighter + 0.05) / (darker + 0.05);
}

static void WriteBmp24(
    string path,
    int width,
    int height)
{
    var rowStride =
        checked(((width * 3 + 3) / 4) * 4);
    const int pixelOffset = 54;
    var bytes = new byte[
        checked(pixelOffset + (rowStride * height))];

    bytes[0] = (byte)'B';
    bytes[1] = (byte)'M';
    BinaryPrimitives.WriteUInt32LittleEndian(
        bytes.AsSpan(2, 4),
        checked((uint)bytes.Length));
    BinaryPrimitives.WriteUInt32LittleEndian(
        bytes.AsSpan(10, 4),
        pixelOffset);
    BinaryPrimitives.WriteUInt32LittleEndian(
        bytes.AsSpan(14, 4),
        40);
    BinaryPrimitives.WriteInt32LittleEndian(
        bytes.AsSpan(18, 4),
        width);
    BinaryPrimitives.WriteInt32LittleEndian(
        bytes.AsSpan(22, 4),
        height);
    BinaryPrimitives.WriteUInt16LittleEndian(
        bytes.AsSpan(26, 2),
        1);
    BinaryPrimitives.WriteUInt16LittleEndian(
        bytes.AsSpan(28, 2),
        24);

    for (var y = 0; y < height; y++)
    {
        var storedY = height - 1 - y;
        var row =
            pixelOffset + (storedY * rowStride);

        for (var x = 0; x < width; x++)
        {
            var offset = row + (x * 3);
            bytes[offset] = (byte)(56 + x + y);
            bytes[offset + 1] = (byte)(34 + y);
            bytes[offset + 2] = (byte)(12 + x);
        }
    }

    File.WriteAllBytes(path, bytes);
}

TagDictionaryKeySmoke.Run();
GenerationMetadataCoordinatorSmoke.RunAsync().GetAwaiter().GetResult();

const string VisualOutputPrefix =
    "--visual-output=";
var visualOutputArgument =
    args.FirstOrDefault(
        static argument =>
            argument.StartsWith(
                VisualOutputPrefix,
                StringComparison.Ordinal));
var visualOutputValue =
    visualOutputArgument is null
        ? null
        : visualOutputArgument[
            VisualOutputPrefix.Length..];
if (visualOutputArgument is not null
    && string.IsNullOrWhiteSpace(
        visualOutputValue))
{
    throw new ArgumentException(
        "--visual-output requires a directory.");
}

var visualOutputDirectory =
    visualOutputValue is null
        ? null
        : Path.GetFullPath(
            visualOutputValue);

var visualEvidenceNames =
    new HashSet<string>(
        StringComparer.Ordinal);
if (visualOutputDirectory is not null)
{
    Directory.CreateDirectory(
        visualOutputDirectory);
    var manifestPath =
        Path.Combine(
            visualOutputDirectory,
            "manifest.tsv");
    File.WriteAllText(
        manifestPath,
        "surface\tpixels\tbytes"
        + Environment.NewLine);
}

void CaptureVisualEvidence(
    Window window,
    string name)
{
    if (visualOutputDirectory is null)
    {
        return;
    }

    // Nested overlay popups can need multiple headless render passes
    // before Skia paints their full content (not just popup geometry).
    for (var renderPass = 0;
         renderPass < 3;
         renderPass++)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform
            .ForceRenderTimerTick();
    }
    Dispatcher.UIThread.RunJobs();

    using var frame =
        window.CaptureRenderedFrame()
        ?? throw new InvalidOperationException($"Visual evidence '{name}' did not render a frame.");
    Require(
        frame.PixelSize.Width > 0
        && frame.PixelSize.Height > 0,
        $"Visual evidence '{name}' produced an empty frame.");

    var outputPath =
        Path.Combine(
            visualOutputDirectory,
            name + ".png");
    frame.Save(
        outputPath, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);

    var outputInfo =
        new FileInfo(
            outputPath);
    Require(
        outputInfo.Exists
        && outputInfo.Length > 1024,
        $"Visual evidence '{name}' was not persisted as a non-empty PNG.");

    visualEvidenceNames.Add(
        name);
    File.AppendAllText(
        Path.Combine(
            visualOutputDirectory,
            "manifest.tsv"),
        $"{name}\t{frame.PixelSize.Width}x{frame.PixelSize.Height}\t{outputInfo.Length}"
        + Environment.NewLine);
}

async Task WaitForVisualPickerSpectrumAsync(
    TagColorEditor editor,
    string context)
{
    const int maxAttempts = 200;

    for (var attempt = 0;
         attempt < maxAttempts;
         attempt++)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform
            .ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();

        if (editor.VisualPickerFlyoutOpenForSmoke
            && editor.VisualPickerFlyoutHasSpectrumForSmoke
            && editor.VisualPickerSpectrumRenderedForSmoke)
        {
            return;
        }

        await Task.Delay(10);
    }

    throw new InvalidOperationException(
        $"{context} did not finish rendering the real ColorPicker spectrum within {maxAttempts * 10} ms.");
}

var root = Path.Combine(
    Path.GetTempPath(),
    $"lumine-app-smoke-{Guid.NewGuid():N}");
var libraryRoot = Path.Combine(root, "library");
var cacheRoot = Path.Combine(root, "cache");
var databasePath = Path.Combine(root, "library.db");
var sourcePath = Path.Combine(libraryRoot, "adapter-source.png");
var replacementPath = Path.Combine(root, "adapter-replacement.png");
var bmpPath = Path.Combine(libraryRoot, "adapter-source.bmp");

Directory.CreateDirectory(libraryRoot);

// The persisted enum values are not in UI display order; both surfaces must
// use one explicit roster and retain the original labels/default behavior.
AssetSortOrder[] expectedSortRoster =
[
    AssetSortOrder.ModifiedNewest, AssetSortOrder.ModifiedOldest,
    AssetSortOrder.CreatedNewest, AssetSortOrder.CreatedOldest,
    AssetSortOrder.FileNameAscending, AssetSortOrder.FileNameDescending,
    AssetSortOrder.FileSizeLargest, AssetSortOrder.FileSizeSmallest,
    AssetSortOrder.RatingHighest, AssetSortOrder.RatingLowest,
    AssetSortOrder.StatusAscending, AssetSortOrder.StatusDescending
];
Require(BrowseSortChoice.All.Select(choice => choice.SortOrder).SequenceEqual(expectedSortRoster)
    && BrowseSortChoice.SettingsLabels.Count == expectedSortRoster.Length
    && Enumerable.Range(0, expectedSortRoster.Length).All(index =>
        BrowseSortChoice.FromIndex(index) == expectedSortRoster[index]
        && BrowseSortChoice.IndexOf(expectedSortRoster[index]) == index),
    "Settings and Browse sort order mapping diverged.");
Require(BrowseSortChoice.FromIndex(-1) == AssetSortOrder.ModifiedNewest
    && BrowseSortChoice.FromIndex(expectedSortRoster.Length) == AssetSortOrder.ModifiedNewest
    && BrowseSortChoice.IndexOf((AssetSortOrder)int.MaxValue) == 0,
    "Sort option invalid-value fallback changed.");
Console.WriteLine("[warning-audit-sort-roster] PASS");

var defaultFileTypes =
    new LibraryFileTypePolicy();
Require(
    !defaultFileTypes.IsSupportedPath("contract.heic")
    && !defaultFileTypes.IsSupportedPath("contract.heif")
    && defaultFileTypes.IsSupportedPath("contract.avif"),
    "Library HEIC/HEIF/AVIF advertised-extension contract drifted from #312.");

Exception? smokeFailure = null;
try
{
    // Validate the forensic tool against a KNOWN live file holder before
    // relying on its output during an intermittent SQLite cleanup failure.
    // This runs outside the original timed navigation/SQLite gates.
    var knownLockPath =
        Path.Combine(root, "known-restart-manager-owner.lock");
    File.WriteAllText(knownLockPath, "lock-owner-probe");
    using (var heldLock = new FileStream(
        knownLockPath,
        FileMode.Open,
        FileAccess.ReadWrite,
        FileShare.None))
    {
        var reportedOwners =
            WindowsFileLockOwnerProbe.GetOwners(knownLockPath);
        Require(
            reportedOwners.Any(owner =>
                owner.ProcessId == Environment.ProcessId),
            "Windows Restart Manager failed to identify the known App Smoke process holding a test file; its attribution cannot be trusted.");
    }
    File.Delete(knownLockPath);

    var acceptanceParse =
        RealLibraryAcceptanceOptions.Parse(
        [
            "--core-acceptance",
            $"--library-dir={libraryRoot}",
            $"--data-dir={Path.Combine(root, "acceptance-parse-data")}",
            $"--output={Path.Combine(root, "acceptance-parse.json")}",
            "--mode=smoke",
            "--min-assets=2",
            "--browse-seconds=1",
            "--idle-seconds=1"
        ]);

    Require(
        acceptanceParse.MinimumAssets == 2
        && acceptanceParse.BrowseDuration == TimeSpan.FromSeconds(1)
        && acceptanceParse.IdleDuration == TimeSpan.FromSeconds(1)
        && acceptanceParse.Mode == "smoke",
        "Real-library acceptance CLI options did not parse deterministically.");

    var rawWatcherNoise =
        new LibrarySyncDiagnostics(
            EventsObserved: 1,
            EventsApplied: 0,
            EventsCoalesced: 0,
            Overflows: 0,
            Reconciliations: 0,
            ReconcileFailures: 0,
            RenameOperations: 0,
            Deletes: 0,
            Upserts: 0,
            LastApplyLatencyMs: 0,
            MaxApplyLatencyMs: 0,
            QueueDepth: 0);

    Require(
        !RealLibraryAcceptanceSession.HasTrackedSourceMutation(
            rawWatcherNoise),
        "Raw watcher notification without tracked mutation incorrectly fails real-library acceptance.");
    Require(
        RealLibraryAcceptanceSession.HasTrackedSourceMutation(
            rawWatcherNoise with
            {
                EventsApplied = 1,
                Upserts = 1
            })
        && RealLibraryAcceptanceSession.HasTrackedSourceMutation(
            rawWatcherNoise with
            {
                EventsApplied = 1,
                Deletes = 1
            })
        && RealLibraryAcceptanceSession.HasTrackedSourceMutation(
            rawWatcherNoise with
            {
                EventsApplied = 1,
                RenameOperations = 1
            }),
        "Tracked upsert/delete/rename mutations must remain disqualifying for real-library acceptance.");

    var functionalAcceptanceMetadata =
        new Dictionary<string, string>(
            StringComparer.Ordinal);
    await CoreAcceptanceFunctionalScenario.RunAsync(
        new BenchmarkRecorder(),
        functionalAcceptanceMetadata);

    Require(
        functionalAcceptanceMetadata.TryGetValue(
            "functional.search_metadata",
            out var functionalSearch)
        && functionalSearch == "pass"
        && functionalAcceptanceMetadata.TryGetValue(
            "functional.live_changes",
            out var functionalChanges)
        && functionalChanges == "pass"
        && functionalAcceptanceMetadata.TryGetValue(
            "functional.offline_recovery",
            out var functionalRecovery)
        && functionalRecovery == "pass",
        "Core acceptance isolated filesystem/search scenario did not complete.");

    var originalDataDir =
        Environment.GetEnvironmentVariable(
            "LUMINE_DATA_DIR");
    var originalPortable =
        Environment.GetEnvironmentVariable(
            "LUMINE_PORTABLE");
    try
    {
        Environment.SetEnvironmentVariable(
            "LUMINE_DATA_DIR",
            null);
        Environment.SetEnvironmentVariable(
            "LUMINE_PORTABLE",
            null);

        var explicitPortable =
            AppDataPaths.Resolve(
                ["--portable"]);
        Require(
            explicitPortable.IsPortable
            && explicitPortable.LocationKind
                == AppDataLocationKind.Portable
            && Path.GetFileName(
                explicitPortable.RootPath)
                == "data"
            && Path.GetDirectoryName(
                explicitPortable.SettingsPath)
                == explicitPortable.RootPath
            && Path.GetDirectoryName(
                explicitPortable.DatabasePath)
                == explicitPortable.RootPath,
            "--portable did not resolve to a self-contained executable-local data root.");

        Environment.SetEnvironmentVariable(
            "LUMINE_PORTABLE",
            "1");
        var environmentPortable =
            AppDataPaths.Resolve(
                Array.Empty<string>());
        Require(
            environmentPortable.IsPortable
            && environmentPortable.RootPath
                == explicitPortable.RootPath,
            "LUMINE_PORTABLE=1 did not resolve the portable data root.");

        var productSmokePortable =
            ProductRuntimeSmoke.ResolveDataPaths(
                [
                    ProductRuntimeSmoke.Switch,
                    $"--library-dir={libraryRoot}"
                ]);
        Require(
            productSmokePortable.IsPortable
            && productSmokePortable.RootPath
                == explicitPortable.RootPath,
            "Product runtime smoke bypassed normal portable data resolution when --data-dir was omitted.");

        var productSmokeCustomRoot =
            Path.Combine(
                root,
                "product-smoke-custom-data");
        var productSmokeCustom =
            ProductRuntimeSmoke.ResolveDataPaths(
                [
                    ProductRuntimeSmoke.Switch,
                    $"--data-dir={productSmokeCustomRoot}",
                    $"--library-dir={libraryRoot}"
                ]);
        Require(
            productSmokeCustom.LocationKind
                == AppDataLocationKind.Custom
            && productSmokeCustom.RootPath
                == Path.GetFullPath(
                    productSmokeCustomRoot),
            "Product runtime smoke did not preserve an explicit --data-dir override.");

        var customRoot =
            Path.Combine(
                root,
                "custom-data-location");
        Environment.SetEnvironmentVariable(
            "LUMINE_DATA_DIR",
            customRoot);
        var custom =
            AppDataPaths.Resolve(
                Array.Empty<string>());
        Require(
            custom.LocationKind
                == AppDataLocationKind.Custom
            && custom.RootPath
                == Path.GetFullPath(customRoot),
            "LUMINE_DATA_DIR did not retain explicit custom data-location precedence.");
    }
    finally
    {
        Environment.SetEnvironmentVariable(
            "LUMINE_DATA_DIR",
            originalDataDir);
        Environment.SetEnvironmentVariable(
            "LUMINE_PORTABLE",
            originalPortable);
    }

    var derivativeSettingsPaths = AppDataPaths.FromRoot(Path.Combine(root, "derivative-settings-host"));
    var mosaicExportFolder = Directory.CreateDirectory(Path.Combine(root, "mosaic-export-folder")).FullName;
    var watermarkExportFolder = Directory.CreateDirectory(Path.Combine(root, "watermark-export-folder")).FullName;
    await using (var exportHost = await AppHost.StartAsync(derivativeSettingsPaths))
    {
        Require(exportHost.Settings.MosaicExportFolder is null && exportHost.Settings.WatermarkExportFolder is null,
            "Fresh derivative output folders must be unset.");
        await exportHost.SaveDerivativeExportFolderAsync(ImageDerivativeKind.Mosaic, mosaicExportFolder);
        await exportHost.SaveDerivativeExportFolderAsync(ImageDerivativeKind.Watermark, watermarkExportFolder);
        await exportHost.CompleteCleanShutdownAsync();
    }
    await using (var exportHost = await AppHost.StartAsync(derivativeSettingsPaths))
    {
        Require(exportHost.Settings.MosaicExportFolder == mosaicExportFolder &&
            exportHost.Settings.WatermarkExportFolder == watermarkExportFolder,
            "Independent derivative output folders did not survive restart.");
        await exportHost.SaveDerivativeExportFolderAsync(ImageDerivativeKind.Mosaic, null);
        Require(exportHost.Settings.WatermarkExportFolder == watermarkExportFolder,
            "Clearing mosaic output also changed watermark output.");
        await exportHost.CompleteCleanShutdownAsync();
    }
    await using (var exportHost = await AppHost.StartAsync(derivativeSettingsPaths))
    {
        Require(exportHost.Settings.MosaicExportFolder is null &&
            exportHost.Settings.WatermarkExportFolder == watermarkExportFolder,
            "Cleared and preserved output folders did not survive restart.");
        await exportHost.CompleteCleanShutdownAsync();
    }
    Console.WriteLine("[derivative-settings] PASS independent output destinations and clear across restart");

    var lifecyclePaths =
        AppDataPaths.FromRoot(
            Path.Combine(root, "lifecycle-host"));

    var settingsStore =
        new AppSettingsStore(
            lifecyclePaths.SettingsPath);
    await settingsStore.SaveAsync(
        new AppSettingsDocument
        {
            ResourcePolicy =
                new ResourcePolicySettings
                {
                    ThumbnailQueueCapacity = 17,
                    ThumbnailCacheByteLimit =
                        128L * 1024 * 1024
                }
        });

    await using (var lifecycleHost =
                 await AppHost.StartAsync(
                     lifecyclePaths))
    {
        Require(
            lifecycleHost.ResourcePolicy.ThumbnailQueueCapacity == 17
            && lifecycleHost.ResourcePolicy.ThumbnailCacheByteLimit
                == 128L * 1024 * 1024,
            "Persisted resource settings were not resolved before runtime startup.");
        Require(
            !lifecycleHost.PreviousShutdownWasUnclean,
            "First lifecycle host incorrectly reported an unclean previous shutdown.");

        var initialBrowse =
            BrowsePreferenceResolver.Resolve(
                lifecycleHost.Settings,
                out var initialBrowseWarning);
        Require(
            initialBrowseWarning is null
            && initialBrowse.ViewMode == BrowseViewMode.Grid
            && initialBrowse.Density == 1
            && initialBrowse.SortOrder
                == AssetSortOrder.ModifiedNewest,
            "Fresh browse preferences did not resolve to the product defaults.");

        var initialScanExtensions =
            ScanExtensionPreference.Resolve(
                lifecycleHost.Settings,
                out var initialScanExtensionWarning);
        Require(
            initialScanExtensionWarning is null
            && initialScanExtensions.SequenceEqual(
                LibraryFileTypes.DefaultExtensions,
                StringComparer.Ordinal),
            "Fresh scan-extension preference did not resolve to the product defaults.");

        await lifecycleHost.SaveScanExtensionsAsync(
            [".JPG", "png", "JFIF"]);
        Require(
            ScanExtensionPreference.Resolve(
                    lifecycleHost.Settings,
                    out var savedScanExtensionWarning)
                .SequenceEqual(
                    AppSmokeExpected.RestoredScanExtensions,
                    StringComparer.Ordinal)
            && savedScanExtensionWarning is null,
            "Built-in/custom scan-extension preference was not normalized before persistence.");

        await lifecycleHost.SaveBrowsePreferencesAsync(
            new BrowsePreferences(
                BrowseViewMode.List,
                2,
                AssetSortOrder.FileNameDescending));

        await lifecycleHost.SaveSettingsAsync(
            (lifecycleHost.Settings.ResourcePolicy
                ?? new ResourcePolicySettings()) with
            {
                EncodedThumbnailMemoryByteLimit =
                    512L * 1024 * 1024,
                DecodedThumbnailByteLimit =
                    128L * 1024 * 1024,
                DecodedThumbnailEntryLimit =
                    CoreResourcePolicy.MaxDecodedThumbnailEntryLimit,
                ThumbnailCacheByteLimit =
                    4L * 1024 * 1024 * 1024
            });

        AppHost? unexpectedSecondHost = null;
        try
        {
            unexpectedSecondHost =
                await AppHost.StartAsync(
                    lifecyclePaths);
            throw new InvalidOperationException(
                "Second AppHost acquired the same data-root instance lock.");
        }
        catch (AppAlreadyRunningException)
        {
        }
        finally
        {
            if (unexpectedSecondHost is not null)
            {
                await unexpectedSecondHost.DisposeAsync();
            }
        }

        await lifecycleHost.CompleteCleanShutdownAsync();
    }

    await using (var cleanRestart =
                 await AppHost.StartAsync(
                     lifecyclePaths))
    {
        Require(
            !cleanRestart.PreviousShutdownWasUnclean,
            "Clean lifecycle restart was reported as unclean.");

        var restoredBrowse =
            BrowsePreferenceResolver.Resolve(
                cleanRestart.Settings,
                out var restoredBrowseWarning);
        Require(
            restoredBrowseWarning is null
            && restoredBrowse.ViewMode
                == BrowseViewMode.List
            && restoredBrowse.Density == 2
            && restoredBrowse.SortOrder
                == AssetSortOrder.FileNameDescending,
            "Browse view/density/sort preferences did not persist across restart.");

        var restoredScanExtensions =
            ScanExtensionPreference.Resolve(
                cleanRestart.Settings,
                out var restoredScanExtensionWarning);
        Require(
            restoredScanExtensionWarning is null
            && restoredScanExtensions.SequenceEqual(
                AppSmokeExpected.RestoredScanExtensions,
                StringComparer.Ordinal),
            "Built-in/custom scan-extension preference did not persist across restart.");

        Require(
            cleanRestart.ResourcePolicy
                .EncodedThumbnailMemoryByteLimit
                == 512L * 1024 * 1024,
            "User-facing encoded thumbnail memory budget did not persist across restart.");
        Require(
            cleanRestart.ResourcePolicy
                .ThumbnailCacheByteLimit
                == 4L * 1024 * 1024 * 1024,
            "User-facing persistent thumbnail disk budget did not persist across restart.");
        var restoredViewerOptions =
            ViewerOptions.FromResourcePolicy(
                cleanRestart.ResourcePolicy);
        Require(
            cleanRestart.Settings.ResourcePolicy
                ?.DecodedThumbnailByteLimit
                == 128L * 1024 * 1024
            && cleanRestart.ResourcePolicy
                .DecodedThumbnailByteLimit
                == 128L * 1024 * 1024
            && restoredViewerOptions.DecodedBitmapByteLimit
                == 128L * 1024 * 1024
            && restoredViewerOptions.DecodedBitmapEntryLimit
                == CoreResourcePolicy.MaxDecodedThumbnailEntryLimit
            && cleanRestart.ResourcePolicy
                .EncodedThumbnailMemoryByteLimit
                == 512L * 1024 * 1024,
            "Configured native decoded Bitmap lookahead budget was not preserved independently across restart into ViewerOptions.");

        await cleanRestart.CompleteCleanShutdownAsync();
    }

    var simulatedCrash =
        await AppHost.StartAsync(
            lifecyclePaths);
    await simulatedCrash.DisposeAsync();

    await using (var recovered =
                 await AppHost.StartAsync(
                     lifecyclePaths))
    {
        Require(
            recovered.PreviousShutdownWasUnclean,
            "Unclean-shutdown marker was not detected on restart.");
        await recovered.CompleteCleanShutdownAsync();
    }

    Require(
        !File.Exists(
            lifecyclePaths.RuntimeMarkerPath),
        "Clean recovery left the unclean-shutdown marker behind.");
    Require(
        File.Exists(
            lifecyclePaths.RuntimeLogPath),
        "Bounded runtime event log was not created.");

    var corruptSettingsPaths =
        AppDataPaths.FromRoot(
            Path.Combine(root, "corrupt-settings-host"));
    Directory.CreateDirectory(
        corruptSettingsPaths.RootPath);
    await File.WriteAllTextAsync(
        corruptSettingsPaths.SettingsPath,
        "{ this is not valid json");

    await using (var degradedSettingsHost =
                 await AppHost.StartAsync(
                     corruptSettingsPaths))
    {
        Require(
            !string.IsNullOrWhiteSpace(
                degradedSettingsHost.SettingsWarning),
            "Corrupt settings did not degrade to defaults with a diagnostic warning.");
        await degradedSettingsHost.CompleteCleanShutdownAsync();
    }

    var scanExtensionSettingsPaths =
        AppDataPaths.FromRoot(
            Path.Combine(
                root,
                "scan-extension-settings-host"));
    var scanExtensionSettingsStore =
        new AppSettingsStore(
            scanExtensionSettingsPaths.SettingsPath);
    await scanExtensionSettingsStore.SaveAsync(
        new AppSettingsDocument
        {
            ScanExtensions =
            [
                ".JPG",
                "png",
                ".PNG",
                "JFIF",
                ".bad-ext",
                ""
            ]
        });
    await using (var normalizedScanSettingsHost =
                 await AppHost.StartAsync(
                     scanExtensionSettingsPaths))
    {
        var normalizedScanExtensions =
            ScanExtensionPreference.Resolve(
                normalizedScanSettingsHost.Settings,
                out var normalizedScanWarning);
        Require(
            normalizedScanWarning is null
            && normalizedScanExtensions.SequenceEqual(
                AppSmokeExpected.RestoredScanExtensions,
                StringComparer.Ordinal)
            && !string.IsNullOrWhiteSpace(
                normalizedScanSettingsHost.SettingsWarning),
            "Valid custom scan extensions or invalid-entry startup normalization drifted.");
        await normalizedScanSettingsHost.CompleteCleanShutdownAsync();
    }

    var storagePolicyPaths =
        AppDataPaths.FromRoot(
            Path.Combine(root, "thumbnail-storage-policy-host"));
    Directory.CreateDirectory(
        storagePolicyPaths.ThumbnailCachePath);
    var legacyThumbnail =
        Path.Combine(
            storagePolicyPaths.ThumbnailCachePath,
            "legacy.webp");
    await File.WriteAllBytesAsync(
        legacyThumbnail,
        [1, 2, 3, 4]);

    var originalStorageOverride =
        Environment.GetEnvironmentVariable(
            ThumbnailStoragePreference.EnvironmentVariable);

    try
    {
        Environment.SetEnvironmentVariable(
            ThumbnailStoragePreference.EnvironmentVariable,
            null);

        await using (var defaultStorageHost =
                     await AppHost.StartAsync(
                         storagePolicyPaths))
        {
            Require(
                defaultStorageHost.ThumbnailStorageMode
                    == ThumbnailStorageMode.MemoryOnly,
                "Fresh AppHost did not default to MemoryOnly thumbnail storage.");
            Require(
                !File.Exists(legacyThumbnail),
                "MemoryOnly migration left the active legacy persistent thumbnail file in place.");

            await defaultStorageHost.SaveThumbnailStorageModeAsync(
                ThumbnailStorageMode.PersistentDisk);
            await defaultStorageHost.CompleteCleanShutdownAsync();
        }

        Directory.CreateDirectory(
            storagePolicyPaths.ThumbnailCachePath);
        var preservedPersistentThumbnail =
            Path.Combine(
                storagePolicyPaths.ThumbnailCachePath,
                "preserved.webp");
        await File.WriteAllBytesAsync(
            preservedPersistentThumbnail,
            [5, 6, 7, 8]);

        await using (var persistentStorageHost =
                     await AppHost.StartAsync(
                         storagePolicyPaths))
        {
            Require(
                persistentStorageHost.ThumbnailStorageMode
                    == ThumbnailStorageMode.PersistentDisk
                && File.Exists(
                    preservedPersistentThumbnail),
                "Explicit PersistentDisk preference was not restored without deleting its cache.");

            await persistentStorageHost.SaveThumbnailStorageModeAsync(
                ThumbnailStorageMode.MemoryOnly);
            await persistentStorageHost.CompleteCleanShutdownAsync();
        }

        await using (var migratedBackToMemory =
                     await AppHost.StartAsync(
                         storagePolicyPaths))
        {
            Require(
                migratedBackToMemory.ThumbnailStorageMode
                    == ThumbnailStorageMode.MemoryOnly
                && !File.Exists(
                    preservedPersistentThumbnail),
                "Switching back to MemoryOnly did not retire the persistent display-thumbnail cache.");

            await migratedBackToMemory.CompleteCleanShutdownAsync();
        }

        Environment.SetEnvironmentVariable(
            ThumbnailStoragePreference.EnvironmentVariable,
            "PersistentDisk");

        await using (var overriddenStorageHost =
                     await AppHost.StartAsync(
                         storagePolicyPaths))
        {
            Require(
                overriddenStorageHost.ThumbnailStorageMode
                    == ThumbnailStorageMode.PersistentDisk
                && string.Equals(
                    overriddenStorageHost.Settings.ThumbnailStorageMode,
                    nameof(ThumbnailStorageMode.MemoryOnly),
                    StringComparison.Ordinal),
                "Environment thumbnail-storage override leaked into the persisted product preference.");

            await overriddenStorageHost.CompleteCleanShutdownAsync();
        }
    }
    finally
    {
        Environment.SetEnvironmentVariable(
            ThumbnailStoragePreference.EnvironmentVariable,
            originalStorageOverride);
    }

    VipsRuntimePolicy.EnsureConfigured();

    using (var blank = NetVips.Image.Black(320, 200, bands: 4))
    using (var values = blank.NewFromImage([20, 80, 160, 128]))
    using (var rgba = values.Copy(interpretation: Enums.Interpretation.Srgb))
    {
        rgba.Pngsave(sourcePath);
    }

    using (var blank = NetVips.Image.Black(320, 200, bands: 4))
    using (var values = blank.NewFromImage([180, 40, 70, 128]))
    using (var rgba = values.Copy(interpretation: Enums.Interpretation.Srgb))
    {
        rgba.Pngsave(replacementPath);
    }

    WriteBmp24(
        bmpPath,
        7,
        5);

    var sameStatFixtureLength = Math.Max(
        new FileInfo(sourcePath).Length,
        new FileInfo(replacementPath).Length);
    using (var source = new FileStream(
               sourcePath,
               FileMode.Open,
               FileAccess.Write,
               FileShare.None))
    {
        source.SetLength(sameStatFixtureLength);
    }

    using (var replacement = new FileStream(
               replacementPath,
               FileMode.Open,
               FileAccess.Write,
               FileShare.None))
    {
        replacement.SetLength(sameStatFixtureLength);
    }

    var libraryService = new LibraryService(databasePath);
    await libraryService.InitializeAsync();
    var library = await libraryService.RegisterLibraryAsync(
        "App smoke",
        libraryRoot);
    var scan = await libraryService.ScanAsync(library.Id);
    Require(scan.Completed, "App smoke library scan did not complete.");

    var indexed = await libraryService.GetAssetAsync(
        library.Id,
        "adapter-source.png")
        ?? throw new InvalidOperationException(
            "App smoke source was not indexed.");


    _ = await libraryService.SetUserMetadataAsync(
        library.Id,
        indexed.Id,
        new AssetUserMetadataUpdate(
            Rating: 5,
            Favorite: true,
            Notes: "猫耳 app viewer search",
            Tags: ["viewer-tag"]));

    var viewerQuery = new AssetQuery(
        SearchText: "猫耳",
        RequiredTags: ["viewer-tag"],
        Favorite: true,
        MinRating: 5);
    var viewerQueryCount = await libraryService.CountAssetsAsync(
        library.Id,
        viewerQuery);
    Require(
        viewerQueryCount == 1,
        $"App search query expected one Viewer asset, got {viewerQueryCount}.");

    using var viewerQuerySource = new LibraryViewerQueryPageSource(
        libraryService,
        library.Id,
        viewerQuery,
        viewerQueryCount);
    using (var viewerQueryProvider =
           new CursorPagedViewerAssetProvider(
               viewerQuerySource,
               new ViewerOptions
               {
                   MetadataPageSize = 1,
                   MetadataPageCacheSize = 2,
                   CursorCheckpointStride = 1,
                   CursorCheckpointLimit = 4
               }))
    {
        var searchedViewerAsset =
            await viewerQueryProvider.GetAssetAsync(0);
        Require(
            searchedViewerAsset.Id == indexed.Id
            && string.Equals(
                searchedViewerAsset.RelativePath,
                indexed.RelativePath,
                StringComparison.Ordinal),
            "Search/filter page source did not preserve Library asset identity through the Viewer paging adapter.");
    }

    Require((await viewerQuerySource.GetPageAsync(1)).Items.Single().Id == indexed.Id,
        "Borrowed query source was incorrectly disposed by paging provider.");
    var materializedQuery = viewerQuery with { SortOrder = AssetSortOrder.FileNameAscending };
    using var borrowedMaterializedSource = new LibraryViewerQueryPageSource(
        libraryService, library.Id, materializedQuery, viewerQueryCount);
    using (var borrowedMaterializedProvider = new CursorPagedViewerAssetProvider(
        borrowedMaterializedSource))
    {
        Require((await borrowedMaterializedProvider.GetAssetAsync(0)).Id == indexed.Id,
            "Borrowed materialized-order page changed identity.");
    }
    Require((await borrowedMaterializedSource.GetPageAsync(1)).Items.Single().Id == indexed.Id,
        "Borrowed materialized order was incorrectly disposed.");
    var ownedQuerySource = new LibraryViewerQueryPageSource(
        libraryService, library.Id, materializedQuery, viewerQueryCount);
    using (var ownedQueryProvider = new CursorPagedViewerAssetProvider(
        ownedQuerySource, new ViewerOptions(), ownsSource: true))
    {
        Require((await ownedQueryProvider.GetAssetAsync(0)).Id == indexed.Id,
            "Owned materialized-order page changed identity.");
    }
    try
    {
        await ownedQuerySource.GetPageAsync(1);
        throw new InvalidOperationException("Owned page source was not disposed.");
    }
    catch (ObjectDisposedException)
    {
    }
    ownedQuerySource.Dispose();
    Console.WriteLine("[warning-audit-owned-page-source] PASS");

    var asset = new ViewerAsset(
        indexed.Id,
        indexed.SourceRevision,
        indexed.RelativePath,
        indexed.FileName,
        indexed.FileSize,
        indexed.ModifiedAtUtc.UtcDateTime.Ticks,
        indexed.Width,
        indexed.Height,
        indexed.Format,
        indexed.SourceIdentity,
        indexed.RawWidth,
        indexed.RawHeight,
        indexed.HasAlpha);

    var cache = new ThumbnailCache(cacheRoot);
    await using var pipeline = new ThumbnailPipeline(
        cache,
        new ThumbnailPipelineOptions
        {
            WorkerCount = 1,
            QueueCapacity = 8,
            MaxForegroundBurst = 2
        });
    var provider = new ImageViewerDetailProvider(
        pipeline,
        libraryRoot,
        libraryService,
        library.Id);

    var preview = await provider.RequestPreviewAsync(asset);
    Require(
        File.Exists(preview.CachePath)
        && preview.Width == 320
        && preview.Height == 200,
        "Production Detail adapter failed to produce its persistent preview.");
    Require(
        preview.SourceMetadata is not null
        && preview.SourceMetadata.Width == 320
        && preview.SourceMetadata.Height == 200
        && preview.SourceMetadata.RawWidth == 320
        && preview.SourceMetadata.RawHeight == 200
        && preview.SourceMetadata.HasAlpha,
        "Production Detail adapter did not expose source technical metadata.");

    var persistenceWritesAfterFirstPreview =
        ViewerImageMetadataBridge.MetadataPersistenceWrites;
    Require(
        persistenceWritesAfterFirstPreview == 1,
        "First preview did not persist technical metadata exactly once.");

    var repeatDiagnostics = pipeline.Diagnostics;
    _ = await provider.RequestPreviewAsync(asset);
    Require(
        ViewerImageMetadataBridge.MetadataPersistenceWrites
            == persistenceWritesAfterFirstPreview,
        "Repeated stale ViewerAsset caused duplicate technical metadata DB writes.");
    Require(
        pipeline.Diagnostics.MetadataProbes
            == repeatDiagnostics.MetadataProbes,
        "Repeated stale ViewerAsset reprobed the original instead of using bounded metadata reuse.");

    var persisted = await libraryService.GetAssetAsync(
        library.Id,
        "adapter-source.png")
        ?? throw new InvalidOperationException(
            "Persisted app smoke asset disappeared.");
    Require(
        persisted.Width == 320
        && persisted.Height == 200
        && persisted.RawWidth == 320
        && persisted.RawHeight == 200
        && persisted.HasAlpha == true
        && FileSourceIdentityProbe.IsValid(persisted.SourceIdentity),
        "Image source technical metadata was not persisted through the App composition boundary.");

    await ViewerMetadataPromotionSmoke.RunAsync(root, sourcePath);

    // Exercise actual PNG decoding -> production ImageViewerThumbnailProvider
    // -> background-only coalescer -> guarded SQLite metadata durability.
    // Separate scratch library prevents changing the existing smoke fixture's
    // asset counts and source-revision expectations.
    var realBatchRoot = Path.Combine(root, "viewer-batch-real-assets");
    var realBatchDatabase = Path.Combine(root, "viewer-batch-real.db");
    Directory.CreateDirectory(realBatchRoot);
    const int backgroundFixtureCount = 32;
    for (var index = 0; index < backgroundFixtureCount; index++)
    {
        File.Copy(
            sourcePath,
            Path.Combine(realBatchRoot, $"batch-background-{index:D3}.png"));
    }
    File.Copy(sourcePath, Path.Combine(realBatchRoot, "direct-foreground.png"));
    File.Copy(sourcePath, Path.Combine(realBatchRoot, "direct-interactive.png"));

    var realBatchService = new LibraryService(realBatchDatabase);
    await realBatchService.InitializeAsync();
    var realBatchLibrary = await realBatchService.RegisterLibraryAsync(
        "Viewer metadata production routing smoke", realBatchRoot);
    var realBatchScan = await realBatchService.ScanAsync(realBatchLibrary.Id);
    Require(
        realBatchScan.Completed,
        "Real Viewer metadata route smoke did not index all PNG fixtures.");
    var realBatchPage = await realBatchService.GetAssetPageAsync(
        realBatchLibrary.Id, 64);
    Require(
        realBatchPage.Items.Count == backgroundFixtureCount + 2,
        "Real Viewer metadata route smoke fixture asset count changed.");

    await using (var realBatchPipeline = new ThumbnailPipeline(
                     new ThumbnailCache(
                         Path.Combine(root, "viewer-batch-real-cache")),
                     new ThumbnailPipelineOptions
                     {
                         WorkerCount = 12,
                         QueueCapacity = 64,
                         MaxForegroundBurst = 2,
                         StorageMode = ThumbnailStorageMode.MemoryOnly
                     }))
    {
        var realBatchProvider = new ImageViewerThumbnailProvider(
            realBatchPipeline,
            realBatchRoot,
            realBatchService,
            realBatchLibrary.Id);
        static ViewerAsset ToBatchViewerAsset(AssetInfo indexedAsset) =>
            new(
                indexedAsset.Id,
                indexedAsset.SourceRevision,
                indexedAsset.RelativePath,
                indexedAsset.FileName,
                indexedAsset.FileSize,
                indexedAsset.ModifiedAtUtc.UtcDateTime.Ticks,
                indexedAsset.Width,
                indexedAsset.Height,
                indexedAsset.Format,
                indexedAsset.SourceIdentity,
                indexedAsset.RawWidth,
                indexedAsset.RawHeight,
                indexedAsset.HasAlpha);

        var backgroundAssets = realBatchPage.Items
            .Where(static indexedAsset => indexedAsset.RelativePath.StartsWith(
                "batch-background-", StringComparison.Ordinal))
            .Select(ToBatchViewerAsset)
            .ToArray();
        Require(
            backgroundAssets.Length == backgroundFixtureCount,
            "Real Viewer metadata route omitted background fixtures.");

        static async Task<(ViewerThumbnail Thumbnail, double ElapsedMs)> RequestDirectTimedAsync(
            ImageViewerThumbnailProvider thumbnailProvider,
            ViewerAsset requestedAsset,
            ViewerThumbnailPriority requestedPriority)
        {
            var started = Stopwatch.GetTimestamp();
            var thumbnail = await thumbnailProvider.RequestAsync(
                requestedAsset, requestedPriority);
            return (thumbnail, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        var directSpecs = new[]
        {
            (Name: "direct-foreground.png", Priority: ViewerThumbnailPriority.Foreground),
            (Name: "direct-interactive.png", Priority: ViewerThumbnailPriority.Interactive)
        };
        var realBatcher = ViewerTechnicalMetadataBatcher.For(realBatchService);
        var routeBefore = realBatcher.Diagnostics;
        var directBefore = ViewerImageMetadataBridge.DirectWriteDiagnostics;
        var coldStarted = Stopwatch.GetTimestamp();
        var backgroundTasks = backgroundAssets
            .Select(item => realBatchProvider.RequestAsync(
                item,
                ViewerThumbnailPriority.Background).AsTask())
            .ToArray();
        // Start foreground/interactive work WHILE background decoding and
        // coalescing is active, not after all background tasks have finished.
        // These requests must not enter the background commit queue.
        var directTasks = directSpecs
            .Select(pair => RequestDirectTimedAsync(
                realBatchProvider,
                ToBatchViewerAsset(realBatchPage.Items.Single(row =>
                    string.Equals(row.RelativePath, pair.Name, StringComparison.Ordinal))),
                pair.Priority))
            .ToArray();
        var backgroundResults = await Task.WhenAll(backgroundTasks);
        var directResults = await Task.WhenAll(directTasks);
        var coldElapsed = Stopwatch.GetElapsedTime(coldStarted);
        var routeAfter = realBatcher.Diagnostics;
        var directAfter = ViewerImageMetadataBridge.DirectWriteDiagnostics;
        Require(
            backgroundResults.Length == backgroundFixtureCount
            && backgroundResults.All(static value =>
                value.Width == 256
                && value.Height == 160
                && value.SourceMetadata is not null
                && value.EncodedBytes is { Length: > 0 }),
            "Real background thumbnail provider did not generate all persisted PNG thumbnails.");
        Require(
            routeAfter.QueuedWrites - routeBefore.QueuedWrites
                == backgroundFixtureCount
            && routeAfter.PeakPendingQueueDepth
                <= 128
            && routeAfter.FailedGroups == routeBefore.FailedGroups
            && routeAfter.CompletedWriteLatencyBuckets.Sum()
                - routeBefore.CompletedWriteLatencyBuckets.Sum()
                == backgroundFixtureCount
            && routeAfter.BatchedRows - routeBefore.BatchedRows
                + routeAfter.SingleWriteCommits - routeBefore.SingleWriteCommits
                == backgroundFixtureCount
            && routeAfter.AcceptedBatchedRows - routeBefore.AcceptedBatchedRows
                == routeAfter.BatchedRows - routeBefore.BatchedRows
            && routeAfter.QueuedToSqliteServiceSamples
                - routeBefore.QueuedToSqliteServiceSamples == backgroundFixtureCount
            && routeAfter.SqliteServiceCalls > routeBefore.SqliteServiceCalls
            && routeAfter.SqliteServiceDurationTicks
                > routeBefore.SqliteServiceDurationTicks
            && routeAfter.BatchedCommitSamples - routeBefore.BatchedCommitSamples
                == routeAfter.CommittedBatches - routeBefore.CommittedBatches
            && routeAfter.BatchedCommitDurationTicks > routeBefore.BatchedCommitDurationTicks
            && routeAfter.BatchedCommitDurationTicks
                <= routeAfter.SqliteServiceDurationTicks
            && routeAfter.MaxBatchedCommitDurationTicks > 0
            && routeAfter.QueuedToSqliteServiceTicks
                <= routeAfter.CompletedWriteLatencyTicks
            && directAfter.SuccessfulCommits - directBefore.SuccessfulCommits
                == directSpecs.Length
            && directAfter.TotalCommitTicks > directBefore.TotalCommitTicks
            && directAfter.TotalRepositoryServiceTicks
                > directBefore.TotalRepositoryServiceTicks
            && directAfter.TotalCommitTicks
                <= directAfter.TotalRepositoryServiceTicks
            && directAfter.MaxCommitTicks > 0
            && directAfter.MaxRepositoryServiceTicks >= directAfter.MaxCommitTicks
            && routeAfter.BatchGroups2To8Rows + routeAfter.BatchGroups9To32Rows
                + routeAfter.BatchGroups33To64Rows
                == routeAfter.CommittedBatches
            && ViewerTechnicalMetadataLatencyHistogram.PercentileUpperBoundMs(
                routeAfter.CompletedWriteLatencyBuckets, 95) != "no_samples",
            "Production Viewer background metadata routing, group accounting or latency distribution regressed.");

        foreach (var backgroundAsset in backgroundAssets)
        {
            var persistedBackground = await realBatchService.GetAssetAsync(
                realBatchLibrary.Id, backgroundAsset.RelativePath)
                ?? throw new InvalidOperationException(
                    "Production Viewer background asset disappeared.");
            Require(
                persistedBackground.SourceRevision
                    == backgroundAsset.SourceRevision
                && persistedBackground.Width == 320
                && persistedBackground.Height == 200
                && FileSourceIdentityProbe.IsValid(
                    persistedBackground.SourceIdentity),
                "Production Viewer background thumbnail did not commit guarded source metadata.");
        }

        for (var index = 0; index < directSpecs.Length; index++)
        {
            var persistedDirect = await realBatchService.GetAssetAsync(
                realBatchLibrary.Id, directSpecs[index].Name);
            Require(
                directResults[index].Thumbnail.SourceMetadata is not null
                && directResults[index].Thumbnail.EncodedBytes is { Length: > 0 }
                && directResults[index].ElapsedMs >= 0
                && persistedDirect?.Width == 320
                && persistedDirect.Height == 200
                && FileSourceIdentityProbe.IsValid(persistedDirect.SourceIdentity),
                "Interleaved foreground/interactive thumbnail failed to bypass background queue and persist safely.");
        }

        // Revisit the exact stale ViewerAsset descriptors. The production
        // metadata bridge should recognize persisted source identities and
        // avoid re-queuing any redundant SQLite metadata updates.
        var warmBefore = realBatcher.Diagnostics;
        var warmStarted = Stopwatch.GetTimestamp();
        var warmResults = await Task.WhenAll(backgroundAssets.Select(item =>
            realBatchProvider.RequestAsync(
                item, ViewerThumbnailPriority.Background).AsTask()));
        var warmElapsed = Stopwatch.GetElapsedTime(warmStarted);
        var warmAfter = realBatcher.Diagnostics;
        Require(
            warmResults.Length == backgroundFixtureCount
            && warmResults.All(static thumbnail =>
                thumbnail.SourceMetadata is not null
                && thumbnail.EncodedBytes is { Length: > 0 })
            && warmAfter.QueuedWrites == warmBefore.QueuedWrites
            && warmAfter.CommittedBatches == warmBefore.CommittedBatches
            && warmAfter.SingleWriteCommits == warmBefore.SingleWriteCommits
            && warmAfter.CompletedWriteLatencyBuckets.Sum()
                == warmBefore.CompletedWriteLatencyBuckets.Sum()
            && warmAfter.FailedGroups == warmBefore.FailedGroups,
            "Warm Viewer thumbnail reuse unexpectedly queued duplicate background metadata writes.");

        // Issue #714: hold a real WAL writer so two same-source direct
        // requests race *before* either COMMIT completes. This tests actual
        // production single-flight admission rather than sequential LRU hits.
        var duplicateAsset = ToBatchViewerAsset(realBatchPage.Items.Single(
            item => item.RelativePath == "direct-foreground.png"));
        var originalSource = directResults[0].Thumbnail.SourceMetadata
            ?? throw new InvalidOperationException(
                "Direct Viewer fixture lost its source metadata.");
        var alteredSource = new SourceTechnicalMetadata(
            originalSource.Width + 1,
            originalSource.Height,
            originalSource.RawWidth + 1,
            originalSource.RawHeight,
            originalSource.HasAlpha,
            originalSource.Format,
            originalSource.SourceIdentity,
            false,
            0);
        var joinedBefore = ViewerImageMetadataBridge.JoinedMetadataRequests;
        var committedBefore = ViewerImageMetadataBridge.DirectWriteDiagnostics;
        var storedBefore = ViewerImageMetadataBridge.MetadataPersistenceWrites;
        var duplicatePath = Path.Combine(realBatchRoot, "direct-foreground.png");
        await using (var writerBlock = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = realBatchDatabase,
                Pooling = false
            }.ToString()))
        {
            await writerBlock.OpenAsync();
            using var holdingWriter = writerBlock.BeginTransaction();
            await using (var writerCommand = writerBlock.CreateCommand())
            {
                writerCommand.Transaction = holdingWriter;
                writerCommand.CommandText = """
                    UPDATE libraries
                    SET updated_at_utc_ticks = updated_at_utc_ticks
                    WHERE id = $id;
                    """;
                writerCommand.Parameters.AddWithValue("$id", realBatchLibrary.Id);
                Require(await writerCommand.ExecuteNonQueryAsync() == 1,
                    "Duplicate-write test failed to hold SQLite writer lock.");
            }

            var first = ViewerImageMetadataBridge.PersistAsync(
                realBatchService, realBatchLibrary.Id, duplicateAsset,
                duplicatePath, alteredSource, CancellationToken.None).AsTask();
            var second = ViewerImageMetadataBridge.PersistAsync(
                realBatchService, realBatchLibrary.Id, duplicateAsset,
                duplicatePath, alteredSource, CancellationToken.None).AsTask();
            // A cancelled waiter must not cancel the underlying SQLite owner.
            using var waiterCancellation = new CancellationTokenSource();
            var cancelled = ViewerImageMetadataBridge.PersistAsync(
                realBatchService, realBatchLibrary.Id, duplicateAsset,
                duplicatePath, alteredSource, waiterCancellation.Token).AsTask();
            Require(
                ViewerImageMetadataBridge.JoinedMetadataRequests
                    == joinedBefore + 2,
                "Concurrent identical metadata requests were not joined.");
            waiterCancellation.Cancel();
            try
            {
                await cancelled;
                throw new InvalidOperationException(
                    "Cancelled duplicate waiter unexpectedly persisted.");
            }
            catch (OperationCanceledException) when (
                waiterCancellation.IsCancellationRequested)
            {
                // Expected: owner and other waiter continue independently.
            }
            holdingWriter.Commit();
            await Task.WhenAll(first, second);
        }

        var committedAfter = ViewerImageMetadataBridge.DirectWriteDiagnostics;
        Require(
            committedAfter.SuccessfulCommits == committedBefore.SuccessfulCommits + 1
            && ViewerImageMetadataBridge.MetadataPersistenceWrites
                == storedBefore + 1
            && (await realBatchService.GetAssetAsync(
                realBatchLibrary.Id, "direct-foreground.png"))?.Width
                == originalSource.Width + 1,
            "Identical concurrent Viewer writes caused duplicate SQLite COMMITs.");

        Require(await realBatchService.UpdateTechnicalMetadataAsync(
                realBatchLibrary.Id,
                duplicateAsset.Id,
                duplicateAsset.SourceRevision,
                duplicateAsset.FileSize,
                duplicateAsset.ModifiedAtUtcTicks,
                new AssetTechnicalMetadata(
                    originalSource.Width,
                    originalSource.Height,
                    originalSource.RawWidth,
                    originalSource.RawHeight,
                    originalSource.HasAlpha,
                    originalSource.Format,
                    originalSource.SourceIdentity)),
            "Duplicate-write smoke could not restore the fixture metadata.");

        // A cancellation after a background write entered SQLite releases
        // the caller, not the shared writer's COMMIT. Retirement must join
        // that write before the runtime may checkpoint or clear pools.
        var retirementMetadata = new AssetTechnicalMetadata(
            alteredSource.Width, alteredSource.Height,
            alteredSource.RawWidth, alteredSource.RawHeight,
            alteredSource.HasAlpha, alteredSource.Format,
            alteredSource.SourceIdentity);
        var retirementItem = new TechnicalMetadataBatchItem(
            duplicateAsset.Id, duplicateAsset.SourceRevision,
            duplicateAsset.FileSize, duplicateAsset.ModifiedAtUtcTicks,
            retirementMetadata);
        await using (var writerBlock = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = realBatchDatabase,
                Pooling = false
            }.ToString()))
        {
            await writerBlock.OpenAsync();
            using var holdingWriter = writerBlock.BeginTransaction();
            await using (var writerCommand = writerBlock.CreateCommand())
            {
                writerCommand.Transaction = holdingWriter;
                writerCommand.CommandText = """
                    UPDATE libraries
                    SET updated_at_utc_ticks = updated_at_utc_ticks
                    WHERE id = $id;
                    """;
                writerCommand.Parameters.AddWithValue("$id", realBatchLibrary.Id);
                Require(await writerCommand.ExecuteNonQueryAsync() == 1,
                    "Retirement test failed to hold SQLite writer lock.");
            }

            using var cancelledCaller = new CancellationTokenSource();
            var inFlightWrite = realBatcher.WriteAsync(
                realBatchLibrary.Id, retirementItem, cancelledCaller.Token);
            var activeDeadline = Stopwatch.StartNew();
            while (!realBatcher.HasActiveSqliteService
                && activeDeadline.Elapsed < TimeSpan.FromSeconds(5))
                await Task.Delay(10);
            Require(realBatcher.HasActiveSqliteService,
                "Retirement fixture did not enter SQLite service.");

            // One active write owns a slot. Fill the other 127 positions
            // and prove a further caller waits for capacity, then cancel
            // queued and capacity-waiting callers before retiring the owner.
            var queuedBefore = realBatcher.Diagnostics;
            using var queuedCancellation = new CancellationTokenSource();
            var queued = Enumerable.Range(0, 127).Select(_ =>
                realBatcher.WriteAsync(realBatchLibrary.Id, retirementItem,
                    queuedCancellation.Token)).ToArray();
            var capacityWaiter = realBatcher.WriteAsync(realBatchLibrary.Id,
                retirementItem, queuedCancellation.Token);
            Require(realBatcher.Diagnostics.QueuedWrites - queuedBefore.QueuedWrites == 127
                && !capacityWaiter.IsCompleted,
                "Retirement fixture did not fill the bounded writer capacity.");
            var retire = ViewerTechnicalMetadataBatcher.RetireForAsync(realBatchService).AsTask();
            Require(!retire.IsCompleted && realBatcher.HasActiveSqliteService,
                "Retirement returned while the accepted SQLite write was blocked.");
            try
            {
                await realBatcher.WriteAsync(
                    realBatchLibrary.Id, retirementItem, CancellationToken.None);
                throw new InvalidOperationException(
                    "A retired writer accepted a new metadata request.");
            }
            catch (ObjectDisposedException)
            {
            }

            queuedCancellation.Cancel();
            try
            {
                await Task.WhenAll(queued.Append(capacityWaiter))
                    .WaitAsync(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException(
                    "Cancelled queued/capacity callers unexpectedly completed.");
            }
            catch (OperationCanceledException) when (queuedCancellation.IsCancellationRequested)
            {
            }

            cancelledCaller.Cancel();
            try
            {
                await inFlightWrite.WaitAsync(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException(
                    "Cancelled background caller did not return cancellation.");
            }
            catch (OperationCanceledException) when (cancelledCaller.IsCancellationRequested)
            {
            }

            Require(!retire.IsCompleted && realBatcher.HasActiveSqliteService,
                "Retirement returned before the cancelled caller's SQLite service joined.");

            holdingWriter.Commit();
            await retire.WaitAsync(TimeSpan.FromSeconds(10));
            Require(realBatcher.Diagnostics.CanceledBeforeWrite
                    - queuedBefore.CanceledBeforeWrite == 127,
                "Retirement did not discard all cancelled queued positions.");
            await realBatcher.DisposeAsync();
        }
        Require(
            !realBatcher.HasActiveSqliteService
            && (await realBatchService.GetAssetAsync(
                realBatchLibrary.Id, "direct-foreground.png"))?.Width
                == alteredSource.Width,
            "Retirement did not join the cancelled caller's accepted COMMIT.");
        Require(await realBatchService.UpdateTechnicalMetadataAsync(
                realBatchLibrary.Id,
                duplicateAsset.Id,
                duplicateAsset.SourceRevision,
                duplicateAsset.FileSize,
                duplicateAsset.ModifiedAtUtcTicks,
                new AssetTechnicalMetadata(
                    originalSource.Width,
                    originalSource.Height,
                    originalSource.RawWidth,
                    originalSource.RawHeight,
                    originalSource.HasAlpha,
                    originalSource.Format,
                    originalSource.SourceIdentity)),
            "Retirement smoke could not restore the fixture metadata.");
        Console.WriteLine("[warning-audit-metadata-retirement] PASS");

        Console.WriteLine(
            $"Real Viewer background metadata: {backgroundFixtureCount} PNGs, " +
            $"queued={routeAfter.QueuedWrites - routeBefore.QueuedWrites}, " +
            $"batch_commits={routeAfter.CommittedBatches - routeBefore.CommittedBatches}, " +
            $"batched_rows={routeAfter.BatchedRows - routeBefore.BatchedRows}, " +
            $"peak_depth={routeAfter.PeakPendingQueueDepth}, " +
            $"p95_upper_ms={ViewerTechnicalMetadataLatencyHistogram.PercentileUpperBoundMs(routeAfter.CompletedWriteLatencyBuckets, 95)}, " +
            $"p99_upper_ms={ViewerTechnicalMetadataLatencyHistogram.PercentileUpperBoundMs(routeAfter.CompletedWriteLatencyBuckets, 99)}, " +
            $"cold_with_direct_ms={coldElapsed.TotalMilliseconds:F1}, " +
            $"direct_foreground_ms={directResults[0].ElapsedMs:F1}, " +
            $"direct_interactive_ms={directResults[1].ElapsedMs:F1}, " +
            $"direct_commit_samples={directAfter.SuccessfulCommits - directBefore.SuccessfulCommits}, " +
            $"direct_commit_total_ms={(directAfter.TotalCommitTicks - directBefore.TotalCommitTicks) / (double)TimeSpan.TicksPerMillisecond:F1}, " +
            $"direct_commit_max_ms={directAfter.MaxCommitTicks / (double)TimeSpan.TicksPerMillisecond:F1}, " +
            $"direct_sqlite_service_total_ms={(directAfter.TotalRepositoryServiceTicks - directBefore.TotalRepositoryServiceTicks) / (double)TimeSpan.TicksPerMillisecond:F1}, " +
            $"warm_revisit_ms={warmElapsed.TotalMilliseconds:F1}, " +
            $"warm_added_writes={warmAfter.QueuedWrites - warmBefore.QueuedWrites}.");
    }

    LibraryDatabase.ClearPools();
    var restartedRealBatchService = new LibraryService(realBatchDatabase);
    await restartedRealBatchService.InitializeAsync();
    var durableRealBatchPage = await restartedRealBatchService.GetAssetPageAsync(
        realBatchLibrary.Id, 64);
    Require(
        durableRealBatchPage.Items.Count == backgroundFixtureCount + 2
        && durableRealBatchPage.Items.All(static asset =>
            asset.Width == 320
            && asset.Height == 200
            && FileSourceIdentityProbe.IsValid(asset.SourceIdentity)),
        "Restarted database lost durable technical metadata from interleaved Viewer background/interactive requests.");

    // Issue #714: a second, independent real-image pressure fixture exercises
    // more than 128 simultaneous thumbnail requests (larger than the bounded
    // metadata queue) without requiring any personal representative library.
    // Unlike the 32-PNG route smoke, include substantially larger 1024x768
    // BMP sources alongside real PNGs. This is NOT a 100k-library simulation.
    {
        const int pressureCount = 192;
        var pressureRoot = Path.Combine(root, "viewer-metadata-pressure-assets");
        var pressureDatabase = Path.Combine(root, "viewer-metadata-pressure.db");
        Directory.CreateDirectory(pressureRoot);
        var largeSource = Path.Combine(root, "viewer-metadata-large-source.bmp");
        WriteBmp24(largeSource, 1024, 768);
        for (var index = 0; index < pressureCount; index++)
        {
            var isLargeBmp = index % 8 == 0;
            File.Copy(
                isLargeBmp ? largeSource : sourcePath,
                Path.Combine(
                    pressureRoot,
                    $"pressure-{index:D3}{(isLargeBmp ? ".bmp" : ".png")}"));
        }

        var pressureService = new LibraryService(pressureDatabase);
        await pressureService.InitializeAsync();
        var pressureLibrary = await pressureService.RegisterLibraryAsync(
            "Viewer mixed PNG/BMP background queue pressure",
            pressureRoot);
        var pressureScan = await pressureService.ScanAsync(pressureLibrary.Id);
        Require(
            pressureScan.Completed,
            "Mixed-format Viewer pressure fixture did not index all sources.");

        var pressureAssets = new List<AssetInfo>(pressureCount);
        AssetCursor? pressureCursor = null;
        do
        {
            var page = await pressureService.GetAssetPageAsync(
                pressureLibrary.Id, 128, pressureCursor);
            pressureAssets.AddRange(page.Items);
            pressureCursor = page.NextCursor;
        }
        while (pressureCursor is not null);
        Require(
            pressureAssets.Count == pressureCount,
            "Mixed-format Viewer pressure fixture lost paginated library assets.");

        static ViewerAsset ToPressureViewerAsset(AssetInfo item) =>
            new(
                item.Id,
                item.SourceRevision,
                item.RelativePath,
                item.FileName,
                item.FileSize,
                item.ModifiedAtUtc.UtcDateTime.Ticks,
                item.Width,
                item.Height,
                item.Format,
                item.SourceIdentity,
                item.RawWidth,
                item.RawHeight,
                item.HasAlpha);

        var pressureBatcher = ViewerTechnicalMetadataBatcher.For(pressureService);
        var pressureBefore = pressureBatcher.Diagnostics;
        var pressureWorkingSetBefore = Environment.WorkingSet;
        await using (var pressurePipeline = new ThumbnailPipeline(
                         new ThumbnailCache(
                             Path.Combine(root, "viewer-metadata-pressure-cache")),
                         new ThumbnailPipelineOptions
                         {
                             WorkerCount = 12,
                             QueueCapacity = 64,
                             MaxForegroundBurst = 2,
                             StorageMode = ThumbnailStorageMode.MemoryOnly
                         }))
        {
            var pressureProvider = new ImageViewerThumbnailProvider(
                pressurePipeline, pressureRoot, pressureService, pressureLibrary.Id);
            var pressureStarted = Stopwatch.GetTimestamp();
            var pressureRequests = pressureAssets
                .Select(item => pressureProvider.RequestAsync(
                    ToPressureViewerAsset(item),
                    ViewerThumbnailPriority.Background).AsTask())
                .ToArray();
            var pressureResults = await Task.WhenAll(pressureRequests);
            var pressureElapsed = Stopwatch.GetElapsedTime(pressureStarted);
            var pressureAfter = pressureBatcher.Diagnostics;

            Require(
                pressureResults.Length == pressureCount
                && pressureResults.All(static image =>
                    image.SourceMetadata is not null
                    && image.EncodedBytes is { Length: > 0 })
                && pressureAfter.QueuedWrites - pressureBefore.QueuedWrites
                    == pressureCount
                && pressureAfter.BatchedRows - pressureBefore.BatchedRows
                    + pressureAfter.SingleWriteCommits - pressureBefore.SingleWriteCommits
                    == pressureCount
                && pressureAfter.AcceptedBatchedRows - pressureBefore.AcceptedBatchedRows
                    == pressureAfter.BatchedRows - pressureBefore.BatchedRows
                && pressureAfter.CommittedBatches > pressureBefore.CommittedBatches
                && pressureAfter.FailedGroups == pressureBefore.FailedGroups
                && pressureAfter.RejectedWrites == pressureBefore.RejectedWrites
                && pressureAfter.PeakPendingQueueDepth <= 128
                && pressureAfter.CompletedWriteLatencyBuckets.Sum()
                    - pressureBefore.CompletedWriteLatencyBuckets.Sum()
                    == pressureCount
                && pressureAfter.QueuedToSqliteServiceSamples
                    - pressureBefore.QueuedToSqliteServiceSamples == pressureCount
                && pressureAfter.SqliteServiceCalls > pressureBefore.SqliteServiceCalls
                && pressureAfter.SqliteServiceDurationTicks
                    > pressureBefore.SqliteServiceDurationTicks
                && pressureAfter.BatchedCommitSamples - pressureBefore.BatchedCommitSamples
                    == pressureAfter.CommittedBatches - pressureBefore.CommittedBatches
                && pressureAfter.BatchedCommitDurationTicks
                    > pressureBefore.BatchedCommitDurationTicks
                && pressureAfter.BatchedCommitDurationTicks
                    <= pressureAfter.SqliteServiceDurationTicks
                && pressureAfter.MaxBatchedCommitDurationTicks > 0
                && pressureAfter.QueuedToSqliteServiceTicks
                    <= pressureAfter.CompletedWriteLatencyTicks,
                "Mixed-format Viewer pressure requests escaped queue, rejected guarded writes or lost committed metadata.");

            var pressureWarmBefore = pressureBatcher.Diagnostics;
            var pressureWarmStarted = Stopwatch.GetTimestamp();
            var pressureWarmResults = await Task.WhenAll(
                pressureAssets.Select(item => pressureProvider.RequestAsync(
                    ToPressureViewerAsset(item),
                    ViewerThumbnailPriority.Background).AsTask()));
            var pressureWarmElapsed = Stopwatch.GetElapsedTime(pressureWarmStarted);
            var pressureWarmAfter = pressureBatcher.Diagnostics;
            Require(
                pressureWarmResults.Length == pressureCount
                && pressureWarmResults.All(static image =>
                    image.SourceMetadata is not null
                    && image.EncodedBytes is { Length: > 0 })
                && pressureWarmAfter.QueuedWrites == pressureWarmBefore.QueuedWrites
                && pressureWarmAfter.BatchedRows == pressureWarmBefore.BatchedRows
                && pressureWarmAfter.SingleWriteCommits == pressureWarmBefore.SingleWriteCommits
                && pressureWarmAfter.CompletedWriteLatencyBuckets.Sum()
                    == pressureWarmBefore.CompletedWriteLatencyBuckets.Sum(),
                "Mixed-format warm Viewer thumbnail revisit duplicated metadata commits.");

            Console.WriteLine(
                $"Real Viewer queue pressure: {pressureCount} mixed PNG/BMP sources, " +
                $"large_bmps={pressureCount / 8}, " +
                $"queued={pressureAfter.QueuedWrites - pressureBefore.QueuedWrites}, " +
                $"batch_commits={pressureAfter.CommittedBatches - pressureBefore.CommittedBatches}, " +
                $"accepted_batched_rows={pressureAfter.AcceptedBatchedRows - pressureBefore.AcceptedBatchedRows}, " +
                $"queue_peak={pressureAfter.PeakPendingQueueDepth}, " +
                $"p95_upper_ms={ViewerTechnicalMetadataLatencyHistogram.PercentileUpperBoundMs(pressureAfter.CompletedWriteLatencyBuckets, 95)}, " +
                $"p99_upper_ms={ViewerTechnicalMetadataLatencyHistogram.PercentileUpperBoundMs(pressureAfter.CompletedWriteLatencyBuckets, 99)}, " +
                $"cold_elapsed_ms={pressureElapsed.TotalMilliseconds:F1}, " +
                $"warm_elapsed_ms={pressureWarmElapsed.TotalMilliseconds:F1}, " +
                $"working_set_delta_bytes={Environment.WorkingSet - pressureWorkingSetBefore}, " +
                $"queue_wait_mean_ms={(pressureAfter.QueuedToSqliteServiceTicks - pressureBefore.QueuedToSqliteServiceTicks) / (double)TimeSpan.TicksPerMillisecond / pressureCount:F1}, " +
                $"queue_wait_max_ms={pressureAfter.MaxQueuedToSqliteServiceTicks / (double)TimeSpan.TicksPerMillisecond:F1}, " +
                $"sqlite_service_total_ms={(pressureAfter.SqliteServiceDurationTicks - pressureBefore.SqliteServiceDurationTicks) / (double)TimeSpan.TicksPerMillisecond:F1}, " +
                $"sqlite_service_calls={pressureAfter.SqliteServiceCalls - pressureBefore.SqliteServiceCalls}, " +
                $"sqlite_service_max_ms={pressureAfter.MaxSqliteServiceDurationTicks / (double)TimeSpan.TicksPerMillisecond:F1}, " +
                $"batch_commit_total_ms={(pressureAfter.BatchedCommitDurationTicks - pressureBefore.BatchedCommitDurationTicks) / (double)TimeSpan.TicksPerMillisecond:F1}, " +
                $"batch_commit_max_ms={pressureAfter.MaxBatchedCommitDurationTicks / (double)TimeSpan.TicksPerMillisecond:F1}, " +
                $"batch_commit_samples={pressureAfter.BatchedCommitSamples - pressureBefore.BatchedCommitSamples}.");
        }

        LibraryDatabase.ClearPools();
        var pressureReopened = new LibraryService(pressureDatabase);
        await pressureReopened.InitializeAsync();
        var durablePressureCount = 0;
        AssetCursor? durablePressureCursor = null;
        do
        {
            var page = await pressureReopened.GetAssetPageAsync(
                pressureLibrary.Id, 128, durablePressureCursor);
            foreach (var durablePressureAsset in page.Items)
            {
                var expectedLarge = durablePressureAsset.RelativePath.EndsWith(
                    ".bmp", StringComparison.OrdinalIgnoreCase);
                Require(
                    durablePressureAsset.Width == (expectedLarge ? 1024 : 320)
                    && durablePressureAsset.Height == (expectedLarge ? 768 : 200)
                    && FileSourceIdentityProbe.IsValid(durablePressureAsset.SourceIdentity),
                    "Restarted SQLite lost guarded technical metadata for mixed PNG/BMP Viewer pressure.");
                durablePressureCount++;
            }
            durablePressureCursor = page.NextCursor;
        }
        while (durablePressureCursor is not null);
        Require(
            durablePressureCount == pressureCount,
            "Restarted SQLite lost source-guarded Viewer pressure records.");
    }

    var restartedLibraryService = new LibraryService(databasePath);
    await restartedLibraryService.InitializeAsync();
    persisted = await restartedLibraryService.GetAssetAsync(
        library.Id,
        "adapter-source.png")
        ?? throw new InvalidOperationException(
            "Restarted LibraryService did not reload persisted source metadata.");
    Require(
        persisted.Width == 320
        && persisted.Height == 200
        && persisted.RawWidth == 320
        && persisted.RawHeight == 200
        && persisted.HasAlpha == true
        && FileSourceIdentityProbe.IsValid(persisted.SourceIdentity),
        "Restarted LibraryService lost persisted source technical metadata.");

    provider = new ImageViewerDetailProvider(
        pipeline,
        libraryRoot,
        restartedLibraryService,
        library.Id);

    var indexedBmp =
        await restartedLibraryService.GetAssetAsync(
            library.Id,
            "adapter-source.bmp")
        ?? throw new InvalidOperationException(
            "App smoke BMP source was not indexed.");

    var bmpAsset = new ViewerAsset(
        indexedBmp.Id,
        indexedBmp.SourceRevision,
        indexedBmp.RelativePath,
        indexedBmp.FileName,
        indexedBmp.FileSize,
        indexedBmp.ModifiedAtUtc.UtcDateTime.Ticks,
        indexedBmp.Width,
        indexedBmp.Height,
        indexedBmp.Format,
        indexedBmp.SourceIdentity,
        indexedBmp.RawWidth,
        indexedBmp.RawHeight,
        indexedBmp.HasAlpha);

    var bmpPreview =
        await provider.RequestPreviewAsync(
            bmpAsset);
    Require(
        File.Exists(bmpPreview.CachePath)
        && bmpPreview.Width == 7
        && bmpPreview.Height == 5
        && string.Equals(
            bmpPreview.SourceMetadata?.Format,
            "bmp",
            StringComparison.Ordinal),
        "Production Detail adapter failed to produce a BMP persistent preview.");

    asset = new ViewerAsset(
        persisted.Id,
        persisted.SourceRevision,
        persisted.RelativePath,
        persisted.FileName,
        persisted.FileSize,
        persisted.ModifiedAtUtc.UtcDateTime.Ticks,
        persisted.Width,
        persisted.Height,
        persisted.Format,
        persisted.SourceIdentity,
        persisted.RawWidth,
        persisted.RawHeight,
        persisted.HasAlpha);

    var hiddenSource = sourcePath + ".hidden";
    var warmDiagnostics = pipeline.Diagnostics;
    File.Move(sourcePath, hiddenSource);
    try
    {
        var warmPreview = await provider.RequestPreviewAsync(asset);
        Require(
            File.Exists(warmPreview.CachePath)
            && pipeline.Diagnostics.SourceOpens
                == warmDiagnostics.SourceOpens
            && pipeline.Diagnostics.MetadataProbes
                == warmDiagnostics.MetadataProbes,
            "Warm Detail preview cache hit reopened or reprobed the original source.");
    }
    finally
    {
        File.Move(hiddenSource, sourcePath);
    }

    await using var headless = HeadlessUnitTestSession.StartNew(
        typeof(AppAdapterSmokeApplication));

    await headless.Dispatch(async () =>
    {
        await RuntimeMonitoringStatusSmoke.RunAsync(root);
        await BrowseEquivalentOwnerMountedSmoke.RunAsync(root);
        await ImageDerivativeDialogSmoke.RunAsync(root, visualOutputDirectory);
        return 0;
    }, CancellationToken.None);

    await headless.Dispatch(
        async () =>
        {
            var fatalStartup =
                App.CreateStartupFailureWindow(
                    "bootstrap smoke failure");
            Require(
                fatalStartup.Title?.Contains(
                    "起動エラー",
                    StringComparison.Ordinal) == true
                && fatalStartup.Content is not null,
                "Fatal/bootstrap failure did not render a Lumine product-state window.");
            fatalStartup.Close();
            await GenerationSearchUiSmoke.RunAsync(root, CaptureVisualEvidence);
            await SimilarityBackgroundUiSmoke.RunAsync(root, CaptureVisualEvidence);
            await SimilarityRegistrationUiSmoke.RunAsync(root, CaptureVisualEvidence);
            await SimilarityGeometryPreferenceUiSmoke.RunAsync(root, CaptureVisualEvidence);
            await SimilarityCandidateLimitUiSmoke.RunAsync(root, CaptureVisualEvidence);

            // Strict navigation acceptance: large secondary collections must
            // stay virtualized, active/offline/disabled library rows must
            // match their interaction semantics, and async command failures
            // must remain inside the product error boundary.
            var activeNavRoot =
                Path.Combine(root, "nav-active");
            var openNavRoot =
                Path.Combine(root, "nav-open");
            Directory.CreateDirectory(activeNavRoot);
            Directory.CreateDirectory(openNavRoot);

            var navLibraries =
                new[]
                {
                    new LibraryCatalogItem(
                        1001,
                        "Active library",
                        activeNavRoot,
                        true,
                        LibraryScanState.Complete,
                        12,
                        DateTimeOffset.UtcNow,
                        null),
                    new LibraryCatalogItem(
                        1002,
                        "Openable library",
                        openNavRoot,
                        true,
                        LibraryScanState.Complete,
                        8,
                        DateTimeOffset.UtcNow,
                        null),
                    new LibraryCatalogItem(
                        1003,
                        "Offline library",
                        Path.Combine(root, "nav-missing"),
                        true,
                        LibraryScanState.Complete,
                        4,
                        DateTimeOffset.UtcNow,
                        null),
                    new LibraryCatalogItem(
                        1004,
                        "Disabled library",
                        openNavRoot,
                        false,
                        LibraryScanState.Complete,
                        3,
                        DateTimeOffset.UtcNow,
                        null)
                };

            string? navigationError = null;
            var openAttempts = 0;
            var rescanAttempts = 0;
            var navigationView =
                ProductNavigationViews.CreateLibraries(
                    navLibraries,
                    activeLibraryId: 1001,
                    addLibrary: static () => Task.CompletedTask,
                    openLibrary: item =>
                    {
                        openAttempts++;
                        return item.Id == 1002
                            ? Task.FromException(
                                new InvalidOperationException(
                                    "navigation-smoke-failure"))
                            : Task.CompletedTask;
                    },
                    rescanLibrary: _ =>
                    {
                        rescanAttempts++;
                        return Task.CompletedTask;
                    },
                    toggleEnabled: static _ => Task.CompletedTask,
                    removeLibrary: static _ => Task.CompletedTask,
                    reportError: message =>
                        navigationError = message);

            var navigationWindow =
                new Window
                {
                    Width = 420,
                    Height = 600,
                    Content = navigationView
                };
            navigationWindow.Show();
            Dispatcher.UIThread.RunJobs();

            TextBlock FindNavigationTitle(string text) =>
                navigationView.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .First(block =>
                        string.Equals(
                            block.Text,
                            text,
                            StringComparison.Ordinal));

            Require(
                FindNavigationTitle("Active library")
                    .FindAncestorOfType<Button>() is null,
                "Active library still presents as an enabled no-op command.");

            var librarySurfaces =
                navigationView
                    .GetVisualDescendants()
                    .OfType<Border>()
                    .Where(
                        border =>
                            (AutomationProperties.GetAutomationId(
                                border)
                            ?? string.Empty)
                            .StartsWith(
                                "library-card-",
                                StringComparison.Ordinal))
                    .ToArray();
            var activeLibrarySurface =
                librarySurfaces.Single(
                    border =>
                        string.Equals(
                            AutomationProperties.GetAutomationId(
                                border),
                            "library-card-1001",
                            StringComparison.Ordinal));
            var addLibraryButton =
                navigationView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .FirstOrDefault(
                        button =>
                            string.Equals(
                                AutomationProperties.GetName(
                                    button),
                                "画像フォルダーを追加",
                                StringComparison.Ordinal));
            Require(
                librarySurfaces.Length == navLibraries.Length
                && librarySurfaces.All(
                    static surface =>
                        surface.Classes.Contains(
                            "lumine-library-row")
                        && surface.BorderThickness
                            == new Thickness(0))
                && activeLibrarySurface.Classes.Contains(
                    "selected")
                && (activeLibrarySurface.Background is null
                    || (activeLibrarySurface.Background
                            is ISolidColorBrush activeLibraryBackground
                        && activeLibraryBackground.Color.A == 0))
                && librarySurfaces
                    .Where(
                        surface =>
                            !ReferenceEquals(
                                surface,
                                activeLibrarySurface))
                    .All(
                        static surface =>
                            !surface.Classes.Contains(
                                "selected"))
                && addLibraryButton is not null
                && addLibraryButton.Classes.Contains(
                    "lumine-tertiary"),
                "Library sidebar regressed from flat semantic rows to card-heavy or primary-action chrome.");

            // The sidebar must remain legible at both normal and 225%
            // text scale: exact machine paths belong in accessible
            // help and a deliberate tooltip, not the compact row.
            foreach (var library in navLibraries)
            {
                var surface =
                    librarySurfaces.Single(
                        border =>
                            AutomationProperties.GetAutomationId(border)
                                == $"library-card-{library.Id}");
                var rowLabels =
                    surface.GetVisualDescendants()
                        .OfType<TextBlock>()
                        .ToArray();
                var primaryControl =
                    surface.Child is Grid rowGrid
                        ? rowGrid.Children
                            .OfType<Control>()
                            .First()
                        : throw new InvalidOperationException(
                            "Library row lost its primary control.");
                var locationLabel =
                    $"フォルダーの場所: {library.RootPath}";
                Require(
                    rowLabels.Any(
                        block =>
                            block.Text == library.Name)
                    && rowLabels.Any(
                        block =>
                            block.Text is not null
                            && block.Text.Contains(
                                $"{library.AssetCount:N0}件",
                                StringComparison.Ordinal)
                            && !block.Text.Contains(
                                "表示中",
                                StringComparison.Ordinal))
                    && (library.Id != 1001
                        || rowLabels.Any(
                            block =>
                                block.Text == "✓"
                                && AutomationProperties.GetName(block)
                                    == "表示中"))
                    && rowLabels.All(
                        block =>
                            !string.Equals(
                                block.Text,
                                library.RootPath,
                                StringComparison.Ordinal))
                    && string.Equals(
                        AutomationProperties.GetHelpText(surface),
                        locationLabel,
                        StringComparison.Ordinal)
                    && string.Equals(
                        ToolTip.GetTip(primaryControl) as string,
                        locationLabel,
                        StringComparison.Ordinal),
                    $"Library sidebar hierarchy or full-path discoverability regressed for {library.Name}.");
            }

            var manageLibraryButton =
                navigationView.GetVisualDescendants()
                    .OfType<Button>()
                    .FirstOrDefault(
                        button =>
                            string.Equals(
                                AutomationProperties.GetName(
                                    button),
                                "ライブラリを管理: Active library",
                                StringComparison.Ordinal));
            var manageNamesByLibrary =
                navLibraries
                    .Select(library =>
                    {
                        var surface = librarySurfaces.Single(
                            border =>
                                AutomationProperties.GetAutomationId(border)
                                    == $"library-card-{library.Id}");
                        return surface.GetVisualDescendants()
                            .OfType<Button>()
                            .Single(button =>
                                AutomationProperties.GetName(button)
                                    == $"ライブラリを管理: {library.Name}");
                    })
                    .ToArray();
            Require(
                manageNamesByLibrary.Length == navLibraries.Length
                && manageNamesByLibrary.All(button =>
                    button.IsEffectivelyVisible)
                && manageNamesByLibrary
                    .Select(button => AutomationProperties.GetName(button))
                    .Distinct(StringComparer.Ordinal)
                    .Count() == navLibraries.Length,
                "Library Manage accessible names were not associated with their individual rows.");
            var manageLibraryGlyph =
                manageLibraryButton?.Content as Viewbox;
            var manageLibraryFrame =
                manageLibraryGlyph?.Child as Canvas;
            var manageLibraryInk =
                manageLibraryFrame?.Children
                    .OfType<Avalonia.Controls.Shapes.Path>()
                    .SingleOrDefault();
            Require(
                manageLibraryButton is { IsEffectivelyVisible: true }
                && manageLibraryGlyph is not null
                && manageLibraryGlyph.Width >= 15.5
                && manageLibraryGlyph.Height >= 15.5
                && manageLibraryFrame is not null
                && Math.Abs(manageLibraryFrame.Width - 24) < 0.01
                && Math.Abs(manageLibraryFrame.Height - 24) < 0.01
                && manageLibraryInk?.Data is not null
                && manageLibraryInk.Data.Bounds.Height > 0.5
                && manageLibraryInk.Stretch == Stretch.None
                && manageLibraryButton.Classes.Contains(
                    "lumine-icon")
                && manageLibraryButton.Classes.Contains(
                    "lumine-tertiary"),
                "Library Manage overflow lost its visible non-zero-height themed vector affordance.");

            var rescanButton =
                navigationView.GetVisualDescendants()
                    .OfType<Button>()
                    .FirstOrDefault(
                        button =>
                            string.Equals(
                                AutomationProperties.GetName(
                                    button),
                                "現在のライブラリを再スキャン",
                                StringComparison.Ordinal));
            Require(
                rescanButton is
                {
                    IsEnabled: true,
                    IsEffectivelyVisible: true,
                    Content: StackPanel
                }
                && rescanButton.Classes.Contains(
                    "lumine-tertiary")
                && rescanButton.Classes.Contains(
                    "lumine-library-rescan")
                && !rescanButton.Classes.Contains(
                    "lumine-icon")
                && rescanButton.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(label => label.Text == "再スキャン"),
                "Active library did not expose the themed direct rescan utility action.");
            // Verify a two-column library header (title plus only
            // one overflow button) and a second-line labelled rescan.
            // It must not compete with the first-line title or metadata
            // even in a narrow docked sidebar.
            var selectedLibraryGrid =
                activeLibrarySurface.Child as Grid;
            var selectedLibraryMetadata =
                activeLibrarySurface.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .First(label =>
                        label.Text?.Contains(
                            "件 · ", StringComparison.Ordinal) == true);
            var metadataTop =
                selectedLibraryMetadata.TranslatePoint(
                    new Point(0, 0), activeLibrarySurface);
            var rescanTop =
                rescanButton.TranslatePoint(
                    new Point(0, 0), activeLibrarySurface);
            var overflowTop =
                manageLibraryButton.TranslatePoint(
                    new Point(0, 0), activeLibrarySurface);
            Require(
                selectedLibraryGrid is not null
                && selectedLibraryGrid.ColumnDefinitions.Count == 2
                && manageLibraryButton is not null
                && Grid.GetColumn(manageLibraryButton) == 1
                && manageLibraryButton.VerticalAlignment
                    == VerticalAlignment.Top
                && metadataTop is { } metadataPoint
                && rescanTop is { } rescanPoint
                && overflowTop is { } overflowPoint
                && rescanPoint.Y >= metadataPoint.Y
                    + selectedLibraryMetadata.Bounds.Height
                && overflowPoint.Y < rescanPoint.Y
                && activeLibrarySurface.GetVisualDescendants()
                    .OfType<Button>()
                    .Count(button =>
                        button.Classes.Contains("lumine-icon")) == 1,
                "Active Library still crams Rescan and Manage icons into one row or loses the labelled action.");

            rescanButton.RaiseEvent(
                new RoutedEventArgs(
                    Button.ClickEvent));
            for (var attempt = 0;
                 attempt < 50
                 && rescanAttempts == 0;
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }
            Require(
                rescanAttempts == 1,
                "Active library rescan action did not invoke its callback.");

            var openableButton =
                FindNavigationTitle("Openable library")
                    .FindAncestorOfType<Button>();
            var offlineButton =
                FindNavigationTitle("Offline library")
                    .FindAncestorOfType<Button>();
            var disabledButton =
                FindNavigationTitle("Disabled library")
                    .FindAncestorOfType<Button>();

            Require(
                openableButton is { IsEnabled: true }
                && offlineButton is { IsEnabled: false }
                && disabledButton is { IsEnabled: false },
                "Library navigation interaction state drifted for openable/offline/disabled rows.");

            openableButton.RaiseEvent(
                new RoutedEventArgs(
                    Button.ClickEvent));

            for (var attempt = 0;
                 attempt < 100
                 && navigationError is null;
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                openAttempts == 1
                && string.Equals(
                    navigationError,
                    "操作を完了できませんでした。もう一度お試しください。",
                    StringComparison.Ordinal)
                && navigationError is not null
                && !navigationError.Contains(
                    "navigation-smoke-failure",
                    StringComparison.Ordinal)
                && openableButton.IsEnabled,
                "Async library open failure escaped the navigation error boundary, leaked technical detail, or left the command disabled.");

            navigationError = null;
            Require(
                openableButton.Focus(
                    NavigationMethod.Tab,
                    KeyModifiers.None),
                "Openable library row did not accept keyboard focus.");
            openableButton.RaiseEvent(
                new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter
                });
            openableButton.RaiseEvent(
                new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyUpEvent,
                    Key = Key.Enter
                });

            for (var attempt = 0;
                 attempt < 100
                 && navigationError is null;
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            Require(
                openAttempts == 2
                && string.Equals(
                    navigationError,
                    "操作を完了できませんでした。もう一度お試しください。",
                    StringComparison.Ordinal)
                && navigationError is not null
                && !navigationError.Contains(
                    "navigation-smoke-failure",
                    StringComparison.Ordinal)
                && !offlineButton.Focus(
                    NavigationMethod.Tab,
                    KeyModifiers.None)
                && !disabledButton.Focus(
                    NavigationMethod.Tab,
                    KeyModifiers.None),
                "Library row keyboard/error behavior drifted or leaked technical detail for openable/offline/disabled states.");

            foreach (var commandPath in
                     AppSmokeExpected.FailureCommandPaths)
            {
                var command =
                    new MenuItem
                    {
                        Header = commandPath
                    };
                string? commandError = null;

                await ProductNavigationViews.ExecuteAsyncForSmoke(
                    command,
                    () => Task.FromException(
                        new InvalidOperationException(
                            $"{commandPath}-navigation-smoke-failure")),
                    message =>
                        commandError = message);

                Require(
                    command.IsEnabled
                    && string.Equals(
                        commandError,
                        "操作を完了できませんでした。もう一度お試しください。",
                        StringComparison.Ordinal)
                    && commandError is not null
                    && !commandError.Contains(
                        $"{commandPath}-navigation-smoke-failure",
                        StringComparison.Ordinal),
                    $"Async library {commandPath} failure escaped the shared navigation error boundary, leaked technical detail, or left the command disabled.");
            }

            navigationWindow.Close();
            Dispatcher.UIThread.RunJobs();

            // A saved journal restriction can outlive the activation that
            // produced it. Check the real composed library rows, not just a formatter.
            const string journalAccessDenied = "Opening NTFS volume for USN Journal failed: 5.";
            const string otherJournalError = "Opening NTFS volume for USN Journal failed: 50.";
            const string journalNotice = "NTFSの変更履歴にアクセスできませんでした（アクセス拒否）。履歴が使えない場合は、開くときにフォルダー内のファイル一覧を確認します。";
            var diagnosticLibraries = new[]
            {
                navLibraries[0] with { SyncError = journalAccessDenied },
                navLibraries[1],
                navLibraries[2] with
                {
                    ScanState = LibraryScanState.Partial,
                    SyncError = journalAccessDenied
                },
                navLibraries[3] with { SyncError = otherJournalError }
            };
            var diagnosticView = ProductNavigationViews.CreateLibraries(
                diagnosticLibraries,
                activeLibraryId: 1001,
                addLibrary: static () => Task.CompletedTask,
                openLibrary: static _ => Task.CompletedTask,
                rescanLibrary: static _ => Task.CompletedTask,
                toggleEnabled: static _ => Task.CompletedTask,
                removeLibrary: static _ => Task.CompletedTask);
            var diagnosticWindow = new Window { Width = 420, Height = 600, Content = diagnosticView };
            try
            {
                diagnosticWindow.Show();
                Dispatcher.UIThread.RunJobs();
                Border DiagnosticRow(long id) => diagnosticView.GetVisualDescendants()
                    .OfType<Border>()
                    .Single(border => AutomationProperties.GetAutomationId(border)
                        == $"library-card-{id}");
                static TextBlock[] DiagnosticLabels(Border row) =>
                    row.GetVisualDescendants().OfType<TextBlock>().ToArray();

                foreach (var id in AppSmokeExpected.JournalDeniedLibraryIds)
                {
                    var row = DiagnosticRow(id);
                    var labels = DiagnosticLabels(row);
                    var information = labels.Single(label => label.Text == journalNotice);
                    var expectedState = id == 1001 ? "同期済み" : "一部読み込み · オフライン";
                    var primary = ((Grid)row.Child!).Children.OfType<Control>().First();
                    var expectedHelp = $"フォルダーの場所: {diagnosticLibraries.Single(library => library.Id == id).RootPath}"
                        + $"\n同期の診断情報: {journalAccessDenied}";
                    Require(
                        labels.Any(label => label.Text?.EndsWith(expectedState, StringComparison.Ordinal) == true)
                        && labels.All(label => label.Text != journalAccessDenied)
                        && ReferenceEquals(information.Foreground, LumineDesign.MutedForeground)
                        && information.TextWrapping == TextWrapping.Wrap
                        && AutomationProperties.GetHelpText(row) == expectedHelp
                        && ToolTip.GetTip(row) as string == expectedHelp
                        && ToolTip.GetTip(primary) as string == expectedHelp,
                        "Journal restriction was shown as a live failure, lost its raw diagnostic, or masked the actual row state.");
                }

                var unknown = DiagnosticLabels(DiagnosticRow(1004)).Single(label => label.Text == otherJournalError);
                Require(
                    ReferenceEquals(unknown.Foreground, LumineDesign.Warning)
                    && DiagnosticLabels(DiagnosticRow(1002)).All(label => label.Text != journalNotice),
                    "An unexpected or absent journal diagnostic was changed.");

                // Preserve the old help/tooltip and state for all non-matches.
                foreach (var id in AppSmokeExpected.OtherJournalLibraryIds)
                {
                    var row = DiagnosticRow(id);
                    var primary = ((Grid)row.Child!).Children.OfType<Control>().First();
                    var expectedHelp = $"フォルダーの場所: {diagnosticLibraries.Single(library => library.Id == id).RootPath}";
                    var expectedState = id == 1002 ? "同期済み" : "同期済み · 無効";
                    Require(
                        AutomationProperties.GetHelpText(row) == expectedHelp
                        && ToolTip.GetTip(row) as string == expectedHelp
                        && ToolTip.GetTip(primary) as string == expectedHelp
                        && DiagnosticLabels(row).Any(label => label.Text?.EndsWith(expectedState, StringComparison.Ordinal) == true),
                        "A non-matching or clean library row changed its state or accessible location.");
                }

                Console.WriteLine("LUMINE_844_USN_ACCESS_UI_SMOKE_OK");
            }
            finally
            {
                diagnosticWindow.Close();
                Dispatcher.UIThread.RunJobs();
            }

            var largeFolders =
                Enumerable.Range(0, 10_000)
                    .Select(index =>
                        new LibraryFolderInfo(
                            index + 1,
                            $"root/folder-{index:D5}",
                            2,
                            index % 17))
                    .ToArray();
            var largeTags =
                Enumerable.Range(0, 10_000)
                    .Select(index =>
                        new LibraryTagInfo(
                            index + 1,
                            $"tag-{index:D5}",
                            "#6366f1",
                            index % 31))
                    .ToArray();
            var now =
                DateTimeOffset.UtcNow;
            var largePublications =
                Enumerable.Range(0, 2_000)
                    .Select(index =>
                        new PublicationInfo(
                            index + 1,
                            1,
                            null,
                            $"Publication {index:D4}",
                            string.Empty,
                            string.Empty,
                            "Pixiv",
                            string.Empty,
                            now.AddMinutes(-index),
                            string.Empty,
                            string.Empty,
                            "{}",
                            Array.Empty<PublicationAssetSnapshot>(),
                            now,
                            now))
                    .ToArray();

            static int RealizedNavigationRows(Control view)
            {
                var list =
                    view as ListBox
                    ?? view.GetVisualDescendants()
                        .OfType<ListBox>()
                        .FirstOrDefault()
                    ?? throw new InvalidOperationException(
                        "Navigation view did not contain a ListBox.");
                return list.GetRealizedContainers().Count();
            }

            var navigationScaleWatch =
                Stopwatch.StartNew();
            // Diagnostic stage samples do not change the original 2-second
            // end-to-end navigation performance gate or its fixture sizes.
            var navigationFolderMs = 0d;
            var navigationTagMs = 0d;
            var foldersView =
                ProductNavigationViews.CreateFolders(
                    largeFolders,
                    null,
                    new HashSet<string>(
                        StringComparer.OrdinalIgnoreCase),
                    static _ => Task.CompletedTask);
            var scaleWindow =
                new Window
                {
                    Width = 420,
                    Height = 600,
                    Content = foldersView
                };
            scaleWindow.Show();
            Dispatcher.UIThread.RunJobs();
            Require(
                RealizedNavigationRows(foldersView) is > 0 and < 128,
                "10k folder navigation materialized an unbounded visual tree.");
            scaleWindow.Close();

            var hierarchyExpansion =
                new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);
            var hierarchyFolders =
                new[]
                {
                    new LibraryFolderInfo(
                        1,
                        "root",
                        1,
                        4),
                    new LibraryFolderInfo(
                        2,
                        "root/a",
                        2,
                        2),
                    new LibraryFolderInfo(
                        3,
                        "root/a/deep",
                        3,
                        1),
                    new LibraryFolderInfo(
                        4,
                        "root/b",
                        2,
                        1)
                };
            var hierarchyView =
                ProductNavigationViews.CreateFolders(
                    hierarchyFolders,
                    null,
                    hierarchyExpansion,
                    static _ => Task.CompletedTask);
            var hierarchyWindow =
                new Window
                {
                    Width = 420,
                    Height = 600,
                    Content = hierarchyView
                };
            hierarchyWindow.Show();
            Dispatcher.UIThread.RunJobs();

            var hierarchyList =
                hierarchyView
                    .GetVisualDescendants()
                    .OfType<ListBox>()
                    .First();
            static int VisibleFolderCount(
                ListBox list) =>
                (list.ItemsSource as IEnumerable<LibraryFolderInfo>)
                    ?.Count()
                ?? 0;

            var allFoldersButton =
                hierarchyView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .First(
                        button =>
                            string.Equals(
                                AutomationProperties.GetName(
                                    button),
                                "すべての画像（表示中）",
                                StringComparison.Ordinal));
            Require(
                hierarchyList.Classes.Contains(
                    "lumine-flat-list")
                && AutomationProperties.GetName(hierarchyList)
                    == "フォルダー一覧"
                && allFoldersButton.Classes.Contains(
                    "lumine-folder-row")
                && allFoldersButton.Classes.Contains(
                    "selected")
                && string.Equals(
                    allFoldersButton.Content as string,
                    "✓ すべての画像",
                    StringComparison.Ordinal)
                && allFoldersButton.Resources.Count == 0
                && allFoldersButton.BorderThickness
                    == new Thickness(1),
                "Folder navigation escaped the shared flat semantic-row/focus contract.");

            Require(
                VisibleFolderCount(hierarchyList) == 1,
                "Collapsed folder tree exposed descendants before disclosure.");

            var rootDisclosure =
                hierarchyView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .First(button =>
                        string.Equals(
                            AutomationProperties.GetName(button),
                            "root を開く",
                            StringComparison.Ordinal));
            Require(
                rootDisclosure.Focus(),
                "Root folder disclosure did not accept keyboard focus.");
            rootDisclosure.RaiseEvent(
                new RoutedEventArgs(
                    Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var expandedRootDisclosure =
                hierarchyView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button =>
                        AutomationProperties.GetAutomationId(button)
                            == "folder-disclosure:root");
            Require(
                VisibleFolderCount(hierarchyList) == 3
                && hierarchyExpansion.Contains("root")
                && expandedRootDisclosure.IsFocused
                && !ReferenceEquals(expandedRootDisclosure, rootDisclosure)
                && AutomationProperties.GetName(expandedRootDisclosure)
                    == "root を閉じる",
                "Expanding a root folder lost keyboard focus or exposed incorrect children.");

            // Each expanded branch exposes two distinct keyboard actions:
            // disclosure first, selection second. A leaf disclosure is
            // visually silent and disabled, never an extra Tab stop.
            var realizedOrder =
                hierarchyView.GetVisualDescendants()
                    .OfType<Button>()
                    .ToArray();
            var rootLabelPosition =
                Array.FindIndex(
                    realizedOrder,
                    button => AutomationProperties.GetName(button)
                        == "フォルダー: root");
            var rootDisclosurePosition =
                Array.FindIndex(
                    realizedOrder,
                    button => AutomationProperties.GetAutomationId(button)
                        == "folder-disclosure:root");
            var leafDisclosure =
                realizedOrder.Single(button =>
                    AutomationProperties.GetAutomationId(button)
                        == "folder-disclosure:root/b");
            Require(
                rootDisclosurePosition >= 0
                && rootLabelPosition > rootDisclosurePosition
                && !leafDisclosure.IsEnabled
                && !leafDisclosure.IsEffectivelyEnabled
                && leafDisclosure.Opacity == 0,
                "Expanded folder keyboard ordering or disabled leaf disclosure Tab-skip contract regressed.");

            var nestedDisclosure =
                hierarchyView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .First(button =>
                        string.Equals(
                            AutomationProperties.GetName(button),
                            "a を開く",
                            StringComparison.Ordinal));
            Require(
                nestedDisclosure.Focus(),
                "Nested folder disclosure did not accept keyboard focus.");
            nestedDisclosure.RaiseEvent(
                new RoutedEventArgs(
                    Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var expandedNestedDisclosure =
                hierarchyView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button =>
                        AutomationProperties.GetAutomationId(button)
                            == "folder-disclosure:root/a");
            Require(
                VisibleFolderCount(hierarchyList) == 4
                && hierarchyExpansion.Contains("root/a")
                && expandedNestedDisclosure.IsFocused
                && !ReferenceEquals(expandedNestedDisclosure, nestedDisclosure)
                && AutomationProperties.GetName(expandedNestedDisclosure)
                    == "a を閉じる",
                "Expanding a nested folder lost focus or hid its descendants.");

            // The same focused folder must survive collapse/re-expand,
            // without preserving a recycled disclosure button instance.
            expandedNestedDisclosure.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var collapsedNestedDisclosure =
                hierarchyView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button =>
                        AutomationProperties.GetAutomationId(button)
                            == "folder-disclosure:root/a");
            Require(
                VisibleFolderCount(hierarchyList) == 3
                && !hierarchyExpansion.Contains("root/a")
                && collapsedNestedDisclosure.IsFocused
                && AutomationProperties.GetName(collapsedNestedDisclosure)
                    == "a を開く",
                "Collapsing a nested folder lost focus on its new disclosure.");
            collapsedNestedDisclosure.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Require(
                VisibleFolderCount(hierarchyList) == 4
                && hierarchyExpansion.Contains("root/a"),
                "Re-expanding a nested folder lost its expanded subtree.");

            var currentRootDisclosure =
                hierarchyView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button =>
                        AutomationProperties.GetAutomationId(button)
                            == "folder-disclosure:root");
            Require(
                currentRootDisclosure.Focus(),
                "Root folder disclosure could not refocus for collapse.");
            currentRootDisclosure.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var collapsedRootDisclosure =
                hierarchyView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button =>
                        AutomationProperties.GetAutomationId(button)
                            == "folder-disclosure:root");
            Require(
                VisibleFolderCount(hierarchyList) == 1
                && collapsedRootDisclosure.IsFocused
                && AutomationProperties.GetName(collapsedRootDisclosure)
                    == "root を開く",
                "Collapsing a root folder lost focus or leaked descendants.");

            // If another still-attached owner control receives focus
            // before deferred restoration, the user's choice wins.
            collapsedRootDisclosure.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            Require(
                allFoldersButton.Focus(),
                "All-folders command could not take deliberate focus.");
            Dispatcher.UIThread.RunJobs();
            Require(
                allFoldersButton.IsFocused
                && VisibleFolderCount(hierarchyList) == 4
                && hierarchyExpansion.Contains("root"),
                "Folder disclosure restoration stole focus from All folders.");

            var realizedFolderButton =
                hierarchyView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .First(
                        button =>
                            string.Equals(
                                AutomationProperties.GetName(
                                    button),
                                "フォルダー: root",
                                StringComparison.Ordinal));
            Require(
                realizedFolderButton.Classes.Contains(
                    "lumine-folder-row")
                && !realizedFolderButton.Classes.Contains(
                    "selected")
                && realizedFolderButton.Resources.Count == 0
                && realizedFolderButton.BorderThickness
                    == new Thickness(1),
                "Folder tree row restored per-control paint resources or lost reserved keyboard focus ring.");

            if (visualOutputDirectory is not null)
            {
                CaptureVisualEvidence(
                    hierarchyWindow,
                    "folders-navigation-420x600");
            }

            hierarchyWindow.Close();

            // Color alone must never identify the current folder. Check the
            // nested selected state at ordinary and accessible text sizes,
            // including its visible checkmark and spoken "表示中" label.
            var originalFolderScale =
                LumineVisualMetrics.TextScaleFactor;
            var folderScaleApp = Application.Current
                ?? throw new InvalidOperationException("Folder accessibility smoke has no Avalonia application.");
            try
            {
                foreach (var selectedFolderScale in AppSmokeExpected.AccessibilityScales)
                {
                    LumineVisualMetrics.ConfigureTextScaleFactor(
                        selectedFolderScale);
                    App.RefreshScaledProductResources(
                        folderScaleApp);
                    var selectedFolderView =
                        ProductNavigationViews.CreateFolders(
                            hierarchyFolders,
                            "root/a",
                            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "root" },
                            static _ => Task.CompletedTask);
                    var selectedFolderWindow =
                        new Window
                        {
                            Width = 420,
                            Height = 600,
                            Content = selectedFolderView
                        };
                    selectedFolderWindow.Show();
                    Dispatcher.UIThread.RunJobs();

                    var selectedFolderButton =
                        selectedFolderView
                            .GetVisualDescendants()
                            .OfType<Button>()
                            .First(
                                button => string.Equals(
                                    AutomationProperties.GetName(button),
                                    "フォルダー: root/a（表示中）",
                                    StringComparison.Ordinal));
                    var currentFolderText =
                        selectedFolderButton.Content as TextBlock;
                    var rootFolderButton =
                        selectedFolderView
                            .GetVisualDescendants()
                            .OfType<Button>()
                            .First(
                                button => string.Equals(
                                    AutomationProperties.GetName(button),
                                    "フォルダー: root",
                                    StringComparison.Ordinal));
                    var unselectedAll =
                        selectedFolderView
                            .GetVisualDescendants()
                            .OfType<Button>()
                            .First(
                                button => string.Equals(
                                    AutomationProperties.GetName(button),
                                    "すべての画像",
                                    StringComparison.Ordinal));

                    Require(
                        selectedFolderButton.Classes.Contains("selected")
                        && currentFolderText?.Text == "✓ a"
                        && selectedFolderButton.Resources.Count == 0
                        && rootFolderButton.Content is TextBlock
                            { Text: "root" }
                        && !rootFolderButton.Classes.Contains("selected")
                        && unselectedAll.Content as string == "すべての画像"
                        && !unselectedAll.Classes.Contains("selected")
                        && selectedFolderButton.BorderThickness
                            == new Thickness(1),
                        "Selected folder lacks a non-color current marker or reserved keyboard ring.");

                    if (visualOutputDirectory is not null)
                    {
                        CaptureVisualEvidence(
                            selectedFolderWindow,
                            selectedFolderScale > 2
                                ? "folders-selected-420x600-text225"
                                : "folders-selected-420x600");
                    }

                    var selectedFolderBoundsBeforeFocus =
                        selectedFolderButton.Bounds;
                    var rootFolderBoundsBeforeFocus =
                        rootFolderButton.Bounds;
                    Require(
                        selectedFolderButton.Focus(),
                        "Selected folder could not receive keyboard focus.");
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        selectedFolderButton.IsFocused
                        && selectedFolderButton.BorderThickness
                            == new Thickness(1)
                        && selectedFolderButton.BorderBrush
                            is ISolidColorBrush focusedFolderBrush
                        && focusedFolderBrush.Color == LumineDesign.FocusColor
                        && selectedFolderButton.Bounds
                            == selectedFolderBoundsBeforeFocus
                        && rootFolderButton.Bounds
                            == rootFolderBoundsBeforeFocus,
                        "Selected Folder focus lacked visible shared ring or moved neighbouring folder rows.");

                    if (visualOutputDirectory is not null)
                    {
                        CaptureVisualEvidence(
                            selectedFolderWindow,
                            selectedFolderScale > 2
                                ? "folders-focus-420x600-text225"
                                : "folders-focus-420x600");
                    }
                    selectedFolderWindow.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
            finally
            {
                LumineVisualMetrics.ConfigureTextScaleFactor(
                    originalFolderScale);
                App.RefreshScaledProductResources(
                    folderScaleApp);
            }

            navigationFolderMs = navigationScaleWatch.Elapsed.TotalMilliseconds;
            // Diagnostics only: preserve the original 2,000ms end-to-end
            // acceptance stopwatch and every actual UI exercise.
            var tagInitialListMs = 0d;
            var tagFilterMs = 0d;
            var tagSelection100Ms = 0d;
            var tagSelection225Ms = 0d;
            var tagScaleRefreshMs = 0d;
            var tagScreenshotMs = 0d;
            var tagPhaseStartMs = navigationFolderMs;
            var tagsView =
                ProductNavigationViews.CreateTags(
                    largeTags,
                    Array.Empty<string>(),
                    static _ => Task.CompletedTask,
                    static (_, _) => Task.CompletedTask,
                    static (_, _, _) => Task.CompletedTask,
                    static _ => Task.CompletedTask);
            scaleWindow =
                new Window
                {
                    Width = 420,
                    Height = 600,
                    Content = tagsView
                };
            scaleWindow.Show();
            Dispatcher.UIThread.RunJobs();
            Require(
                RealizedNavigationRows(tagsView) is > 0 and < 128,
                "10k tag navigation materialized an unbounded visual tree.");

            // Browsing 10k Tags must not construct hidden complex
            // ColorPickers for a create Flyout the user never opens.
            var unopenedCreateAction =
                tagsView.GetVisualDescendants()
                    .OfType<Button>()
                    .First(button => button.Content as string == "＋ 新規");
            Require(
                unopenedCreateAction.Flyout is Flyout
                {
                    Content: Border unopenedCreateSurface
                }
                && !unopenedCreateSurface
                    .GetVisualDescendants()
                    .OfType<TagColorEditor>()
                    .Any(),
                "Tag navigation eagerly instantiated a hidden new-tag ColorPicker.");

            tagInitialListMs =
                navigationScaleWatch.Elapsed.TotalMilliseconds - tagPhaseStartMs;
            tagPhaseStartMs = navigationScaleWatch.Elapsed.TotalMilliseconds;
            var tagSearch =
                tagsView.GetVisualDescendants()
                    .OfType<TextBox>()
                    .First(box =>
                        string.Equals(
                            box.PlaceholderText,
                            "タグを検索",
                            StringComparison.Ordinal));
            var tagList =
                tagsView.GetVisualDescendants()
                    .OfType<ListBox>()
                    .First();
            var templateBeforeTagSearch = tagList.ItemTemplate;
            tagSearch.Text = "tag-09999";
            await Task.Delay(180);
            Dispatcher.UIThread.RunJobs();

            Require(
                tagList.ItemsSource?.Cast<LibraryTagInfo>()
                    .SingleOrDefault()?.Name
                    == "tag-09999"
                && tagList.GetRealizedContainers().Count() < 128
                && templateBeforeTagSearch is not null
                && ReferenceEquals(tagList.ItemTemplate, templateBeforeTagSearch),
                "Large tag filtering changed its recycling template or lost bounded realization.");
            scaleWindow.Close();
            tagFilterMs =
                navigationScaleWatch.Elapsed.TotalMilliseconds - tagPhaseStartMs;

            // The filter and manage presentations must expose the same
            // selected-tag state without relying on row or dot color.
            const string selectedTagName =
                "a-very-long-tag-name-that-must-trim";
            var selectedTagFixtures =
                new[]
                {
                    new LibraryTagInfo(
                        1,
                        selectedTagName,
                        "#123456",
                        1),
                    new LibraryTagInfo(
                        2,
                        "short",
                        "#abcdef",
                        4)
                };
            var originalSelectedTagScale =
                LumineVisualMetrics.TextScaleFactor;
            var tagScaleApp = Application.Current
                ?? throw new InvalidOperationException("Selected Tag smoke has no current application.");
            try
            {
                foreach (var selectedTagScale in AppSmokeExpected.AccessibilityScales)
                {
                    var selectionScaleStartMs =
                        navigationScaleWatch.Elapsed.TotalMilliseconds;
                    LumineVisualMetrics.ConfigureTextScaleFactor(
                        selectedTagScale);
                    var scaleRefreshStart = Stopwatch.GetTimestamp();
                    App.RefreshScaledProductResources(
                        tagScaleApp);
                    tagScaleRefreshMs += Stopwatch.GetElapsedTime(
                        scaleRefreshStart).TotalMilliseconds;
                    var selectedTagView =
                        ProductNavigationViews.CreateTags(
                            selectedTagFixtures,
                            new[] { selectedTagName },
                            static _ => Task.CompletedTask,
                            static (_, _) => Task.CompletedTask,
                            static (_, _, _) => Task.CompletedTask,
                            static _ => Task.CompletedTask);
                    var orderedSelectedRows =
                        selectedTagView.GetVisualDescendants()
                            .OfType<ListBox>()
                            .Single()
                            .ItemsSource?
                            .Cast<LibraryTagInfo>()
                            .ToArray();
                    Require(
                        orderedSelectedRows is { Length: 2 }
                        && orderedSelectedRows[0].Name == selectedTagName
                        && orderedSelectedRows[1].Name == "short",
                        "Selected Tag must remain before a higher-count unselected Tag.");
                    selectedTagView.Width = 300;
                    selectedTagView.HorizontalAlignment =
                        Avalonia.Layout.HorizontalAlignment.Left;
                    var selectedTagWindow =
                        new Window
                        {
                            Width = 420,
                            Height = 600,
                            Content = selectedTagView
                        };
                    selectedTagWindow.Show();
                    Dispatcher.UIThread.RunJobs();

                    var selectedTagAction =
                        selectedTagView.GetVisualDescendants()
                            .OfType<Button>()
                            .First(
                                button =>
                                    AutomationProperties.GetName(button)
                                        == $"タグ: {selectedTagName}（選択中）");
                    var unselectedTagAction =
                        selectedTagView.GetVisualDescendants()
                            .OfType<Button>()
                            .First(
                                button =>
                                    AutomationProperties.GetName(button)
                                        == "タグ: short");
                    var selectedTagText =
                        (selectedTagAction.Content as Grid)?
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .FirstOrDefault(
                                text =>
                                    text.Classes.Contains("lumine-tag-name"));
                    var selectedTagMarker =
                        (selectedTagAction.Content as Grid)?
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .FirstOrDefault(
                                text =>
                                    text.Classes.Contains("lumine-tag-selection-marker"));
                    var unselectedTagText =
                        (unselectedTagAction.Content as Grid)?
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .FirstOrDefault(
                                text =>
                                    text.Classes.Contains("lumine-tag-name"));
                    Require(
                        selectedTagAction.Classes.Contains("selected")
                        && !unselectedTagAction.Classes.Contains("selected")
                        && selectedTagText?.Text == selectedTagName
                        && selectedTagText.Classes.Contains("selected")
                        && selectedTagMarker?.Text == "✓"
                        && selectedTagMarker.IsEffectivelyVisible
                        && selectedTagMarker.Bounds.Width >= 10
                        && unselectedTagText?.Text == "short"
                        && !unselectedTagText.Classes.Contains("selected")
                        && selectedTagAction.Resources.Count == 0
                        && selectedTagAction.BorderThickness
                            == new Thickness(0),
                        "Tag browse selection lost the visible checkmark, accessible state or quiet row styling.");

                    if (visualOutputDirectory is not null)
                    {
                        var captureStart = Stopwatch.GetTimestamp();
                        CaptureVisualEvidence(
                            selectedTagWindow,
                            selectedTagScale > 2
                                ? "tags-selected-420x600-text225"
                                : "tags-selected-420x600");
                        tagScreenshotMs += Stopwatch.GetElapsedTime(
                            captureStart).TotalMilliseconds;
                    }

                    var selectedTagTemplateBeforeManage =
                        selectedTagView.GetVisualDescendants()
                            .OfType<ListBox>()
                            .Single().ItemTemplate;
                    var tagManageAction =
                        selectedTagView.GetVisualDescendants()
                            .OfType<Button>()
                            .First(button => button.Content as string
                                == "管理");
                    tagManageAction.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        !ReferenceEquals(
                            selectedTagTemplateBeforeManage,
                            selectedTagView.GetVisualDescendants()
                                .OfType<ListBox>()
                                .Single().ItemTemplate),
                        "Tag manage-mode toggle reused a stale browse-row template.");

                    // Both of these small-list Edit rows are realized,
                    // but their unused Flyouts must not allocate a
                    // heavyweight TagColorEditor/ColorPicker yet.
                    var unopenedEditFlyouts =
                        selectedTagView.GetVisualDescendants()
                            .OfType<Button>()
                            .Where(button => button.Content as string
                                == "編集")
                            .Select(button => button.Flyout as Flyout)
                            .ToArray();
                    Require(
                        unopenedEditFlyouts.Length == 2
                        && unopenedEditFlyouts.All(flyout =>
                            flyout?.Content is Border editSurface
                            && !editSurface.GetVisualDescendants()
                                .OfType<TagColorEditor>().Any()),
                        "Tag management eagerly instantiated an unopened Edit ColorPicker.");

                    var selectedManageSurface =
                        selectedTagView.GetVisualDescendants()
                            .OfType<Border>()
                            .First(
                                surface =>
                                    AutomationProperties.GetName(surface)
                                        == $"タグ: {selectedTagName}（選択中）");
                    var unselectedManageSurface =
                        selectedTagView.GetVisualDescendants()
                            .OfType<Border>()
                            .First(
                                surface =>
                                    AutomationProperties.GetName(surface)
                                        == "タグ: short");
                    var selectedManageText =
                        selectedManageSurface.GetVisualDescendants()
                            .OfType<TextBlock>()
                            .FirstOrDefault(text =>
                                text.Classes.Contains("lumine-tag-name"));
                    var selectedManageMarker =
                        selectedManageSurface.GetVisualDescendants()
                            .OfType<TextBlock>()
                            .FirstOrDefault(text =>
                                text.Classes.Contains("lumine-tag-selection-marker"));
                    var unselectedManageText =
                        unselectedManageSurface.GetVisualDescendants()
                            .OfType<TextBlock>()
                            .FirstOrDefault(text =>
                                text.Classes.Contains("lumine-tag-name"));
                    Require(
                        selectedManageSurface.Classes.Contains("selected")
                        && !unselectedManageSurface.Classes.Contains("selected")
                        && selectedManageText?.Text == selectedTagName
                        && selectedManageText.Classes.Contains("selected")
                        && selectedManageMarker?.Text == "✓"
                        && selectedManageMarker.IsEffectivelyVisible
                        && selectedManageMarker.Bounds.Width >= 10
                        && unselectedManageText?.Text == "short"
                        && !unselectedManageText.Classes.Contains("selected")
                        && selectedTagView.GetVisualDescendants()
                            .OfType<Button>()
                            .Count(button =>
                                button.Content as string == "編集") == 2
                        && selectedTagView.GetVisualDescendants()
                            .OfType<Button>()
                            .Count(button =>
                                button.Content as string == "削除") == 2,
                        "Tag management selection lost non-color state or its editing actions.");

                    if (selectedTagScale >= 1.75)
                    {
                        var selectedManageRow =
                            selectedManageSurface.GetVisualAncestors()
                                .OfType<Grid>()
                                .First(grid =>
                                    grid.Children.Contains(selectedManageSurface));
                        var manageActionRow =
                            selectedManageRow.Children
                                .OfType<StackPanel>()
                                .First(stack =>
                                    stack.Classes.Contains(
                                        "lumine-tag-manage-actions"));
                        Require(
                            selectedManageText is not null
                            && selectedManageText.Bounds.Width >= 75
                            && manageActionRow.Bounds.Y
                                >= selectedManageSurface.Bounds.Bottom - 0.5
                            && manageActionRow.GetVisualDescendants()
                                .OfType<Button>()
                                .Count(button => button.Content as string
                                    is "編集" or "削除") == 2,
                            "225% managed Tag row compressed its long name or overlaid its actions.");
                    }

                    if (visualOutputDirectory is not null)
                    {
                        var captureStart = Stopwatch.GetTimestamp();
                        CaptureVisualEvidence(
                            selectedTagWindow,
                            selectedTagScale > 2
                                ? "tags-managed-selected-420x600-text225"
                                : "tags-managed-selected-420x600");
                        tagScreenshotMs += Stopwatch.GetElapsedTime(
                            captureStart).TotalMilliseconds;
                    }
                    selectedTagWindow.Close();
                    Dispatcher.UIThread.RunJobs();
                    var selectedScaleMs =
                        navigationScaleWatch.Elapsed.TotalMilliseconds
                        - selectionScaleStartMs;
                    if (selectedTagScale == 1.0)
                    {
                        tagSelection100Ms = selectedScaleMs;
                    }
                    else
                    {
                        tagSelection225Ms = selectedScaleMs;
                    }
                }
            }
            finally
            {
                LumineVisualMetrics.ConfigureTextScaleFactor(
                    originalSelectedTagScale);
                var scaleRestoreStart = Stopwatch.GetTimestamp();
                App.RefreshScaledProductResources(
                    tagScaleApp);
                tagScaleRefreshMs += Stopwatch.GetElapsedTime(
                    scaleRestoreStart).TotalMilliseconds;
            }

            navigationTagMs = navigationScaleWatch.Elapsed.TotalMilliseconds;
            Console.WriteLine(
                $"High-count Tag navigation breakdown: " +
                $"initial={tagInitialListMs:F1}ms, filter_including_debounce={tagFilterMs:F1}ms, " +
                $"selection100={tagSelection100Ms:F1}ms, selection225={tagSelection225Ms:F1}ms, " +
                $"scale_resource_refresh_subset={tagScaleRefreshMs:F1}ms, " +
                $"visual_capture_subset={tagScreenshotMs:F1}ms, " +
                $"tag_total={navigationTagMs - navigationFolderMs:F1}ms.");
            var publicationsView =
                ProductNavigationViews.CreatePublicationEntry(
                    largePublications);
            scaleWindow =
                new Window
                {
                    Width = 420,
                    Height = 600,
                    Content = publicationsView
                };
            scaleWindow.Show();
            Dispatcher.UIThread.RunJobs();
            var publicationList =
                publicationsView
                    .GetVisualDescendants()
                    .OfType<ListBox>()
                    .Single();
            var publicationRow =
                publicationsView
                    .GetVisualDescendants()
                    .OfType<Border>()
                    .First(
                        border =>
                            border.Classes.Contains(
                                "lumine-publication-row"));
            Require(
                RealizedNavigationRows(publicationsView) is > 0 and < 128
                && publicationList.Classes.Contains(
                    "lumine-flat-list")
                && publicationRow.BorderThickness
                    == new Thickness(0),
                "Publication navigation materialized an unbounded tree or regressed to bordered card rows.");
            if (visualOutputDirectory is not null)
            {
                CaptureVisualEvidence(
                    scaleWindow,
                    "publication-navigation-420x600");
            }
            scaleWindow.Close();

            var publicationLoadMoreCalls = 0;
            var pagedPublicationView =
                ProductNavigationViews.CreatePublicationEntry(
                    largePublications.Take(100).ToArray(),
                    totalCount: 150,
                    hasMore: true,
                    loadMore:
                        () =>
                        {
                            publicationLoadMoreCalls++;
                            return Task.FromResult(
                                new PublicationPage(
                                    largePublications
                                        .Skip(100)
                                        .Take(50)
                                        .ToArray(),
                                    NextCursor: null,
                                    TotalCount: 150));
                        });
            scaleWindow =
                new Window
                {
                    Width = 420,
                    Height = 600,
                    Content = pagedPublicationView
                };
            scaleWindow.Show();
            Dispatcher.UIThread.RunJobs();

            var publicationLoadMore =
                pagedPublicationView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(
                        button =>
                            string.Equals(
                                button.Content as string,
                                "さらに読み込む",
                                StringComparison.Ordinal));
            Require(
                publicationLoadMore.Focus(),
                "Publication Load More command did not accept keyboard focus.");
            publicationLoadMore.RaiseEvent(
                new RoutedEventArgs(
                    Button.ClickEvent));
            for (var attempt = 0;
                 attempt < 50
                 && publicationLoadMoreCalls == 0;
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }
            Dispatcher.UIThread.RunJobs();

            var pagedPublicationList =
                pagedPublicationView
                    .GetVisualDescendants()
                    .OfType<ListBox>()
                    .Single();
            Require(
                publicationLoadMoreCalls == 1
                && AutomationProperties.GetName(pagedPublicationList)
                    == "公開履歴一覧"
                && pagedPublicationList.ItemsSource
                    ?.Cast<PublicationInfo>()
                    .Count() == 150
                && !publicationLoadMore.IsVisible
                && pagedPublicationList.Focusable
                && pagedPublicationList.IsFocused
                && pagedPublicationList
                    .GetRealizedContainers()
                    .Count() < 128,
                $"Publication load-more focus failed: calls={publicationLoadMoreCalls}, count={pagedPublicationList.ItemsSource?.Cast<PublicationInfo>().Count()}, hidden={!publicationLoadMore.IsVisible}, listFocusable={pagedPublicationList.Focusable}, listFocused={pagedPublicationList.IsFocused}, focusedControl={scaleWindow.FocusManager?.GetFocusedElement()?.GetType().Name}, bounded={pagedPublicationList.GetRealizedContainers().Count() < 128}.");
            scaleWindow.Close();
            Dispatcher.UIThread.RunJobs();

            navigationScaleWatch.Stop();
            // Preserve the exact hard wall-clock budget and add elapsed
            // breakdown only to distinguish rendering from scheduling noise.
            Console.WriteLine(
                $"High-count navigation stages: folders={navigationFolderMs:F1}ms, " +
                $"tags={(navigationTagMs - navigationFolderMs):F1}ms, " +
                $"publications={(navigationScaleWatch.Elapsed.TotalMilliseconds - navigationTagMs):F1}ms, " +
                $"total={navigationScaleWatch.Elapsed.TotalMilliseconds:F1}ms.");
            Require(
                navigationScaleWatch.Elapsed
                    < TimeSpan.FromSeconds(2),
                $"High-count navigation acceptance exceeded the responsiveness budget: {navigationScaleWatch.Elapsed.TotalMilliseconds:N0} ms " +
                $"(folders={navigationFolderMs:F1}ms, tags={(navigationTagMs - navigationFolderMs):F1}ms, publications={(navigationScaleWatch.Elapsed.TotalMilliseconds - navigationTagMs):F1}ms).");

            // Keyboard focus deliberately moved during an asynchronous
            // page load must win over the Load More focus handoff.
            var delayedPublicationPage =
                new TaskCompletionSource<PublicationPage>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            var delayedPublicationView =
                ProductNavigationViews.CreatePublicationEntry(
                    largePublications.Take(1).ToArray(),
                    totalCount: 2,
                    hasMore: true,
                    loadMore: () => delayedPublicationPage.Task);
            var otherOwnerAction = new Button
            {
                Content = "独立操作"
            };
            var delayedHost = new StackPanel();
            delayedHost.Children.Add(otherOwnerAction);
            delayedHost.Children.Add(delayedPublicationView);
            var delayedWindow = new Window
            {
                Width = 420,
                Height = 600,
                Content = delayedHost
            };
            delayedWindow.Show();
            Dispatcher.UIThread.RunJobs();
            var delayedLoadMore =
                delayedPublicationView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button =>
                        button.Content as string == "さらに読み込む");
            Require(
                delayedLoadMore.Focus(),
                "Delayed Publication Load More could not take keyboard focus.");
            delayedLoadMore.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            Require(
                otherOwnerAction.Focus(),
                "Deliberate owner control could not take focus during Publication loading.");
            delayedPublicationPage.SetResult(
                new PublicationPage(
                    largePublications.Skip(1).Take(1).ToArray(),
                    NextCursor: null,
                    TotalCount: 2));
            for (var attempt = 0;
                 attempt < 50
                 && delayedLoadMore.IsVisible;
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }
            Dispatcher.UIThread.RunJobs();
            Require(
                !delayedLoadMore.IsVisible
                && otherOwnerAction.IsFocused
                && delayedPublicationView
                    .GetVisualDescendants()
                    .OfType<ListBox>()
                    .Single()
                    .ItemsSource
                    ?.Cast<PublicationInfo>()
                    .Count() == 2,
                "Final Publication page stole deliberately changed owner focus.");

            // Programmatic/pointer-style activation from an unfocused
            // button must not transfer focus to the history list.
            var pointerPublicationView =
                ProductNavigationViews.CreatePublicationEntry(
                    largePublications.Take(1).ToArray(),
                    totalCount: 2,
                    hasMore: true,
                    loadMore: () => Task.FromResult(
                        new PublicationPage(
                            largePublications.Skip(1).Take(1).ToArray(),
                            NextCursor: null,
                            TotalCount: 2)));
            var pointerOwnerAction = new Button
            {
                Content = "独立操作"
            };
            var pointerHost = new StackPanel();
            pointerHost.Children.Add(pointerOwnerAction);
            pointerHost.Children.Add(pointerPublicationView);
            delayedWindow.Content = pointerHost;
            Dispatcher.UIThread.RunJobs();
            var pointerLoadMore =
                pointerPublicationView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button =>
                        button.Content as string == "さらに読み込む");
            Require(
                pointerOwnerAction.Focus(),
                "Pointer-style Publication loading lost independent owner focus.");
            pointerLoadMore.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Require(
                !pointerLoadMore.IsVisible
                && pointerOwnerAction.IsFocused,
                "Unfocused Publication Load More stole keyboard focus.");
            delayedWindow.Close();
            Dispatcher.UIThread.RunJobs();

            var pixivMetadataEditor =
                new CreativePublicationPixivMetadataEditor();
            Require(
                pixivMetadataEditor
                    .AgeRestrictionOptionsForSmoke
                    .SequenceEqual(
                        AppSmokeExpected.AgeRestrictionLabels,
                        StringComparer.Ordinal)
                && string.Equals(
                    pixivMetadataEditor
                        .SelectedAgeRestrictionForSmoke,
                    "全年齢",
                    StringComparison.Ordinal)
                && pixivMetadataEditor
                    .AgeRestrictionAccessibleForSmoke
                && string.Equals(
                    pixivMetadataEditor
                        .PlatformMetadataJson,
                    "{\"ageRestriction\":\"all\",\"aiGenerated\":true}",
                    StringComparison.Ordinal),
                "Pixiv Publication metadata editor did not restore the v1 all-age / AI-generated defaults.");

            pixivMetadataEditor
                .SelectAgeRestrictionForSmoke(
                    "R-18G");
            pixivMetadataEditor
                .AiGeneratedForSmoke = false;
            Require(
                string.Equals(
                    pixivMetadataEditor
                        .PlatformMetadataJson,
                    "{\"ageRestriction\":\"r18g\",\"aiGenerated\":false}",
                    StringComparison.Ordinal),
                "Pixiv R-18G authoring did not persist the canonical r18g value independently from AI-generated state.");

            var allAgeFlags =
                ProductNavigationViews
                    .ExtractPublicationFlagsForSmoke(
                        "{\"ageRestriction\":\"all\"}");
            var r18Flags =
                ProductNavigationViews
                    .ExtractPublicationFlagsForSmoke(
                        "{\"ageRestriction\":\"r18\"}");
            var r18gFlags =
                ProductNavigationViews
                    .ExtractPublicationFlagsForSmoke(
                        "{\"ageRestriction\":\"r18g\"}");
            var legacyR18gFlags =
                ProductNavigationViews
                    .ExtractPublicationFlagsForSmoke(
                        "{\"ageRestriction\":\"R-18G\"}");
            Require(
                allAgeFlags.Contains(
                    "年齢制限: 全年齢",
                    StringComparer.Ordinal)
                && r18Flags.Contains(
                    "年齢制限: R-18",
                    StringComparer.Ordinal)
                && r18gFlags.Contains(
                    "年齢制限: R-18G",
                    StringComparer.Ordinal)
                && legacyR18gFlags.Contains(
                    "年齢制限: R-18G",
                    StringComparer.Ordinal),
                "Publication history did not humanize canonical and legacy Pixiv age restrictions.");

            var publicationDetailSummaryAssets =
                Enumerable.Range(
                        0,
                        LibraryRepository.PublicationSummaryAssetLimit)
                    .Select(
                        index =>
                            new PublicationAssetSnapshot(
                                index + 1,
                                $"publish-{index:D3}.png",
                                $"publish-{index:D3}.png",
                                index))
                    .ToArray();
            var publicationDetailFullAssets =
                Enumerable.Range(0, 20)
                    .Select(
                        index =>
                            new PublicationAssetSnapshot(
                                index + 1,
                                $"publish-{index:D3}.png",
                                $"publish-{index:D3}.png",
                                index))
                    .ToArray();
            var publicationDetailSummary =
                new PublicationInfo(
                    90_001,
                    1,
                    null,
                    "Expandable Publication",
                    new string('B', 420),
                    "tag-one tag-two",
                    "Pixiv",
                    "Smoke Creator",
                    now,
                    "external-only",
                    string.Empty,
                    "{\"aiGenerated\":true,\"ageRestriction\":\"r18\"}",
                    publicationDetailSummaryAssets,
                    now,
                    now,
                    AssetCount: 20);
            var publicationDetailFull =
                publicationDetailSummary with
                {
                    Assets =
                        publicationDetailFullAssets
                };
            var publicationDetailLoadCalls =
                0;
            var expandablePublicationView =
                ProductNavigationViews.CreatePublicationEntry(
                    new[]
                    {
                        publicationDetailSummary
                    },
                    totalCount: 1,
                    hasMore: false,
                    loadMore:
                        static () =>
                            Task.FromResult(
                                new PublicationPage(
                                    Array.Empty<PublicationInfo>(),
                                    null,
                                    1)),
                    loadPublicationDetail:
                        publication =>
                        {
                            publicationDetailLoadCalls++;
                            return Task.FromResult<PublicationInfo?>(
                                publication.Id
                                    == publicationDetailFull.Id
                                        ? publicationDetailFull
                                        : null);
                        });
            scaleWindow =
                new Window
                {
                    Width = 420,
                    Height = 600,
                    Content =
                        expandablePublicationView
                };
            scaleWindow.Show();
            Dispatcher.UIThread.RunJobs();

            var collapsedPublicationText =
                string.Join(
                    "\n",
                    expandablePublicationView
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Select(
                            static text =>
                                text.Text));
            Require(
                collapsedPublicationText.Contains(
                    "外部ID: external-only",
                    StringComparison.Ordinal),
                "Publication summary hid External ID when External URL was empty.");

            var publicationExpand =
                expandablePublicationView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(
                        button =>
                            string.Equals(
                                button.Content as string,
                                "投稿内容をすべて表示",
                                StringComparison.Ordinal));
            publicationExpand.RaiseEvent(
                new RoutedEventArgs(
                    Button.ClickEvent));
            for (var attempt = 0;
                 attempt < 100
                 && !string.Equals(
                     publicationExpand.Content as string,
                     "詳細を閉じる",
                     StringComparison.Ordinal);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }
            Dispatcher.UIThread.RunJobs();

            var expandedPublicationText =
                string.Join(
                    "\n",
                    expandablePublicationView
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Select(
                            static text =>
                                text.Text));
            var expandedDetailSurface =
                expandablePublicationView
                    .GetVisualDescendants()
                    .OfType<Border>()
                    .First(
                        border =>
                            border.Classes.Contains(
                                "lumine-publication-detail"));
            Require(
                publicationDetailLoadCalls == 1
                && string.Equals(
                    publicationExpand.Content as string,
                    "詳細を閉じる",
                    StringComparison.Ordinal)
                && expandedPublicationText.Contains(
                    "20. publish-019.png",
                    StringComparison.Ordinal)
                && expandedPublicationText.Contains(
                    "AI生成: はい",
                    StringComparison.Ordinal)
                && expandedPublicationText.Contains(
                    "年齢制限: R-18",
                    StringComparison.Ordinal)
                && expandedDetailSurface.BorderThickness
                    == new Thickness(0),
                "Publication history did not expose the complete snapshot or regressed its detail inset to a bordered card.");

            if (visualOutputDirectory is not null)
            {
                CaptureVisualEvidence(
                    scaleWindow,
                    "publication-detail-420x600");
            }

            publicationExpand.RaiseEvent(
                new RoutedEventArgs(
                    Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Require(
                string.Equals(
                    publicationExpand.Content as string,
                    "投稿内容をすべて表示",
                    StringComparison.Ordinal),
                "Publication detail did not collapse back to the bounded summary.");

            publicationExpand.RaiseEvent(
                new RoutedEventArgs(
                    Button.ClickEvent));
            for (var attempt = 0;
                 attempt < 100
                 && !string.Equals(
                     publicationExpand.Content as string,
                     "詳細を閉じる",
                     StringComparison.Ordinal);
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }
            Require(
                publicationDetailLoadCalls == 1,
                "Publication detail reloaded the full snapshot after collapse instead of reusing the card-local detail.");
            scaleWindow.Close();
            Dispatcher.UIThread.RunJobs();

            var colorEditorSmoke =
                new TagColorEditor();
            Require(
                colorEditorSmoke.IsColorValid
                && colorEditorSmoke.SelectedColor
                    == TagColor.Default
                && colorEditorSmoke.PresetCountForSmoke
                    == TagColor.Presets.Count,
                "Reusable tag color editor did not initialize with a valid shared preset.");

            foreach (var customColor in
                     AppSmokeExpected.CustomColorInputs)
            {
                colorEditorSmoke.SetCustomTextForSmoke(
                    customColor);
                Require(
                    colorEditorSmoke.IsColorValid
                    && string.Equals(
                        colorEditorSmoke.SelectedColor,
                        customColor,
                        StringComparison.Ordinal)
                    && !colorEditorSmoke.ValidationVisibleForSmoke,
                    $"Tag color editor rejected valid custom color {customColor}.");
            }

            var alphaSmoke =
                TagColor.ToColor(
                    "#12345678");
            Require(
                alphaSmoke.R == 0x12
                && alphaSmoke.G == 0x34
                && alphaSmoke.B == 0x56
                && alphaSmoke.A == 0x78,
                "#RRGGBBAA tag color parsing drifted from repository storage semantics.");

            colorEditorSmoke.SetVisualColorForSmoke(
                Color.FromArgb(
                    0x80,
                    0x12,
                    0x34,
                    0x56));
            Require(
                colorEditorSmoke.IsColorValid
                && string.Equals(
                    colorEditorSmoke.SelectedColor,
                    "#12345680",
                    StringComparison.Ordinal)
                && string.Equals(
                    colorEditorSmoke.CustomTextForSmoke,
                    "#12345680",
                    StringComparison.Ordinal),
                "Visual tag ColorPicker did not synchronize alpha-aware color selection into the canonical HEX field.");

            colorEditorSmoke.SetCustomTextForSmoke(
                "#abcdef40");
            var visualFromHex =
                colorEditorSmoke.VisualColorForSmoke;
            Require(
                visualFromHex.R == 0xab
                && visualFromHex.G == 0xcd
                && visualFromHex.B == 0xef
                && visualFromHex.A == 0x40,
                "HEX tag color input did not synchronize back into the visual ColorPicker.");

            colorEditorSmoke.SetCustomTextForSmoke(
                "not-a-color");
            Require(
                !colorEditorSmoke.IsColorValid
                && colorEditorSmoke.SelectedColor is null
                && colorEditorSmoke.ValidationVisibleForSmoke,
                "Invalid custom tag color did not enter an explicit validation state.");

            colorEditorSmoke.SetCustomTextForSmoke(
                "  #ABCDEF80  ");
            Require(
                colorEditorSmoke.IsColorValid
                && string.Equals(
                    colorEditorSmoke.CustomTextForSmoke,
                    "#abcdef80",
                    StringComparison.Ordinal)
                && string.Equals(
                    colorEditorSmoke.SelectedColor,
                    "#abcdef80",
                    StringComparison.Ordinal),
                "Valid custom tag color was not normalized consistently for display/save.");

            colorEditorSmoke.SelectPresetForSmoke(1);
            Require(
                colorEditorSmoke.IsColorValid
                && string.Equals(
                    colorEditorSmoke.CustomTextForSmoke,
                    TagColor.Presets[1],
                    StringComparison.Ordinal)
                && string.Equals(
                    colorEditorSmoke.SelectedColor,
                    TagColor.Presets[1],
                    StringComparison.Ordinal),
                "Preset selection did not synchronize the free-entry color field.");

            var previousNavigationTextScale =
                LumineVisualMetrics.TextScaleFactor;
            var navigationScaleApp = Application.Current
                ?? throw new InvalidOperationException("Tag smoke has no current Avalonia application.");
            try
            {
                LumineVisualMetrics.ConfigureTextScaleFactor(
                    2.25);
                App.RefreshScaledProductResources(
                    navigationScaleApp);

                string? createdTagColor = null;
                long? editedTagId = null;
                string? editedTagName = null;
                string? editedTagColor = null;
                var compactTags =
                    new[]
                    {
                        new LibraryTagInfo(
                            1,
                            "a-very-long-tag-name-that-must-trim",
                            "#12345678",
                            123),
                        new LibraryTagInfo(
                            2,
                            "short",
                            "#abc",
                            4)
                    };
                var compactTagsView =
                    ProductNavigationViews.CreateTags(
                        compactTags,
                        Array.Empty<string>(),
                        static _ => Task.CompletedTask,
                        (_, color) =>
                        {
                            createdTagColor = color;
                            return Task.CompletedTask;
                        },
                        (tag, name, color) =>
                        {
                            if (string.Equals(
                                    name,
                                    "collision",
                                    StringComparison.Ordinal))
                            {
                                throw new InvalidOperationException(
                                    "Tag 'collision' already exists.");
                            }

                            editedTagId = tag.Id;
                            editedTagName = name;
                            editedTagColor = color;
                            return Task.CompletedTask;
                        },
                        static _ => Task.CompletedTask);
                compactTagsView.Width = 300;
                compactTagsView.HorizontalAlignment =
                    Avalonia.Layout.HorizontalAlignment.Left;

                var compactTagsWindow =
                    new Window
                    {
                        Width = 900,
                        Height = 600,
                        Content = compactTagsView
                    };
                compactTagsWindow.Show();
                Dispatcher.UIThread.RunJobs();

                var compactActionRow =
                    compactTagsView
                        .GetVisualDescendants()
                        .OfType<Panel>()
                        .First(
                            panel =>
                                panel.Children
                                    .OfType<Button>()
                                    .Any(
                                        button =>
                                            string.Equals(
                                                button.Content
                                                    as string,
                                                "＋ 新規",
                                                StringComparison.Ordinal))
                                && panel.Children
                                    .OfType<Button>()
                                    .Any(
                                        button =>
                                            string.Equals(
                                                button.Content
                                                    as string,
                                                "管理",
                                                StringComparison.Ordinal)));
                var newTagButton =
                    compactActionRow.Children
                        .OfType<Button>()
                        .First(
                            button =>
                                string.Equals(
                                    button.Content as string,
                                    "＋ 新規",
                                    StringComparison.Ordinal));
                var compactTagList =
                    compactTagsView
                        .GetVisualDescendants()
                        .OfType<ListBox>()
                        .Single();
                var compactTagSearch =
                    compactTagsView
                        .GetVisualDescendants()
                        .OfType<TextBox>()
                        .Single(box =>
                            box.PlaceholderText == "タグを検索");
                Require(
                    AutomationProperties.GetName(compactTagSearch)
                        == "タグを検索"
                    && AutomationProperties.GetName(compactTagList)
                        == "タグ一覧",
                    "Tag navigation search/list lack explicit accessible names.");

                var compactCreateFlyout =
                    newTagButton.Flyout as Flyout
                    ?? throw new InvalidOperationException(
                        "Top-level tag create command did not own a Flyout.");

                Require(
                    ReferenceEquals(
                        newTagButton.Flyout,
                        compactCreateFlyout),
                    "Top-level tag create Button did not own the expected Flyout.");

                compactCreateFlyout.ShowAt(
                    newTagButton);
                Dispatcher.UIThread.RunJobs();

                Require(
                    compactCreateFlyout.IsOpen,
                    "Top-level tag create Flyout could not be opened at its command anchor.");

                var compactCreateSurface =
                    compactCreateFlyout.Content as Border
                    ?? throw new InvalidOperationException(
                        "Tag create Flyout did not expose the expected product surface.");
                var compactCreateName =
                    compactCreateSurface
                        .GetVisualDescendants()
                        .OfType<TextBox>()
                        .First(
                            box =>
                                string.Equals(
                                    box.PlaceholderText,
                                    "新しいタグ名",
                                    StringComparison.Ordinal));
                Require(
                    compactCreateName.IsFocused
                    && AutomationProperties.GetName(compactCreateName)
                        == "新しいタグの名前",
                    "Tag Create flyout did not focus its explicitly named editor.");
                compactCreateFlyout.Hide();
                Dispatcher.UIThread.RunJobs();
                Require(
                    newTagButton.IsFocused,
                    "Tag Create flyout did not restore keyboard focus to the New Tag command.");
                compactCreateFlyout.ShowAt(newTagButton);
                Dispatcher.UIThread.RunJobs();

                var compactColorEditor =
                    compactCreateSurface
                        .GetVisualDescendants()
                        .OfType<TagColorEditor>()
                        .Single();
                Require(
                    compactColorEditor
                        .GetVisualDescendants()
                        .OfType<ColorPicker>()
                        .Count() == 1
                    && compactColorEditor
                        .UsesSharedThemeForSmoke
                    && compactColorEditor
                        .PresetGridIsFiveByTwoForSmoke
                    && compactColorEditor
                        .FirstPresetWidthForSmoke > 30
                    && compactColorEditor
                        .FirstPresetWidthForSmoke <= 38.5,
                    "Top-level tag create Flyout did not expose one themed, scale-aware color editor.");
                var compactCreateButton =
                    compactCreateSurface
                        .GetVisualDescendants()
                        .OfType<Button>()
                        .First(
                            button =>
                                string.Equals(
                                    button.Content as string,
                                    "作成",
                                    StringComparison.Ordinal));

                compactCreateName.Text =
                    "custom-color-smoke";
                compactColorEditor.SetCustomTextForSmoke(
                    "#12345678");
                Require(
                    !compactColorEditor.AdvancedVisibleForSmoke,
                    "Tag create expanded custom color controls by default.");

                if (visualOutputDirectory is not null)
                {
                    CaptureVisualEvidence(
                        compactTagsWindow,
                        "tags-create-900x600-text225");

                    compactColorEditor.OpenVisualPickerForSmoke();
                    await WaitForVisualPickerSpectrumAsync(
                        compactColorEditor,
                        "Tag create custom-color visual evidence");
                    CaptureVisualEvidence(
                        compactTagsWindow,
                        "tags-create-custom-color-900x600-text225");
                    compactColorEditor.CloseVisualPickerForSmoke();
                    compactColorEditor.SetAdvancedVisibleForSmoke(false);
                    Dispatcher.UIThread.RunJobs();
                }

                foreach (var navigationWidth in
                         AppSmokeExpected.NarrowNavigationWidths)
                {
                    compactCreateFlyout.Hide();
                    compactTagsView.Width =
                        navigationWidth;
                    Dispatcher.UIThread.RunJobs();

                    var closedListHeight =
                        compactTagList.Bounds.Height;
                    Require(
                        compactActionRow.Bounds.Width
                            <= compactTagsView.Bounds.Width + 0.5
                        && compactActionRow.Children
                            .OfType<Control>()
                            .Where(
                                child =>
                                    child.IsVisible)
                            .All(
                                child =>
                                    child.Bounds.X >= -0.5
                                    && child.Bounds.Right
                                        <= compactActionRow.Bounds.Width
                                            + 0.5),
                        $"Tags toolbar escaped its available width at {navigationWidth:N0} DIP / 225% text scale.");

                    compactCreateFlyout.ShowAt(
                        newTagButton);
                    Dispatcher.UIThread.RunJobs();

                    Require(
                        compactCreateFlyout.IsOpen
                        && compactCreateButton.IsEnabled
                        && compactCreateSurface.Classes.Contains(
                            "lumine-popover")
                        && compactCreateSurface.Bounds.Width
                            is > 360 and <= 400.5
                        && !compactCreateSurface
                            .GetVisualAncestors()
                            .OfType<ScrollViewer>()
                            .Any(
                                static scroll =>
                                    scroll.Viewport.Width > 0
                                    && scroll.Extent.Width
                                        > scroll.Viewport.Width + 0.5)
                        && compactColorEditor.Bounds.Width
                            <= compactCreateSurface.Bounds.Width + 0.5
                        && compactTagList.Bounds.Height > 24
                        && Math.Abs(
                            compactTagList.Bounds.Height
                            - closedListHeight) < 1,
                        $"Tag create Flyout changed pane layout or list viewport at {navigationWidth:N0} DIP / 225% text scale. "
                        + $"flyoutOpen={compactCreateFlyout.IsOpen}, "
                        + $"surface={compactCreateSurface.Bounds.Width:N1}x{compactCreateSurface.Bounds.Height:N1}, "
                        + $"pane={compactTagsView.Bounds.Width:N1}x{compactTagsView.Bounds.Height:N1}, "
                        + $"listClosed={closedListHeight:N1}, listOpen={compactTagList.Bounds.Height:N1}.");
                }

                compactTagsView.Width = 250;
                compactColorEditor.SetCustomTextForSmoke(
                    "broken");
                Dispatcher.UIThread.RunJobs();
                Require(
                    !compactCreateButton.IsEnabled,
                    "Tag creation remained enabled with an invalid custom color at the minimum navigation width.");

                compactColorEditor.SetCustomTextForSmoke(
                    "#12345678");
                Dispatcher.UIThread.RunJobs();
                Require(
                    compactCreateButton.IsEnabled,
                    "Tag creation did not recover after restoring a valid custom color.");

                compactCreateButton.RaiseEvent(
                    new RoutedEventArgs(
                        Button.ClickEvent));
                for (var attempt = 0;
                     attempt < 50
                     && createdTagColor is null;
                     attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(1);
                }
                Require(
                    string.Equals(
                        createdTagColor,
                        "#12345678",
                        StringComparison.Ordinal)
                    && !compactCreateFlyout.IsOpen,
                    "Top-level tag creation did not persist the exact validated custom color and dismiss its Flyout.");

                var manageButton =
                    compactActionRow.Children
                        .OfType<Button>()
                        .First(
                            button =>
                                string.Equals(
                                    button.Content as string,
                                    "管理",
                                    StringComparison.Ordinal));
                // When another live command receives focus during
                // dismissal, the popup's deferred return must not steal it.
                compactCreateFlyout.ShowAt(newTagButton);
                Dispatcher.UIThread.RunJobs();
                compactCreateFlyout.Hide();
                Require(
                    manageButton.Focus(),
                    "Tag toolbar Manage command could not receive focus.");
                Dispatcher.UIThread.RunJobs();
                Require(
                    manageButton.IsFocused,
                    "Tag Create focus restoration stole focus from another live command.");

                manageButton.RaiseEvent(
                    new RoutedEventArgs(
                        Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Require(
                    manageButton.Classes.Contains(
                        "active"),
                    "Tag management mode did not use the shared semantic active state.");

                var editButton =
                    compactTagsView
                        .GetVisualDescendants()
                        .OfType<Button>()
                        .First(
                            button =>
                                string.Equals(
                                    button.Content as string,
                                    "編集",
                                    StringComparison.Ordinal));
                var deleteButton =
                    compactTagsView
                        .GetVisualDescendants()
                        .OfType<Button>()
                        .First(
                            button =>
                                string.Equals(
                                    button.Content as string,
                                    "削除",
                                    StringComparison.Ordinal));
                Require(
                    !editButton
                        .GetVisualAncestors()
                        .OfType<Button>()
                        .Any(),
                    "Tag manage mode nested the edit command inside another Button.");

                var editFlyout =
                    editButton.Flyout as Flyout
                    ?? throw new InvalidOperationException(
                        "Tag edit command did not own a Flyout.");
                editFlyout.ShowAt(
                    editButton);
                Dispatcher.UIThread.RunJobs();

                var editSurface =
                    editFlyout.Content as Border
                    ?? throw new InvalidOperationException(
                        "Tag edit Flyout did not expose the expected product surface.");
                var editName =
                    editSurface
                        .GetVisualDescendants()
                        .OfType<TextBox>()
                        .First(
                            box =>
                                string.Equals(
                                    box.PlaceholderText,
                                    "タグ名",
                                    StringComparison.Ordinal));
                var editColor =
                    editSurface
                        .GetVisualDescendants()
                        .OfType<TagColorEditor>()
                        .Single();
                var saveEdit =
                    editSurface
                        .GetVisualDescendants()
                        .OfType<Button>()
                        .First(
                            button =>
                                string.Equals(
                                    button.Content as string,
                                    "保存",
                                    StringComparison.Ordinal));
                var cancelEdit =
                    editSurface
                        .GetVisualDescendants()
                        .OfType<Button>()
                        .First(
                            button =>
                                string.Equals(
                                    button.Content as string,
                                    "キャンセル",
                                    StringComparison.Ordinal));

                Require(
                    editName.IsFocused
                    && AutomationProperties.GetName(editName)
                        == "編集するタグの名前",
                    "Tag Edit flyout did not focus its explicitly named editor.");

                Require(
                    editFlyout.IsOpen
                    && editSurface.Classes.Contains(
                        "lumine-popover")
                    && editSurface.Bounds.Width
                        is > 360 and <= 400.5
                    && editName.Text
                        == compactTags[0].Name
                    && editColor.SelectedColor
                        == compactTags[0].Color
                    && editColor.UsesSharedThemeForSmoke
                    && editColor.PresetGridIsFiveByTwoForSmoke
                    && !editSurface
                        .GetVisualAncestors()
                        .OfType<ScrollViewer>()
                        .Any(
                            static scroll =>
                                scroll.Viewport.Width > 0
                                && scroll.Extent.Width
                                    > scroll.Viewport.Width + 0.5)
                    && editButton.Classes.Contains(
                        "lumine-compact")
                    && deleteButton.Classes.Contains(
                        "lumine-compact")
                    && editSurface
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Any(
                            block =>
                                string.Equals(
                                    block.Text,
                                    "123件の画像で使用",
                                    StringComparison.Ordinal)),
                    "Tag edit Flyout did not use the scale-aware shared editor surface and compact management actions.");

                Require(
                    !editColor.AdvancedVisibleForSmoke,
                    "Tag edit expanded custom color controls by default.");

                if (visualOutputDirectory is not null)
                {
                    CaptureVisualEvidence(
                        compactTagsWindow,
                        "tags-edit-900x600-text225");

                    // ColorSpectrum builds its bitmap asynchronously after layout.
                    // Wait on the actual ImageBrush rather than sleeping blindly.
                    editColor.OpenVisualPickerForSmoke();
                    await WaitForVisualPickerSpectrumAsync(
                        editColor,
                        "Tag edit custom-color visual evidence");
                    CaptureVisualEvidence(
                        compactTagsWindow,
                        "tags-edit-custom-color-900x600-text225");
                    editColor.CloseVisualPickerForSmoke();
                    editColor.SetAdvancedVisibleForSmoke(false);
                    Dispatcher.UIThread.RunJobs();
                }

                editFlyout.Hide();
                Dispatcher.UIThread.RunJobs();
                var tagEditFocusReturned =
                    editButton.IsFocused;
                var parentFocused =
                    compactTagsWindow.FocusManager
                        .GetFocusedElement() as Control;
                Require(
                    tagEditFocusReturned,
                    $"Tag Edit focus return failed: "
                    + $"origin visible={editButton.IsEffectivelyVisible}, "
                    + $"enabled={editButton.IsEnabled}, "
                    + $"attached={TopLevel.GetTopLevel(editButton) is not null}, "
                    + $"parent focus={parentFocused?.GetType().Name ?? "null"}, "
                    + $"parent button={(parentFocused as Button)?.Content as string ?? "n/a"}, "
                    + $"parent same={ReferenceEquals(parentFocused, editButton)}.");
                editFlyout.ShowAt(
                    editButton);
                Dispatcher.UIThread.RunJobs();

                editName.Text =
                    "renamed-long-tag";
                editColor.SetCustomTextForSmoke(
                    "#abcdef80");
                Dispatcher.UIThread.RunJobs();
                Require(
                    saveEdit.IsEnabled,
                    "Tag edit save did not enable for a valid renamed tag/color.");

                saveEdit.RaiseEvent(
                    new RoutedEventArgs(
                        Button.ClickEvent));
                for (var attempt = 0;
                     attempt < 50
                     && editedTagName is null;
                     attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(1);
                }
                Require(
                    editedTagId == compactTags[0].Id
                    && editedTagName
                        == "renamed-long-tag"
                    && editedTagColor
                        == "#abcdef80"
                    && !editFlyout.IsOpen,
                    "Tag edit did not submit the current tag identity/name/color and dismiss on success.");

                editFlyout.ShowAt(
                    editButton);
                Dispatcher.UIThread.RunJobs();
                editName.Text =
                    "collision";
                Dispatcher.UIThread.RunJobs();
                saveEdit.RaiseEvent(
                    new RoutedEventArgs(
                        Button.ClickEvent));
                for (var attempt = 0;
                     attempt < 50
                     && !editSurface
                         .GetVisualDescendants()
                         .OfType<TextBlock>()
                         .Any(
                             block =>
                                 block.Text?.Contains(
                                     "保存できませんでした。",
                                     StringComparison.Ordinal)
                                 == true);
                     attempt++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(1);
                }
                var tagEditFailureText =
                    editSurface
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Select(
                            static block =>
                                block.Text
                                ?? string.Empty)
                        .ToArray();
                Require(
                    editFlyout.IsOpen
                    && tagEditFailureText.Any(
                        static text =>
                            text.Contains(
                                "保存できませんでした。",
                                StringComparison.Ordinal))
                    && !tagEditFailureText.Any(
                        static text =>
                            text.Contains(
                                "already exists",
                                StringComparison.OrdinalIgnoreCase)),
                    "Tag edit failure did not remain local/retryable or leaked raw technical detail.");
                cancelEdit.RaiseEvent(
                    new RoutedEventArgs(
                        Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                var removeButton =
                    compactTagsView
                        .GetVisualDescendants()
                        .OfType<Button>()
                        .First(
                            button =>
                                string.Equals(
                                    button.Content as string,
                                    "削除",
                                    StringComparison.Ordinal));
                Require(
                    !removeButton
                        .GetVisualAncestors()
                        .OfType<Button>()
                        .Any(),
                    "Tag manage mode still nests the destructive delete button inside another Button.");

                var manageRow =
                    removeButton
                        .GetVisualAncestors()
                        .OfType<Grid>()
                        .First(
                            grid =>
                                grid.Children.Contains(removeButton)
                                || grid.Children.OfType<StackPanel>()
                                    .Any(stack =>
                                        stack.Children.Contains(removeButton)));

                foreach (var navigationWidth in
                         AppSmokeExpected.NarrowNavigationWidths)
                {
                    compactTagsView.Width =
                        navigationWidth;
                    Dispatcher.UIThread.RunJobs();

                    var deletePosition =
                        removeButton.TranslatePoint(
                            new Point(0, 0),
                            manageRow);
                    Require(
                        deletePosition is { } position
                        && position.X >= -0.5
                        && position.Y >= -0.5
                        && position.X + removeButton.Bounds.Width
                            <= manageRow.Bounds.Width + 0.5
                        && position.Y + removeButton.Bounds.Height
                            <= manageRow.Bounds.Height + 0.5
                        && manageRow.Bounds.Width
                            <= compactTagsView.Bounds.Width + 0.5,
                        $"Tag manage actions overflowed at {navigationWidth:N0} DIP / 225% text scale.");
                }

                // #635: the SQLite Tag identity does not depend on
                // display-case. All callers must use the same toggle
                // and explicit-removal logic, even with duplicate
                // case variants in an older in-memory filter state.
                var variantTags = new BrowseFilterState(
                    SearchText: "important",
                    FolderPath: "illustrations",
                    RequiredTags:
                        ["Art", "art", "keep"],
                    MinRating: 3,
                    FavoriteOnly: true,
                    SortOrder: AssetSortOrder.FileNameAscending);
                var withoutVariant =
                    variantTags.ToggleTagScope(
                        " ART ");
                Require(
                    withoutVariant.TagNames.SequenceEqual(
                        ["keep"],
                        StringComparer.Ordinal)
                    && withoutVariant.SearchText == "important"
                    && withoutVariant.FolderPath == "illustrations"
                    && withoutVariant.MinRating == 3
                    && withoutVariant.FavoriteOnly
                    && withoutVariant.SortOrder
                        == AssetSortOrder.FileNameAscending,
                    "Case-insensitive Tag toggle left duplicate conditions or lost unrelated refinements.");
                var addedAgain =
                    withoutVariant.ToggleTagScope(
                        "art");
                Require(
                    addedAgain.TagNames.SequenceEqual(
                        ["art", "keep"],
                        StringComparer.Ordinal)
                    && addedAgain.WithoutTagScope(
                        "ART").TagNames.SequenceEqual(
                        ["keep"],
                        StringComparer.Ordinal),
                    "Tag toggle/reconcile did not restore exactly one matching case-insensitive scope.");

                BrowseFilterState? renamedScopeState = null;
                var scopeControls =
                    new BrowseWorkspaceControls(
                        new BrowseFilterState(
                            RequiredTags:
                                ["short"]),
                        new BrowsePreferences(
                            BrowseViewMode.Grid,
                            1,
                            AssetSortOrder.ModifiedNewest),
                        compactTags,
                        new LibraryBrowseFacets(
                            Array.Empty<string>(),
                            Array.Empty<string>()),
                        state =>
                        {
                            renamedScopeState = state;
                            return Task.CompletedTask;
                        },
                        static _ => Task.CompletedTask);
                await scopeControls.ReplaceTagScopeAsync(
                    "SHORT",
                    "renamed-short");
                Require(
                    scopeControls.State.TagNames.SequenceEqual(
                        ["renamed-short"],
                        StringComparer.Ordinal)
                    && renamedScopeState is not null
                    && renamedScopeState.TagNames.SequenceEqual(
                        ["renamed-short"],
                        StringComparer.Ordinal),
                    "Active Browse tag scope was not replaced case-insensitively after rename.");

                // A clear-all chip can publish the control state synchronously
                // while its actual query is waiting. Identical callers must
                // await that owned query; distinct superseding states retain
                // their own completion and propagate cancellation independently.
                var firstFilterEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var firstFilterRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var secondFilterEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var secondFilterRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var supersededFilterCancellation = new CancellationTokenSource();
                var filterCalls = 0;
                var ownedFilterControls = new BrowseWorkspaceControls(
                    new BrowseFilterState(RequiredTags: ["short"]),
                    new BrowsePreferences(BrowseViewMode.Grid, 1, AssetSortOrder.ModifiedNewest),
                    compactTags,
                    new LibraryBrowseFacets(Array.Empty<string>(), Array.Empty<string>()),
                    async _ =>
                    {
                        var call = ++filterCalls;
                        if (call == 1)
                        {
                            firstFilterEntered.TrySetResult();
                            await firstFilterRelease.Task;
                        }
                        else if (call == 2)
                        {
                            secondFilterEntered.TrySetResult();
                            await secondFilterRelease.Task;
                            supersededFilterCancellation.Token.ThrowIfCancellationRequested();
                        }
                        else
                        {
                            throw new InvalidOperationException("Equivalent Browse state enqueued duplicate query.");
                        }
                    },
                    static _ => Task.CompletedTask);
                var firstFilter = ownedFilterControls.ClearTagScopesAsync();
                await firstFilterEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var equivalentFirst = ownedFilterControls.ClearTagScopesAsync();
                Task? secondFilter = null, equivalentSecond = null;
                try
                {
                    Require(!equivalentFirst.IsCompleted && filterCalls == 1,
                        "Equivalent Browse state returned before active filter query completed.");
                    secondFilter = ownedFilterControls.ToggleTagScopeAsync("renamed-short");
                    await secondFilterEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    equivalentSecond = ownedFilterControls.RemoveTagScopeAsync("not-present");
                    Require(!equivalentSecond.IsCompleted && filterCalls == 2,
                        "Equivalent newer Browse state failed to join its owned query.");
                    firstFilterRelease.TrySetResult();
                    await Task.WhenAll(firstFilter, equivalentFirst);
                    Require(!equivalentSecond.IsCompleted,
                        "Prior Browse query completion released a newer equivalent waiter.");
                    supersededFilterCancellation.Cancel();
                    secondFilterRelease.TrySetResult();
                    foreach (var pending in new Task[] { secondFilter, equivalentSecond })
                    {
                        try
                        {
                            await pending;
                            throw new InvalidOperationException("Cancelled Browse query did not propagate cancellation.");
                        }
                        catch (OperationCanceledException) when (supersededFilterCancellation.IsCancellationRequested) { }
                    }
                    await ownedFilterControls.RemoveTagScopeAsync("not-present");
                    Require(filterCalls == 2, "Completed equivalent Browse state repeated query.");
                    Console.WriteLine("[browse-equivalent-owner] same state joins pending query, distinct state/cancellation remain isolated");
                }
                finally
                {
                    firstFilterRelease.TrySetResult();
                    secondFilterRelease.TrySetResult();
                    await firstFilter;
                    if (secondFilter is not null)
                    {
                        try { await secondFilter; }
                        catch (OperationCanceledException) when (supersededFilterCancellation.IsCancellationRequested) { }
                    }
                    ownedFilterControls.DisposeTransientWork();
                }

                // The Library→Browse command grammar must reflow at
                // large Windows text rather than clip Search, Filter
                // or Display behind the viewport edge. Mount actual
                // controls and resize without recreating the TextBox,
                // losing its keyboard focus or changing active tags.
                Require(
                    BrowseWorkspaceControls.ShouldStackToolbarForSmoke(
                        620, 260, 200, 90)
                    && !BrowseWorkspaceControls.ShouldStackToolbarForSmoke(
                        900, 260, 200, 90)
                    && !BrowseWorkspaceControls.ShouldStackToolbarForSmoke(
                        double.NaN, 260, 200, 90),
                    "Responsive Browse toolbar did not respect intrinsic measured action widths.");

                var responsiveBrowseWindow = new Window
                {
                    Width = 650,
                    Height = 250,
                    Content = scopeControls
                };
                responsiveBrowseWindow.Show();
                Dispatcher.UIThread.RunJobs();
                Require(
                    scopeControls.PrimaryToolbarStackedForSmoke
                    && scopeControls.PrimaryToolbarOrderForSmoke
                    && scopeControls.PrimaryToolbarIsContainedForSmoke
                    && scopeControls.SearchUsesSharedThemeForSmoke
                    && scopeControls.FilterButtonIsVisibleForSmoke
                    && scopeControls.DisplayButtonIsVisibleForSmoke
                    && scopeControls.FocusSearchForSmoke(),
                    "Browse command row clipped or lost accessible actions at narrow 225% text.");

                var searchBeforeResize =
                    responsiveBrowseWindow.GetVisualDescendants()
                        .OfType<TextBox>()
                        .First(textBox =>
                            AutomationProperties.GetName(textBox)
                                == "画像を検索");
                searchBeforeResize.Text = "resizing search draft";
                Dispatcher.UIThread.RunJobs();
                responsiveBrowseWindow.Width = 1100;
                Dispatcher.UIThread.RunJobs();
                var searchAfterResize =
                    responsiveBrowseWindow.GetVisualDescendants()
                        .OfType<TextBox>()
                        .First(textBox =>
                            AutomationProperties.GetName(textBox)
                                == "画像を検索");
                Require(
                    !scopeControls.PrimaryToolbarStackedForSmoke
                    && scopeControls.PrimaryToolbarOrderForSmoke
                    && scopeControls.PrimaryToolbarIsContainedForSmoke
                    && ReferenceEquals(
                        searchBeforeResize, searchAfterResize)
                    && searchAfterResize.Text == "resizing search draft"
                    && scopeControls.IsSearchFocusedForSmoke
                    && scopeControls.State.TagNames.SequenceEqual(
                        ["renamed-short"], StringComparer.Ordinal),
                    "Resize replaced Browse Search, lost keyboard focus, or discarded filter scope.");

                // Enter must bypass an actual pending debounce, not
                // merely revisit a query published before resizing.
                var sortBeforeKeyboardSearch =
                    scopeControls.State.SortOrder;
                searchAfterResize.Text = "instant keyboard query";
                var modifiedSearch = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    KeyModifiers = KeyModifiers.Control
                };
                searchAfterResize.RaiseEvent(modifiedSearch);
                Require(
                    !modifiedSearch.Handled
                    && scopeControls.State.SearchText
                        != "instant keyboard query",
                    "Modified Enter unexpectedly bypassed Browse search debounce.");

                var enterSearch = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter
                };
                searchAfterResize.RaiseEvent(enterSearch);
                Dispatcher.UIThread.RunJobs();
                Require(
                    enterSearch.Handled
                    && searchAfterResize.IsFocused
                    && scopeControls.State.SearchText
                        == "instant keyboard query"
                    && scopeControls.State.TagNames.SequenceEqual(
                        ["renamed-short"], StringComparer.Ordinal)
                    && scopeControls.State.SortOrder
                        == sortBeforeKeyboardSearch
                    && renamedScopeState?.SearchText
                        == "instant keyboard query",
                    "Enter did not immediately apply Browse search while preserving focused input and tag scope.");

                var escapeSearch = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape
                };
                searchAfterResize.RaiseEvent(escapeSearch);
                Dispatcher.UIThread.RunJobs();
                Require(
                    escapeSearch.Handled
                    && searchAfterResize.Text == string.Empty
                    && searchAfterResize.IsFocused
                    && scopeControls.State.SearchText == string.Empty
                    && scopeControls.State.TagNames.SequenceEqual(
                        ["renamed-short"], StringComparer.Ordinal)
                    && scopeControls.State.SortOrder
                        == sortBeforeKeyboardSearch
                    && renamedScopeState?.SearchText == string.Empty,
                    "Escape did not clear only Browse search while preserving focus and other filters.");

                var blankEscape = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape
                };
                searchAfterResize.RaiseEvent(blankEscape);
                Dispatcher.UIThread.RunJobs();
                Require(
                    !blankEscape.Handled
                    && searchAfterResize.IsFocused,
                    "Escape on an empty search should remain available to surrounding navigation.");

                // #635: when a selected Tag is deleted in navigation,
                // reconcile the live Browse toolbar, not only the
                // MainWindow query snapshot. Preserve unrelated scopes
                // and never resurrect the deleted Tag on the next action.
                await scopeControls.SetFolderScopeAsync(
                    "portfolio");
                await scopeControls.ToggleTagScopeAsync(
                    "retained-tag");
                // A selection from a differently cased navigation
                // entry must DESELECT the tag, not add a duplicate.
                await scopeControls.ToggleTagScopeAsync(
                    "RETAINED-TAG");
                Require(
                    scopeControls.State.TagNames.SequenceEqual(
                        ["renamed-short"],
                        StringComparer.Ordinal)
                    && renamedScopeState is not null
                    && renamedScopeState.TagNames.SequenceEqual(
                        ["renamed-short"],
                        StringComparer.Ordinal),
                    "Mounted Browse toggled a case-variant Tag into a second filter instead of removing it.");
                await scopeControls.ToggleTagScopeAsync(
                    "retained-tag");
                await scopeControls.RemoveTagScopeAsync(
                    "RENAMED-SHORT");
                Dispatcher.UIThread.RunJobs();
                var remainingTagChips =
                    scopeControls.GetVisualDescendants()
                        .OfType<Button>()
                        .Where(button =>
                            button.Classes.Contains(
                                "lumine-chip"))
                        .Select(button =>
                            AutomationProperties.GetName(button))
                        .ToArray();
                Require(
                    scopeControls.State.TagNames.SequenceEqual(
                        ["retained-tag"],
                        StringComparer.Ordinal)
                    && renamedScopeState is not null
                    && renamedScopeState.TagNames.SequenceEqual(
                        ["retained-tag"],
                        StringComparer.Ordinal)
                    && scopeControls.State.FolderPath == "portfolio"
                    && scopeControls.State.SearchText == string.Empty
                    && scopeControls.State.SortOrder
                        == sortBeforeKeyboardSearch
                    && remainingTagChips.Any(name =>
                        name is not null
                        && name.Contains(
                            "retained-tag",
                            StringComparison.Ordinal))
                    && !remainingTagChips.Any(name =>
                        name is not null
                        && name.Contains(
                            "renamed-short",
                            StringComparison.OrdinalIgnoreCase)),
                    "Deleted Tag still appears in Browse chips/query, or unrelated scope was lost.");

                var unchangedAfterRemoval =
                    scopeControls.State;
                await scopeControls.RemoveTagScopeAsync(
                    "not-selected");
                Require(
                    ReferenceEquals(
                        scopeControls.State,
                        unchangedAfterRemoval),
                    "Removing an unselected Tag unexpectedly reapplied the Browse query.");

                scopeControls.DisposeTransientWork();
                responsiveBrowseWindow.Close();
                Dispatcher.UIThread.RunJobs();

                compactTagsWindow.Close();
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                LumineVisualMetrics.ConfigureTextScaleFactor(
                    previousNavigationTextScale);
                App.RefreshScaledProductResources(
                    navigationScaleApp);
            }

            var original = await provider.LoadOriginalAsync(
                asset,
                8L * 1024 * 1024);

            try
            {
                Require(
                    original.Metadata.Width == 320
                    && original.Metadata.Height == 200
                    && original.Bitmap.PixelSize.Width == 320
                    && original.Bitmap.PixelSize.Height == 200,
                    "Production Detail adapter returned incorrect full-resolution dimensions.");

                var writable = original.Bitmap as WriteableBitmap
                    ?? throw new InvalidOperationException(
                        "Production Detail adapter did not return a WriteableBitmap.");

                using var framebuffer = writable.Lock();
                Require(
                    framebuffer.RowBytes >= 320 * 4,
                    "Production Detail framebuffer stride is smaller than one RGBA row.");

                var pixel = new byte[4];
                Marshal.Copy(
                    framebuffer.Address,
                    pixel,
                    0,
                    pixel.Length);

                Require(
                    pixel[0] == 20
                    && pixel[1] == 80
                    && pixel[2] == 160
                    && pixel[3] is >= 127 and <= 129,
                    $"Production Detail framebuffer copy corrupted RGBA bytes: {string.Join(",", pixel)}.");
            }
            finally
            {
                var disposal = original.BeginDispose();
                Dispatcher.UIThread.RunJobs();
                await disposal;
            }

            var bmpOriginal =
                await provider.LoadOriginalAsync(
                    bmpAsset,
                    1024 * 1024);

            try
            {
                Require(
                    bmpOriginal.Metadata.Width == 7
                    && bmpOriginal.Metadata.Height == 5
                    && string.Equals(
                        bmpOriginal.Metadata.Format,
                        "bmp",
                        StringComparison.Ordinal),
                    "Production Detail adapter returned incorrect BMP metadata.");

                var bmpWritable =
                    bmpOriginal.Bitmap
                        as WriteableBitmap
                    ?? throw new InvalidOperationException(
                        "Production Detail BMP did not return a WriteableBitmap.");

                using var bmpFramebuffer =
                    bmpWritable.Lock();
                var bmpPixel = new byte[4];
                Marshal.Copy(
                    bmpFramebuffer.Address,
                    bmpPixel,
                    0,
                    bmpPixel.Length);

                Require(
                    bmpPixel[0] == 12
                    && bmpPixel[1] == 34
                    && bmpPixel[2] == 56
                    && bmpPixel[3] == 255,
                    $"Production Detail BMP framebuffer copy corrupted RGBA bytes: {string.Join(",", bmpPixel)}.");
            }
            finally
            {
                var bmpDisposal =
                    bmpOriginal.BeginDispose();
                Dispatcher.UIThread.RunJobs();
                await bmpDisposal;
            }

            try
            {
                _ = await provider.LoadOriginalAsync(
                    asset,
                    1024);
                throw new InvalidOperationException(
                    "Production Detail adapter ignored its decoded-byte budget.");
            }
            catch (FullResolutionBudgetExceededException)
            {
            }

            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();

                try
                {
                    using var unexpected =
                        ImageViewerDetailProvider.CreateOriginalBitmap(
                            new FullResolutionInfo(
                                6000,
                                4000,
                                true,
                                6000L * 4000 * 4),
                            cancelled.Token);
                    throw new InvalidOperationException(
                        "Production Detail bitmap allocation ignored cancellation.");
                }
                catch (OperationCanceledException)
                {
                }
            }

            return 0;
        },
        CancellationToken.None);

    var currentBeforeReplacement = await restartedLibraryService.GetAssetAsync(
        library.Id,
        "adapter-source.png")
        ?? throw new InvalidOperationException(
            "App smoke asset disappeared after original-load identity repair.");

    asset = new ViewerAsset(
        currentBeforeReplacement.Id,
        currentBeforeReplacement.SourceRevision,
        currentBeforeReplacement.RelativePath,
        currentBeforeReplacement.FileName,
        currentBeforeReplacement.FileSize,
        currentBeforeReplacement.ModifiedAtUtc.UtcDateTime.Ticks,
        currentBeforeReplacement.Width,
        currentBeforeReplacement.Height,
        currentBeforeReplacement.Format,
        currentBeforeReplacement.SourceIdentity,
        currentBeforeReplacement.RawWidth,
        currentBeforeReplacement.RawHeight,
        currentBeforeReplacement.HasAlpha);

    var staleRevision = asset.SourceRevision;
    var staleIdentity = asset.SourceIdentity
        ?? throw new InvalidOperationException(
            "App smoke asset lost source identity before repair test.");
    var staleLength = new FileInfo(sourcePath).Length;
    var staleTimestamp = File.GetLastWriteTimeUtc(sourcePath);
    await File.WriteAllBytesAsync(
        sourcePath,
        await File.ReadAllBytesAsync(replacementPath));
    File.SetLastWriteTimeUtc(sourcePath, staleTimestamp);

    var sameStatReplacement = new FileInfo(sourcePath);
    Require(
        sameStatReplacement.Length == staleLength
        && sameStatReplacement.LastWriteTimeUtc.Ticks
            == staleTimestamp.Ticks,
        "App same-stat replacement fixture did not preserve size/mtime.");

    await headless.Dispatch(
        async () =>
        {
            var repaired = await provider.LoadOriginalAsync(
                asset,
                8L * 1024 * 1024);

            try
            {
                var writable = repaired.Bitmap as WriteableBitmap
                    ?? throw new InvalidOperationException(
                        "Repaired original did not return a WriteableBitmap.");
                using var framebuffer = writable.Lock();
                var pixel = new byte[4];
                Marshal.Copy(
                    framebuffer.Address,
                    pixel,
                    0,
                    pixel.Length);

                Require(
                    pixel[0] == 180
                    && pixel[1] == 40
                    && pixel[2] == 70
                    && pixel[3] is >= 127 and <= 129,
                    $"Identity repair decoded stale pixels: {string.Join(",", pixel)}.");
            }
            finally
            {
                var disposal = repaired.BeginDispose();
                Dispatcher.UIThread.RunJobs();
                await disposal;
            }

            return 0;
        },
        CancellationToken.None);

    var repairedAsset = await restartedLibraryService.GetAssetAsync(
        library.Id,
        "adapter-source.png")
        ?? throw new InvalidOperationException(
            "Identity-repaired asset disappeared.");
    Require(
        repairedAsset.SourceRevision == staleRevision + 1,
        "Identity mismatch did not self-heal by advancing source_revision.");
    Require(
        FileSourceIdentityProbe.IsValid(repairedAsset.SourceIdentity)
        && !string.Equals(
            repairedAsset.SourceIdentity,
            staleIdentity,
            StringComparison.Ordinal),
        "Identity repair did not persist the replacement source identity.");

    // A directly constructed empty shell has no browse grid. Its layout
    // command must remain safe even when a caller requests Inspector docking.
    var emptyShellRoot = Path.Combine(root, "empty-shell-library");
    Directory.CreateDirectory(emptyShellRoot);
    var emptyShellRuntime = await CoreViewerRuntime.OpenAsync(
        emptyShellRoot,
        AppDataPaths.FromRoot(Path.Combine(root, "empty-shell-data")),
        Lumine.App.Program.ResourcePolicy);
    try
    {
        Require(emptyShellRuntime.AssetCount == 0,
            "Empty shell fixture unexpectedly contains assets.");
        await headless.Dispatch(
            async () =>
            {
                var emptyShell = new CoreViewerShell(emptyShellRuntime);
                try
                {
                    emptyShell.SetInspectorPinnedForSmoke(true);
                    emptyShell.SetInspectorPinnedForSmoke(false);
                    Require(emptyShell.Content is not null,
                        "Empty shell layout request removed the empty state.");
                    Console.WriteLine("[warning-audit-empty-shell] PASS");
                }
                finally
                {
                    await emptyShell.DetachAsync();
                }
                return 0;
            },
            CancellationToken.None);
    }
    finally
    {
        await emptyShellRuntime.DisposeAsync();
    }

    var shellLibraryRoot =
        Path.Combine(root, "shell-library");
    var shellDataRoot =
        Path.Combine(root, "shell-data");
    Directory.CreateDirectory(shellLibraryRoot);

    var shellImagePath =
        Path.Combine(shellLibraryRoot, "viewer-shell.bmp");
    WriteBmp24(
        shellImagePath,
        width: 1200,
        height: 900);
    // Keep BMP coverage for the shell, but use a native PNG for the
    // selected asset's EXIF success path. The libvips EXIF probe does
    // not share the Viewer BMP fallback, and magickload is optional.
    var shellExifImagePath =
        Path.Combine(shellLibraryRoot, "viewer-shell-second.png");
    using (var blank = NetVips.Image.Black(640, 480, bands: 3))
    using (var values = blank.NewFromImage([12, 34, 56]))
    using (var rgb = values.Copy(interpretation: Enums.Interpretation.Srgb))
    {
        rgb.Pngsave(shellExifImagePath);
    }
    var shellFixtureTime = DateTime.UtcNow.AddMinutes(-1);
    File.SetLastWriteTimeUtc(shellImagePath, shellFixtureTime.AddSeconds(-10));
    File.SetLastWriteTimeUtc(shellExifImagePath, shellFixtureTime);

    var shellOpenProgress =
        new List<CoreViewerOpenProgress>();
    var shellRuntime =
        await CoreViewerRuntime.OpenAsync(
            shellLibraryRoot,
            AppDataPaths.FromRoot(shellDataRoot),
            Lumine.App.Program.ResourcePolicy,
            progress:
                new InlineProgress<CoreViewerOpenProgress>(
                    shellOpenProgress.Add));

    Require(
        shellRuntime.AssetCount == 2
        && shellOpenProgress.Any(
            static update =>
                update.Stage
                    == CoreViewerOpenStage.SynchronizingLibrary
                && update.ScanProgress
                    is { Discovered: >= 2, Persisted: >= 2 })
        && shellOpenProgress.Any(
            static update =>
                update.Stage
                    == CoreViewerOpenStage.Ready),
        $"Production Core Viewer runtime/progress bridge did not index and report the expected 2 assets; actual={shellRuntime.AssetCount}.");

    await headless.Dispatch(
        async () =>
        {
            var metadataRefreshCount = 0;
            var shell =
                new CoreViewerShell(
                    shellRuntime,
                    afterBulkMutation:
                        () =>
                        {
                            metadataRefreshCount++;
                            return Task.CompletedTask;
                        });
            var window =
                new Avalonia.Controls.Window
                {
                    Width = 1100,
                    Height = 720,
                    Content = shell
                };

            window.Show();
            Dispatcher.UIThread.RunJobs();

            Require(
                shell.Classes.Contains("lumine-canvas-shell")
                && shell.GetVisualDescendants()
                    .OfType<Grid>()
                    .Any(grid => grid.Classes.Contains("lumine-canvas-grid"))
                && shell.GetVisualDescendants()
                    .OfType<Border>()
                    .Any(border =>
                        border.Classes.Contains("lumine-inspector-surface")
                        // A real right-edge drawer has only a left divider,
                        // not the former four-sided inset card border.
                        && border.BorderThickness == new Thickness(1, 0, 0, 0)
                        && border.Margin == new Thickness(0)
                        && border.CornerRadius == new CornerRadius(0))
                && shell.GetVisualDescendants()
                    .OfType<Border>()
                    .Any(border =>
                        border.Classes.Contains("lumine-bulk-selection-surface")
                        && border.BorderThickness == new Thickness(1))
                && shell.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(text =>
                        text.Classes.Contains("lumine-selection-count")
                        && text.FontWeight == FontWeight.SemiBold)
                && shell.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Count(text => text.Classes.Contains("lumine-muted-caption")) >= 2,
                "Core Viewer shell did not apply the shared canvas, Inspector, and multi-selection theme contracts.");

            Require(
                shell.GridViewer.AssetCount == 2,
                "Real App shell did not expose the runtime asset count.");

            Require(
                !shell.IsContextDetailVisible
                && !shell.IsFocusedViewVisible,
                "Context/focused surfaces should not consume the initial browse workspace.");
            Require(
                !shell.ContextDetail.PathCopyEnabledForSmoke
                && string.IsNullOrEmpty(
                    shell.ContextDetail.PathCopyValueForSmoke),
                "Inspector exposed a stale source-path copy action before an asset was loaded.");

            Require(
                shell.ContextDetail.PublicationCardCountForSmoke == 1
                && string.Equals(
                    shell.ContextDetail.PublicationCountTextForSmoke,
                    "0件",
                    StringComparison.Ordinal)
                && string.Join(
                        "\n",
                        shell.ContextDetail.PublicationCardTextForSmoke)
                    .Contains(
                        "公開履歴はありません",
                        StringComparison.Ordinal),
                "Inspector Publication empty state was not explicit and compact.");

            shell.GridViewer.SelectAsset(0);
            Dispatcher.UIThread.RunJobs();
            Require(
                !shell.IsBulkSelectionBarVisible,
                "Single selection unexpectedly displaced the browse grid with bulk chrome.");

            var firstContextAsset =
                await shellRuntime.ViewerSession.GetAssetAsync(0);
            Require(
                firstContextAsset.RelativePath == "viewer-shell-second.png",
                "EXIF race fixture must be the explicitly newest native PNG.");
            await shellRuntime.LibraryService.SetUserMetadataAsync(
                shellRuntime.Library.Id,
                firstContextAsset.Id,
                new AssetUserMetadataUpdate(
                    Rating: 5,
                    Favorite: true,
                    Notes: "context-detail-note",
                    StatusLabel: "candidate",
                    ColorLabel: "purple",
                    Tags: ["context-tag"]));

            await shell.ShowContextDetailAsync();
            Dispatcher.UIThread.RunJobs();

            Require(
                shell.IsContextDetailVisible
                && shell.ContextDetail.AssetId
                    == firstContextAsset.Id
                && shell.ContextDetail.HasPreview
                && !shell.ContextDetail.PreviewStatusVisibleForSmoke,
                "Contextual detail panel did not render the selected image preview.");
            // Control completion order without sleeping or weakening the
            // existing compact geometry/preview acceptance. Use actual assets
            // and the real thumbnail/metadata pipeline after lookup.
            var inspectorLookupStarted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseInspectorLookup = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var firstLookupCalls = 0;
            shell.HideContextDetail();
            shell.InspectorAssetLookupForSmoke = async (session, index, token) =>
            {
                var asset = await session.GetAssetAsync(index, token);
                if (index == 0)
                {
                    firstLookupCalls++;
                    inspectorLookupStarted.TrySetResult(true);
                    // Deliberately ignore cancellation until the held lookup
                    // returns, to exercise the shell's stale-result guard.
                    await releaseInspectorLookup.Task;
                }
                return asset;
            };
            Task? oldInspectorOpen = null;
            Task? duplicateInspectorOpen = null;
            try
            {
                oldInspectorOpen = shell.ShowContextDetailAsync();
                await inspectorLookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                duplicateInspectorOpen = shell.ShowContextDetailAsync();
                Require(
                    firstLookupCalls == 1 && !duplicateInspectorOpen.IsCompleted,
                    "Duplicate Inspector open did not join the current lookup.");

                shell.GridViewer.SelectAsset(1);
                await shell.ShowContextDetailAsync();
                var newestInspectorAsset =
                    await shellRuntime.ViewerSession.GetAssetAsync(1);
                Require(
                    shell.ContextDetail.AssetId == newestInspectorAsset.Id
                    && shell.ContextDetail.HasPreview
                    && !shell.ContextDetail.PreviewStatusVisibleForSmoke,
                    "New Inspector selection failed while old lookup was held.");

                releaseInspectorLookup.TrySetResult(true);
                await Task.WhenAll(oldInspectorOpen, duplicateInspectorOpen);
                Dispatcher.UIThread.RunJobs();
                Require(
                    firstLookupCalls == 1
                    && shell.ContextDetail.AssetId == newestInspectorAsset.Id
                    && shell.ContextDetail.HasPreview
                    && !shell.ContextDetail.PreviewStatusVisibleForSmoke,
                    "Obsolete Inspector lookup replaced the current selected preview.");
                Console.WriteLine("[inspector-837-ownership] duplicate open joined; held old lookup could not replace current real preview");
            }
            finally
            {
                releaseInspectorLookup.TrySetResult(true);
                shell.InspectorAssetLookupForSmoke = null;
                if (oldInspectorOpen is not null)
                    await oldInspectorOpen;
                if (duplicateInspectorOpen is not null)
                    await duplicateInspectorOpen;
            }
            shell.HideContextDetail();
            shell.GridViewer.SelectAsset(0);
            await shell.ShowContextDetailAsync();
            Dispatcher.UIThread.RunJobs();
            Require(shell.ContextDetail.AssetId == firstContextAsset.Id
                && shell.ContextDetail.HasPreview
                && !shell.ContextDetail.PreviewStatusVisibleForSmoke,
                "Inspector did not restore the first real preview after ownership regression.");

            // The real Inspector source/cache path is exercised, but attach
            // a session-only epoch to the fixture result to deterministically
            // exercise retirement even on runners with strong NTFS proof.
            var previewEpoch = shellRuntime.ViewerSession.ObservationEpoch
                ?? throw new InvalidOperationException("Memory-only Inspector fixture has no observation epoch.");
            var heldPreviewEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var heldPreviewRelease = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var heldPreviewCalls = 0;
            var newPreviewCalls = 0;
            shell.HideContextDetail();
            shell.ContextDetail.InspectorThumbnailLookupForSmoke = async (session, asset, token) =>
            {
                var sourceEpoch = session.ObservationEpoch;
                var thumbnail = await session.GetThumbnailAsync(
                    asset, ViewerThumbnailPriority.Interactive, token);
                if (sourceEpoch == previewEpoch && Interlocked.Increment(ref heldPreviewCalls) == 1)
                {
                    heldPreviewEntered.TrySetResult();
                    // Deliberately hold the old completion even after its
                    // preview attempt is cancelled by the observation event.
                    await heldPreviewRelease.Task;
                }
                else
                {
                    Interlocked.Increment(ref newPreviewCalls);
                }
                return thumbnail with { SessionObservationEpoch = sourceEpoch };
            };
            Task? heldPreviewOpen = null;
            async Task AwaitInspectorEpochAsync(long expected)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!shell.ContextDetail.HasPreview
                    || shell.ContextDetail.PreviewObservationEpochForSmoke != expected)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(10, deadline.Token);
                }
            }
            try
            {
                heldPreviewOpen = shell.ShowContextDetailAsync();
                await heldPreviewEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await shellRuntime.SyncSession.ReconcileNowAsync();
                var freshEpoch = shellRuntime.ViewerSession.ObservationEpoch
                    ?? throw new InvalidOperationException("Inspector observation epoch disappeared.");
                Require(freshEpoch > previewEpoch, "Reconciliation did not advance Inspector epoch.");
                await AwaitInspectorEpochAsync(freshEpoch);
                Require(!heldPreviewOpen.IsCompleted && Volatile.Read(ref newPreviewCalls) > 0,
                    "Current Inspector preview waited on held old-epoch source completion.");
                heldPreviewRelease.TrySetResult();
                await heldPreviewOpen;
                Require(shell.ContextDetail.HasPreview
                    && shell.ContextDetail.PreviewObservationEpochForSmoke == freshEpoch
                    && !shell.ContextDetail.PreviewStatusVisibleForSmoke,
                    "Late retired Inspector source overwrote the fresh preview.");

                var savedNotes = shell.ContextDetail.NotesText;
                var savedRating = shell.ContextDetail.RatingText;
                await shellRuntime.SyncSession.ReconcileNowAsync();
                var refreshedEpoch = shellRuntime.ViewerSession.ObservationEpoch
                    ?? throw new InvalidOperationException("Refreshed Inspector epoch disappeared.");
                await AwaitInspectorEpochAsync(refreshedEpoch);
                Require(refreshedEpoch > freshEpoch
                    && shell.ContextDetail.NotesText == savedNotes
                    && shell.ContextDetail.RatingText == savedRating
                    && !shell.ContextDetail.IsDirty,
                    "Active Inspector observation refresh altered editor state.");
                Console.WriteLine("[inspector-observation] delayed old source could not block/overwrite fresh preview; active gap refreshed only raster");
            }
            finally
            {
                heldPreviewRelease.TrySetResult();
                if (heldPreviewOpen is not null) await heldPreviewOpen;
                shell.ContextDetail.InspectorThumbnailLookupForSmoke = null;
            }
            // Restore ordinary real-provider semantics for existing geometry and
            // editor checks; no fixture epoch injection remains installed.
            shell.HideContextDetail();
            await shell.ShowContextDetailAsync();
            Require(shell.ContextDetail.HasPreview && !shell.ContextDetail.PreviewStatusVisibleForSmoke,
                "Inspector real preview did not recover after observation witness.");

            var expectedContextPath =
                Path.GetFullPath(
                    Path.Combine(
                        shellLibraryRoot,
                        firstContextAsset.RelativePath.Replace(
                            '/',
                            Path.DirectorySeparatorChar)));
            Require(
                shell.ContextDetail.TitleText
                    == firstContextAsset.DisplayName
                && string.Equals(
                    shell.ContextDetail.PathText,
                    expectedContextPath,
                    StringComparison.OrdinalIgnoreCase)
                && shell.ContextDetail.PathCopyEnabledForSmoke
                && string.Equals(
                    shell.ContextDetail.PathCopyValueForSmoke,
                    shell.ContextDetail.PathText,
                    StringComparison.Ordinal)
                && string.Equals(
                    shell.ContextDetail.DisplayedPathTextForSmoke,
                    firstContextAsset.RelativePath.Replace(
                        '/',
                        Path.DirectorySeparatorChar),
                    StringComparison.Ordinal),
                "Contextual detail panel did not preserve full-path copy semantics while presenting a concise library-relative path.");

            var inspectorFieldNames =
                shell.ContextDetail
                    .GetVisualDescendants()
                    .OfType<Control>()
                    .Select(
                        AutomationProperties.GetName)
                    .Where(
                        static name =>
                            !string.IsNullOrWhiteSpace(name))
                    .ToHashSet(
                        StringComparer.Ordinal);
            Require(
                AppSmokeExpected.InspectorFieldLabels.All(
                    inspectorFieldNames.Contains),
                "Inspector visual field labels are not exposed as accessible editor names.");

            Require(
                shell.ContextDetail.RatingText == "★5"
                && shell.ContextDetail.TagsText.Contains(
                    "context-tag",
                    StringComparison.Ordinal)
                && shell.ContextDetail.NotesText
                    == "context-detail-note",
                "Contextual detail panel did not expose user-owned metadata.");

            Grid InspectorEditorRow(string label) =>
                shell.ContextDetail
                    .GetVisualDescendants()
                    .OfType<Grid>()
                    .Single(
                        row =>
                            string.Equals(
                                AutomationProperties.GetAutomationId(
                                    row),
                                $"inspector-editor-row-{label}",
                                StringComparison.Ordinal));

            var ratingRow =
                InspectorEditorRow("評価");
            var directRatingButtons =
                ratingRow
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Where(
                        button =>
                            (AutomationProperties.GetName(button)
                                ?? string.Empty)
                            .StartsWith(
                                "評価 ",
                                StringComparison.Ordinal))
                    .ToArray();
            // A rating must remain readable without color: chosen stars
            // have a filled silhouette, remaining stars an outline, and
            // exactly the current value has an accessible selected name.
            bool RatingStarsMatch(int currentRating) =>
                directRatingButtons
                    .Select(
                        (button, index) =>
                        {
                            var rating = index + 1;
                            var expectedName =
                                rating == currentRating
                                    ? $"評価 {rating}（選択中、再度押すと解除）"
                                    : $"評価 {rating}";
                            if (button.Content
                                is not Avalonia.Controls.Shapes.Path glyph)
                            {
                                return false;
                            }

                            return ReferenceEquals(
                                       glyph.Fill,
                                       rating <= currentRating
                                           ? LumineDesign.Warning
                                           : Brushes.Transparent)
                                   && ReferenceEquals(
                                       glyph.Stroke,
                                       rating <= currentRating
                                           ? LumineDesign.Warning
                                           : LumineDesign.MutedForeground)
                                   && Math.Abs(
                                       glyph.StrokeThickness - 1.8) < 0.01
                                   && AutomationProperties.GetName(button)
                                       == expectedName
                                   && ToolTip.GetTip(button) as string
                                       == expectedName;
                        })
                    .All(static matches => matches);

            Require(
                directRatingButtons.Length == 5
                && ratingRow.Bounds.Height is >= 35 and <= 37
                && directRatingButtons.All(
                    static button =>
                    {
                        if (button.Content is not Avalonia.Controls.Shapes.Path glyph)
                        {
                            return false;
                        }

                        var glyphOrigin =
                            glyph.TranslatePoint(
                                new Point(0, 0),
                                button);
                        if (glyphOrigin is null)
                        {
                            return false;
                        }

                        var buttonCenterX =
                            button.Bounds.Width / 2;
                        var buttonCenterY =
                            button.Bounds.Height / 2;
                        var glyphCenterX =
                            glyphOrigin.Value.X
                            + (glyph.Bounds.Width / 2);
                        var glyphCenterY =
                            glyphOrigin.Value.Y
                            + (glyph.Bounds.Height / 2);

                        return
                            Math.Abs(button.Width - 34) < 0.01
                            && Math.Abs(button.Height - 34) < 0.01
                            && button.Padding.Left < 0.01
                            && button.Padding.Top < 0.01
                            && button.HorizontalContentAlignment
                                == HorizontalAlignment.Center
                            && button.VerticalContentAlignment
                                == VerticalAlignment.Center
                            && glyph.HorizontalAlignment
                                == HorizontalAlignment.Center
                            && glyph.VerticalAlignment
                                == VerticalAlignment.Center
                            && ReferenceEquals(
                                button.Background,
                                Brushes.Transparent)
                            && ReferenceEquals(
                                button.BorderBrush,
                                Brushes.Transparent)
                            && Math.Abs(
                                glyphCenterX
                                - buttonCenterX) <= 1.5
                            && Math.Abs(
                                glyphCenterY
                                - buttonCenterY) <= 1.5;
                    }),
                "Inspector rating row lost fixed geometry or the star glyph was not actually centered after layout.");

            var colorRow =
                InspectorEditorRow("カラー");
            var directColorButtons =
                colorRow
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Where(
                        button =>
                            (AutomationProperties.GetName(button)
                                ?? string.Empty)
                            .StartsWith(
                                "カラー ",
                                StringComparison.Ordinal))
                    .ToArray();
            // The visible outer ring must have an equivalent active name.
            // Keep the eight original swatch geometry/spacing assertions.
            var colorNames = AppSmokeExpected.InspectorColorLabels;
            bool ColorSwatchesMatch(int selectedIndex) =>
                directColorButtons.Length == colorNames.Length
                && directColorButtons
                    .Select((button, index) =>
                    {
                        var active = index == selectedIndex;
                        var expectedName =
                            active
                                ? $"カラー {colorNames[index]}（選択中）"
                                : $"カラー {colorNames[index]}";
                        var expectedTip =
                            active
                                ? $"{colorNames[index]}（選択中）"
                                : colorNames[index];
                        return AutomationProperties.GetName(button)
                                   == expectedName
                               && ToolTip.GetTip(button) as string
                                   == expectedTip
                               && ReferenceEquals(
                                   button.BorderBrush,
                                   active
                                       ? LumineDesign.Focus
                                       : Brushes.Transparent);
                    })
                    .All(static matches => matches);
            var colorCenters =
                directColorButtons
                    .Select(
                        button =>
                        {
                            var origin =
                                button.TranslatePoint(
                                    new Point(0, 0),
                                    colorRow)
                                ?? new Point(
                                    double.NaN,
                                    double.NaN);
                            return new Point(
                                origin.X
                                    + (button.Bounds.Width / 2),
                                origin.Y
                                    + (button.Bounds.Height / 2));
                        })
                    .OrderBy(
                        static center =>
                            center.X)
                    .ToArray();
            var colorCenterGaps =
                colorCenters
                    .Zip(
                        colorCenters.Skip(1),
                        static (left, right) =>
                            right.X - left.X)
                    .ToArray();

            if (visualOutputDirectory is not null)
            {
                CaptureVisualEvidence(
                    window,
                    "inspector-organize-1100x720");
            }

            Require(
                directColorButtons.Length == 8
                && colorRow.Bounds.Height is >= 35 and <= 37
                && directColorButtons.All(
                    static button =>
                        Math.Abs(button.Width - 28) < 0.01
                        && Math.Abs(button.Height - 28) < 0.01
                        && Math.Abs(
                            button.BorderThickness.Left - 2) < 0.01
                        && button.HorizontalContentAlignment
                            == HorizontalAlignment.Center
                        && button.VerticalContentAlignment
                            == VerticalAlignment.Center
                        && button.HorizontalAlignment
                            == HorizontalAlignment.Center
                        && button.VerticalAlignment
                            == VerticalAlignment.Center
                        && button.Margin.Top < 0.01
                        && button.Margin.Bottom < 0.01
                        && button.Content is Grid swatchHost
                        && swatchHost.Children
                            .OfType<Border>()
                            .All(dot =>
                            {
                                var offset = dot.TranslatePoint(
                                    new Point(0, 0), button);
                                return offset is { } point
                                    && Math.Abs(
                                        point.X + dot.Bounds.Width / 2
                                        - button.Bounds.Width / 2) <= 1
                                    && Math.Abs(
                                        point.Y + dot.Bounds.Height / 2
                                        - button.Bounds.Height / 2) <= 1;
                            }))
                && colorCenters.Max(
                    static center => center.Y)
                    - colorCenters.Min(
                        static center => center.Y) <= 1
                && colorCenterGaps.Length == 7
                && colorCenterGaps.Max()
                    - colorCenterGaps.Min() <= 1.5,
                $"Inspector color row lost fixed chip geometry, a common centerline, or even spacing. count={directColorButtons.Length}, rowHeight={colorRow.Bounds.Height:F2}, centers={string.Join(" | ", colorCenters.Select(static center => $"({center.X:F2},{center.Y:F2})"))}, gaps={string.Join(",", colorCenterGaps.Select(static gap => gap.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)))}");

            foreach (var simpleRowLabel in
                     AppSmokeExpected.InspectorSimpleRowLabels)
            {
                var simpleRow =
                    InspectorEditorRow(simpleRowLabel);
                Require(
                    simpleRow.Bounds.Height is >= 35 and <= 37
                    && simpleRow.ColumnDefinitions.Count == 2,
                    $"Inspector {simpleRowLabel} row drifted from the shared normal-scale form grid.");
            }

            Require(
                shell.ContextDetail.UsesDirectRatingControlsForSmoke
                && shell.ContextDetail.UsesDirectColorControlsForSmoke
                && !shell.ContextDetail.RetryVisibleForSmoke,
                "Inspector did not expose direct rating/color controls in the successful loaded state.");

            var inspectorTagPicker =
                shell.ContextDetail
                    .GetVisualDescendants()
                    .OfType<ManagedTagPicker>()
                    .Single();
            var inspectorTagColorEditor =
                inspectorTagPicker
                    .GetVisualDescendants()
                    .OfType<TagColorEditor>()
                    .Single();
            Require(
                !inspectorTagColorEditor.AdvancedVisibleForSmoke,
                "Frequent Inspector tagging unexpectedly expanded custom color controls.");

            // #503: selected swatch state must be announced, not only
            // painted as a different border around a colored dot.
            // The picker may have received a framework ColorChanged event
            // as its template attached. Put it in a deterministic known
            // default state before testing changes between preset/custom.
            inspectorTagColorEditor.Reset();
            Dispatcher.UIThread.RunJobs();
            // The Inspector's Tag-create surface is collapsed at rest.
            // Its buttons are real Controls but not mounted as visual
            // descendants until the user opens that surface; inspect
            // their attached automation names via the actual preset host.
            var presetNames =
                inspectorTagColorEditor.PresetAutomationNamesForSmoke;
            Require(
                presetNames.Count == TagColor.Presets.Count
                && presetNames.Count(name =>
                    (name ?? string.Empty).Contains(
                        "（選択中）",
                        StringComparison.Ordinal)) == 1
                && presetNames.Contains(
                    $"タグカラー {TagColor.Default}（選択中）"),
                $"Default Tag swatch accessibility mismatch after Reset: "
                + $"color={inspectorTagColorEditor.SelectedColor}, "
                + $"count={presetNames.Count}, "
                + $"names=[{string.Join(" | ", presetNames)}].");

            inspectorTagColorEditor.SelectPresetForSmoke(1);
            presetNames =
                inspectorTagColorEditor.PresetAutomationNamesForSmoke;
            Require(
                presetNames.Count(name =>
                    (name ?? string.Empty).Contains(
                        "（選択中）",
                        StringComparison.Ordinal)) == 1
                && presetNames.Contains(
                    $"タグカラー {TagColor.Presets[1]}（選択中）")
                && presetNames.Contains(
                    $"タグカラー {TagColor.Default}"),
                "Changing the selected Tag color did not update the spoken selected/unselected swatches.");

            inspectorTagColorEditor.SetCustomTextForSmoke(
                "#abcdef80");
            presetNames =
                inspectorTagColorEditor.PresetAutomationNamesForSmoke;
            Require(
                presetNames.All(name =>
                    !(name ?? string.Empty).Contains(
                        "（選択中）",
                        StringComparison.Ordinal)),
                "A custom Tag color incorrectly left a preset swatch announced as selected.");
            inspectorTagColorEditor.Reset();
            presetNames =
                inspectorTagColorEditor.PresetAutomationNamesForSmoke;
            Require(
                presetNames.Contains(
                    $"タグカラー {TagColor.Default}（選択中）"),
                "Resetting Tag color failed to restore accessible preset selection.");

            Require(
                inspectorTagPicker.CandidateCountForSmoke == 0
                && !inspectorTagPicker.CandidateSurfaceVisibleForSmoke
                && inspectorTagPicker.SummaryTextForSmoke == string.Empty,
                "Inspector idle tag editor rendered a redundant candidate list or status card.");

            // With an unassigned real database tag, the idle Inspector
            // must not spend 184 DIP on suggestions. Focusing the search
            // reveals it, moving focus *within* the candidate buttons
            // must keep it clickable, and Esc collapses the list.
            var availableTag = await shellRuntime.LibraryService
                .CreateTagAsync(
                    shellRuntime.Library.Id,
                    "inspector-progressive-candidate",
                    "#6366f1");
            try
            {
                await inspectorTagPicker.RefreshAsync(["context-tag"]);
                Dispatcher.UIThread.RunJobs();
                // Assigned tags are actions, not just decorative chips.
                // Their spoken names must clearly describe removal.
                var removeAssignedTag =
                    inspectorTagPicker.GetVisualDescendants()
                        .OfType<Button>()
                        .Single(button =>
                            AutomationProperties.GetName(button)
                                == "付与済みタグを外す: context-tag");
                Require(
                    removeAssignedTag.IsEffectivelyEnabled
                    && ToolTip.GetTip(removeAssignedTag) as string
                        == "付与済みタグを外す: context-tag",
                    "Inspector assigned Tag has no explicit accessible removal action.");
                Require(
                    inspectorTagPicker.CandidateCountForSmoke == 0
                    && !inspectorTagPicker.CandidateSurfaceVisibleForSmoke
                    && inspectorTagPicker.SummaryTextForSmoke == string.Empty,
                    "Inspector pre-rendered unrequested candidates for an idle image.");
                var tagSearch = inspectorTagPicker
                    .GetVisualDescendants()
                    .OfType<TextBox>()
                    .Single(box =>
                        box.PlaceholderText == "タグを検索・追加");
                Require(
                    tagSearch.Focus(),
                    "Inspector tag search did not accept keyboard focus.");
                Dispatcher.UIThread.RunJobs();
                Require(
                    inspectorTagPicker.CandidateCountForSmoke == 1
                    && inspectorTagPicker.CandidateSurfaceVisibleForSmoke,
                    "Focusing Inspector tag search failed to reveal the available tag.");
                var candidateButton = inspectorTagPicker
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .First(button =>
                        button.Content is Grid candidate
                        && candidate.GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Any(text => text.Text
                                == "inspector-progressive-candidate"));
                Require(
                    AutomationProperties.GetName(candidateButton)
                        == "画像にタグを追加: inspector-progressive-candidate"
                    && ToolTip.GetTip(candidateButton) as string
                        == "画像にタグを追加: inspector-progressive-candidate"
                    && candidateButton.Focus(),
                    "Inspector Tag candidate lacked a spoken addition action or keyboard focus.");
                Dispatcher.UIThread.RunJobs();
                Require(
                    inspectorTagPicker.CandidateSurfaceVisibleForSmoke
                    && candidateButton.IsEffectivelyVisible,
                    "Focus transfer from tag search to a suggestion hid the candidate.");

                // Leaving the picker (unlike tabbing into a candidate)
                // returns the Inspector to its compact image-first state.
                Require(
                    directRatingButtons[0].Focus(),
                    "Inspector rating could not receive focus after tag suggestions.");
                Dispatcher.UIThread.RunJobs();
                Require(
                    !inspectorTagPicker.CandidateSurfaceVisibleForSmoke
                    && inspectorTagPicker.CandidateCountForSmoke == 0,
                    "Leaving Inspector tag editing kept a large candidate list open.");
                Require(tagSearch.Focus(), "Tag search could not reopen suggestions.");
                Dispatcher.UIThread.RunJobs();
                Require(
                    inspectorTagPicker.CandidateSurfaceVisibleForSmoke,
                    "Returning to tag search did not reopen candidates.");
                var dismissCandidates = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape
                };
                tagSearch.RaiseEvent(dismissCandidates);
                Dispatcher.UIThread.RunJobs();
                Require(
                    dismissCandidates.Handled
                    && !inspectorTagPicker.CandidateSurfaceVisibleForSmoke
                    && inspectorTagPicker.CandidateCountForSmoke == 0
                    && inspectorTagPicker.SummaryTextForSmoke == string.Empty,
                    "Escape did not dismiss Inspector tag suggestions without closing Inspector.");

                // #841 explicit dictionary candidate in the mounted managed
                // picker must populate text only, not create/assign a tag.
                var managedDictionary841 = shellRuntime.CreateTagDictionary();
                var dictionaryState841 = await managedDictionary841.GetStateAsync();
                Require(dictionaryState841.Active is null && dictionaryState841.Pending is null,
                    "managed picker isolated dictionary fixture");
                string dictionaryFile841 = Path.Combine(shellDataRoot, "managed-tags-841.csv");
                File.WriteAllText(dictionaryFile841, "white_shirt,0,10,shirt,白いシャツ\n");
                var preview841 = await managedDictionary841.PrepareNewCsvAsync(dictionaryFile841,
                    new TagDictionarySource("test fixture","managed picker","test only"),dictionaryState841);
                await managedDictionary841.ActivateAsync(preview841);
                var catalogBefore841 = (await shellRuntime.LibraryService.ListTagsAsync(
                    shellRuntime.Library.Id,limit:LibraryRepository.MaxTagListLimit)).Select(x=>x.Id).Order().ToArray();
                var assignedBefore841 = inspectorTagPicker.SelectedTags.ToArray();
                inspectorTagPicker.SetSearchForSmoke("白いシャツ");
                Dispatcher.UIThread.RunJobs();
                Button DictionaryButton841(string label) => inspectorTagPicker.GetVisualDescendants().OfType<Button>()
                    .Single(x=>x.Content as string==label);
                void DictionaryClick841(string label) => DictionaryButton841(label).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                DictionaryClick841("辞書でタグを調べる…");
                Dispatcher.UIThread.RunJobs();
                DictionaryClick841("辞書を検索");
                var managedCandidates841 = inspectorTagPicker.GetVisualDescendants().OfType<ListBox>().Single(x=>
                    AutomationProperties.GetName(x)=="辞書の正式タグ候補");
                var lookupClock841 = System.Diagnostics.Stopwatch.StartNew();
                while(managedCandidates841.Items.Count!=1 && lookupClock841.Elapsed<TimeSpan.FromSeconds(10))
                    await Task.Delay(20);
                Require(managedCandidates841.Items.Count==1,"managed dictionary Japanese result");
                managedCandidates841.SelectedIndex=0;
                DictionaryClick841("選択した正式タグを入力欄に使用");
                Dispatcher.UIThread.RunJobs();
                Require(tagSearch.Text=="white_shirt" && inspectorTagPicker.SelectedTags.SequenceEqual(assignedBefore841)
                    && inspectorTagPicker.CreateSurfaceVisibleForSmoke,
                    "managed dictionary fills explicit draft without assignment");
                var catalogAfter841 = (await shellRuntime.LibraryService.ListTagsAsync(
                    shellRuntime.Library.Id,limit:LibraryRepository.MaxTagListLimit)).Select(x=>x.Id).Order().ToArray();
                Require(catalogAfter841.SequenceEqual(catalogBefore841),"dictionary candidate created no tag");
                DictionaryClick841("辞書でタグを調べる…");
                Dispatcher.UIThread.RunJobs();
                await inspectorTagPicker.RefreshAsync(["context-tag"]);
                Dispatcher.UIThread.RunJobs();
                Require(!inspectorTagPicker.GetVisualDescendants().OfType<TagDictionaryLookupPanel>().Any()
                    && tagSearch.Text==string.Empty,"managed picker refresh retires dictionary lookup");
                Console.WriteLine("[tag-841-managed-picker] PASS explicit Japanese lookup, draft only, catalog unchanged and refresh retirement");

                // When the Inspector refreshes for another selected image,
                // its old search query must not reopen an unrelated list.
                inspectorTagPicker.SetSearchForSmoke("progressive");
                Dispatcher.UIThread.RunJobs();
                Require(
                    inspectorTagPicker.CandidateSurfaceVisibleForSmoke,
                    "Typing a non-empty Inspector tag query lost suggestions.");
                await inspectorTagPicker.RefreshAsync(["context-tag"]);
                Dispatcher.UIThread.RunJobs();
                Require(
                    tagSearch.Text == string.Empty
                    && !inspectorTagPicker.CandidateSurfaceVisibleForSmoke
                    && inspectorTagPicker.CandidateCountForSmoke == 0,
                    "Refreshing an Inspector asset retained the previous tag query.");
            }
            finally
            {
                await shellRuntime.LibraryService.DeleteTagAsync(
                    shellRuntime.Library.Id,
                    availableTag.Id);
                await inspectorTagPicker.RefreshAsync(["context-tag"]);
                Dispatcher.UIThread.RunJobs();
            }


            if (visualOutputDirectory is not null)
            {
                CaptureVisualEvidence(
                    window,
                    "tags-assignment-1100x720");
            }

            inspectorTagPicker.SetSearchForSmoke(
                "__inspector_custom_tag__");
            Dispatcher.UIThread.RunJobs();

            Require(
                inspectorTagPicker.CreateSurfaceVisibleForSmoke
                && !inspectorTagColorEditor.AdvancedVisibleForSmoke
                && inspectorTagColorEditor
                    .GetVisualDescendants()
                    .OfType<ColorPicker>()
                    .Count() == 1,
                "Inspector tag creation did not expose the shared visual ColorPicker.");
            inspectorTagColorEditor.SetCustomTextForSmoke(
                "invalid");
            Dispatcher.UIThread.RunJobs();
            Require(
                inspectorTagPicker.CreateSurfaceVisibleForSmoke
                && !inspectorTagPicker.CreateButtonEnabledForSmoke
                && !inspectorTagColorEditor.IsColorValid,
                "Inspector tag creation did not block an invalid free color.");

            inspectorTagColorEditor.SetCustomTextForSmoke(
                "  #ABCDEF80  ");
            Dispatcher.UIThread.RunJobs();
            Require(
                inspectorTagPicker.CreateButtonEnabledForSmoke
                && inspectorTagColorEditor.IsColorValid
                && string.Equals(
                    inspectorTagColorEditor.SelectedColor,
                    "#abcdef80",
                    StringComparison.Ordinal)
                && string.Equals(
                    inspectorTagColorEditor.CustomTextForSmoke,
                    "#abcdef80",
                    StringComparison.Ordinal),
                "Inspector tag picker did not use the shared free-color editor or normalize custom input.");
            inspectorTagPicker.SetSearchForSmoke(
                string.Empty);
            Dispatcher.UIThread.RunJobs();

            shell.ContextDetail.InvokeRatingForSmoke(4);
            shell.ContextDetail.InvokeColorForSmoke(4);
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.ContextDetail.RatingText == "★4"
                && shell.ContextDetail.ColorLabelForSmoke == "green"
                && shell.ContextDetail.IsDirty
                && RatingStarsMatch(4)
                && ColorSwatchesMatch(4),
                "One-click Inspector rating/color controls did not update visible editor state.");

            shell.ContextDetail.InvokeRatingForSmoke(4);
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.ContextDetail.RatingText == "未設定"
                && RatingStarsMatch(0),
                "Clearing the active Inspector rating retained filled stars or an accessible selected state.");

            shell.ContextDetail.InvokeColorForSmoke(0);
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.ContextDetail.ColorLabelForSmoke == string.Empty
                && ColorSwatchesMatch(0),
                "Clearing Inspector color did not expose 未設定 as the active swatch.");

            var runtimeBeforeInspectorRetry =
                shellRuntime;
            shell.ContextDetail.PresentLoadFailureForSmoke();
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.ContextDetail.RetryVisibleForSmoke,
                "Inspector load failure did not expose a direct retry action.");

            await shell.ContextDetail.InvokeRetryForSmokeAsync();
            Dispatcher.UIThread.RunJobs();
            Require(
                ReferenceEquals(
                    shellRuntime,
                    runtimeBeforeInspectorRetry)
                && !shell.ContextDetail.RetryVisibleForSmoke
                && shell.ContextDetail.RatingText == "★5"
                && RatingStarsMatch(5)
                && shell.ContextDetail.ColorLabelForSmoke == "purple"
                && ColorSwatchesMatch(6)
                && !shell.ContextDetail.IsDirty,
                "Inspector retry did not reload metadata in place without recreating Viewer runtime.");

            Require(
                shell.ContextDetail.HasPreview
                && shell.ContextDetail.TabHeaders.SequenceEqual(
                    AppSmokeExpected.InspectorTabLabels)
                && shell.ContextDetail.TabStripUsesLumineStatesForSmoke
                && shell.ContextDetail.TabPagesHaveIndependentScrollStateForSmoke,
                "Inspector did not expose the selected image preview, four-destination Lumine tab strip, and independent scroll ownership.");

            // The full-image action is a labelled, visible primary
            // task rather than another anonymous icon-only utility.
            // Its instance/accessible name must remain stable for
            // Focused Viewer close->Inspector focus restoration.
            var inspectorOpenImageButton =
                shell.ContextDetail.GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button =>
                        AutomationProperties.GetName(button)
                            == "画像を表示");
            Require(
                inspectorOpenImageButton.IsEffectivelyVisible
                && inspectorOpenImageButton.Classes.Contains(
                    "lumine-inspector-open-image")
                && !inspectorOpenImageButton.Classes.Contains(
                    "lumine-icon")
                && inspectorOpenImageButton.Content is StackPanel
                && inspectorOpenImageButton.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(label => label.Text == "拡大")
                && ContextualAssetDetailPanel
                    .ResolvePreviewHeightForSmoke(
                        compact: false, availableHeight: 1080) == 192
                && ContextualAssetDetailPanel
                    .ResolvePreviewHeightForSmoke(
                        compact: false, availableHeight: 720) == 148
                && ContextualAssetDetailPanel
                    .ResolvePreviewHeightForSmoke(
                        compact: true, availableHeight: 600) == 80
                && ContextualAssetDetailPanel
                    .ResolvePreviewHeightForSmoke(
                        compact: true, availableHeight: 900) == 120,
                "Inspector regressed to anonymous full-image control or failed to prioritize wide desktop previews while keeping compact layout.");

            // A newly opened image without Creative associations
            // should display one useful empty state, not three large
            // Work/Group/Lineage cards each repeating "なし".
            var initialCreativeState =
                shell.ContextDetail.CreativeVisibilityForSmoke;
            Require(
                initialCreativeState.EmptyVisible
                && !initialCreativeState.WorkVisible
                && !initialCreativeState.GroupVisible
                && !initialCreativeState.LineageVisible
                && shell.ContextDetail.CreativeEmptyTextForSmoke
                    .Contains("関連付け", StringComparison.Ordinal),
                "Empty Inspector Creative tab still renders duplicate missing-data cards or loses its actionable guidance.");

            // Exercise the actual four Inspector tab buttons, not merely
            // SelectTabForSmoke, so modifiers do not hijack arrow commands.
            var inspectorKeyboardTabs =
                shell.ContextDetail.GetVisualDescendants()
                    .OfType<Button>()
                    .Where(button =>
                        button.Classes.Contains("lumine-segment")
                        && button.Content is string name
                        && shell.ContextDetail.TabHeaders.Contains(name))
                    .OrderBy(button =>
                        Array.IndexOf(
                            shell.ContextDetail.TabHeaders.ToArray(),
                            button.Content as string))
                    .ToArray();
            Require(
                inspectorKeyboardTabs.Length == 4,
                "Inspector keyboard smoke could not locate all four tab commands.");
            shell.ContextDetail.SelectTabForSmoke(1);
            Dispatcher.UIThread.RunJobs();
            Require(
                inspectorKeyboardTabs[1].Focus(),
                "Inspector tab did not accept keyboard focus.");

            // Inspector buttons are not thumbnail keyboard owners.
            // Plain metadata keys must never mutate/delete selected
            // sources while a tab command has focus.
            Require(
                shell.GridViewer.SelectedAssetCount > 0,
                "Inspector key-routing smoke has no selected thumbnail.");
            foreach (var metadataKey in
                     new[] { Key.F, Key.I, Key.D1, Key.Delete })
            {
                var unrelatedKey = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = metadataKey
                };
                inspectorKeyboardTabs[1].RaiseEvent(unrelatedKey);
                Dispatcher.UIThread.RunJobs();
                Require(
                    !unrelatedKey.Handled
                    && inspectorKeyboardTabs[1].IsFocused
                    && shell.ContextDetail.SelectedTabIndex == 1,
                    $"Inspector key {metadataKey} was hijacked as a thumbnail shortcut.");
            }

            foreach (var (arrowKey, modifiers) in new[]
                     {
                         (Key.Left, KeyModifiers.Alt),
                         (Key.Right, KeyModifiers.Control),
                         (Key.Right, KeyModifiers.Shift),
                         (Key.Left, KeyModifiers.Control | KeyModifiers.Shift)
                     })
            {
                var modifiedTabArrow =
                    new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = arrowKey,
                        KeyModifiers = modifiers
                    };
                inspectorKeyboardTabs[1].RaiseEvent(modifiedTabArrow);
                Dispatcher.UIThread.RunJobs();
                Require(
                    !modifiedTabArrow.Handled
                    && shell.ContextDetail.SelectedTabIndex == 1
                    && inspectorKeyboardTabs[1].IsFocused,
                    $"Inspector hijacked modified tab arrow {modifiers}+{arrowKey}.");
            }
            var handledTabArrow =
                new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Right,
                    Handled = true
                };
            inspectorKeyboardTabs[1].RaiseEvent(handledTabArrow);
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.ContextDetail.SelectedTabIndex == 1,
                "Inspector navigated an already-handled arrow.");
            inspectorKeyboardTabs[1].RaiseEvent(
                new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Right
                });
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.ContextDetail.SelectedTabIndex == 2
                && inspectorKeyboardTabs[2].IsFocused,
                "Inspector plain Right did not select/focus the following tab.");
            inspectorKeyboardTabs[2].RaiseEvent(
                new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Left
                });
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.ContextDetail.SelectedTabIndex == 1
                && inspectorKeyboardTabs[1].IsFocused,
                "Inspector plain Left did not select/focus the preceding tab.");

            // Boundary arrows belong to the Inspector tab strip too:
            // they must not bubble into the surrounding Viewer or
            // unexpectedly navigate keyboard focus out of the tabs.
            var homeTabKey = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Home
            };
            inspectorKeyboardTabs[1].RaiseEvent(homeTabKey);
            Dispatcher.UIThread.RunJobs();
            Require(
                homeTabKey.Handled
                && shell.ContextDetail.SelectedTabIndex == 0
                && inspectorKeyboardTabs[0].IsFocused,
                "Inspector Home failed to select/focus the first tab.");
            var leftAtFirst = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Left
            };
            inspectorKeyboardTabs[0].RaiseEvent(leftAtFirst);
            Dispatcher.UIThread.RunJobs();
            Require(
                leftAtFirst.Handled
                && shell.ContextDetail.SelectedTabIndex == 0
                && inspectorKeyboardTabs[0].IsFocused,
                "Inspector boundary Left escaped from the first tab.");
            var homeAtFirst = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Home
            };
            inspectorKeyboardTabs[0].RaiseEvent(homeAtFirst);
            Dispatcher.UIThread.RunJobs();
            Require(
                homeAtFirst.Handled
                && shell.ContextDetail.SelectedTabIndex == 0
                && inspectorKeyboardTabs[0].IsFocused,
                "Inspector boundary Home escaped from the first tab.");
            var endTabKey = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.End
            };
            inspectorKeyboardTabs[0].RaiseEvent(endTabKey);
            Dispatcher.UIThread.RunJobs();
            Require(
                endTabKey.Handled
                && shell.ContextDetail.SelectedTabIndex == 3
                && inspectorKeyboardTabs[3].IsFocused,
                "Inspector End failed to select/focus the last tab.");
            var rightAtLast = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Right
            };
            inspectorKeyboardTabs[3].RaiseEvent(rightAtLast);
            Dispatcher.UIThread.RunJobs();
            Require(
                rightAtLast.Handled
                && shell.ContextDetail.SelectedTabIndex == 3
                && inspectorKeyboardTabs[3].IsFocused,
                "Inspector boundary Right escaped from the last tab.");
            var endAtLast = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.End
            };
            inspectorKeyboardTabs[3].RaiseEvent(endAtLast);
            Dispatcher.UIThread.RunJobs();
            Require(
                endAtLast.Handled
                && shell.ContextDetail.SelectedTabIndex == 3
                && inspectorKeyboardTabs[3].IsFocused,
                "Inspector boundary End escaped from the last tab.");

            shell.ContextDetail.SelectTabForSmoke(0);
            Dispatcher.UIThread.RunJobs();

            if (visualOutputDirectory is not null)
            {
                shell.ContextDetail.SelectTabForSmoke(1);
                Dispatcher.UIThread.RunJobs();
                CaptureVisualEvidence(
                    window,
                    "inspector-creative-1100x720");

                shell.ContextDetail.SelectTabForSmoke(2);
                Dispatcher.UIThread.RunJobs();
                CaptureVisualEvidence(
                    window,
                    "inspector-publication-1100x720");

                shell.ContextDetail.SelectTabForSmoke(3);
                Dispatcher.UIThread.RunJobs();
                for (var attempt = 0;
                     attempt < 10;
                     attempt++)
                {
                    await Task.Delay(10);
                    Dispatcher.UIThread.RunJobs();
                }
                CaptureVisualEvidence(
                    window,
                    "inspector-information-1100x720");
            }

            shell.ContextDetail.SelectTabForSmoke(3);
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.ContextDetail.SelectedTabIndex == 3
                && shell.ContextDetail.SelectedTabHeader == "情報"
                && string.Equals(
                    shell.ContextDetail.PathText,
                    expectedContextPath,
                    StringComparison.OrdinalIgnoreCase)
                && shell.ContextDetail
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Any(
                        button =>
                            string.Equals(
                                AutomationProperties.GetName(
                                    button),
                                "画像のフルパスをコピー",
                                StringComparison.Ordinal)
                            && button.IsEnabled),
                "Inspector information tab did not expose the keyboard-reachable source-path copy action.");

            // Technical dimensions, transparency and provenance
            // must be scannable label/value facts, not an unstructured
            // five-line paragraph. Check the actual mounted information
            // tab at normal Windows scale; large-text mode stacks facts.
            var technicalRows =
                shell.ContextDetail.GetVisualDescendants()
                    .OfType<Grid>()
                    .Where(row =>
                        (AutomationProperties.GetAutomationId(row)
                            ?? string.Empty).StartsWith(
                                "inspector-technical-fact-",
                                StringComparison.Ordinal))
                    .ToArray();
            var technicalLabels =
                technicalRows.Select(
                    row => row.Children.OfType<TextBlock>()
                        .FirstOrDefault()?.Text)
                    .ToArray();
            Require(
                technicalRows.Length == 5
                && technicalLabels.SequenceEqual(
                    new[]
                    {
                        "表示寸法",
                        "元寸法",
                        "アルファ",
                        "更新日時",
                        "ソース版"
                    })
                && technicalRows.All(
                    row => row.Children.OfType<TextBlock>()
                        .Count() == 2
                        && row.Children.OfType<TextBlock>()
                            .All(label => !string.IsNullOrWhiteSpace(
                                label.Text))
                        && (LumineVisualMetrics.TextScaleFactor >= 1.5
                            ? row.RowDefinitions.Count == 2
                            && row.ColumnDefinitions.Count == 0
                            : row.ColumnDefinitions.Count == 2
                            && row.RowDefinitions.Count == 0))
                && shell.ContextDetail.TechnicalText.Contains(
                    "表示寸法:", StringComparison.Ordinal)
                && shell.ContextDetail.TechnicalText.Contains(
                    "ソース版:", StringComparison.Ordinal),
                "Inspector information still uses dense technical prose, drops facts or clips the label/value grid at scaled text.");

            // Two loads of the same asset must have distinct EXIF owners.
            // Hold both real-asset requests, then fail the obsolete one
            // after its successor has started. No time-based race required.
            var oldExifStarted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var newExifStarted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOldExif = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseNewExif = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var exifLookups = 0;
            string? currentExifProviderFailure = null;
            AssetExifMetadata? currentExifResult = null;
            shell.ContextDetail.InspectorExifLookupForSmoke = async (asset, token) =>
            {
                var call = ++exifLookups;
                if (call == 1)
                {
                    oldExifStarted.TrySetResult(true);
                    await releaseOldExif.Task;
                    // Simulate a provider returning a non-cancellation
                    // exception after its request has been canceled.
                    throw new InvalidOperationException("Obsolete EXIF provider failure");
                }

                if (call == 2)
                {
                    newExifStarted.TrySetResult(true);
                    await releaseNewExif.Task;
                }

                try
                {
                    var result = await shellRuntime.GetExifMetadataAsync(asset, token);
                    if (call == 2)
                        currentExifResult = result;
                    return result;
                }
                catch (Exception exception)
                {
                    if (call == 2)
                        currentExifProviderFailure = exception.GetType().Name;
                    throw;
                }
            };
            Task? oldExifOpen = null;
            Task? newExifOpen = null;
            try
            {
                oldExifOpen = shell.ContextDetail.ShowAssetAsync(firstContextAsset);
                await oldExifStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                newExifOpen = shell.ContextDetail.ShowAssetAsync(firstContextAsset);
                await newExifStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

                releaseOldExif.TrySetResult(true);
                await oldExifOpen;
                Require(
                    shell.ContextDetail.ExifTextForSmoke == "EXIF情報を読み込んでいます…"
                    && !shell.ContextDetail.ExifRetryVisibleForSmoke,
                    "Canceled same-asset EXIF failure overwrote the current request.");

                shell.ContextDetail.SelectTabForSmoke(3);
                Dispatcher.UIThread.RunJobs();
                Require(exifLookups == 2,
                    "Obsolete EXIF completion cleared the newer request's ownership.");

                releaseNewExif.TrySetResult(true);
                await newExifOpen;
                Require(
                    currentExifResult is { HasValues: false }
                    && currentExifResult.AssetId == firstContextAsset.Id
                    && !shell.ContextDetail.ExifRetryVisibleForSmoke
                    && shell.ContextDetail.ExifTextForSmoke == "EXIF情報はありません。"
                    && shell.ContextDetail.AssetId == firstContextAsset.Id
                    && shell.ContextDetail.HasPreview,
                    $"Current real PNG EXIF request did not complete after obsolete failure; "
                    + $"providerFailure={currentExifProviderFailure ?? "none"}, "
                    + $"result={(currentExifResult is null ? "missing" : "present")}, "
                    + $"retry={shell.ContextDetail.ExifRetryVisibleForSmoke}, "
                    + $"text={shell.ContextDetail.ExifTextForSmoke}, "
                    + $"preview={shell.ContextDetail.HasPreview}, calls={exifLookups}.");
                Console.WriteLine("[inspector-837-exif-ownership] obsolete same-asset failure ignored; no duplicate lookup; current real EXIF completed");
            }
            finally
            {
                releaseOldExif.TrySetResult(true);
                releaseNewExif.TrySetResult(true);
                shell.ContextDetail.InspectorExifLookupForSmoke = null;
                if (oldExifOpen is not null)
                    await oldExifOpen;
                if (newExifOpen is not null)
                    await newExifOpen;
            }

            shell.ContextDetail.SelectTabForSmoke(0);
            Dispatcher.UIThread.RunJobs();

            shell.ContextDetail.SetEditorValuesForSmoke(
                rating: 3,
                favorite: false,
                statusLabel: "reviewed",
                colorLabel: "green",
                tags: "context-tag, edited-tag",
                notes: "metadata-editor-search-token");
            foreach (var modifiers in new[]
                     {
                         KeyModifiers.Control | KeyModifiers.Shift,
                         KeyModifiers.Control | KeyModifiers.Alt
                     })
            {
                var modifiedSave =
                    new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.S,
                        KeyModifiers = modifiers
                    };
                shell.ContextDetail.RaiseEvent(modifiedSave);
                Dispatcher.UIThread.RunJobs();
                Require(
                    !modifiedSave.Handled
                    && shell.ContextDetail.IsDirty,
                    $"Inspector intercepted modified save accelerator {modifiers}+S.");
            }
            var alreadyHandledSave =
                new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.S,
                    KeyModifiers = KeyModifiers.Control,
                    Handled = true
                };
            shell.ContextDetail.RaiseEvent(alreadyHandledSave);
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.ContextDetail.IsDirty,
                "Inspector saved on an already-handled Ctrl+S.");

            Require(
                shell.ContextDetail.IsDirty,
                "Contextual metadata editor did not expose its unsaved state.");

            var savedContextMetadata =
                await shell.ContextDetail.SaveEditorAsync();
            Require(
                savedContextMetadata is not null
                && savedContextMetadata.Rating == 3
                && !savedContextMetadata.Favorite
                && savedContextMetadata.StatusLabel == "reviewed"
                && savedContextMetadata.ColorLabel == "green"
                && savedContextMetadata.Tags.Contains("context-tag")
                && savedContextMetadata.Tags.Contains("edited-tag")
                && savedContextMetadata.Notes
                    == "metadata-editor-search-token",
                "Contextual metadata editor did not persist the complete user metadata record.");
            Require(
                metadataRefreshCount == 1
                && !shell.ContextDetail.IsDirty,
                "Contextual metadata save did not notify the browse/navigation refresh path exactly once.");

            // A repeated edit event with values identical to the saved
            // model must not resurrect an unsaved warning or enable
            // Save/Reset; this also guards the deferred event after Reset.
            shell.ContextDetail.SetEditorValuesForSmoke(
                rating: 3,
                favorite: false,
                statusLabel: "reviewed",
                colorLabel: "green",
                tags: "context-tag, edited-tag",
                notes: "metadata-editor-search-token");
            Require(
                !shell.ContextDetail.IsDirty,
                "Unchanged Inspector values incorrectly triggered an unsaved warning.");

            // #635: navigation creation changes Tag choices while the
            // Inspector is still editing the same asset. Reload the
            // definitions without a destructive ShowAssetAsync reset.
            const string newlyManagedTag =
                "navigation-live-tag-candidate";
            var newlyCreatedTag =
                await shellRuntime.LibraryService.CreateTagAsync(
                    shellRuntime.Library.Id,
                    newlyManagedTag,
                    "#6366f1");
            try
            {
                shell.ContextDetail.SetEditorValuesForSmoke(
                    rating: 2,
                    favorite: true,
                    statusLabel: "candidate",
                    colorLabel: "purple",
                    tags: "context-tag, edited-tag",
                    notes: "unsaved draft survives new tag");
                inspectorTagPicker.SetSearchForSmoke(
                    newlyManagedTag);
                Dispatcher.UIThread.RunJobs();
                Require(
                    inspectorTagPicker.CandidateCountForSmoke == 0
                    && shell.ContextDetail.IsDirty,
                    "Tag candidate snapshot unexpectedly updated without notification or lost the pending draft.");

                await shell.RefreshTagCatalogsAsync();
                Dispatcher.UIThread.RunJobs();
                Require(
                    inspectorTagPicker.CandidateCountForSmoke == 1
                    && inspectorTagPicker.GetVisualDescendants()
                        .OfType<Button>()
                        .Any(button =>
                            AutomationProperties.GetName(button)
                                == "画像にタグを追加: "
                                    + newlyManagedTag)
                    && shell.ContextDetail.IsDirty
                    && shell.ContextDetail.NotesText
                        == "unsaved draft survives new tag"
                    && shell.ContextDetail.RatingText == "★2"
                    && shell.ContextDetail.ColorLabelForSmoke
                        == "purple"
                    && shell.ContextDetail.TagsText.Contains(
                        "context-tag",
                        StringComparison.Ordinal)
                    && shell.ContextDetail.TagsText.Contains(
                        "edited-tag",
                        StringComparison.Ordinal)
                    && inspectorTagPicker.GetVisualDescendants()
                        .OfType<TextBox>()
                        .Single(box => box.PlaceholderText
                            == "タグを検索・追加")
                        .Text == newlyManagedTag,
                    "Refreshing external Tag choices lost an Inspector draft or failed to show the newly created candidate.");
            }
            finally
            {
                // Exercise the real user-facing Reset action instead of
                // starting another asynchronous image/preview load solely
                // to clean up this test's unsaved metadata draft.
                var resetDraft =
                    shell.ContextDetail.GetVisualDescendants()
                        .OfType<Button>()
                        .Single(button =>
                            button.Content as string == "元に戻す");
                resetDraft.RaiseEvent(
                    new RoutedEventArgs(Button.ClickEvent));
                await shellRuntime.LibraryService.DeleteTagAsync(
                    shellRuntime.Library.Id,
                    newlyCreatedTag.Id);
                await shell.RefreshTagCatalogsAsync();
                Dispatcher.UIThread.RunJobs();
            }

            var persistedAfterCatalogChange =
                await shellRuntime.LibraryService.GetUserMetadataAsync(
                    shellRuntime.Library.Id,
                    firstContextAsset.Id);
            Require(
                !shell.ContextDetail.IsDirty
                && shell.ContextDetail.NotesText
                    == "metadata-editor-search-token"
                && shell.ContextDetail.RatingText == "★3"
                && persistedAfterCatalogChange is not null
                && persistedAfterCatalogChange.Notes
                    == "metadata-editor-search-token"
                && persistedAfterCatalogChange.Rating == 3,
                $"New Tag catalog cleanup mismatch: "
                + $"dirty={shell.ContextDetail.IsDirty}, "
                + $"notes={shell.ContextDetail.NotesText}, "
                + $"rating={shell.ContextDetail.RatingText}, "
                + $"asset={shell.ContextDetail.AssetId}, "
                + $"storedAsset={firstContextAsset.Id}, "
                + $"storedNotes={persistedAfterCatalogChange?.Notes ?? "<null>"}, "
                + $"storedRating={persistedAfterCatalogChange?.Rating?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "<null>"}.");

            // #635: a Tag rename in navigation must not reload an
            // unsaved Inspector draft. Reconcile both its persisted
            // baseline and currently edited assigned chips.
            var tagBeingRenamed =
                (await shellRuntime.LibraryService.ListTagsAsync(
                    shellRuntime.Library.Id))
                    .Single(tag => tag.Name == "edited-tag");
            const string temporaryRenamedTag =
                "edited-tag-renamed-for-smoke";
            try
            {
                shell.ContextDetail.SetEditorValuesForSmoke(
                    rating: 2,
                    favorite: true,
                    statusLabel: "candidate",
                    colorLabel: "purple",
                    tags: "context-tag, edited-tag",
                    notes: "unsaved draft survives rename");
                await shellRuntime.LibraryService.UpdateTagAsync(
                    shellRuntime.Library.Id,
                    tagBeingRenamed.Id,
                    temporaryRenamedTag,
                    tagBeingRenamed.Color);
                await shell.RefreshTagCatalogsAsync(
                    "edited-tag",
                    temporaryRenamedTag);
                Dispatcher.UIThread.RunJobs();
                var renamedMetadata =
                    await shellRuntime.LibraryService.GetUserMetadataAsync(
                        shellRuntime.Library.Id,
                        firstContextAsset.Id);
                Require(
                    shell.ContextDetail.IsDirty
                    && shell.ContextDetail.NotesText
                        == "unsaved draft survives rename"
                    && shell.ContextDetail.RatingText == "★2"
                    && shell.ContextDetail.TagsText.Split(
                        ", ", StringSplitOptions.None)
                        .Contains(temporaryRenamedTag)
                    && !shell.ContextDetail.TagsText.Split(
                        ", ", StringSplitOptions.None)
                        .Contains("edited-tag")
                    && renamedMetadata is not null
                    && renamedMetadata.Tags.Contains(
                        temporaryRenamedTag),
                    "External Tag rename reloaded the Inspector draft or left a stale saved assignment.");

                var undoRenameDraft =
                    shell.ContextDetail.GetVisualDescendants()
                        .OfType<Button>()
                        .Single(button =>
                            button.Content as string == "元に戻す");
                undoRenameDraft.RaiseEvent(
                    new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Require(
                    !shell.ContextDetail.IsDirty
                    && shell.ContextDetail.NotesText
                        == "metadata-editor-search-token"
                    && shell.ContextDetail.TagsText.Split(
                        ", ", StringSplitOptions.None)
                        .Contains(temporaryRenamedTag),
                    "Inspector Reset resurrected the old Tag name after external rename.");
            }
            finally
            {
                await shellRuntime.LibraryService.UpdateTagAsync(
                    shellRuntime.Library.Id,
                    tagBeingRenamed.Id,
                    "edited-tag",
                    tagBeingRenamed.Color);
                await shell.RefreshTagCatalogsAsync(
                    temporaryRenamedTag,
                    "edited-tag");
                Dispatcher.UIThread.RunJobs();
            }

            // A deleted Tag might be included in an unsaved Inspector
            // draft even though the database now rejects its identity.
            // Remove that draft chip, never re-create it on Save.
            const string soonDeletedTag =
                "navigation-deleted-tag-for-smoke";
            var createdDeletionTag =
                await shellRuntime.LibraryService.CreateTagAsync(
                    shellRuntime.Library.Id,
                    soonDeletedTag,
                    "#6366f1");
            try
            {
                await shell.RefreshTagCatalogsAsync();
                shell.ContextDetail.SetEditorValuesForSmoke(
                    rating: 2,
                    favorite: true,
                    statusLabel: "candidate",
                    colorLabel: "purple",
                    tags:
                        "context-tag, edited-tag, navigation-deleted-tag-for-smoke",
                    notes: "unsaved draft survives delete");
                await shellRuntime.LibraryService.DeleteTagAsync(
                    shellRuntime.Library.Id,
                    createdDeletionTag.Id);
                await shell.RefreshTagCatalogsAsync(
                    soonDeletedTag);
                Dispatcher.UIThread.RunJobs();
                Require(
                    shell.ContextDetail.IsDirty
                    && shell.ContextDetail.NotesText
                        == "unsaved draft survives delete"
                    && shell.ContextDetail.RatingText == "★2"
                    && !shell.ContextDetail.TagsText.Split(
                        ", ", StringSplitOptions.None)
                        .Contains(soonDeletedTag)
                    && inspectorTagPicker.GetVisualDescendants()
                        .OfType<Button>()
                        .All(button =>
                            AutomationProperties.GetName(button)
                                != "画像にタグを追加: "
                                    + soonDeletedTag),
                    "External Tag deletion left stale Inspector chips/candidates or destroyed unrelated edits.");
            }
            finally
            {
                await shellRuntime.LibraryService.DeleteTagAsync(
                    shellRuntime.Library.Id,
                    createdDeletionTag.Id);
                var resetAfterDelete =
                    shell.ContextDetail.GetVisualDescendants()
                        .OfType<Button>()
                        .Single(button =>
                            button.Content as string == "元に戻す");
                resetAfterDelete.RaiseEvent(
                    new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }

            Require(
                !shell.ContextDetail.IsDirty
                && shell.ContextDetail.NotesText
                    == "metadata-editor-search-token"
                && shell.ContextDetail.TagsText.Split(
                    ", ", StringSplitOptions.None)
                    .Contains("edited-tag"),
                "Tag deletion reconciliation did not restore the clean Inspector state.");

            // #635: re-applying a Browse query rebinds the session and
            // raises SelectionChanged even when the selected image ID
            // remains identical. This must not reload pending Inspector
            // Notes/Rating edits; a different selected image still uses
            // the normal live selection-change reload.
            shell.ContextDetail.SetEditorValuesForSmoke(
                rating: 2,
                favorite: true,
                statusLabel: "candidate",
                colorLabel: "purple",
                tags: "context-tag, edited-tag",
                notes: "unsaved draft survives query rebind");
            Require(
                shell.ContextDetail.IsDirty,
                "Query rebind regression did not establish an unsaved Inspector draft.");
            var beforeQueryRebind =
                await shell.PrepareForQueryChangeAsync();
            Require(
                beforeQueryRebind.PrimaryAssetId
                    == firstContextAsset.Id,
                "Query rebind regression selected a different Inspector asset before rebind.");
            await shellRuntime.ApplyQueryAsync(
                shellRuntime.CurrentQuery);
            var reboundIndices =
                Enumerable.Range(
                    0,
                    checked((int)shellRuntime.AssetCount))
                    .Select(static index => (long)index)
                    .ToArray();
            var reboundAssetIds =
                await shellRuntime.ViewerSession.GetAssetIdsAsync(
                    reboundIndices);
            var reboundMap =
                reboundIndices
                    .Select((index, position) =>
                        (Id: reboundAssetIds[position], Index: index))
                    .ToDictionary(
                        static item => item.Id,
                        static item => item.Index);
            await shell.CompleteQueryChangeAsync(
                beforeQueryRebind,
                reboundMap);
            await shell.AwaitContextDetailForSmokeAsync();
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.ContextDetail.AssetId == firstContextAsset.Id
                && shell.ContextDetail.IsDirty
                && shell.ContextDetail.NotesText
                    == "unsaved draft survives query rebind"
                && shell.ContextDetail.RatingText == "★2"
                && shell.ContextDetail.TagsText.Contains(
                    "edited-tag",
                    StringComparison.Ordinal)
                && shell.ContextDetail.HasPreview,
                "Restoring the same selected asset during Browse query rebind discarded the unsaved Inspector draft or preview.");

            var resetAfterRebind =
                shell.ContextDetail.GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button =>
                        button.Content as string == "元に戻す");
            resetAfterRebind.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Require(
                !shell.ContextDetail.IsDirty
                && shell.ContextDetail.NotesText
                    == "metadata-editor-search-token"
                && shell.ContextDetail.RatingText == "★3",
                "Query rebind regression did not restore the saved Inspector baseline after Reset.");

            // #635: clean Inspector still needs to reflect a separate
            // committed bulk metadata edit after the same-image query
            // rebind. Suppressing all same-image reloads would show stale
            // Rating/Notes even though the form is marked saved.
            await shellRuntime.LibraryService.PatchUserMetadataAsync(
                shellRuntime.Library.Id,
                [firstContextAsset.Id],
                new AssetUserMetadataPatch(
                    SetRating: true,
                    Rating: 4));
            Require(
                !shell.ContextDetail.IsDirty
                && shell.ContextDetail.RatingText == "★3",
                "Clean Inspector fixture unexpectedly reloaded before query rebind.");

            var beforeCleanQueryRebind =
                await shell.PrepareForQueryChangeAsync();
            await shellRuntime.ApplyQueryAsync(
                shellRuntime.CurrentQuery);
            var refreshedIndices =
                Enumerable.Range(
                    0,
                    checked((int)shellRuntime.AssetCount))
                    .Select(static index => (long)index)
                    .ToArray();
            var refreshedAssetIds =
                await shellRuntime.ViewerSession.GetAssetIdsAsync(
                    refreshedIndices);
            var refreshedMap =
                refreshedIndices
                    .Select((index, position) =>
                        (Id: refreshedAssetIds[position], Index: index))
                    .ToDictionary(
                        static item => item.Id,
                        static item => item.Index);
            await shell.CompleteQueryChangeAsync(
                beforeCleanQueryRebind,
                refreshedMap);
            for (var attempt = 0;
                 attempt < 150
                 && (shell.ContextDetail.IsDirty
                     || shell.ContextDetail.RatingText != "★4");
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Require(
                shell.ContextDetail.AssetId
                    == firstContextAsset.Id
                && !shell.ContextDetail.IsDirty
                && shell.ContextDetail.RatingText == "★4"
                && shell.ContextDetail.NotesText
                    == "metadata-editor-search-token",
                "Clean Inspector stayed stale after a persisted bulk metadata edit and same-image query rebind.");

            shell.ContextDetail.SetEditorValuesForSmoke(
                rating: 3,
                favorite: false,
                statusLabel: "reviewed",
                colorLabel: "green",
                tags: "context-tag, edited-tag",
                notes: "metadata-editor-search-token");
            var restoredRatingMetadata =
                await shell.ContextDetail.SaveEditorAsync();
            Require(
                restoredRatingMetadata is { Rating: 3 }
                && !shell.ContextDetail.IsDirty,
                "Clean Inspector rebind regression failed to restore the original saved rating.");

            var secondCreativeAsset =
                await shellRuntime.ViewerSession.GetAssetAsync(1);
            shell.GridViewer.SelectAsset(
                1,
                scrollIntoView: false,
                mode: ViewerSelectionMode.Toggle);
            Dispatcher.UIThread.RunJobs();

            Require(
                shell.GridViewer.SelectedAssetCount == 2,
                "Creative archive smoke did not establish a two-asset selection.");

            Require(
                shell.IsBulkSelectionBarVisible
                && shell.BulkSelectionCommandsAccessibleForSmoke
                && shell.SelectionToolbarIsContainedForSmoke
                && shell.SelectionToolbarAvoidsInspectorForSmoke
                && shell.SelectionToolbarHeightForSmoke is > 0 and < 101,
                "Grouped bulk toolbar commands overflowed, obscured the Inspector or left excessive empty chrome.");

            if (visualOutputDirectory is not null)
            {
                CaptureVisualEvidence(
                    window,
                    "bulk-selection-1100x720");
            }

            // Populate the actual tag candidates from the saved
            // Inspector tags before auditing their spoken commands.
            await shell.SyncTagConsumersAsync();
            Dispatcher.UIThread.RunJobs();

            var bulkCommands = shell.GetVisualDescendants()
                .OfType<DropDownButton>()
                .Where(button =>
                    button.Content as string is "タグ" or "整理" or "その他")
                .ToArray();
            Require(
                bulkCommands.Length == 3,
                "Bulk toolbar did not expose all three labeled command groups.");

            // Selected thumbnails still exist while a bulk toolbar
            // command owns keyboard focus. These plain keys must not
            // trigger viewer metadata edits or source deletion.
            Require(
                shell.GridViewer.SelectedAssetCount == 2
                && bulkCommands[0].Focus(),
                "Bulk shortcut smoke could not focus a selected-image command.");
            foreach (var metadataKey in
                     new[] { Key.F, Key.I, Key.D1, Key.Delete })
            {
                var unrelatedKey = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = metadataKey
                };
                bulkCommands[0].RaiseEvent(unrelatedKey);
                Dispatcher.UIThread.RunJobs();
                Require(
                    !unrelatedKey.Handled
                    && bulkCommands[0].IsFocused,
                    $"Bulk toolbar key {metadataKey} was hijacked as a thumbnail shortcut.");
            }

            // Bulk menus must be reachable by keyboard, not merely
            // present in the visual tree. Each popup owns first focus
            // and then returns it to its live invoking command.
            foreach (var menuName in AppSmokeExpected.BulkMenuLabels)
            {
                var bulkMenu = bulkCommands.Single(
                    button => button.Content as string == menuName);
                var bulkFlyout = bulkMenu.Flyout as Flyout
                    ?? throw new InvalidOperationException(
                        "Bulk focus test could not find command flyout.");
                Control? firstMenuCommand = menuName switch
                {
                    "タグ" =>
                        ((bulkFlyout.Content as Border)?.Child
                            as StackPanel)?.Children
                            .OfType<TextBox>().FirstOrDefault(),
                    "整理" =>
                        ((bulkFlyout.Content as ScrollViewer)?.Content
                            as StackPanel)?.Children
                            .OfType<StackPanel>().FirstOrDefault()?.Children
                            .OfType<Button>().FirstOrDefault(),
                    "その他" =>
                        ((bulkFlyout.Content as ScrollViewer)?.Content
                            as StackPanel)?.Children
                            .OfType<Button>().FirstOrDefault(),
                    _ => null
                };
                Require(
                    firstMenuCommand is not null
                    && bulkMenu.Focus(),
                    $"Bulk {menuName} menu trigger did not accept focus.");
                bulkFlyout.ShowAt(bulkMenu);
                Dispatcher.UIThread.RunJobs();
                Require(
                    bulkFlyout.IsOpen && firstMenuCommand!.IsFocused,
                    $"Bulk {menuName} menu did not hand focus to its first command.");
                if (menuName == "タグ")
                {
                    var tagSearch = (TextBox)firstMenuCommand;
                    var tagPanel = ((bulkFlyout.Content as Border)?.Child
                        as StackPanel)
                        ?? throw new InvalidOperationException(
                            "Bulk Tag menu has no reachable editor panel.");
                    Button[] TagCandidates() =>
                        tagPanel.GetVisualDescendants()
                            .OfType<Button>()
                            .Where(button => button.Content is Grid)
                            .ToArray();
                    Require(
                        AutomationProperties.GetName(tagSearch)
                            == "選択画像に追加するタグを検索"
                        && TagCandidates().Any(button =>
                            AutomationProperties.GetName(button)
                                == "選択画像にタグを追加: context-tag")
                        && TagCandidates().Any(button =>
                            AutomationProperties.GetName(button)
                                == "選択画像にタグを追加: edited-tag"),
                        "Bulk Tag search/candidates lack explicit action-oriented accessible names.");
                    tagSearch.Text = "context";
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        TagCandidates().Length == 1
                        && AutomationProperties.GetName(TagCandidates()[0])
                            == "選択画像にタグを追加: context-tag"
                        && tagSearch.IsFocused,
                        "Filtered bulk Tag candidate lost its accessible action or Search focus.");
                    tagSearch.Text = string.Empty;
                    Dispatcher.UIThread.RunJobs();
                }
                bulkFlyout.Hide();
                Dispatcher.UIThread.RunJobs();
                Require(
                    !bulkFlyout.IsOpen && bulkMenu.IsFocused,
                    $"Bulk {menuName} menu did not restore its invoking command.");

                var alternate = bulkCommands.First(
                    button => !ReferenceEquals(button, bulkMenu));
                Require(
                    bulkMenu.Focus(),
                    $"Bulk {menuName} menu failed to refocus for retarget.");
                bulkFlyout.ShowAt(bulkMenu);
                Dispatcher.UIThread.RunJobs();
                bulkFlyout.Hide();
                Require(
                    alternate.Focus(),
                    $"Bulk {menuName} deliberate target could not focus.");
                Dispatcher.UIThread.RunJobs();
                Require(
                    alternate.IsFocused && !bulkMenu.IsFocused,
                    $"Bulk {menuName} flyout stole focus from a newer command.");
            }

            var organizeCommand = bulkCommands.Single(
                button => (string?)button.Content == "整理");
            var organizeFlyout = organizeCommand.Flyout as Flyout
                ?? throw new InvalidOperationException(
                    "Bulk organize command lost its flyout.");
            organizeFlyout.ShowAt(organizeCommand);
            Dispatcher.UIThread.RunJobs();
            var organizeBody =
                (organizeFlyout.Content as ScrollViewer)?.Content
                    as StackPanel
                ?? throw new InvalidOperationException(
                    "Bulk organize menu has no reachable content.");
            var organizeButtons = organizeBody.GetVisualDescendants()
                .OfType<Button>()
                .ToArray();
            Require(
                organizeFlyout.IsOpen
                && organizeButtons.Count(button =>
                    button.Content is string content
                    && content.Length == 2
                    && content[0] == '★') == 5
                && organizeButtons.Count(button =>
                    AutomationProperties.GetName(button)?
                        .StartsWith("カラー:", StringComparison.Ordinal)
                        == true) == 8
                && organizeBody.GetVisualDescendants()
                    .OfType<ComboBox>()
                    .Any(box =>
                        AutomationProperties.GetName(box)
                            == "選択画像の状態を変更")
                && organizeButtons.Any(button =>
                    button.Content as string == "★ お気に入り")
                && organizeButtons.Any(button =>
                    button.Content as string == "☆ 解除"),
                "Bulk organize flyout lost rating/status/color/favorite operations.");
            if (visualOutputDirectory is not null)
            {
                CaptureVisualEvidence(
                    window,
                    "bulk-organize-1100x720");
            }
            organizeFlyout.Hide();
            Dispatcher.UIThread.RunJobs();

            var moreCommand = bulkCommands.Single(
                button => (string?)button.Content == "その他");
            var moreFlyout = moreCommand.Flyout as Flyout
                ?? throw new InvalidOperationException(
                    "Bulk more command lost its flyout.");
            moreFlyout.ShowAt(moreCommand);
            Dispatcher.UIThread.RunJobs();
            var moreBody =
                (moreFlyout.Content as ScrollViewer)?.Content
                    as StackPanel
                ?? throw new InvalidOperationException(
                    "Bulk more menu has no reachable content.");
            var moreButtons = moreBody.GetVisualDescendants()
                .OfType<Button>()
                .ToArray();
            Require(
                moreFlyout.IsOpen
                && moreButtons.Any(button =>
                    button.Content as string == "Workを作成")
                && moreButtons.Any(button =>
                    button.Content as string == "生成グループを作成")
                && moreButtons.Any(button =>
                    button.Content as string == "Lineageを作成"
                    && button.IsEnabled)
                && moreButtons.Any(button =>
                    button.Content as string == "＋ 公開記録")
                && moreButtons.Any(button =>
                    button.Content as string == "元ファイルを削除…"
                    && button.Classes.Contains("lumine-danger")),
                "Bulk more flyout lost production, publication or destructive actions.");
            if (visualOutputDirectory is not null)
            {
                CaptureVisualEvidence(
                    window,
                    "bulk-more-1100x720");
            }
            moreFlyout.Hide();
            Dispatcher.UIThread.RunJobs();

            var smokeWork =
                await shell.CreateWorkFromSelectionAsync(
                    new CreativeWorkDialogResult(
                        "App Smoke Work",
                        "creative archive"));
            Require(
                smokeWork is not null
                && smokeWork.Assets.Select(
                        static asset => asset.Id)
                    .SequenceEqual(
                        new[]
                        {
                            firstContextAsset.Id,
                            secondCreativeAsset.Id
                        }),
                "App selection organizer did not create an ordered Work.");

            var smokeGroup =
                await shell.CreateGenerationGroupFromSelectionAsync(
                    new CreativeGroupDialogResult(
                        "App Smoke Group",
                        smokeWork!.Id,
                        "app-smoke-prompt",
                        "app-smoke-negative",
                        "app-smoke-model",
                        "euler",
                        "normal",
                        24,
                        4.5,
                        "{\"workflow\":true}",
                        "manual group"));
            Require(
                smokeGroup is not null
                && smokeGroup.WorkId == smokeWork.Id
                && smokeGroup.Assets.Count == 2
                && smokeGroup.Prompt == "app-smoke-prompt",
                "App selection organizer did not create Generation Group context.");

            var smokeRelation =
                await shell.CreateRelationFromSelectionAsync(
                    new CreativeRelationDialogResult(
                        ReverseDirection: false,
                        RelationType: "img2img",
                        Note: "app-smoke-lineage"));
            Require(
                smokeRelation is not null
                && smokeRelation.Parent.Id
                    == firstContextAsset.Id
                && smokeRelation.Child.Id
                    == secondCreativeAsset.Id,
                "App selection organizer did not preserve explicit lineage direction.");

            var publicationOrderEditor =
                new CreativePublicationOrderEditor(
                    new[]
                    {
                        new CreativePublicationAssetOption(
                            firstContextAsset.Id,
                            firstContextAsset.DisplayName),
                        new CreativePublicationAssetOption(
                            secondCreativeAsset.Id,
                            secondCreativeAsset.DisplayName)
                    });
            Require(
                publicationOrderEditor
                    .OrderedAssetIdsForSmoke
                    .SequenceEqual(
                        new[]
                        {
                            firstContextAsset.Id,
                            secondCreativeAsset.Id
                        })
                && !publicationOrderEditor
                    .MoveUpEnabledForSmoke
                && publicationOrderEditor
                    .MoveDownEnabledForSmoke,
                "Publication order editor did not preserve the default selected order and endpoint controls.");

            publicationOrderEditor.SelectForSmoke(1);
            Require(
                publicationOrderEditor
                    .MoveSelectedUpForSmoke()
                && publicationOrderEditor
                    .OrderedAssetIdsForSmoke
                    .SequenceEqual(
                        new[]
                        {
                            secondCreativeAsset.Id,
                            firstContextAsset.Id
                        })
                && !publicationOrderEditor
                    .MoveUpEnabledForSmoke,
                "Publication order editor did not move the selected image upward.");

            var smokePublication =
                await shell.CreatePublicationFromSelectionAsync(
                    new CreativePublicationDialogResult(
                        smokeWork.Id,
                        "Pixiv",
                        "@app-smoke",
                        "App Smoke Publication",
                        "snapshot body",
                        "app-smoke #publication",
                        new DateTimeOffset(
                            2026,
                            10,
                            2,
                            6,
                            30,
                            0,
                            TimeSpan.Zero),
                        "external-smoke",
                        "https://example.invalid/app-smoke",
                        "{\"ageRestriction\":\"all\",\"aiGenerated\":true}",
                        publicationOrderEditor
                            .OrderedAssetIdsForSmoke));
            Require(
                smokePublication is not null
                && smokePublication.Assets.Count == 2
                && smokePublication.Assets[0].AssetId
                    == secondCreativeAsset.Id
                && smokePublication.Assets[0].SortOrder == 0
                && smokePublication.Assets[1].AssetId
                    == firstContextAsset.Id
                && smokePublication.Assets[1].SortOrder == 1,
                "App selection organizer did not persist the user-edited Publication image order.");

            var mismatchedPublication =
                await shell.CreatePublicationFromSelectionAsync(
                    new CreativePublicationDialogResult(
                        smokeWork.Id,
                        "Pixiv",
                        "@app-smoke",
                        "Invalid Publication",
                        string.Empty,
                        string.Empty,
                        new DateTimeOffset(
                            2026,
                            10,
                            2,
                            6,
                            31,
                            0,
                            TimeSpan.Zero),
                        string.Empty,
                        string.Empty,
                        "{}",
                        new[]
                        {
                            firstContextAsset.Id
                        }));
            Require(
                mismatchedPublication is null,
                "Publication save did not reject an ordered-ID list that no longer matched the current selection.");

            var creativeContext =
                await shellRuntime.LibraryService
                    .GetAssetCreativeContextAsync(
                        shellRuntime.Library.Id,
                        secondCreativeAsset.Id);
            Require(
                creativeContext.Works.Any(
                    work => work.Id == smokeWork.Id)
                && creativeContext.GenerationGroups.Any(
                    group => group.Id == smokeGroup!.Id)
                && creativeContext.Relations.Any(
                    relation => relation.Id == smokeRelation!.Id)
                && creativeContext.Publications.Any(
                    publication =>
                        publication.Id == smokePublication!.Id),
                "Creative context query did not return all archive concepts for the selected asset.");

            shell.ContextDetail.SelectTabForSmoke(1);
            Dispatcher.UIThread.RunJobs();

            Require(
                shell.ContextDetail.WorksText.Contains(
                    "App Smoke Work",
                    StringComparison.Ordinal)
                && shell.ContextDetail.GroupsText.Contains(
                    "App Smoke Group",
                    StringComparison.Ordinal)
                && shell.ContextDetail.RelationsText.Contains(
                    "img2img",
                    StringComparison.Ordinal)
                && shell.ContextDetail
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Any(
                        button =>
                            (AutomationProperties.GetName(
                                 button)
                             ?? string.Empty)
                            .StartsWith(
                                "Lineageを削除:",
                                StringComparison.Ordinal)),
                "Contextual detail did not render human-readable creative archive context with lineage maintenance.");

            var linkedCreativeState =
                shell.ContextDetail.CreativeVisibilityForSmoke;
            Require(
                !linkedCreativeState.EmptyVisible
                && linkedCreativeState.WorkVisible
                && linkedCreativeState.GroupVisible
                && linkedCreativeState.LineageVisible
                && shell.ContextDetail.SelectedTabHeader == "制作",
                "Populated Inspector Creative context lost associated Work/Group/Lineage cards or exposed a misleading empty state.");

            shell.ContextDetail.SelectTabForSmoke(2);
            Dispatcher.UIThread.RunJobs();
            var publicationDetailDisclosure =
                shell.ContextDetail.GetVisualDescendants()
                    .OfType<Expander>()
                    .Single(expander =>
                        (AutomationProperties.GetName(expander)
                         ?? string.Empty).StartsWith(
                            "公開記録の詳細: ",
                            StringComparison.Ordinal));
            Require(
                !publicationDetailDisclosure.IsExpanded
                && publicationDetailDisclosure.Header as string
                    == "投稿内容・詳細"
                && shell.ContextDetail.PublicationCardCountForSmoke >= 1,
                "Inspector Publication history did not begin as scannable compact records with accessible detail disclosure.");
            if (visualOutputDirectory is not null)
            {
                CaptureVisualEvidence(
                    window,
                    "inspector-publication-collapsed-1100x720");
            }

            publicationDetailDisclosure.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            Require(
                publicationDetailDisclosure.IsExpanded,
                "Inspector publication detail did not open without navigation or a new load.");
            if (visualOutputDirectory is not null)
            {
                CaptureVisualEvidence(
                    window,
                    "inspector-publication-expanded-1100x720");
            }
            var publicationCardText =
                string.Join(
                    "\n",
                    shell.ContextDetail
                        .PublicationCardTextForSmoke);
            Require(
                shell.ContextDetail.SelectedTabHeader == "公開"
                && shell.ContextDetail.PublicationCardCountForSmoke >= 1
                && !string.Equals(
                    shell.ContextDetail.PublicationCountTextForSmoke,
                    "0件",
                    StringComparison.Ordinal)
                && publicationCardText.Contains(
                    "App Smoke Publication",
                    StringComparison.Ordinal)
                && publicationCardText.Contains(
                    "snapshot body",
                    StringComparison.Ordinal)
                && publicationCardText.Contains(
                    "app-smoke #publication",
                    StringComparison.Ordinal)
                && publicationCardText.Contains(
                    "external-smoke",
                    StringComparison.Ordinal)
                && publicationCardText.Contains(
                    "https://example.invalid/app-smoke",
                    StringComparison.Ordinal)
                && publicationCardText.Contains(
                    "AI生成: はい",
                    StringComparison.Ordinal)
                && publicationCardText.Contains(
                    "年齢制限: 全年齢",
                    StringComparison.Ordinal)
                && !publicationCardText.Contains(
                    "aiGenerated: true",
                    StringComparison.OrdinalIgnoreCase)
                && !publicationCardText.Contains(
                    "ageRestriction: all",
                    StringComparison.OrdinalIgnoreCase)
                && shell.ContextDetail
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Any(button =>
                        string.Equals(
                            button.Content as string,
                            "公開記録を作成",
                            StringComparison.Ordinal)),
                "Inspector Publication tab did not render rich publication cards while keeping its direct create action.");

            // Both publication surfaces must format identical metadata
            // through the shared parser, including legacy/modern flags.
            var formattedPublicationFlags =
                ProductNavigationViews.ExtractPublicationFlagsForSmoke(
                    smokePublication.PlatformMetadataJson);
            Require(
                formattedPublicationFlags.Count > 0
                && formattedPublicationFlags.All(flag =>
                    publicationCardText.Contains(
                        flag,
                        StringComparison.Ordinal)),
                "Inspector and Publication navigation disagree about localized AI/age metadata flags.");

            publicationDetailDisclosure.IsExpanded = false;
            Dispatcher.UIThread.RunJobs();
            Require(
                !publicationDetailDisclosure.IsExpanded,
                "Inspector Publication details did not collapse back to the scannable history summary.");

            var publicationHistory =
                await shellRuntime.LibraryService.ListPublicationsAsync(
                    shellRuntime.Library.Id,
                    limit: 10);
            var publicationView =
                ProductNavigationViews.CreatePublicationEntry(
                    publicationHistory);
            Require(
                publicationHistory.Count == 1
                && publicationHistory[0].Id
                    == smokePublication.Id
                && publicationView is not null,
                "Publication navigation did not render persisted publication history.");

            var appPublicationDestinations =
                await shellRuntime.LibraryService
                    .ListPublicationDestinationsAsync(
                        shellRuntime.Library.Id);
            var appPixivDestination =
                appPublicationDestinations.Single(
                    destination =>
                        string.Equals(
                            destination.Name,
                            "Pixiv",
                            StringComparison.Ordinal));
            var appPublicationAccount =
                await shellRuntime.LibraryService
                    .CreatePublicationAccountAsync(
                        shellRuntime.Library.Id,
                        new PublicationAccountCreate(
                            appPixivDestination.Id,
                            "App Smoke Account",
                            "@app-smoke-profile"));
            var managedPublicationView =
                ProductNavigationViews.CreatePublicationEntry(
                    publicationHistory,
                    publicationHistory.Count,
                    hasMore: false,
                    static () =>
                        Task.FromResult(
                            new PublicationPage(
                                Array.Empty<PublicationInfo>(),
                                null,
                                0)),
                    reportError: null,
                    destinations:
                        appPublicationDestinations,
                    accounts:
                        new[]
                        {
                            appPublicationAccount
                        },
                    createDestination:
                        static (_, _) =>
                            Task.FromResult<PublicationDestinationInfo?>(
                                null),
                    updateDestination:
                        static (destination, _, _) =>
                            Task.FromResult<PublicationDestinationInfo?>(
                                destination),
                    // This mounted adapter mutates only its own in-memory
                    // rows; the persistent destination remains untouched.
                    deleteDestination:
                        static _ =>
                            Task.FromResult(true),
                    createAccount:
                        static (_, _, _) =>
                            Task.FromResult<PublicationAccountInfo?>(
                                null),
                    updateAccount:
                        static (account, _, _, _) =>
                            Task.FromResult<PublicationAccountInfo?>(
                                account),
                    // This adapter is in-memory: exercise successful
                    // deletion without modifying the persisted fixture.
                    deleteAccount:
                        static _ =>
                            Task.FromResult(true),
                    deletePublication:
                        static _ =>
                            Task.FromResult(false));
            var managedPublicationWindow =
                new Window
                {
                    Width = 360,
                    Height = 620,
                    Content =
                        managedPublicationView
                };
            managedPublicationWindow.Show();
            Dispatcher.UIThread.RunJobs();
            Require(
                managedPublicationView
                    .GetVisualDescendants()
                    .OfType<DropDownButton>()
                    .Any(
                        button =>
                            string.Equals(
                                button.Content as string,
                                "投稿先設定",
                                StringComparison.Ordinal))
                && managedPublicationView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Any(
                        button =>
                            string.Equals(
                                button.Content as string,
                                "履歴を削除…",
                                StringComparison.Ordinal)),
                "Publication navigation did not expose reusable profile management and history maintenance.");

            var publicationSettingsCommand =
                managedPublicationView
                    .GetVisualDescendants()
                    .OfType<DropDownButton>()
                    .Single(button =>
                        button.Content as string == "投稿先設定");
            var publicationSettingsFlyout =
                publicationSettingsCommand.Flyout as Flyout
                ?? throw new InvalidOperationException(
                    "Publication settings action has no flyout.");
            var publicationSettingsForm =
                (publicationSettingsFlyout.Content as ScrollViewer)?
                    .Content as StackPanel
                ?? throw new InvalidOperationException(
                    "Publication settings flyout has no editor.");
            // The five destination/account fields have distinct
            // accessible names, independent of placeholder text.
            var publicationFields =
                publicationSettingsForm.Children
                    .OfType<Control>()
                    .Where(control =>
                        control is TextBox or ComboBox)
                    .ToArray();
            var expectedPublicationNames = AppSmokeExpected.PublicationProfileFields;
            Require(
                publicationFields.Length == expectedPublicationNames.Length
                && publicationFields
                    .Select(control =>
                        AutomationProperties.GetName(control))
                    .SequenceEqual(
                        expectedPublicationNames,
                        StringComparer.Ordinal)
                && publicationFields[0] is TextBox
                && publicationFields[1] is ComboBox
                && publicationFields[2] is ComboBox
                && publicationFields[3] is TextBox
                && publicationFields[4] is TextBox,
                "Publication settings fields lack stable, unique accessible names.");

            var publicationDestinationName =
                publicationSettingsForm.Children
                    .OfType<TextBox>()
                    .First();
            Require(
                publicationSettingsCommand.Focus(),
                "Publication settings invoking command did not accept focus.");
            publicationSettingsFlyout.ShowAt(
                publicationSettingsCommand);
            Dispatcher.UIThread.RunJobs();
            Require(
                publicationSettingsFlyout.IsOpen
                && publicationDestinationName.IsFocused,
                "Publication settings failed to focus the first editable destination.");
            publicationSettingsFlyout.Hide();
            Dispatcher.UIThread.RunJobs();
            Require(
                !publicationSettingsFlyout.IsOpen
                && publicationSettingsCommand.IsFocused,
                "Publication settings did not return focus to its invoking command.");

            // Dismissal must not steal a deliberate choice of another
            // still-attached owner-window command.
            var publicationHistoryAction =
                managedPublicationView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .First(button =>
                        button.Content as string == "履歴を削除…");
            Require(
                publicationSettingsCommand.Focus(),
                "Publication settings trigger failed to refocus.");
            publicationSettingsFlyout.ShowAt(
                publicationSettingsCommand);
            Dispatcher.UIThread.RunJobs();
            publicationSettingsFlyout.Hide();
            Require(
                publicationHistoryAction.Focus(),
                "Publication history action could not take deliberate focus.");
            Dispatcher.UIThread.RunJobs();
            Require(
                publicationHistoryAction.IsFocused
                && !publicationSettingsCommand.IsFocused,
                "Publication flyout restoration stole newer history action focus.");

            // Deleting a keyboard-focused account must not strand focus
            // on a disabled/detached Button after RenderAccounts rebuilds.
            Require(
                publicationSettingsCommand.Focus(),
                "Publication settings could not focus before account removal.");
            publicationSettingsFlyout.ShowAt(
                publicationSettingsCommand);
            Dispatcher.UIThread.RunJobs();
            var accountDelete =
                publicationSettingsForm
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(
                        button =>
                            AutomationProperties.GetName(button)
                                == "公開アカウントを削除: App Smoke Account");
            accountDelete.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Require(
                accountDelete.Focus(),
                $"Publication account Remove did not receive focus: attached={TopLevel.GetTopLevel(accountDelete) is not null}, enabled={accountDelete.IsEnabled}, visible={accountDelete.IsEffectivelyVisible}.");
            accountDelete.RaiseEvent(
                new RoutedEventArgs(
                    Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var accountAdd =
                publicationSettingsForm
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(
                        button =>
                            button.Content as string
                                == "アカウントを追加");
            Require(
                publicationSettingsFlyout.IsOpen
                && accountAdd.IsFocused
                && !publicationSettingsForm
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Any(
                        button =>
                            AutomationProperties.GetName(button)
                                == "公開アカウントを削除: App Smoke Account"),
                $"Publication account deletion focus failed: open={publicationSettingsFlyout.IsOpen}, addFocused={accountAdd.IsFocused}, addEnabled={accountAdd.IsEnabled}, addAttached={TopLevel.GetTopLevel(accountAdd) is not null}, rowExists={publicationSettingsForm.GetVisualDescendants().OfType<Button>().Any(button => AutomationProperties.GetName(button) == "公開アカウントを削除: App Smoke Account")}, focused={TopLevel.GetTopLevel(accountAdd)?.FocusManager?.GetFocusedElement()?.GetType().Name}.");
            publicationSettingsFlyout.Hide();
            Dispatcher.UIThread.RunJobs();

            // A focused destination Remove must transfer focus to the
            // surviving Add Destination command after its row disappears.
            // This adapter uses in-memory-only successful deletion.
            Require(
                publicationSettingsCommand.Focus(),
                "Publication settings could not refocus before destination removal.");
            publicationSettingsFlyout.ShowAt(
                publicationSettingsCommand);
            Dispatcher.UIThread.RunJobs();
            var destinationDelete =
                publicationSettingsForm
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(
                        button =>
                            AutomationProperties.GetName(button)
                                == "公開先を削除: Pixiv");
            destinationDelete.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Require(
                destinationDelete.Focus(),
                $"Publication destination Remove did not receive focus: attached={TopLevel.GetTopLevel(destinationDelete) is not null}, enabled={destinationDelete.IsEnabled}, visible={destinationDelete.IsEffectivelyVisible}.");
            destinationDelete.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var destinationAdd =
                publicationSettingsForm
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(
                        button =>
                            button.Content as string == "公開先を追加");
            var destinationRowExists =
                publicationSettingsForm
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Any(
                        button =>
                            AutomationProperties.GetName(button)
                                == "公開先を削除: Pixiv");
            Require(
                publicationSettingsFlyout.IsOpen
                && destinationAdd.IsFocused
                && !destinationRowExists,
                $"Publication destination deletion focus failed: open={publicationSettingsFlyout.IsOpen}, addFocused={destinationAdd.IsFocused}, addEnabled={destinationAdd.IsEnabled}, addAttached={TopLevel.GetTopLevel(destinationAdd) is not null}, rowExists={destinationRowExists}, focused={TopLevel.GetTopLevel(destinationAdd)?.FocusManager?.GetFocusedElement()?.GetType().Name}.");
            publicationSettingsFlyout.Hide();
            Dispatcher.UIThread.RunJobs();

            managedPublicationWindow.Close();
            Dispatcher.UIThread.RunJobs();

            // Single-image creative workflows must be reachable without
            // entering bulk-selection mode.
            shell.GridViewer.SelectAsset(0);
            await shell.ShowContextDetailAsync();
            shell.ContextDetail.SelectTabForSmoke(1);
            Dispatcher.UIThread.RunJobs();

            Require(
                !shell.IsBulkSelectionBarVisible
                && shell.ContextDetail
                    .GetVisualDescendants()
                    .OfType<DropDownButton>()
                    .Any(button =>
                        string.Equals(
                            button.Content as string,
                            "新規作成",
                            StringComparison.Ordinal)),
                "Single-selection Inspector did not expose its creative creation menu.");

            // Exercise the mounted Inspector Creative action menus, not
            // just their existence. Opening gives focus to the first
            // action; dismissal returns it to the live invoking command.
            var creativeMenus =
                shell.ContextDetail
                    .GetVisualDescendants()
                    .OfType<DropDownButton>()
                    .Where(button =>
                        button.Content as string is
                            "新規作成" or "既存へ追加")
                    .ToArray();
            Require(
                creativeMenus.Length == 2,
                "Inspector Creative is missing an action flyout.");
            var creativeTab =
                shell.ContextDetail
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .First(button =>
                        button.Content as string == "制作"
                        && button.Classes.Contains("lumine-segment"));
            foreach (var menu in creativeMenus)
            {
                var flyout =
                    menu.Flyout as Flyout
                    ?? throw new InvalidOperationException(
                        "Inspector Creative action has no flyout.");
                var actions =
                    (flyout.Content as Border)?.Child
                        as StackPanel
                    ?? throw new InvalidOperationException(
                        "Inspector Creative flyout has no actions.");
                var firstAction =
                    actions.Children.OfType<Button>().First();
                Require(
                    menu.Focus(),
                    "Inspector Creative trigger could not focus.");
                flyout.ShowAt(menu);
                Dispatcher.UIThread.RunJobs();
                Require(
                    flyout.IsOpen && firstAction.IsFocused,
                    "Inspector Creative flyout did not focus its first action.");
                flyout.Hide();
                Dispatcher.UIThread.RunJobs();
                Require(
                    !flyout.IsOpen && menu.IsFocused,
                    "Inspector Creative flyout did not restore its trigger.");

                Require(
                    menu.Focus(),
                    "Inspector Creative trigger could not focus for retarget.");
                flyout.ShowAt(menu);
                Dispatcher.UIThread.RunJobs();
                flyout.Hide();
                Require(
                    creativeTab.Focus(),
                    "Inspector Creative tab could not take deliberate focus.");
                Dispatcher.UIThread.RunJobs();
                Require(
                    creativeTab.IsFocused && !menu.IsFocused,
                    "Inspector Creative flyout stole deliberately retargeted focus.");
            }

            var singleWork =
                await shell.CreateWorkFromSelectionAsync(
                    new CreativeWorkDialogResult(
                        "Single Asset Work",
                        "single-image acceptance"));
            Require(
                singleWork is not null
                && singleWork.Assets.Count == 1
                && singleWork.Assets[0].Id
                    == firstContextAsset.Id,
                "Single-image Work creation is not semantically reachable.");

            var singleGroup =
                await shell.CreateGenerationGroupFromSelectionAsync(
                    new CreativeGroupDialogResult(
                        "Single Asset Group",
                        singleWork!.Id,
                        "single prompt",
                        string.Empty,
                        "single-model",
                        "euler",
                        "normal",
                        12,
                        3.5,
                        "{}",
                        "single-image acceptance"));
            Require(
                singleGroup is not null
                && singleGroup.Assets.Count == 1
                && singleGroup.Assets[0].Id
                    == firstContextAsset.Id,
                "Single-image Generation Group creation is not semantically reachable.");

            var singlePublication =
                await shell.CreatePublicationFromSelectionAsync(
                    new CreativePublicationDialogResult(
                        singleWork.Id,
                        "Pixiv",
                        "@single",
                        "Single Asset Publication",
                        string.Empty,
                        string.Empty,
                        new DateTimeOffset(
                            2026,
                            10,
                            3,
                            0,
                            0,
                            0,
                            TimeSpan.Zero),
                        "single-acceptance",
                        "https://example.invalid/single",
                        "{}",
                        new[]
                        {
                            firstContextAsset.Id
                        }));
            Require(
                singlePublication is not null
                && singlePublication.Assets.Count == 1
                && singlePublication.Assets[0].AssetId
                    == firstContextAsset.Id,
                "Single-image Publication creation is not semantically reachable.");

            shell.GridViewer.SelectAsset(1);
            Dispatcher.UIThread.RunJobs();
            var expandedSingleWork =
                await shell.AddSelectionToExistingWorkAsync(
                    singleWork.Id);
            var expandedSingleGroup =
                await shell
                    .AddSelectionToExistingGenerationGroupAsync(
                        singleGroup!.Id);
            Require(
                expandedSingleWork is not null
                && expandedSingleWork.Assets
                    .Select(
                        static asset =>
                            asset.Id)
                    .SequenceEqual(
                        new[]
                        {
                            firstContextAsset.Id,
                            secondCreativeAsset.Id
                        })
                && expandedSingleGroup is not null
                && expandedSingleGroup.Assets
                    .Select(
                        static asset =>
                            asset.Id)
                    .SequenceEqual(
                        new[]
                        {
                            firstContextAsset.Id,
                            secondCreativeAsset.Id
                        }),
                "Existing Work/Generation Group maintenance did not append the selected asset while preserving membership order.");

            var editedQueryPage =
                await shellRuntime.LibraryService.GetAssetPageAsync(
                    shellRuntime.Library.Id,
                    new AssetQuery(
                        SearchText: "metadata-editor-search-token",
                        RequiredTags: ["edited-tag"],
                        MinRating: 3,
                        MaxRating: 3,
                        Favorite: false,
                        StatusLabel: "reviewed",
                        ColorLabel: "green"),
                    limit: 10);
            Require(
                editedQueryPage.Items.Count == 1
                && editedQueryPage.Items[0].Id
                    == firstContextAsset.Id,
                "Metadata editor save was not immediately visible to composed search/filter queries.");

            // Explicit Inspector closure must return keyboard focus to
            // the selected thumbnail, not merely to the grid container.
            // Exercise the real close command after focusing an Inspector
            // tab so this catches the full cross-surface focus transition.
            var inspectorReturnIndex =
                shell.GridViewer.SelectedAssetIndex;
            var inspectorCloseButton =
                shell.ContextDetail.GetVisualDescendants()
                    .OfType<Button>()
                    .FirstOrDefault(button =>
                        string.Equals(
                            AutomationProperties.GetName(button),
                            "詳細を閉じる",
                            StringComparison.Ordinal));
            Require(
                inspectorReturnIndex >= 0
                && inspectorCloseButton is not null
                && inspectorKeyboardTabs[0].Focus(),
                "Inspector close keyboard smoke could not establish its invoking asset or tab focus.");
            inspectorCloseButton!.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            for (var focusAttempt = 0;
                 focusAttempt < 30
                 && !shell.IsAssetFocusedForSmoke(inspectorReturnIndex);
                 focusAttempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }
            Require(
                !shell.IsContextDetailVisible
                && shell.IsAssetFocusedForSmoke(inspectorReturnIndex),
                "Closing Inspector did not restore focus to the selected, virtualization-aware asset tile.");

            // Real keyboard entry must transfer focus into the live,
            // current Inspector tab; pointer/programmatic entry still
            // preserves caller focus. This complements the explicit-close
            // thumbnail focus restoration above.
            var keyboardInspectorEntry = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.I
            };
            shell.RaiseEvent(keyboardInspectorEntry);
            for (var inspectorFocusAttempt = 0;
                 inspectorFocusAttempt < 30
                 && !shell.ContextDetail.IsSelectedTabFocusedForSmoke;
                 inspectorFocusAttempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }
            Require(
                keyboardInspectorEntry.Handled
                && shell.IsContextDetailVisible
                && shell.ContextDetail.IsSelectedTabFocusedForSmoke
                && shell.GridViewer.SelectedAssetIndex
                    == inspectorReturnIndex,
                "Gallery I shortcut did not enter the active Inspector tab or changed selection.");
            shell.HideContextDetail(
                restoreSelectedAssetFocus: true);
            Dispatcher.UIThread.RunJobs();
            Require(
                !shell.IsContextDetailVisible
                && shell.IsAssetFocusedForSmoke(inspectorReturnIndex),
                "Keyboard-opened Inspector did not restore the invoking Gallery asset on close.");

            // Automatic/query-driven hides must keep their existing
            // grid-container fallback instead of focusing a stale tile.
            await shell.ShowContextDetailAsync();
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.IsContextDetailVisible
                && inspectorKeyboardTabs[0].Focus(),
                "Inspector did not reopen with a focusable tab for automatic-hide smoke.");
            shell.HideContextDetail();
            Dispatcher.UIThread.RunJobs();
            Require(
                !shell.IsContextDetailVisible
                && shell.GridViewer.IsFocused,
                "Automatic Inspector dismissal unexpectedly stole selected-tile focus instead of keeping grid fallback.");

            await shell.OpenFocusedViewAsync(0);
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.IsFocusedViewVisible
                && shell.DetailViewer.SelectedAssetIndex == 0
                && shell.DetailViewer.LoadState
                    == ViewerDetailLoadState.PreviewReady
                && DetailImageHasSource(
                    shell.DetailViewer),
                "Focused viewer reached PreviewReady while its actual Image.Source was null.");


            // The shell fallback is also used when a focused surface is not
            // mounted in MainWindow. It must never steal modified Escape.
            foreach (var modifiers in new[]
                     {
                         KeyModifiers.Control,
                         KeyModifiers.Shift,
                         KeyModifiers.Alt
                     })
            {
                var modifiedFallbackEscape =
                    new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.Escape,
                        KeyModifiers = modifiers
                    };
                shell.RaiseEvent(modifiedFallbackEscape);
                Dispatcher.UIThread.RunJobs();
                Require(
                    !modifiedFallbackEscape.Handled
                    && shell.IsFocusedViewVisible,
                    $"Focused Viewer shell fallback intercepted {modifiers}+Escape.");
            }

            var fallbackPlainEscape =
                new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape
                };
            shell.RaiseEvent(fallbackPlainEscape);
            Dispatcher.UIThread.RunJobs();
            Require(
                fallbackPlainEscape.Handled,
                "Focused Viewer shell fallback did not handle plain Escape.");
            Require(
                !shell.IsFocusedViewVisible,
                "Focused viewer did not return to the browse workspace.");

            await shell.DetailViewer.SelectAsync(0);
            Dispatcher.UIThread.RunJobs();

            Require(
                shell.DetailViewer.LoadState
                    == ViewerDetailLoadState.PreviewReady
                && DetailImageHasSource(
                    shell.DetailViewer),
                $"Real App shell Detail preview did not populate Image.Source: state={shell.DetailViewer.LoadState}.");

            await shell.DetailViewer.ActualSizeAsync();
            Dispatcher.UIThread.RunJobs();

            Require(
                shell.DetailViewer.IsOriginal,
                "Real App shell 1:1 path did not promote to the full-resolution original.");

            await shell.DetailViewer.ZoomByAsync(1.25);
            Require(
                shell.DetailViewer.Zoom > 1,
                "Real App shell zoom command did not update the production Detail control.");

            shell.DetailViewer.PanBy(24, 16);
            Require(
                shell.DetailViewer.PanOffset.X >= 0
                && shell.DetailViewer.PanOffset.Y >= 0,
                "Real App shell pan produced an invalid scroll offset.");

            shell.DetailViewer.Fit();
            Require(
                shell.DetailViewer.SelectedAssetIndex == 0,
                "Real App shell lost Detail selection during Fit.");

            await shell.DetailViewer.SelectAsync(1);
            Require(
                shell.DetailViewer.SelectedAssetIndex == 1,
                "Real App shell did not move to the next asset.");

            await shell.DetailViewer.ActualSizeAsync();
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.DetailViewer.IsOriginal,
                "Real App shell did not admit the next original after compositor-safe release.");

            await shell.DetailViewer.SelectAsync(0);
            await shell.DetailViewer.ActualSizeAsync();
            Dispatcher.UIThread.RunJobs();
            Require(
                shell.DetailViewer.SelectedAssetIndex == 0
                && shell.DetailViewer.IsOriginal,
                "Real App shell did not move back and re-admit an original through the composition release contract.");

            shell.SetBrowseLayout(
                new BrowsePreferences(
                    BrowseViewMode.List,
                    2,
                    AssetSortOrder.ModifiedNewest));
            Dispatcher.UIThread.RunJobs();

            Require(
                shell.GridViewer.LayoutMode
                    == ViewerLayoutMode.List
                && shell.GridViewer.DensityLevel == 2
                && shell.GridViewer.Columns == 1,
                "List browse mode did not preserve single-column virtualization.");

            shell.SetBrowseLayout(
                new BrowsePreferences(
                    BrowseViewMode.Grid,
                    0,
                    AssetSortOrder.ModifiedNewest));
            Dispatcher.UIThread.RunJobs();

            Require(
                shell.GridViewer.LayoutMode
                    == ViewerLayoutMode.Grid
                && shell.GridViewer.DensityLevel == 0
                && shell.GridViewer.Columns >= 1,
                "Density/view-mode switch did not reuse the active Viewer session.");

            var navigationAsset =
                await shellRuntime.ViewerSession.GetAssetAsync(0);
            await shellRuntime.LibraryService.SetUserMetadataAsync(
                shellRuntime.Library.Id,
                navigationAsset.Id,
                new AssetUserMetadataUpdate(
                    Rating: 4,
                    Favorite: true,
                    Notes: "browse-search-token",
                    StatusLabel: "reviewed",
                    ColorLabel: "blue",
                    Tags: ["navigation-smoke"]));

            window.Close();
            Dispatcher.UIThread.RunJobs();
            await shell.DetachAsync();

            await shellRuntime.ApplyQueryAsync(
                new AssetQuery(
                    RequiredTags: ["navigation-smoke"]));
            Require(
                shellRuntime.AssetCount == 1
                && shellRuntime.CurrentQuery?.RequiredTags is { Count: 1 },
                "CoreViewerRuntime did not apply the navigation tag query in place.");

            var filteredAsset =
                await shellRuntime.ViewerSession.GetAssetAsync(0);
            Require(
                filteredAsset.Id == navigationAsset.Id,
                "Filtered Viewer session did not expose the tagged asset.");

            await shellRuntime.ApplyQueryAsync(
                new AssetQuery(
                    SearchText: "browse",
                    RequiredTags: ["navigation-smoke"],
                    MinRating: 4,
                    Favorite: true,
                    StatusLabel: "reviewed",
                    ColorLabel: "blue"));
            Require(
                shellRuntime.AssetCount == 1,
                "Composed browse search/filter query did not flow through the Viewer runtime.");

            foreach (var sortOrder in new[]
                     {
                         AssetSortOrder.ModifiedNewest,
                         AssetSortOrder.ModifiedOldest,
                         AssetSortOrder.FileNameAscending,
                         AssetSortOrder.FileNameDescending,
                         AssetSortOrder.CreatedNewest,
                         AssetSortOrder.CreatedOldest,
                         AssetSortOrder.FileSizeLargest,
                         AssetSortOrder.FileSizeSmallest,
                         AssetSortOrder.RatingHighest,
                         AssetSortOrder.RatingLowest,
                         AssetSortOrder.StatusAscending,
                         AssetSortOrder.StatusDescending
                     })
            {
                await shellRuntime.ApplyQueryAsync(
                    new AssetQuery(
                        SortOrder: sortOrder));

                var firstSorted =
                    await shellRuntime.ViewerSession
                        .GetAssetAsync(0);
                var secondSorted =
                    await shellRuntime.ViewerSession
                        .GetAssetAsync(1);

                var sortedCorrectly =
                    sortOrder switch
                    {
                        AssetSortOrder.ModifiedNewest =>
                            firstSorted.ModifiedAtUtcTicks
                                >= secondSorted.ModifiedAtUtcTicks,
                        AssetSortOrder.ModifiedOldest =>
                            firstSorted.ModifiedAtUtcTicks
                                <= secondSorted.ModifiedAtUtcTicks,
                        AssetSortOrder.FileNameAscending =>
                            StringComparer.OrdinalIgnoreCase.Compare(
                                firstSorted.DisplayName,
                                secondSorted.DisplayName) <= 0,
                        AssetSortOrder.FileNameDescending =>
                            StringComparer.OrdinalIgnoreCase.Compare(
                                firstSorted.DisplayName,
                                secondSorted.DisplayName) >= 0,
                        AssetSortOrder.CreatedNewest =>
                            (firstSorted.CreatedAtUtcTicks ?? long.MinValue)
                                >= (secondSorted.CreatedAtUtcTicks ?? long.MinValue),
                        AssetSortOrder.CreatedOldest =>
                            (firstSorted.CreatedAtUtcTicks ?? long.MinValue)
                                <= (secondSorted.CreatedAtUtcTicks ?? long.MinValue),
                        AssetSortOrder.FileSizeLargest =>
                            firstSorted.FileSize
                                >= secondSorted.FileSize,
                        AssetSortOrder.FileSizeSmallest =>
                            firstSorted.FileSize
                                <= secondSorted.FileSize,
                        AssetSortOrder.RatingHighest =>
                            (firstSorted.Rating ?? 0)
                                >= (secondSorted.Rating ?? 0),
                        AssetSortOrder.RatingLowest =>
                            (firstSorted.Rating ?? 0)
                                <= (secondSorted.Rating ?? 0),
                        AssetSortOrder.StatusAscending =>
                            StringComparer.OrdinalIgnoreCase.Compare(
                                firstSorted.StatusLabel ?? string.Empty,
                                secondSorted.StatusLabel ?? string.Empty) <= 0,
                        AssetSortOrder.StatusDescending =>
                            StringComparer.OrdinalIgnoreCase.Compare(
                                firstSorted.StatusLabel ?? string.Empty,
                                secondSorted.StatusLabel ?? string.Empty) >= 0,
                        _ => false
                    };

                Require(
                    sortedCorrectly,
                    $"Viewer keyset paging did not honor browse sort {sortOrder}.");
            }

            await shellRuntime.ApplyQueryAsync(null);
            Require(
                shellRuntime.AssetCount == 2
                && shellRuntime.CurrentQuery is null,
                "CoreViewerRuntime did not clear the browse query.");

            await shellRuntime.DisposeAsync();
            Dispatcher.UIThread.RunJobs();

            return 0;
        },
        CancellationToken.None);

    Console.WriteLine(
        "App shell smoke: browse / contextual detail / focused viewer / multi-selection / Detail / shutdown OK");

    Require(
        Math.Abs(
            WindowsTextScale.NormalizeRegistryValue(100)
            - 1.0) < 0.001
        && Math.Abs(
            WindowsTextScale.NormalizeRegistryValue(125)
            - 1.25) < 0.001
        && Math.Abs(
            WindowsTextScale.NormalizeRegistryValue(150)
            - 1.5) < 0.001
        && Math.Abs(
            WindowsTextScale.NormalizeRegistryValue(200)
            - 2.0) < 0.001
        && Math.Abs(
            WindowsTextScale.NormalizeRegistryValue(225)
            - 2.25) < 0.001,
        "Windows registry text-scale percentages were not normalized across the 100/125/150/200/225% product matrix.");

    var previousTextScaleEnvironment =
        Environment.GetEnvironmentVariable(
            "LUMINE_TEXT_SCALE");
    try
    {
        Environment.SetEnvironmentVariable(
            "LUMINE_TEXT_SCALE",
            "2.25");
        Require(
            Math.Abs(
                WindowsTextScale.Resolve()
                - 2.25) < 0.001,
            "Windows text-scale bridge did not accept the 225% accessibility override.");
    }
    finally
    {
        Environment.SetEnvironmentVariable(
            "LUMINE_TEXT_SCALE",
            previousTextScaleEnvironment);
    }

    var baselineTextScale =
        LumineVisualMetrics.TextScaleFactor;

    for (var iteration = 0;
         iteration < 3;
         iteration++)
    {
        var repeatedLibraryRoot =
            Path.Combine(
                root,
                $"repeated-library-{iteration}");
        var repeatedDataRoot =
            Path.Combine(
                root,
                $"repeated-data-{iteration}");
        var repeatedPaths =
            AppDataPaths.FromRoot(
                repeatedDataRoot);
        var repeatedEmptyLibraryRoot =
            Path.Combine(
                root,
                $"repeated-empty-library-{iteration}");
        Directory.CreateDirectory(
            repeatedEmptyLibraryRoot);

        if (iteration == 0)
        {
            var repeatedSettings =
                new AppSettingsStore(
                    repeatedPaths.SettingsPath);
            await repeatedSettings.SaveAsync(
                new AppSettingsDocument
                {
                    ResourcePolicy =
                        new ResourcePolicySettings
                        {
                            ThumbnailQueueCapacity = 19,
                            ThumbnailCacheByteLimit =
                                128L * 1024 * 1024,
                            EncodedThumbnailMemoryByteLimit =
                                512L * 1024 * 1024
                        }
                });
        }

        Directory.CreateDirectory(
            repeatedLibraryRoot);
        WriteBmp24(
            Path.Combine(
                repeatedLibraryRoot,
                "first.bmp"),
            width: 2000,
            height: 1400);
        WriteBmp24(
            Path.Combine(
                repeatedLibraryRoot,
                "second.bmp"),
            width: 1280,
            height: 900);

        // Product evidence requires deterministic 100% and 225%
        // text-scale runs regardless of the runner's inherited setting.
        // Use the same override WindowsTextScale.Resolve() consumes so any
        // theme re-application inside the headless UI session preserves the
        // requested scale instead of silently resetting it to the host value.
        var iterationTextScale =
            iteration == 2
                ? 2.25
                : 1.0;
        Environment.SetEnvironmentVariable(
            "LUMINE_TEXT_SCALE",
            iterationTextScale.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
        LumineVisualMetrics.ConfigureTextScaleFactor(
            iterationTextScale);

        await using (var appHost =
                     await AppHost.StartAsync(
                         repeatedPaths))
        {
            await headless.Dispatch(
                async () =>
                {
                    if (iteration == 0)
                    {
                        var restoreTextScale =
                            LumineVisualMetrics.TextScaleFactor;
                        foreach (var scale in
                                 AppSmokeExpected.RenderScaleFactors)
                        {
                            LumineVisualMetrics.ConfigureTextScaleFactor(
                                scale);
                            App.RefreshScaledProductResources(
                                Application.Current
                                ?? throw new InvalidOperationException(
                                    "Design-system smoke has no current Avalonia application."));

                            var primary =
                                LumineDesign.ConfigurePrimaryButton(
                                    new Button
                                    {
                                        Content = "主操作"
                                    });
                            var secondary =
                                LumineDesign.ConfigureSecondaryButton(
                                    new Button
                                    {
                                        Content = "副操作"
                                    });
                            var tertiary =
                                LumineDesign.ConfigureTertiaryButton(
                                    new Button
                                    {
                                        Content = "補助リンク"
                                    });
                            var danger =
                                LumineDesign.ConfigureDangerButton(
                                    new Button
                                    {
                                        Content = "削除"
                                    });
                            var icon =
                                LumineDesign.ConfigureIconButton(
                                    new Button
                                    {
                                        Content =
                                            LumineDesign.CreateStrokeIcon(
                                                LumineDesign.SettingsIconPath,
                                                18)
                                    },
                                    "設定");
                            var primaryIcon =
                                LumineDesign.ConfigureIconButton(
                                    new Button
                                    {
                                        Content =
                                            LumineDesign.CreateStrokeIcon(
                                                LumineDesign.PlusIconPath,
                                                18)
                                    },
                                    "追加",
                                    primary: true);
                            var input =
                                LumineDesign.ConfigureTextBox(
                                    new TextBox
                                    {
                                        Text = "検索キーワード"
                                    });
                            var combo =
                                LumineDesign.ConfigureComboBox(
                                    new ComboBox
                                    {
                                        ItemsSource =
                                            AppSmokeExpected.SampleSortLabels,
                                        SelectedIndex = 0
                                    });
                            var check =
                                LumineDesign.ConfigureCheckBox(
                                    new CheckBox
                                    {
                                        Content =
                                            "表示用サムネイルを再利用する",
                                        IsChecked = true
                                    });

                            Require(
                                primary.Classes.Contains(
                                    "lumine-primary")
                                && secondary.Classes.Contains(
                                    "lumine-secondary")
                                && danger.Classes.Contains(
                                    "lumine-danger")
                                && tertiary.Classes.Contains(
                                    "lumine-tertiary")
                                && icon.Classes.Contains(
                                    "lumine-icon")
                                && primaryIcon.Classes.Contains(
                                    "lumine-primary")
                                && primaryIcon.Classes.Contains(
                                    "lumine-icon")
                                && input.Classes.Contains(
                                    "lumine-input")
                                && combo.Classes.Contains(
                                    "lumine-combo")
                                && check.Classes.Contains(
                                    "lumine-check")
                                && secondary.Resources.Count == 0
                                && danger.Resources.Count == 0,
                                $"Design-system semantic classes regressed or common appearance leaked back into per-control resources at {scale:P0}.");

                            var actions =
                                new WrapPanel();
                            foreach (var control in
                                     new Control[]
                                     {
                                         primary,
                                         secondary,
                                         tertiary,
                                         danger,
                                         icon,
                                         primaryIcon
                                     })
                            {
                                control.Margin =
                                    new Thickness(
                                        0,
                                        0,
                                        LumineDesign.Space8,
                                        LumineDesign.Space8);
                                actions.Children.Add(control);
                            }

                            var specimenContent =
                                new StackPanel
                                {
                                    Spacing =
                                        LumineDesign.Space12,
                                    MaxWidth = 760
                                };
                            specimenContent.Children.Add(
                                new TextBlock
                                {
                                    Text =
                                        $"Lumine UI {scale:P0}",
                                    FontSize =
                                        LumineDesign.EmphasisFontSize,
                                    FontWeight =
                                        FontWeight.Bold,
                                    Foreground =
                                        LumineDesign.Foreground,
                                    TextWrapping =
                                        TextWrapping.Wrap
                                });
                            specimenContent.Children.Add(
                                new TextBlock
                                {
                                    Text =
                                        "主要操作・補助操作・破壊的操作・フォーム・長い日本語説明が同じ階層と余白規則で読めることを確認します。",
                                    FontSize =
                                        LumineDesign.BodyFontSize,
                                    Foreground =
                                        LumineDesign.Foreground,
                                    TextWrapping =
                                        TextWrapping.Wrap,
                                    LineHeight =
                                        LumineDesign.BodyLineHeight
                                });
                            specimenContent.Children.Add(actions);
                            specimenContent.Children.Add(input);
                            specimenContent.Children.Add(combo);
                            specimenContent.Children.Add(check);
                            specimenContent.Children.Add(
                                new TextBlock
                                {
                                    Text =
                                        "補足情報は本文より弱く、ただし読み取れるコントラストを維持します。",
                                    FontSize =
                                        LumineDesign.CaptionFontSize,
                                    Foreground =
                                        LumineDesign.MutedForeground,
                                    TextWrapping =
                                        TextWrapping.Wrap
                                });

                            var specimen =
                                new Window
                                {
                                    Width = 900,
                                    Height = 600,
                                    Background =
                                        LumineDesign.Background,
                                    Content =
                                        new ScrollViewer
                                        {
                                            Padding =
                                                new Thickness(
                                                    LumineDesign.PageGutter),
                                            Content =
                                                specimenContent
                                        }
                                };
                            specimen.Show();
                            Dispatcher.UIThread.RunJobs();

                            // Mounted controls: icon-only commands
                            // share a centered, un-stretched 24-DIP
                            // drawing frame at every Windows text scale.
                            foreach (var glyphButton in new[]
                                     { icon, primaryIcon })
                            {
                                var glyph = glyphButton.Content as Viewbox;
                                var frame = glyph?.Child as Canvas;
                                var ink = frame?.Children
                                    .OfType<Avalonia.Controls.Shapes.Path>()
                                    .SingleOrDefault();
                                var glyphOrigin = glyph?.TranslatePoint(
                                    new Point(0, 0), glyphButton);
                                Require(
                                    glyph is not null
                                    && frame is not null
                                    && ink is not null
                                    && ink.Stretch == Stretch.None
                                    && Math.Abs(frame.Width - 24) < 0.01
                                    && Math.Abs(frame.Height - 24) < 0.01
                                    && glyphOrigin is { } origin
                                    && Math.Abs(
                                        origin.X + glyph.Bounds.Width / 2
                                        - glyphButton.Bounds.Width / 2) < 1.5
                                    && Math.Abs(
                                        origin.Y + glyph.Bounds.Height / 2
                                        - glyphButton.Bounds.Height / 2) < 1.5
                                    && glyphButton.Padding
                                        == new Thickness(0),
                                    $"Mounted icon-button glyph/frame is off center at {scale:P0}: {AutomationProperties.GetName(glyphButton)}.");
                            }

                            Require(
                                primary.BorderThickness == new Thickness(1)
                                && secondary.BorderThickness
                                    == new Thickness(1)
                                && tertiary.BorderThickness
                                    == new Thickness(1)
                                && danger.BorderThickness
                                    == new Thickness(1)
                                && icon.BorderThickness
                                    == new Thickness(1)
                                && primaryIcon.BorderThickness
                                    == new Thickness(1)
                                && secondary.Background
                                    is ISolidColorBrush secondaryBrush
                                && secondaryBrush.Color
                                    == LumineDesign.ControlSurfaceColor
                                && input.BorderThickness
                                    == new Thickness(1)
                                && input.BorderBrush
                                    is ISolidColorBrush inputBorder
                                && inputBorder.Color.A == 0
                                && combo.BorderThickness
                                    == new Thickness(1)
                                && combo.BorderBrush
                                    is ISolidColorBrush comboBorder
                                && comboBorder.Color.A == 0
                                && Math.Abs(
                                    primary.MinHeight
                                    - LumineDesign.CompactControlHeight) < 0.001
                                && Math.Abs(
                                    primary.FontSize
                                    - LumineDesign.CaptionFontSize) < 0.001
                                && Math.Abs(
                                    input.FontSize
                                    - LumineDesign.BodyFontSize) < 0.001
                                && Math.Abs(
                                    combo.FontSize
                                    - LumineDesign.CaptionFontSize) < 0.001
                                && Math.Abs(
                                    input.Padding.Left
                                    - LumineDesign.Space12) < 0.001,
                                $"Shared Lumine XAML styles did not resolve to the expected quiet, scale-aware resting geometry at {scale:P0}.");

                            var clipped =
                                specimen
                                    .GetVisualDescendants()
                                    .OfType<TextBlock>()
                                    .FirstOrDefault(
                                        block =>
                                            block.IsEffectivelyVisible
                                            && !string.IsNullOrWhiteSpace(
                                                block.Text)
                                            && block.Bounds.Height > 0
                                            && block.Bounds.Height + 0.5
                                                < block.FontSize);
                            Require(
                                clipped is null,
                                $"Design-system specimen clipped visible text at {scale:P0}: '{clipped?.Text}'.");

                            CaptureVisualEvidence(
                                specimen,
                                $"design-system-scale-{scale * 100:N0}");

                            // Focus is a product-wide keyboard affordance,
                            // not only a secondary-button feature. All
                            // semantic roles reserve a transparent 1-DIP
                            // border at rest so the ring never reflows
                            // Japanese labels even at 225% text.
                            var focusButtons =
                                new[]
                                {
                                    primary,
                                    secondary,
                                    tertiary,
                                    danger,
                                    icon,
                                    primaryIcon
                                };
                            var restingBounds =
                                focusButtons
                                    .Select(button => button.Bounds)
                                    .ToArray();
                            for (var focusIndex = 0;
                                 focusIndex < focusButtons.Length;
                                 focusIndex++)
                            {
                                var focusedButton =
                                    focusButtons[focusIndex];
                                Require(
                                    focusedButton.Focus(),
                                    $"Semantic button {focusIndex} could not receive keyboard focus at {scale:P0}.");
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    focusedButton.IsFocused
                                    && focusedButton.BorderThickness
                                        == new Thickness(1)
                                    && focusedButton.BorderBrush
                                        is ISolidColorBrush activeRing
                                    && activeRing.Color
                                        == LumineDesign.FocusColor
                                    && focusButtons
                                        .Select(button => button.Bounds)
                                        .Zip(
                                            restingBounds,
                                            (actual, baseline) =>
                                                Math.Abs(actual.X - baseline.X) < 0.5
                                                && Math.Abs(actual.Y - baseline.Y) < 0.5
                                                && Math.Abs(actual.Width - baseline.Width) < 0.5
                                                && Math.Abs(actual.Height - baseline.Height) < 0.5)
                                        .All(static stable => stable),
                                    $"Semantic button {focusIndex} lost visible focus or changed action geometry at {scale:P0}.");
                            }

                            if (scale is 1.0 or 2.25)
                            {
                                // Capture the real primary action's ring,
                                // not merely a synthetic style declaration.
                                Require(
                                    primary.Focus(),
                                    $"Primary focus screenshot was not keyboard reachable at {scale:P0}.");
                                Dispatcher.UIThread.RunJobs();
                                CaptureVisualEvidence(
                                    specimen,
                                    $"design-system-focus-{scale * 100:N0}");
                            }

                            specimen.Close();
                            Dispatcher.UIThread.RunJobs();
                        }

                        LumineVisualMetrics.ConfigureTextScaleFactor(
                            restoreTextScale);
                        App.RefreshScaledProductResources(
                            Application.Current
                            ?? throw new InvalidOperationException(
                                "Design-system smoke has no current Avalonia application."));
                    }

                    var window =
                        new MainWindow(
                            repeatedPaths,
                            appHost.ResourcePolicy,
                            appHost);
                    window.Show();
                    Dispatcher.UIThread.RunJobs();

                    Require(
                        string.Equals(
                            window.Title,
                            "Lumine",
                            StringComparison.Ordinal)
                        && window.Icon is not null,
                        "MainWindow did not expose Lumine product branding in native Window chrome.");
                    Require(
                        MainWindow.ProductNavigationLabels.SequenceEqual(
                        [
                            "ライブラリ",
                            "フォルダー",
                            "タグ",
                            "公開履歴",
                            "設定"
                        ])
                        && LumineDesign.NavigationWidth < 100,
                        "Branded shell navigation contract drifted from the compact v1 product hierarchy.");

                    var navigationPinnedBeforeRailSmoke =
                        window.IsNavigationPinnedForSmoke;
                    window.SetNavigationPinnedForSmoke(
                        false);
                    Dispatcher.UIThread.RunJobs();

                    var libraryDestination =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .First(
                                button =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            button),
                                        "ライブラリ",
                                        StringComparison.Ordinal)
                                    && button.Classes.Contains(
                                        "lumine-nav-item")
                                    && button.Classes.Contains(
                                        "rail"));
                    var railGlyph =
                        libraryDestination.GetVisualDescendants()
                            .OfType<Viewbox>()
                            .FirstOrDefault();
                    var railFrame = railGlyph?.Child as Canvas;
                    Require(
                        railFrame is not null
                        && Math.Abs(railFrame.Width - 24) < 0.01
                        && Math.Abs(railFrame.Height - 24) < 0.01
                        && railFrame.Children
                            .OfType<Avalonia.Controls.Shapes.Path>()
                            .Single().Stretch == Stretch.None,
                        "Compact navigation still stretches individual icon outlines rather than a unified 24-DIP frame.");

                    Require(
                        window.GetVisualDescendants()
                            .OfType<Border>()
                            .Count(divider =>
                                divider.IsEffectivelyVisible
                                && divider.Classes.Contains(
                                    "lumine-nav-rail-divider")) == 1,
                        "Compact rail did not preserve a single Browse/Publish group break.");

                    Require(
                        libraryDestination.Classes.Contains(
                            "lumine-nav-item")
                        && libraryDestination.Classes.Contains(
                            "rail")
                        && libraryDestination.Classes.Contains(
                            "selected")
                        && libraryDestination.Resources.Count == 0
                        && (libraryDestination.IsFocused
                            ? libraryDestination.BorderThickness
                                == new Thickness(1)
                                && libraryDestination.BorderBrush
                                    is ISolidColorBrush focusBorder
                                && focusBorder.Color
                                    == LumineDesign.FocusColor
                            : libraryDestination.BorderThickness
                                == new Thickness(1))
                        && libraryDestination.MinHeight <= 52.5
                        && !libraryDestination
                            .GetVisualDescendants()
                            .OfType<Border>()
                            .Any(
                                indicator =>
                                    Math.Abs(
                                        indicator.Width - 3) < 0.01
                                    && ReferenceEquals(
                                        indicator.Background,
                                        LumineDesign.Accent)),
                        $"Selected global navigation regressed from the shared quiet sidebar selection treatment, focus ring contract, or restored the old accent stripe. focused={libraryDestination.IsFocused}, border={libraryDestination.BorderThickness}, resources={libraryDestination.Resources.Count}");

                    var destinationBoundsBeforeFocus =
                        libraryDestination.Bounds;
                    Require(
                        libraryDestination.Focus(),
                        "Compact navigation first destination was not focusable.");
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        libraryDestination.BorderThickness == new Thickness(1)
                        && libraryDestination.BorderBrush
                            is ISolidColorBrush focusedNavBrush
                        && focusedNavBrush.Color == LumineDesign.FocusColor
                        && libraryDestination.Bounds == destinationBoundsBeforeFocus,
                        "Sidebar focus ring changed its navigation target geometry or lost the shared focus color.");
                    foreach (var (key, modifiers) in new[]
                             {
                                 (Key.Down, KeyModifiers.Control),
                                 (Key.Home, KeyModifiers.Shift),
                                 (Key.End, KeyModifiers.Alt),
                                 (Key.Up, KeyModifiers.Control | KeyModifiers.Shift)
                             })
                    {
                        var modified = new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = key,
                            KeyModifiers = modifiers
                        };
                        libraryDestination.RaiseEvent(modified);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            !modified.Handled && libraryDestination.IsFocused,
                            $"Compact navigation hijacked {modifiers}+{key}.");
                    }
                    var prehandledRail = new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.Down,
                        Handled = true
                    };
                    libraryDestination.RaiseEvent(prehandledRail);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        libraryDestination.IsFocused,
                        "Compact navigation processed a previously handled key.");
                    foreach (var key in new[] { Key.Up, Key.Home })
                    {
                        var edge = new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = key
                        };
                        libraryDestination.RaiseEvent(edge);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            edge.Handled && libraryDestination.IsFocused,
                            $"Compact navigation leaked first-item {key}.");
                    }

                    libraryDestination.RaiseEvent(
                        new KeyEventArgs
                        {
                            RoutedEvent =
                                InputElement.KeyDownEvent,
                            Key = Key.Down
                        });
                    Dispatcher.UIThread.RunJobs();
                    var folderDestination =
                        window.FocusManager.GetFocusedElement()
                            as Button;
                    Require(
                        folderDestination is not null
                        && string.Equals(
                            AutomationProperties.GetName(
                                folderDestination),
                            "フォルダー",
                            StringComparison.Ordinal),
                        "Global navigation Down Arrow did not follow visual destination order.");

                    folderDestination!.RaiseEvent(
                        new KeyEventArgs
                        {
                            RoutedEvent =
                                InputElement.KeyDownEvent,
                            Key = Key.End
                        });
                    Dispatcher.UIThread.RunJobs();
                    var settingsDestination =
                        window.FocusManager.GetFocusedElement()
                            as Button;
                    Require(
                        settingsDestination is not null
                        && string.Equals(
                            AutomationProperties.GetName(
                                settingsDestination),
                            "設定",
                            StringComparison.Ordinal),
                        "Global navigation End key did not reach the final Settings destination.");

                    foreach (var key in new[] { Key.Down, Key.End })
                    {
                        var edge = new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = key
                        };
                        settingsDestination!.RaiseEvent(edge);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            edge.Handled && settingsDestination.IsFocused,
                            $"Compact navigation leaked last-item {key}.");
                    }
                    settingsDestination!.RaiseEvent(
                        new KeyEventArgs
                        {
                            RoutedEvent =
                                InputElement.KeyDownEvent,
                            Key = Key.Home
                        });
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        ReferenceEquals(
                            window.FocusManager.GetFocusedElement(),
                            libraryDestination),
                        "Global navigation Home key did not return to the first destination.");

                    // Activating a destination rebuilds the rail.
                    // Keyboard focus must follow the replacement button,
                    // not vanish with the detached original control.
                    Require(
                        folderDestination.Focus(),
                        "Compact Folder navigation command was not focusable.");
                    folderDestination.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    var selectedCompactFolder =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .Single(button =>
                                button.Classes.Contains("rail")
                                && button.Classes.Contains("lumine-nav-item")
                                && button.Classes.Contains("selected")
                                && AutomationProperties.GetName(button)
                                    == "フォルダー");
                    Require(
                        selectedCompactFolder.IsFocused
                        && !ReferenceEquals(
                            selectedCompactFolder,
                            folderDestination),
                        "Compact navigation lost keyboard focus after rebuilding Folder.");
                    var compactLibraryReturn =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .Single(button =>
                                button.Classes.Contains("rail")
                                && button.Classes.Contains("lumine-nav-item")
                                && AutomationProperties.GetName(button)
                                    == "ライブラリ");
                    Require(
                        compactLibraryReturn.Focus(),
                        "Compact Library return command was not focusable.");
                    compactLibraryReturn.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .Any(button =>
                                button.Classes.Contains("rail")
                                && button.Classes.Contains("selected")
                                && AutomationProperties.GetName(button)
                                    == "ライブラリ"
                                && button.IsFocused),
                        "Compact navigation lost keyboard focus after returning to Library.");

                    // Verify actual compact contextual navigation is
                    // dismissible from the keyboard and returns to a live
                    // rail destination, never the now-hidden close button.
                    var beforeOverlayWidth = window.Width;
                    var beforeOverlayHeight = window.Height;
                    window.Width = 900;
                    window.Height = 600;
                    Dispatcher.UIThread.RunJobs();
                    var compactFolderTrigger =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .Single(button =>
                                button.Classes.Contains("rail")
                                && AutomationProperties.GetName(button)
                                    == "フォルダー");
                    Require(
                        compactFolderTrigger.Focus(),
                        "Compact folder navigation could not focus.");
                    compactFolderTrigger.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    var overlayDismissButton =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .Single(button =>
                                button.IsEffectivelyVisible
                                && AutomationProperties.GetName(button)
                                    == "ナビゲーションを閉じる");
                    Require(
                        window.IsCompactNavigationLayout
                        && window.IsNavigationPaneOverlayForSmoke
                        && overlayDismissButton.Focus(),
                        "Compact contextual navigation was not a focusable overlay.");

                    foreach (var modifier in
                             new[] { KeyModifiers.Alt, KeyModifiers.Control })
                    {
                        var modifiedEscape = new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = Key.Escape,
                            KeyModifiers = modifier
                        };
                        overlayDismissButton.RaiseEvent(modifiedEscape);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            !modifiedEscape.Handled
                            && window.IsNavigationPaneOverlayForSmoke
                            && overlayDismissButton.IsFocused,
                            $"Contextual navigation intercepted {modifier}+Escape.");
                    }
                    var preHandledOverlayEscape = new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.Escape,
                        Handled = true
                    };
                    overlayDismissButton.RaiseEvent(preHandledOverlayEscape);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        window.IsNavigationPaneOverlayForSmoke
                        && overlayDismissButton.IsFocused,
                        "Contextual navigation processed pre-handled Escape.");

                    var overlayRailDestination =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .Single(button =>
                                button.Classes.Contains("rail")
                                && button.Classes.Contains("selected")
                                && AutomationProperties.GetName(button)
                                    == "フォルダー");
                    Require(
                        overlayRailDestination.Focus(),
                        "Rail control was not focusable outside the contextual overlay.");
                    var outsideEscape = new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.Escape
                    };
                    overlayRailDestination.RaiseEvent(outsideEscape);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        !outsideEscape.Handled
                        && window.IsNavigationPaneOverlayForSmoke,
                        "Escape outside contextual navigation dismissed its overlay.");

                    Require(
                        overlayDismissButton.Focus(),
                        "Contextual close button could not refocus.");
                    var overlayEscape = new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.Escape
                    };
                    overlayDismissButton.RaiseEvent(overlayEscape);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        overlayEscape.Handled
                        && !window.IsNavigationPaneVisibleForSmoke
                        && overlayRailDestination.IsFocused,
                        "Escape did not dismiss overlay and restore selected rail focus.");

                    overlayRailDestination.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    var reopenedOverlayClose =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .Single(button =>
                                button.IsEffectivelyVisible
                                && AutomationProperties.GetName(button)
                                    == "ナビゲーションを閉じる");
                    Require(
                        window.IsNavigationPaneOverlayForSmoke
                        && reopenedOverlayClose.Focus(),
                        "Compact navigation did not reopen for close-button smoke.");
                    reopenedOverlayClose.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        !window.IsNavigationPaneVisibleForSmoke
                        && window.GetVisualDescendants()
                            .OfType<Button>()
                            .Any(button =>
                                button.IsFocused
                                && button.Classes.Contains("rail")
                                && button.Classes.Contains("selected")
                                && AutomationProperties.GetName(button)
                                    == "フォルダー"),
                        "Contextual close button left focus on the hidden pane.");

                    // Compact navigation must also light-dismiss from an
                    // actual pointer press on the image/workspace side.
                    // A press within the navigation pane must not dismiss it.
                    var pointerFolderTrigger =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .Single(button =>
                                button.Classes.Contains("rail")
                                && AutomationProperties.GetName(button)
                                    == "フォルダー");
                    pointerFolderTrigger.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    var pointerNavigationPane =
                        window.GetVisualDescendants()
                            .OfType<Border>()
                            .Single(border =>
                                border.Classes.Contains("lumine-sidebar"));
                    var pointerPaneOrigin =
                        pointerNavigationPane.TranslatePoint(
                            new Point(0, 0),
                            window)
                        ?? throw new InvalidOperationException(
                            "Compact navigation did not map to the window for pointer light-dismiss smoke.");
                    Require(
                        window.IsNavigationPaneOverlayForSmoke,
                        "Compact navigation did not reopen for pointer light-dismiss smoke.");

                    var paneHeaderPoint = new Point(
                        pointerPaneOrigin.X + 16,
                        pointerPaneOrigin.Y + 16);
                    window.MouseDown(paneHeaderPoint, MouseButton.Left);
                    window.MouseUp(paneHeaderPoint, MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        window.IsNavigationPaneOverlayForSmoke,
                        "Pressing inside the compact navigation header light-dismissed its own pane.");

                    var workspaceClickPoint = new Point(
                        window.ClientSize.Width - 32,
                        window.ClientSize.Height - 32);
                    Require(
                        workspaceClickPoint.X
                            > pointerPaneOrigin.X
                            + pointerNavigationPane.Bounds.Width + 8,
                        "Compact navigation pointer smoke did not choose a point outside the pane.");
                    window.MouseDown(
                        workspaceClickPoint,
                        MouseButton.Left);
                    window.MouseUp(
                        workspaceClickPoint,
                        MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        !window.IsNavigationPaneVisibleForSmoke
                        && !window.IsNavigationPinnedForSmoke
                        && window.GetVisualDescendants()
                            .OfType<Button>()
                            .Any(button =>
                                button.IsEffectivelyVisible
                                && button.Classes.Contains("rail")
                                && button.Classes.Contains("selected")
                                && AutomationProperties.GetName(button)
                                    == "フォルダー"),
                        "Workspace click failed to light-dismiss compact navigation while preserving the selected destination.");

                    var railLibraryAfterDismiss =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .Single(button =>
                                button.Classes.Contains("rail")
                                && AutomationProperties.GetName(button)
                                    == "ライブラリ");
                    Require(
                        railLibraryAfterDismiss.Focus(),
                        "Rail Library return was not focusable.");
                    railLibraryAfterDismiss.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    window.Width = beforeOverlayWidth;
                    window.Height = beforeOverlayHeight;
                    window.SetNavigationPinnedForSmoke(
                        navigationPinnedBeforeRailSmoke);
                    Dispatcher.UIThread.RunJobs();

                    Require(
                        LumineDesign.InteractionNeutralColor
                            != LumineDesign.InteractionHoverColor
                        && LumineDesign.InteractionHoverColor
                            != LumineDesign.InteractionPressedColor
                        && LumineDesign.InteractionSelectedColor
                            != LumineDesign.InteractionSelectedHoverColor
                        && LumineDesign.InteractionFocusColor
                            != LumineDesign.InteractionSelectedColor
                        && LumineDesign.InteractionDangerHoverColor
                            != LumineDesign.InteractionDangerPressedColor
                        && ContrastRatio(
                            LumineDesign.InteractionFocusColor,
                            LumineDesign.BackgroundColor) >= 3.0,
                        "Lumine interaction-state tokens collapsed distinct hover/pressed/selected/focus semantics.");

                    var neutralStateButton =
                        LumineDesign.ConfigureSecondaryButton(
                            new Button());
                    var primaryStateButton =
                        LumineDesign.ConfigurePrimaryButton(
                            new Button());
                    var dangerStateButton =
                        LumineDesign.ConfigureDangerButton(
                            new Button());
                    var textStateControl =
                        LumineDesign.ConfigureTextBox(
                            new TextBox());
                    var comboStateControl =
                        LumineDesign.ConfigureComboBox(
                            new ComboBox());

                    Require(
                        Application.Current is { } currentApplication
                        && currentApplication.Styles
                            .OfType<LumineProductStyles>()
                            .Any()
                        && neutralStateButton.Classes.Contains(
                            "lumine-secondary")
                        && primaryStateButton.Classes.Contains(
                            "lumine-primary")
                        && dangerStateButton.Classes.Contains(
                            "lumine-danger")
                        && textStateControl.Classes.Contains(
                            "lumine-input")
                        && comboStateControl.Classes.Contains(
                            "lumine-combo")
                        && neutralStateButton.Resources.Count == 0
                        && primaryStateButton.Resources.Count == 0
                        && dangerStateButton.Resources.Count == 0,
                        "Representative controls are not driven by the shared Lumine product style layer.");

                    Require(
                        LumineDesign.Space2 < LumineDesign.Space4
                        && LumineDesign.Space4 < LumineDesign.Space6
                        && LumineDesign.Space6 < LumineDesign.Space8
                        && LumineDesign.Space8 < LumineDesign.Space12
                        && LumineDesign.Space12 < LumineDesign.Space16
                        && LumineDesign.Space16 < LumineDesign.Space24
                        && LumineDesign.PageGutter
                            == LumineDesign.Space24
                        && Application.Current?.Resources[
                            "Lumine.ControlHeight"]
                            is double controlHeight
                        && Math.Abs(
                            controlHeight
                            - LumineDesign.CompactControlHeight) < 0.001
                        && Application.Current?.Resources[
                            "Lumine.ControlRadius"]
                            is CornerRadius controlRadius
                        && controlRadius
                            == new CornerRadius(
                                LumineDesign.ControlRadius)
                        && Application.Current?.Resources[
                            "Lumine.AccentMuted"]
                            is IBrush
                        && Application.Current?.Resources[
                            "Lumine.InteractionSelected"]
                            is IBrush
                        && Application.Current?.Resources[
                            "Lumine.InteractionSelectedHover"]
                            is IBrush
                        && Application.Current?.Resources[
                            "Lumine.TagSwatchSize"]
                            is double tagSwatchSize
                        && tagSwatchSize >= 30
                        && tagSwatchSize <= 38
                        && Application.Current?.Resources[
                            "Lumine.TagSwatchDotSize"]
                            is double tagSwatchDotSize
                        && tagSwatchDotSize >= 18
                        && tagSwatchDotSize <= 24
                        && Application.Current?.Resources[
                            "Lumine.DialogTitleFontSize"]
                            is double dialogTitleFontSize
                        && dialogTitleFontSize
                            == LumineDesign.DialogTitleFontSize
                        && Application.Current?.Resources[
                            "Lumine.DialogSymbolSize"]
                            is double dialogSymbolSize
                        && dialogSymbolSize
                            is >= 36 and <= 48
                        && Application.Current?.Resources[
                            "Lumine.BodyLineHeight"]
                            is double bodyLineHeight
                        && bodyLineHeight
                            == LumineDesign.BodyLineHeight
                        && Application.Current?.Resources[
                            "Lumine.UiFont"]
                            is FontFamily,
                        "Canonical Lumine spacing/control metrics drifted or stopped flowing through the shared theme resources.");

                    Require(
                        ContrastRatio(
                            LumineDesign.DangerColor,
                            LumineDesign.BackgroundColor) >= 4.5
                        && ContrastRatio(
                            LumineDesign.DangerColor,
                            LumineDesign.SurfaceRaisedColor) >= 4.5
                        && ContrastRatio(
                            LumineDesign.WarningColor,
                            LumineDesign.BackgroundColor) >= 4.5
                        && ContrastRatio(
                            LumineDesign.WarningColor,
                            LumineDesign.SurfaceRaisedColor) >= 4.5
                        && ContrastRatio(
                            LumineDesign.BorderStrongColor,
                            LumineDesign.BackgroundColor) >= 3.0,
                        "Lumine semantic color tokens regressed below readable text/UI contrast.");
                    Require(
                        string.Equals(
                            window.ProductShellState,
                            "Welcome",
                            StringComparison.Ordinal),
                        $"Fresh MainWindow did not start in the branded Welcome state: {window.ProductShellState}.");

                    if (iteration == 2
                        && visualOutputDirectory is not null)
                    {
                        window.Width = 900;
                        window.Height = 600;
                        window.PresentRecoverableErrorForSmoke(
                            "選択した画像フォルダーを読み込めませんでした。フォルダーが移動・削除されていないか、アクセス権限が変更されていないかを確認してください。必要であれば別の画像フォルダーを選択できます。");
                        Dispatcher.UIThread.RunJobs();

                        var scaledErrorDetail =
                            window.GetVisualDescendants()
                                .OfType<Expander>()
                                .FirstOrDefault(
                                    expander =>
                                        string.Equals(
                                            expander.Header as string,
                                            "エラー詳細",
                                            StringComparison.Ordinal));
                        var scaledRetry =
                            window.GetVisualDescendants()
                                .OfType<Button>()
                                .FirstOrDefault(
                                    button =>
                                        string.Equals(
                                            button.Content as string,
                                            "もう一度開く",
                                            StringComparison.Ordinal));
                        var scaledChoose =
                            window.GetVisualDescendants()
                                .OfType<Button>()
                                .FirstOrDefault(
                                    button =>
                                        string.Equals(
                                            button.Content as string,
                                            "別の画像フォルダーを選ぶ",
                                            StringComparison.Ordinal));
                        static bool IsVisibleInsideWindow(
                            Control? control,
                            MainWindow owner)
                        {
                            if (control is null
                                || !control.IsEffectivelyVisible
                                || control.Bounds.Width <= 0
                                || control.Bounds.Height <= 0)
                            {
                                return false;
                            }

                            var origin =
                                control.TranslatePoint(
                                    new Point(0, 0),
                                    owner);
                            var minimumVisibleX =
                                owner.IsNavigationPaneOverlayForSmoke
                                    ? owner.NavigationPaneBounds.Right
                                    : 0;
                            return origin is { } point
                                && point.X >= minimumVisibleX - 0.5
                                && point.Y >= -0.5
                                && point.X + control.Bounds.Width
                                    <= owner.ClientSize.Width + 0.5
                                && point.Y + control.Bounds.Height
                                    <= owner.ClientSize.Height + 0.5;
                        }

                        CaptureVisualEvidence(
                            window,
                            "error-900x600-text225");

                        var retryOrigin =
                            scaledRetry?.TranslatePoint(
                                new Point(0, 0),
                                window);
                        var chooseOrigin =
                            scaledChoose?.TranslatePoint(
                                new Point(0, 0),
                                window);
                        Require(
                            scaledErrorDetail is
                                { IsExpanded: false }
                            && IsVisibleInsideWindow(
                                scaledRetry,
                                window)
                            && IsVisibleInsideWindow(
                                scaledChoose,
                                window)
                            && string.IsNullOrWhiteSpace(
                                window.StatusTextForSmoke),
                            $"225% / 900x600 recoverable Error visibility failed. "
                            + $"navOverlay={window.IsNavigationPaneOverlayForSmoke}, nav={window.NavigationPaneBounds}, "
                            + $"retryVisible={scaledRetry?.IsEffectivelyVisible}, retryOrigin={retryOrigin}, retryBounds={scaledRetry?.Bounds}, "
                            + $"chooseVisible={scaledChoose?.IsEffectivelyVisible}, chooseOrigin={chooseOrigin}, chooseBounds={scaledChoose?.Bounds}, "
                            + $"detailCollapsed={scaledErrorDetail is { IsExpanded: false }}, status='{window.StatusTextForSmoke}'.");

                        window.PresentWelcomeStateForSmoke();
                        window.Width = 1440;
                        window.Height = 900;
                        Dispatcher.UIThread.RunJobs();
                    }

                    if (iteration == 0)
                    {
                        // Exercise an actual owner/modal focus scope. The
                        // creative archive flows must return focus after
                        // both a completed action and a cancelled close.
                        var creativeInvoker =
                            new Button
                            {
                                Content = "Workを作成"
                            };
                        var alternateInvoker =
                            new Button
                            {
                                Content = "別の操作"
                            };
                        var creativeOwnerPanel =
                            new StackPanel();
                        creativeOwnerPanel.Children.Add(
                            creativeInvoker);
                        creativeOwnerPanel.Children.Add(
                            alternateInvoker);
                        var creativeOwner =
                            new Window
                            {
                                Width = 460,
                                Height = 300,
                                Content = creativeOwnerPanel
                            };
                        creativeOwner.Show();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            creativeInvoker.Focus(),
                            "Creative modal invoking command could not accept focus.");

                        var saveDialog =
                            new Window
                            {
                                Width = 320,
                                Height = 200,
                                Content = new TextBlock
                                {
                                    Text = "Workを保存"
                                }
                            };
                        var saved =
                            CreativeArchiveDialogs.ShowWithFocusReturnAsync<string>(
                                creativeOwner,
                                saveDialog);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            saveDialog.IsVisible
                            && !saved.IsCompleted,
                            "Creative modal did not open as an owned dialog.");
                        saveDialog.Close("saved");
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            await saved == "saved"
                            && creativeInvoker.IsFocused,
                            "Creative modal result/focus restoration failed after Save.");

                        var cancelDialog =
                            new Window
                            {
                                Width = 320,
                                Height = 200
                            };
                        var cancelled =
                            CreativeArchiveDialogs.ShowWithFocusReturnAsync<string>(
                                creativeOwner,
                                cancelDialog);
                        Dispatcher.UIThread.RunJobs();
                        cancelDialog.Close();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            await cancelled is null
                            && creativeInvoker.IsFocused,
                            "Creative modal did not restore invoking focus after Cancel or X-close.");

                        // Do not restore a recycled thumbnail/command that
                        // has left the owner tree while the modal was open.
                        var detachedDialog =
                            new Window
                            {
                                Width = 320,
                                Height = 200
                            };
                        var detached =
                            CreativeArchiveDialogs.ShowWithFocusReturnAsync<string>(
                                creativeOwner,
                                detachedDialog);
                        Dispatcher.UIThread.RunJobs();
                        creativeOwnerPanel.Children.Remove(
                            creativeInvoker);
                        detachedDialog.Close();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            await detached is null
                            && !creativeInvoker.IsFocused,
                            "Creative modal tried to restore a detached return target.");

                        Require(
                            alternateInvoker.Focus(),
                            "Creative alternate invoking command could not accept focus.");
                        var disabledDialog =
                            new Window
                            {
                                Width = 320,
                                Height = 200
                            };
                        var disabled =
                            CreativeArchiveDialogs.ShowWithFocusReturnAsync<string>(
                                creativeOwner,
                                disabledDialog);
                        Dispatcher.UIThread.RunJobs();
                        alternateInvoker.IsEnabled = false;
                        disabledDialog.Close();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            await disabled is null
                            && !alternateInvoker.IsFocused,
                            "Creative modal tried to restore a disabled return target.");
                        creativeOwner.Close();
                        Dispatcher.UIThread.RunJobs();
                    }

                    if (iteration == 0)
                    {
                        // Shared confirmation and notification flows have
                        // the same focus-return contract as creative modals.
                        // Drive real owned Avalonia windows and dismissal
                        // outcomes, including command invalidation.
                        var productInvoker =
                            new Button { Content = "確認を開く" };
                        var productAlternate =
                            new Button { Content = "別の操作" };
                        var productHidden =
                            new Button { Content = "非表示になる操作" };
                        var productOwnerPanel = new StackPanel();
                        productOwnerPanel.Children.Add(productInvoker);
                        productOwnerPanel.Children.Add(productAlternate);
                        productOwnerPanel.Children.Add(productHidden);
                        var productOwner = new Window
                        {
                            Width = 460,
                            Height = 300,
                            Content = productOwnerPanel
                        };
                        productOwner.Show();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            productInvoker.Focus(),
                            "Product modal invoking command was not focusable.");

                        var confirmedDialog = new Window
                        {
                            Width = 320,
                            Height = 200
                        };
                        var confirmed =
                            ProductDialogs.ShowWithFocusReturnAsync<bool>(
                                productOwner,
                                confirmedDialog);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            confirmedDialog.IsVisible
                            && !confirmed.IsCompleted,
                            "Product confirmation did not open as an owned modal.");
                        confirmedDialog.Close(true);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            await confirmed
                            && productInvoker.IsFocused,
                            "Product confirmation did not return the result and invoking focus.");

                        var cancelledDialog = new Window
                        {
                            Width = 320,
                            Height = 200
                        };
                        var cancelled =
                            ProductDialogs.ShowWithFocusReturnAsync<bool>(
                                productOwner,
                                cancelledDialog);
                        Dispatcher.UIThread.RunJobs();
                        cancelledDialog.Close();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            !await cancelled
                            && productInvoker.IsFocused,
                            "Product confirmation X-close did not restore invoking focus.");

                        var noticeDialog = new Window
                        {
                            Width = 320,
                            Height = 200
                        };
                        var notice =
                            ProductDialogs.ShowWithFocusReturnAsync<object?>(
                                productOwner,
                                noticeDialog);
                        Dispatcher.UIThread.RunJobs();
                        noticeDialog.Close();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            await notice is null
                            && productInvoker.IsFocused,
                            "Product notification dismissal did not restore invoking focus.");

                        // A live owner command selected after a modal
                        // dismisses must not be replaced by a stale focus
                        // restoration request from an async caller.
                        Require(
                            productAlternate.Focus(),
                            "Product alternate command could not receive deliberate focus.");
                        ProductDialogs.RestoreFocusIfEligible(
                            productOwner,
                            productInvoker);
                        Require(
                            productAlternate.IsFocused
                            && !productInvoker.IsFocused,
                            "Product dialog restoration stole a newer live owner command's focus.");
                        Require(
                            productInvoker.Focus(),
                            "Product invoking command could not regain focus for further modal checks.");
                        ProductDialogs.RestoreFocusIfEligible(
                            productOwner,
                            productInvoker);
                        Require(
                            productInvoker.IsFocused,
                            "Product modal failed to preserve valid invoking focus.");

                        var recycledDialog = new Window
                        {
                            Width = 320,
                            Height = 200
                        };
                        var recycled =
                            ProductDialogs.ShowWithFocusReturnAsync<object?>(
                                productOwner,
                                recycledDialog);
                        Dispatcher.UIThread.RunJobs();
                        productOwnerPanel.Children.Remove(productInvoker);
                        recycledDialog.Close();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            await recycled is null
                            && !productInvoker.IsFocused,
                            "Product modal focused a detached invoking control.");

                        Require(
                            productAlternate.Focus(),
                            "Product alternate invocation was not focusable.");
                        var disabledDialog = new Window
                        {
                            Width = 320,
                            Height = 200
                        };
                        var disabled =
                            ProductDialogs.ShowWithFocusReturnAsync<object?>(
                                productOwner,
                                disabledDialog);
                        Dispatcher.UIThread.RunJobs();
                        productAlternate.IsEnabled = false;
                        disabledDialog.Close();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            await disabled is null
                            && !productAlternate.IsFocused,
                            "Product modal focused a disabled invoking control.");

                        Require(
                            productHidden.Focus(),
                            "Product hidden-target invocation was not focusable.");
                        var hiddenDialog = new Window
                        {
                            Width = 320,
                            Height = 200
                        };
                        var hidden =
                            ProductDialogs.ShowWithFocusReturnAsync<object?>(
                                productOwner,
                                hiddenDialog);
                        Dispatcher.UIThread.RunJobs();
                        productHidden.IsVisible = false;
                        hiddenDialog.Close();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            await hidden is null
                            && !productHidden.IsFocused,
                            "Product modal focused a hidden invoking control.");
                        productOwner.Close();
                        Dispatcher.UIThread.RunJobs();
                    }

                    if (iteration == 0)
                    {
                        // Exercise the real Settings diagnostics action,
                        // not a synthetic focus helper. Its own handler
                        // disables the command until the modal returns.
                        Window? settingsDiagnosticsOwner = null;
                        Window? settingsDiagnosticsModal = null;
                        Button? settingsDiagnosticsAction = null;
                        var invokedWhileDisabled = false;
                        var diagnosticsAttempts = 0;
                        var settingsDiagnosticsPage =
                            ProductSettingsView.Create(
                                window.SettingsSnapshot,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                () => Task.CompletedTask,
                                () => Task.FromResult(window.SettingsSnapshot.CacheStats),
                                async () =>
                                {
                                    invokedWhileDisabled =
                                        settingsDiagnosticsAction is
                                            { IsEnabled: false };
                                    diagnosticsAttempts++;
                                    if (diagnosticsAttempts == 2)
                                    {
                                        throw new IOException(
                                            "Simulated Settings diagnostics failure");
                                    }

                                    settingsDiagnosticsModal =
                                        new Window
                                        {
                                            Width = 320,
                                            Height = 200,
                                            Content = new TextBlock
                                            {
                                                Text = "診断情報"
                                            }
                                        };
                                    await settingsDiagnosticsModal
                                        .ShowDialog(settingsDiagnosticsOwner!);
                                });
                        settingsDiagnosticsOwner =
                            new Window
                            {
                                Width = 900,
                                Height = 900,
                                Content = settingsDiagnosticsPage
                            };
                        settingsDiagnosticsOwner.Show();
                        Dispatcher.UIThread.RunJobs();
                        var diagnosticsDetails =
                            settingsDiagnosticsPage
                                .GetVisualDescendants()
                                .OfType<Expander>()
                                .FirstOrDefault(x =>
                                    string.Equals(
                                        x.Header as string,
                                        "保存場所と診断の詳細",
                                        StringComparison.Ordinal));
                        Require(
                            diagnosticsDetails is not null,
                            "Settings diagnostics details expander is missing.");
                        diagnosticsDetails!.IsExpanded = true;
                        Dispatcher.UIThread.RunJobs();
                        settingsDiagnosticsAction =
                            settingsDiagnosticsPage
                                .GetVisualDescendants()
                                .OfType<Button>()
                                .FirstOrDefault(x =>
                                    string.Equals(
                                        x.Content as string,
                                        "診断情報を開く",
                                        StringComparison.Ordinal));
                        Require(
                            settingsDiagnosticsAction is not null
                            && settingsDiagnosticsAction.Focus(),
                            "Settings diagnostics invoking command was not focusable.");

                        settingsDiagnosticsAction!.RaiseEvent(
                            new RoutedEventArgs(Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            invokedWhileDisabled
                            && !settingsDiagnosticsAction.IsEnabled
                            && settingsDiagnosticsModal is { IsVisible: true },
                            "Settings diagnostics action was not disabled while its real modal was open.");
                        settingsDiagnosticsModal!.Close();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            settingsDiagnosticsAction.IsEnabled
                            && settingsDiagnosticsAction.IsFocused,
                            "Settings diagnostics failed to restore initiating focus after re-enabling its command.");

                        // A failed diagnostics callback must remain inside
                        // the mounted Settings form, with truthful error
                        // feedback and a re-enabled, keyboard-ready command.
                        Require(
                            settingsDiagnosticsAction.Focus(),
                            "Settings diagnostics action could not regain focus before simulated failure.");
                        settingsDiagnosticsAction.RaiseEvent(
                            new RoutedEventArgs(Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            diagnosticsAttempts == 2
                            && settingsDiagnosticsAction.IsEnabled
                            && settingsDiagnosticsAction.IsFocused
                            && ReferenceEquals(
                                settingsDiagnosticsOwner.Content,
                                settingsDiagnosticsPage)
                            && settingsDiagnosticsPage
                                .GetVisualDescendants()
                                .OfType<TextBlock>()
                                .Any(block =>
                                    block.Text ==
                                        "診断情報を開けませんでした。もう一度お試しください。"),
                            "Failed Settings diagnostics escaped the handler, lost focus, or hid the failure.");

                        // A new attempt must clear the previous error
                        // and still restore focus safely if its action
                        // becomes hidden while the modal is open.
                        Require(
                            settingsDiagnosticsAction.Focus(),
                            "Settings diagnostics action lost focus before hidden-target regression.");
                        settingsDiagnosticsAction.RaiseEvent(
                            new RoutedEventArgs(Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            settingsDiagnosticsModal is { IsVisible: true }
                            && !settingsDiagnosticsAction.IsEnabled
                            && !settingsDiagnosticsPage
                                .GetVisualDescendants()
                                .OfType<TextBlock>()
                                .Any(block =>
                                    block.Text ==
                                        "診断情報を開けませんでした。もう一度お試しください。"),
                            "Settings diagnostics retry did not clear the previous error or open its modal.");
                        settingsDiagnosticsAction.IsVisible = false;
                        settingsDiagnosticsModal!.Close();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            settingsDiagnosticsAction.IsEnabled
                            && !settingsDiagnosticsAction.IsFocused,
                            "Settings diagnostics restored focus to a hidden invoking command.");

                        settingsDiagnosticsAction.IsVisible = true;
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            settingsDiagnosticsAction.Focus(),
                            "Settings diagnostics command did not recover after visibility reset.");
                        settingsDiagnosticsAction.RaiseEvent(
                            new RoutedEventArgs(Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            settingsDiagnosticsModal is { IsVisible: true },
                            "Settings diagnostics detached-target modal failed to open.");
                        var settingsActionParent =
                            settingsDiagnosticsAction.GetVisualParent()
                                as Panel
                            ?? throw new InvalidOperationException(
                                "Settings diagnostics command lost its parent panel.");
                        settingsActionParent.Children.Remove(
                            settingsDiagnosticsAction);
                        settingsDiagnosticsModal!.Close();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            !settingsDiagnosticsAction.IsFocused,
                            "Settings diagnostics focused a detached invoking command.");
                        settingsDiagnosticsOwner.Close();
                        Dispatcher.UIThread.RunJobs();
                    }

                    var dialogSize =
                        ProductDialogs.ResolveDialogSizeForSmoke(
                            340);
                    Require(
                        dialogSize.Width
                            is >= 500 and <= 640
                        && dialogSize.Height
                            is >= 340 and <= 520,
                        $"Product dialog adaptive sizing escaped the 900x600-safe contract: {dialogSize.Width:N0}x{dialogSize.Height:N0}.");

                    // Physical owner found the publication editor's
                    // 620x800 fixed Window and bottom-of-scroll actions
                    // unusable on smaller displays. Mount the same
                    // production dialog frame with a deliberately long
                    // publication body; verify fixed footer geometry.
                    if (iteration == 0 || iteration == 2)
                    {
                        var smallOwner = new Window
                        {
                            Width = 640,
                            Height = 480
                        };
                        smallOwner.Show();
                        Dispatcher.UIThread.RunJobs();

                        var publicationPreview =
                            CreativeArchiveDialogs
                                .CreatePublicationLayoutPreviewForSmoke(
                                    smallOwner);
                        publicationPreview.Show(smallOwner);
                        Dispatcher.UIThread.RunJobs();

                        var publicationGrid =
                            publicationPreview.Content as Grid
                            ?? throw new InvalidOperationException(
                                "Publication modal no longer separates scrolling fields and fixed actions.");
                        var publicationScroll =
                            publicationGrid.Children
                                .OfType<ScrollViewer>()
                                .Single();
                        var publicationFooter =
                            publicationGrid.Children
                                .OfType<StackPanel>()
                                .Single();
                        var publicationSave =
                            publicationFooter.GetVisualDescendants()
                                .OfType<Button>()
                                .Single(button =>
                                    button.Content as string == "保存");
                        var publicationCancel =
                            publicationFooter.GetVisualDescendants()
                                .OfType<Button>()
                                .Single(button =>
                                    button.Content as string == "キャンセル");

                        void CheckPublicationModalFits(double ownerHeight)
                        {
                            Dispatcher.UIThread.RunJobs();
                            var footerAt =
                                publicationFooter.TranslatePoint(
                                    new Point(0, 0), publicationPreview);
                            var saveAt =
                                publicationSave.TranslatePoint(
                                    new Point(0, 0), publicationPreview);
                            Require(
                                publicationPreview.Width
                                    <= smallOwner.Bounds.Width - 20
                                && publicationPreview.Height
                                    <= ownerHeight - 20
                                && publicationScroll.Bounds.Height > 0
                                && publicationScroll.Extent.Height
                                    > publicationScroll.Viewport.Height
                                && footerAt is { } footerPoint
                                && saveAt is { } savePoint
                                && footerPoint.Y >= 0
                                && footerPoint.Y
                                    + publicationFooter.Bounds.Height
                                    <= publicationPreview.Bounds.Height + 2
                                && savePoint.Y >= 0
                                && savePoint.Y
                                    + publicationSave.Bounds.Height
                                    <= publicationPreview.Bounds.Height + 2
                                && publicationSave.IsEffectivelyVisible
                                && publicationCancel.IsEffectivelyVisible
                                && publicationCancel.IsCancel,
                                "P0: Creative Publication Save/Cancel moved off-screen, or its long input form cannot scroll.");
                        }

                        CheckPublicationModalFits(480);
                        if (visualOutputDirectory is not null)
                        {
                            CaptureVisualEvidence(
                                publicationPreview,
                                iteration == 2
                                    ? "publication-small-640x480-text225"
                                    : "publication-small-640x480");
                        }

                        // The modal must adapt even if the owner gets
                        // smaller WHILE the dialog remains open.
                        smallOwner.Width = 500;
                        smallOwner.Height = 360;
                        Dispatcher.UIThread.RunJobs();
                        CheckPublicationModalFits(360);
                        publicationPreview.Close();
                        smallOwner.Close();
                        Dispatcher.UIThread.RunJobs();
                    }

                    if (iteration == 0)
                    {
                        // #797: mount the actual Publication dialog and
                        // register a destination/account at the point of use.
                        // Recreating the form with the saved records proves
                        // that subsequent entries select the same account
                        // instead of asking for it again.
                        var registrationOwner = new Window
                        {
                            Width = 900,
                            Height = 700
                        };
                        registrationOwner.Show();
                        Dispatcher.UIThread.RunJobs();
                        var storedDestinations =
                            new List<PublicationDestinationInfo>();
                        var storedAccounts =
                            new List<PublicationAccountInfo>();
                        var destinationWrites = 0;
                        var accountWrites = 0;
                        var assets =
                            new[]
                            {
                                new CreativePublicationAssetOption(
                                    1,
                                    "fixture.png")
                            };
                        var inputSelection =
                            new CreativeSelectionPreview(
                                1,
                                AppSmokeExpected.SinglePublicationFixture);
                        var publicationRegistration =
                            CreativeArchiveDialogs
                                .CreatePublicationDialogForSmoke(
                                    registrationOwner,
                                    inputSelection,
                                    assets,
                                    Array.Empty<WorkInfo>(),
                                    storedDestinations,
                                    storedAccounts,
                                    registerDestination:
                                        (name, kind) =>
                                        {
                                            destinationWrites++;
                                            var stored =
                                                new PublicationDestinationInfo(
                                                    77,
                                                    1,
                                                    name,
                                                    kind,
                                                    DateTimeOffset.UtcNow,
                                                    DateTimeOffset.UtcNow);
                                            storedDestinations.Add(stored);
                                            return Task.FromResult<
                                                PublicationDestinationInfo?>(
                                                    stored);
                                        },
                                    registerAccount:
                                        (destinationId, name, identifier) =>
                                        {
                                            accountWrites++;
                                            var stored =
                                                new PublicationAccountInfo(
                                                    88,
                                                    1,
                                                    destinationId,
                                                    name,
                                                    identifier,
                                                    DateTimeOffset.UtcNow,
                                                    DateTimeOffset.UtcNow);
                                            storedAccounts.Add(stored);
                                            return Task.FromResult<
                                                PublicationAccountInfo?>(
                                                    stored);
                                        });
                        publicationRegistration.Show(
                            registrationOwner);
                        Dispatcher.UIThread.RunJobs();

                        var newDestination =
                            publicationRegistration
                                .GetVisualDescendants()
                                .OfType<TextBox>()
                                .Single(control =>
                                    AutomationProperties.GetName(
                                        control) ==
                                        "新しい公開先名を入力");
                        var newAccount =
                            publicationRegistration
                                .GetVisualDescendants()
                                .OfType<TextBox>()
                                .Single(control =>
                                    AutomationProperties.GetName(
                                        control) ==
                                        "新しいアカウント名を入力");
                        var register =
                            publicationRegistration
                                .GetVisualDescendants()
                                .OfType<Button>()
                                .Single(button =>
                                    AutomationProperties.GetName(
                                        button) ==
                                        "公開アカウントを登録して次回から再利用");
                        var accountChoices =
                            publicationRegistration
                                .GetVisualDescendants()
                                .OfType<ComboBox>()
                                .Single(combo =>
                                    AutomationProperties.GetName(
                                        combo) ==
                                        "登録済みアカウントを選択");
                        var destinationChoices =
                            publicationRegistration
                                .GetVisualDescendants()
                                .OfType<ComboBox>()
                                .Single(combo =>
                                    AutomationProperties.GetName(
                                        combo) == "公開先を選択");
                        Require(
                            destinationChoices.SelectedItem as string
                                == "新しい公開先を入力",
                            "New Publication destination must not misleadingly claim that account registration never persists it.");


                        Require(
                            newDestination.IsEffectivelyVisible
                            && newAccount.IsEffectivelyVisible
                            && register.IsEffectivelyVisible
                            && register.Parent is StackPanel,
                            "First-use Publication must show account registration in the same field as its input.");

                        var firstUseLayout =
                            publicationRegistration.Content as Grid
                            ?? throw new InvalidOperationException(
                                "Publication lost fixed-footer layout.");
                        var firstUseFooter =
                            firstUseLayout.Children
                                .OfType<StackPanel>()
                                .Single();
                        var firstUseSave =
                            firstUseFooter.GetVisualDescendants()
                                .OfType<Button>()
                                .Single(button =>
                                    button.Content as string
                                        == "公開記録を保存");
                        var firstUseStatus =
                            firstUseFooter.Children
                                .OfType<TextBlock>()
                                .Single();
                        if (visualOutputDirectory is not null)
                        {
                            CaptureVisualEvidence(
                                publicationRegistration,
                                "publication-guided-new-account");
                        }
                        firstUseSave.RaiseEvent(
                            new RoutedEventArgs(
                                Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            publicationRegistration.IsVisible
                            && firstUseStatus.Text ==
                                "公開先サービス（必須）を指定してください。",
                            "Publication accepted an empty required destination, or failed to show its specific error.");

                        newDestination.Text = "Pixiv";
                        newAccount.Text = "smoke-account";
                        register.RaiseEvent(
                            new RoutedEventArgs(
                                Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();

                        Require(
                            destinationWrites == 1
                            && accountWrites == 1
                            && storedDestinations.Single().Kind
                                == "pixiv"
                            && storedAccounts.Single().DestinationId
                                == storedDestinations.Single().Id
                            && accountChoices.SelectedIndex == 1
                            && accountChoices.SelectedItem as string
                                == "smoke-account"
                            && !newAccount.IsEffectivelyVisible
                            && !register.IsEffectivelyVisible,
                            "Inline Publication account save did not persist and reselect a Pixiv profile.");

                        publicationRegistration.Close();
                        Dispatcher.UIThread.RunJobs();
                        var reopenedPublication =
                            CreativeArchiveDialogs
                                .CreatePublicationDialogForSmoke(
                                    registrationOwner,
                                    inputSelection,
                                    assets,
                                    Array.Empty<WorkInfo>(),
                                    storedDestinations,
                                    storedAccounts);
                        reopenedPublication.Show(
                            registrationOwner);
                        Dispatcher.UIThread.RunJobs();
                        var reopenedAccount =
                            reopenedPublication
                                .GetVisualDescendants()
                                .OfType<ComboBox>()
                                .Single(combo =>
                                    AutomationProperties.GetName(
                                        combo) ==
                                        "登録済みアカウントを選択");
                        Require(
                            reopenedAccount.SelectedItem as string
                                == "smoke-account"
                            && reopenedAccount.SelectedIndex == 1,
                            "Reopened Publication did not select its persistently registered account by default.");
                        // #799: core fields must be understandable from
                        // their Japanese titles alone, without explanatory
                        // small print or irrelevant new-entry labels.
                        var visiblePublicationLabels =
                            reopenedPublication
                                .GetVisualDescendants()
                                .OfType<TextBlock>()
                                .Where(label => label.IsEffectivelyVisible)
                                .Select(label => label.Text ?? string.Empty)
                                .ToArray();
                        var expectedPublicationLabels = AppSmokeExpected.RequiredPublicationFields;
                        var sections =
                            reopenedPublication
                                .GetVisualDescendants()
                                .OfType<Border>()
                                .Where(border =>
                                    border.Classes.Contains(
                                        "lumine-publication-section"))
                                .ToArray();
                        Require(
                            sections.Length == 3
                            && expectedPublicationLabels.All(
                                visiblePublicationLabels.Contains)
                            && !visiblePublicationLabels.Contains(
                                "新しい公開先名（必須）")
                            && !visiblePublicationLabels.Contains(
                                "登録するアカウント名（任意）")
                            && !visiblePublicationLabels.Any(
                                label => label.Contains(
                                    "snapshot",
                                    StringComparison.OrdinalIgnoreCase)
                                    || label.Contains(
                                        "caption",
                                        StringComparison.OrdinalIgnoreCase)),
                            "Publication must display 3 intentional sections, truthful required/optional labels, and no irrelevant long captions.");

                        var extraDetails =
                            reopenedPublication
                                .GetVisualDescendants()
                                .OfType<Expander>()
                                .Single(expander =>
                                    expander.Header as string
                                        == "その他の情報（任意）");
                        Require(
                            !extraDetails.IsExpanded,
                            "Publication must not expose optional work/URLs/JSON by default.");
                        extraDetails.IsExpanded = true;
                        Dispatcher.UIThread.RunJobs();
                        var expandedLabels =
                            reopenedPublication
                                .GetVisualDescendants()
                                .OfType<TextBlock>()
                                .Where(label =>
                                    label.IsEffectivelyVisible)
                                .Select(label =>
                                    label.Text ?? string.Empty)
                                .ToArray();
                        Require(
                            AppSmokeExpected.OptionalPublicationFields.All(expandedLabels.Contains)
                            && !expandedLabels.Contains(
                                "サイト固有情報（任意・JSON）"),
                            "Publication optional fields did not expand correctly or leaked Pixiv-inapplicable JSON.");
                        extraDetails.IsExpanded = false;
                        Dispatcher.UIThread.RunJobs();

                        var singleImageReorder =
                            reopenedPublication
                                .GetVisualDescendants()
                                .OfType<CreativePublicationOrderEditor>();
                        Require(
                            !singleImageReorder.Any(),
                            "Single-image Publication exposed pointless reorder UI.");

                        if (visualOutputDirectory is not null)
                        {
                            CaptureVisualEvidence(
                                reopenedPublication,
                                "publication-guided-existing-account");
                        }

                        registrationOwner.Width = 640;
                        registrationOwner.Height = 480;
                        Dispatcher.UIThread.RunJobs();
                        var realPublicationLayout =
                            reopenedPublication.Content as Grid
                            ?? throw new InvalidOperationException(
                                "Actual Publication modal lost the shared fixed-footer layout.");
                        var realPublicationFooter =
                            realPublicationLayout.Children
                                .OfType<StackPanel>()
                                .Single();
                        Require(
                            reopenedPublication.Height
                                <= registrationOwner.Bounds.Height - 20
                            && realPublicationFooter
                                .GetVisualDescendants()
                                .OfType<Button>()
                                .Where(button =>
                                    button.Content as string
                                        is "公開記録を保存" or "キャンセル")
                                .Count(button =>
                                    button.IsEffectivelyVisible) == 2,
                            "Publication label cleanup clipped the fixed Save/Cancel footer on a small owner window.");

                        registrationOwner.Width = 500;
                        registrationOwner.Height = 360;
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            reopenedPublication.Height
                                <= registrationOwner.Bounds.Height - 20
                            && realPublicationFooter
                                .GetVisualDescendants()
                                .OfType<Button>()
                                .Count(button =>
                                    (button.Content as string
                                        is "公開記録を保存" or "キャンセル")
                                    && button.IsEffectivelyVisible) == 2,
                            "Publication footer was clipped at 500x360.");

                        reopenedPublication.Close();

                        var multipleAssets = new[]
                        {
                            new CreativePublicationAssetOption(
                                1, "first-fixture.png"),
                            new CreativePublicationAssetOption(
                                2, "second-fixture.png")
                        };
                        var manyPublication =
                            CreativeArchiveDialogs
                                .CreatePublicationDialogForSmoke(
                                    registrationOwner,
                                    new CreativeSelectionPreview(
                                        2,
                                        AppSmokeExpected.TwoPublicationFixtures),
                                    multipleAssets,
                                    Array.Empty<WorkInfo>(),
                                    storedDestinations,
                                    storedAccounts);
                        manyPublication.Show(
                            registrationOwner);
                        Dispatcher.UIThread.RunJobs();
                        var orderControl =
                            manyPublication
                                .GetVisualDescendants()
                                .OfType<CreativePublicationOrderEditor>()
                                .Single();
                        Require(
                            orderControl.OrderedAssetIdsForSmoke
                                .SequenceEqual(new long[] { 1, 2 }),
                            "Multi-image Publication lost its selected order.");
                        orderControl.SelectForSmoke(1);
                        Require(
                            orderControl.MoveSelectedUpForSmoke()
                            && orderControl.OrderedAssetIdsForSmoke
                                .SequenceEqual(new long[] { 2, 1 }),
                            "Multi-image Publication could not reorder publication assets.");
                        manyPublication.Close();
                        Dispatcher.UIThread.RunJobs();

                        // #803: entering an account and pressing ONLY the
                        // Publication save button must persist the account
                        // before the Publication dialog closes. An invalid
                        // required date must block both writes and close.
                        var automaticAccountWrites = 0;
                        var automaticAccounts =
                            new List<PublicationAccountInfo>();
                        var automaticPublication =
                            CreativeArchiveDialogs
                                .CreatePublicationDialogForSmoke(
                                    registrationOwner,
                                    inputSelection,
                                    assets,
                                    Array.Empty<WorkInfo>(),
                                    storedDestinations,
                                    automaticAccounts,
                                    registerAccount:
                                        (destinationId, name, identifier) =>
                                        {
                                            automaticAccountWrites++;
                                            var saved =
                                                new PublicationAccountInfo(
                                                    90,
                                                    1,
                                                    destinationId,
                                                    name,
                                                    identifier,
                                                    DateTimeOffset.UtcNow,
                                                    DateTimeOffset.UtcNow);
                                            automaticAccounts.Add(saved);
                                            return Task.FromResult<
                                                PublicationAccountInfo?>(
                                                    saved);
                                        });
                        var automaticTask =
                            automaticPublication
                                .ShowDialog<CreativePublicationDialogResult?>(
                                    registrationOwner);
                        Dispatcher.UIThread.RunJobs();
                        var automaticName =
                            automaticPublication
                                .GetVisualDescendants()
                                .OfType<TextBox>()
                                .Single(control =>
                                    AutomationProperties.GetName(
                                        control) ==
                                        "新しいアカウント名を入力");
                        var automaticDate =
                            automaticPublication
                                .GetVisualDescendants()
                                .OfType<TextBox>()
                                .Single(control =>
                                    AutomationProperties.GetName(
                                        control) ==
                                        "公開日時（必須）");
                        Require(
                            DateTime.TryParseExact(
                                automaticDate.Text,
                                "yyyy/MM/dd HH:mm",
                                System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.None,
                                out _),
                            "Publication date must default to a readable local date and minute, without seconds or a timezone suffix.");
                        var automaticFooter =
                            ((Grid)automaticPublication.Content!)
                                .Children.OfType<StackPanel>()
                                .Single();
                        var automaticSave =
                            automaticFooter
                                .GetVisualDescendants()
                                .OfType<Button>()
                                .Single(button =>
                                    button.Content as string ==
                                        "公開記録を保存");
                        var automaticStatus =
                            automaticFooter.Children
                                .OfType<TextBlock>()
                                .Single();
                        automaticName.Text = "auto-saved-account";
                        automaticDate.Text = "not-a-date";
                        automaticSave.RaiseEvent(
                            new RoutedEventArgs(
                                Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            !automaticTask.IsCompleted
                            && automaticAccountWrites == 0
                            && automaticPublication.IsVisible
                            && automaticStatus.Text ==
                                "公開日時（必須）を確認してください。",
                            "Invalid required date must not create the account or close Publication.");
                        automaticDate.Text =
                            DateTimeOffset.Now.ToString("O");
                        automaticSave.RaiseEvent(
                            new RoutedEventArgs(
                                Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            automaticTask.IsCompletedSuccessfully
                            && automaticAccountWrites == 1
                            && automaticAccounts.Single().DisplayName
                                == "auto-saved-account"
                            && automaticTask.Result is
                            {
                                Account: "auto-saved-account"
                            },
                            "Publication Save must persist a new account automatically without a separate registration click.");

                        // Persistence errors must not claim success or
                        // discard the owner's entered Publication data.
                        var rejectedPublication =
                            CreativeArchiveDialogs
                                .CreatePublicationDialogForSmoke(
                                    registrationOwner,
                                    inputSelection,
                                    assets,
                                    Array.Empty<WorkInfo>(),
                                    storedDestinations,
                                    Array.Empty<PublicationAccountInfo>(),
                                    registerAccount:
                                        (_, _, _) =>
                                            Task.FromResult<
                                                PublicationAccountInfo?>(
                                                    null));
                        var rejectedTask =
                            rejectedPublication
                                .ShowDialog<CreativePublicationDialogResult?>(
                                    registrationOwner);
                        Dispatcher.UIThread.RunJobs();
                        rejectedPublication
                            .GetVisualDescendants()
                            .OfType<TextBox>()
                            .Single(control =>
                                AutomationProperties.GetName(
                                    control) ==
                                    "新しいアカウント名を入力")
                            .Text = "unsaved-name";
                        var rejectedFooter =
                            ((Grid)rejectedPublication.Content!)
                                .Children.OfType<StackPanel>()
                                .Single();
                        rejectedFooter
                            .GetVisualDescendants()
                            .OfType<Button>()
                            .Single(button =>
                                button.Content as string ==
                                    "公開記録を保存")
                            .RaiseEvent(
                                new RoutedEventArgs(
                                    Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            !rejectedTask.IsCompleted
                            && rejectedPublication.IsVisible
                            && rejectedFooter.Children
                                .OfType<TextBlock>()
                                .Single().Text ==
                                "アカウントを登録できませんでした。",
                            "Failed account persistence closed Publication or silently marked the account as saved.");
                        rejectedPublication.Close(null);
                        Dispatcher.UIThread.RunJobs();

                        registrationOwner.Close();
                        Dispatcher.UIThread.RunJobs();
                    }

                    if ((iteration == 0 || iteration == 2)
                        && visualOutputDirectory is not null)
                    {
                        var confirmPreview =
                            ProductDialogs.CreatePreviewForSmoke(
                                ProductDialogTone.Danger,
                                notification: false);
                        confirmPreview.Show();
                        Dispatcher.UIThread.RunJobs();

                        var confirmContent =
                            confirmPreview.Content as StackPanel
                            ?? throw new InvalidOperationException(
                                "Confirmation preview did not expose the expected content panel.");
                        var confirmSymbol =
                            confirmContent
                                .GetVisualDescendants()
                                .OfType<Border>()
                                .First(
                                    border =>
                                        border.Classes.Contains(
                                            "lumine-dialog-symbol"));
                        var confirmDetail =
                            confirmContent
                                .GetVisualDescendants()
                                .OfType<Border>()
                                .First(
                                    border =>
                                        border.Classes.Contains(
                                            "lumine-dialog-detail"));
                        var confirmActions =
                            confirmContent
                                .GetVisualDescendants()
                                .OfType<StackPanel>()
                                .First(
                                    panel =>
                                        panel.Classes.Contains(
                                            "lumine-dialog-actions"));
                        Require(
                            confirmPreview.Classes.Contains(
                                "lumine-dialog-window")
                            && confirmContent.Classes.Contains(
                                "lumine-dialog-content")
                            && confirmSymbol.Classes.Contains(
                                "danger")
                            && confirmSymbol.Bounds.Width
                                is >= 35.5 and <= 48.5
                            && confirmDetail.BorderThickness
                                == new Thickness(0)
                            && confirmActions.Children
                                .OfType<Button>()
                                .Count() == 2
                            && confirmActions.Children
                                .OfType<Button>()
                                .Any(
                                    button =>
                                        button.Classes.Contains(
                                            "lumine-danger"))
                            && confirmActions.Children
                                .OfType<Button>()
                                .Any(
                                    button =>
                                        button.Classes.Contains(
                                            "lumine-secondary"))
                            && confirmPreview.Height <= 420.5,
                            "Danger confirmation dialog escaped the shared quiet product roles or became vertically oversized.");
                        CaptureVisualEvidence(
                            confirmPreview,
                            iteration == 2
                                ? "dialog-confirm-danger-text225"
                                : "dialog-confirm-danger");
                        confirmPreview.Close();

                        var notifyPreview =
                            ProductDialogs.CreatePreviewForSmoke(
                                ProductDialogTone.Default,
                                notification: true);
                        notifyPreview.Show();
                        Dispatcher.UIThread.RunJobs();

                        var notifyContent =
                            notifyPreview.Content as StackPanel
                            ?? throw new InvalidOperationException(
                                "Notification preview did not expose the expected content panel.");
                        Require(
                            notifyPreview.Classes.Contains(
                                "lumine-dialog-window")
                            && notifyContent.Classes.Contains(
                                "lumine-dialog-content")
                            && !notifyContent
                                .GetVisualDescendants()
                                .OfType<Border>()
                                .Any(
                                    border =>
                                        border.Classes.Contains(
                                            "lumine-dialog-detail"))
                            && notifyContent
                                .GetVisualDescendants()
                                .OfType<Button>()
                                .Single()
                                .Classes.Contains(
                                    "lumine-secondary")
                            && notifyPreview.Height <= 320.5,
                            "Notification dialog escaped the quiet acknowledgement hierarchy or became vertically oversized.");
                        CaptureVisualEvidence(
                            notifyPreview,
                            iteration == 2
                                ? "dialog-notify-text225"
                                : "dialog-notify");
                        notifyPreview.Close();
                    }

                    if (iteration == 0)
                    {
                        CaptureVisualEvidence(
                            window,
                            "welcome-1440x900");
                        window.PresentLoadingStateForSmoke(
                            "ライブラリを走査中… 検出 1,248 · 登録 1,104");
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            string.Equals(
                                window.ProductShellState,
                                "Loading",
                                StringComparison.Ordinal)
                            && string.IsNullOrWhiteSpace(
                                window.StatusTextForSmoke),
                            "Loading state duplicated its central progress through the transient status banner.");
                        var cancelOpen =
                            window.GetVisualDescendants()
                                .OfType<Button>()
                                .Single(button =>
                                    string.Equals(
                                        button.Content as string,
                                        "読み込みを中止",
                                        StringComparison.Ordinal));
                        Require(
                            cancelOpen.IsEnabled
                            && AutomationProperties.GetName(cancelOpen)
                                == "ライブラリの読み込みを中止"
                            && !window.LoadingCancellationRequestedForSmoke,
                            "Loading lacked a clear enabled cancellation action tied to the active open.");

                        CaptureVisualEvidence(
                            window,
                            "loading-1440x900");

                        Require(
                            cancelOpen.Focus(),
                            "Library Loading cancellation was not keyboard focusable.");
                        cancelOpen.RaiseEvent(
                            new RoutedEventArgs(
                                Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            window.LoadingCancellationRequestedForSmoke
                            && !cancelOpen.IsEnabled
                            && window.GetVisualDescendants()
                                .OfType<TextBlock>()
                                .Any(block =>
                                    block.Text
                                        == "読み込みを中止しています…")
                            && string.IsNullOrWhiteSpace(
                                window.StatusTextForSmoke),
                            "Loading cancel did not signal the active operation or announce cancellation without duplicate status.");

                        window.PresentWelcomeStateForSmoke();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            window.PrimaryProductActionHasFocusForSmoke,
                            "Canceling Loading did not transfer keyboard focus to Welcome's Add Folder recovery action.");
                        // An old loading CTA may still have a captured
                        // reference; it must not cancel a later operation.
                        cancelOpen.RaiseEvent(
                            new RoutedEventArgs(
                                Button.ClickEvent));
                        Require(
                            window.ProductShellState == "Welcome",
                            "A stale loading cancel action changed the destination after recovery.");
                        Dispatcher.UIThread.RunJobs();
                    }

                    if (iteration == 0)
                    {
                        var retryableMissingRoot =
                            Path.Combine(
                                repeatedLibraryRoot,
                                "retryable-missing");

                        if (Directory.Exists(
                                retryableMissingRoot))
                        {
                            Directory.Delete(
                                retryableMissingRoot,
                                recursive: true);
                        }

                        await window.OpenLibraryAsync(
                            retryableMissingRoot);
                        Dispatcher.UIThread.RunJobs();

                        var errorDetail =
                            window.GetVisualDescendants()
                                .OfType<Expander>()
                                .FirstOrDefault(
                                    expander =>
                                        string.Equals(
                                            expander.Header
                                                as string,
                                            "エラー詳細",
                                            StringComparison.Ordinal));

                        Require(
                            string.Equals(
                                window.ProductShellState,
                                "Error",
                                StringComparison.Ordinal)
                            && window.HasRetryableOpenFailureForSmoke
                            && window.OpenFolderCommandEnabledForSmoke
                            && window.GetVisualDescendants()
                                .OfType<Button>()
                                .Any(button =>
                                    string.Equals(
                                        button.Content
                                            as string,
                                        "もう一度開く",
                                        StringComparison.Ordinal))
                            && window.GetVisualDescendants()
                                .OfType<Button>()
                                .Any(button =>
                                    string.Equals(
                                        button.Content
                                            as string,
                                        "別の画像フォルダーを選ぶ",
                                        StringComparison.Ordinal))
                            && errorDetail is
                                { IsExpanded: false }
                            && string.IsNullOrWhiteSpace(
                                window.StatusTextForSmoke),
                            "Library-open failure did not expose local retry/reselect recovery actions with secondary technical detail or duplicated its central error in the status banner.");

                        CaptureVisualEvidence(
                            window,
                            "error-1440x900");

                        var retryCommand =
                            window.GetVisualDescendants()
                                .OfType<Button>()
                                .Single(button =>
                                    string.Equals(
                                        button.Content as string,
                                        "もう一度開く",
                                        StringComparison.Ordinal));
                        Require(
                            retryCommand.Focus(),
                            "Error primary retry was not keyboard focusable.");
                        Directory.CreateDirectory(
                            retryableMissingRoot);
                        retryCommand.RaiseEvent(
                            new RoutedEventArgs(
                                Button.ClickEvent));
                        for (var recoveryAttempt = 0;
                             recoveryAttempt < 1200
                             && !string.Equals(
                                 window.ProductShellState,
                                 "EmptyLibrary",
                                 StringComparison.Ordinal);
                             recoveryAttempt++)
                        {
                            Dispatcher.UIThread.RunJobs();
                            await Task.Delay(2);
                        }
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            string.Equals(
                                window.ProductShellState,
                                "EmptyLibrary",
                                StringComparison.Ordinal)
                            && !window.HasRetryableOpenFailureForSmoke
                            && window.OpenFolderCommandEnabledForSmoke
                            && window.PrimaryProductActionHasFocusForSmoke,
                            "Keyboard retry did not reach EmptyLibrary with Add Folder focus after async Error→Loading recovery.");

                        var alternateMissingRoot =
                            Path.Combine(
                                repeatedLibraryRoot,
                                "reselect-missing");
                        await window.OpenLibraryAsync(
                            alternateMissingRoot);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            string.Equals(
                                window.ProductShellState,
                                "Error",
                                StringComparison.Ordinal)
                            && window.HasRetryableOpenFailureForSmoke,
                            "Second library-open failure did not retain retry context for reselect coverage.");
                    }

                    await window.OpenLibraryAsync(
                        repeatedLibraryRoot);

                    Require(
                        string.Equals(
                            window.ProductShellState,
                            "Workspace",
                            StringComparison.Ordinal)
                        && !window.HasRetryableOpenFailureForSmoke
                        && window.OpenFolderCommandEnabledForSmoke,
                        $"MainWindow did not transition from Welcome/Error recovery to Workspace after opening a populated library: {window.ProductShellState}.");

                    Require(
                        window.CurrentRuntime is not null
                        && window.CurrentShell is not null,
                        "MainWindow did not compose the production Core Viewer runtime/shell.");

                    if (iteration == 0)
                    {
                        await window.NavigationRefreshForSmokeAsync();
                        window.Width = 1440;
                        window.Height = 900;
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            window.IsNavigationPinnedForSmoke
                            && window.IsNavigationPaneVisibleForSmoke
                            && window.PinnedNavigationUsesUnifiedSidebarForSmoke,
                            "Wide default workspace did not present the unified desktop sidebar.");
                        // This is a two-level navigation system,
                        // not a pile of five visually identical links.
                        // Check *mounted* grouping, reading order and
                        // distinct contextual title at desktop width.
                        var sidebarGroups =
                            window.GetVisualDescendants()
                                .OfType<TextBlock>()
                                .Where(label =>
                                    label.IsEffectivelyVisible
                                    && label.Classes.Contains(
                                        "lumine-nav-section-header"))
                                .ToArray();
                        var sidebarDestinations =
                            window.GetVisualDescendants()
                                .OfType<Button>()
                                .Where(button =>
                                    button.IsEffectivelyVisible
                                    && button.Classes.Contains("lumine-nav-item")
                                    && !button.Classes.Contains("rail"))
                                .ToArray();
                        var browseTop = sidebarGroups.Length >= 1
                            ? sidebarGroups[0].TranslatePoint(
                                new Point(0, 0), window)
                            : null;
                        var publishTop = sidebarGroups.Length >= 2
                            ? sidebarGroups[1].TranslatePoint(
                                new Point(0, 0), window)
                            : null;
                        var firstDestinationTop =
                            sidebarDestinations.Length >= 1
                                ? sidebarDestinations[0].TranslatePoint(
                                    new Point(0, 0), window)
                                : null;
                        var lastBrowseBottom =
                            sidebarDestinations.Length >= 3
                                ? sidebarDestinations[2].TranslatePoint(
                                    new Point(0, 0), window)
                                : null;
                        var publicationTop =
                            sidebarDestinations.Length >= 4
                                ? sidebarDestinations[3].TranslatePoint(
                                    new Point(0, 0), window)
                                : null;
                        Require(
                            sidebarGroups.Length == 2
                            && sidebarGroups[0].Text == "画像を探す"
                            && sidebarGroups[1].Text == "公開・管理"
                            && sidebarDestinations.Length == 5
                            && browseTop is { } browsePoint
                            && firstDestinationTop is { } firstPoint
                            && lastBrowseBottom is { } lastBrowsePoint
                            && publishTop is { } publishPoint
                            && publicationTop is { } publicationPoint
                            && browsePoint.Y < firstPoint.Y
                            && publishPoint.Y
                                > lastBrowsePoint.Y
                                + sidebarDestinations[2].Bounds.Height
                            && publishPoint.Y < publicationPoint.Y
                            && window.GetVisualDescendants()
                                .OfType<TextBlock>()
                                .Any(label =>
                                    label.IsEffectivelyVisible
                                    && label.Text == "ライブラリ一覧"),
                            "Docked sidebar lost its browse/publish grouping, reading order or distinct contextual collection heading.");
                        // The entire destination row, not only its
                        // glyph+text natural width, must be clickable.
                        // This is the actual 288-DIP sidebar in a mounted
                        // 1440-DIP MainWindow, not a detached control test.
                        Require(
                            sidebarDestinations.Take(4).All(button =>
                                button.Bounds.Width >= 240
                                && button.HorizontalAlignment
                                    == HorizontalAlignment.Stretch
                                && button.HorizontalContentAlignment
                                    == HorizontalAlignment.Stretch),
                            "Expanded sidebar destination hit targets did not occupy the available menu width.");
                        CaptureVisualEvidence(
                            window,
                            "browse-1440x900-sidebar");

                        // A real async navigation refresh rebuilds the
                        // contextual Folder view. Keyboard focus on its
                        // All images action must follow the new instance,
                        // while focus deliberately moved to global
                        // navigation must never be stolen back.
                        window.NavigateForSmoke("フォルダー");
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        var oldAllFolders =
                            window.NavigationContentForSmoke!
                                .GetVisualDescendants()
                                .OfType<Button>()
                                .Single(button =>
                                    AutomationProperties.GetName(button)
                                        == "すべての画像（表示中）");
                        Require(
                            oldAllFolders.Focus(),
                            "Contextual All images was not keyboard reachable.");
                        window.NavigateForSmoke("フォルダー");
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        var refreshedAllFolders =
                            window.NavigationContentForSmoke!
                                .GetVisualDescendants()
                                .OfType<Button>()
                                .Single(button =>
                                    AutomationProperties.GetName(button)
                                        == "すべての画像（表示中）");
                        Require(
                            !ReferenceEquals(
                                oldAllFolders,
                                refreshedAllFolders)
                            && refreshedAllFolders.IsFocused,
                            "Refreshing contextual Folder navigation detached the focused action without semantic focus restoration.");

                        window.NavigateForSmoke("フォルダー");
                        var deliberateGlobalFocus =
                            window.GetVisualDescendants()
                                .OfType<Button>()
                                .First(button =>
                                    button.IsEffectivelyVisible
                                    && !button.Classes.Contains("rail")
                                    && button.Classes.Contains(
                                        "lumine-nav-item")
                                    && AutomationProperties.GetName(button)
                                        == "ライブラリ");
                        Require(
                            deliberateGlobalFocus.Focus(),
                            "Global Library command did not accept intervening focus.");
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            deliberateGlobalFocus.IsFocused
                            && !window.NavigationContentForSmoke!
                                .GetVisualDescendants()
                                .OfType<Button>()
                                .Any(button => button.IsFocused),
                            "Late contextual view refresh stole focus from the user's new global navigation target.");
                        deliberateGlobalFocus.RaiseEvent(
                            new RoutedEventArgs(Button.ClickEvent));
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            window.NavigationContentForSmoke!
                                .GetVisualDescendants()
                                .OfType<Border>()
                                .Any(card =>
                                    AutomationProperties.GetAutomationId(card)?
                                        .StartsWith(
                                            "library-card-",
                                            StringComparison.Ordinal)
                                    == true)
                            && window.GetVisualDescendants()
                                .OfType<Button>()
                                .Any(button =>
                                    button.IsEffectivelyVisible
                                    && button.Classes.Contains(
                                        "lumine-nav-item")
                                    && button.Classes.Contains("selected")
                                    && button.IsFocused
                                    && AutomationProperties.GetName(button)
                                        == "ライブラリ"),
                            "Returning to Library after Folder refresh lost context or global keyboard focus.");

                        // Real asynchronous metadata refresh must not
                        // discard unsaved Tag search text or a currently
                        // open Tag/Publication editor flyout.
                        window.NavigateForSmoke("タグ");
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        var tagsWhileEditing =
                            window.NavigationContentForSmoke!;
                        var tagSearchDraft =
                            tagsWhileEditing.GetVisualDescendants()
                                .OfType<TextBox>()
                                .Single(box =>
                                    AutomationProperties.GetName(box)
                                        == "タグを検索");
                        tagSearchDraft.Text = "unsaved-tag-filter";
                        Require(
                            tagSearchDraft.Focus(),
                            "Tag search draft was not keyboard focusable.");
                        window.StartNavigationRefreshForSmoke();
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            ReferenceEquals(
                                window.NavigationContentForSmoke,
                                tagsWhileEditing)
                            && tagSearchDraft.IsFocused
                            && tagSearchDraft.Text
                                == "unsaved-tag-filter",
                            "Asynchronous Tag refresh discarded a focused search draft.");

                        var newTagAction =
                            tagsWhileEditing.GetVisualDescendants()
                                .OfType<Button>()
                                .Single(button =>
                                    button.Content as string == "＋ 新規");
                        var tagEditorFlyout =
                            newTagAction.Flyout as Flyout
                            ?? throw new InvalidOperationException(
                                "Tag create action lost its editor flyout.");
                        tagEditorFlyout.ShowAt(newTagAction);
                        Dispatcher.UIThread.RunJobs();
                        var tagEditorDraft =
                            (tagEditorFlyout.Content as Control)!
                                .GetVisualDescendants()
                                .OfType<TextBox>()
                                .Single(box =>
                                    AutomationProperties.GetName(box)
                                        == "新しいタグの名前");
                        tagEditorDraft.Text = "unsaved-tag-name";
                        Require(
                            tagEditorFlyout.IsOpen,
                            "Tag editor did not open for refresh protection.");
                        window.StartNavigationRefreshForSmoke();
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            ReferenceEquals(
                                window.NavigationContentForSmoke,
                                tagsWhileEditing)
                            && tagEditorFlyout.IsOpen
                            && tagEditorDraft.Text == "unsaved-tag-name",
                            "Asynchronous Tag refresh closed its active create editor or lost the draft.");
                        tagEditorFlyout.Hide();
                        for (var deferredTagPass = 0;
                             deferredTagPass < 30
                                 && ReferenceEquals(
                                     window.NavigationContentForSmoke,
                                     tagsWhileEditing);
                             deferredTagPass++)
                        {
                            Dispatcher.UIThread.RunJobs();
                            await Task.Delay(1);
                        }
                        Dispatcher.UIThread.RunJobs();
                        var resumedTagView =
                            window.NavigationContentForSmoke!;
                        var resumedTagQuery =
                            resumedTagView.GetVisualDescendants()
                                .OfType<TextBox>()
                                .Single(box =>
                                    AutomationProperties.GetName(box)
                                        == "タグを検索");
                        Require(
                            !ReferenceEquals(
                                resumedTagView,
                                tagsWhileEditing)
                            && resumedTagQuery.Text
                                == "unsaved-tag-filter"
                            && !tagEditorFlyout.IsOpen,
                            "Closing the protected Tag editor did not replay the deferred metadata snapshot with its search query.");

                        // Once focus leaves Tag search, an ordinary metadata
                        // refresh must update the live view while keeping
                        // its user-chosen search query. This is distinct
                        // from an active draft/flyout, which retains the
                        // original mounted control above.
                        var passiveTagNavigation =
                            window.GetVisualDescendants()
                                .OfType<Button>()
                                .Single(button =>
                                    button.IsEffectivelyVisible
                                    && !button.Classes.Contains("rail")
                                    && button.Classes.Contains(
                                        "lumine-nav-item")
                                    && AutomationProperties.GetName(button)
                                        == "タグ");
                        Require(
                            passiveTagNavigation.Focus(),
                            "Global Tag destination could not accept focus after closing its editor.");
                        window.StartNavigationRefreshForSmoke();
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        var rebuiltTags =
                            window.NavigationContentForSmoke!;
                        var restoredTagSearch =
                            rebuiltTags.GetVisualDescendants()
                                .OfType<TextBox>()
                                .Single(box =>
                                    AutomationProperties.GetName(box)
                                        == "タグを検索");
                        Require(
                            !ReferenceEquals(
                                rebuiltTags,
                                tagsWhileEditing)
                            && !ReferenceEquals(
                                restoredTagSearch,
                                tagSearchDraft)
                            && restoredTagSearch.Text
                                == "unsaved-tag-filter"
                            && passiveTagNavigation.IsFocused,
                            "Metadata refresh reset a blurred Tag search filter or stole live global navigation focus.");

                        // Stage 2T: exercise a *real* scrolled, virtualized
                        // contextual Tag list. Previous tests only proved
                        // search text and focus, not viewport continuity.
                        var scrollFixtureNames =
                            Enumerable.Range(0, 40)
                                .Select(index =>
                                    $"nav-scroll-smoke-{index:D3}")
                                .ToArray();
                        foreach (var tagName in scrollFixtureNames)
                        {
                            await window.CurrentRuntime!.LibraryService
                                .CreateTagAsync(
                                    window.CurrentRuntime.Library.Id,
                                    tagName,
                                    "#6366f1");
                        }

                        restoredTagSearch.Text = string.Empty;
                        var priorNavigationHeight = window.Height;
                        window.Height = 600;
                        window.StartNavigationRefreshForSmoke();
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        var scrollingTags =
                            window.NavigationContentForSmoke!;
                        var scrollingTagList =
                            scrollingTags.GetVisualDescendants()
                                .OfType<ListBox>()
                                .Single(list =>
                                    AutomationProperties.GetName(list)
                                        == "タグ一覧");
                        var beforeListScroll =
                            scrollingTagList.GetVisualDescendants()
                                .OfType<ScrollViewer>()
                                .First(scroll =>
                                    scroll.IsEffectivelyVisible);
                        Require(
                            beforeListScroll.Extent.Height
                                > beforeListScroll.Viewport.Height + 140,
                            "Tag scroll continuity smoke did not produce an overflowing real virtualized list.");

                        var previousListOffset = Math.Min(
                            240,
                            beforeListScroll.Extent.Height
                                - beforeListScroll.Viewport.Height - 4);
                        beforeListScroll.Offset =
                            new Vector(0, previousListOffset);
                        Dispatcher.UIThread.RunJobs();
                        previousListOffset = beforeListScroll.Offset.Y;
                        Require(
                            previousListOffset > 100
                            && passiveTagNavigation.IsFocused,
                            "Tag list did not scroll while the live global navigation retained focus.");

                        window.StartNavigationRefreshForSmoke();
                        await window.NavigationRefreshForSmokeAsync();
                        for (var layoutPass = 0; layoutPass < 3; layoutPass++)
                        {
                            Dispatcher.UIThread.RunJobs();
                            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        }

                        var refreshedTagList =
                            window.NavigationContentForSmoke!
                                .GetVisualDescendants()
                                .OfType<ListBox>()
                                .Single(list =>
                                    AutomationProperties.GetName(list)
                                        == "タグ一覧");
                        var afterListScroll =
                            refreshedTagList.GetVisualDescendants()
                                .OfType<ScrollViewer>()
                                .First(scroll =>
                                    scroll.IsEffectivelyVisible);
                        Require(
                            !ReferenceEquals(
                                scrollingTagList,
                                refreshedTagList)
                            && !ReferenceEquals(
                                beforeListScroll,
                                afterListScroll)
                            && Math.Abs(
                                afterListScroll.Offset.Y
                                - previousListOffset) < 3
                            && passiveTagNavigation.IsFocused,
                            $"Async Tag refresh lost virtualized scroll position: old={previousListOffset:N1}, "
                            + $"new={afterListScroll.Offset.Y:N1}, "
                            + $"extent={afterListScroll.Extent.Height:N1}, "
                            + $"viewport={afterListScroll.Viewport.Height:N1}.");

                        var fixtureTags =
                            await window.CurrentRuntime!.LibraryService
                                .ListTagsAsync(
                                    window.CurrentRuntime.Library.Id,
                                    limit: LibraryRepository.MaxTagListLimit);
                        foreach (var fixtureTag in fixtureTags.Where(tag =>
                                     scrollFixtureNames.Contains(
                                         tag.Name,
                                         StringComparer.Ordinal)))
                        {
                            await window.CurrentRuntime.LibraryService
                                .DeleteTagAsync(
                                    window.CurrentRuntime.Library.Id,
                                    fixtureTag.Id);
                        }
                        window.Height = priorNavigationHeight;
                        window.StartNavigationRefreshForSmoke();
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();

                        // Stage 2W: exercise a real, deliberately reordered
                        // DB snapshot. A non-cancellable Tag mutation refresh
                        // must not paint its stale result over newer metadata
                        // just because its final await resumes last.
                        var oldSnapshotReachedCommit =
                            new TaskCompletionSource<bool>(
                                TaskCreationOptions.RunContinuationsAsynchronously);
                        var releaseOldSnapshot =
                            new TaskCompletionSource<bool>(
                                TaskCreationOptions.RunContinuationsAsynchronously);
                        window.NavigationBeforeCommitForSmokeAsync =
                            async () =>
                            {
                                oldSnapshotReachedCommit.TrySetResult(true);
                                await releaseOldSnapshot.Task;
                            };
                        var oldTagSnapshot =
                            window.NavigationRefreshWithoutCancellationForSmokeAsync();
                        await oldSnapshotReachedCommit.Task.WaitAsync(
                            TimeSpan.FromSeconds(10));
                        window.NavigationBeforeCommitForSmokeAsync = null;
                        const string orderingTagName =
                            "nav-out-of-order-refresh-smoke";
                        await window.CurrentRuntime!.LibraryService
                            .CreateTagAsync(
                                window.CurrentRuntime.Library.Id,
                                orderingTagName,
                                "#6366f1");

                        window.StartNavigationRefreshForSmoke();
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        var newestTagView =
                            window.NavigationContentForSmoke;
                        var newestTagList =
                            newestTagView!.GetVisualDescendants()
                                .OfType<ListBox>()
                                .Single(list =>
                                    AutomationProperties.GetName(list)
                                        == "タグ一覧");
                        Require(
                            newestTagList.ItemsSource!
                                .Cast<LibraryTagInfo>()
                                .Any(tag =>
                                    tag.Name == orderingTagName),
                            "Newest navigation metadata did not show the just-created Tag.");

                        releaseOldSnapshot.TrySetResult(true);
                        await oldTagSnapshot;
                        Dispatcher.UIThread.RunJobs();
                        var settledTagList =
                            window.NavigationContentForSmoke!
                                .GetVisualDescendants()
                                .OfType<ListBox>()
                                .Single(list =>
                                    AutomationProperties.GetName(list)
                                        == "タグ一覧");
                        Require(
                            ReferenceEquals(
                                window.NavigationContentForSmoke,
                                newestTagView)
                            && ReferenceEquals(
                                settledTagList,
                                newestTagList)
                            && settledTagList.ItemsSource!
                                .Cast<LibraryTagInfo>()
                                .Any(tag =>
                                    tag.Name == orderingTagName),
                            "Older non-cancellable navigation snapshot replaced newer Tag data or recreated the live view.");

                        var orderingTag =
                            (await window.CurrentRuntime.LibraryService
                                .ListTagsAsync(
                                    window.CurrentRuntime.Library.Id,
                                    limit: LibraryRepository.MaxTagListLimit))
                            .Single(tag =>
                                tag.Name == orderingTagName);
                        await window.CurrentRuntime.LibraryService
                            .DeleteTagAsync(
                                window.CurrentRuntime.Library.Id,
                                orderingTag.Id);
                        window.StartNavigationRefreshForSmoke();
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();

                        // Stage 2X: a Publication DB write may finish for
                        // the old runtime after this window reopens the same
                        // Library. The new snapshot already contains its DB
                        // row; the obsolete callback must not append it again
                        // to the new runtime's in-memory Publication list.
                        window.NavigateForSmoke("公開履歴");
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        var oldPublicationRuntime =
                            window.CurrentRuntime!;
                        var publicationCommitReached =
                            new TaskCompletionSource<bool>(
                                TaskCreationOptions.RunContinuationsAsynchronously);
                        var releasePublicationCommit =
                            new TaskCompletionSource<bool>(
                                TaskCreationOptions.RunContinuationsAsynchronously);
                        window.PublicationBeforeCommitForSmokeAsync =
                            async () =>
                            {
                                publicationCommitReached.TrySetResult(true);
                                await releasePublicationCommit.Task;
                            };
                        const string stalePublicationName =
                            "nav-old-runtime-publication-smoke";
                        var stalePublicationCreate =
                            window.CreatePublicationDestinationForSmokeAsync(
                                stalePublicationName,
                                "other");
                        await publicationCommitReached.Task.WaitAsync(
                            TimeSpan.FromSeconds(10));
                        window.PublicationBeforeCommitForSmokeAsync = null;

                        // This is a genuine runtime replacement, not a
                        // simulated bool flag. Its refreshed database view
                        // observes the completed old-context write.
                        await window.OpenLibraryAsync(repeatedLibraryRoot);
                        await window.NavigationRefreshForSmokeAsync();
                        window.NavigateForSmoke("公開履歴");
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        var activePublicationRuntime =
                            window.CurrentRuntime!;
                        var refreshedPublication =
                            window.PublicationDestinationsForSmoke
                                .Where(item =>
                                    item.Name == stalePublicationName)
                                .ToArray();
                        Require(
                            !ReferenceEquals(
                                activePublicationRuntime,
                                oldPublicationRuntime)
                            && refreshedPublication.Length == 1
                            && refreshedPublication[0].LibraryId
                                == activePublicationRuntime.Library.Id,
                            "Reopened Library did not load exactly one saved Publication destination before stale completion.");

                        releasePublicationCommit.TrySetResult(true);
                        var stalePublicationResult =
                            await stalePublicationCreate;
                        Require(
                            stalePublicationResult is null
                            && window.PublicationDestinationsForSmoke
                                .Count(item =>
                                    item.Name == stalePublicationName) == 1,
                            "Old Publication creation completion polluted the new runtime's metadata or duplicated its destination.");
                        var removedStalePublication =
                            await activePublicationRuntime.LibraryService
                                .DeletePublicationDestinationAsync(
                                    activePublicationRuntime.Library.Id,
                                    refreshedPublication[0].Id);
                        Require(
                            removedStalePublication,
                            "Publication runtime-isolation fixture cleanup failed.");
                        window.StartNavigationRefreshForSmoke();
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            !window.PublicationDestinationsForSmoke
                                .Any(item =>
                                    item.Name == stalePublicationName),
                            "Publication runtime-isolation fixture survived its cleanup refresh.");

                        window.NavigateForSmoke("公開履歴");
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        var publicationWhileEditing =
                            window.NavigationContentForSmoke!;
                        var profileAction =
                            publicationWhileEditing.GetVisualDescendants()
                                .OfType<Button>()
                                .Single(button =>
                                    AutomationProperties.GetName(button)
                                        == "公開先とアカウントを管理");
                        var publicationEditorFlyout =
                            profileAction.Flyout as Flyout
                            ?? throw new InvalidOperationException(
                                "Publication profile editor flyout missing.");
                        publicationEditorFlyout.ShowAt(profileAction);
                        Dispatcher.UIThread.RunJobs();
                        var publicationDraft =
                            (publicationEditorFlyout.Content as Control)!
                                .GetVisualDescendants()
                                .OfType<TextBox>()
                                .Single(box =>
                                    AutomationProperties.GetName(box)
                                        == "公開先の名前");
                        publicationDraft.Text = "unsaved-publication";
                        Require(
                            publicationEditorFlyout.IsOpen,
                            "Publication editor was not opened.");
                        window.StartNavigationRefreshForSmoke();
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            ReferenceEquals(
                                window.NavigationContentForSmoke,
                                publicationWhileEditing)
                            && publicationEditorFlyout.IsOpen
                            && publicationDraft.Text
                                == "unsaved-publication",
                            "Asynchronous Publication refresh discarded an active editor draft.");
                        publicationEditorFlyout.Hide();
                        for (var deferredPublicationPass = 0;
                             deferredPublicationPass < 30
                                 && ReferenceEquals(
                                     window.NavigationContentForSmoke,
                                     publicationWhileEditing);
                             deferredPublicationPass++)
                        {
                            Dispatcher.UIThread.RunJobs();
                            await Task.Delay(1);
                        }
                        Require(
                            !ReferenceEquals(
                                window.NavigationContentForSmoke,
                                publicationWhileEditing)
                            && !publicationEditorFlyout.IsOpen,
                            "Closing the protected Publication editor left a stale contextual view until another refresh.");

                        window.NavigateForSmoke("ライブラリ");
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                    }

                    var shellBeforeSettings =
                        window.CurrentShell;

                    window.NavigateForSmoke(
                        "設定");
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        window.WorkspacePageForSmoke
                            is Border
                        && window.IsWorkspacePageVisibleForSmoke
                        && window.IsNavigationPaneVisibleForSmoke
                        && window.PinnedNavigationUsesUnifiedSidebarForSmoke
                        && ProductAcceptanceFunctionalScenario
                            .SettingsNavigationMatchesLayout(window)
                        && !window.StatusSurfaceVisibleForSmoke
                        && window.WorkspacePageBoundsForSmoke.Width >= 500
                        && ReferenceEquals(
                            window.CurrentShell,
                            shellBeforeSettings)
                        && window.SettingsSnapshot.DataPaths.RootPath
                            == repeatedPaths.RootPath
                        && window.SettingsSnapshot.PersistedThumbnailStorageMode
                            == ThumbnailStorageMode.MemoryOnly
                        && window.SettingsSnapshot.ThumbnailCacheByteLimit
                            == (appHost.Settings.ResourcePolicy
                                    ?.ThumbnailCacheByteLimit
                                ?? appHost.ResourcePolicy
                                    .ThumbnailCacheByteLimit)
                        && window.SettingsSnapshot.EncodedThumbnailMemoryByteLimit
                            == (iteration == 0
                                ? 512L * 1024 * 1024
                                : appHost.ResourcePolicy
                                    .EncodedThumbnailMemoryByteLimit)
                        && window.SettingsSnapshot.DecodedThumbnailByteLimit
                            == (appHost.Settings.ResourcePolicy
                                    ?.DecodedThumbnailByteLimit
                                ?? appHost.ResourcePolicy
                                    .DecodedThumbnailByteLimit)
                        && window.SettingsSnapshot.ScanExtensions.Count > 0
                        && window.SettingsSnapshot.ScanExtensions.All(
                            extension =>
                                LibraryFileTypes.TryNormalizeExtension(
                                    extension,
                                    out _))
                        && window.SettingsSnapshot.HasActiveLibrary,
                        "Product Settings did not keep the unified desktop sidebar while opening as a clean main-workspace page without browse status chrome.");

                    if (iteration == 0)
                    {
                        // Real #792 regression: the same Settings destination
                        // must render correctly with a docked desktop sidebar
                        // AND with the compact pane hidden, without rebuilding
                        // the active Viewer shell or relaxing acceptance.
                        window.Width = 900;
                        window.Height = 600;
                        Dispatcher.UIThread.RunJobs();
                        window.NavigateForSmoke("設定");
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            window.IsCompactNavigationLayout
                            && ProductAcceptanceFunctionalScenario
                                .SettingsNavigationMatchesLayout(window)
                            && ReferenceEquals(
                                window.CurrentShell, shellBeforeSettings),
                            "Compact Settings did not hide the contextual sidebar while keeping the workspace page.");

                        window.Width = 1440;
                        window.Height = 900;
                        Dispatcher.UIThread.RunJobs();
                        window.NavigateForSmoke("設定");
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            window.IsNavigationPinnedForSmoke
                            && ProductAcceptanceFunctionalScenario
                                .SettingsNavigationMatchesLayout(window)
                            && ReferenceEquals(
                                window.CurrentShell, shellBeforeSettings),
                            "Wide pinned Settings did not preserve the unified sidebar and workspace page.");

                        var settingsWhileEditing =
                            window.WorkspacePageForSmoke;
                        var extensionDraft =
                            settingsWhileEditing.GetVisualDescendants()
                                .OfType<TextBox>()
                                .Single(box =>
                                    AutomationProperties.GetName(box)
                                        == "独自読み込み対象を入力");
                        extensionDraft.Text = ".unsaved";
                        Require(
                            extensionDraft.Focus(),
                            "Settings custom extension input was not keyboard focusable.");
                        window.StartNavigationRefreshForSmoke();
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            ReferenceEquals(
                                window.WorkspacePageForSmoke,
                                settingsWhileEditing)
                            && extensionDraft.IsFocused
                            && extensionDraft.Text == ".unsaved",
                            "Asynchronous Settings refresh destroyed the focused unsaved extension draft.");

                        // Once the user moves focus away from the editor,
                        // the next refresh must render fresh settings
                        // instead of freezing all future metadata updates.
                        var settingsNav =
                            window.GetVisualDescendants()
                                .OfType<Button>()
                                .First(button =>
                                    button.IsEffectivelyVisible
                                    && button.Classes.Contains("lumine-nav-item")
                                    && AutomationProperties.GetName(button)
                                        == "設定");
                        Require(
                            settingsNav.Focus(),
                            "Settings navigation focus could not leave the editor.");
                        for (var deferredSettingsPass = 0;
                             deferredSettingsPass < 30
                                 && ReferenceEquals(
                                     window.WorkspacePageForSmoke,
                                     settingsWhileEditing);
                             deferredSettingsPass++)
                        {
                            Dispatcher.UIThread.RunJobs();
                            await Task.Delay(1);
                        }
                        Require(
                            !ReferenceEquals(
                                window.WorkspacePageForSmoke,
                                settingsWhileEditing)
                            && settingsNav.IsFocused,
                            "Leaving the Settings editor did not automatically replay a deferred refresh or preserve global focus.");
                        window.StartNavigationRefreshForSmoke();
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            !ReferenceEquals(
                                window.WorkspacePageForSmoke,
                                settingsWhileEditing)
                            && settingsNav.IsFocused,
                            "Leaving the Settings editor did not resume metadata refresh or stole global focus.");
                    }

                    var settingsText =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .ToArray();
                    var advancedSettings =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<Expander>()
                            .FirstOrDefault(
                                expander =>
                                    string.Equals(
                                        expander.Header as string,
                                        "詳細設定",
                                        StringComparison.Ordinal))
                        ?? throw new InvalidOperationException(
                            "Product Settings did not expose the advanced performance/cache disclosure.");

                    var settingsFieldNames =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<ComboBox>()
                            .Select(
                                AutomationProperties.GetName)
                            .Where(
                                static name =>
                                    !string.IsNullOrWhiteSpace(name))
                            .ToHashSet(
                                StringComparer.Ordinal);
                    Require(
                        settingsFieldNames.Contains("表示")
                        && settingsFieldNames.Contains("密度")
                        && settingsFieldNames.Contains("並び順"),
                        "Visible Settings fields lost accessible names tied to their visual labels.");

                    var settingsScroll =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<ScrollViewer>()
                            .FirstOrDefault(
                                scroll =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            scroll),
                                        "設定スクロール",
                                        StringComparison.Ordinal));
                    var settingsContent =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<StackPanel>()
                            .FirstOrDefault(
                                panel =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            panel),
                                        "設定コンテンツ",
                                        StringComparison.Ordinal));
                    var viewerDefaultsGroup =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<WrapPanel>()
                            .FirstOrDefault(
                                panel =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            panel),
                                        "表示設定グループ",
                                        StringComparison.Ordinal));
                    Require(
                        settingsScroll is not null
                        && settingsScroll.Offset.Y <= 0.5
                        && settingsContent is not null
                        && settingsContent.Bounds.Width <= 720.5
                        && viewerDefaultsGroup is not null
                        && viewerDefaultsGroup.Children.Count == 3,
                        "Settings did not open at the top with capped content width and one grouped display-preference form.");

                    var settingsSections =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<StackPanel>()
                            .Where(
                                panel =>
                                    (AutomationProperties.GetName(
                                        panel)
                                    ?? string.Empty)
                                    .StartsWith(
                                        "設定セクション ",
                                        StringComparison.Ordinal))
                            .ToArray();
                    var settingsGroups =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<Border>()
                            .Where(
                                border =>
                                    (AutomationProperties.GetName(
                                        border)
                                    ?? string.Empty)
                                    .StartsWith(
                                        "設定グループ ",
                                        StringComparison.Ordinal))
                            .ToArray();
                    Require(
                        settingsSections.Length == 4
                        && settingsGroups.Length == 4
                        && settingsSections.All(
                            static section =>
                                section.Children.Count == 2
                                && section.Spacing
                                    >= LumineDesign.Space8)
                        && settingsGroups.All(
                            static group =>
                                group.Classes.Contains(
                                    "lumine-settings-group")
                                && group.BorderThickness
                                    == new Thickness(0)),
                        "Settings regressed from four quiet grouped sections back to card-heavy or ad-hoc surfaces.");

                    var dataSettingsGroup = settingsGroups.Single(group =>
                        AutomationProperties.GetName(group) == "設定グループ ライブラリとデータ");
                    void RequireDerivativeDestinationCommands(string label)
                    {
                        Require(dataSettingsGroup.GetVisualDescendants().OfType<Button>().Count(button =>
                            AutomationProperties.GetName(button) == label + "出力先を選択") == 1 &&
                            dataSettingsGroup.GetVisualDescendants().OfType<Button>().Count(button =>
                            AutomationProperties.GetName(button) == label + "出力先設定を解除") == 1,
                            "Derivative export destinations must be distinct accessible commands in the existing data group.");
                    }
                    RequireDerivativeDestinationCommands("モザイク");
                    RequireDerivativeDestinationCommands("透かし");



                    var scanExtensionControls =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<CheckBox>()
                            .Where(
                                check =>
                                    (AutomationProperties.GetName(
                                        check)
                                    ?? string.Empty)
                                    .StartsWith(
                                        "読み込み対象 .",
                                        StringComparison.Ordinal))
                            .ToArray();
                    var customExtensionInput =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<TextBox>()
                            .FirstOrDefault(
                                input =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            input),
                                        "独自読み込み対象を入力",
                                        StringComparison.Ordinal));
                    var addCustomExtension =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<Button>()
                            .FirstOrDefault(
                                button =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            button),
                                        "独自読み込み対象を追加",
                                        StringComparison.Ordinal));
                    var customExtensionList =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<WrapPanel>()
                            .FirstOrDefault(
                                panel =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            panel),
                                        "独自読み込み対象一覧",
                                        StringComparison.Ordinal));
                    Require(
                        scanExtensionControls.Length
                            == LibraryFileTypes.DefaultExtensions.Count
                        && scanExtensionControls.Any(
                            check =>
                                string.Equals(
                                    check.Content as string,
                                    ".bmp",
                                    StringComparison.Ordinal))
                        && customExtensionInput is not null
                        && addCustomExtension is not null
                        && customExtensionList is not null
                        && window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<Button>()
                            .Any(
                                button =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            button),
                                        "現在のライブラリを再スキャン",
                                        StringComparison.Ordinal)
                                    && button.IsEnabled),
                        "Product Settings did not expose built-in/custom scan-extension controls and the active-library rescan action.");

                    var scanActionGroup =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<StackPanel>()
                            .FirstOrDefault(
                                panel =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            panel),
                                        "読み込み対象アクション",
                                        StringComparison.Ordinal));
                    Require(
                        scanActionGroup is not null
                        && scanActionGroup
                            .GetVisualDescendants()
                            .OfType<Button>()
                            .Any(
                                button =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            button),
                                        "読み込み対象を保存",
                                        StringComparison.Ordinal))
                        && scanActionGroup
                            .GetVisualDescendants()
                            .OfType<Button>()
                            .Any(
                                button =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            button),
                                        "現在のライブラリを再スキャン",
                                        StringComparison.Ordinal)),
                        "Settings scan-target save/rescan feedback/actions were not kept in one form footer.");

                    var cacheBasicGroup =
                        window.WorkspacePageForSmoke
                            .GetVisualDescendants()
                            .OfType<StackPanel>()
                            .FirstOrDefault(
                                panel =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            panel),
                                        "キャッシュ基本設定",
                                        StringComparison.Ordinal));
                    Require(
                        cacheBasicGroup is not null
                        && cacheBasicGroup.Children
                            .OfType<CheckBox>()
                            .Any(),
                        "Settings cache basics were not separated from the advanced disclosure.");


                    customExtensionInput!.Text =
                        "JFIF";
                    addCustomExtension!.RaiseEvent(
                        new RoutedEventArgs(
                            Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        string.IsNullOrEmpty(
                            customExtensionInput.Text),
                        "Custom scan-extension editor did not normalize and stage JFIF.");

                    var customRemoval =
                        customExtensionList!.Children
                            .OfType<Button>()
                            .FirstOrDefault(
                                button =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            button),
                                        "独自読み込み対象 .jfif を削除",
                                        StringComparison.Ordinal));
                    Require(
                        customRemoval is not null,
                        "Custom scan-extension editor did not expose the staged JFIF removal action.");
                    customRemoval!.RaiseEvent(
                        new RoutedEventArgs(
                            Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        !customExtensionList.Children
                            .OfType<Button>()
                            .Any(
                                button =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            button),
                                        "独自読み込み対象 .jfif を削除",
                                        StringComparison.Ordinal)),
                        "Custom scan-extension removal did not update the staged Settings state.");


                    // Source-of-truth scan extension changes must not
                    // rebuild this Settings form after a real Save click.
                    // A rebuild would discard the save result and detach
                    // the focus target and still-staged custom editor.
                    if (iteration == 0)
                    {
                        var scanSettingsPage =
                            window.WorkspacePageForSmoke;
                        var originalScanExtensions =
                            window.SettingsSnapshot.ScanExtensions.ToArray();
                        var bmpSelector =
                            scanExtensionControls.Single(check =>
                                string.Equals(
                                    check.Content as string,
                                    ".bmp",
                                    StringComparison.Ordinal));
                        var originalBmp = bmpSelector.IsChecked == true;
                        var scanSaveButton =
                            scanActionGroup!
                                .GetVisualDescendants()
                                .OfType<Button>()
                                .Single(button =>
                                    AutomationProperties.GetName(button)
                                        == "読み込み対象を保存");

                        async Task VerifyScanExtensionSaveAsync(
                            bool expectedBmp)
                        {
                            bmpSelector.IsChecked = expectedBmp;
                            scanSaveButton.BringIntoView();
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                scanSaveButton.Focus(),
                                "Mounted Settings scan Save command was not keyboard focusable.");
                            scanSaveButton.RaiseEvent(
                                new RoutedEventArgs(Button.ClickEvent));
                            for (var scanSavePass = 0;
                                 scanSavePass < 200;
                                 scanSavePass++)
                            {
                                Dispatcher.UIThread.RunJobs();
                                var resolved =
                                    ScanExtensionPreference.Resolve(
                                        appHost.Settings,
                                        out _);
                                if (scanSaveButton.IsEnabled
                                    && resolved.Contains(
                                        ".bmp",
                                        StringComparer.OrdinalIgnoreCase)
                                        == expectedBmp
                                    && window.SettingsSnapshot.ScanExtensions
                                        .SequenceEqual(resolved))
                                {
                                    break;
                                }

                                await Task.Delay(5);
                            }

                            // Drain navigation work to catch accidental
                            // asynchronous replacement *after* the value
                            // was persisted.
                            await window.NavigationRefreshForSmokeAsync();
                            Dispatcher.UIThread.RunJobs();
                            var actualScanExtensions =
                                ScanExtensionPreference.Resolve(
                                    appHost.Settings,
                                    out _);
                            Require(
                                ReferenceEquals(
                                    window.WorkspacePageForSmoke,
                                    scanSettingsPage)
                                && scanSaveButton.IsEnabled
                                && scanSaveButton.IsFocused
                                && bmpSelector.IsChecked == expectedBmp
                                && actualScanExtensions.Contains(
                                    ".bmp",
                                    StringComparer.OrdinalIgnoreCase)
                                    == expectedBmp
                                && window.SettingsSnapshot.ScanExtensions
                                    .SequenceEqual(actualScanExtensions)
                                && scanSettingsPage!
                                    .GetVisualDescendants()
                                    .OfType<TextBlock>()
                                    .Any(block =>
                                        block.Text ==
                                        "読み込み対象を保存しました。既存indexを更新する場合は再スキャンしてください。"),
                                "Saving scan extensions recreated Settings, lost keyboard/save feedback or persisted a different scan policy. "
                                + $"samePage={ReferenceEquals(window.WorkspacePageForSmoke, scanSettingsPage)}, "
                                + $"saveEnabled={scanSaveButton.IsEnabled}, saveFocused={scanSaveButton.IsFocused}, "
                                + $"bmpControl={bmpSelector.IsChecked}, expectedBmp={expectedBmp}, "
                                + $"savedBmp={actualScanExtensions.Contains(".bmp", StringComparer.OrdinalIgnoreCase)}, "
                                + $"snapshotMatches={window.SettingsSnapshot.ScanExtensions.SequenceEqual(actualScanExtensions)}, "
                                + $"confirmationVisible={scanSettingsPage!.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text == "読み込み対象を保存しました。既存indexを更新する場合は再スキャンしてください。")}.");
                        }

                        await VerifyScanExtensionSaveAsync(!originalBmp);
                        await VerifyScanExtensionSaveAsync(originalBmp);
                        // The original active policy may have a
                        // different display order from the canonical
                        // persisted setting (built-ins first, custom
                        // extensions sorted). Scan eligibility depends
                        // on normalized membership, not list ordering.
                        Require(
                            window.SettingsSnapshot.ScanExtensions
                                .ToHashSet(StringComparer.OrdinalIgnoreCase)
                                .SetEquals(originalScanExtensions)
                            && ScanExtensionPreference.Resolve(
                                    appHost.Settings,
                                    out _)
                                .ToHashSet(StringComparer.OrdinalIgnoreCase)
                                .SetEquals(originalScanExtensions),
                            "Mounted scan-target save did not restore the original effective extension set.");
                    }

                    if (iteration == 0)
                    {
                        // Real mounted checkbox: cancellation must not
                        // display success or leave an uncommitted cache
                        // mode selected. A later failure must roll back
                        // to the *last* successful save, not the snapshot
                        // captured when the page was first created.
                        var modeSaveAttempts = 0;
                        var committedMode =
                            ThumbnailStorageMode.MemoryOnly;
                        var modeSettingsPage =
                            ProductSettingsView.Create(
                                window.SettingsSnapshot,
                                _ => Task.CompletedTask,
                                mode =>
                                {
                                    modeSaveAttempts++;
                                    if (modeSaveAttempts == 1)
                                    {
                                        return Task.FromException(
                                            new OperationCanceledException(
                                                "Simulated decline"));
                                    }

                                    if (modeSaveAttempts == 3)
                                    {
                                        return Task.FromException(
                                            new IOException(
                                                "Simulated settings write failure"));
                                    }

                                    committedMode = mode;
                                    return Task.CompletedTask;
                                },
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                () => Task.CompletedTask,
                                () => Task.FromResult(window.SettingsSnapshot.CacheStats),
                                () => Task.CompletedTask);
                        var modeSettingsWindow = new Window
                        {
                            Width = 900,
                            Height = 900,
                            Content = modeSettingsPage
                        };
                        modeSettingsWindow.Show();
                        try
                        {
                            Dispatcher.UIThread.RunJobs();
                            var modeToggle =
                                modeSettingsPage.GetVisualDescendants()
                                    .OfType<CheckBox>()
                                    .Single(check =>
                                        string.Equals(
                                            check.Content as string,
                                            "表示用サムネイルを次回起動後も再利用する",
                                            StringComparison.Ordinal));
                            Require(
                                modeToggle.IsChecked == false,
                                "Thumbnail cache mode fixture did not start MemoryOnly.");
                            bool HasModeStatus(string expected) =>
                                modeSettingsPage.GetVisualDescendants()
                                    .OfType<TextBlock>()
                                    .Any(text => text.Text == expected);

                            modeToggle.IsChecked = true;
                            modeToggle.RaiseEvent(
                                new RoutedEventArgs(
                                    Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                modeSaveAttempts == 1
                                && committedMode
                                    == ThumbnailStorageMode.MemoryOnly
                                && modeToggle.IsEnabled
                                && modeToggle.IsChecked == false
                                && HasModeStatus(
                                    "変更をキャンセルしました。")
                                && !HasModeStatus(
                                    "キャッシュ方式を保存しました。次回起動から有効です。"),
                                "Declining cache persistence falsely reported success or left an unsaved toggle.");

                            modeToggle.IsChecked = true;
                            modeToggle.RaiseEvent(
                                new RoutedEventArgs(
                                    Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                modeSaveAttempts == 2
                                && committedMode
                                    == ThumbnailStorageMode.PersistentDisk
                                && modeToggle.IsEnabled
                                && modeToggle.IsChecked == true
                                && HasModeStatus(
                                    "キャッシュ方式を保存しました。次回起動から有効です。"),
                                "Confirmed cache mode was not shown as saved.");

                            modeToggle.IsChecked = false;
                            modeToggle.RaiseEvent(
                                new RoutedEventArgs(
                                    Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                modeSaveAttempts == 3
                                && committedMode
                                    == ThumbnailStorageMode.PersistentDisk
                                && modeToggle.IsChecked == true
                                && HasModeStatus(
                                    "保存できませんでした。もう一度お試しください。"),
                                "Failed cache mode write did not restore the most recent committed state.");

                            modeToggle.IsChecked = false;
                            modeToggle.RaiseEvent(
                                new RoutedEventArgs(
                                    Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                modeSaveAttempts == 4
                                && committedMode
                                    == ThumbnailStorageMode.MemoryOnly
                                && modeToggle.IsEnabled
                                && modeToggle.IsChecked == false
                                && HasModeStatus(
                                    "キャッシュ方式を保存しました。次回起動から有効です。"),
                                "Cache mode toggle did not recover after an error.");
                        }
                        finally
                        {
                            modeSettingsWindow.Close();
                            Dispatcher.UIThread.RunJobs();
                        }
                    }

                    if (iteration == 0)
                    {
                        // Test the real mounted cache deletion action through
                        // a declined confirmation and a measured post-prune
                        // stats result. A cancelled action must never say
                        // "deleted", nor change the displayed disk usage.
                        var cacheDeleteAttempts = 0;
                        var measuredCacheAfter =
                            new ThumbnailCacheStats(
                                5,
                                5L * 1024 * 1024,
                                0);
                        var clearSettingsPage =
                            ProductSettingsView.Create(
                                window.SettingsSnapshot,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                () => Task.CompletedTask,
                                () =>
                                {
                                    cacheDeleteAttempts++;
                                    return cacheDeleteAttempts == 1
                                        ? Task.FromException<ThumbnailCacheStats>(
                                            new OperationCanceledException(
                                                "Simulated deletion decline"))
                                        : Task.FromResult(measuredCacheAfter);
                                },
                                () => Task.CompletedTask,
                                new HashSet<string>(
                                    StringComparer.Ordinal)
                                {
                                    "詳細設定"
                                });
                        var clearSettingsWindow = new Window
                        {
                            Width = 900,
                            Height = 900,
                            Content = clearSettingsPage
                        };
                        clearSettingsWindow.Show();
                        try
                        {
                            Dispatcher.UIThread.RunJobs();
                            var clearExpander =
                                clearSettingsPage.GetVisualDescendants()
                                    .OfType<Expander>()
                                    .Single(e =>
                                        string.Equals(
                                            e.Header as string,
                                            "詳細設定",
                                            StringComparison.Ordinal));
                            var clearCommand =
                                clearSettingsPage.GetVisualDescendants()
                                    .OfType<Button>()
                                    .Single(button =>
                                        string.Equals(
                                            button.Content as string,
                                            "表示用キャッシュを削除",
                                            StringComparison.Ordinal));
                            var cacheInfo =
                                clearSettingsPage.GetVisualDescendants()
                                    .OfType<TextBlock>()
                                    .Single(block =>
                                        (block.Text ?? string.Empty)
                                            .StartsWith(
                                                "現在のキャッシュ: ",
                                                StringComparison.Ordinal));
                            var initialCacheInfo = cacheInfo.Text;
                            bool ShowsCacheMessage(string message) =>
                                clearSettingsPage.GetVisualDescendants()
                                    .OfType<TextBlock>()
                                    .Any(block => block.Text == message);

                            Require(
                                clearExpander.IsExpanded
                                && clearCommand.IsEffectivelyVisible,
                                "Mounted cache clear disclosure did not expose the action.");

                            clearCommand.RaiseEvent(
                                new RoutedEventArgs(
                                    Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                cacheDeleteAttempts == 1
                                && clearCommand.IsEnabled
                                && clearExpander.IsExpanded
                                && cacheInfo.Text == initialCacheInfo
                                && ShowsCacheMessage(
                                    "削除をキャンセルしました。")
                                && !ShowsCacheMessage(
                                    "表示用キャッシュを削除しました。元画像・タグ・評価・公開履歴などのユーザーデータは変更していません。"),
                                "Cancelled cache deletion changed the displayed usage or falsely reported success.");

                            clearCommand.RaiseEvent(
                                new RoutedEventArgs(
                                    Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                cacheDeleteAttempts == 2
                                && clearCommand.IsEnabled
                                && clearExpander.IsExpanded
                                && cacheInfo.Text ==
                                    "現在のキャッシュ: 5ファイル / 5 MiB"
                                && ShowsCacheMessage(
                                    "表示用キャッシュを削除しました。元画像・タグ・評価・公開履歴などのユーザーデータは変更していません。")
                                && ReferenceEquals(
                                    clearSettingsWindow.Content,
                                    clearSettingsPage),
                                "Successful cache prune did not refresh the visible measured usage while retaining the mounted Settings view and confirmation.");
                        }
                        finally
                        {
                            clearSettingsWindow.Close();
                            Dispatcher.UIThread.RunJobs();
                        }
                    }

                    if (iteration == 0)
                    {
                        // The real advanced Settings selectors must not
                        // display a budget that the settings store rejected.
                        // Programmatic rollback raises SelectionChanged:
                        // it must not trigger a second write or false success.
                        var budgetRollbackSnapshot =
                            window.SettingsSnapshot;
                        var budgetWriteCounts = new int[3];
                        var committedBudgets = new long[]
                        {
                            budgetRollbackSnapshot.ThumbnailCacheByteLimit,
                            budgetRollbackSnapshot.EncodedThumbnailMemoryByteLimit,
                            budgetRollbackSnapshot.DecodedThumbnailByteLimit
                        };
                        Task SaveBudgetForRollbackAsync(
                            int budgetIndex,
                            long bytes)
                        {
                            budgetWriteCounts[budgetIndex]++;
                            if (budgetWriteCounts[budgetIndex] is 1 or 3)
                            {
                                return Task.FromException(
                                    new IOException(
                                        "Simulated budget persistence failure"));
                            }

                            committedBudgets[budgetIndex] = bytes;
                            return Task.CompletedTask;
                        }

                        var rollbackSettingsPage =
                            ProductSettingsView.Create(
                                budgetRollbackSnapshot,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                bytes => SaveBudgetForRollbackAsync(
                                    0, bytes),
                                bytes => SaveBudgetForRollbackAsync(
                                    1, bytes),
                                bytes => SaveBudgetForRollbackAsync(
                                    2, bytes),
                                _ => Task.CompletedTask,
                                () => Task.CompletedTask,
                                () => Task.FromResult(
                                    budgetRollbackSnapshot.CacheStats),
                                () => Task.CompletedTask,
                                new HashSet<string>(
                                    StringComparer.Ordinal)
                                {
                                    "詳細設定"
                                });
                        var rollbackSettingsWindow = new Window
                        {
                            Width = 900,
                            Height = 900,
                            Content = rollbackSettingsPage
                        };
                        rollbackSettingsWindow.Show();
                        try
                        {
                            Dispatcher.UIThread.RunJobs();
                            var rollbackDisclosure =
                                rollbackSettingsPage
                                    .GetVisualDescendants()
                                    .OfType<Expander>()
                                    .Single(expander =>
                                        string.Equals(
                                            expander.Header as string,
                                            "詳細設定",
                                            StringComparison.Ordinal));
                            var budgetNames =
                                AppSmokeExpected.CacheBudgetFieldLabels;
                            var budgetSuccessTexts =
                                AppSmokeExpected.CacheBudgetConfirmationLabels;
                            bool HasRollbackStatus(string message) =>
                                rollbackSettingsPage
                                    .GetVisualDescendants()
                                    .OfType<TextBlock>()
                                    .Any(block => block.Text == message);
                            for (var budgetIndex = 0;
                                 budgetIndex < budgetNames.Length;
                                 budgetIndex++)
                            {
                                var selector =
                                    rollbackSettingsPage
                                        .GetVisualDescendants()
                                        .OfType<ComboBox>()
                                        .Single(combo =>
                                            AutomationProperties.GetName(combo)
                                                == budgetNames[budgetIndex]);
                                var initialIndex =
                                    selector.SelectedIndex;
                                var alternateIndex =
                                    initialIndex == 0 ? 1 : 0;
                                var startingBytes =
                                    committedBudgets[budgetIndex];
                                Require(
                                    rollbackDisclosure.IsExpanded
                                    && selector.IsEffectivelyVisible
                                    && initialIndex >= 0,
                                    $"Budget rollback fixture missing {budgetNames[budgetIndex]}.");

                                selector.SelectedIndex = alternateIndex;
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    budgetWriteCounts[budgetIndex] == 1
                                    && selector.IsEnabled
                                    && selector.SelectedIndex == initialIndex
                                    && committedBudgets[budgetIndex]
                                        == startingBytes
                                    && HasRollbackStatus(
                                        budgetIndex == 2
                                            ? "先読み用メモリ上限を保存できませんでした。もう一度お試しください。"
                                            : "保存できませんでした。もう一度お試しください。"),
                                    $"Failed {budgetNames[budgetIndex]} write was not rolled back or caused a duplicate write.");

                                selector.SelectedIndex = alternateIndex;
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    budgetWriteCounts[budgetIndex] == 2
                                    && committedBudgets[budgetIndex]
                                        != startingBytes
                                    && selector.SelectedIndex
                                        == alternateIndex
                                    && HasRollbackStatus(
                                        budgetSuccessTexts[budgetIndex]),
                                    $"Retry of {budgetNames[budgetIndex]} was not successfully committed.");

                                var newlyCommittedBytes =
                                    committedBudgets[budgetIndex];
                                selector.SelectedIndex = initialIndex;
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    budgetWriteCounts[budgetIndex] == 3
                                    && committedBudgets[budgetIndex]
                                        == newlyCommittedBytes
                                    && selector.SelectedIndex
                                        == alternateIndex
                                    && selector.IsEnabled,
                                    $"Failed later {budgetNames[budgetIndex]} write did not restore the last successfully committed value.");

                                selector.SelectedIndex = initialIndex;
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    budgetWriteCounts[budgetIndex] == 4
                                    && committedBudgets[budgetIndex]
                                        == startingBytes
                                    && selector.SelectedIndex == initialIndex
                                    && HasRollbackStatus(
                                        budgetSuccessTexts[budgetIndex])
                                    && ReferenceEquals(
                                        rollbackSettingsWindow.Content,
                                        rollbackSettingsPage)
                                    && rollbackDisclosure.IsExpanded,
                                    $"Recovery of {budgetNames[budgetIndex]} did not retain the mounted form or restore the initial value.");
                            }
                        }
                        finally
                        {
                            rollbackSettingsWindow.Close();
                            Dispatcher.UIThread.RunJobs();
                        }
                    }

                    if (iteration == 0)
                    {
                        // An explicit Settings preference write may fail
                        // while Browse's quick controls use a best-effort
                        // policy. The mounted Settings page must never
                        // report that rejected values were saved.
                        var initialDisplayDefaults =
                            window.SettingsSnapshot.ViewerDefaults;
                        var committedDisplayDefaults =
                            initialDisplayDefaults;
                        var viewerWriteCounts = new int[3];
                        var activeViewerField = -1;
                        Task SaveDisplayDefaultsForSmokeAsync(
                            BrowsePreferences requested)
                        {
                            viewerWriteCounts[activeViewerField]++;
                            if (viewerWriteCounts[activeViewerField]
                                is 1 or 3)
                            {
                                return Task.FromException(
                                    new IOException(
                                        "Simulated viewer defaults store failure"));
                            }

                            committedDisplayDefaults = requested;
                            return Task.CompletedTask;
                        }

                        var displaySettingsPage =
                            ProductSettingsView.Create(
                                window.SettingsSnapshot,
                                SaveDisplayDefaultsForSmokeAsync,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                () => Task.CompletedTask,
                                () => Task.FromResult(
                                    window.SettingsSnapshot.CacheStats),
                                () => Task.CompletedTask);
                        var displaySettingsWindow = new Window
                        {
                            Width = 900,
                            Height = 900,
                            Content = displaySettingsPage
                        };
                        displaySettingsWindow.Show();
                        try
                        {
                            Dispatcher.UIThread.RunJobs();
                            var displayNames =
                                AppSmokeExpected.ViewerDefaultFieldLabels;
                            var displayControls =
                                displayNames.Select(name =>
                                    displaySettingsPage
                                        .GetVisualDescendants()
                                        .OfType<ComboBox>()
                                        .Single(combo =>
                                            AutomationProperties.GetName(
                                                combo) == name))
                                    .ToArray();
                            bool HasDisplaySaveStatus(string message) =>
                                displaySettingsPage
                                    .GetVisualDescendants()
                                    .OfType<TextBlock>()
                                    .Any(text => text.Text == message);
                            for (var displayField = 0;
                                 displayField < displayControls.Length;
                                 displayField++)
                            {
                                activeViewerField = displayField;
                                var control =
                                    displayControls[displayField];
                                var initialIndex =
                                    control.SelectedIndex;
                                var alternateIndex =
                                    initialIndex == 0 ? 1 : 0;
                                var previouslySaved =
                                    committedDisplayDefaults;

                                Require(
                                    initialIndex >= 0,
                                    $"Mounted Viewer default selector missing: {displayNames[displayField]}.");

                                control.SelectedIndex =
                                    alternateIndex;
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    viewerWriteCounts[displayField] == 1
                                    && committedDisplayDefaults
                                        == previouslySaved
                                    && control.SelectedIndex
                                        == initialIndex
                                    && displayControls.All(
                                        combo => combo.IsEnabled)
                                    && HasDisplaySaveStatus(
                                        "保存できませんでした。もう一度お試しください。")
                                    && !HasDisplaySaveStatus(
                                        "閲覧の既定値を保存しました。"),
                                    $"Failed {displayNames[displayField]} write left an uncommitted choice or false success.");

                                control.SelectedIndex =
                                    alternateIndex;
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    viewerWriteCounts[displayField] == 2
                                    && committedDisplayDefaults
                                        != previouslySaved
                                    && control.SelectedIndex
                                        == alternateIndex
                                    && HasDisplaySaveStatus(
                                        "閲覧の既定値を保存しました。"),
                                    $"Retry of {displayNames[displayField]} did not save preferences.");

                                var mostRecentlySaved =
                                    committedDisplayDefaults;
                                control.SelectedIndex =
                                    initialIndex;
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    viewerWriteCounts[displayField] == 3
                                    && committedDisplayDefaults
                                        == mostRecentlySaved
                                    && control.SelectedIndex
                                        == alternateIndex
                                    && HasDisplaySaveStatus(
                                        "保存できませんでした。もう一度お試しください。"),
                                    $"Later failed {displayNames[displayField]} write did not restore the most recent persisted preference.");

                                control.SelectedIndex =
                                    initialIndex;
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    viewerWriteCounts[displayField] == 4
                                    && committedDisplayDefaults
                                        == previouslySaved
                                    && control.SelectedIndex
                                        == initialIndex
                                    && HasDisplaySaveStatus(
                                        "閲覧の既定値を保存しました。")
                                    && displayControls.All(
                                        combo => combo.IsEnabled)
                                    && ReferenceEquals(
                                        displaySettingsWindow.Content,
                                        displaySettingsPage),
                                    $"Recovery of {displayNames[displayField]} did not restore the original Viewer defaults on the mounted page.");
                            }

                            Require(
                                committedDisplayDefaults
                                    == initialDisplayDefaults,
                                "Display default rollback fixture did not restore the initial committed preferences.");
                        }
                        finally
                        {
                            displaySettingsWindow.Close();
                            Dispatcher.UIThread.RunJobs();
                        }
                    }

                    if (iteration == 0)
                    {
                        // The real Settings ComboBoxes temporarily disable
                        // themselves during saves. A keyboard-focused field
                        // must remain navigable after save or error; a later
                        // deliberate focus change must not be overridden.
                        var focusedSettingsPage =
                            ProductSettingsView.Create(
                                window.SettingsSnapshot,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                () => Task.CompletedTask,
                                () => Task.FromResult(
                                    window.SettingsSnapshot.CacheStats),
                                () => Task.CompletedTask,
                                new HashSet<string>(
                                    StringComparer.Ordinal)
                                {
                                    "詳細設定"
                                });
                        var focusedSettingsWindow = new Window
                        {
                            Width = 900,
                            Height = 900,
                            Content = focusedSettingsPage
                        };
                        focusedSettingsWindow.Show();
                        try
                        {
                            Dispatcher.UIThread.RunJobs();
                            var focusedSelectorNames = AppSmokeExpected.SettingsFocusFieldLabels;
                            foreach (var fieldName in focusedSelectorNames)
                            {
                                var field =
                                    focusedSettingsPage
                                        .GetVisualDescendants()
                                        .OfType<ComboBox>()
                                        .Single(selector =>
                                            AutomationProperties.GetName(
                                                selector) == fieldName);
                                Require(
                                    field.IsEffectivelyVisible
                                    && field.Focus(),
                                    $"Settings selector was not keyboard-focusable before save: {fieldName}.");
                                var priorIndex = field.SelectedIndex;
                                var alternateIndex =
                                    priorIndex == 0 ? 1 : 0;
                                field.SelectedIndex = alternateIndex;
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    field.IsEnabled
                                    && field.IsFocused
                                    && field.SelectedIndex == alternateIndex,
                                    $"Settings selector lost keyboard focus after save: {fieldName}.");
                                field.SelectedIndex = priorIndex;
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    field.IsEnabled
                                    && field.IsFocused
                                    && field.SelectedIndex == priorIndex,
                                    $"Settings selector lost keyboard focus while restoring: {fieldName}.");
                            }
                            Require(
                                ReferenceEquals(
                                    focusedSettingsWindow.Content,
                                    focusedSettingsPage),
                                "Settings saves replaced the mounted controls while returning keyboard focus.");
                        }
                        finally
                        {
                            focusedSettingsWindow.Close();
                            Dispatcher.UIThread.RunJobs();
                        }
                    }

                    if (iteration == 0)
                    {
                        // Real action controls also disable themselves
                        // during asynchronous persistence, pruning and
                        // library rescans. Keep keyboard focus for both
                        // success and cancellation/failure on a mounted
                        // page; no process or library mutation is needed.
                        var actionSettingsSnapshot =
                            window.SettingsSnapshot;
                        var cacheModeActions = 0;
                        var pruneActions = 0;
                        var rescanActions = 0;
                        var scanSaveActions = 0;
                        var actionSettingsPage =
                            ProductSettingsView.Create(
                                actionSettingsSnapshot,
                                _ => Task.CompletedTask,
                                _ =>
                                {
                                    cacheModeActions++;
                                    return cacheModeActions == 2
                                        ? Task.FromException(
                                            new OperationCanceledException(
                                                "Simulated disk-cache opt-in decline"))
                                        : Task.CompletedTask;
                                },
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ => Task.CompletedTask,
                                _ =>
                                {
                                    scanSaveActions++;
                                    return scanSaveActions == 2
                                        ? Task.FromException(
                                            new IOException(
                                                "Simulated scan-target save failure"))
                                        : Task.CompletedTask;
                                },
                                () =>
                                {
                                    rescanActions++;
                                    return rescanActions == 2
                                        ? Task.FromException(
                                            new IOException(
                                                "Simulated rescan failure"))
                                        : Task.CompletedTask;
                                },
                                () =>
                                {
                                    pruneActions++;
                                    return pruneActions == 2
                                        ? Task.FromException<ThumbnailCacheStats>(
                                            new OperationCanceledException(
                                                "Simulated cache-clear decline"))
                                        : Task.FromResult(
                                            actionSettingsSnapshot.CacheStats);
                                },
                                () => Task.CompletedTask,
                                new HashSet<string>(
                                    StringComparer.Ordinal)
                                {
                                    "詳細設定"
                                });
                        var actionSettingsWindow = new Window
                        {
                            Width = 900,
                            Height = 900,
                            Content = actionSettingsPage
                        };
                        actionSettingsWindow.Show();
                        try
                        {
                            Dispatcher.UIThread.RunJobs();
                            var modeAction =
                                actionSettingsPage.GetVisualDescendants()
                                    .OfType<CheckBox>()
                                    .Single(check =>
                                        string.Equals(
                                            check.Content as string,
                                            "表示用サムネイルを次回起動後も再利用する",
                                            StringComparison.Ordinal));
                            var pruneAction =
                                actionSettingsPage.GetVisualDescendants()
                                    .OfType<Button>()
                                    .Single(button =>
                                        string.Equals(
                                            button.Content as string,
                                            "表示用キャッシュを削除",
                                            StringComparison.Ordinal));
                            var rescanAction =
                                actionSettingsPage.GetVisualDescendants()
                                    .OfType<Button>()
                                    .Single(button =>
                                        AutomationProperties.GetName(button)
                                            == "現在のライブラリを再スキャン");
                            var scanSaveAction =
                                actionSettingsPage.GetVisualDescendants()
                                    .OfType<Button>()
                                    .Single(button =>
                                        AutomationProperties.GetName(button)
                                            == "読み込み対象を保存");
                            var originalCacheMode =
                                modeAction.IsChecked == true;
                            Require(
                                actionSettingsSnapshot.HasActiveLibrary
                                && rescanAction.IsEnabled
                                && pruneAction.IsEffectivelyVisible,
                                "Mounted Settings action focus fixture requires a scan-enabled library and expanded advanced cache controls.");

                            Require(
                                modeAction.Focus(),
                                "Cache mode checkbox did not accept keyboard focus.");
                            modeAction.IsChecked = !originalCacheMode;
                            modeAction.RaiseEvent(
                                new RoutedEventArgs(Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                cacheModeActions == 1
                                && modeAction.IsEnabled
                                && modeAction.IsFocused
                                && modeAction.IsChecked == !originalCacheMode,
                                "Successful cache mode save lost keyboard focus or toggle state.");
                            modeAction.IsChecked = originalCacheMode;
                            modeAction.RaiseEvent(
                                new RoutedEventArgs(Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                cacheModeActions == 2
                                && modeAction.IsEnabled
                                && modeAction.IsFocused
                                && modeAction.IsChecked == !originalCacheMode,
                                "Cancelled cache mode save lost focus or failed to restore committed state.");

                            Require(
                                pruneAction.Focus(),
                                "Cache-clear command did not accept keyboard focus.");
                            pruneAction.RaiseEvent(
                                new RoutedEventArgs(Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                pruneActions == 1
                                && pruneAction.IsEnabled
                                && pruneAction.IsFocused,
                                "Successful cache prune lost keyboard focus.");
                            pruneAction.RaiseEvent(
                                new RoutedEventArgs(Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                pruneActions == 2
                                && pruneAction.IsEnabled
                                && pruneAction.IsFocused,
                                "Cancelled cache prune lost keyboard focus.");

                            Require(
                                scanSaveAction.Focus(),
                                "Scan-target save command did not accept keyboard focus.");
                            scanSaveAction.RaiseEvent(
                                new RoutedEventArgs(Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                scanSaveActions == 1
                                && scanSaveAction.IsEnabled
                                && scanSaveAction.IsFocused
                                && actionSettingsPage.GetVisualDescendants()
                                    .OfType<TextBlock>()
                                    .Any(block => block.Text ==
                                        "読み込み対象を保存しました。既存indexを更新する場合は再スキャンしてください。"),
                                "Successful scan-target save lost focus or its confirmation.");
                            scanSaveAction.RaiseEvent(
                                new RoutedEventArgs(Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                scanSaveActions == 2
                                && scanSaveAction.IsEnabled
                                && scanSaveAction.IsFocused
                                && actionSettingsPage.GetVisualDescendants()
                                    .OfType<TextBlock>()
                                    .Any(block => block.Text ==
                                        "読み込み対象を保存できませんでした。もう一度お試しください。")
                                && ReferenceEquals(
                                    actionSettingsWindow.Content,
                                    actionSettingsPage),
                                "Failed scan-target save lost focus, feedback or the mounted Settings page.");

                            Require(
                                rescanAction.Focus(),
                                "Active-library rescan command did not accept keyboard focus.");
                            rescanAction.RaiseEvent(
                                new RoutedEventArgs(Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                rescanActions == 1
                                && rescanAction.IsEnabled
                                && rescanAction.IsFocused,
                                "Successful rescan command lost keyboard focus.");
                            rescanAction.RaiseEvent(
                                new RoutedEventArgs(Button.ClickEvent));
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                rescanActions == 2
                                && rescanAction.IsEnabled
                                && rescanAction.IsFocused
                                && ReferenceEquals(
                                    actionSettingsWindow.Content,
                                    actionSettingsPage),
                                "Failed rescan command lost focus or replaced the mounted Settings form.");
                        }
                        finally
                        {
                            actionSettingsWindow.Close();
                            Dispatcher.UIThread.RunJobs();
                        }
                    }

                    // The Settings widget itself must submit the real
                    // decoded Bitmap limit callback, not just display a
                    // label and rely on a separately simulated policy.
                    long? requestedAheadBytes = null;
                    var aheadSettingsPage =
                        ProductSettingsView.Create(
                            window.SettingsSnapshot,
                            _ => Task.CompletedTask,
                            _ => Task.CompletedTask,
                            _ => Task.CompletedTask,
                            _ => Task.CompletedTask,
                            bytes =>
                            {
                                requestedAheadBytes = bytes;
                                return Task.CompletedTask;
                            },
                            _ => Task.CompletedTask,
                            () => Task.CompletedTask,
                            () => Task.FromResult(window.SettingsSnapshot.CacheStats),
                            () => Task.CompletedTask,
                            new HashSet<string>(
                                StringComparer.Ordinal)
                            {
                                "詳細設定"
                            });
                    var aheadSettingsWindow = new Window
                    {
                        Width = 900,
                        Height = 900,
                        Content = aheadSettingsPage
                    };
                    aheadSettingsWindow.Show();
                    try
                    {
                        Dispatcher.UIThread.RunJobs();
                        var aheadBudgetSelector =
                            aheadSettingsPage.GetVisualDescendants()
                                .OfType<ComboBox>()
                                .Single(control =>
                                    AutomationProperties.GetName(control)
                                        == "画像先読み用メモリ上限（展開済み）");
                        var aheadChoices =
                            aheadBudgetSelector.ItemsSource!
                                .Cast<string>()
                                .ToArray();
                        var nextAheadIndex =
                            Array.FindIndex(
                                aheadChoices,
                                choice => choice ==
                                    "128 MiB");
                        Require(
                            aheadBudgetSelector.IsEffectivelyVisible
                            && nextAheadIndex >= 0
                            && aheadChoices.Contains("1 GiB")
                            && aheadChoices.Contains("2 GiB"),
                            "Advanced Settings did not expose GiB-scale decoded ahead-memory choices.");
                        // Always force a different selection even when
                        // the user's fixture begins at 128 MiB.
                        var selectedAheadIndex =
                            nextAheadIndex
                                == aheadBudgetSelector.SelectedIndex
                                ? Array.FindIndex(
                                    aheadChoices,
                                    choice => choice == "96 MiB")
                                : nextAheadIndex;
                        Require(
                            selectedAheadIndex >= 0,
                            "Decoded ahead-memory fixture lacks 96/128 MiB choices.");
                        aheadBudgetSelector.SelectedIndex =
                            selectedAheadIndex;
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            requestedAheadBytes ==
                                (aheadChoices[selectedAheadIndex]
                                    == "128 MiB"
                                        ? 128L * 1024 * 1024
                                        : 96L * 1024 * 1024),
                            "Selecting the user-visible ahead-memory control did not invoke the decoded-Bitmap persistence callback.");
                    }
                    finally
                    {
                        aheadSettingsWindow.Close();
                        Dispatcher.UIThread.RunJobs();
                    }

                    // Keyboard focus regression is exercised on a separate
                    // REAL mounted Settings window. MainWindow's asynchronous
                    // navigation refresh may replace its Settings tree while
                    // unrelated smoke work is running; a detached Button
                    // cannot meaningfully validate keyboard focus.
                    var keyboardScanSaveCalls = 0;
                    var keyboardSettingsPage =
                        ProductSettingsView.Create(
                            window.SettingsSnapshot,
                            _ => Task.CompletedTask,
                            _ => Task.CompletedTask,
                            _ => Task.CompletedTask,
                            _ => Task.CompletedTask,
                            _ => Task.CompletedTask,
                            _ =>
                            {
                                keyboardScanSaveCalls++;
                                return Task.CompletedTask;
                            },
                            () => Task.CompletedTask,
                            () => Task.FromResult(window.SettingsSnapshot.CacheStats),
                            () => Task.CompletedTask);
                    var keyboardSettingsWindow = new Window
                    {
                        Width = 900,
                        Height = 900,
                        Content = keyboardSettingsPage
                    };
                    keyboardSettingsWindow.Show();
                    try
                    {
                        Dispatcher.UIThread.RunJobs();
                        var keyboardInput =
                            keyboardSettingsPage.GetVisualDescendants()
                                .OfType<TextBox>()
                                .Single(
                                    input =>
                                        AutomationProperties.GetName(input)
                                            == "独自読み込み対象を入力");
                        var keyboardAdd =
                            keyboardSettingsPage.GetVisualDescendants()
                                .OfType<Button>()
                                .Single(
                                    button =>
                                        AutomationProperties.GetName(button)
                                            == "独自読み込み対象を追加");
                        var keyboardExtensions =
                            keyboardSettingsPage.GetVisualDescendants()
                                .OfType<WrapPanel>()
                                .Single(
                                    panel =>
                                        AutomationProperties.GetName(panel)
                                            == "独自読み込み対象一覧");

                        Require(
                            keyboardInput.Focus(),
                            "Custom scan-extension input did not accept keyboard focus.");
                        keyboardInput.Text = "invalid/path";
                        var invalidEnter = new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = Key.Enter
                        };
                        keyboardInput.RaiseEvent(invalidEnter);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            invalidEnter.Handled
                            && keyboardInput.IsFocused
                            && keyboardInput.Text == "invalid/path"
                            && !keyboardExtensions.Children.OfType<Button>().Any()
                            && keyboardScanSaveCalls == 0,
                            "Invalid extension Enter must preserve the draft and avoid staging or saving.");

                        keyboardInput.Text = "JFIF";
                        var enterToAdd = new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = Key.Enter
                        };
                        keyboardInput.RaiseEvent(enterToAdd);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            enterToAdd.Handled
                            && keyboardInput.IsFocused
                            && string.IsNullOrEmpty(keyboardInput.Text)
                            && keyboardExtensions.Children.OfType<Button>()
                                .Count() == 1
                            && keyboardExtensions.Children.OfType<Button>()
                                .Any(button =>
                                    AutomationProperties.GetName(button)
                                        == "独自読み込み対象 .jfif を削除"),
                            "Unmodified Enter did not stage the extension once while retaining keyboard input focus.");

                        keyboardInput.Text = "JFIF";
                        var duplicateEnter = new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = Key.Enter
                        };
                        keyboardInput.RaiseEvent(duplicateEnter);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            duplicateEnter.Handled
                            && keyboardInput.IsFocused
                            && keyboardInput.Text == "JFIF"
                            && keyboardExtensions.Children.OfType<Button>()
                                .Count() == 1
                            && keyboardScanSaveCalls == 0,
                            "Duplicate extension Enter must not stage twice or save settings.");

                        keyboardInput.Text = "zzfocus";
                        var modifiedEnter = new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = Key.Enter,
                            KeyModifiers = KeyModifiers.Shift
                        };
                        keyboardInput.RaiseEvent(modifiedEnter);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            !modifiedEnter.Handled
                            && keyboardInput.Text == "zzfocus"
                            && keyboardExtensions.Children.OfType<Button>()
                                .Count() == 1,
                            "Modified Enter unexpectedly staged a custom extension.");

                        keyboardAdd.RaiseEvent(
                            new RoutedEventArgs(Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            string.IsNullOrEmpty(keyboardInput.Text)
                            && keyboardExtensions.Children.OfType<Button>()
                                .Count() == 2,
                            "Existing Add button no longer stages exactly one extension.");
                        Require(
                            keyboardScanSaveCalls == 0,
                            "Staging custom extensions must not persist scan settings until explicit Save.");

                        var focusedRemoval =
                            keyboardExtensions.Children
                                .OfType<Button>()
                                .Single(
                                    button =>
                                        AutomationProperties.GetName(button)
                                            == "独自読み込み対象 .jfif を削除");
                        Require(
                            ReferenceEquals(
                                TopLevel.GetTopLevel(focusedRemoval),
                                keyboardSettingsWindow)
                            && focusedRemoval.Focus(),
                            "Mounted Settings custom-extension button did not accept keyboard focus.");
                        focusedRemoval.RaiseEvent(
                            new RoutedEventArgs(Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        var survivingRemoval =
                            keyboardExtensions.Children
                                .OfType<Button>()
                                .Single(
                                    button =>
                                        AutomationProperties.GetName(button)
                                            == "独自読み込み対象 .zzfocus を削除");
                        Require(
                            survivingRemoval.IsFocused
                            && !keyboardExtensions.Children
                                .OfType<Button>()
                                .Any(
                                    button =>
                                        AutomationProperties.GetName(button)
                                            == "独自読み込み対象 .jfif を削除"),
                            "Settings did not focus the surviving custom-extension removal after deleting the focused chip.");

                        survivingRemoval.RaiseEvent(
                            new RoutedEventArgs(Button.ClickEvent));
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            !keyboardExtensions.Children.OfType<Button>().Any()
                            && keyboardAdd.IsFocused,
                            "Settings did not return keyboard focus to Add after deleting the last custom extension.");
                    }
                    finally
                    {
                        keyboardSettingsWindow.Close();
                        Dispatcher.UIThread.RunJobs();
                    }

                    Require(
                        settingsText.Any(block =>
                            string.Equals(
                                block.Text,
                                "設定",
                                StringComparison.Ordinal))
                        && settingsText.Any(block =>
                            string.Equals(
                                block.Text,
                                "表示",
                                StringComparison.Ordinal))
                        && settingsText.Any(block =>
                            string.Equals(
                                block.Text,
                                "読み込み対象",
                                StringComparison.Ordinal))
                        && settingsText.Any(block =>
                            string.Equals(
                                block.Text,
                                "パフォーマンスとキャッシュ",
                                StringComparison.Ordinal))
                        && settingsText.Any(block =>
                            string.Equals(
                                block.Text,
                                "ライブラリとデータ",
                                StringComparison.Ordinal))
                        && !advancedSettings.IsExpanded
                        && !settingsText.Any(block =>
                            block.IsEffectivelyVisible
                            && string.Equals(
                                block.Text,
                                "ディスク保持上限",
                                StringComparison.Ordinal))
                        && !settingsText.Any(block =>
                            block.IsEffectivelyVisible
                            && string.Equals(
                                block.Text,
                                "高速再表示用メモリ上限",
                                StringComparison.Ordinal)),
                        "Product Settings did not prioritize daily settings or hide advanced cache controls by default.");

                    if (iteration == 2)
                    {
                        window.Width = 900;
                        window.Height = 600;
                        Dispatcher.UIThread.RunJobs();
                        settingsScroll =
                            window.WorkspacePageForSmoke
                                .GetVisualDescendants()
                                .OfType<ScrollViewer>()
                                .First(
                                    scroll =>
                                        string.Equals(
                                            AutomationProperties.GetName(
                                                scroll),
                                            "設定スクロール",
                                            StringComparison.Ordinal));
                        settingsScroll.Offset =
                            new Vector(0, 0);
                        Dispatcher.UIThread.RunJobs();
                        CaptureVisualEvidence(
                            window,
                            "settings-900x600-text225");
                    }

                    if (iteration == 0)
                    {
                        window.Width = 1440;
                        window.Height = 900;
                        Dispatcher.UIThread.RunJobs();
                        CaptureVisualEvidence(
                            window,
                            "settings-1440x900");

                        // Resizing can rebuild the responsive Settings surface.
                        // Reacquire the live Expander so the expanded evidence
                        // cannot accidentally mutate a detached control.
                        advancedSettings =
                            window.WorkspacePageForSmoke
                                .GetVisualDescendants()
                                .OfType<Expander>()
                                .First(
                                    expander =>
                                        string.Equals(
                                            expander.Header as string,
                                            "詳細設定",
                                            StringComparison.Ordinal));
                        advancedSettings.IsExpanded = true;
                        advancedSettings.BringIntoView();
                        for (var renderPass = 0;
                             renderPass < 3;
                             renderPass++)
                        {
                            Dispatcher.UIThread.RunJobs();
                            AvaloniaHeadlessPlatform
                                .ForceRenderTimerTick();
                        }
                        Dispatcher.UIThread.RunJobs();

                        var advancedContent =
                            advancedSettings.Content
                                as Control
                            ?? throw new InvalidOperationException(
                                "Advanced Settings disclosure lost its content.");
                        var advancedSettingsText =
                            advancedContent
                                .GetVisualDescendants()
                                .OfType<TextBlock>()
                                .ToArray();
                        Require(
                            advancedSettings.IsExpanded
                            && advancedSettingsText.Any(block =>
                                string.Equals(
                                    block.Text,
                                    "ディスク保持上限",
                                    StringComparison.Ordinal))
                            && advancedSettingsText.Any(block =>
                                string.Equals(
                                    block.Text,
                                    "高速再表示用メモリ上限",
                                    StringComparison.Ordinal))
                            && advancedSettingsText.Any(block =>
                                string.Equals(
                                    block.Text,
                                    "画像先読み用メモリ上限（展開済み）",
                                    StringComparison.Ordinal)),
                            "Advanced Settings disclosure did not expose its cache budget controls.");

                        // Do not equate the visible compressed cache
                        // selector with native decoded ahead-preloading.
                        // The actual persisted Policy -> ViewerOptions
                        // route must respect the separate Bitmap budget
                        // AND a sufficient independent entry cap.
                        var selectedDecodedPolicy =
                            CoreResourcePolicy.Resolve(
                                new ResourcePolicySettings
                                {
                                    DecodedThumbnailByteLimit =
                                        128L * 1024 * 1024,
                                    DecodedThumbnailEntryLimit =
                                        CoreResourcePolicy
                                            .MaxDecodedThumbnailEntryLimit
                                });
                        var decodedOptions =
                            ViewerOptions.FromResourcePolicy(
                                selectedDecodedPolicy);
                        var untouchedEncoded =
                            CoreResourcePolicy.Default
                                .EncodedThumbnailMemoryByteLimit;
                        Require(
                            decodedOptions.DecodedBitmapByteLimit
                                == 128L * 1024 * 1024
                            && decodedOptions.DecodedBitmapEntryLimit
                                == CoreResourcePolicy
                                    .MaxDecodedThumbnailEntryLimit
                            && selectedDecodedPolicy
                                .EncodedThumbnailMemoryByteLimit
                                == untouchedEncoded,
                            "Configured decoded ahead-memory does not reach real viewer cache or incorrectly alters encoded thumbnails.");

                        CaptureVisualEvidence(
                            window,
                            "settings-advanced-1440x900");
                        if (visualOutputDirectory is not null)
                        {
                            var collapsedSettingsEvidence =
                                File.ReadAllBytes(
                                    Path.Combine(
                                        visualOutputDirectory,
                                        "settings-1440x900.png"));
                            var expandedSettingsEvidence =
                                File.ReadAllBytes(
                                    Path.Combine(
                                        visualOutputDirectory,
                                        "settings-advanced-1440x900.png"));
                            Require(
                                !collapsedSettingsEvidence.SequenceEqual(
                                    expandedSettingsEvidence),
                                "Expanded Settings visual evidence duplicated the collapsed capture.");
                        }

                        // Budget changes must not silently replace the
                        // Settings page while its save-result feedback is
                        // displayed. The selected value, persisted policy
                        // and SettingsSnapshot must agree without a
                        // navigation/metadata refresh.
                        var budgetSettingsPage =
                            window.WorkspacePageForSmoke;
                        async Task VerifyLiveBudgetSaveAsync(
                            string label,
                            string primaryChoice,
                            string alternativeChoice,
                            long primaryBytes,
                            long alternativeBytes,
                            Func<long> persisted,
                            Func<long> snapshot,
                            string successText)
                        {
                            var selector =
                                budgetSettingsPage!
                                    .GetVisualDescendants()
                                    .OfType<ComboBox>()
                                    .Single(box =>
                                        AutomationProperties.GetName(box)
                                            == label);
                            var choices =
                                selector.ItemsSource!.Cast<string>()
                                    .ToArray();
                            var first =
                                Array.IndexOf(choices, primaryChoice);
                            var alternative =
                                Array.IndexOf(choices, alternativeChoice);
                            Require(
                                first >= 0 && alternative >= 0,
                                $"Settings budget choices are missing for {label}.");
                            var chosen =
                                selector.SelectedIndex == first
                                    ? alternative
                                    : first;
                            var expected =
                                chosen == first
                                    ? primaryBytes
                                    : alternativeBytes;
                            selector.SelectedIndex = chosen;
                            for (var savePass = 0;
                                 savePass < 120;
                                 savePass++)
                            {
                                Dispatcher.UIThread.RunJobs();
                                if (persisted() == expected
                                    && snapshot() == expected
                                    && budgetSettingsPage!
                                        .GetVisualDescendants()
                                        .OfType<TextBlock>()
                                        .Any(block =>
                                            block.Text == successText))
                                {
                                    break;
                                }

                                await Task.Delay(5);
                            }

                            Require(
                                ReferenceEquals(
                                    window.WorkspacePageForSmoke,
                                    budgetSettingsPage)
                                && advancedSettings.IsExpanded
                                && selector.SelectedIndex == chosen
                                && persisted() == expected
                                && snapshot() == expected
                                && budgetSettingsPage!
                                    .GetVisualDescendants()
                                    .OfType<TextBlock>()
                                    .Any(block =>
                                        block.Text == successText),
                                $"Saving {label} recreated Settings, hid feedback, or lost the persisted budget.");
                        }

                        await VerifyLiveBudgetSaveAsync(
                            "ディスク保持上限",
                            "8 GiB",
                            "4 GiB",
                            8L * 1024 * 1024 * 1024,
                            4L * 1024 * 1024 * 1024,
                            () => appHost.Settings.ResourcePolicy
                                ?.ThumbnailCacheByteLimit ?? -1,
                            () => window.SettingsSnapshot
                                .ThumbnailCacheByteLimit,
                            "ディスク保持上限を保存しました。次回起動から有効です。");
                        await VerifyLiveBudgetSaveAsync(
                            "高速再表示用メモリ上限",
                            "256 MiB",
                            "128 MiB",
                            256L * 1024 * 1024,
                            128L * 1024 * 1024,
                            () => appHost.Settings.ResourcePolicy
                                ?.EncodedThumbnailMemoryByteLimit ?? -1,
                            () => window.SettingsSnapshot
                                .EncodedThumbnailMemoryByteLimit,
                            "メモリ上限を保存しました。次回起動から有効です。");
                        await VerifyLiveBudgetSaveAsync(
                            "画像先読み用メモリ上限（展開済み）",
                            "256 MiB",
                            "128 MiB",
                            256L * 1024 * 1024,
                            128L * 1024 * 1024,
                            () => appHost.Settings.ResourcePolicy
                                ?.DecodedThumbnailByteLimit ?? -1,
                            () => window.SettingsSnapshot
                                .DecodedThumbnailByteLimit,
                            "画像先読み用メモリ上限を保存しました。次回起動から有効です。");

                        // Changing view/density/sort from the actual
                        // MainWindow Settings page must update both the
                        // browsable Gallery and saved defaults, without
                        // destroying the mounted form or its confirmation.
                        var defaultsSettingsPage =
                            window.WorkspacePageForSmoke;
                        var initialDefaults =
                            window.SettingsSnapshot.ViewerDefaults;
                        var defaultSelectors =
                            AppSmokeExpected.ViewerDefaultFieldLabels
                                .Select(name => (
                                    Name: name,
                                    Control: defaultsSettingsPage!
                                        .GetVisualDescendants()
                                        .OfType<ComboBox>()
                                        .Single(box =>
                                            AutomationProperties.GetName(box)
                                                == name)))
                                .ToArray();
                        var initialIndexes =
                            defaultSelectors.Select(field =>
                                field.Control.SelectedIndex).ToArray();

                        async Task VerifyLiveDefaultSaveAsync(
                            string name,
                            ComboBox selector,
                            int index)
                        {
                            var before =
                                window.SettingsSnapshot.ViewerDefaults;
                            var expected = name switch
                            {
                                "表示" => before with
                                {
                                    ViewMode = index == 1
                                        ? BrowseViewMode.List
                                        : BrowseViewMode.Grid
                                },
                                "密度" => before with
                                {
                                    Density = index
                                },
                                "並び順" => before with
                                {
                                    SortOrder = index switch
                                    {
                                        1 => AssetSortOrder.ModifiedOldest,
                                        2 => AssetSortOrder.CreatedNewest,
                                        3 => AssetSortOrder.CreatedOldest,
                                        4 => AssetSortOrder.FileNameAscending,
                                        5 => AssetSortOrder.FileNameDescending,
                                        6 => AssetSortOrder.FileSizeLargest,
                                        7 => AssetSortOrder.FileSizeSmallest,
                                        8 => AssetSortOrder.RatingHighest,
                                        9 => AssetSortOrder.RatingLowest,
                                        10 => AssetSortOrder.StatusAscending,
                                        11 => AssetSortOrder.StatusDescending,
                                        _ => AssetSortOrder.ModifiedNewest
                                    }
                                },
                                _ => throw new InvalidOperationException(
                                    $"Unknown Settings default selector: {name}")
                            };

                            selector.SelectedIndex = index;
                            for (var pass = 0; pass < 200; pass++)
                            {
                                Dispatcher.UIThread.RunJobs();
                                if (window.SettingsSnapshot.ViewerDefaults
                                        == expected
                                    && BrowsePreferenceResolver.Resolve(
                                        appHost.Settings, out _) == expected
                                    && selector.IsEnabled)
                                {
                                    break;
                                }

                                await Task.Delay(5);
                            }

                            // Drain any queued refresh: stale replacement
                            // of the form after the successful save is a
                            // product regression even if the store is valid.
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                ReferenceEquals(
                                    window.WorkspacePageForSmoke,
                                    defaultsSettingsPage)
                                && window.SettingsSnapshot.ViewerDefaults
                                    == expected
                                && BrowsePreferenceResolver.Resolve(
                                    appHost.Settings, out _) == expected
                                && selector.SelectedIndex == index
                                && selector.IsEnabled
                                && defaultsSettingsPage!
                                    .GetVisualDescendants()
                                    .OfType<TextBlock>()
                                    .Any(text =>
                                        text.Text
                                            == "閲覧の既定値を保存しました。"),
                                $"Saving Settings {name} detached the live form, hid confirmation, or lost persisted Viewer defaults.");
                        }

                        for (var fieldIndex = 0;
                             fieldIndex < defaultSelectors.Length;
                             fieldIndex++)
                        {
                            var field = defaultSelectors[fieldIndex];
                            var alternative =
                                field.Control.SelectedIndex == 0
                                    ? 1
                                    : 0;
                            await VerifyLiveDefaultSaveAsync(
                                field.Name,
                                field.Control,
                                alternative);
                        }
                        // Restore the fixture's starting preferences so
                        // subsequent visual and Viewer tests remain exact.
                        for (var fieldIndex = 0;
                             fieldIndex < defaultSelectors.Length;
                             fieldIndex++)
                        {
                            var field = defaultSelectors[fieldIndex];
                            await VerifyLiveDefaultSaveAsync(
                                field.Name,
                                field.Control,
                                initialIndexes[fieldIndex]);
                        }
                        Require(
                            window.SettingsSnapshot.ViewerDefaults
                                == initialDefaults,
                            "Mounted Settings default changes did not restore the fixture's original Viewer preferences.");

                        advancedSettings.IsExpanded = false;
                        window.Width = 900;
                        window.Height = 600;
                        Dispatcher.UIThread.RunJobs();
                        settingsScroll =
                            window.WorkspacePageForSmoke
                                .GetVisualDescendants()
                                .OfType<ScrollViewer>()
                                .First(
                                    scroll =>
                                        string.Equals(
                                            AutomationProperties.GetName(
                                                scroll),
                                            "設定スクロール",
                                            StringComparison.Ordinal));
                        settingsScroll.Offset =
                            new Vector(0, 0);
                        Dispatcher.UIThread.RunJobs();
                        CaptureVisualEvidence(
                            window,
                            "settings-900x600");

                        // Stage 2V: background Settings refresh must not
                        // collapse opened disclosures or jump to the top.
                        // Directly navigating away/back still resets both.
                        var settingsBeforeRefresh =
                            window.WorkspacePageForSmoke;
                        var disclosureHeaders =
                            AppSmokeExpected.SettingsDisclosureLabels;
                        var openDisclosures =
                            settingsBeforeRefresh.GetVisualDescendants()
                                .OfType<Expander>()
                                .Where(expander =>
                                    disclosureHeaders.Contains(
                                        expander.Header as string,
                                        StringComparer.Ordinal))
                                .ToArray();
                        Require(
                            openDisclosures.Length == 2,
                            "Settings scroll continuity fixture lost its two disclosures.");
                        foreach (var disclosure in openDisclosures)
                        {
                            disclosure.IsExpanded = true;
                        }

                        var liveSettingsNav =
                            window.GetVisualDescendants()
                                .OfType<Button>()
                                .First(button =>
                                    button.IsEffectivelyVisible
                                    && button.Classes.Contains(
                                        "lumine-nav-item")
                                    && AutomationProperties.GetName(button)
                                        == "設定");
                        Require(
                            liveSettingsNav.Focus(),
                            "Settings global command could not own keyboard focus before background refresh.");
                        for (var settingsLayoutPass = 0;
                             settingsLayoutPass < 3;
                             settingsLayoutPass++)
                        {
                            Dispatcher.UIThread.RunJobs();
                            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        }

                        var settingsScrollBefore =
                            settingsBeforeRefresh.GetVisualDescendants()
                                .OfType<ScrollViewer>()
                                .Single(scroll =>
                                    AutomationProperties.GetName(scroll)
                                        == "設定スクロール");
                        Require(
                            settingsScrollBefore.Extent.Height
                                > settingsScrollBefore.Viewport.Height + 140,
                            "Settings continuity smoke did not mount an overflowing expanded page.");
                        var settingsOffsetBefore = Math.Min(
                            220,
                            settingsScrollBefore.Extent.Height
                                - settingsScrollBefore.Viewport.Height - 4);
                        settingsScrollBefore.Offset =
                            new Vector(0, settingsOffsetBefore);
                        Dispatcher.UIThread.RunJobs();
                        settingsOffsetBefore =
                            settingsScrollBefore.Offset.Y;
                        Require(
                            settingsOffsetBefore > 100
                            && liveSettingsNav.IsFocused,
                            "Settings continuity smoke could not scroll with independent global focus.");

                        window.StartNavigationRefreshForSmoke();
                        await window.NavigationRefreshForSmokeAsync();
                        for (var settingsRestorePass = 0;
                             settingsRestorePass < 3;
                             settingsRestorePass++)
                        {
                            Dispatcher.UIThread.RunJobs();
                            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        }

                        var settingsAfterRefresh =
                            window.WorkspacePageForSmoke;
                        var settingsScrollAfter =
                            settingsAfterRefresh.GetVisualDescendants()
                                .OfType<ScrollViewer>()
                                .Single(scroll =>
                                    AutomationProperties.GetName(scroll)
                                        == "設定スクロール");
                        var retainedDisclosures =
                            settingsAfterRefresh.GetVisualDescendants()
                                .OfType<Expander>()
                                .Where(expander =>
                                    disclosureHeaders.Contains(
                                        expander.Header as string,
                                        StringComparer.Ordinal))
                                .ToArray();
                        Require(
                            !ReferenceEquals(
                                settingsBeforeRefresh,
                                settingsAfterRefresh)
                            && !ReferenceEquals(
                                settingsScrollBefore,
                                settingsScrollAfter)
                            && retainedDisclosures.Length == 2
                            && retainedDisclosures.All(
                                expander => expander.IsExpanded)
                            && Math.Abs(
                                settingsScrollAfter.Offset.Y
                                - settingsOffsetBefore) < 3
                            && liveSettingsNav.IsFocused,
                            $"Settings metadata refresh lost disclosure/scroll/focus state: "
                            + $"old={settingsOffsetBefore:N1}, "
                            + $"new={settingsScrollAfter.Offset.Y:N1}, "
                            + $"expanded={retainedDisclosures.Count(x => x.IsExpanded)}/2.");

                        window.NavigateForSmoke("ライブラリ");
                        await window.NavigationRefreshForSmokeAsync();
                        window.NavigateForSmoke("設定");
                        await window.NavigationRefreshForSmokeAsync();
                        Dispatcher.UIThread.RunJobs();
                        var reopenedSettings =
                            window.WorkspacePageForSmoke;
                        var reopenedDisclosures =
                            reopenedSettings.GetVisualDescendants()
                                .OfType<Expander>()
                                .Where(expander =>
                                    disclosureHeaders.Contains(
                                        expander.Header as string,
                                        StringComparer.Ordinal))
                                .ToArray();
                        var reopenedScroll =
                            reopenedSettings.GetVisualDescendants()
                                .OfType<ScrollViewer>()
                                .Single(scroll =>
                                    AutomationProperties.GetName(scroll)
                                        == "設定スクロール");
                        Require(
                            reopenedDisclosures.Length == 2
                            && reopenedDisclosures.All(
                                expander => !expander.IsExpanded)
                            && reopenedScroll.Offset.Y <= 0.5,
                            "Explicit Settings re-entry inherited the prior page's disclosure or scroll position.");

                        window.Width = 1440;
                        window.Height = 900;
                        Dispatcher.UIThread.RunJobs();
                    }

                    window.NavigateForSmoke(
                        "ライブラリ");
                    await window.NavigationRefreshForSmokeAsync();
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        !window.IsWorkspacePageVisibleForSmoke
                        && window.IsNavigationPaneVisibleForSmoke
                        && ReferenceEquals(
                            window.CurrentShell,
                            shellBeforeSettings),
                        "Returning from Settings did not restore browse navigation without rebuilding the viewer shell.");

                    var activeLibraryCard =
                        window.NavigationContentForSmoke?
                            .GetVisualDescendants()
                            .OfType<Border>()
                            .FirstOrDefault(
                                card =>
                                    string.Equals(
                                        AutomationProperties.GetAutomationId(
                                            card),
                                        $"library-card-{window.CurrentRuntime!.Library.Id}",
                                        StringComparison.Ordinal));
                    Require(
                        activeLibraryCard is not null
                        && activeLibraryCard
                            .GetVisualDescendants()
                            .OfType<Button>()
                            .Any(
                                button =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            button),
                                        "現在のライブラリを再スキャン",
                                        StringComparison.Ordinal)),
                        "Active Library navigation row did not keep its rescan utility inside the unified flat surface.");



                    var shellBeforeQueryChange =
                        window.CurrentShell!;
                    var gridBeforeQueryChange =
                        shellBeforeQueryChange.GridViewer;
                    gridBeforeQueryChange.SelectAsset(0);
                    await shellBeforeQueryChange
                        .ShowContextDetailAsync();
                    var selectedAssetBeforeQuery =
                        await window.CurrentRuntime!
                            .ViewerSession
                            .GetAssetAsync(0);

                    await window.ApplyBrowseFilterForSmokeAsync(
                        new BrowseFilterState(
                            SortOrder:
                                AssetSortOrder.ModifiedOldest));
                    Dispatcher.UIThread.RunJobs();

                    var selectedIndexAfterSort =
                        window.CurrentShell!
                            .GridViewer
                            .SelectedAssetIndex;
                    var selectedAssetAfterSort =
                        await window.CurrentRuntime!
                            .ViewerSession
                            .GetAssetAsync(
                                selectedIndexAfterSort);
                    Require(
                        ReferenceEquals(
                            window.CurrentShell,
                            shellBeforeQueryChange)
                        && ReferenceEquals(
                            window.CurrentShell.GridViewer,
                            gridBeforeQueryChange)
                        && selectedAssetAfterSort.Id
                            == selectedAssetBeforeQuery.Id
                        && window.CurrentShell
                            .IsContextDetailVisible,
                        "Browse sort rebuilt the Viewer shell/control or lost a still-matching selected Inspector asset.");

                    // Keyboard Gallery -> No Match is distinct from a
                    // Search textbox initiated query. Preserve the user's
                    // source of focus before virtualized rows are rebound.
                    shellBeforeQueryChange.HideContextDetail();
                    shellBeforeQueryChange.GridViewer.RestoreAssetFocus(
                        selectedIndexAfterSort);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        shellBeforeQueryChange.IsAssetFocusedForSmoke(
                            selectedIndexAfterSort),
                        "Pre-No Match Gallery tile did not own keyboard focus.");

                    await window.ApplyBrowseFilterForSmokeAsync(
                        new BrowseFilterState(
                            SearchText:
                                "__lumine_no_match_smoke__"));
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        string.Equals(
                            window.ProductShellState,
                            "Workspace",
                            StringComparison.Ordinal)
                        && window.CurrentRuntime is not null
                        && window.CurrentRuntime.AssetCount == 0
                        && ReferenceEquals(
                            window.CurrentShell,
                            shellBeforeQueryChange)
                        && ReferenceEquals(
                            window.CurrentShell.GridViewer,
                            gridBeforeQueryChange)
                        && window.CurrentShell
                            .GridViewer
                            .SelectedAssetIndex == -1
                        && !window.CurrentShell
                            .IsContextDetailVisible
                        && window.CurrentShell
                            .IsNoMatchStateVisibleForSmoke
                        && window.CurrentShell
                            .NoMatchRecoveryHasKeyboardFocusForSmoke
                        && string.IsNullOrWhiteSpace(
                            window.StatusTextForSmoke),
                        "Filtered zero-result query rebuilt the Viewer, kept stale selection or failed to transfer Gallery keyboard focus to No Match recovery.");

                    Require(
                        window.CurrentShell.NoMatchRecoveryLabelForSmoke
                            == "検索を解除",
                        "No Match primary action did not identify the exact Search constraint that will be cleared.");

                    var constrainedNoMatch =
                        new BrowseFilterState(
                            SearchText: "search-kept",
                            FolderPath: "folder-kept",
                            RequiredTags: ["tag-to-clear"],
                            MinRating: 3,
                            StatusLabel: "pending",
                            FavoriteOnly: true,
                            ColorLabel: "blue",
                            SortOrder: AssetSortOrder.ModifiedOldest);
                    var refineRecovery =
                        constrainedNoMatch.PlanNoMatchRecovery();
                    Require(
                        refineRecovery.ActionLabel == "絞り込みを解除"
                        && refineRecovery.NextState is { } refined
                        && refined.SearchText == "search-kept"
                        && refined.FolderPath == "folder-kept"
                        && refined.SortOrder == AssetSortOrder.ModifiedOldest
                        && !refined.HasRefinements,
                        "No Match refinement recovery erased Search/Folder/Sort or retained hidden facet filters.");

                    var searchRecovery =
                        (refineRecovery.NextState
                            ?? throw new InvalidOperationException(
                                "Refinement plan missing."))
                            .PlanNoMatchRecovery();
                    Require(
                        searchRecovery.ActionLabel == "検索を解除"
                        && searchRecovery.NextState is { } searched
                        && searched.SearchText == string.Empty
                        && searched.FolderPath == "folder-kept"
                        && searched.SortOrder == AssetSortOrder.ModifiedOldest,
                        "No Match search recovery erased the selected folder or sort.");

                    var scopeRecovery =
                        (searchRecovery.NextState
                            ?? throw new InvalidOperationException(
                                "Search plan missing."))
                            .PlanNoMatchRecovery();
                    Require(
                        scopeRecovery.ActionLabel == "すべての画像を表示"
                        && scopeRecovery.NextState is { } unscoped
                        && unscoped.FolderPath is null
                        && unscoped.SortOrder == AssetSortOrder.ModifiedOldest
                        && unscoped.PlanNoMatchRecovery().NextState is null,
                        "No Match folder/no-filter fallback is not a progressive non-destructive recovery.");

                    var reviewFilters =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .FirstOrDefault(
                                button =>
                                    string.Equals(
                                        button.Content as string,
                                        "フィルターを見直す",
                                        StringComparison.Ordinal))
                        ?? throw new InvalidOperationException(
                            "No Match did not expose a direct filter-review action.");
                    reviewFilters.RaiseEvent(
                        new RoutedEventArgs(
                            Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        window.BrowseControlsForSmoke is not null
                        && window.BrowseControlsForSmoke
                            .FilterFlyoutIsOpenForSmoke,
                        "No Match filter-review action did not open the existing Browse filter surface directly.");
                    window.BrowseControlsForSmoke
                        .CloseFilterFlyoutForSmoke();
                    Dispatcher.UIThread.RunJobs();

                    if (iteration == 0)
                    {
                        CaptureVisualEvidence(
                            window,
                            "no-match-1440x900");
                    }

                    var clearNoMatch =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .FirstOrDefault(
                                button =>
                                    string.Equals(
                                        button.Content as string,
                                        "検索を解除",
                                        StringComparison.Ordinal))
                        ?? throw new InvalidOperationException(
                            "No Match did not expose a direct clear action.");
                    Require(
                        clearNoMatch.Focus(),
                        "No Match recovery could not receive keyboard focus after closing the Filter flyout.");
                    clearNoMatch.RaiseEvent(
                        new RoutedEventArgs(
                            Button.ClickEvent));
                    for (var attempt = 0;
                         attempt < 500
                         && (window.CurrentRuntime!.AssetCount == 0
                             || window.CurrentShell is null
                             || window.CurrentShell
                                 .IsNoMatchStateVisibleForSmoke);
                         attempt++)
                    {
                        Dispatcher.UIThread.RunJobs();
                        await Task.Delay(2);
                    }
                    Require(
                        string.Equals(
                            window.ProductShellState,
                            "Workspace",
                            StringComparison.Ordinal)
                        && window.CurrentShell is not null
                        && ReferenceEquals(
                            window.CurrentShell,
                            shellBeforeQueryChange)
                        && ReferenceEquals(
                            window.CurrentShell.GridViewer,
                            gridBeforeQueryChange)
                        && window.CurrentRuntime!.AssetCount > 0
                        && !window.CurrentShell
                            .IsNoMatchStateVisibleForSmoke,
                        "Clearing No Match from its primary recovery action rebuilt the Viewer shell/control or failed to restore data in place.");

                    for (var focusAttempt = 0;
                         focusAttempt < 40
                         && !shellBeforeQueryChange
                             .IsAssetFocusedForSmoke(0);
                         focusAttempt++)
                    {
                        Dispatcher.UIThread.RunJobs();
                        await Task.Delay(2);
                    }
                    Require(
                        shellBeforeQueryChange.IsAssetFocusedForSmoke(0),
                        "Keyboard No Match recovery did not restore semantic focus to a live Gallery tile.");

                    await window.OpenLibraryAsync(
                        repeatedEmptyLibraryRoot);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        string.Equals(
                            window.ProductShellState,
                            "EmptyLibrary",
                            StringComparison.Ordinal)
                        && window.CurrentRuntime is not null
                        && window.CurrentShell is null
                        && string.IsNullOrWhiteSpace(
                            window.StatusTextForSmoke),
                        "Truly empty library did not use the EmptyLibrary product state or duplicated its empty message in the status banner.");

                    if (iteration == 0)
                    {
                        CaptureVisualEvidence(
                            window,
                            "empty-library-1440x900");
                    }

                    await window.OpenLibraryAsync(
                        repeatedLibraryRoot);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        string.Equals(
                            window.ProductShellState,
                            "Workspace",
                            StringComparison.Ordinal)
                        && window.CurrentShell is not null,
                        "Reopening a populated library after EmptyLibrary did not restore Workspace.");

                    var runtimeBeforeManualRescan =
                        window.CurrentRuntime;
                    var shellBeforeManualRescan =
                        window.CurrentShell;
                    await window.RescanActiveLibraryForSmokeAsync();
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        ReferenceEquals(
                            window.CurrentRuntime,
                            runtimeBeforeManualRescan)
                        && ReferenceEquals(
                            window.CurrentShell,
                            shellBeforeManualRescan)
                        && string.Equals(
                            window.ProductShellState,
                            "Workspace",
                            StringComparison.Ordinal)
                        && window.StatusTextForSmoke.Contains(
                            "再スキャン完了",
                            StringComparison.Ordinal),
                        "Manual library rescan recreated the active runtime/shell or failed to report its final state.");

                    for (var attempt = 0;
                         attempt < 180
                         && !string.IsNullOrWhiteSpace(
                             window.StatusTextForSmoke);
                         attempt++)
                    {
                        Dispatcher.UIThread.RunJobs();
                        await Task.Delay(10);
                    }
                    Require(
                        string.IsNullOrWhiteSpace(
                            window.StatusTextForSmoke),
                        "Completed rescan status remained permanently over the Browse canvas.");

                    // App integration must produce a real virtualized thumbnail
                    // surface before downstream interaction/DPI checks. The
                    // standalone Viewer smoke has the same first-frame gate.
                    for (var attempt = 0;
                         attempt < 250
                         && (window.CurrentShell.GridViewer.RealizedRowCount == 0
                             || window.CurrentShell.GridViewer.Diagnostics.ReadyTiles == 0);
                         attempt++)
                    {
                        Dispatcher.UIThread.RunJobs();
                        await Task.Delay(1);
                    }

                    Require(
                        window.CurrentShell.GridViewer.RealizedRowCount > 0
                        && window.CurrentShell.GridViewer.Diagnostics.ReadyTiles > 0
                        && window.CurrentShell.GridViewer
                            .GetAssetFocusTarget(0) is not null,
                        "MainWindow workspace did not realize its initial thumbnail surface.");

                    var browseSearch =
                        window.GetVisualDescendants()
                            .OfType<TextBox>()
                            .FirstOrDefault(
                                control =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            control),
                                        "画像を検索",
                                        StringComparison.Ordinal))
                        ?? throw new InvalidOperationException(
                            "Browse search did not expose an accessible name.");
                    Require(
                        string.Equals(
                            AutomationProperties.GetAcceleratorKey(
                                browseSearch),
                            "Ctrl+F",
                            StringComparison.Ordinal),
                        "Browse search did not expose its Ctrl+F accelerator metadata.");
                    // Dispatch through a selected thumbnail, not the
                    // Window, so thumbnail -> shell -> MainWindow bubbling
                    // exercises real keyboard accelerator precedence.
                    var shortcutViewer =
                        window.CurrentShell!.GridViewer;
                    shortcutViewer.SelectAsset(0);
                    Dispatcher.UIThread.RunJobs();
                    var shortcutTile =
                        shortcutViewer.GetAssetFocusTarget(0)
                        ?? throw new InvalidOperationException(
                            "Shortcut smoke could not resolve a realized thumbnail.");
                    Require(
                        shortcutViewer.FocusAsset(0)
                        && shortcutViewer.SelectedAssetCount > 0,
                        "Keyboard shortcut smoke did not focus a selected thumbnail.");

                    foreach (var (modifiedKey, modifiers) in new[]
                             {
                                 (Key.F, KeyModifiers.Alt),
                                 (Key.F, KeyModifiers.Shift),
                                 (Key.I, KeyModifiers.Control),
                                 (Key.D1, KeyModifiers.Control),
                                 (Key.Delete, KeyModifiers.Shift),
                                 (Key.Enter, KeyModifiers.Alt),
                                 (Key.A, KeyModifiers.Control
                                     | KeyModifiers.Shift),
                                 (Key.F, KeyModifiers.Control
                                     | KeyModifiers.Shift)
                             })
                    {
                        var modifiedKeyEvent =
                            new KeyEventArgs
                            {
                                RoutedEvent = InputElement.KeyDownEvent,
                                Key = modifiedKey,
                                KeyModifiers = modifiers
                            };
                        shortcutTile.RaiseEvent(modifiedKeyEvent);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            !modifiedKeyEvent.Handled
                            && shortcutViewer.SelectedAssetCount > 0
                            && !window.CurrentShell.IsContextDetailVisible,
                            $"Thumbnail/Shell hijacked modified key {modifiers}+{modifiedKey} or opened Inspector.");
                    }

                    // Plain image shortcuts remain available when
                    // the realized thumbnail itself owns keyboard focus.
                    var plainThumbnailInfo = new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.I
                    };
                    shortcutTile.RaiseEvent(plainThumbnailInfo);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        plainThumbnailInfo.Handled
                        && window.CurrentShell.IsContextDetailVisible,
                        "Plain I from a selected thumbnail did not open Inspector.");
                    window.CurrentShell.HideContextDetail(
                        restoreSelectedAssetFocus: true);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        shortcutViewer.FocusAsset(0),
                        "Thumbnail focus did not recover after Inspector shortcut.");

                    var findFromSelectedThumbnail =
                        new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = Key.F,
                            KeyModifiers = KeyModifiers.Control
                        };
                    shortcutTile.RaiseEvent(findFromSelectedThumbnail);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        findFromSelectedThumbnail.Handled
                        && ReferenceEquals(
                            window.FocusManager.GetFocusedElement(),
                            browseSearch)
                        && shortcutViewer.SelectedAssetCount > 0
                        && !window.CurrentShell.IsContextDetailVisible,
                        "Ctrl+F from selected thumbnail toggled Favorite or failed to bubble to Browse search.");

                    // Keep the existing Window-level shortcut smoke too,
                    // independent of the routed child-origin regression.
                    shortcutViewer.FocusAsset(0);
                    window.RaiseEvent(
                        new KeyEventArgs
                        {
                            RoutedEvent =
                                InputElement.KeyDownEvent,
                            Key = Key.F,
                            KeyModifiers =
                                KeyModifiers.Control
                        });
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        ReferenceEquals(
                            window.FocusManager.GetFocusedElement(),
                            browseSearch),
                        "Window-level Ctrl+F no longer focused Browse search.");

                    // Compact navigation is an overlay above Browse.
                    // Ctrl+F from its focused Close command must dismiss
                    // the overlay *before* focusing the existing search.
                    // Keep the active runtime, selection, and input intact.
                    var ctrlFindRestoreWidth = window.Width;
                    var ctrlFindRestoreHeight = window.Height;
                    window.Width = 900;
                    window.Height = 600;
                    window.SetNavigationPinnedForSmoke(false);
                    window.SetNavigationPaneVisibleForSmoke(true);
                    Dispatcher.UIThread.RunJobs();
                    var ctrlFindOverlayClose =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .Single(button =>
                                button.IsEffectivelyVisible
                                && AutomationProperties.GetName(button)
                                    == "ナビゲーションを閉じる");
                    Require(
                        window.IsNavigationPaneOverlayForSmoke
                        && ctrlFindOverlayClose.Focus(),
                        "Ctrl+F regression could not focus compact navigation overlay.");

                    var ctrlFindFromOverlay = new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.F,
                        KeyModifiers = KeyModifiers.Control
                    };
                    ctrlFindOverlayClose.RaiseEvent(ctrlFindFromOverlay);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        ctrlFindFromOverlay.Handled
                        && !window.IsNavigationPaneVisibleForSmoke
                        && browseSearch.IsEffectivelyVisible
                        && ReferenceEquals(
                            window.FocusManager.GetFocusedElement(),
                            browseSearch)
                        && shortcutViewer.SelectedAssetCount > 0,
                        "Ctrl+F did not dismiss compact navigation and focus the live Browse search without losing selection.");

                    window.Width = ctrlFindRestoreWidth;
                    window.Height = ctrlFindRestoreHeight;
                    Dispatcher.UIThread.RunJobs();

                    // Open the actual Browse popup from its keyboard
                    // trigger; focus must enter its first actionable control
                    // and return to that trigger after Escape/light-dismiss.
                    var browsePopupControls =
                        window.BrowseControlsForSmoke
                        ?? throw new InvalidOperationException(
                            "Browse toolbar focus smoke has no toolbar.");
                    Require(
                        browsePopupControls.FocusFilterTriggerForSmoke(),
                        "Browse Filter trigger did not accept focus.");
                    browsePopupControls.OpenFilterFlyoutForSmoke();
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        browsePopupControls.FilterFlyoutIsOpenForSmoke
                        && browsePopupControls.IsFilterEditorFocusedForSmoke,
                        "Browse Filter popup failed to focus its Sort control.");
                    browsePopupControls.CloseFilterFlyoutForSmoke();
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        !browsePopupControls.FilterFlyoutIsOpenForSmoke
                        && browsePopupControls.IsFilterTriggerFocusedForSmoke,
                        "Browse Filter popup did not restore its keyboard trigger.");

                    Require(
                        browsePopupControls.FocusDisplayTriggerForSmoke(),
                        "Browse Display trigger did not accept focus.");
                    browsePopupControls.OpenDisplayFlyoutForSmoke();
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        browsePopupControls.DisplayFlyoutIsOpenForSmoke
                        && browsePopupControls.IsDisplayEditorFocusedForSmoke,
                        "Browse Display popup failed to focus its Grid control.");

                    // Actual mounted Grid/List buttons must expose the
                    // selected mode in spoken names, not only a color
                    // or CSS class. Exercise both click paths.
                    var displayModes =
                        browsePopupControls.DisplayViewButtonsForSmoke;
                    static bool HasActiveDisplayName(
                        Button selected,
                        Button unselected,
                        string expectedActive,
                        string expectedInactive) =>
                        AutomationProperties.GetName(selected)
                            == expectedActive
                        && selected.Classes.Contains("selected")
                        && AutomationProperties.GetName(unselected)
                            == expectedInactive
                        && !unselected.Classes.Contains("selected");
                    displayModes.List.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        browsePopupControls.Preferences.ViewMode
                            == BrowseViewMode.List
                        && HasActiveDisplayName(
                            displayModes.List,
                            displayModes.Grid,
                            "リスト表示（表示中）",
                            "グリッド表示"),
                        "Browse List selection was represented only by visual styling.");
                    displayModes.Grid.RaiseEvent(
                        new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        browsePopupControls.Preferences.ViewMode
                            == BrowseViewMode.Grid
                        && HasActiveDisplayName(
                            displayModes.Grid,
                            displayModes.List,
                            "グリッド表示（表示中）",
                            "リスト表示"),
                        "Browse Grid selection did not restore its accessible spoken state.");
                    browsePopupControls.CloseDisplayFlyoutForSmoke();
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        !browsePopupControls.DisplayFlyoutIsOpenForSmoke
                        && browsePopupControls.IsDisplayTriggerFocusedForSmoke,
                        "Browse Display popup did not restore its keyboard trigger.");

                    // Focus can move while the popup's Opened focus
                    // handoff is still queued. That user choice must win.
                    Require(
                        browsePopupControls.FocusFilterTriggerForSmoke(),
                        "Browse Filter trigger could not focus for pending-open regression.");
                    browsePopupControls.OpenFilterFlyoutForSmoke();
                    Require(
                        browseSearch.Focus(),
                        "Browse Search could not take focus before Filter handoff.");
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        browseSearch.IsFocused
                        && !browsePopupControls.IsFilterEditorFocusedForSmoke,
                        "Queued Filter opening stole focus from Search.");
                    browsePopupControls.CloseFilterFlyoutForSmoke();
                    Dispatcher.UIThread.RunJobs();

                    Require(
                        browsePopupControls.FocusDisplayTriggerForSmoke(),
                        "Browse Display trigger could not focus for pending-open regression.");
                    browsePopupControls.OpenDisplayFlyoutForSmoke();
                    Require(
                        browseSearch.Focus(),
                        "Browse Search could not take focus before Display handoff.");
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        browseSearch.IsFocused
                        && !browsePopupControls.IsDisplayEditorFocusedForSmoke,
                        "Queued Display opening stole focus from Search.");
                    browsePopupControls.CloseDisplayFlyoutForSmoke();
                    Dispatcher.UIThread.RunJobs();

                    // A closed generation must not run the queued focus
                    // callback after a newer popup instance has opened.
                    Require(
                        browsePopupControls.FocusFilterTriggerForSmoke(),
                        "Browse Filter trigger could not focus for rapid reopen.");
                    browsePopupControls.OpenFilterFlyoutForSmoke();
                    browsePopupControls.CloseFilterFlyoutForSmoke();
                    browsePopupControls.OpenFilterFlyoutForSmoke();
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        browsePopupControls.FilterFlyoutIsOpenForSmoke
                        && browsePopupControls.IsFilterEditorFocusedForSmoke,
                        "Rapid Filter reopen did not keep its latest focus handoff.");
                    browsePopupControls.CloseFilterFlyoutForSmoke();
                    Dispatcher.UIThread.RunJobs();

                    // A newly focused live owner-window command must win
                    // over deferred popup focus restoration.
                    Require(
                        browsePopupControls.FocusFilterTriggerForSmoke(),
                        "Browse Filter trigger could not be focused for handoff smoke.");
                    browsePopupControls.OpenFilterFlyoutForSmoke();
                    Dispatcher.UIThread.RunJobs();
                    browsePopupControls.CloseFilterFlyoutForSmoke();
                    Require(
                        browseSearch.Focus(),
                        "Browse Search did not accept deliberate post-popup focus.");
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        browseSearch.IsFocused
                        && !browsePopupControls.IsFilterTriggerFocusedForSmoke,
                        "Browse Filter popup stole focus from a newly chosen Search control.");

                    window.BrowseControlsForSmoke!
                        .OpenDisplayFlyoutForSmoke();
                    Dispatcher.UIThread.RunJobs();

                    var thumbnailDensity =
                        window.GetVisualDescendants()
                            .OfType<Slider>()
                            .FirstOrDefault(
                                control =>
                                    string.Equals(
                                        AutomationProperties.GetName(
                                            control),
                                        "サムネイルサイズ",
                                        StringComparison.Ordinal));
                    Require(
                        thumbnailDensity is not null
                        && window.BrowseControlsForSmoke
                            .DisplayFlyoutIsOpenForSmoke
                        && window.BrowseControlsForSmoke
                            .DisplayFlyoutLayoutIsContainedForSmoke,
                        "Display flyout did not expose an accessible, contained thumbnail-density control.");
                    window.BrowseControlsForSmoke
                        .CloseDisplayFlyoutForSmoke();
                    Dispatcher.UIThread.RunJobs();

                    var viewportMatrix =
                        new[]
                        {
                            (Width: 900d, Height: 600d),
                            (Width: 1024d, Height: 768d),
                            (Width: 1440d, Height: 900d),
                            (Width: 1920d, Height: 1080d)
                        };

                    foreach (var viewport in viewportMatrix)
                    {
                        window.Width = viewport.Width;
                        window.Height = viewport.Height;
                        window.SetRenderScaling(1.0);
                        Dispatcher.UIThread.RunJobs();

                        foreach (var mode in
                                 new[]
                                 {
                                     BrowseViewMode.Grid,
                                     BrowseViewMode.List
                                 })
                        {
                            window.CurrentShell!.SetBrowseLayout(
                                new BrowsePreferences(
                                    mode,
                                    1,
                                    AssetSortOrder.ModifiedNewest));
                            Dispatcher.UIThread.RunJobs();

                            var runtimeBeforeNavigation =
                                window.CurrentRuntime;
                            window.CurrentShell!.HideContextDetail();
                            window.SetNavigationPinnedForSmoke(false);
                            window.SetNavigationPaneVisibleForSmoke(false);
                            Dispatcher.UIThread.RunJobs();
                            var unpinnedClosedCanvasWidth =
                                window.CurrentShell.GridViewerBounds.Width;

                            foreach (var navigationVisible in
                                     AppSmokeExpected.NavigationVisibilityStates)
                            {
                                window.SetNavigationPaneVisibleForSmoke(
                                    navigationVisible);
                                Dispatcher.UIThread.RunJobs();

                                Require(
                                    window.IsNavigationPaneVisibleForSmoke
                                        == navigationVisible
                                    && ReferenceEquals(
                                        window.CurrentRuntime,
                                        runtimeBeforeNavigation)
                                    && window.IsCompactNavigationLayout
                                        == (viewport.Width < 1200)
                                    && window.NavigationPinVisibleForSmoke
                                        == (viewport.Width >= 1200)
                                    && window.IsNavigationPaneOverlayForSmoke
                                        == navigationVisible
                                    && window.BrowseControlsForSmoke is not null
                                    && window.BrowseControlsForSmoke
                                        .PrimaryToolbarIsContainedForSmoke
                                    && window.BrowseControlsForSmoke
                                        .WorkspaceContextIsVisibleForSmoke
                                    && window.BrowseControlsForSmoke
                                        .WorkspaceContextForSmoke.Library
                                        == window.CurrentRuntime!.Library.Name
                                    && window.BrowseControlsForSmoke
                                        .FilterButtonIsVisibleForSmoke
                                    && window.BrowseControlsForSmoke
                                        .DisplayButtonIsVisibleForSmoke
                                    && window.BrowseControlsForSmoke
                                        .DisplayControlsGroupedForSmoke
                                    && window.BrowseControlsForSmoke
                                        .SearchUsesSharedThemeForSmoke
                                    && window.StatusSurfaceUsesHudForSmoke
                                    && !window.BrowseControlsForSmoke
                                        .FilterFlyoutIsOpenForSmoke
                                    && !window.BrowseControlsForSmoke
                                        .DisplayFlyoutIsOpenForSmoke,
                                    $"Responsive shell/navigation or primary toolbar containment regressed at {viewport.Width:N0}x{viewport.Height:N0}, {mode}, nav={(navigationVisible ? "open" : "closed")}.");

                                if ((iteration == 0 || iteration == 2)
                                    && mode == BrowseViewMode.Grid
                                    && navigationVisible
                                    && viewport.Width == 900d)
                                {
                                    CaptureVisualEvidence(
                                        window,
                                        iteration == 2
                                            ? "navigation-overlay-900x600-text225"
                                            : "navigation-overlay-900x600");
                                }

                                window.CurrentShell.HideContextDetail();
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    !window.CurrentShell.IsContextDetailVisible
                                    && window.CurrentShell.GridViewerBounds.Width
                                        >= 500
                                    && (viewport.Width < 1440
                                        || Math.Abs(
                                            window.CurrentShell.GridViewerBounds.Width
                                            - unpinnedClosedCanvasWidth) < 1),
                                    $"Browse canvas changed width for unpinned secondary navigation at {viewport.Width:N0}x{viewport.Height:N0}, {mode}, nav={(navigationVisible ? "open" : "closed")}.");

                                if (iteration == 0
                                    && mode == BrowseViewMode.Grid
                                    && !navigationVisible)
                                {
                                    var browseEvidenceName =
                                        viewport.Width switch
                                        {
                                            900d => "browse-900x600",
                                            1024d => "browse-1024x768",
                                            1440d => "browse-1440x900",
                                            1920d => "browse-1920x1080",
                                            _ => string.Empty
                                        };
                                    if (!string.IsNullOrWhiteSpace(
                                            browseEvidenceName))
                                    {
                                        CaptureVisualEvidence(
                                            window,
                                            browseEvidenceName);
                                    }

                                    if (viewport.Width == 900d)
                                    {
                                        window.BrowseControlsForSmoke
                                            .OpenFilterFlyoutForSmoke();
                                        Dispatcher.UIThread.RunJobs();
                                        Require(
                                            window.BrowseControlsForSmoke
                                                .FilterFlyoutIsOpenForSmoke
                                            && window.BrowseControlsForSmoke
                                                .FilterFlyoutLayoutIsContainedForSmoke,
                                            "Browse filter Flyout did not remain contained at 900x600.");
                                        CaptureVisualEvidence(
                                            window,
                                            "browse-filter-open-900x600");
                                        window.BrowseControlsForSmoke
                                            .CloseFilterFlyoutForSmoke();
                                        Dispatcher.UIThread.RunJobs();

                                        window.BrowseControlsForSmoke
                                            .OpenDisplayFlyoutForSmoke();
                                        Dispatcher.UIThread.RunJobs();
                                        Require(
                                            window.BrowseControlsForSmoke
                                                .DisplayFlyoutIsOpenForSmoke
                                            && window.BrowseControlsForSmoke
                                                .DisplayFlyoutLayoutIsContainedForSmoke,
                                            "Browse display-options Flyout did not remain contained at 900x600.");
                                        CaptureVisualEvidence(
                                            window,
                                            "browse-display-open-900x600");
                                        window.BrowseControlsForSmoke
                                            .CloseDisplayFlyoutForSmoke();
                                        Dispatcher.UIThread.RunJobs();

                                        Require(
                                            BrowseWorkspaceControls.FormatFolderScopeForSmoke(null)
                                                == "すべての画像"
                                            && BrowseWorkspaceControls.FormatFolderScopeForSmoke(
                                                @"D:\art\projects\subject")
                                                == "subject"
                                            && BrowseWorkspaceControls.FormatFolderScopeForSmoke(
                                                "assets/subject/")
                                                == "subject"
                                            && BrowseWorkspaceControls.FormatFolderScopeForSmoke(
                                                @"D:\")
                                                == "D:",
                                            "Browse contextual folder label is not safely reduced to its final segment.");

                                        var contextBeforeFiltering =
                                            window.BrowseControlsForSmoke!
                                                .WorkspaceContextForSmoke;
                                        Require(
                                            contextBeforeFiltering.Scope
                                                == "すべての画像"
                                            && window.BrowseControlsForSmoke!
                                                .WorkspaceContextTooltipForSmoke
                                                == $"ライブラリ: {window.CurrentRuntime!.Library.Name}（すべての画像）",
                                            "Browse context failed to expose complete unfiltered library identity.");

                                        var retainedContextControls =
                                            window.BrowseControlsForSmoke!;
                                        Require(
                                            retainedContextControls.FocusSearchForSmoke(),
                                            "Browse Search failed to receive focus before context change.");
                                        retainedContextControls.UpdateWorkspaceContext(
                                            window.CurrentRuntime!.Library.Name,
                                            @"assets\portfolio\portrait");
                                        Dispatcher.UIThread.RunJobs();
                                        Require(
                                            ReferenceEquals(
                                                retainedContextControls,
                                                window.BrowseControlsForSmoke)
                                            && retainedContextControls
                                                .WorkspaceContextForSmoke.Scope
                                                == "portrait"
                                            && retainedContextControls
                                                .WorkspaceContextTooltipForSmoke
                                                == $"ライブラリ: {window.CurrentRuntime!.Library.Name}\nフォルダー: assets\\portfolio\\portrait"
                                            && retainedContextControls.IsSearchFocusedForSmoke,
                                            "Browse full library/folder identity tooltip or Search focus was lost during context update.");
                                        retainedContextControls.UpdateWorkspaceContext(
                                            window.CurrentRuntime.Library.Name,
                                            null);
                                        Dispatcher.UIThread.RunJobs();
                                        Require(
                                            retainedContextControls
                                                .WorkspaceContextTooltipForSmoke
                                                == $"ライブラリ: {window.CurrentRuntime.Library.Name}（すべての画像）"
                                            && retainedContextControls.IsSearchFocusedForSmoke,
                                            "Restoring the library scope left a stale folder tooltip or stole Search focus.");

                                        var visualFilterAsset =
                                            await window.CurrentRuntime!
                                                .ViewerSession
                                                .GetAssetAsync(0);
                                        await window.CurrentRuntime
                                            .LibraryService
                                            .SetUserMetadataAsync(
                                                window.CurrentRuntime.Library.Id,
                                                visualFilterAsset.Id,
                                                new AssetUserMetadataUpdate(
                                                    Tags:
                                                        ["browse-filter-smoke"]));
                                        await window.BrowseControlsForSmoke
                                            .SetTagScopeAsync(
                                                "browse-filter-smoke");
                                        Dispatcher.UIThread.RunJobs();
                                        Require(
                                            window.BrowseControlsForSmoke
                                                .FilterButtonTextForSmoke
                                                .Contains(
                                                    '1',
                                                    StringComparison.Ordinal)
                                            && window.CurrentRuntime.AssetCount
                                                == 1
                                            && window.BrowseControlsForSmoke
                                                .ActiveChipsUseSharedThemeForSmoke,
                                            "Browse active-filter state was not surfaced with the shared chip design and a matching result.");
                                        Require(
                                            window.BrowseControlsForSmoke
                                                .WorkspaceContextForSmoke.Library
                                                == contextBeforeFiltering.Library
                                            && window.BrowseControlsForSmoke
                                                .WorkspaceContextForSmoke.Scope
                                                == "すべての画像",
                                            "Tag filtering unexpectedly replaced the library context or folder scope.");
                                        CaptureVisualEvidence(
                                            window,
                                            "browse-active-filter-900x600");

                                        // The actual mounted per-condition chip
                                        // must name the removal action, not
                                        // merely display its condition and ×.
                                        var chipControls =
                                            window.BrowseControlsForSmoke;
                                        var conditionChip =
                                            chipControls.GetVisualDescendants()
                                                .OfType<Button>()
                                                .Single(
                                                    button =>
                                                        button.Classes.Contains(
                                                            "lumine-chip"));
                                        const string expectedRemovalName =
                                            "タグ: browse-filter-smoke の絞り込みを解除";
                                        var clearAllChip =
                                            chipControls.GetVisualDescendants()
                                                .OfType<Button>()
                                                .Single(
                                                    button =>
                                                        button.Classes.Contains(
                                                            "lumine-chip-clear"));
                                        Require(
                                            AutomationProperties.GetName(
                                                conditionChip)
                                                == expectedRemovalName
                                            && string.Equals(
                                                ToolTip.GetTip(
                                                    conditionChip) as string,
                                                expectedRemovalName,
                                                StringComparison.Ordinal)
                                            && AutomationProperties.GetName(
                                                clearAllChip)
                                                == "すべての絞り込みを解除"
                                            && string.Equals(
                                                ToolTip.GetTip(
                                                    clearAllChip) as string,
                                                "すべての絞り込みを解除",
                                                StringComparison.Ordinal),
                                            "Browse active-filter actions lack distinct, explicit removal names.");

                                        var searchBeforeChipRemoval =
                                            chipControls.State.SearchText;
                                        var sortBeforeChipRemoval =
                                            chipControls.State.SortOrder;

                                        // Two active tags exercise the
                                        // surviving-chip focus handoff,
                                        // before clear-all exercises the
                                        // stable Filter-command fallback.
                                        await chipControls.ToggleTagScopeAsync(
                                            "zz-browse-focus-smoke");
                                        Dispatcher.UIThread.RunJobs();
                                        var focusedRemovalChip =
                                            chipControls.GetVisualDescendants()
                                                .OfType<Button>()
                                                .Single(
                                                    button =>
                                                        AutomationProperties.GetName(
                                                            button)
                                                            == expectedRemovalName);
                                        // Repro the real query race: the
                                        // Inspector is open while a chip
                                        // owns keyboard focus. Removing the
                                        // chip causes an async query rebind
                                        // and an automatic Inspector hide.
                                        // That hide must not refocus Gallery.
                                        await window.CurrentShell!
                                            .ShowContextDetailAsync();
                                        Dispatcher.UIThread.RunJobs();
                                        Require(
                                            window.CurrentShell.IsContextDetailVisible,
                                            "Focused-chip regression did not mount an open Inspector.");
                                        Require(
                                            focusedRemovalChip.Focus(),
                                            "Browse filter chip could not receive keyboard focus.");
                                        focusedRemovalChip.RaiseEvent(
                                            new RoutedEventArgs(
                                                Button.ClickEvent));
                                        Dispatcher.UIThread.RunJobs();
                                        var survivingChip =
                                            chipControls.GetVisualDescendants()
                                                .OfType<Button>()
                                                .Single(
                                                    button =>
                                                        AutomationProperties.GetName(
                                                            button)
                                                            == "タグ: zz-browse-focus-smoke の絞り込みを解除");
                                        for (var chipFocusAttempt = 0;
                                             chipFocusAttempt < 30
                                                 && !survivingChip.IsFocused;
                                             chipFocusAttempt++)
                                        {
                                            // The new button becomes focusable
                                            // after its first layout pass.
                                            // Verify the real live successor,
                                            // never substitute a test-only focus.
                                            Dispatcher.UIThread.RunJobs();
                                            await Task.Delay(1);
                                        }
                                        Require(
                                            chipControls.State.TagNames.SequenceEqual(
                                                ["zz-browse-focus-smoke"],
                                                StringComparer.Ordinal)
                                            && survivingChip.IsFocused
                                            && chipControls.State.SearchText
                                                == searchBeforeChipRemoval
                                            && chipControls.State.SortOrder
                                                == sortBeforeChipRemoval,
                                            "Removing the focused Browse filter chip did not focus the surviving condition or preserve Search/Sort. "
                                            + $"tags={string.Join(",", chipControls.State.TagNames)}, "
                                            + $"focus={survivingChip.IsFocused}, "
                                            + $"focusOwner={window.FocusManager.GetFocusedElement()?.GetType().Name}, "
                                            + $"search={chipControls.State.SearchText == searchBeforeChipRemoval}, "
                                            + $"sort={chipControls.State.SortOrder == sortBeforeChipRemoval}.");

                                        var focusedClearAll =
                                            chipControls.GetVisualDescendants()
                                                .OfType<Button>()
                                                .Single(
                                                    button =>
                                                        button.Classes.Contains(
                                                            "lumine-chip-clear"));
                                        Require(
                                            focusedClearAll.Focus(),
                                            "Browse clear-all chip could not receive keyboard focus.");
                                        focusedClearAll.RaiseEvent(
                                            new RoutedEventArgs(
                                                Button.ClickEvent));
                                        Dispatcher.UIThread.RunJobs();
                                        var restoredFilterCommand =
                                            chipControls.GetVisualDescendants()
                                                .OfType<Button>()
                                                .Single(
                                                    button =>
                                                        AutomationProperties.GetName(
                                                            button)
                                                            == "フィルターを開く");
                                        Require(
                                            chipControls.State.TagNames.Count
                                                == 0
                                            && chipControls.State.SearchText
                                                == searchBeforeChipRemoval
                                            && chipControls.State.SortOrder
                                                == sortBeforeChipRemoval
                                            && !chipControls.GetVisualDescendants()
                                                .OfType<Button>()
                                                .Any(
                                                    button =>
                                                        button.Classes.Contains(
                                                            "lumine-chip"))
                                            && restoredFilterCommand.IsFocused,
                                            "Clearing focused Browse chips lost keyboard focus or changed unrelated filters.");
                                        await window.BrowseControlsForSmoke
                                            .ClearTagScopesAsync();
                                        Dispatcher.UIThread.RunJobs();
                                    }
                                }

                                window.CurrentShell.GridViewer.SelectAsset(0);
                                await window.CurrentShell
                                    .ShowContextDetailAsync();
                                Dispatcher.UIThread.RunJobs();

                                // Avalonia can finalize the overlay width one
                                // render pass after async preview/metadata work,
                                // especially at 225% text scale. Wait for the
                                // same strict product geometry to settle rather
                                // than sampling a transient arrange state.
                                for (var inspectorSettleAttempt = 0;
                                     inspectorSettleAttempt < 40
                                     && (!window.CurrentShell.IsContextDetailVisible
                                         || window.CurrentShell.IsCompactInspectorLayout
                                             != (window.CurrentShell.Bounds.Width < 1600)
                                         || window.CurrentShell.ContextSurfaceBounds.Width
                                             is < 300 or > 380
                                         || !window.CurrentShell
                                             .InspectorOpensWithoutAnimationForSmoke
                                         || window.CurrentShell
                                             .InspectorVisualBoundsInShellForSmoke.Left < -0.5
                                         || Math.Abs(
                                             window.CurrentShell
                                                 .InspectorVisualBoundsInShellForSmoke.Right
                                             - window.CurrentShell.Bounds.Width) >= 1
                                         || window.CurrentShell.ContextDetail
                                             .IsCompactPresentationForSmoke
                                             != (window.CurrentShell.Bounds.Width < 1600)
                                         || !window.CurrentShell.ContextDetail.HasPreview
                                         || Math.Abs(
                                             window.CurrentShell.ContextDetail
                                                 .PreviewHeightForSmoke
                                             - ContextualAssetDetailPanel
                                                 .ResolvePreviewHeightForSmoke(
                                                     window.CurrentShell
                                                         .IsCompactInspectorLayout,
                                                     window.CurrentShell.Bounds.Height))
                                             >= 0.5
                                         || window.CurrentShell.ContextDetail
                                             .UsesCompactHorizontalSummaryForSmoke
                                             != (window.CurrentShell
                                                 .IsCompactInspectorLayout
                                                 && window.CurrentShell.Bounds.Height > 0
                                                 && window.CurrentShell.Bounds.Height < 720)
                                         || window.CurrentShell.GridViewerBounds.Width < 500
                                         || Math.Abs(
                                             window.CurrentShell.GridViewerBounds.Width
                                             - unpinnedClosedCanvasWidth) >= 1
                                         || window.CurrentShell.IsInspectorPinnedForSmoke
                                         || !window.CurrentShell.ContextDetail
                                             .TabStripUsesLumineStatesForSmoke
                                         || !window.CurrentShell.ContextDetail
                                             .TabPagesHaveIndependentScrollStateForSmoke
                                         || !window.CurrentShell.ContextDetail
                                             .SaveActionsDockedForSmoke
                                         || !window.CurrentShell.ContextDetail
                                             .SaveActionButtonsContainedForSmoke
                                         || !window.CurrentShell.ContextDetail
                                             .ContextualFooterLayoutForSmoke);
                                     inspectorSettleAttempt++)
                                {
                                    Dispatcher.UIThread.RunJobs();
                                    AvaloniaHeadlessPlatform
                                        .ForceRenderTimerTick();
                                    await Task.Delay(1);
                                }
                                Dispatcher.UIThread.RunJobs();

                                Require(
                                    window.CurrentShell.IsContextDetailVisible
                                    && Math.Abs(
                                        window.CurrentShell.ContextDetail
                                            .PreviewHeightForSmoke
                                        - ContextualAssetDetailPanel
                                            .ResolvePreviewHeightForSmoke(
                                                window.CurrentShell
                                                    .IsCompactInspectorLayout,
                                                window.CurrentShell.Bounds.Height)) < 0.5
                                    && window.CurrentShell.ContextDetail
                                        .UsesCompactHorizontalSummaryForSmoke
                                        == (window.CurrentShell
                                            .IsCompactInspectorLayout
                                            && window.CurrentShell.Bounds.Height > 0
                                            && window.CurrentShell.Bounds.Height < 720)
                                    && window.CurrentShell.IsCompactInspectorLayout
                                        == (window.CurrentShell.Bounds.Width < 1600)
                                    && window.CurrentShell.ContextSurfaceBounds.Width
                                        is >= 300 and <= 380
                                    && window.CurrentShell
                                        .InspectorOpensWithoutAnimationForSmoke
                                    && window.CurrentShell
                                        .InspectorVisualBoundsInShellForSmoke.Left >= -0.5
                                    && Math.Abs(
                                        window.CurrentShell
                                            .InspectorVisualBoundsInShellForSmoke.Right
                                        - window.CurrentShell.Bounds.Width) < 1
                                    && window.CurrentShell.ContextDetail
                                        .IsCompactPresentationForSmoke
                                        == (window.CurrentShell.Bounds.Width < 1600)
                                    && window.CurrentShell.GridViewerBounds.Width
                                        >= 500
                                    && !window.CurrentShell.IsInspectorPinnedForSmoke
                                    && Math.Abs(
                                        window.CurrentShell.GridViewerBounds.Width
                                        - unpinnedClosedCanvasWidth) < 1
                                    && ReferenceEquals(
                                        window.CurrentRuntime,
                                        runtimeBeforeNavigation)
                                    && window.CurrentShell.ContextDetail.HasPreview
                                    && window.CurrentShell.ContextDetail
                                        .TabHeaders.SequenceEqual(
                                            AppSmokeExpected.InspectorTabLabels)
                                    && window.CurrentShell.ContextDetail
                                        .TabStripUsesLumineStatesForSmoke
                                    && window.CurrentShell.ContextDetail
                                        .TabPagesHaveIndependentScrollStateForSmoke
                                    && window.CurrentShell.ContextDetail
                                        .SaveActionsDockedForSmoke
                                    && window.CurrentShell.ContextDetail
                                        .SaveActionButtonsContainedForSmoke
                                    && window.CurrentShell.ContextDetail
                                        .ContextualFooterLayoutForSmoke,
                                    $"Inspector geometry/IA regressed at {viewport.Width:N0}x{viewport.Height:N0}, {mode}, nav={(navigationVisible ? "open" : "closed")}; " +
                                    $"shell={window.CurrentShell.Bounds.Width:F1}x{window.CurrentShell.Bounds.Height:F1}, " +
                                    $"visible={window.CurrentShell.IsContextDetailVisible}, " +
                                    $"compact={window.CurrentShell.IsCompactInspectorLayout}, " +
                                    $"surfaceWidth={window.CurrentShell.ContextSurfaceBounds.Width:F1}, " +
                                    $"visualDrawer={window.CurrentShell.InspectorVisualBoundsInShellForSmoke}, " +
                                    $"noSlide={window.CurrentShell.InspectorOpensWithoutAnimationForSmoke}, " +
                                    $"gridWidth={window.CurrentShell.GridViewerBounds.Width:F1}, " +
                                    $"closedGridWidth={unpinnedClosedCanvasWidth:F1}, " +
                                    $"previewHeight={window.CurrentShell.ContextDetail.PreviewHeightForSmoke:F1}, " +
                                    $"hasPreview={window.CurrentShell.ContextDetail.HasPreview}, " +
                                    $"previewStatus={window.CurrentShell.ContextDetail.PreviewStatusForSmoke}, " +
                                    $"previewStatusVisible={window.CurrentShell.ContextDetail.PreviewStatusVisibleForSmoke}, " +
                                    $"horizontalSummary={window.CurrentShell.ContextDetail.UsesCompactHorizontalSummaryForSmoke}, " +
                                    $"pinned={window.CurrentShell.IsInspectorPinnedForSmoke}, " +
                                    $"tabStrip={window.CurrentShell.ContextDetail.TabStripUsesLumineStatesForSmoke}, " +
                                    $"tabScroll={window.CurrentShell.ContextDetail.TabPagesHaveIndependentScrollStateForSmoke}, " +
                                    $"saveDocked={window.CurrentShell.ContextDetail.SaveActionsDockedForSmoke}, " +
                                    $"saveContained={window.CurrentShell.ContextDetail.SaveActionButtonsContainedForSmoke}, " +
                                    $"footer={window.CurrentShell.ContextDetail.ContextualFooterLayoutForSmoke}.");

                                if (!window.CurrentShell.IsInspectorPinnedForSmoke)
                                {
                                    Require(
                                        window.CurrentShell.InspectorEdgeDrawerForSmoke
                                        && window.CurrentShell.InspectorOpensWithoutAnimationForSmoke
                                        && Math.Abs(
                                            window.CurrentShell
                                                .InspectorVisualBoundsInShellForSmoke.Right
                                            - window.CurrentShell.Bounds.Width) < 1,
                                        "Inspector was clipped off the right edge or delayed by an entrance transition.");
                                }
                                if (iteration == 0
                                    && mode == BrowseViewMode.Grid
                                    && !navigationVisible
                                    && viewport.Width == 900d)
                                {
                                    CaptureVisualEvidence(
                                        window,
                                        "inspector-900x600");
                                }

                                if (iteration == 2
                                    && mode == BrowseViewMode.Grid
                                    && !navigationVisible
                                    && viewport.Width == 900d)
                                {
                                    CaptureVisualEvidence(
                                        window,
                                        "inspector-900x600-text225");
                                }

                                if (iteration == 0
                                    && mode == BrowseViewMode.Grid
                                    && !navigationVisible
                                    && viewport.Width == 1440d)
                                {
                                    CaptureVisualEvidence(
                                        window,
                                        "inspector-1440x900-drawer");
                                }

                                for (var tabIndex = 0;
                                     tabIndex
                                         < window.CurrentShell.ContextDetail
                                             .TabHeaders.Count;
                                     tabIndex++)
                                {
                                    window.CurrentShell.ContextDetail
                                        .SelectTabForSmoke(tabIndex);
                                    Dispatcher.UIThread.RunJobs();
                                    Require(
                                        window.CurrentShell.ContextDetail
                                            .SelectedTabIndex == tabIndex
                                        && window.CurrentShell.ContextDetail
                                            .TabStripUsesLumineStatesForSmoke
                                        && window.CurrentShell.ContextDetail
                                            .SaveActionsDockedForSmoke
                                        && window.CurrentShell.ContextDetail
                                            .SaveActionsVisibleForSmoke
                                                == (tabIndex == 0)
                                        && window.CurrentShell.ContextDetail
                                            .SaveActionButtonsContainedForSmoke
                                        && window.CurrentShell.ContextDetail
                                            .ContextualFooterLayoutForSmoke
                                        && window.CurrentShell.ContextDetail
                                            .ContextualFooterCommandsContainedForSmoke,
                                        $"Inspector tab {tabIndex} was not reachable or lost Lumine state styling or footer bounds at {viewport.Width:N0}x{viewport.Height:N0}, {mode}.");

                                    // Named screenshots capture the actual
                                    // per-tab action hierarchy (including
                                    // 225% text) rather than only Organize.
                                    if (mode == BrowseViewMode.Grid
                                        && !navigationVisible
                                        && viewport.Width == 900d
                                        && (iteration == 0 || iteration == 2)
                                        && tabIndex is 1 or 2 or 3)
                                    {
                                        CaptureVisualEvidence(
                                            window,
                                            $"inspector-tab-{tabIndex}-900x600"
                                            + (iteration == 2
                                                ? "-text225"
                                                : string.Empty));
                                    }
                                }

                                window.CurrentShell.HideContextDetail();
                                window.CurrentShell.GridViewer.ClearSelection();
                                window.CurrentShell.GridViewer.SelectAsset(0);
                                Dispatcher.UIThread.RunJobs();

                                var gridBeforeBulk =
                                    window.CurrentShell.GridViewerBounds;

                                window.CurrentShell.GridViewer.SelectAsset(
                                    1,
                                    scrollIntoView: false,
                                    mode: ViewerSelectionMode.Toggle);
                                Dispatcher.UIThread.RunJobs();

                                var gridDuringBulk =
                                    window.CurrentShell.GridViewerBounds;
                                Require(
                                    window.CurrentShell.IsBulkSelectionBarVisible
                                    && window.CurrentShell
                                        .SelectionToolbarIsContainedForSmoke
                                    && window.CurrentShell
                                        .BulkSelectionCommandsAccessibleForSmoke
                                    && window.CurrentShell.GridViewer
                                        .BottomOverlayInset >= 70
                                    && Math.Abs(
                                        gridDuringBulk.Y
                                        - gridBeforeBulk.Y) < 0.5
                                    && Math.Abs(
                                        gridDuringBulk.Height
                                        - gridBeforeBulk.Height) < 0.5,
                                    $"Bulk selection direct-action/safe-area contract regressed at {viewport.Width:N0}x{viewport.Height:N0}, {mode}, nav={(navigationVisible ? "open" : "closed")}.");

                                if (mode == BrowseViewMode.Grid
                                    && !navigationVisible
                                    && ((viewport.Width == 900d
                                            && (iteration == 0
                                                || iteration == 2))
                                        || (viewport.Width == 1440d
                                            && iteration == 0)))
                                {
                                    await window.CurrentShell
                                        .ShowContextDetailAsync();
                                    Dispatcher.UIThread.RunJobs();
                                    Require(
                                        window.CurrentShell
                                            .SelectionToolbarAvoidsInspectorForSmoke
                                        && window.CurrentShell
                                            .SelectionToolbarIsContainedForSmoke,
                                        "Bulk toolbar covered the Inspector or clipped its commands after opening details.");

                                    if (visualOutputDirectory is not null)
                                    {
                                        var evidenceName =
                                            viewport.Width == 1440d
                                                ? "bulk-selection-1440x900"
                                                : iteration == 2
                                                    ? "bulk-selection-900x600-text225"
                                                    : "bulk-selection-900x600";
                                        CaptureVisualEvidence(
                                            window,
                                            evidenceName);
                                        if (viewport.Width == 900d
                                            && iteration == 2)
                                        {
                                            var menus =
                                                window.CurrentShell
                                                    .GetVisualDescendants()
                                                    .OfType<DropDownButton>()
                                                    .ToArray();
                                            foreach (var menuName in
                                                     AppSmokeExpected.InspectorBulkMenuLabels)
                                            {
                                                var anchor = menus.First(
                                                    button =>
                                                        button.Content as string
                                                            == menuName);
                                                var flyout =
                                                    anchor.Flyout as Flyout
                                                    ?? throw new InvalidOperationException(
                                                        "Scaled bulk menu missing.");
                                                flyout.ShowAt(anchor);
                                                Dispatcher.UIThread.RunJobs();
                                                Require(
                                                    flyout.IsOpen,
                                                    "Scaled bulk menu did not open.");
                                                if (menuName == "整理")
                                                {
                                                    var panel =
                                                        (flyout.Content as ScrollViewer)?
                                                            .Content as StackPanel;
                                                    Require(
                                                        panel is not null
                                                        && panel.GetVisualDescendants()
                                                            .OfType<ComboBox>()
                                                            .Any(box =>
                                                                AutomationProperties.GetName(box)
                                                                    == "選択画像のカラーを変更")
                                                        && !panel.GetVisualDescendants()
                                                            .OfType<Button>()
                                                            .Any(button =>
                                                                AutomationProperties.GetName(button)?
                                                                    .StartsWith("カラー:", StringComparison.Ordinal)
                                                                    == true),
                                                        "225% color selection fell back to tiny swatches instead of labeled choices.");
                                                }
                                                CaptureVisualEvidence(
                                                    window,
                                                    menuName == "整理"
                                                        ? "bulk-organize-900x600-text225"
                                                        : "bulk-more-900x600-text225");
                                                flyout.Hide();
                                                Dispatcher.UIThread.RunJobs();
                                            }
                                        }
                                    }
                                    window.CurrentShell.HideContextDetail();
                                }

                                window.CurrentShell.GridViewer.ClearSelection();
                                Dispatcher.UIThread.RunJobs();
                                var gridAfterBulk =
                                    window.CurrentShell.GridViewerBounds;
                                Require(
                                    Math.Abs(
                                        gridAfterBulk.Y
                                        - gridBeforeBulk.Y) < 0.5
                                    && Math.Abs(
                                        gridAfterBulk.Height
                                        - gridBeforeBulk.Height) < 0.5
                                    && window.CurrentShell.GridViewer
                                        .BottomOverlayInset < 0.5,
                                    $"Leaving bulk selection shifted the image canvas or retained its bottom safe area at {viewport.Width:N0}x{viewport.Height:N0}, {mode}.");
                            }

                            if (window.CurrentShell.Bounds.Width >= 1600)
                            {
                                window.CurrentShell.GridViewer.SelectAsset(0);
                                await window.CurrentShell.ShowContextDetailAsync();
                                window.CurrentShell.SetInspectorPinnedForSmoke(true);
                                Dispatcher.UIThread.RunJobs();

                                var inspectorPinnedCanvasWidth =
                                    window.CurrentShell.GridViewerBounds.Width;
                                Require(
                                    window.CurrentShell.IsInspectorPinnedForSmoke
                                    && ReferenceEquals(
                                        window.CurrentRuntime,
                                        runtimeBeforeNavigation)
                                    && !window.CurrentShell.ContextDetail
                                        .IsCompactPresentationForSmoke
                                    && inspectorPinnedCanvasWidth
                                        < unpinnedClosedCanvasWidth - 250,
                                    $"Pinned Inspector did not dock beside the canvas at {viewport.Width:N0}x{viewport.Height:N0}, {mode}.");

                                if (iteration == 0
                                    && mode == BrowseViewMode.Grid
                                    && viewport.Width == 1920d)
                                {
                                    CaptureVisualEvidence(
                                        window,
                                        "inspector-1920x1080-pinned");
                                }

                                window.CurrentShell.SetInspectorPinnedForSmoke(false);
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    !window.CurrentShell.IsInspectorPinnedForSmoke
                                    && Math.Abs(
                                        window.CurrentShell.GridViewerBounds.Width
                                        - unpinnedClosedCanvasWidth) < 1,
                                    $"Unpinning Inspector did not restore overlay canvas width at {viewport.Width:N0}x{viewport.Height:N0}, {mode}.");
                                window.CurrentShell.HideContextDetail();
                            }

                            if (viewport.Width >= 1440)
                            {
                                window.SetNavigationPaneVisibleForSmoke(true);
                                window.SetNavigationPinnedForSmoke(true);
                                Dispatcher.UIThread.RunJobs();

                                if (iteration == 0
                                    && mode == BrowseViewMode.Grid
                                    && viewport.Width == 1440d)
                                {
                                    // Wide unified navigation also
                                    // replaces its focused buttons after
                                    // each destination activation.
                                    var wideFolder =
                                        window.GetVisualDescendants()
                                            .OfType<Button>()
                                            .First(button =>
                                                button.IsEffectivelyVisible
                                                && button.Classes.Contains(
                                                    "lumine-nav-item")
                                                && !button.Classes.Contains(
                                                    "rail")
                                                && AutomationProperties.GetName(
                                                    button) == "フォルダー");
                                    Require(
                                        wideFolder.Focus(),
                                        "Wide Folder destination could not focus.");
                                    foreach (var (key, modifiers) in new[]
                                             {
                                                 (Key.Up, KeyModifiers.Control),
                                                 (Key.Down, KeyModifiers.Shift),
                                                 (Key.End, KeyModifiers.Alt)
                                             })
                                    {
                                        var modified = new KeyEventArgs
                                        {
                                            RoutedEvent = InputElement.KeyDownEvent,
                                            Key = key,
                                            KeyModifiers = modifiers
                                        };
                                        wideFolder.RaiseEvent(modified);
                                        Dispatcher.UIThread.RunJobs();
                                        Require(
                                            !modified.Handled && wideFolder.IsFocused,
                                            $"Wide navigation hijacked {modifiers}+{key}.");
                                    }
                                    var handledWide = new KeyEventArgs
                                    {
                                        RoutedEvent = InputElement.KeyDownEvent,
                                        Key = Key.Home,
                                        Handled = true
                                    };
                                    wideFolder.RaiseEvent(handledWide);
                                    Dispatcher.UIThread.RunJobs();
                                    Require(
                                        wideFolder.IsFocused,
                                        "Wide navigation processed an already-handled Home.");
                                    var wideFirst =
                                        window.GetVisualDescendants()
                                            .OfType<Button>()
                                            .First(button =>
                                                button.IsEffectivelyVisible
                                                && button.Classes.Contains("lumine-nav-item")
                                                && !button.Classes.Contains("rail")
                                                && AutomationProperties.GetName(button) == "ライブラリ");
                                    Require(
                                        wideFirst.Focus(),
                                        "Wide first destination could not focus.");
                                    foreach (var key in new[] { Key.Up, Key.Home })
                                    {
                                        var edge = new KeyEventArgs
                                        {
                                            RoutedEvent = InputElement.KeyDownEvent,
                                            Key = key
                                        };
                                        wideFirst.RaiseEvent(edge);
                                        Dispatcher.UIThread.RunJobs();
                                        Require(
                                            edge.Handled && wideFirst.IsFocused,
                                            $"Wide navigation leaked first-item {key}.");
                                    }
                                    var wideLast =
                                        window.GetVisualDescendants()
                                            .OfType<Button>()
                                            .First(button =>
                                                button.IsEffectivelyVisible
                                                && button.Classes.Contains("lumine-nav-item")
                                                && !button.Classes.Contains("rail")
                                                && AutomationProperties.GetName(button) == "設定");
                                    Require(
                                        wideLast.Focus(),
                                        "Wide Settings destination could not focus.");
                                    foreach (var key in new[] { Key.Down, Key.End })
                                    {
                                        var edge = new KeyEventArgs
                                        {
                                            RoutedEvent = InputElement.KeyDownEvent,
                                            Key = key
                                        };
                                        wideLast.RaiseEvent(edge);
                                        Dispatcher.UIThread.RunJobs();
                                        Require(
                                            edge.Handled && wideLast.IsFocused,
                                            $"Wide navigation leaked last-item {key}.");
                                    }
                                    Require(
                                        wideFolder.Focus(),
                                        "Wide Folder destination could not refocus after edge tests.");
                                    wideFolder.RaiseEvent(
                                        new RoutedEventArgs(Button.ClickEvent));
                                    Dispatcher.UIThread.RunJobs();
                                    Require(
                                        window.GetVisualDescendants()
                                            .OfType<Button>()
                                            .Any(button =>
                                                button.IsEffectivelyVisible
                                                && button.IsFocused
                                                && button.Classes.Contains(
                                                    "lumine-nav-item")
                                                && button.Classes.Contains(
                                                    "selected")
                                                && !button.Classes.Contains(
                                                    "rail")
                                                && AutomationProperties.GetName(
                                                    button) == "フォルダー"),
                                        "Wide navigation lost focus on Folder destination rebuild.");

                                    // Closing an explicitly pinned sidebar
                                    // must actually unpin it, expose the
                                    // rail and restore focus. Otherwise the
                                    // workspace layout reopens the sidebar.
                                    var dockedClose =
                                        window.GetVisualDescendants()
                                            .OfType<Button>()
                                            .Single(button =>
                                                button.IsEffectivelyVisible
                                                && AutomationProperties.GetName(button)
                                                    == "ナビゲーションを閉じる");
                                    Require(
                                        dockedClose.Focus(),
                                        "Docked sidebar close button was not focusable.");
                                    dockedClose.RaiseEvent(
                                        new RoutedEventArgs(Button.ClickEvent));
                                    Dispatcher.UIThread.RunJobs();
                                    Require(
                                        !window.IsNavigationPinnedForSmoke
                                        && !window.IsNavigationPaneVisibleForSmoke
                                        && window.GetVisualDescendants()
                                            .OfType<Button>()
                                            .Any(button =>
                                                button.IsEffectivelyVisible
                                                && button.IsFocused
                                                && button.Classes.Contains("rail")
                                                && button.Classes.Contains("selected")
                                                && AutomationProperties.GetName(button)
                                                    == "フォルダー"),
                                        "Closing a docked sidebar did not expose rail and restore focus.");
                                    window.SetNavigationPaneVisibleForSmoke(true);
                                    window.SetNavigationPinnedForSmoke(true);
                                    Dispatcher.UIThread.RunJobs();
                                    Require(
                                        window.PinnedNavigationUsesUnifiedSidebarForSmoke,
                                        "Docked sidebar could not reopen after explicit dismissal.");

                                    var wideLibrary =
                                        window.GetVisualDescendants()
                                            .OfType<Button>()
                                            .First(button =>
                                                button.IsEffectivelyVisible
                                                && button.Classes.Contains(
                                                    "lumine-nav-item")
                                                && !button.Classes.Contains(
                                                    "rail")
                                                && AutomationProperties.GetName(
                                                    button) == "ライブラリ");
                                    Require(
                                        wideLibrary.Focus(),
                                        "Wide Library destination could not focus.");
                                    wideLibrary.RaiseEvent(
                                        new RoutedEventArgs(Button.ClickEvent));
                                    Dispatcher.UIThread.RunJobs();
                                    Require(
                                        window.GetVisualDescendants()
                                            .OfType<Button>()
                                            .Any(button =>
                                                button.IsEffectivelyVisible
                                                && button.IsFocused
                                                && button.Classes.Contains(
                                                    "lumine-nav-item")
                                                && button.Classes.Contains(
                                                    "selected")
                                                && !button.Classes.Contains(
                                                    "rail")
                                                && AutomationProperties.GetName(
                                                    button) == "ライブラリ"),
                                        "Wide navigation lost focus after Library return.");
                                }

                                var pinnedCanvasWidth =
                                    window.CurrentShell.GridViewerBounds.Width;
                                Require(
                                    window.IsNavigationPinnedForSmoke
                                    && !window.IsNavigationPaneOverlayForSmoke
                                    && window.PinnedNavigationUsesUnifiedSidebarForSmoke
                                    && !window.NavigationPinVisibleForSmoke
                                    && ReferenceEquals(
                                        window.CurrentRuntime,
                                        runtimeBeforeNavigation)
                                    && pinnedCanvasWidth
                                        < unpinnedClosedCanvasWidth - 180,
                                    $"Pinned navigation did not become a unified sidebar beside the canvas at {viewport.Width:N0}x{viewport.Height:N0}, {mode}.");

                                if ((iteration == 0 || iteration == 2)
                                    && mode == BrowseViewMode.Grid
                                    && viewport.Width == 1440d)
                                {
                                    CaptureVisualEvidence(
                                        window,
                                        iteration == 2
                                            ? "navigation-pinned-1440x900-text225"
                                            : "navigation-pinned-1440x900");
                                }

                                window.SetNavigationPinnedForSmoke(false);
                                Dispatcher.UIThread.RunJobs();
                                Require(
                                    !window.IsNavigationPinnedForSmoke
                                    && Math.Abs(
                                        window.CurrentShell.GridViewerBounds.Width
                                        - unpinnedClosedCanvasWidth) < 1,
                                    $"Unpinning navigation did not restore overlay canvas width at {viewport.Width:N0}x{viewport.Height:N0}, {mode}.");

                                window.SetNavigationPaneVisibleForSmoke(false);
                                Dispatcher.UIThread.RunJobs();
                            }
                        }
                    }

                    window.SetNavigationPaneVisibleForSmoke(true);
                    window.CurrentShell!.SetBrowseLayout(
                        new BrowsePreferences(
                            BrowseViewMode.Grid,
                            1,
                            AssetSortOrder.ModifiedNewest));

                    window.Width = 900;
                    window.Height = 600;
                    Dispatcher.UIThread.RunJobs();

                    if (iteration == 2)
                    {
                        var clippedText =
                            window.GetVisualDescendants()
                                .OfType<TextBlock>()
                                .FirstOrDefault(
                                    block =>
                                        block.IsEffectivelyVisible
                                        && !string.IsNullOrWhiteSpace(
                                            block.Text)
                                        && block.Bounds.Height > 0
                                        && block.Bounds.Height + 0.5
                                            < block.FontSize);

                        Require(
                            clippedText is null,
                            $"225% Windows text scaling clipped visible product text: '{clippedText?.Text}' ({clippedText?.Bounds.Height:N1} DIP high for {clippedText?.FontSize:N1} DIP font).");
                    }

                    Require(
                        window.IsCompactNavigationLayout,
                        "Minimum-width MainWindow did not switch navigation to compact overlay layout.");

                    Require(
                        window.BrowseControlsForSmoke is not null
                        && window.BrowseControlsForSmoke
                            .PrimaryToolbarIsContainedForSmoke
                        && window.BrowseControlsForSmoke
                            .DisplayButtonIsVisibleForSmoke
                        && window.BrowseControlsForSmoke
                            .DisplayControlsGroupedForSmoke
                        && window.BrowseControlsForSmoke
                            .SearchUsesSharedThemeForSmoke
                        && !window.BrowseControlsForSmoke
                            .DisplayFlyoutIsOpenForSmoke,
                        "Minimum-width browse command bar clipped or escaped the workspace bounds.");

                    window.CurrentShell!.GridViewer.SelectAsset(0);
                    await window.CurrentShell.ShowContextDetailAsync();
                    Dispatcher.UIThread.RunJobs();

                    Require(
                        window.CurrentShell.IsCompactInspectorLayout
                        && Math.Abs(
                            window.CurrentShell.ContextDetail
                                .PreviewHeightForSmoke - 80) < 0.5
                        && window.CurrentShell.ContextDetail
                            .UsesCompactHorizontalSummaryForSmoke
                        && window.CurrentShell.ContextDetail
                            .SaveActionsDockedForSmoke
                        && window.CurrentShell.ContextDetail
                            .SaveActionButtonsContainedForSmoke
                        && window.CurrentShell.ContextSurfaceBounds.Width <= 340
                        && window.CurrentShell.ContextDetail
                            .IsCompactPresentationForSmoke
                        && window.CurrentShell.GridViewerBounds.Width >= 500,
                        "Minimum-width workspace did not preserve an image-dominant canvas with overlay inspector.");

                    var renderScalings =
                        iteration == 2
                            ? AppSmokeExpected.InitialRenderScale
                            : AppSmokeExpected.AdditionalRenderScales;

                    foreach (var scaling in
                             renderScalings)
                    {
                        window.SetRenderScaling(scaling);
                        Dispatcher.UIThread.RunJobs();

                        for (var attempt = 0;
                             attempt < 100
                             && window.CurrentShell.GridViewer.RealizedRowCount == 0;
                             attempt++)
                        {
                            Dispatcher.UIThread.RunJobs();
                            await Task.Delay(1);
                        }

                        Require(
                            Math.Abs(
                                window.RenderScaling
                                - scaling) < 0.001
                            && window.IsCompactNavigationLayout
                            && window.CurrentShell.IsCompactInspectorLayout
                            && window.CurrentShell.GridViewerBounds.Width >= 500
                            && window.CurrentShell.GridViewer.RealizedRowCount > 0
                            && window.BrowseControlsForSmoke is not null
                            && window.BrowseControlsForSmoke
                                .PrimaryToolbarIsContainedForSmoke
                            && window.BrowseControlsForSmoke
                                .SearchUsesSharedThemeForSmoke,
                            $"MainWindow responsive/layout virtualization or browse command containment regressed at {scaling:P0} render scaling.");
                    }

                    // The render-scaling matrix above intentionally
                    // ends at 225% in the baseline iteration. Normalize back
                    // to 1.0 before named 900x600 Viewer evidence so the
                    // baseline and text225 captures differ by text scale only.
                    window.SetRenderScaling(1.0);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        Math.Abs(
                            window.RenderScaling - 1.0) < 0.001,
                        "Focused-view visual evidence did not normalize render scaling to 100%.");

                    Require(
                        window.CurrentShell.GridViewer.FocusAsset(0)
                        && window.CurrentShell.IsAssetFocusedForSmoke(0),
                        "Focused-view acceptance could not focus the realized invoking thumbnail.");

                    await window.CurrentShell
                        .OpenFocusedViewAsync(0);
                    Dispatcher.UIThread.RunJobs();

                    Require(
                        Math.Abs(
                            window.LightboxBounds.Width
                            - window.ClientSize.Width) < 1
                        && Math.Abs(
                            window.LightboxBounds.Height
                            - window.ClientSize.Height) < 1,
                        "Focused lightbox did not cover the complete MainWindow client area.");

                    Require(
                        window.IsLightboxVisible
                        && !window.IsWorkspaceInteractionEnabled
                        && window.CurrentShell.IsFocusedViewVisible
                        && window.CurrentShell.DetailViewer.SelectedAssetIndex == 0,
                        "Focused image viewer did not mount as a modal MainWindow-level lightbox.");

                    if (iteration is 0 or 2)
                    {
                        // The Viewer intentionally fades idle chrome, but
                        // acceptance evidence must show the discoverable
                        // controls a first-time user sees on entry.
                        var detailViewerType =
                            window.CurrentShell.DetailViewer.GetType();
                        detailViewerType
                            .GetMethod(
                                "RevealChromeForSmoke",
                                System.Reflection.BindingFlags.Instance
                                | System.Reflection.BindingFlags.NonPublic)
                            ?.Invoke(
                                window.CurrentShell.DetailViewer,
                                null);
                        Dispatcher.UIThread.RunJobs();
                        var chromeVisible =
                            detailViewerType
                                .GetProperty(
                                    "IsChromeVisibleForSmoke",
                                    System.Reflection.BindingFlags.Instance
                                    | System.Reflection.BindingFlags.NonPublic)
                                ?.GetValue(
                                    window.CurrentShell.DetailViewer)
                            is bool visible
                            && visible;
                        Require(
                            chromeVisible,
                            "Focused Viewer acceptance evidence did not expose its primary command chrome.");

                        var viewerFitButton =
                            window.GetVisualDescendants()
                                .OfType<Button>()
                                .FirstOrDefault(
                                    button =>
                                        string.Equals(
                                            AutomationProperties.GetAutomationId(
                                                button),
                                            "viewer.fit",
                                            StringComparison.Ordinal));
                        var expectedViewerCaptionSize =
                            12d
                            * (iteration == 2
                                ? 2.25
                                : 1.0);
                        Require(
                            viewerFitButton is not null
                            && Math.Abs(
                                viewerFitButton.FontSize
                                - expectedViewerCaptionSize) < 0.01
                            && Math.Abs(
                                LumineVisualMetrics.TextScaleFactor
                                - (iteration == 2
                                    ? 2.25
                                    : 1.0)) < 0.001,
                            $"Focused Viewer did not inherit the expected text scale: iteration={iteration}, metric={LumineVisualMetrics.TextScaleFactor:N2}, fitFont={viewerFitButton?.FontSize:N2}.");

                        CaptureVisualEvidence(
                            window,
                            iteration == 2
                                ? "focused-viewer-900x600-text225"
                                : "focused-viewer-900x600");

                        if (iteration == 2
                            && visualOutputDirectory is not null)
                        {
                            var baselineViewerEvidence =
                                File.ReadAllBytes(
                                    Path.Combine(
                                        visualOutputDirectory,
                                        "focused-viewer-900x600.png"));
                            var scaledViewerEvidence =
                                File.ReadAllBytes(
                                    Path.Combine(
                                        visualOutputDirectory,
                                        "focused-viewer-900x600-text225.png"));
                            Require(
                                !baselineViewerEvidence.SequenceEqual(
                                    scaledViewerEvidence),
                                "225% Focused Viewer visual evidence duplicated the 100% capture.");
                        }
                    }

                    var unnamedIconButton =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .FirstOrDefault(
                                button =>
                                    (button.Content
                                        is Avalonia.Controls.Shapes.Path
                                    || button.Content is Viewbox
                                    {
                                        Child: Canvas
                                    })
                                    && string.IsNullOrWhiteSpace(
                                        AutomationProperties.GetName(
                                            button)));
                    Require(
                        unnamedIconButton is null,
                        "An icon-only product control is missing an accessibility name.");

                    var fullScreenAutomation =
                        window.GetVisualDescendants()
                            .OfType<Button>()
                            .FirstOrDefault(
                                button =>
                                    string.Equals(
                                        AutomationProperties
                                            .GetAutomationId(button),
                                        "viewer.fullscreen",
                                        StringComparison.Ordinal));
                    Require(
                        fullScreenAutomation is not null
                        && string.Equals(
                            AutomationProperties.GetAcceleratorKey(
                                fullScreenAutomation),
                            "F11",
                            StringComparison.Ordinal),
                        "Focused viewer full-screen automation metadata/accelerator regressed.");

                    Require(
                        window.IsFocusInsideLightboxForSmoke,
                        "Opening the lightbox did not move keyboard focus into the modal layer.");

                    // Route keys through the actual mounted Viewer,
                    // not a synthetic shortcut helper. Modified shortcuts
                    // belong to the OS/parent; Shift+OemPlus remains '+'.
                    var focusedKeyboardViewer =
                        window.CurrentShell.DetailViewer;
                    var metadataVisibilityProperty =
                        focusedKeyboardViewer.GetType().GetProperty(
                            "IsMetadataVisibleForSmoke",
                            BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException(
                            "Viewer info visibility smoke contract missing.");
                    bool ViewerInfoVisible() =>
                        metadataVisibilityProperty.GetValue(
                            focusedKeyboardViewer) is true;
                    var originalInfoVisible = ViewerInfoVisible();
                    var originalViewerZoom = focusedKeyboardViewer.Zoom;
                    foreach (var (viewerKey, modifiers) in new[]
                             {
                                 (Key.Right, KeyModifiers.Control),
                                 (Key.Left, KeyModifiers.Alt),
                                 (Key.I, KeyModifiers.Control),
                                 (Key.F11, KeyModifiers.Alt),
                                 (Key.D0, KeyModifiers.Shift),
                                 (Key.D1, KeyModifiers.Control),
                                 (Key.OemPlus, KeyModifiers.Control),
                                 (Key.OemMinus, KeyModifiers.Shift),
                                 (Key.Add, KeyModifiers.Alt)
                             })
                    {
                        var modifiedViewerKey = new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = viewerKey,
                            KeyModifiers = modifiers
                        };
                        focusedKeyboardViewer.RaiseEvent(modifiedViewerKey);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            !modifiedViewerKey.Handled
                            && focusedKeyboardViewer.SelectedAssetIndex == 0
                            && ViewerInfoVisible() == originalInfoVisible
                            && Math.Abs(focusedKeyboardViewer.Zoom
                                - originalViewerZoom) < 0.0001
                            && !window.IsLightboxFullScreen
                            && window.IsFocusInsideLightboxForSmoke,
                            $"Focused Viewer stole {modifiers}+{viewerKey}.");
                    }

                    var preHandledViewerKey = new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.I,
                        Handled = true
                    };
                    focusedKeyboardViewer.RaiseEvent(preHandledViewerKey);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        ViewerInfoVisible() == originalInfoVisible,
                        "Focused Viewer toggled info for already-handled I.");

                    // Plain I remains an owned Viewer accelerator.
                    var plainInfo = new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.I
                    };
                    focusedKeyboardViewer.RaiseEvent(plainInfo);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        plainInfo.Handled
                        && ViewerInfoVisible() != originalInfoVisible,
                        "Focused Viewer plain I did not toggle image info.");
                    focusedKeyboardViewer.RaiseEvent(new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.I
                    });
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        ViewerInfoVisible() == originalInfoVisible,
                        "Focused Viewer info did not return to its initial state.");

                    // Keep literal '+' usable on layouts that require Shift.
                    var shiftedPlus = new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.OemPlus,
                        KeyModifiers = KeyModifiers.Shift
                    };
                    focusedKeyboardViewer.RaiseEvent(shiftedPlus);
                    for (var attempt = 0;
                         attempt < 100 && (!shiftedPlus.Handled
                             || focusedKeyboardViewer.Zoom
                                 <= originalViewerZoom + 0.0001);
                         attempt++)
                    {
                        Dispatcher.UIThread.RunJobs();
                        await Task.Delay(5);
                    }
                    Require(
                        shiftedPlus.Handled
                        && focusedKeyboardViewer.Zoom
                            > originalViewerZoom + 0.0001,
                        "Focused Viewer Shift+plus zoom accelerator regressed.");
                    var plainFit = new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.D0
                    };
                    focusedKeyboardViewer.RaiseEvent(plainFit);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        plainFit.Handled,
                        "Focused Viewer plain 0 Fit accelerator regressed.");

                    for (var tabIndex = 0;
                         tabIndex < 12;
                         tabIndex++)
                    {
                        var focusedElement =
                            window.FocusManager
                                .GetFocusedElement()
                            as InputElement
                            ?? throw new InvalidOperationException(
                                "Lightbox lost its focused input element during Tab-cycle acceptance.");

                        focusedElement.RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent =
                                    InputElement.KeyDownEvent,
                                Key = Key.Tab,
                                KeyModifiers =
                                    tabIndex >= 6
                                        ? KeyModifiers.Shift
                                        : KeyModifiers.None
                            });
                        Dispatcher.UIThread.RunJobs();

                        Require(
                            window.IsFocusInsideLightboxForSmoke,
                            "Tab/Shift+Tab escaped the modal lightbox into the background workspace.");
                    }

                    // Real lightbox routing must reserve Esc for plain
                    // dismissal only. Ctrl/Shift/Alt combinations must not
                    // dismiss it or steal focus from its Tab-cycle.
                    var lightboxEscapeTarget =
                        window.FocusManager.GetFocusedElement()
                            as InputElement
                        ?? throw new InvalidOperationException(
                            "Focused Viewer lost its keyboard target before Escape routing smoke.");
                    foreach (var modifiers in new[]
                             {
                                 KeyModifiers.Control,
                                 KeyModifiers.Shift,
                                 KeyModifiers.Alt,
                                 KeyModifiers.Control | KeyModifiers.Shift
                             })
                    {
                        var modifiedLightboxEscape =
                            new KeyEventArgs
                            {
                                RoutedEvent = InputElement.KeyDownEvent,
                                Key = Key.Escape,
                                KeyModifiers = modifiers
                            };
                        lightboxEscapeTarget.RaiseEvent(
                            modifiedLightboxEscape);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            !modifiedLightboxEscape.Handled
                            && window.IsLightboxVisible
                            && window.CurrentShell.IsFocusedViewVisible
                            && window.IsFocusInsideLightboxForSmoke,
                            $"Focused Viewer lightbox intercepted {modifiers}+Escape or lost modal focus.");
                    }

                    var alreadyHandledLightboxEscape =
                        new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = Key.Escape,
                            Handled = true
                        };
                    lightboxEscapeTarget.RaiseEvent(
                        alreadyHandledLightboxEscape);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        window.IsLightboxVisible
                        && window.CurrentShell.IsFocusedViewVisible,
                        "Focused Viewer dismissed an already-handled Escape.");

                    var windowStateBeforeFullscreen =
                        window.WindowState;
                    window.ToggleLightboxFullScreen();
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        window.IsLightboxFullScreen
                        && window.WindowState
                            == WindowState.FullScreen,
                        "Focused viewer did not enter full-screen state.");

                    window.ToggleLightboxFullScreen();
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        !window.IsLightboxFullScreen
                        && window.WindowState
                            == windowStateBeforeFullscreen,
                        "Focused viewer did not restore the prior window state after full-screen exit.");

                    window.ToggleLightboxFullScreen();
                    Dispatcher.UIThread.RunJobs();

                    var focusedGeometry =
                        window.CurrentShell
                            .FocusedViewerGeometryForSmoke;
                    var detailImageBounds =
                        focusedGeometry.ImageBounds;
                    var detailViewportBounds =
                        focusedGeometry.ViewportBounds;
                    var detailImageCenterX =
                        detailImageBounds.X
                        + (detailImageBounds.Width / 2);
                    var detailImageCenterY =
                        detailImageBounds.Y
                        + (detailImageBounds.Height / 2);
                    var detailViewportCenterX =
                        detailViewportBounds.X
                        + (detailViewportBounds.Width / 2);
                    var detailViewportCenterY =
                        detailViewportBounds.Y
                        + (detailViewportBounds.Height / 2);

                    Require(
                        detailImageBounds.Width > 0
                        && detailImageBounds.Height > 0
                        && Math.Abs(
                            detailImageCenterX
                            - detailViewportCenterX) <= 1.5
                        && Math.Abs(
                            detailImageCenterY
                            - detailViewportCenterY) <= 1.5,
                        "Focused image did not start visually centered in the viewer viewport.");

                    // The focus contract is tied to the element that opened
                    // the modal, not whichever asset happens to be selected
                    // inside the viewer when it closes.
                    await window.CurrentShell.DetailViewer
                        .SelectAsync(1);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        window.CurrentShell.DetailViewer.SelectedAssetIndex == 1,
                        "Focused viewer did not move away from the invoking asset for focus-return coverage.");

                    var plainLightboxEscape =
                        new KeyEventArgs
                        {
                            RoutedEvent = InputElement.KeyDownEvent,
                            Key = Key.Escape
                        };
                    lightboxEscapeTarget.RaiseEvent(
                        plainLightboxEscape);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        plainLightboxEscape.Handled
                        && window.CurrentShell
                            .IsAssetFocusedForSmoke(0),
                        "Plain Escape did not dismiss the lightbox and restore keyboard focus to the invoking thumbnail.");

                    window.SetRenderScaling(1.0);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        !window.IsLightboxVisible
                        && !window.IsLightboxFullScreen
                        && window.WindowState
                            == windowStateBeforeFullscreen
                        && window.IsWorkspaceInteractionEnabled
                        && !window.CurrentShell.IsFocusedViewVisible,
                        "Closing the focused image viewer did not release modality/full-screen state and restore workspace interaction.");

                    // The actual Inspector "画像を表示" action is a
                    // different keyboard origin from a grid tile.
                    // Closing the focused modal must restore the live
                    // Inspector command instead of dropping users back
                    // into the thumbnail strip mid-editing.
                    window.CurrentShell.GridViewer.SelectAsset(0);
                    await window.CurrentShell.ShowContextDetailAsync();
                    Dispatcher.UIThread.RunJobs();
                    var inspectorOpenImageCommand =
                        window.CurrentShell.ContextDetail
                            .GetVisualDescendants()
                            .OfType<Button>()
                            .Single(button =>
                                AutomationProperties.GetName(button)
                                    == "画像を表示");
                    Require(
                        inspectorOpenImageCommand.IsEnabled
                        && inspectorOpenImageCommand.IsEffectivelyVisible
                        && inspectorOpenImageCommand.Focus(),
                        "Inspector focused-view invoker was not keyboard reachable.");

                    await window.CurrentShell.OpenFocusedViewAsync(0);
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        window.IsLightboxVisible
                        && window.IsFocusInsideLightboxForSmoke,
                        "Inspector-invoked focused viewer failed to establish modality.");

                    await window.CurrentShell.DetailViewer.SelectAsync(1);
                    Dispatcher.UIThread.RunJobs();
                    // Navigating inside the focused view may legitimately
                    // synchronize a new selected asset back to the Gallery.
                    // The close operation must preserve whichever selection
                    // is current, not silently roll back to the opener.
                    var selectionBeforeInspectorReturn =
                        window.CurrentShell.GridViewer.SelectedAssetIndex;
                    window.CurrentShell.CloseFocusedView();
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        !window.IsLightboxVisible
                        && window.IsWorkspaceInteractionEnabled
                        && window.CurrentShell.IsContextDetailVisible
                        && inspectorOpenImageCommand.IsFocused
                        && window.CurrentShell.GridViewer.SelectedAssetIndex
                            == selectionBeforeInspectorReturn,
                        "Closing Inspector-invoked focused viewer lost the live Inspector command or silently rewound Gallery selection.");

                    // If Inspector is hidden while the modal is open, its
                    // invoker is no longer a valid keyboard destination:
                    // fall back to the invoking thumbnail index.
                    Require(
                        inspectorOpenImageCommand.Focus(),
                        "Inspector invoker could not refocus before fallback verification.");
                    await window.CurrentShell.OpenFocusedViewAsync(0);
                    Dispatcher.UIThread.RunJobs();
                    window.CurrentShell.HideContextDetail();
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        window.IsLightboxVisible
                        && window.IsFocusInsideLightboxForSmoke
                        && !window.CurrentShell.IsContextDetailVisible,
                        "Closing the underlying Inspector stole modal Viewer keyboard focus.");
                    window.CurrentShell.CloseFocusedView();
                    Dispatcher.UIThread.RunJobs();
                    Require(
                        !window.IsLightboxVisible
                        && !window.CurrentShell.IsContextDetailVisible
                        && window.CurrentShell.IsAssetFocusedForSmoke(0),
                        "Closing viewer restored focus to a hidden Inspector rather than the invoking thumbnail.");

                    var cacheSafetyAsset =
                        await window.CurrentRuntime!
                            .ViewerSession
                            .GetAssetAsync(0);
                    await window.CurrentRuntime
                        .LibraryService
                        .SetUserMetadataAsync(
                            window.CurrentRuntime.Library.Id,
                            cacheSafetyAsset.Id,
                            new AssetUserMetadataUpdate(
                                Notes:
                                    "cache-prune-safety",
                                Tags:
                                    ["cache-prune-safety"]));
                    var disposableCacheDirectory =
                        Path.Combine(
                            repeatedPaths.ThumbnailCachePath,
                            "aa",
                            "bb");
                    Directory.CreateDirectory(
                        disposableCacheDirectory);
                    var disposableCacheFile =
                        Path.Combine(
                            disposableCacheDirectory,
                            "settings-smoke.webp");
                    await File.WriteAllBytesAsync(
                        disposableCacheFile,
                        [1, 2, 3, 4]);

                    var cachePrune =
                        await window.PruneThumbnailCacheForSmokeAsync();
                    var metadataAfterCachePrune =
                        await window.CurrentRuntime
                            .LibraryService
                            .GetUserMetadataAsync(
                                window.CurrentRuntime.Library.Id,
                                cacheSafetyAsset.Id);
                    Require(
                        cachePrune.FilesDeleted >= 1
                        && !File.Exists(
                            disposableCacheFile)
                        && File.Exists(
                            Path.Combine(
                                repeatedLibraryRoot,
                                "first.bmp"))
                        && File.Exists(
                            repeatedPaths.DatabasePath)
                        && metadataAfterCachePrune is not null
                        && metadataAfterCachePrune.Notes
                            == "cache-prune-safety"
                        && metadataAfterCachePrune.Tags.Contains(
                            "cache-prune-safety"),
                        "Display-cache deletion touched an original image or user-owned metadata.");

                    if (iteration == 0)
                    {
                        Require(
                            window.CurrentRuntime!.ThumbnailCache.ConfiguredByteLimit
                                == 128L * 1024 * 1024,
                            "Persisted non-default thumbnail cache budget did not reach the real CoreViewerRuntime.");
                    }

                    var diagnostics =
                        await window.BuildRuntimeDiagnosticsTextAsync();
                    Require(
                        diagnostics.Contains(
                            "Effective bounded resource policy:",
                            StringComparison.Ordinal)
                        && diagnostics.Contains(
                            "Thumbnail cache files:",
                            StringComparison.Ordinal)
                        && diagnostics.Contains(
                            "Configured thumbnail storage: MemoryOnly",
                            StringComparison.Ordinal)
                        && diagnostics.Contains(
                            "Thumbnail storage mode: MemoryOnly",
                            StringComparison.Ordinal),
                        "User-visible runtime diagnostics omitted the product-default memory-only policy/cache state.");

                    if (iteration == 2)
                    {
                        // #737: Replacing a Library runtime, not only
                        // closing MainWindow, must drain a real manual
                        // reconcile before disposing its SQLite owner.
                        var switchRescanEntered =
                            new TaskCompletionSource<bool>(
                                TaskCreationOptions.RunContinuationsAsynchronously);
                        var releaseSwitchRescan =
                            new TaskCompletionSource<bool>(
                                TaskCreationOptions.RunContinuationsAsynchronously);
                        window.RescanAfterReconcileForSmokeAsync = async () =>
                        {
                            switchRescanEntered.TrySetResult(true);
                            await releaseSwitchRescan.Task;
                        };

                        Task? pendingSwitch = null;
                        Task? pendingSwitchRescan = null;
                        try
                        {
                            pendingSwitchRescan =
                                window.RescanActiveLibraryForSmokeAsync();
                            await switchRescanEntered.Task.WaitAsync(
                                TimeSpan.FromSeconds(10));
                            window.RescanAfterReconcileForSmokeAsync = null;

                            pendingSwitch =
                                window.OpenLibraryAsync(repeatedEmptyLibraryRoot);
                            for (var switchDrainAttempt = 0;
                                 switchDrainAttempt < 10;
                                 switchDrainAttempt++)
                            {
                                Dispatcher.UIThread.RunJobs();
                                await Task.Delay(5);
                            }
                            Require(
                                !pendingSwitch.IsCompleted
                                && !pendingSwitchRescan.IsCompleted,
                                "Library switch disposed a runtime before its active manual SQLite rescan callback finished.");
                        }
                        finally
                        {
                            window.RescanAfterReconcileForSmokeAsync = null;
                            releaseSwitchRescan.TrySetResult(true);
                        }

                        await pendingSwitchRescan!;
                        await pendingSwitch!;
                        Require(
                            window.CurrentRuntime is not null
                            && window.CurrentShell is null
                            && window.ProductShellState == "EmptyLibrary",
                            "Library switch failed after safely draining manual SQLite reconciliation.");

                        await window.OpenLibraryAsync(repeatedLibraryRoot);
                        Dispatcher.UIThread.RunJobs();
                        Require(
                            window.CurrentRuntime is not null
                            && window.CurrentShell is not null
                            && window.ProductShellState == "Workspace",
                            "Reopening after a drained manual rescan lost the active Viewer runtime.");
                    }

                    var detail =
                        window.CurrentShell!.DetailViewer;
                    await detail.SelectAsync(0);

                    var originalTask =
                        detail.ActualSizeAsync();
                    var nextTask =
                        detail.SelectAsync(1);

                    // #737: The close barrier must cover BOTH refresh
                    // ownership paths: a superseded tracked request and a
                    // direct non-cancelled Tag-style navigation refresh.
                    // Hold a real loaded DB snapshot at its commit boundary;
                    // neither can be abandoned while the window closes.
                    TaskCompletionSource<bool>? releaseNavigation = null;
                    TaskCompletionSource<bool>? releasePublication = null;
                    TaskCompletionSource<bool>? releaseCatalog = null;
                    TaskCompletionSource<bool>? releaseRescan = null;
                    TaskCompletionSource<bool>? releaseSupersededOpen = null;
                    Task? pendingSupersededOpen = null;
                    Task? pendingDisposal = null;
                    Task? directNavigationTask = null;
                    Task? pendingCatalog = null;
                    Task? pendingRescan = null;
                    Task<PublicationDestinationInfo?>? pendingPublication = null;
                    try
                    {
                        if (iteration is 0 or 1)
                        {
                            var entered = new TaskCompletionSource<bool>(
                                TaskCreationOptions.RunContinuationsAsynchronously);
                            releaseNavigation = new TaskCompletionSource<bool>(
                                TaskCreationOptions.RunContinuationsAsynchronously);
                            var releaseForCallback = releaseNavigation;
                            window.NavigationBeforeCommitForSmokeAsync = async () =>
                            {
                                entered.TrySetResult(true);
                                await releaseForCallback.Task;
                            };
                            if (iteration == 0)
                            {
                                // A cancelled, superseded refresh is still
                                // owned until its final continuation exits.
                                window.StartNavigationRefreshForSmoke();
                            }
                            else
                            {
                                // Mimics mutation-driven navigation: it uses
                                // CancellationToken.None and must be tracked
                                // even though no latest-refresh slot owns it.
                                directNavigationTask =
                                    window.NavigationRefreshWithoutCancellationForSmokeAsync();
                            }

                            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                            window.NavigationBeforeCommitForSmokeAsync = null;
                            if (iteration == 0)
                            {
                                window.StartNavigationRefreshForSmoke();
                                await window.NavigationRefreshForSmokeAsync();
                            }
                        }

                        if (iteration == 2)
                        {
                            // #737: the first real CoreViewerRuntime.OpenAsync
                            // has returned an owned runtime but has not yet
                            // transferred it to MainWindow. A newer open
                            // supersedes it, and close must still join the
                            // older request's finally/disposal.
                            var oldOpenEntered =
                                new TaskCompletionSource<bool>(
                                    TaskCreationOptions.RunContinuationsAsynchronously);
                            releaseSupersededOpen =
                                new TaskCompletionSource<bool>(
                                    TaskCreationOptions.RunContinuationsAsynchronously);
                            var releaseForOldOpen = releaseSupersededOpen;
                            window.OpenAfterRuntimeCreatedForSmokeAsync = async openedRoot =>
                            {
                                if (string.Equals(
                                        openedRoot,
                                        repeatedEmptyLibraryRoot,
                                        StringComparison.OrdinalIgnoreCase))
                                {
                                    oldOpenEntered.TrySetResult(true);
                                    await releaseForOldOpen.Task;
                                }
                            };
                            pendingSupersededOpen =
                                window.OpenLibraryAsync(repeatedEmptyLibraryRoot);
                            await oldOpenEntered.Task.WaitAsync(
                                TimeSpan.FromSeconds(10));
                            window.OpenAfterRuntimeCreatedForSmokeAsync = null;
                            await window.OpenLibraryAsync(repeatedLibraryRoot);
                            Dispatcher.UIThread.RunJobs();
                            Require(
                                window.CurrentRuntime is not null
                                && window.CurrentShell is not null
                                && window.ProductShellState == "Workspace"
                                && !pendingSupersededOpen.IsCompleted,
                                "New library open did not supersede the held older runtime safely.");

                            // A real Publication destination INSERT has
                            // completed, but the async callback is paused
                            // before returning to MainWindow. The SQLite
                            // owner remains tracked until that Task exits.
                            var publicationEntered =
                                new TaskCompletionSource<bool>(
                                    TaskCreationOptions.RunContinuationsAsynchronously);
                            releasePublication =
                                new TaskCompletionSource<bool>(
                                    TaskCreationOptions.RunContinuationsAsynchronously);
                            var releaseForPublication = releasePublication;
                            window.PublicationBeforeCommitForSmokeAsync = async () =>
                            {
                                publicationEntered.TrySetResult(true);
                                await releaseForPublication.Task;
                            };
                            pendingPublication =
                                window.CreatePublicationDestinationForSmokeAsync(
                                    "shutdown-owned-publication-smoke",
                                    "other");
                            await publicationEntered.Task.WaitAsync(
                                TimeSpan.FromSeconds(10));
                            window.PublicationBeforeCommitForSmokeAsync = null;

                            // #737: a real idempotent catalog SQLite UPDATE
                            // (enabled -> enabled) must be close-owned too.
                            // Hold AFTER the completed write but BEFORE its
                            // UI continuation; the Publication gate lets us
                            // verify the catalog independently.
                            var catalogEntered =
                                new TaskCompletionSource<bool>(
                                    TaskCreationOptions.RunContinuationsAsynchronously);
                            releaseCatalog =
                                new TaskCompletionSource<bool>(
                                    TaskCreationOptions.RunContinuationsAsynchronously);
                            var releaseForCatalog = releaseCatalog;
                            window.LibraryCatalogBeforeCommitForSmokeAsync = async () =>
                            {
                                catalogEntered.TrySetResult(true);
                                await releaseForCatalog.Task;
                            };
                            pendingCatalog =
                                window.RefreshEnabledLibraryRegistrationForSmokeAsync();
                            await catalogEntered.Task.WaitAsync(
                                TimeSpan.FromSeconds(10));
                            window.LibraryCatalogBeforeCommitForSmokeAsync = null;

                            // After an actual filesystem + SQLite reconcile,
                            // suspend before its UI continuation. A close
                            // cancels any active scan but MUST also await
                            // this already-finished SQL callback. It is an
                            // independent owner from Catalog and Publication.
                            var rescanEntered =
                                new TaskCompletionSource<bool>(
                                    TaskCreationOptions.RunContinuationsAsynchronously);
                            releaseRescan =
                                new TaskCompletionSource<bool>(
                                    TaskCreationOptions.RunContinuationsAsynchronously);
                            var releaseForRescan = releaseRescan;
                            window.RescanAfterReconcileForSmokeAsync = async () =>
                            {
                                rescanEntered.TrySetResult(true);
                                await releaseForRescan.Task;
                            };
                            pendingRescan =
                                window.RescanActiveLibraryForSmokeAsync();
                            await rescanEntered.Task.WaitAsync(
                                TimeSpan.FromSeconds(10));
                            window.RescanAfterReconcileForSmokeAsync = null;
                        }

                        if (iteration == 1)
                            pendingDisposal = window.DisposeAsync().AsTask();
                        else
                            window.Close();
                        if (releasePublication is not null)
                        {
                            for (var drainAttempt = 0; drainAttempt < 10;
                                 drainAttempt++)
                            {
                                Dispatcher.UIThread.RunJobs();
                                await Task.Delay(5);
                            }
                            Require(
                                window.IsVisible,
                                "MainWindow closed before a pending Publication write callback finished draining.");

                            // Release only Publication. Catalog is still
                            // held; close must not complete until BOTH
                            // independent SQLite callback owners drain.
                            releasePublication.TrySetResult(true);
                            await pendingPublication!;
                            for (var catalogDrainAttempt = 0;
                                 catalogDrainAttempt < 10;
                                 catalogDrainAttempt++)
                            {
                                Dispatcher.UIThread.RunJobs();
                                await Task.Delay(5);
                            }
                            Require(
                                window.IsVisible && pendingCatalog is { IsCompleted: false },
                                "MainWindow closed while a library-catalog SQLite mutation still owned an unfinished callback.");

                            // Now release Catalog as well. The completed
                            // reconciliation is still suspended, so the
                            // window must not close early even though all
                            // other explicitly held database tasks drained.
                            releaseCatalog!.TrySetResult(true);
                            await pendingCatalog!;
                            for (var rescanDrainAttempt = 0;
                                 rescanDrainAttempt < 10;
                                 rescanDrainAttempt++)
                            {
                                Dispatcher.UIThread.RunJobs();
                                await Task.Delay(5);
                            }
                            Require(
                                window.IsVisible
                                && pendingRescan is { IsCompleted: false },
                                "MainWindow closed before the in-flight library rescan callback completed.");

                            // Release every other explicitly held SQLite
                            // operation; the superseded *local* runtime
                            // must alone be sufficient to hold shutdown.
                            releaseRescan!.TrySetResult(true);
                            await pendingRescan!;
                            for (var oldOpenDrainAttempt = 0;
                                 oldOpenDrainAttempt < 10;
                                 oldOpenDrainAttempt++)
                            {
                                Dispatcher.UIThread.RunJobs();
                                await Task.Delay(5);
                            }
                            Require(
                                window.IsVisible
                                && pendingSupersededOpen is { IsCompleted: false },
                                "MainWindow closed before the superseded library open disposed its private SQLite runtime.");
                        }
                        if (releaseNavigation is not null)
                        {
                            for (var drainAttempt = 0; drainAttempt < 10;
                                 drainAttempt++)
                            {
                                Dispatcher.UIThread.RunJobs();
                                await Task.Delay(5);
                            }
                            Require(
                                window.IsVisible,
                                iteration == 0
                                    ? "MainWindow closed before a superseded navigation refresh finished draining."
                                    : "MainWindow closed before a direct non-cancelled navigation refresh finished draining.");
                        }
                    }
                    finally
                    {
                        window.NavigationBeforeCommitForSmokeAsync = null;
                        window.PublicationBeforeCommitForSmokeAsync = null;
                        window.LibraryCatalogBeforeCommitForSmokeAsync = null;
                        window.RescanAfterReconcileForSmokeAsync = null;
                        window.OpenAfterRuntimeCreatedForSmokeAsync = null;
                        releaseSupersededOpen?.TrySetResult(true);
                        releaseNavigation?.TrySetResult(true);
                        releasePublication?.TrySetResult(true);
                        releaseCatalog?.TrySetResult(true);
                        releaseRescan?.TrySetResult(true);
                    }

                    if (pendingSupersededOpen is not null)
                    {
                        await pendingSupersededOpen;
                        Require(
                            window.ProductShellState != "EmptyLibrary",
                            "Cancelled older open overwrote the newer library's visible product state.");
                    }

                    if (pendingCatalog is not null)
                    {
                        await pendingCatalog;
                    }

                    if (pendingRescan is not null)
                    {
                        await pendingRescan;
                    }

                    if (pendingPublication is not null)
                    {
                        var completedPublication = await pendingPublication;
                        Require(
                            completedPublication is null,
                            "A Publication mutation committed stale navigation data after close began.");
                    }

                    if (directNavigationTask is not null)
                    {
                        await directNavigationTask;
                    }

                    for (var attempt = 0;
                         attempt < 10000
                         && window.IsVisible;
                         attempt++)
                    {
                        Dispatcher.UIThread.RunJobs();
                        await Task.Delay(1);
                    }

                    Dispatcher.UIThread.RunJobs();

                    try
                    {
                        await originalTask;
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    try
                    {
                        await nextTask;
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    if (pendingDisposal is not null)
                    {
                        await pendingDisposal.WaitAsync(TimeSpan.FromSeconds(10));
                        await window.DisposeAsync();
                    }

                    Require(
                        !window.IsVisible,
                        "MainWindow did not complete its coordinated close.");
                    Require(
                        window.CurrentRuntime is null
                        && window.CurrentShell is null,
                        "MainWindow returned from close with owned Viewer runtime state still attached.");

                    return 0;
                },
                CancellationToken.None);

            await appHost.CompleteCleanShutdownAsync();
        }

        LibraryDatabase.ClearPools();

        var walPath =
            repeatedPaths.DatabasePath + "-wal";
        Require(
            !File.Exists(walPath)
            || new FileInfo(walPath).Length == 0,
            "Repeated MainWindow close left a non-empty SQLite WAL.");

        try
        {
            Directory.Delete(
                repeatedLibraryRoot,
                recursive: true);
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException(
                $"MainWindow lifecycle iteration {iteration} returned before all source handles were released.",
                exception);
        }
        Exception? dataCleanupFailure = null;
        for (var dataCleanupAttempt = 0;
             dataCleanupAttempt < 40;
             dataCleanupAttempt++)
        {
            try
            {
                Directory.Delete(
                    repeatedDataRoot,
                    recursive: true);
                dataCleanupFailure = null;
                break;
            }
            catch (IOException exception)
                when (dataCleanupAttempt < 39)
            {
                dataCleanupFailure = exception;
                LibraryDatabase.ClearPools();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(25);
            }
        }

        if (Directory.Exists(repeatedDataRoot))
        {
            throw new InvalidOperationException(
                $"MainWindow lifecycle iteration {iteration} kept SQLite data handles locked beyond the bounded cleanup grace period.",
                dataCleanupFailure);
        }

        Directory.Delete(
            repeatedEmptyLibraryRoot,
            recursive: true);

        Environment.SetEnvironmentVariable(
            "LUMINE_TEXT_SCALE",
            previousTextScaleEnvironment);
        LumineVisualMetrics.ConfigureTextScaleFactor(
            baselineTextScale);
    }

    if (visualOutputDirectory is not null)
    {
        var expectedVisualEvidence =
            new[]
            {
                "design-system-scale-100",
                "design-system-scale-125",
                "design-system-scale-150",
                "design-system-scale-200",
                "design-system-scale-225",
                "design-system-focus-100",
                "design-system-focus-225",
                "welcome-1440x900",
                "loading-1440x900",
                "browse-900x600",
                "browse-1024x768",
                "browse-1440x900",
                "browse-1440x900-sidebar",
                "browse-1920x1080",
                "browse-filter-open-900x600",
                "browse-display-open-900x600",
                "browse-active-filter-900x600",
                "navigation-overlay-900x600",
                "navigation-overlay-900x600-text225",
                "navigation-pinned-1440x900",
                "navigation-pinned-1440x900-text225",
                "folders-navigation-420x600",
                "folders-selected-420x600",
                "folders-selected-420x600-text225",
                "folders-focus-420x600",
                "folders-focus-420x600-text225",
                "tags-selected-420x600",
                "tags-selected-420x600-text225",
                "tags-managed-selected-420x600",
                "tags-managed-selected-420x600-text225",
                "publication-navigation-420x600",
                "publication-detail-420x600",
                "bulk-selection-1100x720",
                "bulk-selection-900x600",
                "bulk-selection-900x600-text225",
                "bulk-selection-1440x900",
                "bulk-organize-1100x720",
                "bulk-more-1100x720",
                "bulk-organize-900x600-text225",
                "bulk-more-900x600-text225",
                "tags-assignment-1100x720",
                "tags-create-900x600-text225",
                "tags-create-custom-color-900x600-text225",
                "tags-edit-900x600-text225",
                "tags-edit-custom-color-900x600-text225",
                "publication-small-640x480",
                "publication-small-640x480-text225",
                "publication-guided-new-account",
                "publication-guided-existing-account",
                "dialog-confirm-danger",
                "dialog-confirm-danger-text225",
                "dialog-notify",
                "dialog-notify-text225",
                "inspector-organize-1100x720",
                "inspector-creative-1100x720",
                "inspector-publication-1100x720",
                "inspector-publication-collapsed-1100x720",
                "inspector-publication-expanded-1100x720",
                "inspector-information-1100x720",
                "inspector-generation-reuse",
                "inspector-editing-copy-handoff",
                "inspector-tab-1-900x600",
                "inspector-tab-2-900x600",
                "inspector-tab-3-900x600",
                "inspector-tab-1-900x600-text225",
                "inspector-tab-2-900x600-text225",
                "inspector-tab-3-900x600-text225",
                "inspector-900x600",
                "inspector-900x600-text225",
                "inspector-1440x900-drawer",
                "inspector-1920x1080-pinned",
                "focused-viewer-900x600",
                "focused-viewer-900x600-text225",
                "settings-1440x900",
                "settings-advanced-1440x900",
                "settings-900x600",
                "settings-900x600-text225",
                "empty-library-1440x900",
                "no-match-1440x900",
                "generation-search-editor-narrow",
                "assigned-tag-editor-narrow",
                "tag-dictionary-review-narrow",
                "tag-dictionary-candidates-narrow",
                "generation-search-indexed-no-match",
                "smart-folder-editor-narrow",
                "smart-folder-override-confirm",
                "error-1440x900",
                "error-900x600-text225"
            };
        if (OperatingSystem.IsWindows())
            expectedVisualEvidence = expectedVisualEvidence.Append("similarity-background-review").Append("similarity-registration-review").Append("similarity-geometry-preference-review").Append("similarity-expanded-candidate-review").Append("similarity-search-narrow-text225").Append("similarity-selected-narrow-text225").ToArray();
        var missingEvidence =
            expectedVisualEvidence
                .Where(
                    name =>
                        !visualEvidenceNames.Contains(
                            name))
                .ToArray();
        var unexpectedEvidence =
            visualEvidenceNames.Except(expectedVisualEvidence, StringComparer.Ordinal).ToArray();
        Require(
            missingEvidence.Length == 0
            && unexpectedEvidence.Length == 0
            && visualEvidenceNames.Count
                == expectedVisualEvidence.Length,
            "Visual regression evidence set mismatch: missing=["
            + string.Join(", ", missingEvidence)
            + "], unexpected=["
            + string.Join(", ", unexpectedEvidence)
            + "]");
    }

    var formatExif =
        typeof(ContextualAssetDetailPanel).GetMethod(
            "FormatExif",
            BindingFlags.NonPublic
            | BindingFlags.Static)
        ?? throw new InvalidOperationException(
            "Inspector EXIF formatter was not found.");

    var formattedExif =
        formatExif.Invoke(
            null,
            [
                new AssetExifMetadata(
                    1,
                    3,
                    "Lumine Camera X",
                    "Lumine Lens 50mm",
                    "50.0 mm",
                    "f/2.8",
                    "1/125 sec.",
                    400,
                    "2026:10:05 23:45:00",
                    "N 35/1 41/1 1234/100",
                    "E 139/1 41/1 5678/100")
            ]) as string
        ?? throw new InvalidOperationException(
            "Inspector EXIF formatter returned no text.");

    Require(
        formattedExif.Contains(
            "カメラ: Lumine Camera X",
            StringComparison.Ordinal)
        && formattedExif.Contains(
            "レンズ: Lumine Lens 50mm",
            StringComparison.Ordinal)
        && formattedExif.Contains(
            "焦点距離: 50.0 mm",
            StringComparison.Ordinal)
        && formattedExif.Contains(
            "絞り: f/2.8",
            StringComparison.Ordinal)
        && formattedExif.Contains(
            "シャッター: 1/125 sec.",
            StringComparison.Ordinal)
        && formattedExif.Contains(
            "ISO: 400",
            StringComparison.Ordinal)
        && formattedExif.Contains(
            "撮影日時: 2026:10:05 23:45:00",
            StringComparison.Ordinal)
        && formattedExif.Contains(
            "GPS: N ",
            StringComparison.Ordinal),
        "Inspector did not present representative EXIF metadata with the restored information hierarchy.");

    var emptyExifText =
        formatExif.Invoke(
            null,
            [
                new AssetExifMetadata(
                    1,
                    3,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null)
            ]) as string;
    Require(
        string.Equals(
            emptyExifText,
            "EXIF情報はありません。",
            StringComparison.Ordinal),
        "Inspector did not render probed/no-EXIF state without noisy placeholder rows.");

    Console.WriteLine(
        "MainWindow lifecycle smoke: branded shell / Welcome-to-Workspace / repeated launch-close / rapid original-navigation close / diagnostics / handle release OK");

    Console.WriteLine(
        "App Detail adapter smoke: persistent preview / production full-resolution framebuffer copy / budget guard OK");
}
catch (Exception exception)
{
    smokeFailure = exception;
}

Exception? teardownFailure = null;
try
{
    LibraryDatabase.ClearPools();

    if (Directory.Exists(root))
    {
        Exception? cleanupFailure = null;
        for (var cleanupAttempt = 0;
             cleanupAttempt < 40;
             cleanupAttempt++)
        {
            try
            {
                Directory.Delete(
                    root,
                    recursive: true);
                cleanupFailure = null;
                break;
            }
            catch (IOException exception)
            {
                cleanupFailure = exception;
                if (cleanupAttempt == 39)
                {
                    break;
                }

                LibraryDatabase.ClearPools();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(25);
            }
        }

        if (Directory.Exists(root))
        {
            // Windows reports only the filename in the recursive-delete
            // IOException. Probe the actual remaining SQLite files *after*
            // the fixed grace period, without hiding the failure, increasing
            // the delay or disturbing the existing performance gates.
            var databaseFileProbes = new List<string>();
            try
            {
                foreach (var remainingDb in Directory
                             .EnumerateFiles(root, "*.db", SearchOption.AllDirectories)
                             .Take(8))
                {
                    var probe = "exclusive-open-ok";
                    try
                    {
                        using var exclusive = new FileStream(
                            remainingDb, FileMode.Open, FileAccess.ReadWrite,
                            FileShare.None);
                    }
                    catch (IOException io)
                    {
                        probe = $"exclusive-open-locked(0x{io.HResult:X8})";
                    }
                    catch (UnauthorizedAccessException denied)
                    {
                        probe = $"exclusive-open-denied(0x{denied.HResult:X8})";
                    }

                    var ownerDetails =
                        probe.StartsWith(
                            "exclusive-open-locked",
                            StringComparison.Ordinal)
                            ? WindowsFileLockOwnerProbe.DescribeOwners(
                                remainingDb)
                            : "not-queried";
                    databaseFileProbes.Add(
                        $"{Path.GetRelativePath(root, remainingDb)}={probe}; owners=[{ownerDetails}]");
                }
            }
            catch (IOException enumerationFailure)
            {
                databaseFileProbes.Add(
                    $"enumeration-ioerror(0x{enumerationFailure.HResult:X8})");
            }

            using var smokeProcess = Process.GetCurrentProcess();
            var forensicSummary =
                $"PID={smokeProcess.Id}; handles={smokeProcess.HandleCount}; " +
                $"remaining-db=[{string.Join(", ", databaseFileProbes)}]; " +
                $"last-error=0x{cleanupFailure?.HResult:X8}";
            Console.Error.WriteLine(
                $"App smoke teardown resource ownership: {forensicSummary}");
            throw new IOException(
                "App smoke temporary database handles remained locked after " +
                $"the bounded 40-attempt cleanup grace period. {forensicSummary}",
                cleanupFailure);
        }
    }
}
catch (Exception exception)
{
    teardownFailure = exception;
}

if (smokeFailure is not null && teardownFailure is not null)
    throw new AggregateException("App smoke and teardown both failed.", smokeFailure, teardownFailure);
if (smokeFailure is not null)
    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(smokeFailure).Throw();
if (teardownFailure is not null)
    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(teardownFailure).Throw();

internal static class AppSmokeExpected
{
    internal static readonly string[] RestoredScanExtensions =
        [".jpg", ".png", ".jfif"];
    internal static readonly string[] FailureCommandPaths =
        ["enable", "remove"];
    internal static readonly long[] JournalDeniedLibraryIds =
        [1001L, 1003L];
    internal static readonly long[] OtherJournalLibraryIds =
        [1002L, 1004L];
    internal static readonly double[] AccessibilityScales =
        [1.0, 2.25];
    internal static readonly string[] AgeRestrictionLabels =
        ["全年齢", "R-18", "R-18G"];
    internal static readonly string[] CustomColorInputs =
        ["#abc", "#123456", "#12345678"];
    internal static readonly double[] NarrowNavigationWidths =
        [250d, 280d, 300d];
    internal static readonly string[] InspectorFieldLabels =
        ["評価", "お気に入り", "状態", "タグ", "カラー", "ノート"];
    internal static readonly string[] InspectorColorLabels =
        ["未設定", "Red", "Orange", "Yellow", "Green", "Blue", "Purple", "Gray"];
    internal static readonly string[] InspectorSimpleRowLabels =
        ["評価", "お気に入り", "状態", "カラー"];
    internal static readonly string[] InspectorTabLabels =
        ["整理", "制作", "公開", "情報"];
    internal static readonly string[] BulkMenuLabels =
        ["タグ", "整理", "その他"];
    internal static readonly string[] PublicationProfileFields =
        ["公開先の名前", "公開先のサービス", "アカウントの公開先", "アカウントの表示名", "アカウントの識別子（任意）"];
    internal static readonly double[] RenderScaleFactors =
        [1.0, 1.25, 1.5, 2.0, 2.25];
    internal static readonly string[] SampleSortLabels =
        ["更新日時: 新しい順", "ファイル名: A → Z"];
    internal static readonly string[] SinglePublicationFixture =
        ["fixture.png"];
    internal static readonly string[] RequiredPublicationFields =
    [
        "1. 公開先とアカウント",
        "公開先サービス（必須）",
        "投稿アカウント（任意）",
        "2. 投稿内容",
        "公開日時（必須）",
        "投稿タイトル（任意）",
        "投稿本文（任意）",
        "投稿タグ（任意）",
        "3. 投稿画像",
        "選択画像（必須・1枚）"
    ];
    internal static readonly string[] OptionalPublicationFields =
        ["関連する作品（任意）", "投稿ID（任意）", "投稿URL（任意）"];
    internal static readonly string[] TwoPublicationFixtures =
        ["first-fixture.png", "second-fixture.png"];
    internal static readonly string[] CacheBudgetFieldLabels =
        ["ディスク保持上限", "高速再表示用メモリ上限", "画像先読み用メモリ上限（展開済み）"];
    internal static readonly string[] CacheBudgetConfirmationLabels =
        ["ディスク保持上限を保存しました。次回起動から有効です。", "メモリ上限を保存しました。次回起動から有効です。", "画像先読み用メモリ上限を保存しました。次回起動から有効です。"];
    internal static readonly string[] ViewerDefaultFieldLabels =
        ["表示", "密度", "並び順"];
    internal static readonly string[] SettingsFocusFieldLabels =
        ["表示", "密度", "並び順", "ディスク保持上限", "高速再表示用メモリ上限", "画像先読み用メモリ上限（展開済み）"];
    internal static readonly string[] SettingsDisclosureLabels =
        ["詳細設定", "保存場所と診断の詳細"];
    internal static readonly bool[] NavigationVisibilityStates =
        [true, false];
    internal static readonly string[] InspectorBulkMenuLabels =
        ["整理", "その他"];
    internal static readonly double[] InitialRenderScale =
        [1.0];
    internal static readonly double[] AdditionalRenderScales =
        [1.25, 1.5, 2.0, 2.25];
}

internal sealed class AppAdapterSmokeApplication : Application
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<AppAdapterSmokeApplication>()
            .UseSkia()
            .UseHeadless(
                new AvaloniaHeadlessPlatformOptions
                {
                    UseHeadlessDrawing = false,
                    OverlayPopups = true
                });

    public override void Initialize() =>
        App.ApplyProductTheme(this);
}


internal sealed class InlineProgress<T>(
    Action<T> report) : IProgress<T>
{
    private readonly Action<T> _report =
        report
        ?? throw new ArgumentNullException(nameof(report));

    public void Report(T value) =>
        _report(value);
}