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
        var ready=GenerationMetadataReader.ReadWithIdentity(path,expected,(s,t)=>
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
        Require(GenerationMetadataReader.ReadWithIdentity(path,expected with{Size=expected.Size+1},(_,_)=>Good).Outcome==MetadataReadOutcome.SourceChanged,"size mismatch");
        Require(GenerationMetadataReader.ReadWithIdentity(path,expected with{ModifiedUtcTicks=expected.ModifiedUtcTicks+1},(_,_)=>Good).Outcome==MetadataReadOutcome.SourceChanged,"mtime mismatch");
        Require(GenerationMetadataReader.ReadWithIdentity(path,expected,(_,_)=>Other).Outcome==MetadataReadOutcome.SourceChanged,"identity mismatch");
        checks=0;
        var changed=GenerationMetadataReader.ReadWithIdentity(path,expected,(_,_)=>++checks==1?Good:Other);
        Require(changed.Outcome==MetadataReadOutcome.SourceChanged && changed.Document is null,"late identity change discards document");
        Require(GenerationMetadataReader.ReadWithIdentity(path,expected,(_,_)=>null).Outcome==MetadataReadOutcome.IdentityUnavailable,"no fast provider result");
        Require(GenerationMetadataReader.ReadWithIdentity(path,expected with{Identity=null},(_,_)=>throw new InvalidOperationException("Unexpected probe")).Outcome==MetadataReadOutcome.IdentityUnavailable,"missing catalog identity");
        Require(GenerationMetadataReader.ReadWithIdentity(path,expected,(_,_)=>new("sha256:"+new string('c',64),true,bytes.Length)).Outcome==MetadataReadOutcome.IdentityUnavailable,"full hash not accepted");
        Require(GenerationMetadataReader.ReadWithIdentity(path,expected with{Identity="sha256:"+new string('c',64)},(_,_)=>throw new InvalidOperationException("Unexpected hash")).Outcome==MetadataReadOutcome.IdentityUnavailable,"hash-only catalog identity deferred");
        // Exercise only the actual production no-content-read identity API and facade.
        using(var handle=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            handle.Position=1;
            var real=FileSourceIdentityProbe.ReadFast(handle);
            Require(handle.Position==1,"fast identity leaves stream position unchanged");
            if(real is not null)
            {
                Require(real.IsFastIdentity && !real.UsedFullHash && real.BytesHashed==0,"fast-only identity never hashes pixels");
                var realResult=GenerationMetadataReader.Read(path,Stamp(path,real.Value));
                Require(realResult.Outcome==MetadataReadOutcome.Ready &&
                    realResult.Document?.Stages.Single().SeedDecimal=="18446744073709551615",
                    "public product facade with real Core fast identity");
                Console.WriteLine("[metadata-821-source] production identity "+real.Kind+" bytesHashed=0");
            }
            else
            {
                Require(GenerationMetadataReader.Read(path,expected).Outcome==MetadataReadOutcome.IdentityUnavailable,
                    "production fast identity unavailable, no hash fallback");
                Console.WriteLine("[metadata-821-source] fast identity unavailable; safely deferred");
            }
            using var cancelProbe=new CancellationTokenSource();
            cancelProbe.Cancel();
            try{_=FileSourceIdentityProbe.ReadFast(handle,cancelProbe.Token);throw new InvalidOperationException("Fast identity cancellation lost.");}
            catch(OperationCanceledException){}
        }
        Require(GenerationMetadataReader.Read(path,expected with{Identity="sha256:"+new string('c',64)}).Outcome==
            MetadataReadOutcome.IdentityUnavailable,"public facade rejects hash-only catalog identity");
        var invalid=Path.Combine(root,"generation-source-818-invalid.png");
        File.WriteAllBytes(invalid,bytes[..12]);
        checks=0;
        var bad=GenerationMetadataReader.ReadWithIdentity(invalid,Stamp(invalid,Good.Value),(_,_)=>{checks++;return Good;});
        Require(bad.Outcome==MetadataReadOutcome.Invalid && bad.Document is null && checks==2,"stable invalid not missing");
        checks=0;
        var changedInvalid=GenerationMetadataReader.ReadWithIdentity(invalid,Stamp(invalid,Good.Value),(_,_)=>++checks==1?Good:Other);
        Require(changedInvalid.Outcome==MetadataReadOutcome.SourceChanged && changedInvalid.Document is null && checks==2,"late identity change supersedes invalid");
        checks=0;
        Require(GenerationMetadataReader.ReadWithIdentity(invalid,Stamp(invalid,Good.Value),(_,_)=>++checks==1?Good:null).Outcome==
            MetadataReadOutcome.IdentityUnavailable,"late unavailable identity supersedes invalid");
        var unsupported=Path.Combine(root,"generation-source-818-unsupported.bin");
        File.WriteAllBytes(unsupported,[1,2,3,4]);
        checks=0;
        Require(GenerationMetadataReader.ReadWithIdentity(unsupported,Stamp(unsupported,Good.Value),(_,_)=>{checks++;return Good;}).Outcome==
            MetadataReadOutcome.UnsupportedContainer && checks==2,"stable unknown container");
        checks=0;
        Require(GenerationMetadataReader.ReadWithIdentity(unsupported,Stamp(unsupported,Good.Value),(_,_)=>++checks==1?Good:Other).Outcome==
            MetadataReadOutcome.SourceChanged && checks==2,"late identity change supersedes unsupported");
        checks=0;
        Require(GenerationMetadataReader.ReadWithIdentity(unsupported,Stamp(unsupported,Good.Value),(_,_)=>++checks==1?Good:null).Outcome==
            MetadataReadOutcome.IdentityUnavailable,"late unavailable identity supersedes unsupported");
        foreach(var negative in new[]{invalid,unsupported})
        {
            using var cancelNegative=new CancellationTokenSource();
            int probes=0;
            try
            {
                _=GenerationMetadataReader.ReadWithIdentity(negative,Stamp(negative,Good.Value),(_,token)=>
                {
                    if(++probes==2)cancelNegative.Cancel();
                    token.ThrowIfCancellationRequested();
                    return Good;
                },cancelNegative.Token);
                throw new InvalidOperationException("Negative post-check cancellation lost.");
            }
            catch(OperationCanceledException){Require(probes==2,"negative cancellation at post-check");}
        }
        using var cts=new CancellationTokenSource();
        cts.Cancel();
        try{_=GenerationMetadataReader.ReadWithIdentity(path,expected,(_,_)=>Good,cts.Token);throw new InvalidOperationException("Cancellation lost.");}
        catch(OperationCanceledException){}
        File.Delete(path);
        Require(GenerationMetadataReader.ReadWithIdentity(path,expected,(_,_)=>Good).Outcome==MetadataReadOutcome.SourceChanged,"deleted source");
        Console.WriteLine("[metadata-818-source] guarded source-read regression passed");
    }
}
