using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using NUnit.Framework;
using NUnit.Framework.Legacy;

namespace FeatureHubTest
{
  class ConfigTest : ServerTest
  {
    private readonly List<string> _set = new List<string>();

    private void Set(string name, string value)
    {
      _set.Add(name);
      System.Environment.SetEnvironmentVariable(name, value);
    }

    [SetUp]
    public void Production() => PollingLimits.TestMode = false;

    [TearDown]
    public void after()
    {
      foreach (var name in _set) System.Environment.SetEnvironmentVariable(name, null);
      _set.Clear();
    }

    [Test]
    public void EnsureConfigCorrectlyDeterminesUrl()
    {
      var cfg = new EdgeFeatureHubConfig("http://localhost:80/", "id/123*123");
      ClassicAssert.IsTrue(!cfg.ServerEvaluation);
      ClassicAssert.AreEqual("http://localhost:80/features/id/123*123", cfg.Url);

      cfg = new EdgeFeatureHubConfig("http://localhost:80", "id/123");
      ClassicAssert.IsTrue(cfg.ServerEvaluation);
      ClassicAssert.AreEqual("http://localhost:80/features/id/123", cfg.Url);

      cfg = new EdgeFeatureHubConfig("http://localhost:80/features/", "id/123");
      ClassicAssert.AreEqual("http://localhost:80", cfg.EdgeUrl);
    }

    [Test]
    public void EnsureEnvConfigWorks()
    {
      Set("FEATUREHUB_API_KEY", "id/123");
      Set("FEATUREHUB_EDGE_URL", "http://localhost");
      var cfg = new EdgeFeatureHubConfig();
      ClassicAssert.AreEqual(cfg.SdkKeys.ToArray(), new string[] {"id/123"});
      ClassicAssert.AreEqual(cfg.EdgeUrl, "http://localhost");

      Set("FEATUREHUB_SERVER_API_KEY", "server/ling");
      Assert.That(new EdgeFeatureHubConfig().SdkKeys, Is.EqualTo(new[] {"server/ling"}));
      Set("FEATUREHUB_CLIENT_API_KEY", " client/orm*1 ");
      Assert.That(new EdgeFeatureHubConfig().SdkKeys, Is.EqualTo(new[] {"client/orm*1"}));
    }

    [TestCase("http://localhost:80/", "123*123"), TestCase("http://localhost", ""), TestCase("", "id/123"),
     TestCase(null, null)]
    public void InvalidKeyStructureFails(string url, string key) =>
      Assert.Throws<FeatureHubKeyInvalidException>(() => new EdgeFeatureHubConfig(url, key));

    [TestCase(null, null, "stream"), TestCase("streaming", null, "stream"), TestCase("streaming", "30s", "stream"),
     TestCase(null, "30s", "poll 30"), TestCase("ACTIVE", "1.5m", "poll 90"), TestCase(" passive ", " 5s ", "poll 5"),
     TestCase("passive", "0", "poll 0"), TestCase("active", null, "error"), TestCase("passive", "", "error"),
     TestCase("", "", "stream"), TestCase("sometimes", "30s", "error"), TestCase(null, "3s", "error"),
     TestCase(null, "500ms", "error"), TestCase(null, "30", "error"), TestCase(null, "1m30s", "error")]
    public void TheEnvironmentChoosesTheMode(string type, string interval, string expected)
    {
      Set("FEATUREHUB_CONNECT_TYPE", type);
      Set("FEATUREHUB_CONNECT_INTERVAL", interval);
      Assert.That(Mode(Config()), Is.EqualTo(expected));
      Assert.That(Mode(Config(ServerKey)), Is.EqualTo(expected));
      Assert.That(Mode((EdgeFeatureHubConfig) Config().UsePolling(77)), Is.EqualTo("poll 77"));
      Assert.That(Mode(Config().UseStreaming()), Is.EqualTo("stream"));
    }

    private static string Mode(EdgeFeatureHubConfig config)
    {
      try
      {
        return config.EdgeService is PollingEdgeService poll ? $"poll {poll.TimeoutSeconds}" : "stream";
      }
      catch (FeatureHubConfigurationException)
      {
        return "error";
      }
    }

    [Test]
    public void TheIntervalInTheEnvironmentIsUsedWithAModeInCode()
    {
      Assert.That(Mode(Config().UseActivePolling()), Is.EqualTo("error"));
      Set("FEATUREHUB_CONNECT_INTERVAL", "10s");
      Assert.That(Mode(Config().UseActivePolling()), Is.EqualTo("poll 10"));
    }

    [Test]
    public void OldVariablesAreOnlyReadWithoutTheNewOnes()
    {
      Set("FEATUREHUB_POLL_TIMEOUT", "21");
      Assert.That(Mode(Config()), Is.EqualTo("poll 21"));
      Assert.That(Warnings.Any(w => w.Contains("deprecated")));
      Set("FEATUREHUB_CONNECT_TYPE", "streaming");
      Assert.That(Mode(Config()), Is.EqualTo("stream"));
      Set("FEATUREHUB_CONNECT_TYPE", "passive");
      var error = Assert.Throws<FeatureHubConfigurationException>(() => _ = Config().EdgeService);
      Assert.That(error.Message, Does.Contain("FEATUREHUB_POLL_TIMEOUT"));
    }

    [Test]
    public void YourOwnServerIsOnlyPolled()
    {
      EdgeFeatureHubConfig Own() => Track(EdgeFeatureHubConfig.ForFeaturesUrl(Server.Url));
      Assert.That(Mode(Own()), Is.EqualTo("error"));
      Assert.Throws<FeatureHubConfigurationException>(() => Own().UseStreaming());
      Set("FEATUREHUB_CONNECT_INTERVAL", "10s");
      Assert.That(Mode(Own()), Is.EqualTo("poll 10"));
      Set("FEATUREHUB_CONNECT_TYPE", "streaming");
      Assert.That(Mode(Own()), Is.EqualTo("error"));
      Assert.Throws<FeatureHubConfigurationException>(() => EdgeFeatureHubConfig.ForStores());
    }

