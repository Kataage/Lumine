using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Lumine.Core.Similarity;
using Lumine.Library;
using Microsoft.Data.Sqlite;

CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
string runtimeMode=System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported?"jit":"nativeaot";
Console.WriteLine($"[similarity-843-scale] mode={runtimeMode} os={(OperatingSystem.IsWindows()?"windows":OperatingSystem.IsLinux()?"linux":"other")} arch={System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
var cases=new List<(string Label,int Scope,int Catalog,int Layout)>();
if(args is ["--sparse"])
{
    cases.AddRange([
        ("scope-first-1pct",4000,400000,0), ("scope-last-1pct",4000,400000,1),
        ("alternating-1pct",4000,400000,2), ("alternating-2.5pct",10000,400000,2),
        ("alternating-25pct",100000,400000,2)
    ]);
}
else
{
    int[] sizes=args.Length==0?[4000,10000,100000,400000]:args.Select(int.Parse).ToArray();
    if(sizes.Any(n=>n is not (4000 or 10000 or 100000 or 400000)))
        throw new ArgumentException("Use --sparse or supply supported dense catalog sizes.",nameof(args));
    cases.AddRange(sizes.Select(n=>("dense",n,n+32,0)));
}
// Nothing touches an existing collection. Synthetic seed SQL supplies known
// descriptor bytes; the measured snapshot/ranking/evidence are product APIs.
foreach(var (label,n,allRows,layout) in cases)
{
    string root=Path.Combine(Path.GetTempPath(),"lumine-real-snapshot-"+Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        string path=Path.Combine(root,"test.db");
        var db=new LibraryDatabase(path); await db.InitializeAsync();
        var repo=new LibraryRepository(db);
        Directory.CreateDirectory(Path.Combine(root,"test"));Directory.CreateDirectory(Path.Combine(root,"other"));
        var library=await repo.RegisterLibraryAsync("real query probe",Path.Combine(root,"test"));
        var other=await repo.RegisterLibraryAsync("scope isolation",Path.Combine(root,"other"));
        ulong Key(long i)
        {
            if(i<2)return 0;
            if(i<=21)return 1UL<<((int)i-2);
            ulong x=unchecked((ulong)i*0x9e3779b97f4a7c15UL);
            x=(x^(x>>30))*0xbf58476d1ce4e5b9UL;
            x=(x^(x>>27))*0x94d049bb133111ebUL;
            x^=x>>31;
            return i%4==0?x&65535:x;
        }
        ulong Key63(long i)=>Key(i)&0x7fffffffffffffffUL;
        long ScopeAssetId(int logicalId)=>layout switch
        {
            0=>logicalId,
            1=>allRows-n+logicalId,
            2=>(long)logicalId*(allRows/n),
            _=>throw new InvalidOperationException("Unknown synthetic layout.")
        };
        var seed=Stopwatch.StartNew();
        await using(var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString()))
        {
            await c.OpenAsync();
            using var tx=c.BeginTransaction();
            using var asset=c.CreateCommand();asset.Transaction=tx;
            using var tech=c.CreateCommand();tech.Transaction=tx;
            using var sig=c.CreateCommand();sig.Transaction=tx;
            using var bg=c.CreateCommand();bg.Transaction=tx;
            asset.CommandText="""
                INSERT INTO assets(id,library_id,relative_path,relative_path_key,file_name,extension,file_size,
                  modified_at_utc_ticks,source_revision,created_at_utc_ticks,updated_at_utc_ticks)
                VALUES($id,$lib,$name,$name,$name,'.png',64,638000000000000000,1,1,1);
                """;
            tech.CommandText="""
                INSERT INTO asset_technical_metadata(asset_id,source_revision,source_identity,raw_width,raw_height,has_alpha,updated_at_utc_ticks)
                VALUES($id,1,'ntfs-usn:00000000:12345678',64,64,0,1);
                """;
            sig.CommandText="""
                INSERT INTO asset_similarity_signature(asset_id,source_revision,source_size,source_modified_utc_ticks,source_identity,
                  descriptor_version,status,fingerprint)
                VALUES($id,1,64,638000000000000000,'ntfs-usn:00000000:12345678',1,1,$key);
                """;
            bg.CommandText="""
                INSERT INTO asset_similarity_background_signature(asset_id,source_revision,source_size,
                  source_modified_utc_ticks,source_identity,primary_descriptor_version,background_descriptor_version,
                  primary_fingerprint,status,fingerprint)
                VALUES($id,1,64,638000000000000000,'ntfs-usn:00000000:12345678',1,1,$primary,$status,$alternate);
                """;
            var bi=bg.Parameters.Add("$id",SqliteType.Integer);
            var bp=bg.Parameters.Add("$primary",SqliteType.Blob);
            var bs=bg.Parameters.Add("$status",SqliteType.Integer);
            var ba=bg.Parameters.Add("$alternate",SqliteType.Blob);
            bg.Prepare();
            var zeroAlternate=new byte[48];
            bool foreignBackgroundSeeded=false;
            var ai=asset.Parameters.Add("$id",SqliteType.Integer);
            var al=asset.Parameters.Add("$lib",SqliteType.Integer);
            var an=asset.Parameters.Add("$name",SqliteType.Text);
            var ti=tech.Parameters.Add("$id",SqliteType.Integer);
            var si=sig.Parameters.Add("$id",SqliteType.Integer);
            var sk=sig.Parameters.Add("$key",SqliteType.Blob);
            asset.Prepare();tech.Prepare();sig.Prepare();
            var blob=new byte[48];
            for(long i=1;i<=allRows;i++)
            {
                ai.Value=ti.Value=si.Value=i;
                long logicalId=layout switch
                {
                    0=>i<=n?i:0,
                    1=>i>allRows-n?i-(allRows-n):0,
                    2=>i%(allRows/n)==0?i/(allRows/n):0,
                    _=>throw new InvalidOperationException("Unknown synthetic layout.")
                };
                al.Value=logicalId!=0?library.Id:other.Id;
                an.Value=i.ToString(CultureInfo.InvariantCulture)+".png";
                BinaryPrimitives.WriteUInt64LittleEndian(blob,logicalId!=0?Key(logicalId):0);
                BinaryPrimitives.WriteUInt64LittleEndian(blob.AsSpan(8),logicalId!=0?Key63(logicalId):0);
                sk.Value=blob;
                asset.ExecuteNonQuery();tech.ExecuteNonQuery();sig.ExecuteNonQuery();
                if((logicalId!=0&&logicalId%5!=0)||(logicalId==0&&!foreignBackgroundSeeded))
                {
                    bi.Value=i;bp.Value=blob;
                    bool transparent=logicalId!=0&&logicalId%2==0;
                    bs.Value=transparent?2:1;
                    ba.Value=transparent?zeroAlternate:DBNull.Value;
                    bg.ExecuteNonQuery();
                    if(logicalId==0)foreignBackgroundSeeded=true;
                }
            }
            tx.Commit();
        }
        seed.Stop();
        Console.WriteLine($"seed layout={label} scoped={n} catalog={allRows} ms={seed.Elapsed.TotalMilliseconds:F1}");
        var oracle=Enumerable.Range(2,n-1).Select(i=>(Id:ScopeAssetId(i),D:BitOperations.PopCount(Key(i))))
            .Where(x=>x.D<=3).OrderBy(x=>x.D).ThenBy(x=>x.Id).ToArray();
        const int geometryRadius=3;
        var geometryKeys=new ulong[]{0,1,3,7,15,31,63,127,255,511,1023,2047,4095,8191,16383,32767,65535};
        var variants=geometryKeys.Select(k=>new SimilarityFingerprint(0,k,0,0,0,0)).ToArray();
        var geometryOracle=new List<(long AssetId,int Distance,int Hypothesis)>();
        for(int i=2;i<=n;i++)
        {
            int best=64,hypothesis=-1;
            for(int j=0;j<geometryKeys.Length;j++)
            {
                int d=BitOperations.PopCount(Key63(i)^geometryKeys[j]);
                if(d<best){best=d;hypothesis=j;}
            }
            if(best<=geometryRadius)geometryOracle.Add((ScopeAssetId(i),best,hypothesis));
        }
        var topGeometry=geometryOracle.OrderBy(x=>x.Distance).ThenBy(x=>x.Hypothesis)
            .ThenBy(x=>x.AssetId).Take(64).ToArray();
        var backgroundExpected=Enumerable.Range(2,n-1).Where(i=>i%5!=0&&i%2==0&&Key(i)!=0)
            .Select(ScopeAssetId).ToArray();
        int analyzed=n-n/5;
        int transparentCount=Enumerable.Range(1,n).Count(i=>i%5!=0&&i%2==0);
        for(int iteration=0;iteration<2;iteration++)
        {
            var t=Stopwatch.StartNew();
            var snapshot=await repo.LoadSimilaritySnapshotAsync(library.Id);
            double load=t.Elapsed.TotalMilliseconds;
            if(snapshot.Ready!=n||snapshot.TotalAssets!=n)throw new InvalidDataException("Scope or coverage differs from fixture.");
            t.Restart();var result=snapshot.Search(ScopeAssetId(1),new(3,null,null,64));
            double search=t.Elapsed.TotalMilliseconds;
            if(result.MatchCount!=oracle.Length||!result.Candidates.Select(x=>x.AssetId).SequenceEqual(oracle.Take(64).Select(x=>x.Id)))
                throw new InvalidDataException("Result count or top 64 differs from the oracle.");
            t.Restart();
            var geo=snapshot.SearchGeometry(ScopeAssetId(1),1,variants,new(geometryRadius,null,64));
            double geometry=t.Elapsed.TotalMilliseconds;
            if(geo.MatchCount!=geometryOracle.Count||!geo.Candidates.Select(x=>(x.AssetId,x.P63Distance,x.HypothesisId))
                    .SequenceEqual(topGeometry))
                throw new InvalidDataException("Geometry count, distance, hypothesis or top 64 differs from the oracle.");
            t.Restart();var evidence=snapshot.GetEvidence();double hash=t.Elapsed.TotalMilliseconds;
            if(evidence.Ready!=n||evidence.ReadyRowsSha256.Length!=64)throw new InvalidDataException("Evidence has the wrong coverage or digest length.");
            using var proc=Process.GetCurrentProcess();
            Console.WriteLine($"layout={label} scoped={n} catalog={allRows} run={iteration+1} load_ms={load:F2} search_ms={search:F2} geometry_ms={geometry:F2} evidence_ms={hash:F2} hits={oracle.Length} geometry_hits={geometryOracle.Count} db_plus_wal_mb={(new FileInfo(path).Length+(File.Exists(path+"-wal")?new FileInfo(path+"-wal").Length:0))/1048576.0:F1} rss_mb={proc.WorkingSet64/1048576.0:F1}");
        }
        for(int iteration=0;iteration<2;iteration++)
        {
            var t=Stopwatch.StartNew();
            var background=await repo.LoadSimilarityBackgroundSnapshotAsync(library.Id);
            double load=t.Elapsed.TotalMilliseconds;
            if(background.PrimaryReady!=n||background.Analyzed!=analyzed||background.Transparent!=transparentCount||
                background.Opaque!=analyzed-transparentCount||background.Unknown!=n-analyzed)
                throw new InvalidDataException("Background scope or coverage differs from fixture.");
            var policy=new SimilarityQueryPolicy(0,null,null,64);
            t.Restart();var result=background.Search(ScopeAssetId(1),1,policy);
            double search=t.Elapsed.TotalMilliseconds;
            if(result.MatchCount!=backgroundExpected.Length||!result.Candidates.Select(c=>c.AssetId).SequenceEqual(backgroundExpected.Take(64))||
                result.Candidates.Any(c=>c.SourceRevision!=1||c.Distances!=new SimilarityDistances(0,0,0)||c.MatchedMetrics!=1||c.NormalizedRank!=0))
                throw new InvalidDataException("Background first result count, rank or evidence differs from oracle.");
            var next=background.Search(ScopeAssetId(1),1,policy, result.NextAfter);
            if(next.SkippedCount!=64||next.MatchCount!=backgroundExpected.Length||!next.Candidates.Select(c=>c.AssetId).SequenceEqual(backgroundExpected.Skip(64).Take(64)))
                throw new InvalidDataException("Background page oracle mismatch.");
            t.Restart();var evidence=background.GetEvidence();double hash=t.Elapsed.TotalMilliseconds;
            if(evidence.PrimaryReady!=n||evidence.Analyzed!=analyzed||evidence.RowsSha256.Length!=64)
                throw new InvalidDataException("Background evidence has wrong coverage or digest length.");
            using var proc=Process.GetCurrentProcess();
            Console.WriteLine($"background_layout={label} scoped={n} catalog={allRows} run={iteration+1} bg_load_ms={load:F2} bg_search_ms={search:F2} bg_evidence_ms={hash:F2} bg_hits={backgroundExpected.Length} bg_analyzed={analyzed} rss_mb={proc.WorkingSet64/1048576.0:F1}");
        }
    }
    finally{LibraryDatabase.ClearPools();Directory.Delete(root,true);}
}
Console.WriteLine("[similarity-843-blob-probe] PASS scoped primary/background snapshot, near/geometry/background ranks and cursor against independent oracles");
