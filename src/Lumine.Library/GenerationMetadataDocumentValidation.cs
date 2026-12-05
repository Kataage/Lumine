using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Lumine.Core.GenerationMetadata;

namespace Lumine.Library;

// Validate every nested evidence collection before serialization and after readback.
// This bounds logical traversal, not the allocator/RSS or arbitrary hostile CLR implementations.
// Unknown strings are preserved, not reinterpreted as commands or paths.
internal static class GenerationMetadataDocumentValidation
{
    internal static void Validate(MetadataDocument document, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (document.Source is null ||
            !document.IsCurrent(document.Source, GenerationMetadataVersions.ParserVersion) ||
            !Enum.IsDefined(document.Status) || !Enum.IsDefined(document.Family))
            throw new InvalidDataException("Unsupported generation metadata contract or status.");
        var b = new Budget(token);
        b.Text(document.Container);
        b.Text(document.Source.Identity);
        b.Raw(document.RawText);
        b.Items(document.RawExif, 10_000, x =>
        {
            b.Text(x.Ifd);
            if (x.Offset < 0 || x.Bytes is null) Fail("Invalid EXIF evidence.");
            b.Binary(x.Bytes);
        });
        b.Items(document.Stages, 128, s =>
        {
            b.Text(s.Id);
            if (!Enum.IsDefined(s.Scope)) Fail("Unknown projection scope.");
            if (s.SeedDecimal is { } seed &&
                (!ulong.TryParse(seed, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                 seed != value.ToString(CultureInfo.InvariantCulture))) Fail("Seed is not canonical uint64 decimal.");
            b.Text(s.SeedDecimal, true); b.Text(s.Sampler, true); b.Text(s.Scheduler, true);
            Finite(s.Cfg);
            b.Items(s.Prompts, 16_384, p =>
            { b.Text(p.Role); b.Text(p.Text); b.Origin(p.Origin); });
            b.Items(s.Models, 16_384, m =>
            { b.Text(m.Name); b.Text(m.Role); b.Text(m.Hash, true); b.Origin(m.Origin); });
            b.Items(s.Loras, 16_384, l =>
            { b.Text(l.Name); b.Text(l.Role); Finite(l.Strength); b.Strings(l.DeclaredArguments); b.Origin(l.Origin); });
            b.Strings(s.Issues);
        });
        b.Outputs(document.Outputs);
        b.Strings(document.Issues);
        if (document.Graph is { } g)
        {
            b.Text(g.Status); b.Text(g.RawPrompt, true); b.Strings(g.RawWorkflows);
            b.Items(g.Stages, 128, s =>
            {
                b.Text(s.NodeId); b.Text(s.ClassType); b.Text(s.AddNoise, true);
                b.Text(s.Sampler, true); b.Text(s.Scheduler, true); b.Text(s.ReturnWithLeftoverNoise, true);
                Finite(s.Cfg); Finite(s.Denoise);
                b.Items(s.Positive, 16_384, p => { b.Text(p.NodeId); b.Text(p.Text); });
                b.Items(s.Negative, 16_384, p => { b.Text(p.NodeId); b.Text(p.Text); });
                b.Items(s.Models, 16_384, m => { b.Text(m.NodeId); b.Text(m.Name); b.Text(m.Role); });
                b.Items(s.Loras, 16_384, l => { b.Text(l.NodeId); b.Text(l.Name); b.Text(l.Role); Finite(l.Strength); });
                b.Strings(s.Issues);
                if (s.DeclaredLatentSize is { } size)
                {
                    b.Text(size.NodeId);
                    if (size.Width <= 0 || size.Height <= 0) Fail("Invalid declared latent size.");
                }
            });
            b.Outputs(g.Outputs); b.Strings(g.Issues);
        }
        if (document.Flat is { } f)
        {
            b.Text(f.Format); b.Text(f.Status); b.Text(f.Positive, true); b.Text(f.Negative, true);
            b.Text(f.Sampler, true); b.Text(f.Scheduler, true); b.Text(f.Model, true); b.Text(f.ModelHash, true);
            Finite(f.Cfg);
            b.Items(f.Fields, 512, x => { b.Text(x.Key); b.Text(x.Value); });
            b.Items(f.Loras, 16_384, x => { b.Text(x.Origin); b.Text(x.Name); b.Strings(x.Arguments); b.Text(x.Raw); });
            b.Items(f.Characters, 256, x => { b.Text(x.Role); b.Text(x.Text); b.Text(x.RawJson); });
            b.Raw(f.RawEntries); b.Strings(f.Issues);
        }
    }

    private static void Finite(double? value)
    {
        if (value is double n && !double.IsFinite(n)) Fail("Non-finite generation value.");
    }
    [DoesNotReturn]
    private static void Fail(string message) => throw new InvalidDataException(message);

    private sealed class Budget(CancellationToken token)
    {
        private const long MaxLogicalBytes = 64L * 1024 * 1024;
        private const int MaxValues = 262_144;
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        private long bytes;
        private int values;

        private void Charge(long n)
        {
            token.ThrowIfCancellationRequested();
            if (++values > MaxValues || n < 0 || n > MaxLogicalBytes - bytes)
                Fail("Generation metadata logical budget exceeded.");
            bytes += n;
        }

        internal void Text(string? text, bool optional = false)
        {
            if (text is null)
            {
                if (!optional) Fail("Null required generation metadata text.");
                Charge(0); return;
            }
            if (text.Length > 4 * 1024 * 1024) Fail("Generation metadata text too long.");
            try { Charge(StrictUtf8.GetByteCount(text)); }
            catch (EncoderFallbackException) { Fail("Invalid UTF-16 in generation metadata."); }
        }

        internal void Binary(byte[] value)
        {
            if (value.LongLength > 8 * 1024 * 1024) Fail("EXIF evidence too large.");
            Charge(value.LongLength);
        }

        internal void Items<T>(IReadOnlyList<T>? list, int limit, Action<T> visit) where T : class
        {
            if (list is null) Fail("Null generation metadata collection.");
            // Bound the loop to the observed count, even for custom collection implementations.
            int count = list.Count;
            if (count < 0 || count > limit) Fail("Invalid generation metadata collection size.");
            for (int i = 0; i < count; i++)
            {
                Charge(0);
                var value = list[i] ?? throw new InvalidDataException("Null generation metadata entry.");
                visit(value);
            }
        }

        internal void Strings(IReadOnlyList<string> list) => Items(list, 16_384, x => Text(x));

        internal void Raw(IReadOnlyList<PngTextEntry> list)
        {
            Items(list, 10_000, x =>
            {
                Text(x.Keyword); Text(x.Text); Text(x.ChunkType); Text(x.Language); Text(x.TranslatedKeyword);
                if (x.ChunkOffset < 0) Fail("Invalid raw metadata offset.");
            });
        }

        internal void Origin(MetadataProvenance? origin)
        {
            if (origin is null) throw new InvalidDataException("Missing generation provenance.");
            Text(origin.Container); Text(origin.Key); Text(origin.NodeId, true); Text(origin.Role, true);
            if (origin.Offset < -1) Fail("Invalid provenance offset.");
        }

        internal void Outputs(IReadOnlyList<GraphOutput> outputs) =>
            Items(outputs, 128, x => { Text(x.NodeId); Strings(x.StageIds); });
    }
}
