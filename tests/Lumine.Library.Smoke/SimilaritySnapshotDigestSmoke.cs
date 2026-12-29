using System.Security.Cryptography;
using Lumine.Core.Similarity;
using Lumine.Library;

internal static class SimilaritySnapshotDigestSmoke
{
    private const string Catalog = "digest-fixture";
    private const long Library = 17;

    private static void Require(bool ok, string why)
    {
        if (!ok) throw new InvalidOperationException("Similarity snapshot digest: " + why);
    }

    private static void WriteFingerprint(BinaryWriter writer, SimilarityFingerprint f)
    {
        writer.Write(f.D64);
        writer.Write(f.P63);
        writer.Write(f.P255A);
        writer.Write(f.P255B);
        writer.Write(f.P255C);
        writer.Write(f.P255D);
    }

    // Independent byte-stream oracle; BinaryWriter specifies little-endian
    // primitive encoding and does not share the production block serializer.
    private static string PrimaryHash(SimilarityCandidateRow[] rows)
    {
        using var bytes = new MemoryStream(checked(rows.Length * 64));
        using var writer = new BinaryWriter(bytes);
        foreach (var row in rows)
        {
            writer.Write(row.AssetId);
            writer.Write(row.SourceRevision);
            WriteFingerprint(writer, row.Fingerprint);
        }
        writer.Flush();
        return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length))));
    }

    private static string BackgroundHash(SimilarityBackgroundRow[] rows)
    {
        using var bytes = new MemoryStream(checked(rows.Length * 113));
        using var writer = new BinaryWriter(bytes);
        foreach (var row in rows)
        {
            writer.Write(row.AssetId);
            writer.Write(row.Revision);
            writer.Write((byte)(row.Alternate.HasValue ? 2 : 1));
            WriteFingerprint(writer, row.Primary);
            WriteFingerprint(writer, row.Alternate ?? default);
        }
        writer.Flush();
        return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length))));
    }

    private static SimilarityCatalogSnapshot Primary(SimilarityCandidateRow[] rows, string catalog=Catalog, long library=Library) =>
        new(catalog, library, rows.Length + 4L, 1, 1, rows);

    private static SimilarityBackgroundSnapshot Background(SimilarityBackgroundRow[] rows, string catalog=Catalog, long library=Library) =>
        new(catalog, library, rows.Length + 3L, rows);

    private static void Check(SimilarityCandidateRow[] rows, SimilarityBackgroundRow[] background)
    {
        var primary = Primary(rows);
        var secondary = Background(background);
        var p = primary.GetEvidence();
        var b = secondary.GetEvidence();
        Require(p == new SimilaritySnapshotEvidence(Catalog, Library, SimilarityDescriptorContract.Version,
            rows.Length + 4L, rows.Length, 1, 1, PrimaryHash(rows)), "primary bytes and coverage");
        Require(b == new SimilarityBackgroundSnapshotEvidence(Catalog, Library, SimilarityDescriptorContract.Version,
            SimilarityBackgroundDescriptorContract.Version, background.Length + 3L, background.Length,
            background.LongCount(x => x.Alternate.HasValue), BackgroundHash(background)), "background bytes and coverage");
        Require(primary.GetEvidence() == p && secondary.GetEvidence() == b, "repeat determinism");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        ExpectCancelled(() => primary.GetEvidence(cancelled.Token));
        ExpectCancelled(() => secondary.GetEvidence(cancelled.Token));
    }

    private static void ExpectCancelled(Action call)
    {
        try { call(); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Pre-cancelled snapshot digest was not cancelled.");
    }

    internal static void Run()
    {
        var random = new Random(873);
        ulong Next()
        {
            Span<byte> data = stackalloc byte[8];
            random.NextBytes(data);
            return BitConverter.ToUInt64(data);
        }
        SimilarityFingerprint Fingerprint() => new(Next(), Next() >> 1, Next(), Next(), Next(), Next() >> 1);
        var rows = new SimilarityCandidateRow[8193];
        var background = new SimilarityBackgroundRow[rows.Length];
        for (int i=0; i<rows.Length; ++i)
        {
            var f=Fingerprint();
            rows[i]=new(2L*i+1, i%17+1, f);
            background[i]=new(rows[i].AssetId, rows[i].SourceRevision, f, i%3==0 ? null : Fingerprint());
        }

        foreach (int n in new[]{0,1,63,64,65,127,128,129,1023,1024,1025,8192,8193})
            Check(rows[..n], background[..n]);

        var primaryHash=Primary(rows).GetEvidence();
        var backgroundHash=Background(background).GetEvidence();
        foreach (int i in new[]{0,63,64,127,128,1023,1024,8192})
        {
            // Separate revision, fingerprint, and optional-background changes
            // at both full and partial block boundaries.
            var changed=rows.ToArray();
            changed[i]=changed[i] with {SourceRevision=changed[i].SourceRevision+1};
            var changedBackground=background.ToArray();
            changedBackground[i]=changedBackground[i] with {Alternate=changedBackground[i].Alternate.HasValue ? null : Fingerprint()};
            Check(changed, changedBackground);
            Require(Primary(changed).GetEvidence()!=primaryHash &&
                Background(changedBackground).GetEvidence()!=backgroundHash, "revision/alternate mutation changes evidence");
            changed[i]=rows[i] with {Fingerprint=rows[i].Fingerprint with {D64=rows[i].Fingerprint.D64^1UL}};
            changedBackground[i]=background[i] with {Primary=changed[i].Fingerprint};
            Check(changed, changedBackground);
            Require(Primary(changed).GetEvidence()!=primaryHash &&
                Background(changedBackground).GetEvidence()!=backgroundHash, "primary fingerprint mutation changes evidence");
        }
        Check(rows[..129],background[..129].Select(x=>x with {Alternate=null}).ToArray());
        Check(rows[..129],background[..129].Select(x=>x with {Alternate=x.Primary}).ToArray());
        // Scope is a separate immutable evidence field, not part of row bytes.
        var foreign=Primary(rows, "foreign", Library+1).GetEvidence();
        var foreignBg=Background(background, "foreign", Library+1).GetEvidence();
        Require(foreign.ReadyRowsSha256==primaryHash.ReadyRowsSha256 && foreign!=primaryHash &&
            foreignBg.RowsSha256==backgroundHash.RowsSha256 && foreignBg!=backgroundHash, "scope retained independently");
        Console.WriteLine("[similarity-snapshot-digest] PASS exact canonical bytes, block boundaries, row mutations, opaque/transparent, scope, pre-cancellation");
    }
}
