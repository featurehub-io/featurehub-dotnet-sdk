using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FeatureHubSDK;
using NUnit.Framework;

namespace FeatureHubTest
{
  class StreamingTest : ServerTest
  {
    private static readonly string Features = $"[{Feature()}]";

    private async Task<EdgeFeatureHubConfig> Start(Func<FakeRequest, Task> handler, ConnectionOptions options = null,
      string key = ClientKey)
    {
      Server.Handler = handler;
      var config = Config(key, options ?? new ConnectionOptions {ReconnectPolicy = Quickly()});
      await config.Init();
      return config;
    }

    [Test]
    public async Task FeaturesAndUpdatesArriveFromAStream()
    {
      var config = await Start(async r =>
      {
        await r.OpenStream();
        await r.Event("ack", "{\"status\":\"discover\"}");
        await r.Event("features", Features, "1");
        await r.Event("ack", "\"❤️\"");
        await r.Event("config", "{}");
        await r.Event("config", "[1]");
        await r.Event("error", "nothing");
        await r.Event("feature", Feature("fiona", "\"uni\""), "2");
        await r.Event("delete_feature", "{\"key\":\"pastry\"}", "3");
        await r.Hold();
      });
      await Eventually(() => config.Repository["fiona"].StringValue == "uni" && !config.Repository.Exists("pastry"));

      var request = Server.Requests.Single();
      Assert.That(request.Url, Is.EqualTo("/features/kwong/ling*orm?contextSha=0&sdk_version=2"));
      Assert.That(request.Header("Last-Event-ID"), Is.Null);
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
    }

    [Test]
    public async Task AReconnectionSendsTheLastIdAndQuietOnesChangeNothing()
    {
      var changes = new List<Readyness>();
      Server.Handler = async r =>
      {
        await r.OpenStream("");
        if (r.Number == 1) await r.Event("features", Features, "chago-1");
        await r.Event("bye", "{\"status\":\"closed\"}");
      };
      var config = Config(options: new ConnectionOptions
      {
        ReconnectPolicy = Quickly(1), Headers = {["last-event-id"] = "mine", ["X-Shop"] = "omu&co"}
      });
      config.Repository.ReadynessHandler += (sender, readyness) => changes.Add(readyness);
      await config.Init();
      await Eventually(() => Server.Requests.Length == 4);

      Assert.That(Server.Requests.Select(r => r.Header("Last-Event-ID")),
        Is.EqualTo(new[] {null, "chago-1", "chago-1", "chago-1"}));
      Assert.That(Server.Requests.Select(r => r.Header("X-Shop")), Is.All.EqualTo("omu&co"));
      Assert.That(changes, Is.EqualTo(new[] {Readyness.Ready}));
      Assert.That(config.ConnectionFailed, Is.False);
    }

    [TestCase("feature", "{\"id\":\"id-pastry\",\"key\":\"pas")]
    [TestCase("feature", "[]")]
    [TestCase("feature", "")]
    [TestCase("features", "{}")]
    [TestCase("delete_feature", "null")]
    public async Task AnUnreadableEventMeansEverythingIsSentAgain(string name, string data)
    {
      var config = await Start(async r =>
      {
        await r.OpenStream();
        if (r.Number == 3) await r.Hold();
        await r.Event("features", Features, r.Number == 1 ? "1" : "10");
        if (r.Number == 1)
        {
          await r.Event(name, data, "2");
          await r.Event("ack", "{}");
          await r.Event("feature", Feature("fiona", "\"uni\""), "3");
        }

        await r.Event("bye", "{}");
      });
      await Eventually(() => Server.Requests.Length == 3);
      Assert.That(Server.Requests.Select(r => r.Header("Last-Event-ID")), Is.EqualTo(new[] {null, null, "10"}));
    }

    [Test]
    public async Task AServerEvaluatedKeySendsItsContextAndStartsAfresh()
    {
      var config = await Start(async r =>
      {
        await r.OpenStream();
        await r.Event("features", $"[{Feature(value: $"\"{r.Header("x-featurehub")}\"")}]", "id");
        if (r.Number == 1) await r.Event("bye", "{}");
        else await r.Hold();
      }, key: ServerKey);
      await Eventually(() => Server.Requests.Length == 2);
      var context = await config.NewContext().UserKey("ling").Build();

