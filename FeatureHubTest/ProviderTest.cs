using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using NUnit.Framework;
using OpenFeature;
using OpenFeature.Constant;
using OpenFeature.Error;
using OpenFeature.Model;

namespace FeatureHubTest
{
  /// <summary>
  /// The provider through the OpenFeature SDK, as an application uses it.
  /// </summary>
  class ProviderTest : ServerTest
  {
    private const string Strategies =
      ",\"fp\":{\"shop\":\"omu&co\",\"featureVersion\":\"99\"},\"strategies\":[" +
      "{\"id\":\"chago\",\"value\":\"mango\",\"attributes\":[{\"conditional\":\"NOT_EQUALS\",\"fieldName\":\"country\",\"values\":[\"thailand\"],\"type\":\"STRING\"}]}," +
      "{\"id\":\"omu-co\",\"value\":\"durian\",\"percentage\":1000000,\"attributes\":[]}]";

    private string _domain;
    private ConcurrentQueue<string> _events;
    private FeatureClient _client;
    private readonly List<FeatureHubProvider> _providers = new List<FeatureHubProvider>();

    [SetUp]
    public void Setup()
    {
      _domain = Guid.NewGuid().ToString();
      _events = new ConcurrentQueue<string>();
      _client = Api.Instance.GetClient(_domain);
      foreach (ProviderEventTypes type in Enum.GetValues(typeof(ProviderEventTypes)))
      {
        _client.AddHandler(type, e =>
        {
          if (e.ProviderName == "FeatureHub") _events.Enqueue($"{type}{(e.FlagsChanged == null ? "" : " " + string.Join(",", e.FlagsChanged))}".Replace("Provider", ""));
        });
      }
    }

    [TearDown]
    public async Task Shutdown()
    {
      foreach (var provider in _providers) await provider.ShutdownAsync();
      _providers.Clear();
    }

