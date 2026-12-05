using System.Security.Cryptography;

namespace Lumine.Image.MetadataExperiment;

// Fixed codec-valid synthetic fixtures from Pillow 12.3.0, libwebp 1.6.0,
// JPEG codec 6.2. Generated/independently decoded on Linux, not actual generator exports.
// SHA-256 pins the exact independently validated bytes.
internal static class EncodedMetadataComparison
{
    private static readonly (string Name,string Sha256,string Base64)[] Fixtures =
    [
        ("baseline.jpg", "e37faa6f3d68a57517eb27918f9b013e6111158e1ad35eb6316e9b55d16ae0af", "/9j/4AAQSkZJRgABAQAAAQABAAD/4QEgRXhpZgAATU0AKgAAAAgAAYdpAAQAAAABAAAAGgAAAAAAAZKGAAEAAADsAAAALAAAAABVTklDT0RFAGXlZyyKngAsACAAcABvAHIAdAByAGEAaQB0AAoATgBlAGcAYQB0AGkAdgBlACAAcAByAG8AbQBwAHQAOgAgAGIAbAB1AHIACgBTAHQAZQBwAHMAOgAgADIANQAsACAAUwBhAG0AcABsAGUAcgA6ACAARQB1AGwAZQByACwAIABDAEYARwAgAHMAYwBhAGwAZQA6ACAANwAsACAAUwBlAGUAZAA6ACAAMQA4ADQANAA2ADcANAA0ADAANwAzADcAMAA5ADUANQAxADYAMQA1ACwAIABTAGkAegBlADoAIAA4AHgAOP/bAEMAAwICAwICAwMDAwQDAwQFCAUFBAQFCgcHBggMCgwMCwoLCw0OEhANDhEOCwsQFhARExQVFRUMDxcYFhQYEhQVFP/bAEMBAwQEBQQFCQUFCRQNCw0UFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFP/AABEIAAgACAMBIgACEQEDEQH/xAAfAAABBQEBAQEBAQAAAAAAAAAAAQIDBAUGBwgJCgv/xAC1EAACAQMDAgQDBQUEBAAAAX0BAgMABBEFEiExQQYTUWEHInEUMoGRoQgjQrHBFVLR8CQzYnKCCQoWFxgZGiUmJygpKjQ1Njc4OTpDREVGR0hJSlNUVVZXWFlaY2RlZmdoaWpzdHV2d3h5eoOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4eLj5OXm5+jp6vHy8/T19vf4+fr/xAAfAQADAQEBAQEBAQEBAAAAAAAAAQIDBAUGBwgJCgv/xAC1EQACAQIEBAMEBwUEBAABAncAAQIDEQQFITEGEkFRB2FxEyIygQgUQpGhscEJIzNS8BVictEKFiQ04SXxFxgZGiYnKCkqNTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqCg4SFhoeIiYqSk5SVlpeYmZqio6Slpqeoqaqys7S1tre4ubrCw8TFxsfIycrS09TV1tfY2dri4+Tl5ufo6ery8/T19vf4+fr/2gAMAwEAAhEDEQA/APkqiiivzQ/Sz//Z"),
        ("progressive.jpg", "276d7b155794cd1cc7650cbf3f9256f5ffd0f2ca88657c0bd53d12226114a2b0", "/9j/4AAQSkZJRgABAQAAAQABAAD/4QEgRXhpZgAATU0AKgAAAAgAAYdpAAQAAAABAAAAGgAAAAAAAZKGAAEAAADsAAAALAAAAABVTklDT0RFAGXlZyyKngAsACAAcABvAHIAdAByAGEAaQB0AAoATgBlAGcAYQB0AGkAdgBlACAAcAByAG8AbQBwAHQAOgAgAGIAbAB1AHIACgBTAHQAZQBwAHMAOgAgADIANQAsACAAUwBhAG0AcABsAGUAcgA6ACAARQB1AGwAZQByACwAIABDAEYARwAgAHMAYwBhAGwAZQA6ACAANwAsACAAUwBlAGUAZAA6ACAAMQA4ADQANAA2ADcANAA0ADAANwAzADcAMAA5ADUANQAxADYAMQA1ACwAIABTAGkAegBlADoAIAA4AHgAOP/bAEMAAwICAwICAwMDAwQDAwQFCAUFBAQFCgcHBggMCgwMCwoLCw0OEhANDhEOCwsQFhARExQVFRUMDxcYFhQYEhQVFP/bAEMBAwQEBQQFCQUFCRQNCw0UFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFP/CABEIAAgACAMBIgACEQEDEQH/xAAVAAEBAAAAAAAAAAAAAAAAAAAAB//EABQBAQAAAAAAAAAAAAAAAAAAAAb/2gAMAwEAAhADEAAAAZIDKX//xAAUEAEAAAAAAAAAAAAAAAAAAAAA/9oACAEBAAEFAn//xAAUEQEAAAAAAAAAAAAAAAAAAAAA/9oACAEDAQE/AX//xAAUEQEAAAAAAAAAAAAAAAAAAAAA/9oACAECAQE/AX//xAAUEAEAAAAAAAAAAAAAAAAAAAAA/9oACAEBAAY/An//xAAUEAEAAAAAAAAAAAAAAAAAAAAA/9oACAEBAAE/IX//2gAMAwEAAgADAAAAEP8A/8QAFBEBAAAAAAAAAAAAAAAAAAAAAP/aAAgBAwEBPxB//8QAFBEBAAAAAAAAAAAAAAAAAAAAAP/aAAgBAgEBPxB//8QAFBABAAAAAAAAAAAAAAAAAAAAAP/aAAgBAQABPxB//9k="),
        ("static.webp", "809a51a82710b44e48c37c5f3e75d58c8d52be3067ff7e346b46cb13afc919d6", "UklGRioDAABXRUJQVlA4WAoAAAAIAAAABwAABwAAVlA4TBEAAAAvB8ABAAdQmZJVof+BiOh/AABFWElG8gIAAE1NACoAAAAIAAIBDwACAAAAFgAAACYBEAACAAACtQAAADwAAAAAd29ya2Zsb3c6eyJub2RlcyI6W119AHByb21wdDp7ImNrIjp7ImNsYXNzX3R5cGUiOiJDaGVja3BvaW50TG9hZGVyU2ltcGxlIiwiaW5wdXRzIjp7ImNrcHRfbmFtZSI6InRlc3Quc2FmZXRlbnNvcnMifX0sInAiOnsiY2xhc3NfdHlwZSI6IkNMSVBUZXh0RW5jb2RlIiwiaW5wdXRzIjp7InRleHQiOiJcdTY1ZTVcdTY3MmNcdThhOWUiLCJjbGlwIjpbImNrIiwxXX19LCJuIjp7ImNsYXNzX3R5cGUiOiJDTElQVGV4dEVuY29kZSIsImlucHV0cyI6eyJ0ZXh0IjoiYmx1ciIsImNsaXAiOlsiY2siLDFdfX0sImwiOnsiY2xhc3NfdHlwZSI6IkVtcHR5TGF0ZW50SW1hZ2UiLCJpbnB1dHMiOnsid2lkdGgiOjgsImhlaWdodCI6OH19LCJzIjp7ImNsYXNzX3R5cGUiOiJLU2FtcGxlciIsImlucHV0cyI6eyJtb2RlbCI6WyJjayIsMF0sInBvc2l0aXZlIjpbInAiLDBdLCJuZWdhdGl2ZSI6WyJuIiwwXSwibGF0ZW50X2ltYWdlIjpbImwiLDBdLCJzZWVkIjoxODQ0Njc0NDA3MzcwOTU1MTYxNSwic3RlcHMiOjI1LCJjZmciOjcsInNhbXBsZXJfbmFtZSI6ImV1bGVyIiwic2NoZWR1bGVyIjoibm9ybWFsIiwiZGVub2lzZSI6MX19LCJkIjp7ImNsYXNzX3R5cGUiOiJWQUVEZWNvZGUiLCJpbnB1dHMiOnsic2FtcGxlcyI6WyJzIiwwXSwidmFlIjpbImNrIiwyXX19LCJzYXZlIjp7ImNsYXNzX3R5cGUiOiJTYXZlSW1hZ2UiLCJpbnB1dHMiOnsiaW1hZ2VzIjpbImQiLDBdfX19AAA="),
        ("animated.webp", "a685925c6983b254cadadf844232cedb2d9007c408da572a5d844515504c8574", "UklGRogDAABXRUJQVlA4WAoAAAAKAAAABwAABwAAQU5JTQYAAAAAAAAAAABBTk1GKgAAAAAAAAAAAAcAAAcAAGQAAAJWUDhMEQAAAC8HwAEAB1CZklWh/4GI6H8AAEFOTUYqAAAAAAAAAAAABwAABwAAZAAAAFZQOEwRAAAALwfAAQAHULIqVKb/gYjofwAARVhJRvgCAABFeGlmAABNTQAqAAAACAACAQ8AAgAAABYAAAAmARAAAgAAArUAAAA8AAAAAHdvcmtmbG93Onsibm9kZXMiOltdfQBwcm9tcHQ6eyJjayI6eyJjbGFzc190eXBlIjoiQ2hlY2twb2ludExvYWRlclNpbXBsZSIsImlucHV0cyI6eyJja3B0X25hbWUiOiJ0ZXN0LnNhZmV0ZW5zb3JzIn19LCJwIjp7ImNsYXNzX3R5cGUiOiJDTElQVGV4dEVuY29kZSIsImlucHV0cyI6eyJ0ZXh0IjoiXHU2NWU1XHU2NzJjXHU4YTllIiwiY2xpcCI6WyJjayIsMV19fSwibiI6eyJjbGFzc190eXBlIjoiQ0xJUFRleHRFbmNvZGUiLCJpbnB1dHMiOnsidGV4dCI6ImJsdXIiLCJjbGlwIjpbImNrIiwxXX19LCJsIjp7ImNsYXNzX3R5cGUiOiJFbXB0eUxhdGVudEltYWdlIiwiaW5wdXRzIjp7IndpZHRoIjo4LCJoZWlnaHQiOjh9fSwicyI6eyJjbGFzc190eXBlIjoiS1NhbXBsZXIiLCJpbnB1dHMiOnsibW9kZWwiOlsiY2siLDBdLCJwb3NpdGl2ZSI6WyJwIiwwXSwibmVnYXRpdmUiOlsibiIsMF0sImxhdGVudF9pbWFnZSI6WyJsIiwwXSwic2VlZCI6MTg0NDY3NDQwNzM3MDk1NTE2MTUsInN0ZXBzIjoyNSwiY2ZnIjo3LCJzYW1wbGVyX25hbWUiOiJldWxlciIsInNjaGVkdWxlciI6Im5vcm1hbCIsImRlbm9pc2UiOjF9fSwiZCI6eyJjbGFzc190eXBlIjoiVkFFRGVjb2RlIiwiaW5wdXRzIjp7InNhbXBsZXMiOlsicyIsMF0sInZhZSI6WyJjayIsMl19fSwic2F2ZSI6eyJjbGFzc190eXBlIjoiU2F2ZUltYWdlIiwiaW5wdXRzIjp7ImltYWdlcyI6WyJkIiwwXX19fQAA"),
        ("animated.png", "87487cf3a1184b8ac01675da44e8acd2a64f2331a58ddd5417616413aa103bcd", "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAACGFjVEwAAAACAAAAAPONk3AAAAAaZmNUTAAAAAAAAAAIAAAACAAAAAAAAAAAAAEACgAA8k66YgAAABRJREFUeJxjTDHiYsAGmLCKDloJAIMiALCdsv1gAAAAGmZjVEwAAAABAAAACAAAAAgAAAAAAAAAAAABAAoAAGk9ULYAAAAYZmRBVAAAAAJ4nGPkSjFiwAaYsIoOWgkAgqAAsDzk9SUAAAK0Y29tZnByb21wdAB7ImNrIjp7ImNsYXNzX3R5cGUiOiJDaGVja3BvaW50TG9hZGVyU2ltcGxlIiwiaW5wdXRzIjp7ImNrcHRfbmFtZSI6InRlc3Quc2FmZXRlbnNvcnMifX0sInAiOnsiY2xhc3NfdHlwZSI6IkNMSVBUZXh0RW5jb2RlIiwiaW5wdXRzIjp7InRleHQiOiJcdTY1ZTVcdTY3MmNcdThhOWUiLCJjbGlwIjpbImNrIiwxXX19LCJuIjp7ImNsYXNzX3R5cGUiOiJDTElQVGV4dEVuY29kZSIsImlucHV0cyI6eyJ0ZXh0IjoiYmx1ciIsImNsaXAiOlsiY2siLDFdfX0sImwiOnsiY2xhc3NfdHlwZSI6IkVtcHR5TGF0ZW50SW1hZ2UiLCJpbnB1dHMiOnsid2lkdGgiOjgsImhlaWdodCI6OH19LCJzIjp7ImNsYXNzX3R5cGUiOiJLU2FtcGxlciIsImlucHV0cyI6eyJtb2RlbCI6WyJjayIsMF0sInBvc2l0aXZlIjpbInAiLDBdLCJuZWdhdGl2ZSI6WyJuIiwwXSwibGF0ZW50X2ltYWdlIjpbImwiLDBdLCJzZWVkIjoxODQ0Njc0NDA3MzcwOTU1MTYxNSwic3RlcHMiOjI1LCJjZmciOjcsInNhbXBsZXJfbmFtZSI6ImV1bGVyIiwic2NoZWR1bGVyIjoibm9ybWFsIiwiZGVub2lzZSI6MX19LCJkIjp7ImNsYXNzX3R5cGUiOiJWQUVEZWNvZGUiLCJpbnB1dHMiOnsic2FtcGxlcyI6WyJzIiwwXSwidmFlIjpbImNrIiwyXX19LCJzYXZlIjp7ImNsYXNzX3R5cGUiOiJTYXZlSW1hZ2UiLCJpbnB1dHMiOnsiaW1hZ2VzIjpbImQiLDBdfX19iEFaYAAAABVjb21md29ya2Zsb3cAeyJub2RlcyI6W119NUyFBgAAAABJRU5ErkJggg=="),
        ("standard.png", "b621dfa3adc6f573c61a2a32c203d56fc7c8f23d5e4e3d6779296e5706d6d6c2", "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAimlUWHRwYXJhbWV0ZXJzAAEAAAB4nHs2femzOWterJqno1CQX1RSlJhZwuWXmp5YklmWqlBQlJ9bUGKlkJRTWsQVXJJaUGylYGSqoxCcmFuQk1pkpeBaCqR0FJzd3BWKkxNzUq0UzIGyqakpVgqGFiYmZuYmJgbmxuYGlqamhmaGIJ2ZVUBFFhUWAOCRJ91BXAbqAAAAFElEQVR4nGNMMeJiwAaYsIoOWgkAgyIAsJ2y/WAAAAAASUVORK5CYII=")
    ];

