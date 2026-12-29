using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using C = Lumine.Core.Similarity;
using B = Baseline.Similarity;

internal static class Program
{
    private static long sink;
    private static void Must(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
    }

    private static int Main(string[] args)
    {
        if (args.Length != 1 || !int.TryParse(args[0], CultureInfo.InvariantCulture, out int seed))
            throw new ArgumentException("One numeric fixture seed required.");
        Console.WriteLine(FormattableString.Invariant($"fixture_seed={seed} processor_count={Environment.ProcessorCount} native={!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}"));
        Must(!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported, "not NativeAOT");
        // Explicit disabled-metric eligibility and continuation controls.
        var zero = default(C.SimilarityFingerprint);
        C.SimilarityCandidateRow[] controlRows = [new(2,1,zero with { P63=1 }),new(3,1,zero with { P255A=1 }),new(4,1,zero)];
        foreach (bool pEnabled in new[] { true,false })
        {
            var policy = new C.SimilarityGeometryQueryPolicy(pEnabled ? 0 : null, pEnabled ? null : 0, 1);
            var first = C.SimilarityGeometrySearch.Search(controlRows,1,[zero],policy);
            var next = C.SimilarityGeometrySearch.Search(controlRows,1,[zero],policy,first.NextAfter);
            Must(first.MatchCount==2 && first.Candidates.Single().AssetId==4 && first.NextAfter is not null &&
                next.MatchCount==2 && next.SkippedCount==1 && !next.HasMore &&
                next.Candidates.Single().AssetId==(pEnabled?3:2) && next.Candidates.Single().MatchedMetrics==(pEnabled?1:2),
                "disabled geometry metric and continuation");
        }
        foreach (int n in new[] { 4000, 10000, 100000, 400000 })
        {
            var random = new Random(seed);
            ulong Bits()
            {
                Span<byte> bytes = stackalloc byte[8];
                random.NextBytes(bytes);
                return BitConverter.ToUInt64(bytes);
            }
            C.SimilarityFingerprint RandomFingerprint() =>
                new(Bits(), Bits() >> 1, Bits(), Bits(), Bits(), Bits() >> 1);
            var variants = Enumerable.Range(0, 17).Select(_ => RandomFingerprint()).ToArray();
            var rows = new C.SimilarityCandidateRow[n];
            for (int i = 0; i < n; i++)
            {
                var v = variants[(i / 4) % variants.Length];
                // Fixed ties, small perturbations, and unrelated uniform rows.
                var f = (i % 4) switch
                {
                    0 => variants[0],
                    1 => v with { P63 = v.P63 ^ (1UL << (i % 63)), D64 = v.D64 ^ (1UL << (i % 64)) },
                    _ => RandomFingerprint()
                };
                rows[i] = new(i + 1, 1 + i % 11, i == 0 ? variants[0] : f);
            }
            static B.SimilarityFingerprint Convert(C.SimilarityFingerprint f) =>
                new(f.D64, f.P63, f.P255A, f.P255B, f.P255C, f.P255D);
            var oldRows = rows.Select(x => new B.SimilarityCandidateRow(x.AssetId, x.SourceRevision, Convert(x.Fingerprint))).ToArray();
            var oldVariants = variants.Select(Convert).ToArray();

            // Independently calculate all matches and sort the full set outside measured loops.
            var nearOracle = NearOracle(rows, variants[0]);
            foreach (int limit in new[] { 64, 256 })
            {
                var p = new C.SimilarityQueryPolicy(4, 5, 12, limit);
                var op = new B.SimilarityQueryPolicy(4, 5, 12, limit);
                C.SimilarityCandidateResult Current() => C.SimilarityCandidateSearch.Search(rows, 1, variants[0], p);
                B.SimilarityCandidateResult Old() => B.SimilarityCandidateSearch.Search(oldRows, 1, oldVariants[0], op);
                var first = Current();
                var baseline = Old();
                var expected = nearOracle.Take(limit).ToArray();
                Must(first.MatchCount == nearOracle.Length && first.SkippedCount == 0 && first.Candidates.SequenceEqual(expected) &&
                    first.HasMore == (nearOracle.Length > limit), "near candidate first oracle");
                Must(baseline.MatchCount == nearOracle.Length && baseline.Candidates.Select(ConvertNear).SequenceEqual(expected), "near baseline oracle");
                var cursor = first.NextAfter ?? throw new InvalidOperationException("expected near page");
                C.SimilarityCandidateResult Page() => C.SimilarityCandidateSearch.Search(rows, 1, variants[0], p, cursor);
                var page = Page();
                Must(page.MatchCount == nearOracle.Length && page.SkippedCount == limit &&
                    page.Candidates.SequenceEqual(nearOracle.Skip(limit).Take(limit)), "near page oracle");
                Benchmark(seed, n, "near", limit, () => Old().Candidates[^1].AssetId, () => Current().Candidates[^1].AssetId, () => Page().Candidates[^1].AssetId);
            }

            foreach (bool preferred in new[] { false, true })
            {
                var oracle = GeometryOracle(rows, variants, preferred);
                foreach (int limit in new[] { 64, 256 })
                {
                    var p = new C.SimilarityGeometryQueryPolicy(5, 12, limit) { PreferTransformedHypotheses = preferred };
                    var op = new B.SimilarityGeometryQueryPolicy(5, 12, limit) { PreferTransformedHypotheses = preferred };
                    C.SimilarityGeometrySearchResult Current() => C.SimilarityGeometrySearch.Search(rows, 1, variants, p);
                    B.SimilarityGeometrySearchResult Old() => B.SimilarityGeometrySearch.Search(oldRows, 1, oldVariants, op);
                    var first = Current();
                    var baseline = Old();
                    var expected = oracle.Take(limit).ToArray();
                    Must(first.MatchCount == oracle.Length && first.SkippedCount == 0 && first.Candidates.SequenceEqual(expected) &&
                        first.HasMore == (oracle.Length > limit), "geometry candidate first oracle");
                    Must(baseline.MatchCount == oracle.Length && baseline.Candidates.Select(ConvertGeometry).SequenceEqual(expected), "geometry baseline oracle");
                    var cursor = first.NextAfter ?? throw new InvalidOperationException("expected geometry page");
                    C.SimilarityGeometrySearchResult Page() => C.SimilarityGeometrySearch.Search(rows, 1, variants, p, cursor);
                    var page = Page();
                    Must(page.MatchCount == oracle.Length && page.SkippedCount == limit &&
                        page.Candidates.SequenceEqual(oracle.Skip(limit).Take(limit)), "geometry page oracle");
                    Benchmark(seed, n, preferred ? "preferred" : "geometry", limit, () => Old().Candidates[^1].AssetId,
                        () => Current().Candidates[^1].AssetId, () => Page().Candidates[^1].AssetId);
                }
            }
        }
        Console.WriteLine(FormattableString.Invariant($"[pagination-native-ab] PASS seed={seed} checksum={sink}"));
        return 0;
    }

