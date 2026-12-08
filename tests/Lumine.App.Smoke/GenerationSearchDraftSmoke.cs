using Lumine.App;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

internal static class GenerationSearchDraftSmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Generation search draft #833: " + detail);
    }

    internal static void Run()
    {
        static GenerationSearchDraft Draft(params GenerationSearchTerm[] terms) =>
            new([terms]);

        var input = new List<GenerationSearchTerm>
        {
            new(GenerationSearchField.Positive, " e\u0301 AND [x] ", GenerationSearchMatch.Contains),
            new(GenerationSearchField.Seed, "18446744073709551615"),
            new(GenerationSearchField.Lora, "MyLoRA", Role: "model", Exclude: true)
        };
        var draft = new GenerationSearchDraft([input, new[] { new GenerationSearchTerm(GenerationSearchField.Negative, "bad") }],
            SameStage: false, IncludeUnassociated: true, Family: MetadataFamily.ComfyGraph);
        Require(draft.TryBuild(out var built, out var error) && error is null && built is not null, "valid groups");
        var selection = built!;
        var query = selection.Query!;
        Require(!query.SameStage && query.IncludeUnassociated && query.Family == MetadataFamily.ComfyGraph
            && query.Alternatives.Count == 2, "scope and groups");
        Require(query.Alternatives[0][0].Value == " é AND [x] "
            && query.Alternatives[0][1].Value == "18446744073709551615"
            && query.Alternatives[0][2].Value == "MyLoRA"
            && query.Alternatives[0][2].Exclude && query.Alternatives[0][2].Role == "model", "literal values and negation");
        input.Clear();
        Require(query.Alternatives[0].Count == 3, "applied snapshot is isolated");
        var reopened = GenerationSearchDraft.FromApplied(query, null);
        Require(reopened.TryBuild(out var repeated, out _) && selection.EquivalentTo(repeated!), "equivalent reapply");
        Require((reopened with { SameStage = true }).TryBuild(out var changed, out _)
            && !selection.EquivalentTo(changed!), "scope change differs");

        var ordinary = new AssetQuery(SearchText: "file", RequiredTags: ["tag"], MinRating: 3,
            Favorite: true, StatusLabel: "done", ColorLabel: "blue", SortOrder: AssetSortOrder.ModifiedNewest,
            FolderPathPrefix: "folder");
        var combined = selection.ApplyTo(ordinary);
        Require(ReferenceEquals(combined.Generation, query) && (combined with { Generation = null }) == ordinary,
            "all ordinary constraints retained");

        foreach (string seed in new[] { "", "01", "-1", "+1", "1 ", "18446744073709551616", "１" })
            Require(!Draft(new GenerationSearchTerm(GenerationSearchField.Seed, seed)).TryBuild(out _, out _), "invalid seed");
        Require(Draft(new GenerationSearchTerm(GenerationSearchField.Seed, "0")).TryBuild(out _, out _), "zero seed");
        Require(!Draft(new GenerationSearchTerm(GenerationSearchField.Seed, "1", GenerationSearchMatch.Contains)).TryBuild(out _, out _), "seed substring");
        Require(!Draft(new GenerationSearchTerm(GenerationSearchField.Positive, "x", Role: "model")).TryBuild(out _, out _), "invalid role field");
        Require(!Draft(new GenerationSearchTerm(GenerationSearchField.Model, "x", Role: "")).TryBuild(out _, out _), "empty role");
        Require(!Draft(new GenerationSearchTerm(GenerationSearchField.Model, "x", Role: new string('a', 129))).TryBuild(out _, out _), "long role");
        foreach (string value in new[] { " ", "a\0b", new string('a', 1025), "\ud800" })
            Require(!Draft(new GenerationSearchTerm(GenerationSearchField.Positive, value)).TryBuild(out _, out _), "invalid value");
        Require(!Draft(new GenerationSearchTerm((GenerationSearchField)999, "x")).TryBuild(out _, out _), "invalid field");
        Require(!Draft(new GenerationSearchTerm(GenerationSearchField.Positive, "x", (GenerationSearchMatch)999)).TryBuild(out _, out _), "invalid match");
        Require(!Draft().TryBuild(out _, out _), "empty group is not clear");
        var term = new GenerationSearchTerm(GenerationSearchField.Positive, "x");
        Require(!Draft(Enumerable.Repeat(term, 17).ToArray()).TryBuild(out _, out _), "term cap");
        Require(!new GenerationSearchDraft(Enumerable.Repeat<IReadOnlyList<GenerationSearchTerm>>(new[] { term }, 9).ToArray()).TryBuild(out _, out _), "group cap");

        var empty = GenerationSearchDraft.FromApplied(null, null);
        Require(empty.TryBuild(out var cleared, out _) && !cleared!.IsActive
            && cleared.ApplyTo(combined) == ordinary, "clear only generation constraints");
        Require((empty with { Status = MetadataStatus.Missing }).TryBuild(out var missing, out _)
            && missing!.Query!.Status == MetadataStatus.Missing && missing.Coverage is null, "confirmed missing");
        Require((empty with { Coverage = GenerationSearchCoverage.AwaitingMetadata }).TryBuild(out var pending, out _)
            && pending!.Query is null && pending.Coverage == GenerationSearchCoverage.AwaitingMetadata, "pending is independent");
        Require(!(empty with { Status = MetadataStatus.Missing, Coverage = GenerationSearchCoverage.AwaitingMetadata })
            .TryBuild(out _, out _), "contradictory coverage");
        Require(!(empty with { Coverage = (GenerationSearchCoverage)999 }).TryBuild(out _, out _), "invalid coverage");
        var browse = new BrowseFilterState(SearchText: "file", FolderPath: "folder", Generation: selection);
        Require(browse.HasFilters && browse.HasRefinements, "generation is active refinement");
        Require(browse.EquivalentTo(browse with { Generation = repeated }), "equivalent browse");
        var recovered = browse.PlanNoMatchRecovery().NextState!;
        Require(recovered.Generation is null && recovered.SearchText == "file"
            && recovered.FolderPath == "folder", "recovery preserves ordinary scope");
        Require(!new BrowseFilterState(Generation: cleared).HasFilters, "empty selection inactive");
        Console.WriteLine("[metadata-833-draft] typed literal, scope, isolation, limits and coverage passed");
    }
}
