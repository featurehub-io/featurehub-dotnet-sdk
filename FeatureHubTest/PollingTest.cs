using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using NUnit.Framework;

namespace FeatureHubTest
{
  class PollingTest : ServerTest
  {
    private static TimeSpan Ms(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);

    // one user, whose application changes how it connects while an answer is on its way
    [Test]
    public async Task ALateAnswerToAReplacedConnectionIsIgnored()
    {
      var late = new TaskCompletionSource<bool>();
      Server.Handler = async r =>
      {
        if (r.Number == 1)
        {
          await late.Task;
          await r.Answer(200, Environment(Feature("ling") + "," + Feature("orm")));
          return;
        }

        await r.Answer(200, Environment(Feature("ling", version: 2)));
      };
      var config = Config(ServerKey).UsePassivePolling(TimeSpan.FromMinutes(1));
      var building = config.NewContext().UserKey("ling").Build();
      await Eventually(() => Server.Requests.Length == 1);

      config.UsePassivePolling(TimeSpan.FromMinutes(2));
      await config.NewContext().UserKey("ling").Build();
      Assert.That(config.Repository.Exists("ling"));
      late.SetResult(true);
      await Task.Delay(200);
      Assert.That(config.Repository.Exists("orm"), Is.False);
      Assert.That(await Task.WhenAny(building, Task.Delay(5000)), Is.SameAs(building));
    }

    // replaced-connection
    [Test]
    public async Task NothingFromAReplacedConnectionCounts([Values(200, 403, 236)] int status, [Values] bool isFirst,
      [Values] bool toStreaming, [Values(ServerKey, ClientKey)] string key)
    {
      var old = new TaskCompletionSource<bool>();
      var next = new TaskCompletionSource<bool>();
      Server.Handler = async r =>
      {
        if (r.Number == 1)
        {
          await old.Task;
          await r.Answer(status, status == 403 ? "" : Environment(Feature("pastry", "\"old\"", 9)));
          return;
        }

        await next.Task;
        if (!toStreaming)
        {
          await r.Answer(200, Environment(Feature()));
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature()}]");
        await r.Hold();
      };
      var config = Config(key).UsePassivePolling(TimeSpan.FromMinutes(1));
      var events = new System.Collections.Concurrent.ConcurrentQueue<ConnectionEvent>();
      config.AddConnectionEventListener(events.Enqueue);
      var context = config.NewContext().UserKey("ling");
      var building = key == ServerKey ? context.Build() : config.Init();
      await Eventually(() => Server.Requests.Length == 1);

      if (toStreaming) config.UseStreaming();
      else config.UseActivePolling(TimeSpan.FromMinutes(1));
      var connecting = key == ServerKey ? config.NewContext().UserKey("ling").Build() : config.Init();
      await Eventually(() => Server.Requests.Length == 2);
      if (isFirst)
      {
        old.SetResult(true);
        await Task.Delay(50);
        Assert.That(config.Readyness, Is.EqualTo(Readyness.NotReady));
      }

