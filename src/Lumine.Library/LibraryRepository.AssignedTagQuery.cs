using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

public enum AssignedTagMatch { Exact, Contains }

public sealed record AssignedTagTerm(string Value, AssignedTagMatch Match = AssignedTagMatch.Exact,
    bool Exclude = false);

// OR of nonempty AND groups; NOT applies to an individual term. This is
// independent of dictionary revisions, filenames and generation prompts.
public sealed record AssignedTagQuery(IReadOnlyList<IReadOnlyList<AssignedTagTerm>> Alternatives)
{
    public const int MaxGroups = 8, MaxTerms = 16;
}

public sealed partial class LibraryRepository
{
    internal static AssignedTagQuery SnapshotAssignedTags(AssignedTagQuery supplied)
    {
        ArgumentNullException.ThrowIfNull(supplied);
        if (supplied.Alternatives is null || supplied.Alternatives.Count is < 1 or > AssignedTagQuery.MaxGroups)
            throw new ArgumentException("Assigned-tag group budget.", nameof(supplied));
        var groups = new List<IReadOnlyList<AssignedTagTerm>>(supplied.Alternatives.Count);
        int total = 0;
        foreach (var group in supplied.Alternatives)
        {
            if (group is null || group.Count == 0 || group.Count > AssignedTagQuery.MaxTerms - total)
                throw new ArgumentException("Assigned-tag term budget.", nameof(supplied));
            total += group.Count;
            var terms = new List<AssignedTagTerm>(group.Count);
            foreach (var term in group)
            {
                if (term is null || !Enum.IsDefined(term.Match))
                    throw new ArgumentException("Invalid assigned-tag term.", nameof(supplied));
                _ = AssignedTagKey(term.Value);
                terms.Add(term);
            }
            groups.Add(terms.AsReadOnly());
        }
        return new(groups.AsReadOnly());
    }

    private static string AssignedTagKey(string value)
    {
        // Use the existing catalog tag normalization, not dictionary keys.
        // Underscore and ASCII space remain distinct assigned tag literals.
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 ||
            value.Any(char.IsControl))
            throw new ArgumentException("Invalid assigned-tag literal.", nameof(value));
        var normalized = NormalizeTags([value]);
        if (normalized.Length != 1 || normalized[0].Key.Length > 128)
            throw new ArgumentException("Invalid assigned-tag key.", nameof(value));
        return normalized[0].Key;
    }

    private static string BuildAssignedTagPredicate(SqliteCommand command, AssignedTagQuery query)
    {
        var safe = SnapshotAssignedTags(query);
        var alternatives = new List<string>(safe.Alternatives.Count);
        int ordinal = 0;
        foreach (var group in safe.Alternatives)
        {
            var conditions = new List<string>(group.Count);
            foreach (var term in group)
            {
                string parameter = "$assigned_tag_" + (ordinal++).ToString(CultureInfo.InvariantCulture);
                command.Parameters.AddWithValue(parameter, AssignedTagKey(term.Value));
                // Exact: library/name_key unique index, then reverse postings
                // index. Contains: scan only tag definitions for this library,
                // never search notes or arbitrary generation metadata.
                string match = term.Match == AssignedTagMatch.Exact ?
                    "t.name_key=" + parameter : "instr(t.name_key," + parameter + ")>0";
                string postings = "SELECT at.asset_id FROM tags t " +
                    "CROSS JOIN asset_tags at ON at.tag_id=t.id " +
                    "WHERE t.library_id=$library_id AND " + match;
                // asset_tags.asset_id is NOT NULL. NOT IN includes untagged
                // assets and cannot be poisoned by NULL membership.
                conditions.Add("a.id " + (term.Exclude ? "NOT IN (" : "IN (") + postings + ")");
            }
            alternatives.Add("(" + string.Join(" AND ", conditions) + ")");
        }
        return "(" + string.Join(" OR ", alternatives) + ")";
    }
}
