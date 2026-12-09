using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

public sealed partial class LibraryRepository
{
    // Bounded planning work, not a threshold inferred from the benchmark
    // corpus. At most 129 sampled dictionary rows and 129 postings per tested
    // positive term (max16); global postings are conservative across role/library.
    // Probe and query are separate snapshots. Probe influences cost only:
    // execution always recomputes the full candidate set and exact truth.
    internal const int GenerationSearchAnchorBudget=128;

    // Execution-policy fallback, not an estimate of all dictionary/posting
    // cardinalities. The bounded planner above/below still treats incomplete
    // estimates as unknown. Only unrestricted, positive-only queries qualify.
    // 4k/10k measured broad counts favored complete candidate enumeration;
    // filtered counts favored correlation. First modified-order page can
    // use a bounded prefix as a cost hint, never a source of returned IDs.
    internal static async Task<IReadOnlyList<GenerationSearchTerm>?> ChooseGenerationSearchExecutionAnchorsAsync(
        SqliteConnection connection,long libraryId,AssetQuery query,bool count,bool firstPage,
        CancellationToken token)
    {
        if(query.Generation is not { } generation)return null;
        var bounded=await ChooseGenerationSearchAnchorsAsync(connection,generation,token).ConfigureAwait(false);
        if(bounded is not null)return bounded;
        if(query.GenerationCoverage is not null||!string.IsNullOrWhiteSpace(query.SearchText)||
            query.RequiredTags is {Count:>0}||query.AssignedTags is not null||query.MinRating is not null||query.MaxRating is not null||
            query.Favorite is not null||!string.IsNullOrWhiteSpace(query.StatusLabel)||
            !string.IsNullOrWhiteSpace(query.ColorLabel)||!string.IsNullOrWhiteSpace(query.FolderPathPrefix)||
            generation.Alternatives.Count==0||generation.Alternatives.Any(g=>g.Any(t=>t.Exclude)))
            return null;
        // Every OR arm has a positive anchor. The real SELECT always
        // enumerates complete candidates and verifies the entire expression.
        var anchors=generation.Alternatives.Select(g=>g.OrderBy(t=>t.Match).First()).ToArray();
        if(count)return anchors;
        if(!firstPage||query.SortOrder is not (AssetSortOrder.ModifiedNewest or AssetSortOrder.ModifiedOldest)||
            !anchors.Any(t=>t.Match==GenerationSearchMatch.Contains))return null;

        token.ThrowIfCancellationRequested();
        using var sample=connection.CreateCommand();
        string where=BuildQueryPredicate(sample,libraryId,query,null);
        sample.Parameters.AddWithValue("$generation_prefix_limit",GenerationSearchAnchorBudget);
        // The existing library/modified/id index supplies at most 128 asset
        // rows in requested order without a full-catalog sort. MATERIALIZED
        // prevents predicate pushdown from turning the sample into a scan.
        // Zero hits does NOT mean no match in the library. It merely favors
        // the complete candidate route for this first-page request.
        sample.CommandText="WITH prefix AS MATERIALIZED (SELECT a.* FROM assets a INDEXED BY idx_assets_library_modified_id "+
            "WHERE a.library_id=$library_id ORDER BY "+GetOrderBy(query.SortOrder)+" LIMIT $generation_prefix_limit) "+
            "SELECT EXISTS(SELECT 1 FROM prefix a WHERE "+where+");";
        bool any=Convert.ToInt32(await sample.ExecuteScalarAsync(token).ConfigureAwait(false),CultureInfo.InvariantCulture)!=0;
        token.ThrowIfCancellationRequested();
        return any?null:anchors;
    }
    internal static async Task<IReadOnlyList<GenerationSearchTerm>?> ChooseGenerationSearchAnchorsAsync(
        SqliteConnection connection,GenerationSearchQuery query,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(query.Alternatives.Count==0||query.Alternatives.Any(g=>g.All(t=>t.Exclude)))return null;
        bool largeDictionary=false;
        int remaining=GenerationSearchAnchorBudget;
        var anchors=new List<GenerationSearchTerm>(query.Alternatives.Count);
        foreach(var group in query.Alternatives)
        {
            GenerationSearchTerm? best=null;
            int bestCount=remaining+1;
            // Exact term uses UNIQUE literal lookup then term/field prefix
            // of the postings index. Never count distinct asset IDs or filter
            // role/library in the probe (could visit arbitrarily many rows).
            foreach(var term in group.Where(t=>!t.Exclude).OrderBy(t=>t.Match))
            {
                token.ThrowIfCancellationRequested();
                bool contains=term.Match==GenerationSearchMatch.Contains;
                if(contains&&largeDictionary)continue;
                using var probe=connection.CreateCommand();
                string match=contains
                    ?"term_id IN (SELECT id FROM sampled WHERE instr(value,$value)>0)"
                    :"term_id=(SELECT id FROM generation_search_term WHERE value=$value)";
                string postings="SELECT count(*) FROM (SELECT 1 FROM generation_search_value INDEXED BY idx_generation_search_value_term WHERE "+match+
                    " AND field=$field LIMIT $cap)";
                // One snapshot for the bounded dictionary sample and probe.
                // -1 means incomplete dictionary; never use partial substring
                // counts to select the candidate route.
                probe.CommandText=contains
                    ? "WITH sampled AS MATERIALIZED (SELECT id,value FROM generation_search_term ORDER BY id LIMIT $dictionary_cap) "+
                        "SELECT CASE WHEN (SELECT count(*) FROM sampled)>$dictionary_budget THEN -1 ELSE ("+postings+") END;"
                    : postings+";";
                if(contains)
                {
                    probe.Parameters.AddWithValue("$dictionary_cap",GenerationSearchAnchorBudget+1);
                    probe.Parameters.AddWithValue("$dictionary_budget",GenerationSearchAnchorBudget);
                }
                probe.Parameters.AddWithValue("$value",term.Value.Normalize(NormalizationForm.FormC));
                probe.Parameters.AddWithValue("$field",(int)term.Field);
                probe.Parameters.AddWithValue("$cap",bestCount);
                int count=Convert.ToInt32(await probe.ExecuteScalarAsync(token).ConfigureAwait(false),CultureInfo.InvariantCulture);
                if(count<0){largeDictionary=true;continue;}
                if(count<bestCount){best=term;bestCount=count;}
                if(bestCount==0)break;
            }
            if(best is null)return null;
            anchors.Add(best);remaining-=bestCount;
        }
        token.ThrowIfCancellationRequested();
        return anchors.AsReadOnly();
    }
}
