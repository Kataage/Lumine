using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Lumine.Core.Similarity;
using Lumine.Library;

namespace Lumine.App;

// Explicit product-smoke branch. Works only on a frozen public-art fixture;
// use the real extraction, query/ranking and exact byte verification services.
internal static class SimilarityPilotRuntime
{
    internal static async Task RunAsync(IReadOnlyList<string> args,AppHost host,CancellationToken token)
    {
        string root=Path.GetFullPath(SimilarityPilotInput.Required(args,SimilarityPilotInput.RootFlag));
        string split=SimilarityPilotInput.Required(args,"--similarity-split=");
        string oracleFile=Path.Combine(root,"oracle.json");
        string policyFile=Path.GetFullPath(SimilarityPilotInput.Required(args,"--similarity-policy="));
        SimilarityPilotInput.RequireLocalPath(oracleFile);
        SimilarityPilotInput.RequireLocalPath(policyFile);
        var f=SimilarityPilotInput.Parse(SimilarityPilotInput.ReadBounded(oracleFile,524288),
            SimilarityPilotInput.ReadBounded(policyFile,4096),split);
        string exePath=Environment.ProcessPath??throw new InvalidOperationException("Missing product executable path.");
        string exeSha256;
        using(var exe=File.OpenRead(exePath))
            exeSha256=Convert.ToHexStringLower(await SHA256.HashDataAsync(exe,token).ConfigureAwait(false));
        if(f.Split=="holdout")
        {
            string calibration=Path.GetFullPath(SimilarityPilotInput.Required(args,"--similarity-calibration="));
            SimilarityPilotInput.RequireLocalPath(calibration);
            SimilarityPilotInput.VerifyCalibration(f,SimilarityPilotInput.ReadBounded(calibration,524288),exeSha256);
        }

        string output=host.DataPaths.RootPath;
        SimilarityPilotInput.RequireLocalPath(output);
        if(SimilarityPilotInput.InsideOrEqual(root,output)||SimilarityPilotInput.InsideOrEqual(output,root))
            throw new InvalidDataException("Fixture and output directories overlap.");
        string copy=Path.Combine(output,"pilot-verified-input");
        Directory.CreateDirectory(copy);
        SimilarityPilotInput.RequireLocalPath(copy);
        string catalogFile=Path.Combine(output,"pilot-catalog.sqlite3");
        var db=new LibraryDatabase(catalogFile);
        await db.InitializeAsync(token).ConfigureAwait(false);
        var repo=new LibraryRepository(db);
        var lib=await repo.RegisterLibraryAsync("Similarity public-art pilot",copy,token).ConfigureAwait(false);
        foreach(var p in f.Images)
        {
            token.ThrowIfCancellationRequested();
            string src=Path.Combine(root,f.Split,p.Value.Name);
            SimilarityPilotInput.RequireLocalPath(src);
            byte[] bytes=SimilarityPilotInput.ReadBounded(src,SimilarityPilotInput.MaxImageBytes);
            if(SimilarityPilotInput.Digest(bytes)!=p.Value.Sha256)
                throw new InvalidDataException("Pilot image digest differs: "+p.Key);
            string target=Path.Combine(copy,p.Value.Name);
            await using(var stream=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                await stream.WriteAsync(bytes,token).ConfigureAwait(false);
            var stat=new FileInfo(target);
            await repo.UpsertAssetsAsync(lib.Id,[new AssetUpsert(p.Value.Name,stat.Length,new DateTimeOffset(stat.LastWriteTimeUtc))],
                token).ConfigureAwait(false);
        }
        var before=await repo.LoadSimilaritySnapshotAsync(lib.Id,token).ConfigureAwait(false);
        if(before.TotalAssets!=f.Images.Count||before.Ready!=0)throw new InvalidDataException("Pilot catalog was not fresh.");
        var service=new SimilarityAnalysisCoordinator(repo);
        var assets=new Dictionary<string,AssetInfo>(StringComparer.Ordinal);
        var reverse=new Dictionary<long,string>();
        var analysis=new Dictionary<string,SimilarityAnalysisStatus>(StringComparer.Ordinal);
        var analysisTimer=Stopwatch.StartNew();
        foreach(var p in f.Images)
        {
            var asset=await repo.GetAssetAsync(lib.Id,p.Value.Name,token).ConfigureAwait(false)
                ??throw new InvalidDataException("Pilot catalog lost "+p.Key);
            assets.Add(p.Key,asset);reverse.Add(asset.Id,p.Key);
            var result=await service.AnalyzeAsync(lib.Id,asset.Id,token: token,expectedCatalog: before.CatalogIdentity,
                expectedRevision: asset.SourceRevision).ConfigureAwait(false);
            analysis.Add(p.Key,result.Status);
        }
        analysisTimer.Stop();
        var after=await repo.LoadSimilaritySnapshotAsync(lib.Id,token).ConfigureAwait(false);
        string pending=Path.Combine(output,"pilot-result.partial.json");
        string ready=Path.Combine(output,"pilot-result.json");
        await using(var stream=new FileStream(pending,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        using(var w=new Utf8JsonWriter(stream,new JsonWriterOptions{Indented=true}))
        {
            w.WriteStartObject();
            w.WriteString("split",f.Split);
            w.WriteString("fixture_version",SimilarityPilotInput.Version);
            w.WriteString("fixture_sha256",SimilarityPilotInput.OracleSha256);
            w.WriteString("policy_sha256",f.PolicySha256);
            w.WriteString("program_sha256",exeSha256);
            w.WriteNumber("descriptor_version",SimilarityDescriptorContract.Version);
            w.WriteString("app_version",typeof(SimilarityPilotRuntime).Assembly.GetName().Version?.ToString());
            w.WriteString("windows",Environment.OSVersion.VersionString);
            w.WriteNumber("analysis_ms",analysisTimer.Elapsed.TotalMilliseconds);
            w.WriteNumber("total",after.TotalAssets);
            w.WriteNumber("ready",after.Ready);
            w.WriteNumber("unknown",after.Unknown);
            w.WriteStartObject("analysis");
            foreach(var pair in analysis)w.WriteString(pair.Key,pair.Value.ToString());
            w.WriteEndObject();
            w.WriteStartObject("queries");
            foreach(var p in f.Queries)
            {
                token.ThrowIfCancellationRequested();
                var source=assets[p.Key];var policy=f.Radii;
                var near=await service.FindNearCandidatesAsync(before.CatalogIdentity,lib.Id,source.Id,
                    source.SourceRevision,new(policy.NearD,policy.NearP,policy.NearQ,policy.Limit),token).ConfigureAwait(false);
                var geo=await service.FindGeometryCandidatesAsync(before.CatalogIdentity,lib.Id,source.Id,
                    source.SourceRevision,new(policy.GeometryP,policy.GeometryQ,policy.Limit),token).ConfigureAwait(false);
                w.WriteStartObject(p.Key);
                w.WriteString("near_status",near.Status.ToString());
                w.WriteStartArray("near");
                if(near.Results is { } n)
                    foreach(var item in n.Candidates)w.WriteStringValue(reverse[item.AssetId]);
                w.WriteEndArray();
                w.WriteString("geometry_status",geo.Status.ToString());
                w.WriteStartArray("geometry");
                if(geo.Results is { } g)
                    foreach(var item in g.Candidates)w.WriteStringValue(reverse[item.AssetId]);
                w.WriteEndArray();
                w.WriteStartObject("exact");
                foreach(string candidate in p.Value)
                {
                    var target=assets[candidate];
                    var exact=await service.VerifyExactPairAsync(before.CatalogIdentity,lib.Id,source.Id,
                        source.SourceRevision,target.Id,target.SourceRevision,token).ConfigureAwait(false);
                    w.WriteString(candidate,exact.Status switch
                    {
                        SimilarityExactPairStatus.Identical=>"identical", SimilarityExactPairStatus.Different=>"different",
                        SimilarityExactPairStatus.CatalogChanged=>"changed",SimilarityExactPairStatus.BudgetExceeded=>"budget",
                        SimilarityExactPairStatus.Busy=>"busy",_=>"unavailable"
                    });
                }
                w.WriteEndObject();
                w.WriteEndObject();
            }
            w.WriteEndObject();
            w.WriteEndObject();
            await w.FlushAsync(token).ConfigureAwait(false);
        }
        foreach(var p in f.Images)
        {
            token.ThrowIfCancellationRequested();
            string path=Path.Combine(copy,p.Value.Name);
            if(SimilarityPilotInput.Digest(SimilarityPilotInput.ReadBounded(path,SimilarityPilotInput.MaxImageBytes))!=p.Value.Sha256)
                throw new InvalidDataException("Pilot source copy changed: "+p.Key);
        }
        token.ThrowIfCancellationRequested();
        File.Move(pending,ready);
        host.Log.Write("product-smoke",$"[similarity-843-real-pilot] {f.Split} result written, ready {after.Ready}/{after.TotalAssets}, {f.Queries.Count} queries.");
    }
}
