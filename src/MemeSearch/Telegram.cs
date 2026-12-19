using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MemeSearch;

public sealed class TelegramError(int code, int retryAfter = 0) : Exception
{
    public int Code { get; } = code;
    public int RetryAfter { get; } = retryAfter;
}

public record AlbumPhoto(string? FileId, byte[]? Bytes = null, string? FileName = null);

public sealed class Telegram : IDisposable
{
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
    {
        // Optional Bot API parameters such as reply_markup must be omitted when absent.
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private readonly HttpClient http;
    private readonly string botPath;
    private readonly long botId;

    public Telegram(string token, HttpMessageHandler? handler = null)
    {
        if (!Regex.IsMatch(token, @"\A[0-9]+:[A-Za-z0-9_-]+\z") ||
            !long.TryParse(token.AsSpan(0, token.IndexOf(':')), out botId))
            throw new ArgumentException("Invalid Telegram token");
        botPath = "bot" + token;
        http = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new("https://api.telegram.org/"), Timeout = TimeSpan.FromSeconds(50)
        };
    }

    private async Task<JsonElement> Call(string method, object body, CancellationToken stop)
    {
        // A bot token contains ':'. Put it in a rooted path so it cannot become a URI scheme.
        var endpoint = new Uri(http.BaseAddress!, $"/{botPath}/{method}");
        using var response = body is HttpContent content
            ? await http.PostAsync(endpoint, content, stop)
            : await http.PostAsJsonAsync(endpoint, body, RequestJson, stop);
        if (response.StatusCode >= HttpStatusCode.InternalServerError)
            throw new TelegramError((int)response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(stop);
        if (json.Field("ok").ValueKind != JsonValueKind.True)
            throw new TelegramError((int)json.Number("error_code"), (int)json.Field("parameters").Number("retry_after"));
        return json.GetProperty("result");
    }

    public Task<JsonElement> Updates(long offset, int timeout, CancellationToken stop) => Call("getUpdates",
        new { offset, timeout, allowed_updates = new[] { "message", "channel_post", "edited_channel_post", "callback_query" } }, stop);

    public Task<JsonElement> Chat(long channel, CancellationToken stop) => Call("getChat", new { chat_id = channel }, stop);

    public async Task<bool> CanSendAlbum(long channel, CancellationToken stop)
    {
        var chat = await Chat(channel, stop);
        if (chat.Field("has_protected_content").ValueKind == JsonValueKind.True) return false;
        var member = await Call("getChatMember", new { chat_id = channel, user_id = botId }, stop);
        return member.String("status") is "administrator" or "creator" or "member";
    }

    public Task<JsonElement> Send(long chat, string text, CancellationToken stop, object? replyMarkup = null) => Call("sendMessage",
        new { chat_id = chat, text, link_preview_options = new { is_disabled = true }, reply_markup = replyMarkup }, stop);

    public Task<JsonElement> Copy(long owner, Publication id, CancellationToken stop, string caption = "", object? replyMarkup = null) =>
        Call("copyMessage", new
        {
            chat_id = owner, from_chat_id = id.Chat, message_id = id.Message, caption, reply_markup = replyMarkup
        }, stop);

    public Task<JsonElement> AnswerCallback(string id, string text, CancellationToken stop) =>
        Call("answerCallbackQuery", new { callback_query_id = id, text }, stop);

    public Task<JsonElement> ClearButtons(long chat, long message, CancellationToken stop) =>
        Call("editMessageReplyMarkup", new { chat_id = chat, message_id = message,
            reply_markup = new { inline_keyboard = Array.Empty<object[]>() } }, stop);

    public async Task<JsonElement> SendAlbum(long owner, IReadOnlyList<AlbumPhoto> photos, CancellationToken stop)
    {
        using var request = new MultipartFormDataContent();
        var items = new List<object>();
        for (int i = 0; i < photos.Count; i++)
        {
            var photo = photos[i];
            var media = photo.FileId;
            if (media is null)
            {
                var field = $"photo{i}";
                request.Add(new ByteArrayContent(photo.Bytes!), field, photo.FileName!);
                media = $"attach://{field}";
            }
            items.Add(new { type = "photo", media });
        }
        request.Add(new StringContent(owner.ToString(CultureInfo.InvariantCulture)), "chat_id");
        request.Add(new StringContent(JsonSerializer.Serialize(items)), "media");
        return await Call("sendMediaGroup", request, stop);
    }

    public async Task<byte[]> Download(string fileId, CancellationToken stop)
    {
        var file = await Call("getFile", new { file_id = fileId }, stop);
        var path = file.String("file_path") ?? throw new InvalidDataException("Missing file path");
        var parts = path.Split('/');
        if (file.Number("file_size") > Media.MaxBytes ||
            parts.Any(s => !Regex.IsMatch(s, @"\A[A-Za-z0-9_.-]+\z") || s is "." or ".."))
            throw new InvalidDataException("Invalid file path or size");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var response = await http.GetAsync($"file/{botPath}/{path}", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > Media.MaxBytes) throw new InvalidDataException("File too large");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        return await Media.Read(stream, timeout.Token);
    }

    public static SourcePost? ChannelPost(JsonElement message, Func<long, string?> scopeFor, string pipeline)
    {
        var chat = message.Field("chat");
        var channel = chat.Number("id");
        var number = message.Number("message_id");
        if (chat.String("type") != "channel" || number is <= 0 or > int.MaxValue || scopeFor(channel) is not { } scope)
            return null;
        var photos = message.Field("photo");
        var document = message.Field("document");
        var media = photos.ValueKind == JsonValueKind.Array
            ? photos.EnumerateArray().Where(p => p.Number("file_size") <= Media.MaxBytes)
                .OrderByDescending(p => p.Number("width") * p.Number("height")).FirstOrDefault()
            : document.String("mime_type") is "image/jpeg" or "image/png" or "image/webp" ? document : default;
        if (media.String("file_id") is not { } locator || media.Number("file_size") > Media.MaxBytes)
            return null;
        var caption = message.String("caption") ?? "";
        var origin = message.Field("forward_origin").RawOrNull();
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes((media.String("file_unique_id") ?? locator) + "\n" + caption)));
        return new(new(channel, (int)number), scope, "telegram", locator, fingerprint, pipeline,
            caption, origin.Length == 0 ? null : origin, message.UnixDate("date"),
            photos.ValueKind == JsonValueKind.Array &&
            message.Field("has_protected_content").ValueKind != JsonValueKind.True ? locator : null);
    }

    public static bool FromOwner(JsonElement msg, long owner) =>
        msg.Field("chat").String("type") == "private" && msg.Field("chat").Number("id") == owner &&
        msg.Field("from").Number("id") == owner && msg.Field("from").Field("is_bot").ValueKind != JsonValueKind.True;

    public void Dispose() => http.Dispose();
}

