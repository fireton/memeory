using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MemeSearch.Tests;

[TestClass]
public class ApiTests
{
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
