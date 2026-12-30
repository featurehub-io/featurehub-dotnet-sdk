using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureHubSDK;
using NUnit.Framework;

namespace FeatureHubTest
{
  /// <summary>
  /// featurehub-protocol.yaml transport.replaced_connection.starts_afresh and repository.connection_events.still_true
  /// </summary>
  class StartsAfreshTest : ServerTest
  {
    public enum Way
    {
      SetToNull,
      Used,
      Given
    }

    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(50);
    private volatile string _answer;

    private EdgeFeatureHubConfig Connect(ConnectionMode mode, string key, string answer = "works")
    {
      _answer = answer;
      Server.Handler = async r =>
      {
        var how = _answer;
        var feature = Feature(value: $"\"{how} {r.Header("x-featurehub")}\"");
        if (how == "rejects") await r.Answer(403);
        else if (r.Header("Accept") != "text/event-stream") await r.Answer(how == "stale" ? 236 : 200, Environment(feature));
        else
        {
          await r.OpenStream();
          await r.Event("features", $"[{feature}]");
          if (how == "stale") await r.Event("config", "{\"edge.stale\":true}");
          while (_answer == how) await Task.Delay(5, r.Closed); // then it reconnects
        }
      };
      return Use(Config(key, new ConnectionOptions {ReconnectPolicy = Quickly()}), mode);
    }

    private static EdgeFeatureHubConfig Use(EdgeFeatureHubConfig config, ConnectionMode mode) =>
      mode == ConnectionMode.Streaming ? config.UseStreaming()
      : mode == ConnectionMode.ActivePolling ? config.UseActivePolling(Interval)
      : config.UsePassivePolling(Interval);

    private static void Replace(EdgeFeatureHubConfig config, ConnectionMode mode, Way way)
    {
      if (way == Way.SetToNull) config.EdgeService = null;
      else if (way == Way.Used) Use(config, mode);
      else
      {
        config.EdgeService = mode == ConnectionMode.Streaming
          ? (IEdgeService) new EventServiceListener(config.Repository, config)
          : new EdgeClientPoll(config.Repository, config, mode == ConnectionMode.ActivePolling, Interval);
      }
    }

    private static async Task<IClientContext> Start(EdgeFeatureHubConfig config)
    {
      if (!config.ServerEvaluation) await config.Init();
      return await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
    }

    // passive polling only asks when a flag is read
    private static Task Reading(IClientContext context, Func<bool> until) => Eventually(() =>
    {
      _ = context["pastry"].StringValue;
      return until();
    });

    private static string Sent(EdgeFeatureHubConfig config, string plan) => config.ServerEvaluation ? $"plan={plan},userkey=ling" : "";

