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

    // a server evaluated key is for one user, always, so only their own attributes change
    private static EvaluationContext OnPlan(string plan) => EvaluationContext.Builder().Set("plan", plan).Build();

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

    // replaced-connection-starts-afresh
    [Test]
    public async Task AStaleProviderIsReadyOnceAnotherConnectionWorks([Values] bool setToNull, [Values] bool stale,
      [Values(ServerKey, ClientKey)] string key, [Values] bool streaming)
    {
      var answer = stale ? "stale" : "works";
      Server.Handler = r => answer == "rejects" ? r.Answer(403)
        : r.Answer(answer == "stale" ? 236 : 200, Environment(Feature(value: $"\"{answer} {r.Header("x-featurehub")}\"")));
      // the one it is initialised with, as nothing is fetched for another once it is stale
      var plan = stale ? EvaluationContext.Empty : OnPlan("free");
      var config = Polling(key, 50);
      await Provide(config);
      Task<string> Read() => _client.GetStringValueAsync("pastry", "x", plan);
      async Task Reading(Func<bool> until)
      {
        for (var i = 0; !until() && i < 200; i++)
        {
          await Read();
          await Task.Delay(10);
        }

        Assert.That(until());
      }

      await Read();
      if (!stale) answer = "rejects";
      await Reading(() => _events.Contains("Stale"));
      Assert.That(_client.ProviderStatus, Is.EqualTo(ProviderStatus.Stale));
      var held = await Read();
      Assert.That(held, Does.StartWith(stale ? "stale " : "works "));

      // another that does not answer: what is held is used, without waiting
      Server.Handler = r => r.Hold();
      if (setToNull) config.EdgeService = null;
      else config.UsePassivePolling(TimeSpan.FromMilliseconds(50));
      var clock = Stopwatch.StartNew();
      Assert.That(await Read(), Is.EqualTo(held));
      Assert.That(clock.ElapsedMilliseconds, Is.LessThan(1000));
      Assert.That(_client.ProviderStatus, Is.EqualTo(ProviderStatus.Stale));

      Server.Handler = async r =>
      {
        var feature = Feature(value: $"\"again {r.Header("x-featurehub")}\"");
        if (!streaming)
        {
          await r.Answer(200, Environment(feature));
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{feature}]");
        await r.Hold();
      };
      if (streaming) config.UseStreaming();
      else if (setToNull) config.EdgeService = null;
      else config.UsePassivePolling(TimeSpan.FromMilliseconds(50));
      await Reading(() => _client.ProviderStatus == ProviderStatus.Ready);
      Assert.That(await Read(), Is.EqualTo("again " + (key == ServerKey && !stale ? "plan=free" : "")));
      plan = OnPlan("paid");
      if (key == ServerKey) Assert.That(await Read(), Is.EqualTo("again plan=paid"));
      await Task.Delay(50);
      Assert.That(_events.Where(e => !e.StartsWith("Configuration")), Is.EqualTo(new[] {"Ready", "Stale", "Ready"}));

      ((FeatureHubRepository) config.Repository).MarkEnvironmentStale();
      await Eventually(() => _client.ProviderStatus == ProviderStatus.Stale);
    }

    // it has been STALE all along
    [Test]
    public async Task AStaleProviderWhoseNextConnectionStopsTooIsNotStaleAgain([Values(236, 403)] int first, [Values(ServerKey, ClientKey)] string key)
    {
      Server.Handler = Echo;
      var config = Polling(key, 50);
      await Provide(config);
      if (first == 236) ((FeatureHubRepository) config.Repository).MarkEnvironmentStale();
      Server.Handler = r => r.Answer(403);
      async Task Stopped()
      {
        await Eventually(() =>
        {
          _ = _client.GetStringValueAsync("pastry", "x");
          return config.ConnectionFailed || config.EnvironmentStale;
        });
        await Eventually(() => _client.ProviderStatus == ProviderStatus.Stale);
      }

      await Stopped();
      for (var i = 0; i < 2; i++)
      {
        config.UsePassivePolling(TimeSpan.FromMilliseconds(50));
        Assert.That(config.ConnectionFailed || config.EnvironmentStale, Is.False);
        await Stopped();
      }

      await Task.Delay(200);
      Assert.That(_events.Where(e => !e.StartsWith("Configuration")), Is.EqualTo(new[] {"Ready", "Stale"}));
    }

    [Test]
    public async Task AFatalProviderIsReadyOnceAnotherConnectionWorks([Values] bool late, [Values] bool setToNull,
      [Values(ServerKey, ClientKey)] string key)
    {
      var up = new TaskCompletionSource<bool>();
      if (!late) up.SetResult(true);
      Server.Handler = async r =>
      {
        await up.Task;
        await r.Answer(403);
      };
      var config = Polling(key);
      await Provide(config, late ? 50 : 2000);
      up.TrySetResult(true);
      await Eventually(() => _client.ProviderStatus == ProviderStatus.Fatal);

      Server.Handler = Echo;
      if (setToNull) config.EdgeService = null;
      else config.UsePassivePolling(TimeSpan.FromMinutes(1));
      await Eventually(() => _client.ProviderStatus == ProviderStatus.Ready);
      Assert.That((await _client.GetStringDetailsAsync("pastry", "x")).ErrorType, Is.EqualTo(ErrorType.None));
    }

    private static void Use(EdgeFeatureHubConfig config, ConnectionMode mode)
    {
      if (mode == ConnectionMode.Streaming) config.UseStreaming();
      else if (mode == ConnectionMode.ActivePolling) config.UseActivePolling(TimeSpan.FromMilliseconds(50));
      else config.UsePassivePolling(TimeSpan.FromMilliseconds(50));
    }

    private static async Task EchoInMode(FakeRequest r)
    {
      if (r.Header("Accept") != "text/event-stream")
      {
        await Echo(r);
        return;
      }

      await r.OpenStream();
      await r.Event("features", $"[{Feature()}]");
      await r.Hold();
    }

    private async Task<EdgeFeatureHubConfig> Rejected(string key)
    {
      Server.Handler = r => r.Answer(403);
      var config = Track(new EdgeFeatureHubConfig(Server.Url, key)
        {Options = new ConnectionOptions {ReconnectPolicy = Quickly()}}).UsePassivePolling(TimeSpan.FromMilliseconds(50));
      await Provide(config);
      Assert.That(_client.ProviderStatus, Is.EqualTo(ProviderStatus.Fatal));
      return config;
    }

    // OpenFeature asks a fatal provider for no flags, so nothing but the provider asks again
    [Test]
    public async Task AFatalProviderIsReadyOnceAnotherConnectionWorksAfterFailing([Values] ConnectionMode mode, [Values(1, 3)] int failures,
      [Values(ServerKey, ClientKey)] string key)
    {
      var config = await Rejected(key);
      var asked = 0;
      Server.Handler = r => Interlocked.Increment(ref asked) <= failures ? r.Answer(503) : EchoInMode(r);
      Use(config, mode);
      await Eventually(() => _client.ProviderStatus == ProviderStatus.Ready);
      Assert.That((await _client.GetStringDetailsAsync("pastry", "x")).ErrorType, Is.EqualTo(ErrorType.None));
      Assert.That(_events.Count(e => e == "Ready"), Is.EqualTo(1));
    }

    [Test]
    public async Task AFatalProviderIsReadyOnceTheLastOfSeveralConnectionsWorks([Values] ConnectionMode first, [Values] ConnectionMode last,
      [Values(ServerKey, ClientKey)] string key)
    {
      var config = await Rejected(key);
      var before = Server.Requests.Length;
      Server.Handler = r => r.Hold();
      Use(config, first);
      await Eventually(() => Server.Requests.Length > before);
      Server.Handler = EchoInMode;
      Use(config, last);
      await Eventually(() => _client.ProviderStatus == ProviderStatus.Ready);
      Assert.That((await _client.GetStringDetailsAsync("pastry", "x")).ErrorType, Is.EqualTo(ErrorType.None));
    }

    // providers.events: it is no longer fatal as soon as its connection is replaced, so flags can be asked for
    [Test]
    public async Task AFatalProviderHasAnOrdinaryErrorOnceItsConnectionIsReplaced([Values] bool late, [Values] ConnectionMode mode,
      [Values] bool rejectedAgain, [Values(ServerKey, ClientKey)] string key)
    {
      var up = new TaskCompletionSource<bool>();
      if (!late) up.SetResult(true);
      Server.Handler = async r =>
      {
        await up.Task;
        await r.Answer(403);
      };
      var config = Track(new EdgeFeatureHubConfig(Server.Url, key)
        {Options = new ConnectionOptions {ReconnectPolicy = Quickly()}}).UsePassivePolling(TimeSpan.FromMilliseconds(50));
      var errors = new ConcurrentQueue<ErrorType?>();
      _client.AddHandler(ProviderEventTypes.ProviderError, e =>
      {
        // OpenFeature's own, as it could not be initialised, has no type
        if (e.ProviderName == "FeatureHub" && e.ErrorType != null) errors.Enqueue(e.ErrorType);
      });
      await Provide(config, late ? 50 : 2000);
      up.TrySetResult(true);
      await Eventually(() => _client.ProviderStatus == ProviderStatus.Fatal);
      if (late) await Eventually(() => errors.Contains(ErrorType.ProviderFatal)); // handlers run after the status changes
      errors.Clear();

      var answer = new TaskCompletionSource<bool>();
      Server.Handler = async r =>
      {
        await answer.Task;
        if (rejectedAgain) await r.Answer(403);
        else await EchoInMode(r);
      };
      Use(config, mode);
      await Eventually(() => _client.ProviderStatus == ProviderStatus.Error);
      Assert.That((await _client.GetStringDetailsAsync("pastry", "x")).ErrorType, Is.EqualTo(ErrorType.ProviderNotReady));
      await Eventually(() => errors.Count >= 1);
      Assert.That(errors, Is.EqualTo(new ErrorType?[] {ErrorType.General}));

      answer.SetResult(true);
      await Eventually(() => _client.ProviderStatus == (rejectedAgain ? ProviderStatus.Fatal : ProviderStatus.Ready));
      await Eventually(() => errors.Count >= (rejectedAgain ? 2 : 1));
      Assert.That(errors.Count, Is.EqualTo(rejectedAgain ? 2 : 1));
      if (!rejectedAgain) return;

      // and once more
      Server.Handler = EchoInMode;
      Use(config, mode);
      await Eventually(() => _client.ProviderStatus == ProviderStatus.Ready);
      await Eventually(() => errors.Count >= 3);
      Assert.That(errors, Is.EqualTo(new ErrorType?[] {ErrorType.General, ErrorType.ProviderFatal, ErrorType.General}));
    }

    // back to the plan whose features are held, while nothing could be fetched
    [Test]
    public async Task FeaturesOfAPlanThatWasLeftAndReturnedToAreUsedUntilTheNextConnections([Values] bool leaves)
    {
      Server.Handler = Echo;
      var config = Polling(ServerKey);
      await Provide(config, 300);
      var free = await _client.GetStringValueAsync("pastry", "x", OnPlan("free"));
      ((FeatureHubRepository) config.Repository).MarkEnvironmentStale();
      if (leaves) await _client.GetStringValueAsync("pastry", "x", OnPlan("paid"));
      Assert.That(await _client.GetStringValueAsync("pastry", "x", OnPlan("free")), Is.EqualTo(free));

      Server.Handler = r => r.Hold();
      config.EdgeService = null;
      Assert.That(await _client.GetStringValueAsync("pastry", "x", OnPlan("free")), Is.EqualTo(free));
      // these are not held, and those that were are not used again until they have been fetched
      Assert.That(await _client.GetStringValueAsync("pastry", "x", OnPlan("paid")), Is.EqualTo("x"));
      Assert.That(await _client.GetStringValueAsync("pastry", "x", OnPlan("free")), Is.EqualTo("x"));
    }

    [Test]
    public async Task APlanThatChangesAsTheConnectionIsReplacedIsAskedFor([Values] ConnectionMode mode)
    {
      Server.Handler = async r =>
      {
        if (r.Header("Accept") != "text/event-stream")
        {
          await Echo(r);
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature(value: $"\"{r.Header("x-featurehub")}\"")}]");
        await r.Hold();
      };
      void Connect(EdgeFeatureHubConfig c)
      {
        if (mode == ConnectionMode.Streaming) c.UseStreaming();
        else if (mode == ConnectionMode.ActivePolling) c.UseActivePolling(TimeSpan.FromMinutes(1));
        else c.UsePassivePolling(TimeSpan.FromMinutes(1));
      }

      var config = Config(ServerKey, new ConnectionOptions {ReconnectPolicy = Quickly()});
      Connect(config);
      await Provide(config, 1000);
      using var stop = new CancellationTokenSource();
      for (var i = 0; i < 150; i++)
      {
        var turn = i;
        var replacing = Task.Run(() =>
        {
          Thread.SpinWait(turn * 37 % 3000);
          Connect(config);
          _ = config.EdgeService.Poll(); // and it asks for what is wanted by then
        });
        var plan = "plan" + i;
        var value = await _client.GetStringValueAsync("pastry", "x", OnPlan(plan));
        await replacing;
        Assert.That(value, Does.EndWith("plan=" + plan), $"turn {i}");
      }
    }

    // the user's plan changes while nothing can be fetched, or before the new connection has brought anything
    [Test]
    public async Task APlanThatChangedWhileTheProviderWasFatalIsAskedFor([Values] ConnectionMode mode,
      [Values("built", "read", "read, after a failure")] string how)
    {
      var config = await Rejected(ServerKey);
      if (how == "built") await config.NewContext().Attr("plan", "paid").Build();

      var before = Server.Requests.Length;
      Server.Handler = async r =>
      {
        if (r.Header("x-featurehub") != "plan=paid")
        {
          if (how == "read") await r.Hold();
          else await r.Answer(503);
        }
        else if (r.Header("Accept") != "text/event-stream") await Echo(r);
        else
        {
          await r.OpenStream();
          await r.Event("features", $"[{Feature(value: "\"plan=paid\"")}]");
          await r.Hold();
        }
      };
      Use(config, mode);
      await Eventually(() => _client.ProviderStatus != ProviderStatus.Fatal);
      if (how != "built")
      {
        await Eventually(() => Server.Requests.Length > before);
        Assert.That(await _client.GetStringValueAsync("pastry", "x", OnPlan("paid")), Does.EndWith("plan=paid"));
      }

      await Eventually(() => _client.ProviderStatus == ProviderStatus.Ready);
      Assert.That(await _client.GetStringValueAsync("pastry", "x", OnPlan("paid")), Does.EndWith("plan=paid"));
      if (how == "built") Assert.That(Server.Requests.Skip(before).Select(r => r.Header("x-featurehub")), Is.All.EqualTo("plan=paid"));
    }

    // it is told that the first replacement is NotReady, and replaces that
    [Test]
    public async Task AProviderUsesTheNewestConnectionIfAListenerReplacesItAgain([Values] ConnectionMode mode, [Values] bool given)
    {
      var config = await Rejected(ServerKey);
      IEdgeService newest = null;
      config.Repository.ReadynessHandler += (sender, now) =>
      {
        if (now != Readyness.NotReady || newest != null) return;
        if (given) config.EdgeService = newest = new EdgeClientPoll(config.Repository, config, false, TimeSpan.FromMilliseconds(50));
        else
        {
          Use(config, mode);
          newest = config.EdgeService;
        }
      };
      Server.Handler = async r =>
      {
        if (r.Header("Accept") != "text/event-stream")
        {
          await Echo(r);
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature(value: $"\"{r.Header("x-featurehub")}\"")}]");
        await r.Hold();
      };
      Use(config, mode);
      await Eventually(() => _client.ProviderStatus == ProviderStatus.Ready);
      foreach (var plan in new[] {"free", "paid"})
      {
        Assert.That(await _client.GetStringValueAsync("pastry", "x", OnPlan(plan)), Does.EndWith("plan=" + plan));
      }

      Assert.That(config.EdgeService, Is.SameAs(newest));
    }

    [Test]
    public async Task AFatalProviderWithAnIntervalOfZeroAsksOnce()
    {
      var config = await Rejected(ServerKey);
      var before = Server.Requests.Length;
      Server.Handler = r => r.Answer(503);
      config.UsePassivePolling(TimeSpan.Zero);
      await Task.Delay(1500);
      Assert.That(Server.Requests.Length, Is.EqualTo(before + 1));
    }

    [Test]
    public async Task AFatalProviderIsReadyOnceTheSettingsAreCorrected([Values(ServerKey, ClientKey)] string key)
    {
      const string name = "FEATUREHUB_POLLING_REQ_TIMEOUT";
      var errors = new ConcurrentQueue<string>();
      var logger = FeatureLogging.ErrorLogger;
      FeatureLogging.ErrorLogger = (sender, message) => errors.Enqueue(message);
      try
      {
        var config = await Rejected(key);
        Server.Handler = Echo;
        System.Environment.SetEnvironmentVariable(name, "kwong");
        Use(config, ConnectionMode.PassivePolling);
        await Eventually(() => errors.Any(e => e.Contains(name)));
        Assert.That((_client.ProviderStatus, config.ConnectionFailed), Is.EqualTo((ProviderStatus.Fatal, true)));

        System.Environment.SetEnvironmentVariable(name, null);
        Use(config, ConnectionMode.PassivePolling);
        await Eventually(() => _client.ProviderStatus == ProviderStatus.Ready);
        Assert.That(errors.Count(e => e.Contains(name)), Is.EqualTo(1));
      }
      finally
      {
        System.Environment.SetEnvironmentVariable(name, null);
        FeatureLogging.ErrorLogger = logger;
      }
    }

    [Test]
    public async Task AFatalProviderGoesOnIfAConnectionCannotBeMade([Values] bool unexpectedly)
    {
      var provider = FeatureHubConfig.defaultEdgeProvider;
      var errors = new ConcurrentQueue<string>();
      var logger = FeatureLogging.ErrorLogger;
      FeatureLogging.ErrorLogger = (sender, message) => errors.Enqueue(message);
      try
      {
        var made = 0;
        FeatureHubConfig.defaultEdgeProvider = (repository, c) =>
        {
          var count = Interlocked.Increment(ref made);
          if (count == 2 || count == 3) throw unexpectedly ? new InvalidOperationException("no char-siu") : new FeatureHubConfigurationException("no char-siu");
          return new EdgeClientPoll(repository, c, false, TimeSpan.FromMinutes(1));
        };
        Server.Handler = r => r.Answer(403);
        var config = Config();
        await Provide(config);
        Assert.That(_client.ProviderStatus, Is.EqualTo(ProviderStatus.Fatal));

        Server.Handler = Echo;
        config.EdgeService = null;
        await Eventually(() => _client.ProviderStatus == ProviderStatus.Ready);
        // what another's message has in it is not known, so only its kind is logged
        var said = unexpectedly ? "InvalidOperationException" : "no char-siu";
        Assert.That((made, errors.Count(e => e.EndsWith(": " + said)), errors.Count(e => e.Contains("char-siu"))),
          Is.EqualTo((4, 1, unexpectedly ? 0 : 1)));
      }
      finally
      {
        FeatureHubConfig.defaultEdgeProvider = provider;
        FeatureLogging.ErrorLogger = logger;
      }
    }

    // it is asked for once, and then once more when the application replaces it
    [Test]
    public async Task AFatalProviderThatIsGivenNoConnectionAsksOnce()
    {
      var provider = FeatureHubConfig.defaultEdgeProvider;
      var made = 0;
      try
      {
        FeatureHubConfig.defaultEdgeProvider = (repository, c) =>
          Interlocked.Increment(ref made) == 2 ? null : new EdgeClientPoll(repository, c, false, TimeSpan.FromMinutes(1));
        Server.Handler = r => r.Answer(403);
        var config = Config();
        await Provide(config);
        Assert.That(_client.ProviderStatus, Is.EqualTo(ProviderStatus.Fatal));
        Server.Handler = Echo;
        config.EdgeService = null;
        await Task.Delay(1200);
        Assert.That((made, _client.ProviderStatus, config.ConnectionFailed), Is.EqualTo((2, ProviderStatus.Fatal, true)));
        config.EdgeService = null;
        await Eventually(() => _client.ProviderStatus == ProviderStatus.Ready);
        Assert.That(made, Is.EqualTo(3));
      }
      finally
      {
        FeatureHubConfig.defaultEdgeProvider = provider;
      }
    }

    [Test]
    public async Task ReadyIsNotToldOnceItIsNoLongerTrue([Values] bool replacedAgain, [Values(ServerKey, ClientKey)] string key)
    {
      Server.Handler = Echo;
      var config = Polling(key);
      var provider = new FeatureHubProvider(config);
      _providers.Add(provider);
      await provider.InitializeAsync(EvaluationContext.Empty);
      var repository = (FeatureHubRepository) config.Repository;
      var events = provider.GetEventChannel().Reader;
      async Task<ProviderEventPayload> Next()
      {
        using var limit = new CancellationTokenSource(1000);
        try
        {
          return (ProviderEventPayload) await events.ReadAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
          return null;
        }
      }

      repository.MarkEnvironmentStale();
      Assert.That((await Next()).Type, Is.EqualTo(ProviderEventTypes.ProviderStale));

      // OpenFeature takes one at a time, so what comes after these waits
      foreach (var flag in new[] {"char-siu", "juad", "uni"})
      {
        repository.UpdateFeature(new FeatureState(flag, flag, false, 1, FeatureValueType.STRING, "tofu"));
      }

      await Task.Delay(100);
      config.EdgeService = null;
      await config.EdgeService.Poll();
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
      repository.MarkEnvironmentStale();
      Server.Handler = r => r.Hold();
      if (replacedAgain) config.EdgeService = null;
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Stale));

      var told = new List<ProviderEventTypes>();
      while (await Next() is ProviderEventPayload payload) told.Add(payload.Type);
      Assert.That(told, Is.Not.Empty.And.All.EqualTo(ProviderEventTypes.ProviderConfigurationChanged));

      Server.Handler = Echo;
      config.EdgeService = null;
      await config.EdgeService.Poll();
      ProviderEventPayload last;
      while ((last = await Next())?.Type == ProviderEventTypes.ProviderConfigurationChanged)
      {
      }

      Assert.That(last?.Type, Is.EqualTo(ProviderEventTypes.ProviderReady));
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
      await Eventually(() => _events.Count == 2); // told just after the status changes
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
      await Eventually(() => _events.Count == 2); // told just after the status changes
      Assert.That(_events, Is.EqualTo(new[] {"Error", "Ready"}));
    }

    [Test]
    public async Task AStartThatIsWaitingAsksAgain([Values(ClientKey, ServerKey)] string key, [Values(Timeout.Infinite, 4000)] int waitForReady)
    {
      Server.Handler = r => r.Number < 3 ? r.Answer(503) : r.Answer(200, Environment());
      var provided = Provide(Polling(key, 100), waitForReady);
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
      Server.Handler = r => r.Header("x-featurehub") == "plan=fwend" && Interlocked.Increment(ref asked) == 1 ? r.Answer(503) : Echo(r);
      await Provide(Polling(ServerKey, 100), 50);
      Assert.That(Summary(await _client.GetStringDetailsAsync("pastry", "x", OnPlan("fwend"))), Is.EqualTo("x ERROR - ProviderNotReady"));
      await Task.Delay(120);
      await Eventually(() => _client.GetStringValueAsync("pastry", "x", OnPlan("fwend")).Result == "plan=fwend");
      Assert.That(Server.Requests.Count(r => r.Header("x-featurehub") == "plan=fwend"), Is.EqualTo(2));
    }

    // the wait is longer than the polling interval, or has no end
    [Test]
    public async Task AWaitForAContextWhoseRequestFailedAsksAgain([Values(Timeout.Infinite, 5000)] int waitForReady)
    {
      var asked = 0;
      Server.Handler = r => r.Header("x-featurehub") == "plan=fwend" && Interlocked.Increment(ref asked) < 3 ? r.Answer(503) : Echo(r);
      await Provide(Polling(ServerKey, 100), waitForReady);
      var reads = Enumerable.Range(0, 5).Select(_ => _client.GetStringDetailsAsync("pastry", "x", OnPlan("fwend"))).ToArray();
      var all = Task.WhenAll(reads);
      Assert.That(await Task.WhenAny(all, Task.Delay(4000)), Is.SameAs(all));
      Assert.That(reads.Select(r => Summary(r.Result)), Is.All.EqualTo("plan=fwend STATIC -"));

      // at most once an interval
      var fwend = Server.Requests.Where(r => r.Header("x-featurehub") == "plan=fwend").ToArray();
      Assert.That(fwend.Length, Is.EqualTo(3));
      Assert.That(fwend[2].At - fwend[1].At, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(95)));
    }

    // single-context, own_wait: a plan FeatureHub never answers for uses up none of the next one's time
    [Test]
    public async Task EachContextHasAWaitOfItsOwn([Values("passive", "active", "streaming", "own")] string how, [Values(1, 3)] int reads)
    {
      var asked = new ConcurrentQueue<string>();
      async Task Answer(string plan, Func<Task> answer)
      {
        asked.Enqueue(plan);
        if (plan == "plan=paid") return;
        if (plan == "plan=gold") await Task.Delay(700);
        await answer();
      }

      Server.Handler = r =>
      {
        var plan = r.Header("x-featurehub") ?? "";
        return Task.WhenAll(Answer(plan, async () =>
        {
          if (how != "streaming")
          {
            await Echo(r);
            return;
          }

          await r.OpenStream();
          await r.Event("features", $"[{Feature(value: $"\"{plan}\"")}]");
        }), r.Hold());
      };
      var config = Config(ServerKey);
      if (how == "streaming") config.UseStreaming();
      else if (how == "active") config.UseActivePolling(TimeSpan.FromMinutes(1));
      else config.UsePassivePolling(TimeSpan.FromMinutes(1));
      if (how == "own")
      {
        config.EdgeService = new Telling(header =>
        {
          var receiver = config.Repository.ForContext(header);
          return Answer(header, () =>
          {
            receiver.UpdateFeatures(new[] {new FeatureState("id-pastry", "pastry", false, 1, FeatureValueType.STRING, header)});
            return Task.CompletedTask;
          });
        });
      }

      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromSeconds(1)});
      _providers.Add(provider);
      await provider.InitializeAsync(OnPlan("free"));

      var clock = Stopwatch.StartNew();
      var paid = Enumerable.Range(0, reads).Select(_ => provider.ResolveStringValueAsync("pastry", "x", OnPlan("paid"))).ToList();
      var gold = Enumerable.Range(0, 2).Select(_ => provider.ResolveStringValueAsync("pastry", "x", OnPlan("gold"))).ToList();
      foreach (var read in paid) Assert.That((await read).ErrorType, Is.EqualTo(ErrorType.ProviderNotReady));
      Assert.That(clock.Elapsed.TotalSeconds, Is.InRange(0.95, 1.6), "they share one wait");
      foreach (var read in gold) Assert.That((await read).Value, Is.EqualTo("plan=gold"));
      Assert.That(asked, Is.EqualTo(new[] {"plan=free", "plan=paid", "plan=gold"}));
    }

    private sealed class Telling : IEdgeService
    {
      private readonly Func<string, Task> _change;
      public Telling(Func<string, Task> change) => _change = change;
      public bool ClientEvaluation => false;
      public bool IsRequiresReplacementOnHeaderChange => false;
      public Task ContextChange(string newHeader) => _change(newHeader);
      public Task Poll() => Task.CompletedTask;

      public void Close()
      {
      }
    }

    // one of the reads that share a wait is given up, and then all of them
    [Test]
    public async Task AReadThatIsCancelledLeavesTheOthersWaiting([Values] bool all)
    {
      Server.Handler = async r =>
      {
        if (r.Header("x-featurehub") == "plan=paid") await Task.Delay(300);
        await Echo(r);
      };
      var provider = await Provide(Polling(ServerKey), 5000);
      await provider.ResolveStringValueAsync("pastry", "x", OnPlan("free"));
      using var cancel = new CancellationTokenSource();
      var cancelled = provider.ResolveStringValueAsync("pastry", "x", OnPlan("paid"), cancel.Token);
      var other = provider.ResolveStringValueAsync("pastry", "x", OnPlan("paid"), all ? cancel.Token : default);
      var gold = provider.ResolveStringValueAsync("pastry", "x", OnPlan("gold"));
      cancel.CancelAfter(100);
      Assert.CatchAsync<OperationCanceledException>(() => cancelled);
      if (all) Assert.CatchAsync<OperationCanceledException>(() => other);
      else Assert.That((await other).Value, Is.EqualTo("plan=paid"));
      Assert.That((await gold.WaitAsync(TimeSpan.FromSeconds(3))).Value, Is.EqualTo("plan=gold"));
    }

    // context-changed-by-a-listener, overtaken
    [Test]
    public async Task AReadOvertakenByAnotherContextNeverHasItsValue([Values("read", "build as it arrives", "build as it is asked for")] string how)
    {
      Server.Handler = Echo;
      var config = Polling(ServerKey);
      var provider = await Provide(config, 4000);
      await provider.ResolveStringValueAsync("pastry", "x", OnPlan("free"));
      Task<ResolutionDetails<string>> gold = null;
      Task built = null;
      config.Repository.ReadynessHandler += (sender, now) =>
      {
        if (gold != null || built != null || now != (how == "build as it is asked for" ? Readyness.Stale : Readyness.Ready)) return;
        if (how == "read") gold = provider.ResolveStringValueAsync("pastry", "x", OnPlan("gold"));
        else built = config.NewContext().Attr("plan", "gold").Build();
      };
      var clock = Stopwatch.StartNew();
      var paid = await provider.ResolveStringValueAsync("pastry", "x", OnPlan("paid"));
      Assert.That((paid.Value, paid.ErrorType), Is.EqualTo(("plan=paid", ErrorType.None)).Or.EqualTo(("x", ErrorType.ProviderNotReady)));
      Assert.That(clock.Elapsed.TotalSeconds, Is.LessThan(2), "it does not wait for what will not come");
      await Eventually(() => gold != null || built != null);
      if (gold != null) Assert.That((await gold).Value, Is.EqualTo("plan=gold"));
      else await built;
      Assert.That((await provider.ResolveStringValueAsync("pastry", "x", OnPlan("gold"))).Value, Is.EqualTo("plan=gold"));
    }

    // waiting-zero-interval: nothing asks again, so there is nothing to wait for
    [Test]
    public async Task PollingOnceDoesNotWaitForAContextWhoseRequestFailed([Values] bool active,
      [Values(Timeout.Infinite, 5000)] int waitForReady)
    {
      Server.Handler = r => r.Header("x-featurehub") == "plan=fwend" ? r.Answer(503) : Echo(r);
      var config = Config(ServerKey);
      await Provide(active ? config.UseActivePolling(TimeSpan.Zero) : config.UsePassivePolling(TimeSpan.Zero), waitForReady);
      Assert.That(await _client.GetStringValueAsync("pastry", "x", OnPlan("uni")), Is.EqualTo("plan=uni"));
      for (var i = 0; i < 2; i++)
      {
        var read = _client.GetStringDetailsAsync("pastry", "x", OnPlan("fwend"));
        Assert.That(await Task.WhenAny(read, Task.Delay(1500)), Is.SameAs(read));
        Assert.That(Summary(read.Result), Is.EqualTo("x ERROR - ProviderNotReady"));
      }

      Assert.That(await _client.GetStringValueAsync("pastry", "x", OnPlan("chago")), Is.EqualTo("plan=chago"));
      Assert.That(Server.Requests.Count(r => r.Header("x-featurehub") == "plan=fwend"), Is.EqualTo(1));
    }

    // first-request-has-context
    [TestCase("active", 0), TestCase("active", 60000), TestCase("passive", 0), TestCase("passive", 60000), TestCase("stream", 0)]
    public async Task TheFirstRequestHasTheContext(string mode, int interval)
    {
      foreach (var (context, header) in new[]
      {
        (EvaluationContext.Builder().SetTargetingKey("ling").Set("plan", "uni").Build(), "plan=uni,userkey=ling"),
        (EvaluationContext.Empty, null)
      })
      {
        var before = Server.Requests.Length;
        Server.Handler = async r =>
        {
          await Task.Delay(200);
          if (mode != "stream")
          {
            await r.Answer(200, Environment());
            return;
          }

          await r.OpenStream();
          await r.Event("features", $"[{Feature()}]");
          await Task.Delay(1000);
        };
        var config = Config(ServerKey);
        if (mode == "stream") config.UseStreaming();
        else if (mode == "active") config.UseActivePolling(TimeSpan.FromMilliseconds(interval));
        else config.UsePassivePolling(TimeSpan.FromMilliseconds(interval));
        var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromSeconds(3)});
        _providers.Add(provider);
        await provider.InitializeAsync(context);
        Assert.That((await provider.ResolveStringValueAsync("pastry", "x", context)).Value, Is.EqualTo("tofu"));
        await Task.Delay(100);

        var request = Server.Requests.Skip(before).Single();
        var sent = request.Header("x-featurehub");
        Assert.That(string.IsNullOrEmpty(sent) ? null : sent, Is.EqualTo(header));
        var sha = header == null ? "0" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
          System.Text.Encoding.UTF8.GetBytes(header))).ToLowerInvariant();
        Assert.That(request.Url, Does.Contain($"contextSha={sha}"));
      }
    }

    // read-before-initialisation
    [Test]
    public async Task AFlagReadBeforeInitialisingMakesNoRequest()
    {
      Server.Handler = Echo;
      var provider = new FeatureHubProvider(Polling(ServerKey, 50), new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromSeconds(3)});
      _providers.Add(provider);
      for (var i = 0; i < 3; i++)
      {
        Assert.That((await provider.ResolveStringValueAsync("pastry", "x", OnPlan("uni"))).ErrorType, Is.EqualTo(ErrorType.ProviderNotReady));
        await Task.Delay(60);
      }

      Assert.That(Server.Requests, Is.Empty);
      await provider.InitializeAsync(OnPlan("uni"));
      Assert.That(Server.Requests.Single().Header("x-featurehub"), Is.EqualTo("plan=uni"));
    }

    // initialisation-zero-interval
    [Test]
    public async Task PollingOnceDoesNotWaitToStartOnceTheRequestFailed([Values] bool active,
      [Values(ClientKey, ServerKey)] string key, [Values(Timeout.Infinite, 5000)] int waitForReady,
      [Values("", "ling")] string user)
    {
      Server.Handler = r => r.Answer(503);
      var config = Config(key);
      if (active) config.UseActivePolling(TimeSpan.Zero);
      else config.UsePassivePolling(TimeSpan.Zero);
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(waitForReady)});
      _providers.Add(provider);
      var initialised = provider.InitializeAsync(Context(user));
      Assert.That(await Task.WhenAny(initialised, Task.Delay(1500)), Is.SameAs(initialised));
      Assert.That(Assert.ThrowsAsync<GeneralException>(() => initialised).Message, Does.Contain("request failed"));
      Assert.That(Server.Requests.Length, Is.EqualTo(1));

      // a store can still bring them
      ((FeatureHubRepository) config.Repository).UpdateFeatures(new[] {SpecVectorsTest.State("f1", 1, "pastry", "tofu")}, FeatureSources.Redis);
      using (var limit = new CancellationTokenSource(2000))
      {
        var told = (ProviderEventPayload) await provider.GetEventChannel().Reader.ReadAsync(limit.Token);
        Assert.That(told.Type, Is.EqualTo(ProviderEventTypes.ProviderReady));
      }

      if (key == ClientKey) Assert.That((await provider.ResolveStringValueAsync("pastry", "x", Context("ling"))).Value, Is.EqualTo("tofu"));
    }

    [Test]
    public async Task ShuttingDownEndsAWaitForAContext()
    {
      Server.Handler = r => r.Header("x-featurehub") == "plan=fwend" ? r.Answer(503) : Echo(r);
      var provider = await Provide(Polling(ServerKey), Timeout.Infinite);
      var reads = Enumerable.Range(0, 3).Select(_ => provider.ResolveStringValueAsync("pastry", "x", OnPlan("fwend"))).ToArray();
      await Eventually(() => Server.Requests.Length == 2);
      await Task.Delay(50);
      Assert.That(reads.Any(r => r.IsCompleted), Is.False);

      await provider.ShutdownAsync();
      var all = Task.WhenAll(reads);
      Assert.That(await Task.WhenAny(all, Task.Delay(2000)), Is.SameAs(all));
      Assert.That(reads.Select(r => r.Result.ErrorType), Is.All.EqualTo(ErrorType.ProviderNotReady));
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
    }

    [Test]
    public async Task AStartThatIsCancelledBecomesReadyLater([Values(Timeout.Infinite, 5000)] int waitForReady, [Values] bool rejected)
    {
      var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Server.Handler = async r =>
      {
        await release.Task;
        await (rejected ? r.Answer(403) : r.Answer(200, Environment()));
      };
      var provider = new FeatureHubProvider(Polling(), new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(waitForReady)});
      _providers.Add(provider);
      using (var cancel = new CancellationTokenSource())
      {
        var initialised = provider.InitializeAsync(EvaluationContext.Empty, cancel.Token);
        await Eventually(() => Server.Requests.Length == 1);
        cancel.Cancel();
        Assert.That(await Task.WhenAny(initialised, Task.Delay(2000)), Is.SameAs(initialised));
        Assert.That(initialised.IsCanceled);
      }

      Assert.That((await provider.ResolveStringValueAsync("pastry", "x")).ErrorType, Is.EqualTo(ErrorType.ProviderNotReady));
      release.SetResult(true);
      var events = provider.GetEventChannel().Reader;
      using (var limit = new CancellationTokenSource(2000))
      {
        var told = (ProviderEventPayload) await events.ReadAsync(limit.Token);
        Assert.That(told.Type, Is.EqualTo(rejected ? ProviderEventTypes.ProviderError : ProviderEventTypes.ProviderReady));
      }

      var resolved = await provider.ResolveStringValueAsync("pastry", "x");
      Assert.That((resolved.Value, resolved.ErrorType), Is.EqualTo(rejected ? ("x", ErrorType.ProviderFatal) : ("tofu", ErrorType.None)));
    }

    [Test]
    public async Task AValueThatChangesWithNoNewVersionIsAnEventButANewContextIsNot()
    {
      var value = "tofu";
      Server.Handler = r => r.Answer(200, Environment(Feature(value: $"\"{value} {r.Header("x-featurehub")}\"")));
      await Provide(Config(ServerKey).UseActivePolling(TimeSpan.FromMilliseconds(50)));
      Assert.That(await _client.GetStringValueAsync("pastry", "x", OnPlan("uni")), Is.EqualTo("tofu plan=uni"));
      Assert.That(await _client.GetStringValueAsync("pastry", "x", OnPlan("fwend")), Is.EqualTo("tofu plan=fwend"));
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
      var plans = Enumerable.Range(0, 30).Select(i => i % 3 == 0 ? "uni" : i % 3 == 1 ? "fwend" : "chago").ToList();
      var values = await Task.WhenAll(plans.Select(u => _client.GetStringValueAsync("pastry", "x", OnPlan(u))));
      Assert.That(values, Is.EqualTo(plans.Select(u => "plan=" + u)));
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
        var plan = i % 2 == 0 ? "uni" : "fwend";
        while (Running())
        {
          var value = await _client.GetStringValueAsync("pastry", "x", OnPlan(plan));
          if (value == "plan=" + plan) Interlocked.Increment(ref right);
          else if (value != "x") wrong.Enqueue($"{plan} read {value}");
          else await Task.Delay(1); // or an answer at once leaves no thread for the features to arrive on
        }
      })).ToList();
      if (applicationChangesItToo)
      {
        readers.AddRange(new[] {"uni", "fwend", "chago"}.Select(plan => Task.Run(async () =>
        {
          while (Running()) await config.NewContext().Attr("plan", plan).Build();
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
      void Arrive(string plan)
      {
        repository.ContextChanging("plan=" + plan);
        repository.ForContext("plan=" + plan)
          .Notify(SSEResultState.Features, $"[{Feature(value: $"\"plan={plan}\"")}]");
      }

      Arrive("uni");
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(20)});
      _providers.Add(provider);
      await provider.InitializeAsync(OnPlan("uni"));

      var clock = Stopwatch.StartNew();
      var changing = Task.Run(() =>
      {
        while (clock.ElapsedMilliseconds < 2000)
        {
          Arrive("fwend");
          Arrive("uni");
        }
      });
      int right = 0, wrong = 0;
      while (!changing.IsCompleted)
      {
        var read = (await provider.ResolveStringValueAsync("pastry", "x", OnPlan("uni"))).Value;
        if (read == "plan=uni") right++;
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
        if (r.Header("x-featurehub") == "plan=fwend")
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
      await config.NewContext().Attr("plan", "uni").Build();
      await Eventually(() => config.Repository["pastry"].StringValue == "plan=uni");

      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(100)});
      async Task<string> Read()
      {
        var read = await provider.ResolveStringValueAsync("pastry", "x", OnPlan("fwend"));
        return $"{read.Value} {read.ErrorType}";
      }

      var starting = provider.InitializeAsync(OnPlan("fwend"));
      Assert.That(await Read(), Is.EqualTo("x ProviderNotReady"));
      Assert.ThrowsAsync<GeneralException>(() => starting);
      Assert.That(await Read(), Is.EqualTo("x ProviderNotReady"));
      if (fails) return;

      var reading = Read();
      release.SetResult(true);
      Assert.That(await reading, Is.EqualTo("plan=fwend None"));
    }

    [Test]
    public async Task ASlowContextIsNotReadyThenItsOwnAndIsAskedForOnce()
    {
      var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Server.Handler = async r =>
      {
        if (r.Header("x-featurehub") == "plan=fwend") await release.Task;
        await Echo(r);
      };
      await Provide(Polling(ServerKey), 1000);
      Assert.That(Summary(await _client.GetStringDetailsAsync("pastry", "x", OnPlan("fwend"))), Is.EqualTo("x ERROR - ProviderNotReady"));
      release.SetResult(true);
      Assert.That(Summary(await _client.GetStringDetailsAsync("pastry", "x", OnPlan("fwend"))), Is.EqualTo("plan=fwend STATIC -"));
      Assert.That(Server.Requests.Count(r => r.Header("x-featurehub") == "plan=fwend"), Is.EqualTo(1));
    }

    [Test]
    public async Task OnceStoppedOnlyTheHeldContextResolves()
    {
      Server.Handler = r => r.Header("x-featurehub") == "plan=fwend" ? r.Answer(401) : Echo(r);
      await Provide(Polling(ServerKey));
      Assert.That(await _client.GetStringValueAsync("pastry", "x", OnPlan("uni")), Is.EqualTo("plan=uni"));
      foreach (var plan in new[] {"fwend", "chago"})
      {
        Assert.That((await _client.GetStringDetailsAsync("pastry", "x", OnPlan(plan))).ErrorType, Is.EqualTo(ErrorType.ProviderNotReady));
      }

      Assert.That(Summary(await _client.GetStringDetailsAsync("pastry", "x", OnPlan("uni"))), Is.EqualTo("plan=uni STATIC -"));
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
      await _client.GetStringValueAsync("pastry", "x", Context("lingling"));
      var requests = Server.Requests.Length;

      _client.Track("checkout-complete", Context("lingling", "NZ"), TrackingEventDetails.Builder().SetValue(99.95).Set("currency", "NZD").Build());
      _client.Track("todo-add", EvaluationContext.Builder().Set("session", "s1").Build());
      _client.Track("kwong-pastry", EvaluationContext.Builder().Set("shop", new Structure(new Dictionary<string, Value>())).Build());

      Assert.That(recorder.Events.Select(e => $"{e.Name} {e.UserKey}"), Is.EqualTo(new[] {"checkout-complete lingling", "todo-add s1"}));
      var checkout = recorder.Events[0];
      Assert.That(checkout.ContextAttributes.Single().Key, Is.EqualTo("country"));
      Assert.That((checkout.AdditionalParams["value"], checkout.AdditionalParams["currency"]), Is.EqualTo((99.95, "NZD")));
      Assert.That(checkout.FeatureValues["pastry"], Is.EqualTo("userkey=lingling"));
      Assert.That(await _client.GetStringValueAsync("pastry", "x", Context("lingling")), Is.EqualTo("userkey=lingling"));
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

    // initialise-after-shutdown
    [Test]
    public async Task AProviderThatWasShutDownCannotBeUsedAgain()
    {
      var provider = await Provide(Polling());
      await Provide(Polling()); // OpenFeature shuts the first down
      await Eventually(() => provider.ResolveStringValueAsync("pastry", "x").Result.ErrorType == ErrorType.ProviderNotReady);
      await Api.Instance.SetProviderAsync(_domain, provider);
      var resolved = await _client.GetStringDetailsAsync("pastry", "x");
      Assert.That((resolved.Value, resolved.ErrorType), Is.EqualTo(("x", ErrorType.ProviderNotReady)));
      Assert.That(resolved.ErrorMessage, Does.Contain("create a new"));
      var again = Assert.ThrowsAsync<ProviderFatalException>(() => provider.InitializeAsync(EvaluationContext.Empty));
      Assert.That(again.Message, Does.Contain("create a new"));

      var never = new FeatureHubProvider(Polling());
      await never.ShutdownAsync();
      Assert.ThrowsAsync<ProviderFatalException>(() => never.InitializeAsync(EvaluationContext.Empty));
    }

    // the provider's listener has yet to be told when it is shut down
    [Test]
    public async Task AStaleFromBeforeAShutdownNeverArrivesAfterwards([Values] bool closesConfig)
    {
      var config = Polling();
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {CloseConfigOnShutdown = closesConfig});
      _providers.Add(provider);
      var after = new ConcurrentQueue<bool>();
      config.AddConnectionEventListener(_ =>
      {
        provider.ShutdownAsync().Wait();
        // the provider can have said so before that, as it does not wait for this listener
        while (provider.GetEventChannel().Reader.TryRead(out var _)) { }
        after.Enqueue(true);
      });
      await provider.InitializeAsync(EvaluationContext.Empty);
      await Task.Delay(150);
      ((FeatureHubRepository) config.Repository).MarkEnvironmentStale();

      await Eventually(() => after.Count == 1);
      var again = Assert.ThrowsAsync<ProviderFatalException>(() => provider.InitializeAsync(EvaluationContext.Empty));
      Assert.That(again.Message, Does.Contain("create a new"));
      await Task.Delay(300);
      Assert.That(provider.GetEventChannel().Reader.TryRead(out var _), Is.False);
    }
  }
}
