using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using NUnit.Framework;

namespace FeatureHubTest
{
  /// <summary>
  /// featurehub-protocol.yaml providers.context_change.requests: what a request says, and what it brings, is for one context
  /// </summary>
  class OneContextTest : ServerTest
  {
    private EdgeFeatureHubConfig Connect(ConnectionMode mode, string key = ServerKey, HttpClient http = null)
    {
      var config = Config(key, new ConnectionOptions {ReconnectPolicy = Quickly(), HttpClient = http});
      return mode == ConnectionMode.Streaming ? config.UseStreaming()
        : mode == ConnectionMode.ActivePolling ? config.UseActivePolling(TimeSpan.FromMinutes(1))
        : config.UsePassivePolling(TimeSpan.FromMinutes(1));
    }

    private static async Task Send(FakeRequest request, ConnectionMode mode, string more = "")
    {
      var features = Feature(value: $"\"{request.Header("x-featurehub")}\"");
      if (mode != ConnectionMode.Streaming)
      {
        await request.Answer(200, Environment(features), more);
        return;
      }

      await request.OpenStream();
      await request.Event("features", $"[{features}]", "1");
      await request.Hold();
    }

    // context-and-sha-match
    [Test]
    public async Task EveryRequestsShaIsOfItsOwnContext([Values] ConnectionMode mode)
    {
      Server.Handler = r => Send(r, mode, "X-Shop: kwong");
      var config = Connect(mode);
      var context = config.NewContext();
      for (var wait = 0; wait <= 30; wait++)
      {
        var ling = context.UserKey("ling" + wait).Build();
        if (wait > 0) await Task.Delay(wait);
        await context.UserKey("orm" + wait).Build();
        await ling;
        Assert.That(context["pastry"].StringValue, Is.EqualTo("userkey=orm" + wait));
      }

      Assert.That(Server.Requests.Length, Is.GreaterThanOrEqualTo(31));
      foreach (var request in Server.Requests)
      {
        Assert.That(request.Url, Does.Contain($"contextSha={ContextHeader.ContextSha(request.Header("x-featurehub") ?? "")}&"));
      }
    }

    // superseded-rejection. The context changes just as the answer is used, which is before the new request is sent
    [Test]
    public async Task ARejectionOfAnEarlierContextStopsNothing([Values] ConnectionMode mode, [Values] bool stale,
      [Values] bool rejectedToo)
    {
      var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Server.Handler = async r =>
      {
        var ling = r.Header("x-featurehub") == "userkey=ling";
        if (ling) await release.Task;
        if (!ling && !rejectedToo) await Send(r, mode, "X-Shop: kwong");
        else if (!stale) await r.Answer(403);
        else if (mode != ConnectionMode.Streaming) await r.Answer(236, Environment());
        else
        {
          await r.OpenStream();
          await r.Event("features", $"[{Feature()}]");
          await r.Event("config", "{\"edge.stale\":true}");
          await r.Hold();
        }
      };
      var config = Connect(mode);
      var repository = (FeatureHubRepository) config.Repository;
      var events = new ConcurrentQueue<ConnectionEvent>();
      config.AddConnectionEventListener(events.Enqueue);
      _ = config.NewContext().UserKey("ling").Build();
      await Eventually(() => Server.Requests.Length == 1);

      // the first thing that Build() does
      repository.ContextChanging("userkey=orm");
      release.SetResult(true);
      await Task.Delay(100);
      Assert.That((config.ConnectionFailed, config.EnvironmentStale, repository.HasFeatures), Is.EqualTo((false, false, false)));

      var orm = await config.NewContext().UserKey("orm").Build();
      Assert.That(Server.Requests.Last().Header("x-featurehub"), Is.EqualTo("userkey=orm"));
      if (rejectedToo)
      {
        await Eventually(() => events.Count == 1);
        Assert.That(events, Is.EqualTo(new[] {stale ? ConnectionEvent.EnvironmentStale : ConnectionEvent.ConnectionFailed}));
        return;
      }

      Assert.That(orm["pastry"].StringValue, Is.EqualTo("userkey=orm"));
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
      Assert.That(events, Is.Empty);
    }

