using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using NUnit.Framework;
using OpenFeature.Constant;
using OpenFeature.Model;

namespace FeatureHubTest
{
  /// <summary>
  /// What protocol 1.28.16 refines: requests that are never answered, closing what the application supplied, and interceptors.
  /// </summary>
  public class NeverAnsweredTest : ServerTest
  {
    private static EvaluationContext On(string plan) =>
      EvaluationContext.Builder().SetTargetingKey("ling").Set("plan", plan).Build();

    private static string PlanOf(FakeRequest r) =>
      new[] {"free", "paid", "gold"}.FirstOrDefault(p => Uri.UnescapeDataString(r.Url + r.Header("x-featurehub")).Contains(p)) ?? "";

    /// <summary>It does not stop when it is cancelled, as an application's own can fail to.</summary>
    private sealed class IgnoresCancelling : DelegatingHandler
    {
      public bool Blocks;
      public IgnoresCancelling() : base(new SocketsHttpHandler {UseProxy = false}) { }

      protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
      {
        var sent = base.SendAsync(request, CancellationToken.None);
        return Blocks ? Task.FromResult(sent.GetAwaiter().GetResult()) : sent;
      }
    }

    private EdgeFeatureHubConfig Polling(string how, TimeSpan interval, ConnectionOptions options)
    {
      var config = how == "own server" ? Track(EdgeFeatureHubConfig.ForFeaturesUrl(Server.Url, true)) : Config(ServerKey);
      config.Options = options;
      return how == "active" ? config.UseActivePolling(interval) : config.UsePassivePolling(interval);
    }

