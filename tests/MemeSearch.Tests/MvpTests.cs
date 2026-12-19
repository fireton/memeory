using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;
using ImageMagick;

namespace MemeSearch.Tests;

[TestClass]
public class MvpTests
{
    private const long Main = -1001234567890;
    private const long Buffer = -1001234567891;
    private const string Pipeline = "test-pipeline";

    [TestMethod]
    [DataRow(MagickFormat.Jpeg, "jpg")]
    [DataRow(MagickFormat.Png, "png")]
    [DataRow(MagickFormat.WebP, "webp")]
    public void MediaConvertsSupportedFormatsAndResizes(MagickFormat format, string extension)
    {
        using var image = new MagickImage(MagickColors.White, 1700, 850);
        var original = image.ToByteArray(format);
        Assert.AreEqual(extension, Media.Validate(original));
        var prepared = Media.ForVision(original);
        Assert.AreEqual("jpg", Media.Validate(prepared));
        var size = new MagickImageInfo(prepared);
        Assert.AreEqual(1600U, size.Width);
        Assert.AreEqual(800U, size.Height);
    }

    [TestMethod]
    public void DiscoverOneArchiveWithoutFollowingLinks()
    {
        var root = Directory.CreateTempSubdirectory("memeory-export-");
        try
        {
            Assert.ThrowsExactly<InvalidDataException>(() => ExportImport.FindArchive(root.FullName));
            var archive = root.CreateSubdirectory("ChatExport test");
            var json = Path.Combine(archive.FullName, "result.json");
            File.WriteAllText(json, "{}");
            Assert.AreEqual(json, ExportImport.FindArchive(root.FullName));
            File.CreateSymbolicLink(Path.Combine(root.FullName, "result.json"), json);
            Directory.CreateSymbolicLink(Path.Combine(root.FullName, "linked"), archive.FullName);
            Assert.AreEqual(json, ExportImport.FindArchive(root.FullName));
            File.WriteAllText(Path.Combine(root.CreateSubdirectory("another").FullName, "result.json"), "{}");
            Assert.ThrowsExactly<InvalidDataException>(() => ExportImport.FindArchive(root.FullName));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void TelegramUsesPostIdentityAndFiltersOwnersAndChannels()
    {
        using var update = JsonDocument.Parse("""
            {"chat":{"id":-1001234567890,"type":"channel"},"message_id":17,"caption":"caption",
             "photo":[{"file_id":"small","width":30,"height":40},
                      {"file_id":"large","width":300,"height":400,"file_unique_id":"stable"}],
             "forward_origin":{"type":"channel","message_id":16}}
            """);
        var post = Telegram.ChannelPost(update.RootElement, id => id == Main ? "main" : null, Pipeline);
        Assert.IsNotNull(post);
        Assert.AreEqual(new Publication(Main, 17), post.Id);
        Assert.AreEqual("large", post.Locator);
        Assert.IsNull(Telegram.ChannelPost(update.RootElement, _ => null, Pipeline));
        Assert.IsFalse(Telegram.FromOwner(update.RootElement, 42));
        using var privateMessage = JsonDocument.Parse("""{"chat":{"id":42,"type":"private"},"from":{"id":42}}""");
        Assert.IsTrue(Telegram.FromOwner(privateMessage.RootElement, 42));
        Assert.IsFalse(Telegram.FromOwner(privateMessage.RootElement, 41));
        var channels = new Dictionary<long, string?> { [Main] = "memeory_example" };
        Assert.AreEqual("https://t.me/c/1234567890/17", post.Id.Link());
        Assert.IsTrue(Publication.TryParse(post.Id.Link(), channels, out var parsed));
        Assert.AreEqual(post.Id, parsed);
        Assert.IsTrue(Publication.TryParse(post.Id.Link("memeory_example"), channels, out parsed));
        Assert.AreEqual(post.Id, parsed);
        Assert.IsFalse(Publication.TryParse(new Publication(Buffer,17).Link(), channels, out _));
    }

    [TestMethod]
    [TestCategory("Postgres")]
    public async Task ImportQueueEditAndSearchUseDurablePostgres()
    {
        if (Environment.GetEnvironmentVariable("MEMEORY_TEST_DB") != "1")
            Assert.Inconclusive("Set MEMEORY_TEST_DB=1 for the dedicated local test database.");

        var labRoot = Path.GetFullPath("../../../../../", AppContext.BaseDirectory);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = 55432, Username = "memeory", Database = "memeory_eval", Pooling = false,
            Password = File.ReadAllText(Path.Combine(labRoot, ".local/postgres-password")).Trim()
        };
        await using var admin = new NpgsqlConnection(builder.ConnectionString);
        await admin.OpenAsync();
        var database = "memeory_test_" + Guid.NewGuid().ToString("N");
        var root = Directory.CreateTempSubdirectory("memeory-").FullName;
        try
        {
            await using (var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin))
                await create.ExecuteNonQueryAsync();
            builder.Database = database;
            await VerifyImport(builder.ConnectionString, root);
            await using var reopened = new MvpStore(builder.ConnectionString);
            Assert.AreEqual(12L, await reopened.Offset());
            Assert.IsNull(await reopened.Claim([Main], Pipeline));
            Assert.AreEqual(1, (await reopened.Find("достойная смерть", null, [Main])).Length);
            await VerifyQueueStopsOnlyAtBudget(reopened, root);
            await VerifyStatsReply(reopened, root);
            await VerifyAlbumReply(reopened, root);
            await VerifyBillingRecovery(reopened, builder.ConnectionString, root);
            await VerifyDescriptionAndWordForms(reopened);
            await VerifySingleResultGap(reopened);
            await VerifyRemovalConfirmation(reopened);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {database} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class StubHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop) =>
            reply(request, stop);

        public static HttpResponseMessage Json(object body) => new() { Content = JsonContent.Create(body) };
    }