    private async Task<FeatureHubProvider> Provide(EdgeFeatureHubConfig config, int waitForReady = 2000)
    {
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(waitForReady)});
      _providers.Add(provider);
      await Api.Instance.SetProviderAsync(_domain, provider);
      return provider;
    }

    private EdgeFeatureHubConfig Polling(string key = ClientKey, int milliseconds = 60000) =>
      Config(key).UsePassivePolling(TimeSpan.FromMilliseconds(milliseconds));

    private static EvaluationContext Context(string user, string country = null)
    {
      var context = EvaluationContext.Builder().SetTargetingKey(user);
      if (country != null) context.Set("Country", country);
      return context.Build();
    }

    private static string Summary<T>(FlagEvaluationDetails<T> d) =>
      $"{d.Value} {d.Reason} {d.Variant ?? "-"}{(d.ErrorType == ErrorType.None ? "" : " " + d.ErrorType)}";

    [Test]
    public async Task ResolvesEveryKindOfFlag()
    {
      Server.Handler = r => r.Answer(200, Environment(string.Join(",",
        Feature("title", "\"plain\"", 4, more: Strategies), Feature("on", "true", type: "BOOLEAN"), Feature("three", "3.0", type: "NUMBER"),
        Feature("half", "1.5", type: "NUMBER"), Feature("big", "3000000000", type: "NUMBER"),
        Feature("menu", "\"{\\\"shop\\\":{\\\"open\\\":true,\\\"sizes\\\":[1,2.5,null]},\\\"on\\\":\\\"2026-11-17T02:47:28Z\\\"}\"", type: "JSON"),
        Feature("list", "\"[1]\"", type: "JSON"), Feature("bad", "\"{not json\"", type: "JSON"), Feature("empty", "null"),
        Feature("server", "\"durian\"", more: ",\"v\":\"omu-co\""))));
      await Provide(Polling());
      var ling = Context("lingling", "thailand");

      Assert.That(Summary(await _client.GetStringDetailsAsync("title", "x", ling)), Is.EqualTo("durian SPLIT omu-co"));
      Assert.That(Summary(await _client.GetStringDetailsAsync("title", "x", Context("orm", "new_zealand"))), Is.EqualTo("mango TARGETING_MATCH chago"));
      Assert.That(Summary(await _client.GetStringDetailsAsync("title", "x")), Is.EqualTo("plain STATIC -"));
      Assert.That(Summary(await _client.GetStringDetailsAsync("server", "x")), Is.EqualTo("durian TARGETING_MATCH omu-co"));
      Assert.That(Summary(await _client.GetBooleanDetailsAsync("on", false)), Is.EqualTo("True STATIC -"));
      Assert.That(Summary(await _client.GetIntegerDetailsAsync("three", 1)), Is.EqualTo("3 STATIC -"));
      Assert.That(Summary(await _client.GetIntegerDetailsAsync("half", 1)), Is.EqualTo("1 ERROR - TypeMismatch"));
      Assert.That(Summary(await _client.GetIntegerDetailsAsync("big", 1)), Is.EqualTo("1 ERROR - TypeMismatch"));
      Assert.That(await _client.GetDoubleValueAsync("half", 1), Is.EqualTo(1.5));
      Assert.That(Summary(await _client.GetBooleanDetailsAsync("empty", true)), Is.EqualTo("True ERROR - TypeMismatch"));
      Assert.That(Summary(await _client.GetStringDetailsAsync("empty", "x")), Is.EqualTo("x DISABLED -"));
      Assert.That(Summary(await _client.GetStringDetailsAsync("nowhere", "x")), Is.EqualTo("x ERROR - FlagNotFound"));

      var menu = (await _client.GetObjectValueAsync("menu", new Value())).AsStructure;
      Assert.That(menu.GetValue("shop").AsStructure.GetValue("sizes").AsList.Select(v => v.AsDouble), Is.EqualTo(new double?[] {1, 2.5, null}));
      Assert.That(menu.GetValue("on").AsString, Is.EqualTo("2026-11-17T02:47:28Z"));
      Assert.That((await _client.GetObjectDetailsAsync("list", new Value())).ErrorType, Is.EqualTo(ErrorType.TypeMismatch));
      Assert.That((await _client.GetObjectDetailsAsync("bad", new Value())).ErrorType, Is.EqualTo(ErrorType.ParseError));

      var metadata = (await _client.GetStringDetailsAsync("title", "x", ling)).FlagMetadata;
      Assert.That((metadata.GetInt("featureVersion"), metadata.GetString("featureType"), metadata.GetString("shop")), Is.EqualTo((4, "STRING", "omu&co")));

      var nested = EvaluationContext.Builder().Set("shop", new Structure(new Dictionary<string, Value>())).Build();
      Assert.That(Summary(await _client.GetStringDetailsAsync("title", "x", nested)), Is.EqualTo("x ERROR - InvalidContext"));
    }

    [Test]
    public async Task InterceptedValuesAreConverted()
    {
      Server.Handler = r => r.Answer(200, Environment(Feature("on", "false", type: "BOOLEAN") + "," + Feature("seven", "1", type: "NUMBER")));
      var config = Polling();
      await Provide(config);
      config.AddValueInterceptor(new RepositoryStateTest.Always("7"));
      Assert.That(Summary(await _client.GetIntegerDetailsAsync("seven", 0)), Is.EqualTo("7 STATIC -"));
      Assert.That(Summary(await _client.GetBooleanDetailsAsync("on", true)), Is.EqualTo("True ERROR - TypeMismatch"));
      Assert.That(Summary(await _client.GetIntegerDetailsAsync("nowhere", 0)), Is.EqualTo("0 ERROR - FlagNotFound"));
    }

    [Test]
    public async Task EventsFollowAStream()
    {
      Server.Handler = async r =>
      {
        await r.OpenStream();
        await r.Event("features", $"[{Feature()}]", "1");
        await Task.Delay(200);
        await r.Event("features", $"[{Feature()}]", "1");
        await r.Event("feature", Feature("fiona"), "2");
        await r.Event("config", "{\"edge.stale\":true}");
        await r.Hold();
      };
      await Provide(Config());
      await Eventually(() => _events.Contains("Stale"));
      await Task.Delay(50);
      Assert.That(_events, Is.EqualTo(new[] {"Ready", "ConfigurationChanged fiona", "Stale"}));
      Assert.That(_client.ProviderStatus, Is.EqualTo(ProviderStatus.Stale));
      Assert.That(Summary(await _client.GetStringDetailsAsync("pastry", "x")), Is.EqualTo("tofu STATIC -"));
    }

    [Test]
    public async Task AnEnvironmentThatIsAlreadyStaleIsReadyThenStale()
    {
      Server.Handler = r => r.Answer(236, Environment());
      await Provide(Polling());
      Assert.That(_client.ProviderStatus, Is.EqualTo(ProviderStatus.Ready));
      await Eventually(() => _events.Count == 2);
      Assert.That(_events, Is.EqualTo(new[] {"Ready", "Stale"}));
    }

    [Test]
    public async Task ARejectionIsFatal()
    {
      Server.Handler = r => r.Answer(403);
      await Provide(Polling());
      Assert.That(_client.ProviderStatus, Is.EqualTo(ProviderStatus.Fatal));
      Assert.That((await _client.GetStringDetailsAsync("pastry", "x")).ErrorType, Is.EqualTo(ErrorType.ProviderFatal));

      await Provide(Track(EdgeFeatureHubConfig.ForFeaturesUrl(Server.Url)));
      Assert.That(_client.ProviderStatus, Is.EqualTo(ProviderStatus.Fatal), "there is no interval");
    }

    [Test]
    public async Task ASlowStartIsAnErrorThenReady()
    {
      var release = new TaskCompletionSource<bool>();
      Server.Handler = async r =>
      {
        await release.Task;
        await r.Answer(200, Environment());
      };
      await Provide(Polling(), 50);
      Assert.That(_client.ProviderStatus, Is.EqualTo(ProviderStatus.Error));
      Assert.That(Summary(await _client.GetStringDetailsAsync("pastry", "x")), Is.EqualTo("x ERROR - ProviderNotReady"));

      release.SetResult(true);
      await Eventually(() => _client.ProviderStatus == ProviderStatus.Ready);
      Assert.That(await _client.GetStringValueAsync("pastry", "x"), Is.EqualTo("tofu"));
      Assert.That(_events, Is.EqualTo(new[] {"Error", "Ready"}));
    }

    // ready-after-timeout
    [Test]
    public async Task AnOutageAtTheStartIsRecoveredFrom([Values] ConnectionMode mode, [Values(ClientKey, ServerKey)] string key)
    {
      var up = false;
      Server.Handler = async r =>
      {
        if (!up)
        {
          await r.Answer(503);
        }
        else if (mode != ConnectionMode.Streaming)
        {
          await r.Answer(200, Environment());
        }
        else
        {
          await r.OpenStream();
          await r.Event("features", $"[{Feature()}]");
          await r.Hold();
        }
      };
      var interval = TimeSpan.FromMilliseconds(100);
      var config = Config(key, new ConnectionOptions {ReconnectPolicy = Quickly()});
      if (mode == ConnectionMode.ActivePolling) config.UseActivePolling(interval);
      if (mode == ConnectionMode.PassivePolling) config.UsePassivePolling(interval);
      await Provide(config, 50);
      Assert.That(_client.ProviderStatus, Is.EqualTo(ProviderStatus.Error));

      if (mode == ConnectionMode.PassivePolling)
      {
        await Task.Delay(120);
        Assert.That(Server.Requests.Length, Is.EqualTo(1), "nothing has asked");
        // it is asked at most once an interval
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => _client.GetStringValueAsync("pastry", "x")));
        await Eventually(() => Server.Requests.Length == 2);
        await Task.Delay(20);
        await _client.GetStringValueAsync("pastry", "x");
        Assert.That(Server.Requests.Length, Is.EqualTo(2));
      }

      up = true;
      await Eventually(() => _client.GetStringValueAsync("pastry", "x").Result == "tofu");
      await Eventually(() => _client.ProviderStatus == ProviderStatus.Ready);
      Assert.That(_events, Is.EqualTo(new[] {"Error", "Ready"}));
    }

    [Test]
    public async Task WaitingWithNoLimitAsksAgain([Values(ClientKey, ServerKey)] string key)
    {
      Server.Handler = r => r.Number < 3 ? r.Answer(503) : r.Answer(200, Environment());
      var provided = Provide(Polling(key, 100), Timeout.Infinite);
      Assert.That(await Task.WhenAny(provided, Task.Delay(5000)), Is.SameAs(provided));
      Assert.That(_client.ProviderStatus, Is.EqualTo(ProviderStatus.Ready));
      Assert.That(Server.Requests.Length, Is.EqualTo(3));
      Assert.That(Server.Requests[2].At - Server.Requests[1].At, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(95)));
    }

    [Test]
    public async Task ShuttingDownEndsAWaitWithNoLimit()
    {
      Server.Handler = r => r.Answer(503);
      var provider = new FeatureHubProvider(Polling(), new FeatureHubProviderOptions {WaitForReady = Timeout.InfiniteTimeSpan});
      var initialised = provider.InitializeAsync(EvaluationContext.Empty);
      await Eventually(() => Server.Requests.Length == 1);
      await provider.ShutdownAsync();
      Assert.That(await Task.WhenAny(initialised, Task.Delay(5000)), Is.SameAs(initialised));
      Assert.That(initialised.IsCanceled);
    }

    [Test]
    public async Task AContextWhoseRequestFailedIsAskedForAgain()
    {
      var asked = 0;
      Server.Handler = r => r.Header("x-featurehub") == "userkey=orm" && Interlocked.Increment(ref asked) == 1 ? r.Answer(503) : Echo(r);
      await Provide(Polling(ServerKey, 100), 50);
      Assert.That(Summary(await _client.GetStringDetailsAsync("pastry", "x", Context("orm"))), Is.EqualTo("x ERROR - ProviderNotReady"));
      await Task.Delay(120);
      await Eventually(() => _client.GetStringValueAsync("pastry", "x", Context("orm")).Result == "userkey=orm");
      Assert.That(Server.Requests.Count(r => r.Header("x-featurehub") == "userkey=orm"), Is.EqualTo(2));
    }

    [Test]
    public async Task AValueThatChangesWithNoNewVersionIsAnEventButANewContextIsNot()
    {
      var value = "tofu";
      Server.Handler = r => r.Answer(200, Environment(Feature(value: $"\"{value} {r.Header("x-featurehub")}\"")));
      await Provide(Config(ServerKey).UseActivePolling(TimeSpan.FromMilliseconds(50)));
      Assert.That(await _client.GetStringValueAsync("pastry", "x", Context("ling")), Is.EqualTo("tofu userkey=ling"));
      Assert.That(await _client.GetStringValueAsync("pastry", "x", Context("orm")), Is.EqualTo("tofu userkey=orm"));
      await Task.Delay(200);
      Assert.That(_events, Is.EqualTo(new[] {"Ready"}));

      value = "char-siu";
      await Eventually(() => _events.Count == 2);
      await Task.Delay(100);
      Assert.That(_events, Is.EqualTo(new[] {"Ready", "ConfigurationChanged pastry"}));
    }

    private class Unreliable : IEdgeService
    {
      public Func<Task> OnPoll = () => Task.CompletedTask;
      public bool ClientEvaluation => true;
      public bool IsRequiresReplacementOnHeaderChange => false;
      public Task ContextChange(string header) => Task.CompletedTask;
      public Task Poll() => OnPoll();

      public void Close()
      {
      }
    }

    [Test]
    public async Task AConnectionOfYourOwnThatFailsToRefreshIsLogged([Values("now", "later", "null")] string fails,
      [Values(ClientKey, ServerKey)] string key)
    {
      var logged = new ConcurrentQueue<string>();
      EventHandler<ExceptionEvent> logger = (s, e) => logged.Enqueue(e.Exception.ToString());
      FeatureLogging.ExceptionLogger += logger;
      try
      {
        var edge = new Unreliable();
        var config = Config(key);
        config.EdgeService = edge;
        config.Repository.Notify(SSEResultState.Features, $"[{Feature()}]");
        await Provide(config);
        var context = await config.NewContext().Build();

        edge.OnPoll = () => fails == "now" ? throw new InvalidOperationException("always wonder")
          : fails == "null" ? null
          : Task.Run(async () =>
          {
            await Task.Delay(10);
            throw new InvalidOperationException("always wonder");
          });
        Assert.That(context["pastry"].StringValue, Is.EqualTo("tofu"));
        Assert.That(Summary(await _client.GetStringDetailsAsync("pastry", "x")), Is.EqualTo("tofu STATIC -"));

        var times = fails == "null" ? 0 : 2;
        await Eventually(() => logged.Count(m => m.Contains("always wonder")) == times);
      }
      finally
      {
        FeatureLogging.ExceptionLogger -= logger;
      }
    }

    [Test]
    public async Task PassivePollingIsWaitedFor()
    {
      Server.Handler = r => r.Answer(200, Environment(Feature(value: $"\"{r.Number}\"", version: r.Number)));
      await Provide(Polling(milliseconds: 100));
      Assert.That(await _client.GetStringValueAsync("pastry", "x"), Is.EqualTo("1"));
      await Task.Delay(120);
      Assert.That(await _client.GetStringValueAsync("pastry", "x"), Is.EqualTo("2"));
    }

    private static Task Echo(FakeRequest r) =>
      r.Answer(200, Environment(Feature(value: $"\"{r.Header("x-featurehub")}\"")));

    [Test]
    public async Task AServerEvaluatedKeyNeverMixesContexts()
    {
      Server.Handler = async r =>
      {
        await Task.Delay(5);
        await Echo(r);
      };
      await Provide(Polling(ServerKey));
      var users = Enumerable.Range(0, 30).Select(i => i % 3 == 0 ? "ling" : i % 3 == 1 ? "orm" : "chago").ToList();
      var values = await Task.WhenAll(users.Select(u => _client.GetStringValueAsync("pastry", "x", Context(u))));
      Assert.That(values, Is.EqualTo(users.Select(u => "userkey=" + u)));
      Assert.That(_events, Has.None.EqualTo("Stale"));
    }

    // thousands of requests a second would use every port the computer has
    private class EchoInMemory : HttpMessageHandler
    {
      protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
      {
        await Task.Yield();
        cancel.ThrowIfCancellationRequested();
        var context = request.Headers.TryGetValues("x-featurehub", out var values) ? values.Single() : "";
        return new HttpResponseMessage {Content = new StringContent(Environment(Feature(value: $"\"{context}\"")))};
      }
    }

    [Test]
    public async Task ReadingNeverGivesAnotherContextsValue([Values] bool applicationChangesItToo)
    {
      var config = Config(ServerKey, new ConnectionOptions {HttpClient = new HttpClient(new EchoInMemory())})
        .UsePassivePolling(TimeSpan.FromMinutes(1));
      await Provide(config, 200);
      var stop = Stopwatch.StartNew();
      bool Running() => stop.ElapsedMilliseconds < 2000;
      var wrong = new ConcurrentQueue<string>();
      var right = 0;

      var readers = Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
      {
        var user = i % 2 == 0 ? "ling" : "orm";
        while (Running())
        {
          var value = await _client.GetStringValueAsync("pastry", "x", Context(user));
          if (value == "userkey=" + user) Interlocked.Increment(ref right);
          else if (value != "x") wrong.Enqueue($"{user} read {value}");
          else await Task.Delay(1); // or an answer at once leaves no thread for the features to arrive on
        }
      })).ToList();
      if (applicationChangesItToo)
      {
        readers.AddRange(new[] {"ling", "orm", "chago"}.Select(user => Task.Run(async () =>
        {
          while (Running()) await config.NewContext().UserKey(user).Build();
        })));
      }

      await Task.WhenAll(readers);
      Assert.That(wrong, Is.Empty, $"{wrong.Count} of {right + wrong.Count}");
      Assert.That(right, Is.GreaterThan(0));
    }

    [Test]
    public async Task AContextThatChangesDuringAReadIsNotTakenForAnother()
    {
      var config = Config(ServerKey);
      config.EdgeService = new Unreliable();
      var repository = (FeatureHubRepository) config.Repository;
      void Arrive(string user)
      {
        repository.ContextChanging("userkey=" + user);
        repository.ForContext("userkey=" + user)
          .Notify(SSEResultState.Features, $"[{Feature(value: $"\"userkey={user}\"")}]");
      }

      Arrive("ling");
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(20)});
      _providers.Add(provider);
      await provider.InitializeAsync(Context("ling"));

      var clock = Stopwatch.StartNew();
      var changing = Task.Run(() =>
      {
        while (clock.ElapsedMilliseconds < 2000)
        {
          Arrive("orm");
          Arrive("ling");
        }
      });
      int right = 0, wrong = 0;
      while (!changing.IsCompleted)
      {
        var read = (await provider.ResolveStringValueAsync("pastry", "x", Context("ling"))).Value;
        if (read == "userkey=ling") right++;
        else if (read != "x") wrong++;
      }

      await changing;
      Assert.That(wrong, Is.EqualTo(0), $"{wrong} of {right + wrong}");
      Assert.That(right, Is.GreaterThan(0));
    }

    [Test]
    public async Task StartingWithAnotherContextNeverGivesTheLastOnesValues([Values] ConnectionMode mode, [Values] bool fails)
    {
      var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Server.Handler = async r =>
      {
        if (r.Header("x-featurehub") == "userkey=orm")
        {
          if (!fails) await release.Task;
          else
          {
            await r.Answer(503);
            return;
          }
        }

        if (mode != ConnectionMode.Streaming)
        {
          await Echo(r);
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature(value: $"\"{r.Header("x-featurehub")}\"")}]");
        await r.Hold();
      };
      var interval = TimeSpan.FromMinutes(1);
      var config = Config(ServerKey);
      if (mode == ConnectionMode.ActivePolling) config.UseActivePolling(interval);
      if (mode == ConnectionMode.PassivePolling) config.UsePassivePolling(interval);
      await config.NewContext().UserKey("ling").Build();
      await Eventually(() => config.Repository["pastry"].StringValue == "userkey=ling");

      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(100)});
      async Task<string> Read()
      {
        var read = await provider.ResolveStringValueAsync("pastry", "x", Context("orm"));
        return $"{read.Value} {read.ErrorType}";
      }

      var starting = provider.InitializeAsync(Context("orm"));
      Assert.That(await Read(), Is.EqualTo("x ProviderNotReady"));
      Assert.ThrowsAsync<GeneralException>(() => starting);
      Assert.That(await Read(), Is.EqualTo("x ProviderNotReady"));
      if (fails) return;

      var reading = Read();
      release.SetResult(true);
      Assert.That(await reading, Is.EqualTo("userkey=orm None"));
    }

    [Test]
    public async Task ASlowContextIsNotReadyThenItsOwnAndIsAskedForOnce()
    {
      var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Server.Handler = async r =>
      {
        if (r.Header("x-featurehub") == "userkey=orm") await release.Task;
        await Echo(r);
      };
      await Provide(Polling(ServerKey), 1000);
      Assert.That(Summary(await _client.GetStringDetailsAsync("pastry", "x", Context("orm"))), Is.EqualTo("x ERROR - ProviderNotReady"));
      release.SetResult(true);
      Assert.That(Summary(await _client.GetStringDetailsAsync("pastry", "x", Context("orm"))), Is.EqualTo("userkey=orm STATIC -"));
      Assert.That(Server.Requests.Count(r => r.Header("x-featurehub") == "userkey=orm"), Is.EqualTo(1));
    }

    [Test]
    public async Task OnceStoppedOnlyTheHeldContextResolves()
    {
      Server.Handler = r => r.Header("x-featurehub") == "userkey=orm" ? r.Answer(401) : Echo(r);
      await Provide(Polling(ServerKey));
      Assert.That(await _client.GetStringValueAsync("pastry", "x", Context("ling")), Is.EqualTo("userkey=ling"));
      foreach (var user in new[] {"orm", "chago"})
      {
        Assert.That((await _client.GetStringDetailsAsync("pastry", "x", Context(user))).ErrorType, Is.EqualTo(ErrorType.ProviderNotReady));
      }

      Assert.That(Summary(await _client.GetStringDetailsAsync("pastry", "x", Context("ling"))), Is.EqualTo("userkey=ling STATIC -"));
      Assert.That(Server.Requests.Length, Is.EqualTo(3));
      await Eventually(() => _events.Count(e => e == "Stale") == 1);
    }

    private class Recorder : IUsagePlugin
    {
      public readonly List<UsageEvent> Events = new List<UsageEvent>();
      public void Send(UsageEvent usage) => Events.Add(usage);
    }

    [Test]
    public async Task TrackingRecordsUsageAndNeverFails()
    {
      Server.Handler = Echo;
      var config = Polling(ServerKey);
      var recorder = new Recorder();
      var broken = new Moq.Mock<IUsagePlugin>();
      broken.Setup(p => p.Send(Moq.It.IsAny<UsageEvent>())).Throws<Exception>();
      config.AddUsagePlugin(broken.Object).AddUsagePlugin(recorder);
      new FeatureHubProvider(config).Track("too early");
      var provider = await Provide(config);
      await _client.GetStringValueAsync("pastry", "x", Context("chago"));
      var requests = Server.Requests.Length;

      _client.Track("checkout-complete", Context("lingling", "NZ"), TrackingEventDetails.Builder().SetValue(99.95).Set("currency", "NZD").Build());
      _client.Track("todo-add", EvaluationContext.Builder().Set("session", "s1").Build());
      _client.Track("kwong-pastry", EvaluationContext.Builder().Set("shop", new Structure(new Dictionary<string, Value>())).Build());

      Assert.That(recorder.Events.Select(e => $"{e.Name} {e.UserKey}"), Is.EqualTo(new[] {"checkout-complete lingling", "todo-add s1"}));
      var checkout = recorder.Events[0];
      Assert.That(checkout.ContextAttributes.Single().Key, Is.EqualTo("country"));
      Assert.That((checkout.AdditionalParams["value"], checkout.AdditionalParams["currency"]), Is.EqualTo((99.95, "NZD")));
      Assert.That(checkout.FeatureValues["pastry"], Is.EqualTo("userkey=chago"));
      Assert.That(await _client.GetStringValueAsync("pastry", "x", Context("chago")), Is.EqualTo("userkey=chago"));
      Assert.That(Server.Requests.Length, Is.EqualTo(requests));

      await provider.ShutdownAsync();
      provider.Track("too late");
      Assert.That(recorder.Events.Count, Is.EqualTo(2));
    }

    [Test]
    public async Task ShuttingDownClosesTheConnection()
    {
      Server.Handler = async r =>
      {
        await r.OpenStream();
        await r.Event("features", $"[{Feature()}]");
        await r.Hold();
      };
      var provider = await Provide(Config());
      await provider.ShutdownAsync();
      await Eventually(() => Server.Requests[0].Closed.IsCancellationRequested);
    }
  }
}
