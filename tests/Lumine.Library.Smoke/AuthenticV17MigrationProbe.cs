using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lumine.Core;
using Lumine.Core.GenerationMetadata;
using Lumine.Core.Similarity;
using Lumine.Library;
using Microsoft.Data.Sqlite;

internal static class AuthenticV17MigrationProbe
{
    private static void Require(bool ok,string detail)
    {
        if(!ok)throw new InvalidOperationException(detail);
    }

    internal static async Task RunAsync(string root,bool seed)
    {
        var path=Path.Combine(root,"catalog.db");
        var manifest=Path.Combine(root,"v17-manifest.txt");
        var images=Path.Combine(root,"images");
        var db=new LibraryDatabase(path);
        if(seed)
        {
            Require(LibraryDatabase.SupportedSchemaVersion==17 && !File.Exists(path),"Actual old binary required.");
            Directory.CreateDirectory(images);
            await File.WriteAllBytesAsync(Path.Combine(images,"a.png"),[1,2,3,4]);
            await File.WriteAllBytesAsync(Path.Combine(images,"b.png"),[5,6,7,8]);
            await db.InitializeAsync();
            var repo=new LibraryRepository(db);
            var lib=await repo.RegisterLibraryAsync("Authentic old catalog",images);
            Require((await new LibraryReconciler(repo).ReconcileAsync(lib.Id)).Completed,"Old scan failed.");
            var a=await repo.GetAssetAsync(lib.Id,"a.png")??throw new InvalidOperationException("Old asset missing.");
            var b=await repo.GetAssetAsync(lib.Id,"b.png")??throw new InvalidOperationException("Old asset missing.");
            foreach(var asset in new[]{a,b})
            {
                var identity=FileSourceIdentityProbe.Read(Path.Combine(images,asset.RelativePath)).Value;
                Require(await repo.UpdateTechnicalMetadataAsync(lib.Id,asset.Id,asset.SourceRevision,asset.FileSize,
                    asset.ModifiedAtUtc.UtcDateTime.Ticks,new AssetTechnicalMetadata(1,1,1,1,false,"png",identity)),"Old technical write failed.");
            }
            var sa=await repo.GetSimilaritySourceStampAsync(lib.Id,a.Id)??throw new InvalidOperationException("Stamp absent.");
            var sb=await repo.GetSimilaritySourceStampAsync(lib.Id,b.Id)??throw new InvalidOperationException("Stamp absent.");
            var fp=new SimilarityFingerprint(0,0,0,0,0,0);
            Require(await repo.StoreSimilaritySignatureAsync(sa,SimilaritySignatureStatus.Ready,fp),"Old signature failed.");
            Require(await repo.StoreSimilaritySignatureAsync(sb,SimilaritySignatureStatus.Ready,fp),"Old signature failed.");
            Require((await repo.CreateReviewedSimilarityRelationAsync(sa,sb,"variation","preserve direction")).Status==SimilarityRelationWriteStatus.Created,"Old relation failed.");
            await repo.SetUserMetadataAsync(lib.Id,a.Id,new(Rating:5,Favorite:true,Notes:"日本語 preserve",Tags:["共通"]));
            var stamp=new SourceStamp(lib.Id,a.Id,a.SourceRevision,a.FileSize,a.ModifiedAtUtc.UtcDateTime.Ticks,sa.Identity!);
            var origin=new MetadataProvenance("png","parameters",33);
            var doc=new MetadataDocument(GenerationMetadataVersions.ContractVersion,GenerationMetadataVersions.ParserVersion,
                stamp,"png",MetadataFamily.A1111Compatible,MetadataStatus.Recognized,[],[],
                [new("flat",ProjectionScope.DeclaredFlat,"18446744073709551615",null,null,null,null,null,null,
                    [new("positive",new string('a',8192)+"日本語",origin)],[],[],[])],[],[],null,null);
            Require(await repo.StoreDiscoveredGenerationMetadataAsync(doc,a.RelativePath),"Old metadata cache failed.");
            Require(await repo.PublishGenerationSearchAsync(stamp,a.RelativePath)==GenerationSearchPublishOutcome.Published,"Old projection failed.");
            var query=new AssetQuery("日本語",["共通"],MinRating:4,Favorite:true,SortOrder:AssetSortOrder.FileNameAscending);
            Require((await repo.CreateSavedSearchAsync(lib.Id,"旧版検索",query)).Status==SavedSearchWriteStatus.Applied,"Old saved search failed.");
            LibraryDatabase.ClearPools();
            await using var c=new SqliteConnection($"Data Source={path};Pooling=False");
            await c.OpenAsync();
            Require(await Scalar(c,"SELECT max(version) FROM schema_migrations")=="17","Old migration chain not v17.");
            Require(await Scalar(c,"SELECT count(*) FROM pragma_table_info('asset_technical_metadata') WHERE name='verified_content_identity'")=="0","Old binary contains new column.");
            Require(await Scalar(c,"SELECT count(*) FROM sqlite_master WHERE name='library_content_verification'")=="0","Old binary contains new table.");
            var tables=await QueryStrings(c,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name");
            var lines=new List<string>();
            foreach(var table in tables)
            {
                var columns=await QueryStrings(c,"SELECT name FROM pragma_table_info("+QuoteLiteral(table)+") ORDER BY cid");
                lines.Add(await Snapshot(c,table,columns));
            }
            Require(lines.Count>20,"Old schema coverage missing.");
            await File.WriteAllLinesAsync(manifest,lines);
            Console.WriteLine($"[authentic-v17] actual old schema={LibraryDatabase.SupportedSchemaVersion} tables={lines.Count} seeded user/technical/generation/search/similarity/relationship");
            return;
        }
        Require(LibraryDatabase.SupportedSchemaVersion==18 && File.Exists(path) && File.Exists(manifest),"Actual old fixture required by new binary.");
        var before=await File.ReadAllLinesAsync(manifest);
        await using(var old=new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await old.OpenAsync();
            Require(await Scalar(old,"SELECT max(version) FROM schema_migrations")=="17","Fixture was altered before new binary.");
        }
        await db.InitializeAsync();
        await db.InitializeAsync();
        LibraryDatabase.ClearPools();
        await using var updated=new SqliteConnection($"Data Source={path};Pooling=False");
        await updated.OpenAsync();
        Require(await Scalar(updated,"SELECT max(version) FROM schema_migrations")=="18","Migration did not reach 18.");
        Require(await Scalar(updated,"SELECT count(*) FROM schema_migrations WHERE version=18")=="1","Migration applied more than once.");
        Require(await Scalar(updated,"SELECT count(*) FROM pragma_table_info('asset_technical_metadata') WHERE name='verified_content_identity'")=="1","Witness column absent.");
        Require(await Scalar(updated,"SELECT count(*) FROM asset_technical_metadata WHERE verified_content_identity IS NOT NULL")=="0","Legacy data fabricated a witness.");
        Require(await Scalar(updated,"SELECT count(*) FROM library_content_verification")=="0","Migration enqueued unexpected global work.");
        Require(await Scalar(updated,"PRAGMA integrity_check")=="ok","SQLite integrity failure.");
        Require(await Scalar(updated,"SELECT count(*) FROM pragma_foreign_key_check")=="0","Foreign key failure.");
        foreach(var expected in before)
        {
            var fields=expected.Split('\t');
            Require(fields.Length==4,"Invalid old manifest.");
            var actual=await Snapshot(updated,fields[0],fields[1].Split(','));
            Require(actual==expected,"Old table rows changed: "+fields[0]);
        }
        var reopenedRepo=new LibraryRepository(new LibraryDatabase(path));
        var libraryId=long.Parse(await Scalar(updated,"SELECT id FROM libraries"),CultureInfo.InvariantCulture);
        var migratedAsset=await reopenedRepo.GetAssetAsync(libraryId,"a.png")??throw new InvalidOperationException("Migrated asset missing.");
        Require(migratedAsset.Width==1 && migratedAsset.Height==1 && migratedAsset.SourceIdentity is not null,"Technical evidence missing.");
        Require(await reopenedRepo.GetUserMetadataAsync(libraryId,migratedAsset.Id) is {Rating:5,Favorite:true,Notes:"日本語 preserve"},"User evidence missing.");
        Require((await reopenedRepo.LoadSimilaritySnapshotAsync(libraryId)).Ready==2,"Similarity evidence missing.");
        Require((await reopenedRepo.ListSavedSearchesAsync(libraryId)).Single().Name=="旧版検索","Saved search missing.");
        Console.WriteLine($"[authentic-v17] PASS real old binary -> v18, {before.Length} old tables exact rows and new schema; idempotence/foreign keys/integrity/actual repository projections");
    }

    private static string QuoteIdentifier(string s)=>"\""+s.Replace("\"","\"\"")+"\"";
    private static string QuoteLiteral(string s)=>"'"+s.Replace("'","''")+"'";
    private static async Task<string> Scalar(SqliteConnection c,string sql)
    {
        await using var cmd=c.CreateCommand();cmd.CommandText=sql;
        return Convert.ToString(await cmd.ExecuteScalarAsync(),CultureInfo.InvariantCulture)??"";
    }
    private static async Task<string[]> QueryStrings(SqliteConnection c,string sql)
    {
        await using var cmd=c.CreateCommand();cmd.CommandText=sql;
        await using var rows=await cmd.ExecuteReaderAsync();
        var result=new List<string>();
        while(await rows.ReadAsync())result.Add(rows.GetString(0));
        return result.ToArray();
    }
    private static async Task<string> Snapshot(SqliteConnection c,string table,string[] columns)
    {
        await using var cmd=c.CreateCommand();
        cmd.CommandText="SELECT "+string.Join(",",columns.Select(QuoteIdentifier))+" FROM "+QuoteIdentifier(table)
            +(table=="schema_migrations"?" WHERE version<=17":"");
        await using var rows=await cmd.ExecuteReaderAsync();
        var encoded=new List<string>();
        while(await rows.ReadAsync())
        {
            var values=new string[columns.Length];
            for(var i=0;i<values.Length;i++)
                values[i]=rows.GetValue(i) switch
                {
                    DBNull=>"n",
                    long x=>"i"+x.ToString(CultureInfo.InvariantCulture),
                    double x=>"r"+BitConverter.DoubleToInt64Bits(x).ToString(CultureInfo.InvariantCulture),
                    string x=>"t"+Convert.ToBase64String(Encoding.UTF8.GetBytes(x)),
                    byte[] x=>"b"+Convert.ToBase64String(x),
                    _=>throw new InvalidOperationException("Unsupported SQLite type.")
                };
            encoded.Add(string.Join("|",values));
        }
        encoded.Sort(StringComparer.Ordinal);
        var digest=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",encoded))));
        return table+"\t"+string.Join(",",columns)+"\t"+encoded.Count.ToString(CultureInfo.InvariantCulture)+"\t"+digest;
    }
}
