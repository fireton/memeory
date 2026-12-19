using System.Text.Json;
using Npgsql;

namespace MemeSearch;

public record SourcePost(Publication Id, string Scope, string Source, string Locator, string Fingerprint,
    string Pipeline, string Caption, string? Origin = null, DateTimeOffset? Published = null, string? AlbumFileId = null);
public record IndexJob(SourcePost Post, long Revision, Guid Lease, int Attempts);
public record SearchHit(Publication Id, string Description, string? AlbumFileId = null, string? ExportFingerprint = null);
public record SemanticPosition(Publication Id, double Distance, long Rank, string Description);
public record LexicalEvidence(string[] Matched, int Total, int Minimum, bool Exact);
public record DeliveredResult(int ReturnedId, Publication Source, int? AlbumId = null, int? AlbumPosition = null);

public sealed class MvpStore(string connection) : IAsyncDisposable
{
    public const int SemanticCandidateLimit = 20;
    private const string SearchColumns = """
        m.chat_id,m.message_id,m.analysis->>'Description' AS description,j.album_file_id,
        CASE WHEN j.source='export' THEN j.fingerprint END AS export_fingerprint
        """;
    private const string SearchSource = """
        FROM memeory.memes m JOIN memeory.index_jobs j USING (chat_id,message_id)
        WHERE m.chat_id=ANY($1) AND j.status='Indexed'
        """;
    private const string WordEvidence = $"""
        WITH terms AS MATERIALIZED (
            SELECT word, plainto_tsquery('pg_catalog.russian', word) AS query
            FROM unnest($3::text[]) AS word
        ), documents AS MATERIALIZED (
            SELECT {SearchColumns},
                strpos(' ' || visible || ' ', ' ' || $2 || ' ')>0 AS exact,
                string_to_array(visible || ' ' || keywords || ' ' || m.caption, ' ') AS raw_words,
                to_tsvector('pg_catalog.russian',
                    concat_ws(' ', visible, keywords, m.caption,
                        replace(lower(m.analysis->>'Description'), 'ё', 'е'))) AS lexemes
            {SearchSource}
        ), ranked AS (
            SELECT chat_id,message_id,description,album_file_id,export_fingerprint,exact,
                ARRAY(SELECT word FROM terms
                      WHERE word=ANY(documents.raw_words) OR documents.lexemes @@ terms.query
                      ORDER BY word) AS matched
            FROM documents
        )
        """;
    private readonly NpgsqlDataSource db = NpgsqlDataSource.Create(connection);

    private static int MinimumMatches(int count, SearchThresholds thresholds) =>
        Math.Max(1, (int)Math.Ceiling(count * thresholds.LexicalCoverage));

    private static NpgsqlCommand Command(NpgsqlCommand cmd, object?[] values)
    {
        foreach (var value in values) cmd.Parameters.AddWithValue(value ?? DBNull.Value);
        return cmd;
    }

    private NpgsqlCommand Query(string sql, params object?[] parameters) =>
        Command(db.CreateCommand(sql), parameters);

    private static NpgsqlCommand Query(NpgsqlTransaction tx, string sql, params object?[] parameters) =>
        Command(new NpgsqlCommand(sql, tx.Connection, tx), parameters);

    private async Task<object?> Scalar(string sql, params object?[] parameters)
    {
        await using var cmd = Query(sql, parameters);
        return await cmd.ExecuteScalarAsync();
    }

