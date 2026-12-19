namespace MemeSearch;

public static class MvpOptions
{
    public static string? Get(string key)
    {
        var value = Environment.GetEnvironmentVariable(key);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public static string Required(string key) => Get(key) ?? throw new InvalidOperationException(key);

    public static long Main => long.Parse(Required("Telegram__MainChannelId"));
    public static long? Buffer => Get("Telegram__BufferChannelId") is { } raw ? long.Parse(raw) : null;
    public static string? Scope(long channel) => channel == Main ? "main" : channel == Buffer ? "buffer" : null;
    public static long[] Channels => Buffer is { } buffer ? [Main, buffer] : [Main];
    public static string Staging => Path.GetFullPath(Get("Storage__StagingPath") ?? ".local/staging");
    public static string ExportRoot => Path.GetFullPath(Get("Storage__ExportPath") ?? ".local/exports");
    public static bool Indexing => Get("Indexing__Enabled") == "true";
    public static decimal? DailyBudget =>
        decimal.TryParse(Get("Indexing__MaxEstimatedCostUsd"), System.Globalization.CultureInfo.InvariantCulture, out var budget)
        && budget > 0 ? budget : null;
    public static string Pipeline => $"{OpenAi.PromptVersion}/{Get("OpenAI__VisionModel") ?? "gpt-4.1"}/text-embedding-3-small/v1";

    public static SearchThresholds GetSearchThresholds()
    {
        static decimal Read(string key, decimal fallback, decimal maximum = 1)
        {
            var raw = Get(key);
            if (raw is null) return fallback;
            if (decimal.TryParse(raw, System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture, out var value) && value >= 0 && value <= maximum)
                return value;
            throw new ArgumentException($"{key} must be between 0 and {maximum}");
        }
        var defaults = new SearchThresholds();
        return new(Read("Search__MinLexicalCoverage", defaults.LexicalCoverage),
            (double)Read("Search__MinCosineSimilarity", (decimal)defaults.CosineSimilarity),
            (double)Read("Search__MinTopResultGap", (decimal)defaults.MinTopResultGap, maximum: 2));
    }
}

public readonly record struct Publication(long Chat, int Message)
{
    private const long Prefix = 1_000_000_000_000;
    public static long ChannelNumber(long chat) =>
        chat < -Prefix && chat != long.MinValue ? -chat - Prefix : throw new ArgumentException("Invalid channel ID");

    public string Link(string? username = null) =>
        $"https://t.me/{(ValidUsername(username) ? username : $"c/{ChannelNumber(Chat)}")}/{Message}";

    private static bool ValidUsername(string? name) => name is { Length: > 0 } &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public static bool TryParse(string link, IReadOnlyDictionary<long, string?> channels, out Publication result)
    {
        result = default;
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != "t.me")
            return false;
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if (!int.TryParse(parts[^1], out var number) || number <= 0) return false;
        foreach (var channel in channels)
        {
            var isPrivate = parts is ["c", _, _] && long.TryParse(parts[1], out var id) &&
                id == ChannelNumber(channel.Key);
            var isPublic = parts.Length == 2 && ValidUsername(channel.Value) &&
                string.Equals(parts[0], channel.Value, StringComparison.OrdinalIgnoreCase);
            if (!isPrivate && !isPublic) continue;
            result = new(channel.Key, number);
            return true;
        }
        return false;
    }
}