    [Test]
    public void ReadOnlyNeedsAClientEvaluatedKeyAndASharedStore()
    {
      SharedFeatureStore Redis() => new FeatureHubSDK.Redis.RedisFeatureStore("localhost:1");
      Assert.Throws<FeatureHubConfigurationException>(() => EdgeFeatureHubConfig.ReadOnly(null, Redis()));
      Assert.Throws<FeatureHubConfigurationException>(() => EdgeFeatureHubConfig.ReadOnly(ServerKey, Redis()));
      Assert.Throws<FeatureHubKeyInvalidException>(() => EdgeFeatureHubConfig.ReadOnly("ling*orm", Redis()));
      foreach (var key in new[] {"/ling*orm", "kwong//ling*orm", "a/b/c/ling*orm"})
      {
        Assert.Throws<FeatureHubKeyInvalidException>(() => EdgeFeatureHubConfig.ReadOnly(key, Redis()), key);
      }

      Assert.Throws<FeatureHubConfigurationException>(() => EdgeFeatureHubConfig.ReadOnly(ClientKey));
      Assert.Throws<FeatureHubConfigurationException>(() => EdgeFeatureHubConfig.ReadOnly(ClientKey, new LocalYamlFeatureStore("uni.yaml")));
      foreach (var seconds in new[] {0, -1})
      {
        Assert.Throws<FeatureHubConfigurationException>(() => new FeatureHubSDK.Redis.RedisFeatureStore("localhost:1",
          new FeatureHubSDK.Redis.RedisFeatureStoreOptions {RefreshInterval = TimeSpan.FromSeconds(seconds)}));
      }

      Set("FEATUREHUB_EDGE_URL", Server.Url);
      Set("FEATUREHUB_CONNECT_TYPE", "nonsense");
      Set("FEATUREHUB_CLIENT_API_KEY", ClientKey);
      var config = EdgeFeatureHubConfig.ReadOnly(null, Redis());
      Assert.That((config.IsReadOnly, config.EdgeUrl, config.SdkKeys.Single(), config.ServerEvaluation),
        Is.EqualTo((true, (string) null, ClientKey, false)));
      Assert.DoesNotThrowAsync(() => config.EdgeService.Poll());
      Assert.Throws<FeatureHubConfigurationException>(() => _ = new FeatureHubFeatureUpdater(config));
      Assert.That(Server.Requests, Is.Empty);
    }

    [TestCase("0", 0), TestCase("0s", 0), TestCase("30s", 30000), TestCase("500ms", 500), TestCase("1.5m", 90000),
     TestCase("1h", 3600000), TestCase(" 30s ", 30000), TestCase("30", null), TestCase("1.5", null),
     TestCase("-30s", null), TestCase("+30s", null), TestCase("30 s", null), TestCase("30S", null),
     TestCase("1us", null), TestCase(".5s", null), TestCase("ten", null)]
    public void Durations(string text, int? milliseconds) =>
      Assert.That(EnvironmentSettings.ParseDuration(text)?.TotalMilliseconds, Is.EqualTo(milliseconds));

    [Test]
    public void TheDelayIsRightHoweverManyAttempts([Values(0, 100)] int initial, [Values(1, 1025, int.MaxValue)] int attempt)
    {
      var policy = new ReconnectPolicy {InitialDelay = TimeSpan.FromMilliseconds(initial), Jitter = 0};
      Assert.That(policy.Delay(attempt, false, null).TotalMilliseconds,
        Is.EqualTo(initial == 0 || attempt == 1 ? 100 : policy.MaxDelay.TotalMilliseconds));
    }

    [Test]
    public void TheEnvironmentSetsTheReconnectPolicy()
    {
      Set("FEATUREHUB_DELAY_RETRY_MS", "20");
      Assert.That(EnvironmentSettings.ReconnectPolicy().InitialDelay.TotalMilliseconds, Is.EqualTo(20));
      Set("FEATUREHUB_SSE_INITIAL_RETRY_DELAY", "2s");
      Set("FEATUREHUB_SSE_MAX_RETRY_DELAY", "1m");
      Set("FEATUREHUB_SSE_BACKOFF_MULTIPLIER", "1.5");
      var policy = EnvironmentSettings.ReconnectPolicy();
      Assert.That((policy.InitialDelay.TotalSeconds, policy.MaxDelay.TotalSeconds, policy.BackoffMultiplier), Is.EqualTo((2d, 60d, 1.5)));

      foreach (var invalid in new[] {"0.5", "2x", "-1"})
      {
        Set("FEATUREHUB_SSE_BACKOFF_MULTIPLIER", invalid);
        Assert.Throws<FeatureHubConfigurationException>(() => EnvironmentSettings.ReconnectPolicy());
      }
    }

    [Test]
    public async Task AReplacedEdgeProviderIsUsed()
    {
      var edge = new ContextTest.EdgeServiceStub();
      var original = FeatureHubConfig.defaultEdgeProvider;
      try
      {
        FeatureHubConfig.defaultEdgeProvider = (repository, config) => edge;
        Assert.That(Config().EdgeService, Is.SameAs(edge));
        var context = await Config(ServerKey).NewContext().UserKey("ling").Build();
        Assert.That(edge.header, Is.EqualTo("userkey=ling"));
        Assert.That(context.EdgeService, Is.SameAs(edge));
        Assert.That(Mode((EdgeFeatureHubConfig) Config().UsePolling()), Is.EqualTo("poll 360"));
      }
      finally
      {
        FeatureHubConfig.defaultEdgeProvider = original;
      }
    }

