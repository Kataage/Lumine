using System.Globalization;
using Microsoft.Data.Sqlite;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

internal static partial class GenerationSearchContractSmoke
{
    // Diagnostic gate for deferred projection; same DB snapshot as catalog.
    // No payload read. A cache envelope is not a physical file validation.
    private const string CurrentEnvelopeSql="""
        EXISTS (
            SELECT 1 FROM assets a
            JOIN libraries l ON l.id=a.library_id
            JOIN asset_generation_metadata g ON g.asset_id=a.id
            LEFT JOIN asset_technical_metadata t ON t.asset_id=a.id AND t.source_revision=a.source_revision
            WHERE a.id=p.asset_id AND a.library_id=p.library_id AND l.is_enabled=1
              AND a.extension IN ('png','jpg','jpeg','webp')
              AND a.source_revision=p.source_revision AND a.file_size=p.source_size
              AND a.modified_at_utc_ticks=p.source_modified
              AND g.source_revision=p.source_revision AND g.source_size=p.source_size
              AND g.source_modified_utc_ticks=p.source_modified
              AND g.source_identity=p.source_identity
              AND (t.asset_id IS NULL OR t.source_identity=p.source_identity)
              AND g.contract_version=p.contract_version AND g.parser_version=p.parser_version
              AND g.cache_revision=p.cache_revision
        )
        """;
    private enum PublishOutcome { Rejected,Unchanged,Published }
    private static void CreateStamp(SqliteConnection c)=>Execute(c,null,"""
        CREATE TABLE search_stamp(
          asset_id INTEGER PRIMARY KEY, library_id INTEGER NOT NULL,
          source_revision INTEGER NOT NULL, source_size INTEGER NOT NULL,
          source_modified INTEGER NOT NULL, source_identity TEXT NOT NULL,
          contract_version INTEGER NOT NULL, parser_version INTEGER NOT NULL,
          cache_revision INTEGER NOT NULL);
        """);
    private static PublishOutcome PublishCurrent(SqliteConnection c,GenerationMetadataCacheEntry entry,
        CancellationToken token,bool abortAfterDelete=false,bool compact=false,bool abortBeforeCommit=false)
    {
        token.ThrowIfCancellationRequested();
        var d=entry.Document;var s=d.Source;
        if(!d.IsCurrent(s,GenerationMetadataVersions.ParserVersion)||s.Identity is null||entry.CacheRevision<=0)
            return PublishOutcome.Rejected;
        using var tx=c.BeginTransaction();
        // Validate the observed version before modifying even an old projection.
        using var guard=c.CreateCommand();guard.Transaction=tx;
        guard.CommandText="SELECT EXISTS(SELECT 1 FROM (SELECT $id AS asset_id,$library AS library_id,$rev AS source_revision,$size AS source_size,$mtime AS source_modified,$identity AS source_identity,$contract AS contract_version,$parser AS parser_version,$cache AS cache_revision) p WHERE "+CurrentEnvelopeSql+")";
        guard.Parameters.AddWithValue("$id",s.AssetId);guard.Parameters.AddWithValue("$library",s.LibraryId);
        guard.Parameters.AddWithValue("$rev",s.Revision);guard.Parameters.AddWithValue("$size",s.Size);
        guard.Parameters.AddWithValue("$mtime",s.ModifiedUtcTicks);guard.Parameters.AddWithValue("$identity",s.Identity);
        guard.Parameters.AddWithValue("$contract",d.ContractVersion);guard.Parameters.AddWithValue("$parser",d.ParserVersion);
        guard.Parameters.AddWithValue("$cache",entry.CacheRevision);
        if(Convert.ToInt32(guard.ExecuteScalar(),CultureInfo.InvariantCulture)!=1)return PublishOutcome.Rejected;
        guard.CommandText="SELECT EXISTS(SELECT 1 FROM search_stamp WHERE asset_id=$id AND library_id=$library AND source_revision=$rev AND source_size=$size AND source_modified=$mtime AND source_identity=$identity AND contract_version=$contract AND parser_version=$parser AND cache_revision=$cache)";
        if(Convert.ToInt32(guard.ExecuteScalar(),CultureInfo.InvariantCulture)==1)return PublishOutcome.Unchanged;
        Execute(c,tx,"DELETE FROM "+(compact?"compact_value":"search_value")+" WHERE asset_id=$p0; DELETE FROM search_stage WHERE asset_id=$p0; DELETE FROM search_doc WHERE asset_id=$p0; DELETE FROM search_stamp WHERE asset_id=$p0;",s.AssetId);
        if(abortAfterDelete)throw new OperationCanceledException("synthetic interrupt after delete");
        token.ThrowIfCancellationRequested();
        InsertProjection(c,tx,d,compact);
        Execute(c,tx,"INSERT INTO search_stamp VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8)",
            s.AssetId,s.LibraryId,s.Revision,s.Size,s.ModifiedUtcTicks,s.Identity,d.ContractVersion,d.ParserVersion,entry.CacheRevision);
        if(abortBeforeCommit)throw new OperationCanceledException("synthetic interrupt before publication commit");
        token.ThrowIfCancellationRequested();tx.Commit();
        return PublishOutcome.Published;
    }
    internal static async Task CheckProjectionLifecycleAsync(string root,CancellationToken token)
    {
        await CheckProjectionLifecycleArmAsync(root,false,token);
        await CheckProjectionLifecycleArmAsync(root,true,token);
        await CheckCombinedCatalogAsync(root,token);
    }

