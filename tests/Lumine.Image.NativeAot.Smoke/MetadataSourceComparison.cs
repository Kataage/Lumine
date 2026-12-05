using System.Security.Cryptography;
using Lumine.Core;

namespace Lumine.Image.MetadataExperiment;

internal static class MetadataSourceComparison
{
    // Controlled identity provider for deterministic fault injection. Not production evidence.
    private static readonly FileSourceIdentity Good=new("win-fileid-v1:"+new string('a',64),false,0);
    private static readonly FileSourceIdentity Other=new("win-fileid-v1:"+new string('b',64),false,0);
    private static SourceStamp Stamp(string path,string? id)
    {var i=new FileInfo(path);return new(1,2,3,i.Length,i.LastWriteTimeUtc.Ticks,id);}
    private static void Require(bool ok,string name)
    {if(!ok)throw new InvalidOperationException("Metadata source #818: "+name);}
    internal static void Run(string root)
    {
        var path=Path.Combine(root,"generation-source-818.png");
        byte[] bytes=EncodedMetadataComparison.FixtureBytes("standard.png");
        File.WriteAllBytes(path,bytes);
        var expected=Stamp(path,Good.Value);
        int checks=0;
        var ready=MetadataSourceCandidate.Read(path,expected,(s,t)=>
        {
            checks++;t.ThrowIfCancellationRequested();
            if(OperatingSystem.IsWindows())
            {
                bool blocked=false;
                try{using var writer=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);}
                catch(IOException){blocked=true;}
                Require(blocked,"read guard blocks writer");
            }
            return Good;
        });
        Require(ready.Outcome==MetadataReadOutcome.Ready && ready.Document?.Status==MetadataStatus.Recognized &&
            ready.Document.IsCurrent(expected,UnifiedMetadataCandidate.ParserVersion) && checks==2 &&
            ready.MetadataBytesRead>0,"same handle pre/post contract");
        Require(ready.Document!.Stages.Single().SeedDecimal=="18446744073709551615","real file normalization");
        Require(SHA256.HashData(File.ReadAllBytes(path)).SequenceEqual(SHA256.HashData(bytes)),"source unchanged");
        Require(MetadataSourceCandidate.Read(path,expected with{Size=expected.Size+1},(_,_)=>Good).Outcome==MetadataReadOutcome.SourceChanged,"size mismatch");
        Require(MetadataSourceCandidate.Read(path,expected with{ModifiedUtcTicks=expected.ModifiedUtcTicks+1},(_,_)=>Good).Outcome==MetadataReadOutcome.SourceChanged,"mtime mismatch");
        Require(MetadataSourceCandidate.Read(path,expected,(_,_)=>Other).Outcome==MetadataReadOutcome.SourceChanged,"identity mismatch");
        checks=0;
        var changed=MetadataSourceCandidate.Read(path,expected,(_,_)=>++checks==1?Good:Other);
        Require(changed.Outcome==MetadataReadOutcome.SourceChanged && changed.Document is null,"late identity change discards document");
        Require(MetadataSourceCandidate.Read(path,expected,(_,_)=>null).Outcome==MetadataReadOutcome.IdentityUnavailable,"no fast provider result");
        Require(MetadataSourceCandidate.Read(path,expected with{Identity=null},(_,_)=>throw new InvalidOperationException("Unexpected probe")).Outcome==MetadataReadOutcome.IdentityUnavailable,"missing catalog identity");
        Require(MetadataSourceCandidate.Read(path,expected,(_,_)=>new("sha256:"+new string('c',64),true,bytes.Length)).Outcome==MetadataReadOutcome.IdentityUnavailable,"full hash not accepted");
        Require(MetadataSourceCandidate.Read(path,expected with{Identity="sha256:"+new string('c',64)},(_,_)=>throw new InvalidOperationException("Unexpected hash")).Outcome==MetadataReadOutcome.IdentityUnavailable,"hash-only catalog identity deferred");
        // Exercise real existing Core identity implementation on a controlled tiny fixture only.
        // Its fallback may hash; record this, never install it as an unrestricted production callback.
        if(OperatingSystem.IsWindows())
        {
            var real=FileSourceIdentityProbe.Read(path);
            if(real.IsFastIdentity && !real.UsedFullHash && real.BytesHashed==0)
            {
                var realResult=MetadataSourceCandidate.Read(path,Stamp(path,real.Value),
                    (stream,ct)=>FileSourceIdentityProbe.Read(stream,ct));
                Require(realResult.Outcome==MetadataReadOutcome.Ready,"real Core identity guard");
                Console.WriteLine("[metadata-818-source] real identity "+real.Kind+" bytesHashed=0");
            }
            else Console.WriteLine("[metadata-818-source] fast identity unavailable; controlled fixture fallback bytes="+real.BytesHashed);
        }
        var invalid=Path.Combine(root,"generation-source-818-invalid.png");
        File.WriteAllBytes(invalid,bytes[..12]);
        var bad=MetadataSourceCandidate.Read(invalid,Stamp(invalid,Good.Value),(_,_)=>Good);
        Require(bad.Outcome==MetadataReadOutcome.Invalid && bad.Document is null,"invalid not missing");
        var unsupported=Path.Combine(root,"generation-source-818-unsupported.bin");
        File.WriteAllBytes(unsupported,[1,2,3,4]);
        Require(MetadataSourceCandidate.Read(unsupported,Stamp(unsupported,Good.Value),(_,_)=>Good).Outcome==MetadataReadOutcome.UnsupportedContainer,"unknown container");
        using var cts=new CancellationTokenSource();
        cts.Cancel();
        try{_=MetadataSourceCandidate.Read(path,expected,(_,_)=>Good,cts.Token);throw new InvalidOperationException("Cancellation lost.");}
        catch(OperationCanceledException){}
        File.Delete(path);
        Require(MetadataSourceCandidate.Read(path,expected,(_,_)=>Good).Outcome==MetadataReadOutcome.SourceChanged,"deleted source");
        Console.WriteLine("[metadata-818-source] guarded source-read regression passed");
    }
}
