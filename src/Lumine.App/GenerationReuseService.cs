using System.Text;
using Lumine.Core;
using Lumine.Core.GenerationMetadata;
using Lumine.Image.GenerationMetadata;
using Lumine.Library;
using Lumine.Viewer;

namespace Lumine.App;

internal enum GenerationReuseActionStatus
{
    Ready, Busy, Missing, Ambiguous, Invalid, Unsupported, Stale,
    Unavailable, SourceIoFailure, DestinationInvalid, DestinationExists, DestinationIoFailure
}

internal sealed record GenerationReuseActionResult(
    GenerationReuseActionStatus Status, GenerationReusePayload? Payload = null);

internal sealed record GenerationReuseRequest(long LibraryId, long AssetId, long Revision,
    long Size, long ModifiedUtcTicks, string RelativePath, string? Identity)
{
    internal static GenerationReuseRequest From(long libraryId, ViewerAsset asset) =>
        new(libraryId, asset.Id, asset.SourceRevision, asset.FileSize, asset.ModifiedAtUtcTicks,
            asset.RelativePath, asset.SourceIdentity);

    internal bool Matches(SourceStamp stamp) =>
        LibraryId == stamp.LibraryId && AssetId == stamp.AssetId && Revision == stamp.Revision &&
        Size == stamp.Size && ModifiedUtcTicks == stamp.ModifiedUtcTicks &&
        (Identity is null || string.Equals(Identity, stamp.Identity, StringComparison.Ordinal));

    internal bool Matches(AssetInfo asset) =>
        LibraryId == asset.LibraryId && AssetId == asset.Id && Revision == asset.SourceRevision &&
        Size == asset.FileSize && ModifiedUtcTicks == asset.ModifiedAtUtc.UtcDateTime.Ticks &&
        string.Equals(RelativePath, asset.RelativePath, StringComparison.Ordinal) &&
        (Identity is null || string.Equals(Identity, asset.SourceIdentity, StringComparison.Ordinal));
}