public static class BotText
{
    public const string Help = """
        Напиши, что изображено на меме, процитируй надпись или опиши ситуацию.
        Возьми запрос в кавычки для точного поиска по надписи, например «хотфикс».
        Чтобы переслать картинку без имени отправителя, выбери «Скрыть имя отправителя» при пересылке.
        /scope main | buffer | all — выбрать канал
        /wide запрос — широкий поиск, до 10 результатов
        /score запрос — оценка совпадения в ответ на найденный мем
        /stats — очередь и расход за сутки
        /remove — убрать картинку из поиска. Ответь на одиночную картинку или укажи номер в последнем альбоме, например /remove #1.
        /reindex ссылка — повторно обработать пост
        """;
    public const string NoResults = "Ничего не найдено.";
    public const string NoQuoteResults = "Такой фразы в распознанных надписях не нашёл.";
    public const string NoCloseResults = "Близких совпадений не нашёл. Попробуй /wide с тем же запросом.";
    public const string WideUsage = "Напиши /wide и запрос, например /wide смерть.";
    public const string ScoreUsage = "Ответь на картинку командой /score запрос или пришли /score <ссылка на пост> запрос.";
    public const string ScoreUnknownReply = "Эта картинка не связана с выдачей бота. Пришли /score <ссылка на исходный пост> запрос.";
    public const string ScoreAlbumUsage = "Укажи позицию картинки в альбоме. Например: /score #3 девушка с кружкой.";
    public const string AlbumPositionMissing = "В этом альбоме нет картинки с таким номером.";
    public const string LatestAlbumPositionMissing = "В последнем альбоме нет такого номера. Сначала получи альбом через поиск.";
    public const string ScoreOutsideScope = "Этот пост вне текущей области поиска. Сначала выбери канал через /scope.";
    public const string ScoreUnavailable = "Не удалось получить эмбеддинг запроса для расчёта сходства.";
    public const string ScoreAmbiguous = "Такой ID есть в обоих каналах. Сначала выбери канал через /scope.";
    public const string EmptyQueue = "Заданий пока нет.";
    public const string IndexingPaused = "Индексация на паузе. ";
    public const string Lexical = "Поиск только по тексту.";
    public const string InvalidScope = "Доступные варианты: main, buffer, all. Буферный канал нужно настроить отдельно.";
    public const string InvalidLink = "Нужна ссылка на пост из настроенного канала.";
    public const string ScopeSet = "Область поиска: ";
    public const string RemoveUsage = "Ответь на одиночную картинку командой /remove, напиши /remove #1 для первого мема последнего альбома или пришли /remove <ссылка на пост>.";
    public const string RemoveUnknownReply = "Не нашёл исходный пост для этой картинки в настроенных каналах. Повтори поиск и ответь на результат.";
    public const string RemoveAlbumUsage = "Укажи номер картинки в альбоме, например /remove #1.";
    public const string ConfirmRemove = "Убрать этот мем из поиска?";
    public const string ConfirmRemoveButton = "Убрать из поиска";
    public const string CancelButton = "Отмена";
    public const string RemoveCanceled = "Удаление отменено.";
    public const string RemoveExpired = "Подтверждение больше не действует. Отправь команду /remove ещё раз.";
    public const string Removed = "Убрал из поиска.";
    public const string Queued = "Поставил в очередь.";
    public const string Unknown = "Пост не найден в индексе.";
    public const string Reimport = "Повторная обработка доступна для постов, полученных ботом. Для старого поста понадобится экспорт.";
    public const string InvalidQuery = "В запросе должно быть от 1 до 512 символов и хотя бы одна буква или цифра.";

