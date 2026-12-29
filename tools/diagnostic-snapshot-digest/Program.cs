using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Lumine.Core.Similarity;
using B = Baseline.Library;
using C = Candidate.Library;

internal static class Program
{
    private static int sink;

    private static void Must(bool value, string name)
    {
        if (!value) throw new InvalidOperationException(name);
    }

    private static void Cancelled(Action action)
    {
        try { action(); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Pre-cancelled digest did not stop.");
    }

    private static string HashRows(SimilarityCandidateRow[] rows)
    {
        using var stream = new MemoryStream(checked(rows.Length * 64));
        using var writer = new BinaryWriter(stream);
        foreach (var row in rows)
        {
            writer.Write(row.AssetId);
            writer.Write(row.SourceRevision);
            Write(writer, row.Fingerprint);
        }
        writer.Flush();
        return Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length))));
    }

    private static string HashBackground(C.SimilarityBackgroundRow[] rows)
    {
        using var stream = new MemoryStream(checked(rows.Length * 113));
        using var writer = new BinaryWriter(stream);
        foreach (var row in rows)
        {
            writer.Write(row.AssetId);
            writer.Write(row.Revision);
            writer.Write((byte)(row.Alternate.HasValue ? 2 : 1));
            Write(writer, row.Primary);
            Write(writer, row.Alternate ?? default);
        }
        writer.Flush();
        return Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length))));
    }

    private static void Write(BinaryWriter writer, SimilarityFingerprint f)
    {
        writer.Write(f.D64);
        writer.Write(f.P63);
        writer.Write(f.P255A);
        writer.Write(f.P255B);
        writer.Write(f.P255C);
        writer.Write(f.P255D);
    }

    private static void Validate(SimilarityCandidateRow[] rows, C.SimilarityBackgroundRow[] background,
        string catalog = "fixture", long library = 17)
    {
        var bRows = background.Select(x => new B.SimilarityBackgroundRow(x.AssetId, x.Revision, x.Primary, x.Alternate)).ToArray();
        var p = new B.SimilarityCatalogSnapshot(catalog, library, rows.Length + 3L, 1, 2, rows);
        var q = new C.SimilarityCatalogSnapshot(catalog, library, rows.Length + 3L, 1, 2, rows);
        var pb = new B.SimilarityBackgroundSnapshot(catalog, library, rows.Length + 3L, bRows);
        var qb = new C.SimilarityBackgroundSnapshot(catalog, library, rows.Length + 3L, background);
        var a = p.GetEvidence(); var b = q.GetEvidence();
        var aa = pb.GetEvidence(); var bb = qb.GetEvidence();
        Must(a.ReadyRowsSha256 == b.ReadyRowsSha256 && b.ReadyRowsSha256 == HashRows(rows) &&
             a.CatalogIdentity == b.CatalogIdentity && a.LibraryId == b.LibraryId && a.DescriptorVersion == b.DescriptorVersion &&
             a.Total == b.Total && a.Ready == b.Ready && a.Unsupported == b.Unsupported && a.Invalid == b.Invalid,
             "primary independent exact-byte digest/coverage mismatch");
        Must(aa.RowsSha256 == bb.RowsSha256 && bb.RowsSha256 == HashBackground(background) &&
             aa.CatalogIdentity == bb.CatalogIdentity && aa.LibraryId == bb.LibraryId &&
             aa.PrimaryVersion == bb.PrimaryVersion && aa.BackgroundVersion == bb.BackgroundVersion &&
             aa.PrimaryReady == bb.PrimaryReady && aa.Analyzed == bb.Analyzed && aa.Transparent == bb.Transparent,
             "background independent exact-byte digest/coverage mismatch");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Cancelled(() => p.GetEvidence(cts.Token)); Cancelled(() => q.GetEvidence(cts.Token));
        Cancelled(() => pb.GetEvidence(cts.Token)); Cancelled(() => qb.GetEvidence(cts.Token));
    }

    private static int Main(string[] args)
    {
        if (args.Length != 1 || !int.TryParse(args[0], CultureInfo.InvariantCulture, out int seed))
            throw new ArgumentException("One numeric fixture seed required.");
        Must(!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported, "not NativeAOT");
        var rng = new Random(seed);
        ulong Next()
        {
            Span<byte> bytes = stackalloc byte[8];
            rng.NextBytes(bytes);
            return BitConverter.ToUInt64(bytes);
        }
        SimilarityFingerprint Fingerprint() => new(Next(), Next() >> 1, Next(), Next(), Next(), Next() >> 1);
        var rows = new SimilarityCandidateRow[400000];
        var bg = new C.SimilarityBackgroundRow[rows.Length];
        for (int i = 0; i < rows.Length; i++)
        {
            var f = Fingerprint();
            rows[i] = new(i + 1, i % 17 + 1, f);
            bg[i] = new(i + 1, i % 17 + 1, f, i % 3 == 0 ? null : Fingerprint());
        }

        foreach (int n in new[] { 0,1,63,64,65,127,128,129,1023,1024,1025,4000,10000,100000,400000 })
            Validate(rows[..n], bg[..n]);
        var smallRows = rows[..129]; var smallBg = bg[..129];
        var baseline = new C.SimilarityCatalogSnapshot("fixture",1,129,0,0,smallRows).GetEvidence().ReadyRowsSha256;
        var baselineBg = new C.SimilarityBackgroundSnapshot("fixture",1,129,smallBg).GetEvidence().RowsSha256;
        foreach (var i in new[] { 0,63,64,127,128 })
        {
            var changed = smallRows.ToArray(); var changedBg = smallBg.ToArray();
            changed[i] = changed[i] with { SourceRevision = changed[i].SourceRevision + 1 };
            changedBg[i] = changedBg[i] with { Alternate = changedBg[i].Alternate is null ? Fingerprint() : null };
            Validate(changed, changedBg);
            Must(new C.SimilarityCatalogSnapshot("fixture",1,129,0,0,changed).GetEvidence().ReadyRowsSha256 != baseline &&
                new C.SimilarityBackgroundSnapshot("fixture",1,129,changedBg).GetEvidence().RowsSha256 != baselineBg,
                "boundary change not observed");
        }
        Validate(smallRows, smallBg.Select(x => x with { Alternate = null }).ToArray());
        Validate(smallRows, smallBg.Select(x => x with { Alternate = x.Primary }).ToArray());
        Console.WriteLine(FormattableString.Invariant($"digest_oracle_pass seed={seed} boundaries=15 mutations=5 opaque_and_transparent=true precancel=true"));

        foreach (int n in new[] {4000,10000,100000,400000})
        {
            var rr = rows[..n]; var cc = bg[..n];
            var bb = cc.Select(x => new B.SimilarityBackgroundRow(x.AssetId,x.Revision,x.Primary,x.Alternate)).ToArray();
            var old = new B.SimilarityCatalogSnapshot("fixture",1,n+3,1,2,rr);
            var current = new C.SimilarityCatalogSnapshot("fixture",1,n+3,1,2,rr);
            var oldBg = new B.SimilarityBackgroundSnapshot("fixture",1,n+3,bb);
            var currentBg = new C.SimilarityBackgroundSnapshot("fixture",1,n+3,cc);
            Bench(seed,n,"primary",() => old.GetEvidence().ReadyRowsSha256,() => current.GetEvidence().ReadyRowsSha256);
            Bench(seed,n,"background",() => oldBg.GetEvidence().RowsSha256,() => currentBg.GetEvidence().RowsSha256);
        }
        Console.WriteLine(FormattableString.Invariant($"digest_ab_pass seed={seed} checksum={sink}"));
        return 0;
    }

    private readonly record struct Sample(double Ms,double Bytes,int Gc);
    private static Sample Measure(Func<string> call,int loops)
    {
        int gc=GC.CollectionCount(0)+GC.CollectionCount(1)+GC.CollectionCount(2);
        long allocated=GC.GetAllocatedBytesForCurrentThread(),start=Stopwatch.GetTimestamp();
        for(int i=0;i<loops;i++)sink^=call()[i%64];
        return new((Stopwatch.GetTimestamp()-start)*1000.0/Stopwatch.Frequency/loops,
            (GC.GetAllocatedBytesForCurrentThread()-allocated)/(double)loops,
            GC.CollectionCount(0)+GC.CollectionCount(1)+GC.CollectionCount(2)-gc);
    }

    private static double Median(IEnumerable<double> values)
    {
        var v=values.Order().ToArray();
        return v.Length%2==0?(v[v.Length/2]+v[v.Length/2-1])/2:v[v.Length/2];
    }

    private static void Bench(int seed,int n,string mode,Func<string> baseline,Func<string> candidate)
    {
        GC.Collect();
        for(int i=0;i<4;i++)Must(baseline()==candidate(),"warmup digest mismatch");
        int loops=Math.Clamp((int)Math.Ceiling(40/Math.Max(Median(Enumerable.Range(0,3).Select(_=>Measure(baseline,1).Ms)),0.01)),1,256);
        var a=new Sample[12];var b=new Sample[12];
        for(int i=0;i<a.Length;i++)
        {
            if((i+seed)%2==0){a[i]=Measure(baseline,loops);b[i]=Measure(candidate,loops);}
            else{b[i]=Measure(candidate,loops);a[i]=Measure(baseline,loops);}
            Console.WriteLine(FormattableString.Invariant($"digest_sample seed={seed} n={n} mode={mode} pair={i} order={((i+seed)%2==0?"AB":"BA")} loops={loops} baseline_ms={a[i].Ms:F6} current_ms={b[i].Ms:F6} baseline_bytes={a[i].Bytes:F0} current_bytes={b[i].Bytes:F0} gc={a[i].Gc},{b[i].Gc}"));
        }
        Console.WriteLine(FormattableString.Invariant($"digest_summary seed={seed} n={n} mode={mode} baseline_ms={Median(a.Select(x=>x.Ms)):F6} current_ms={Median(b.Select(x=>x.Ms)):F6} pair_ratio={Median(a.Zip(b,(x,y)=>y.Ms/x.Ms)):F6} baseline_bytes={Median(a.Select(x=>x.Bytes)):F0} current_bytes={Median(b.Select(x=>x.Bytes)):F0}"));
    }
}