    internal static byte[] FixtureBytes(string name) => Convert.FromBase64String(Fixtures.Single(f=>f.Name==name).Base64);

    internal static void Run()
    {
        const string info = "日本語, portrait\nNegative prompt: blur\nSteps: 25, Sampler: Euler, CFG scale: 7, Seed: 18446744073709551615, Size: 8x8";
        foreach (var fixture in Fixtures)
        {
            Console.WriteLine("[metadata-818-encoded] checking "+fixture.Name);
            byte[] bytes=Convert.FromBase64String(fixture.Base64);
            Require(Convert.ToHexString(SHA256.HashData(bytes)).Equals(fixture.Sha256,StringComparison.OrdinalIgnoreCase),
                fixture.Name+" SHA-256");
            using var stream=new MemoryStream(bytes,writable:false);
            IReadOnlyList<PngTextEntry> entries;
            if(fixture.Name.EndsWith(".png",StringComparison.Ordinal))
                entries=BoundedPngTextReader.Read(stream).Entries;
            else
            {
                var extracted=ExifContainerCandidate.Read(stream);
                entries=extracted.Entries;
                if(fixture.Name.EndsWith(".jpg",StringComparison.Ordinal))
                    Require(extracted.RawFields.Any(f=>f.Tag==0x9286 && f.Type==1 && f.Ifd=="ExifIFD"),
                        fixture.Name+" original BYTE UserComment retained");
            }
            if(fixture.Name.EndsWith(".jpg",StringComparison.Ordinal)||fixture.Name=="standard.png")
            {
                var parameters=entries.Where(e=>e.Keyword=="parameters").ToArray();
                Require(parameters.Length==1,fixture.Name+" parameters count="+parameters.Length);
                Require(parameters[0].Text==info,fixture.Name+" literal metadata");
                var f=FlatMetadataCandidate.Parse(entries);
                Require(f.Status=="recognized" && f.Seed==ulong.MaxValue && f.Positive=="日本語, portrait" &&
                    f.Negative=="blur" && f.Steps==25 && f.Width==8 && f.Height==8,fixture.Name+" normalized infotext");
            }
            else
            {
                var g=ComfyGraphCandidate.Parse(entries);
                Require(g.Status=="recognized" && g.RawWorkflows.Single()=="{\"nodes\":[]}",fixture.Name+" graph/workflow");
                var s=g.Stages.Single();
                Require(s.Seed==ulong.MaxValue && s.Positive.Single().Text=="日本語" && s.Negative.Single().Text=="blur" &&
                    s.Models.All(m=>m.Name=="test.safetensors") && g.Outputs.Single().StageIds.SequenceEqual(["s"]),
                    fixture.Name+" stage provenance");
            }
            Console.WriteLine("[metadata-818-encoded] "+fixture.Name+" passed");
        }
        Console.WriteLine("[metadata-818-encoded] 6/6 synthetic codec-valid fixtures passed");
    }

    private static void Require(bool ok,string name)
    { if(!ok) throw new InvalidOperationException("Encoded metadata #818: "+name); }
}
