using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

public sealed partial class LibraryRepository
{
    // One predicate used by count, ordered IDs, rank and keyset pages.
    // Saved definition is evaluated against the current catalog, not a cached
    // list of members. A stale/foreign/deleted scope fails closed in the same
    // SQL snapshot as the asset read.
    private static string BuildSavedSearchMembershipPredicate(SqliteCommand command,
        long libraryId, SavedSearchScope scope, bool separateOverrides,
        IReadOnlyList<GenerationSearchTerm>? savedSearchAnchors,bool forceSavedSearchCase)
    {
        if (scope.Summary.LibraryId != libraryId) return "0=1";

        // Build the inner query using exactly the ordinary predicate builder,
        // without cursor or sampled anchors. Its SQL contains only static
        // fragments and $parameter names (all user literals are bound).
        // Namespace all inner parameter references and bindings as a unit;
        // never perform replacements on user text or interpolate values.
        using var inner = new SqliteCommand();
        string basis = BuildOrdinaryQueryPredicate(inner, libraryId, scope.Query,
            cursor: null, generationAnchors: null);
        const string prefix = "$saved_base_";
        basis = basis.Replace("$", prefix, StringComparison.Ordinal);
        foreach (SqliteParameter parameter in inner.Parameters)
        {
            if (!parameter.ParameterName.StartsWith('$'))
                throw new InvalidOperationException("Unexpected saved search parameter syntax.");
            command.Parameters.AddWithValue(prefix + parameter.ParameterName[1..], parameter.Value);
        }

        command.Parameters.AddWithValue("$saved_scope_id", scope.Summary.Id);
        command.Parameters.AddWithValue("$saved_scope_revision", scope.Summary.Revision);
        command.Parameters.AddWithValue("$saved_scope_catalog",scope.CatalogIdentity);
        // A scope opened with no physical overrides can evaluate the saved
        // basis directly. An override write increments the revision in the
        // same transaction; an explicit absence check also fails closed if
        // an out-of-band insert bypassed that API.
        bool directBasis = !scope.HasPhysicalOverrides && !separateOverrides && !forceSavedSearchCase;
        const string guard = """
            EXISTS(SELECT 1 FROM saved_search ss
                WHERE ss.id=$saved_scope_id AND ss.library_id=$library_id
                  AND ss.revision=$saved_scope_revision AND ss.deleted=0
                  AND EXISTS(SELECT 1 FROM saved_search_catalog_identity WHERE singleton=1 AND identity=$saved_scope_catalog))
            """;
        string candidates = "";
        if (savedSearchAnchors is { Count: > 0 })
        {
            int ordinal = 0;
            string Param(object value)
            {
                string key = "$saved_candidate_" + (ordinal++).ToString(CultureInfo.InvariantCulture);
                command.Parameters.AddWithValue(key, value);
                return key;
            }
            // Every matching automatic member has a positive anchor in
            // at least one satisfied OR arm. Explicit inclusions may have
            // no projection at all, so union their IDs as a superset.
            // Stale inclusion rows may enter the candidate set, but the
            // exact CASE below rechecks source revision and full truth.
            // Neither probe samples nor user-supplied ID lists are used.
            candidates = "a.id IN (" + BuildGenerationSearchCandidateSql(savedSearchAnchors, Param) +
                (directBasis ? "" : " UNION ALL SELECT o.asset_id FROM saved_search_override o" +
                " WHERE o.saved_search_id=$saved_scope_id AND o.disposition=1") + ") AND ";
        }
        if (directBasis)
            return candidates + guard + " AND NOT EXISTS(SELECT 1 FROM saved_search_override o WHERE o.saved_search_id=$saved_scope_id) AND (" + basis + ")";

        // Diagnostic alternative only. Production retains CASE: measured
        // count latency was lower than the separate EXISTS alternative.
        if (separateOverrides)
            return candidates + guard + """
                 AND NOT EXISTS(SELECT 1 FROM saved_search_override o
                    WHERE o.saved_search_id=$saved_scope_id AND o.asset_id=a.id
                      AND o.source_revision=a.source_revision AND o.disposition=2)
                AND (EXISTS(SELECT 1 FROM saved_search_override o
                    WHERE o.saved_search_id=$saved_scope_id AND o.asset_id=a.id
                      AND o.source_revision=a.source_revision AND o.disposition=1)
                OR (
                """ + " " + basis + "))";

        // Disposition 0 = automatic, 1 = include, 2 = exclude. Single
        // primary-key lookup for this asset, and old source revisions are
        // ignored. CASE short-circuits the basis for explicit overrides.
        return candidates + guard + """
             AND CASE COALESCE((
                SELECT o.disposition FROM saved_search_override o
                WHERE o.saved_search_id=$saved_scope_id AND o.asset_id=a.id
                  AND o.source_revision=a.source_revision
            ),0)
                WHEN 1 THEN 1
                WHEN 2 THEN 0
                WHEN 0 THEN (
            """ + " " + basis + """
                )
                ELSE 0 END
            """;
    }
}