    public async Task Migrate()
    {
        using var stream = typeof(MvpStore).Assembly.GetManifestResourceStream("MemeSearch.MvpSchema.sql")!;
        using var reader = new StreamReader(stream);
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var cmd = Query(tx, "SELECT pg_advisory_xact_lock(61920166); " + await reader.ReadToEndAsync());
        await cmd.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    public async Task Check() =>
        await Scalar("""
            SELECT (SELECT count(j.album_file_id) FROM memeory.index_jobs j
                    JOIN memeory.memes m USING (chat_id,message_id) WHERE false)
                 + (SELECT count(*) FROM memeory.delivered_results WHERE false)
            """);

    public async Task<long> Offset() => Convert.ToInt64(await Scalar(
        "SELECT next_offset FROM memeory.telegram_state WHERE singleton"));

    public async Task<bool> Known(SourcePost post) => (bool)(await Scalar("""
        SELECT EXISTS (SELECT FROM memeory.index_jobs WHERE chat_id=$1 AND message_id=$2
        AND (status='Removed' OR (fingerprint=$3 AND pipeline=$4)
             OR (source='telegram' AND $5='export')))
        """, post.Id.Chat, post.Id.Message, post.Fingerprint, post.Pipeline, post.Source))!;

    public async Task<bool> Enqueue(SourcePost? post, long? offset = null)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var changed = false;
        if (offset is { } next)
        {
            await using var update = Query(tx, """
                INSERT INTO memeory.telegram_state (next_offset) VALUES ($1)
                ON CONFLICT (singleton) DO UPDATE SET next_offset=excluded.next_offset
                WHERE telegram_state.next_offset < excluded.next_offset
                """, next);
            if (await update.ExecuteNonQueryAsync() == 0) return false;
        }

        if (post is { } p)
        {
            await using var job = Query(tx, """
                INSERT INTO memeory.index_jobs AS j
                    (chat_id,message_id,scope,source,locator,fingerprint,pipeline,caption,origin,published_at,album_file_id)
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                ON CONFLICT (chat_id,message_id) DO UPDATE SET
                    scope=excluded.scope, source=excluded.source, locator=excluded.locator,
                    fingerprint=excluded.fingerprint, pipeline=excluded.pipeline, caption=excluded.caption,
                    origin=excluded.origin, published_at=excluded.published_at, album_file_id=excluded.album_file_id, status='Pending',
                    revision=j.revision+1, attempts=0, next_attempt=now(), lease_id=NULL, lease_until=NULL,last_error=NULL
                WHERE j.status <> 'Removed'
                  AND NOT (j.source='telegram' AND excluded.source='export')
                  AND (j.fingerprint,j.pipeline,j.album_file_id) IS DISTINCT FROM
                    (excluded.fingerprint,excluded.pipeline,excluded.album_file_id)
                """, p.Id.Chat, p.Id.Message, p.Scope, p.Source, p.Locator, p.Fingerprint,
                p.Pipeline, p.Caption, p.Origin, p.Published, p.AlbumFileId);
            changed = await job.ExecuteNonQueryAsync() != 0;
        }

        await tx.CommitAsync();
        return changed;
    }

    public async Task<IndexJob?> Claim(long[] channels, string pipeline)
    {
        await using var cmd = Query("""
            WITH target AS (
                SELECT chat_id,message_id FROM memeory.index_jobs
                WHERE chat_id=ANY($1) AND ((status='Pending' AND next_attempt<=now())
                    OR (status='Processing' AND lease_until<=now()))
                ORDER BY next_attempt,chat_id,message_id LIMIT 1 FOR UPDATE SKIP LOCKED
            )
            UPDATE memeory.index_jobs j SET status='Processing', attempts=attempts+1,
                pipeline=$2, lease_id=$3, lease_until=now()+interval '5 minutes'
            FROM target t WHERE j.chat_id=t.chat_id AND j.message_id=t.message_id
            RETURNING j.chat_id,j.message_id,scope,source,locator,fingerprint,pipeline,caption,revision,lease_id,attempts
            """, channels, pipeline, Guid.NewGuid());
        await using var row = await cmd.ExecuteReaderAsync();
        if (!await row.ReadAsync()) return null;
        var post = new SourcePost(new(row.GetInt64(0), row.GetInt32(1)), row.GetString(2), row.GetString(3),
            row.GetString(4), row.GetString(5), row.GetString(6), row.GetString(7));
        return new(post, row.GetInt64(8), row.GetGuid(9), row.GetInt32(10));
    }

    public async Task<bool> Complete(IndexJob job, Analysis analysis, float[] embedding, string model)
    {
        var p = job.Post;
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var mark = Query(tx, """
            UPDATE memeory.index_jobs SET status='Indexed',lease_id=NULL,lease_until=NULL,last_error=NULL
            WHERE chat_id=$1 AND message_id=$2 AND revision=$3 AND lease_id=$4 AND status='Processing'
            """, p.Id.Chat, p.Id.Message, job.Revision, job.Lease);
        if (await mark.ExecuteNonQueryAsync() != 1) return false;

        await using var save = Query(tx, """
            INSERT INTO memeory.memes (chat_id,message_id,analysis,vision_model,embedding_model,
                prompt_version,visible,keywords,caption,embedding)
            VALUES ($1,$2,$3::jsonb,$4,'text-embedding-3-small',$5,$6,$7,$8,$9::real[]::vector)
            ON CONFLICT (chat_id,message_id) DO UPDATE SET analysis=excluded.analysis,
                vision_model=excluded.vision_model,embedding_model=excluded.embedding_model,prompt_version=excluded.prompt_version,
                visible=excluded.visible,keywords=excluded.keywords,caption=excluded.caption,
                embedding=excluded.embedding,indexed_at=now()
            """, p.Id.Chat, p.Id.Message, JsonSerializer.Serialize(analysis), model, OpenAi.PromptVersion,
            Search.Normalize(analysis.VisibleText), Search.Normalize(string.Join(' ', analysis.Keywords)),
            Search.Normalize(p.Caption), embedding);
        await save.ExecuteNonQueryAsync();
        await tx.CommitAsync();
        return true;
    }