// Explicit action only. The runtime owns serialization, cancellation and drain.
// The coordinator is shared with ingestion; no new ingestion worker or cache.
// Physical file guard is held across side effects, but the catalog and OS
// clipboard/filesystem cannot form one transaction. Recheck immediately before publication.
internal sealed class GenerationReuseService(LibraryRepository repository, GenerationMetadataCoordinator coordinator)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // Explicit publication barrier for deterministic cancellation/no-clobber tests.
    internal Func<CancellationToken, Task>? BeforePublicationForSmoke { get; set; }

    internal static bool SupportsEditingCopy(string relativePath) =>
        Path.GetExtension(relativePath).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp";

    internal Task<GenerationReuseActionResult> CopyEditingImageAsync(GenerationReuseRequest request,
        string destination, CancellationToken token = default) =>
        Task.Run(() => CopyEditingImageCoreAsync(request, destination, token), token);

    private async Task<GenerationReuseActionResult> CopyEditingImageCoreAsync(
        GenerationReuseRequest request, string destination, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        token.ThrowIfCancellationRequested();
        if (request.LibraryId <= 0 || request.AssetId <= 0 || request.Revision <= 0 ||
            request.Size < 0 || string.IsNullOrWhiteSpace(request.RelativePath))
            return Result(GenerationReuseActionStatus.Invalid);
        if (!SupportsEditingCopy(request.RelativePath))
            return Result(GenerationReuseActionStatus.Unsupported);

        var library = await repository.GetLibraryAsync(request.LibraryId, token).ConfigureAwait(false);
        var asset = await repository.GetAssetAsync(request.LibraryId, request.RelativePath, token).ConfigureAwait(false);
        if (library is null || asset is null || !request.Matches(asset))
            return Result(GenerationReuseActionStatus.Stale);

        // Reuse the same guarded identity establishment as metadata reuse.
        // Missing generation data is fine: no prompt/workflow is required.
        var loaded = await coordinator.LoadAsync(request.LibraryId, request.RelativePath, token).ConfigureAwait(false);
        if (loaded.Document is not { } document)
            return Result(loaded.Status switch
            {
                GenerationMetadataLoadStatus.Busy or GenerationMetadataLoadStatus.ForegroundPaused => GenerationReuseActionStatus.Busy,
                GenerationMetadataLoadStatus.SourceChanged => GenerationReuseActionStatus.Stale,
                GenerationMetadataLoadStatus.IoFailure => GenerationReuseActionStatus.SourceIoFailure,
                _ => GenerationReuseActionStatus.Unavailable
            });
        if (!request.Matches(document.Source))
            return Result(GenerationReuseActionStatus.Stale);

        FileStream guard;
        try
        {
            if (!TryResolveLocalSource(library.RootPath, request.RelativePath, out var source))
                return Result(GenerationReuseActionStatus.Unavailable);
            guard = GenerationMetadataReader.OpenReadGuard(source);
        }
        catch (FileNotFoundException) { return Result(GenerationReuseActionStatus.Stale); }
        catch (DirectoryNotFoundException) { return Result(GenerationReuseActionStatus.Stale); }
        catch (IOException) { return Result(GenerationReuseActionStatus.SourceIoFailure); }
        catch (UnauthorizedAccessException) { return Result(GenerationReuseActionStatus.SourceIoFailure); }

        using (guard)
        {
            async Task<bool> ValidateAsync(CancellationToken t)
            {
                t.ThrowIfCancellationRequested();
                if (GenerationMetadataReader.ValidateGuard(guard, document.Source, t) is not null)
                    return false;
                var currentLibrary = await repository.GetLibraryAsync(request.LibraryId, t).ConfigureAwait(false);
                if (currentLibrary is null || !string.Equals(library.RootPath, currentLibrary.RootPath, StringComparison.Ordinal))
                    return false;
                // Same current enabled-library/path/version check as text reuse.
                return await repository.GetDiscoveredGenerationMetadataEntryAsync(
                    document.Source, request.RelativePath, t).ConfigureAwait(false) is not null &&
                    GenerationMetadataReader.ValidateGuard(guard, document.Source, t) is null;
            }

            if (!await ValidateAsync(token).ConfigureAwait(false))
                return Result(GenerationReuseActionStatus.Stale);

            // Stream the original bytes with a bounded buffer, no decode,
            // re-encode or EXIF stripping; the destination is user-selected.
            // Copy only, never launch an executable or open the original.
            return await WriteNewFileAsync(destination, Path.GetExtension(request.RelativePath),
                async (stream, t) =>
                {
                    guard.Position = 0;
                    await guard.CopyToAsync(stream, 64 * 1024, t).ConfigureAwait(false);
                    if (stream.Length != document.Source.Size)
                        throw new IOException("Incomplete editing copy.");
                }, ValidateAsync, null, token).ConfigureAwait(false);
        }
    }

    internal Task<GenerationReuseActionResult> ReadAsync(GenerationReuseRequest request,
        GenerationReuseKind kind, CancellationToken token = default) =>
        RunAsync(request, kind, null, null, token);

    internal Task<GenerationReuseActionResult> ExportAsync(GenerationReuseRequest request,
        GenerationReusePayload expected, string destination, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return RunAsync(request, expected.Kind, expected,
            (payload, validate, t) => WriteNewAsync(destination, payload, validate, t), token);
    }

    internal Task<GenerationReuseActionResult> CopyAsync(GenerationReuseRequest request,
        GenerationReusePayload expected, Func<GenerationReusePayload, CancellationToken, Task<bool>> copy,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(copy);
        return RunAsync(request, expected.Kind, expected, async (payload, validate, t) =>
        {
            if (!await validate(t).ConfigureAwait(false)) return Result(GenerationReuseActionStatus.Stale);
            t.ThrowIfCancellationRequested();
            return await copy(payload, t).ConfigureAwait(false)
                ? Result(GenerationReuseActionStatus.Ready, payload)
                : Result(GenerationReuseActionStatus.Stale);
        }, token);
    }

    private Task<GenerationReuseActionResult> RunAsync(GenerationReuseRequest request,
        GenerationReuseKind kind, GenerationReusePayload? expected,
        Func<GenerationReusePayload, Func<CancellationToken, Task<bool>>, CancellationToken,
            Task<GenerationReuseActionResult>>? publish, CancellationToken token) =>
        Task.Run(() => RunCoreAsync(request, kind, expected, publish, token), token);

    private async Task<GenerationReuseActionResult> RunCoreAsync(GenerationReuseRequest request,
        GenerationReuseKind kind, GenerationReusePayload? expected,
        Func<GenerationReusePayload, Func<CancellationToken, Task<bool>>, CancellationToken,
            Task<GenerationReuseActionResult>>? publish, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        token.ThrowIfCancellationRequested();
        if (request.LibraryId <= 0 || request.AssetId <= 0 || request.Revision <= 0 ||
            request.Size < 0 || string.IsNullOrWhiteSpace(request.RelativePath))
            return Result(GenerationReuseActionStatus.Invalid);
        if (expected is not null && !request.Matches(expected.Source))
            return Result(GenerationReuseActionStatus.Stale);

        var library = await repository.GetLibraryAsync(request.LibraryId, token).ConfigureAwait(false);
        var asset = await repository.GetAssetAsync(request.LibraryId, request.RelativePath, token).ConfigureAwait(false);
        if (library is null || asset is null || !request.Matches(asset))
            return Result(GenerationReuseActionStatus.Stale);
        if (asset.Extension is not ("png" or "jpg" or "jpeg" or "webp"))
            return Result(GenerationReuseActionStatus.Unsupported);

        // Require an eligible current/discoverable asset before a user-triggered
        // parse. A disabled library is not a valid explicit reuse source either.
        var eligibility = await repository.DiscoverGenerationMetadataAsync(
            request.AssetId - 1, request.AssetId, 1, token).ConfigureAwait(false);
        if (eligibility.Current != 1 && (eligibility.Items.Count != 1 ||
            eligibility.Items[0].Source.LibraryId != request.LibraryId ||
            eligibility.Items[0].Source.Revision != request.Revision ||
            !string.Equals(eligibility.Items[0].RelativePath, request.RelativePath, StringComparison.Ordinal)))
            return Result(GenerationReuseActionStatus.Unavailable);

        // Existing coordinator performs bounded guarded read/cache, off UI.
        var loaded = await coordinator.LoadAsync(request.LibraryId, request.RelativePath, token).ConfigureAwait(false);
        if (loaded.Document is not { } document)
            return Result(loaded.Status switch
            {
                GenerationMetadataLoadStatus.Busy or GenerationMetadataLoadStatus.ForegroundPaused => GenerationReuseActionStatus.Busy,
                GenerationMetadataLoadStatus.SourceChanged => GenerationReuseActionStatus.Stale,
                GenerationMetadataLoadStatus.IoFailure => GenerationReuseActionStatus.SourceIoFailure,
                _ => GenerationReuseActionStatus.Unavailable
            });
        if (!request.Matches(document.Source))
            return Result(GenerationReuseActionStatus.Stale);
        var selected = GenerationReuseSelection.Select(document, document.Source, kind, token);
        if (selected.Payload is not { } payload)
            return Result(selected.Status switch
            {
                GenerationReuseStatus.Missing => GenerationReuseActionStatus.Missing,
                GenerationReuseStatus.Ambiguous => GenerationReuseActionStatus.Ambiguous,
                GenerationReuseStatus.Invalid => GenerationReuseActionStatus.Invalid,
                GenerationReuseStatus.Unsupported => GenerationReuseActionStatus.Unsupported,
                GenerationReuseStatus.Stale => GenerationReuseActionStatus.Stale,
                _ => GenerationReuseActionStatus.Invalid
            });
        if (expected is not null && expected != payload)
            return Result(GenerationReuseActionStatus.Stale);

        // Reacquire the physical guard after the coordinator releases its own.
        // Match the exact stamp, never a path/size/mtime alone.
        FileStream guard;
        try
        {
            if (!TryResolveLocalSource(library.RootPath, request.RelativePath, out var path))
                return Result(GenerationReuseActionStatus.Unavailable);
            guard = GenerationMetadataReader.OpenReadGuard(path);
        }
        catch (FileNotFoundException) { return Result(GenerationReuseActionStatus.Stale); }
        catch (DirectoryNotFoundException) { return Result(GenerationReuseActionStatus.Stale); }
        catch (IOException) { return Result(GenerationReuseActionStatus.SourceIoFailure); }
        catch (UnauthorizedAccessException) { return Result(GenerationReuseActionStatus.SourceIoFailure); }

        using (guard)
        {
            async Task<bool> ValidateAsync(CancellationToken t)
            {
                t.ThrowIfCancellationRequested();
                if (GenerationMetadataReader.ValidateGuard(guard, payload.Source, t) is not null)
                    return false;
                var currentLibrary = await repository.GetLibraryAsync(request.LibraryId, t).ConfigureAwait(false);
                if (currentLibrary is null || !string.Equals(library.RootPath, currentLibrary.RootPath, StringComparison.Ordinal))
                    return false;
                // This read includes enabled library, exact path, source identity,
                // version and the bounded current authoritative cache document.
                var entry = await repository.GetDiscoveredGenerationMetadataEntryAsync(
                    payload.Source, request.RelativePath, t).ConfigureAwait(false);
                return entry is not null &&
                    GenerationReuseSelection.Select(entry.Document, payload.Source, kind, t).Payload == payload &&
                    GenerationMetadataReader.ValidateGuard(guard, payload.Source, t) is null;
            }

            if (!await ValidateAsync(token).ConfigureAwait(false))
                return Result(GenerationReuseActionStatus.Stale);
            return publish is null
                ? Result(GenerationReuseActionStatus.Ready, payload)
                : await publish(payload, ValidateAsync, token).ConfigureAwait(false);
        }
    }

    private static bool TryResolveLocalSource(string root, string relative, out string path)
    {
        path = string.Empty;
        if (!OperatingSystem.IsWindows() || Path.IsPathRooted(relative) || relative.Contains(':'))
            return false;
        root = Path.GetFullPath(root);
        path = Path.GetFullPath(Path.Combine(root, relative));
        string inside = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(inside) && inside is not ("." or "..") &&
            !inside.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            IsFixedLocalPath(path) && HasNoReparsePoints(path);
    }

    // Folder-only system handoff; do not invoke a file association, arbitrary
    // executable or command string from embedded metadata.
    internal static DirectoryInfo? ResolveEditingCopyDirectory(string publishedCopy)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(publishedCopy) ||
                !Path.IsPathFullyQualified(publishedCopy) || !SupportsEditingCopy(publishedCopy))
                return null;
            string path = Path.GetFullPath(publishedCopy);
            string? directory = Path.GetDirectoryName(path);
            if (directory is null || !IsFixedLocalPath(path) || !File.Exists(path) ||
                !HasNoReparsePoints(path))
                return null;
            return new DirectoryInfo(directory);
        }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static bool IsFixedLocalPath(string path) =>
        OperatingSystem.IsWindows() && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
        Path.GetPathRoot(path) is { } root && new DriveInfo(root).DriveType == DriveType.Fixed;

    private static bool HasNoReparsePoints(string path)
    {
        for (string? part = path; part is not null; part = Path.GetDirectoryName(part))
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    private Task<GenerationReuseActionResult> WriteNewAsync(string destination,
        GenerationReusePayload payload, Func<CancellationToken, Task<bool>> validate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] bytes = Utf8.GetBytes(payload.Text);
        if (bytes.Length > GenerationReuseSelection.MaxUtf8Bytes)
            return Task.FromResult(Result(GenerationReuseActionStatus.Invalid));
        string extension = payload.Kind is GenerationReuseKind.ComfyWorkflow or GenerationReuseKind.ComfyApiPrompt ? ".json" : ".txt";
        return WriteNewFileAsync(destination, extension,
            (stream, t) => stream.WriteAsync(bytes.AsMemory(), t).AsTask(), validate, payload, token);
    }

    private async Task<GenerationReuseActionResult> WriteNewFileAsync(string destination,
        string extension, Func<FileStream, CancellationToken, Task> write,
        Func<CancellationToken, Task<bool>> validate, GenerationReusePayload? payload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string? temp = null;
        bool ownsTemp = false;
        try
        {
            if (string.IsNullOrWhiteSpace(destination) || !Path.IsPathFullyQualified(destination))
                return Result(GenerationReuseActionStatus.DestinationInvalid);
            destination = Path.GetFullPath(destination);
            string? directory = Path.GetDirectoryName(destination);
            string fileName = Path.GetFileName(destination);
            if (directory is null || string.IsNullOrWhiteSpace(fileName) ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                fileName.EndsWith('.') || fileName.EndsWith(' ') ||
                !string.Equals(Path.GetExtension(fileName), extension, StringComparison.OrdinalIgnoreCase) ||
                !IsFixedLocalPath(destination) || !Directory.Exists(directory) || !HasNoReparsePoints(directory))
                return Result(GenerationReuseActionStatus.DestinationInvalid);
            if (File.Exists(destination) || Directory.Exists(destination))
                return Result(GenerationReuseActionStatus.DestinationExists);
            // Sibling temp ensures same-volume publication. CreateNew and Move(false)
            // are the actual no-clobber guards; Exists is only an early diagnosis.
            temp = Path.Combine(directory, ".lumine-reuse-" + Guid.NewGuid().ToString("N") + ".tmp");
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                ownsTemp = true;
                await write(stream, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
            if (BeforePublicationForSmoke is { } beforePublication)
                await beforePublication(token).ConfigureAwait(false);
            if (!await validate(token).ConfigureAwait(false))
                return Result(GenerationReuseActionStatus.Stale);
            token.ThrowIfCancellationRequested();
            if (!HasNoReparsePoints(directory))
                return Result(GenerationReuseActionStatus.DestinationInvalid);
            File.Move(temp, destination, overwrite: false);
            ownsTemp = false;
            // Do not turn a successfully published file into a cancellation failure.
            return Result(GenerationReuseActionStatus.Ready, payload);
        }
        catch (ArgumentException) { return Result(GenerationReuseActionStatus.DestinationInvalid); }
        catch (NotSupportedException) { return Result(GenerationReuseActionStatus.DestinationInvalid); }
        catch (UnauthorizedAccessException) { return Result(GenerationReuseActionStatus.DestinationIoFailure); }
        catch (IOException)
        {
            return Result(File.Exists(destination) || Directory.Exists(destination)
                ? GenerationReuseActionStatus.DestinationExists : GenerationReuseActionStatus.DestinationIoFailure);
        }
        finally
        {
            // Only delete our own CreateNew file, never a destination or source.
            if (ownsTemp && temp is not null)
                File.Delete(temp);
        }
    }

    private static GenerationReuseActionResult Result(GenerationReuseActionStatus status,
        GenerationReusePayload? payload = null) => new(status, payload);
}
