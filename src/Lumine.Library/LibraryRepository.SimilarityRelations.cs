namespace Lumine.Library;

// Receipt describes only the explicit relation created by this operation.
// It is not a file-action token. Undo never touches images or their metadata.
public sealed record SimilarityRelationReceipt(string CatalogIdentity,long LibraryId,
    long RelationId,long ParentAssetId,long ChildAssetId,string RelationType,string Note,long CreatedUtcTicks);
public enum SimilarityRelationWriteStatus { Created, AlreadyExists, CatalogChanged }
public sealed record SimilarityRelationWriteResult(SimilarityRelationWriteStatus Status,
    SimilarityRelationReceipt? Receipt=null);

public sealed partial class LibraryRepository
{
    // Caller holds verified source handles for both reviewed stamps through
    // this awaited transaction. The database guard and relation insert must
    // share the SAME write transaction; no check-then-write on another connection.
    public async Task<SimilarityRelationWriteResult> CreateReviewedSimilarityRelationAsync(
        SimilaritySourceStamp parent,SimilaritySourceStamp child,string relationType,string? note,
        CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(parent);ArgumentNullException.ThrowIfNull(child);
        token.ThrowIfCancellationRequested();
        string type=RequireText(relationType,nameof(relationType),64).ToLowerInvariant();
        string memo=note??string.Empty;
        if(memo.Length>4096)throw new ArgumentOutOfRangeException(nameof(note));
        if(parent.AssetId==child.AssetId||parent.LibraryId!=child.LibraryId||
            parent.CatalogIdentity!=child.CatalogIdentity||
            !IsCanonicalFastSimilarityIdentity(parent.Identity)||!IsCanonicalFastSimilarityIdentity(child.Identity))
            return new(SimilarityRelationWriteStatus.CatalogChanged);
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var tx=c.BeginTransaction();
        var a=await ReadSimilaritySourceAsync(c,tx,parent.LibraryId,parent.AssetId,token).ConfigureAwait(false);
        var b=await ReadSimilaritySourceAsync(c,tx,child.LibraryId,child.AssetId,token).ConfigureAwait(false);
        if(a!=parent||b!=child)return new(SimilarityRelationWriteStatus.CatalogChanged);
        var create=new AssetRelationCreate(parent.AssetId,child.AssetId,type,memo);
        long now=DateTimeOffset.UtcNow.UtcDateTime.Ticks;
        long? id=await InsertAssetRelationOnConnectionAsync(c,tx,parent.LibraryId,create,type,now,true,token)
            .ConfigureAwait(false);
        if(id is null)return new(SimilarityRelationWriteStatus.AlreadyExists);
        var receipt=new SimilarityRelationReceipt(parent.CatalogIdentity,parent.LibraryId,id.Value,
            parent.AssetId,child.AssetId,type,memo,now);
        token.ThrowIfCancellationRequested();
        tx.Commit();
        // Return a receipt from the committed transaction. No cancellable
        // reload after commit which could hide a successful mutation.
        return new(SimilarityRelationWriteStatus.Created,receipt);
    }

    // Undo of this exact row only. Other relation types/directions and an
    // existing duplicate must not be deleted. Catalog identity prevents a
    // receipt from another catalog with coincident numeric IDs.
    public async Task<bool> UndoReviewedSimilarityRelationAsync(SimilarityRelationReceipt receipt,
        CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        token.ThrowIfCancellationRequested();
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var tx=c.BeginTransaction();
        if(await ReadSavedSearchCatalogIdentityAsync(c,tx,token).ConfigureAwait(false)!=receipt.CatalogIdentity)
            return false;
        await using var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            DELETE FROM asset_relations
            WHERE id=$id AND library_id=$library AND parent_asset_id=$parent AND child_asset_id=$child
                AND relation_type=$type COLLATE BINARY AND note=$note COLLATE BINARY
                AND created_at_utc_ticks=$created;
            """;
        cmd.Parameters.AddWithValue("$id",receipt.RelationId);
        cmd.Parameters.AddWithValue("$library",receipt.LibraryId);
        cmd.Parameters.AddWithValue("$parent",receipt.ParentAssetId);
        cmd.Parameters.AddWithValue("$child",receipt.ChildAssetId);
        cmd.Parameters.AddWithValue("$type",receipt.RelationType);
        cmd.Parameters.AddWithValue("$note",receipt.Note);
        cmd.Parameters.AddWithValue("$created",receipt.CreatedUtcTicks);
        int count=await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return count==1;
    }
}