    private static async Task VerifyDescriptionAndWordForms(MvpStore store)
    {
        const long channel = -1001234567892;
        var id = new Publication(channel, 279);
        var analysis = new Analysis(
            "Человек держит кружку, из которой идёт красноватый дым. Рядом чёрный кот. За окном виден городской пейзаж.",
            "Я вырву тебе глаз :3", null, [], ["утро", "кот", "угроза", "глаз", "окно", "кружка"], [], "ru");
        var distractor = analysis with
        {
            Description = "Жуткая девушка стоит в коридоре.", VisibleText = null, Keywords = ["девушка"]
        };
        var queryVector = new float[1536];
        queryVector[0] = 1;
        var orthogonal = new float[1536];
        orthogonal[1] = 1;
        async Task Index(Publication publication, Analysis metadata, float[] vector)
        {
            await store.Enqueue(new(publication, "main", "telegram", "file", $"photo-{publication.Message}", Pipeline, ""));
            var job = await store.Claim([channel], Pipeline);
            Assert.IsNotNull(job);
            Assert.IsTrue(await store.Complete(job, metadata, vector, "test"));
        }
        await Index(id, analysis, orthogonal);
        await Index(new(channel, 280), distractor, queryVector);

        foreach (var query in new[] { "девушка с кружкой у окна", "красноватый дым", "кот окно кружка" })
        {
            var hits = await store.Find(Search.Normalize(query), null, [channel]);
            CollectionAssert.AreEqual(new[] { id }, hits.Select(h => h.Id).ToArray(), query);
        }
        var exact = await store.Find(Search.Normalize("вырву тебе глаз"), [channel],
            () => throw new AssertFailedException("Exact OCR phrase should bypass embedding."));
        CollectionAssert.AreEqual(new[] { id }, exact.Select(h => h.Id).ToArray());

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int calls = 0;
        List<string> replies = [];
        await store.SaveDelivered(42,
            [new(700, new(channel, 280), 700, 1), new(701, id, 700, 2), new(702, id)]);
        using var api = new OpenAi(new StubHttp(async (request, token) =>
        {
            calls++;
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Assert.AreEqual("девушка с кружкой", body.String("input"));
            return StubHttp.Json(new
            {
                usage = new { prompt_tokens = 4 },
                data = new[] { new { embedding = queryVector } }
            });
        }), "test", "fake", 1, 1, 2);
        using var telegram = new Telegram("123:fake", new StubHttp(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/sendMessage", StringComparison.Ordinal))
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                replies.Add(body.String("text")!);
                return StubHttp.Json(new { ok = true, result = new { message_id = 1 } });
            }
            if (replies.Count > 0) stop.Cancel();
            using var updates = JsonDocument.Parse("""
                {"ok":true,"result":[
                  {"update_id":300,"message":{"text":"/score 279 девушка с кружкой","chat":{"id":42,"type":"private"},"from":{"id":42}}},
                  {"update_id":301,"message":{"text":"/score девушка с кружкой","reply_to_message":{"message_id":700},"chat":{"id":42,"type":"private"},"from":{"id":42}}},
                  {"update_id":302,"message":{"text":"/score #2 девушка с кружкой","reply_to_message":{"message_id":700},"chat":{"id":42,"type":"private"},"from":{"id":42}}},
                  {"update_id":303,"message":{"text":"/score девушка с кружкой","reply_to_message":{"message_id":702},"chat":{"id":42,"type":"private"},"from":{"id":42}}},
                  {"update_id":304,"message":{"text":"/score https://t.me/c/1234567892/279 девушка с кружкой","chat":{"id":42,"type":"private"},"from":{"id":42}}},
                  {"update_id":305,"message":{"text":"/score #2 девушка с кружкой","chat":{"id":42,"type":"private"},"from":{"id":42}}}
                ]}
                """);
            return StubHttp.Json(updates.RootElement.Clone());
        }));
        await store.SetScope(42, "all");
        var bot = new Bot(store, telegram, 42, api, Pipeline, "", false, new() { [channel] = null });
        try { await bot.Run(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Assert.AreEqual(1, calls);
        var expected = "Мем 279\nКосинусное сходство: 0,0000. Порог: 0,3500.\n" +
            "Место по смыслу до фильтра: 2. Итог: ниже порога.\n" +
            "По словам: 1/2, нужно 2, ниже порога (кружкой).\nОбычная выдача: в топ-5 нет.\n\n" +
            $"Описание в индексе\n{analysis.Description}";
        CollectionAssert.AreEqual(new[] { expected, BotText.ScoreAlbumUsage, expected, expected, expected, expected }, replies.ToArray());
    }

    private sealed class BillingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task VerifyBillingRecovery(MvpStore store, string connection, string root)
    {
        var staging = Path.Combine(root, "staging");
        const string locator = "unpaid.image";
        var staged = Path.Combine(staging, locator);
        File.Copy(Path.Combine(root, "sample.png"), staged);
        await store.Enqueue(new(new(Buffer, 41), "buffer", "export", locator, locator, Pipeline, ""));

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new BillingClock();
        int openAiCalls = 0, polls = 0;
        List<string> messages = [];
        using var api = new OpenAi(new StubHttp((request, _) =>
        {
            if (++openAiCalls == 1)
            {
                var error = StubHttp.Json(new { error = new { code = "credit_balance_exhausted" } });
                error.StatusCode = System.Net.HttpStatusCode.TooManyRequests;
                return Task.FromResult(error);
            }
            return Task.FromResult(request.RequestUri!.AbsolutePath == "/v1/embeddings"
                ? StubHttp.Json(new
                {
                    usage = new { prompt_tokens = 1 },
                    data = new[] { new { embedding = new float[1536] } }
                })
                : StubHttp.Json(new
                {
                    usage = new { input_tokens = 1, output_tokens = 1 },
                    output = new[] { new { type = "message", content = new[] { new
                    {
                        type = "output_text",
                        text = """{"description":"кот","visible_text":null,"humor":null,"usage_contexts":[],"keywords":[],"text_keywords":[],"language":"ru"}"""
                    } } } }
                }));
        }), "test", "fake", 1, 1, 2, clock);

        using var telegram = new Telegram("123:fake", new StubHttp(async (request, token) =>
        {
            if (request.RequestUri!.Segments[^1] == "sendMessage")
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                messages.Add(body.String("text")!);
                return StubHttp.Json(new { ok = true, result = new { message_id = 1 } });
            }
            Assert.AreEqual("getUpdates", request.RequestUri.Segments[^1]);
            switch (++polls)
            {
                case 1:
                    return StubHttp.Json(new
                    {
                        ok = true,
                        result = new[] { "/stats", "кофейня" }.Select((query, i) => new
                        {
                            update_id = 200 + i,
                            message = new { text = query, chat = new { id = 42, type = "private" }, from = new { id = 42 } }
                        })
                    });
                case 2:
                    Assert.AreEqual(1, openAiCalls);
                    Assert.IsTrue(messages.Any(m => m.Contains("Индексация на паузе. На балансе OpenAI закончились деньги.")));
                    CollectionAssert.Contains(messages, "На балансе OpenAI закончились деньги.\nПоиск только по тексту.");
                    Assert.IsTrue(File.Exists(staged));
                    await using (var db = new NpgsqlConnection(connection))
                    {
                        await db.OpenAsync(token);
                        await using var expire = new NpgsqlCommand("""
                            UPDATE memeory.index_jobs SET next_attempt=now()
                            WHERE chat_id=$1 AND message_id=41 AND status='Pending' AND attempts=0
                              AND lease_id IS NULL AND last_error='BalanceExhausted' AND next_attempt>now()
                            """, db);
                        expire.Parameters.AddWithValue(Buffer);
                        Assert.AreEqual(1, await expire.ExecuteNonQueryAsync(token));
                    }
                    clock.Now = clock.Now.AddSeconds(OpenAi.BillingRetrySeconds);
                    break;
                default:
                    stop.Cancel();
                    break;
            }
            return StubHttp.Json(new { ok = true, result = Array.Empty<object>() });
        }));

        var bot = new Bot(store, telegram, 42, api, Pipeline, staging, true, new() { [Buffer] = null });
        try { await bot.Run(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Assert.AreEqual(3, polls);
        Assert.AreEqual(3, openAiCalls);
        Assert.IsNull(api.BillingIssue);
        Assert.IsFalse(File.Exists(staged));
        Assert.AreEqual("Indexed: 35", await store.Stats([Buffer]));
    }

    private static async Task VerifyQueueStopsOnlyAtBudget(MvpStore store, string root)
    {
        var staging = Path.Combine(root, "staging");
        var sample = await File.ReadAllBytesAsync(Path.Combine(root, "sample.png"));
        for (int n = 1; n <= 34; n++)
        {
            var locator = $"buffer-{n}.image";
            await File.WriteAllBytesAsync(Path.Combine(staging, locator), sample);
            await store.Enqueue(new(new(Buffer, n), "buffer", "export", locator, locator, Pipeline, ""));
        }

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        decimal spent = 0;
        const decimal costPerImage = 0.00000102m;
        int visionCalls = 0, pauses = 0;
        using var api = new OpenAi(new StubHttp((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/embeddings")
            {
                var vector = new float[1536];
                vector[0] = 1;
                return Task.FromResult(StubHttp.Json(new
                {
                    usage = new { prompt_tokens = 1 },
                    data = new[] { new { embedding = vector } }
                }));
            }
            visionCalls++;
            return Task.FromResult(StubHttp.Json(new
            {
                usage = new { input_tokens = 1, output_tokens = 0 },
                output = new[] { new { type = "message", content = new[] { new
                {
                    type = "output_text",
                    text = """{"description":"кот","visible_text":null,"humor":null,"usage_contexts":[],"keywords":[],"text_keywords":[],"language":"ru"}"""
                } } } }
            }));
        }), "test", "fake", 1, 1, 32 * costPerImage);
        api.ReadDailySpend = () => Task.FromResult(spent);
        api.SaveUsage = (_, _, cost) => { spent += cost; return Task.CompletedTask; };
        using var telegram = new Telegram("123:fake", new StubHttp(async (request, token) =>
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            if (body.Number("timeout") > 0)
            {
                if (pauses++ == 0)
                {
                    Assert.AreEqual(32, visionCalls);
                    Assert.AreEqual("Indexed: 32\nPending: 2", await store.Stats([Buffer]));
                    spent = 0;
                }
                else stop.Cancel();
            }
            return StubHttp.Json(new { ok = true, result = Array.Empty<object>() });
        }));
        var bot = new Bot(store, telegram, 42, api, Pipeline, staging, true, new() { [Buffer] = null });
        try { await bot.Run(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        Assert.AreEqual(2, pauses);
        Assert.AreEqual(34, visionCalls);
        Assert.AreEqual("Indexed: 34", await store.Stats([Buffer]));
    }

    private static async Task VerifyStatsReply(MvpStore store, string root)
    {
        await store.AddUsage(12, 3, 0.4321m);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var api = new OpenAi(new StubHttp((_, _) =>
            throw new AssertFailedException("/stats called OpenAI")), "test", "fake", 1, 1, 2m);
        string? reply = null;
        using var telegram = new Telegram("123:fake", new StubHttp(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/sendMessage", StringComparison.Ordinal))
            {
                var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                reply = payload.String("text");
                return StubHttp.Json(new { ok = true, result = new { message_id = 1 } });
            }
            if (reply is not null) stop.Cancel();
            using var updates = JsonDocument.Parse("""
                {"ok":true,"result":[{"update_id":100,"message":{"text":"/stats",
                   "chat":{"id":42,"type":"private"},"from":{"id":42}}}]}
                """);
            return StubHttp.Json(updates.RootElement.Clone());
        }));
        var bot = new Bot(store, telegram, 42, api, Pipeline, root, false, new() { [Buffer] = null });
        try { await bot.Run(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        Assert.AreEqual("Indexed: 34\n\nРасход сегодня (UTC): 0,4321 $\nОстаток: 1,5679 $ из 2,00 $", reply);
    }

    private static async Task VerifyAlbumReply(MvpStore store, string root)
    {
        var live = new Publication(Main, 23);
        await store.Enqueue(new(live, "main", "telegram", "live_file", "fingerprint", Pipeline, "",
            AlbumFileId: "live_file"));
        var analysis = new Analysis("ещё один мем", "достойная смерть", null, [], [], [], "ru");
        var job = await store.Claim([Main], Pipeline);
        Assert.IsNotNull(job);
        await store.Complete(job, analysis, await new Synthetic().Embed(analysis.Semantic(null)), "test");
        await store.SetScope(42, "all");

        async Task VerifyResponse(int updateId, bool protectedChat)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var polls = 0;
            var albums = 0;
            List<long> copies = [];
            using var telegram = new Telegram("123:fake", new StubHttp(async (request, token) =>
            {
                switch (request.RequestUri!.Segments[^1])
                {
                    case "getUpdates":
                        if (polls++ != 0) stop.Cancel();
                        return StubHttp.Json(new
                        {
                            ok = true,
                            result = new[] { new
                            {
                                update_id = updateId,
                                message = new { text = "достойная смерть", chat = new { id = 42, type = "private" }, from = new { id = 42 } }
                            } }
                        });
                    case "getChat":
                        return StubHttp.Json(new { ok = true, result = new { has_protected_content = protectedChat } });
                    case "getChatMember":
                        return StubHttp.Json(new { ok = true, result = new { status = "administrator" } });
                    case "sendMediaGroup":
                        albums++;
                        var parts = (MultipartFormDataContent)request.Content!;
                        var media = parts.Single(part => part.Headers.ContentDisposition!.Name == "media");
                        using (var payload = JsonDocument.Parse(await media.ReadAsStringAsync(token)))
                        {
                            Assert.AreEqual("attach://photo0", payload.RootElement[0].String("media"));
                            Assert.AreEqual("live_file", payload.RootElement[1].String("media"));
                            Assert.IsFalse(payload.RootElement[0].TryGetProperty("caption", out _));
                            Assert.IsFalse(payload.RootElement[1].TryGetProperty("caption", out _));
                        }
                        var attachment = parts.Single(part => part.Headers.ContentDisposition!.Name == "photo0");
                        CollectionAssert.AreEqual(await File.ReadAllBytesAsync(Path.Combine(root, "sample.png"), token),
                            await attachment.ReadAsByteArrayAsync(token));
                        return StubHttp.Json(new { ok = true, result = new[] { new { message_id = 501 }, new { message_id = 502 } } });
                    case "copyMessage":
                        var copy = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                        copies.Add(copy.Number("message_id"));
                        return StubHttp.Json(new { ok = true, result = new { message_id = 510 + copies.Count } });
                    default:
                        throw new AssertFailedException("Unexpected Telegram endpoint");
                }
            }));
            var bot = new Bot(store, telegram, 42, null, Pipeline, root, false, new() { [Main] = null }, root);
            try { await bot.Run(stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

            Assert.AreEqual(protectedChat ? 0 : 1, albums);
            CollectionAssert.AreEqual(protectedChat ? new long[] { 17, 23 } : Array.Empty<long>(), copies.ToArray());
        }
        await VerifyResponse(101, protectedChat: false);
        await VerifyResponse(102, protectedChat: true);
        Assert.AreEqual(new Publication(Main, 17), (await store.Delivered(42, 501, 1))?.Source);
        Assert.AreEqual(new Publication(Main, 23), (await store.Delivered(42, 502, 2))?.Source);
        Assert.AreEqual(new Publication(Main, 23), (await store.Delivered(42, 501, 2))?.Source);
        Assert.AreEqual(new Publication(Main, 23), (await store.LatestAlbumResult(42, 2))?.Source);
        Assert.AreEqual(new Publication(Main, 17), (await store.Delivered(42, 511))?.Source);
        Assert.IsNull(await store.Delivered(43, 501));
    }

    [TestMethod]
    public void DailyBudgetNeverDisplaysNegativeRemainingSpend()
    {
        Assert.AreEqual("Расход сегодня (UTC): 2,01 $\nОстаток: 0,00 $ из 2,00 $",
            BotText.DailyBudget(2.01m, 2m));
    }

    private static async Task VerifyRemovalConfirmation(MvpStore store)
    {
        const long channel = -1001234567887;
        int[] postIds = [1, 2, 3, 4, 5];
        foreach (var postId in postIds)
        {
            await store.Enqueue(new(new(channel, postId), "main", "telegram", "file", "hash", Pipeline, ""));
            var job = await store.Claim([channel], Pipeline);
            Assert.IsNotNull(job);
            var vector = new float[1536];
            vector[0] = 1;
            Assert.IsTrue(await store.Complete(job, new Analysis("", "удаление результата", null, [], [], [], "ru"), vector, "test"));
        }
        await store.SaveDelivered(42, [new(800, new(channel, 1), 800, 1), new(801, new(channel, 2), 800, 2),
            new(802, new(channel, 3)), new(900, new(channel, 4), 900, 1), new(901, new(channel, 2), 900, 2)]);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        List<string> replies = [];
        List<(long Chat, long Message)> previews = [];
        var polls = 0;
        async Task<int[]> SearchResults() => (await store.FindQuoted("удаление результата", [channel]))
            .Select(hit => hit.Id.Message).ToArray();
        var chat = new { id = 42, type = "private" };
        var from = new { id = 42 };
        object Command(int id, string text, int replyTo = 0) => new
        {
            update_id = id, message = new { text, chat, from, reply_to_message = new { message_id = replyTo } }
        };
        object Button(int id, long message, string data = "remove:confirm", int user = 42) => new
        {
            update_id = id, callback_query = new { id = id.ToString(), data, from = new { id = user },
                message = new { chat, message_id = message } }
        };
        using var telegram = new Telegram("123:fake", new StubHttp(async (request, token) =>
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            if (body.TryGetProperty("reply_markup", out var markup) && markup.ValueKind != JsonValueKind.Object)
                return StubHttp.Json(new { ok = false, error_code = 400, description = "Object expected as reply markup" });
            switch (request.RequestUri!.Segments[^1])
            {
                case "getUpdates":
                    switch (polls++)
                    {
                        case 0:
                            Assert.IsTrue(body.GetProperty("allowed_updates").EnumerateArray().Any(x => x.GetString() == "callback_query"));
                            return StubHttp.Json(new { ok = true, result = new[] {
                                Command(799, "/remove #1", 999), Command(800, "/remove #3"), Command(801, "/remove", 801), Command(802, "/remove #3", 801),
                                Command(803, "/remove #1", 801), Command(804, "/remove", 802),
                                Command(805, "/remove #1"), Command(806, "/remove https://t.me/c/1234567887/5") } });
                        case 1:
                            CollectionAssert.AreEqual(postIds, await SearchResults());
                            return StubHttp.Json(new { ok = true, result = new[] { Button(807, 950, user: 43),
                                Button(808, 950), Button(809, 950), Button(810, 951), Button(811, 952, "remove:cancel"),
                                Button(812, 960) } });
                        default:
                            stop.Cancel();
                            return StubHttp.Json(new { ok = true, result = Array.Empty<object>() });
                    }
                case "copyMessage":
                    Assert.AreEqual(BotText.ConfirmRemove, body.String("caption"));
                    var buttons = body.GetProperty("reply_markup").GetProperty("inline_keyboard")[0];
                    Assert.AreEqual("remove:confirm", buttons[0].String("callback_data"));
                    Assert.AreEqual("remove:cancel", buttons[1].String("callback_data"));
                    previews.Add((body.Number("from_chat_id"), body.Number("message_id")));
                    if (body.Number("from_chat_id") == channel)
                        return StubHttp.Json(new { ok = false, error_code = 400 });
                    return StubHttp.Json(new { ok = true, result = new { message_id = 949 + previews.Count } });
                case "sendMessage":
                    replies.Add(body.String("text")!);
                    return StubHttp.Json(new { ok = true, result = new { message_id = 960 } });
                case "answerCallbackQuery":
                    replies.Add(body.String("text")!);
                    return StubHttp.Json(new { ok = true, result = true });
                case "editMessageReplyMarkup":
                    return StubHttp.Json(new { ok = true, result = true });
                default:
                    throw new AssertFailedException("Unexpected Telegram endpoint");
            }
        }));
        var bot = new Bot(store, telegram, 42, null, Pipeline, "", false, new() { [channel] = null });
        try { await bot.Run(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        CollectionAssert.AreEqual(new (long, long)[] { (42, 800), (42, 802), (42, 900), (channel, 5) }, previews.ToArray());
        CollectionAssert.AreEqual(new[] { BotText.RemoveUnknownReply, BotText.LatestAlbumPositionMissing, BotText.RemoveAlbumUsage,
            BotText.AlbumPositionMissing, $"{BotText.ConfirmRemove}\nhttps://t.me/c/1234567887/5",
            BotText.Removed, BotText.RemoveExpired, BotText.Removed, BotText.RemoveCanceled,
            BotText.Removed }, replies.ToArray());
        CollectionAssert.AreEqual(new[] { 2, 4 }, await SearchResults());
    }

    private static async Task VerifySingleResultGap(MvpStore store)
    {
        const long channel = -1001234567888;
        var first = new Publication(channel, 1);
        var second = new Publication(channel, 2);

        async Task Index(Publication id, float similarity, string visibleText)
        {
            var post = new SourcePost(id, "main", "telegram", "file", "hash", Pipeline, "");
            Assert.IsTrue(await store.Enqueue(post));
            var job = await store.Claim([channel], Pipeline);
            Assert.IsNotNull(job);
            var vector = new float[1536];
            vector[0] = similarity;
            vector[1] = MathF.Sqrt(1 - similarity * similarity);
            Assert.IsTrue(await store.Complete(job,
                new Analysis("", visibleText, null, [], ["кот", "окно"], [], "ru"), vector, "test"));
        }

        await Index(first, 0.358f, "общая надпись");
        await Index(second, 0.346f, "общая надпись кружка");
        var queryVector = new float[1536];
        queryVector[0] = 1;
        Task<float[]?> Embed() => Task.FromResult<float[]?>(queryVector);
        var enabled = new SearchThresholds(MinTopResultGap: 0.01);

        async Task<Publication[]> Find(string query, SearchThresholds? limits = null, bool wide = false) =>
            (await store.Find(query, [channel], Embed, wide: wide, thresholds: limits)).Select(hit => hit.Id).ToArray();

        CollectionAssert.AreEqual(new[] { first, second }, await Find("кот окно"));
        CollectionAssert.AreEqual(new[] { first }, await Find("кот окно", enabled));
        // The runner-up is below the normal cosine threshold but still counts for the gap.
        CollectionAssert.AreEqual(new[] { first, second }, await Find("кот окно", enabled with { MinTopResultGap = 0.02 }));
        CollectionAssert.AreEqual(await Find("кот окно", wide: true), await Find("кот окно", enabled, wide: true));
        CollectionAssert.AreEqual(new[] { second, first }, await Find("кружка", enabled));
        var exact = await store.Find("общая надпись", [channel],
            () => throw new AssertFailedException("Exact search requests no embedding"), thresholds: enabled);
        CollectionAssert.AreEqual(new[] { first, second }, exact.Select(hit => hit.Id).ToArray());
        var fallback = await store.Find("кот окно", [channel], () => Task.FromResult<float[]?>(null), thresholds: enabled);
        CollectionAssert.AreEqual(new[] { first, second }, fallback.Select(hit => hit.Id).ToArray());
    }

    private static async Task VerifyImport(string connection, string root)
    {
        var staging = Path.Combine(root, "staging");
        var export = Path.Combine(root, "result.json");
        using (var image = new MagickImage(MagickColors.White, 4, 4))
            await File.WriteAllBytesAsync(Path.Combine(root, "sample.png"), image.ToByteArray(MagickFormat.Png));
        await File.WriteAllTextAsync(export, """
            {"id":1234567890,"type":"private_channel","messages":[
              {"id":17,"type":"message","photo":"sample.png","text":["тест ",{"type":"bold","text":"подпись"}],
               "date_unixtime":"1750000000","forwarded_from":"Original channel"},
              {"id":18,"type":"message","photo":"missing.jpg"},
              {"id":19,"type":"message","photo":"../sample.png"},
              {"id":20,"type":"message","photo":"linked.png"}]}
            """);
        File.CreateSymbolicLink(Path.Combine(root,"linked.png"),Path.Combine(root,"sample.png"));
        await using var store = new MvpStore(connection);
        await store.Migrate();
        await store.Migrate();
        var dry = await ExportImport.Run(export, Main, "main", staging, Pipeline, store, dry: true);
        Assert.AreEqual(new ImportCounts(1,1,2,0,0), dry);
        Assert.IsFalse(Directory.Exists(staging));
        Assert.AreEqual(1, (await ExportImport.Run(export, Main, "main", staging, Pipeline, store, dry: false)).Queued);
        Assert.AreEqual(1, (await ExportImport.Run(export, Main, "main", staging, Pipeline, store, dry: false)).Known);

        var post = await store.Claim([Main], Pipeline);
        Assert.IsNotNull(post);
        Assert.AreEqual("тест подпись", post.Post.Caption);
        Assert.IsTrue(Media.ForVision(await Media.ReadFile(Path.Combine(staging, post.Post.Locator))).Length > 0);
        var embeddings = new Synthetic();
        var analysis = new Analysis("коты", "dостойная смерть", null, [], ["кот"], [], "ru");
        var vector = await embeddings.Embed(analysis.Semantic(null));
        Assert.IsTrue(await store.Complete(post, analysis, vector, "configurable-model"));
        Assert.AreEqual(1, (await store.Find("достойная смерть", null, [Main])).Length);
        Assert.AreEqual(0, (await store.Find("достойная смерть", vector, [Buffer])).Length);

        File.Delete(Path.Combine(staging, post.Post.Locator));
        var fingerprint = await store.ExportFingerprintForReindex(post.Post.Id);
        Assert.IsNotNull(fingerprint);
        Assert.IsNull(await store.ExportFingerprintForReindex(new(Buffer, post.Post.Id.Message)));
        Assert.IsNull(await store.ExportFingerprintForReindex(new(Main, 18)));
        var cli = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            ArgumentList = { typeof(MvpCommand).Assembly.Location, "reindex", "17" },
            RedirectStandardOutput = true
        };
        cli.Environment["ConnectionStrings__Memeory"] = connection;
        cli.Environment["Telegram__MainChannelId"] = Main.ToString(CultureInfo.InvariantCulture);
        cli.Environment["Storage__StagingPath"] = staging;
        cli.Environment["Storage__ExportPath"] = root;
        using var command = Process.Start(cli)!;
        var output = await command.StandardOutput.ReadToEndAsync();
        await command.WaitForExitAsync();
        Assert.AreEqual(0, command.ExitCode);
        StringAssert.Contains(output, "Post 17 queued for reindexing.");
        Assert.IsFalse(await ExportImport.Reindex(post.Post.Id, fingerprint, root, staging, Pipeline, store));
        var requeued = await store.Claim([Main], Pipeline);
        Assert.IsNotNull(requeued);
        Assert.AreEqual(post.Post.Id, requeued.Post.Id);
        Assert.AreEqual(post.Post.Caption, requeued.Post.Caption);
        Assert.AreNotEqual(post.Post.Locator, requeued.Post.Locator);
        CollectionAssert.AreEqual(new[] { requeued.Post.Locator }, Directory.GetFiles(staging).Select(Path.GetFileName).ToArray());
        Assert.IsFalse(await store.Complete(post, analysis, vector, "configurable-model"));
        Assert.IsTrue(await store.Complete(requeued, analysis, vector, "configurable-model"));
        Assert.IsNull(await store.Claim([Main], Pipeline));

        var update = new SourcePost(new(Main, 21),"main","telegram","file","old",Pipeline,"original");
        Assert.IsTrue(await store.Enqueue(update, 10));
        Assert.IsFalse(await store.Enqueue(update, 10));
        var outdated = await store.Claim([Main], Pipeline);
        Assert.IsNotNull(outdated);
        Assert.IsTrue(await store.Enqueue(update with { Fingerprint="new", Caption="edited" }, 11));
        Assert.IsFalse(await store.Complete(outdated, analysis, vector, "test"));
        var edited = await store.Claim([Main], Pipeline);
        Assert.IsNotNull(edited);
        Assert.AreEqual("edited", edited.Post.Caption);
        Assert.IsTrue(await store.Remove(update.Id));
        Assert.IsFalse(await store.Complete(edited, analysis, vector, "test"));
        Assert.IsFalse(await store.Enqueue(update, 12));

        var similar = new Publication(Main, 22);
        var queryVector = await embeddings.Embed("достойная смерть");
        Assert.IsTrue(await store.Enqueue(update with
        {
            Id = similar, Caption = "достойная смерть"
        }));
        var similarJob = await store.Claim([Main], Pipeline);
        Assert.IsNotNull(similarJob);
        Assert.IsTrue(await store.Complete(similarJob, analysis with { VisibleText = "про смерть" }, queryVector, "test"));

        var exact = await store.Find(Search.Normalize("Достойная, смерть!"), [Main],
            () => throw new AssertFailedException("Exact phrase should not request an embedding"));
        CollectionAssert.AreEqual(new[] { post.Post.Id }, exact.Select(hit => hit.Id).ToArray());
        var oneWord = await store.Find("смерть", queryVector, [Main]);
        Assert.AreEqual(2, oneWord.Length);
        Assert.IsTrue(Search.IsQuoted("«Достойная, смерть!»"));
        Assert.IsTrue(Search.IsQuoted("\"смерть\""));
        Assert.IsFalse(Search.IsQuoted("«смерть"));
        var quote = await store.FindQuoted(Search.Normalize("«Достойная, смерть!»"), [Main]);
        CollectionAssert.AreEqual(new[] { post.Post.Id }, quote.Select(hit => hit.Id).ToArray());
        Assert.AreEqual(2, (await store.FindQuoted("смерть", [Main])).Length);
        Assert.IsEmpty(await store.FindQuoted("достойная смерть", [Buffer]));
        Assert.IsEmpty(await store.FindQuoted("достойной смерти", [Main]));
        var byDescription = await store.Find("два объевшихся кота", vector, [Main]);
        Assert.IsTrue(byDescription.Any(hit => hit.Id == post.Post.Id));

        const string partial = "когда смерть приходит";
        Assert.IsEmpty(await store.Find(partial, null, [Main]));
        Assert.AreEqual(2, (await store.Find(partial, null, [Main], wide: true)).Length);
        Assert.AreEqual(2, (await store.Find("когда смерть", null, [Main])).Length);

        var orthogonal = new float[1536];
        orthogonal[Enumerable.Range(0, orthogonal.Length).First(i => vector[i] == 0 && queryVector[i] == 0)] = 1;
        Assert.IsEmpty(await store.Find("отпуск", orthogonal, [Main]));
        Assert.AreEqual(2, (await store.Find("отпуск", orthogonal, [Main], wide: true)).Length);
        var wideQuote = await store.Find("достойная смерть", queryVector, [Main], wide: true);
        Assert.AreEqual(2, wideQuote.Length);
        Assert.AreEqual(post.Post.Id, wideQuote[0].Id);
    }
}
