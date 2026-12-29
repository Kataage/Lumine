using System.Globalization;
using System.Text;
using Lumine.Core.GenerationMetadata;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

public enum GenerationSearchPublishOutcome { Rejected, Unchanged, Published, Paused }

// Persisted field IDs. Reordering requires a new projection version.
public enum GenerationSearchField { Positive=0, Negative=1, Model=2, Lora=3, Seed=4 }

public sealed partial class LibraryRepository
{
    public const int GenerationSearchProjectionVersion = 1;

    // Catalog freshness, not physical file validation. The authoritative
    // generation cache has already been guarded by its acquisition path.
    // Reuse this envelope in future indexed reads without reading the BLOB.
    private const string GenerationSearchCurrentEnvelopeSql = """
        a.library_id = p.library_id AND a.id = p.asset_id
        AND l.is_enabled = 1 AND a.extension IN ('png','jpg','jpeg','webp')
        AND a.source_revision = p.source_revision AND a.file_size = p.source_size
        AND a.modified_at_utc_ticks = p.source_modified_utc_ticks
        AND g.source_revision = p.source_revision AND g.source_size = p.source_size
        AND g.source_modified_utc_ticks = p.source_modified_utc_ticks
        AND g.source_identity = p.source_identity
        AND (t.asset_id IS NULL OR t.source_identity = p.source_identity)
        AND g.contract_version = p.contract_version AND g.parser_version = p.parser_version
        AND g.cache_revision = p.cache_revision AND g.status = p.status
        """;