    // replaced-connection-starts-afresh
    [Test]
    public async Task AReplacementOfAStoppedConnectionStartsAfresh([Values] ConnectionMode mode, [Values("rejects", "stale")] string stops,
      [Values] Way way, [Values(ServerKey, ClientKey)] string key, [Values] bool changesPlanFirst)
    {
      var config = Connect(mode, key);
      var context = await Start(config);
      var happened = stops == "stale" ? ConnectionEvent.EnvironmentStale : ConnectionEvent.ConnectionFailed;
      var told = new ConcurrentQueue<ConnectionEvent>();
      config.AddConnectionEventListener(told.Enqueue);
      config.AddConnectionEventListener(told.Enqueue);
      _answer = stops;
      await Reading(context, () => config.ConnectionFailed || config.EnvironmentStale);
      await Eventually(() => told.Count == 2);
      var held = config.Repository["pastry"].StringValue;
      var plan = "free";
      if (changesPlanFirst) await context.Attr("plan", plan = "paid").Build();

      var before = Server.Requests.Length;
      _answer = "again";
      config.EdgeService.Close();
      Assert.That((config.ConnectionFailed, config.EnvironmentStale), Is.EqualTo((stops == "rejects", stops == "stale")), "only closed");
      Replace(config, mode, way);
      Assert.That((config.ConnectionFailed, config.EnvironmentStale, config.Readyness, config.Repository["pastry"].StringValue),
        Is.EqualTo((false, false, Readyness.Stale, held)));
      Assert.That(Server.Requests.Length, Is.EqualTo(before));

      await Reading(context, () => config.Readyness == Readyness.Ready);
      Assert.That(context["pastry"].StringValue, Is.EqualTo("again " + Sent(config, plan)));
      Assert.That(Server.Requests.Skip(before).First().Header("x-featurehub") ?? "", Is.EqualTo(Sent(config, plan)));
      Assert.That(told.Count, Is.EqualTo(2));

      if (key == ServerKey)
      {
        await context.Attr("plan", "uni").Build().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That((config.Readyness, context["pastry"].StringValue), Is.EqualTo((Readyness.Ready, "again plan=uni,userkey=ling")));
      }

      if (mode == ConnectionMode.PassivePolling)
      {
        before = Server.Requests.Length;
        await Task.Delay(Interval * 2);
        _ = context["pastry"].StringValue;
        await Eventually(() => Server.Requests.Length == before + 1);
      }

      // it can stop as well
      _answer = stops;
      await Reading(context, () => told.Count == 4);
      Assert.That(told, Is.All.EqualTo(happened));
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Stale));
    }

    [Test]
    public async Task AReplacementOfOneRejectedBeforeAnyFeaturesStartsAfresh([Values] ConnectionMode mode, [Values] Way way,
      [Values(ServerKey, ClientKey)] string key)
    {
      var config = Connect(mode, key, "rejects");
      var told = new ConcurrentQueue<Readyness>();
      config.Repository.ReadynessHandler += (sender, readyness) => told.Enqueue(readyness);
      var context = await Start(config);
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Failed));

      _answer = "again";
      Replace(config, mode, way);
      Assert.That((config.ConnectionFailed, config.Readyness), Is.EqualTo((false, Readyness.NotReady)));
      await Reading(context, () => config.Readyness == Readyness.Ready);
      Assert.That(context["pastry"].StringValue, Is.EqualTo("again " + Sent(config, "free")));
      Assert.That(told, Is.EqualTo(new[] {Readyness.Failed, Readyness.NotReady, Readyness.Ready}));
    }

    [Test]
    public async Task OneThatCannotBeMadeClearsNothing([Values(ServerKey, ClientKey)] string key,
      [Values("kwong", "")] string interval)
    {
      var config = Connect(ConnectionMode.PassivePolling, key);
      var context = await Start(config);
      _answer = "rejects";
      await Reading(context, () => config.ConnectionFailed);

      Assert.Catch(() => config.UsePassivePolling(TimeSpan.FromSeconds(-1)));
      Assert.That((config.ConnectionFailed, config.Readyness), Is.EqualTo((true, Readyness.Stale)));

      System.Environment.SetEnvironmentVariable("FEATUREHUB_CONNECT_INTERVAL", "kwong");
      try
      {
        config.UsePassivePolling();
        Assert.That((config.ConnectionFailed, config.Readyness), Is.EqualTo((true, Readyness.Stale)));
        Assert.Throws<FeatureHubConfigurationException>(() => _ = config.EdgeService);
        Assert.That((config.ConnectionFailed, config.Readyness), Is.EqualTo((true, Readyness.Stale)));
        System.Environment.SetEnvironmentVariable("FEATUREHUB_CONNECT_INTERVAL", "1s");
        _answer = "again";
        await Reading(context, () => config.Readyness == Readyness.Ready);
        Assert.That(config.ConnectionFailed, Is.False);
      }
      finally
      {
        System.Environment.SetEnvironmentVariable("FEATUREHUB_CONNECT_INTERVAL", null);
      }

      _answer = "rejects";
      await config.Close();
      ((FeatureHubRepository) config.Repository).MarkEnvironmentStale();
      config.UsePassivePolling(Interval);
      _ = config.EdgeService;
      Assert.That(config.EnvironmentStale, "nothing connects again once the configuration is closed");
    }

    // listeners-still-true
    [Test]
    public async Task AListenerIsOnlyToldWhatIsStillTrue([Values] ConnectionMode mode, [Values("rejects", "stale")] string stops,
      [Values] Way way, [Values("closes", "works", "stops again")] string then, [Values] bool readyness)
    {
      var config = Connect(mode, ServerKey);
      var context = await Start(config);
      var told = new ConcurrentQueue<ConnectionEvent>();
      var wrong = new ConcurrentQueue<Readyness>();
      var acted = 0;
      void Act()
      {
        if (Interlocked.Exchange(ref acted, 1) != 0) return;
        if (then == "closes") config.EdgeService.Close();
        else
        {
          if (then == "works") _answer = "again";
          Replace(config, mode, way);
          if (then == "stops again") return;
          // and its features arrive before the others are told
          Reading(context, () => config.Readyness == Readyness.Ready).Wait();
        }
      }

      config.Repository.ReadynessHandler += (sender, now) =>
      {
        if (readyness && now == Readyness.Stale) Act();
      };
      config.Repository.ReadynessHandler += (sender, now) =>
      {
        if (now != config.Readyness) wrong.Enqueue(now);
      };
      config.AddConnectionEventListener(_ =>
      {
        if (!readyness) Act();
      });
      config.AddConnectionEventListener(told.Enqueue);
      _answer = stops;
      await Reading(context, () => acted == 1);
      if (then == "stops again") await Reading(context, () => told.Count > 0);
      await Task.Delay(100);
      Assert.That((told.Count, wrong.Count), Is.EqualTo((then == "works" ? 0 : 1, 0)));
      Assert.That(config.Readyness, Is.EqualTo(then == "works" ? Readyness.Ready : Readyness.Stale));
    }

    // passive-read-as-a-request-ends
    [Test]
    public async Task AReadAsARequestEndsAsksNothing([Values(0, 60000)] int interval, [Values(ServerKey, ClientKey)] string key)
    {
      for (var i = 0; i < 20; i++)
      {
        Server.Handler = async r =>
        {
          await Task.Delay(2);
          await r.Answer(200, Environment(Feature(value: $"\"{r.Header("x-featurehub")}\"")));
        };
        var config = Config(key).UsePassivePolling(TimeSpan.FromMilliseconds(interval));
        var before = Server.Requests.Length;
        using var stop = new CancellationTokenSource();
        var context = config.NewContext().UserKey("ling").Attr("plan", "free");
        var starting = context.Build();
        var reading = Enumerable.Range(0, 2).Select(reader => Task.Run(() =>
        {
          while (!stop.IsCancellationRequested) _ = context["pastry"].StringValue;
        })).ToArray();
        await starting;
        await Eventually(() => config.Readyness == Readyness.Ready);
        await Task.Delay(5);
        Assert.That(Server.Requests.Length - before, Is.EqualTo(1));
        await context.Attr("plan", "paid").Build();
        await Task.Delay(5);
        stop.Cancel();
        await Task.WhenAll(reading);
        Assert.That(Server.Requests.Length - before, Is.EqualTo(key == ServerKey ? 2 : 1));
      }
    }
  }
}
