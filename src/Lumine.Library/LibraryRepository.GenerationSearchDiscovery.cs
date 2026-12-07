using System.Globalization;
using Lumine.Core.GenerationMetadata;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

public sealed record GenerationSearchDiscoveryItem(SourceStamp Source,string RelativePath);
public sealed record GenerationSearchDiscoveryPage(
    long NextAfterId,bool Completed,int Scanned,int Current,int AwaitingCache,int Conflicting,
    int Disabled,int Unsupported,IReadOnlyList<GenerationSearchDiscoveryItem> Items);

public sealed partial class LibraryRepository
{
    public const int MaxGenerationSearchDiscoveryPageSize=128;

    // Cache envelope-only test. No document column, no decompression and
    // no physical-source access. Future versions must not be overwritten.
    private const string GenerationSearchCacheCurrentSql="""
        g.asset_id IS NOT NULL AND g.source_revision=a.source_revision
        AND g.source_size=a.file_size AND g.source_modified_utc_ticks=a.modified_at_utc_ticks
        AND (t.asset_id IS NULL OR t.source_identity=g.source_identity)
        AND g.contract_version=$contract AND g.parser_version=$parser
        """;
    private const string GenerationSearchJoinsSql="""
        FROM assets a
        JOIN libraries l ON l.id=a.library_id
        LEFT JOIN asset_technical_metadata t ON t.asset_id=a.id AND t.source_revision=a.source_revision
        LEFT JOIN asset_generation_metadata g ON g.asset_id=a.id
        LEFT JOIN generation_search_document p ON p.asset_id=a.id
        """;
    // Null means actual publication work is required. The fast return is
    // snapshot-current only, not a payload integrity audit. Later publication
    // and future indexed reads recheck freshness in their own snapshot.
    private async Task<GenerationSearchPublishOutcome?> GetGenerationSearchDispositionAsync(
        SourceStamp source,string expectedRelativePath,CancellationToken token)
    {
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var cmd=c.CreateCommand();
        BindGenerationStamp(cmd,source);
        cmd.Parameters.AddWithValue("$path",expectedRelativePath);
        cmd.Parameters.AddWithValue("$projection",GenerationSearchProjectionVersion);
        cmd.CommandText="""
            SELECT CASE WHEN p.projection_version>$projection THEN 2
              WHEN p.projection_version=$projection AND
            """+" "+GenerationSearchCurrentEnvelopeSql+"""
             THEN 1 ELSE 0 END
            """+" "+GenerationSearchJoinsSql+"""
             WHERE a.id=$asset AND a.library_id=$library AND a.relative_path=$path COLLATE BINARY
             AND a.source_revision=$revision AND a.file_size=$size AND a.modified_at_utc_ticks=$modified
             AND l.is_enabled=1 AND a.extension IN ('png','jpg','jpeg','webp')
             AND g.source_identity=$identity AND
            """+" "+GenerationSearchCacheCurrentSql+";";
        var result=await cmd.ExecuteScalarAsync(token).ConfigureAwait(false);
        return result is null or DBNull?GenerationSearchPublishOutcome.Rejected:
            Convert.ToInt32(result,CultureInfo.InvariantCulture) switch
            {
                1=>GenerationSearchPublishOutcome.Unchanged,
                2=>GenerationSearchPublishOutcome.Rejected,
                _=>null
            };
    }

    // Fixed horizon from the existing global asset-ID API. Only at most
    // limit asset rows per call, even if every row is already current or
    // disabled. A caller persists/retains the cursor only after its work
    // completes; a restart at zero is safe and cheap for current envelopes.
    // New assets and refreshes behind the cursor belong to the next sweep.
    public async Task<GenerationSearchDiscoveryPage> DiscoverGenerationSearchAsync(
        long afterId,long throughId,int limit=MaxGenerationSearchDiscoveryPageSize,
        CancellationToken token=default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterId);
        ArgumentOutOfRangeException.ThrowIfLessThan(throughId,afterId);
        if(limit is <1 or >MaxGenerationSearchDiscoveryPageSize)throw new ArgumentOutOfRangeException(nameof(limit));
        token.ThrowIfCancellationRequested();
        if(afterId==throughId)return new(throughId,true,0,0,0,0,0,0,[]);
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var cmd=c.CreateCommand();
        cmd.Parameters.AddWithValue("$after",afterId);
        cmd.Parameters.AddWithValue("$through",throughId);
        cmd.Parameters.AddWithValue("$limit",limit);
        cmd.Parameters.AddWithValue("$contract",GenerationMetadataVersions.ContractVersion);
        cmd.Parameters.AddWithValue("$parser",GenerationMetadataVersions.ParserVersion);
        cmd.Parameters.AddWithValue("$projection",GenerationSearchProjectionVersion);
        cmd.CommandText="""
            SELECT a.id,a.library_id,a.relative_path,a.source_revision,a.file_size,
                   a.modified_at_utc_ticks,g.source_identity,
              CASE WHEN l.is_enabled=0 THEN 3
                   WHEN a.extension NOT IN ('png','jpg','jpeg','webp') THEN 4
                   WHEN g.contract_version>$contract OR g.parser_version>$parser
                     OR p.projection_version>$projection THEN 2
                   WHEN NOT COALESCE((
            """+" "+GenerationSearchCacheCurrentSql+"""
            ),0) THEN 1
                   WHEN p.projection_version=$projection AND
            """+" "+GenerationSearchCurrentEnvelopeSql+"""
             THEN 5 ELSE 0 END
            """+" "+GenerationSearchJoinsSql+"""
             WHERE a.id>$after AND a.id<=$through ORDER BY a.id LIMIT $limit;
            """;
        var items=new List<GenerationSearchDiscoveryItem>(limit);
        long last=afterId;
        int scanned=0,current=0,awaiting=0,conflict=0,disabled=0,unsupported=0;
        await using var r=await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        while(await r.ReadAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            last=r.GetInt64(0);scanned++;
            switch(r.GetInt32(7))
            {
                case 1: awaiting++;continue;
                case 2: conflict++;continue;
                case 3: disabled++;continue;
                case 4: unsupported++;continue;
            }
            var stamp=new SourceStamp(r.GetInt64(1),last,r.GetInt64(3),r.GetInt64(4),r.GetInt64(5),
                r.IsDBNull(6)?null:r.GetString(6));
            if(!IsFastGenerationStamp(stamp)){conflict++;continue;}
            if(r.GetInt32(7)==5){current++;continue;}
            items.Add(new(stamp,r.GetString(2)));
        }
        token.ThrowIfCancellationRequested();
        bool completed=scanned<limit||last==throughId;
        return new(completed?throughId:last,completed,scanned,current,awaiting,conflict,disabled,unsupported,items.AsReadOnly());
    }
}
