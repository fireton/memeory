using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MemeSearch.Tests;

[TestClass]
public class ApiTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class BillingStub(string code) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (Calls == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = JsonContent.Create(new { error = new { code } })
                });
            return Task.FromResult(new HttpResponseMessage
            {
                Content = JsonContent.Create(new
                {
                    usage = new { prompt_tokens = 10 },
                    data = new[] { new { embedding = new float[1536] } }
                })
            });
        }
    }

    [TestMethod]
    [DataRow("credit_balance_exhausted", OpenAiBillingIssue.BalanceExhausted)]
    [DataRow("insufficient_quota", OpenAiBillingIssue.InsufficientQuota)]
    public async Task BillingErrorPausesRequestsUntilProbeSucceeds(string code, OpenAiBillingIssue issue)
    {
        var clock = new Clock();
        using var handler = new BillingStub(code);
        using var api = new OpenAi(handler, "test", "fake", 1, 1, 2, clock);
        var cache = new QueryCache(clock);
        Assert.AreEqual("lexical-only", (await cache.Get("кот", api)).Status);
        Assert.AreEqual(issue, api.BillingIssue);
        Assert.IsFalse(api.CanRetryBilling);
        Assert.AreEqual("lexical-only", (await cache.Get("кофе", api)).Status);
        Assert.AreEqual(1, handler.Calls);
        Assert.AreEqual(0m, api.Cost);

        clock.Now = clock.Now.AddSeconds(OpenAi.BillingRetrySeconds);
        Assert.IsTrue(api.CanRetryBilling);
        Assert.AreEqual("miss", (await cache.Get("кот", api)).Status);
        Assert.AreEqual(2, handler.Calls);
        Assert.IsNull(api.BillingIssue);
    }

    [TestMethod]
    public async Task OrdinaryRateLimitDoesNotTriggerBillingPause()
    {
        using var handler = new BillingStub("rate_limit_exceeded");
        using var api = new OpenAi(handler, "test", "fake", 1, 1, 2);
        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => api.Embed("query"));
        Assert.AreEqual(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.IsNull(api.BillingIssue);
        Assert.IsTrue(api.CanRetryBilling);
    }

    private sealed class Stub : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            if (request.RequestUri!.AbsolutePath == "/v1/embeddings")
            {
                Assert.AreEqual(1536, body.GetProperty("dimensions").GetInt32());
                return new() { Content = JsonContent.Create(new {
                    usage = new { prompt_tokens = 10 }, data = new[] { new { embedding = new float[1536] } }
                }) };
            }
            Assert.AreEqual("/v1/responses", request.RequestUri.AbsolutePath);
            Assert.IsFalse(body.GetProperty("store").GetBoolean());
            Assert.IsTrue(body.GetProperty("text").GetProperty("format").GetProperty("strict").GetBoolean());
            var json = """
                {"description":"кружка","visible_text":"кофейку","keywords":["кофе"],
                 "text_keywords":["кофе"],"usage_contexts":[],"language":"ru","humor":null}
                """;
            var reply = new { type = "output_text", text = json };
            return new() { Content = JsonContent.Create(new {
                usage = new { input_tokens = 50, output_tokens = 25 },
                output = new[] { new { type = "message", content = new[] { reply } } }
            }) };
        }
    }

    [TestMethod]
    public async Task StructuredAnalysisAndCostsStopAtBudget()
    {
        using var api = new OpenAi(new Stub(), "test", "fake", 1, 2, 0.0001002m);
        var analysis = await api.Analyze([1, 2], null);
        Assert.AreEqual("кофейку\nкофе", analysis.Text);
        await api.Embed(analysis.Text!);
        Assert.AreEqual(0.0001002m, api.Cost);
        await Assert.ThrowsExactlyAsync<BudgetExceeded>(() => api.Embed("query"));
    }
}
