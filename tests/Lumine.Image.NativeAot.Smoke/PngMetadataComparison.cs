using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using NetVips;

namespace Lumine.Image.MetadataExperiment;

internal static class PngMetadataComparison
{
    private sealed record Fixture(string Name, byte[] Png, (string Key, string Text)[] Expected, bool Invalid = false);

    internal static void Run(string root)
    {
        var directory = Path.Combine(root, "generation-metadata-experiment");
        Directory.CreateDirectory(directory);
        const string graph = "{\"4\":{\"class_type\":\"KSampler\",\"inputs\":{\"seed\":18446744073709551615}}}";
        const string workflow = "{\"nodes\":[{\"id\":4}]}";
        const string parameters = "portrait\nNegative prompt: blur\nSteps: 25, Sampler: Euler, CFG scale: 7, Seed: 18446744073709551615, Model: example";
        const string novel = "{\"prompt\":\"portrait\",\"seed\":42}";
        const string jp = "日本語タグ";
        var comfy = Text("prompt", graph);
        var work = Text("workflow", workflow);
        var forge = Text("parameters", parameters);
        var n = Text("Comment", novel);
        var latin = Text("Comment", "café");
        var z = ZipText("Comment", "compressed café");
        var intl = International("Description", jp, false);
        var intlZip = International("Description", jp, true);
        var dup1 = Text("Comment", "first");
        var dup2 = Text("Comment", "second");
        var badCrc = (byte[])comfy.Clone();
        badCrc[^1] ^= 1;
        var badLength = (byte[])comfy.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(badLength, uint.MaxValue);
        var badZip = Chunk("zTXt", Join(Encoding.Latin1.GetBytes("Comment\0"), [0, 1, 2, 3]));
        var badUtf8 = Chunk("iTXt", Join(Encoding.ASCII.GetBytes("Description\0"), [0, 0, 0, 0, 0xff]));
        byte[] validMember=Compress(Encoding.ASCII.GetBytes("framing"));
        // Appended original Adler-32 can defeat a mere last-four-byte check.
        byte[] sameTrailer=Join(validMember,[0x41,0x42,0x43],validMember[^4..]);
        byte[] secondMember=Join(validMember,validMember);
        byte[] noTrailer=validMember[..^4];
        byte[] badAdler=(byte[])validMember.Clone(); badAdler[^1]^=1;
        byte[] Z(byte[] bytes)=>Chunk("zTXt",Join(Encoding.ASCII.GetBytes("Comment\0"),[0],bytes));
        byte[] I(byte[] bytes)=>Chunk("iTXt",Join(Encoding.ASCII.GetBytes("Description\0"),[1,0,0,0],bytes));
        var bomb = ZipText("Comment", new string('A', BoundedPngTextReader.MaxDecodedText + 1));
        var max = ZipText("Comment", new string('B', BoundedPngTextReader.MaxDecodedText));
        var largePixels = Pixels(1024, 1024);
        var smallPixels = Pixels(1, 1);
        // Public A1111 metadata only, original tEXt payload rewrapped in synthetic pixels.
        // sd-parsers pinned blob b394ebebaab7f2ce4a9c75be390e4ea19234d783.
        const string a1111="photo of a duck\nNegative prompt: monochrome\nSteps: 15, Sampler: UniPC, CFG scale: 5, Seed: 235284042, Size: 512x400, Model hash: c0d1994c73, Model: realistic_realisticVisionV20_v20";
        byte[] publishedChunk=Text("parameters",a1111);
        Require(BinaryPrimitives.ReadUInt32BigEndian(publishedChunk.AsSpan(publishedChunk.Length-4))==0xda506a2cu,"published A1111 original metadata CRC");
        using(var published=new MemoryStream(Png(smallPixels,[publishedChunk],[]),writable:false))
        {
            var entries=BoundedPngTextReader.Read(published).Entries;
            var parsed=FlatMetadataCandidate.Parse(entries);
            Require(parsed.Status=="recognized" && parsed.Format=="a1111-compatible" &&
                parsed.Positive=="photo of a duck" && parsed.Negative=="monochrome" &&
                parsed.Seed==235284042UL && parsed.Steps==15 && parsed.Cfg==5 &&
                parsed.Sampler=="UniPC" && parsed.Scheduler is null && parsed.Width==512 && parsed.Height==400 &&
                parsed.ModelHash=="c0d1994c73" && parsed.Model=="realistic_realisticVisionV20_v20",
                "published A1111 observed settings without default scheduler");
            var document=UnifiedMetadataCandidate.Build(new SourceStamp(1,1,1,published.Length,0,null),"png",entries);
            Require(document.Status==MetadataStatus.Recognized && document.Stages.Single().Scope==ProjectionScope.DeclaredFlat &&
                document.RawText.Single().Text==a1111,"published A1111 unified raw");
        }
        // Literal legacy A1111 test from #206.
        const string oldInfo="masterpiece, 1girl, <lora:character:0.65>\nNegative prompt: lowres, bad anatomy\nSteps: 30, Sampler: Euler a, Schedule type: Normal, CFG scale: 7, Seed: 42, Size: 768x1024, Model: animeXL";
        var oldFlat=FlatMetadataCandidate.Parse([new("parameters",oldInfo,"EXIF",0,false,"","")]);
        Require(oldFlat.Status=="recognized" && oldFlat.Positive=="masterpiece, 1girl, <lora:character:0.65>" &&
            oldFlat.Negative=="lowres, bad anatomy" && oldFlat.Seed==42UL && oldFlat.Steps==30 &&
            oldFlat.Width==768 && oldFlat.Height==1024 && oldFlat.Model=="animeXL" &&
            oldFlat.Loras.Single().Name=="character" && oldFlat.Loras.Single().Arguments.SequenceEqual(["0.65"]),"legacy A1111 literals");
        Console.WriteLine("[metadata-818-legacy] published A1111 and old #206 flat regression passed");
        Fixture[] fixtures =
        [
            new("comfy_pre", Png(smallPixels, [comfy, work], []), [("prompt", graph), ("workflow", workflow)]),
            new("comfy_post", Png(smallPixels, [], [comfy, work]), [("prompt", graph), ("workflow", workflow)]),
            new("forge", Png(smallPixels, [forge], []), [("parameters", parameters)]),
            new("novelai", Png(smallPixels, [Text("Software","NovelAI"), n], []), [("Software","NovelAI"), ("Comment", novel)]),
            new("latin1", Png(smallPixels, [latin], []), [("Comment","café")]),
            new("ztxt", Png(smallPixels, [z], []), [("Comment","compressed café")]),
            new("itxt", Png(smallPixels, [intl], []), [("Description",jp)]),
            new("itxt_compressed", Png(smallPixels, [intlZip], []), [("Description",jp)]),
            new("duplicate", Png(smallPixels, [dup1], [dup2]), [("Comment","first"), ("Comment","second")]),
            new("none", Png(smallPixels, [], []), []),
            new("large_pre", Png(largePixels, [comfy,work], [], 1024,1024), [("prompt",graph),("workflow",workflow)]),
            new("large_post", Png(largePixels, [], [comfy,work], 1024,1024), [("prompt",graph),("workflow",workflow)]),
            new("bad_crc", Png(smallPixels,[badCrc],[]), [],true),
            new("bad_length", Png(smallPixels,[badLength],[]), [],true),
            new("bad_zlib", Png(smallPixels,[badZip],[]), [],true),
            new("zlib_trailing_same_adler", Png(smallPixels,[Z(sameTrailer)],[]), [],true),
            new("zlib_concatenated", Png(smallPixels,[Z(secondMember)],[]), [],true),
            new("zlib_no_trailer", Png(smallPixels,[Z(noTrailer)],[]), [],true),
            new("zlib_wrong_adler", Png(smallPixels,[Z(badAdler)],[]), [],true),
            new("itxt_trailing_same_adler", Png(smallPixels,[I(sameTrailer)],[]), [],true),
            new("zlib_empty", Png(smallPixels,[Z([0x78,0x9c,0x03,0x00,0x00,0x00,0x00,0x01])],[]), [("Comment","")]),
            new("zlib_stored", Png(smallPixels,[Z(Compress(Encoding.ASCII.GetBytes("framing"),CompressionLevel.NoCompression))],[]), [("Comment","framing")]),
            new("bad_utf8", Png(smallPixels,[badUtf8],[]), [],true),
            new("expanded_limit", Png(smallPixels,[bomb],[]), [],true),
            new("aggregate_limit", Png(smallPixels,[max,max,max,max,max],[]), [],true),
            new("invalid_keyword", Png(smallPixels,[Text(" bad","x")],[]), [],true),
            new("encoded_limit", Png(smallPixels,[Text("Comment", new string('x', BoundedPngTextReader.MaxEncodedChunk))],[]), [],true),
            new("invalid_itxt_flag", Png(smallPixels,[Chunk("iTXt",Join(Encoding.ASCII.GetBytes("Description\0"),[2,0,0,0]))],[]), [],true),
            new("truncated", Png(smallPixels,[comfy],[])[..^3], [],true)
        ];

        Require(BoundedPngTextReader.Crc("IEND"u8, []) == 0xae426082u, "Known IEND CRC");
        int passed = 0;
        foreach (var fixture in fixtures)
        {
            using var input = new MemoryStream(fixture.Png, writable:false);
            if (fixture.Invalid)
            {
                try { _ = BoundedPngTextReader.Read(input); }
                catch (InvalidDataException) { passed++; continue; }
                throw new InvalidOperationException("Unexpected valid fixture: " + fixture.Name);
            }
            var actual = BoundedPngTextReader.Read(input);
            Require(actual.Entries.Select(e => (e.Keyword,e.Text)).SequenceEqual(fixture.Expected), fixture.Name + " exact ordered text");
            if (fixture.Name.EndsWith("_post", StringComparison.Ordinal))
                Require(actual.Entries.All(e => e.AfterImageData), fixture.Name + " placement");
            if (fixture.Name.StartsWith("large_", StringComparison.Ordinal))
                Require(actual.BytesRead < 4096, fixture.Name + " skipped pixel payload");
            if (fixture.Name.StartsWith("itxt", StringComparison.Ordinal))
                Require(actual.Entries.Single().Language == "ja" && actual.Entries.Single().TranslatedKeyword == "説明", fixture.Name + " language/translation");
            passed++;
            string path = Path.Combine(directory, fixture.Name + ".png");
            File.WriteAllBytes(path, fixture.Png);
            // Only valid synthetic files are passed to the native candidate.
            var native = NativeText(path);
            int matched = MatchCount(fixture.Expected, native);
            Console.WriteLine(FormattableString.Invariant(
                $"[metadata-818] fixture={fixture.Name} length={fixture.Png.Length} managed_read={actual.BytesRead} expected={fixture.Expected.Length} native_entries={native.Count} native_exact_matches={matched}"));
            if (fixture.Name is "large_pre" or "large_post" or "comfy_pre")
            {
                Measure("managed", fixture.Name, () =>
                {
                    using var file = File.OpenRead(path);
                    _ = BoundedPngTextReader.Read(file);
                });
                Measure("netvips-header", fixture.Name, () => { _ = NativeText(path); });
            }
        }
        // Every proper prefix of a valid member, wrapped with a fresh PNG CRC, must fail.
        for(int length=0;length<validMember.Length;length++)
        {
            using var cut=new MemoryStream(Png(smallPixels,[Z(validMember[..length])],[]),writable:false);
            try { _=BoundedPngTextReader.Read(cut); throw new InvalidOperationException("Accepted truncated zlib prefix "+length); }
            catch(InvalidDataException) { }
        }
        Console.WriteLine("[metadata-818-zlib] truncated prefix rejection count="+validMember.Length);
        // Differential framing tests on both sides of input/output buffer boundaries.
        // A valid stream must match exactly; every trailing-byte and truncated case
        // is independently rejected by both the new feeder and the previous reference.
        int framingCases=0;
        foreach(int size in new[]{1,8180,8181,8182,8191,8192,8193,16380,16381,16382,16384})
        {
            string literal=new('Q',size);
            byte[] member=Compress(Encoding.ASCII.GetBytes(literal),CompressionLevel.NoCompression);
            foreach(var variant in new[]{(Data:member,Valid:true),
                (Data:Join(member,[member[^1]]),Valid:false),
                (Data:Join(member,member[^4..]),Valid:false),
                (Data:Join(member,member),Valid:false),
                (Data:member[..^1],Valid:false),
                (Data:member[..^2],Valid:false)})
            {
                byte[] wrapped=Png(smallPixels,[Z(variant.Data)],[]);
                foreach(bool reference in new[]{false,true})
                {
                    using var input=new MemoryStream(wrapped,writable:false);
                    if(variant.Valid)
                    {
                        var result=reference?BoundedPngTextReader.ReadSingleByteReference(input):BoundedPngTextReader.Read(input);
                        Require(result.Entries.Single().Text==literal,"boundary literal "+size);
                    }
                    else
                    {
                        bool rejected=false;
                        try { _=reference?BoundedPngTextReader.ReadSingleByteReference(input):BoundedPngTextReader.Read(input); }
                        catch(InvalidDataException) { rejected=true; }
                        Require(rejected,"boundary framing "+size+" reference="+reference);
                    }
                    framingCases++;
                }
            }
        }
        // The last byte must not appear in the preceding bulk read.
        using(var feeder=new ExactZlibInput(new byte[]{1,2,3,4},default))
        {
            byte[] buffer=new byte[16];
            Require(feeder.Read(buffer,0,buffer.Length)==3 && feeder.Consumed==3,"last-byte isolation");
            Require(feeder.Read(buffer,0,buffer.Length)==1 && buffer[0]==4 && feeder.Consumed==4,"last-byte delivery");
            bool rejected=false;
            try { _=feeder.Read(buffer,0,buffer.Length); }
            catch(InvalidDataException) { rejected=true; }
            Require(rejected,"feeder must reject exhausted input");
        }
        Console.WriteLine("[metadata-818-zlib] differential boundary checks="+framingCases);
        // A moderately incompressible ASCII string exposes strict-feeder CPU overhead.
        // Report full strict extraction and buffered inflate-only diagnostics separately;
        // unlike operations, warm in-memory, not disk or native allocation.
        var random=new Random(8187);
        var chars=new char[256*1024];
        for(int i=0;i<chars.Length;i++)chars[i]=(char)random.Next(32,127);
        string stress=new(chars);
        byte[] stressMember=Compress(Encoding.ASCII.GetBytes(stress));
        byte[] stressPng=Png(smallPixels,[Z(stressMember)],[]);
        using(var verify=new MemoryStream(stressPng,writable:false))
            Require(BoundedPngTextReader.Read(verify).Entries.Single().Text==stress,"large strict zlib literal");
        Console.WriteLine("[metadata-818-zlib] stress compressed="+stressMember.Length+" decoded="+stress.Length);
        using(var verify=new MemoryStream(stressPng,writable:false))
            Require(BoundedPngTextReader.ReadSingleByteReference(verify).Entries.Single().Text==stress,"reference strict zlib literal");
        Measure("managed-strict-zlib","256KiB-ascii",()=>{using var f=new MemoryStream(stressPng,writable:false);_=BoundedPngTextReader.Read(f);});
        Measure("managed-single-byte-reference","256KiB-ascii",()=>{using var f=new MemoryStream(stressPng,writable:false);_=BoundedPngTextReader.ReadSingleByteReference(f);});
        Measure("buffered-zlib-only","256KiB-ascii",()=>
        {
            using var input=new MemoryStream(stressMember,writable:false);
            using var zlib=new ZLibStream(input,CompressionMode.Decompress);
            using var output=new MemoryStream();
            zlib.CopyTo(output);
            Require(output.Length==stress.Length,"buffered stress length");
        });
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var sample = new MemoryStream(fixtures[0].Png, writable:false);
        try
        {
            _ = BoundedPngTextReader.Read(sample, cancelled.Token);
            throw new InvalidOperationException("Cancelled input was read.");
        }
        catch (OperationCanceledException) { passed++; }
        Console.WriteLine($"[metadata-818] managed-golden={passed}/{fixtures.Length+1}; NativeAOT candidate experiment (no adoption or speed threshold)");
    }

