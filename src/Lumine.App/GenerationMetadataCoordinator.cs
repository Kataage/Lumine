using System.Diagnostics;
using Lumine.Core;
using Lumine.Core.GenerationMetadata;
using Lumine.Image.GenerationMetadata;
using Lumine.Library;

namespace Lumine.App;

internal enum GenerationMetadataLoadStatus
{
    Cached, Stored, Refreshed, RefreshConflict, Busy, AssetUnavailable, SourceChanged, IdentityUnavailable, IoFailure, NoWork, ForegroundPaused
}

// Completed-stage timings are opt-in diagnostics, not a hard preemption guarantee.
internal enum GenerationIngestionPhase { Discovery, Catalog, IdentityGuard, Parse, Persist }

internal sealed record GenerationMetadataLoadResult(
    GenerationMetadataLoadStatus Status, MetadataDocument? Document, long MetadataBytesRead);

// Explicit single-asset service including discovered work. No scheduler or unbounded queue.
// Keep one instance per application owner. Busy callers retry on demand, not in this service.
internal sealed class GenerationMetadataCoordinator(LibraryRepository repository,
    Action<GenerationMetadataPersistenceTiming>? observePersistence = null)
{
    // Single-flight admission only: callers never wait on this gate.
    private int _running;

    internal Task<GenerationMetadataLoadResult> LoadAsync(
        long libraryId, string relativePath, CancellationToken token = default) =>
        LoadAsync(libraryId, relativePath, false, token);

    internal Task<GenerationMetadataLoadResult> RefreshAsync(
        long libraryId, string relativePath, CancellationToken token = default) =>
        LoadAsync(libraryId, relativePath, true, token);

    internal Task<GenerationMetadataLoadResult> LoadDiscoveredAsync(
        GenerationMetadataDiscoveryItem item, Func<bool>? canContinue = null,
        Action<GenerationIngestionPhase, double>? observePhase = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(item.Source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(item.Source.AssetId);
        return LoadAsync(item.Source.LibraryId, item.RelativePath, false, token, item, canContinue, observePhase);
    }

    private async Task<GenerationMetadataLoadResult> LoadAsync(
        long libraryId, string relativePath, bool refresh, CancellationToken token,
        GenerationMetadataDiscoveryItem? discovered = null, Func<bool>? canContinue = null,
        Action<GenerationIngestionPhase, double>? observePhase = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        token.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            token.ThrowIfCancellationRequested();
            return Failure(GenerationMetadataLoadStatus.Busy);
        }
        try
        {
            // Microsoft.Data.Sqlite async operations may execute synchronously. Keep work off UI.
            return await Task.Run(() => LoadCoreAsync(libraryId, relativePath, refresh, token: token, discovered: discovered, canContinue: canContinue, observePhase: observePhase), token)
                .ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private async Task<GenerationMetadataLoadResult> LoadCoreAsync(
        long libraryId, string relativePath, bool refresh, GenerationMetadataDiscoveryItem? discovered,
        Func<bool>? canContinue, Action<GenerationIngestionPhase, double>? observePhase,
        CancellationToken token)
    {
        long phaseStart = observePhase is null ? 0 : Stopwatch.GetTimestamp();
        void Mark(GenerationIngestionPhase phase)
        {
            if (observePhase is null) return;
            observePhase(phase, Stopwatch.GetElapsedTime(phaseStart).TotalMilliseconds);
            phaseStart = Stopwatch.GetTimestamp();
        }
        bool Continue()
        {
            token.ThrowIfCancellationRequested();
            return canContinue?.Invoke() ?? true;
        }
        if (discovered is not null)
        {
            // Revalidate one ID, not an entire page or a stale queued path. Current
            // envelope rows (including negatives) need no BLOB or source read here.
            var page = await repository.DiscoverGenerationMetadataAsync(discovered.Source.AssetId - 1,
                discovered.Source.AssetId, 1, token).ConfigureAwait(false);
            if (page.Current == 1) return Failure(GenerationMetadataLoadStatus.NoWork);
            if (page.Items.Count != 1 || page.Items[0] != discovered)
                return Failure(GenerationMetadataLoadStatus.SourceChanged);
            // Do not reinterpret a current hash-only or invalid identity as an
            // independent stamp. Only absence of identity permits establishing one.
            if (discovered.Kind == GenerationMetadataDiscoveryKind.NeedsIdentity && discovered.Source.Identity is not null)
                return Failure(GenerationMetadataLoadStatus.IdentityUnavailable);
        }
        var library = await repository.GetLibraryAsync(libraryId, token).ConfigureAwait(false);
        if (library is null) return Failure(GenerationMetadataLoadStatus.AssetUnavailable);
        var asset = await repository.GetAssetAsync(libraryId, relativePath, token).ConfigureAwait(false);
        if (asset is null) return Failure(GenerationMetadataLoadStatus.AssetUnavailable);
        if (discovered is not null &&
            (asset.Id != discovered.Source.AssetId || asset.SourceRevision != discovered.Source.Revision ||
             asset.FileSize != discovered.Source.Size || asset.ModifiedAtUtc.UtcDateTime.Ticks != discovered.Source.ModifiedUtcTicks ||
             !string.Equals(asset.RelativePath, discovered.RelativePath, StringComparison.Ordinal) ||
             (asset.SourceIdentity is not null &&
              !string.Equals(asset.SourceIdentity, discovered.Source.Identity, StringComparison.Ordinal))))
            return Failure(GenerationMetadataLoadStatus.SourceChanged);
        bool independent = discovered is null && asset.SourceIdentity is null;
        if (independent)
        {
            // A single-row preflight establishes enabled/format eligibility even
            // when the existing independent envelope is already current.
            var eligibility = await repository.DiscoverGenerationMetadataAsync(asset.Id - 1, asset.Id, 1, token)
                .ConfigureAwait(false);
            if (eligibility.Current != 1 && (eligibility.Items.Count != 1 ||
                eligibility.Items[0].Source.LibraryId != libraryId ||
                eligibility.Items[0].Source.Revision != asset.SourceRevision ||
                eligibility.Items[0].Source.Size != asset.FileSize ||
                eligibility.Items[0].Source.ModifiedUtcTicks != asset.ModifiedAtUtc.UtcDateTime.Ticks ||
                !string.Equals(eligibility.Items[0].RelativePath, asset.RelativePath, StringComparison.Ordinal)))
                return Failure(GenerationMetadataLoadStatus.AssetUnavailable);
        }
        else if (discovered is null &&
            (!FileSourceIdentityProbe.IsValid(asset.SourceIdentity) ||
             FileSourceIdentityProbe.GetKind(asset.SourceIdentity!) == FileSourceIdentityKind.Sha256))
            return Failure(GenerationMetadataLoadStatus.IdentityUnavailable);

        Mark(GenerationIngestionPhase.Catalog);
        if (!Continue()) return Failure(GenerationMetadataLoadStatus.ForegroundPaused);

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

        SourceStamp stamp = discovered?.Source ?? new(libraryId, asset.Id, asset.SourceRevision, asset.FileSize,
            asset.ModifiedAtUtc.UtcDateTime.Ticks, independent ? null : FileSourceIdentityProbe.Normalize(asset.SourceIdentity!));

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
            if ((discovered is not null || independent) && stamp.Identity is null)
            {
                FileSourceIdentity? identity;
                try { identity = FileSourceIdentityProbe.ReadFast(guard, token); }
                catch (IOException) { return Failure(GenerationMetadataLoadStatus.IoFailure); }
                catch (UnauthorizedAccessException) { return Failure(GenerationMetadataLoadStatus.IoFailure); }
                if (identity is null || identity.UsedFullHash || identity.BytesHashed != 0 ||
                    !FileSourceIdentityProbe.IsValid(identity.Value) || !identity.IsFastIdentity)
                    return Failure(GenerationMetadataLoadStatus.IdentityUnavailable);
                stamp = stamp with { Identity = FileSourceIdentityProbe.Normalize(identity.Value) };
            }
            if (GenerationMetadataReader.ValidateGuard(guard, stamp, token) is { } before)
                return FromReadFailure(before);
            var observed = discovered is not null ? null : independent
                ? await repository.GetDiscoveredGenerationMetadataEntryAsync(stamp, relative, token).ConfigureAwait(false)
                : await repository.GetGenerationMetadataEntryAsync(stamp, token).ConfigureAwait(false);
            if (!refresh && observed is not null)
            {
                if (GenerationMetadataReader.ValidateGuard(guard, stamp, token) is { } changed)
                    return FromReadFailure(changed);
                return new(GenerationMetadataLoadStatus.Cached, observed.Document, 0);
            }

            Mark(GenerationIngestionPhase.IdentityGuard);
            if (!Continue()) return Failure(GenerationMetadataLoadStatus.ForegroundPaused);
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
            Mark(GenerationIngestionPhase.Parse);
            // Release the read guard on yield; never retain a parsed document or stale stamp
            // across slices. Retry the same candidate from discovery after foreground quiets.
            if (!Continue()) return new(GenerationMetadataLoadStatus.ForegroundPaused, null, parsed.MetadataBytesRead);
            // The read-only handle remains open until the guarded SQLite transaction completes.
            bool stored = discovered is not null
                ? await repository.StoreDiscoveredGenerationMetadataAsync(document, discovered.RelativePath, cancellationToken: token, observeTiming: observePersistence).ConfigureAwait(false)
                : independent
                    ? refresh && observed is not null
                        ? await repository.RefreshDiscoveredGenerationMetadataAsync(document, relative, observed.CacheRevision, token).ConfigureAwait(false)
                        : await repository.StoreDiscoveredGenerationMetadataAsync(document, relative, cancellationToken: token).ConfigureAwait(false)
                    : refresh && observed is not null
                        ? await repository.RefreshGenerationMetadataAsync(document, observed.CacheRevision, token).ConfigureAwait(false)
                        : await repository.StoreGenerationMetadataAsync(document, token).ConfigureAwait(false);
            Mark(GenerationIngestionPhase.Persist);
            if (stored) return new(refresh && observed is not null ? GenerationMetadataLoadStatus.Refreshed :
                GenerationMetadataLoadStatus.Stored, document, parsed.MetadataBytesRead);
            // Automatic candidates may have become disabled, renamed or stale.
            // Do not return an old document on failed automatic commit.
            if (discovered is not null) return Failure(GenerationMetadataLoadStatus.SourceChanged);
            // Another caller may have committed the identical stamp/version. Never return the
            // losing candidate if the catalog changed or the cache has a different identity.
            var cached = independent
                ? (await repository.GetDiscoveredGenerationMetadataEntryAsync(stamp, relative, token).ConfigureAwait(false))?.Document
                : await repository.GetGenerationMetadataAsync(stamp, token).ConfigureAwait(false);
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
