namespace Lumine.App;

internal static class ProductRuntimeSmoke
{
    public const string Switch = "--product-smoke";

    public static bool IsRequested(
        IReadOnlyList<string> args) =>
        args.Any(static arg =>
            string.Equals(
                arg,
                Switch,
                StringComparison.Ordinal));

    public static AppDataPaths ResolveDataPaths(
        IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (SimilarityPilotInput.Optional(args,SimilarityPilotInput.RootFlag) is not null)
            return AppDataPaths.FromRoot(SimilarityPilotInput.ResolveFreshData(args)) with
            {
                LocationKind=AppDataLocationKind.Custom
            };

        var explicitDataDirectory =
            GetOptionalValue(
                args,
                "--data-dir=");
        return explicitDataDirectory is null
            ? AppDataPaths.Resolve(args)
            : AppDataPaths.FromRoot(
                explicitDataDirectory) with
            {
                LocationKind =
                    AppDataLocationKind.Custom
            };
    }

    public static async Task RunAsync(
        IReadOnlyList<string> args,
        AppHost host,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        if(SimilarityPilotInput.Optional(args,SimilarityPilotInput.RootFlag) is not null)
        {
            await SimilarityPilotRuntime.RunAsync(args,host,cancellationToken).ConfigureAwait(false);
            return;
        }

        var libraryDirectory = GetRequiredValue(
            args,
            "--library-dir=");

        // These are product-smoke-only lifecycle breadcrumbs in the
        // existing runtime.log, not a change to normal app startup or
        // an excuse to weaken the strict release performance gates.
        // If native startup stalls, each boundary identifies exactly
        // which existing filesystem/SQLite/viewer stage did not return.
        var progress = new SmokeOpenProgress(host.Log);

        for (var iteration = 0;
             iteration < 2;
             iteration++)
        {
            host.Log.Write(
                "product-smoke",
                $"Iteration {iteration + 1}/2: opening Core Viewer.");

            await using (var runtime =
                await CoreViewerRuntime.OpenAsync(
                    libraryDirectory,
                    host.DataPaths,
                    host.ResourcePolicy,
                    progress: progress,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false))
            {
                host.Log.Write(
                    "product-smoke",
                    $"Iteration {iteration + 1}/2: Core Viewer opened.");
                runtime.ShutdownProgress =
                    stage => host.Log.Write(
                        "product-smoke",
                        $"Filesystem sync shutdown: {stage}");

                if (runtime.AssetCount < 0)
                {
                    throw new InvalidOperationException(
                        "Product runtime returned a negative asset count.");
                }

                if (runtime.ThumbnailCache.ConfiguredByteLimit
                    != host.ResourcePolicy.ThumbnailCacheByteLimit)
                {
                    throw new InvalidOperationException(
                        "Product runtime did not apply the persisted Core resource policy.");
                }

                host.Log.Write(
                    "product-smoke",
                    $"Iteration {iteration + 1}/2: disposing Core Viewer.");
            }

            host.Log.Write(
                "product-smoke",
                $"Iteration {iteration + 1}/2: Core Viewer disposed.");
        }

        var walPath =
            host.DataPaths.DatabasePath + "-wal";
        if (File.Exists(walPath)
            && new FileInfo(walPath).Length != 0)
        {
            throw new InvalidOperationException(
                "Product runtime left a non-empty SQLite WAL after coordinated shutdown.");
        }

        await GenerationMetadataRuntimeSmoke.RunAsync(host.Log, host.ResourcePolicy, cancellationToken).ConfigureAwait(false);
        await SimilarityRuntimeSmoke.RunAsync(host.Log, cancellationToken).ConfigureAwait(false);

        // Only explicit smoke invocations opt into persistent cross-process
        // fixtures. Never create smart folders in the supplied user library.
        if (GetOptionalValue(args,"--smart-folder-restart-phase=") is { } phase)
        {
            if (GetOptionalValue(args,"--data-dir=") is null)
                throw new ArgumentException("Smart-folder restart smoke requires explicit isolated --data-dir.");
            await SavedSearchRuntimeSmoke.RunAsync(host,phase,cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class SmokeOpenProgress(AppEventLog log)
        : IProgress<CoreViewerOpenProgress>
    {
        public void Report(CoreViewerOpenProgress value)
        {
            // Synchronous report ensures a thread-pool starvation/hang
            // cannot reorder a useful last-stored stage breadcrumb.
            log.Write(
                "product-smoke",
                $"Core Viewer open stage: {value.Stage}; {value.Message}");
        }
    }

    private static string? GetOptionalValue(
        IReadOnlyList<string> args,
        string prefix)
    {
        var value = args
            .FirstOrDefault(arg =>
                arg.StartsWith(
                    prefix,
                    StringComparison.Ordinal));

        if (value is null)
        {
            return null;
        }

        if (value.Length == prefix.Length)
        {
            throw new ArgumentException(
                $"Product smoke requires {prefix}<path> when the option is supplied.");
        }

        return value[prefix.Length..];
    }

    private static string GetRequiredValue(
        IReadOnlyList<string> args,
        string prefix)
    {
        var value = args
            .FirstOrDefault(arg =>
                arg.StartsWith(
                    prefix,
                    StringComparison.Ordinal));

        if (value is null
            || value.Length == prefix.Length)
        {
            throw new ArgumentException(
                $"Product smoke requires {prefix}<path>.");
        }

        return value[prefix.Length..];
    }
}
