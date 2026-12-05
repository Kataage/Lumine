using Lumine.Core;
using Lumine.Core.GenerationMetadata;

namespace Lumine.Image.GenerationMetadata;

public static class GenerationMetadataReader
{
    public static SourceReadResult Read(string path,SourceStamp expected,CancellationToken token=default) =>
        ReadWithIdentity(path,expected,FileSourceIdentityProbe.ReadFast,token);

    internal static SourceReadResult ReadWithIdentity(string path,SourceStamp expected,
        Func<FileStream,CancellationToken,FileSourceIdentity?> fastIdentity,
        CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ValidateArguments(expected);
        ArgumentNullException.ThrowIfNull(fastIdentity);
        if(!HasFastStamp(expected))
            return Fail(MetadataReadOutcome.IdentityUnavailable,"No supported fast identity in catalog.");
        try
        {
            using var source=OpenReadGuard(path);
            return ReadOpened(source,expected,fastIdentity,token);
        }
        catch(FileNotFoundException){return Fail(MetadataReadOutcome.SourceChanged,"Source missing.");}
        catch(DirectoryNotFoundException){return Fail(MetadataReadOutcome.SourceChanged,"Source directory missing.");}
        catch(IOException){return Fail(MetadataReadOutcome.IoFailure,"Source I/O failure.");}
        catch(UnauthorizedAccessException){return Fail(MetadataReadOutcome.IoFailure,"Source access denied.");}
    }

    // Only the catalog path is used. On Windows this denies ordinary write/delete
    // while the caller owns the handle. Never open a path found inside metadata.
    public static FileStream OpenReadGuard(string path) =>
        new(Path.GetFullPath(path),FileMode.Open,FileAccess.Read,FileShare.Read,
            bufferSize:1,FileOptions.RandomAccess);

    public static SourceReadResult ReadGuarded(FileStream source,SourceStamp expected,CancellationToken token=default) =>
        ReadOpened(source,expected,FileSourceIdentityProbe.ReadFast,token);

    // Caller owns the read guard from OpenReadGuard and must keep it through commit.
    public static MetadataReadOutcome? ValidateGuard(FileStream source,SourceStamp expected,CancellationToken token=default)
    {
        ValidateArguments(expected);
        token.ThrowIfCancellationRequested();
        if(!HasFastStamp(expected))return MetadataReadOutcome.IdentityUnavailable;
        try{return CheckSource(source,expected,FileSourceIdentityProbe.ReadFast,token);}
        catch(FileNotFoundException){return MetadataReadOutcome.SourceChanged;}
        catch(DirectoryNotFoundException){return MetadataReadOutcome.SourceChanged;}
        catch(IOException){return MetadataReadOutcome.IoFailure;}
        catch(UnauthorizedAccessException){return MetadataReadOutcome.IoFailure;}
    }

    private static void ValidateArguments(SourceStamp expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if(expected.LibraryId<=0 || expected.AssetId<=0 || expected.Revision<=0 || expected.Size<0)
            throw new ArgumentOutOfRangeException(nameof(expected));
    }

    private static bool HasFastStamp(SourceStamp expected) =>
        FileSourceIdentityProbe.IsValid(expected.Identity) &&
        FileSourceIdentityProbe.GetKind(expected.Identity!)!=FileSourceIdentityKind.Sha256;

    private static MetadataReadOutcome? CheckSource(FileStream source,SourceStamp expected,
        Func<FileStream,CancellationToken,FileSourceIdentity?> fastIdentity,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var info=new FileInfo(source.Name);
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

    private static SourceReadResult ReadOpened(FileStream source,SourceStamp expected,
        Func<FileStream,CancellationToken,FileSourceIdentity?> fastIdentity,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        ValidateArguments(expected);
        if(!HasFastStamp(expected))return Fail(MetadataReadOutcome.IdentityUnavailable,"No supported fast identity in catalog.");
        long read=0;
        try
        {
            if(CheckSource(source,expected,fastIdentity,token) is { } before)
                return Fail(before,"Source validation before extraction.");
            SourceReadResult result;
            try
            {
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
                MetadataDocument? document=null;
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
                result=document is null
                    ? Fail(MetadataReadOutcome.UnsupportedContainer,"No supported container signature.",read)
                    : new(MetadataReadOutcome.Ready,document,read,null);
            }
            catch(InvalidDataException e)
            {
                result=Fail(MetadataReadOutcome.Invalid,e.Message,read);
            }
            // Deterministic negative results require the same post-read identity check
            // as successful extraction. A late source change takes precedence.
            if(CheckSource(source,expected,fastIdentity,token) is { } after)
                return Fail(after,"Source validation after extraction.",read);
            return result;
        }
        catch(FileNotFoundException){return Fail(MetadataReadOutcome.SourceChanged,"Source missing.",read);}
        catch(DirectoryNotFoundException){return Fail(MetadataReadOutcome.SourceChanged,"Source directory missing.",read);}
        catch(IOException){return Fail(MetadataReadOutcome.IoFailure,"Source I/O failure.",read);}
        catch(UnauthorizedAccessException){return Fail(MetadataReadOutcome.IoFailure,"Source access denied.",read);}
    }

    private static SourceReadResult Fail(MetadataReadOutcome outcome,string detail,long read=0)=>
        new(outcome,null,read,detail);
}
