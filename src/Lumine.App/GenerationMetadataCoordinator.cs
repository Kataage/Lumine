using Lumine.Core;
using Lumine.Core.GenerationMetadata;
using Lumine.Image.GenerationMetadata;
using Lumine.Library;

namespace Lumine.App;

internal enum GenerationMetadataLoadStatus
{
    Cached, Stored, Refreshed, RefreshConflict, Busy, AssetUnavailable, SourceChanged, IdentityUnavailable, IoFailure
}

internal sealed record GenerationMetadataLoadResult(
    GenerationMetadataLoadStatus Status, MetadataDocument? Document, long MetadataBytesRead);

// Explicit single-asset service. No scheduler, startup scan, unbounded queue or UI dependency.
// Keep one instance per application owner. Busy callers retry on demand, not in this service.
internal sealed class GenerationMetadataCoordinator(LibraryRepository repository)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal async Task<GenerationMetadataLoadResult> LoadAsync(
        long libraryId, string relativePath, CancellationToken token = default) =>
        LoadAsync(libraryId, relativePath, false, token);

    internal Task<GenerationMetadataLoadResult> RefreshAsync(
        long libraryId, string relativePath, CancellationToken token = default) =>
        LoadAsync(libraryId, relativePath, true, token);

    private async Task<GenerationMetadataLoadResult> LoadAsync(
        long libraryId, string relativePath, bool refresh, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        token.ThrowIfCancellationRequested();
        if (!await _gate.WaitAsync(0, token).ConfigureAwait(false))
            return Failure(GenerationMetadataLoadStatus.Busy);
        try
        {
            // Microsoft.Data.Sqlite async operations may execute synchronously. Keep work off UI.
            return await Task.Run(() => LoadCoreAsync(libraryId, relativePath, refresh, token), token)
                .ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<GenerationMetadataLoadResult> LoadCoreAsync(
        long libraryId, string relativePath, bool refresh, CancellationToken token)
    {
        var library = await repository.GetLibraryAsync(libraryId, token).ConfigureAwait(false);
        if (library is null) return Failure(GenerationMetadataLoadStatus.AssetUnavailable);
        var asset = await repository.GetAssetAsync(libraryId, relativePath, token).ConfigureAwait(false);
        if (asset is null) return Failure(GenerationMetadataLoadStatus.AssetUnavailable);
        if (!FileSourceIdentityProbe.IsValid(asset.SourceIdentity) ||
            FileSourceIdentityProbe.GetKind(asset.SourceIdentity!) == FileSourceIdentityKind.Sha256)
            return Failure(GenerationMetadataLoadStatus.IdentityUnavailable);

        // Initial guarded path supports local Windows volumes only. Network/reparse semantics
        // are not assumed equivalent to local sharing guarantees.
        if (!OperatingSystem.IsWindows()) return Failure(GenerationMetadataLoadStatus.IdentityUnavailable);
        string root = Path.GetFullPath(library.RootPath);
        string relative = asset.RelativePath;
        if (Path.IsPathRooted(relative) || relative.Contains(':'))
            return Failure(GenerationMetadataLoadStatus.AssetUnavailable);
        string path = Path.GetFullPath(Path.Combine(root, relative));
        string inside = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(inside) || inside == "." || inside == ".." ||
            inside.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return Failure(GenerationMetadataLoadStatus.AssetUnavailable);

        SourceStamp stamp = new(libraryId, asset.Id, asset.SourceRevision, asset.FileSize,
            asset.ModifiedAtUtc.UtcDateTime.Ticks, FileSourceIdentityProbe.Normalize(asset.SourceIdentity!));

        // Catch source access failures separately; DB exceptions must not masquerade as
        // missing generation metadata or be cached as source failures.
        FileStream guard;
        try
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
                new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
                return Failure(GenerationMetadataLoadStatus.IdentityUnavailable);
            // Reject reparse points along the path for now, including a redirected library root.
            for (string? part = path; part is not null; part = Path.GetDirectoryName(part))
            {
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    return Failure(GenerationMetadataLoadStatus.IdentityUnavailable);
            }
            guard = GenerationMetadataReader.OpenReadGuard(path);
        }
        catch (FileNotFoundException) { return Failure(GenerationMetadataLoadStatus.SourceChanged); }
        catch (DirectoryNotFoundException) { return Failure(GenerationMetadataLoadStatus.SourceChanged); }
        catch (IOException) { return Failure(GenerationMetadataLoadStatus.IoFailure); }
        catch (UnauthorizedAccessException) { return Failure(GenerationMetadataLoadStatus.IoFailure); }

        using (guard)
        {
            if (GenerationMetadataReader.ValidateGuard(guard, stamp, token) is { } before)
                return FromReadFailure(before);
            var observed = await repository.GetGenerationMetadataEntryAsync(stamp, token).ConfigureAwait(false);
            if (!refresh && observed is not null)
            {
                if (GenerationMetadataReader.ValidateGuard(guard, stamp, token) is { } changed)
                    return FromReadFailure(changed);
                return new(GenerationMetadataLoadStatus.Cached, observed.Document, 0);
            }

            var parsed = GenerationMetadataReader.ReadGuarded(guard, stamp, token);
            // Negative cache only stable, deterministic parse outcomes. No error details from
            // arbitrary source bytes or paths are written for invalid/unsupported containers.
            MetadataDocument document;
            if (parsed.Outcome == MetadataReadOutcome.Ready && parsed.Document is { } ready)
                document = ready;
            else if (parsed.Outcome is MetadataReadOutcome.Invalid or MetadataReadOutcome.UnsupportedContainer)
                document = new(GenerationMetadataVersions.ContractVersion, GenerationMetadataVersions.ParserVersion,
                    stamp, "unknown", MetadataFamily.Unknown,
                    parsed.Outcome == MetadataReadOutcome.Invalid ? MetadataStatus.Invalid : MetadataStatus.Unsupported,
                    [], [], [], [], [parsed.Outcome == MetadataReadOutcome.Invalid ? "Invalid container metadata." : "Unsupported container."],
                    null, null);
            else return FromReadFailure(parsed.Outcome);

            if (GenerationMetadataReader.ValidateGuard(guard, stamp, token) is { } after)
                return FromReadFailure(after);
            // The read-only handle remains open until the guarded SQLite transaction completes.
            bool stored = refresh && observed is not null
                ? await repository.RefreshGenerationMetadataAsync(document, observed.CacheRevision, token).ConfigureAwait(false)
                : await repository.StoreGenerationMetadataAsync(document, token).ConfigureAwait(false);
            if (stored) return new(refresh && observed is not null ? GenerationMetadataLoadStatus.Refreshed :
                GenerationMetadataLoadStatus.Stored, document, parsed.MetadataBytesRead);
            // Another caller may have committed the identical stamp/version. Never return the
            // losing candidate if the catalog changed or the cache has a different identity.
            var cached = await repository.GetGenerationMetadataAsync(stamp, token).ConfigureAwait(false);
            if (GenerationMetadataReader.ValidateGuard(guard, stamp, token) is { } late)
                return FromReadFailure(late);
            return cached is null ? Failure(GenerationMetadataLoadStatus.SourceChanged) :
                new(refresh ? GenerationMetadataLoadStatus.RefreshConflict : GenerationMetadataLoadStatus.Cached,
                    cached, parsed.MetadataBytesRead);
        }
    }

    private static GenerationMetadataLoadResult FromReadFailure(MetadataReadOutcome outcome) =>
        Failure(outcome switch
        {
            MetadataReadOutcome.SourceChanged => GenerationMetadataLoadStatus.SourceChanged,
            MetadataReadOutcome.IdentityUnavailable => GenerationMetadataLoadStatus.IdentityUnavailable,
            _ => GenerationMetadataLoadStatus.IoFailure
        });

    private static GenerationMetadataLoadResult Failure(GenerationMetadataLoadStatus status) => new(status, null, 0);
}
