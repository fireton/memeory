using System.Net.Http.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MemeSearch.Tests;

[TestClass]
public class TelegramTests
{
    private sealed class FakeTelegram : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            Assert.AreEqual("https", request.RequestUri?.Scheme);
            Assert.AreEqual("api.telegram.org", request.RequestUri?.Host);
            return request.RequestUri!.AbsolutePath switch
            {
                "/bot12345:fake_token/getChat" => Task.FromResult(new HttpResponseMessage
                {
                    Content = JsonContent.Create(new { ok = true, result = new { username = "memeory_test" } })
                }),
                "/bot12345:fake_token/getFile" => Task.FromResult(new HttpResponseMessage
                {
                    Content = JsonContent.Create(new { ok = true, result = new { file_path = "photos/file_1.jpg" } })
                }),
                "/file/bot12345:fake_token/photos/file_1.jpg" => Task.FromResult(new HttpResponseMessage
                {
                    Content = new ByteArrayContent(new byte[] { 1, 2, 3 })
                }),
                _ => throw new AssertFailedException("Unexpected Telegram endpoint")
            };
        }
    }

    [TestMethod]
    public async Task TokenWithColonStaysInHttpsPath()
    {
        using var telegram = new Telegram("12345:fake_token", new FakeTelegram());
        var chat = await telegram.Chat(-1001234567890, CancellationToken.None);
        Assert.AreEqual("memeory_test", chat.String("username"));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await telegram.Download("id", CancellationToken.None));
    }
}
