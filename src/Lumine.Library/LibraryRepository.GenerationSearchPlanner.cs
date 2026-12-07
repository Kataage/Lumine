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
