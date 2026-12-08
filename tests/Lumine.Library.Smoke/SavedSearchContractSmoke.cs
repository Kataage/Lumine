using Lumine.Core.GenerationMetadata;
using Lumine.Library;

internal static class SavedSearchContractSmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Saved search #835: " + detail);
    }

    private static void Reject(AssetQuery query, string detail)
    {
        try { _ = LibraryRepository.SnapshotSavedSearchQuery(query); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Saved search accepted invalid " + detail);
    }

    internal static void Run()
    {
        var tags = new List<string> { "共通", "Example" };
        var terms = new List<GenerationSearchTerm>
        {
            new(GenerationSearchField.Positive, " café 日本語 ", GenerationSearchMatch.Contains),
            new(GenerationSearchField.Seed, "18446744073709551615"),
            new(GenerationSearchField.Lora, "a/style.safetensors", Role: "positive_clip", Exclude: true)
        };
        var groups = new List<IReadOnlyList<GenerationSearchTerm>> { terms };
        var query = new AssetQuery("literal words", tags, MinRating: 2, MaxRating: 4,
            Favorite: false, StatusLabel: "Ready", ColorLabel: "Blue",
            SortOrder: AssetSortOrder.FileNameAscending, FolderPathPrefix: "pick_%/folder")
        {
            Generation = new GenerationSearchQuery(groups, SameStage: false,
                IncludeUnassociated: true, Family: MetadataFamily.ComfyGraph, Status: MetadataStatus.Partial),
            GenerationCoverage = GenerationSearchCoverage.Current
        };
        var copy = LibraryRepository.SnapshotSavedSearchQuery(query);
        var generation = copy.Generation!;
        Require(copy.SearchText == query.SearchText && copy.FolderPathPrefix == query.FolderPathPrefix &&
            copy.MinRating == 2 && copy.MaxRating == 4 && copy.Favorite == false &&
            copy.StatusLabel == "Ready" && copy.ColorLabel == "Blue" && copy.SortOrder == query.SortOrder &&
            copy.GenerationCoverage == query.GenerationCoverage, "all ordinary fields");
        Require(!generation.SameStage && generation.IncludeUnassociated &&
            generation.Family == MetadataFamily.ComfyGraph && generation.Status == MetadataStatus.Partial,
            "typed scope and status");
        tags.Clear(); terms.Clear(); groups.Clear();
        Require(copy.RequiredTags!.SequenceEqual(new[] { "共通", "Example" }) &&
            generation.Alternatives.Count == 1 && generation.Alternatives[0].Count == 3 &&
            generation.Alternatives[0][0].Value == " café 日本語 " &&
            generation.Alternatives[0][1].Value == "18446744073709551615" &&
            generation.Alternatives[0][2].Role == "positive_clip" &&
            generation.Alternatives[0][2].Exclude, "isolated literal snapshot");
        var pending = new AssetQuery { GenerationCoverage = GenerationSearchCoverage.AwaitingMetadata };
        Require(LibraryRepository.SnapshotSavedSearchQuery(pending).GenerationCoverage ==
            GenerationSearchCoverage.AwaitingMetadata, "coverage-only");
        Require(LibraryRepository.SnapshotSavedSearchQuery(new AssetQuery()).Generation is null, "unrestricted query explicit");
        Reject(copy with { SortOrder = (AssetSortOrder)999 }, "sort");
        Reject(copy with { GenerationCoverage = GenerationSearchCoverage.AwaitingMetadata }, "coverage contradiction");
        Reject(copy with { GenerationCoverage = (GenerationSearchCoverage)999 }, "coverage enum");
        Reject(copy with { FolderPathPrefix = "../outside" }, "parent path");
        Reject(copy with { FolderPathPrefix = "C:/outside" }, "absolute path");
        Reject(copy with { SearchText = "bad\0text" }, "NUL");
        Reject(copy with { RequiredTags = Enumerable.Repeat("tag", 129).ToArray() }, "tag budget");
        Reject(copy with { Generation = new GenerationSearchQuery([[new(GenerationSearchField.Seed, "01")]]) }, "seed");
        Reject(copy with { Generation = new GenerationSearchQuery([[new(GenerationSearchField.Positive, "a", Role: "x")]]) }, "role");
        Reject(copy with { Generation = new GenerationSearchQuery([[]]) }, "empty group");
        Reject(copy with { Generation = new GenerationSearchQuery([Enumerable.Repeat(new GenerationSearchTerm(GenerationSearchField.Positive, "x"), 17).ToArray()]) }, "term budget");
        Console.WriteLine("[smart-835-contract] immutable query snapshot, exact fields, coverage and bounded validation passed");
    }
}
