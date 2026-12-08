using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

public sealed partial class LibraryRepository
{
    // #835: cost hints, not correctness thresholds. Prefer the existing
    // bounded dictionary/postings probe (at most 129 rows/term). Large
    // dictionaries make substring selectivity unknown; a fixed catalog
    // prefix then provides a bounded density hint. No sampled IDs escape.
    internal const int SavedSearchSparsePrefixHits = 4;
    internal static async Task<IReadOnlyList<GenerationSearchTerm>?> ChooseSavedSearchExecutionAnchorsAsync(
        SqliteConnection connection, long libraryId, SavedSearchScope scope, CancellationToken token)
    {
        if (scope.Summary.LibraryId != libraryId || scope.Query.Generation is not { } generation ||
            generation.Alternatives.Count == 0 || generation.Alternatives.Any(g=>g.All(t=>t.Exclude)))
            return null;

        var bounded = await ChooseGenerationSearchAnchorsAsync(connection,generation,token).ConfigureAwait(false);
        if (bounded is not null) return bounded;

        // Only use a complete set of positive anchors; do not broaden
        // NOT-only groups or use a partial dictionary sample as evidence
        // of absence. Exact-before-contains is a conservative fallback.
        // Ordinary/outer filters are deliberately omitted from the sample:
        // their FTS/tag scans would defeat the fixed planning-work bound.
        var anchors = generation.Alternatives.Select(g=>g.Where(t=>!t.Exclude).OrderBy(t=>t.Match).First()).ToArray();
        using var sample=connection.CreateCommand();
        string where=BuildOrdinaryQueryPredicate(sample,libraryId,
            new AssetQuery { Generation=generation },cursor:null,generationAnchors:null);
        sample.Parameters.AddWithValue("$saved_prefix_limit",GenerationSearchAnchorBudget);
        sample.CommandText="WITH prefix AS MATERIALIZED (SELECT a.* FROM assets a INDEXED BY idx_assets_library_modified_id "+
            "WHERE a.library_id=$library_id ORDER BY "+GetOrderBy(AssetSortOrder.ModifiedNewest)+
            " LIMIT $saved_prefix_limit) SELECT count(*) FROM prefix a WHERE "+where+";";
        token.ThrowIfCancellationRequested();
        int hits=Convert.ToInt32(await sample.ExecuteScalarAsync(token).ConfigureAwait(false),CultureInfo.InvariantCulture);
        token.ThrowIfCancellationRequested();
        // A sparse recent prefix is only a cost signal. Final SQL
        // enumerates complete postings and manual includes, and validates
        // the immutable scope and exact truth in its own snapshot.
        return hits<=SavedSearchSparsePrefixHits ? anchors : null;
    }
}