    private static C.SimilarityCandidate ConvertNear(B.SimilarityCandidate v) =>
        new(v.AssetId, v.SourceRevision, new(v.Distances.D64, v.Distances.P63, v.Distances.P255), v.NormalizedRank, v.MatchedMetrics);

    private static C.SimilarityGeometryCandidate ConvertGeometry(B.SimilarityGeometryCandidate v) =>
        new(v.AssetId, v.SourceRevision, v.HypothesisId, v.P63Distance, v.P255Distance, v.NormalizedRank, v.MatchedMetrics);

    private static int P255(C.SimilarityFingerprint x, C.SimilarityFingerprint y) =>
        BitOperations.PopCount(x.P255A ^ y.P255A) + BitOperations.PopCount(x.P255B ^ y.P255B) +
        BitOperations.PopCount(x.P255C ^ y.P255C) + BitOperations.PopCount(x.P255D ^ y.P255D);

    private static C.SimilarityCandidate[] NearOracle(C.SimilarityCandidateRow[] rows, C.SimilarityFingerprint q)
    {
        var matches = new List<C.SimilarityCandidate>();
        foreach (var row in rows.Skip(1))
        {
            var f = row.Fingerprint;
            int a = BitOperations.PopCount(q.D64 ^ f.D64), b = BitOperations.PopCount(q.P63 ^ f.P63), c = P255(q, f);
            int mask = (a <= 4 ? 1 : 0) | (b <= 5 ? 2 : 0) | (c <= 12 ? 4 : 0);
            if (mask == 0) continue;
            int rank = Math.Min(Math.Min(a <= 4 ? a * 63 * 255 : int.MaxValue, b <= 5 ? b * 64 * 255 : int.MaxValue),
                c <= 12 ? c * 64 * 63 : int.MaxValue);
            matches.Add(new(row.AssetId, row.SourceRevision, new(a, b, c), rank, mask));
        }
        return matches.OrderBy(x => x.NormalizedRank).ThenBy(x => x.Distances.P255).ThenBy(x => x.Distances.P63)
            .ThenBy(x => x.Distances.D64).ThenBy(x => x.AssetId).ToArray();
    }

