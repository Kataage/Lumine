using System.Globalization;
using System.Text;
using Lumine.Core.GenerationMetadata;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

public enum GenerationSearchMatch { Exact, Contains }
public sealed record GenerationSearchTerm(GenerationSearchField Field,string Value,
    GenerationSearchMatch Match=GenerationSearchMatch.Exact,string? Role=null,bool Exclude=false);

// OR of AND groups. Empty alternatives are permitted only for explicit
// family/status browsing of current projected documents. This is not a
// statement about unindexed assets or execution of the recorded graph.
public sealed record GenerationSearchQuery(IReadOnlyList<IReadOnlyList<GenerationSearchTerm>> Alternatives,
    bool SameStage=true,bool IncludeUnassociated=false,MetadataFamily? Family=null,MetadataStatus? Status=null);

public sealed partial class LibraryRepository
{
    private static void ValidateGenerationSearchQuery(GenerationSearchQuery q)
    {
        ArgumentNullException.ThrowIfNull(q.Alternatives);
        if(q.Alternatives.Count>8||(q.Alternatives.Count==0&&q.Family is null&&q.Status is null)||
            (q.Family is { } family&&!Enum.IsDefined(family))||(q.Status is { } status&&!Enum.IsDefined(status)))
            throw new ArgumentException("Invalid generation search groups or filters.",nameof(q));
        int terms=0;
        foreach(var group in q.Alternatives)
        {
            if(group is null||group.Count==0||group.Count>16-terms)throw new ArgumentException("Generation search term budget.",nameof(q));
            terms+=group.Count;
            foreach(var t in group)
            {
                if(t is null||!Enum.IsDefined(t.Field)||!Enum.IsDefined(t.Match)||
                    string.IsNullOrWhiteSpace(t.Value)||t.Value.Length>1024||t.Value.Contains('\0')||
                    (t.Role is not null&&(string.IsNullOrWhiteSpace(t.Role)||t.Role.Length>128||t.Role.Contains('\0')||
                        t.Field is not (GenerationSearchField.Model or GenerationSearchField.Lora))))
                    throw new ArgumentException("Invalid generation search term.",nameof(q));
                _=t.Value.Normalize(NormalizationForm.FormC);
                if(t.Field==GenerationSearchField.Seed&&(t.Match!=GenerationSearchMatch.Exact||
                    !ulong.TryParse(t.Value,NumberStyles.None,CultureInfo.InvariantCulture,out ulong seed)||
                    seed.ToString(CultureInfo.InvariantCulture)!=t.Value))
                    throw new ArgumentException("Seed must be canonical uint64 decimal.",nameof(q));
            }
        }
    }

    // Complete positive-anchor posting enumeration, shared by ordinary
    // search and smart-folder candidate supersets. Caller binds parameters.
    private static string BuildGenerationSearchCandidateSql(
        IReadOnlyList<GenerationSearchTerm> anchors, Func<object,string> param)
    {
        var selects=new List<string>(anchors.Count);
        foreach(var t in anchors)
        {
            string field=param((int)t.Field),value=param(t.Value.Normalize(NormalizationForm.FormC));
            string match=t.Match==GenerationSearchMatch.Exact
                ?"v.term_id=(SELECT id FROM generation_search_term WHERE value="+value+")"
                :"v.term_id IN (SELECT id FROM generation_search_term WHERE instr(value,"+value+")>0)";
            string role=t.Role is null?"":" AND v.role="+param(t.Role);
            selects.Add("SELECT v.asset_id FROM generation_search_value v WHERE v.field="+field+" AND "+match+role);
        }
        return string.Join(" UNION ALL ",selects);
    }

