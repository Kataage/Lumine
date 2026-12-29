using Lumine.Core;
using Lumine.Core.Similarity;
using Lumine.Image;
using Lumine.Image.Similarity;
using Lumine.Library;

namespace Lumine.App;

internal enum SimilarityAnalysisStatus
{
    Stored, Unsupported, BudgetExceeded, Busy, SourceUnavailable, PublishConflict
}

internal sealed record SimilarityAnalysisResult(SimilarityAnalysisStatus Status, string Reason);
internal enum SimilarityBatchStatus { Completed, Cancelled, Busy, CatalogChanged, Faulted }
internal sealed record SimilarityBatchCursor(string CatalogIdentity,long LibraryId,string RootPath,long AfterAssetId,bool BackgroundFingerprint=false);
internal sealed record SimilarityBatchProgress(int Planned,int Attempted,int Stored,int Unsupported,int BudgetExceeded,
    int Unavailable,int Conflict,int Failed);
internal sealed record SimilarityBatchResult(SimilarityBatchStatus Status,SimilarityBatchProgress Progress,
    SimilarityBatchCursor? Cursor,bool HasMore);

internal enum SimilarityExactPairStatus
{
    Identical, Different, BudgetExceeded, Busy, SourceUnavailable, CatalogChanged
}

internal sealed record SimilarityExactPairResult(SimilarityExactPairStatus Status,
    SimilarityByteEvidence? Evidence=null);

internal enum SimilarityVisualPairStatus { Compared, Unsupported, BudgetExceeded, Busy, SourceUnavailable, CatalogChanged }
internal sealed record SimilarityReviewedPair(SimilaritySourceStamp Left,SimilaritySourceStamp Right);
internal sealed record SimilarityVisualPairResult(SimilarityVisualPairStatus Status,SimilarityVisualEvidence? Evidence=null,
    IReadOnlyList<SimilarityGeometryEvidence>? Geometry=null,SimilarityReviewedPair? Review=null,
    SimilarityPreviewPair? Previews=null)
{
    public SimilarityRegistrationReview? Registration {get;init;}
}
internal enum SimilarityRegistrationStatus { Compared, DifferentCanvas, RasterBudgetUnavailable }
internal sealed record SimilarityRegistrationReview(SimilarityRegistrationStatus Status,SimilarityRegistrationEvidence? Evidence=null);
internal sealed record SimilarityPreviewPair(SimilarityPreviewRaster Left,SimilarityPreviewRaster Right);
internal enum SimilarityRelationActionStatus { Created, AlreadyExists, ReviewRequired, SourceUnavailable, CatalogChanged, Busy }
internal sealed record SimilarityRelationActionResult(SimilarityRelationActionStatus Status,SimilarityRelationReceipt? Receipt=null);

internal sealed record SimilarityQueryObservation(SimilaritySourceStamp Source,SimilaritySnapshotEvidence Snapshot);
internal sealed record SimilarityNearQueryResult(SimilarityVisualPairStatus Status,
    SimilarityCandidateResult? Results=null,SimilarityQueryObservation? Observation=null,SimilarityQueryPolicy? Policy=null);
internal sealed record SimilarityGeometryQueryResult(SimilarityVisualPairStatus Status,
    SimilarityGeometrySearchResult? Results=null,long Total=0,long Ready=0,long Unsupported=0,long Invalid=0,long Unknown=0,
    SimilarityQueryObservation? Observation=null,SimilarityGeometryQueryPolicy? Policy=null);
internal sealed record SimilarityBackgroundObservation(SimilaritySourceStamp Source,SimilarityBackgroundSnapshotEvidence Snapshot);
internal sealed record SimilarityBackgroundQueryResult(SimilarityVisualPairStatus Status,
    SimilarityCandidateResult? Results=null,SimilarityBackgroundObservation? Observation=null,SimilarityQueryPolicy? Policy=null);
internal enum SimilarityObservationStatus { MatchesCatalogEvidence, RefreshRequired, SourceUnavailable, Busy }

// Explicit single-asset or pair operation only. No constructor I/O, automatic scan,
// background worker, global feature cache, user-data writes or UI command yet.
// One process-wide extraction lease across owners; busy calls never queue.
internal sealed class SimilarityAnalysisCoordinator(LibraryRepository repository)
{
    private static readonly SemaphoreSlim Owner=new(1,1);

    internal async Task<SimilarityAnalysisResult> AnalyzeAsync(long libraryId,long assetId,
        string? expectedCatalog=null,long? expectedRevision=null,bool includeBackgroundFingerprint=false,CancellationToken token=default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(assetId);
        token.ThrowIfCancellationRequested();
        if(!await Owner.WaitAsync(0,token).ConfigureAwait(false))
            return new(SimilarityAnalysisStatus.Busy,"analysis-busy");
        try
        {
            // SQLite async methods can block. No catalog or source I/O on UI.
            return await Task.Run(()=>AnalyzeCoreAsync(libraryId,assetId,token: token,expectedCatalog: expectedCatalog,expectedRevision: expectedRevision,expectedRoot: null,includeBackgroundFingerprint: includeBackgroundFingerprint),token).ConfigureAwait(false);
        }
        finally {Owner.Release();}
    }