    public async Task Fail(IndexJob job, string error, bool retry, int retryAfter = 0, bool defer = false)
    {
        await using var cmd = Query("""
            UPDATE memeory.index_jobs SET status=$5,lease_id=NULL,lease_until=NULL,last_error=$6,
                next_attempt=now()+($7 * interval '1 second'), attempts=attempts-CASE WHEN $8 THEN 1 ELSE 0 END
            WHERE chat_id=$1 AND message_id=$2 AND revision=$3 AND lease_id=$4 AND status='Processing'
            """, job.Post.Id.Chat, job.Post.Id.Message, job.Revision, job.Lease,
            defer || retry && job.Attempts < 5 ? "Pending" : "Failed", error,
            Math.Max(retryAfter, Math.Min(300, 5 << Math.Min(job.Attempts, 6))), defer);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<bool> Remove(Publication id)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var mark = Query(tx, """
            UPDATE memeory.index_jobs SET status='Removed',revision=revision+1,lease_id=NULL,lease_until=NULL
            WHERE chat_id=$1 AND message_id=$2
            """, id.Chat, id.Message);
        if (await mark.ExecuteNonQueryAsync() == 0) return false;
        await using var delete = Query(tx, "DELETE FROM memeory.memes WHERE chat_id=$1 AND message_id=$2", id.Chat, id.Message);
        await delete.ExecuteNonQueryAsync();
        await tx.CommitAsync();
        return true;
    }

