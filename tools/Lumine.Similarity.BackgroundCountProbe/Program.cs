using System.Diagnostics;
using System.Text.Json;
using Lumine.Core.Similarity;
using Lumine.Library;
using Microsoft.Data.Sqlite;

if(args.Length!=1)throw new ArgumentException("numeric output");
static void Require(bool ok,string why){if(!ok)throw new InvalidDataException(why);}
var cases=new[]{(4000,4000),(10000,10000),(100000,100000),(400000,400000),(400000,4000),(400000,10000),(400000,100000)};
var results=new List<(int Catalog,int Scope,string Coverage,string Mode,int Iteration,long Bytes,double Load,double Search,long Count,long Rss,long Allocated,long Analyzed)>();
foreach(var (n,scope) in cases)
{
    var root=Path.Combine(Path.GetTempPath(),"lumine-background-db-"+Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        var file=Path.Combine(root,"catalog.db");var db=new LibraryDatabase(file);await db.InitializeAsync();
        var repo=new LibraryRepository(db);var first=Path.Combine(root,"one");var second=Path.Combine(root,"two");
        Directory.CreateDirectory(first);Directory.CreateDirectory(second);
        var lib=await repo.RegisterLibraryAsync("scope",first);var foreign=await repo.RegisterLibraryAsync("foreign",second);
        byte[] zero=new byte[48];byte[] high=Enumerable.Repeat((byte)255,48).ToArray();high[15]=127;high[47]=127;
        const string identity="ntfs-usn:0000000000000001:0000000000000002";
        int stride=n/scope;
        int Logical(int i)=>(i-1)%stride==0?(i-1)/stride+1:0;
        byte[] Primary(int logical)=>logical>0&&logical%202==0?zero:high;
        await using(var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=file,Pooling=false}.ToString()))
        {
            await c.OpenAsync();
            await using(var pragma=c.CreateCommand()){pragma.CommandText="PRAGMA foreign_keys=ON";await pragma.ExecuteNonQueryAsync();}
            using(var tx=c.BeginTransaction())
            using(var asset=c.CreateCommand())
            using(var tech=c.CreateCommand())
            using(var sig=c.CreateCommand())
            {
                asset.Transaction=tech.Transaction=sig.Transaction=tx;
                asset.CommandText="""
                    INSERT INTO assets(id,library_id,relative_path,relative_path_key,file_name,extension,file_size,
                      modified_at_utc_ticks,source_revision,created_at_utc_ticks,updated_at_utc_ticks)
                    VALUES($id,$lib,$name,$name,$name,'.png',64,638000000000000000,1,1,1);
                    """;
                tech.CommandText="""
                    INSERT INTO asset_technical_metadata(asset_id,source_revision,source_identity,raw_width,raw_height,has_alpha,updated_at_utc_ticks)
                    VALUES($id,1,$identity,64,64,1,1);
                    """;
                sig.CommandText="""
                    INSERT INTO asset_similarity_signature(asset_id,source_revision,source_size,source_modified_utc_ticks,source_identity,
                      descriptor_version,status,fingerprint) VALUES($id,1,64,638000000000000000,$identity,1,1,$fp);
                    """;
                var ai=asset.Parameters.Add("$id",SqliteType.Integer);var al=asset.Parameters.Add("$lib",SqliteType.Integer);var an=asset.Parameters.Add("$name",SqliteType.Text);
                var ti=tech.Parameters.Add("$id",SqliteType.Integer);tech.Parameters.AddWithValue("$identity",identity);
                var si=sig.Parameters.Add("$id",SqliteType.Integer);sig.Parameters.AddWithValue("$identity",identity);var sf=sig.Parameters.Add("$fp",SqliteType.Blob);
                asset.Prepare();tech.Prepare();sig.Prepare();
                for(int i=1;i<=n;i++)
                {
                    int logical=Logical(i);ai.Value=ti.Value=si.Value=i;al.Value=logical!=0?lib.Id:foreign.Id;
                    an.Value=i.ToString(System.Globalization.CultureInfo.InvariantCulture)+".png";sf.Value=Primary(logical);
                    asset.ExecuteNonQuery();tech.ExecuteNonQuery();sig.ExecuteNonQuery();
                }
                tx.Commit();
            }
            long Size()
            {return new FileInfo(file).Length+(File.Exists(file+"-wal")?new FileInfo(file+"-wal").Length:0);}
            void Checkpoint(){using var cmd=c.CreateCommand();cmd.CommandText="PRAGMA wal_checkpoint(TRUNCATE)";cmd.ExecuteNonQuery();}
            Checkpoint();long before=Size();
            var primary=(await repo.LoadSimilaritySnapshotAsync(lib.Id)).GetEvidence();
            using(var tx=c.BeginTransaction())
            using(var alt=c.CreateCommand())
            {
                alt.Transaction=tx;alt.CommandText="""
                    INSERT INTO asset_similarity_background_signature(asset_id,source_revision,source_size,source_modified_utc_ticks,
                      source_identity,primary_descriptor_version,background_descriptor_version,primary_fingerprint,status,fingerprint)
                    VALUES($id,1,64,638000000000000000,$identity,1,1,$primary,$status,$alt);
                    """;
                var id=alt.Parameters.Add("$id",SqliteType.Integer);alt.Parameters.AddWithValue("$identity",identity);
                var pf=alt.Parameters.Add("$primary",SqliteType.Blob);
                var status=alt.Parameters.Add("$status",SqliteType.Integer);var a=alt.Parameters.Add("$alt",SqliteType.Blob);alt.Prepare();
                for(int i=1;i<=n;i++)
                {
                    int logical=Logical(i);bool transparent=logical%2!=0;
                    id.Value=i;pf.Value=Primary(logical);status.Value=transparent?2:1;a.Value=transparent?(object)zero:DBNull.Value;
                    alt.ExecuteNonQuery();
                }
                tx.Commit();
            }
            Checkpoint();long extra=Size()-before;
            Require((await repo.LoadSimilaritySnapshotAsync(lib.Id)).GetEvidence()==primary,"primary evidence changed");
            var expected=Enumerable.Range(1,scope).Where(i=>i%202==0).Select(i=>1L+(long)(i-1)*stride).ToArray();
            async Task Compare(string coverage,int analyzed,int transparent,long[] expectedMatches)
            {
                // ABBA, same DB and scope, no OS cache eviction or forced GC.
                int rep=0;
                foreach(bool onePass in new[]{false,true,true,false})
                {
                    rep++;
                    long allocated=GC.GetTotalAllocatedBytes(precise:true);
                    var timer=Stopwatch.StartNew();
                    var snapshot=onePass?await repo.LoadSimilarityBackgroundSnapshotCombinedCountForProbeAsync(lib.Id):
                        await repo.LoadSimilarityBackgroundSnapshotAsync(lib.Id);
                    timer.Stop();double load=timer.Elapsed.TotalMilliseconds;
                    long allocatedBytes=GC.GetTotalAllocatedBytes(precise:true)-allocated;
                    Require(snapshot.Analyzed==analyzed&&snapshot.PrimaryReady==scope&&snapshot.Transparent==transparent&&
                        snapshot.Opaque==analyzed-transparent&&snapshot.Unknown==scope-analyzed,"wrong coverage");
                    long count=0;double search=0;
                    if(analyzed>0)
                    {
                        timer.Restart();var result=snapshot.Search(1,1,new(0,0,0,64));timer.Stop();
                        Require(result.MatchCount==expectedMatches.Length&&result.Candidates.Select(r=>r.AssetId).SequenceEqual(expectedMatches.Take(64)),"background rank or scope mismatch");
                        count=result.MatchCount;search=timer.Elapsed.TotalMilliseconds;
                    }
                    else
                    {
                        try{_ =snapshot.Search(1,1,new(0,0,0,64));throw new InvalidDataException("Empty query accepted");}
                        catch(InvalidOperationException ex)when(ex.Message.Contains("unavailable or stale",StringComparison.Ordinal)){}
                    }
                    using var proc=Process.GetCurrentProcess();results.Add((n,scope,coverage,onePass?"combined_count":"baseline",rep,extra,load,search,count,proc.WorkingSet64,allocatedBytes,analyzed));
                }
            }
            await Compare("full",scope,(scope+1)/2,expected);
            if(n==400000&&scope==400000)
            {
                // Keep the query and every known alternate match, plus a modest
                // opaque subset: source roster coverage is intentionally incomplete.
                using(var del=c.CreateCommand())
                {del.CommandText="DELETE FROM asset_similarity_background_signature WHERE asset_id<>1 AND asset_id%10<>0 AND asset_id%202<>0";del.ExecuteNonQuery();}
                int remaining=Enumerable.Range(1,scope).Count(i=>i==1||i%10==0||i%202==0);
                await Compare("partial",remaining,1,expected);
                using(var del=c.CreateCommand())
                {del.CommandText="DELETE FROM asset_similarity_background_signature";del.ExecuteNonQuery();}
                await Compare("empty",0,0,Array.Empty<long>());
                Require((await repo.LoadSimilaritySnapshotAsync(lib.Id)).GetEvidence()==primary,"primary changed on separate cache removal");
            }
        }
    }
    finally{LibraryDatabase.ClearPools();Directory.Delete(root,true);}
}
using var outFile=new FileStream(args[0],FileMode.CreateNew,FileAccess.Write);using var writer=new Utf8JsonWriter(outFile,new JsonWriterOptions{Indented=true});
writer.WriteStartObject();writer.WriteBoolean("synthetic_rows_only",true);writer.WriteBoolean("physical_qualified",false);
writer.WriteStartArray("measurements");
foreach(var r in results){writer.WriteStartObject();writer.WriteNumber("catalog",r.Catalog);writer.WriteNumber("scope",r.Scope);writer.WriteString("coverage",r.Coverage);writer.WriteString("mode",r.Mode);writer.WriteNumber("iteration",r.Iteration);writer.WriteNumber("extra_db_bytes",r.Bytes);writer.WriteNumber("load_ms",r.Load);writer.WriteNumber("search_ms",r.Search);writer.WriteNumber("count",r.Count);writer.WriteNumber("working_set_bytes",r.Rss);writer.WriteNumber("allocated_load_bytes",r.Allocated);writer.WriteNumber("analyzed",r.Analyzed);writer.WriteEndObject();}
writer.WriteEndArray();writer.WriteEndObject();writer.Flush();
Console.WriteLine("BACKGROUND AGGREGATE AB: 36 scoped snapshots and exact rank/coverage; synthetic catalog only");