      Assert.That(context["pastry"].StringValue, Is.EqualTo("userkey=ling"));
      Assert.That(Server.Requests.Select(r => r.Header("Last-Event-ID")), Is.EqualTo(new[] {null, "id", null}));
      Assert.That(Server.Requests[2].Url,
        Is.EqualTo($"/features/kwong/lingorm?contextSha={ContextHeader.ContextSha("userkey=ling")}&sdk_version=2"));
    }

    [TestCase(400), TestCase(404), TestCase(429)]
    public async Task ARejectionIsPermanent(int status)
    {
      var config = await Start(r => r.Answer(status));
      await Task.Delay(150);
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Failed));
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
    }

    [Test]
    public async Task ServerErrorsRedirectsAndOtherContentAreRetried()
    {
      var config = await Start(async r =>
      {
        if (r.Number == 1) await r.Answer(503);
        else if (r.Number == 2) await r.Answer(302, "", "Location: /elsewhere");
        else if (r.Number == 3) await r.Answer(200, "<html>", "Content-Type: text/html");
        else
        {
          await r.OpenStream();
          await r.Event("features", Features);
          await r.Hold();
        }
      });
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
      Assert.That(Server.Requests.Length, Is.EqualTo(4));
    }

    [Test]
    public async Task RunningOutOfAttemptsIsPermanent()
    {
      var config = await Start(r => r.OpenStream(), new ConnectionOptions {ReconnectPolicy = Quickly(3)});
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Failed));
      Assert.That(Server.Requests.Length, Is.EqualTo(4)); // the first, and 3 attempts to reconnect
    }

    [Test]
    public async Task AnEventThatShowsItWorksResetsTheAttempts()
    {
      var config = Config(options: new ConnectionOptions {ReconnectPolicy = Quickly(3)});
      Server.Handler = async r =>
      {
        await r.OpenStream();
        if (r.Number % 3 == 0) await r.Event("ack", "{}");
      };
      _ = config.Init();
      await Eventually(() => Server.Requests.Length >= 7);
      Assert.That(config.ConnectionFailed, Is.False);
    }

    [Test]
    public async Task ShortConnectionsAreFailuresWhateverTheySend()
    {
      EventServiceListener.ShortConnection = TimeSpan.FromSeconds(10);
      var config = await Start(async r =>
      {
        await r.OpenStream();
        await r.Event("features", Features, "1");
        await r.Event("bye", "{}");
      }, new ConnectionOptions {ReconnectPolicy = Quickly(3)});
      await Eventually(() => config.ConnectionFailed);

      Assert.That(Server.Requests.Length, Is.EqualTo(4));
      Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("tofu"));
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Stale));
      Assert.That(Warnings.Count(w => w.Contains("cached")), Is.EqualTo(1));
    }

    [Test]
    public async Task AStreamThatFailsAfterFeaturesLeavesThemStale()
    {
      var config = await Start(async r =>
      {
        await r.OpenStream();
        await r.Event("features", Features);
        await r.Event("failure", "{}");
      });
      await Eventually(() => config.ConnectionFailed);
      await Task.Delay(150);
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Stale));
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
    }

    [TestCase("true"), TestCase("false"), TestCase("null")]
    public async Task AStaleEnvironmentClosesTheStream(string value)
    {
      var config = await Start(async r =>
      {
        await r.OpenStream();
        await r.Event("features", Features);
        await r.Event("config", $"{{\"edge.stale\":{value}}}");
        await r.Hold();
      });
      await Eventually(() => config.EnvironmentStale);
      await Task.Delay(150);
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Stale));
      Assert.That(config.ConnectionFailed, Is.False);
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
    }

    [Test]
    public async Task ASilentStreamIsReconnected()
    {
      var config = await Start(async r =>
      {
        await r.OpenStream();
        if (r.Number > 1) await r.Event("features", Features);
        await r.Hold();
      }, new ConnectionOptions {ReconnectPolicy = Quickly(), StreamReadTimeout = TimeSpan.FromMilliseconds(100)});
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
      Assert.That(Warnings.Any(w => w.Contains("5 minutes")));
      Assert.That(((EventServiceListener) Config().EdgeService).ReadTimeout, Is.GreaterThan(TimeSpan.FromMinutes(5)));
    }

    [Test]
    public async Task ClosingStopsTheStreamAndAnyoneWaiting()
    {
      Server.Handler = r => r.Hold();
      var config = Config();
      var starting = config.Init();
      await Eventually(() => Server.Requests.Length == 1);
      await config.Close();
      await starting.WaitAsync(TimeSpan.FromSeconds(2));
      await Eventually(() => Server.Requests[0].Closed.IsCancellationRequested);
      Assert.That(config.ConnectionFailed, Is.False);
    }

    [Test]
    public void WaitsGrowToTheMaximumAndAreNeverTiny()
    {
      var policy = new ReconnectPolicy {Jitter = 0};
      double Seconds(int attempt, bool server = false, TimeSpan? retry = null) => policy.Delay(attempt, server, retry).TotalSeconds;

      Assert.That(new[] {Seconds(1), Seconds(2), Seconds(3), Seconds(20)}, Is.EqualTo(new[] {3d, 6, 12, 300}));
      Assert.That(new[] {Seconds(1, true), Seconds(2, true)}, Is.EqualTo(new[] {30d, 60}));
      Assert.That(Seconds(2, false, TimeSpan.FromSeconds(1)), Is.EqualTo(2));

      policy = new ReconnectPolicy {InitialDelay = TimeSpan.FromTicks(1), MaxDelay = TimeSpan.FromTicks(1), Jitter = 1};
      Assert.That(Seconds(5), Is.EqualTo(0.1));
      Assert.That(new[] {199, 302, 500, 503}.All(new ReconnectPolicy().ShouldRetryStatus));
      Assert.That(new[] {400, 401, 404, 429}.Any(new ReconnectPolicy().ShouldRetryStatus), Is.False);
    }
  }
}
