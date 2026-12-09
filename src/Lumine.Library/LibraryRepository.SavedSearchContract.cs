using System.Text;

namespace Lumine.Library;

// #835 Stage 1. This is a persistence boundary, not a second query engine.
// It owns bounded, immutable copies of the existing AssetQuery vocabulary.
// No SQL, filesystem access, membership cache, or schema change here.
public sealed partial class LibraryRepository
{
    internal const int SavedSearchContractVersion = 1;
    internal const int SavedSearchMaxFolderPathLength = 4096;

    // Shared editor validation: no writes, queries or mutation of the draft.
    public static void ValidateSavedSearchQuery(AssetQuery query) => _ = SnapshotSavedSearchQuery(query);

    internal static AssetQuery SnapshotSavedSearchQuery(AssetQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.SavedSearch is not null)
            throw new ArgumentException("Nested saved search scope is not supported.", nameof(query));
        if (!Enum.IsDefined(query.SortOrder))
            throw new ArgumentException("Unknown saved search sort.", nameof(query));

        // Preserve the actual literals, including meaningful case and spaces.
        // Validate UTF-16 as well as size before the eventual UTF-8 codec.
        static void ValidateLiteral(string? text, int limit)
        {
            if (text is null) return;
            if (text.Length > limit || text.Contains('\0'))
                throw new ArgumentException("Invalid saved search literal.");
            _ = text.Normalize(NormalizationForm.FormC);
        }

        ValidateLiteral(query.SearchText, MaxSearchTextLength);
        ValidateLiteral(query.StatusLabel, 64);
        ValidateLiteral(query.ColorLabel, 64);
        ValidateLiteral(query.FolderPathPrefix, SavedSearchMaxFolderPathLength);
        if (query.FolderPathPrefix is { } folder &&
            (folder.StartsWith('/') || folder.StartsWith('\\') || folder.Contains(':')))
            throw new ArgumentException("Saved folder scope must be relative.", nameof(query));

        IReadOnlyList<string>? tags = null;
        if (query.RequiredTags is { } suppliedTags)
        {
            if (suppliedTags.Count > MaxTagsPerAsset)
                throw new ArgumentException("Saved search tag budget.", nameof(query));
            var copy = new List<string>(suppliedTags.Count);
            foreach (var tag in suppliedTags)
            {
                if (string.IsNullOrWhiteSpace(tag))
                    throw new ArgumentException("Invalid saved search tag.", nameof(query));
                ValidateLiteral(tag, 128);
                copy.Add(tag);
            }
            tags = copy.AsReadOnly();
        }

        GenerationSearchQuery? generation = null;
        if (query.Generation is { } supplied)
        {
            if (query.GenerationCoverage is { } coverage && coverage != GenerationSearchCoverage.Current)
                throw new ArgumentException("Typed search requires current coverage.", nameof(query));
            if (supplied.Alternatives is null || supplied.Alternatives.Count > 8)
                throw new ArgumentException("Saved search group budget.", nameof(query));
            var groups = new List<IReadOnlyList<GenerationSearchTerm>>(supplied.Alternatives.Count);
            int total = 0;
            foreach (var group in supplied.Alternatives)
            {
                if (group is null || group.Count == 0 || group.Count > 16 - total)
                    throw new ArgumentException("Saved search term budget.", nameof(query));
                total += group.Count;
                var terms = new List<GenerationSearchTerm>(group.Count);
                foreach (var term in group)
                {
                    if (term is null)
                        throw new ArgumentException("Invalid saved search term.", nameof(query));
                    ValidateLiteral(term.Value, 1024);
                    ValidateLiteral(term.Role, 128);
                    terms.Add(term);
                }
                groups.Add(terms.AsReadOnly());
            }
            generation = supplied with { Alternatives = groups.AsReadOnly() };
        }

        var snapshot = query with { RequiredTags = tags, Generation = generation,
            AssignedTags = query.AssignedTags is { } assigned ? SnapshotAssignedTags(assigned) : null };
        // One source of truth for ordinary and typed predicate validation.
        ValidateQuery(snapshot);
        return snapshot;
    }
}
