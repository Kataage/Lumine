using System.Buffers.Binary;
using Lumine.Library;
using Microsoft.Data.Sqlite;

internal static class AssignedTagQuerySmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Assigned tags #841: " + detail);
    }

    internal static async Task RunAsync(string parent)
    {
        string root = Path.Combine(parent, "assigned-tags-841");
        string images = Path.Combine(root, "images"), other = Path.Combine(root, "foreign");
        Directory.CreateDirectory(images);
        Directory.CreateDirectory(other);
        var db = new LibraryDatabase(Path.Combine(root, "catalog.db"));
        await db.InitializeAsync();
        var repo = new LibraryRepository(db);
        var lib = await repo.RegisterLibraryAsync("first", images);
        var foreign = await repo.RegisterLibraryAsync("other", other);
        string[][] tags = [["white_shirt", "帽子", "共通"], ["white shirt", "帽子"], ["black_shirt"],
            ["白いシャツ", "100%_\"quoted\""], [], ["ＮＯＴ"], ["帽子", "black_shirt"]];
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        string[] names = ["a.png", "b.png", "c.png", "d.png", "white_shirt.png", "f.png", "g.png"];
        await repo.UpsertAssetsAsync(lib.Id, names.Select((n,j) => new AssetUpsert(n,128+j,now.AddSeconds(j))).ToArray());
        await repo.UpsertAssetsAsync(foreign.Id, [new AssetUpsert("foreign.png",128,now)]);
        long foreignId = (await repo.GetAssetAsync(foreign.Id,"foreign.png"))!.Id;
        await repo.SetAssetTagsAsync(foreign.Id,foreignId,["white_shirt","帽子"]);
        var ids = new List<long>();
        for (int j=0;j<names.Length;j++)
        {
            long id=(await repo.GetAssetAsync(lib.Id,names[j]))!.Id;
            ids.Add(id);
            await repo.SetUserMetadataAsync(lib.Id,id,new(Notes:"white_shirt",Tags:tags[j]));
        }
        var sort=AssetSortOrder.ModifiedOldest;
        AssignedTagTerm Exact(string v,bool not=false)=>new(v,Exclude:not);
        AssignedTagTerm Contains(string v,bool not=false)=>new(v,AssignedTagMatch.Contains,not);
        AssetQuery Query(params IReadOnlyList<AssignedTagTerm>[] groups)=>
            new(SortOrder:sort){AssignedTags=new(groups)};
        async Task Check(AssetQuery query,params int[] expected)
        {
            var want=expected.Select(j=>ids[j]).ToArray();
            var ordered=await repo.GetOrderedAssetIdsAsync(lib.Id,query);
            Require(ordered.SequenceEqual(want),"ordered IDs");
            Require(await repo.CountAssetsAsync(lib.Id,query)==want.Length,"count");
            var read=new List<long>();
            AssetQueryCursor? cursor=null;
            do
            {
                var page=await repo.GetAssetPageAsync(lib.Id,query,1,cursor);
                read.AddRange(page.Items.Select(x=>x.Id));
                cursor=page.NextCursor;
                Require(read.Count<=want.Length,"page bound");
            }while(cursor is not null);
            Require(read.SequenceEqual(want),"keyset");
            var ranks=await repo.GetAssetIndicesAsync(lib.Id,query,[..ids,foreignId]);
            Require(ranks.Count==want.Length&&want.Select((id,j)=>ranks[id]==j).All(x=>x),"rank");
        }
        await Check(Query([Exact("white_shirt")]),0);
        await Check(Query([Exact("white shirt")]),1);
        await Check(Query([Contains("shirt")]),0,1,2,6);
        await Check(Query([Contains("シャツ")]),3);
        await Check(Query([Contains("%_\"")]),3);
        await Check(Query([Exact("not")]),5);
        await Check(Query([Exact("帽子"),Contains("shirt"),Exact("black_shirt",true)]),0,1);
        await Check(Query([Exact("white_shirt")],[Exact("白いシャツ")]),0,3);
        await Check(Query([Exact("帽子",true)]),2,3,4,5);
        await Check(Query([Exact("missing")],[Exact("帽子",true)]),2,3,4,5);
        await Check(Query([Exact("white_shirt")],[Contains("shirt")]),0,1,2,6);
        await Check(Query([Exact("white_shirt"),Exact("white_shirt",true)]));
        await Check(Query([Exact("帽子")]) with {RequiredTags=["共通"]},0);
        // No dictionary is required; the persisted literal does not expand.
        var basis=Query([Exact("帽子"),Contains("shirt"),Exact("black_shirt",true)]);
        byte[] encoded=SavedSearchCodec.Encode(basis);
        Require(BinaryPrimitives.ReadInt32LittleEndian(encoded)==2,"typed v2 version");
        Require(SavedSearchCodec.Encode(SavedSearchCodec.Decode(encoded)).SequenceEqual(encoded),"v2 roundtrip");
        byte[] legacy=SavedSearchCodec.Encode(new AssetQuery(RequiredTags:["帽子"]));
        Require(BinaryPrimitives.ReadInt32LittleEndian(legacy)==1&&
            SavedSearchCodec.Encode(SavedSearchCodec.Decode(legacy)).SequenceEqual(legacy),"v1 unchanged");
        for(int j=0;j<encoded.Length;j++)
        {
            try { _=SavedSearchCodec.Decode(encoded[..j]); throw new InvalidOperationException("truncated accepted"); }
            catch(InvalidDataException){}
        }
        try { _=SavedSearchCodec.Decode([..encoded,0]); throw new InvalidOperationException("trailing accepted"); }
        catch(InvalidDataException){}
        foreach(var invalid in new AssignedTagQuery[]{new([]),new([[]]),new([[new("",AssignedTagMatch.Exact)]]),
            new([[new("bad",(AssignedTagMatch)99)]]),new([[new("a\0b")]]),
            new([Enumerable.Repeat(Exact("a"),17).ToArray()])})
        {
            try{LibraryRepository.ValidateSavedSearchQuery(new(){AssignedTags=invalid});throw new InvalidOperationException("invalid accepted");}
            catch(ArgumentException){}
        }
        long savedId=(await repo.CreateSavedSearchAsync(lib.Id,"typed",basis)).Id!.Value;
        var reopened=new LibraryRepository(new LibraryDatabase(db.DatabasePath));
        var scope=(await reopened.OpenSavedSearchScopeAsync(lib.Id,savedId))!;
        var saved=new AssetQuery(SortOrder:sort){SavedSearch=scope};
        await Check(saved,0,1);
        await Check(saved with {AssignedTags=new([[Exact("共通")]])},0);
        Require(await repo.CountAssetsAsync(foreign.Id,saved)==0,"foreign saved scope");
        using var cancel=new CancellationTokenSource();
        cancel.Cancel();
        try { await repo.CountAssetsAsync(lib.Id,basis,cancel.Token); throw new InvalidOperationException("cancel expected"); }
        catch(OperationCanceledException){}
        await Check(basis,0,1);
        // Inspect actual SQLite plan for exact key + reverse postings.
        await using(var con=await db.OpenConnectionAsync(CancellationToken.None))
        {
            using var cmd=con.CreateCommand();
            string predicate=LibraryRepository.BuildQueryPredicate(cmd,lib.Id,Query([Exact("white_shirt")]),null);
            cmd.CommandText="EXPLAIN QUERY PLAN SELECT a.id FROM assets a WHERE "+predicate;
            using var reader=cmd.ExecuteReader();
            var plan=new List<string>();
            while(reader.Read())plan.Add(reader.GetString(3));
            Require(plan.Any(x=>x.Contains("name_key",StringComparison.OrdinalIgnoreCase))&&
                plan.Any(x=>x.Contains("idx_asset_tags_tag_asset",StringComparison.OrdinalIgnoreCase)),
                "indexed exact tag and postings: "+string.Join(" / ",plan));
        }
        Console.WriteLine("[tag-841-assigned-query] PASS exact/contains AND OR NOT, literal scope, count/page/order/rank, v1/v2, cancellation");
    }
}
