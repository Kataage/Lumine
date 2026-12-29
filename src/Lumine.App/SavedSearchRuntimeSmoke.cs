using Lumine.Core.GenerationMetadata;
using Lumine.Library;

namespace Lumine.App;

// Explicit --product-smoke --smart-folder-restart-phase only. Each CI
// launch is a different native process. The fixture is isolated from the
// caller's library and is never recreated during the verify phase.
internal static class SavedSearchRuntimeSmoke
{
    private const string Name="Native smart 835";
    private const string DeletedName="Deleted native smart 835";
    private const string Seed="18446744073709551615";
    private const string BasePng="iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAimlUWHRwYXJhbWV0ZXJzAAEAAAB4nHs2femzOWterJqno1CQX1RSlJhZwuWXmp5YklmWqlBQlJ9bUGKlkJRTWsQVXJJaUGylYGSqoxCcmFuQk1pkpeBaCqR0FJzd3BWKkxNzUq0UzIGyqakpVgqGFiYmZuYmJgbmxuYGlqamhmaGIJ2ZVUBFFhUWAOCRJ91BXAbqAAAAFElEQVR4nGNMMeJiwAaYsIoOWgkAgyIAsJ2y/WAAAAAASUVORK5CYII=";

    private static void Require(bool condition,string detail)
    {
        if(!condition)throw new InvalidOperationException("Smart folder NativeAOT restart: "+detail);
    }

