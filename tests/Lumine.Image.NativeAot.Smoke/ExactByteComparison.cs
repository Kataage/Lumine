using System.Buffers;
using System.Security.Cryptography;
using Lumine.Core;

namespace Lumine.Image.SimilarityExperiment;

// Explicit exact-byte comparison candidate, research only.
// Content identity is independent of the catalog's fast change identity.
// Never expose paths outside the already authorized scope in product.
internal static class ExactByteComparison
{
    private const int ChunkBytes = 64 * 1024;
    private const long FixtureBudget = 2L * 1024 * 1024;
    private sealed record Stamp(string Path, long Size, long Modified, string Identity);
    private sealed record Digest(string Hex, long BytesRead);
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("#843 exact bytes: " + message);
    }
    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkBytes, FileOptions.SequentialScan);

    private static Stamp Capture(string path)
    {
        using var stream = Open(path);
        var info = new FileInfo(path);
        var identity = FileSourceIdentityProbe.ReadFast(stream)
            ?? throw new InvalidOperationException("Fixture requires a fast Windows source identity.");
        Require(identity.IsFastIdentity && identity.BytesHashed == 0, "change identity is not a content hash");
        Require(stream.Length == info.Length, "capture size");
        return new(path, stream.Length, info.LastWriteTimeUtc.Ticks, identity.Value);
    }

    private static void Validate(FileStream stream, Stamp expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var info = new FileInfo(expected.Path);
        var actual = FileSourceIdentityProbe.ReadFast(stream, token);
        if (!info.Exists || info.Length != expected.Size || stream.Length != expected.Size ||
            info.LastWriteTimeUtc.Ticks != expected.Modified || actual is null ||
            !string.Equals(actual.Value, expected.Identity, StringComparison.Ordinal))
            throw new IOException("Stale or unverifiable source; do not claim equality.");
    }
    private static void CheckBudget(long size, long limit)
    {
        if (size < 0 || limit < 0 || size > limit)
            throw new ArgumentOutOfRangeException(nameof(limit), "Explicit byte budget exceeded.");
    }

    private static Digest Hash(Stamp expected, long budget, Action<long>? afterChunk = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        CheckBudget(expected.Size, budget);
        using var stream = Open(expected.Path);
        Validate(stream, expected, token);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            long read = 0;
            while (read < expected.Size)
            {
                token.ThrowIfCancellationRequested();
                int n = (int)Math.Min(ChunkBytes, expected.Size - read);
                stream.ReadExactly(buffer.AsSpan(0, n));
                sha.AppendData(buffer.AsSpan(0, n));
                read += n;
                afterChunk?.Invoke(read);
            }
            token.ThrowIfCancellationRequested();
            Require(stream.ReadByte() == -1, "unexpected trailing data");
            Validate(stream, expected, token);
            return new(Convert.ToHexString(sha.GetHashAndReset()), read);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    // Hash equality is only a candidate filter. Both paths remain guarded
    // simultaneously through the final byte check. Count total bytes across
    // both inputs in the explicit compare budget. A changed/unavailable file
    // is an error (unknown), not a negative match.
    private static bool EqualBytes(Stamp a, Stamp b, long budget, Action<long>? afterChunk = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        CheckBudget(checked(a.Size + b.Size), budget);
        using var left = Open(a.Path);
        using var right = Open(b.Path);
        Validate(left, a, token);
        Validate(right, b, token);
        if (a.Size != b.Size) return false;
        byte[] x = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        byte[] y = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            long read = 0;
            bool equal = true;
            while (read < a.Size)
            {
                token.ThrowIfCancellationRequested();
                int n = (int)Math.Min(ChunkBytes, a.Size - read);
                left.ReadExactly(x.AsSpan(0, n));
                right.ReadExactly(y.AsSpan(0, n));
                read += n;
                equal = x.AsSpan(0, n).SequenceEqual(y.AsSpan(0, n));
                afterChunk?.Invoke(read);
                token.ThrowIfCancellationRequested();
                if (!equal) break;
            }
            if (equal)
                Require(left.ReadByte() == -1 && right.ReadByte() == -1, "unexpected trailing data");
            Validate(left, a, token);
            Validate(right, b, token);
            return equal;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(x, clearArray: true);
            ArrayPool<byte>.Shared.Return(y, clearArray: true);
        }
    }

    internal static void Run(string root)
    {
        string dir = Path.Combine(root, "exact-bytes");
        Directory.CreateDirectory(dir);
        string a = Path.Combine(dir, "a.bin"), b = Path.Combine(dir, "b.bin"),
            c = Path.Combine(dir, "different.bin"), d = Path.Combine(dir, "short.bin"),
            e = Path.Combine(dir, "empty.bin"), f = Path.Combine(dir, "empty-copy.bin");
        byte[] bytes = new byte[ChunkBytes * 3 + 17];
        new Random(843).NextBytes(bytes);
        File.WriteAllBytes(a, bytes); File.Copy(a, b);
        byte[] different = (byte[])bytes.Clone();
        different[^1] ^= 1; File.WriteAllBytes(c, different);
        File.WriteAllBytes(d, bytes.AsSpan(0, bytes.Length - 1).ToArray());
        File.WriteAllBytes(e, []); File.WriteAllBytes(f, []);
        var sa = Capture(a); var sb = Capture(b); var sc = Capture(c);
        var ha = Hash(sa, FixtureBudget);
        var hb = Hash(sb, FixtureBudget);
        Require(ha.Hex == hb.Hex && ha.Hex == Convert.ToHexString(SHA256.HashData(bytes)) &&
            ha.BytesRead == bytes.Length && hb.BytesRead == bytes.Length, "streaming SHA independent oracle");
        Require(Hash(sc, FixtureBudget).Hex != ha.Hex, "one changed byte");
        Require(EqualBytes(sa, sb, FixtureBudget), "copy equality under dual guard");
        // Exercise the final check even for an intentionally supplied
        // false candidate: a fingerprint match is not proof of byte equality.
        Require(!EqualBytes(sa, sc, FixtureBudget), "same-size nonidentical candidate rejected at final byte");
        Require(!EqualBytes(sa, Capture(d), FixtureBudget), "different lengths");
        Require(EqualBytes(Capture(e), Capture(f), 0), "zero-byte file equality (not an image claim)");
        try
        {
            _ = Hash(sa, sa.Size - 1);
            throw new InvalidOperationException("hash byte budget ignored");
        }
        catch (ArgumentOutOfRangeException) { }
        try
        {
            _ = EqualBytes(sa, sb, sa.Size + sb.Size - 1);
            throw new InvalidOperationException("combined byte budget ignored");
        }
        catch (ArgumentOutOfRangeException) { }
        using (var stop = new CancellationTokenSource())
        {
            long observed = 0;
            try
            {
                _ = Hash(sa, FixtureBudget, token: stop.Token, afterChunk: n => { observed = n; stop.Cancel(); });
                throw new InvalidOperationException("hash cancellation ignored");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            { Require(observed == ChunkBytes, "hash cancellation after first actual chunk"); }
        }
        using (var stop = new CancellationTokenSource())
        {
            long observed = 0;
            try
            {
                _ = EqualBytes(sa, sb, FixtureBudget, token: stop.Token, afterChunk: n => { observed = n; stop.Cancel(); });
                throw new InvalidOperationException("comparison cancellation ignored");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            { Require(observed == ChunkBytes, "comparison cancellation after first actual chunk"); }
        }
        Require(EqualBytes(sa, sb, FixtureBudget), "retry after cancellation");
        using (var guard = Open(a))
        {
            try
            {
                using var writer = new FileStream(a, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                throw new InvalidOperationException("stable guard allowed a writer");
            }
            catch (IOException) { }
        }
        // Replace content after capturing the expected source; no stale
        // fingerprint is returned. Both handles are closed before mutation.
        File.AppendAllText(b, "changed");
        try
        {
            _ = EqualBytes(sa, sb, FixtureBudget);
            throw new InvalidOperationException("stale compare accepted");
        }
        catch (IOException) { }
        try
        {
            _ = Hash(sb, FixtureBudget);
            throw new InvalidOperationException("stale digest accepted");
        }
        catch (IOException) { }
        Require(!EqualBytes(sa, Capture(b), FixtureBudget), "fresh changed source not equal");
        Require(File.ReadAllBytes(a).SequenceEqual(bytes), "original bytes unchanged");
        // Direct production verifier, not just the retained research code.
        Lumine.Image.FullResolutionSource Source(Stamp s)=>new(s.Path,s.Size,s.Modified,s.Identity);
        var verified=Lumine.Image.Similarity.SimilarityByteVerifier.CompareAndObserveAsync(
            Source(sa),Source(Capture(a)),FixtureBudget,async (evidence,ct)=>
            {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var writer=new FileStream(a,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);
                    throw new InvalidOperationException("product observation guard released");
                }
                catch(IOException){}
                return evidence;
            }).GetAwaiter().GetResult();
        Require(verified.Identical&&verified.Sha256==ha.Hex&&verified.ComparedBytesPerSource==bytes.Length,
            "product byte equality and SHA independent oracle");
        var rejected=Lumine.Image.Similarity.SimilarityByteVerifier.CompareAndObserveAsync(
            Source(sa),Source(sc),FixtureBudget,(value,_)=>Task.FromResult(value)).GetAwaiter().GetResult();
        Require(!rejected.Identical&&rejected.Sha256 is null&&rejected.ComparedBytesPerSource==bytes.Length,
            "product last-byte mismatch");
        try
        {
            _=Lumine.Image.Similarity.SimilarityByteVerifier.CompareAndObserveAsync(
                Source(sa),Source(sc),sa.Size+sc.Size-1,(value,_)=>Task.FromResult(value)).GetAwaiter().GetResult();
            throw new InvalidOperationException("product combined budget ignored");
        }
        catch(ArgumentOutOfRangeException){}
        bool productCallbackObserved=false;
        try
        {
            _=Lumine.Image.Similarity.SimilarityByteVerifier.CompareAndObserveAsync(
                Source(sa),Source(sb),FixtureBudget,(value,_)=>{productCallbackObserved=true;return Task.FromResult(value);})
                .GetAwaiter().GetResult();
            throw new InvalidOperationException("product stale source accepted");
        }
        catch(IOException){Require(!productCallbackObserved,"product stale result not productCallbackObserved");}
        Console.WriteLine("[similarity-843-product-exact-bytes] PASS actual product verifier, dual guard, SHA, mismatch, budget and stale rejection");
        Console.WriteLine("[similarity-843-exact-bytes] PASS streaming SHA, dual guard byte verification, combined budgets, cancellation/retry, stale rejection and original preservation");
    }
}
