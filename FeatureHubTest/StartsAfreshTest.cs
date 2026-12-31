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
      await Reading(context, () => context["pastry"].StringValue == "again " + Sent(config, plan) && config.Readyness == Readyness.Ready);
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

    public enum Failure
    {
      Throws,
      Fails,
      FailsLater
    }

    // and fails at first
    private sealed class Failing : IEdgeService
    {
      private readonly Failure _how;
      private int _failures;
      private readonly Plain _plain;
      public readonly ConcurrentQueue<string> Calls = new ConcurrentQueue<string>();
      public Action BeforeFailing = () => { };

      public Failing(IFeatureRepositoryContext repository, Failure how, int failures)
      {
        _plain = new Plain(repository);
        _how = how;
        _failures = failures;
      }

      public bool ClientEvaluation => false;
      public bool IsRequiresReplacementOnHeaderChange => false;

      public Task Poll()
      {
        Calls.Enqueue("poll");
        return Task.CompletedTask;
      }

      public Task ContextChange(string newHeader)
      {
        Calls.Enqueue(newHeader);
        if (_failures-- <= 0) return _plain.ContextChange(newHeader);
        BeforeFailing();
        if (_how == Failure.Throws) throw new InvalidOperationException("no char-siu");
        return _how == Failure.Fails ? Task.FromException(new InvalidOperationException("no char-siu")) : Later();
      }

      private static async Task Later()
      {
        await Task.Delay(20);
        throw new InvalidOperationException("no char-siu");
      }

      public void Close()
      {
      }
    }

    // transport-context-again
    [Test]
    public async Task AConnectionOfYourOwnIsOnlyToldAgainByTheNextBuild([Values] Failure how, [Values("read", "init", "build", "flag")] string first,
      [Values] bool replaces)
    {
      const string free = "plan=free,userkey=ling";
      var config = Connect(ConnectionMode.PassivePolling, ServerKey);
      var context = config.NewContext().UserKey("ling").Attr("plan", "free");
      if (replaces) await context.Build();
      else if (first != "build") return; // nothing else has a context to tell the first connection
      var ling = OpenFeature.Model.EvaluationContext.Builder().SetTargetingKey("ling").Set("plan", "free").Build();
      var provider = new FeatureHubProvider(config);
      if (first == "flag") await provider.InitializeAsync(ling);
      var own = new Failing(config.Repository, how, 1);
      config.EdgeService = own;

      try
      {
        if (first == "init") await config.Init();
        else if (first == "build") await context.Build();
        else if (first == "flag") await provider.ResolveStringValueAsync("pastry", "x", ling);
        else _ = context["pastry"].StringValue;
        Assert.That(first, Is.EqualTo("read").Or.EqualTo("flag"), "the application is told");
      }
      catch (InvalidOperationException)
      {
      }

      await Task.Delay(60);
      for (var i = 0; i < 2; i++) _ = context["pastry"].StringValue;
      await config.Init();
      if (first == "flag") await provider.ResolveStringValueAsync("pastry", "x", ling);
      Assert.That(own.Calls.Where(c => c != "poll"), Is.EqualTo(new[] {free}));

      await context.Build();
      Assert.That(own.Calls.Where(c => c != "poll"), Is.EqualTo(new[] {free, free}));
      Assert.That(context["pastry"].StringValue, Is.EqualTo("own " + free));
      await context.Attr("plan", "paid").Build();
      Assert.That(own.Calls.Where(c => c != "poll"), Is.EqualTo(new[] {free, free, "plan=paid,userkey=ling"}));
      await provider.ShutdownAsync();
    }

    [Test]
    public async Task ReadsAtOnceTellAConnectionOfYourOwnTheUsersContextOnce()
    {
      var config = Connect(ConnectionMode.PassivePolling, ServerKey);
      var context = await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      for (var i = 0; i < 200; i++)
      {
        var own = new Plain(config.Repository);
        config.EdgeService = own;
        using var together = new Barrier(3);
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
          together.SignalAndWait();
          return context["pastry"].StringValue;
        })));
        Assert.That(own.Headers, Is.EqualTo(new[] {"plan=free,userkey=ling"}));
      }
    }

    // while the first attempt was failing the plan changed, or another connection replaced it
    [Test]
    public async Task AConnectionOfYourOwnIsNotToldAgainWhatIsNoLongerSo([Values] bool replaced)
    {
      var config = Connect(ConnectionMode.PassivePolling, ServerKey);
      var context = await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      var own = new Failing(config.Repository, Failure.FailsLater, 1);
      config.EdgeService = own;
      _ = context["pastry"].StringValue;
      var next = new Failing(config.Repository, Failure.Fails, 0);
      if (replaced) config.EdgeService = next;
      else await context.Attr("plan", "paid").Build();
      await Task.Delay(100);
      _ = context["pastry"].StringValue;
      _ = context["pastry"].StringValue;
      if (replaced) Assert.That((string.Join("|", own.Calls), string.Join("|", next.Calls)), Is.EqualTo(("plan=free,userkey=ling", "plan=free,userkey=ling|poll")));
      else Assert.That(own.Calls, Is.EqualTo(new[] {"plan=free,userkey=ling", "plan=paid,userkey=ling", "poll", "poll"}));
    }

    private static async Task WithConnectionsOfYourOwn(EdgeServiceSource source, Func<Task> test)
    {
      var provider = FeatureHubConfig.defaultEdgeProvider;
      FeatureHubConfig.defaultEdgeProvider = source;
      try
      {
        await test();
      }
      finally
      {
        FeatureHubConfig.defaultEdgeProvider = provider;
      }
    }

    // says what it is told to as it is being made
    private sealed class Made : IEdgeService
    {
      public readonly ConcurrentQueue<string> Calls = new ConcurrentQueue<string>();
      public Made(Action<Made> making = null) => making?.Invoke(this);
      public bool ClientEvaluation => false;
      public bool IsRequiresReplacementOnHeaderChange => false;
      public void Close() => Calls.Enqueue("close");

      public Task Poll()
      {
        Calls.Enqueue("poll");
        return Task.CompletedTask;
      }

      public Task ContextChange(string header)
      {
        Calls.Enqueue(header);
        return Task.CompletedTask;
      }
    }

    private static FeatureState AtOnce => new FeatureState("id-pastry", "pastry", false, 1, FeatureValueType.STRING, "at once");

    public enum Replacer
    {
      Given,
      GivenTheSame,
      SetToNull,
      Used
    }

    // replaced-while-being-made
    [Test]
    public async Task AConnectionReplacedAsItIsMadeIsClosed([Values] Replacer by, [Values] bool replacesOne, [Values] bool readyness)
    {
      var made = new ConcurrentQueue<Made>();
      EdgeFeatureHubConfig config = null;
      var rejects = false;
      Made given = null;
      await WithConnectionsOfYourOwn((r, c) =>
      {
        var one = new Made(m =>
        {
          made.Enqueue(m);
          if (!rejects) return;
          rejects = false;
          ((FeatureHubRepository) r).Notify(SSEResultState.Failure, null);
        });
        return one;
      }, async () =>
      {
        Connect(ConnectionMode.PassivePolling, ServerKey); // for what the server answers
        config = Track(new EdgeFeatureHubConfig(Server.Url, ServerKey));
        var context = config.NewContext().UserKey("ling").Attr("plan", "free");
        if (replacesOne) await context.Build();
        made.Clear();
        var replaced = 0;
        void Replace()
        {
          if (Interlocked.Exchange(ref replaced, 1) != 0) return;
          if (by == Replacer.Used) config.UsePassivePolling(TimeSpan.FromMinutes(1));
          else if (by == Replacer.SetToNull) config.EdgeService = null;
          else config.EdgeService = given = by == Replacer.Given ? new Made() : made.Single();
        }

        if (readyness) config.Repository.ReadynessHandler += (sender, now) =>
        {
          if (now == Readyness.Failed) Replace();
        };
        else config.AddConnectionEventListener(_ => Replace());
        rejects = true;
        if (replacesOne) config.EdgeService = null;
        await context.Build();

        Assert.That(replaced, Is.EqualTo(1));
        Assert.That(config.ConnectionFailed, Is.False);
        var older = made.First();
        if (by == Replacer.GivenTheSame) Assert.That((older.Calls.First(), older.Calls.Contains("close")), Is.EqualTo(("plan=free,userkey=ling", false)));
        else Assert.That(older.Calls, Is.EqualTo(new[] {"close"}));
        if (given != null) Assert.That(config.EdgeService, Is.SameAs(given));
        if (by == Replacer.Used)
        {
          Assert.That(config.EdgeService, Is.InstanceOf<EdgeClientPoll>());
          Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("works plan=free,userkey=ling"));
        }

        Assert.That(made.Count, Is.EqualTo(by == Replacer.SetToNull ? 2 : 1));
        if (by == Replacer.Used) return;
        var newest = (Made) config.EdgeService;
        _ = context["pastry"].StringValue;
        Assert.That(newest.Calls, Is.EqualTo(new[] {"plan=free,userkey=ling", "poll"}));
      });
    }

    [Test]
    public async Task AConnectionThatBringsFeaturesAndCannotBeMadeLeavesThemStale([Values] bool hadFeatures, [Values] bool contextsOwn)
    {
      var step = 0;
      IEdgeService Source(IFeatureRepositoryContext r, IFeatureHubConfig c)
      {
        var repository = (FeatureHubRepository) r;
        if (step == 1)
        {
          repository.UpdateFeatures(new[] {AtOnce});
          throw new InvalidOperationException("no char-siu");
        }

        if (step == 0 && hadFeatures) repository.UpdateFeatures(new[] {AtOnce});
        if (step == 0) repository.Notify(SSEResultState.Failure, null);
        return contextsOwn ? new StopsAtOnce(r, "") : (IEdgeService) new Made();
      }

      await WithConnectionsOfYourOwn(Source, async () =>
      {
        var config = Track(new EdgeFeatureHubConfig(Server.Url, ServerKey));
        var told = new ConcurrentQueue<ConnectionEvent>();
        config.AddConnectionEventListener(told.Enqueue);
        var context = config.NewContext(null, contextsOwn ? Source : (EdgeServiceSource) null).UserKey("ling").Attr("plan", "free");
        await context.Build();
        Assert.That((config.ConnectionFailed, config.Readyness), Is.EqualTo((true, hadFeatures ? Readyness.Stale : Readyness.Failed)));
        step = 1;
        if (!contextsOwn) config.EdgeService = null;
        Assert.ThrowsAsync<InvalidOperationException>(() => contextsOwn ? context.Attr("plan", "paid").Build() : config.Init());
        Assert.That((config.ConnectionFailed, config.Readyness, told.Count), Is.EqualTo((true, Readyness.Stale, 1)));
        Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("at once"));

        step = 2;
        if (contextsOwn) await context.Build();
        else await config.Init();
        Assert.That((config.ConnectionFailed, config.Readyness), Is.EqualTo((false, Readyness.Stale)));
      });
    }

    [Test]
    public async Task OneThatIsNotGivenAConnectionAsksOnce([Values("init", "build", "read", "provider")] string first, [Values] bool replacesOne)
    {
      var asked = 0;
      var gives = replacesOne;
      await WithConnectionsOfYourOwn((r, c) =>
      {
        if (gives) return new Made();
        Interlocked.Increment(ref asked);
        return null;
      }, async () =>
      {
        var config = Track(new EdgeFeatureHubConfig(Server.Url, first == "read" ? ClientKey : ServerKey));
        IClientContext context = null;
        if (replacesOne || first != "read") context = config.NewContext().UserKey("ling");
        if (replacesOne && first == "build") await context.Build();
        if (replacesOne)
        {
          _ = config.EdgeService;
          gives = false;
          config.EdgeService = null;
        }

        async Task Ask()
        {
          if (first == "init") await config.Init();
          else if (first == "build") await context.Build();
          else if (first == "read") _ = (context ?? config.NewContext())["pastry"].StringValue;
          else await new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(100)})
            .InitializeAsync(OpenFeature.Model.EvaluationContext.Empty);
        }

        var ex = Assert.CatchAsync(Ask);
        Assert.That(ex.Message, Does.Contain("no connection"));
        Assert.That(ex, first == "provider" ? Is.InstanceOf<OpenFeature.Error.ProviderFatalException>() : Is.InstanceOf<FeatureHubConfigurationException>());
        Assert.Catch(() => _ = config.EdgeService);
        await Task.Delay(50);
        Assert.That(asked, Is.EqualTo(1));

        gives = true;
        config.EdgeService = null;
        Assert.That(config.EdgeService, Is.InstanceOf<Made>());
      });
    }

    // connection_events.no_locks: what another thread does while a listener waits for it
    private static void OnAnotherThread(ConcurrentQueue<string> hung, Func<Task> does)
    {
      if (!Task.Run(does).Wait(TimeSpan.FromSeconds(4))) hung.Enqueue("it hung");
    }

    [Test]
    public async Task AListenerCanWaitForAnotherThread([Values] ConnectionMode mode, [Values("rejects", "stale", "features")] string on,
      [Values] bool replaces, [Values(ServerKey, ClientKey)] string key)
    {
      var config = Connect(mode, key);
      if (mode == ConnectionMode.PassivePolling) config.UsePassivePolling(TimeSpan.FromMinutes(1));
      var hung = new ConcurrentQueue<string>();
      var context = config.NewContext().UserKey("ling").Attr("plan", "free");
      var acted = 0;
      void Act()
      {
        if (Interlocked.Exchange(ref acted, 1) != 0) return;
        OnAnotherThread(hung, async () =>
        {
          _answer = "again";
          if (replaces) Replace(config, mode, Way.SetToNull);
          await context.Attr("plan", "paid").Build();
          _ = context["pastry"].StringValue;
          await config.Init();
        });
      }

      if (on == "features") config.Repository.ReadynessHandler += (sender, now) =>
      {
        if (now == Readyness.Ready) Act();
      };
      else config.AddConnectionEventListener(_ => Act());
      if (on != "features") _answer = on;
      if (key == ServerKey) await context.Build();
      else await config.Init();
      await Eventually(() => acted == 1);
      // with nothing to change, the next poll is a minute away
      if (replaces || on == "features" && (key == ServerKey || mode != ConnectionMode.PassivePolling)) await Reading(context, () => context["pastry"].StringValue == "again " + Sent(config, "paid"));
      Assert.That(hung, Is.Empty);
    }

    [Test]
    public async Task AListenerCanWaitForAnotherThreadAsAConnectionIsMade([Values("build", "init", "contexts own", "provider starts", "flag")] string by,
      [Values] bool fromAnotherThread)
    {
      var hung = new ConcurrentQueue<string>();
      var rejects = by != "flag";
      IEdgeService Source(IFeatureRepositoryContext r, IFeatureHubConfig c)
      {
        if (!rejects) return new Plain(r);
        rejects = false;
        if (fromAnotherThread) Task.Run(() => ((FeatureHubRepository) r).Notify(SSEResultState.Failure, null)).Wait();
        else ((FeatureHubRepository) r).Notify(SSEResultState.Failure, null);
        return new Plain(r);
      }

      await WithConnectionsOfYourOwn(Source, async () =>
      {
        var config = Track(new EdgeFeatureHubConfig(Server.Url, ServerKey));
        var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromSeconds(2)});
        OpenFeature.Model.EvaluationContext On(string plan) => OpenFeature.Model.EvaluationContext.Builder().SetTargetingKey("ling").Set("plan", plan).Build();
        var context = config.NewContext(null, by == "contexts own" ? Source : (EdgeServiceSource) null).UserKey("ling").Attr("plan", "free");
        if (by == "flag")
        {
          await provider.InitializeAsync(On("free"));
          rejects = true;
        }

        var acted = 0;
        config.AddConnectionEventListener(happened =>
        {
          if (Interlocked.Exchange(ref acted, 1) != 0) return;
          OnAnotherThread(hung, async () =>
          {
            if (by != "contexts own") config.EdgeService = new Plain(config.Repository);
            if (by.StartsWith("provider") || by == "flag") await provider.ResolveStringValueAsync("pastry", "x", On("paid"));
            else await context.Attr("plan", "paid").Build();
            _ = context["pastry"].StringValue;
          });
        });

        if (by == "init") await config.Init();
        else if (by == "provider starts")
        {
          try
          {
            await provider.InitializeAsync(On("free"));
          }
          catch (OpenFeature.Error.ProviderFatalException)
          {
            // it is said before the listener has replaced the connection
          }
        }
        else if (by == "flag")
        {
          config.EdgeService = null;
          await provider.ResolveStringValueAsync("pastry", "x", On("free"));
        }
        else await context.Build();

        await Eventually(() => acted == 1);
        if (by != "contexts own") await Eventually(() => !config.ConnectionFailed);
        await Task.Delay(50);
        Assert.That(hung, Is.Empty);
        await provider.ShutdownAsync();
      });
    }

    [Test]
    public async Task AListenerCanWaitForAFlagWhileAProviderChangesThePlan([Values] ConnectionMode mode, [Values(Readyness.Stale, Readyness.Ready)] Readyness on)
    {
      var config = Connect(mode, ServerKey);
      var hung = new ConcurrentQueue<string>();
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromSeconds(10)});
      OpenFeature.Model.EvaluationContext On(string plan) => OpenFeature.Model.EvaluationContext.Builder().SetTargetingKey("ling").Set("plan", plan).Build();
      await provider.InitializeAsync(On("free"));
      await Task.Delay(20);
      var acted = 0;
      config.Repository.ReadynessHandler += (sender, now) =>
      {
        if (now == on && Interlocked.Exchange(ref acted, 1) == 0) OnAnotherThread(hung, () => provider.ResolveStringValueAsync("pastry", "x", On("paid")));
      };
      Assert.That((await provider.ResolveStringValueAsync("pastry", "x", On("paid"))).Value, Is.EqualTo("works plan=paid,userkey=ling"));
      await Eventually(() => acted == 1);
      await Task.Delay(20);
      Assert.That(hung, Is.Empty);
      await provider.ShutdownAsync();
    }

    [Test]
    public async Task AListenerCanWaitForAnotherThreadAsAStoreLoads([Values] bool provided)
    {
      var config = Connect(ConnectionMode.PassivePolling, ClientKey).AddStore(new AtOnceStore());
      var hung = new ConcurrentQueue<string>();
      var acted = 0;
      config.Repository.ReadynessHandler += (sender, now) =>
      {
        if (Interlocked.Exchange(ref acted, 1) != 0) return;
        OnAnotherThread(hung, () =>
        {
          _ = config.EdgeService;
          return Task.CompletedTask;
        });
      };
      var provider = new FeatureHubProvider(config);
      if (provided) await provider.InitializeAsync(OpenFeature.Model.EvaluationContext.Empty);
      else await config.Init();
      Assert.That((acted, hung.Count), Is.EqualTo((1, 0)));
      await provider.ShutdownAsync();
    }

    private sealed class AtOnceStore : IFeatureStore
    {
      public bool Connected => true;

      public Task Attach(FeatureStoreTarget target)
      {
        target.Repository.UpdateFeatures(new[] {new FeatureState("id-pastry", "pastry", false, 0, FeatureValueType.STRING, "stored")}, "fwend");
        return Task.CompletedTask;
      }

      public Task Close() => Task.CompletedTask;
    }

    // transport-context-again: a store's features are not FeatureHub's answer
    [Test]
    public async Task TheSameContextIsAskedForAgainThoughAStoreHasFeatures([Values("passive", "active", "zero", "streaming", "own")] string how)
    {
      var up = false;
      Server.Handler = async r =>
      {
        if (!up) await r.Answer(503);
        else if (r.Header("Accept") != "text/event-stream") await r.Answer(200, Environment(Feature(value: "\"works\"")));
        else
        {
          await r.OpenStream();
          await r.Event("features", $"[{Feature(value: "\"works\"")}]");
          await r.Hold();
        }
      };
      var config = Config(ServerKey, new ConnectionOptions {ReconnectPolicy = Quickly()}).AddStore(new AtOnceStore());
      if (how == "streaming") config.UseStreaming();
      else if (how == "active") config.UseActivePolling(TimeSpan.FromMinutes(1));
      else config.UsePassivePolling(how == "zero" ? TimeSpan.Zero : TimeSpan.FromMinutes(1));
      var own = new Failing(config.Repository, Failure.Fails, 1);
      if (how == "own") config.EdgeService = own;
      await config.AttachStores();
      var context = config.NewContext().UserKey("ling").Attr("plan", "free");
      async Task Build()
      {
        try
        {
          await context.Build();
        }
        catch (InvalidOperationException) when (how == "own")
        {
        }
      }

      if (how == "streaming") _ = context.Build(); // which waits, as it goes on trying
      else await Build();
      if (how != "own") await Eventually(() => Server.Requests.Length >= 1);
      await Task.Delay(20);
      Assert.That((config.Readyness, context["pastry"].StringValue), Is.EqualTo((Readyness.Ready, "stored")));
      up = true;
      await Build();
      await Eventually(() => context["pastry"].StringValue == (how == "own" ? "own plan=free,userkey=ling" : "works"));
      if (how == "own" || how == "streaming") return;
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
      await Build();
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
    }

    // listeners-still-true: the first listener's replacement cannot be made
    [Test]
    public async Task ListenersAreStillToldIfTheReplacementCannotBeMade([Values("throws", "nothing", "setting")] string how,
      [Values] bool onAnotherThread, [Values] bool stale)
    {
      var gives = true;
      EdgeServiceSource source = (r, c) => gives ? (IEdgeService) new Made() : how == "throws" ? throw new InvalidOperationException("no char-siu") : null;
      try
      {
        await WithConnectionsOfYourOwn(source, async () =>
        {
          var config = Track(new EdgeFeatureHubConfig(Server.Url, ClientKey));
          await config.Init();
          var repository = (FeatureHubRepository) config.Repository;
          repository.UpdateFeatures(new[] {AtOnce});
          var told = new ConcurrentQueue<ConnectionEvent>();
          var ready = new ConcurrentQueue<Readyness>();
          config.AddConnectionEventListener(happened =>
          {
            gives = false;
            void Replace()
            {
              if (how == "setting")
              {
                System.Environment.SetEnvironmentVariable("FEATUREHUB_CONNECT_INTERVAL", "kwong");
                config.UsePassivePolling();
              }
              else config.EdgeService = null;

              Assert.Catch(() => _ = config.EdgeService);
            }

            if (onAnotherThread) Task.Run(Replace).Wait(TimeSpan.FromSeconds(5));
            else Replace();
          });
          config.AddConnectionEventListener(told.Enqueue);
          config.Repository.ReadynessHandler += (sender, now) => ready.Enqueue(now);
          if (stale) repository.MarkEnvironmentStale();
          else repository.Notify(SSEResultState.Failure, null);
          Assert.That((told.Count, config.ConnectionFailed, config.EnvironmentStale), Is.EqualTo((1, !stale, stale)));
          Assert.That(ready, Is.EqualTo(new[] {Readyness.Stale}));
        });
      }
      finally
      {
        System.Environment.SetEnvironmentVariable("FEATUREHUB_CONNECT_INTERVAL", null);
      }
    }

    // one that says so as it is being made
    private sealed class StopsAtOnce : IEdgeService
    {
      public StopsAtOnce(IFeatureRepositoryContext repository, string how)
      {
        var used = (FeatureHubRepository) repository;
        if (how.Contains("features")) used.UpdateFeatures(new[] {new FeatureState("id-pastry", "pastry", false, 1, FeatureValueType.STRING, "at once")});
        if (how.Contains("rejects")) used.Notify(SSEResultState.Failure, null);
        if (how.Contains("stale")) used.MarkEnvironmentStale();
      }

      public bool ClientEvaluation => false;
      public bool IsRequiresReplacementOnHeaderChange => true;
      public Task Poll() => Task.CompletedTask;
      public Task ContextChange(string newHeader) => Task.CompletedTask;

      public void Close()
      {
      }
    }

    [Test]
    public async Task WhatAConnectionSaysAsItIsMadeIsNotForgotten([Values] bool provided, [Values("rejects", "stale", "features", "features, stale")] string how,
      [Values] bool hadFeatures)
    {
      var provider = FeatureHubConfig.defaultEdgeProvider;
      var config = Track(new EdgeFeatureHubConfig(Server.Url, ServerKey));
      var repository = (FeatureHubRepository) config.Repository;
      var told = new ConcurrentQueue<ConnectionEvent>();
      config.AddConnectionEventListener(told.Enqueue);
      var says = hadFeatures ? "features, rejects" : "rejects";
      try
      {
        IClientContext context;
        if (provided)
        {
          FeatureHubConfig.defaultEdgeProvider = (r, c) => new StopsAtOnce(r, says);
          context = await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
        }
        else context = await config.NewContext(null, (r, c) => new StopsAtOnce(r, says)).UserKey("ling").Attr("plan", "free").Build();

        Assert.That((config.ConnectionFailed, config.Readyness), Is.EqualTo((true, hadFeatures ? Readyness.Stale : Readyness.Failed)));
        says = how;
        if (provided)
        {
          // its own settings are not these
          System.Environment.SetEnvironmentVariable("FEATUREHUB_CONNECT_INTERVAL", "kwong");
          config.EdgeService = null;
          _ = config.EdgeService;
        }
        else await context.Attr("plan", "paid").Build();

        Assert.That((config.ConnectionFailed, config.EnvironmentStale), Is.EqualTo((how == "rejects", how.Contains("stale"))));
        Assert.That(config.Readyness, Is.EqualTo(how == "features" ? Readyness.Ready
          : how == "features, stale" || hadFeatures ? Readyness.Stale
          : how == "rejects" ? Readyness.Failed : Readyness.NotReady));
        Assert.That(told.Count, Is.EqualTo(how == "features" ? 1 : 2));
      }
      finally
      {
        System.Environment.SetEnvironmentVariable("FEATUREHUB_CONNECT_INTERVAL", null);
        FeatureHubConfig.defaultEdgeProvider = provider;
      }
    }

    // a listener that is told that it is NotReady replaces the connection once more
    [Test]
    public async Task AConnectionReplacedAgainAsItIsMadeIsNotUsed([Values("init", "build", "read")] string then, [Values] ConnectionMode mode, [Values] bool given)
    {
      var config = Connect(mode, ServerKey, "rejects");
      var context = await Start(config);
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Failed));

      var replaced = 0;
      config.Repository.ReadynessHandler += (sender, now) =>
      {
        if (now == Readyness.NotReady && Interlocked.Exchange(ref replaced, 1) == 0) Replace(config, mode, given ? Way.Given : Way.SetToNull);
      };
      _answer = "again";
      // it cannot be made, so nothing is told, until the settings are corrected
      const string timeouts = "FEATUREHUB_POLLING_REQ_TIMEOUT", streams = "FEATUREHUB_SSE_READ_TIMEOUT";
      System.Environment.SetEnvironmentVariable(timeouts, "kwong");
      System.Environment.SetEnvironmentVariable(streams, "kwong");
      config.EdgeService = null;
      System.Environment.SetEnvironmentVariable(timeouts, null);
      System.Environment.SetEnvironmentVariable(streams, null);
      var plan = "free";
      if (then == "init") await config.Init().WaitAsync(TimeSpan.FromSeconds(5));
      if (then == "read") _ = context["pastry"].StringValue;
      if (then == "build") plan = "paid";
      if (then == "build") await context.Attr("plan", "paid").Build();

      // with nothing else to ask for them
      await Eventually(() => config.Readyness == Readyness.Ready);
      Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("again " + Sent(config, plan)));
      Assert.That(replaced, Is.EqualTo(1));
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