    private static C.SimilarityGeometryCandidate[] GeometryOracle(C.SimilarityCandidateRow[] rows, C.SimilarityFingerprint[] variants, bool preferred)
    {
        var matches = new List<C.SimilarityGeometryCandidate>();
        foreach (var row in rows.Skip(1))
        {
            C.SimilarityGeometryCandidate? best = null;
            (int, int, int, int) bestKey = (int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue);
            for (int j = 0; j < variants.Length; ++j)
            {
                int p = BitOperations.PopCount(row.Fingerprint.P63 ^ variants[j].P63);
                int q = P255(row.Fingerprint, variants[j]);
                int mask = (p <= 5 ? 1 : 0) | (q <= 12 ? 2 : 0);
                if (mask == 0) continue;
                int rank = Math.Min(p <= 5 ? p * 255 : int.MaxValue, q <= 12 ? q * 63 : int.MaxValue);
                var key = (rank, q, p, j);
                if (key.CompareTo(bestKey) >= 0) continue;
                bestKey = key;
                best = new(row.AssetId, row.SourceRevision, j, p, q, rank, mask);
            }
            if (best is { } item) matches.Add(item);
        }
        return matches.OrderBy(x => preferred && x.HypothesisId == 0 ? 1 : 0)
            .ThenBy(x => x.NormalizedRank).ThenBy(x => x.P255Distance).ThenBy(x => x.P63Distance)
            .ThenBy(x => x.HypothesisId).ThenBy(x => x.AssetId).ToArray();
    }

    private readonly record struct Sample(double Ms, double Bytes, int Collections);
    private static Sample Measure(Func<long> call, int loops)
    {
        int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
        long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
        long sum = 0;
        for (int i = 0; i < loops; i++) sum += call();
        long elapsed = Stopwatch.GetTimestamp() - start, allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        sink ^= sum;
        return new(elapsed * 1000.0 / Stopwatch.Frequency / loops, (double)allocated / loops,
            GC.CollectionCount(0) - gc0 + GC.CollectionCount(1) - gc1 + GC.CollectionCount(2) - gc2);
    }

    private static double Median(IEnumerable<double> values)
    {
        double[] sorted = values.Order().ToArray();
        return sorted.Length % 2 == 0 ? (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2 : sorted[sorted.Length / 2];
    }

    private static void Benchmark(int seed, int n, string mode, int limit, Func<long> baseline, Func<long> current, Func<long> page)
    {
        // Warm both implementations and page. Use the same fixed batch size in every paired trial.
        GC.Collect();
        for (int i = 0; i < 4; i++) { sink ^= baseline(); sink ^= current(); sink ^= page(); }
        double estimate = Median(Enumerable.Range(0, 3).Select(_ => Measure(baseline, 1).Ms));
        int loops = Math.Clamp((int)Math.Ceiling(40 / Math.Max(estimate, 0.01)), 1, 256);
        var old = new Sample[12]; var candidate = new Sample[12]; var subsequent = new Sample[12];
        for (int i = 0; i < old.Length; ++i)
        {
            if ((i + seed) % 2 == 0) { old[i] = Measure(baseline, loops); candidate[i] = Measure(current, loops); }
            else { candidate[i] = Measure(current, loops); old[i] = Measure(baseline, loops); }
            subsequent[i] = Measure(page, loops);
            Console.WriteLine(FormattableString.Invariant($"ab_sample seed={seed} n={n} mode={mode} limit={limit} pair={i} order={((i+seed)%2==0?"AB":"BA")} loops={loops} baseline_ms={old[i].Ms:F6} current_ms={candidate[i].Ms:F6} page_ms={subsequent[i].Ms:F6} baseline_bytes={old[i].Bytes:F0} current_bytes={candidate[i].Bytes:F0} page_bytes={subsequent[i].Bytes:F0} gc={old[i].Collections},{candidate[i].Collections},{subsequent[i].Collections}"));
        }
        Console.WriteLine(FormattableString.Invariant($"ab_summary seed={seed} n={n} mode={mode} limit={limit} baseline_ms={Median(old.Select(x=>x.Ms)):F6} current_ms={Median(candidate.Select(x=>x.Ms)):F6} page_ms={Median(subsequent.Select(x=>x.Ms)):F6} median_pair_ratio={Median(old.Zip(candidate,(a,b)=>b.Ms/a.Ms)):F6} baseline_bytes={Median(old.Select(x=>x.Bytes)):F0} current_bytes={Median(candidate.Select(x=>x.Bytes)):F0} page_bytes={Median(subsequent.Select(x=>x.Bytes)):F0}"));
    }
}
