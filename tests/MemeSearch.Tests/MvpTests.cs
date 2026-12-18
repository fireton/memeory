using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace MemeSearch.Tests;

[TestClass]
public class MvpTests
{
    private const long Main = -1001234567890;
    private const long Buffer = -1001234567891;
    private const string Pipeline = "test-pipeline";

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
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {database} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task VerifyImport(string connection, string root)
    {
        var staging = Path.Combine(root, "staging");
        var export = Path.Combine(root, "result.json");
        using (var image = new Image<Rgba32>(4,4))
            await image.SaveAsPngAsync(Path.Combine(root, "sample.png"));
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
    }
}
