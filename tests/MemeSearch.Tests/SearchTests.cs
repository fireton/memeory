using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MemeSearch.Tests;

[TestClass]
public class SearchTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Fake : IEmbeddingProvider
    {
        public string Model { get; set; } = "a";
        public int Calls { get; private set; }
        public bool Offline { get; set; }
        public Task<float[]> Embed(string input)
        {
            Calls++;
            if (Offline) throw new HttpRequestException();
            return Task.FromResult(Unit(0));
        }
    }

    private static float[] Unit(int index)
    {
        var v = new float[1536];
        v[index] = 1;
        return v;
    }

    [TestMethod]
    public async Task CacheRespectsModelExpiryAndCapacity()
    {
        var clock = new Clock();
        var provider = new Fake();
        var cache = new QueryCache(clock, 1, 60);
        await cache.Get("coffee", provider);
        provider.Offline = true;
        Assert.AreEqual("hit", (await cache.Get("coffee", provider)).Status);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.IsNull((await cache.Get("coffee", provider)).Vector);
        provider.Offline = false;
        Assert.AreEqual("miss", (await cache.Get("coffee", provider)).Status);
        provider.Model = "b";
        await cache.Get("coffee", provider);
        await cache.Get("tea", provider);
        await cache.Get("coffee", provider);
        Assert.AreEqual(6, provider.Calls);
    }

    [TestMethod]
    public void OnlyTextKeywordsAreEmbeddedWithVerbatimText()
    {
        var a = new Analysis("кофейня", "кофейку!", null, [], ["кофе", "бариста"], ["кофе"], "ru");
        Assert.AreEqual("кофейку!\nкофе", a.Text);
        Assert.IsNull((a with { VisibleText = null }).Text);
        Assert.AreEqual("еще кофе", Search.Normalize("ЕЩЁ,\n КОФЕ!"));
    }

    [TestMethod]
    public void ScriptRepairPreservesTranscriptAndForeignTokens()
    {
        const string raw = "dостойная смерть";
        Assert.AreEqual(raw, Search.NormalizeTranscript(raw));
        Assert.AreEqual("достойная смерть", Search.Normalize(raw));
        Assert.AreEqual("достойная смерть", Search.Normalize("ДОСТОЙНАЯ\nCМЕРТЬ!"));
        Assert.AreEqual("doom 3d c200 dн abвг", Search.Normalize("DOOM 3D C200 dн abвг"));
    }

    [TestMethod]
    public void ExactResultSurvivesBothTopTwentyCutoffs()
    {
        var top = Enumerable.Range(1, 20).Select(i => i.ToString()).ToArray();
        var results = Search.Fuse(["target"], top, ["target", "1"], top);
        Assert.AreEqual("target", results[0]);
        Assert.AreEqual(21, results.Length);
    }

    [TestMethod]
    [TestCategory("Postgres")]
    public async Task ScopedSearchSurvivesOutageAndRecovers()
    {
        if (Environment.GetEnvironmentVariable("MEMEORY_TEST_DB") != "1")
            Assert.Inconclusive("Run with MEMEORY_TEST_DB=1 from the repository root.");
        var root = Path.GetFullPath("../../../../../", AppContext.BaseDirectory);
        var old = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(root);
        try
        {
            await using var store = new Store();
            await store.Open();
            var cats = new Analysis("коты", "dостойная смерть.", null, [], [], [], "ru");
            await store.Add("cats", "main", cats, null, Unit(0), Unit(0));
            var match = await store.Lexical(Search.Normalize("достойная смерть"), "main");
            CollectionAssert.AreEqual(new[] { "cats" }, match.Exact);
            Assert.AreEqual("dостойная смерть.", cats.VisibleText);
            var a = new Analysis("чашка", "Ща,\nкофейку", null, [], ["кофе"], ["кофе"], "ru");
            await store.Add("target", "main", a, null, Unit(1), Unit(1));
            await store.Add("other", "buffer", a, null, Unit(0), Unit(0));
            for (var i = 0; i < 21; i++)
                await store.Add($"row{i}", "main", a with { VisibleText = null, Keywords = [] },
                    "ща кофейку", Unit(0), null);

            var fake = new Fake { Offline = true };
            var cache = new QueryCache(TimeProvider.System);
            Task<Result> Run(string q, string scope = "main") => Search.Run(store, fake, cache, q, scope);
            var offline = await Run("кофе");
            Assert.AreEqual("lexical-only", offline.Cache);
            CollectionAssert.AreEqual(new[] { "target" }, offline.B);
            Assert.IsEmpty(offline.Candidates.Exact);
            fake.Offline = false;
            var recovered = await Run("кофе");
            Assert.AreEqual("miss", recovered.Cache);
            Assert.AreEqual(20, recovered.A.Length);
            Assert.IsFalse(recovered.A.Contains("target"));
            Assert.IsFalse(recovered.C.Contains("other"));
            var buffer = await Run("кофе", "buffer");
            CollectionAssert.AreEqual(new[] { "other" }, buffer.C);
            Assert.AreEqual(2, fake.Calls);
            var phrase = await Run("ща кофейку");
            Assert.AreEqual("target", phrase.B[0]);
            Assert.AreEqual("target", phrase.C[0]);
        }
        finally { Directory.SetCurrentDirectory(old); }
    }
}
