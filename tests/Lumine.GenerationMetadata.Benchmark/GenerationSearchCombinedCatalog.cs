using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

internal static partial class GenerationSearchContractSmoke
{
    // Research subset only; production must reuse the catalog predicate/cursor
    // builder instead of maintaining two implementations. SearchText is not
    // silently ignored. All selection and ordering use the same SQL snapshot.
    private sealed record CombinedCursor(long Id,long Number,string Name);
    private static SqliteCommand BuildCombinedCommand(SqliteConnection c,long libraryId,
        AssetQuery catalog,Query generation,SearchPlan mode,int? limit=null,CombinedCursor? cursor=null,bool count=false)
    {
        if(!string.IsNullOrWhiteSpace(catalog.SearchText))
            throw new ArgumentException("Ordinary text search not in this comparison.");
        if(limit is <1 or >128 || (cursor is not null&&limit is null) || (count&&limit is not null))
            throw new ArgumentException("Invalid combined page.");
        bool catalogFirst=mode==SearchPlan.Correlated;
        var cmd=BuildSearchCommand(c,generation,plan:mode,currentLibrary:libraryId,compact:true,catalogCorrelated:catalogFirst);
        string sub=cmd.CommandText;
        int n=0;
        string Param(object value)
        {
            string key="$catalog"+n++;
            cmd.Parameters.AddWithValue(key,value);return key;
        }
        var conditions=new List<string>{"a.library_id="+Param(libraryId),
            catalogFirst?"EXISTS ("+sub+")":"a.id IN ("+sub+")"};
        if(catalog.RequiredTags is { } tags)
        {
            if(tags.Count>128)throw new ArgumentException("Tag budget.");
            var keys=tags.Where(x=>!string.IsNullOrWhiteSpace(x)).Select(x=>x.Trim().Normalize(NormalizationForm.FormKC).ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToArray();
            foreach(string key in keys)
            {
                if(key.Length>128)throw new ArgumentException("Tag length.");
                conditions.Add("EXISTS(SELECT 1 FROM asset_tags at JOIN tags t ON t.id=at.tag_id WHERE at.asset_id=a.id AND t.library_id=a.library_id AND t.name_key="+Param(key)+")");
            }
        }
        if(catalog.MinRating is <0 or >5||catalog.MaxRating is <0 or >5||
            (catalog.MinRating is { } low&&catalog.MaxRating is { } high&&low>high))
            throw new ArgumentException("Rating range.");
        if(catalog.MinRating is { } min)conditions.Add("um.rating IS NOT NULL AND um.rating>="+Param(min));
        if(catalog.MaxRating is { } max)conditions.Add("um.rating IS NOT NULL AND um.rating<="+Param(max));
        if(catalog.Favorite is { } favorite)conditions.Add("COALESCE(um.favorite,0)="+Param(favorite?1:0));
        if(!string.IsNullOrWhiteSpace(catalog.StatusLabel))conditions.Add("um.status_label="+Param(catalog.StatusLabel.Trim().Normalize(NormalizationForm.FormKC))+" COLLATE NOCASE");
        if(!string.IsNullOrWhiteSpace(catalog.ColorLabel))conditions.Add("um.color_label="+Param(catalog.ColorLabel.Trim().Normalize(NormalizationForm.FormKC))+" COLLATE NOCASE");
        if(!string.IsNullOrWhiteSpace(catalog.FolderPathPrefix))
        {
            string folder=catalog.FolderPathPrefix.Replace('\\','/').Trim('/');
            if(folder.Length==0||folder.Split('/',StringSplitOptions.RemoveEmptyEntries).Any(x=>x is "." or ".."))
                throw new ArgumentException("Folder scope.");
            string escaped=folder.ToUpperInvariant().Replace("\\","\\\\").Replace("%","\\%").Replace("_","\\_");
            conditions.Add("a.relative_path_key LIKE "+Param(escaped+"/%")+" ESCAPE '\\'");
        }
        var (keySql,desc,text)=catalog.SortOrder switch
        {
            AssetSortOrder.ModifiedNewest=>("a.modified_at_utc_ticks",true,false),
            AssetSortOrder.ModifiedOldest=>("a.modified_at_utc_ticks",false,false),
            AssetSortOrder.RatingHighest=>("COALESCE(um.rating,0)",true,false),
            AssetSortOrder.RatingLowest=>("COALESCE(um.rating,0)",false,false),
            AssetSortOrder.FileNameAscending=>("a.file_name COLLATE NOCASE",false,true),
            AssetSortOrder.FileNameDescending=>("a.file_name COLLATE NOCASE",true,true),
            _=>throw new ArgumentException("Sort not in this comparison.")
        };
        if(cursor is { } after)
        {
            string key=Param(text?(object)after.Name:after.Number),id=Param(after.Id);
            string op=desc?"<":">";
            conditions.Add("("+keySql+op+key+" OR ("+keySql+"="+key+" AND a.id"+op+id+"))");
        }
        string from=" FROM assets a LEFT JOIN asset_user_metadata um ON um.asset_id=a.id WHERE "+string.Join(" AND ",conditions);
        string direction=desc?" DESC":" ASC";
        cmd.CommandText=count?"SELECT count(*)"+from:
            "SELECT a.id,"+(text?"0":keySql)+",a.file_name"+from+
            " ORDER BY "+keySql+direction+",a.id"+direction+(limit is int nRows?" LIMIT "+Param(nRows):"");
        return cmd;
    }
    private static async Task CheckCombinedCatalogAsync(string root,CancellationToken token)
    {
        string dir=Path.Combine(root,"search-829-combined");Directory.CreateDirectory(dir);
        string images=Path.Combine(dir,"images"),other=Path.Combine(dir,"other");
        Directory.CreateDirectory(images);Directory.CreateDirectory(other);
        var db=new LibraryDatabase(Path.Combine(dir,"catalog.db"));await db.InitializeAsync(token);
        var repo=new LibraryRepository(db);
        var library=await repo.RegisterLibraryAsync("Combined",images,token);
        var foreign=await repo.RegisterLibraryAsync("Foreign",other,token);
        using var c=await db.OpenConnectionAsync(token);
        Execute(c,null,"PRAGMA foreign_keys=ON;");
        CreateProjection(c);CreateStamp(c);CreateCompactValues(c);
        var stamp=new DateTimeOffset(2026,12,1,0,0,0,TimeSpan.Zero);
        const string fast="win-fileid-v1:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var known=new HashSet<long>();var ids=new List<long>();var paths=new List<string>();
        var generation=new Query([[new(Field.Positive,"日本語",Match.Contains)]]);
        for(int i=0;i<16;i++)
        {
            long lib=i==15?foreign.Id:library.Id;
            string rel=(i%2==0?"pick_%":"pickXX")+"/"+(i%3==0?"A.png":i%3==1?"b.png":"c.png");
            rel=""+rel[..rel.LastIndexOf('/')]+"/"+i.ToString("D2",CultureInfo.InvariantCulture)+"/"+Path.GetFileName(rel);
            await repo.UpsertAssetsAsync(lib,[new AssetUpsert(rel,128,stamp.AddSeconds(i%3))],token);
            var asset=await repo.GetAssetAsync(lib,rel,token)??throw new InvalidOperationException();
            var source=new SourceStamp(lib,asset.Id,asset.SourceRevision,asset.FileSize,asset.ModifiedAtUtc.UtcDateTime.Ticks,fast);
            var doc=new MetadataDocument(GenerationMetadataVersions.ContractVersion,GenerationMetadataVersions.ParserVersion,
                source,"png",MetadataFamily.A1111Compatible,MetadataStatus.Recognized,[],[],
                [new("declared",ProjectionScope.DeclaredFlat,"42",null,null,null,null,null,null,
                    [new("positive",i%4==0?"other":"日本語, portrait",new("png","parameters",0))],[],[],[])],[],[],null,null);
            if(!await repo.StoreDiscoveredGenerationMetadataAsync(doc,rel,cancellationToken: token))throw new InvalidOperationException("combined cache store");
            if(i!=13)
            {
                var entry=await repo.GetDiscoveredGenerationMetadataEntryAsync(source,rel,token)??throw new InvalidOperationException();
                if(PublishCurrent(c,entry,token,compact:true)!=PublishOutcome.Published)throw new InvalidOperationException("combined publication");
                if(i!=15&&Evaluate(doc,generation)==Truth.True)known.Add(asset.Id);
            }
            if(i%5!=0)await repo.SetUserMetadataAsync(lib,asset.Id,new(
                Rating:i%4==1?null:i%3+3,Favorite:i%2==0,Notes:"catalog only",StatusLabel:i%2==0?"Ready":"Review",
                ColorLabel:i%3==0?"Blue":"Red",Tags:i%3==0?["Ｓｅｌｅｃｔ","共通"]:["共通"]),token);
            ids.Add(asset.Id);paths.Add(rel);
        }
        // One stale generation projection; ordinary catalog metadata is unchanged.
        await repo.UpsertAssetsAsync(library.Id,[new AssetUpsert(paths[14],129,stamp.AddSeconds(5))],token);
        known.Remove(ids[14]);
        int checks=0;
        async Task Compare(AssetQuery query)
        {
            token.ThrowIfCancellationRequested();
            // The real product repository supplies the ordinary-filter and sort
            // oracle. Generation oracle is the independently tracked DTO match set.
            var expected=(await repo.GetOrderedAssetIdsAsync(library.Id,query,token)).Where(known.Contains).ToArray();
            foreach(var mode in new[]{SearchPlan.Correlated,SearchPlan.ValueCandidates})
            {
                using(var cmd=BuildCombinedCommand(c,library.Id,query,generation,mode,count:true))
                    if(Convert.ToInt64(cmd.ExecuteScalar(),CultureInfo.InvariantCulture)!=expected.Length)
                        throw new InvalidOperationException("combined count");
                var actual=new List<long>();CombinedCursor? cursor=null;int pages=0;
                while(true)
                {
                    using var cmd=BuildCombinedCommand(c,library.Id,query,generation,mode,limit:2,cursor:cursor);
                    using var reader=cmd.ExecuteReader();int rows=0;
                    while(reader.Read())
                    {
                        cursor=new(reader.GetInt64(0),reader.GetInt64(1),reader.GetString(2));actual.Add(cursor.Id);rows++;
                    }
                    if(++pages>expected.Length+2)throw new InvalidOperationException("combined page cursor stalled");
                    if(rows<2)break;
                }
                if(!actual.SequenceEqual(expected))throw new InvalidOperationException("combined ordered parity "+query.SortOrder);
                checks++;
            }
        }
        AssetQuery[] filters=[new(),new(RequiredTags:["select","共通","ＳＥＬＥＣＴ"]),
            new(MinRating:3,MaxRating:5),new(Favorite:false),new(Favorite:true,FolderPathPrefix:"pick_%"),
            new(StatusLabel:"ready",ColorLabel:"BLUE"),new(RequiredTags:["共通"],MinRating:3,Favorite:true),
            new(RequiredTags:["not present"]),new(MaxRating:5),new(FolderPathPrefix:"pick_%")];
        AssetSortOrder[] sorts=[AssetSortOrder.ModifiedNewest,AssetSortOrder.ModifiedOldest,AssetSortOrder.RatingHighest,
            AssetSortOrder.RatingLowest,AssetSortOrder.FileNameAscending,AssetSortOrder.FileNameDescending];
        foreach(var filter in filters)
        foreach(var sort in sorts)await Compare(filter with {SortOrder=sort});
        // Changing user data must be visible without reprojecting generation.
        await repo.SetUserMetadataAsync(library.Id,ids[2],new(Rating:5,Favorite:true,Tags:["select","共通"]),token);
        await Compare(new(RequiredTags:["select"],MinRating:5,Favorite:true,SortOrder:AssetSortOrder.RatingHighest));
        Console.WriteLine("[metadata-829-combined] PASS "+checks+" count/keyset parity checks against repository catalog; subset, synthetic stamps");
    }
}