    [Test]
    public async Task PollingAsksForEveryApiKeyAndHoldsEveryEnvironmentsFeatures([Values] bool active)
    {
      Server.Handler = r => r.Answer(200,
        $"[{{\"id\":\"kwong\",\"features\":[{Feature()}]}},{{\"id\":\"isaan\",\"features\":[{Feature("title", "\"durian\"")}]}}," +
        $"{{\"id\":\"uni\",\"features\":[{Feature("shop", "\"omu&co\"")}]}}]");
      var config = Config();
      config.SdkKeys.Add("isaan/orm*korn");
      config.SdkKeys.Add("uni/fiona*juad");
      var interval = TimeSpan.FromSeconds(60);
      await (active ? config.UseActivePolling(interval) : config.UsePassivePolling(interval)).Init();

      Assert.That(Server.Requests.Single().Url, Is.EqualTo(
        "/features?apiKey=kwong%2Fling*orm&apiKey=isaan%2Form*korn&apiKey=uni%2Ffiona*juad&contextSha=0&sdk_version=2"));
      var context = await config.NewContext().Build();
      Assert.That(new[] {"pastry", "title", "shop"}.Select(k => context[k].StringValue),
        Is.EqualTo(new[] {"tofu", "durian", "omu&co"}));
    }

    [Test]
    public async Task TheHostsQueryStaysAfterThePathAndBeforeOurOwn([Values("/edge", "/edge/", "/edge/features/", "", "/")] string path)
    {
      Server.Handler = async r =>
      {
        if (r.Header("Accept") != "text/event-stream")
        {
          await r.Answer(200, r.Method == "PUT" ? "" : Environment());
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature()}]");
        await r.Hold();
      };
      var host = Server.Url + path + "?apiKey=orm&tenant=omu%26co&sdk_version=1&contextSha=x&shop=a+b&xfeaturehub=y&z=a%20b%7e%7E%41%2d%2f%e0%b8%a3%27%2A&a=2";
      const string kept = "tenant=omu%26co&shop=a+b&z=a%20b%7e%7E%41%2d%2f%e0%b8%a3%27%2A&a=2";
      var root = path.StartsWith("/edge") ? "/edge" : "";
      var options = new ConnectionOptions {Headers = {["X-Shop"] = "omu&co"}};

      var polling = Track(new EdgeFeatureHubConfig(host, ClientKey) {Options = options});
      await polling.UsePassivePolling(TimeSpan.FromSeconds(60)).Init();
      await Track(new EdgeFeatureHubConfig(host, ClientKey) {Options = options}).UseStreaming().Init();
      await new FeatureHubFeatureUpdater(polling).SetValue("char siu/1?", true);
      await new FeatureHubFeatureUpdater(host, ClientKey, options).SetValue("ร้าน", true);

      Assert.That(Server.Requests.Select(r => $"{r.Method} {r.Url}"), Is.EqualTo(new[]
      {
        $"GET {root}/features?{kept}&apiKey=kwong%2Fling*orm&contextSha=0&sdk_version=2",
        $"GET {root}/features/kwong/ling*orm?{kept}&contextSha=0&sdk_version=2",
        $"PUT {root}/features/kwong/ling*orm/char%20siu%2F1%3F?{kept}",
        $"PUT {root}/features/kwong/ling*orm/%E0%B8%A3%E0%B9%89%E0%B8%B2%E0%B8%99?{kept}"
      }));
      Assert.That(Server.Requests.Select(r => r.Header("X-Shop")), Is.All.EqualTo("omu&co"));
    }

    [Test]
    public async Task OnlyAnAbsentDateIsTakenAsNow([Values("DATE", "DATETIME")] string type)
    {
      // any time since 2000 matches
      var strategies = ",\"strategies\":[{\"id\":\"s1\",\"value\":\"durian\",\"attributes\":[{\"fieldName\":\"birthday\"," +
        $"\"type\":\"{type}\",\"conditional\":\"GREATER\",\"values\":[\"2000-01-01{(type == "DATE" ? "" : "T00:00:00Z")}\"]}}]}}]";
      Server.Handler = r => r.Answer(200, Environment(Feature(more: strategies)));
      var config = Config().UsePassivePolling(TimeSpan.FromSeconds(60));
      await config.Init();

      var absent = await config.NewContext().UserKey("ling").Build();
      var empty = await config.NewContext().UserKey("ling").Attrs("birthday", new List<string>()).Build();
      Assert.That((absent["pastry"].StringValue, empty["pastry"].StringValue), Is.EqualTo(("durian", "tofu")));

      var provider = new FeatureHubProvider(config);
      await provider.InitializeAsync(OpenFeature.Model.EvaluationContext.Empty);
      var emptyList = OpenFeature.Model.EvaluationContext.Builder().SetTargetingKey("orm")
        .Set("birthday", new OpenFeature.Model.Value(new List<OpenFeature.Model.Value>())).Build();
      Assert.That((await provider.ResolveStringValueAsync("pastry", "x", OpenFeature.Model.EvaluationContext.Empty)).Value,
        Is.EqualTo("durian"));
      Assert.That((await provider.ResolveStringValueAsync("pastry", "x", emptyList)).Value, Is.EqualTo("tofu"));
    }

    // version-not-a-number
    [Test]
    public async Task AVersionThatIsNotANumberMakesAFeatureInvalid([Values] bool streaming, [Values("\"kwong\"", "\"5\"", "true", "null")] string version)
    {
      const string ling = "{\"id\":\"1\",\"key\":\"ling\",\"version\":2,\"type\":\"STRING\",\"value\":\"tofu\"}";
      string Orm(string v) => $"{{\"id\":\"2\",\"key\":\"orm\",\"version\":{v},\"type\":\"STRING\",\"value\":\"mango\"}}";
      Server.Handler = async r =>
      {
        if (!streaming)
        {
          await r.Answer(200, $"[{{\"id\":\"e\",\"features\":[{Orm(version)},{ling}]}}]");
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Orm(version)},{ling}]");
        await r.Event("feature", ling.Replace("2,", version + ",").Replace("tofu", "char-siu"));
        await r.Event("feature", Orm(version));
        await r.Event("feature", ling.Replace("\"1\"", "\"3\"").Replace("ling", "uni"));
        await Task.Delay(500);
      };
      var config = Config();
      if (streaming) config.UseStreaming();
      else config.UsePassivePolling(TimeSpan.FromMinutes(1));
      _ = config.Init();
      await Eventually(() => config.Repository.Exists(streaming ? "uni" : "ling"));
      Assert.That(config.Repository["ling"].StringValue, Is.EqualTo("tofu"));
      Assert.That(config.Repository.Exists("orm"), Is.False);
    }

    // a client whose errors say everything
    private sealed class Tells : HttpMessageHandler
    {
      protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
        throw new HttpRequestException($"{request.Method} {request.RequestUri} {request.Headers} failed",
          new InvalidOperationException(request.RequestUri.PathAndQuery));
    }

    // a feature with the URL as one of its fields, and maybe without another
    private static string Damaged(string url, string how)
    {
      var words = how.Split(' ');
      var feature = Newtonsoft.Json.Linq.JObject.Parse(
        "{\"id\":\"1\",\"key\":\"pastry\",\"version\":1,\"type\":\"STRING\",\"value\":\"tofu\",\"l\":false}");
      feature[words[0]] = url;
      if (words.Length > 1) feature.Remove(words[2]);
      return $"[{feature.ToString(Newtonsoft.Json.Formatting.None)}]";
    }

    // hears of every host name that .NET looks up
    private sealed class Lookups : System.Diagnostics.Tracing.EventListener
    {
      public readonly ConcurrentQueue<string> Names = new ConcurrentQueue<string>();

      protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
      {
        if (source.Name == "System.Net.NameResolution") EnableEvents(source, System.Diagnostics.Tracing.EventLevel.LogAlways);
      }

      protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs written)
      {
        if (written.EventName == "ResolutionStart") Names?.Enqueue(string.Join(",", written.Payload));
      }
    }

    // it is most likely a password
    [Test]
    public async Task AHostNameWithAPercentInItIsNotLookedUp([Values("stream", "poll", "snapshot", "update")] string what,
      [Values("http://charsiu%40omu.invalid", "https://charsiu%2Fomu", "charsiu%40omu.invalid", "http://sirilak:tofu@charsiu%40omu.invalid",
        "http:/charsiu%40omu.invalid", "http://charsiu%.invalid", "http://charsiu%25x/", "charsiu%25x/", "\u0001http://charsiu%40omu.invalid",
        "http:///charsiu%61x/", "https:///ling@charsiu%C3%A9", "http:/\\charsiu%61x/", "http:\\/charsiu%61x/", "http:////\\charsiu%61x/", "/charsiu%61x/", "\\/charsiu%61x/", "charsiu%61x/",
        "http:charsiu%61x/", "http:/charsiu%61x/", "http://\\/charsiu%61x/",
        "http://charsiu.invalid")] string host)
    {
      using var lookups = new Lookups();
      using var http = new HttpClient(new HttpClientHandler {UseProxy = false}); // which would look it up instead
      var config = what == "snapshot"
        ? Track(EdgeFeatureHubConfig.ForFeaturesUrl(host, true))
        : Track(new EdgeFeatureHubConfig(host, "kwong/lingorm"));
      config.Options = new ConnectionOptions {ReconnectPolicy = Quickly(2), HttpClient = http};
      if (what == "stream") config.UseStreaming();
      else config.UsePassivePolling(TimeSpan.FromMinutes(1));
      try
      {
        if (what == "update") await new FeatureHubFeatureUpdater(config).SetValue("pastry", "tofu");
        else await Task.WhenAny(config.Init(), Task.Delay(1000));
      }
      catch (Exception)
      {
        // that is as it should be
      }

      Assert.That(lookups.Names.Any(n => n.Contains("charsiu")), Is.EqualTo(!host.Contains("%")));
      await config.Close();
    }

    // urls-in-logs
    [Test]
    public async Task NothingLoggedHasAUrlsSecrets([Values("stream", "poll", "snapshot", "update")] string what,
      [Values("works", "rejected", "unreachable", "tells", "refused", "malformed", "malformed host", "malformed address", "no scheme",
        "no scheme, with a login", "no host name", "no host name, with a slash", "at sign in the password", "only a login",
        "only a login, with a path", "one slash", "no slashes", "other scheme",
        "only slashes", "question mark in the password", "hash in the password", "encoded at sign",
        "encoded at sign in the host name", "encoded slash in the host name", "encoded letter in the host name",
        "encoded at sign, no scheme", "encoded slash, no scheme", "encoded letter, no scheme", "encoded at sign, one slash", "encoded percent in the host name", "encoded percent, no scheme", "three slashes", "three slashes, with a user", "slash and backslash", "backslash and slash", "slash and backslash, no scheme", "no slashes, encoded", "one slash, encoded", "backslash after two slashes", "repeats", "array", "object",
        "type", "version", "id", "key", "value", "l", "key no id", "key no version", "key no type", "key no value", "key no l")] string how)
    {
      var fields = new[] {"type", "version", "id", "key", "value", "l"};
      Server.Handler = async r =>
      {
        var url = $"http://sirilak:charsiu@localhost{r.Url}&kornaphat";
        var wrong = how switch
        {
          "array" => $"[\"{url}\"]",
          "object" => $"{{\"url\":\"{url}\"}}",
          _ => fields.Any(how.Split(' ')[0].Equals) ? Damaged(url, how) : null
        };
        if (how == "rejected") await r.Answer(403);
        else if (wrong != null && what != "stream")
        {
          // as the whole body, and where the features should be
          await r.Answer(200, r.Number % 2 == 0 || how == "array" || how == "object" ? wrong
            : what == "snapshot" ? $"{{\"features\":{wrong}}}" : $"[{{\"id\":\"e\",\"features\":{wrong}}}]");
        }
        else if (how == "repeats" && what != "stream") await r.Answer(200, r.Number % 2 == 0 ? url : $"{{\"{url}\": tofu}}");
        else if (what != "stream") await r.Answer(200, what == "snapshot" ? $"{{\"features\":[{Feature()}]}}" : Environment());
        else
        {
          await r.OpenStream();
          await r.Event("features", wrong ?? (how == "repeats" ? $"[{{\"{url}\": tofu}}]" : $"[{Feature()}]"));
          if (wrong != null)
          {
            await r.Event("feature", wrong.TrimStart('[').TrimEnd(']'));
            await r.Event("delete_feature", wrong.TrimStart('[').TrimEnd(']'));
          }

          if (how == "repeats") await r.Event("feature", url);
          await r.Event("bye", "{}");
        }
      };
      var host = (how == "unreachable" ? "http://127.0.0.1:1" : how == "refused" ? "gopher://127.0.0.1:1"
          : how == "malformed" ? "http://127.0.0.1:port" : how == "malformed host" ? "http://omu&co ltd"
          : how == "malformed address" ? "http://[::1" : Server.Url)
        .Replace("://", "://sirilak:charsiu@") + "/edge?token=keepsilent";
      host = how switch
      {
        "no scheme" => "omu.invalid/edge?token=keepsilent",
        "no scheme, with a login" => "sirilak:charsiu@omu.invalid/edge?token=keepsilent",
        "no host name" => "http://sirilak:charsiu/edge?token=keepsilent", // it is read as the port
        "no host name, with a slash" => "http://sirilak:1/charsiu@omu.invalid/edge?token=keepsilent",
        "only a login" => "sirilak:charsiu",
        "only a login, with a path" => "sirilak:charsiu/edge?token=keepsilent",
        "one slash" => "http:/sirilak:charsiu@omu.invalid/edge?token=keepsilent",
        "no slashes" => "http:sirilak:charsiu@omu.invalid/edge?token=keepsilent",
        "other scheme" => "sirilak://charsiu/edge?token=keepsilent", // it is read as the host name
        "only slashes" => "//charsiu/edge?token=keepsilent",
        "question mark in the password" => "http://sirilak:1/charsiu?tofu@omu.invalid/edge?token=keepsilent",
        "hash in the password" => "http://sirilak:1/charsiu#tofu@omu.invalid/edge?token=keepsilent",
        "encoded at sign" => "http://sirilak:1/charsiu%40omu.invalid/edge?token=keepsilent",
        "encoded at sign in the host name" => "http://charsiu%40omu.invalid/edge?token=keepsilent",
        "encoded slash in the host name" => "http://Charsiu%2Fomu/edge?token=keepsilent",
        "encoded letter in the host name" => "http://Charsiu%C3%A9/edge?token=keepsilent",
        "encoded at sign, no scheme" => "Charsiu%40omu.invalid/edge?token=keepsilent",
        "encoded slash, no scheme" => "Charsiu%2Fomu/edge?token=keepsilent",
        "encoded letter, no scheme" => "Charsiu%C3%A9/edge?token=keepsilent",
        "encoded percent in the host name" => "http://Charsiu%25x/edge?token=keepsilent",
        "encoded percent, no scheme" => "Charsiu%25x/edge?token=keepsilent",
        "encoded at sign, one slash" => "http:/Charsiu%40omu.invalid/edge?token=keepsilent",
        "three slashes" => "http:///Charsiu%61x/edge?token=keepsilent",
        "three slashes, with a user" => "https:///ling@Charsiu%C3%A9/edge?token=keepsilent",
        "slash and backslash" => "http:/\\Charsiu%61x/edge?token=keepsilent",
        "backslash and slash" => "http:\\/Charsiu%61x/edge?token=keepsilent",
        "no slashes, encoded" => "http:Charsiu%61x/edge?token=keepsilent",
        "one slash, encoded" => "http:/Charsiu%61x/edge?token=keepsilent",
        "backslash after two slashes" => "http://\\/Charsiu%61x/edge?token=keepsilent",
        "slash and backslash, no scheme" => "/\\Charsiu%61x/edge?token=keepsilent",
        "at sign in the password" => "http://sirilak:tofu@charsiu@omu.invalid/edge?token=keepsilent",
        _ => host
      };
      var options = new ConnectionOptions
      {
        ReconnectPolicy = Quickly(2), HttpClient = how == "tells" ? new HttpClient(new Tells()) : null
      };

      var logged = new ConcurrentQueue<string>();
      EventHandler<string> log = (sender, message) => logged.Enqueue(message);
      EventHandler<ExceptionEvent> logException = (sender, e) => logged.Enqueue(e.Message + e.Exception);
      FeatureLogging.TraceLogger += log;
      FeatureLogging.DebugLogger += log;
      FeatureLogging.InfoLogger += log;
      FeatureLogging.WarnLogger += log;
      FeatureLogging.ErrorLogger += log;
      FeatureLogging.ExceptionLogger += logException;
      try
      {
        var config = what == "snapshot"
          ? Track(EdgeFeatureHubConfig.ForFeaturesUrl(host, true))
          : Track(new EdgeFeatureHubConfig(host, "kwong/lingorm"));
        config.Options = options;
        if (what == "stream") config.UseStreaming();
        else config.UsePassivePolling(TimeSpan.FromMinutes(1));

        if (what == "update")
        {
          await new FeatureHubFeatureUpdater(config).SetValue("pastry", "tofu");
        }
        else
        {
          var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(300)});
          var context = OpenFeature.Model.EvaluationContext.Builder().SetTargetingKey("kornaphat").Build();
          await provider.InitializeAsync(context);
          logged.Enqueue((await provider.ResolveStringValueAsync("pastry", "x", context)).ErrorMessage ?? "");
          await provider.ShutdownAsync();
        }
      }
      catch (Exception e)
      {
        logged.Enqueue(e.ToString());
      }
      finally
      {
        FeatureLogging.TraceLogger -= log;
        FeatureLogging.DebugLogger -= log;
        FeatureLogging.InfoLogger -= log;
        FeatureLogging.WarnLogger -= log;
        FeatureLogging.ErrorLogger -= log;
        FeatureLogging.ExceptionLogger -= logException;
      }

      if (what != "update" || how != "works" && how != "rejected" && how != "repeats" && how != "array" && how != "object" && !fields.Contains(how.Split(' ')[0])) Assert.That(logged, Is.Not.Empty);
      foreach (var secret in new[] {"charsiu", "keepsilent", "lingorm", "kornaphat", "contextSha"})
      {
        Assert.That(logged.Where(l => l.Contains(secret, StringComparison.OrdinalIgnoreCase)), Is.Empty, secret);
      }

      if (how.StartsWith("encoded") && how != "encoded at sign")
      {
        Assert.That(logged.Where(l => l.Contains("omu")), Is.Empty);
        if (what == "stream") Assert.That(logged, Has.Some.Contains("UriFormatException"));
      }
    }

    [TestCase("kwong-pastry_1.2", true), TestCase("http://ling:charsiu@localhost/kwong", false),
     TestCase("หลิงหลิง", false), TestCase("pastry\n", false)]
    public void OnlyWhatCouldBeAKeyIsLogged(string key, bool logs)
    {
      var logged = new ConcurrentQueue<string>();
      EventHandler<string> log = (sender, message) => logged.Enqueue(message);
      FeatureLogging.ErrorLogger += log;
      try
      {
        var repository = new FeatureHubRepository();
        repository[key].FeatureUpdateHandler += (sender, holder) => throw new InvalidOperationException("keep silent");
        repository.UpdateFeatures(new[] {SpecVectorsTest.State("f1", 1, key, "tofu")});
        Assert.That(() => logged.Count, Is.EqualTo(1).After(2000, 10));
      }
      finally
      {
        FeatureLogging.ErrorLogger -= log;
      }

      Assert.That(logged.Single().Contains(key), Is.EqualTo(logs));
      Assert.That(logged.Single(), Does.Contain("keep silent"));
    }

    // errors-in-logs
    [Test]
    public async Task WhatAServerSaysAboutAnErrorIsNotLogged([Values("stream", "stream content", "poll", "snapshot", "update")] string what)
    {
      Server.Handler = r =>
      {
        var url = $"sirilak/charsiu{r.Url}&kornaphat";
        return what == "stream content"
          ? r.Answer(200, "", "Content-Type: sirilak/charsiu")
          : r.Write($"HTTP/1.1 503 {url}\r\nConnection: close\r\nContent-Length: 0\r\nContent-Type: {url}\r\n\r\n");
      };
      var logged = await Logged(async _ =>
      {
        var config = what == "snapshot"
          ? Track(EdgeFeatureHubConfig.ForFeaturesUrl(Server.Url + "?token=charsiu"))
          : Track(new EdgeFeatureHubConfig(Server.Url + "?token=charsiu", "kwong/ling*orm"));
        config.Options = new ConnectionOptions {ReconnectPolicy = Quickly(1)};
        if (what.StartsWith("stream")) config.UseStreaming();
        else config.UsePassivePolling(TimeSpan.FromMinutes(1));
        if (what == "update") return "" + (await new FeatureHubFeatureUpdater(config).SetValue("pastry", "tofu")).Status;

        var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(300)});
        try
        {
          await provider.InitializeAsync(OpenFeature.Model.EvaluationContext.Empty);
        }
        catch (Exception e)
        {
          return e.ToString();
        }
        finally
        {
          await provider.ShutdownAsync();
        }

        return "";
      });

      foreach (var secret in new[] {"charsiu", "ling*orm", "kornaphat", "sirilak", "contextSha"})
      {
        Assert.That(logged.Where(l => l.Contains(secret)), Is.Empty, secret);
      }

      Assert.That(logged.Any(l => l.Contains(what == "stream content" ? "not a stream" : "503")), string.Join("\n", logged));
    }

    /// <summary>
    /// Everything that is logged meanwhile, what the action returns, and what libraries write themselves.
    /// </summary>
    private static async Task<List<string>> Logged(Func<ConcurrentQueue<string>, Task<string>> action)
    {
      var logged = new ConcurrentQueue<string>();
      EventHandler<string> log = (sender, message) => logged.Enqueue(message);
      EventHandler<ExceptionEvent> logException = (sender, e) => logged.Enqueue(e.Message + e.Exception);
      FeatureLogging.TraceLogger += log;
      FeatureLogging.DebugLogger += log;
      FeatureLogging.InfoLogger += log;
      FeatureLogging.WarnLogger += log;
      FeatureLogging.ErrorLogger += log;
      FeatureLogging.ExceptionLogger += logException;
      var (output, error) = (Console.Out, Console.Error);
      var written = System.IO.TextWriter.Synchronized(new System.IO.StringWriter());
      var listener = new System.Diagnostics.TextWriterTraceListener(written);
      Console.SetOut(written);
      Console.SetError(written);
      System.Diagnostics.Trace.Listeners.Add(listener);
      try
      {
        logged.Enqueue(await action(logged));
      }
      finally
      {
        System.Diagnostics.Trace.Listeners.Remove(listener);
        Console.SetOut(output);
        Console.SetError(error);
        logged.Enqueue(written.ToString());
        FeatureLogging.TraceLogger -= log;
        FeatureLogging.DebugLogger -= log;
        FeatureLogging.InfoLogger -= log;
        FeatureLogging.WarnLogger -= log;
        FeatureLogging.ErrorLogger -= log;
        FeatureLogging.ExceptionLogger -= logException;
      }

      return logged.ToList();
    }

    // errors-in-logs: an old server repeats the command it does not know, password and all
    [Test]
    public async Task WhatRedisSaysAboutAnErrorIsNotLogged([Values("AUTH", "MGET", "EXEC")] string fails, [Values] bool ownConnection)
    {
      using (var redis = new FakeRedis(fails))
      {
        var logged = await Logged(async soFar =>
        {
          var address = $"127.0.0.1:{redis.Port},user=ling,password=always-wonder,connectTimeout=1000,connectRetry=1";
          var options = new FeatureHubSDK.Redis.RedisFeatureStoreOptions 
          {
            Backoff = TimeSpan.FromMilliseconds(10), RetryUpdateCount = 2, RefreshInterval = TimeSpan.FromMilliseconds(50)
          };
          var own = ownConnection ? await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(address + ",abortConnect=false") : null;
          var store = own == null
            ? new FeatureHubSDK.Redis.RedisFeatureStore(address, options)
            : new FeatureHubSDK.Redis.RedisFeatureStore(own, options);
          var repository = new FeatureHubRepository();
          await store.Attach(new FeatureStoreTarget(repository, "http://localhost", ClientKey));
          repository.UpdateFeatures(new[] {SpecVectorsTest.State("f1", 1, "pastry", "tofu")});
          try
          {
            await Eventually(() => soFar.Any(l => l.Contains("ERR")), "it says ERR", 15000);
          }
          finally
          {
            await store.Close();
            if (own != null) await own.CloseAsync();
          }

          return "";
        });

        foreach (var secret in new[] {"ling", "always-wonder"})
        {
          Assert.That(logged.Where(l => l.Contains(secret)), Is.Empty, secret);
        }

      }
    }

    // the client only says why to those already listening
    [Test]
    public async Task ARedisConnectionThatFailedBeforeTheStoreWasAttachedIsExplained([Values] bool ownConnection)
    {
      var logged = await Logged(async _ =>
      {
        const string address = "127.0.0.1:1,password=always-wonder,connectTimeout=200,connectRetry=1";
        var own = ownConnection ? await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(address + ",abortConnect=false") : null;
        var store = own == null ? new FeatureHubSDK.Redis.RedisFeatureStore(address) : new FeatureHubSDK.Redis.RedisFeatureStore(own);
        await store.Attach(new FeatureStoreTarget(new FeatureHubRepository(), "http://localhost", ClientKey));
        await store.Close();
        if (own != null) await own.CloseAsync();
        return "";
      });
      Assert.That(logged.Any(l => l.Contains("There is no connection to Redis. ")), string.Join("\n", logged));
      Assert.That(logged.Where(l => l.Contains("always-wonder")), Is.Empty);
    }

    // errors-in-logs, for Memcache
    [Test]
    public async Task WhatMemcacheSaysAboutAnErrorIsNotLogged()
    {
      var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
      listener.Start();
      _ = Task.Run(async () =>
      {
        try
        {
          while (true)
          {
            var client = await listener.AcceptTcpClientAsync();
            _ = Task.Run(async () =>
            {
              var stream = client.GetStream();
              var head = new byte[24];
              while (true)
              {
                await stream.ReadExactlyAsync(head);
                await stream.ReadExactlyAsync(new byte[(head[8] << 24) + (head[9] << 16) + (head[10] << 8) + head[11]]);
                var text = System.Text.Encoding.ASCII.GetBytes("no such user ling:always-wonder");
                var answer = new byte[24 + text.Length];
                answer[0] = 0x81;
                answer[1] = head[1];
                answer[7] = 0x84; // an internal error
                answer[11] = (byte) text.Length;
                Array.Copy(head, 12, answer, 12, 4);
                text.CopyTo(answer, 24);
                await stream.WriteAsync(answer);
              }
            });
          }
        }
        catch (Exception)
        {
          // stopped
        }
      });
      try
      {
        var logged = await Logged(async _ =>
        {
          var store = new FeatureHubSDK.Memcache.MemcacheFeatureStore("127.0.0.1:" + ((System.Net.IPEndPoint) listener.LocalEndpoint).Port);
          await store.Attach(new FeatureStoreTarget(new FeatureHubRepository(), "http://localhost", ClientKey));
          await store.Close();
          return "";
        });
        Assert.That(logged.Where(l => l.Contains("always-wonder")), Is.Empty);
        Assert.That(logged.Any(l => l.Contains("132")), string.Join("\n", logged));
      }
      finally
      {
        listener.Stop();
      }
    }

    // errors-in-logs: what the client library says has the server's address
    [Test]
    public async Task AMemcacheThatCannotBeReachedIsNotNamed([Values] bool hangsUp)
    {
      var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
      listener.Start();
      var port = ((System.Net.IPEndPoint) listener.LocalEndpoint).Port;
      if (hangsUp)
      {
        _ = Task.Run(async () =>
        {
          try
          {
            while (true) (await listener.AcceptTcpClientAsync()).Dispose();
          }
          catch (Exception)
          {
            // stopped
          }
        });
      }
      else
      {
        listener.Stop();
      }

      var logged = await Logged(async _ =>
      {
        var store = new FeatureHubSDK.Memcache.MemcacheFeatureStore("127.0.0.1:" + port);
        await store.Attach(new FeatureStoreTarget(new FeatureHubRepository(), "http://localhost", ClientKey));
        await store.Close();
        return "";
      });
      listener.Stop();
      Assert.That(logged.Any(l => l.Contains("could not")), string.Join("\n", logged));
      foreach (var secret in new[] {"127.0.0.1", "" + port, "featurehub_kwong"})
      {
        Assert.That(logged.Where(l => l.Contains(secret)), Is.Empty, secret);
      }
    }

    [Test]
    public async Task AKeyMemcacheDoesNotAllowIsNotLogged()
    {
      var logged = await Logged(async _ =>
      {
        var store = new FeatureHubSDK.Memcache.MemcacheFeatureStore("localhost:1",
          new FeatureHubSDK.Memcache.MemcacheFeatureStoreOptions {Prefix = "char siu"});
        await store.Attach(new FeatureStoreTarget(new FeatureHubRepository(), "http://localhost", ClientKey));
        await store.Close();
        return "";
      });
      Assert.That(logged.Any(l => l.Contains("Memcache does not allow")));
      Assert.That(logged.Where(l => l.Contains("kwong")), Is.Empty);
    }

    // errors-in-logs: a parser can quote the file
    [TestCase("flagValues:\n  ling: *always-wonder\n", "AnchorNotFoundException")]
    [TestCase("flagValues:\n  always-wonder: 1\n  always-wonder: 2\n", "")]
    [TestCase("flagValues:\n  ling: \"always-wonder\n", "line")]
    [TestCase("flagValues:\n  chago: @always-wonder\n", "line 2")]
    [TestCase("flagValues:\n  chago: !always-wonder 1\n", null)]
    [TestCase("always-wonder", null)]
    [TestCase("flagValues: always-wonder\n", null)]
    [TestCase("%always-wonder 1\n---\nflagValues:\n  ling: 1\n", null)]
    [TestCase("flagValues:\n  ling: !<always-wonder\n", "line 2")]
    public async Task WhatIsInAYamlFileThatCannotBeReadIsNotLogged(string yaml, string line)
    {
      var file = System.IO.Path.GetTempFileName();
      try
      {
        System.IO.File.WriteAllText(file, yaml);
        var logged = await Logged(async _ =>
        {
          var interceptor = new LocalYamlValueInterceptor(file);
          await new LocalYamlFeatureStore(file).Attach(new FeatureStoreTarget(new FeatureHubRepository()));
          return "" + interceptor;
        });
        Assert.That(logged.Where(l => l.Contains("wonder")), Is.Empty);
        if (line == null) return; // the parser accepts it
        Assert.That(logged.Count(l => l.Contains("cannot be read") && l.Contains(line)), Is.EqualTo(2), string.Join("\n", logged));
        if (line.StartsWith("Anchor")) Assert.That(logged.Where(l => l.Contains("line")), Is.Empty, "it is not known");
      }
      finally
      {
        System.IO.File.Delete(file);
      }
    }

    /// <summary>
    /// A Redis with nothing in it, that repeats its login when one command fails.
    /// </summary>
    private sealed class FakeRedis : IDisposable
    {
      private readonly System.Net.Sockets.TcpListener _listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
      private readonly string _fails;
      public int Port => ((System.Net.IPEndPoint) _listener.LocalEndpoint).Port;

      public FakeRedis(string fails)
      {
        _fails = fails;
        _listener.Start();
        _ = Accept();
      }

      private async Task Accept()
      {
        try
        {
          while (true) _ = Serve(await _listener.AcceptTcpClientAsync());
        }
        catch (Exception)
        {
          // stopped
        }
      }

      private async Task Serve(System.Net.Sockets.TcpClient client)
      {
        try
        {
          using (client)
          using (var reader = new System.IO.StreamReader(client.GetStream(), System.Text.Encoding.Latin1))
          using (var writer = new System.IO.StreamWriter(client.GetStream(), System.Text.Encoding.Latin1) {AutoFlush = true, NewLine = "\r\n"})
          {
            while (await reader.ReadLineAsync() is string count)
            {
              var words = new List<string>();
              for (var i = int.Parse(count.Substring(1)); i > 0; i--)
              {
                // by its length, as the client sends random bytes, which can be the end of a line
                var word = new char[int.Parse((await reader.ReadLineAsync()).Substring(1))];
                await reader.ReadBlockAsync(word);
                await reader.ReadLineAsync();
                words.Add(new string(word));
              }

              var command = words[0].ToUpperInvariant();
              string Bulk(string text) => $"${text.Length}\r\n{text}";
              var answer = command == _fails
                ? "-ERR unknown command `AUTH`, with args beginning with: `ling`, `always-wonder`"
                : command switch
                {
                  "AUTH" => "+OK", "PING" => "+PONG", "ECHO" => Bulk(words[1]), "SELECT" => "+OK",
                  "INFO" => Bulk("redis_version:5.0.0\r\nredis_mode:standalone\r\nrole:master\r\n"),
                  "CLIENT" => "+OK", "MGET" => "*2\r\n$-1\r\n$-1", "WATCH" => "+OK", "UNWATCH" => "+OK", "MULTI" => "+OK",
                  "EXISTS" => ":0", "SET" => "+QUEUED", "GET" => "$-1", "SUBSCRIBE" => $"*3\r\n$9\r\nsubscribe\r\n{Bulk(words[1])}\r\n:1",
                  _ => "-ERR unknown command"
                };
              await writer.WriteLineAsync(answer);
            }
          }
        }
        catch (Exception)
        {
          // the client has gone
        }
      }

      public void Dispose() => _listener.Stop();
    }

    [TestCase("redis://ling:charsiu@localhost:port")]
    [TestCase("redis://ling:charsiu@localhost:1")]
    [TestCase("localhost:port,password=charsiu")]
    [TestCase("localhost:1,charsiu=password")]
    [TestCase("localhost:1,password=charsiu,ssl=maybe")]
    public async Task ARedisAddressIsNotInMessages(string address)
    {
      var logged = new ConcurrentQueue<string>();
      EventHandler<string> log = (sender, message) => logged.Enqueue(message);
      EventHandler<ExceptionEvent> logException = (sender, e) => logged.Enqueue(e.Message + e.Exception);
      FeatureLogging.WarnLogger += log;
      FeatureLogging.ErrorLogger += log;
      FeatureLogging.ExceptionLogger += logException;
      try
      {
        var config = Track(EdgeFeatureHubConfig.ReadOnly(ClientKey, new FeatureHubSDK.Redis.RedisFeatureStore(address)));
        await Task.WhenAny(config.Init(), Task.Delay(8000));
      }
      catch (Exception e)
      {
        logged.Enqueue(e.ToString());
      }
      finally
      {
        FeatureLogging.WarnLogger -= log;
        FeatureLogging.ErrorLogger -= log;
        FeatureLogging.ExceptionLogger -= logException;
      }

      Assert.That(logged, Is.Not.Empty);
      Assert.That(logged.Where(l => l.Contains("charsiu")), Is.Empty);
    }

    [Test]
    public void ErrorsAboutSettingsHaveNoSecrets()
    {
      foreach (var wrong in new Action[]
      {
        () => _ = new EdgeFeatureHubConfig("http://localhost", "\"kwong/charsiu"),
        () => EdgeFeatureHubConfig.ReadOnly("charsiu*orm", new FeatureHubSDK.Redis.RedisFeatureStore("localhost")),
        () => _ = new FeatureHubSDK.Memcache.MemcacheFeatureStore("memcache://ling:charsiu@localhost")
      })
      {
        Assert.That(Assert.Catch<FeatureHubConfigurationException>(() => wrong()).Message, Does.Not.Contain("charsiu"));
      }
    }

    [Test]
    public async Task TheUpdaterSendsWhatEdgeExpects()
    {
      Server.Handler = r => r.Answer(200);
      var updater = new FeatureHubFeatureUpdater(Server.Url + "?region=isaan", ServerKey,
        new ConnectionOptions {Headers = {["X-Shop"] = "omu&co", ["x-featurehub"] = "a=b"}});
      await updater.SetValue("char siu/1", true, false);
      await updater.SetValue("a", 2.5);
      await updater.SetValue("a", new Dictionary<string, object> {["shop"] = "kwong"});
      await updater.ClearValue("a");
      await updater.Lock("a");

      var first = Server.Requests[0];
      Assert.That($"{first.Method} {first.Url}", Is.EqualTo("PUT /features/kwong/lingorm/char%20siu%2F1?region=isaan"));
      Assert.That(first.Header("Content-Type"), Does.StartWith("application/json"));
      Assert.That(first.Header("X-Shop"), Is.EqualTo("omu&co"));
      Assert.That(first.Header("x-featurehub"), Is.Null);
      Assert.That(Server.Requests.Select(r => r.Body), Is.EqualTo(new[]
        {"{\"value\":true,\"lock\":false}", "{\"value\":2.5}", "{\"value\":\"{\\\"shop\\\":\\\"kwong\\\"}\"}", "{\"updateValue\":true}", "{\"lock\":true}"}));
    }

    [TestCase(200, "Applied"), TestCase(201, "Applied"), TestCase(202, "Unchanged"), TestCase(400, "Invalid"),
     TestCase(403, "Forbidden"), TestCase(404, "NotFound"), TestCase(412, "NotPossible"),
     TestCase(503, "Unavailable"), TestCase(500, "Failed"), TestCase(0, "Failed")]
    public async Task UpdateOutcomes(int status, string outcome)
    {
      Server.Handler = r => status == 0 ? Task.CompletedTask : r.Answer(status, "", "Retry-After: 7");
      var result = await new FeatureHubFeatureUpdater(Config()).SetValue("pastry", "tofu");
      Assert.That(result.Outcome.ToString(), Is.EqualTo(outcome));
      Assert.That(result.Status, Is.EqualTo(status == 0 ? (int?) null : status));
      Assert.That(result.Success, Is.EqualTo(status > 0 && status < 300));
      Assert.That(result.RetryAfter?.TotalSeconds, Is.EqualTo(status == 503 ? 7 : (double?) null));
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
    }
  }
}
