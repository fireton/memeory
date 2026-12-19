using System.Net;
using System.Text.Json;
using Npgsql;
using ImageMagick;

namespace MemeSearch;

public sealed class Bot(MvpStore store, Telegram telegram, long owner, OpenAi? api,
    string pipeline, string staging, bool indexing, Dictionary<long, string?> channels,
    string? exportRoot = null, SearchThresholds? thresholds = null)
{
    private const string ConfirmRemoval = "remove:confirm";
    private const string CancelRemoval = "remove:cancel";
    private readonly QueryCache cache = new(TimeProvider.System);
    private readonly long[] allowed = channels.Keys.ToArray();
    private readonly Dictionary<long, (Publication Id, DateTimeOffset Expires)> pendingRemovals = [];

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
        var callback = update.Field("callback_query");
        try
        {
            if (Telegram.FromOwner(message, owner) && message.String("text") is { } query)
                await Handle(query.Trim(), message.Field("reply_to_message").Number("message_id"), stop);
            else if (callback.ValueKind == JsonValueKind.Object)
                await ResolveRemoval(callback, stop);
        }
        catch (TelegramError error) when (error.Code is 400 or 403)
        {
            Console.Error.WriteLine($"Telegram could not present result: {error.Code}");
        }
        await store.Enqueue(null, offset);
    }

    private async Task Handle(string query, long replyTo, CancellationToken stop)
    {
        Task Reply(string text) => telegram.Send(owner, text, stop);
        var parts = query.Split(' ', 2, StringSplitOptions.TrimEntries);
        var argument = parts.Length == 2 ? parts[1] : "";
        var command = parts[0].Split('@', 2)[0];
        var wide = command == "/wide";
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
                var paused = api?.BillingIssue is { } issue
                    ? $"\n\n{(indexing ? BotText.IndexingPaused : "")}{BotText.OpenAiBilling(issue)}"
                    : "";
                await Reply($"{(stats.Length == 0 ? BotText.EmptyQueue : stats)}\n\n{budget}{paused}");
                return;
            case "/score":
                await Reply(await Score(argument, replyTo));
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
                await RequestRemoval(argument, replyTo, stop);
                return;
            case "/reindex":
                if (!Publication.TryParse(argument, channels, out var id))
                    await Reply(BotText.InvalidLink);
                else
                    await Reply(await store.Reindex(id, pipeline) ? BotText.Queued : BotText.Reimport);
                return;
        }
        if (wide) query = argument;
        var quoted = !wide && Search.IsQuoted(query);
        var normalized = Search.Normalize(query);
        if (normalized.Length == 0 || query.Length > 512)
        {
            await Reply(wide && query.Length == 0 ? BotText.WideUsage : BotText.InvalidQuery);
            return;
        }
        var filter = await SearchChannels();
        var lexicalFallback = false;
        var hits = quoted ? await store.FindQuoted(normalized, filter) : await store.Find(normalized, filter, async () =>
        {
            var embedding = api is null ? null : (await cache.Get(query, api)).Vector;
            lexicalFallback = embedding is null;
            return embedding;
        }, limit: wide ? 10 : 5, wide: wide, thresholds: thresholds);
        if (!quoted && api?.BillingIssue is { } billingIssue)
            await Reply(lexicalFallback ? $"{BotText.OpenAiBilling(billingIssue)}\n{BotText.Lexical}" : BotText.OpenAiBilling(billingIssue));
        else if (lexicalFallback)
            await Reply(BotText.Lexical);
        if (hits.Length == 0)
        {
            await Reply(quoted ? BotText.NoQuoteResults : wide ? BotText.NoResults : BotText.NoCloseResults);
            return;
        }
        if (hits.Length > 1 && await TryAlbum(hits, stop)) return;
        foreach (var hit in hits)
        {
            JsonElement sent;
            try { sent = await telegram.Copy(owner, hit.Id, stop); }
            catch (TelegramError error) when (error.Code is 400 or 403)
            {
                var link = hit.Id.Link(channels[hit.Id.Chat]);
                var description = hit.Description[..Math.Min(hit.Description.Length, 500)];
                sent = await telegram.Send(owner, $"{description}\n{link}", stop);
            }
            var sentId = sent.Number("message_id");
            if (sentId is > 0 and <= int.MaxValue)
                await store.SaveDelivered(owner, [new((int)sentId, hit.Id)]);
        }
    }

    private async Task<long[]> SearchChannels()
    {
        var scope = await store.Scope(owner);
        return scope == "all" ? allowed : allowed.Where(id => MvpOptions.Scope(id) == scope).ToArray();
    }

    private async Task RequestRemoval(string argument, long replyTo, CancellationToken stop)
    {
        Publication preview;
        if (Publication.TryParse(argument, channels, out var id))
            preview = id;
        else
        {
            if (replyTo is <= 0 or > int.MaxValue || (argument.Length > 0 && !argument.StartsWith('#')))
            {
                await telegram.Send(owner, BotText.RemoveUsage, stop);
                return;
            }
            var replyId = (int)replyTo;
            var result = await store.Delivered(owner, replyId);
            if (result is null)
            {
                await telegram.Send(owner, BotText.RemoveUnknownReply, stop);
                return;
            }
            if (result.AlbumId is not null)
            {
                if (!TryAlbumNumber(argument, out var position))
                {
                    await telegram.Send(owner, BotText.RemoveAlbumUsage, stop);
                    return;
                }
                result = await store.Delivered(owner, replyId, position);
                if (result is null)
                {
                    await telegram.Send(owner, BotText.AlbumPositionMissing, stop);
                    return;
                }
            }
            else if (argument.Length > 0)
            {
                await telegram.Send(owner, BotText.RemoveUsage, stop);
                return;
            }
            id = result.Source;
            if (!channels.ContainsKey(id.Chat))
            {
                await telegram.Send(owner, BotText.RemoveUnknownReply, stop);
                return;
            }
            preview = new(owner, result.ReturnedId);
        }

        var keyboard = new { inline_keyboard = new[] { new[]
        {
            new { text = BotText.ConfirmRemoveButton, callback_data = ConfirmRemoval },
            new { text = BotText.CancelButton, callback_data = CancelRemoval }
        } } };
        JsonElement prompt;
        try { prompt = await telegram.Copy(owner, preview, stop, BotText.ConfirmRemove, keyboard); }
        catch (TelegramError error) when (error.Code is 400 or 403)
        {
            prompt = await telegram.Send(owner, BotText.ConfirmRemove, stop, keyboard);
        }
        var now = DateTimeOffset.UtcNow;
        foreach (var expired in pendingRemovals.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray())
            pendingRemovals.Remove(expired);
        var promptId = prompt.Number("message_id");
        if (promptId > 0) pendingRemovals[promptId] = (id, now.AddMinutes(5));
    }

    private async Task ResolveRemoval(JsonElement callback, CancellationToken stop)
    {
        var message = callback.Field("message");
        var chat = message.Field("chat");
        var action = callback.String("data");
        if (callback.Field("from").Number("id") != owner || chat.Number("id") != owner || chat.String("type") != "private" ||
            callback.String("id") is not { Length: > 0 } callbackId || action is not (ConfirmRemoval or CancelRemoval))
            return;

        var messageId = message.Number("message_id");
        var reply = BotText.RemoveExpired;
        if (pendingRemovals.TryGetValue(messageId, out var pending) && pending.Expires > DateTimeOffset.UtcNow)
            reply = action == CancelRemoval ? BotText.RemoveCanceled
                : await store.Remove(pending.Id) ? BotText.Removed : BotText.Unknown;
        pendingRemovals.Remove(messageId);
        await telegram.AnswerCallback(callbackId, reply, stop);
        await telegram.ClearButtons(owner, messageId, stop);
    }

    private static bool TryAlbumNumber(string text, out int number)
    {
        number = 0;
        return text.StartsWith('#') && int.TryParse(text.AsSpan(1), out number) && number is >= 1 and <= 10;
    }

    private async Task<string> Score(string argument, long replyTo)
    {
        var parts = argument.Split(' ', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var query = argument;
        Publication? source = null;
        int messageId;
        if (replyTo is > 0 and <= int.MaxValue)
        {
            var result = await store.Delivered(owner, (int)replyTo);
            if (result is null) return BotText.ScoreUnknownReply;
            if (result.AlbumId is not null)
            {
                if (parts.Length != 2 || !TryAlbumNumber(parts[0], out var index))
                    return BotText.ScoreAlbumUsage;
                result = await store.Delivered(owner, (int)replyTo, index);
                if (result is null) return BotText.AlbumPositionMissing;
                query = parts[1];
            }
            source = result.Source;
            messageId = result.Source.Message;
        }
        else
        {
            if (parts.Length != 2) return BotText.ScoreUsage;
            query = parts[1];
            if (parts[0].StartsWith('#'))
            {
                if (!TryAlbumNumber(parts[0], out var index)) return BotText.ScoreAlbumUsage;
                source = await store.LatestAlbumSource(owner, index);
                if (source is null) return BotText.ScoreLatestAlbumMissing;
                messageId = source.Value.Message;
            }
            else if (Publication.TryParse(parts[0], channels, out var linked))
            {
                source = linked;
                messageId = linked.Message;
            }
            else if (!int.TryParse(parts[0], out messageId) || messageId <= 0) return BotText.ScoreUsage;
        }
        if (query.Length > 512 || Search.Normalize(query) is not { Length: > 0 } normalized)
            return BotText.ScoreUsage;

        var filter = await SearchChannels();
        if (source is { } specified && !filter.Contains(specified.Chat)) return BotText.ScoreOutsideScope;
        if (api is null) return BotText.ScoreUnavailable;
        var (embedding, _) = await cache.Get(query, api);
        if (embedding is null)
            return api.BillingIssue is { } issue ? BotText.OpenAiBilling(issue) : BotText.ScoreUnavailable;

        var positions = await store.SemanticPositions(messageId, embedding, filter);
        if (source is { } resolved) positions = positions.Where(p => p.Id == resolved).ToArray();
        if (positions.Length == 0) return BotText.Unknown;
        if (positions.Length > 1) return BotText.ScoreAmbiguous;

        var position = positions[0];
        var results = await store.Find(normalized, filter, () => Task.FromResult<float[]?>(embedding), thresholds: thresholds);
        var place = Array.FindIndex(results, hit => hit.Id == position.Id) + 1;
        var limits = thresholds ?? new SearchThresholds();
        var words = await store.ExplainWords(normalized, position.Id, limits);
        return BotText.Score(position, limits.CosineSimilarity, words, place);
    }

    private async Task<bool> TryAlbum(SearchHit[] hits, CancellationToken stop)
    {
        if (hits.Any(hit => hit.AlbumFileId is null && hit.ExportFingerprint is null)) return false;
        long[] ids;
        try
        {
            foreach (var channel in hits.Select(hit => hit.Id.Chat).Distinct())
                if (!await telegram.CanSendAlbum(channel, stop)) return false;
            var archived = await ExportImport.FindAlbumPhotos(exportRoot ?? MvpOptions.ExportRoot, hits, stop);
            List<AlbumPhoto> photos = [];
            foreach (var hit in hits)
            {
                if (hit.AlbumFileId is { } id) photos.Add(new(id));
                else if (archived.TryGetValue(hit.Id, out var photo)) photos.Add(photo);
                else return false;
            }
            var sent = await telegram.SendAlbum(owner, photos, stop);
            ids = sent.EnumerateArray().Select(msg => msg.Number("message_id")).ToArray();
        }
        catch (Exception e) when (e is TelegramError { Code: 400 or 403 } or IOException or InvalidDataException
            or JsonException or UnauthorizedAccessException or MagickException)
        {
            return false;
        }
        if (ids.Length == hits.Length && ids.All(id => id is > 0 and <= int.MaxValue)
            && ids.Distinct().Count() == ids.Length)
        {
            var albumId = (int)ids[0];
            await store.SaveDelivered(owner, ids.Select((id, i) =>
                new DeliveredResult((int)id, hits[i].Id, albumId, i + 1)).ToArray());
        }
        return true;
    }

    private async Task<bool> IndexNext(CancellationToken stop)
    {
        if (api is null || !api.CanRetryBilling || !await api.HasBudget() ||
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
        catch (OpenAiBillingUnavailable error)
        {
            await store.Fail(job, error.Issue.ToString(), true, OpenAi.BillingRetrySeconds, defer: true);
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
