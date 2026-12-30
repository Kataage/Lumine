using Lumine.Core;

namespace Lumine.Library;

public enum ContentVerificationState { Unknown, Idle, Waiting, Running, Incomplete, Completed, Failed }

public sealed record ContentVerificationSnapshot(ContentVerificationState State,
    long Generation = 0, long Checked = 0, long Invalidated = 0, long DeferredOrFailed = 0);

internal sealed class DeferredContentVerifier : IAsyncDisposable
{
    private readonly long _libraryId;
    private readonly string _root;
    private readonly LibraryRepository _repository;
    private readonly LibraryChangeProcessor _processor;
    private readonly Func<bool> _foregroundQuiet;
    private readonly Func<IDisposable?> _tryEnter;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _worker;
    private ContentVerificationSnapshot _snapshot = new(ContentVerificationState.Unknown);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);

    internal DeferredContentVerifier(long libraryId,string root,LibraryRepository repository,
        LibraryChangeProcessor processor,Func<bool> foregroundQuiet,Func<IDisposable?> tryEnter)
    {
        _libraryId=libraryId;
        _root=Path.GetFullPath(root);
        _repository=repository;
        _processor=processor;
        _foregroundQuiet=foregroundQuiet;
        _tryEnter=tryEnter;
        _worker=Task.Run(()=>RunAsync(_shutdown.Token));
    }

    internal ContentVerificationSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        try { await _worker.ConfigureAwait(false); }
        finally { _shutdown.Dispose(); }
    }

    private async Task RunAsync(CancellationToken token)
    {
        long? blockedGeneration=null;
        try
        {
            while(true)
            {
                token.ThrowIfCancellationRequested();
                var observedRequest = _processor.ContentVerificationVersion;
                var pending=await _repository.ReadContentVerificationGenerationAsync(_libraryId,token).ConfigureAwait(false);
                if(pending is null || pending==blockedGeneration)
                {
                    if(pending is null && Snapshot.State!=ContentVerificationState.Completed)
                        Volatile.Write(ref _snapshot,new(ContentVerificationState.Idle));
                    // A new reconciliation generation can arrive after watcher
                    // overflow. Wait on the existing processor's versioned
                    // signal, without polling DB while idle (including USN users).
                    await _processor.WaitForContentVerificationRequestAsync(observedRequest,token).ConfigureAwait(false);
                    continue;
                }
                var generation=pending.Value;
                var horizon=await _repository.ReadContentVerificationHorizonAsync(_libraryId,token).ConfigureAwait(false);
                long cursor=0,checkedCount=0,invalidated=0,failures=0;
                var changedGeneration=false;
                while(true)
                {
                    token.ThrowIfCancellationRequested();
                    if(await _repository.ReadContentVerificationGenerationAsync(_libraryId,token).ConfigureAwait(false)!=generation)
                    { changedGeneration=true;break; }
                    if(!_foregroundQuiet())
                    {
                        Volatile.Write(ref _snapshot,new(ContentVerificationState.Waiting,generation,checkedCount,invalidated,failures));
                        await Task.Delay(Poll,token).ConfigureAwait(false);continue;
                    }
                    var page=await _repository.ReadContentVerificationPageAsync(_libraryId,cursor,horizon,16,token).ConfigureAwait(false);
                    if(page.Count==0)break;
                    foreach(var item in page)
                    {
                        bool completed=false;
                        while(!completed)
                        {
                            token.ThrowIfCancellationRequested();
                            if(!_foregroundQuiet())
                            {
                                Volatile.Write(ref _snapshot,new(ContentVerificationState.Waiting,generation,checkedCount,invalidated,failures));
                                await Task.Delay(Poll,token).ConfigureAwait(false);continue;
                            }
                            if(await _repository.ReadContentVerificationGenerationAsync(_libraryId,token).ConfigureAwait(false)!=generation)
                            { changedGeneration=true;break; }
                            using var admission=_tryEnter();
                            if(admission is null)
                            { await Task.Delay(Poll,token).ConfigureAwait(false);continue; }
                            Volatile.Write(ref _snapshot,new(ContentVerificationState.Running,generation,checkedCount,invalidated,failures));
                            try
                            {
                                if(await VerifyOneAsync(item,token).ConfigureAwait(false))invalidated++;
                                checkedCount++;
                                completed=true;
                            }
                            catch(OperationCanceledException) when(!token.IsCancellationRequested)
                            {
                                // A chunk-boundary yield is retryable; no cursor
                                // advance until this source gets a terminal outcome.
                            }
                            catch(Exception exception) when(exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                            {
                                if(await _repository.IsContentWitnessCurrentAsync(_libraryId,item,token).ConfigureAwait(false))
                                    failures++;
                                checkedCount++;
                                completed=true;
                            }
                        }
                        if(changedGeneration)break;
                        cursor=item.AssetId;
                    }
                    if(changedGeneration)break;
                }
                if(changedGeneration)continue;
                if(failures==0 && await _repository.CompleteContentVerificationAsync(_libraryId,generation,token).ConfigureAwait(false))
                    Volatile.Write(ref _snapshot,new(ContentVerificationState.Completed,generation,checkedCount,invalidated));
                else if(failures!=0)
                {
                    blockedGeneration=generation;
                    Volatile.Write(ref _snapshot,new(ContentVerificationState.Incomplete,generation,checkedCount,invalidated,failures));
                }
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { }
        catch(Exception)
        {
            // Persisted pending state remains; the owner can inspect the
            // status and retry with an explicit reconciliation or next open.
            var previous=Snapshot;
            Volatile.Write(ref _snapshot,previous with {State=ContentVerificationState.Failed});
        }
    }

    private async Task<bool> VerifyOneAsync(ContentVerificationCandidate item,CancellationToken token)
    {
        string relative=LibraryPaths.NormalizeRelativePath(item.RelativePath);
        var path=Path.GetFullPath(Path.Combine(_root,relative.Replace('/',Path.DirectorySeparatorChar)));
        var inside=Path.GetRelativePath(_root,path);
        if(Path.IsPathRooted(inside)||inside=="."||inside==".."||
           inside.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
            throw new IOException("Content witness path escaped library.");
        // Mirror the library's no-reparse enumeration rule and decline any
        // redirected file or directory rather than hash outside the library.
        for(string? part=path;part is not null;part=Path.GetDirectoryName(part))
        {
            if((File.GetAttributes(part)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("Content witness path uses reparse point.");
        }
        using var guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.SequentialScan);
        var length=guard.Length;
        var modified=File.GetLastWriteTimeUtc(guard.SafeFileHandle).Ticks;
        var fast=FileSourceIdentityProbe.ReadFast(guard,token);
        var mismatch=length!=item.Size || modified!=item.Modified
            || (fast is not null && !string.Equals(fast.Value,item.Identity,StringComparison.Ordinal));
        if(!mismatch)
        {
            var digest=FileSourceIdentityProbe.ReadContentHash(guard,_foregroundQuiet,token);
            mismatch=!string.Equals(digest.Value,item.Witness,StringComparison.Ordinal);
        }
        if(!_foregroundQuiet())throw new OperationCanceledException("Content verification yielded before publication.");
        return mismatch && await _processor.InvalidateContentWitnessAsync(item,length,modified,token).ConfigureAwait(false);
    }
}