    public async Task<bool> Reindex(Publication id, string pipeline)
    {
        await using var cmd = Query("""
            UPDATE memeory.index_jobs SET status='Pending',revision=revision+1,pipeline=$3,
                attempts=0,next_attempt=now(),lease_id=NULL,lease_until=NULL,last_error=NULL
            WHERE chat_id=$1 AND message_id=$2 AND source='telegram' AND status<>'Removed'
            """, id.Chat, id.Message, pipeline);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    public async Task<string?> ExportFingerprintForReindex(Publication id) => (string?)await Scalar("""
        SELECT fingerprint FROM memeory.index_jobs WHERE chat_id=$1 AND message_id=$2
            AND source='export' AND status IN ('Indexed','Failed')
        """, id.Chat, id.Message);

    public async Task<bool> ReindexExport(Publication id, string fingerprint, string locator, string pipeline)
    {
        await using var cmd = Query("""
            UPDATE memeory.index_jobs SET status='Pending',revision=revision+1,locator=$4,pipeline=$5,
                attempts=0,next_attempt=now(),lease_id=NULL,lease_until=NULL,last_error=NULL
            WHERE chat_id=$1 AND message_id=$2 AND source='export' AND fingerprint=$3
                AND status IN ('Indexed','Failed')
            """, id.Chat, id.Message, fingerprint, locator, pipeline);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    public async Task<string> Scope(long user) => (string?)await Scalar(
        "SELECT scope FROM memeory.user_settings WHERE user_id=$1", user) ?? "main";

    public async Task SetScope(long user, string scope)
    {
        await using var cmd = Query("""
            INSERT INTO memeory.user_settings VALUES ($1,$2)
            ON CONFLICT (user_id) DO UPDATE SET scope=excluded.scope
            """, user, scope);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<string> Stats(long[] channels)
    {
        await using var cmd = Query("""
            SELECT status,count(*) FROM memeory.index_jobs WHERE chat_id=ANY($1) GROUP BY status ORDER BY status
            """, channels);
        await using var rows = await cmd.ExecuteReaderAsync();
        List<string> statuses = [];
        while (await rows.ReadAsync()) statuses.Add($"{rows.GetString(0)}: {rows.GetInt64(1)}");
        return string.Join("\n", statuses);
    }

    public async Task<decimal> Spend() => (decimal)(await Scalar("""
        SELECT coalesce(sum(estimated_usd),0) FROM memeory.api_usage WHERE day=(now() AT TIME ZONE 'UTC')::date
        """))!;

    public async Task AddUsage(int input, int output, decimal cost)
    {
        await using var cmd = Query("""
            INSERT INTO memeory.api_usage AS u VALUES ((now() AT TIME ZONE 'UTC')::date,$1,$2,$3)
            ON CONFLICT (day) DO UPDATE SET input_tokens=u.input_tokens+excluded.input_tokens,
                output_tokens=u.output_tokens+excluded.output_tokens,estimated_usd=u.estimated_usd+excluded.estimated_usd
            """, input, output, cost);
        await cmd.ExecuteNonQueryAsync();
    }

    public Task<SearchHit[]> Find(string normalized, float[]? embedding, long[] channels, int limit = 5, bool wide = false) =>
        Find(normalized, channels, () => Task.FromResult(embedding), limit, wide);

    public async Task SaveDelivered(long owner, IReadOnlyList<DeliveredResult> results)
    {
        await using var cmd = Query("""
            INSERT INTO memeory.delivered_results (owner_id,returned_id,chat_id,message_id,album_id,album_position)
            SELECT $1,returned_id,chat_id,message_id,nullif(album_id,0),nullif(album_position,0)
            FROM unnest($2::integer[],$3::bigint[],$4::integer[],$5::integer[],$6::integer[])
                AS r(returned_id,chat_id,message_id,album_id,album_position)
            ON CONFLICT (owner_id,returned_id) DO UPDATE SET chat_id=excluded.chat_id,
                message_id=excluded.message_id,album_id=excluded.album_id,album_position=excluded.album_position
            """, owner, results.Select(r => r.ReturnedId).ToArray(),
            results.Select(r => r.Source.Chat).ToArray(), results.Select(r => r.Source.Message).ToArray(),
            results.Select(r => r.AlbumId ?? 0).ToArray(), results.Select(r => r.AlbumPosition ?? 0).ToArray());
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<DeliveredResult?> Delivered(long owner, int returnedId, int? albumPosition = null)
    {
        await using var cmd = Query("""
            SELECT chosen.returned_id,chosen.chat_id,chosen.message_id,chosen.album_id,chosen.album_position
            FROM memeory.delivered_results reply
            JOIN memeory.delivered_results chosen ON chosen.owner_id=reply.owner_id AND
                CASE WHEN $3=0 THEN chosen.returned_id=reply.returned_id
                     ELSE chosen.album_id=reply.album_id AND chosen.album_position=$3 END
            WHERE reply.owner_id=$1 AND reply.returned_id=$2
            """, owner, returnedId, albumPosition ?? 0);
        await using var row = await cmd.ExecuteReaderAsync();
        if (!await row.ReadAsync()) return null;
        return new(row.GetInt32(0), new(row.GetInt64(1), row.GetInt32(2)),
            row.IsDBNull(3) ? null : row.GetInt32(3), row.IsDBNull(4) ? null : row.GetInt32(4));
    }

    public async Task<DeliveredResult?> LatestAlbumResult(long owner, int position)
    {
        await using var cmd = Query("""
            SELECT returned_id,chat_id,message_id,album_id,album_position
            FROM memeory.delivered_results
            WHERE owner_id=$1 AND album_position=$2 AND album_id=(
                SELECT max(album_id) FROM memeory.delivered_results WHERE owner_id=$1
            )
            """, owner, position);
        await using var row = await cmd.ExecuteReaderAsync();
        return await row.ReadAsync()
            ? new(row.GetInt32(0), new(row.GetInt64(1), row.GetInt32(2)), row.GetInt32(3), row.GetInt32(4))
            : null;
    }

    public async Task<SemanticPosition[]> SemanticPositions(int messageId, float[] embedding, long[] channels)
    {
        await using var cmd = Query("""
            WITH distances AS MATERIALIZED (
                SELECT m.chat_id,m.message_id,embedding <=> $2::real[]::vector AS distance,
                    coalesce(m.analysis->>'Description', '') AS description
                FROM memeory.memes m JOIN memeory.index_jobs j USING (chat_id,message_id)
                WHERE m.chat_id=ANY($1) AND j.status='Indexed'
            ), ranked AS (
                SELECT *,row_number() OVER (ORDER BY distance,chat_id,message_id) AS rank
                FROM distances WHERE distance <= 2
            )
            SELECT chat_id,message_id,distance,rank,description FROM ranked WHERE message_id=$3 ORDER BY rank
            """, channels, embedding, messageId);
        await using var rows = await cmd.ExecuteReaderAsync();
        List<SemanticPosition> positions = [];
        while (await rows.ReadAsync())
            positions.Add(new(new(rows.GetInt64(0), rows.GetInt32(1)), rows.GetDouble(2), rows.GetInt64(3), rows.GetString(4)));
        return positions.ToArray();
    }

    public async Task<LexicalEvidence?> ExplainWords(string normalized, Publication id, SearchThresholds thresholds)
    {
        var terms = Search.LexicalTerms(normalized);
        await using var cmd = Query($"""
            {WordEvidence}
            SELECT matched,exact FROM ranked WHERE message_id=$4
            """, new[] { id.Chat }, normalized, terms, id.Message);
        await using var row = await cmd.ExecuteReaderAsync();
        return await row.ReadAsync()
            ? new(row.GetFieldValue<string[]>(0), terms.Length, MinimumMatches(terms.Length, thresholds), row.GetBoolean(1))
            : null;
    }

    public async Task<SearchHit[]> FindQuoted(string normalized, long[] channels, int limit = 5)
    {
        if (normalized.Length == 0) return [];
        await using var cmd = Query($"""
            SELECT {SearchColumns} {SearchSource}
            AND strpos(' ' || m.visible || ' ', ' ' || $2 || ' ') > 0
            ORDER BY m.chat_id,m.message_id LIMIT $3
            """, channels, normalized, limit);
        await using var rows = await cmd.ExecuteReaderAsync();
        List<SearchHit> hits = [];
        while (await rows.ReadAsync())
            hits.Add(new(new(rows.GetInt64(0), rows.GetInt32(1)), rows.GetString(2),
                rows.IsDBNull(3) ? null : rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4)));
        return hits.ToArray();
    }

    public async Task<SearchHit[]> Find(string normalized, long[] channels, Func<Task<float[]?>> embed,
        int limit = 5, bool wide = false, SearchThresholds? thresholds = null)
    {
        thresholds ??= new();
        var terms = Search.LexicalTerms(normalized);
        var minimumMatches = wide ? 1 : MinimumMatches(terms.Length, thresholds);
        Dictionary<string, SearchHit> hits = [];
        async Task<(string[] IDs, string[] Exact)> Read(NpgsqlCommand cmd, bool hasExact,
            List<(string Id, double Distance)>? neighbors = null)
        {
            await using var owned = cmd;
            await using var rows = await owned.ExecuteReaderAsync();
            List<string> ids = [], exact = [];
            while (await rows.ReadAsync())
            {
                var id = new Publication(rows.GetInt64(0), rows.GetInt32(1));
                var key = $"{id.Chat}/{id.Message}";
                hits[key] = new(id, rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3),
                    rows.IsDBNull(4) ? null : rows.GetString(4));
                ids.Add(key);
                if (hasExact && rows.GetBoolean(5)) exact.Add(key);
                if (neighbors is not null) neighbors.Add((key, rows.GetDouble(5)));
            }
            return (ids.ToArray(),exact.ToArray());
        }

        var words = await Read(Query($"""
            {WordEvidence}
            SELECT chat_id,message_id,description,album_file_id,export_fingerprint,exact
            FROM ranked WHERE exact OR cardinality(matched) >= $4
            ORDER BY exact DESC,cardinality(matched) DESC,chat_id,message_id
            """, channels, normalized, terms, minimumMatches), true);
        if (!wide && normalized.Contains(' ') && words.Exact.Length > 0)
            return words.Exact.Take(limit).Select(id => hits[id]).ToArray();

        var embedding = await embed();
        var distanceLimit = wide ? 2d : 1d - thresholds.CosineSimilarity;
        List<(string Id, double Distance)>? neighbors = !wide && limit > 1 && thresholds.MinTopResultGap > 0 ? [] : null;
        string[] semantic = embedding is null ? [] : (await Read(Query($"""
            SELECT {SearchColumns}, embedding <=> $2::real[]::vector AS distance {SearchSource}
            AND (embedding <=> $2::real[]::vector) <= $3
            ORDER BY distance,m.chat_id,m.message_id LIMIT $4
            """, channels, embedding, neighbors is null ? distanceLimit : 2d, SemanticCandidateLimit),
            hasExact: false, neighbors)).IDs;
        if (neighbors is not null)
            semantic = neighbors.Where(n => n.Distance <= distanceLimit).Select(n => n.Id).ToArray();

        var ranked = Search.Fuse(words.Exact, semantic, words.IDs).Take(limit).ToArray();
        if (ranked.Length > 1 && neighbors is { Count: >= 2 } && semantic.Length > 0 && ranked[0] == semantic[0] &&
            neighbors[0].Distance <= 1d - SearchThresholds.DefaultCosineSimilarity &&
            neighbors[1].Distance - neighbors[0].Distance >= thresholds.MinTopResultGap)
            return [hits[ranked[0]]];
        return ranked.Select(id => hits[id]).ToArray();
    }

    public ValueTask DisposeAsync() => db.DisposeAsync();
}