    internal static async Task RunAsync(AppHost host,string phase,CancellationToken token)
    {
        if(phase is not ("create" or "verify"))
            throw new ArgumentException("Unknown smart-folder restart smoke phase.",nameof(phase));
        bool create=phase=="create";
        string root=Path.Combine(host.DataPaths.RootPath,"smart-835-native-restart");
        string images=Path.Combine(root,"images");
        var paths=AppDataPaths.FromRoot(Path.Combine(root,"data"));
        string[] names=["automatic.png","excluded.png","manual.png"];
        byte[] png=Convert.FromBase64String(BasePng);
        if(create)
        {
            Require(!Directory.Exists(root)&&!File.Exists(root),"create requires a fresh fixture root");
            Directory.CreateDirectory(images);
            foreach(string name in names)
                await File.WriteAllBytesAsync(Path.Combine(images,name),png,token).ConfigureAwait(false);
        }
        else
        {
            Require(File.Exists(paths.DatabasePath)&&Directory.Exists(images),"verify requires existing fixture, never recreate");
        }

        // Real production scan, parser, projection, saved-query codec and
        // ViewerSession API are used in the published NativeAOT executable.
        await using(var runtime=await CoreViewerRuntime.OpenAsync(images,paths,host.ResourcePolicy,
            cancellationToken:token).ConfigureAwait(false))
        {
            Require(runtime.AssetCount==3,"initial runtime count");
            var repo=runtime.CreateSavedSearchRepository();
            long libraryId=runtime.Library.Id;
            if(create)
            {
                var coordinator=new GenerationMetadataCoordinator(repo);
                foreach(string name in names)
                {
                    var parsed=await coordinator.LoadAsync(libraryId,name,token).ConfigureAwait(false);
                    Require(parsed.Status==GenerationMetadataLoadStatus.Stored&&
                        parsed.Document?.Stages.Single().SeedDecimal==Seed,"actual PNG parser "+name);
                    Require(await repo.PublishGenerationSearchAsync(parsed.Document!.Source,name,cancellationToken: token)
                        .ConfigureAwait(false)==GenerationSearchPublishOutcome.Published,"actual projection "+name);
                    var asset=(await repo.GetAssetAsync(libraryId,name,token).ConfigureAwait(false))!;
                    if(name!="manual.png")
                        await repo.SetUserMetadataAsync(libraryId,asset.Id,new(Favorite:true),token).ConfigureAwait(false);
                }
                var basis=new AssetQuery(Favorite:true,SortOrder:AssetSortOrder.FileNameAscending)
                {
                    Generation=new GenerationSearchQuery([[new(GenerationSearchField.Seed,Seed)]])
                };
                var saved=await repo.CreateSavedSearchAsync(libraryId,Name,basis,token).ConfigureAwait(false);
                Require(saved.Status==SavedSearchWriteStatus.Applied&&saved.Revision==1,"create typed saved query");
                var excluded=(await repo.GetAssetAsync(libraryId,"excluded.png",token).ConfigureAwait(false))!;
                var manual=(await repo.GetAssetAsync(libraryId,"manual.png",token).ConfigureAwait(false))!;
                var overrides=await repo.SetSavedSearchOverridesAsync(libraryId,saved.Id!.Value,1,
                    [new(excluded.Id,excluded.SourceRevision,SavedSearchDisposition.Exclude),
                     new(manual.Id,manual.SourceRevision,SavedSearchDisposition.Include)],token).ConfigureAwait(false);
                Require(overrides.Status==SavedSearchWriteStatus.Applied&&overrides.Revision==2,"persist both override dispositions");
                var deleted=await repo.CreateSavedSearchAsync(libraryId,DeletedName,new AssetQuery(),token).ConfigureAwait(false);
                Require(deleted.Status==SavedSearchWriteStatus.Applied,"create tombstone fixture");
                Require((await repo.DeleteSavedSearchAsync(libraryId,deleted.Id!.Value,1,token).ConfigureAwait(false)).Revision==2,
                    "persist deletion receipt");
            }

            var summaries=await repo.ListSavedSearchesAsync(libraryId,token).ConfigureAwait(false);
            Require(summaries.Count==1&&summaries[0].Name==Name&&summaries[0].Revision==2,"exact persisted summary");
            long id=summaries[0].Id;
            var scope=await repo.OpenSavedSearchScopeAsync(libraryId,id,token).ConfigureAwait(false);
            Require(scope is not null&&scope.Query.Favorite==true&&scope.Query.SortOrder==AssetSortOrder.FileNameAscending&&
                scope.Query.Generation?.Alternatives.Single().Single() is {Field:GenerationSearchField.Seed,Value:Seed},
                "exact saved typed and ordinary condition");
            var deletedSummary=await repo.GetDeletedSavedSearchAsync(libraryId,token).ConfigureAwait(false);
            Require(deletedSummary is {Name:DeletedName,Revision:2},"persisted delete undo summary");
            var assets=new List<AssetInfo>();
            foreach(string name in names)
                assets.Add((await repo.GetAssetAsync(libraryId,name,token).ConfigureAwait(false))!);
            var states=await repo.GetSavedSearchOverrideStatesAsync(libraryId,id,2,assets.Select(x=>x.Id).ToArray(),token)
                .ConfigureAwait(false);
            Require(states is {Count:3}&&states[0].Disposition==SavedSearchDisposition.Automatic&&
                states[1].Disposition==SavedSearchDisposition.Exclude&&states[2].Disposition==SavedSearchDisposition.Include&&
                states.Select(x=>x.SourceRevision).SequenceEqual(assets.Select(x=>x.SourceRevision)),"persisted exact override states");
            var scoped=new AssetQuery(SortOrder:scope!.Query.SortOrder){SavedSearch=scope};
            await runtime.ApplyQueryAsync(scoped,token).ConfigureAwait(false);
            Require(runtime.AssetCount==2,"actual Viewer count");
            Require((await runtime.ViewerSession.GetAssetAsync(0,token).ConfigureAwait(false)).RelativePath=="automatic.png"&&
                (await runtime.ViewerSession.GetAssetAsync(1,token).ConfigureAwait(false)).RelativePath=="manual.png",
                "actual Viewer exact ordered membership");
            Require(await repo.IsSavedSearchScopeCurrentAsync(libraryId,scope,token).ConfigureAwait(false),"catalog scope current");
            foreach(string name in names)
                Require((await File.ReadAllBytesAsync(Path.Combine(images,name),token).ConfigureAwait(false)).SequenceEqual(png),
                    "original PNG unchanged");
            // Verify launches do not write definitions/overrides or alter
            // their revisions. Runtime may perform its normal scan bookkeeping.
            Require((await repo.ListSavedSearchesAsync(libraryId,token).ConfigureAwait(false)).Single().Revision==2,
                "no hidden definition update");
        }
        LibraryDatabase.ClearPools();
        string wal=paths.DatabasePath+"-wal";
        Require(!File.Exists(wal)||new FileInfo(wal).Length==0,"fixture WAL drained");
        host.Log.Write("product-smoke",$"[smart-835-native-restart] phase={phase} PASS");
    }
}