    private string Body(string how, string value) => how == "own server"
      ? $"{{\"features\":[{Feature(value: $"\"{value}\"")}]}}"
      : Environment(Feature(value: $"\"{value}\""));

    private static ConnectionOptions Options(string client, TimeSpan timeout) => new ConnectionOptions
    {
      PollingRequestTimeout = timeout,
      HttpClient = client == "ours" ? null
        : new HttpClient(new IgnoresCancelling {Blocks = client == "blocks"}) {Timeout = Timeout.InfiniteTimeSpan}
    };

    private static Task Half(FakeRequest r, string body) =>
      r.Write($"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body.Substring(0, body.Length / 2)}");

    // polling-request-never-answered
    [Test]
    public async Task APlanNeverAnsweredForDoesNotHoldUpTheNext([Values("passive", "active", "own server")] string how,
      [Values("nothing", "half")] string answer, [Values("ours", "ignores", "blocks")] string client, [Values("build", "flag")] string by)
    {
      var late = new TaskCompletionSource<bool>();
      Server.Handler = async r =>
      {
        var body = Body(how, PlanOf(r));
        if (PlanOf(r) != "free")
        {
          await r.Answer(200, body);
          return;
        }

        if (answer == "half") await Half(r, body);
        await late.Task;
        if (answer == "half") await r.Write(body.Substring(body.Length / 2));
        else await r.Answer(200, body);
      };
      var config = Polling(how, TimeSpan.FromMinutes(1), Options(client, TimeSpan.Zero));
      var clock = Stopwatch.StartNew();
      if (by == "build")
      {
        _ = config.NewContext().UserKey("ling").Attr("plan", "free").Build();
        await Eventually(() => Server.Requests.Length == 1);
        await config.NewContext().UserKey("ling").Attr("plan", "paid").Build();
      }
      else
      {
        var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(500)});
        Assert.CatchAsync(() => provider.InitializeAsync(On("free")));
        var paid = await provider.ResolveStringValueAsync("pastry", "x", On("paid"));
        Assert.That((paid.Value, paid.ErrorType), Is.EqualTo(("paid", ErrorType.None)));
      }

      Assert.That(clock.Elapsed.TotalSeconds, Is.LessThan(3));
      string Read() => config.NewContext()["pastry"].StringValue;
      Assert.That(Read(), Is.EqualTo("paid"));
      late.SetResult(true);
      await Task.Delay(100);
      Assert.That((Read(), config.Readyness), Is.EqualTo(("paid", Readyness.Ready)));
      Assert.That(Server.Requests.Select(PlanOf), Is.EqualTo(new[] {"free", "paid"}));
    }

    // the same, where there is a timeout and the plan stays
    [Test]
    public async Task PollingGoesOnAfterARequestTimesOut([Values("passive", "active", "own server")] string how,
      [Values("nothing", "half")] string answer, [Values("ours", "ignores", "blocks")] string client)
    {
      Server.Handler = async r =>
      {
        var body = Body(how, "tofu");
        if (r.Number > 1)
        {
          await r.Answer(200, body);
          return;
        }

        if (answer == "half") await Half(r, body);
        await r.Hold();
      };
      var config = Polling(how, TimeSpan.FromMilliseconds(50), Options(client, TimeSpan.FromMilliseconds(200)));
      var context = config.NewContext().UserKey("ling");
      _ = context.Build();
      await Eventually(() => context["pastry"].StringValue == "tofu", "it asks again", 4000);
      Assert.That(Server.Requests[1].At - Server.Requests[0].At, Is.GreaterThan(TimeSpan.FromMilliseconds(190)));
    }

    [Test]
    public async Task AStreamIsOpenedAgainIfItsClientIgnoresTheTimeout([Values("ignores", "blocks")] string client)
    {
      Server.Handler = async r =>
      {
        if (r.Number == 1) await r.Hold();
        await r.OpenStream();
        await r.Event("features", $"[{Feature()}]");
        await r.Hold();
      };
      var options = Options(client, TimeSpan.Zero);
      options.StreamConnectTimeout = TimeSpan.FromMilliseconds(200);
      options.ReconnectPolicy = Quickly();
      var config = Config(ClientKey, options).UseStreaming();
      await config.Init().WaitAsync(TimeSpan.FromSeconds(4));
      Assert.That(config.NewContext()["pastry"].StringValue, Is.EqualTo("tofu"));
    }

    private sealed class WaitsWhenCancelled : DelegatingHandler
    {
      public Action Cancelled = () => { };
      public WaitsWhenCancelled() : base(new SocketsHttpHandler {UseProxy = false}) { }

      protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
      {
        using (cancel.Register(() => Cancelled())) return await base.SendAsync(request, cancel);
      }
    }

    // no_locks: nor is a cancelled request's client called in the context's turn
    [Test]
    public async Task CancellingARequestCanWaitForTheNewPlansFlag([Values("streaming", "passive", "active", "own server")] string how,
      [Values] bool fails)
    {
      Server.Handler = async r =>
      {
        if (PlanOf(r) == "paid") await r.Hold();
        else if (how != "streaming") await r.Answer(200, Body(how, PlanOf(r)));
        else
        {
          await r.OpenStream();
          await r.Event("features", $"[{Feature(value: $"\"{PlanOf(r)}\"")}]");
          await r.Hold();
        }
      };
      var handler = new WaitsWhenCancelled();
      var options = new ConnectionOptions {HttpClient = new HttpClient(handler) {Timeout = Timeout.InfiniteTimeSpan}};
      var config = how == "streaming" ? Config(ServerKey, options).UseStreaming() : Polling(how, TimeSpan.FromMinutes(1), options);
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromSeconds(1)});
      await provider.InitializeAsync(On("free"));
      var got = new ConcurrentQueue<string>();
      handler.Cancelled = () =>
      {
        if (fails) throw new InvalidOperationException("keep silent");
        var read = provider.ResolveStringValueAsync("pastry", "x", On("gold"));
        got.Enqueue(read.Wait(TimeSpan.FromSeconds(4)) ? read.Result.Value : "it hung");
      };
      _ = config.NewContext().UserKey("ling").Attr("plan", "paid").Build();
      await Eventually(() => Server.Requests.Any(r => PlanOf(r) == "paid"));
      await Task.Delay(30);
      var gold = await Task.Run(() => provider.ResolveStringValueAsync("pastry", "x", On("gold"))).WaitAsync(TimeSpan.FromSeconds(3));
      Assert.That(gold.Value, Is.EqualTo("gold"));
      if (!fails) await Eventually(() => got.Count > 0);
      Assert.That(got, Is.All.EqualTo("gold"));
      await provider.ShutdownAsync();
    }

    // context-changed-by-a-listener, changed_back: a server that knows its ETag would say that nothing has changed
    [Test]
    public async Task APlanChangedStraightBackIsAskedForWithoutAnETag([Values("passive", "active", "own server")] string how)
    {
      Server.Handler = r =>
      {
        var etag = $"\"{PlanOf(r)}-char-siu\"";
        return r.Header("If-None-Match") != null ? r.Answer(304) : r.Answer(200, Body(how, PlanOf(r)), "ETag: " + etag);
      };
      var config = Polling(how, TimeSpan.FromMinutes(1), new ConnectionOptions());
      await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      Task back = null;
      config.Repository.ReadynessHandler += (sender, now) =>
      {
        if (now == Readyness.Stale && back == null) back = config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      };
      await config.NewContext().UserKey("ling").Attr("plan", "paid").Build();
      await Eventually(() => back != null);
      await back;
      await Eventually(() => config.Readyness == Readyness.Ready);
      Assert.That(config.NewContext()["pastry"].StringValue, Is.EqualTo("free"));
      Assert.That(Server.Requests.Count(r => PlanOf(r) == "free"), Is.EqualTo(2));
      Assert.That(Server.Requests.All(r => r.Header("If-None-Match") == null));
    }

    // context-changed-by-a-listener, threads: the connection is told of the older change after the newer one
    [Test]
    public async Task AnOlderChangeHeldUpDoesNotUndoTheNewer([Values("streaming", "passive", "active", "own server", "own")] string how)
    {
      Server.Handler = async r =>
      {
        if (how != "streaming")
        {
          await r.Answer(200, Body(how, PlanOf(r)));
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature(value: $"\"{PlanOf(r)}\"")}]");
        await r.Hold();
      };
      var config = how == "streaming" ? Config(ServerKey).UseStreaming() : Polling(how, TimeSpan.FromMinutes(1), new ConnectionOptions());
      var told = new ConcurrentQueue<string>();
      if (how == "own") config.EdgeService = new Yours {Changing = told.Enqueue};
      await config.NewContext().UserKey("ling").Attr("plan", "free").Build();

      var repository = (FeatureHubRepository) config.Repository;
      repository.ContextChanging("userkey=ling,plan=paid"); // and then that thread is held up
      await config.NewContext().UserKey("ling").Attr("plan", "gold").Build();
      await config.ChangeContext(config.EdgeService, "userkey=ling,plan=paid");
      Assert.That(repository.HeaderWanted, Does.Contain("gold"));
      if (how == "own")
      {
        Assert.That(told.Last(), Does.Contain("gold"));
        return;
      }

      await Task.Delay(50);
      Assert.That(config.NewContext()["pastry"].StringValue, Is.EqualTo("gold"));
      Assert.That(PlanOf(Server.Requests.Last()), Is.EqualTo("gold"));
    }

    private sealed class Yours : IEdgeService, IFeatureStore
    {
      public Action<string> Changing = _ => { };
      public Func<Task> Closing = () => Task.CompletedTask;
      public int Closed;
      public bool Replaced;
      public bool ClientEvaluation => false;
      public bool IsRequiresReplacementOnHeaderChange => Replaced;
      public bool Connected => true;
      public Task Attach(FeatureStoreTarget target) => Task.CompletedTask;
      public Task Poll() => Task.CompletedTask;

      public Task ContextChange(string newHeader)
      {
        Changing(newHeader);
        return Task.CompletedTask;
      }

      public void Close() => ((IFeatureStore) this).Close().GetAwaiter().GetResult();

      Task IFeatureStore.Close()
      {
        Interlocked.Increment(ref Closed);
        return Closing();
      }
    }

    // listeners-still-true, closing
    [Test]
    public async Task EverythingYoursIsClosedOnceThoughOneFails([Values("store", "connection")] string first,
      [Values("fails", "fails later", "closes the configuration")] string how, [Values] bool byProvider)
    {
      var config = Config(ClientKey);
      Func<Task> closing = how == "fails" ? () => throw new InvalidOperationException("keep silent")
        : how == "fails later" ? async () => { await Task.Yield(); throw new InvalidOperationException("keep silent"); }
        : () => config.Close();
      Yours connection = new Yours(), other = new Yours(), store = new Yours(), last = new Yours();
      (first == "store" ? store : connection).Closing = closing;
      if (first == "connection") other.Closing = closing;
      config.AddStore(store).AddStore(last);

      // a context can have a connection of its own, as it fills another repository
      var before = FeatureHubConfig.defaultEdgeProvider;
      try
      {
        FeatureHubConfig.defaultEdgeProvider = (repository, c) => repository == config.Repository ? connection : other;
        var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(50)});
        _ = config.NewContext(new FeatureHubRepository())["pastry"];
        if (byProvider) Assert.CatchAsync(() => provider.InitializeAsync(EvaluationContext.Empty));
        else
        {
          _ = config.EdgeService;
          await config.AttachStores();
        }

        await (byProvider ? provider.ShutdownAsync() : config.Close()).WaitAsync(TimeSpan.FromSeconds(3));
        await config.Close();
      }
      finally
      {
        FeatureHubConfig.defaultEdgeProvider = before;
      }

      Assert.That(new[] {connection.Closed, other.Closed, store.Closed, last.Closed}, Is.EqualTo(new[] {1, 1, 1, 1}));
    }

    [Test]
    public async Task AContextsOwnConnectionIsClosedOnce([Values] bool configFirst)
    {
      var config = Config(ClientKey);
      var own = new Yours();
      var before = FeatureHubConfig.defaultEdgeProvider;
      FeatureHubConfig.defaultEdgeProvider = (repository, c) => own;
      try
      {
        var context = config.NewContext(new FeatureHubRepository());
        if (configFirst) await config.Close();
        context.Close();
        context.Close();
        await config.Close();
      }
      finally
      {
        FeatureHubConfig.defaultEdgeProvider = before;
      }

      Assert.That(own.Closed, Is.EqualTo(1));
    }

    [Test]
    public async Task AStoreAddedTwiceIsClosedOnce()
    {
      var store = new Yours();
      var config = Config(ClientKey).AddStore(store).AddStore(store);
      await config.AttachStores();
      await config.Close();
      Assert.That(store.Closed, Is.EqualTo(1));
    }

    // replacing one that fails to close still uses the new one
    [Test]
    public async Task AConnectionThatFailsToCloseIsStillReplaced([Values("null", "mode")] string how)
    {
      var config = Config(ClientKey).UsePassivePolling(TimeSpan.FromMinutes(1));
      config.EdgeService = new Yours {Closing = () => throw new InvalidOperationException("keep silent")};
      config.Repository.Notify(SSEResultState.Features, $"[{Feature(value: "\"isaan\"")}]");
      ((FeatureHubRepository) config.Repository).MarkEnvironmentStale();
      Assert.That(config.EnvironmentStale);
      if (how == "null") config.EdgeService = null;
      else config.UseActivePolling(TimeSpan.FromMinutes(1));
      Assert.That(config.EnvironmentStale, Is.False);
      await config.Init();
      await Eventually(() => config.NewContext()["pastry"].StringValue == "tofu");
    }

    // polling-zero-interval, 1.28.17: a running provider, whose replaced connection's only request failed
    [Test]
    public async Task InitialisingAgainAsksOnceMoreForTheCurrentPlan([Values("passive", "active", "own server")] string how,
      [Values("no key", "the user's", "directly")] string by, [Values] bool planChanges)
    {
      var fails = false;
      Server.Handler = r => fails ? r.Answer(503) : r.Answer(200, Body(how, $"{PlanOf(r)} {r.Number}"));
      var config = Polling(how, TimeSpan.Zero, new ConnectionOptions());
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromSeconds(1)});
      await provider.InitializeAsync(On("free"));
      if (planChanges) await provider.ResolveStringValueAsync("pastry", "x", On("paid"));
      var plan = planChanges ? "paid" : "free";
      var before = Server.Requests.Length;
      async Task Again()
      {
        if (by == "directly") await config.Init();
        else await provider.InitializeAsync(by == "no key" ? EvaluationContext.Empty : On("free"));
      }

      await Again();
      await Task.Delay(100);
      Assert.That(Server.Requests.Length, Is.EqualTo(before), "the connection in use has its features");

      fails = true;
      if (how == "active") config.UseActivePolling(TimeSpan.Zero);
      else config.UsePassivePolling(TimeSpan.Zero);
      _ = config.PollSafely(); // as a flag does
      await Eventually(() => Server.Requests.Length == before + 1);
      await Task.Delay(50);
      fails = false;
      await Again();
      await Eventually(() => Server.Requests.Length == before + 2, "it asks once more", 1000);
      // it was Ready all along, with the last connection's features
      await Eventually(() => config.NewContext()["pastry"].StringValue == $"{plan} {before + 2}", "its features are read");
      Assert.That((await provider.ResolveStringValueAsync("pastry", "x", On(plan))).Value, Is.EqualTo($"{plan} {before + 2}"));
      await Again();
      await Task.Delay(100);
      Assert.That(Server.Requests.Length, Is.EqualTo(before + 2));
      Assert.That(PlanOf(Server.Requests.Last()), Is.EqualTo(plan));
      await provider.ShutdownAsync();
    }

    // one that worked for an earlier plan counts, and the next flag for the new plan asks again
    [Test]
    public async Task InitialisingAgainMakesNoRequestOnceOneHasSucceeded()
    {
      Server.Handler = r => PlanOf(r) == "paid" ? r.Answer(503) : r.Answer(200, Body("passive", PlanOf(r)));
      var config = Polling("passive", TimeSpan.Zero, new ConnectionOptions());
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromSeconds(1)});
      await provider.InitializeAsync(On("free"));
      await provider.ResolveStringValueAsync("pastry", "x", On("paid"));
      var before = Server.Requests.Length;
      await provider.InitializeAsync(EvaluationContext.Empty);
      await Task.Delay(100);
      Assert.That(Server.Requests.Length, Is.EqualTo(before));
      await provider.ShutdownAsync();
    }

    // the connection of the application's own changes the plan again as it is closed
    [Test]
    public async Task AConnectionCanChangeThePlanAsItIsClosed([Values] bool nextIsOurs, [Values("plan", "replaced")] string closedBy)
    {
      Server.Handler = r => r.Answer(200, Body("passive", PlanOf(r)));
      var config = Config(ServerKey).UsePassivePolling(TimeSpan.FromMinutes(1));
      var told = new ConcurrentQueue<string>();
      var next = new Yours {Changing = told.Enqueue};
      var closing = 0;
      var first = new Yours {Replaced = closedBy == "plan"};
      first.Closing = () =>
      {
        if (Interlocked.Increment(ref closing) > 1) return Task.CompletedTask;
        if (nextIsOurs) config.EdgeService = null;
        else config.EdgeService = next;
        return Task.Run(() => config.NewContext().UserKey("ling").Attr("plan", "gold").Build());
      };
      config.EdgeService = first;
      var context = await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      if (closedBy == "replaced")
      {
        ((FeatureHubRepository) config.Repository).ContextChanging("userkey=ling,plan=paid");
        config.EdgeService = null;
      }
      else
      {
        await context.Attr("plan", "paid").Build().WaitAsync(TimeSpan.FromSeconds(3));
      }

      await config.Poll();
      Assert.That(((FeatureHubRepository) config.Repository).HeaderWanted, Does.Contain("gold"));
      if (nextIsOurs) Assert.That(PlanOf(Server.Requests.Last()), Is.EqualTo("gold"));
      else Assert.That(told.Last(), Does.Contain("gold"));
    }

    // the plan set again once its features have come, while another is queued
    [Test]
    public async Task ThePlanSetLastIsTheLastRequested([Values("passive", "active", "own server")] string how)
    {
      Server.Handler = async r =>
      {
        await Task.Delay(50);
        await r.Answer(200, Body(how, PlanOf(r)));
      };
      var config = Polling(how, TimeSpan.FromMinutes(1), new ConnectionOptions());
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromSeconds(2)});
      await provider.InitializeAsync(On("free"));
      var paid = provider.ResolveStringValueAsync("pastry", "x", On("paid"));
      var gold = provider.ResolveStringValueAsync("pastry", "x", On("gold"));
      Assert.That((await paid).Value, Is.EqualTo("paid"));
      var again = provider.ResolveStringValueAsync("pastry", "x", On("paid"));
      Assert.That(((await gold).Value, (await again).Value), Is.EqualTo(("gold", "paid")));
      Assert.That(Server.Requests.Select(PlanOf), Is.EqualTo(new[] {"free", "paid", "gold", "paid"}));
      await provider.ShutdownAsync();
    }

    private sealed class Intercepting : IValueInterceptor
    {
      public Func<string, object> Value;

      public bool TryGetValue(string key, FeatureState feature, out object value)
      {
        value = Value(key);
        return value != null;
      }
    }

    // listeners-still-true: an interceptor is called outside the context's turn, and with no lock
    [Test]
    public async Task AnInterceptorCanReadAFlagForTheUsersOtherPlan([Values("streaming", "passive", "active", "own server")] string how,
      [Values] bool several)
    {
      Server.Handler = async r =>
      {
        var features = $"{Feature(value: $"\"{PlanOf(r)}\"")},{Feature("bun", $"\"{PlanOf(r)}\"")}";
        if (how != "streaming")
        {
          await r.Answer(200, how == "own server" ? $"{{\"features\":[{features}]}}" : Environment(features));
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{features}]");
        await r.Hold();
      };
      var config = how == "streaming" ? Config(ServerKey).UseStreaming() : Polling(how, TimeSpan.FromMinutes(1), new ConnectionOptions());
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromSeconds(2)});
      config.AddValueInterceptor(new Intercepting
      {
        Value = key => key != "pastry" ? null
          : "abu " + Task.Run(() => provider.ResolveStringValueAsync("bun", "x", On("gold"))).GetAwaiter().GetResult().Value
      });
      await provider.InitializeAsync(On("free"));
      var clock = Stopwatch.StartNew();
      var reads = Enumerable.Range(0, several ? 3 : 1).Select(_ => provider.ResolveStringValueAsync("pastry", "x", On("paid"))).ToList();
      foreach (var read in reads) Assert.That((await read.WaitAsync(TimeSpan.FromSeconds(8))).Value, Is.EqualTo("abu gold"));
      Assert.That(clock.Elapsed.TotalSeconds, Is.LessThan(1.5));
      await provider.ShutdownAsync();
    }

    // an overtaken read never has the plan changed back, also once it is time to poll again
    [Test]
    public async Task NoRequestForAnOvertakenPlanFollows()
    {
      Server.Handler = r => r.Answer(200, Body("passive", PlanOf(r)));
      var config = Polling("passive", TimeSpan.FromMilliseconds(100), new ConnectionOptions());
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromSeconds(2)});
      await provider.InitializeAsync(On("free"));
      Task gold = null;
      config.Repository.ReadynessHandler += (sender, now) =>
      {
        if (gold == null && now == Readyness.Stale) gold = config.NewContext().UserKey("ling").Attr("plan", "gold").Build();
      };
      var paid = await provider.ResolveStringValueAsync("pastry", "x", On("paid"));
      Assert.That(paid.Value, Is.EqualTo("paid").Or.EqualTo("x"));
      await Eventually(() => gold != null);
      await gold;
      for (var i = 0; i < 4; i++)
      {
        await Task.Delay(110);
        _ = config.PollSafely(); // as a flag does
        Assert.That(config.NewContext()["pastry"].StringValue, Is.EqualTo("gold"));
      }

      var plans = Server.Requests.Select(PlanOf).ToList();
      Assert.That(plans.Skip(plans.IndexOf("gold")).Distinct(), Is.EqualTo(new[] {"gold"}));
      await provider.ShutdownAsync();
    }
  }
}
