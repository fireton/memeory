using Npgsql;

namespace MemeSearch;

// Session-local rows isolate experiments and prevent stale results from earlier runs.
public sealed class Store : IAsyncDisposable
{
    private readonly NpgsqlConnection db = new(new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1", Port = 55432, Database = "memeory_eval", Username = "memeory",
        Password = File.ReadAllText(".local/postgres-password").Trim(), Pooling = false
    }.ConnectionString);

    public async Task Open()
    {
        await db.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            CREATE EXTENSION IF NOT EXISTS vector;
            CREATE TEMP TABLE samples (
                id text PRIMARY KEY, scope text NOT NULL, visible text NOT NULL,
                keywords text NOT NULL, caption text NOT NULL,
                semantic_embedding vector(1536) NOT NULL, text_embedding vector(1536)
            )
            """, db);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task Add(string id, string scope, Analysis analysis, string? caption,
        float[] semantic, float[]? text)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO samples VALUES ($1,$2,$3,$4,$5,$6::real[]::vector,$7::real[]::vector)
            """, db);
        foreach (var value in new[] { id, scope, Search.Normalize(analysis.VisibleText),
            Search.Normalize(string.Join(" | ", analysis.Keywords)), Search.Normalize(caption) })
            cmd.Parameters.AddWithValue(value);
        cmd.Parameters.AddWithValue(semantic);
        cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Real,
            (object?)text ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<string[]> Nearest(float[] vector, string scope, bool text)
    {
        var column = text ? "text_embedding" : "semantic_embedding";
        await using var cmd = new NpgsqlCommand($"""
            SELECT id FROM samples WHERE ($1='all' OR scope=$1) AND {column} IS NOT NULL
            ORDER BY {column} <=> $2::real[]::vector, id LIMIT 20
            """, db);
        cmd.Parameters.AddWithValue(scope);
        cmd.Parameters.AddWithValue(vector);
        await using var rows = await cmd.ExecuteReaderAsync();
        List<string> ids = [];
        while (await rows.ReadAsync()) ids.Add(rows.GetString(0));
        return ids.ToArray();
    }

    public async Task<(string[] Ids, string[] Exact)> Lexical(string input, string scope)
    {
        await using var cmd = new NpgsqlCommand("""
            WITH ranked AS (
                SELECT id, strpos(' ' || visible || ' ', ' ' || $2 || ' ') > 0 AS exact,
                  (SELECT count(*) FROM unnest(string_to_array($2,' ')) word
                   WHERE word = ANY(string_to_array(visible || ' ' || keywords || ' ' || caption, ' '))) score
                FROM samples WHERE $1='all' OR scope=$1
            )
            SELECT id, exact FROM ranked WHERE score>0 ORDER BY exact DESC, score DESC, id
            """, db);
        cmd.Parameters.AddWithValue(scope);
        cmd.Parameters.AddWithValue(input);
        await using var rows = await cmd.ExecuteReaderAsync();
        List<string> ids = [], exact = [];
        while (await rows.ReadAsync())
        {
            ids.Add(rows.GetString(0));
            if (rows.GetBoolean(1)) exact.Add(rows.GetString(0));
        }
        return (ids.ToArray(), exact.ToArray());
    }

    public async Task<VectorSizes> VectorSizes()
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT sum(pg_column_size(semantic_embedding)), coalesce(sum(pg_column_size(text_embedding)),0)
            FROM samples
            """, db);
        await using var row = await cmd.ExecuteReaderAsync();
        await row.ReadAsync();
        return new(row.GetInt64(0), row.GetInt64(1));
    }

    public ValueTask DisposeAsync() => db.DisposeAsync();
}

public record VectorSizes(long Semantic, long Text);