    internal static List<(string Key, string Text)> NativeText(string path)
    {
        var result = new List<(string, string)>();
        using var image = NetVips.Image.NewFromFile(path, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
        const string prefix = "png-comment-";
        foreach (string field in image.GetFields())
        {
            if (!field.StartsWith(prefix, StringComparison.Ordinal)) continue;
            int split = field.IndexOf('-', prefix.Length);
            if (split < 0) continue;
            if (image.Get(field) is string value)
                result.Add((field[(split+1)..], value));
        }
        return result;
    }

    private static int MatchCount((string Key, string Text)[] expected, List<(string Key, string Text)> found)
    {
        var remaining = new List<(string Key, string Text)>(found);
        int matches = 0;
        foreach (var e in expected)
            if (remaining.Remove(e)) matches++;
        return matches;
    }

    private static void Measure(string method, string fixture, Action run)
    {
        run(); // warm-up; cache state is explicitly warm, not cold disk.
        var samples = new double[12];
        var allocations = new long[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            run();
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocations[i] = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Array.Sort(samples);
        Array.Sort(allocations);
        Console.WriteLine(FormattableString.Invariant(
            $"[metadata-818] benchmark={method} fixture={fixture} n={samples.Length} warm_median_ms={(samples[5]+samples[6])/2:F5} max_ms={samples[^1]:F5} median_managed_alloc_bytes={(allocations[5]+allocations[6])/2}"));
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Metadata #818: " + message);
    }

    internal const string ResourcePrompt="{\"3\":{\"class_type\":\"KSampler\",\"inputs\":{\"seed\":42}}}";
    internal const string ResourceWorkflow="{\"nodes\":[]}";
    internal static void CreateResourceCorpus(string directory)
    {
        Directory.CreateDirectory(directory);
        var small=Pixels(8,8);
        var large=Pixels(1024,1024);
        var chunks=new[]{Text("prompt",ResourcePrompt),Text("workflow",ResourceWorkflow)};
        for(int i=0;i<1000;i++)
        {
            bool big=i%25==0;
            bool post=i%2==1;
            var bytes=Png(big?large:small,post?[]:chunks,post?chunks:[],big?1024:8,big?1024:8);
            File.WriteAllBytes(Path.Combine(directory,i.ToString("D4",CultureInfo.InvariantCulture)+".png"),bytes);
        }
    }

    private static byte[] Pixels(int width, int height)
    {
        // RGB rows with filter=0, deterministic synthetic values, no third-party content.
        byte[] bytes = new byte[checked(height*(width*3+1))];
        var random = new Random(818);
        random.NextBytes(bytes);
        for (int y=0;y<height;y++) bytes[y*(width*3+1)] = 0;
        return Compress(bytes, CompressionLevel.NoCompression);
    }

    private static byte[] Png(byte[] pixels, byte[][] pre, byte[][] post, int width=1,int height=1)
    {
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0,4),width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4,4),height);
        header[8]=8; header[9]=2;
        using var output = new MemoryStream();
        output.Write(new byte[] {137,80,78,71,13,10,26,10});
        output.Write(Chunk("IHDR",header));
        foreach (var p in pre) output.Write(p);
        output.Write(Chunk("IDAT",pixels));
        foreach (var p in post) output.Write(p);
        output.Write(Chunk("IEND",[]));
        return output.ToArray();
    }

    private static byte[] Chunk(string name, byte[] bytes)
    {
        byte[] output = new byte[bytes.Length+12];
        BinaryPrimitives.WriteInt32BigEndian(output,bytes.Length);
        Encoding.ASCII.GetBytes(name).CopyTo(output,4);
        bytes.CopyTo(output,8);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(bytes.Length+8,4),
            BoundedPngTextReader.Crc(output.AsSpan(4,4),bytes));
        return output;
    }

    private static byte[] Text(string keyword,string value) =>
        Chunk("tEXt",Encoding.Latin1.GetBytes(keyword+"\0"+value));
    private static byte[] ZipText(string keyword,string value) =>
        Chunk("zTXt",Join(Encoding.Latin1.GetBytes(keyword+"\0"),[0],Compress(Encoding.Latin1.GetBytes(value))));
    private static byte[] International(string keyword,string value,bool compressed) =>
        Chunk("iTXt",Join(Encoding.ASCII.GetBytes(keyword+"\0"),[compressed?(byte)1:(byte)0,0],
            Encoding.UTF8.GetBytes("ja\0説明\0"),compressed?Compress(Encoding.UTF8.GetBytes(value)):Encoding.UTF8.GetBytes(value)));
    private static byte[] Compress(byte[] input,CompressionLevel level=CompressionLevel.Optimal)
    {
        using var stream = new MemoryStream();
        using (var z = new ZLibStream(stream,level,leaveOpen:true)) z.Write(input);
        return stream.ToArray();
    }
    private static byte[] Join(params byte[][] arrays)
    {
        using var output = new MemoryStream();
        foreach (var bytes in arrays) output.Write(bytes);
        return output.ToArray();
    }
}
