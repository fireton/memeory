using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MemeSearch;

public sealed class TelegramError(int code, int retryAfter = 0) : Exception
{
    public int Code { get; } = code;
    public int RetryAfter { get; } = retryAfter;
}

public sealed class Telegram : IDisposable
{
    private readonly HttpClient http;
    private readonly string botPath;

    public Telegram(string token, HttpMessageHandler? handler = null)
    {
        if (!Regex.IsMatch(token, @"\A[0-9]+:[A-Za-z0-9_-]+\z"))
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
        using var response = await http.PostAsJsonAsync(endpoint, body, stop);
        if (response.StatusCode >= HttpStatusCode.InternalServerError)
            throw new TelegramError((int)response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(stop);
        if (json.Field("ok").ValueKind != JsonValueKind.True)
            throw new TelegramError((int)json.Number("error_code"), (int)json.Field("parameters").Number("retry_after"));
        return json.GetProperty("result");
    }

    public Task<JsonElement> Updates(long offset, int timeout, CancellationToken stop) => Call("getUpdates",
        new { offset, timeout, allowed_updates = new[] { "message", "channel_post", "edited_channel_post" } }, stop);

    public Task<JsonElement> Chat(long channel, CancellationToken stop) => Call("getChat", new { chat_id = channel }, stop);

    public Task<JsonElement> Send(long chat, string text, CancellationToken stop) => Call("sendMessage",
        new { chat_id = chat, text, link_preview_options = new { is_disabled = true } }, stop);

    public Task<JsonElement> Copy(long owner, Publication id, string url, CancellationToken stop) =>
        Call("copyMessage", new
        {
            chat_id = owner, from_chat_id = id.Chat, message_id = id.Message, caption = "",
            reply_markup = new { inline_keyboard = new[] { new[] { new { text = BotText.Original, url } } } }
        }, stop);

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
            caption, origin.Length == 0 ? null : origin, message.UnixDate("date"));
    }

    public static bool FromOwner(JsonElement msg, long owner) =>
        msg.Field("chat").String("type") == "private" && msg.Field("chat").Number("id") == owner &&
        msg.Field("from").Number("id") == owner && msg.Field("from").Field("is_bot").ValueKind != JsonValueKind.True;

    public void Dispose() => http.Dispose();
}

public static class BotText
{
    public const string Original = "Открыть в канале";
    public const string Help = """
        Напиши, что изображено на меме, процитируй надпись или опиши ситуацию.
        Чтобы переслать картинку без имени отправителя, выбери «Скрыть имя отправителя» при пересылке.
        /scope main | buffer | all — выбрать канал
        /stats — очередь и расход за сутки
        /remove ссылка — убрать пост из поиска
        /reindex ссылка — повторно обработать пост
        """;
    public const string NoResults = "Ничего не найдено.";
    public const string EmptyQueue = "Заданий пока нет.";
    public const string Lexical = "Поиск только по тексту.";
    public const string InvalidScope = "Доступные варианты: main, buffer, all. Буферный канал нужно настроить отдельно.";
    public const string InvalidLink = "Нужна ссылка на пост из настроенного канала.";
    public const string ScopeSet = "Область поиска: ";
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
}
