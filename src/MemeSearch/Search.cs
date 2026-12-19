using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MemeSearch;

public record Analysis(string Description, string? VisibleText, string? Humor,
    string[] UsageContexts, string[] Keywords, string[] TextKeywords, string? Language)
{
    public string Semantic(string? caption) => string.Join('\n',
        Description, VisibleText, Humor, string.Join("; ", UsageContexts), string.Join(", ", Keywords), caption).Trim();

    public string? Text => string.IsNullOrWhiteSpace(VisibleText) ? null :
        VisibleText + "\n" + string.Join(", ", TextKeywords.Intersect(Keywords));
}

public interface IEmbeddingProvider
{
    string Model { get; }
    Task<float[]> Embed(string input);
}

public class QueryCache(TimeProvider clock, int capacity = 128, int lifetimeSeconds = 600)
{
    private readonly Dictionary<string, (DateTimeOffset Until, float[] Vector)> entries = [];

    public async Task<(float[]? Vector, string Status)> Get(string input, IEmbeddingProvider provider)
    {
        var key = $"{provider.GetType().FullName}:{provider.Model}:1536:v1:" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
        if (entries.TryGetValue(key, out var cached) && cached.Until > clock.GetUtcNow())
            return (cached.Vector, "hit");

        try
        {
            var vector = await provider.Embed(input);
            if (entries.Count >= capacity)
                entries.Remove(entries.MinBy(e => e.Value.Until).Key);
            entries[key] = (clock.GetUtcNow().AddSeconds(lifetimeSeconds), vector);
            return (vector, "miss");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or BudgetExceeded or OpenAiBillingUnavailable)
        {
            return (null, "lexical-only");
        }
    }
}

public record Candidates(string[] Semantic, string[] Text, string[] Lexical, string[] Exact);
public record Result(string[] A, string[] B, string[] C, Candidates Candidates,
    string Cache, double EmbeddingMs, double SqlMs, double FusionMs);

public record SearchThresholds(decimal LexicalCoverage = 0.60m,
    double CosineSimilarity = SearchThresholds.DefaultCosineSimilarity, double MinTopResultGap = 0)
{
    public const double DefaultCosineSimilarity = 0.35;
}

public static class Search
{
    public static bool IsQuoted(string text) => text.Length >= 2 &&
        (text[0], text[^1]) is ('"', '"') or ('«', '»') or ('“', '”');

    private static readonly HashSet<string> CommonWords = new(StringComparer.Ordinal)
    {
        "а", "в", "во", "до", "за", "и", "из", "или", "к", "ко", "как", "когда", "на", "но",
        "о", "об", "от", "по", "под", "про", "с", "со", "у", "что", "это", "я", "ты", "вы"
    };

    public static string[] LexicalTerms(string normalized)
    {
        var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
        var significant = words.Where(word => !CommonWords.Contains(word)).ToArray();
        return significant.Length == 0 ? words : significant;
    }

    public static string NormalizeTranscript(string? value) =>
        Regex.Replace((value ?? "").Normalize().ToLowerInvariant().Replace('ё', 'е'), @"[^\p{L}\p{N}]+", " ").Trim();

    // Repair one stray Latin letter in otherwise Russian words, only for lexical matching.
    public static string Normalize(string? value) =>
        Regex.Replace(NormalizeTranscript(value), @"[\p{L}\p{N}]+", match =>
        {
            const string latin = "acdeopxy";
            const string russian = "асдеорху";
            var word = match.Value;
            if (word.Length < 3 || word.Count(c => c is >= 'а' and <= 'я') != word.Length - 1)
                return word;
            var index = word.AsSpan().IndexOfAny(latin.AsSpan());
            return index < 0 ? word : word.Replace(word[index], russian[latin.IndexOf(word[index])]);
        });

    public static string[] Fuse(string[] exact, params string[][] lists) =>
        lists.SelectMany(list => list.Select((id, i) => (id, weight: 1d / (61 + i))))
            .GroupBy(r => r.id)
            .OrderByDescending(g => exact.Contains(g.Key))
            .ThenByDescending(g => g.Sum(r => r.weight))
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key).ToArray();

    public static async Task<Result> Run(Store store, IEmbeddingProvider provider, QueryCache cache,
        string query, string scope)
    {
        var normalized = Normalize(query);
        if (normalized.Length == 0 || scope is not ("main" or "buffer" or "all"))
            throw new ArgumentException("Invalid query or scope");
        async Task<(float[]? Vector, string Status, double Ms)> TimedEmbedding()
        {
            var watch = Stopwatch.StartNew();
            var entry = await cache.Get(query, provider);
            return (entry.Vector, entry.Status, watch.Elapsed.TotalMilliseconds);
        }
        var embedding = TimedEmbedding();
        var sql = Stopwatch.StartNew();
        var lexical = await store.Lexical(normalized, scope);
        sql.Stop();
        var (vector, status, elapsed) = await embedding;
        sql.Start();
        string[] semantic = vector == null ? [] : await store.Nearest(vector, scope, false);
        string[] text = vector == null ? [] : await store.Nearest(vector, scope, true);
        sql.Stop();
        var timer = Stopwatch.StartNew();
        var b = Fuse(lexical.Exact, semantic, lexical.Ids);
        var c = Fuse(lexical.Exact, semantic, lexical.Ids, text);
        return new(semantic, b, c, new(semantic, text, lexical.Ids, lexical.Exact), status,
            elapsed, sql.Elapsed.TotalMilliseconds, timer.Elapsed.TotalMilliseconds);
    }
}
