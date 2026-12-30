using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Image;
using NetVips;

// Isolate the existing native lazy thumbnail path from the WebP encoder.
// The explicit small materialization is diagnostic only; no pipeline change.
internal static class NativeThumbnailStageProbe
{
    public static void Run(string root, string arm, string profileName)
    {
        if (arm is not ("A" or "B")) throw new ArgumentException("Unknown arm.");
        var profile = profileName switch
        {
            "small" => ThumbnailProfiles.GridSmall,
            "medium" => ThumbnailProfiles.GridMedium,
            _ => throw new ArgumentException("Unknown thumbnail profile.")
        };

        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        for (var index = 0; index < 16; index++)
        {
            var path = Path.Combine(root, index.ToString("D2", CultureInfo.InvariantCulture) + ".png");
            var start = Stopwatch.GetTimestamp();
            using var thumbnail = NetVips.Image.Thumbnail(path,
                profile.MaxWidth,
                height: profile.MaxHeight,
                size: Enums.Size.Down,
                noRotate: false,
                linear: profile.LinearLight,
                outputProfile: "srgb",
                failOn: Enums.FailOn.Error);
            var setupMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

            var copyStart = Stopwatch.GetTimestamp();
            using var memory = arm == "B" ? thumbnail.CopyMemory() : null;
            var materializeMs = Stopwatch.GetElapsedTime(copyStart).TotalMilliseconds;
            var encodeStart = Stopwatch.GetTimestamp();
            var encoded = (memory ?? thumbnail).WebpsaveBuffer(
                q: profile.Quality, smartSubsample: true, keep: Enums.ForeignKeep.None);
            var encodeMs = Stopwatch.GetElapsedTime(encodeStart).TotalMilliseconds;
            var totalMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

            using var decoded = NetVips.Image.NewFromBuffer(encoded, "");
            if (decoded.Height != profile.MaxHeight || decoded.Width < 1
                || decoded.Width > profile.MaxWidth || decoded.Bands != 3)
                throw new InvalidOperationException("Unexpected thumbnail dimensions or bands.");
            var rawDigest = Convert.ToHexString(SHA256.HashData(decoded.WriteToMemory<byte>()));
            var encodedDigest = Convert.ToHexString(SHA256.HashData(encoded));
            Console.WriteLine(FormattableString.Invariant(
                $"[native-stage] arm={arm} profile={profileName} index={index} setup_ms={setupMs:F3} materialize_ms={materializeMs:F3} encode_ms={encodeMs:F3} total_ms={totalMs:F3} bytes={encoded.Length} width={decoded.Width} height={decoded.Height} raw={rawDigest} encoded={encodedDigest}"));
        }
        using var process = Process.GetCurrentProcess();
        Console.WriteLine(FormattableString.Invariant(
            $"[native-stage-resources] arm={arm} profile={profileName} peak_ws={process.PeakWorkingSet64} vips_highwater={NetVips.Stats.MemHighwater}"));
    }
}
