using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lumine.Image;

// v4 cache keys are a persistence contract, not merely an in-memory hash.
// Keep this independent of the optimized implementation.
internal static class ThumbnailKeyContractSmoke
{
    internal static void Run()
    {
        if (ThumbnailCache.GeneratorVersion != 4)
        {
            throw new InvalidOperationException("Review the persisted cache key contract before changing its version.");
        }

        var source = new ThumbnailSource(long.MaxValue, long.MaxValue, "synthetic.png",
            long.MaxValue, long.MinValue);
        var profile = new ThumbnailProfile("grid-small", int.MaxValue, 1, 100, int.MaxValue);
        string?[] identities = [null, "", "ntfs-usn:0123456789abcdef:fedcba9876543210",
            "win-fileid-v1:" + new string('a', 64), "sha256:" + new string('b', 64),
            "日本語-é-😀", "\ud800", new string('c', 510), new string('絵', 512), new string('x', 4096)];
        string[] names = ["grid-small", "日本語-😀", "\udc00", new string('a', 512), new string('絵', 1000)];

        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "ja-JP", "tr-TR", "ar-SA" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                foreach (var identity in identities)
                foreach (var name in names)
                foreach (var linear in new[] { false, true })
                {
                    Verify(source with { SourceIdentity = identity }, profile with { Id = name, LinearLight = linear });
                }
            }

            // Exact stack/fallback transition with a valid UTF-8 multi-byte suffix.
            var prefix = source with { SourceIdentity = "絵😀" };
            var bytes = Encoding.UTF8.GetByteCount(LegacyPayload(prefix, profile));
            foreach (var target in new[] { 511, 512, 513, 1024 })
            {
                Verify(prefix with { SourceIdentity = prefix.SourceIdentity + new string('x', target - bytes) }, profile);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
        Console.WriteLine("[thumbnail-key-contract] v4 legacy SHA-256 / Unicode / bounded buffer parity PASS");
    }

    private static string LegacyPayload(ThumbnailSource source, ThumbnailProfile profile) =>
        string.Create(CultureInfo.InvariantCulture,
            $"4|{source.AssetId}|{source.SourceRevision}|{source.FileSize}|{source.ModifiedAtUtcTicks}|{source.SourceIdentity ?? "-"}|{profile.Id}|{profile.Version}|{profile.MaxWidth}|{profile.MaxHeight}|{profile.Quality}|linear={profile.LinearLight}");

    private static void Verify(ThumbnailSource source, ThumbnailProfile profile)
    {
        var expected = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(LegacyPayload(source, profile)))).ToLowerInvariant();
        if (!string.Equals(ThumbnailCache.GetCacheKey(source, profile), expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Persisted thumbnail cache key changed.");
        }
    }
}
