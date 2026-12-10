using Lumine.Image;
using Lumine.Image.Similarity;
using Lumine.Library;

namespace Lumine.App;

internal enum SimilarityAnalysisStatus
{
    Stored, Unsupported, BudgetExceeded, Busy, SourceUnavailable, PublishConflict
}

internal sealed record SimilarityAnalysisResult(SimilarityAnalysisStatus Status, string Reason);

// Explicit single-asset operation only. No constructor I/O, automatic scan,
// background worker, global feature cache, user-data writes or UI command yet.
// One process-wide extraction lease across owners; busy calls never queue.
internal sealed class SimilarityAnalysisCoordinator(LibraryRepository repository)
{
    private static readonly SemaphoreSlim Owner=new(1,1);

    internal async Task<SimilarityAnalysisResult> AnalyzeAsync(long libraryId,long assetId,
        CancellationToken token=default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(assetId);
        token.ThrowIfCancellationRequested();
        if(!await Owner.WaitAsync(0,token).ConfigureAwait(false))
            return new(SimilarityAnalysisStatus.Busy,"analysis-busy");
        try
        {
            // SQLite async methods can block. No catalog or source I/O on UI.
            return await Task.Run(()=>AnalyzeCoreAsync(libraryId,assetId,token),token).ConfigureAwait(false);
        }
        finally {Owner.Release();}
    }

    private async Task<SimilarityAnalysisResult> AnalyzeCoreAsync(long libraryId,long assetId,CancellationToken token)
    {
        if(SimilarityImageExtractor.DescriptorVersion!=SimilarityDescriptorContract.Version)
            throw new InvalidOperationException("Similarity descriptor version mismatch.");
        var stamp=await repository.GetSimilaritySourceStampAsync(libraryId,assetId,token).ConfigureAwait(false);
        if(stamp is null)return new(SimilarityAnalysisStatus.SourceUnavailable,"current-technical-identity-required");
        if(!TryResolve(stamp,out string path))
            return new(SimilarityAnalysisStatus.SourceUnavailable,"unsupported-source-path");

        // Explicit path comes only from the current catalog stamp, never an
        // untrusted caller's arbitrary absolute filename. The Image module
        // keeps a stable read guard through the awaited transactional callback.
        return await SimilarityImageExtractor.ExtractAndPublishAsync(
            new FullResolutionSource(path,stamp.Size,stamp.ModifiedUtcTicks,stamp.Identity),
            async (result,ct)=>
            {
                ct.ThrowIfCancellationRequested();
                if(!TryResolve(stamp,out string current)||!string.Equals(path,current,StringComparison.Ordinal))
                    return new SimilarityAnalysisResult(SimilarityAnalysisStatus.SourceUnavailable,"source-path-changed");
                if(result.Status==SimilarityExtractionStatus.BudgetExceeded)
                    return new(SimilarityAnalysisStatus.BudgetExceeded,result.Reason);
                if(result.Status==SimilarityExtractionStatus.Unsupported)
                {
                    // Unsupported formats may be enabled in the same
                    // descriptor version; never cache the negative here.
                    return new(SimilarityAnalysisStatus.Unsupported,result.Reason);
                }
                if(result.Status!=SimilarityExtractionStatus.Ready||result.Fingerprint is not { } fingerprint)
                    throw new InvalidDataException("Unexpected extraction result.");
                bool stored=await repository.StoreSimilaritySignatureAsync(stamp,
                    SimilaritySignatureStatus.Ready,fingerprint,ct).ConfigureAwait(false);
                return stored?new(SimilarityAnalysisStatus.Stored,result.Reason):
                    new(SimilarityAnalysisStatus.PublishConflict,"catalog-source-changed");
            },token).ConfigureAwait(false);
    }

    // Same conservative local-fixed-drive/reparse policy as existing
    // generation/reuse operations. This is a path preflight, not a general
    // Windows filesystem adversary-proof handle-relative resolver.
    private static bool TryResolve(SimilaritySourceStamp stamp,out string path)
    {
        path=string.Empty;
        if(!OperatingSystem.IsWindows())return false;
        try
        {
            string root=Path.GetFullPath(stamp.RootPath);
            string relative=stamp.RelativePath;
            if(Path.IsPathRooted(relative)||relative.Contains(':')||
                relative.Replace('\\','/').Split('/').Any(s=>s.Length==0||s is "." or ".."))
                return false;
            path=Path.GetFullPath(Path.Combine(root,relative));
            string inside=Path.GetRelativePath(root,path);
            if(Path.IsPathRooted(inside)||inside is "." or ".."||
                inside.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)||
                path.StartsWith(@"\\",StringComparison.Ordinal)||
                new DriveInfo(Path.GetPathRoot(path)!).DriveType!=DriveType.Fixed)
                return false;
            for(string? part=path;part is not null;part=Path.GetDirectoryName(part))
                if((File.GetAttributes(part)&FileAttributes.ReparsePoint)!=0)return false;
            return true;
        }
        catch(ArgumentException){return false;}
        catch(IOException){return false;}
        catch(UnauthorizedAccessException){return false;}
        catch(NotSupportedException){return false;}
    }
}