      next.SetResult(true);
      await connecting;
      old.TrySetResult(true);
      await Task.Delay(50);
      Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("tofu"));
      Assert.That((config.Readyness, events.Count), Is.EqualTo((Readyness.Ready, 0)));
      await building;
    }

    // it can be replaced after the answer has been read, and before it is used
    [Test]
    public void AReplacedConnectionsReceiverIgnoresEverything([Values("userkey=ling", null)] string header)
    {
      var repository = new FeatureHubRepository();
      using var replaced = new CancellationTokenSource();
      var receiver = new FeatureReceiver(repository, header, replaced.Token);
      var ling = SpecVectorsTest.State("ling", 1);
      Assert.That(receiver.UpdateFeatures(new[] {ling}));
      replaced.Cancel();
      Assert.That(receiver.UpdateFeatures(new[] {SpecVectorsTest.State("orm", 9)}), Is.False);
      Assert.That(receiver.UpdateFeature(SpecVectorsTest.State("ling", 9)), Is.False);
      Assert.That(receiver.DeleteFeature(ling), Is.False);
      Assert.That(receiver.Notify(SSEResultState.Failure, null), Is.False);
      Assert.That(receiver.MarkEnvironmentStale(), Is.False);
      Assert.That(repository.HeldFeatures().Select(f => (f.Id, f.VarVersion)), Is.EqualTo(new[] {("ling", 1L)}));
      Assert.That((repository.Readyness, repository.ConnectionFailed, repository.EnvironmentStale),
        Is.EqualTo((Readyness.Ready, false, false)));
    }

    // a stream can have an event on its way when it is replaced
    [Test]
    public async Task NothingFromAReplacedStreamCounts()
    {
      FakeRequest stream = null;
      Server.Handler = async r =>
      {
        if (r.Number > 1)
        {
          await r.Answer(200, Environment(Feature()));
          return;
        }

        await r.OpenStream();
        stream = r;
        await r.Hold();
      };
      var config = Config(ServerKey).UseStreaming();
      var context = config.NewContext().UserKey("ling");
      var building = context.Build();
      await Eventually(() => stream != null);
      config.UsePassivePolling(TimeSpan.FromMinutes(1));
      await building;
      Assert.That(context["pastry"].StringValue, Is.EqualTo("tofu"), "it waits for the connection there is now");
    }

    // The same user goes on with the context there was, in whatever way it now connects
    [Test]
    public async Task AContextUsesTheConnectionThatReplacedItsOwn([Values] bool changesPlan, [Values] bool toStreaming,
      [Values] bool provider)
    {
      Server.Handler = async r =>
      {
        var feature = Feature("pastry", $"\"{r.Number} {r.Header("x-featurehub")}\"");
        if (r.Number == 1 || !toStreaming)
        {
          await r.Answer(200, Environment(feature));
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{feature}]");
        await r.Hold();
      };
      var config = Config(ServerKey).UsePassivePolling(TimeSpan.FromMinutes(1));
      var plan = changesPlan ? "paid" : "free";
      if (provider)
      {
        OpenFeature.Model.EvaluationContext On(string p) =>
          OpenFeature.Model.EvaluationContext.Builder().SetTargetingKey("ling").Set("plan", p).Build();
        var openFeature = new FeatureHubProvider(config);
        await openFeature.InitializeAsync(On("free"));
        if (toStreaming) config.UseStreaming();
        else config.UseActivePolling(TimeSpan.FromMinutes(1));
        await openFeature.ResolveStringValueAsync("pastry", "x", On(plan));
        await Eventually(() => config.Repository["pastry"].StringValue == $"2 plan={plan},userkey=ling", "new features");
        await openFeature.ShutdownAsync();
      }
      else
      {
        var context = await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
        if (toStreaming) config.UseStreaming();
        else config.UseActivePolling(TimeSpan.FromMinutes(1));
        if (changesPlan) await context.Attr("plan", "paid").Build();
        _ = context["pastry"].StringValue;
        await Eventually(() => context["pastry"].StringValue == $"2 plan={plan},userkey=ling", "new features");
      }

      Assert.That(Server.Requests.Length, Is.EqualTo(2));
    }

    // replaced-connection-carries-on
    [Test]
    public async Task ContextsAndProvidersCarryOnWithTheNewConnection([Values("read", "change", "change between", "read, with a client-evaluated key")] string then,
      [Values] bool provider, [Values] bool setToNull, [Values] bool closed)
    {
      var key = then.EndsWith("client-evaluated key") ? ClientKey : ServerKey;
      Server.Handler = r => r.Answer(200, Environment(Feature("pastry", $"\"{r.Number} {r.Header("x-featurehub")}\"")));
      var interval = Ms(300);
      var config = Config(key).UsePassivePolling(interval);
      OpenFeature.Model.EvaluationContext On(string plan) =>
        OpenFeature.Model.EvaluationContext.Builder().SetTargetingKey("ling").Set("plan", plan).Build();
      FeatureHubProvider openFeature = null;
      IClientContext context = null;
      if (provider)
      {
        openFeature = new FeatureHubProvider(config);
        await openFeature.InitializeAsync(On("free"));
      }
      else
      {
        if (key == ClientKey) await config.Init();
        context = await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      }

      async Task<string> Read(string plan) => provider
        ? (await openFeature.ResolveStringValueAsync("pastry", "x", On(plan))).Value
        : context["pastry"].StringValue;
      string Answer(int number, string plan) => $"{number} {(key == ServerKey ? $"plan={plan},userkey=ling" : "")}";
      Assert.That(await Read("free"), Is.EqualTo(Answer(1, "free")));

      if (closed) config.EdgeService.Close();
      if (setToNull) config.EdgeService = null;
      else config.UsePassivePolling(interval);
      var now = then == "change between" ? "paid" : "free";
      if (then == "change between" && !provider) await context.Attr("plan", "paid").Build();
      await Read(now);
      await Eventually(() => config.Repository["pastry"].StringValue == Answer(2, now), "the new one's features");
      Assert.That(await Read(now), Is.EqualTo(Answer(2, now)));

      if (then == "change")
      {
        now = "paid";
        if (!provider) await context.Attr("plan", "paid").Build();
      }
      else
      {
        await Task.Delay(interval + Ms(50));
      }

      await Read(now);
      await Eventually(() => config.Repository["pastry"].StringValue == Answer(3, now), "one more request");
      Assert.That(await Read(now), Is.EqualTo(Answer(3, now)));
      Assert.That(Server.Requests.Length, Is.EqualTo(3));
      if (key == ServerKey)
      {
        foreach (var r in Server.Requests) Assert.That(r.Url, Does.Contain("contextSha=" + ContextHeader.ContextSha(r.Header("x-featurehub"))));
      }

      if (provider) await openFeature.ShutdownAsync();
    }

    // replaced-connection-carries-on: the features held are the last plan's
    [Test]
    public async Task ItIsStaleIfTheNewConnectionCannotGetAPlanChangedMeanwhile([Values] bool provider, [Values] bool setToNull,
      [Values] ConnectionMode to)
    {
      Server.Handler = r => r.Answer(200, Environment(Feature("pastry", "\"tofu\"")));
      var config = Config(ServerKey).UsePassivePolling(TimeSpan.FromMinutes(1));
      OpenFeature.Model.EvaluationContext On(string plan) =>
        OpenFeature.Model.EvaluationContext.Builder().SetTargetingKey("ling").Set("plan", plan).Build();
      var context = await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      var openFeature = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = Ms(200)});
      if (provider) await openFeature.InitializeAsync(On("free"));
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));

      Server.Handler = r => r.Answer(503);
      config.EdgeService.Close();
      if (!provider) await context.Attr("plan", "paid").Build();
      if (setToNull) config.EdgeService = null;
      if (to == ConnectionMode.Streaming) config.UseStreaming();
      else if (to == ConnectionMode.ActivePolling) config.UseActivePolling(TimeSpan.FromMinutes(1));
      else config.UsePassivePolling(TimeSpan.FromMinutes(1));
      var before = Server.Requests.Length;
      if (provider)
      {
        var read = await openFeature.ResolveStringValueAsync("pastry", "x", On("paid"));
        Assert.That((read.Value, read.ErrorType), Is.EqualTo(("x", OpenFeature.Constant.ErrorType.ProviderNotReady)));
      }
      else
      {
        _ = config.EdgeService.Poll();
      }

      await Eventually(() => Server.Requests.Length > before);
      await Task.Delay(50);
      Assert.That(Server.Requests[before].Header("x-featurehub"), Is.EqualTo("plan=paid,userkey=ling"));
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Stale));
      if (provider) await openFeature.ShutdownAsync();
    }

    // already_running, for an SDK used directly, as the README says
    [Test]
    public async Task InitAgainAsksOnlyWhenPollingPassivelyAndTheIntervalHasPassed([Values(ClientKey, ServerKey)] string key,
      [Values("passive", "passive, once only", "active")] string how, [Values] bool passed)
    {
      Server.Handler = r => r.Answer(200, Environment(Feature()));
      var interval = passed ? Ms(200) : TimeSpan.FromMinutes(1);
      var config = Config(key);
      if (how == "active") config.UseActivePolling(TimeSpan.FromMinutes(1));
      else config.UsePassivePolling(how == "passive" ? interval : TimeSpan.Zero);
      if (key == ClientKey) await config.Init();
      await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      await Task.Delay(250);
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
      await config.Init();
      await Task.Delay(50);
      Assert.That(Server.Requests.Length, Is.EqualTo(how == "passive" && passed ? 2 : 1));
      Assert.That(Server.Requests.Last().Header("x-featurehub"), Is.EqualTo(key == ServerKey ? "plan=free,userkey=ling" : null));
    }

    // replaced_connection.what_reconnects, as the README says
    [Test]
    public async Task ReadingAFlagConnectsAfterAReplacementButNotAfterAClose([Values] ConnectionMode mode,
      [Values(ClientKey, ServerKey)] string key, [Values] bool provider)
    {
      Server.Handler = async r =>
      {
        if (r.Header("Accept") != "text/event-stream")
        {
          await r.Answer(200, Environment(Feature()));
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature()}]");
        await r.Hold();
      };
      var config = Config(key);
      if (mode == ConnectionMode.Streaming) config.UseStreaming();
      else if (mode == ConnectionMode.ActivePolling) config.UseActivePolling(Ms(50));
      else config.UsePassivePolling(Ms(50));
      var user = OpenFeature.Model.EvaluationContext.Builder().SetTargetingKey("ling").Build();
      var openFeature = new FeatureHubProvider(config);
      IClientContext context = null;
      if (provider)
      {
        await openFeature.InitializeAsync(user);
      }
      else
      {
        if (key == ClientKey) await config.Init();
        context = await config.NewContext().UserKey("ling").Build();
      }

      async Task Read() => Assert.That(provider
        ? (await openFeature.ResolveStringValueAsync("pastry", "x", user)).Value
        : context["pastry"].StringValue, Is.EqualTo("tofu"));

      config.EdgeService.Close();
      await Task.Delay(100);
      var before = Server.Requests.Length;
      await Read();
      await Task.Delay(100);
      Assert.That(Server.Requests.Length, Is.EqualTo(before), "it stays closed");

      config.EdgeService = null;
      await Task.Delay(100);
      Assert.That(Server.Requests.Length, Is.EqualTo(before), "nothing has needed it");
      await Read();
      await Eventually(() => Server.Requests.Length > before, "a read connects");

      if (provider) await openFeature.ShutdownAsync();
      await config.Close();
    }

    // early-context-features: changing the context and marking it as Stale are one step, so no read comes between them
    [Test]
    public async Task ReadsDuringAChangeDoNotAskTwice([Values] bool replaced)
    {
      Server.Handler = r => r.Answer(200, Environment(Feature("pastry", $"\"{r.Header("x-featurehub")}\"")));
      var config = Config(ServerKey).UsePassivePolling(TimeSpan.FromMinutes(1));
      var context = await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      using var stop = new CancellationTokenSource();
      var reading = Enumerable.Range(0, 4).Select(reader => Task.Run(() =>
      {
        while (!stop.IsCancellationRequested) _ = context["pastry"].StringValue;
      })).ToArray();
      for (var i = 0; i < 100; i++)
      {
        if (replaced)
        {
          // so that a read is what makes the first request
          config.EdgeService = null;
        }

        await context.Attr("plan", "paid" + i).Build().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo($"plan=paid{i},userkey=ling"));
        Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
        // before it is replaced again, as the next connection's first request can be for this context too
        Assert.That(Server.Requests.Count(r => r.Header("x-featurehub") == $"plan=paid{i},userkey=ling"), Is.EqualTo(1), "" + i);
      }

      stop.Cancel();
      await Task.WhenAll(reading);
    }

    // the same, made to happen: a read asks a new connection, and is answered, before the change reaches it
    [Test]
    public async Task AnAnswerBeforeTheChangeReachesTheConnectionCounts()
    {
      Server.Handler = r => r.Answer(200, Environment(Feature("pastry", $"\"{r.Header("x-featurehub")}\"")));
      var config = Config(ServerKey).UsePassivePolling(TimeSpan.FromMinutes(1));
      var context = await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      config.EdgeService = null;
      ((FeatureHubRepository) config.Repository).ContextChanging("plan=paid,userkey=ling");
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Stale), "one step");
      _ = context["pastry"].StringValue;
      await Eventually(() => config.Readyness == Readyness.Ready);
      await context.Attr("plan", "paid").Build().WaitAsync(TimeSpan.FromSeconds(5));
      Assert.That((context["pastry"].StringValue, config.Readyness), Is.EqualTo(("plan=paid,userkey=ling", Readyness.Ready)));
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
    }

    // replaced-connection, where the application closes it and has the configuration make another
    [Test]
    public async Task NothingFromAConnectionSetToNullCounts([Values(200, 403, 236)] int status, [Values] bool closed)
    {
      var old = new TaskCompletionSource<bool>();
      Server.Handler = async r =>
      {
        if (r.Number == 1) await old.Task;
        await (r.Number == 1
          ? r.Answer(status, status == 403 ? "" : Environment(Feature("pastry", "\"old\"", 9)))
          : r.Answer(200, Environment(Feature())));
      };
      var config = Config(ServerKey).UsePassivePolling(TimeSpan.FromMinutes(1));
      var building = config.NewContext().UserKey("ling").Build();
      await Eventually(() => Server.Requests.Length == 1);
      if (closed) config.EdgeService.Close();
      config.EdgeService = null;
      await config.NewContext().UserKey("ling").Build().WaitAsync(TimeSpan.FromSeconds(5));
      old.SetResult(true);
      await Task.Delay(100);
      Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("tofu"));
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
      await building.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // replaced-connection: that the environment is stale is waiting while its last features' listeners are told
    [Test]
    public async Task AStaleEnvironmentWaitingWhenItsConnectionIsReplacedIsDropped([Values] bool setToNull, [Values] bool streaming,
      [Values(ServerKey, ClientKey)] string key)
    {
      Server.Handler = async r =>
      {
        if (r.Header("Accept") != "text/event-stream")
        {
          await r.Answer(r.Number == 1 ? 236 : 200, Environment(Feature("pastry", "\"tofu\"", r.Number)));
          return;
        }

        await r.OpenStream();
        await r.Write($"event: features\ndata: [{Feature("pastry", "\"tofu\"", r.Number)}]\n\n" +
          (r.Number == 1 ? "event: config\ndata: {\"edge.stale\":true}\n\n" : ""));
        await r.Hold();
      };
      var config = Config(key);
      if (streaming) config.UseStreaming();
      else config.UsePassivePolling(TimeSpan.FromMinutes(1));
      var events = new System.Collections.Concurrent.ConcurrentQueue<ConnectionEvent>();
      config.AddConnectionEventListener(events.Enqueue);
      var replaced = false;
      config.Repository.GetFeature("pastry").FeatureUpdateHandler += (sender, feature) =>
      {
        if (replaced) return;
        replaced = true;
        if (setToNull) config.EdgeService = null;
        else config.UsePassivePolling(TimeSpan.FromMinutes(2));
      };
      if (key == ServerKey) await config.NewContext().UserKey("ling").Build().WaitAsync(TimeSpan.FromSeconds(5));
      else await config.Init().WaitAsync(TimeSpan.FromSeconds(5));
      await Task.Delay(100);
      Assert.That(replaced);
      Assert.That((config.Readyness, events.Count), Is.EqualTo((Readyness.Ready, 0)));
    }

    // replaced-connection: a listener told only after the replacement is told nothing that is no longer true
    [Test]
    public async Task ReadynessThatIsNoLongerTrueIsNotToldAfterAReplacement([Values] bool setToNull, [Values] bool own)
    {
      Server.Handler = r => r.Answer(200, Environment(Feature("pastry", $"\"{r.Header("x-featurehub")}\"", r.Number)));
      var config = Config(ServerKey).UsePassivePolling(TimeSpan.FromMinutes(1));
      if (own) config.EdgeService = new OwnConnection(config.EdgeService);
      var context = await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      var told = new System.Collections.Concurrent.ConcurrentQueue<(Readyness Told, Readyness Now)>();
      config.Repository.ReadynessHandler += (sender, readyness) => told.Enqueue((readyness, config.Readyness));

      // the other listeners wait for this one
      using var telling = new ManualResetEventSlim();
      using var release = new ManualResetEventSlim();
      config.Repository.GetFeature("pastry").FeatureUpdateHandler += (sender, feature) =>
      {
        telling.Set();
        release.Wait(TimeSpan.FromSeconds(5));
      };
      var repository = (FeatureHubRepository) config.Repository;
      var slow = Task.Run(() => repository.Notify(SSEResultState.Feature, Feature("pastry", "\"kwong pastry\"", 50)));
      Assert.That(telling.Wait(TimeSpan.FromSeconds(5)));

      repository.ContextChanging("plan=paid,userkey=ling");
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Stale));
      if (setToNull) config.EdgeService = null;
      else config.UsePassivePolling(TimeSpan.FromMinutes(2));
      await context.Attr("plan", "paid").Build().WaitAsync(TimeSpan.FromSeconds(5));
      Assert.That((config.Readyness, told.Count), Is.EqualTo((Readyness.Ready, 0)));

      release.Set();
      await slow;
      Assert.That(told, Is.EqualTo(new[] {(Readyness.Ready, Readyness.Ready)}));
    }

    // an application's own, which cannot be told that it has been replaced
    private sealed class OwnConnection : IEdgeService
    {
      private readonly IEdgeService _edge;
      public OwnConnection(IEdgeService edge) => _edge = edge;
      public Task ContextChange(string newHeader) => _edge.ContextChange(newHeader);
      public bool ClientEvaluation => _edge.ClientEvaluation;
      public bool IsRequiresReplacementOnHeaderChange => _edge.IsRequiresReplacementOnHeaderChange;
      public void Close() => _edge.Close();
      public Task Poll() => _edge.Poll();
    }

    // replaced-connection, for threads: checking that it has not been replaced and using what it brought are one step
    [Test]
    public async Task AReplacementWaitsForWhatIsBeingUsed([Values] ConnectionMode mode, [Values] bool setToNull)
    {
      Server.Handler = async r =>
      {
        if (r.Header("Accept") != "text/event-stream")
        {
          await r.Answer(200, Environment(Feature()));
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature()}]");
        await r.Hold();
      };
      var config = Config(ServerKey);
      if (mode == ConnectionMode.Streaming) config.UseStreaming();
      else if (mode == ConnectionMode.ActivePolling) config.UseActivePolling(TimeSpan.FromMinutes(1));
      else config.UsePassivePolling(TimeSpan.FromMinutes(1));
      await config.NewContext().UserKey("ling").Build();

      var receiver = new FeatureReceiver(config.Repository, "userkey=ling",
        replacement: EdgeServices.ReplacementOf(config.EdgeService));
      Task replacing = null;
      var waited = false;
      Assert.That(receiver.MarkEnvironmentStale(() =>
      {
        replacing = Task.Run(() =>
        {
          if (setToNull) config.EdgeService = null;
          else config.UsePassivePolling(TimeSpan.FromMinutes(2));
        });
        waited = !replacing.Wait(100);
      }));
      Assert.That(waited, "it was replaced while its answer was being used");
      await replacing.WaitAsync(TimeSpan.FromSeconds(5));
      Assert.That(receiver.UpdateFeature(SpecVectorsTest.State("orm", 9)), Is.False);
      Assert.That(config.Repository.Exists("orm"), Is.False);
    }

    // first-request-has-context
    [Test]
    public async Task NoReadAsksWithoutTheContext([Values] ConnectionMode mode, [Values(0, 60)] int interval, [Values] bool held)
    {
      if (mode == ConnectionMode.Streaming && interval == 0) return;
      Server.Handler = async r =>
      {
        await Task.Delay(50);
        if (mode != ConnectionMode.Streaming)
        {
          await r.Answer(200, Environment(Feature()));
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature()}]");
        await r.Hold();
      };
      for (var i = 0; i < 20; i++)
      {
        var before = Server.Requests.Length;
        var config = Config(ServerKey);
        if (mode == ConnectionMode.Streaming) config.UseStreaming();
        else if (mode == ConnectionMode.ActivePolling) config.UseActivePolling(TimeSpan.FromSeconds(interval));
        else config.UsePassivePolling(TimeSpan.FromSeconds(interval));
        _ = config.EdgeService; // made before there is a context
        var context = config.NewContext().UserKey("ling").Attr("plan", "free");
        var key = held ? "pastry" : "tofu";
        _ = context[key].StringValue;

        using var stop = new CancellationTokenSource();
        var reading = Task.Run(() =>
        {
          while (!stop.IsCancellationRequested) _ = context[key].StringValue;
        });
        await context.Build();
        Assert.That(Server.Requests.Length, Is.EqualTo(before + 1));
        await context.Attr("plan", "paid").Build();
        stop.Cancel();
        await reading;
        Assert.That(Server.Requests.Skip(before).Select(r => r.Header("x-featurehub")),
          Is.EqualTo(new[] {"plan=free,userkey=ling", "plan=paid,userkey=ling"}));
        foreach (var r in Server.Requests) Assert.That(r.Url, Does.Contain("contextSha=" + ContextHeader.ContextSha(r.Header("x-featurehub"))));
        await config.Close();
      }
    }

    // As above, for the moment when the context has its connection, and that has not been told of the context
    [Test]
    public async Task AReadBeforeTheConnectionHasTheContextAsksWithIt([Values] ConnectionMode mode)
    {
      Server.Handler = async r =>
      {
        if (mode != ConnectionMode.Streaming)
        {
          await r.Answer(200, Environment(Feature()));
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature()}]");
        await r.Hold();
      };
      var config = Config(ServerKey);
      if (mode == ConnectionMode.Streaming) config.UseStreaming();
      else if (mode == ConnectionMode.ActivePolling) config.UseActivePolling(TimeSpan.FromMinutes(1));
      else config.UsePassivePolling(TimeSpan.FromMinutes(1));
      ((FeatureHubRepository) config.Repository).ContextChanging("userkey=ling");
      await config.EdgeService.Poll().WaitAsync(TimeSpan.FromSeconds(3));
      await config.EdgeService.ContextChange("userkey=ling").WaitAsync(TimeSpan.FromSeconds(3));
      Assert.That(Server.Requests.Select(r => r.Header("x-featurehub")), Is.EqualTo(new[] {"userkey=ling"}));
      Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("tofu"));
    }

    [Test]
    public async Task TheRequestIsTheSameAsEverySdks()
    {
      var config = Track(new EdgeFeatureHubConfig(Server.Url + "/?region=isaan&contextSha=x", ServerKey)).UsePassivePolling(Ms(60000));
      await config.NewContext().UserKey("ling").Country(IO.FeatureHub.SSE.Model.StrategyAttributeCountryName.Thailand).Build();

      var request = Server.Requests.Single();
      Assert.That(request.Url, Is.EqualTo(
        $"/features?region=isaan&apiKey=kwong%2Flingorm&contextSha={ContextHeader.ContextSha("country=thailand,userkey=ling")}&sdk_version=2"));
      Assert.That(request.Header("x-featurehub"), Is.EqualTo("country=thailand,userkey=ling"));
      Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("tofu"));
    }

    [Test]
    public async Task ExtraHeadersCannotReplaceTheSdksOwn()
    {
      Server.Handler = r => r.Header("If-None-Match") == "\"orm\"" ? r.Answer(304) : r.Answer(200, Environment(), "ETag: \"orm\"");
      var options = new ConnectionOptions
      {
        Headers = {["X-FeatureHub"] = "a=b", ["if-none-match"] = "\"mine\"", ["LAST-EVENT-ID"] = "1", ["X-Shop"] = "omu&co"}
      };
      await Config(ClientKey, options).UseActivePolling(Ms(20)).Init();
      await Eventually(() => Server.Requests.Length >= 3);

      Assert.That(Server.Requests.Take(3).Select(r => r.Header("If-None-Match")), Is.EqualTo(new[] {null, "\"orm\"", "\"orm\""}));
      foreach (var request in Server.Requests)
      {
        Assert.That(request.Header("X-Shop"), Is.EqualTo("omu&co"));
        Assert.That(request.Header("x-featurehub"), Is.Null);
        Assert.That(request.Header("Last-Event-ID"), Is.Null);
        Assert.That(request.Url, Does.Contain("contextSha=0&sdk_version=2"));
      }
    }

    [Test]
    public async Task ActivePollingWaitsTheIntervalFromTheEndOfEachPoll()
    {
      Server.Handler = async r =>
      {
        await Task.Delay(150);
        await r.Answer(200, Environment());
      };
      await Config().UseActivePolling(Ms(200)).Init();
      await Eventually(() => Server.Requests.Length >= 4);

      var starts = Server.Requests.Select(r => r.At.TotalMilliseconds).ToArray();
      for (var i = 1; i < 4; i++) Assert.That(starts[i] - starts[i - 1], Is.GreaterThan(340));
    }

    [Test]
    public async Task PassivePollingAsksOnlyWhenUsedAndOld()
    {
      var config = Config().UsePassivePolling(Ms(150));
      await config.Init();
      var context = await config.NewContext().Build();
      for (var i = 0; i < 20; i++) context.IsEnabled("pastry");
      await Task.Delay(250);
      Assert.That(Server.Requests.Length, Is.EqualTo(1));

      for (var i = 0; i < 20; i++) context.IsEnabled("pastry");
      await Eventually(() => Server.Requests.Length == 2);
      await Task.Delay(50);
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
    }

    [Test]
    public async Task AnIntervalOfZeroPollsOnce([Values] bool active)
    {
      Server.Handler = r => r.Answer(200, Environment(more: ",\"pollInterval\":1"));
      var config = active ? Config().UseActivePolling(TimeSpan.Zero) : Config().UsePassivePolling(TimeSpan.Zero);
      await config.Init();
      var context = await config.NewContext().Build();
      for (var i = 0; i < 10; i++) context.IsEnabled("pastry");
      await Task.Delay(100);

      Assert.That(Server.Requests.Length, Is.EqualTo(1));
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
    }

    // polling-zero-interval, initialised_again
    [Test]
    public async Task InitialisingAgainAsksOnceMoreIfNoRequestHasSucceeded([Values] bool active, [Values] bool ownServer,
      [Values(503, 403)] int status, [Values(1, 2)] int failures)
    {
      Server.Handler = r => r.Number <= failures ? r.Answer(status)
        : r.Answer(200, ownServer ? $"{{\"features\":[{Feature(value: "\"tofu\"")}]}}" : Environment(Feature(value: "\"tofu\"")));
      var config = ownServer ? Track(EdgeFeatureHubConfig.ForFeaturesUrl(Server.Url)) : Config();
      if (active) config.UseActivePolling(TimeSpan.Zero);
      else config.UsePassivePolling(TimeSpan.Zero);
      for (var i = 1; i <= failures; i++)
      {
        await config.Init();
        var context = await config.NewContext().Build();
        for (var j = 0; j < 5; j++) context.IsEnabled("pastry");
        await Task.Delay(30);
        Assert.That(Server.Requests.Length, Is.EqualTo(status == 403 ? 1 : i), "only initialising asks again");
      }

      await Task.WhenAll(config.Init(), config.Init());
      Assert.That(Server.Requests.Length, Is.EqualTo(status == 403 ? 1 : failures + 1));
      if (status == 403) return;
      Assert.That(config.NewContext()["pastry"].StringValue, Is.EqualTo("tofu"));
      await config.Init();
      await Task.Delay(30);
      Assert.That(Server.Requests.Length, Is.EqualTo(failures + 1));
    }

    [Test]
    public async Task InitialisingAProviderAgainAsksOnceMoreIfNoRequestHasSucceeded([Values] bool active, [Values] bool stored)
    {
      Server.Handler = r => r.Number == 1 ? r.Answer(503) : r.Answer(200, Environment(Feature(value: "\"tofu\"")));
      var config = Config();
      if (active) config.UseActivePolling(TimeSpan.Zero);
      else config.UsePassivePolling(TimeSpan.Zero);
      if (stored) config.AddStore(new OneFeatureStore("my-cache-store"));
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromSeconds(2)});
      async Task<string> Read() => (await provider.ResolveStringValueAsync("pastry", "x", OpenFeature.Model.EvaluationContext.Empty)).Value;

      if (stored) await provider.InitializeAsync(OpenFeature.Model.EvaluationContext.Empty);
      else Assert.CatchAsync(() => provider.InitializeAsync(OpenFeature.Model.EvaluationContext.Empty));
      await Eventually(() => Server.Requests.Length == 1);
      await ((PollingEdgeService) config.EdgeService).OnlyRequest.WaitAsync(TimeSpan.FromSeconds(5));
      if (stored) Assert.That(await Read(), Is.EqualTo("stored"));
      Assert.That(Server.Requests.Length, Is.EqualTo(1));

      await provider.InitializeAsync(OpenFeature.Model.EvaluationContext.Empty);
      await Eventually(() => config.NewContext()["pastry"].StringValue == "tofu", "it asks again", 2000);
      Assert.That(await Read(), Is.EqualTo("tofu"));
      await provider.InitializeAsync(OpenFeature.Model.EvaluationContext.Empty);
      await Task.Delay(50);
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
      await provider.ShutdownAsync();
    }

    private sealed class OneFeatureStore : IFeatureStore
    {
      private readonly string _source;
      public OneFeatureStore(string source) => _source = source;
      public bool Connected => true;

      public Task Attach(FeatureStoreTarget target)
      {
        target.Repository.UpdateFeatures(new[] {new FeatureState("id-pastry", "pastry", false, 0, FeatureValueType.STRING, "stored")}, _source);
        return Task.CompletedTask;
      }

      public Task Close() => Task.CompletedTask;
    }

    [TestCase(-1), TestCase(1), TestCase(4)]
    public void AShortIntervalIsAnError(int seconds)
    {
      PollingLimits.TestMode = false;
      Assert.Throws<FeatureHubConfigurationException>(() => Config().UsePolling(seconds));
      Assert.Throws<FeatureHubConfigurationException>(() => Config().UseActivePolling(TimeSpan.FromSeconds(seconds)));
      Assert.Throws<FeatureHubConfigurationException>(() =>
        new FeatureSnapshotClient(new FeatureHubRepository(), Server.Url, false, true, TimeSpan.FromSeconds(seconds)));
      Config().UsePolling(5);
      Config().UsePolling(0);
    }

    [TestCase("[30]", 30), TestCase("[45, 20, null]", 20), TestCase("[3, 40]", 40), TestCase("[5]", 5),
     TestCase("[4, 5]", 5), TestCase("[7.5, null]", 60), TestCase("[]", 60), TestCase("[120]", 120)]
    public async Task TheServersIntervalReplacesTheConfiguredOne(string intervals, int expected)
    {
      PollingLimits.TestMode = false;
      var environments = Newtonsoft.Json.Linq.JArray.Parse(intervals)
        .Select(i => $"{{\"id\":\"e\",\"features\":[],\"pollInterval\":{i.ToString(Newtonsoft.Json.Formatting.None)}}}");
      Server.Handler = r => r.Answer(200, $"[{string.Join(",", environments)}]", "Cache-Control: max-age=20");
      var config = Config().UsePassivePolling(TimeSpan.FromSeconds(60));
      await config.Init();

      Assert.That(((EdgeClientPoll) config.EdgeService).TimeoutSeconds, Is.EqualTo(expected));
    }

    [Test]
    public async Task WithoutAnOverrideTheConfiguredIntervalReturns()
    {
      Server.Handler = r => r.Number == 2 ? r.Answer(503) : r.Number == 1 ? r.Answer(200, Environment(more: ",\"pollInterval\":30")) : r.Answer(200, Environment());
      var config = Config(ServerKey).UsePassivePolling(TimeSpan.FromSeconds(60));
      var poll = (EdgeClientPoll) config.EdgeService;
      await poll.ContextChange("plan=uni");
      Assert.That(poll.TimeoutSeconds, Is.EqualTo(30));
      await poll.ContextChange("plan=fwend");
      Assert.That(poll.TimeoutSeconds, Is.EqualTo(30));
      await poll.ContextChange("plan=chago");
      Assert.That(poll.TimeoutSeconds, Is.EqualTo(60));
    }

    // passive-asks-again: FeatureHub's interval is the one that has to pass, whether longer or shorter
    [TestCase(20), TestCase(60000)]
    public async Task AfterAFailureFeatureHubsIntervalHasToPass(int configured)
    {
      Server.Handler = r => r.Number == 2 ? r.Answer(503) : r.Answer(200, Environment(more: ",\"pollInterval\":1"));
      var config = Config(ServerKey).UsePassivePolling(Ms(configured));
      var context = await config.NewContext().Attr("plan", "uni").Build();
      _ = context.Attr("plan", "fwend").Build();
      await Eventually(() => Server.Requests.Length == 2);
      var failed = System.Diagnostics.Stopwatch.StartNew();
      while (failed.ElapsedMilliseconds < 700)
      {
        context.IsEnabled("pastry");
        await Task.Delay(20);
      }

      Assert.That(Server.Requests.Length, Is.EqualTo(2));
      await Eventually(() =>
      {
        context.IsEnabled("pastry");
        return Server.Requests.Length == 3 && context["pastry"].StringValue == "tofu";
      });
      Assert.That(failed.ElapsedMilliseconds, Is.GreaterThan(900));
    }

    [TestCase(400), TestCase(403), TestCase(404), TestCase(429)]
    public async Task ARejectionStopsPollingForGood(int status)
    {
      Server.Handler = r => r.Answer(status);
      var config = Config().UseActivePolling(Ms(10));
      await config.Init();
      await Task.Delay(80);

      Assert.That(((EdgeClientPoll) config.EdgeService).DeadConnection);
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Failed));
      Assert.That(config.ConnectionFailed);
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
    }

    [Test]
    public async Task OtherErrorsAreRetriedAndChangeNothing()
    {
      Server.Handler = r => r.Number switch
      {
        1 => r.Answer(200, Environment()),
        2 => r.Answer(500),
        3 => r.Answer(200, "{\"id\":\"e1\",\"features\":[]}"),
        4 => r.Answer(200, "[\"e1\"]"),
        5 => r.Answer(200, "[{\"id\":\"e1\",\"features\":{\"key\":\"f1\"}}]"),
        6 => r.Answer(200, "<html>", "ETag: \"bad\""),
        7 => Task.CompletedTask, // hangs up
        _ => r.Hold()
      };
      var config = Config().UseActivePolling(Ms(5));
      await config.Init();
      await Eventually(() => Server.Requests.Length == 8);

      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
      Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("tofu"));
      Assert.That(Server.Requests[6].Header("If-None-Match"), Is.Null);
    }

    [Test]
    public async Task SeveralEnvironmentsAreOneSet()
    {
      Server.Handler = r => r.Answer(200, $"[{{\"id\":\"e1\",\"features\":[{Feature("ling")}]}},null,{{\"id\":\"e2\",\"features\":[{Feature("orm")}]}}]");
      var config = Config().UsePassivePolling(Ms(60000));
      await config.Init();
      Assert.That(config.Repository.Exists("ling") && config.Repository.Exists("orm"));
    }

    [Test]
    public async Task AStaleEnvironmentStopsPolling()
    {
      Server.Handler = r => r.Answer(236, Environment());
      var config = Config().UseActivePolling(Ms(10));
      await config.Init();
      await Task.Delay(80);

      Assert.That(Server.Requests.Length, Is.EqualTo(1));
      Assert.That(config.EnvironmentStale && !config.ConnectionFailed);
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Stale));
      Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("tofu"));
      Assert.That(Warnings.Count(w => w.Contains("stale")), Is.EqualTo(1));
    }

    [Test]
    public async Task AnEtagBelongsToItsContext()
    {
      Server.Handler = r => r.Answer(200, Environment(), $"ETag: \"{r.Number}\"");
      var poll = Config(ServerKey).UsePassivePolling(Ms(1)).EdgeService;
      await poll.ContextChange("plan=uni");
      await Task.Delay(5);
      await poll.Poll();
      await poll.ContextChange("plan=fwend");
      Assert.That(Server.Requests.Select(r => r.Header("If-None-Match")), Is.EqualTo(new[] {null, "\"1\"", null}));
    }

    [Test]
    public async Task AnAnswerForAContextThatHasChangedIsNotUsed()
    {
      var release = new TaskCompletionSource<bool>();
      Server.Handler = async r =>
      {
        if (r.Number == 1) await release.Task;
        await r.Answer(200, Environment(Feature(value: $"\"{r.Header("x-featurehub")}\"")), $"ETag: \"{r.Number}\"");
      };
      var config = Config(ServerKey).UsePassivePolling(Ms(60000));
      var first = config.NewContext().Attr("plan", "uni").Build();
      await Eventually(() => Server.Requests.Length == 1);
      var second = config.NewContext().Attr("plan", "fwend").Build();
      release.SetResult(true);
      await Task.WhenAll(first, second);

      Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("plan=fwend"));
      Assert.That(((EdgeClientPoll) config.EdgeService).Etag, Is.EqualTo("\"2\""));
    }

    [Test]
    public async Task GoingBackToAContextFetchesItAgain()
    {
      Server.Handler = r => r.Header("x-featurehub") == "plan=fwend" ? r.Answer(503)
        : r.Header("If-None-Match") != null ? r.Answer(304)
        : r.Answer(200, Environment(), "ETag: \"uni\"");
      var config = Config(ServerKey).UsePassivePolling(Ms(60000));
      var context = await config.NewContext().Attr("plan", "uni").Build();
      await context.Attr("plan", "fwend").Build();
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Stale));
      await context.Attr("plan", "uni").Build();

      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
      Assert.That(Server.Requests.Select(r => r.Header("If-None-Match")), Is.All.Null);
    }

    [Test]
    public async Task EveryoneWaitsForTheSameContextsFeatures()
    {
      var release = new TaskCompletionSource<bool>();
      Server.Handler = async r =>
      {
        if (r.Number == 2) await release.Task;
        await r.Answer(200, Environment(Feature(value: $"\"{r.Header("x-featurehub")}\"")));
      };
      var config = Config(ServerKey).UsePassivePolling(Ms(60000));
      await config.NewContext().Attr("plan", "uni").Build();
      var first = config.NewContext().Attr("plan", "fwend").Build();
      var second = config.NewContext().Attr("plan", "fwend").Build();
      await Eventually(() => Server.Requests.Length == 2);
      await Task.Delay(50);
      Assert.That(second.IsCompleted, Is.False);

      release.SetResult(true);
      Assert.That((await second)["pastry"].StringValue, Is.EqualTo("plan=fwend"));
      await first;
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
    }

    [Test]
    public async Task AskingAgainAfterAFailureTriesAgain([Values(0, 60000)] int interval, [Values("uni", null)] string plan)
    {
      Server.Handler = r => r.Number == 1 ? r.Answer(503)
        : r.Answer(200, Environment(Feature(value: $"\"{r.Header("x-featurehub")}\"")));
      var config = Config(ServerKey).UsePassivePolling(Ms(interval));
      IClientContext Context() => plan == null ? config.NewContext() : config.NewContext().Attr("plan", plan);
      var context = await Context().Build();
      Assert.That(config.Readyness, Is.EqualTo(Readyness.NotReady));
      _ = context["pastry"].StringValue;
      await config.EdgeService.Poll();
      Assert.That(Server.Requests.Length, Is.EqualTo(1));

      await Context().Build();
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
      await Context().Build();
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
    }

    [Test]
    public async Task AKeyInSeveralEnvironmentsDoesNotKeepChanging()
    {
      string Of(string id, int version) => $"{{\"id\":\"{id}\",\"key\":\"pastry\",\"version\":{version},\"type\":\"STRING\",\"value\":\"{id}\"}}";
      Server.Handler = r => r.Answer(200, $"[{{\"id\":\"isaan\",\"features\":[{Of("ling", 7)}]}},{{\"id\":\"uni\",\"features\":[{Of("orm", 1)}]}}]");
      var config = Config().UseActivePolling(Ms(10));
      await config.Init();
      var changes = 0;
      config.Repository.NewFeatureHandler += (sender, repository) => changes++;
      await Eventually(() => Server.Requests.Length > 4);
      Assert.That((config.Repository["pastry"].StringValue, changes), Is.EqualTo(("ling", 0)));
    }

    [Test]
    public async Task ContextsWithTheirOwnRepositoryStopPolling([Values] bool closeTheContext, [Values(ClientKey, ServerKey)] string key)
    {
      var config = Config(key).UseActivePolling(Ms(10));
      var one = config.NewContext(new FeatureHubRepository());
      var other = config.NewContext(new FeatureHubRepository());
      foreach (var context in new[] {one, other})
      {
        await context.Attr("plan", "uni").Build();
        _ = context["pastry"].StringValue;
      }

      bool Stopped(IClientContext context) => ((PollingEdgeService) context.EdgeService).Stopped;
      if (closeTheContext)
      {
        one.Close();
        Assert.That((Stopped(one), Stopped(other)), Is.EqualTo((true, false)));
      }

      await config.Close();
      Assert.That((Stopped(one), Stopped(other)), Is.EqualTo((true, true)));
      await Task.Delay(50);
      var requests = Server.Requests.Length;
      await Task.Delay(100);
      Assert.That(Server.Requests.Length, Is.EqualTo(requests));
    }

    [Test]
    public async Task ClosingAContextLeavesTheSharedConnection()
    {
      var config = Config().UseActivePolling(Ms(10));
      var context = await config.NewContext().Build();
      context.Close();
      Assert.That(((PollingEdgeService) config.EdgeService).Stopped, Is.False);
    }

    [Test]
    public async Task AContextChangeAfterCloseMakesOneRequest()
    {
      Server.Handler = r => r.Answer(200, Environment(Feature(value: $"\"{r.Header("x-featurehub")}\"")));
      var config = Config(ServerKey).UseActivePolling(Ms(30));
      var context = await config.NewContext().Attr("plan", "uni").Build();
      config.EdgeService.Close();
      await Task.Delay(100);
      var before = Server.Requests.Length;
      await context.Attr("plan", "fwend").Build();
      await Task.Delay(100);

      Assert.That(Server.Requests.Length, Is.EqualTo(before + 1));
      Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("plan=fwend"));
    }

    // one-connection
    [Test]
    public async Task StartingFromSeveralThreadsMakesOneConnection([Values] ConnectionMode mode, [Values] bool ownRepository)
    {
      Server.Handler = async r =>
      {
        if (mode != ConnectionMode.Streaming)
        {
          await r.Answer(200, Environment());
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature()}]");
        await r.Hold();
      };
      var config = Mode(Config(ServerKey), mode, Ms(60000));
      var context = config.NewContext(ownRepository ? new FeatureHubRepository() : null).Attr("plan", "uni");
      using (var together = new Barrier(20))
      {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Factory.StartNew(() =>
        {
          together.SignalAndWait();
          return context.Build();
        }, TaskCreationOptions.LongRunning).Unwrap()));
      }

      await Task.Delay(50);
      Assert.That(context["pastry"].StringValue, Is.EqualTo("tofu"));
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
      await config.Close();
      if (mode == ConnectionMode.Streaming) await Eventually(() => Server.Requests[0].Closed.IsCancellationRequested);
    }

    [Test]
    public async Task ConnectingAfterAContextsRequestAsksNothingMore([Values] bool active, [Values(0, 60000)] int interval,
      [Values(200, 503)] int status)
    {
      Server.Handler = r => r.Answer(status, Environment());
      var config = Mode(Config(ServerKey), active ? ConnectionMode.ActivePolling : ConnectionMode.PassivePolling, Ms(interval));
      await config.NewContext().Attr("plan", "uni").Build();
      await config.Init();
      await Task.Delay(50);
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
    }

    [Test]
    public async Task ConnectingAsAContextIsBuiltAsksOnceForIt([Values] bool active, [Values(0, 60000)] int interval,
      [Values(200, 503)] int status)
    {
      // so that it has not failed before the build asks, which would rightly ask again
      var hasAsked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Server.Handler = async r =>
      {
        await hasAsked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await r.Answer(status, Environment());
      };
      for (var i = 0; i < 30; i++)
      {
        var config = Mode(Config(ServerKey), active ? ConnectionMode.ActivePolling : ConnectionMode.PassivePolling, Ms(interval));
        hasAsked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connecting = config.Init();
        var building = config.NewContext().Attr("plan", $"uni{i}").Build();
        hasAsked.SetResult(true);
        await building;
        await connecting;
      }

      await Task.Delay(50);
      var twice = Server.Requests.Select(r => r.Header("x-featurehub")).Where(h => h != null).GroupBy(h => h).Where(g => g.Count() > 1);
      Assert.That(twice.Count(), Is.EqualTo(0));
    }

    [Test]
    public async Task QuickContextChangesAskOnceForTheLast([Values] ConnectionMode mode, [Values(0, 60000)] int interval,
      [Values(200, 503)] int status, [Values] bool started)
    {
      Server.Handler = async r =>
      {
        if (mode != ConnectionMode.Streaming || status != 200)
        {
          await r.Answer(status, Environment(Feature(value: $"\"{r.Header("x-featurehub")}\"")));
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature(value: $"\"{r.Header("x-featurehub")}\"")}]");
        await r.Hold();
      };
      for (var i = 0; i < 5; i++)
      {
        var config = Mode(Config(ServerKey), mode, Ms(interval));
        if (started && status == 200) await config.Init();
        var building = Enumerable.Range(0, 10).Select(n => config.NewContext().Attr("plan", $"uni{i}-{n}").Build()).ToArray();
        if (status == 200 || mode != ConnectionMode.Streaming) await Task.WhenAll(building);
        if (status == 200) Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo($"plan=uni{i}-9"));
      }

      await Task.Delay(50);
      var asked = Server.Requests.Select(r => r.Header("x-featurehub")).Where(h => h != null).ToList();
      Assert.That(asked, Is.Unique);
      Assert.That(asked.Count(h => h.EndsWith("-9")), Is.EqualTo(5));
    }

    // direct-context-change
    [Test]
    public async Task BuildingAContextWaitsForItsFeatures([Values] ConnectionMode mode)
    {
      var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Server.Handler = async r =>
      {
        var features = Feature(value: $"\"{r.Header("x-featurehub")}\"");
        if (mode == ConnectionMode.Streaming)
        {
          await r.OpenStream();
          await r.Event("ack", "{}");
        }

        if (r.Header("x-featurehub") == "plan=fwend") await release.Task;
        if (mode != ConnectionMode.Streaming)
        {
          await r.Answer(200, Environment(features));
          return;
        }

        await r.Event("features", $"[{features}]");
        await r.Hold();
      };
      var config = Mode(Config(ServerKey), mode, Ms(60000));
      var context = await config.NewContext().Attr("plan", "uni").Build();
      Assert.That(context["pastry"].StringValue, Is.EqualTo("plan=uni"));

      var building = context.Attr("plan", "fwend").Build();
      await Eventually(() => Server.Requests.Length == 2);
      await Task.Delay(100);
      Assert.That((building.IsCompleted, context["pastry"].StringValue, config.Readyness),
        Is.EqualTo((false, "plan=uni", Readyness.Stale)));
      release.SetResult(true);
      await building;
      Assert.That((context["pastry"].StringValue, config.Readyness), Is.EqualTo(("plan=fwend", Readyness.Ready)));
    }

    [Test]
    public async Task BuildingAContextWaitsOnlySoLong([Values] ConnectionMode mode, [Values] bool refused)
    {
      var up = false;
      Server.Handler = async r =>
      {
        if (refused && !up)
        {
          await r.Answer(503);
          return;
        }

        while (!up) await Task.Delay(5, r.Closed);
        await AnswerWithTheContext(r, mode);
      };
      var usual = ServerEvalFeatureContext.BuildLimit;
      ServerEvalFeatureContext.BuildLimit = Ms(200);
      try
      {
        var policy = new ReconnectPolicy {InitialDelay = Ms(20), ServerErrorDelay = Ms(20), MaxDelay = Ms(100)};
        var config = Mode(Config(ServerKey, new ConnectionOptions {ReconnectPolicy = policy}), mode, Ms(100));
        var context = config.NewContext().Attr("plan", "uni");
        var building = context.Build();
        await Task.Delay(100);
        // a poll that fails is not waited for any longer
        if (!refused || mode == ConnectionMode.Streaming) Assert.That(building.IsCompleted, Is.False);
        await building.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That(config.Readyness, Is.EqualTo(Readyness.NotReady));

        up = true;
        await Eventually(() => context["pastry"].StringValue == "plan=uni");
      }
      finally
      {
        up = true;
        ServerEvalFeatureContext.BuildLimit = usual;
      }

      Assert.That(usual, Is.EqualTo(TimeSpan.FromSeconds(10)));
    }

    [Test]
    public async Task ClosingEndsTheWaitForAContext([Values] ConnectionMode mode)
    {
      Server.Handler = r => r.Hold();
      var config = Mode(Config(ServerKey), mode, Ms(100));
      var building = config.NewContext().Attr("plan", "uni").Build();
      await Eventually(() => Server.Requests.Length == 1);
      Assert.That(building.IsCompleted, Is.False);
      await config.Close();
      await building.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task AContextOvertakenByAnotherWaitsForTheNewest([Values] ConnectionMode mode,
      [Values("uni", null)] string first, [Values] bool failed)
    {
      var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      var releaseFwend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Server.Handler = async r =>
      {
        var fwend = r.Header("x-featurehub") == "plan=fwend";
        if (failed && !fwend)
        {
          await r.Answer(503);
          return;
        }

        await (fwend ? releaseFwend : releaseFirst).Task;
        await AnswerWithTheContext(r, mode);
      };
      // the first is not retried during the test
      var policy = new ReconnectPolicy {InitialDelay = Ms(60000), ServerErrorDelay = Ms(60000), MaxDelay = Ms(60000)};
      var config = Mode(Config(ServerKey, new ConnectionOptions {ReconnectPolicy = policy}), mode, Ms(60000));
      var context = config.NewContext();
      if (first != null) context.Attr("plan", first);

      var overtaken = context.Build();
      await Eventually(() => Server.Requests.Length == 1);
      if (failed) await Task.Delay(100);
      // a poll that fails is not waited for, so that call had finished before the change
      var finished = failed && mode != ConnectionMode.Streaming;
      Assert.That(overtaken.IsCompleted, Is.EqualTo(finished));

      var newest = context.Attr("plan", "fwend").Build();
      await Eventually(() => Server.Requests.Length == 2);
      releaseFirst.SetResult(true);
      await Task.Delay(100);
      Assert.That((overtaken.IsCompleted, newest.IsCompleted), Is.EqualTo((finished, false)));

      releaseFwend.SetResult(true);
      await (finished ? newest : overtaken).WaitAsync(TimeSpan.FromSeconds(3));
      Assert.That((context["pastry"].StringValue, config.Readyness), Is.EqualTo(("plan=fwend", Readyness.Ready)));
      await newest.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private static async Task AnswerWithTheContext(FakeRequest request, ConnectionMode mode)
    {
      var features = Feature(value: $"\"{request.Header("x-featurehub")}\"");
      if (mode != ConnectionMode.Streaming)
      {
        await request.Answer(200, Environment(features));
        return;
      }

      await request.OpenStream();
      await request.Event("features", $"[{features}]");
      await request.Hold();
    }

    // the README warns of this
    [Test]
    public async Task UntilANewContextsFeaturesArriveTheLastOnesAreReadAndAreStale()
    {
      var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Server.Handler = async r =>
      {
        if (r.Number == 2) await release.Task;
        await r.Answer(r.Number == 2 ? 503 : 200, Environment(Feature(value: $"\"{r.Header("x-featurehub")}\"")));
      };
      var config = Config(ServerKey).UsePassivePolling(Ms(60000));
      var context = await config.NewContext().Attr("plan", "uni").Build();
      var building = context.Attr("plan", "fwend").Build();
      Assert.That((context["pastry"].StringValue, config.Readyness), Is.EqualTo(("plan=uni", Readyness.Stale)));
      release.SetResult(true);
      await building;
      Assert.That((context["pastry"].StringValue, config.Readyness), Is.EqualTo(("plan=uni", Readyness.Stale)));
      await context.Build();
      Assert.That((context["pastry"].StringValue, config.Readyness), Is.EqualTo(("plan=fwend", Readyness.Ready)));
    }

    [Test]
    public async Task EveryoneWaitingSharesAFailure([Values] bool active)
    {
      var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Server.Handler = async r =>
      {
        await release.Task;
        await r.Answer(503);
      };
      var config = Mode(Config(ServerKey), active ? ConnectionMode.ActivePolling : ConnectionMode.PassivePolling, Ms(60000));
      var all = Enumerable.Range(0, 20).Select(_ => config.NewContext().Attr("plan", "fwend").Build()).ToArray();
      await Eventually(() => Server.Requests.Length == 1);
      release.SetResult(true);
      await Task.WhenAll(all);
      await Task.Delay(50);
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
    }

    private static EdgeFeatureHubConfig Mode(EdgeFeatureHubConfig config, ConnectionMode mode, TimeSpan interval) =>
      mode == ConnectionMode.Streaming ? config.UseStreaming()
      : mode == ConnectionMode.ActivePolling ? config.UseActivePolling(interval) : config.UsePassivePolling(interval);

    [Test]
    public async Task AClosedConfigurationNeverConnectsAgain([Values] ConnectionMode mode,
      [Values(ClientKey, ServerKey)] string key, [Values] bool ownRepository, [Values] bool started)
    {
      Server.Handler = r => r.Answer(503);
      var config = Mode(Config(key, new ConnectionOptions {ReconnectPolicy = Quickly()}), mode, Ms(10));
      IClientContext New() => config.NewContext(ownRepository ? new FeatureHubRepository() : null);

      var context = New();
      if (started)
      {
        _ = context.Attr("plan", "uni").Build();
        _ = context["pastry"].StringValue;
        await Eventually(() => Server.Requests.Length > 1 || mode == ConnectionMode.PassivePolling && Server.Requests.Length == 1);
      }

      await config.Close();
      await Task.Delay(50);
      var before = Server.Requests.Length;

      foreach (var built in new[] {context, New()})
      {
        await built.Attr("plan", "fwend").Build();
        Assert.That(built["pastry"].StringValue, Is.Null);
      }

      await config.Init();
      await Task.Delay(50);
      Assert.That(Server.Requests.Length, Is.EqualTo(before));
    }

    [Test]
    public async Task ClosingAbandonsAContextsRequestAndThoseWaiting()
    {
      Server.Handler = r => r.Hold();
      var config = Config(ServerKey).UsePassivePolling(Ms(10));
      var context = config.NewContext();
      var uni = context.Attr("plan", "uni").Build();
      await Eventually(() => Server.Requests.Length == 1);
      await config.Close();
      Assert.That(await Task.WhenAny(uni, Task.Delay(5000)), Is.SameAs(uni));
      await Eventually(() => Server.Requests[0].Closed.IsCancellationRequested);
    }

    // passive-asks-again
    [Test]
    public async Task ReadingAsksAgainForAContextWhoseRequestFailed([Values("pastry", "nowhere")] string key,
      [Values] bool first)
    {
      var up = !first;
      Server.Handler = r => up ? r.Answer(200, Environment(Feature(value: $"\"{r.Header("x-featurehub")}\""))) : r.Answer(503);
      var context = await Config(ServerKey).UsePassivePolling(Ms(100)).NewContext().Attr("plan", "uni").Build();
      if (!first)
      {
        up = false;
        await context.Attr("plan", "fwend").Build();
      }

      var before = Server.Requests.Length;
      for (var i = 0; i < 20; i++) _ = context[key].StringValue;
      await Task.Delay(20);
      Assert.That(Server.Requests.Length, Is.EqualTo(before), "within the interval");

      up = true;
      await Task.Delay(120);
      for (var i = 0; i < 20; i++) _ = context[key].StringValue;
      await Eventually(() => context.Repository["pastry"].StringValue == (first ? "plan=uni" : "plan=fwend"));
      Assert.That(Server.Requests.Length, Is.EqualTo(before + 1));
    }

    [Test]
    public async Task ARequestThatTakesTooLongIsAbandoned()
    {
      Server.Handler = r => r.Number == 1 ? r.Hold() : r.Answer(200, Environment());
      var config = Config(options: new ConnectionOptions {PollingRequestTimeout = Ms(50)}).UseActivePolling(Ms(10));
      await config.Init();
      await Eventually(() => config.Readyness == Readyness.Ready);
    }

    // stale-unreadable-body
    [Test]
    public async Task AStaleAnswerThatCannotBeReadIsAnError([Values("keep silent", "{}", "")] string unreadable)
    {
      Server.Handler = r => r.Answer(236, r.Number == 1 ? unreadable : Environment());
      var config = Config().UseActivePolling(TimeSpan.FromMilliseconds(50));
      await config.Init();
      Assert.That((config.EnvironmentStale, config.Repository.Exists("pastry")), Is.EqualTo((false, false)));
      await Eventually(() => config.EnvironmentStale);
      Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("tofu"));
      await Task.Delay(150);
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
    }
  }
}