    private async Task<SimilarityAnalysisResult> AnalyzeCoreAsync(long libraryId,long assetId,string? expectedCatalog,long? expectedRevision,string? expectedRoot,CancellationToken token,bool includeBackgroundFingerprint=false)
    {
        if(SimilarityImageExtractor.DescriptorVersion!=SimilarityDescriptorContract.Version)
            throw new InvalidOperationException("Similarity descriptor version mismatch.");
        var stamp=await repository.GetSimilaritySourceForAnalysisAsync(libraryId,assetId,token).ConfigureAwait(false);
        if(stamp is null)return new(SimilarityAnalysisStatus.SourceUnavailable,"source-or-fast-identity-unavailable");
        if((expectedCatalog is not null&&stamp.CatalogIdentity!=expectedCatalog)||
            (expectedRevision is not null&&stamp.Revision!=expectedRevision)||
            (expectedRoot is not null&&!string.Equals(stamp.RootPath,expectedRoot,StringComparison.Ordinal)))
            return new(SimilarityAnalysisStatus.PublishConflict,"displayed-source-changed");
        if(!TryResolve(stamp,out string path))
            return new(SimilarityAnalysisStatus.SourceUnavailable,"unsupported-source-path");

        // For a previously unprobed source, hold a separate read guard from
        // initial identity discovery until the awaited atomic publication.
        // Never use stat-only evidence or an unbounded full-file hash fallback.
        bool discovering=stamp.Identity is null;
        using var discoveryGuard=discovering?new FileStream(path,FileMode.Open,FileAccess.Read,
            FileShare.Read,64*1024,FileOptions.SequentialScan):null;
        if(discoveryGuard is not null)
        {
            token.ThrowIfCancellationRequested();
            var stat=new FileInfo(path);
            if(discoveryGuard.Length!=stamp.Size||stat.Length!=stamp.Size||
                stat.LastWriteTimeUtc.Ticks!=stamp.ModifiedUtcTicks)
                throw new IOException("Catalog source changed before identity discovery.");
            var identity=FileSourceIdentityProbe.ReadFast(discoveryGuard,token);
            if(identity is null)
                return new(SimilarityAnalysisStatus.SourceUnavailable,"fast-source-identity-unavailable");
            stamp=stamp with{Identity=identity.Value};
        }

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
                AssetTechnicalMetadata? technical=null;
                if(discovering)
                {
                    if(result.TechnicalInfo is not { } info||info.RawWidth is not int rawW||
                        info.RawHeight is not int rawH||info.Format is not string format||
                        !string.Equals(info.SourceIdentity,stamp.Identity,StringComparison.Ordinal))
                        throw new InvalidDataException("Discovered technical evidence missing or inconsistent.");
                    technical=new(info.Width,info.Height,rawW,rawH,info.HasAlpha,format,stamp.Identity!);
                    if(discoveryGuard is null||!string.Equals(FileSourceIdentityProbe.ReadFast(discoveryGuard,ct)?.Value,
                        stamp.Identity,StringComparison.Ordinal))
                        throw new IOException("Discovered source identity changed before publication.");
                }
                SimilarityBackgroundSignature? background=includeBackgroundFingerprint
                    ?new(result.BlackBackgroundFingerprint.HasValue?Lumine.Library.SimilarityBackgroundStatus.Transparent:
                        Lumine.Library.SimilarityBackgroundStatus.Opaque,result.BlackBackgroundFingerprint):null;
                bool stored=await repository.StoreSimilaritySignatureAsync(stamp,
                    SimilaritySignatureStatus.Ready,fingerprint,token: ct,discoveredTechnical: technical,background: background).ConfigureAwait(false);
                return stored?new(SimilarityAnalysisStatus.Stored,result.Reason):
                    new(SimilarityAnalysisStatus.PublishConflict,"catalog-source-changed");
            },token: token,includeBlackBackgroundFingerprint:includeBackgroundFingerprint).ConfigureAwait(false);
    }

    // One user-requested bounded batch, sequential and under the existing
    // process-wide lease. Every successful image commits independently.
    // No implicit loop over the entire library, no retry spin or permanent
    // negative cache. The continuation is historical and can be reset.
    internal async Task<SimilarityBatchResult> AnalyzePendingBatchAsync(SimilarityReviewSource source,
        SimilarityBatchCursor? cursor=null,int limit=LibraryRepository.MaxSimilarityAnalysisBatch,
        Action<SimilarityBatchProgress>? progress=null,bool includeBackgroundFingerprint=false,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if(limit is <1 or >LibraryRepository.MaxSimilarityAnalysisBatch)throw new ArgumentOutOfRangeException(nameof(limit));
        var empty=new SimilarityBatchProgress(0,0,0,0,0,0,0,0);
        if(token.IsCancellationRequested)return new(SimilarityBatchStatus.Cancelled,empty,cursor,true);
        if(cursor is not null&&(cursor.CatalogIdentity!=source.CatalogIdentity||cursor.LibraryId!=source.LibraryId||cursor.BackgroundFingerprint!=includeBackgroundFingerprint))
            return new(SimilarityBatchStatus.CatalogChanged,empty,null,false);
        try
        {
            if(!await Owner.WaitAsync(0,token).ConfigureAwait(false))
                return new(SimilarityBatchStatus.Busy,empty,cursor,true);
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested)
        {return new(SimilarityBatchStatus.Cancelled,empty,cursor,true);}
        try
        {
            // Do not pass a scheduler cancellation token: even pre-start
            // cancellation should produce a partial-progress receipt.
            return await Task.Run(async ()=>
            {
                var current=cursor;
                var counts=empty;
                bool more=true;
                try
                {
                    token.ThrowIfCancellationRequested();
                    var anchor=await repository.GetSimilaritySourceForAnalysisAsync(source.LibraryId,source.AssetId,token).ConfigureAwait(false);
                    if(anchor is null||anchor.CatalogIdentity!=source.CatalogIdentity||anchor.Revision!=source.Revision||
                        (cursor is not null&&!string.Equals(cursor.RootPath,anchor.RootPath,StringComparison.Ordinal)))
                        return new SimilarityBatchResult(SimilarityBatchStatus.CatalogChanged,counts,null,false);
                    current??=new(source.CatalogIdentity,source.LibraryId,anchor.RootPath,0,includeBackgroundFingerprint);
                    var page=await repository.GetSimilarityPendingPageAsync(current.CatalogIdentity,current.LibraryId,
                        current.RootPath,current.AfterAssetId,limit,token: token,includeBackgroundFingerprint: includeBackgroundFingerprint).ConfigureAwait(false);
                    if(page is null)return new(SimilarityBatchStatus.CatalogChanged,counts,null,false);
                    counts=counts with{Planned=page.Assets.Count};
                    more=page.Assets.Count!=0||page.HasMore;
                    foreach(var item in page.Assets)
                    {
                        token.ThrowIfCancellationRequested();
                        SimilarityAnalysisResult result;
                        try
                        {
                            result=await AnalyzeCoreAsync(source.LibraryId,item.AssetId,token: token,expectedCatalog: source.CatalogIdentity,
                                expectedRevision: item.Revision,expectedRoot: current.RootPath,includeBackgroundFingerprint: includeBackgroundFingerprint).ConfigureAwait(false);
                        }
                        catch(UnauthorizedAccessException)
                        {result=new(SimilarityAnalysisStatus.SourceUnavailable,"source-access-denied");}
                        catch(InvalidDataException)
                        {
                            // Malformed input is not a permanent cache entry.
                            counts=counts with{Attempted=counts.Attempted+1,Failed=counts.Failed+1};
                            current=current with{AfterAssetId=item.AssetId};
                            more=counts.Attempted<counts.Planned||page.HasMore;
                            progress?.Invoke(counts);
                            if(counts.Attempted<counts.Planned)await Task.Delay(25,token).ConfigureAwait(false);
                            continue;
                        }
                        catch(IOException)
                        {result=new(SimilarityAnalysisStatus.SourceUnavailable,"source-io-failed");}
                        // A commit may have completed just before cancellation.
                        // Account for it before checking token or notifying UI.
                        counts=counts with{Attempted=counts.Attempted+1};
                        counts=result.Status switch
                        {
                            SimilarityAnalysisStatus.Stored=>counts with{Stored=counts.Stored+1},
                            SimilarityAnalysisStatus.Unsupported=>counts with{Unsupported=counts.Unsupported+1},
                            SimilarityAnalysisStatus.BudgetExceeded=>counts with{BudgetExceeded=counts.BudgetExceeded+1},
                            SimilarityAnalysisStatus.SourceUnavailable=>counts with{Unavailable=counts.Unavailable+1},
                            SimilarityAnalysisStatus.PublishConflict=>counts with{Conflict=counts.Conflict+1},
                            _=>counts with{Failed=counts.Failed+1}
                        };
                        current=current with{AfterAssetId=item.AssetId};
                        more=counts.Attempted<counts.Planned||page.HasMore;
                        progress?.Invoke(counts);
                        if(counts.Attempted<counts.Planned)await Task.Delay(25,token).ConfigureAwait(false);
                    }
                    return new(SimilarityBatchStatus.Completed,counts,current,more);
                }
                catch(OperationCanceledException) when(token.IsCancellationRequested)
                {return new(SimilarityBatchStatus.Cancelled,counts,current,more);}
                catch(Exception ex)
                {
                    // Unexpected native/DB faults stop, retaining completed
                    // work and cursor. Do not silently skip an unknown error.
                    System.Diagnostics.Trace.TraceError(ex.ToString());
                    return new(SimilarityBatchStatus.Faulted,counts,current,more);
                }
            }).ConfigureAwait(false);
        }
        finally{Owner.Release();}
    }

    // A read-only catalog query, no decode or byte verification. No
    // implicit scan at construction or startup; caller requests each page.
    internal Task<SimilarityExactSizePage?> FindExactSizeCandidatesAsync(
        string catalogIdentity,long libraryId,long sourceId,long sourceRevision,
        int limit=64,long afterAssetId=0,CancellationToken token=default)
        => Task.Run(()=>repository.GetExactSizeCandidatesAsync(catalogIdentity,libraryId,
            sourceId,sourceRevision,limit,afterAssetId,token),token);

    // Explicit pair from a displayed catalog snapshot. No automatic file
    // action, exact-duplicate discovery across the library, or persisted hash.
    // Shared process-wide lease with analysis; no unbounded queued work.
    internal async Task<SimilarityExactPairResult> VerifyExactPairAsync(
        string catalogIdentity,long libraryId,long leftId,long leftRevision,
        long rightId,long rightRevision,CancellationToken token=default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogIdentity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leftId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rightId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leftRevision);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rightRevision);
        if(leftId==rightId)throw new ArgumentException("Select distinct catalog assets.",nameof(rightId));
        token.ThrowIfCancellationRequested();
        if(!await Owner.WaitAsync(0,token).ConfigureAwait(false))
            return new(SimilarityExactPairStatus.Busy);
        try
        {
            return await Task.Run(async ()=>
            {
                var a=await repository.GetSimilaritySourceForAnalysisAsync(libraryId,leftId,token).ConfigureAwait(false);
                var b=await repository.GetSimilaritySourceForAnalysisAsync(libraryId,rightId,token).ConfigureAwait(false);
                if(a is null||b is null)return new SimilarityExactPairResult(SimilarityExactPairStatus.SourceUnavailable);
                if(a.CatalogIdentity!=catalogIdentity||b.CatalogIdentity!=catalogIdentity||
                    a.Revision!=leftRevision||b.Revision!=rightRevision)
                    return new(SimilarityExactPairStatus.CatalogChanged);
                if(!TryResolve(a,out string left)||!TryResolve(b,out string right))
                    return new(SimilarityExactPairStatus.SourceUnavailable);
                long budget=SimilarityByteVerifier.MaxCombinedBytes;
                if(a.Size>budget||b.Size>budget-a.Size)
                    return new(SimilarityExactPairStatus.BudgetExceeded);
                try
                {
                    // Keep the original catalog stamps separate from freshly
                    // observed identities. No decode, metadata write, or cache.
                    using var leftGuard=a.Identity is null?OpenExactDiscoveryGuard(left):null;
                    using var rightGuard=b.Identity is null?OpenExactDiscoveryGuard(right):null;
                    var actualA=BindExactIdentity(a,left,leftGuard,token);
                    var actualB=BindExactIdentity(b,right,rightGuard,token);
                    if(actualA is null||actualB is null)
                        return new(SimilarityExactPairStatus.SourceUnavailable);
                    return await SimilarityByteVerifier.CompareAndObserveAsync(
                        new FullResolutionSource(left,actualA.Size,actualA.ModifiedUtcTicks,actualA.Identity),
                        new FullResolutionSource(right,actualB.Size,actualB.ModifiedUtcTicks,actualB.Identity),budget,
                        async (evidence,ct)=>
                        {
                            if(!TryResolve(a,out string currentLeft)||!TryResolve(b,out string currentRight)||
                                !string.Equals(left,currentLeft,StringComparison.Ordinal)||
                                !string.Equals(right,currentRight,StringComparison.Ordinal))
                                return new SimilarityExactPairResult(SimilarityExactPairStatus.SourceUnavailable);
                            if(leftGuard is not null&&!MatchesGuard(leftGuard,left,actualA,ct)||
                                rightGuard is not null&&!MatchesGuard(rightGuard,right,actualB,ct))
                                return new(SimilarityExactPairStatus.SourceUnavailable);
                            if(!await repository.AreExactPairCatalogStampsCurrentAsync(a,b,ct).ConfigureAwait(false))
                                return new(SimilarityExactPairStatus.CatalogChanged);
                            return new(evidence.Identical?SimilarityExactPairStatus.Identical:
                                SimilarityExactPairStatus.Different,evidence);
                        },token).ConfigureAwait(false);
                }
                catch(IOException){return new(SimilarityExactPairStatus.SourceUnavailable);}
                catch(UnauthorizedAccessException){return new(SimilarityExactPairStatus.SourceUnavailable);}
            },token).ConfigureAwait(false);
        }
        finally{Owner.Release();}
    }

    private static FileStream OpenExactDiscoveryGuard(string path)=>
        new(path,FileMode.Open,FileAccess.Read,FileShare.Read,64*1024,FileOptions.SequentialScan);

    private static SimilaritySourceStamp? BindExactIdentity(SimilaritySourceStamp stamp,string path,
        FileStream? guard,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(stamp.Identity is not null)return stamp;
        if(guard is null)return null;
        var stat=new FileInfo(path);
        if(!stat.Exists||stat.Length!=stamp.Size||guard.Length!=stamp.Size||
            stat.LastWriteTimeUtc.Ticks!=stamp.ModifiedUtcTicks)return null;
        var identity=FileSourceIdentityProbe.ReadFast(guard,token);
        if(identity is null||!identity.IsFastIdentity)return null;
        var bound=stamp with{Identity=identity.Value};
        return MatchesGuard(guard,path,bound,token)?bound:null;
    }

    // On-demand diagnostic comparison only. Nested extraction callbacks
    // hold both read guards through the final catalog observation. No new
    // technical metadata, signature writes or stored detailed grid.
    internal async Task<SimilarityVisualPairResult> CompareVisualPairAsync(
        string catalogIdentity,long libraryId,long leftId,long leftRevision,
        long rightId,long rightRevision,bool includeGeometry=false,bool includePreview=false,bool includeRegistration=false,CancellationToken token=default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogIdentity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leftId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rightId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leftRevision);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rightRevision);
        if(leftId==rightId)throw new ArgumentException("Select distinct catalog assets.",nameof(rightId));
        token.ThrowIfCancellationRequested();
        if(!await Owner.WaitAsync(0,token).ConfigureAwait(false))
            return new(SimilarityVisualPairStatus.Busy);
        try
        {
            return await Task.Run(async ()=>
            {
                var a=await repository.GetSimilaritySourceStampAsync(libraryId,leftId,token).ConfigureAwait(false);
                var b=await repository.GetSimilaritySourceStampAsync(libraryId,rightId,token).ConfigureAwait(false);
                if(a is null||b is null)return new SimilarityVisualPairResult(SimilarityVisualPairStatus.SourceUnavailable);
                if(a.CatalogIdentity!=catalogIdentity||b.CatalogIdentity!=catalogIdentity||
                    a.Revision!=leftRevision||b.Revision!=rightRevision)
                    return new(SimilarityVisualPairStatus.CatalogChanged);
                if(!TryResolve(a,out string left)||!TryResolve(b,out string right))
                    return new(SimilarityVisualPairStatus.SourceUnavailable);
                SimilarityVisualPairResult Unavailable(SimilarityExtractionResult result)=>
                    new(result.Status==SimilarityExtractionStatus.BudgetExceeded?
                        SimilarityVisualPairStatus.BudgetExceeded:SimilarityVisualPairStatus.Unsupported);
                try
                {
                    return await SimilarityImageExtractor.ExtractAndPublishAsync<SimilarityVisualPairResult>(
                        new FullResolutionSource(left,a.Size,a.ModifiedUtcTicks,a.Identity),
                        async (x,ct)=>
                        {
                            if(x.Status!=SimilarityExtractionStatus.Ready)return Unavailable(x);
                            return await SimilarityImageExtractor.ExtractAndPublishAsync<SimilarityVisualPairResult>(
                                new FullResolutionSource(right,b.Size,b.ModifiedUtcTicks,b.Identity),
                                async (y,innerToken)=>
                                {
                                    if(y.Status!=SimilarityExtractionStatus.Ready)return Unavailable(y);
                                    var evidence=SimilarityVisualComparer.Compare(x,y,innerToken);
                                    var geometry=includeGeometry?SimilarityGeometryComparer.Compare(x,y,innerToken):null;
                                    SimilarityRegistrationReview? registration=null;
                                    if(includeRegistration)
                                        registration=x.Width!=y.Width||x.Height!=y.Height
                                            ?new(SimilarityRegistrationStatus.DifferentCanvas)
                                            :x.RegistrationRaster is not { } leftRaster||y.RegistrationRaster is not { } rightRaster
                                                ?new(SimilarityRegistrationStatus.RasterBudgetUnavailable)
                                                :new(SimilarityRegistrationStatus.Compared,SimilarityRegistrationComparer.Compare(leftRaster,rightRaster,innerToken));
                                    if(!TryResolve(a,out string currentLeft)||!TryResolve(b,out string currentRight)||
                                        !string.Equals(left,currentLeft,StringComparison.Ordinal)||
                                        !string.Equals(right,currentRight,StringComparison.Ordinal))
                                        return new(SimilarityVisualPairStatus.SourceUnavailable);
                                    if(!await repository.AreSimilarityPairSourcesCurrentAsync(a,b,innerToken).ConfigureAwait(false))
                                        return new(SimilarityVisualPairStatus.CatalogChanged);
                                    var previews=includePreview?new SimilarityPreviewPair(
                                        x.Preview??throw new InvalidDataException("Left preview missing."),
                                        y.Preview??throw new InvalidDataException("Right preview missing.")):null;
                                    return new(SimilarityVisualPairStatus.Compared,evidence,geometry,new SimilarityReviewedPair(a,b),previews){Registration=registration};
                                },token: ct,includeDetailedGrid:true,includePreview:includePreview,includeRegistrationRaster:includeRegistration).ConfigureAwait(false);
                        },token: token,includeDetailedGrid:true,includePreview:includePreview,includeRegistrationRaster:includeRegistration).ConfigureAwait(false);
                }
                catch(IOException){return new(SimilarityVisualPairStatus.SourceUnavailable);}
                catch(UnauthorizedAccessException){return new(SimilarityVisualPairStatus.SourceUnavailable);}
            },token).ConfigureAwait(false);
        }
        finally{Owner.Release();}
    }

    // Explicit query-side variant scan. No candidate file IO, no stored
    // transformed index, no reverse-crop or complete-recall claim.
    internal Task<SimilarityGeometryQueryResult> FindGeometryCandidatesAsync(
        string catalogIdentity,long libraryId,long assetId,long revision,
        SimilarityGeometryQueryPolicy policy,CancellationToken token=default)=>
        FindGeometryCandidatesAsync(catalogIdentity,libraryId,assetId,revision,policy,null,token);

    internal async Task<SimilarityGeometryQueryResult> FindGeometryCandidatesAsync(
        string catalogIdentity,long libraryId,long assetId,long revision,
        SimilarityGeometryQueryPolicy policy,SimilarityGeometryQueryResult? previous,CancellationToken token=default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogIdentity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(assetId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        token.ThrowIfCancellationRequested();
        if(previous is not null&&(previous.Policy!=policy||previous.Observation is null||previous.Results?.NextAfter is null))
            return new(SimilarityVisualPairStatus.CatalogChanged);
        if(!await Owner.WaitAsync(0,token).ConfigureAwait(false))
            return new(SimilarityVisualPairStatus.Busy);
        try
        {
            return await Task.Run(async ()=>
            {
                var stamp=await repository.GetSimilaritySourceStampAsync(libraryId,assetId,token).ConfigureAwait(false);
                if(stamp is null)return new SimilarityGeometryQueryResult(SimilarityVisualPairStatus.SourceUnavailable);
                if(stamp.CatalogIdentity!=catalogIdentity||stamp.Revision!=revision||
                    (previous is not null&&previous.Observation!.Source!=stamp))
                    return new(SimilarityVisualPairStatus.CatalogChanged);
                if(!TryResolve(stamp,out string path))return new(SimilarityVisualPairStatus.SourceUnavailable);
                try
                {
                    return await SimilarityImageExtractor.ExtractAndPublishAsync<SimilarityGeometryQueryResult>(
                        new FullResolutionSource(path,stamp.Size,stamp.ModifiedUtcTicks,stamp.Identity),
                        async (extracted,ct)=>
                        {
                            if(extracted.Status!=SimilarityExtractionStatus.Ready)
                                return new(extracted.Status==SimilarityExtractionStatus.BudgetExceeded?
                                    SimilarityVisualPairStatus.BudgetExceeded:SimilarityVisualPairStatus.Unsupported);
                            var variants=SimilarityGeometryComparer.BuildQueryVariants(extracted,ct);
                            var snapshot=await repository.LoadSimilaritySnapshotAsync(libraryId,ct).ConfigureAwait(false);
                            if(snapshot.CatalogIdentity!=catalogIdentity)
                                return new(SimilarityVisualPairStatus.CatalogChanged);
                            var evidence=snapshot.GetEvidence(ct);
                            if(previous is not null&&previous.Observation!.Snapshot!=evidence)
                                return new(SimilarityVisualPairStatus.CatalogChanged);
                            SimilarityGeometrySearchResult found;
                            try{found=snapshot.SearchGeometry(assetId,revision,variants,policy,previous?.Results?.NextAfter,ct);}
                            catch(InvalidOperationException){return new(SimilarityVisualPairStatus.CatalogChanged);}
                            if(previous?.Results is { } prior&&
                                (found.SkippedCount!=prior.SkippedCount+prior.Candidates.Count||found.MatchCount!=prior.MatchCount))
                                return new(SimilarityVisualPairStatus.CatalogChanged);
                            if(!TryResolve(stamp,out string current)||!string.Equals(path,current,StringComparison.Ordinal)||
                                await repository.GetSimilaritySourceStampAsync(libraryId,assetId,ct).ConfigureAwait(false)!=stamp)
                                return new(SimilarityVisualPairStatus.CatalogChanged);
                            return new(SimilarityVisualPairStatus.Compared,found,snapshot.TotalAssets,snapshot.Ready,
                                snapshot.Unsupported,snapshot.Invalid,snapshot.Unknown,
                                new SimilarityQueryObservation(stamp,evidence),policy);
                        },token: token,includeDetailedGrid:true).ConfigureAwait(false);
                }
                catch(IOException){return new(SimilarityVisualPairStatus.SourceUnavailable);}
                catch(UnauthorizedAccessException){return new(SimilarityVisualPairStatus.SourceUnavailable);}
            },token).ConfigureAwait(false);
        }
        finally{Owner.Release();}
    }

    // Ordinary near search: no decoding, candidate file reads or new writes.
    // Bind query stamp and ready revision; hold the source while reading
    // the catalog and producing the historical observation.
    internal Task<SimilarityNearQueryResult> FindNearCandidatesAsync(
        string catalogIdentity,long libraryId,long assetId,long revision,
        SimilarityQueryPolicy policy,CancellationToken token=default)=>
        FindNearCandidatesAsync(catalogIdentity,libraryId,assetId,revision,policy,null,token);

    internal async Task<SimilarityNearQueryResult> FindNearCandidatesAsync(
        string catalogIdentity,long libraryId,long assetId,long revision,
        SimilarityQueryPolicy policy,SimilarityNearQueryResult? previous,CancellationToken token=default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogIdentity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(assetId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        token.ThrowIfCancellationRequested();
        if(previous is not null&&(previous.Policy!=policy||previous.Observation is null||previous.Results?.NextAfter is null))
            return new(SimilarityVisualPairStatus.CatalogChanged);
        if(!await Owner.WaitAsync(0,token).ConfigureAwait(false))
            return new(SimilarityVisualPairStatus.Busy);
        try
        {
            return await Task.Run(async ()=>
            {
                var stamp=await repository.GetSimilaritySourceStampAsync(libraryId,assetId,token).ConfigureAwait(false);
                if(stamp is null)return new SimilarityNearQueryResult(SimilarityVisualPairStatus.SourceUnavailable);
                if(stamp.CatalogIdentity!=catalogIdentity||stamp.Revision!=revision||
                    (previous is not null&&previous.Observation!.Source!=stamp))
                    return new(SimilarityVisualPairStatus.CatalogChanged);
                if(!TryResolve(stamp,out string path))return new(SimilarityVisualPairStatus.SourceUnavailable);
                try
                {
                    using var guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                    if(!MatchesGuard(guard,path,stamp,token))return new(SimilarityVisualPairStatus.SourceUnavailable);
                    var snapshot=await repository.LoadSimilaritySnapshotAsync(libraryId,token).ConfigureAwait(false);
                    if(snapshot.CatalogIdentity!=catalogIdentity||!snapshot.ContainsReadyRevision(assetId,revision))
                        return new(SimilarityVisualPairStatus.CatalogChanged);
                    var evidence=snapshot.GetEvidence(token);
                    if(previous is not null&&previous.Observation!.Snapshot!=evidence)
                        return new(SimilarityVisualPairStatus.CatalogChanged);
                    SimilarityCandidateResult result;
                    try{result=snapshot.Search(assetId,policy,previous?.Results?.NextAfter,token);}
                    catch(InvalidOperationException){return new(SimilarityVisualPairStatus.CatalogChanged);}
                    if(previous?.Results is { } prior&&
                        (result.SkippedCount!=prior.SkippedCount+prior.Candidates.Count||result.MatchCount!=prior.MatchCount))
                        return new(SimilarityVisualPairStatus.CatalogChanged);
                    if(!MatchesGuard(guard,path,stamp,token)||
                        await repository.GetSimilaritySourceStampAsync(libraryId,assetId,token).ConfigureAwait(false)!=stamp)
                        return new(SimilarityVisualPairStatus.CatalogChanged);
                    return new(SimilarityVisualPairStatus.Compared,result,new(stamp,evidence),policy);
                }
                catch(IOException){return new(SimilarityVisualPairStatus.SourceUnavailable);}
                catch(UnauthorizedAccessException){return new(SimilarityVisualPairStatus.SourceUnavailable);}
            },token).ConfigureAwait(false);
        }
        finally{Owner.Release();}
    }

    internal Task<SimilarityBackgroundQueryResult> FindBackgroundCandidatesAsync(
        string catalogIdentity,long libraryId,long assetId,long revision,
        SimilarityQueryPolicy policy,CancellationToken token=default)=>
        FindBackgroundCandidatesAsync(catalogIdentity,libraryId,assetId,revision,policy,null,token);

    internal async Task<SimilarityBackgroundQueryResult> FindBackgroundCandidatesAsync(
        string catalogIdentity,long libraryId,long assetId,long revision,
        SimilarityQueryPolicy policy,SimilarityBackgroundQueryResult? previous,CancellationToken token=default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogIdentity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(assetId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        token.ThrowIfCancellationRequested();
        if(previous is not null&&(previous.Policy!=policy||previous.Observation is null||previous.Results?.NextAfter is null))
            return new(SimilarityVisualPairStatus.CatalogChanged);
        if(!await Owner.WaitAsync(0,token).ConfigureAwait(false))
            return new(SimilarityVisualPairStatus.Busy);
        try
        {
            return await Task.Run(async ()=>
            {
                var stamp=await repository.GetSimilaritySourceStampAsync(libraryId,assetId,token).ConfigureAwait(false);
                if(stamp is null)return new SimilarityBackgroundQueryResult(SimilarityVisualPairStatus.SourceUnavailable);
                if(stamp.CatalogIdentity!=catalogIdentity||stamp.Revision!=revision||
                    (previous is not null&&previous.Observation!.Source!=stamp))
                    return new(SimilarityVisualPairStatus.CatalogChanged);
                if(!TryResolve(stamp,out string path))return new(SimilarityVisualPairStatus.SourceUnavailable);
                try
                {
                    using var guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                    if(!MatchesGuard(guard,path,stamp,token))return new(SimilarityVisualPairStatus.SourceUnavailable);
                    var snapshot=await repository.LoadSimilarityBackgroundSnapshotAsync(libraryId,token).ConfigureAwait(false);
                    if(snapshot.CatalogIdentity!=catalogIdentity)return new(SimilarityVisualPairStatus.CatalogChanged);
                    if(!snapshot.ContainsReadyRevision(assetId,revision))return new(SimilarityVisualPairStatus.SourceUnavailable);
                    var evidence=snapshot.GetEvidence(token);
                    if(previous is not null&&previous.Observation!.Snapshot!=evidence)
                        return new(SimilarityVisualPairStatus.CatalogChanged);
                    SimilarityCandidateResult result;
                    try{result=snapshot.Search(assetId,revision,policy,previous?.Results?.NextAfter,token);}
                    catch(InvalidOperationException){return new(SimilarityVisualPairStatus.CatalogChanged);}
                    if(previous?.Results is { } prior&&
                        (result.SkippedCount!=prior.SkippedCount+prior.Candidates.Count||result.MatchCount!=prior.MatchCount))
                        return new(SimilarityVisualPairStatus.CatalogChanged);
                    if(!MatchesGuard(guard,path,stamp,token)||
                        await repository.GetSimilaritySourceStampAsync(libraryId,assetId,token).ConfigureAwait(false)!=stamp)
                        return new(SimilarityVisualPairStatus.CatalogChanged);
                    return new(SimilarityVisualPairStatus.Compared,result,new(stamp,evidence),policy);
                }
                catch(IOException){return new(SimilarityVisualPairStatus.SourceUnavailable);}
                catch(UnauthorizedAccessException){return new(SimilarityVisualPairStatus.SourceUnavailable);}
            },token).ConfigureAwait(false);
        }
        finally{Owner.Release();}
    }

    // Explicit refresh check, not a periodic watcher or action permission.
    // Reload once, compare search evidence, recheck query guard. Does not
    // certify candidate files which have changed outside catalog sync.
    internal async Task<SimilarityObservationStatus> CheckObservationAsync(
        SimilarityQueryObservation observation,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        token.ThrowIfCancellationRequested();
        if(!await Owner.WaitAsync(0,token).ConfigureAwait(false))
            return SimilarityObservationStatus.Busy;
        try
        {
            return await Task.Run(async ()=>
            {
                var stamp=observation.Source;
                if(observation.Snapshot.CatalogIdentity!=stamp.CatalogIdentity||
                    observation.Snapshot.LibraryId!=stamp.LibraryId||
                    await repository.GetSimilaritySourceStampAsync(stamp.LibraryId,stamp.AssetId,token).ConfigureAwait(false)!=stamp)
                    return SimilarityObservationStatus.RefreshRequired;
                if(!TryResolve(stamp,out string path))return SimilarityObservationStatus.SourceUnavailable;
                try
                {
                    using var guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                    if(!MatchesGuard(guard,path,stamp,token))return SimilarityObservationStatus.SourceUnavailable;
                    SimilarityCatalogSnapshot snapshot;
                    try{snapshot=await repository.LoadSimilaritySnapshotAsync(stamp.LibraryId,token).ConfigureAwait(false);}
                    catch(InvalidOperationException){return SimilarityObservationStatus.RefreshRequired;}
                    if(!snapshot.ContainsReadyRevision(stamp.AssetId,stamp.Revision)||
                        snapshot.GetEvidence(token)!=observation.Snapshot)
                        return SimilarityObservationStatus.RefreshRequired;
                    if(!MatchesGuard(guard,path,stamp,token)||
                        await repository.GetSimilaritySourceStampAsync(stamp.LibraryId,stamp.AssetId,token).ConfigureAwait(false)!=stamp)
                        return SimilarityObservationStatus.RefreshRequired;
                    return SimilarityObservationStatus.MatchesCatalogEvidence;
                }
                catch(IOException){return SimilarityObservationStatus.SourceUnavailable;}
                catch(UnauthorizedAccessException){return SimilarityObservationStatus.SourceUnavailable;}
            },token).ConfigureAwait(false);
        }
        finally{Owner.Release();}
    }

    internal async Task<SimilarityObservationStatus> CheckBackgroundObservationAsync(
        SimilarityBackgroundObservation observation,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        token.ThrowIfCancellationRequested();
        if(!await Owner.WaitAsync(0,token).ConfigureAwait(false))
            return SimilarityObservationStatus.Busy;
        try
        {
            return await Task.Run(async ()=>
            {
                var stamp=observation.Source;
                if(observation.Snapshot.CatalogIdentity!=stamp.CatalogIdentity||
                    observation.Snapshot.LibraryId!=stamp.LibraryId||
                    await repository.GetSimilaritySourceStampAsync(stamp.LibraryId,stamp.AssetId,token).ConfigureAwait(false)!=stamp)
                    return SimilarityObservationStatus.RefreshRequired;
                if(!TryResolve(stamp,out string path))return SimilarityObservationStatus.SourceUnavailable;
                try
                {
                    using var guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                    if(!MatchesGuard(guard,path,stamp,token))return SimilarityObservationStatus.SourceUnavailable;
                    Lumine.Library.SimilarityBackgroundSnapshot snapshot;
                    try{snapshot=await repository.LoadSimilarityBackgroundSnapshotAsync(stamp.LibraryId,token).ConfigureAwait(false);}
                    catch(InvalidOperationException){return SimilarityObservationStatus.RefreshRequired;}
                    if(!snapshot.ContainsReadyRevision(stamp.AssetId,stamp.Revision)||
                        snapshot.GetEvidence(token)!=observation.Snapshot)
                        return SimilarityObservationStatus.RefreshRequired;
                    if(!MatchesGuard(guard,path,stamp,token)||
                        await repository.GetSimilaritySourceStampAsync(stamp.LibraryId,stamp.AssetId,token).ConfigureAwait(false)!=stamp)
                        return SimilarityObservationStatus.RefreshRequired;
                    return SimilarityObservationStatus.MatchesCatalogEvidence;
                }
                catch(IOException){return SimilarityObservationStatus.SourceUnavailable;}
                catch(UnauthorizedAccessException){return SimilarityObservationStatus.SourceUnavailable;}
            },token).ConfigureAwait(false);
        }
        finally{Owner.Release();}
    }

    private static bool MatchesGuard(FileStream guard,string path,SimilaritySourceStamp stamp,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(!TryResolve(stamp,out string current)||!string.Equals(path,current,StringComparison.Ordinal))return false;
        var stat=new FileInfo(path);
        return stat.Exists&&stat.Length==stamp.Size&&guard.Length==stamp.Size&&
            stat.LastWriteTimeUtc.Ticks==stamp.ModifiedUtcTicks&&stamp.Identity is not null&&
            string.Equals(FileSourceIdentityProbe.ReadFast(guard,token)?.Value,stamp.Identity,StringComparison.Ordinal);
    }

    // Only an explicitly reviewed visual pair is eligible. The user must
    // choose direction and relation type; similarity scores never do so.
    // UI confirmation is still required by the future caller.
    internal async Task<SimilarityRelationActionResult> CreateReviewedRelationAsync(
        SimilarityVisualPairResult reviewed,bool reverse,string relationType,string? note,
        CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        token.ThrowIfCancellationRequested();
        if(reviewed.Status!=SimilarityVisualPairStatus.Compared||reviewed.Evidence is null||reviewed.Review is not { } pair)
            return new(SimilarityRelationActionStatus.ReviewRequired);
        if(!await Owner.WaitAsync(0,token).ConfigureAwait(false))return new(SimilarityRelationActionStatus.Busy);
        try
        {
            return await Task.Run(async ()=>
            {
                var a=pair.Left;var b=pair.Right;
                if(!TryResolve(a,out string left)||!TryResolve(b,out string right))
                    return new SimilarityRelationActionResult(SimilarityRelationActionStatus.SourceUnavailable);
                try
                {
                    using var leftGuard=OpenExactDiscoveryGuard(left);
                    using var rightGuard=OpenExactDiscoveryGuard(right);
                    if(!MatchesGuard(leftGuard,left,a,token)||!MatchesGuard(rightGuard,right,b,token))
                        return new(SimilarityRelationActionStatus.SourceUnavailable);
                    var result=await repository.CreateReviewedSimilarityRelationAsync(reverse?b:a,reverse?a:b,
                        relationType,note,token).ConfigureAwait(false);
                    return result.Status switch
                    {
                        SimilarityRelationWriteStatus.Created=>new(SimilarityRelationActionStatus.Created,result.Receipt),
                        SimilarityRelationWriteStatus.AlreadyExists=>new(SimilarityRelationActionStatus.AlreadyExists),
                        _=>new(SimilarityRelationActionStatus.CatalogChanged)
                    };
                }
                catch(IOException){return new(SimilarityRelationActionStatus.SourceUnavailable);}
                catch(UnauthorizedAccessException){return new(SimilarityRelationActionStatus.SourceUnavailable);}
            },token).ConfigureAwait(false);
        }
        finally{Owner.Release();}
    }

    internal Task<bool> UndoReviewedRelationAsync(SimilarityRelationReceipt receipt,CancellationToken token=default)
        =>Task.Run(()=>repository.UndoReviewedSimilarityRelationAsync(receipt,token),token);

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