    private static async Task CheckProjectionLifecycleArmAsync(string root,bool compact,CancellationToken token)
    {
        string dir=Path.Combine(root,compact?"search-lifecycle-829-compact":"search-lifecycle-829");Directory.CreateDirectory(dir);
        string path=Path.Combine(dir,"catalog.db"), images=Path.Combine(dir,"images"), other=Path.Combine(dir,"other");
        Directory.CreateDirectory(images);Directory.CreateDirectory(other);
        var db=new LibraryDatabase(path);await db.InitializeAsync(token);
        var repo=new LibraryRepository(db);
        var library=await repo.RegisterLibraryAsync("Search lifecycle",images,token);
        var foreign=await repo.RegisterLibraryAsync("Foreign",other,token);
        using var c=await db.OpenConnectionAsync(token);
        CreateProjection(c);CreateStamp(c);
        Execute(c,null,"PRAGMA foreign_keys=ON;");
        if(compact)CreateCompactValues(c);else BuildTrigram(c);
        PublishOutcome Publish(GenerationMetadataCacheEntry entry,CancellationToken ct,
            bool abortAfterDelete=false,bool abortBeforeCommit=false)=>
            PublishCurrent(c,entry,ct,abortAfterDelete,compact,abortBeforeCommit);
        const string fast="win-fileid-v1:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string conflict="win-fileid-v1:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var modified=new DateTimeOffset(2026,12,1,0,0,0,TimeSpan.Zero);
        int checks=0;
        void Require(bool ok,string detail){if(!ok)throw new InvalidOperationException("829 lifecycle: "+detail);checks++;}
        async Task<SourceStamp> Add(long id,string rel,long size,DateTimeOffset time)
        {
            await repo.UpsertAssetsAsync(id,[new AssetUpsert(rel,size,time)],token);
            var asset=await repo.GetAssetAsync(id,rel,token)??throw new InvalidOperationException();
            return new(id,asset.Id,asset.SourceRevision,asset.FileSize,asset.ModifiedAtUtc.UtcDateTime.Ticks,fast);
        }
        MetadataDocument Doc(SourceStamp s,string word)=>new(GenerationMetadataVersions.ContractVersion,
            GenerationMetadataVersions.ParserVersion,s,"png",MetadataFamily.A1111Compatible,MetadataStatus.Recognized,
            [],[],[new("declared",ProjectionScope.DeclaredFlat,"18446744073709551615",null,null,null,null,null,null,
                [new("positive",word,new("png","parameters",0))],[],[],[])],[],[],null,null);
        async Task<GenerationMetadataCacheEntry> Read(SourceStamp s,string rel)=>
            await repo.GetDiscoveredGenerationMetadataEntryAsync(s,rel,token)??throw new InvalidOperationException("current cache required");
        void Hits(long id,string value,params long[] expected)
        {
            var q=new Query([[new(Field.Positive,value,Match.Contains)]]);
            foreach(var mode in compact?new[]{SearchPlan.Correlated,SearchPlan.ValueCandidates}:Enum.GetValues<SearchPlan>())
            {
                using var cmd=BuildSearchCommand(c,q,plan:mode,currentLibrary:id,compact:compact);
                using var reader=cmd.ExecuteReader();var actual=new List<long>();
                while(reader.Read())actual.Add(reader.GetInt64(0));
                Require(actual.SequenceEqual(expected),"current projection parity "+value+" "+mode);
            }
        }
        var s=await Add(library.Id,"old.png",128,modified);
        Require(await repo.StoreDiscoveredGenerationMetadataAsync(Doc(s,"old"),"old.png",cancellationToken: token),"initial independent store");
        var first=await Read(s,"old.png");
        Hits(library.Id,"old"); // current cache without projection is pending, not a match
        Require(Publish(first,token)==PublishOutcome.Published,"first projection");
        Require(Publish(first,token)==PublishOutcome.Unchanged,"no-op publication");
        Hits(library.Id,"old",s.AssetId);
        var f=await Add(foreign.Id,"foreign.png",128,modified);
        Require(await repo.StoreDiscoveredGenerationMetadataAsync(Doc(f,"old"),"foreign.png",cancellationToken: token),"foreign store");
        Require(Publish(await Read(f,"foreign.png"),token)==PublishOutcome.Published,"foreign projection");
        Hits(library.Id,"old",s.AssetId);Hits(foreign.Id,"old",f.AssetId);
        Require(await repo.RefreshDiscoveredGenerationMetadataAsync(Doc(s,"new"),"old.png",first.CacheRevision,token),"same-source refresh");
        var second=await Read(s,"old.png");
        Require(second.CacheRevision==first.CacheRevision+1,"cache revision increment");
        Hits(library.Id,"old");Hits(library.Id,"new");
        Require(Publish(first,token)==PublishOutcome.Rejected,"stale refresh publication");
        try{Publish(second,token,abortAfterDelete:true);throw new InvalidOperationException("interrupt not observed");}
        catch(OperationCanceledException){checks++;}
        using(var verify=c.CreateCommand())
        {
            verify.CommandText=compact
                ?"SELECT count(*) FROM compact_value v JOIN search_term t ON t.id=v.term_id WHERE v.asset_id=$id AND t.value='old'"
                :"SELECT count(*) FROM search_value WHERE asset_id=$id AND value='old'";
            verify.Parameters.AddWithValue("$id",s.AssetId);
            Require(Convert.ToInt32(verify.ExecuteScalar(),CultureInfo.InvariantCulture)==1,"rollback retains prior physical rows");
        }
        Hits(library.Id,"old");Hits(library.Id,"new");
        if(compact)
        {
            try{Publish(second,token,abortBeforeCommit:true);throw new InvalidOperationException("commit interrupt not observed");}
            catch(OperationCanceledException){checks++;}
            using var verify=c.CreateCommand();
            verify.CommandText="SELECT count(*) FROM search_term WHERE value='new'";
            Require(Convert.ToInt32(verify.ExecuteScalar(),CultureInfo.InvariantCulture)==0,"uncommitted term rolled back");
        }
        Require(Publish(second,token)==PublishOutcome.Published,"refresh projection");
        Hits(library.Id,"new",s.AssetId);Hits(library.Id,"old");
        using(var verify=c.CreateCommand())
        {
            // Inspect raw postings, without the exact verifier masking stale tokens.
            verify.CommandText=compact
                ?"SELECT count(*) FROM compact_value v JOIN search_term t ON t.id=v.term_id WHERE t.value='old'"
                :"SELECT count(*) FROM search_text WHERE search_text MATCH 'old'";
            Require(Convert.ToInt32(verify.ExecuteScalar(),CultureInfo.InvariantCulture)==1,
                "only foreign old posting remains");
        }
        Require(await repo.RenameAssetAsync(library.Id,"old.png",new AssetUpsert("renamed.png",128,modified),token),"same-stat rename");
        Hits(library.Id,"new",s.AssetId);
        Require(await repo.RenameAssetAsync(library.Id,"renamed.png",new AssetUpsert("renamed.gif",128,modified),token),"unsupported rename");
        Hits(library.Id,"new");
        Require(await repo.RenameAssetAsync(library.Id,"renamed.gif",new AssetUpsert("renamed.png",128,modified),token),"supported rename");
        Hits(library.Id,"new",s.AssetId);
        Require(await repo.SetLibraryEnabledAsync(library.Id,false,token),"disable");Hits(library.Id,"new");
        Require(await repo.SetLibraryEnabledAsync(library.Id,true,token),"enable");Hits(library.Id,"new",s.AssetId);
        Require(await repo.UpdateTechnicalMetadataAsync(library.Id,s.AssetId,s.Revision,s.Size,s.ModifiedUtcTicks,
            new AssetTechnicalMetadata(8,8,8,8,false,"png",conflict),cancellationToken: token),"identity conflict");
        Hits(library.Id,"new");
        Require(Publish(second,token)==PublishOutcome.Rejected,"conflicting identity");
        var newer=await Add(library.Id,"renamed.png",129,modified.AddSeconds(1));
        Require(newer.AssetId==s.AssetId&&newer.Revision>s.Revision,"source revision");
        Hits(library.Id,"new");
        Require(await repo.StoreDiscoveredGenerationMetadataAsync(Doc(newer,"latest"),"renamed.png",cancellationToken: token),"new source store");
        var third=await Read(newer,"renamed.png");
        Require(Publish(third,token)==PublishOutcome.Published,"new revision projection");
        Hits(library.Id,"latest",s.AssetId);Hits(library.Id,"new");
        Execute(c,null,"UPDATE asset_generation_metadata SET parser_version=parser_version+1 WHERE asset_id=$p0",s.AssetId);
        Hits(library.Id,"latest");
        Require(Publish(third,token)==PublishOutcome.Rejected,"future parser");
        Require(await repo.RemoveAssetAsync(library.Id,"renamed.png",token),"delete");
        Hits(library.Id,"latest");Hits(foreign.Id,"old",f.AssetId);
        Require(Publish(third,token)==PublishOutcome.Rejected,"deleted asset");
        // Bounded orphan cleanup is a separate transaction from source deletion.
        // Never delete disabled/temporarily stale rows just because they are hidden.
        using(var tx=c.BeginTransaction())
        {
            Execute(c,tx,"DELETE FROM "+(compact?"compact_value":"search_value")+" WHERE asset_id IN (SELECT p.asset_id FROM search_stamp p WHERE NOT EXISTS(SELECT 1 FROM assets a WHERE a.id=p.asset_id) ORDER BY p.asset_id LIMIT 128);");
            Execute(c,tx,"DELETE FROM search_stage WHERE asset_id IN (SELECT p.asset_id FROM search_stamp p WHERE NOT EXISTS(SELECT 1 FROM assets a WHERE a.id=p.asset_id) ORDER BY p.asset_id LIMIT 128);");
            Execute(c,tx,"DELETE FROM search_doc WHERE asset_id IN (SELECT p.asset_id FROM search_stamp p WHERE NOT EXISTS(SELECT 1 FROM assets a WHERE a.id=p.asset_id) ORDER BY p.asset_id LIMIT 128);");
            Execute(c,tx,"DELETE FROM search_stamp WHERE asset_id IN (SELECT p.asset_id FROM search_stamp p WHERE NOT EXISTS(SELECT 1 FROM assets a WHERE a.id=p.asset_id) ORDER BY p.asset_id LIMIT 128);");
            tx.Commit();
        }
        using(var verify=c.CreateCommand())
        {
            verify.CommandText=compact
                ?"SELECT count(*) FROM compact_value v JOIN search_term t ON t.id=v.term_id WHERE t.value='latest'"
                :"SELECT count(*) FROM search_text WHERE search_text MATCH 'latest'";
            Require(Convert.ToInt32(verify.ExecuteScalar(),CultureInfo.InvariantCulture)==0,"orphan postings removed");
        }
        Hits(foreign.Id,"old",f.AssetId);
        if(compact)
        {
            CheckCompactCollection(c,token);
            Hits(foreign.Id,"old",f.AssetId);
            using var verify=c.CreateCommand();
            verify.CommandText="SELECT count(*) FROM search_term";
            Require(Convert.ToInt32(verify.ExecuteScalar(),CultureInfo.InvariantCulture)==2,"shared old and seed terms retained only");
        }
        Console.WriteLine("[metadata-829-lifecycle] PASS "+checks+" checks; layout="+(compact?"dictionary":"inline")+"; actual catalog envelope/refresh/revision/rollback/rename/disable/conflict/future/delete/scope; synthetic stamps");
    }
}
