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
  /// featurehub-protocol.yaml providers.context_change.requests: what a request says, and what it brings, is for one context.
  /// A server evaluated key is for one user, always: here their plan changes, from uni to fwend.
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
        var uni = context.Attr("plan", "uni" + wait).Build();
        if (wait > 0) await Task.Delay(wait);
        await context.Attr("plan", "fwend" + wait).Build();
        await uni;
        Assert.That(context["pastry"].StringValue, Is.EqualTo("plan=fwend" + wait));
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
        var uni = r.Header("x-featurehub") == "plan=uni";
        if (uni) await release.Task;
        if (!uni && !rejectedToo) await Send(r, mode, "X-Shop: kwong");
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
      _ = config.NewContext().Attr("plan", "uni").Build();
      await Eventually(() => Server.Requests.Length == 1);

      // the first thing that Build() does
      repository.ContextChanging("plan=fwend");
      release.SetResult(true);
      await Task.Delay(100);
      Assert.That((config.ConnectionFailed, config.EnvironmentStale, repository.HasFeatures), Is.EqualTo((false, false, false)));

      var fwend = await config.NewContext().Attr("plan", "fwend").Build();
      Assert.That(Server.Requests.Last().Header("x-featurehub"), Is.EqualTo("plan=fwend"));
      if (rejectedToo)
      {
        await Eventually(() => events.Count == 1);
        Assert.That(events, Is.EqualTo(new[] {stale ? ConnectionEvent.EnvironmentStale : ConnectionEvent.ConnectionFailed}));
        return;
      }

      Assert.That(fwend["pastry"].StringValue, Is.EqualTo("plan=fwend"));
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
      Assert.That(events, Is.Empty);
    }

    public enum Told
    {
      Readyness,
      NewFeatures,
      Feature
    }

    // the listener is told while uni's full set is being taken in
    [Test]
    public async Task AListenerThatChangesTheContextIsNotGivenTheLastOnesFeaturesAsTheNewOnes([Values] ConnectionMode mode,
      [Values] Told told)
    {
      var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      Server.Handler = async r =>
      {
        if (r.Header("x-featurehub") == "plan=fwend") await release.Task;
        await Send(r, mode, "X-Shop: kwong");
      };
      var config = Connect(mode);
      var repository = (FeatureHubRepository) config.Repository;
      var context = config.NewContext();
      Task changed = null;
      void Change()
      {
        if (changed == null) changed = context.Attr("plan", "fwend").Build();
      }

      if (told == Told.Readyness) repository.ReadynessHandler += (sender, readyness) => Change();
      if (told == Told.NewFeatures) repository.NewFeatureHandler += (sender, r) => Change();
      if (told == Told.Feature) repository.FeatureState("pastry").FeatureUpdateHandler += (sender, feature) => Change();

      var uni = context.Attr("plan", "uni").Build();
      await Eventually(() => changed != null && Server.Requests.Length == 2);
      await Task.Delay(50);
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Stale));
      Assert.That(changed.IsCompleted, Is.False);
      Assert.That(uni.IsCompleted, Is.False);
      Assert.That((await repository.WaitForContext("plan=fwend", "pastry", TimeSpan.Zero, CancellationToken.None)).State,
        Is.EqualTo(FeatureHubRepository.ContextState.Waiting));

      release.SetResult(true);
      await changed;
      await uni;
      Assert.That(context["pastry"].StringValue, Is.EqualTo("plan=fwend"));
      Assert.That(config.Readyness, Is.EqualTo(Readyness.Ready));
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
    }

    // transport-late-features
    [Test]
    public void AConnectionOfYourOwnCanSayWhichContextItsFeaturesAreFor()
    {
      var repository = new FeatureHubRepository();
      IFeatureRepositoryContext given = repository;
      FeatureState State(string value, string key = "pastry") => SpecVectorsTest.State("id-" + key, 1, key, value);

      repository.ContextChanging("plan=uni");
      var uni = given.ForContext("plan=uni");
      Assert.That(uni.UpdateFeatures(new[] {State("tofu")}));
      repository.ContextChanging("plan=fwend");

      Assert.That(uni.UpdateFeatures(new[] {State("late")}), Is.False);
      Assert.That(uni.UpdateFeature(State("late")), Is.False);
      Assert.That(uni.DeleteFeature(State("late")), Is.False);
      Assert.That(uni.Notify(SSEResultState.Features, $"[{Feature(value: "\"late\"")}]"), Is.False);
      Assert.That(uni.Notify(SSEResultState.Feature, Feature(value: "\"late\"")), Is.False);
      Assert.That(uni.Notify(SSEResultState.DeleteFeature, "{\"key\":\"pastry\"}"), Is.False);
      Assert.That(uni.Notify(SSEResultState.Bye, null), Is.False);
      Assert.That(uni.Notify(SSEResultState.Failure, null), Is.False);
      Assert.That(uni.MarkEnvironmentStale(), Is.False);
      Assert.That((repository["pastry"].StringValue, repository.Readyness, repository.StoppedForGood),
        Is.EqualTo(("tofu", Readyness.Stale, false)));

      var fwend = given.ForContext("plan=fwend");
      Assert.That(fwend.UpdateFeatures(new[] {State("char-siu")}));
      Assert.That((repository["pastry"].StringValue, repository.Readyness), Is.EqualTo(("char-siu", Readyness.Ready)));
      Assert.That(fwend.Notify(SSEResultState.Failure, null));
      Assert.That(repository.ConnectionFailed);
    }

    private static FeatureState For(string plan, int version, string key = "pastry", string id = "1") =>
      SpecVectorsTest.State(id, version, key, plan);

    private static FeatureHubRepository Holding(string plan, params FeatureState[] features)
    {
      var repository = new FeatureHubRepository();
      repository.ContextChanging("plan=" + plan);
      repository.ForContext("plan=" + plan).UpdateFeatures(features);
      return repository;
    }

    // new-context-older-version
    [Test]
    public void ANewContextsFirstSetReplacesTheLastOnesWhateverTheVersions(
      [Values(FeatureSources.Edge, FeatureSources.Redis)] string source, [Values] bool andBack)
    {
      var repository = Holding("uni", For("uni", 5));
      repository.ContextChanging("plan=fwend");
      if (andBack) repository.ContextChanging("plan=uni");
      repository.UpdateFeatures(new[] {For("fwend", 4)}, source);
      Assert.That(repository["pastry"].StringValue, Is.EqualTo("fwend"));
      repository.UpdateFeatures(new[] {For("late", 3)}, source);
      Assert.That(repository["pastry"].StringValue, Is.EqualTo("fwend"));
    }

    // new-context-single-update
    [Test]
    public async Task ASingleUpdateDoesNotGoAmongTheLastContextsFeatures(
      [Values(FeatureSources.Edge, FeatureSources.Redis)] string source, [Values] bool stops, [Values] bool raw)
    {
      var repository = Holding("uni", For("uni", 1), For("uni", 1, "tofu", "2"));
      var told = new ConcurrentQueue<string>();
      repository["pastry"].FeatureUpdateHandler += (s, f) => told.Enqueue("pastry");
      repository["tofu"].FeatureUpdateHandler += (s, f) => told.Enqueue("tofu");
      repository["chago"].FeatureUpdateHandler += (s, f) => told.Enqueue("chago");
      repository.NewFeatureHandler += (s, r) => told.Enqueue("new");
      repository.FeaturesChangedHandler += (s, keys) => told.Enqueue("changed");
      var updates = new ConcurrentQueue<FeatureUpdateKind>();
      repository.AddFeatureUpdateListener(u => updates.Enqueue(u.Kind));
      string Held() => string.Join(" ", new[] {"pastry", "tofu", "chago"}.Select(k => repository[k].StringValue ?? "-"));

      repository.ContextChanging("plan=fwend");
      var fwend = repository.ForContext("plan=fwend");
      void Update(FeatureState feature)
      {
        if (source != FeatureSources.Edge) repository.UpdateFeature(feature, source);
        else if (raw) fwend.Notify(SSEResultState.Feature, FeatureStateJson.Write(feature).ToString());
        else fwend.UpdateFeature(feature);
      }

      void Delete(FeatureState feature)
      {
        if (source != FeatureSources.Edge) repository.DeleteFeature(feature, source);
        else if (raw) fwend.Notify(SSEResultState.DeleteFeature, FeatureStateJson.Write(feature).ToString());
        else fwend.DeleteFeature(feature);
      }

      Update(For("fwend", 2));
      Update(For("fwend", 1, "chago", "3"));
      Delete(For("fwend", 1, "tofu", "2"));
      Assert.That(Held(), Is.EqualTo("uni uni -"));
      Assert.That(told, Is.Empty);
      await Eventually(() => updates.Count == 3, "a store is still told");

      if (stops)
      {
        fwend.Notify(SSEResultState.Failure, null);
        repository.ContextChanging("plan=uni");
        var (state, feature) = await repository.WaitForContext("plan=uni", "pastry", TimeSpan.FromSeconds(1), default);
        Assert.That((state, feature?.Value), Is.EqualTo((FeatureHubRepository.ContextState.Held, (object) "uni")));
        return;
      }

      fwend.UpdateFeatures(new[] {For("fwend", 1), For("fwend", 1, "tofu", "2")});
      Assert.That(Held(), Is.EqualTo("fwend fwend -"));
      Update(For("newer", 2));
      Delete(For("fwend", 1, "tofu", "2"));
      Assert.That(Held(), Is.EqualTo("newer - -"));
    }

    [Test]
    public void ASingleUpdateDoesNotGoIntoTheLastContextsEmptySet()
    {
      var repository = Holding("uni");
      repository.ContextChanging("plan=fwend");
      var fwend = repository.ForContext("plan=fwend");
      Assert.That(fwend.UpdateFeature(For("fwend", 1)), Is.False);
      Assert.That(repository.Exists("pastry"), Is.False);
      fwend.UpdateFeatures(new FeatureState[0]);
      Assert.That(fwend.UpdateFeature(For("fwend", 1)));
      Assert.That(repository["pastry"].StringValue, Is.EqualTo("fwend"));
    }

    // FeatureHub would take it that we have everything up to that event
    [TestCase("feature"), TestCase("delete_feature"), TestCase("ack")]
    public async Task NoEventIdIsSentUntilTheNewContextsFeaturesArrive(string type)
    {
      Server.Handler = async r =>
      {
        var changed = r.Header("x-featurehub") == "plan=fwend";
        if (!changed || r.Number > 2)
        {
          await Send(r, ConnectionMode.Streaming);
          return;
        }

        await r.OpenStream();
        await r.Event(type, type == "ack" ? "{}" : Feature(value: "\"early\"", version: 2), "2");
      };
      var context = await Connect(ConnectionMode.Streaming).NewContext().Attr("plan", "uni").Build();
      await context.Attr("plan", "fwend").Build();
      Assert.That(context["pastry"].StringValue, Is.EqualTo("plan=fwend"));
      Assert.That(Server.Requests.Select(r => r.Header("Last-Event-ID")), Is.EqualTo(new string[] {null, null, null}));
    }

    [Test]
    public void WhatAStoreGaveFirstIsTheFirstContexts([Values] bool changing)
    {
      var repository = new FeatureHubRepository();
      repository.UpdateFeatures(new[] {For("stored", 5)}, FeatureSources.Redis);
      if (changing) repository.ContextChanging("plan=uni");
      repository.ForContext("plan=uni").UpdateFeatures(new[] {For("older", 4)});
      Assert.That(repository["pastry"].StringValue, Is.EqualTo("stored"));
    }

    // renamed-feature-store, where the source is sent the context
    [Test]
    public void AStoresCopyForANewContextIsNotOutOfDate([Values] bool otherType)
    {
      var repository = Holding("uni", otherType
        ? SpecVectorsTest.State("1", 1, "old", 1, FeatureValueType.NUMBER) : For("uni", 1, "new"));
      repository.ContextChanging("plan=fwend");
      repository.UpdateFeatures(new[] {For("fwend", 1, "old")}, FeatureSources.Redis);
      Assert.That((repository["old"].StringValue, repository.Exists("new")), Is.EqualTo(("fwend", false)));

      // and FeatureHub has still sent nothing for this context
      repository.UpdateFeature(For("fwend", 1, "new"), FeatureSources.Redis);
      Assert.That((repository["new"].StringValue, repository.Exists("old")), Is.EqualTo(("fwend", false)));
      repository.UpdateFeatures(new[] {For("fwend", 1, "new")});
      repository.UpdateFeatures(new[] {For("fwend", 1, "old")}, FeatureSources.Redis);
      Assert.That((repository["new"].StringValue, repository.Exists("old")), Is.EqualTo(("fwend", false)));
    }

    // transport.context_of_features.changed_back
    [Test]
    public void ChangingBackIsAnotherChange()
    {
      var repository = Holding("uni", For("uni", 1));
      var first = repository.ForContext("plan=uni");
      repository.ContextChanging("plan=fwend");
      var early = repository.ForContext("plan=uni"); // fwend's is the current one
      repository.ContextChanging("plan=uni");
      foreach (var late in new[] {first, early})
      {
        Assert.That(late.UpdateFeatures(new[] {For("late", 9)}), Is.False);
        Assert.That(late.Notify(SSEResultState.Failure, null), Is.False);
        Assert.That(late.MarkEnvironmentStale(), Is.False);
      }

      Assert.That((repository["pastry"].StringValue, repository.StoppedForGood), Is.EqualTo(("uni", false)));
      Assert.That(repository.ForContext("plan=uni").UpdateFeatures(new[] {For("again", 1)}));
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
      var uni = config.NewContext().Attr("plan", "uni").Build();
      await Eventually(() => Server.Requests.Length == 1);
      var fwend = config.NewContext().Attr("plan", "fwend").Build();
      var again = config.NewContext().Attr("plan", "uni").Build();
      release.SetResult(true);
      await Task.WhenAll(uni, fwend, again);
      Assert.That(config.Repository["pastry"].StringValue, Is.EqualTo("plan=uni"));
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
          await r.Answer(r.Number == 1 ? 200 : 304, r.Number == 1 ? Environment() : "", "ETag: \"fwend\"");
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{Feature()}]", "fwend");
        if (r.Number > 1) await r.Hold();
        await r.Event("bye", "{}");
      };
      using var http = new HttpClient();
      http.DefaultRequestHeaders.Add("X-FeatureHub", "plan=uni");
      http.DefaultRequestHeaders.Add("If-None-Match", "\"uni\"");
      http.DefaultRequestHeaders.Add("Last-Event-ID", "uni");
      var config = Config(ServerKey, new ConnectionOptions {ReconnectPolicy = Quickly(), HttpClient = http});
      if (mode == ConnectionMode.ActivePolling) config.UseActivePolling(TimeSpan.FromMilliseconds(20));
      if (mode == ConnectionMode.PassivePolling) config.UsePassivePolling(TimeSpan.FromMilliseconds(1));
      var context = await config.NewContext().Attr("plan", "fwend").Build();
      await Eventually(() =>
      {
        _ = context["pastry"].StringValue;
        return Server.Requests.Length >= 2;
      });

      Assert.That(Server.Requests.Select(r => r.Header("x-featurehub")), Is.All.EqualTo("plan=fwend"));
      if (mode == ConnectionMode.Streaming) Assert.That(Server.Requests[1].Header("Last-Event-ID"), Is.EqualTo("fwend"));
      else Assert.That(Server.Requests[1].Header("If-None-Match"), Is.EqualTo("\"fwend\""));
      Assert.That(Warnings.Count(w => w.Contains("default headers")), Is.EqualTo(1));
    }
  }
}