    // transport-late-features
    [Test]
    public void AConnectionOfYourOwnCanSayWhichContextItsFeaturesAreFor()
    {
      var repository = new FeatureHubRepository();
      IFeatureRepositoryContext given = repository;
      FeatureState State(string value, string key = "pastry") => SpecVectorsTest.State("id-" + key, 1, key, value);

      repository.ContextChanging("userkey=ling");
      var ling = given.ForContext("userkey=ling");
      Assert.That(ling.UpdateFeatures(new[] {State("tofu")}));
      repository.ContextChanging("userkey=orm");

      Assert.That(ling.UpdateFeatures(new[] {State("late")}), Is.False);
      Assert.That(ling.UpdateFeature(State("late")), Is.False);
      Assert.That(ling.DeleteFeature(State("late")), Is.False);
      Assert.That(ling.Notify(SSEResultState.Features, $"[{Feature(value: "\"late\"")}]"), Is.False);
      Assert.That(ling.Notify(SSEResultState.Feature, Feature(value: "\"late\"")), Is.False);
      Assert.That(ling.Notify(SSEResultState.DeleteFeature, "{\"key\":\"pastry\"}"), Is.False);
      Assert.That(ling.Notify(SSEResultState.Bye, null), Is.False);
      Assert.That(ling.Notify(SSEResultState.Failure, null), Is.False);
      Assert.That(ling.MarkEnvironmentStale(), Is.False);
      Assert.That((repository["pastry"].StringValue, repository.Readyness, repository.StoppedForGood),
        Is.EqualTo(("tofu", Readyness.Stale, false)));

      var orm = given.ForContext("userkey=orm");
      Assert.That(orm.UpdateFeatures(new[] {State("char-siu")}));
      Assert.That((repository["pastry"].StringValue, repository.Readyness), Is.EqualTo(("char-siu", Readyness.Ready)));
      Assert.That(orm.Notify(SSEResultState.Failure, null));
      Assert.That(repository.ConnectionFailed);
    }

    private static FeatureState For(string user, int version, string key = "pastry", string id = "1") =>
      SpecVectorsTest.State(id, version, key, user);

    private static FeatureHubRepository Holding(string user, params FeatureState[] features)
    {
      var repository = new FeatureHubRepository();
      repository.ContextChanging("userkey=" + user);
      repository.ForContext("userkey=" + user).UpdateFeatures(features);
      return repository;
    }

    // new-context-older-version
    [Test]
    public void ANewContextsFirstSetReplacesTheLastOnesWhateverTheVersions(
      [Values(FeatureSources.Edge, FeatureSources.Redis)] string source, [Values] bool andBack)
    {
      var repository = Holding("ling", For("ling", 5));
      repository.ContextChanging("userkey=orm");
      if (andBack) repository.ContextChanging("userkey=ling");
      repository.UpdateFeatures(new[] {For("orm", 4)}, source);
      Assert.That(repository["pastry"].StringValue, Is.EqualTo("orm"));
      repository.UpdateFeatures(new[] {For("late", 3)}, source);
      Assert.That(repository["pastry"].StringValue, Is.EqualTo("orm"));
    }

    [Test]
    public void WhatAStoreGaveFirstIsTheFirstContexts([Values] bool changing)
    {
      var repository = new FeatureHubRepository();
      repository.UpdateFeatures(new[] {For("stored", 5)}, FeatureSources.Redis);
      if (changing) repository.ContextChanging("userkey=ling");
      repository.ForContext("userkey=ling").UpdateFeatures(new[] {For("older", 4)});
      Assert.That(repository["pastry"].StringValue, Is.EqualTo("stored"));
    }

    // renamed-feature-store, where the source is sent the context
    [Test]
    public void AStoresCopyForANewContextIsNotOutOfDate([Values] bool otherType)
    {
      var repository = Holding("ling", otherType
        ? SpecVectorsTest.State("1", 1, "old", 1, FeatureValueType.NUMBER) : For("ling", 1, "new"));
      repository.ContextChanging("userkey=orm");
      repository.UpdateFeatures(new[] {For("orm", 1, "old")}, FeatureSources.Redis);
      Assert.That((repository["old"].StringValue, repository.Exists("new")), Is.EqualTo(("orm", false)));

      // and FeatureHub has still sent nothing for this context
      repository.UpdateFeature(For("orm", 1, "new"), FeatureSources.Redis);
      Assert.That((repository["new"].StringValue, repository.Exists("old")), Is.EqualTo(("orm", false)));
      repository.UpdateFeatures(new[] {For("orm", 1, "new")});
      repository.UpdateFeatures(new[] {For("orm", 1, "old")}, FeatureSources.Redis);
      Assert.That((repository["new"].StringValue, repository.Exists("old")), Is.EqualTo(("orm", false)));
    }

