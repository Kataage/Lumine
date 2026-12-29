using Lumine.Core;
using Lumine.Core.Similarity;
using Lumine.Library;

namespace Lumine.App;

// Explicit --product-smoke only. Actual App -> Image -> Library -> Core
// implementation in an isolated NativeAOT catalog; no user library touched.
internal static class SimilarityRuntimeSmoke
{
    private static void Require(bool ok,string detail)
    {
        if(!ok)throw new InvalidOperationException("#843 product similarity: "+detail);
    }

    internal static async Task RunAsync(AppEventLog log,CancellationToken token)
    {
        string root=Path.Combine(Path.GetTempPath(),"lumine-similarity-aot-"+Guid.NewGuid().ToString("N"));
        string images=Path.Combine(root,"images"),foreign=Path.Combine(root,"foreign");
        Directory.CreateDirectory(images);Directory.CreateDirectory(foreign);
        string dbPath=Path.Combine(root,"catalog","library.db");
        try
        {
            byte[] png=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAIAAAAlC+aJAAABOklEQVR4nO2asQ3CMBBFE8QI1NSpKKipGYGaCRiCEZiAmjmoKVJlCIagMDqJxHEc584fS/9VUSTMvfxLkC/U2+O1KpkVuoClUAANBdBQAA0F0Ky9Zx/7Z4bvPr0OyxcpPgEKoKEAGgqgKV7A/0NmSnNp3EFbveXk7rxJWy2fgNTtpb1/Zeaa5BAIl97DmcRrmN8Ds6oXJJBJDBNIK12IjMIqgYXVC5NRFP8YNRHQuvyOcAj6ArrVOwIObKFfLC6/YywEJoBGU8CufxzeLmICaCiAhgJoNAW6W6e42hDv3oAJoFEWsOuisb0lExhgEUJga2+SgK5DeDDBFhpBK4TJuVBt/X+h+Blbj8jponkLpY2d4z+VY7jrqomM4h+n0w6pzGtSwPsBIblWL3yMoqEAGgqgoQAaCqApXuAD0gJA+Z8BuqwAAAAASUVORK5CYII=");
            var db=new LibraryDatabase(dbPath);
            await db.InitializeAsync(token).ConfigureAwait(false);
            var repo=new LibraryRepository(db);
            var lib=await repo.RegisterLibraryAsync("Similarity AOT",images,token).ConfigureAwait(false);
            var other=await repo.RegisterLibraryAsync("Foreign AOT",foreign,token).ConfigureAwait(false);
            async Task<AssetInfo> Index(long library,string directory,string name,bool technical)
            {
                string path=Path.Combine(directory,name);
                await File.WriteAllBytesAsync(path,png,token).ConfigureAwait(false);
                var stat=new FileInfo(path);
                await repo.UpsertAssetsAsync(library,[new AssetUpsert(name,stat.Length,new DateTimeOffset(stat.LastWriteTimeUtc))],token).ConfigureAwait(false);
                var asset=await repo.GetAssetAsync(library,name,token).ConfigureAwait(false)
                    ??throw new InvalidOperationException("fixture not indexed");
                if(technical)
                {
                    using var guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                    var identity=FileSourceIdentityProbe.ReadFast(guard,token)??throw new InvalidOperationException("fixture fast identity missing");
                    Require(await repo.UpdateTechnicalMetadataAsync(library,asset.Id,asset.SourceRevision,asset.FileSize,
                        asset.ModifiedAtUtc.UtcDateTime.Ticks,new AssetTechnicalMetadata(64,64,64,64,false,"png",identity.Value),cancellationToken: token)
                        .ConfigureAwait(false),"fixture technical stamp");
                }
                return asset;
            }
            var a=await Index(lib.Id,images,"元.png",true);
            var b=await Index(lib.Id,images,"複製.png",true);
            var pending=await Index(lib.Id,images,"未解析.png",false);
            var outside=await Index(other.Id,foreign,"同一.png",true);
            var service=new SimilarityAnalysisCoordinator(repo);
            var initial=await repo.LoadSimilaritySnapshotAsync(lib.Id,token).ConfigureAwait(false);
            Require(initial.TotalAssets==3&&initial.Ready==0&&initial.Unknown==3,"no implicit extraction");
            Require(await repo.GetSimilaritySourceStampAsync(lib.Id,pending.Id,token).ConfigureAwait(false) is null,
                "no implicit technical metadata");
            // Exact encoded comparison does not require successful image
            // decoding or pre-existing technical data. It must not publish
            // the transiently observed identity into either catalog record.
            var beforeExact=await repo.GetSimilaritySourceForAnalysisAsync(lib.Id,pending.Id,token).ConfigureAwait(false)
                ??throw new InvalidOperationException("missing unprobed stamp");
            var exactUnprobed=await service.VerifyExactPairAsync(initial.CatalogIdentity,lib.Id,
                a.Id,a.SourceRevision,pending.Id,pending.SourceRevision,token).ConfigureAwait(false);
            Require(exactUnprobed.Status==SimilarityExactPairStatus.Identical&&exactUnprobed.Evidence is {Identical:true},
                "unprobed source direct byte equality");
            Require(await repo.GetSimilaritySourceForAnalysisAsync(lib.Id,pending.Id,token).ConfigureAwait(false)==beforeExact&&
                (await repo.LoadSimilaritySnapshotAsync(lib.Id,token).ConfigureAwait(false)).Ready==0,
                "exact comparison publishes neither technical identity nor signature");
            // Separate isolated library with two intentionally undecodable
            // sources; exercise both missing identities without affecting
            // the existing three-image visual fixture.
            string rawRoot=Path.Combine(root,"raw");Directory.CreateDirectory(rawRoot);
            var rawLib=await repo.RegisterLibraryAsync("Raw byte comparison",rawRoot,token).ConfigureAwait(false);
            async Task<AssetInfo> Raw(string name,byte[] data)
            {
                string path=Path.Combine(rawRoot,name);
                await File.WriteAllBytesAsync(path,data,token).ConfigureAwait(false);
                var f=new FileInfo(path);
                await repo.UpsertAssetsAsync(rawLib.Id,[new AssetUpsert(name,f.Length,new DateTimeOffset(f.LastWriteTimeUtc))],token)
                    .ConfigureAwait(false);
                return await repo.GetAssetAsync(rawLib.Id,name,token).ConfigureAwait(false)
                    ??throw new InvalidOperationException("raw fixture missing");
            }
            byte[] rawBytes=[1,2,3,4,5];
            var rawA=await Raw("a.png",rawBytes);var rawB=await Raw("b.png",rawBytes);
            var rawC=await Raw("c.png",[1,2,3,4,6]);
            var rawMatch=await service.VerifyExactPairAsync(initial.CatalogIdentity,rawLib.Id,
                rawA.Id,rawA.SourceRevision,rawB.Id,rawB.SourceRevision,token).ConfigureAwait(false);
            Require(rawMatch.Status==SimilarityExactPairStatus.Identical&&rawMatch.Evidence is {Identical:true,ComparedBytesPerSource:5},
                "two undecodable unprobed files equal as bytes");
            var rawMismatch=await service.VerifyExactPairAsync(initial.CatalogIdentity,rawLib.Id,
                rawA.Id,rawA.SourceRevision,rawC.Id,rawC.SourceRevision,token).ConfigureAwait(false);
            Require(rawMismatch.Status==SimilarityExactPairStatus.Different&&rawMismatch.Evidence is {Identical:false},
                "two unprobed equal-length files differ");
            await File.AppendAllTextAsync(Path.Combine(rawRoot,rawB.RelativePath),"changed",token).ConfigureAwait(false);
            Require((await service.VerifyExactPairAsync(initial.CatalogIdentity,rawLib.Id,
                rawA.Id,rawA.SourceRevision,rawB.Id,rawB.SourceRevision,token).ConfigureAwait(false)).Status==
                SimilarityExactPairStatus.SourceUnavailable,"unprobed unsynced stat change rejected");
            Require(await repo.GetSimilaritySourceStampAsync(rawLib.Id,rawA.Id,token).ConfigureAwait(false) is null&&
                await repo.GetSimilaritySourceStampAsync(rawLib.Id,rawB.Id,token).ConfigureAwait(false) is null&&
                await repo.GetSimilaritySourceStampAsync(rawLib.Id,rawC.Id,token).ConfigureAwait(false) is null&&
                (await repo.LoadSimilaritySnapshotAsync(rawLib.Id,token).ConfigureAwait(false)).Unknown==3,
                "raw comparison leaves catalog untouched");
            log.Write("product-smoke","[similarity-843-unprobed-exact] PASS no decode/no writes, same bytes, same-size mismatch, stale stat");
            using(var stopped=new CancellationTokenSource())
            {
                stopped.Cancel();
                try
                {
                    _=await service.AnalyzeAsync(lib.Id,pending.Id,token: stopped.Token).ConfigureAwait(false);
                    throw new InvalidOperationException("cancelled discovery accepted");
                }
                catch(OperationCanceledException) when(stopped.IsCancellationRequested){}
            }
            Require(await repo.GetSimilaritySourceStampAsync(lib.Id,pending.Id,token).ConfigureAwait(false) is null,
                "cancelled discovery leaves source unprobed");
            Require((await service.AnalyzeAsync(lib.Id,outside.Id,token: token).ConfigureAwait(false)).Status==
                SimilarityAnalysisStatus.SourceUnavailable,"foreign asset rejected");
            var batchSource=new SimilarityReviewSource(initial.CatalogIdentity,lib.Id,a.Id,a.SourceRevision);
            using(var batchStop=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var partial=await service.AnalyzePendingBatchAsync(batchSource,limit:2,
                    progress:p=>{if(p.Stored==1)batchStop.Cancel();},token:batchStop.Token).ConfigureAwait(false);
                Require(partial.Status==SimilarityBatchStatus.Cancelled&&partial.Progress is {Stored:1,Attempted:1}&&
                    partial.Cursor is not null&&partial.HasMore,"cancel after one durable commit");
                Require((await repo.LoadSimilaritySnapshotAsync(lib.Id,token).ConfigureAwait(false)).Ready==1,
                    "partial batch commit survives cancellation");
                var resumed=await SimilarityContinuousAnalysis.RunAsync(partial.Cursor,()=>0,0,
                    (cursor,ct)=>service.AnalyzePendingBatchAsync(batchSource,cursor,limit:1,token:ct),
                    token:token).ConfigureAwait(false);
                Require(resumed.Status==SimilarityBatchStatus.Completed&&resumed.Progress is {Stored:2,Attempted:2}&&
                    !resumed.HasMore,"continuous one-image slices resume the bounded batch");
            }
            var none=await service.AnalyzePendingBatchAsync(batchSource,token:token).ConfigureAwait(false);
            Require(none.Status==SimilarityBatchStatus.Completed&&none.Progress.Planned==0&&!none.HasMore,
                "restart skips stored signatures");
            Require((await repo.LoadSimilaritySnapshotAsync(other.Id,token).ConfigureAwait(false)).Ready==0,
                "batch scope isolation");
            Require((await service.AnalyzeAsync(other.Id,outside.Id,token: token).ConfigureAwait(false)).Status==
                SimilarityAnalysisStatus.Stored,"foreign explicit analysis");
            log.Write("product-smoke","[similarity-843-batch-aot] PASS partial commit, cancel/resume, skip ready and scope");

            // Separate real transparent/opaque source library. No automatic
            // background preparation; legacy ready rows remain eligible only
            // after an explicit background-mode batch.
            string backdropRoot=Path.Combine(root,"background-contrast");Directory.CreateDirectory(backdropRoot);
            var backdropLib=await repo.RegisterLibraryAsync("Background contrast",backdropRoot,token).ConfigureAwait(false);
            byte[] alphaPng=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAYAAACqaXHeAAABhklEQVR42u2bTXLDIAxGnU52rHyIrDgCJ+gtzMngps6mnUkolgDhTGf8WPrnM36x+CTZuS3KeHyvu7K/3BSL/dmoHyub08v+W6f+m97XcvEBAAAAAACXHveGY2JpPcooj8vGOSZhTma9e3B+ly7wcKucJzjFh926H0w4TdLfpB8oKPqsAQAAAACwQYP1jFqjVa92zpAeT0Bw3uLD+cfnpfM1/SwlTZp+MOYRLIIAAAA2aB3RaI150r0MVY2EAHmA8y31/OHjb63nw7t+HMgjWvsF1VAhBACADX7eej5cNSZJjxAAAHmA36S4meDzmxSzle8LpH7Bn76BtR9BCGCD5zYsf8+bqXc016EGLSEAAACQByyKj+fSezv6BRPq+XO/X+AJaLCKPOE6/7ZqZBEEAAAAcPk8oPW9QHWV1X3Y9/TtU28eEYzfL/Q0Rc+qGtNJVeiRJtUgAAAAAAAA4CUP2CTrUXw4VertXPH51NgvSJ0+r/cjlP81EgIAAAAAAHBpG1wu/m7wCQ6MWXeoQtZKAAAAAElFTkSuQmCC");
            byte[] blackPng=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAYAAACqaXHeAAADoElEQVR42mNkYGD4z4AHqHoKMpAif2npaxT+k5Of8eqfouKCV34T6x0MsWIXUzjbffJqvPqZ/5ej8P8lbkPhMzGMcDAaAKMBMBoAowEwogELIQUvL31lYGBgYBDX4ybKQL1oUZKqQUIAucqDgd49p8mP8fleqAFgza2Noej2z6dwNh8rOwMDAwODNbcqVgMX5B3Ba+GqZ3EM0wqPYohn9VsT1c4wnDwRrzynpzkDAwMDg0BFFPZ2CrfgaBYYDYDRABgNgNEAIKkaVGWXRrBNIKXokTO3MdTZmKgSZQmsxEcGsJqB7zE7XKxR1pVkD8BK/w8dy3DKjaYAfCkAWzsAGXStWYVT7s6DlwwHVlTgHy/AUQ+vYbkGaSe8O4Po+7+7hqFOv3k1UeafYRHAkDPh1mZY881lNAWMBsBoAIwGAPm9QUKgY/pWFH5FpjdR+vqnhUIKwaVnqOIRk/pSDLEzjd2jKWA0AAhlga5Xq/AquJY1Cadc9b6lDLwsbChi6O0KVv5YvOa7uiLGCq5ebcWQJ9ROmWaihVfehQfV/gKR2aMpYDQARgOAStVgq1M0xphe8oRZZJunrV2NIbZvOaaYU2Qr0Wai5/kJb1JHU8BoAIwGAAIwRgo6YqwPmCydjehvExi3f9/tjFdeiTmEwZIFd5OUkPkNGwTwyp96JIR/vADN/Oynr0ZTwGgAIFeDyMkdBnKfToWzv26HNHW5PcvIssCSpZvh+J9SrOLUAE3FkLnLul7i5i6nSouNpoDRABgNgNEAQBSC2PrbL5DG2H9dWQ+ld2I1oPDkT4L18N2vv7D08yHr9bI2fMOr/8ESHQyxklmI9QvroOMRO7nVsOr/ffXwaAoguTcoodQGZ398vZ5iS+K42TDEFmFJFcSCnjTE3OVGaEvvb84tDHXMU9RGy4DRABgNgNEAGA0AvOMBDAT2C7R3CzMwMDAwrFn5BUMuJJyHYH8+ROcOXvlYNSk4e6aDDsnjBU8DV+KVT3WsJL0axOqRcB4MsTUrvzDwHf2NOuDQIkZSDCB7Ov3AFUwFnrYUxfDB66hzl/aa3qNZYDQARgNgNABGA2A0AGDtAGtZQYx2QJKBDNH1sF3WIbzyrPwqDOySNnjHC/CB8/39eOWrmScTHI9ABnMuzhpNAaMBMBoAowEwGgCjAQDrDSJXeTAw78ITOJvvNWQ6uTJOnSwL2CVtGH4+P4JVnBpg878lDAwMDAy+TDFEqU/RT0PhAwBQwNPwcPJa9QAAAABJRU5ErkJggg==");
            async Task<AssetInfo> BackgroundAsset(string name,byte[] payload)
            {
                string file=Path.Combine(backdropRoot,name);
                await File.WriteAllBytesAsync(file,payload,token).ConfigureAwait(false);
                var stat=new FileInfo(file);
                await repo.UpsertAssetsAsync(backdropLib.Id,[new AssetUpsert(name,stat.Length,new DateTimeOffset(stat.LastWriteTimeUtc))],token).ConfigureAwait(false);
                return await repo.GetAssetAsync(backdropLib.Id,name,token).ConfigureAwait(false)??throw new InvalidOperationException("background fixture missing");
            }
            var alphaAsset=await BackgroundAsset("alpha.png",alphaPng);
            var blackAsset=await BackgroundAsset("black.png",blackPng);
            var alphaSource=new SimilarityReviewSource(initial.CatalogIdentity,backdropLib.Id,alphaAsset.Id,alphaAsset.SourceRevision);
            var legacyBatch=await service.AnalyzePendingBatchAsync(alphaSource,token:token).ConfigureAwait(false);
            Require(legacyBatch.Progress.Stored==2&&(await repo.LoadSimilarityBackgroundSnapshotAsync(backdropLib.Id,token).ConfigureAwait(false)).Analyzed==0,
                "default batch does not prepare background");
            var beforeBackground=(await repo.LoadSimilaritySnapshotAsync(backdropLib.Id,token).ConfigureAwait(false)).GetEvidence(token);
            Require((await service.AnalyzePendingBatchAsync(alphaSource,legacyBatch.Cursor,token:token,includeBackgroundFingerprint:true).ConfigureAwait(false)).Status==SimilarityBatchStatus.CatalogChanged,
                "background cursor mode mismatch rejected");
            SimilarityBatchResult firstBackground;
            using(var cancelBackground=CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                firstBackground=await service.AnalyzePendingBatchAsync(alphaSource,limit:2,
                    progress:progress=>{if(progress.Stored==1)cancelBackground.Cancel();},
                    token:cancelBackground.Token,includeBackgroundFingerprint:true).ConfigureAwait(false);
                Require(firstBackground.Status==SimilarityBatchStatus.Cancelled&&firstBackground.Progress.Stored==1&&
                    firstBackground.Cursor is {BackgroundFingerprint:true},"background partial commit on cancel");
            }
            var resumedBackground=await service.AnalyzePendingBatchAsync(alphaSource,firstBackground.Cursor,
                token:token,includeBackgroundFingerprint:true).ConfigureAwait(false);
            Require(resumedBackground.Status==SimilarityBatchStatus.Completed&&resumedBackground.Progress.Stored==1,"background resume");
            Require((await service.AnalyzePendingBatchAsync(alphaSource,token:token,includeBackgroundFingerprint:true).ConfigureAwait(false)).Progress.Planned==0,"skip already prepared background");
            Require((await repo.LoadSimilaritySnapshotAsync(backdropLib.Id,token).ConfigureAwait(false)).GetEvidence(token)==beforeBackground,"normal ranking evidence unchanged");
            var bgSession=new SimilarityReviewSession(service);bgSession.SetSource(alphaSource);
            Require(await bgSession.SearchBackgroundAsync(new(0,0,0,64),token).ConfigureAwait(false)==SimilarityRequestCompletion.Applied&&
                bgSession.State.Background?.Results?.Candidates.Single().AssetId==blackAsset.Id&&bgSession.State.Near is null,"separate background search");
            Require(bgSession.SelectTarget(new(blackAsset.Id,blackAsset.SourceRevision)),"background target membership");
            Require(await bgSession.CheckObservationAsync(token).ConfigureAwait(false)==SimilarityRequestCompletion.Applied&&
                bgSession.State.Background?.Observation is not null,"background observation");
            Require(await bgSession.VerifyExactAsync(token).ConfigureAwait(false)==SimilarityRequestCompletion.Applied&&
                bgSession.State.ExactPair?.Status==SimilarityExactPairStatus.Different,"not exact bytes");
            bgSession.SetSource(new(initial.CatalogIdentity,backdropLib.Id,blackAsset.Id,blackAsset.SourceRevision));
            Require(await bgSession.SearchBackgroundAsync(new(0,0,0,64),token).ConfigureAwait(false)==SimilarityRequestCompletion.Applied&&
                bgSession.State.Background?.Results?.Candidates.Single().AssetId==alphaAsset.Id,"reverse background search");
            var backgroundObservation=bgSession.State.Background!.Observation!;
            await repo.RemoveAssetAsync(backdropLib.Id,alphaAsset.RelativePath,token).ConfigureAwait(false);
            Require(await service.CheckBackgroundObservationAsync(backgroundObservation,token).ConfigureAwait(false)==SimilarityObservationStatus.RefreshRequired,"background observation invalidated by deletion");
            bgSession.Invalidate();Require(bgSession.State.Background is null&&!bgSession.SelectTarget(new(alphaAsset.Id,alphaAsset.SourceRevision)),"background stale selection rejected");
            bgSession.Close();
            log.Write("product-smoke","[similarity-843-background-color-aot] PASS explicit opt-in, cancel/resume, primary parity, bidirectional scoped candidates, exact separation and invalidation");

            await SimilarityContinuousAnalysisSmoke.RunAsync(token).ConfigureAwait(false);
            log.Write("product-smoke","[similarity-843-continuous] PASS real resume, cumulative counts, pause, stale catalog and no retry spin");
            await SimilarityBackgroundAnalysisSmoke.RunAsync(token).ConfigureAwait(false);
            log.Write("product-smoke","[similarity-843-background] PASS explicit start, foreground quiet, shared lease, pause/resume, version and joined retirement");

            LibraryDatabase.ClearPools();
            db=new LibraryDatabase(dbPath);await db.InitializeAsync(token).ConfigureAwait(false);
            repo=new LibraryRepository(db);
            var snapshot=await repo.LoadSimilaritySnapshotAsync(lib.Id,token).ConfigureAwait(false);
            var found=snapshot.Search(a.Id,new SimilarityQueryPolicy(0,0,0,64),token);
            Require(snapshot.TotalAssets==3&&snapshot.Ready==3&&snapshot.Unknown==0&&found.MatchCount==2&&
                found.Candidates.Select(c=>c.AssetId).SequenceEqual(new[]{b.Id,pending.Id}),"reopen and exact candidate parity; not proof of byte equality");
            var discovered=await repo.GetAssetAsync(lib.Id,pending.RelativePath,token).ConfigureAwait(false);
            Require(discovered?.SourceIdentity is not null&&discovered.Width==64&&discovered.Height==64&&
                discovered.RawWidth==64&&discovered.RawHeight==64&&discovered.Format=="png",
                "actual unprobed source received durable technical metadata");
            // Exact pair is separate from zero perceptual-hash distance.
            // Requires the displayed catalog identity and both revisions.
            service=new SimilarityAnalysisCoordinator(repo);
            await SimilarityReviewSessionSmoke.RunAsync(service,
                new(snapshot.CatalogIdentity,lib.Id,a.Id,a.SourceRevision),new(b.Id,b.SourceRevision),token).ConfigureAwait(false);
            log.Write("product-smoke","[similarity-843-review-session] PASS actual query/pair, candidate revision, cancellation, stale completion and close");
            var near=await service.FindNearCandidatesAsync(snapshot.CatalogIdentity,lib.Id,a.Id,a.SourceRevision,
                new(0,0,0,64),token).ConfigureAwait(false);
            Require(near.Status==SimilarityVisualPairStatus.Compared&&near.Results is {MatchCount:2}&&
                near.Observation is not null,"actual ordinary near query");
            var observation=near.Observation??throw new InvalidOperationException("missing observation");
            Require(await service.CheckObservationAsync(observation,token).ConfigureAwait(false)==
                SimilarityObservationStatus.MatchesCatalogEvidence,"unchanged observation");
            var geometryQuery=await service.FindGeometryCandidatesAsync(snapshot.CatalogIdentity,lib.Id,a.Id,a.SourceRevision,
                new(0,0,64),token).ConfigureAwait(false);
            Require(geometryQuery.Status==SimilarityVisualPairStatus.Compared&&geometryQuery.Results is {MatchCount:2}&&
                geometryQuery.Observation==observation,"geometry and near share catalog evidence");
            var pairResult=await service.VerifyExactPairAsync(snapshot.CatalogIdentity,lib.Id,
                a.Id,a.SourceRevision,b.Id,b.SourceRevision,token).ConfigureAwait(false);
            Require(pairResult.Status==SimilarityExactPairStatus.Identical&&pairResult.Evidence is {Identical:true} exact&&
                exact.Sha256==Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png)),
                "actual byte confirmation and independent SHA");
            Require((await service.VerifyExactPairAsync(new string('F',32),lib.Id,
                a.Id,a.SourceRevision,b.Id,b.SourceRevision,token).ConfigureAwait(false)).Status==
                SimilarityExactPairStatus.CatalogChanged,"foreign catalog evidence rejected");
            Require((await service.VerifyExactPairAsync(snapshot.CatalogIdentity,lib.Id,
                a.Id,a.SourceRevision,outside.Id,outside.SourceRevision,token).ConfigureAwait(false)).Status==
                SimilarityExactPairStatus.SourceUnavailable,"foreign asset evidence rejected");
            Require((await service.VerifyExactPairAsync(snapshot.CatalogIdentity,lib.Id,
                a.Id,a.SourceRevision,b.Id,b.SourceRevision+1,token).ConfigureAwait(false)).Status==
                SimilarityExactPairStatus.CatalogChanged,"wrong displayed revision rejected");
            var visual=await service.CompareVisualPairAsync(snapshot.CatalogIdentity,lib.Id,
                a.Id,a.SourceRevision,b.Id,b.SourceRevision,token: token).ConfigureAwait(false);
            Require(visual.Status==SimilarityVisualPairStatus.Compared&&visual.Evidence is {NormalizedRasterDigestMatches:true} detail&&
                detail.Local.MaxWhiteRgb==0&&detail.Local.MaxAlpha==0&&visual.Geometry is null,"actual guarded visual comparison");
            var geometry=await service.CompareVisualPairAsync(snapshot.CatalogIdentity,lib.Id,
                a.Id,a.SourceRevision,b.Id,b.SourceRevision,token: token,includeGeometry:true,includePreview:true).ConfigureAwait(false);
            Require(geometry.Status==SimilarityVisualPairStatus.Compared&&geometry.Geometry is {Count:26} hypotheses&&
                hypotheses[0].Local.MaxWhiteRgb==0&&hypotheses[0].Local.MaxAlpha==0,
                "explicit guarded geometry comparison");
            Require(visual.Previews is null&&geometry.Previews is { } previews&&
                previews.Left.Width==64&&previews.Right.Width==64&&previews.Left.ByteCount==64*64*4,
                "opt-in pair preview from guarded normalized raster");
            Require((await service.CompareVisualPairAsync(snapshot.CatalogIdentity,lib.Id,
                a.Id,a.SourceRevision,b.Id,b.SourceRevision+1,token: token).ConfigureAwait(false)).Status==
                SimilarityVisualPairStatus.CatalogChanged,"visual stale displayed revision rejected");
            Require((await service.CreateReviewedRelationAsync(new(SimilarityVisualPairStatus.SourceUnavailable),
                false,"variation",null,token).ConfigureAwait(false)).Status==SimilarityRelationActionStatus.ReviewRequired,
                "relation requires reviewed pair");
            var link=await service.CreateReviewedRelationAsync(visual,true,"edit","explicit reverse",token).ConfigureAwait(false);
            Require(link.Status==SimilarityRelationActionStatus.Created&&link.Receipt is { } receipt&&
                receipt.ParentAssetId==b.Id&&receipt.ChildAssetId==a.Id,"explicit reviewed direction");
            var relationReceipt=link.Receipt??throw new InvalidOperationException("relation receipt missing");
            Require((await service.CreateReviewedRelationAsync(visual,true,"edit","other note",token).ConfigureAwait(false)).Status==
                SimilarityRelationActionStatus.AlreadyExists,"no duplicate overwrite");
            var undoHistory=new SimilarityRelationUndoHistory();
            var replaced=undoHistory.Remember(relationReceipt,"old display");
            var remembered=undoHistory.Remember(relationReceipt,"review asset pair");
            Require(!undoHistory.Forget(replaced)&&undoHistory.Peek(snapshot.CatalogIdentity,other.Id) is null&&
                undoHistory.Peek("foreign-catalog",lib.Id) is null,"replaced receipt and foreign scope rejected");
            // A new coordinator can undo after a previous dialog's lifetime
            // token has been cancelled. The application history is not its owner.
            using(var priorDialogLifetime=new CancellationTokenSource())
            {
                priorDialogLifetime.Cancel();
                try
                {
                    await service.UndoReviewedRelationAsync(remembered.Receipt,priorDialogLifetime.Token).ConfigureAwait(false);
                    throw new InvalidOperationException("cancelled undo succeeded");
                }
                catch(OperationCanceledException) when(priorDialogLifetime.IsCancellationRequested){}
            }
            var reopened=undoHistory.Peek(snapshot.CatalogIdentity,lib.Id);
            Require(ReferenceEquals(reopened,remembered),"receipt survives dialog lifetime");
            var reopenedService=new SimilarityAnalysisCoordinator(repo);
            Require(await reopenedService.UndoReviewedRelationAsync(remembered.Receipt,token).ConfigureAwait(false)&&
                undoHistory.Forget(remembered)&&undoHistory.Peek(snapshot.CatalogIdentity,lib.Id) is null&&
                !await reopenedService.UndoReviewedRelationAsync(relationReceipt,token).ConfigureAwait(false),
                "undo only created relation after reopening");
            for(int i=0;i<=SimilarityRelationUndoHistory.MaxScopes;i++)
                undoHistory.Remember(relationReceipt with{LibraryId=i+1},"isolated fixture");
            Require(undoHistory.Peek(snapshot.CatalogIdentity,1) is null&&
                undoHistory.Peek(snapshot.CatalogIdentity,SimilarityRelationUndoHistory.MaxScopes+1) is not null,
                "bounded undo history evicts oldest scope");
            log.Write("product-smoke","[similarity-843-undo-history] PASS application lifetime, exact row, scope, replacement and bound");
            string changed=Path.Combine(images,b.RelativePath);
            Require((await File.ReadAllBytesAsync(changed,token).ConfigureAwait(false)).SequenceEqual(png),"copy unchanged");
            // Actual source mutation before catalog sync must not publish
            // under the old stamp. I/O failure remains distinct from invalid.
            await File.AppendAllTextAsync(changed,"changed",token).ConfigureAwait(false);
            Require((await service.CreateReviewedRelationAsync(visual,false,"variation",null,token).ConfigureAwait(false)).Status==
                SimilarityRelationActionStatus.SourceUnavailable,"unsynced source change blocks relation");
            Require((await service.VerifyExactPairAsync(snapshot.CatalogIdentity,lib.Id,
                a.Id,a.SourceRevision,b.Id,b.SourceRevision,token).ConfigureAwait(false)).Status==
                SimilarityExactPairStatus.SourceUnavailable,"unsynced source change is unknown, not different");
            Require((await service.CompareVisualPairAsync(snapshot.CatalogIdentity,lib.Id,
                a.Id,a.SourceRevision,b.Id,b.SourceRevision,token: token).ConfigureAwait(false)).Status==
                SimilarityVisualPairStatus.SourceUnavailable,"visual unsynced mutation rejected");
            try
            {
                _=await new SimilarityAnalysisCoordinator(repo).AnalyzeAsync(lib.Id,b.Id,token: token).ConfigureAwait(false);
                throw new InvalidOperationException("changed source accepted");
            }
            catch(IOException){}
            var stat=new FileInfo(changed);
            await repo.UpsertAssetsAsync(lib.Id,[new AssetUpsert(b.RelativePath,stat.Length,new DateTimeOffset(stat.LastWriteTimeUtc))],token).ConfigureAwait(false);
            var fresh=await repo.LoadSimilaritySnapshotAsync(lib.Id,token).ConfigureAwait(false);
            Require(await service.CheckObservationAsync(observation,token).ConfigureAwait(false)==
                SimilarityObservationStatus.RefreshRequired,"candidate update invalidates prior search");
            var remaining=fresh.Search(a.Id,new(0,0,0,64),token);
            Require(fresh.Ready==2&&fresh.Unknown==1&&remaining.MatchCount==1&&
                remaining.Candidates.Single().AssetId==pending.Id,
                "catalog update invalidates signature on next snapshot");
            Require((await File.ReadAllBytesAsync(Path.Combine(images,a.RelativePath),token).ConfigureAwait(false)).SequenceEqual(png),
                "original bytes unchanged");
            // A fresh revision with different bytes can be checked without
            // claiming visual similarity. This source is intentionally not
            // decoded; the byte test covers a raw encoded-file comparison.
            var changedAsset=await repo.GetAssetAsync(lib.Id,b.RelativePath,token).ConfigureAwait(false)
                ??throw new InvalidOperationException("updated fixture missing");
            using(var guard=new FileStream(changed,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                var identity=FileSourceIdentityProbe.ReadFast(guard,token)??throw new InvalidOperationException("missing fast identity");
                Require(await repo.UpdateTechnicalMetadataAsync(lib.Id,changedAsset.Id,changedAsset.SourceRevision,
                    changedAsset.FileSize,changedAsset.ModifiedAtUtc.UtcDateTime.Ticks,
                    new AssetTechnicalMetadata(64,64,64,64,false,"png",identity.Value),cancellationToken: token).ConfigureAwait(false),
                    "explicit byte comparison fixture stamp");
            }
            Require((await service.VerifyExactPairAsync(snapshot.CatalogIdentity,lib.Id,
                a.Id,a.SourceRevision,b.Id,b.SourceRevision,token).ConfigureAwait(false)).Status==
                SimilarityExactPairStatus.CatalogChanged,"old displayed revision rejected after sync");
            var different=await service.VerifyExactPairAsync(snapshot.CatalogIdentity,lib.Id,
                a.Id,a.SourceRevision,changedAsset.Id,changedAsset.SourceRevision,token).ConfigureAwait(false);
            Require(different.Status==SimilarityExactPairStatus.Different&&different.Evidence is {Identical:false,Sha256:null},
                "fresh different encoded source");
            log.Write("product-smoke","[similarity-843-exact-pair-aot] PASS actual byte equality, scope/catalog/revision guards, unsynced change unknown, fresh mismatch");
            await CheckRegistrationAsync(repo,root,log,token).ConfigureAwait(false);
            log.Write("product-smoke","[similarity-843-product-aot] PASS actual App/Image/Library/Core extraction including unprobed source, persisted reopen, scope, revision and source preservation");
        }
        finally
        {
            LibraryDatabase.ClearPools();
            if(Directory.Exists(root))Directory.Delete(root,true);
        }
    }
    // Static, opaque 24-bit BMP with deterministic nonperiodic coordinates.
    // Same-size shifted fixtures enter the exact-size candidate list without
    // any search-policy tuning; the originals remain unrelated byte streams.
    internal static byte[] RegistrationFixture(int shift=0,int height=128,bool mirror=false)
    {
        const int width=128, stride=width*3;
        using var memory=new MemoryStream();
        using(var w=new BinaryWriter(memory,System.Text.Encoding.UTF8,leaveOpen:true))
        {
            w.Write((ushort)0x4d42);w.Write(54+stride*height);w.Write(0);w.Write(54);
            w.Write(40);w.Write(width);w.Write(-height);w.Write((ushort)1);w.Write((ushort)24);
            w.Write(0);w.Write(stride*height);w.Write(0);w.Write(0);w.Write(0);w.Write(0);
            for(int y=0;y<height;y++)
                for(int x=0;x<width;x++)
                {
                    int sx=(mirror?width-1-x:x)-shift;
                    uint h=sx<0||sx>=width?0:unchecked((uint)(sx+1)*0x9E3779B9u^(uint)(y+1)*0x85EBCA6Bu);
                    h^=h>>16;h=unchecked(h*0x7FEB352Du);h^=h>>15;
                    w.Write((byte)h);w.Write((byte)(h>>8));w.Write((byte)(h>>16));
                }
        }
        return memory.ToArray();
    }
    private static async Task CheckRegistrationAsync(LibraryRepository repo,string root,AppEventLog log,CancellationToken token)
    {
        string directory=Path.Combine(root,"registration");Directory.CreateDirectory(directory);
        var lib=await repo.RegisterLibraryAsync("Registration AOT",directory,token).ConfigureAwait(false);
        var coordinator=new SimilarityAnalysisCoordinator(repo);
        async Task<AssetInfo> Asset(string name,byte[] bytes)
        {
            string path=Path.Combine(directory,name);await File.WriteAllBytesAsync(path,bytes,token).ConfigureAwait(false);
            var info=new FileInfo(path);
            await repo.UpsertAssetsAsync(lib.Id,[new AssetUpsert(name,info.Length,new DateTimeOffset(info.LastWriteTimeUtc))],token).ConfigureAwait(false);
            var a=await repo.GetAssetAsync(lib.Id,name,token).ConfigureAwait(false)??throw new InvalidOperationException("registration asset missing");
            Require((await coordinator.AnalyzeAsync(lib.Id,a.Id,token: token).ConfigureAwait(false)).Status==SimilarityAnalysisStatus.Stored,"registration fixture analyzed");
            return a;
        }
        byte[] left=RegistrationFixture(),right=RegistrationFixture(4);
        var a=await Asset("a.bmp",left);var b=await Asset("b.bmp",right);
        var different=await Asset("different.bmp",RegistrationFixture(0,96));
        byte[] flat=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAIAAAACACAYAAADDPmHLAAAAVklEQVR42u3BMQEAAADCoPVPbQwfoAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAOBvAI8AAYr5gj4AAAAASUVORK5CYII=");
        var f=await Asset("flat-a.png",flat);var g=await Asset("flat-b.png",flat);
        var duplicate=await Asset("copy.bmp",left);var mirrored=await Asset("mirror.bmp",RegistrationFixture(mirror:true));
        var snapshot=await repo.LoadSimilaritySnapshotAsync(lib.Id,token).ConfigureAwait(false);
        var distancePolicy=new SimilarityGeometryQueryPolicy(0,0,64);
        var distance=await coordinator.FindGeometryCandidatesAsync(snapshot.CatalogIdentity,lib.Id,a.Id,a.SourceRevision,distancePolicy,token).ConfigureAwait(false);
        var preference=await coordinator.FindGeometryCandidatesAsync(snapshot.CatalogIdentity,lib.Id,a.Id,a.SourceRevision,
            distancePolicy with{PreferTransformedHypotheses=true},token).ConfigureAwait(false);
        Require(distance.Status==SimilarityVisualPairStatus.Compared&&preference.Status==SimilarityVisualPairStatus.Compared&&
            distance.Results is not null&&preference.Results is not null,"actual geometry preference query");
        var normalCandidates=distance.Results??throw new InvalidOperationException("normal geometry missing");
        var preferredCandidates=preference.Results??throw new InvalidOperationException("preferred geometry missing");
        Require(normalCandidates.MatchCount==preferredCandidates.MatchCount&&!normalCandidates.HasMore&&!preferredCandidates.HasMore&&
            normalCandidates.Candidates.OrderBy(x=>x.AssetId).SequenceEqual(preferredCandidates.Candidates.OrderBy(x=>x.AssetId))&&
            distance.Observation==preference.Observation,"same scope/count/evidence");
        var defaultRows=normalCandidates.Candidates.ToArray();var preferredRows=preferredCandidates.Candidates.ToArray();
        int normalCopy=Array.FindIndex(defaultRows,x=>x.AssetId==duplicate.Id),normalMirror=Array.FindIndex(defaultRows,x=>x.AssetId==mirrored.Id);
        int preferredCopy=Array.FindIndex(preferredRows,x=>x.AssetId==duplicate.Id),preferredMirror=Array.FindIndex(preferredRows,x=>x.AssetId==mirrored.Id);
        Require(normalCopy>=0&&normalMirror>normalCopy&&preferredMirror>=0&&preferredCopy>preferredMirror&&
            defaultRows[normalCopy].HypothesisId==0&&defaultRows[normalMirror].HypothesisId==1,"mirror evidence first only when explicit");
        Require((await coordinator.VerifyExactPairAsync(snapshot.CatalogIdentity,lib.Id,a.Id,a.SourceRevision,mirrored.Id,mirrored.SourceRevision,token).ConfigureAwait(false)).Status==SimilarityExactPairStatus.Different,"transformation evidence is not byte identity");
        Require((await coordinator.FindGeometryCandidatesAsync(snapshot.CatalogIdentity,lib.Id,a.Id,a.SourceRevision+1,
            distancePolicy with{PreferTransformedHypotheses=true},token).ConfigureAwait(false)).Status==SimilarityVisualPairStatus.CatalogChanged,"stale preference rejected");
        log.Write("product-smoke","[similarity-843-geometry-preference-aot] PASS default and opt-in order, identical candidate evidence and count, byte separation, stale guard");
        async Task<SimilarityVisualPairResult> Compare(AssetInfo x,AssetInfo y,bool include,CancellationToken ct)
            =>await coordinator.CompareVisualPairAsync(snapshot.CatalogIdentity,lib.Id,x.Id,x.SourceRevision,y.Id,y.SourceRevision,token: ct,includePreview:true,includeRegistration:include).ConfigureAwait(false);
        var normal=await Compare(a,b,false,token).ConfigureAwait(false);
        Require(normal.Status==SimilarityVisualPairStatus.Compared&&normal.Registration is null,"ordinary comparison does not register");
        var result=await Compare(a,b,true,token).ConfigureAwait(false);
        Require(result is {Status:SimilarityVisualPairStatus.Compared,Review:not null,Previews:not null,Registration:{Status:SimilarityRegistrationStatus.Compared,Evidence:{ } evidence}}
            &&evidence.ShiftX==-4&&evidence.ShiftY==0&&Math.Abs(evidence.Registered.Overlap-.96875)<1e-9
            &&evidence.Registered.TopFourMeanWhiteRgb==0&&evidence.Unregistered.TopFourMeanWhiteRgb>0,
            "explicit guarded registration correct shift and overlap");
        Require(normal.Evidence is { } normalEvidence&&result.Evidence is { } registeredEvidence&&normalEvidence.NormalizedRasterDigestMatches==registeredEvidence.NormalizedRasterDigestMatches&&normalEvidence.Local==registeredEvidence.Local&&normal.Review==result.Review,"normal comparison evidence unchanged");
        Require((await coordinator.VerifyExactPairAsync(snapshot.CatalogIdentity,lib.Id,a.Id,a.SourceRevision,b.Id,b.SourceRevision,token).ConfigureAwait(false)).Status==SimilarityExactPairStatus.Different,"registration never proves byte identity");
        var mismatch=await Compare(a,different,true,token).ConfigureAwait(false);
        Require(mismatch is {Status:SimilarityVisualPairStatus.Compared,Evidence:not null,Previews:not null,Registration:{Status:SimilarityRegistrationStatus.DifferentCanvas,Evidence:null}},"different canvas preserves ordinary evidence");
        var ambiguous=await Compare(f,g,true,token).ConfigureAwait(false);
        Require(ambiguous.Registration?.Evidence is {ExactObjectiveTie:true,Registered:{AlphaLossLeft:0,AlphaLossRight:0}},"transparent tie and no omitted opacity");
        using(var c=new CancellationTokenSource())
        {
            c.Cancel();
            try{await Compare(a,b,true,c.Token).ConfigureAwait(false);throw new InvalidOperationException("registration ignored cancellation");}
            catch(OperationCanceledException) when(c.IsCancellationRequested){}
        }
        Require((await repo.LoadSimilaritySnapshotAsync(lib.Id,token).ConfigureAwait(false)).GetEvidence(token)==snapshot.GetEvidence(token),"registration never persists evidence");
        Require((await File.ReadAllBytesAsync(Path.Combine(directory,a.RelativePath),token).ConfigureAwait(false)).SequenceEqual(left)&&
            (await File.ReadAllBytesAsync(Path.Combine(directory,b.RelativePath),token).ConfigureAwait(false)).SequenceEqual(right),"registration leaves originals unchanged");
        await File.AppendAllTextAsync(Path.Combine(directory,b.RelativePath),"changed",token).ConfigureAwait(false);
        Require((await Compare(a,b,true,token).ConfigureAwait(false)) is {Status:SimilarityVisualPairStatus.SourceUnavailable,Registration:null},"stale source never publishes registration");
        log.Write("product-smoke","[similarity-843-registration-aot] PASS explicit pair, shift, overlap, ordinary parity, transparent tie, mismatch, cancellation and stale source");
    }

}
