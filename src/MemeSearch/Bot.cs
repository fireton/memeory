using System.Net;
using System.Text.Json;
using Npgsql;

namespace MemeSearch;

public sealed class Bot(MvpStore store, Telegram telegram, long owner, OpenAi? api,
    string pipeline, string staging, bool indexing, Dictionary<long, string?> channels)
{
    private readonly QueryCache cache = new(TimeProvider.System);
    private readonly long[] allowed = channels.Keys.ToArray();

    public async Task Run(CancellationToken stop)
    {
        var offset = await store.Offset();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var indexed = indexing && await IndexNext(stop);
                var updates = await telegram.Updates(offset, indexed ? 0 : 10, stop);
                foreach (var update in updates.EnumerateArray())
                {
                    var id = update.Number("update_id");
                    if (id < offset) continue;
                    await Dispatch(update, id + 1, stop);
                    offset = id + 1;
                }
            }
            catch (TelegramError e) when (e.Code is 401 or 409)
            {
                throw new InvalidOperationException($"Telegram error {e.Code}. Check credentials, webhook and other pollers.");
            }
            catch (Exception e) when (!stop.IsCancellationRequested &&
                e is TelegramError or HttpRequestException or NpgsqlException or TaskCanceledException)
            {
                Console.Error.WriteLine($"Service retry: {e.GetType().Name}");
                await Task.Delay(TimeSpan.FromSeconds(e is TelegramError t ? Math.Max(3, t.RetryAfter) : 3), stop);
            }
        }
    }

    private async Task Dispatch(JsonElement update, long offset, CancellationToken stop)
    {
        var post = update.Field("channel_post");
        if (post.ValueKind == JsonValueKind.Undefined) post = update.Field("edited_channel_post");
        var source = Telegram.ChannelPost(post, MvpOptions.Scope, pipeline);
        if (post.ValueKind != JsonValueKind.Undefined)
        {
            await store.Enqueue(source, offset);
            return;
        }

        var message = update.Field("message");
        if (Telegram.FromOwner(message, owner) && message.String("text") is { } query)
        {
            try { await Handle(query.Trim(), stop); }
            catch (TelegramError error) when (error.Code is 400 or 403)
            {
                Console.Error.WriteLine($"Telegram could not present result: {error.Code}");
            }
        }
        await store.Enqueue(null, offset);
    }

    private async Task Handle(string query, CancellationToken stop)
    {
        Task Reply(string text) => telegram.Send(owner, text, stop);
        var parts = query.Split(' ', 2, StringSplitOptions.TrimEntries);
        var argument = parts.Length == 2 ? parts[1] : "";
        var command = parts[0].Split('@', 2)[0];
        switch (command)
        {
            case "/start":
            case "/help":
                await Reply(BotText.Help);
                return;
            case "/stats":
                var stats = await store.Stats(allowed);
                var spend = await store.Spend();
                var budget = BotText.DailyBudget(spend, api?.DailyLimit ?? MvpOptions.DailyBudget);
                await Reply($"{(stats.Length == 0 ? BotText.EmptyQueue : stats)}\n\n{budget}");
                return;
            case "/scope":
                if (argument is not ("main" or "buffer" or "all") || argument == "buffer" && allowed.Length < 2)
                    await Reply(BotText.InvalidScope);
                else
                {
                    await store.SetScope(owner, argument);
                    await Reply(BotText.ScopeSet + argument);
                }
                return;
            case "/remove":
            case "/reindex":
                if (!Publication.TryParse(argument, channels, out var id))
                    await Reply(BotText.InvalidLink);
                else if (command == "/remove")
                    await Reply(await store.Remove(id) ? BotText.Removed : BotText.Unknown);
                else
                    await Reply(await store.Reindex(id, pipeline) ? BotText.Queued : BotText.Reimport);
                return;
        }
        var normalized = Search.Normalize(query);
        if (normalized.Length == 0 || query.Length > 512)
        {
            await Reply(BotText.InvalidQuery);
            return;
        }
        var scope = await store.Scope(owner);
        var filter = scope == "all" ? allowed : allowed.Where(id => MvpOptions.Scope(id) == scope).ToArray();
        var lexicalFallback = false;
        var hits = await store.Find(normalized, filter, async () =>
        {
            var embedding = api is null ? null : (await cache.Get(query, api)).Vector;
            lexicalFallback = embedding is null;
            return embedding;
        });
        if (lexicalFallback) await Reply(BotText.Lexical);
        if (hits.Length == 0)
        {
            await Reply(BotText.NoResults);
            return;
        }
        foreach (var hit in hits)
        {
            var link = hit.Id.Link(channels[hit.Id.Chat]);
            try { await telegram.Copy(owner, hit.Id, link, stop); }
            catch (TelegramError error) when (error.Code is 400 or 403)
            {
                var description = hit.Description[..Math.Min(hit.Description.Length, 500)];
                await Reply($"{description}\n{link}");
            }
        }
    }

    private async Task<bool> IndexNext(CancellationToken stop)
    {
        if (api is null || !await api.HasBudget() ||
            await store.Claim(allowed, pipeline) is not { } job) return false;
        var post = job.Post;
        string? staged = null;
        try
        {
            byte[] bytes;
            if (post.Source == "export")
            {
                staged = ExportImport.RestrictedPath(staging, post.Locator);
                bytes = await Media.ReadFile(staged);
            }
            else bytes = await telegram.Download(post.Locator, stop);
            var analysis = await api.Analyze(Media.ForVision(bytes), post.Caption);
            var vector = await api.Embed(analysis.Semantic(post.Caption));
            if (await store.Complete(job, analysis, vector, api.VisionModel) && staged is not null)
                File.Delete(staged);
        }
        catch (BudgetExceeded)
        {
            await store.Fail(job, "BudgetExceeded", true, 300, defer: true);
            return false;
        }
        catch (Exception e) when (!stop.IsCancellationRequested && e is not NpgsqlException)
        {
            var retry = e is TaskCanceledException ||
                e is HttpRequestException http && (http.StatusCode is null or HttpStatusCode.TooManyRequests || (int?)http.StatusCode >= 500) ||
                e is TelegramError telegramError && (telegramError.Code == 429 || telegramError.Code >= 500);
            await store.Fail(job, e.GetType().Name, retry, e is TelegramError t ? t.RetryAfter : 0);
            Console.Error.WriteLine($"Indexing error: {e.GetType().Name}");
        }
        return true;
    }
}
