using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using MemeSearch;

if (args is not (["demo"] or ["live", "--allow-paid-api"]))
{
    return await MvpCommand.Run(args);
}

try
{
    var live = args[0] == "live";
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.Cyrillic)
    };
    var manifest = JsonSerializer.Deserialize<Manifest>(
        File.ReadAllText(live ? ".local/manifest.json" : "eval/demo.json"), json)!;
    if (!live)
    {
        var coffee = JsonSerializer.Deserialize<Coffee>(File.ReadAllText("eval/coffee.json"), json)!;
        manifest = manifest with { Queries = [..coffee.Queries, ..manifest.Queries] };
    }

    if (live && Environment.GetEnvironmentVariable("Indexing__Enabled") != "true")
        throw new InvalidOperationException("Indexing disabled");
    var max = int.Parse(Environment.GetEnvironmentVariable("Indexing__MaxImagesPerRun") ?? "30");
    if (manifest.Images.Length is 0 or > 30 || live && manifest.Images.Length > max ||
        manifest.Queries.Length is 0 or > 100 ||
        manifest.Images.Select(i => i.Id).Distinct().Count() != manifest.Images.Length ||
        manifest.Images.Any(i => i.Scope is not ("main" or "buffer") || i.Caption?.Length > 2000) ||
        manifest.Queries.Any(q => q.Query.Length > 512 || Search.Normalize(q.Query).Length == 0 ||
            q.Scope is not ("main" or "all" or "buffer") ||
            q.Targets.Length == 0 || q.Targets.Any(id => !manifest.Images.Any(i => i.Id == id &&
                (q.Scope == "all" || q.Scope == i.Scope)))))
        throw new ArgumentException("Invalid manifest");
    if (live)
        foreach (var image in manifest.Images) ReadImage(image.File!);
    using var api = live ? OpenAi.FromEnvironment() : null;
    IEmbeddingProvider provider = api is null ? new Synthetic() : api;
    await using var store = new Store();
    await store.Open();
    var directory = ".local/reports/" + args[0] + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
    Directory.CreateDirectory(directory);
    Console.WriteLine(directory);
    var indexing = new List<object>();
    var cases = new List<object>();
    decimal Cost() => api?.Cost ?? 0;
    foreach (var image in manifest.Images)
    {
        var before = Cost();
        var timer = Stopwatch.StartNew();
        var analysis = api is null ? image.Analysis! :
            await api.Analyze(ReadImage(image.File!), image.Caption);
        var visionMs = timer.Elapsed.TotalMilliseconds;
        File.WriteAllText($"{directory}/analysis-{indexing.Count}.json", JsonSerializer.Serialize(analysis, json));
        timer.Restart();
        var semantic = await provider.Embed(analysis.Semantic(image.Caption));
        var beforeText = Cost();
        var beforeTokens = api?.InputTokens ?? 0;
        var text = analysis.Text is { } input ? await provider.Embed(input) : null;
        var embeddingMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        await store.Add(image.Id, image.Scope, analysis, image.Caption, semantic, text);
        indexing.Add(new { image.Id, visionMs, embeddingMs, sqlMs = timer.Elapsed.TotalMilliseconds,
            textTokens = (api?.InputTokens ?? 0) - beforeTokens, textUsd = Cost() - beforeText,
            usd = Cost() - before, transcriptionMatches = image.ExpectedVisibleText == null ? (bool?)null :
                Search.NormalizeTranscript(image.ExpectedVisibleText) == Search.NormalizeTranscript(analysis.VisibleText),
            missingKeywords = (image.ExpectedKeywords ?? []).Except(analysis.Keywords).ToArray() });
    }

    var indexUsd = Cost();
    var cache = new QueryCache(TimeProvider.System);
    int[] hits = [0, 0, 0];
    int scored = 0;
    foreach (var q in manifest.Queries)
    {
        var before = Cost();
        var result = await Search.Run(store, provider, cache, q.Query, q.Scope);
        var warm = result.Cache == "lexical-only" ? null :
            await Search.Run(store, provider, cache, q.Query, q.Scope);
        int? Rank(string[] list) => Array.FindIndex(list, q.Targets.Contains) is int n && n >= 0 ? n + 1 : null;
        int?[] ranks = [Rank(result.A), Rank(result.B), Rank(result.C)];
        if (result.Cache != "lexical-only" && q.ExpectedIds != null)
        {
            scored++;
            for (int i = 0; i < 3; i++) if (ranks[i] <= 5) hits[i]++;
        }
        cases.Add(new { q.Kind, q.Scope, q.Targets, ranks, result, warm, usd = Cost() - before,
            manualReview = q.ExpectedIds == null, lexicalHit = result.Candidates.Lexical.Any(q.Targets.Contains) });
        Console.WriteLine($"{cases.Count,2} {q.Kind,-14} {result.Cache,-13} A/B/C {string.Join("/", ranks.Select(r => r?.ToString() ?? "-"))}");
    }
    var report = new { provider.Model, api?.VisionModel, OpenAi.PromptVersion, templateVersion = "v1",
        lexicalVersion = "v2",
        vectorBytes = await store.VectorSizes(),
        indexUsd, searchUsd = Cost() - indexUsd, api?.InputTokens, api?.OutputTokens,
        hitsAt5 = hits, scored, indexing, cases };
    File.WriteAllText(directory + "/report.json", JsonSerializer.Serialize(report, json));
    Console.WriteLine($"Hits@5 A/B/C: {string.Join("/", hits)} of {scored}. Estimated USD: {Cost()}");
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine($"Experiment failed: {e.GetType().Name}. Check configuration, input and local DB.");
    if (e is HttpRequestException http) Console.Error.WriteLine($"HTTP {http.StatusCode}");
    return 1;
}

static byte[] ReadImage(string name)
{
    if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name) ||
        Path.GetExtension(name).ToLowerInvariant() is not (".jpg" or ".jpeg"))
        throw new ArgumentException("Expected a JPEG filename");
    var file = new FileInfo(Path.Combine(".local/images", name));
    if (file.LinkTarget != null || file.Directory!.LinkTarget != null || file.Length > 10_000_000)
        throw new InvalidDataException();
    byte[] data = File.ReadAllBytes(file.FullName);
    if (data is not [255, 216, 255, .., 255, 217]) throw new InvalidDataException();
    return data;
}

record Manifest(Sample[] Images, Case[] Queries);
record Coffee(Case[] Queries);
record Sample(string Id, string Scope = "main", string? Caption = null, string? File = null,
    Analysis? Analysis = null, string? ExpectedVisibleText = null, string[]? ExpectedKeywords = null);
record Case(string Kind, string Query, string[]? ExpectedIds = null, string[]? RelevantIds = null,
    string Scope = "main")
{
    public string[] Targets => ExpectedIds ?? RelevantIds ?? [];
}