    // transport.context_of_features.changed_back
    [Test]
    public void ChangingBackIsAnotherChange()
    {
      var repository = Holding("ling", For("ling", 1));
      var first = repository.ForContext("userkey=ling");
      repository.ContextChanging("userkey=orm");
      var early = repository.ForContext("userkey=ling"); // orm's is the current one
      repository.ContextChanging("userkey=ling");
      foreach (var late in new[] {first, early})
      {
        Assert.That(late.UpdateFeatures(new[] {For("late", 9)}), Is.False);
        Assert.That(late.Notify(SSEResultState.Failure, null), Is.False);
        Assert.That(late.MarkEnvironmentStale(), Is.False);
      }

      Assert.That((repository["pastry"].StringValue, repository.StoppedForGood), Is.EqualTo(("ling", false)));
      Assert.That(repository.ForContext("userkey=ling").UpdateFeatures(new[] {For("again", 1)}));
      Assert.That((repository["pastry"].StringValue, repository.Readyness), Is.EqualTo(("again", Readyness.Ready)));
    }

    [Test]
    public async Task ChangingBackAsksAgainAndIgnoresTheFirstAnswer([Values] ConnectionMode mode)
    {
      var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Server.Handler = async r =>
      {
        if (r.Number == 1)
        {
          await release.Task;
          await r.Answer(403);
        }

        await Send(r, mode, $"ETag: \"{r.Number}\"");
      };
      var config = Connect(mode);
      var ling = config.NewContext().UserKey("ling").Build();
      await Eventually(() => Server.Requests.Length == 1);
      var orm = config.NewContext().UserKey("orm").Build();
      var again = config.NewContext().UserKey("ling").Build();
      release.SetResult(true);
      await Task.WhenAll(ling, orm, again);
      Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("userkey=ling"));
      Assert.That((config.Readyness, config.ConnectionFailed), Is.EqualTo((Readyness.Ready, false)));
      Assert.That(Server.Requests.Select(r => r.Header("If-None-Match")), Is.All.Null);
    }

    [Test]
    public async Task LateFeaturesAreNeverTakenForTheNewContexts()
    {
      var repository = new FeatureHubRepository();
      repository.ContextChanging("0");
      var current = "0";
      var done = false;
      var late = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
      {
        while (!Volatile.Read(ref done))
        {
          var header = Volatile.Read(ref current);
          repository.ForContext(header).UpdateFeatures(new[] {SpecVectorsTest.State("id-pastry", 1, "pastry", header)});
        }
      })).ToArray();

      for (var i = 1; i <= 1000; i++)
      {
        var header = i.ToString();
        repository.ContextChanging(header);
        Volatile.Write(ref current, header);
        var (state, feature) = await repository.WaitForContext(header, "pastry", TimeSpan.FromSeconds(5), default);
        Assert.That(state, Is.EqualTo(FeatureHubRepository.ContextState.Held));
        Assert.That(feature.Value, Is.EqualTo(header));
      }

      Volatile.Write(ref done, true);
      await Task.WhenAll(late);
    }

    // client-default-headers. HttpClient has no way to leave one out, which the documentation says
    [Test]
    public async Task TheSdksHeadersReplaceTheHttpClientsOwn([Values] ConnectionMode mode)
    {
      Server.Handler = async r =>
      {
        if (mode != ConnectionMode.Streaming)
        {
          await r.Answer(r.Number == 1 ? 200 : 304, r.Number == 1 ? Environment() : "", "ETag: \"orm\"");
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature()}]", "orm");
        if (r.Number > 1) await r.Hold();
        await r.Event("bye", "{}");
      };
      using var http = new HttpClient();
      http.DefaultRequestHeaders.Add("X-FeatureHub", "userkey=ling");
      http.DefaultRequestHeaders.Add("If-None-Match", "\"ling\"");
      http.DefaultRequestHeaders.Add("Last-Event-ID", "ling");
      var config = Config(ServerKey, new ConnectionOptions {ReconnectPolicy = Quickly(), HttpClient = http});
      if (mode == ConnectionMode.ActivePolling) config.UseActivePolling(TimeSpan.FromMilliseconds(20));
      if (mode == ConnectionMode.PassivePolling) config.UsePassivePolling(TimeSpan.FromMilliseconds(1));
      var context = await config.NewContext().UserKey("orm").Build();
      await Eventually(() =>
      {
        _ = context["pastry"].StringValue;
        return Server.Requests.Length >= 2;
      });

      Assert.That(Server.Requests.Select(r => r.Header("x-featurehub")), Is.All.EqualTo("userkey=orm"));
      if (mode == ConnectionMode.Streaming) Assert.That(Server.Requests[1].Header("Last-Event-ID"), Is.EqualTo("orm"));
      else Assert.That(Server.Requests[1].Header("If-None-Match"), Is.EqualTo("\"orm\""));
      Assert.That(Warnings.Count(w => w.Contains("default headers")), Is.EqualTo(1));
    }
  }
}
