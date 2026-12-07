using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Lumine.App;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

// Diagnostic schema only. No migration of product catalog; no source payload
// or raw workflow in this isolated DB. Stage ordinal is not a graph node ID.
internal static partial class GenerationSearchContractSmoke
{
    private static int SqlTruth(Truth t)=>t switch {Truth.False=>0,Truth.Unknown=>1,_=>2};
    private static void Execute(SqliteConnection c,SqliteTransaction? tx,string sql,params object[] values)
    {
        using var cmd=c.CreateCommand();
        cmd.Transaction=tx;cmd.CommandText=sql;
        for(int i=0;i<values.Length;i++)cmd.Parameters.AddWithValue("$p"+i,values[i]);
        cmd.ExecuteNonQuery();
    }
    private static void CreateProjection(SqliteConnection c,bool compact=false)
    {
        Execute(c,null,"""
            CREATE TABLE search_doc(
              asset_id INTEGER PRIMARY KEY, family INTEGER NOT NULL, status INTEGER NOT NULL,
              version_ok INTEGER NOT NULL, eligible INTEGER NOT NULL);
            CREATE TABLE search_stage(
              asset_id INTEGER NOT NULL, ordinal INTEGER NOT NULL,
              associated INTEGER NOT NULL, complete INTEGER NOT NULL,
              PRIMARY KEY(asset_id,ordinal)) WITHOUT ROWID;
            """);
        if(compact){CreateCompactValues(c);return;}
        Execute(c,null,"""
            CREATE TABLE search_value(
              id INTEGER PRIMARY KEY, asset_id INTEGER NOT NULL, ordinal INTEGER NOT NULL, field INTEGER NOT NULL,
              role TEXT NOT NULL, value TEXT NOT NULL);
            CREATE INDEX search_value_stage ON search_value(asset_id,ordinal,field,role,value);
            CREATE INDEX search_value_exact ON search_value(field,value,asset_id,ordinal,role);
            """);
    }
    private static void InsertProjection(SqliteConnection c,SqliteTransaction tx,MetadataDocument d,bool compact=false)
    {
        bool version=d.ContractVersion==GenerationMetadataVersions.ContractVersion&&
            d.ParserVersion==GenerationMetadataVersions.ParserVersion;
        bool eligible=d.Status is MetadataStatus.Recognized or MetadataStatus.Partial;
        Execute(c,tx,"INSERT INTO search_doc VALUES($p0,$p1,$p2,$p3,$p4)",
            d.Source.AssetId,(int)d.Family,(int)d.Status,version?1:0,eligible?1:0);
        if(!version||!eligible)return;
        for(int i=0;i<d.Stages.Count;i++)
        {
            var s=d.Stages[i];
            bool associated=s.Scope!=ProjectionScope.Unassociated;
            bool complete=associated&&d.Status==MetadataStatus.Recognized&&d.Issues.Count==0&&s.Issues.Count==0;
            Execute(c,tx,"INSERT INTO search_stage VALUES($p0,$p1,$p2,$p3)",
                d.Source.AssetId,i,associated?1:0,complete?1:0);
            void Value(Field field,string role,string value)
            {
                string key=Key(value);
                if(compact)
                {
                    Execute(c,tx,"INSERT INTO search_term(value) VALUES($p0) ON CONFLICT(value) DO NOTHING;",key);
                    Execute(c,tx,"INSERT INTO compact_value(asset_id,ordinal,field,role,term_id) SELECT $p0,$p1,$p2,$p3,id FROM search_term WHERE value=$p4;",
                        d.Source.AssetId,i,(int)field,role,key);
                }
                else Execute(c,tx,
                    "INSERT INTO search_value(asset_id,ordinal,field,role,value) VALUES($p0,$p1,$p2,$p3,$p4)",
                    d.Source.AssetId,i,(int)field,role,key);
            }
            foreach(var p in s.Prompts)
            {
                if(p.CharacterIndex is not null)continue;
                if(p.Role=="positive")Value(Field.Positive,"",p.Text);
                else if(p.Role=="negative")Value(Field.Negative,"",p.Text);
            }
            foreach(var m in s.Models)Value(Field.Model,m.Role,m.Name);
            foreach(var l in s.Loras)Value(Field.Lora,l.Role,l.Name);
            if(s.SeedDecimal is { } seed)Value(Field.Seed,"",seed);
        }
    }
    private enum SearchPlan { Correlated, ValueCandidates, TrigramCandidates }
    // Diagnostic only. Stable INTEGER PRIMARY KEY survives VACUUM.
    // Contentless delete requires the exact original indexed value.
    private static void BuildTrigram(SqliteConnection c)
    {
        Execute(c,null,"""
            CREATE VIRTUAL TABLE search_text USING fts5(value, content='', tokenize='trigram case_sensitive 1');
            CREATE TABLE search_text_unindexed(id INTEGER PRIMARY KEY);
            """);
        using var tx=c.BeginTransaction();
        Execute(c,tx,"INSERT INTO search_text(rowid,value) SELECT rowid,value FROM search_value WHERE instr(value,char(0))=0;");
        // Do not assume the tokenizer preserves strings with embedded NUL.
        Execute(c,tx,"INSERT INTO search_text_unindexed SELECT rowid FROM search_value WHERE instr(value,char(0))>0;");
        Execute(c,tx,"""
            CREATE TRIGGER search_text_insert AFTER INSERT ON search_value BEGIN
                INSERT INTO search_text(rowid,value)
                    SELECT new.id,new.value WHERE instr(new.value,char(0))=0;
                INSERT INTO search_text_unindexed SELECT new.id WHERE instr(new.value,char(0))>0;
            END;
            CREATE TRIGGER search_text_delete BEFORE DELETE ON search_value BEGIN
                INSERT INTO search_text(search_text,rowid,value)
                    SELECT 'delete',old.id,old.value WHERE instr(old.value,char(0))=0;
                DELETE FROM search_text_unindexed WHERE id=old.id;
            END;
            CREATE TRIGGER search_text_update AFTER UPDATE OF id,value ON search_value BEGIN
                INSERT INTO search_text(search_text,rowid,value)
                    SELECT 'delete',old.id,old.value WHERE instr(old.value,char(0))=0;
                DELETE FROM search_text_unindexed WHERE id=old.id;
                INSERT INTO search_text(rowid,value)
                    SELECT new.id,new.value WHERE instr(new.value,char(0))=0;
                INSERT INTO search_text_unindexed SELECT new.id WHERE instr(new.value,char(0))>0;
            END;
            """);
        tx.Commit();
    }
    private static void DropTrigram(SqliteConnection c)=>
        Execute(c,null,"DROP TRIGGER search_text_insert; DROP TRIGGER search_text_delete; DROP TRIGGER search_text_update; DROP TABLE search_text; DROP TABLE search_text_unindexed;");
    private static bool AtLeastThreeRunes(string text)
    {
        int count=0;
        foreach(var rune in text.EnumerateRunes())if(++count==3)return true;
        return false;
    }
    private static SqliteCommand BuildSearchCommand(SqliteConnection c,Query q,bool truthOnly=false,
        SearchPlan plan=SearchPlan.Correlated,long? currentLibrary=null,
        long afterId=0,long throughId=long.MaxValue,int? pageSize=null,bool compact=false,bool catalogCorrelated=false)
    {
        Validate(q);
        if(compact&&plan==SearchPlan.TrigramCandidates)throw new ArgumentException("Compact candidate has no trigram index.");
        string valueTable=compact?"compact_value":"search_value";
        // A broad first-page query must not materialize every matching
        // dictionary ID before testing the first observation. Verify a literal
        // by its term PK; only candidate enumeration scans distinct strings.
        string MatchValue(Term t,string parameter,bool anchor=false)=>compact
            ?(t.Match==Match.Exact
                ?"v.term_id=(SELECT id FROM search_term WHERE value="+parameter+")"
                :anchor
                    ?"v.term_id IN (SELECT id FROM search_term WHERE instr(value,"+parameter+")>0)"
                    :"EXISTS(SELECT 1 FROM search_term t WHERE t.id=v.term_id AND instr(t.value,"+parameter+")>0)")
            :(t.Match==Match.Exact?"v.value="+parameter:"instr(v.value,"+parameter+")>0");
        if(afterId<0||throughId<afterId||(pageSize is not null&&(pageSize.Value<1||pageSize.Value>128)))
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        var cmd=c.CreateCommand();
        int n=0;
        string Param(object value)
        {
            string key="$q"+n++;
            cmd.Parameters.AddWithValue(key,value);
            return key;
        }
        string Reduce(string op,IEnumerable<string> args)
        {
            var a=args.ToArray();
            return a.Length==1?a[0]:op+"("+string.Join(",",a)+")";
        }
        string Stages=q.IncludeUnassociated?"s.asset_id=d.asset_id":"s.asset_id=d.asset_id AND s.associated=1";
        string Across(string expression)=>"(SELECT COALESCE(MAX("+expression+"),1) FROM search_stage s WHERE "+Stages+")";
        string ObserveTerm(Term t)
        {
            string field=Param((int)t.Field), value=Param(Key(t.Value));
            string where="v.asset_id=s.asset_id AND v.ordinal=s.ordinal AND v.field="+field;
            if(t.Role is not null)where+=" AND v.role="+Param(t.Role);
            string match=MatchValue(t,value);
            return "(CASE WHEN EXISTS(SELECT 1 FROM "+valueTable+" v WHERE "+where+" AND "+match+
                ") THEN 2 WHEN s.complete=1 AND EXISTS(SELECT 1 FROM "+valueTable+" v WHERE "+where+
                ") THEN 0 ELSE 1 END)";
        }
        string Apply(string expression,Term t)=>t.Exclude?"(2-"+expression+")":expression;
        string groups=q.SameStage
            ?Across(Reduce("MAX",q.Alternatives.Select(g=>Reduce("MIN",g.Select(t=>Apply(ObserveTerm(t),t))))))
            :Reduce("MAX",q.Alternatives.Select(g=>Reduce("MIN",g.Select(t=>Apply(Across(ObserveTerm(t)),t)))));
        var filters=new List<string>();
        if(q.Family is { } family)filters.Add("d.family<>"+Param((int)family));
        if(q.Status is { } status)filters.Add("d.status<>"+Param((int)status));
        string truth="CASE WHEN d.version_ok=0 THEN 1 "+
            (filters.Count==0?"":"WHEN "+string.Join(" OR ",filters)+" THEN 0 ")+
            "WHEN d.eligible=0 THEN 1 ELSE "+groups+" END";
        // A TRUE AND group necessarily contains a TRUE positive term, if
        // present. OR requires candidates from EVERY group; pure exclusion
        // groups cannot be narrowed this way. Always retain exact truth checks.
        string range="";
        string candidateRange="";
        string tail="";
        if(!truthOnly&&pageSize is { } limit)
        {
            string after=Param(afterId),through=Param(throughId);
            range="d.asset_id>"+after+" AND d.asset_id<="+through+" AND ";
            candidateRange=" AND v.asset_id>"+after+" AND v.asset_id<="+through;
            tail=" LIMIT "+Param(limit);
        }
        string candidates="";
        if(!truthOnly&&plan!=SearchPlan.Correlated)
        {
            var anchors=q.Alternatives.Select(g=>g.FirstOrDefault(t=>!t.Exclude&&t.Match==Match.Exact)
                ??g.FirstOrDefault(t=>!t.Exclude)).ToArray();
            if(anchors.All(t=>t is not null))
            {
                var selects=new List<string>();
                foreach(var t in anchors)
                {
                    if(t is null)throw new InvalidOperationException();
                    string key=Key(t.Value), field=Param((int)t.Field), value=Param(key);
                    string role=t.Role is null?"":" AND v.role="+Param(t.Role);
                    string condition="v.field="+field+role+candidateRange;
                    if(compact||t.Match==Match.Exact)
                        selects.Add("SELECT v.asset_id FROM "+valueTable+" v WHERE "+condition+" AND "+MatchValue(t,value,anchor:true));
                    else if(plan==SearchPlan.TrigramCandidates&&AtLeastThreeRunes(key))
                    {
                        // FTS query is a quoted literal phrase, never user grammar.
                        string phrase=Param("\""+key.Replace("\"","\"\"")+"\"");
                        selects.Add("SELECT v.asset_id FROM search_text CROSS JOIN search_value v ON v.id=search_text.rowid WHERE search_text MATCH "+phrase+
                            " AND "+condition+" AND instr(v.value,"+value+")>0");
                        selects.Add("SELECT v.asset_id FROM search_text_unindexed u CROSS JOIN search_value v ON v.id=u.id WHERE "+
                            condition+" AND instr(v.value,"+value+")>0");
                    }
                    else // 1/2 Unicode scalar values cannot be found by trigram MATCH.
                        selects.Add("SELECT v.asset_id FROM search_value v WHERE "+condition+" AND instr(v.value,"+value+")>0");
                }
                candidates="d.asset_id IN ("+string.Join(" UNION ",selects)+") AND ";
            }
        }
        string current=currentLibrary is { } library
            ?"EXISTS(SELECT 1 FROM search_stamp p WHERE p.asset_id=d.asset_id AND p.library_id="+Param(library)+
                " AND p.contract_version="+Param(GenerationMetadataVersions.ContractVersion)+
                " AND p.parser_version="+Param(GenerationMetadataVersions.ParserVersion)+
                " AND "+CurrentEnvelopeSql+") AND ":"";
        if(catalogCorrelated)current="d.asset_id=a.id AND "+current;
        cmd.CommandText=truthOnly?"SELECT "+truth+" FROM search_doc d":
            "SELECT d.asset_id FROM search_doc d WHERE "+range+current+candidates+"("+truth+")=2 ORDER BY d.asset_id"+tail;
        return cmd;
    }
    internal static async Task ComparePersistedAsync(LibraryRepository repo,LibraryDatabase db,Process process,string root,
        long libraryId,int count,Func<int,string> relative,CancellationToken token,bool compactOnly=false)
    {
        string path=Path.Combine(root,"search-829.sqlite");
        using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString());
        c.Open();
        Execute(c,null,"PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA wal_autocheckpoint=1000;");
        CreateProjection(c);
        string compactPath=Path.Combine(root,"search-829-compact.sqlite");
        using var compactDb=compactOnly?new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=compactPath,Pooling=false}.ToString()):null;
        if(compactDb is not null)
        {
            compactDb.Open();
            Execute(compactDb,null,"PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA wal_autocheckpoint=1000;");
            CreateProjection(compactDb,compact:true);
        }
        Query Q(params Term[] terms)=>new([terms]);
        Term seed=new(Field.Seed,"18446744073709551615"), model=new(Field.Model,"test.safetensors");
        var queries=new (string Name,Query Q)[]
        {
            ("seed",Q(seed)),("model",Q(model)),("role_model",Q(model with {Role="model"})),
            ("japanese1",Q(new Term(Field.Positive,"日",Match.Contains))),
            ("japanese2",Q(new Term(Field.Positive,"日本",Match.Contains))),
            ("japanese3",Q(new Term(Field.Positive,"日本語",Match.Contains))),
            ("text3",Q(new Term(Field.Negative,"blu",Match.Contains))),
            ("text_nohit",Q(new Term(Field.Positive,"absent-829",Match.Contains))),
            ("negative",Q(new Term(Field.Negative,"blur"))),
            ("seed_model",Q(seed,model)),("asset_seed_model",Q(seed,model) with {SameStage=false}),
            ("exclude",Q(new Term(Field.Positive,"absent-829",Match.Contains,Exclude:true))),
            ("or",new Query([[model],[new Term(Field.Negative,"blur")]])),
            ("nohit",Q(new Term(Field.Lora,"absent-829")))
        };
        var expected=queries.Select(_=>new List<long>()).ToArray();
        var coordinator=new GenerationMetadataCoordinator(repo);
        var resources=new Resources(process,path);
        var wall=Stopwatch.StartNew();
        double decode=0,oracle=0,insert=0,commit=0,compactInsert=0,compactCommit=0;
        var inlineBatches=new List<double>();
        var compactBatches=new List<double>();
        var compactResources=compactDb is null?null:new Resources(process,compactPath);
        long lastId=0;
        for(int start=0;start<count;start+=128)
        {
            token.ThrowIfCancellationRequested();
            using var tx=c.BeginTransaction();
            using var compactTx=compactDb?.BeginTransaction();
            double inlineBatch=0,compactBatch=0;
            bool compactFirst=(start/128)%2==1;
            for(int i=start;i<Math.Min(start+128,count);i++)
            {
                token.ThrowIfCancellationRequested();
                long tick=Stopwatch.GetTimestamp();
                var result=await coordinator.LoadAsync(libraryId,relative(i),token);
                var doc=result.Document;
                decode+=Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                if(result.Status!=GenerationMetadataLoadStatus.Cached||result.MetadataBytesRead!=0||doc is null||
                    doc.Source.AssetId<=lastId)throw new InvalidOperationException("actual cached ordered document required");
                lastId=doc.Source.AssetId;
                tick=Stopwatch.GetTimestamp();
                for(int q=0;q<queries.Length;q++)
                    if(Evaluate(doc,queries[q].Q)==Truth.True)expected[q].Add(lastId);
                oracle+=Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                void Inline()
                {
                    long began=Stopwatch.GetTimestamp();InsertProjection(c,tx,doc);
                    double ms=Stopwatch.GetElapsedTime(began).TotalMilliseconds;insert+=ms;inlineBatch+=ms;
                }
                void Compact()
                {
                    if(compactDb is null||compactTx is null)return;
                    long began=Stopwatch.GetTimestamp();InsertProjection(compactDb,compactTx,doc,compact:true);
                    double ms=Stopwatch.GetElapsedTime(began).TotalMilliseconds;compactInsert+=ms;compactBatch+=ms;
                }
                if(compactFirst){Compact();Inline();}else{Inline();Compact();}
            }
            token.ThrowIfCancellationRequested();
            void CommitInline()
            {
                long began=Stopwatch.GetTimestamp();tx.Commit();
                double ms=Stopwatch.GetElapsedTime(began).TotalMilliseconds;commit+=ms;inlineBatch+=ms;
            }
            void CommitCompact()
            {
                if(compactTx is null)return;
                long began=Stopwatch.GetTimestamp();compactTx.Commit();
                double ms=Stopwatch.GetElapsedTime(began).TotalMilliseconds;compactCommit+=ms;compactBatch+=ms;
            }
            if(compactFirst){CommitCompact();CommitInline();}else{CommitInline();CommitCompact();}
            if(compactDb is not null){inlineBatches.Add(inlineBatch);compactBatches.Add(compactBatch);}
            if(start%4096==0){resources.Sample();compactResources?.Sample();}
        }
        wall.Stop();resources.Sample();resources.Print("829_projection_build",wall.Elapsed.TotalMilliseconds);
        Execute(c,null,"PRAGMA wal_checkpoint(TRUNCATE);");
        Console.WriteLine($"[metadata-829-build] count={count} decode_ms={decode:F3} oracle_ms={oracle:F3} insert_ms={insert:F3} commit_ms={commit:F3} db_bytes={new FileInfo(path).Length}");
        long normalizedBytes=new FileInfo(path).Length;
        if(compactDb is not null)
        {
            compactResources!.Print("829_paired_direct_build",wall.Elapsed.TotalMilliseconds);
            Execute(compactDb,null,"PRAGMA wal_checkpoint(TRUNCATE);");
            inlineBatches.Sort();compactBatches.Sort();
            Console.WriteLine($"[metadata-829-direct] count={count} inline_insert_ms={insert:F3} inline_commit_ms={commit:F3} compact_insert_ms={compactInsert:F3} compact_commit_ms={compactCommit:F3} inline_batch_p50_ms={inlineBatches[(inlineBatches.Count-1)/2]:F3} inline_batch_max_ms={inlineBatches[^1]:F3} compact_batch_p50_ms={compactBatches[(compactBatches.Count-1)/2]:F3} compact_batch_max_ms={compactBatches[^1]:F3} shared_decode_ms={decode:F3}");
            CompareCompact(c,compactDb,path,compactPath,count,lastId,queries,expected,normalizedBytes,token);
            await CompareGuardedCatalogAsync(db,repo,process,compactPath,libraryId,count,lastId,relative,queries,expected,token);
            return;
        }
        MeasureValueUpdates(c,process,path,false,"baseline_a",token);
        var indexWall=Stopwatch.StartNew();
        BuildTrigram(c);
        indexWall.Stop();resources.Sample();resources.Print("829_trigram_build",indexWall.Elapsed.TotalMilliseconds);
        Execute(c,null,"PRAGMA wal_checkpoint(TRUNCATE);");
        Console.WriteLine($"[metadata-829-trigram] build_ms={indexWall.Elapsed.TotalMilliseconds:F3} db_bytes={new FileInfo(path).Length} growth_bytes={new FileInfo(path).Length-normalizedBytes}");
        // Alternate order per query so one plan is not always measured cold.
        for(int i=0;i<queries.Length;i++)
        foreach(var mode in (i%2==0?new[]{SearchPlan.Correlated,SearchPlan.ValueCandidates,SearchPlan.TrigramCandidates}:
            new[]{SearchPlan.TrigramCandidates,SearchPlan.ValueCandidates,SearchPlan.Correlated}))
        {
            token.ThrowIfCancellationRequested();
            var (name,query)=queries[i];
            using var plan=BuildSearchCommand(c,query,plan:mode);
            plan.CommandText="EXPLAIN QUERY PLAN "+plan.CommandText;
            using(var reader=plan.ExecuteReader())
                while(reader.Read())Console.WriteLine($"[metadata-829-plan] mode={mode} query={name} {reader.GetString(3)}");
            var samples=new double[5];
            for(int trial=0;trial<samples.Length;trial++)
            {
                using var command=BuildSearchCommand(c,query,plan:mode);
                long began=Stopwatch.GetTimestamp();int n=0;
                using(var reader=command.ExecuteReader())
                    while(reader.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        if(n>=expected[i].Count||reader.GetInt64(0)!=expected[i][n++])
                            throw new InvalidOperationException("ordered projection parity "+name);
                    }
                samples[trial]=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                if(n!=expected[i].Count)throw new InvalidOperationException("missing projection match "+name);
            }
            Array.Sort(samples);
            Console.WriteLine($"[metadata-829-query] mode={mode} query={name} matches={expected[i].Count} n={samples.Length} p50_ms={samples[2]:F3} p95_ms={samples[^1]:F3} p99_ms={samples[^1]:F3} max_ms={samples[^1]:F3} exact=true");
            // First useful page and continued keyset retrieval must not be
            // inferred from full-result enumeration. Bound returned rows only.
            foreach(int start in new[]{0,Math.Min(64,expected[i].Count),Math.Max(0,expected[i].Count-64)}.Distinct())
            {
                long after=start==0?0:expected[i][start-1];
                var page=expected[i].Skip(start).Take(64).ToArray();
                var timings=new double[5];
                for(int trial=0;trial<timings.Length;trial++)
                {
                    using var command=BuildSearchCommand(c,query,plan:mode,afterId:after,throughId:lastId,pageSize:64);
                    long began=Stopwatch.GetTimestamp();int n=0;
                    using(var reader=command.ExecuteReader())
                        while(reader.Read())
                        {
                            if(n>=page.Length||reader.GetInt64(0)!=page[n++])
                                throw new InvalidOperationException("829 keyset ordered parity "+name);
                        }
                    timings[trial]=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                    if(n!=page.Length)throw new InvalidOperationException("829 missing keyset row "+name);
                }
                Array.Sort(timings);
                Console.WriteLine($"[metadata-829-page64] mode={mode} query={name} offset={start} rows={page.Length} n=5 p50_ms={timings[2]:F3} max_ms={timings[^1]:F3} exact=true");
            }
            using(var empty=BuildSearchCommand(c,query,plan:mode,afterId:lastId,throughId:lastId,pageSize:64))
            using(var reader=empty.ExecuteReader())
                if(reader.Read())throw new InvalidOperationException("829 keyset horizon exceeded");
            using(var limited=BuildSearchCommand(c,query,plan:mode,throughId:Math.Max(0,lastId-1),pageSize:64))
            using(var reader=limited.ExecuteReader())
            {
                var bounded=expected[i].Where(id=>id<lastId).Take(64).ToArray();
                int n=0;
                while(reader.Read())
                    if(n>=bounded.Length||reader.GetInt64(0)!=bounded[n++])
                        throw new InvalidOperationException("829 keyset truncated horizon mismatch");
                if(n!=bounded.Length)throw new InvalidOperationException("829 keyset truncated horizon count");
            }
        }
        MeasureValueUpdates(c,process,path,true,"indexed_a",token);
        MeasureValueUpdates(c,process,path,true,"indexed_b",token);
        DropTrigram(c);
        MeasureValueUpdates(c,process,path,false,"baseline_b",token);
        Console.WriteLine($"[metadata-829-projection] PASS count={count} queries={queries.Length} modes=3 ordered parity against actual persisted compressed documents");
    }
}
