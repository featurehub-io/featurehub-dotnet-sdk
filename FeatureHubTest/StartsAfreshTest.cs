using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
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

    [Test]
    public async Task OneWithATimeoutThatIsNotValidClearsNothing([Values(ServerKey, ClientKey)] string key, [Values] bool hadFeatures,
      [Values("FEATUREHUB_POLLING_REQ_TIMEOUT", "FEATUREHUB_SSE_CONNECT_TIMEOUT", "FEATUREHUB_SSE_READ_TIMEOUT")] string name)
    {
      var polls = name.Contains("POLLING");
      var mode = polls ? ConnectionMode.PassivePolling : ConnectionMode.Streaming;
      var config = Connect(polls ? ConnectionMode.Streaming : ConnectionMode.PassivePolling, key, hadFeatures ? "works" : "rejects");
      var context = await Start(config);
      _answer = "rejects";
      await Reading(context, () => config.ConnectionFailed);
      var readyness = hadFeatures ? Readyness.Stale : Readyness.Failed;

      System.Environment.SetEnvironmentVariable(name, "kwong");
      try
      {
        Use(config, mode);
        Assert.That((config.ConnectionFailed, config.Readyness), Is.EqualTo((true, readyness)));
        Assert.Throws<FeatureHubConfigurationException>(() => _ = config.EdgeService);
        Assert.That((config.ConnectionFailed, config.Readyness), Is.EqualTo((true, readyness)));

        // one set in the options is used instead
        config.Options.PollingRequestTimeout = config.Options.StreamConnectTimeout = TimeSpan.FromSeconds(30);
        config.Options.StreamReadTimeout = TimeSpan.FromMinutes(6);
        _answer = "again";
        Use(config, mode);
        Assert.That(config.ConnectionFailed, Is.False);
        await Reading(context, () => config.Readyness == Readyness.Ready);
      }
      finally
      {
        System.Environment.SetEnvironmentVariable(name, null);
      }
    }

    // repository.readiness: any full set makes it Ready, if the connection there is now has not stopped
    [Test]
    public async Task AStoresFeaturesAlsoEndIt()
    {
      var config = Connect(ConnectionMode.PassivePolling, ClientKey);
      var context = await Start(config);
      _answer = "rejects";
      await Reading(context, () => config.ConnectionFailed);
      var repository = (FeatureHubRepository) config.Repository;
      var newer = new FeatureState(repository.HeldFeatures().Single().Id, "pastry", false, 2, FeatureValueType.STRING, "mango");
      repository.UpdateFeatures(new[] {newer}, "fwend");
      Assert.That((config.Readyness, repository["pastry"].StringValue), Is.EqualTo((Readyness.Stale, "mango")));

      Server.Handler = r => r.Hold();
      Use(config, ConnectionMode.PassivePolling);
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Stale));
      repository.UpdateFeatures(new[] {newer}, "fwend");
      Assert.That((config.Readyness, repository["pastry"].StringValue), Is.EqualTo((Readyness.Ready, "mango")));
    }

    // the versions of one plan's features say nothing of another's
    [Test]
    public async Task FeaturesOfAPlanChangedWhileStoppedAreUsedWhateverTheirVersions([Values] ConnectionMode mode,
      [Values("rejects", "stale")] string stops, [Values] Way way, [Values] bool closedFirst, [Values] bool andBack)
    {
      var config = Connect(mode, ServerKey);
      var context = await Start(config);
      _answer = stops;
      await Reading(context, () => config.ConnectionFailed || config.EnvironmentStale);
      if (closedFirst) config.EdgeService.Close();
      await context.Attr("plan", "paid").Build();
      if (andBack) await context.Attr("plan", "free").Build();

      Server.Handler = async r =>
      {
        var feature = Feature(value: $"\"lower {r.Header("x-featurehub")}\"", version: 0);
        if (r.Header("Accept") != "text/event-stream")
        {
          await r.Answer(200, Environment(feature));
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{feature}]");
        await r.Hold();
      };
      Replace(config, mode, way);
      await Reading(context, () => config.Readyness == Readyness.Ready);
      Assert.That(context["pastry"].StringValue, Is.EqualTo("lower " + Sent(config, andBack ? "free" : "paid")));
    }

    private sealed class Reusable : IEdgeService
    {
      private readonly Func<IEdgeService> _make;
      private IEdgeService _edge;
      public int Closed;
      public Reusable(Func<IEdgeService> make) => _make = make;
      private IEdgeService Edge => _edge ??= _make();
      public Task ContextChange(string newHeader) => Edge.ContextChange(newHeader);
      public bool ClientEvaluation => true;
      public bool IsRequiresReplacementOnHeaderChange => false;
      public Task Poll() => Edge.Poll();

      public void Close()
      {
        Closed++;
        _edge?.Close();
        _edge = null;
      }
    }

    // an application's own connection can be the same object each time
    [Test]
    public async Task AConnectionOfYourOwnCanBeUsedAgain([Values] bool provided, [Values] bool stops, [Values(ServerKey, ClientKey)] string key)
    {
      var config = Connect(ConnectionMode.PassivePolling, key);
      var own = new Reusable(() => new EdgeClientPoll(config.Repository, config, false, Interval));
      var provider = FeatureHubConfig.defaultEdgeProvider;
      try
      {
        if (provided)
        {
          FeatureHubConfig.defaultEdgeProvider = (repository, c) => own;
          config = Config(key);
        }
        else config.EdgeService = own;

        var context = await Start(config);
        for (var i = 1; i < 4; i++)
        {
          _answer = "rejects";
          if (stops) await Reading(context, () => config.ConnectionFailed);
          _answer = "again " + i;
          config.EdgeService = null;
          if (!provided) config.EdgeService = own;
          await Reading(context, () => context["pastry"].StringValue.StartsWith(_answer));
          Assert.That((config.Readyness, own.Closed), Is.EqualTo((Readyness.Ready, i)));
        }
      }
      finally
      {
        FeatureHubConfig.defaultEdgeProvider = provider;
      }
    }

    // as the README says to write one
    private sealed class Plain : IEdgeService
    {
      private readonly IFeatureRepositoryContext _repository;
      public readonly ConcurrentQueue<string> Headers = new ConcurrentQueue<string>();
      public Plain(IFeatureRepositoryContext repository) => _repository = repository;
      public bool ClientEvaluation => false;
      public bool IsRequiresReplacementOnHeaderChange => false;
      public Task Poll() => Task.CompletedTask;

      public Task ContextChange(string newHeader)
      {
        Headers.Enqueue(newHeader);
        ((FeatureHubRepository) _repository).ForContext(newHeader).UpdateFeatures(new[] {new FeatureState("id-pastry", "pastry", false, 1, FeatureValueType.STRING, "own " + newHeader)});
        return Task.CompletedTask;
      }

      public void Close()
      {
      }
    }

    public enum Own
    {
      Plain,
      Wraps,
      Sdk
    }

    // the repository has the one user's context by the time the next connection is made, whatever connected before
    [Test]
    public async Task AConnectionAfterOneOfYourOwnHasTheUsersContext([Values(Own.Plain, Own.Wraps)] Own first,
      [Values(Own.Wraps, Own.Sdk)] Own next, [Values] ConnectionMode mode, [Values] bool stops, [Values] bool changesPlan, [Values] bool closedFirst)
    {
      var config = Connect(mode, ServerKey);
      IEdgeService Make() => mode == ConnectionMode.Streaming ? (IEdgeService) new EventServiceListener(config.Repository, config)
        : new EdgeClientPoll(config.Repository, config, mode == ConnectionMode.ActivePolling, Interval);
      IEdgeService own = first == Own.Plain ? (IEdgeService) new Plain(config.Repository) : new Reusable(Make);
      config.EdgeService = own;
      var context = await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      Assert.That(context["pastry"].StringValue, Does.EndWith(Sent(config, "free")));

      if (stops) ((FeatureHubRepository) config.Repository).MarkEnvironmentStale();
      if (closedFirst) own.Close();
      if (changesPlan) await context.Attr("plan", "paid").Build();
      own.Close();
      var plan = changesPlan ? "paid" : "free";
      var before = Server.Requests.Length;
      _answer = "again";
      if (next == Own.Sdk) Use(config, mode);
      else config.EdgeService = new Reusable(Make);

      // only a flag is read: the user's context is not built again
      await Reading(context, () => context["pastry"].StringValue == "again " + Sent(config, plan));
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
      Assert.That(Server.Requests.Skip(before).First().Header("x-featurehub"), Is.EqualTo(Sent(config, plan)));
    }

    // it has no other way to know the one user's context, and nothing builds that again
    [Test]
    public async Task AConnectionOfYourOwnThatReplacesAnotherIsToldTheUsersContext([Values] Own first, [Values] bool provided,
      [Values] bool stops, [Values] bool changesPlan, [Values("read", "init", "builds")] string then)
    {
      var config = Connect(ConnectionMode.PassivePolling, ServerKey);
      if (first == Own.Plain) config.EdgeService = new Plain(config.Repository);
      if (first == Own.Wraps) config.EdgeService = new Reusable(() => new EdgeClientPoll(config.Repository, config, false, Interval));
      var context = await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      if (stops) ((FeatureHubRepository) config.Repository).MarkEnvironmentStale();
      if (changesPlan) await context.Attr("plan", "paid").Build();

      var own = new Plain(config.Repository);
      config.EdgeService = own;
      Assert.That(own.Headers, Is.Empty, "it connects when it is needed");
      var expected = new List<string> {Sent(config, changesPlan ? "paid" : "free")};
      if (then == "init") await config.Init();
      if (then == "builds")
      {
        await context.Attr("plan", "uni").Build();
        expected = new List<string> {"plan=uni,userkey=ling"};
      }

      for (var i = 0; i < 3; i++) _ = context["pastry"].StringValue;
      Assert.That(own.Headers, Is.EqualTo(expected));
      Assert.That((config.Readyness, context["pastry"].StringValue), Is.EqualTo((Readyness.Ready, "own " + expected[0])));

      if (!provided) return;

      // and so is one that is made by an edge provider of your own
      var made = new ConcurrentQueue<Plain>();
      var provider = FeatureHubConfig.defaultEdgeProvider;
      try
      {
        FeatureHubConfig.defaultEdgeProvider = (repository, c) =>
        {
          var plain = new Plain(repository);
          made.Enqueue(plain);
          return plain;
        };
        var other = Config(ServerKey);
        var orm = await other.NewContext().UserKey("orm").Attr("plan", "free").Build();
        other.EdgeService = null;
        _ = orm["pastry"].StringValue;
        Assert.That(made.Select(m => string.Join("|", m.Headers)), Is.EqualTo(new[] {"plan=free,userkey=orm", "plan=free,userkey=orm"}));
      }
      finally
      {
        FeatureHubConfig.defaultEdgeProvider = provider;
      }
    }

    // the user the configuration already has goes on with the context they built
    [Test]
    public async Task AProviderStartedLaterTellsAConnectionOfYourOwnTheUsersContext()
    {
      var config = Connect(ConnectionMode.PassivePolling, ServerKey);
      await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      var own = new Plain(config.Repository);
      config.EdgeService = own;
      var provider = new FeatureHubProvider(config);
      await provider.InitializeAsync(OpenFeature.Model.EvaluationContext.Empty);
      Assert.That(own.Headers, Is.EqualTo(new[] {"plan=free,userkey=ling"}));
      await provider.ShutdownAsync();
    }

    [Test]
    public async Task AProviderTellsAConnectionOfYourOwnTheUsersContext([Values] bool stops)
    {
      var config = Connect(ConnectionMode.PassivePolling, ServerKey);
      var provider = new FeatureHubProvider(config);
      var ling = OpenFeature.Model.EvaluationContext.Builder().SetTargetingKey("ling").Set("plan", "free").Build();
      await provider.InitializeAsync(ling);
      if (stops) ((FeatureHubRepository) config.Repository).MarkEnvironmentStale();
      var own = new Plain(config.Repository);
      config.EdgeService = own;
      for (var i = 0; i < 3; i++)
      {
        Assert.That((await provider.ResolveStringValueAsync("pastry", "x", ling)).Value, Is.EqualTo("own plan=free,userkey=ling"));
      }

      Assert.That(own.Headers, Is.EqualTo(new[] {"plan=free,userkey=ling"}));
      await provider.ShutdownAsync();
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