    // One correlated current-envelope predicate, reused by ordinary page,
    // count, ordered IDs and tracked indices. Never joins raw document BLOBs
    // into the result. All literals are bound parameters, not FTS grammar.
    // 0=false,1=unknown,2=true; only true matches. A nonmatching recorded
    // field in a complete associated stage can be false; absent is unknown.
    private static string BuildGenerationSearchPredicate(SqliteCommand cmd,GenerationSearchQuery q,
        IReadOnlyList<GenerationSearchTerm>? anchors)
    {
        int n=0;
        string Param(object value)
        {
            string key="$generation_"+(n++).ToString(CultureInfo.InvariantCulture);
            cmd.Parameters.AddWithValue(key,value);
            return key;
        }
        var conditions=new List<string>{
            "p.asset_id=a.id",
            "p.contract_version="+Param(GenerationMetadataVersions.ContractVersion),
            "p.parser_version="+Param(GenerationMetadataVersions.ParserVersion),
            "p.projection_version="+Param(GenerationSearchProjectionVersion),
            GenerationSearchCurrentEnvelopeSql
        };
        if(q.Family is { } family)conditions.Add("p.family="+Param((int)family));
        if(q.Status is { } status)conditions.Add("p.status="+Param((int)status));
        if(q.Alternatives.Count>0)
        {
            string Reduce(string op,IEnumerable<string> args)
            {
                var a=args.ToArray();
                return a.Length==1?a[0]:op+"("+string.Join(",",a)+")";
            }
            string stages="s.asset_id=p.asset_id"+(q.IncludeUnassociated?"":" AND s.associated=1");
            string Across(string expression)=>"(SELECT COALESCE(MAX("+expression+"),1) FROM generation_search_stage s WHERE "+stages+")";
            string Observe(GenerationSearchTerm t,bool positiveOnly=false)
            {
                string where="v.asset_id=s.asset_id AND v.ordinal=s.ordinal AND v.field="+Param((int)t.Field);
                if(t.Role is not null)where+=" AND v.role="+Param(t.Role);
                string value=Param(t.Value.Normalize(NormalizationForm.FormC));
                string match=t.Match==GenerationSearchMatch.Exact
                    ?"v.term_id=(SELECT id FROM generation_search_term WHERE value="+value+")"
                    :"EXISTS(SELECT 1 FROM generation_search_term t WHERE t.id=v.term_id AND instr(t.value,"+value+")>0)";
                string hit="EXISTS(SELECT 1 FROM generation_search_value v WHERE "+where+" AND "+match+")";
                if(positiveOnly)return hit;
                return "(CASE WHEN "+hit+
                    " THEN 2 WHEN s.complete=1 AND EXISTS(SELECT 1 FROM generation_search_value v WHERE "+where+
                    ") THEN 0 ELSE 1 END)";
            }
            string Apply(string expression,GenerationSearchTerm t)=>t.Exclude?"(2-"+expression+")":expression;
            conditions.Add("p.status IN ("+Param((int)MetadataStatus.Recognized)+","+Param((int)MetadataStatus.Partial)+")");
            if(q.Alternatives.All(g=>g.All(t=>!t.Exclude)))
            {
                // In positive-only AND/OR, UNKNOWN and FALSE cannot make a
                // result TRUE. Test existence directly: no aggregate MAX over
                // every stage and no second observation lookup for a miss.
                string Join(string op,IEnumerable<string> args)=>"("+string.Join(" "+op+" ",args)+")";
                string AnyStage(string predicate)=>"EXISTS(SELECT 1 FROM generation_search_stage s WHERE "+stages+" AND "+predicate+")";
                string hit=q.SameStage
                    ?AnyStage(Join("OR",q.Alternatives.Select(g=>Join("AND",g.Select(t=>Observe(t,true))))))
                    :Join("OR",q.Alternatives.Select(g=>Join("AND",g.Select(t=>AnyStage(Observe(t,true))))));
                conditions.Add(hit);
            }
            else
            {
                // Negation must distinguish FALSE from UNKNOWN. Keep the
                // original three-valued reducer for any exclusion.
                string truth=q.SameStage
                    ?Across(Reduce("MAX",q.Alternatives.Select(g=>Reduce("MIN",g.Select(t=>Apply(Observe(t),t))))))
                    :Reduce("MAX",q.Alternatives.Select(g=>Reduce("MIN",g.Select(t=>Apply(Across(Observe(t)),t)))));
                conditions.Add("("+truth+")=2");
            }
        }
        string candidates="";
        if(anchors is { Count: >0 })
        {
            // Candidate superset only: every OR group has a positive anchor.
            // Reevaluate literal matches in this statement, never reuse sampled
            // IDs. Concurrent changes after the probe cannot truncate results.
            candidates="a.id IN ("+BuildGenerationSearchCandidateSql(anchors,Param)+") AND ";
        }
        return candidates+"""
            EXISTS(SELECT 1 FROM generation_search_document p
              JOIN libraries l ON l.id=p.library_id
              JOIN asset_generation_metadata g ON g.asset_id=p.asset_id
              LEFT JOIN asset_technical_metadata t ON t.asset_id=p.asset_id AND t.source_revision=p.source_revision
              WHERE
            """+" "+string.Join(" AND ",conditions.Select(x=>"("+x+")"))+")";
    }
}