    public static string DailyBudget(decimal spent, decimal? limit)
    {
        static string Dollars(decimal value) => value.ToString("0.00##", CultureInfo.GetCultureInfo("ru-RU")) + " $";
        var today = $"Расход сегодня (UTC): {Dollars(spent)}";
        return limit is { } cap
            ? $"{today}\nОстаток: {Dollars(Math.Max(0, cap - spent))} из {Dollars(cap)}"
            : $"{today}\nДневной лимит не задан.";
    }

    public static string OpenAiBilling(OpenAiBillingIssue issue) =>
        issue == OpenAiBillingIssue.BalanceExhausted
            ? "На балансе OpenAI закончились деньги."
            : "OpenAI отклонил запрос из-за баланса или квоты аккаунта.";

    public static string Score(SemanticPosition position, double threshold, LexicalEvidence? words, int place)
    {
        static string Format(double value) => value.ToString("0.0000", CultureInfo.GetCultureInfo("ru-RU"));
        var status = position.Distance > 1 - threshold ? "ниже порога"
            : position.Rank > MvpStore.SemanticCandidateLimit ? "за пределами семантического топ-20"
            : "прошёл семантический отбор";
        var result = place == 0 ? "в топ-5 нет" : $"{place}-е место";
        var lexical = words is null ? "" :
            $"По словам: {words.Matched.Length}/{words.Total}, нужно {words.Minimum}" +
            (words.Exact ? ", точная надпись" : words.Matched.Length >= words.Minimum ? ", прошёл порог" : ", ниже порога") +
            (words.Matched.Length > 0 ? $" ({string.Join(", ", words.Matched)})" : "") + ".\n";
        var description = position.Description.Trim();
        if (description.Length > 1400) description = description[..1400] + "…";
        var stored = description.Length == 0 ? "" : $"\n\nОписание в индексе\n{description}";
        return $"Мем {position.Id.Message}\n" +
            $"Косинусное сходство: {Format(1 - position.Distance)}. Порог: {Format(threshold)}.\n" +
            $"Место по смыслу до фильтра: {position.Rank}. Итог: {status}.\n" +
            lexical +
            $"Обычная выдача: {result}.{stored}";
    }
}
