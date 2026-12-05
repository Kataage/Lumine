using Lumine.Core;

namespace Lumine.Image.MetadataExperiment;

// Research-only filesystem boundary. The caller must supply a fast-only identity provider.
// Never invoke full-file hashing implicitly in this component.
internal enum MetadataReadOutcome { Ready, SourceChanged, IdentityUnavailable, IoFailure, Invalid, UnsupportedContainer }
internal sealed record SourceReadResult(MetadataReadOutcome Outcome, MetadataDocument? Document,
    long MetadataBytesRead, string? Detail);

internal static class MetadataSourceCandidate
{
    internal static SourceReadResult Read(string path,SourceStamp expected,
        Func<FileStream,CancellationToken,FileSourceIdentity?> fastIdentity,
        CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(fastIdentity);
        if(expected.LibraryId<=0 || expected.AssetId<=0 || expected.Revision<=0 || expected.Size<0)
            throw new ArgumentOutOfRangeException(nameof(expected));
        if(!FileSourceIdentityProbe.IsValid(expected.Identity) ||
            FileSourceIdentityProbe.GetKind(expected.Identity!)==FileSourceIdentityKind.Sha256)
            return Fail(MetadataReadOutcome.IdentityUnavailable,"No supported fast identity in catalog.");
        long read=0;
        try
        {
            string fullPath=Path.GetFullPath(path);
            // Share.Read denies ordinary concurrent write/delete on Windows. The same handle
            // supplies bytes and identity; no paths derived from metadata are ever opened.
            using var source=new FileStream(fullPath,FileMode.Open,FileAccess.Read,FileShare.Read,
                bufferSize:1,FileOptions.RandomAccess);
            MetadataReadOutcome? Check()
            {
                token.ThrowIfCancellationRequested();
                var info=new FileInfo(fullPath);
                info.Refresh();
                if(!info.Exists || info.Length!=expected.Size || source.Length!=expected.Size ||
                    info.LastWriteTimeUtc.Ticks!=expected.ModifiedUtcTicks ||
                    File.GetLastWriteTimeUtc(source.SafeFileHandle).Ticks!=expected.ModifiedUtcTicks)
                    return MetadataReadOutcome.SourceChanged;
                var identity=fastIdentity(source,token);
                if(identity is null || identity.UsedFullHash || identity.BytesHashed!=0 ||
                    !FileSourceIdentityProbe.IsValid(identity.Value) || !identity.IsFastIdentity)
                    return MetadataReadOutcome.IdentityUnavailable;
                if(!string.Equals(FileSourceIdentityProbe.Normalize(expected.Identity!),
                    FileSourceIdentityProbe.Normalize(identity.Value),StringComparison.Ordinal))
                    return MetadataReadOutcome.SourceChanged;
                return null;
            }
            if(Check() is { } before)return Fail(before,"Source validation before extraction.");
            source.Position=0;
            Span<byte> header=stackalloc byte[12];
            int count=0;
            while(count<header.Length)
            {
                token.ThrowIfCancellationRequested();
                int n=source.Read(header[count..]); if(n==0)break; count+=n;
            }
            read=count;source.Position=0;
            string container;
            MetadataDocument document;
            if(count>=8 && header[..8].SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))
            {
                var png=BoundedPngTextReader.Read(source,token);
                read+=png.BytesRead;container=png.Entries.Any(e=>e.ChunkType=="comf")?"png-comf":"png";
                document=UnifiedMetadataCandidate.Build(expected,container,png.Entries,token:token);
            }
            else if((count>=2 && header[0]==0xff && header[1]==0xd8) ||
                (count>=12 && header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8)))
            {
                var exif=ExifContainerCandidate.Read(source,token);
                read+=exif.BytesRead;
                document=UnifiedMetadataCandidate.Build(expected,exif.Format,exif.Entries,exif.RawFields,exif.Issues,token);
            }
            else return Fail(MetadataReadOutcome.UnsupportedContainer,"No supported container signature.",read);
            if(Check() is { } after)return Fail(after,"Source validation after extraction.",read);
            return new(MetadataReadOutcome.Ready,document,read,null);
        }
        catch(FileNotFoundException){return Fail(MetadataReadOutcome.SourceChanged,"Source missing.",read);}
        catch(DirectoryNotFoundException){return Fail(MetadataReadOutcome.SourceChanged,"Source directory missing.",read);}
        catch(InvalidDataException e){return Fail(MetadataReadOutcome.Invalid,e.Message,read);}
        catch(IOException){return Fail(MetadataReadOutcome.IoFailure,"Source I/O failure.",read);}
        catch(UnauthorizedAccessException){return Fail(MetadataReadOutcome.IoFailure,"Source access denied.",read);}
    }

    private static SourceReadResult Fail(MetadataReadOutcome outcome,string detail,long read=0)=>
        new(outcome,null,read,detail);
}