    // Read only the authoritative guarded cache; never accept arbitrary
    // projection values or open image files. Decode outside the write
    // transaction, then recheck the exact observed envelope.
    public async Task<GenerationSearchPublishOutcome> PublishGenerationSearchAsync(
        SourceStamp source,string expectedRelativePath,Func<bool>? canRun=null,
        CancellationToken cancellationToken=default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRelativePath);
        cancellationToken.ThrowIfCancellationRequested();
        if(!IsFastGenerationStamp(source))return GenerationSearchPublishOutcome.Rejected;
        if(canRun is not null&&!canRun())return GenerationSearchPublishOutcome.Paused;
        var disposition=await GetGenerationSearchDispositionAsync(source,expectedRelativePath,cancellationToken).ConfigureAwait(false);
        if(disposition is { } finished)return finished;
        if(canRun is not null&&!canRun())return GenerationSearchPublishOutcome.Paused;
        var entry=await GetDiscoveredGenerationMetadataEntryAsync(source,expectedRelativePath,cancellationToken)
            .ConfigureAwait(false);
        if(entry is null)return GenerationSearchPublishOutcome.Rejected;
        return await PublishGenerationSearchEntryAsync(entry,expectedRelativePath,token: cancellationToken,canRun: canRun).ConfigureAwait(false);
    }

    private async Task<GenerationSearchPublishOutcome> PublishGenerationSearchEntryAsync(
        GenerationMetadataCacheEntry entry,string expectedRelativePath,Func<bool>? canRun,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var d=entry.Document;var s=d.Source;
        if(!IsFastGenerationStamp(s)||!d.IsCurrent(s,GenerationMetadataVersions.ParserVersion)||entry.CacheRevision<=0)
            return GenerationSearchPublishOutcome.Rejected;
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if(canRun is not null&&!canRun())return GenerationSearchPublishOutcome.Paused;
        using var tx=c.BeginTransaction();
        using var guard=c.CreateCommand();guard.Transaction=tx;
        BindGenerationStamp(guard,s);
        guard.Parameters.AddWithValue("$cache",entry.CacheRevision);
        guard.Parameters.AddWithValue("$status",(int)d.Status);
        guard.Parameters.AddWithValue("$family",(int)d.Family);
        guard.Parameters.AddWithValue("$path",expectedRelativePath);
        guard.Parameters.AddWithValue("$projection",GenerationSearchProjectionVersion);
        guard.CommandText="""
            SELECT EXISTS(
                SELECT 1 FROM
                (SELECT $asset AS asset_id,$library AS library_id,$revision AS source_revision,
                    $size AS source_size,$modified AS source_modified_utc_ticks,$identity AS source_identity,
                    $contract AS contract_version,$parser AS parser_version,$cache AS cache_revision,$status AS status) p
                JOIN assets a ON a.id=p.asset_id
                JOIN libraries l ON l.id=a.library_id
                JOIN asset_generation_metadata g ON g.asset_id=a.id
                LEFT JOIN asset_technical_metadata t ON t.asset_id=a.id AND t.source_revision=a.source_revision
                WHERE a.relative_path=$path COLLATE BINARY AND
            """+" "+GenerationSearchCurrentEnvelopeSql+");";
        if(Convert.ToInt32(guard.ExecuteScalar(),CultureInfo.InvariantCulture)!=1)
            return GenerationSearchPublishOutcome.Rejected;
        guard.CommandText="""
            SELECT CASE
              WHEN projection_version>$projection THEN 2
              WHEN projection_version=$projection AND library_id=$library AND source_revision=$revision
                AND source_size=$size AND source_modified_utc_ticks=$modified AND source_identity=$identity
                AND contract_version=$contract AND parser_version=$parser AND cache_revision=$cache
                AND family=$family AND status=$status THEN 1 ELSE 0 END
            FROM generation_search_document WHERE asset_id=$asset;
            """;
        int existing=Convert.ToInt32(guard.ExecuteScalar(),CultureInfo.InvariantCulture);
        if(existing==2)return GenerationSearchPublishOutcome.Rejected;
        if(existing==1)return GenerationSearchPublishOutcome.Unchanged;
        token.ThrowIfCancellationRequested();
        if(canRun is not null&&!canRun())return GenerationSearchPublishOutcome.Paused;
        guard.CommandText="DELETE FROM generation_search_document WHERE asset_id=$asset;";
        guard.ExecuteNonQuery();
        guard.CommandText="""
            INSERT INTO generation_search_document(asset_id,library_id,source_revision,source_size,
                source_modified_utc_ticks,source_identity,contract_version,parser_version,cache_revision,
                projection_version,family,status)
            VALUES($asset,$library,$revision,$size,$modified,$identity,$contract,$parser,$cache,$projection,$family,$status);
            """;
        guard.ExecuteNonQuery();

        if(d.Status is MetadataStatus.Recognized or MetadataStatus.Partial)
        {
            using var stage=c.CreateCommand();stage.Transaction=tx;
            stage.CommandText="INSERT INTO generation_search_stage VALUES($asset,$ordinal,$associated,$complete);";
            stage.Parameters.AddWithValue("$asset",s.AssetId);
            var ordinal=stage.Parameters.Add("$ordinal",SqliteType.Integer);
            var associated=stage.Parameters.Add("$associated",SqliteType.Integer);
            var complete=stage.Parameters.Add("$complete",SqliteType.Integer);
            using var intern=c.CreateCommand();intern.Transaction=tx;
            intern.CommandText="INSERT INTO generation_search_term(value) VALUES($value) ON CONFLICT(value) DO NOTHING;";
            var text=intern.Parameters.Add("$value",SqliteType.Text);
            using var observation=c.CreateCommand();observation.Transaction=tx;
            observation.CommandText="""
                INSERT INTO generation_search_value(asset_id,ordinal,field,role,term_id)
                SELECT $asset,$ordinal,$field,$role,id FROM generation_search_term WHERE value=$value;
                """;
            observation.Parameters.AddWithValue("$asset",s.AssetId);
            var valueOrdinal=observation.Parameters.Add("$ordinal",SqliteType.Integer);
            var field=observation.Parameters.Add("$field",SqliteType.Integer);
            var role=observation.Parameters.Add("$role",SqliteType.Text);
            var value=observation.Parameters.Add("$value",SqliteType.Text);
            for(int i=0;i<d.Stages.Count;i++)
            {
                token.ThrowIfCancellationRequested();
                var st=d.Stages[i];
                bool isAssociated=st.Scope!=ProjectionScope.Unassociated;
                ordinal.Value=i;valueOrdinal.Value=i;
                associated.Value=isAssociated?1:0;
                complete.Value=isAssociated&&d.Status==MetadataStatus.Recognized&&d.Issues.Count==0&&st.Issues.Count==0?1:0;
                stage.ExecuteNonQuery();
                void Add(GenerationSearchField kind,string observedRole,string literal)
                {
                    token.ThrowIfCancellationRequested();
                    string key=literal.Normalize(NormalizationForm.FormC);
                    text.Value=key;intern.ExecuteNonQuery();
                    field.Value=(int)kind;role.Value=observedRole;value.Value=key;
                    if(observation.ExecuteNonQuery()!=1)throw new InvalidDataException("Generation search dictionary reference missing.");
                }
                foreach(var p in st.Prompts)
                {
                    if(p.CharacterIndex is not null)continue;
                    if(p.Role=="positive")Add(GenerationSearchField.Positive,"",p.Text);
                    else if(p.Role=="negative")Add(GenerationSearchField.Negative,"",p.Text);
                }
                foreach(var m in st.Models)Add(GenerationSearchField.Model,m.Role,m.Name);
                foreach(var lora in st.Loras)Add(GenerationSearchField.Lora,lora.Role,lora.Name);
                if(st.SeedDecimal is { } seed)Add(GenerationSearchField.Seed,"",seed);
            }
        }
        token.ThrowIfCancellationRequested();
        if(canRun is not null&&!canRun())return GenerationSearchPublishOutcome.Paused;
        tx.Commit();
        return GenerationSearchPublishOutcome.Published;
    }
}
