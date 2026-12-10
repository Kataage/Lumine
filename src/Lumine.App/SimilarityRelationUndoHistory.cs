using Lumine.Library;

namespace Lumine.App;

// Application-session state, not owned by the cancellable search dialog.
// Retains one undo per catalog/library, bounded across catalog switches.
internal sealed class SimilarityRelationUndoHistory
{
    internal const int MaxScopes=16;
    internal static SimilarityRelationUndoHistory AppSession {get;}=new();
    internal sealed record Entry(SimilarityRelationReceipt Receipt,string Description);
    private readonly object _gate=new();
    private readonly Dictionary<(string Catalog,long Library),LinkedListNode<Entry>> _byScope=new();
    private readonly LinkedList<Entry> _newest=new();

    internal Entry Remember(SimilarityRelationReceipt receipt,string description)
    {
        var entry=new Entry(receipt,description);
        var scope=(receipt.CatalogIdentity,receipt.LibraryId);
        lock(_gate)
        {
            if(_byScope.Remove(scope,out var prior))_newest.Remove(prior);
            _byScope.Add(scope,_newest.AddFirst(entry));
            if(_byScope.Count>MaxScopes&&_newest.Last is { } oldest)
            {
                _newest.RemoveLast();
                _byScope.Remove((oldest.Value.Receipt.CatalogIdentity,oldest.Value.Receipt.LibraryId));
            }
        }
        return entry;
    }

    internal Entry? Peek(string catalog,long library)
    {
        lock(_gate)return _byScope.TryGetValue((catalog,library),out var item)?item.Value:null;
    }

    // An older async completion must not discard a newer receipt for the
    // same scope. DB undo independently checks the exact committed row.
    internal bool Forget(Entry entry)
    {
        var scope=(entry.Receipt.CatalogIdentity,entry.Receipt.LibraryId);
        lock(_gate)
        {
            if(!_byScope.TryGetValue(scope,out var current)||!ReferenceEquals(entry,current.Value))return false;
            _newest.Remove(current);
            return _byScope.Remove(scope);
        }
    }
}
