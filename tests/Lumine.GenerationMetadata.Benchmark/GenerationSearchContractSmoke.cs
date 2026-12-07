using System.Globalization;
using System.Text;
using Lumine.Core.GenerationMetadata;

// Candidate reference semantics only: deliberately scans a single decoded document.
// Do not use this as a catalog search path. Typed projection rows must match it.
internal static partial class GenerationSearchContractSmoke
{
    private enum Truth { Unknown, False, True }
    private enum Field { Positive, Negative, Model, Lora, Seed }
    private enum Match { Exact, Contains }
    private sealed record Term(Field Field, string Value, Match Match=Match.Exact,
        string? Role=null, bool Exclude=false);
    private sealed record Query(IReadOnlyList<IReadOnlyList<Term>> Alternatives,
        bool SameStage=true, bool IncludeUnassociated=false, MetadataFamily? Family=null,
        MetadataStatus? Status=null);
    private static Truth Not(Truth x)=>x switch { Truth.True=>Truth.False,Truth.False=>Truth.True,_=>Truth.Unknown };
    private static Truth And(IEnumerable<Truth> xs)
    {
        bool unknown=false;
        foreach(var x in xs){if(x==Truth.False)return Truth.False;unknown|=x==Truth.Unknown;}
        return unknown?Truth.Unknown:Truth.True;
    }
    private static Truth Or(IEnumerable<Truth> xs)
    {
        bool unknown=false,any=false;
        foreach(var x in xs){any=true;if(x==Truth.True)return Truth.True;unknown|=x==Truth.Unknown;}
        return !any||unknown?Truth.Unknown:Truth.False;
    }
    // Literal names/paths remain distinct; no basename folding, NFKC, or inferred aliases.
    // Normalize canonically equivalent Unicode only; substring is ordinal, case sensitive.
    private static string Key(string value)=>value.Normalize(NormalizationForm.FormC);
    private static void Validate(Query q)
    {
        if(q.Alternatives.Count is <1 or >8 || q.Alternatives.Sum(x=>x.Count)>16)
            throw new ArgumentException("Query budget.");
        foreach(var group in q.Alternatives)
        {
            if(group.Count==0)throw new ArgumentException("Empty AND group.");
            foreach(var t in group)
            {
                if(!Enum.IsDefined(t.Field)||!Enum.IsDefined(t.Match)||
                    string.IsNullOrWhiteSpace(t.Value)||t.Value.Length>1024||t.Value.Contains('\0')||
                    (t.Role is not null&&(string.IsNullOrWhiteSpace(t.Role)||t.Role.Length>128||t.Role.Contains('\0'))) ||
                    (t.Role is not null&&t.Field is not (Field.Model or Field.Lora)))
                    throw new ArgumentException("Invalid typed term.");
                _=Key(t.Value);
                if(t.Field==Field.Seed&&(t.Match!=Match.Exact||
                    !ulong.TryParse(t.Value,NumberStyles.None,CultureInfo.InvariantCulture,out ulong n)||
                    n.ToString(CultureInfo.InvariantCulture)!=t.Value))
                    throw new ArgumentException("Seed must be canonical uint64 decimal.");
            }
        }
    }
    private static IEnumerable<string> Values(GenerationStage s,Term t)=>t.Field switch
    {
        Field.Positive=>s.Prompts.Where(p=>p.Role=="positive"&&p.CharacterIndex is null).Select(p=>p.Text),
        Field.Negative=>s.Prompts.Where(p=>p.Role=="negative"&&p.CharacterIndex is null).Select(p=>p.Text),
        Field.Model=>s.Models.Where(m=>t.Role is null||m.Role==t.Role).Select(m=>m.Name),
        Field.Lora=>s.Loras.Where(l=>t.Role is null||l.Role==t.Role).Select(l=>l.Name),
        Field.Seed=>s.SeedDecimal is { } seed?new[]{seed}:Array.Empty<string>(),
        _=>throw new ArgumentException("Invalid field.")
    };
    private static Truth Observe(MetadataDocument d,GenerationStage s,Term t)
    {
        string key=Key(t.Value);bool observed=false;
        foreach(var v in Values(s,t))
        {
            observed=true;
            string normalized=Key(v);
            if(t.Match==Match.Exact?normalized==key:normalized.Contains(key,StringComparison.Ordinal))
                return Truth.True;
        }
        // Only nonmatching *recorded values* in a recognized, issue-free projection
        // establish False. Missing/partial/unassociated fields never prove absence.
        return observed&&d.Status==MetadataStatus.Recognized&&d.Issues.Count==0&&s.Issues.Count==0&&
            s.Scope!=ProjectionScope.Unassociated?Truth.False:Truth.Unknown;
    }
    private static Truth Evaluate(MetadataDocument d,Query q)
    {
        Validate(q);
        if(d.ContractVersion!=GenerationMetadataVersions.ContractVersion||
            d.ParserVersion!=GenerationMetadataVersions.ParserVersion)return Truth.Unknown;
        if((q.Family is { } family&&d.Family!=family)||(q.Status is { } status&&d.Status!=status))return Truth.False;
        if(d.Status is not (MetadataStatus.Recognized or MetadataStatus.Partial))return Truth.Unknown;
        var stages=d.Stages.Where(s=>q.IncludeUnassociated||s.Scope!=ProjectionScope.Unassociated).ToArray();
        if(stages.Length==0)return Truth.Unknown;
        // Apply exclusion after existential reduction for asset-wide scope; never
        // let a nonmatching stage hide an observed matching stage.
        Truth Apply(Truth x,Term t)=>t.Exclude?Not(x):x;
        return q.SameStage
            ?Or(stages.Select(s=>Or(q.Alternatives.Select(g=>And(g.Select(t=>Apply(Observe(d,s,t),t)))))))
            :Or(q.Alternatives.Select(g=>And(g.Select(t=>Apply(Or(stages.Select(s=>Observe(d,s,t))),t)))));
    }
    internal static void Run()
    {
        var origin=new MetadataProvenance("png","prompt",0);
        GenerationStage Stage(string id,string? seed,string positive,string model,string lora,
            ProjectionScope scope=ProjectionScope.StageCandidate)=>new(id,scope,seed,null,null,null,null,null,null,
                [new("positive",positive,origin),new("negative","blur",origin)],
                [new(model,"model",null,origin)],[new(lora,"model",1,[],origin)],[]);
        var a=Stage("1","18446744073709551615","金髪, café, [a%_\u0027]","a/model.safetensors","detail");
        var b=Stage("2","0","青髪","b/model.safetensors","style");
        var c=Stage("3","42","hidden","hidden","hidden",ProjectionScope.Unassociated);
        var doc=new MetadataDocument(GenerationMetadataVersions.ContractVersion,GenerationMetadataVersions.ParserVersion,
            new(1,1,1,0,0,null),"png",MetadataFamily.ComfyGraph,MetadataStatus.Recognized,
            [],[],[a,b,c],[],[],null,null);
        Query Q(params Term[] terms)=>new([terms]);
        Term seed=new(Field.Seed,"18446744073709551615"), style=new(Field.Lora,"style"), detail=new(Field.Lora,"detail");
        using var sql=new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        sql.Open(); CreateProjection(sql);
        int checks=0;
        void Expect(MetadataDocument d,Query q,Truth expected)
        {
            var actual=Evaluate(d,q);
            if(actual!=expected)throw new InvalidOperationException("generation search truth mismatch "+checks+": "+actual+" != "+expected);
            using(var tx=sql.BeginTransaction())
            {
                Execute(sql,tx,"DELETE FROM search_value; DELETE FROM search_stage; DELETE FROM search_doc;");
                InsertProjection(sql,tx,d);
                tx.Commit();
            }
            using var command=BuildSearchCommand(sql,q,truthOnly:true);
            int observed=Convert.ToInt32(command.ExecuteScalar(),CultureInfo.InvariantCulture);
            if(observed!=SqlTruth(expected))throw new InvalidOperationException("SQL truth mismatch "+checks);
            BuildTrigram(sql);
            foreach(var mode in Enum.GetValues<SearchPlan>())
            {
                using var candidates=BuildSearchCommand(sql,q,plan:mode);
                using var reader=candidates.ExecuteReader();
                bool found=reader.Read();
                if(found!=(expected==Truth.True)||(found&&(reader.GetInt64(0)!=d.Source.AssetId||reader.Read())))
                    throw new InvalidOperationException("SQL candidate mismatch "+checks+" "+mode);
            }
            DropTrigram(sql);
            CreateCompactValues(sql);
            using(var tx=sql.BeginTransaction())
            {
                CopyCompactValues(sql,tx,"main",0,long.MaxValue);
                tx.Commit();
            }
            using(var compactTruth=BuildSearchCommand(sql,q,truthOnly:true,compact:true))
                if(Convert.ToInt32(compactTruth.ExecuteScalar(),CultureInfo.InvariantCulture)!=SqlTruth(expected))
                    throw new InvalidOperationException("compact SQL truth mismatch "+checks);
            foreach(var mode in new[]{SearchPlan.Correlated,SearchPlan.ValueCandidates})
            {
                using var candidates=BuildSearchCommand(sql,q,plan:mode,compact:true);
                using var reader=candidates.ExecuteReader();
                bool found=reader.Read();
                if(found!=(expected==Truth.True)||(found&&(reader.GetInt64(0)!=d.Source.AssetId||reader.Read())))
                    throw new InvalidOperationException("compact SQL candidate mismatch "+checks+" "+mode);
            }
            Execute(sql,null,"DROP TABLE compact_value; DROP TABLE search_term;");
            checks++;
        }
        Expect(doc,Q(seed,detail),Truth.True);
        Expect(doc,Q(seed,style),Truth.False);
        Expect(doc,Q(seed,style) with {SameStage=false},Truth.True);
        Expect(doc,Q(seed,style with {Exclude=true}),Truth.True);
        Expect(doc,Q(style with {Exclude=true}) with {SameStage=false},Truth.False);
        Expect(doc,Q(new Term(Field.Seed,"42")),Truth.False);
        Expect(doc,Q(new Term(Field.Seed,"42")) with {IncludeUnassociated=true},Truth.True);
        Expect(doc,Q(new Term(Field.Positive,"金",Match.Contains)),Truth.True);
        Expect(doc,Q(new Term(Field.Positive,"金髪",Match.Contains)),Truth.True);
        Expect(doc,Q(new Term(Field.Positive,"金髪,",Match.Contains)),Truth.True);
        Expect(doc,Q(new Term(Field.Positive,"CAF",Match.Contains)),Truth.False);
        Expect(doc with {Stages=[a with {Prompts=[new("positive","abc\"def",origin)]}]},
            Q(new Term(Field.Positive,"c\"d",Match.Contains)),Truth.True);
        Expect(doc with {Stages=[a with {Prompts=[new("positive","abc\0日本語xyz",origin)]}]},
            Q(new Term(Field.Positive,"日本語",Match.Contains)),Truth.True);
        Expect(doc with {Stages=[a with {Prompts=[new("positive","a🌸🌸🌸b",origin)]}]},
            Q(new Term(Field.Positive,"🌸🌸🌸",Match.Contains)),Truth.True);
        Expect(doc,new Query([[new(Field.Positive,"no-hit",Match.Contains)],[style with {Exclude=true}]]),Truth.True);
        Expect(doc,Q(new Term(Field.Positive,"cafe\u0301",Match.Contains)),Truth.True);
        Expect(doc,Q(new Term(Field.Positive,"[a%_\u0027]",Match.Contains)),Truth.True);
        Expect(doc,Q(new Term(Field.Positive,"blur",Match.Contains)),Truth.False);
        Expect(doc,Q(new Term(Field.Negative,"blur")),Truth.True);
        Expect(doc,Q(new Term(Field.Model,"model.safetensors")),Truth.False);
        Expect(doc,Q(new Term(Field.Model,"a/model.safetensors",Role:"model")),Truth.True);
        Expect(doc,Q(new Term(Field.Model,"a/model.safetensors",Role:"positive_clip",Exclude:true)),Truth.Unknown);
        Expect(doc,new Query([[seed,style],[seed,detail]]),Truth.True);
        Expect(doc with {Status=MetadataStatus.Partial},Q(style with {Exclude=true}) with {SameStage=false},Truth.False);
        Expect(doc with {Status=MetadataStatus.Partial},Q(new Term(Field.Lora,"other",Exclude:true)),Truth.Unknown);
        Expect(doc with {Stages=[a with {SeedDecimal=null}]},Q(seed with {Exclude=true}),Truth.Unknown);
        Expect(doc with {Status=MetadataStatus.Missing,Stages=[]},Q(style with {Exclude=true}),Truth.Unknown);
        Expect(doc with {Status=MetadataStatus.Ambiguous,Family=MetadataFamily.Mixed},Q(detail),Truth.Unknown);
        Expect(doc,Q(seed) with {Family=MetadataFamily.NovelAi},Truth.False);
        Expect(doc with {ParserVersion=0},Q(detail),Truth.Unknown);
        foreach(string bad in new[]{"18446744073709551616","-1","00","1.0"})
        {
            try{Evaluate(doc,Q(new Term(Field.Seed,bad)));throw new InvalidOperationException("invalid seed accepted");}
            catch(ArgumentException){checks++;}
        }
        Console.WriteLine("[metadata-829-contract] PASS "+checks+" typed golden checks; decoded DTO and normalized SQLite truth parity");
    }
}
