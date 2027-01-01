using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using NUnit.Framework;

namespace FeatureHubTest
{
  class StoresAndSnapshotsTest : ServerTest
  {
    private string _file;

    [SetUp]
    public void WriteFile()
    {
      _file = Path.GetTempFileName();
      File.WriteAllText(_file, @"flagValues:
  kwong-pastry: mango
  keep-silent: true
  quoted: 'TRUE'
  number-text: '99'
  always-wonder: 42.0
  ling-orm: {shop: 'omu&co', sizes: [1, 2.5]}
  chago: ~
");
    }

    [TearDown]
    public void DeleteFile() => File.Delete(_file);

    [Test]
    public async Task TheYamlStoreLoadsEveryEntry()
    {
      var config = Track(EdgeFeatureHubConfig.ForStores(new LocalYamlFeatureStore(_file)));
      await config.Init();
      var repository = (FeatureHubRepository) config.Repository;

      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
      Assert.That(repository["kwong-pastry"].StringValue, Is.EqualTo("mango"));
      Assert.That(repository.HeldFeatures().Single(f => f.Key == "kwong-pastry").Id, Is.EqualTo("51a62218"));
      Assert.That(repository["keep-silent"].BooleanValue == true && repository["quoted"].BooleanValue == true, Is.True);
      Assert.That(repository["number-text"].StringValue, Is.EqualTo("99"));
      Assert.That(repository["always-wonder"].NumberValue, Is.EqualTo(42));
      Assert.That(repository["ling-orm"].JsonValue, Is.EqualTo("{\"shop\":\"omu&co\",\"sizes\":[1,2.5]}"));
      Assert.That(repository.Exists("chago") && !repository.IsSet("chago"));
      Assert.That((await config.NewContext().UserKey("ling").Build())["kwong-pastry"].StringValue, Is.EqualTo("mango"));
    }

    // yaml-after-featurehub
    [Test]
    public async Task AYamlStoreAfterFeatureHubsFeaturesIsIgnored([Values] bool planChanges)
    {
      var repository = new FeatureHubRepository();
      if (planChanges) repository.ContextChanging("plan=uni");
      repository.UpdateFeatures(new[] {SpecVectorsTest.State("f1", 0, "kwong-pastry", "tofu"), SpecVectorsTest.State("f2", 1, "juad", "tofu")});
      if (planChanges) repository.ContextChanging("plan=fwend");
      var readyness = repository.Readyness;

      var told = 0;
      repository.NewFeatureHandler += (sender, r) => told++;
      repository.AddFeatureUpdateListener(u => told++);
      await new LocalYamlFeatureStore(_file).Attach(new FeatureStoreTarget(repository));
      await Task.Delay(50);
      Assert.That(repository.HeldFeatures().Select(f => f.Key + f.Value).OrderBy(k => k), Is.EqualTo(new[] {"juadtofu", "kwong-pastrytofu"}));
      Assert.That(repository.Readyness, Is.EqualTo(readyness));
      Assert.That(told, Is.Zero);
      Assert.That(Warnings.Single(), Does.Contain("ignored"));
    }

    // feature-snapshot-protocol.yaml decoding: only FeatureHub's own answers have an invalid feature skipped
    [Test]
    public async Task ASnapshotWithAVersionThatIsNotANumberIsRefusedWhole([Values("\"5\"", "\"kwong\"", "null", "true")] string version)
    {
      Server.Handler = r => r.Answer(200, $"{{\"features\":[{Feature("ling")},{Feature("orm").Replace("\"version\":1", "\"version\":" + version)}]}}");
      var config = Track(EdgeFeatureHubConfig.ForFeaturesUrl(Server.Url)).UsePassivePolling(TimeSpan.FromMinutes(1));
      await config.Init();
      Assert.That(config.Repository.Exists("ling"), Is.False);
      Assert.That(config.Readyness, Is.EqualTo(Readyness.NotReady));
      Assert.That(Warnings.Single(), Does.Contain("polling failed"));
    }

    [Test]
    public async Task AYamlStoreIsUsedAfterARejectedKey()
    {
      var repository = new FeatureHubRepository();
      repository.Fail(null, null);
      await new LocalYamlFeatureStore(_file).Attach(new FeatureStoreTarget(repository));
      Assert.That(repository["kwong-pastry"].StringValue, Is.EqualTo("mango"));
    }

    [Test]
    public async Task TheYamlInterceptorOverridesAndPicksUpEdits()
    {
      var config = Config().UsePassivePolling(TimeSpan.FromMinutes(1));
      config.AddStore(new LocalYamlFeatureStore(_file)).AddValueInterceptor(new LocalYamlValueInterceptor(_file));
      Server.Handler = r => r.Answer(200, Environment(Feature("kwong-pastry", "\"tofu\"") + "," + Feature("number-text", "1", type: "NUMBER") + "," + Feature("always-wonder")));
      await config.Init();
      await Eventually(() => !config.Repository.Exists("keep-silent"), "FeatureHub's features replace the store's");

      Assert.That(config.Repository["kwong-pastry"].StringValue, Is.EqualTo("mango"));
      Assert.That(config.Repository["number-text"].NumberValue, Is.EqualTo(99));
      Assert.That(config.Repository["always-wonder"].StringValue, Is.EqualTo("42"));

      File.WriteAllText(_file, "flagValues: {kwong-pastry: char-siu bao}");
      await Eventually(() => config.Repository["kwong-pastry"].StringValue == "char-siu bao");
      Assert.That(config.Repository["always-wonder"].StringValue, Is.EqualTo("tofu"));
    }

    [Test]
    public async Task AStoreThatFailsIsNotUsedAndFilesThatAreWrongAreEmpty()
    {
      File.WriteAllText(_file, "flagValues: [");
      var broken = new Moq.Mock<IFeatureStore>();
      broken.Setup(s => s.Attach(Moq.It.IsAny<FeatureStoreTarget>())).Returns(Task.FromException(new Exception("juad")));
      var config = Config().UsePassivePolling(TimeSpan.FromMinutes(1));
      config.AddStore(broken.Object).AddStore(new LocalYamlFeatureStore(_file)).AddStore(new LocalYamlFeatureStore("nowhere.yaml"));
      await config.Init();
      Assert.That(config.Repository.Exists("pastry"));
      await config.Close();
      broken.Verify(s => s.Close(), Moq.Times.Never); // it may be another config's
    }

    [TestCase("default/a1b2c3/key*secret", "a1b2c3"), TestCase("a1b2c3/key", "a1b2c3"),
     TestCase("nonsense", "3ea0f571-c153-48bf-9543-df76c6f9ca50"), TestCase(null, "3ea0f571-c153-48bf-9543-df76c6f9ca50")]
    public void EnvironmentIds(string key, string id) =>
      Assert.That(new FeatureStoreTarget(null, "http://localhost", key).EnvironmentId, Is.EqualTo(id));

    private const string Strategy =
      "[{\"id\":\"nz\",\"value\":\"green\",\"attributes\":[{\"conditional\":\"EQUALS\",\"fieldName\":\"country\",\"type\":\"STRING\",\"values\":[\"nz\"]}]}]";

    private (EdgeFeatureHubConfig, FeatureSnapshots) Snapshots(bool includeStrategies = false)
    {
      var config = Config();
      config.Repository.UpdateFeatures(new[]
      {
        SpecVectorsTest.State("f1", 2, "colour", "blue", strategies: Strategy), SpecVectorsTest.State("f2", 1, "plain", "tofu")
      });
      return (config, new FeatureSnapshots(config, includeStrategies));
    }

    private static Dictionary<string, object> Context(params (string, object)[] attributes) =>
      attributes.ToDictionary(a => a.Item1, a => a.Item2);

    [Test]
    public void SnapshotShas()
    {
      var (_, snapshots) = Snapshots();
      Assert.That(snapshots.Snapshot().Sha, Is.EqualTo("2eb34db18f7d62cee6c8dd3aa234034598a667982b8d9831bee7bba2c4c33852"));
      Assert.That(snapshots.Snapshot(null, true).Sha, Is.EqualTo("e17b012d96433267fa3dc02316845226adbdb7d82bcb69f987617f178be3f482"));
      Assert.That(snapshots.Snapshot(Context(("country", "nz")), true).Sha, Is.EqualTo("5da6ce2616ad4cb03d94d3308a7557f2805d2de9624a63985ab267e449641876"));
      Assert.That(snapshots.Snapshot(Context(("userkey", "fred"), ("country", "nz"))).Sha, Is.EqualTo("cb242c4861543ab43fff289ca2bb66b28e379bea6498e139b4f31b76f28e3f25"));
      Assert.That(snapshots.Snapshot(Context(("userkey", "fred"), ("empty", new string[0]), ("gone", null))).Sha,
        Is.EqualTo("75d6c29325aa18ac5255ca4b4d1513249d2d9dc74c5f494dc893884aa87def88"));

      var empty = Config();
      empty.Repository.UpdateFeatures(new FeatureState[0]);
      Assert.That(new FeatureSnapshots(empty).Snapshot(Context(("userkey", "fred"))).Sha, Is.EqualTo("fa72395ce672552717d0f1124c506bee7489dfc1b08e0e68c7a13bb19ed3687a"));
    }

    [Test]
    public void SnapshotsAreEvaluatedWithoutInterceptors()
    {
      var (config, snapshots) = Snapshots();
      config.AddValueInterceptor(new RepositoryStateTest.Always("juad"));

      var colour = snapshots.Snapshot(Context(("country", "nz"))).Features.Single(f => f.Key == "colour");
      Assert.That((colour.Value, colour.V, colour.Strategies), Is.EqualTo(("green", "nz", (List<FeatureRolloutStrategy>) null)));
      colour = snapshots.Snapshot(Context(("country", "au"))).Features.Single(f => f.Key == "colour");
      Assert.That((colour.Value, colour.V), Is.EqualTo(("blue", (string) null)));
      Assert.That(snapshots.Snapshot(null, true).ToJson(), Does.Contain("\"strategies\":[{\"id\":\"nz\""));
      Assert.That(snapshots.Snapshot().ToJson(), Does.Not.Contain("strategies"));
    }

    private static IEnumerable<KeyValuePair<string, IEnumerable<string>>> Query(string name, params string[] values) =>
      new[] {new KeyValuePair<string, IEnumerable<string>>(name, values)};

    [Test]
    public void SnapshotRequests()
    {
      Assert.Throws<FeatureHubConfigurationException>(() => new FeatureSnapshots(Config(ServerKey)));
      Assert.That(new FeatureSnapshots(Config()).Handle(null).Status, Is.EqualTo(503));

      var (config, snapshots) = Snapshots();
      var answer = snapshots.Handle(Query("country", "nz"));
      var etag = answer.Headers["ETag"];
      Assert.That((answer.Status, answer.Headers["Content-Type"], answer.Headers["Cache-Control"]), Is.EqualTo((200, "application/json", "no-cache")));
      foreach (var tag in new[] {etag, "W/" + etag, "\"x\", " + etag, "*"})
      {
        var unchanged = snapshots.Handle(Query("country", "nz"), tag);
        Assert.That((unchanged.Status, unchanged.Body, unchanged.Headers["ETag"]), Is.EqualTo((304, (string) null, etag)));
      }

      Assert.That(snapshots.Handle(Query("country", "au"), etag).Status, Is.EqualTo(200));
      Assert.That(new FeatureSnapshots(config, true).Handle(null, snapshots.Handle(null).Headers["ETag"]).Status, Is.EqualTo(200));
    }

    [Test]
    public async Task ASnapshotServersClientsGetItsFeatures()
    {
      var (config, snapshots) = Snapshots(true);
      Server.Handler = r =>
      {
        var query = r.Url.Contains('?') ? r.Url.Split('?')[1].Split('&').Where(p => !p.StartsWith("app=")).Select(p => p.Split('='))
          .GroupBy(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1]))
          .Select(g => new KeyValuePair<string, IEnumerable<string>>(g.Key, g)) : null;
        var answer = snapshots.Handle(query, r.Header("If-None-Match"));
        return r.Answer(answer.Status, answer.Body ?? "", answer.Headers.Select(h => $"{h.Key}: {h.Value}").ToArray());
      };

      var local = Track(EdgeFeatureHubConfig.ForFeaturesUrl(Server.Url + "/f")).UseActivePolling(TimeSpan.FromMilliseconds(20));
      await local.Init();
      Assert.That((await local.NewContext().Country(StrategyAttributeCountryName.NewZealand).Attr("country", "nz").Build())["colour"].StringValue, Is.EqualTo("green"));
      await Eventually(() => Server.Requests.Length >= 3);
      Assert.That(Server.Requests[2].Header("If-None-Match"), Is.Not.Null);
      Assert.That(Server.Requests[0].Url, Is.EqualTo("/f"));
      await local.Close();

      Server.Received.Clear();
      var remote = Track(EdgeFeatureHubConfig.ForFeaturesUrl(Server.Url + "/f?app=web&country=au", true)).UsePassivePolling(TimeSpan.FromMinutes(1));
      var context = await remote.NewContext().Attrs("tags", new List<string> {"a,b", "c d"}).Attr("country", "nz").UserKey("หลิงหลิง").Build();
      Assert.That(context["colour"].StringValue, Is.EqualTo("green"));
      Assert.That(Server.Requests.Single().Url, Is.EqualTo(
        $"/f?app=web&country=nz&tags=a%2Cb&tags=c%20d&userkey={Uri.EscapeDataString("หลิงหลิง")}"));
      Assert.That(((PollingEdgeService) remote.EdgeService).Etag, Is.EqualTo(snapshots.Snapshot(
        Context(("tags", new[] {"a,b", "c d"}), ("country", "nz"), ("userkey", "หลิงหลิง"))).ETag));
    }

    // the user's plan changes as a listener is told of another change, and then back
    [Test]
    public async Task AValueWithCommasIsSentAsOneThoughTheContextChangedMeanwhile()
    {
      Server.Handler = r => r.Answer(200, "{\"features\":[]}");
      var repository = new FeatureHubRepository();
      var client = new FeatureSnapshotClient(repository, Server.Url + "/f", true, false, TimeSpan.FromMinutes(1));
      var commas = EvaluationAttributes.FromMap(Context(("tags", new[] {"a,b"}), ("userkey", "ling")));
      var paid = EvaluationAttributes.FromMap(Context(("plan", "paid"), ("userkey", "ling")));
      repository.ContextChanging(paid.Header);
      client.SetContext(paid);
      client.SetContext(commas);
      Assert.That(client.Context.Header, Is.EqualTo(paid.Header), "what is wanted now");
      repository.ContextChanging(commas.Header);
      await client.ContextChange(commas.Header, false);
      Assert.That(Server.Requests.Single().Url, Is.EqualTo("/f?tags=a%2Cb&userkey=ling"));
      client.Close();
    }

    [Test]
    public async Task ASnapshotClientRetriesABusyServerAndRejectsBadSnapshots()
    {
      Server.Handler = r => r.Number switch
      {
        1 => r.Answer(429),
        2 => r.Answer(200, "{\"features\":[{\"id\":\"a\",\"key\":\"a\",\"type\":\"STRING\"}]}"),
        3 => r.Answer(200, $"[{Feature()}]"),
        4 => r.Answer(200, $"{{\"sha\":\"abc\",\"features\":[{Feature()}]}}"),
        5 => r.Answer(408),
        _ => r.Answer(200)
      };
      var config = Track(EdgeFeatureHubConfig.ForFeaturesUrl(Server.Url)).UseActivePolling(TimeSpan.FromMilliseconds(5));
      config.Options = new ConnectionOptions {Headers = {["if-none-match"] = "\"mine\""}}; // never sent
      await config.Init();
      Assert.That(config.Readyness, Is.EqualTo(Readyness.NotReady));
      await Eventually(() => config.ConnectionFailed);
      await Task.Delay(50);
      Assert.That(Server.Requests.Select(r => r.Header("If-None-Match")), Is.EqualTo(new[] {null, null, null, null, "\"abc\""}));
      Assert.That(config.Repository.Exists("pastry"));
    }
  }
}
