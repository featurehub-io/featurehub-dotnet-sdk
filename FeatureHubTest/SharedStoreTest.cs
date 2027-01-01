using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace FeatureHubTest
{
  /// <summary>
  /// The rules the Redis and Memcache stores share (feature-store.yaml), with a server that does what it is told.
  /// </summary>
  class SharedStoreTest
  {
    private sealed class Server
    {
      public string Item;
      public int Version;
      public int Writes;

      public void Set(string item)
      {
        Item = item;
        Version++;
      }
    }

    private sealed class Store : SharedFeatureStore
    {
      private readonly Server _server;
      public Func<Task> BeforeOpen = () => Task.CompletedTask;
      public Func<Task> AfterRead = () => Task.CompletedTask;
      public Func<Task> BeforeWrite = () => Task.CompletedTask;
      public bool Full;
      public bool Interrupted;
      public bool ConnectionClosed;

      public Store(Server server, bool isCache, SharedFeatureStoreOptions options = null) : base("tofu", "tofu-store",
        isCache, options ?? new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero})
      {
        _server = server;
      }

      public int Reads;
      public bool IsReadOnly => ReadOnly;
      public void Refresh() => RefreshSoon();
      protected override bool ServerConnected => true;
      protected override Task Open(string name) => BeforeOpen();

      protected override async Task<StoredFeatures> Read()
      {
        var item = _server.Item;
        var version = _server.Version;
        Reads++;
        await AfterRead();
        var features = FeatureSetJson.Read(item);
        return new StoredFeatures(features, features == null ? null : FeaturesSha.Of(features),
          item == null ? null : (object) version);
      }

      protected override async Task<WriteResult> Write(string features, string sha, StoredFeatures read)
      {
        await BeforeWrite();
        _server.Writes++;
        if (Full) return WriteResult.TooLarge;
        if (Interrupted)
        {
          Interrupted = false;
          return WriteResult.Interrupted;
        }

        if (read.Token == null ? _server.Item != null : !read.Token.Equals(_server.Version)) return WriteResult.Interrupted;
        _server.Set(features);
        return WriteResult.Written;
      }

      protected override Task CloseConnection()
      {
        ConnectionClosed = true;
        return Task.CompletedTask;
      }
    }

    private Server _server;
    private FeatureHubRepository _repository;
    private ConcurrentQueue<string> _errors;
    private EventHandler<string> _errorLogger;
    private EventHandler<ExceptionEvent> _exceptionLogger;

    [SetUp]
    public void Start()
    {
      _server = new Server();
      _repository = new FeatureHubRepository();
      _errors = new ConcurrentQueue<string>();
      var errors = _errors;
      FeatureLogging.ErrorLogger += _errorLogger = (sender, message) => errors.Enqueue(message);
      FeatureLogging.ExceptionLogger += _exceptionLogger = (sender, e) => errors.Enqueue(e.Message);
    }

    [TearDown]
    public void Stop()
    {
      FeatureLogging.ErrorLogger -= _errorLogger;
      FeatureLogging.ExceptionLogger -= _exceptionLogger;
    }

    private static FeatureState[] Features(string features) => features.Split(' ', StringSplitOptions.RemoveEmptyEntries)
      .Select(f => f.Split(':')).Select(f => SpecVectorsTest.State(f[0], long.Parse(f[1]), value: f[0] + f[1])).ToArray();

    private static string Json(string features) => features == null ? null : FeatureSetJson.Write(Features(features));

    private static string Text(IEnumerable<FeatureState> features) => features == null ? null
      : string.Join(" ", features.Select(f => $"{f.Id}:{f.VarVersion}").OrderBy(f => f, StringComparer.Ordinal));

    private string Stored => Text(FeatureSetJson.Read(_server.Item));
    private Task Holds(string features) => ServerTest.Eventually(() => Stored == features, features);
    private Task Attach(Store store) => store.Attach(new FeatureStoreTarget(_repository, "http://localhost", "kwong/ling*orm"));

    private Task AttachReadOnly(Store store) =>
      store.Attach(new FeatureStoreTarget(_repository, null, "kwong/ling*orm", readOnly: true));

    private static SharedFeatureStoreOptions Every(int milliseconds) =>
      new SharedFeatureStoreOptions {RefreshInterval = TimeSpan.FromMilliseconds(milliseconds)};

    [Test]
    public async Task ReadOnlyFollowsTheStore([Values] bool isCache)
    {
      _server.Set(Json("ling:1 chago:1"));
      var store = new Store(_server, isCache, Every(10));
      await AttachReadOnly(store);
      Assert.That(store.IsReadOnly);
      Assert.That(_repository.Readyness, Is.EqualTo(Readyness.Ready));
      Assert.That(Text(_repository.HeldFeatures()), Is.EqualTo("chago:1 ling:1"));

      var updates = 0;
      _repository.AddFeatureUpdateListener(_ => Interlocked.Increment(ref updates));
      var reads = store.Reads;
      await ServerTest.Eventually(() => store.Reads > reads + 3);
      Assert.That(updates, Is.Zero);

      _server.Set(Json("ling:2 orm:1"));
      await ServerTest.Eventually(() => Text(_repository.HeldFeatures()) == "ling:2 orm:1");
      await ServerTest.Eventually(() => updates > 0, "the listener is told"); // on another thread
      reads = store.Reads;
      await ServerTest.Eventually(() => store.Reads > reads + 3);
      Assert.That(updates, Is.EqualTo(1));

      await store.Close();
      Assert.That(store.ConnectionClosed);
      Assert.That(_server.Writes, Is.Zero);
    }

    // the write that is owed is for one version: a copy another process stored since is not replaced
    [Test]
    public async Task AWriteGivenUpAsTheStoreStartsIsOnlyMadeForItsVersion([Values] bool isCache)
    {
      var open = new TaskCompletionSource<bool>();
      var writes = 0;
      var store = new Store(_server, isCache, new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero, RetryUpdateCount = 2}) {BeforeOpen = () => open.Task};
      store.BeforeWrite = () => ++writes == 2 || writes == 3 ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
      var attached = Attach(store);
      FeatureState Ling(long version, bool locked) => new FeatureState("ling", "ling", locked, version, FeatureValueType.STRING, "tofu");
      _repository.UpdateFeatures(new[] {Ling(1, false)});
      _repository.UpdateFeature(Ling(1, true));
      open.SetResult(true);
      await attached;
      await ServerTest.Eventually(() => writes >= 3);
      await Task.Delay(20);

      _server.Set(FeatureSetJson.Write(new[] {Ling(2, true)}));
      var reads = store.Reads;
      _repository.UpdateFeature(Ling(2, false));
      await ServerTest.Eventually(() => store.Reads > reads);
      await Task.Delay(50);
      Assert.That(FeatureSetJson.Read(_server.Item).Single().L, Is.True);
      await store.Close();
    }

    // own-store-is-a-store
    [TestCase("my-cache-store", null), TestCase("my-cache", "ling:2")]
    public async Task OnlyWhatIsNotFromAStoreIsWritten(string source, string expected)
    {
      var store = new Store(_server, false);
      await Attach(store);
      _repository.UpdateFeatures(Features("ling:2"), source);
      if (expected != null) await Holds(expected);
      await Task.Delay(50);
      Assert.That(Stored, Is.EqualTo(expected));
      await store.Close();
    }

    [Test]
    public async Task ReadOnlyNeverWrites([Values] bool isCache, [Values(null, "ling:1")] string stored)
    {
      _server.Set(Json(stored));
      var store = new Store(_server, isCache, Every(10));
      await AttachReadOnly(store);
      _repository.UpdateFeatures(Features("ling:2 orm:1"));
      _repository.UpdateFeature(Features("fiona:1")[0]);
      _repository.DeleteFeature(Features("orm:1")[0]);
      await Task.Delay(50);
      Assert.That(_server.Writes, Is.Zero);
      Assert.That(Stored, Is.EqualTo(stored));

      // nor does what the application did stop it reading
      _server.Set(Json("ling:3"));
      await ServerTest.Eventually(() => Text(_repository.HeldFeatures()) == "ling:3");
      await store.Close();
      Assert.That(_server.Writes, Is.Zero);
    }

    [Test]
    public async Task ReadOnlyKeepsWhatItHasWhenTheStoreFails([Values] bool isCache)
    {
      _server.Set(Json("ling:1"));
      var failing = false;
      var store = new Store(_server, isCache, Every(10))
      {
        AfterRead = () => failing ? throw new InvalidOperationException("always wonder") : Task.CompletedTask
      };
      await AttachReadOnly(store);

      async Task Keeps()
      {
        var reads = store.Reads;
        await ServerTest.Eventually(() => store.Reads > reads + 3);
        Assert.That(Text(_repository.HeldFeatures()), Is.EqualTo("ling:1"));
        Assert.That(_repository.Readyness, Is.EqualTo(Readyness.Ready));
      }

      failing = true;
      await Keeps();
      failing = false;
      _server.Set(null);
      await Keeps();
      _server.Set("keep silent");
      await Keeps();
      _server.Set("null");
      await Keeps();

      _server.Set(Json("ling:2"));
      await ServerTest.Eventually(() => Text(_repository.HeldFeatures()) == "ling:2");
      await store.Close();
    }

    // store-nothing-valid
    [Test]
    public async Task NothingValidIsUnreadableAndIsLoadedOnceRepaired([Values] bool isCache, [Values] bool readOnly,
      [Values("[{}]", "[null]", "[{\"key\":\"ling\"}, 1]")] string nothingValid)
    {
      _server.Set(Json("ling:1"));
      var store = new Store(_server, isCache, Every(10));
      await (readOnly ? AttachReadOnly(store) : Attach(store));

      _server.Set(nothingValid);
      var reads = store.Reads;
      await ServerTest.Eventually(() => store.Reads > reads + 3);
      Assert.That(Text(_repository.HeldFeatures()), Is.EqualTo("ling:1"));

      _server.Set(Json("ling:2 orm:1"));
      await ServerTest.Eventually(() => Text(_repository.HeldFeatures()) == "ling:2 orm:1");
      await store.Close();
    }

    // store-set-with-nothing-valid
    [Test]
    public async Task WhatIsNotValidIsSkippedBesideWhatIs([Values] bool readOnly,
      [Values("{}", "null", "1", "\"tofu\"", "[]")] string notValid)
    {
      _server.Set($"[{notValid},{Json("ling:1 orm:1").Substring(1)}");
      var store = new Store(_server, false);
      await (readOnly ? AttachReadOnly(store) : Attach(store));
      Assert.That(Text(_repository.HeldFeatures()), Is.EqualTo("ling:1 orm:1"));
      await store.Close();
    }

    [Test]
    public async Task AReadOnlyProviderBecomesReadyLate([Values] bool isCache, [Values] bool outOfReach)
    {
      var failing = outOfReach;
      if (outOfReach) _server.Set(Json("ling:1"));
      var store = new Store(_server, isCache, Every(10))
      {
        AfterRead = () => failing ? throw new InvalidOperationException("always wonder") : Task.CompletedTask
      };
      var provider = new FeatureHubProvider(EdgeFeatureHubConfig.ReadOnly("kwong/ling*orm", store),
        new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(50)});
      Assert.ThrowsAsync<OpenFeature.Error.GeneralException>(() => provider.InitializeAsync(OpenFeature.Model.EvaluationContext.Empty));
      Assert.That(store.ConnectionClosed, Is.False);

      failing = false;
      _server.Set(Json("ling:1"));
      await ServerTest.Eventually(() => provider.ResolveStringValueAsync("ling", "pastry").Result.Value == "ling1");
      await provider.ShutdownAsync();
      Assert.That(store.ConnectionClosed);
    }

    [Test]
    public async Task AProviderThatBecomesReadyLateKeepsItsStores([Values] bool isCache)
    {
      _server.Set(null);
      var store = new Store(_server, isCache);
      var status = 503;
      using (var server = new FakeServer(r => r.Answer(status, ServerTest.Environment(ServerTest.Feature("ling")))))
      {
        PollingLimits.TestMode = true;
        try
        {
          var config = new EdgeFeatureHubConfig(server.Url, "kwong/ling*orm").AddStore(store)
            .UseActivePolling(TimeSpan.FromMilliseconds(20));
          var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(50)});
          Assert.ThrowsAsync<OpenFeature.Error.GeneralException>(() => provider.InitializeAsync(OpenFeature.Model.EvaluationContext.Empty));
          Assert.That(store.ConnectionClosed, Is.False);

          status = 200;
          await Holds("id-ling:1");
          await provider.ShutdownAsync();
          Assert.That(store.ConnectionClosed);
        }
        finally
        {
          PollingLimits.TestMode = false;
        }
      }
    }

    // replaced_connection.stores: another connection can replace the one that was rejected
    [Test]
    public async Task AProvidersStoresWorkOnceItsConnectionIsReplaced([Values("before features", "late", "after features")] string rejected,
      [Values] ConnectionMode mode, [Values] bool isCache, [Values] bool filledMeanwhile)
    {
      var store = new Store(_server, isCache);
      var status = rejected == "late" ? 503 : rejected == "after features" ? 200 : 403;
      var version = 1;
      var answers = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      using (var server = new FakeServer(async r =>
      {
        if (version == 2) await answers.Task;
        var feature = $"{{\"id\":\"ling\",\"key\":\"ling\",\"l\":false,\"version\":{version},\"type\":\"STRING\",\"value\":\"ling{version}\"}}";
        if (status != 200) await r.Answer(status);
        else if (r.Header("Accept") != "text/event-stream") await r.Answer(200, ServerTest.Environment(feature));
        else
        {
          await r.OpenStream();
          await r.Event("features", $"[{feature}]");
          await r.Hold();
        }
      }))
      {
        PollingLimits.TestMode = true;
        var config = new EdgeFeatureHubConfig(server.Url, "kwong/ling*orm").AddStore(store).UseActivePolling(TimeSpan.FromMilliseconds(20));
        var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(rejected == "late" ? 50 : 5000)});
        try
        {
          var started = provider.InitializeAsync(OpenFeature.Model.EvaluationContext.Empty);
          if (rejected == "late") Assert.ThrowsAsync<OpenFeature.Error.GeneralException>(() => started);
          else if (rejected == "after features") await started;
          else Assert.ThrowsAsync<OpenFeature.Error.ProviderFatalException>(() => started);
          if (rejected == "after features") await Holds("ling:1");

          status = 403;
          await ServerTest.Eventually(() => config.ConnectionFailed);
          await Task.Delay(50);
          Assert.That(config.Readyness, Is.EqualTo(rejected == "after features" ? Readyness.Stale : Readyness.Failed));
          if (filledMeanwhile)
          {
            _server.Set(Json("ling:1 orm:1"));
            await Refreshed(store);
            Assert.That(config.Readyness, Is.EqualTo(rejected == "after features" ? Readyness.Stale : Readyness.Failed));
          }

          status = 200;
          version = 2;
          // it does not poll again in this test, as FeatureHub's next set would remove what only the store has
          if (mode == ConnectionMode.Streaming) config.UseStreaming();
          else if (mode == ConnectionMode.ActivePolling) config.UseActivePolling(TimeSpan.FromMinutes(1));
          else config.UsePassivePolling(TimeSpan.FromMinutes(1));

          if (filledMeanwhile) Assert.That(config.Readyness, Is.EqualTo(Readyness.Stale));
          answers.SetResult(true);
          async Task<string> Read(string key) => (await provider.ResolveStringValueAsync(key, "keep silent")).Value;
          await ServerTest.Eventually(() => Read("ling").Result == "ling2" && Stored == "ling:2");

          _server.Set(Json("ling:2 tofu:1"));
          store.Refresh();
          await ServerTest.Eventually(() => ((FeatureHubRepository) config.Repository).GetFeature("tofu").StringValue == "tofu1");
          Assert.That(store.ConnectionClosed, Is.False);
          await provider.ShutdownAsync();
          Assert.That(store.ConnectionClosed);
        }
        finally
        {
          await provider.ShutdownAsync();
          PollingLimits.TestMode = false;
        }
      }
    }

    // it keeps them open in case its connection is replaced, but not for ever
    [Test]
    public async Task ARejectedProvidersStoresAreClosedOnceOpenFeatureHasAnother([Values] bool shutsDown)
    {
      var store = new Store(_server, false);
      using (var server = new FakeServer(r => r.Answer(403)))
      {
        var domain = Guid.NewGuid().ToString();
        var config = new EdgeFeatureHubConfig(server.Url, "kwong/ling*orm").AddStore(store).UsePassivePolling(TimeSpan.FromMinutes(1));
        var provider = new FeatureHubProvider(config);
        await OpenFeature.Api.Instance.SetProviderAsync(domain, provider);
        Assert.That(config.Readyness, Is.EqualTo(Readyness.Failed));
        Assert.That(store.ConnectionClosed, Is.False);
        if (shutsDown) await config.Close();
        else await OpenFeature.Api.Instance.SetProviderAsync(domain, new OpenFeature.Providers.Memory.InMemoryProvider());
        await ServerTest.Eventually(() => store.ConnectionClosed);
        await provider.ShutdownAsync();
      }
    }

    [Test]
    public async Task ReadOnlyFeaturesReplaceAYamlStoresWhateverTheOrder([Values] bool addedLater)
    {
      var file = System.IO.Path.GetTempFileName();
      System.IO.File.WriteAllText(file, "flagValues:\n  tofu: char-siu\n");
      try
      {
        _server.Set(Json("ling:1"));
        var store = new Store(_server, false);
        var yaml = new LocalYamlFeatureStore(file);
        var config = addedLater
          ? EdgeFeatureHubConfig.ReadOnly("kwong/ling*orm", store).AddStore(yaml)
          : EdgeFeatureHubConfig.ReadOnly("kwong/ling*orm", store, yaml);
        await config.Init();
        Assert.That(yaml.Connected);
        Assert.That(Text(((FeatureHubRepository) config.Repository).HeldFeatures()), Is.EqualTo("ling:1"));
        await config.Close();
      }
      finally
      {
        System.IO.File.Delete(file);
      }
    }

    // read-only-yaml-after-store
    [Test]
    public async Task ReadOnlyAYamlStoreAfterTheStoresFeaturesIsIgnored([Values] bool isCache)
    {
      var file = System.IO.Path.GetTempFileName();
      System.IO.File.WriteAllText(file, "flagValues:\n  ling: char-siu\n  tofu: char-siu\n");
      try
      {
        var target = new FeatureStoreTarget(_repository, null, "kwong/ling*orm", readOnly: true);
        var store = new Store(_server, isCache);
        await store.Attach(target);
        await new LocalYamlFeatureStore(file).Attach(target);
        Assert.That(_repository["tofu"].StringValue, Is.EqualTo("char-siu"), "there was nothing else yet");

        _server.Set(Json("ling:0 orm:1"));
        await Refreshed(store);
        await ServerTest.Eventually(() => Held == "ling:0 orm:1");

        var told = 0;
        _repository.NewFeatureHandler += (sender, r) => told++;
        _repository.AddFeatureUpdateListener(u => told++);
        var yaml = new LocalYamlFeatureStore(file);
        await yaml.Attach(target);
        await Task.Delay(50);
        Assert.That(Held, Is.EqualTo("ling:0 orm:1"));
        Assert.That(_repository["ling"].StringValue, Is.EqualTo("ling0"));
        Assert.That(told, Is.Zero);
        Assert.That(yaml.Connected, Is.False);
        await store.Close();
      }
      finally
      {
        System.IO.File.Delete(file);
      }
    }

    [Test]
    public async Task ReadOnlyTheStoreWinsWhateverTheVersions([Values] bool isCache)
    {
      _repository.UpdateFeatures(new[]
      {
        SpecVectorsTest.State("ling", 7, value: "old"), SpecVectorsTest.State("orm", 7, "tofu", "old")
      }, FeatureSources.LocalYaml);
      _server.Set(FeatureSetJson.Write(new[]
      {
        SpecVectorsTest.State("ling", 2, value: "new"), SpecVectorsTest.State("orm-2", 1, "tofu", "new")
      }));
      var store = new Store(_server, isCache);
      await AttachReadOnly(store);
      Assert.That((_repository["ling"].StringValue, _repository["tofu"].StringValue), Is.EqualTo(("new", "new")));
      await store.Close();
    }

    // a store appends what it adds, so the last is the one made again
    [Test]
    public async Task TheLastOfTwoStoredFeaturesWithAKeyIsUsed([Values] bool isCache, [Values] bool readOnly)
    {
      _server.Set(FeatureSetJson.Write(new[]
      {
        SpecVectorsTest.State("orm", 7, "tofu", "old"), SpecVectorsTest.State("orm-2", 1, "tofu", "new")
      }));
      var store = new Store(_server, isCache);
      await (readOnly ? AttachReadOnly(store) : Attach(store));
      Assert.That(_repository["tofu"].StringValue, Is.EqualTo("new"));
      await store.Close();
    }

    [Test]
    public async Task SeveralApiKeysAreRefused([Values] bool isCache)
    {
      _server.Set(Json("ling:1"));
      var store = new Store(_server, isCache);
      var config = new EdgeFeatureHubConfig("http://localhost:1", "kwong/ling*orm").UsePassivePolling(TimeSpan.Zero).AddStore(store);
      config.SdkKeys.Add("isaan/ling*orm");
      await config.AttachStores();
      Assert.That(store.Connected, Is.False);
      Assert.That(config.Readyness, Is.EqualTo(Readyness.NotReady));
      Assert.That(_errors.Single(), Does.Contain("several API keys"));
      await config.Close();

      config = EdgeFeatureHubConfig.ReadOnly("kwong/ling*orm", new Store(_server, isCache));
      config.SdkKeys.Add("isaan/ling*orm");
      Assert.ThrowsAsync<FeatureHubConfigurationException>(() => config.Init());
      Assert.ThrowsAsync<OpenFeature.Error.ProviderFatalException>(() =>
        new FeatureHubProvider(config).InitializeAsync(OpenFeature.Model.EvaluationContext.Empty));
      await config.Close();
    }

    [Test]
    public async Task ReadOnlyIsReadyWithNoFeaturesInTheEnvironment([Values] bool isCache)
    {
      _server.Set("[]");
      var store = new Store(_server, isCache);
      await AttachReadOnly(store);
      Assert.That(_repository.Readyness, Is.EqualTo(Readyness.Ready));
      await store.Close();
    }

    // memcache_store.write_vectors. Writes null: nothing is written.
    [TestCase("set", "ling:1 orm:1", "", null, "ling:1 orm:1")]
    [TestCase("set", "orm:1 ling:1", "ling:1 orm:1", "ling:1 orm:1", null)]
    [TestCase("set", "ling:1", "ling:1 orm:1", "ling:1 orm:1", "ling:1")]
    [TestCase("set", "ling:2", "ling:1", "ling:1 tofu:1", "ling:2 tofu:1")]
    [TestCase("set", "ling:1 orm:2", "ling:5 orm:1", "ling:5 orm:1", "ling:5 orm:2")]
    [TestCase("set", "", "ling:1", "ling:1", "")]
    [TestCase("set", "ling:1", "ling:5", null, "ling:5")]
    [TestCase("feature", "tofu:1", "ling:1", "ling:2", "ling:2 tofu:1")]
    [TestCase("feature", "ling:1", "ling:2", "ling:2", null)]
    [TestCase("feature", "ling:2", "ling:1 orm:1", null, "ling:2 orm:1")]
    [TestCase("feature", "ling:1", "", null, null)]
    [TestCase("delete", "ling:1", "ling:1 orm:1", "ling:1 orm:1 tofu:1", "orm:1 tofu:1")]
    [TestCase("delete", "ling:1", "ling:1 orm:1", null, "orm:1")]
    [TestCase("delete", "tofu:1", "ling:1", "ling:1", null)]
    public async Task WriteVectors(string update, string incoming, string last, string stored, string writes)
    {
      foreach (var isCache in new[] {true, false})
      {
        Start();
        _server.Set(last == "" ? null : Json(last));
        var store = new Store(_server, isCache);
        await Attach(store);
        _server.Set(Json(stored));
        var features = Features(incoming);
        if (update == "set") _repository.UpdateFeatures(features);
        if (update == "feature") _repository.UpdateFeature(features[0]);
        if (update == "delete") _repository.DeleteFeature(features[0]);

        if (writes != null) await Holds(writes);
        await Task.Delay(20);
        await store.Close();
        Assert.That(Stored, Is.EqualTo(writes ?? stored), $"isCache {isCache}");
        Assert.That(_server.Writes, Is.EqualTo(writes == null ? 0 : 1), $"isCache {isCache}");
        Stop();
      }
    }

    // redis-removes-unwritten, redis-older-set-keeps-newer and the same for Memcache: an update could not be written, and
    // what is stored has since changed. The first four are write_vectors.
    [TestCase("ling:1", "orm:1", "ling:1 orm:1", "ling:1", "ling:1")]
    [TestCase("ling:1", "orm:1", "ling:1 orm:2", "ling:1", "ling:1 orm:2")]
    [TestCase("ling:1", "ling:5", "ling:1", "ling:1", "ling:5")]
    [TestCase("ling:1", "ling:5", null, "ling:1", "ling:5")]
    [TestCase("ling:1", "orm:1", "ling:1 orm:1 fiona:1", "ling:1", "fiona:1 ling:1")] // it never had fiona
    [TestCase("ling:1", "orm:1", "ling:1 orm:1", "ling:2 fiona:1", "fiona:1 ling:2")]
    [TestCase("ling:1", "ling:5", "ling:7", "ling:1", "ling:7")]
    [TestCase("ling:1", "ling:5", "ling:1", "ling:6", "ling:6")]
    [TestCase(null, "orm:1", "ling:1 orm:1", "ling:1", "ling:1")] // there has been no full set
    [TestCase(null, "orm:1", "ling:1 orm:2", "ling:1", "ling:1 orm:2")]
    [TestCase(null, "ling:5", "ling:1", "ling:1", "ling:5")]
    [TestCase(null, "ling:5", null, "ling:1", "ling:5")] // redis-first-set-after-singles, and memcache's
    public async Task AFullSetAfterAnUpdateThatCouldNotBeWritten(string last, string lost, string stored, string set, string expected)
    {
      foreach (var isCache in new[] {true, false})
      {
        Start();
        if (last != null) _server.Set(Json(last));
        var store = new Store(_server, isCache) {Full = true};
        await Attach(store);
        _repository.UpdateFeature(Features(lost)[0]);
        await Refreshed(store); // so that has been tried
        store.Full = false;
        _server.Set(Json(stored));

        _repository.UpdateFeatures(Features(set));
        await Holds(expected);
        await Task.Delay(20);
        Assert.That(Stored, Is.EqualTo(expected), $"isCache {isCache}");
        await Refreshed(store);
        Assert.That((Stored, Held), Is.EqualTo((expected, expected)), $"isCache {isCache}");

        // and it is what is written again
        _server.Set(null);
        _repository.UpdateFeature(Features("uni:1")[0]);
        await Holds(expected + " uni:1");
        await store.Close();
        Stop();
      }
    }

    // FeatureHub has not always given a feature a new version for these. What is stored keeps the version it has, and this
    // process keeps what it was sent.
    [Test]
    public async Task WhatFeatureHubSentIsKeptAtTheSameVersion([Values("lock", "type", "strategies", "value")] string changes,
      [Values] bool isCache, [Values] bool single, [Values] bool connectedFirst)
    {
      FeatureState Ling(bool changed)
      {
        var ling = SpecVectorsTest.State("ling", 1, value: changed && changes == "value" ? "mango" : "1",
          type: changed && changes == "type" ? FeatureValueType.JSON : FeatureValueType.STRING,
          strategies: changed && changes == "strategies" ? "[{\"id\":\"chago\",\"value\":\"durian\",\"attributes\":[]}]" : null);
        ling.Json["l"] = changed && changes == "lock";
        return FeatureStateJson.Read(ling.Json);
      }

      string Written(FeatureState feature) => FeatureSetJson.Write(new[] {feature});
      string HeldLing() => Written(_repository.HeldFeatures().Single(f => f.Id == "ling"));
      var sent = Written(Ling(true));
      _server.Set(Written(Ling(false)));
      var connected = new TaskCompletionSource<bool>();
      var store = new Store(_server, isCache) {BeforeOpen = () => connected.Task};
      var attached = Attach(store);
      if (connectedFirst)
      {
        connected.SetResult(true);
        await attached;
      }

      if (single)
      {
        _repository.UpdateFeatures(new[] {Ling(false)});
        _repository.UpdateFeature(Ling(true));
      }
      else _repository.UpdateFeatures(new[] {Ling(true)});
      connected.TrySetResult(true);
      await attached;
      await Refreshed(store);
      Assert.That(HeldLing(), Is.EqualTo(sent));

      // another process stores one more, with its own copy of the first
      _server.Set(FeatureSetJson.Write(new[] {Ling(false), Features("orm:1")[0]}));
      await Refreshed(store);
      Assert.That(Text(_repository.HeldFeatures()), Is.EqualTo("ling:1 orm:1"));
      Assert.That(HeldLing(), Is.EqualTo(sent));

      // the server loses it all
      _server.Set(null);
      _repository.UpdateFeature(Features("uni:1")[0]);
      await Holds("ling:1 orm:1 uni:1");
      Assert.That(Written(FeatureSetJson.Read(_server.Item).Single(f => f.Id == "ling")), Is.EqualTo(sent));

      // a newer one is used, whatever it has
      _server.Set(Json("ling:2 orm:1 uni:1"));
      await Refreshed(store);
      Assert.That(HeldLing(), Is.EqualTo(Written(Features("ling:2")[0])));
      Assert.That(_repository.GetFeature("ling").IsLocked, Is.False);
      await store.Close();
    }

    // on_update.full_set_with_older: it was renamed, so the set's is used
    [Test]
    public async Task AFullSetRenamesAFeatureWhoseUpdateCouldNotBeWritten([Values] bool isCache)
    {
      _server.Set(Json("ling:1"));
      var store = new Store(_server, isCache) {Full = true};
      await Attach(store);
      _repository.UpdateFeature(Features("ling:5")[0]);
      await Refreshed(store);
      store.Full = false;
      _server.Set(null);

      _repository.UpdateFeatures(new[] {SpecVectorsTest.State("ling", 1, "lingling-kwong", "tofu")});
      await Holds("ling:1");
      Assert.That(FeatureSetJson.Read(_server.Item).Single().Key, Is.EqualTo("lingling-kwong"));
      Assert.That(_repository.HeldFeatures().Single().Key, Is.EqualTo("lingling-kwong"));
      await store.Close();
    }

    // version-not-a-number
    [Test]
    public async Task AStoredFeatureWhoseVersionIsNotANumberIsSkipped([Values] bool isCache, [Values] bool atARefresh,
      [Values("\"kwong\"", "\"5\"", "true", "null", "[5]")] string version)
    {
      if (atARefresh) _server.Set(Json("ling:1 orm:1"));
      var wrong = Json("ling:2 orm:9").Replace("\"version\":9", "\"version\":" + version);
      Assert.That(wrong, Does.Contain(version));
      if (!atARefresh) _server.Set(wrong);
      var store = new Store(_server, isCache);
      await Attach(store);
      _server.Set(wrong);
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:2"));
      await store.Close();
    }

    [Test]
    public async Task WhatFeatureHubSendsWhileConnectingIsKept([Values] bool isCache)
    {
      _server.Set(Json("ling:1 chago:1"));
      var open = new TaskCompletionSource<bool>();
      var store = new Store(_server, isCache) {BeforeOpen = () => open.Task};
      var attached = Attach(store);
      _repository.UpdateFeatures(Features("ling:2 orm:1 uni:1"));
      _repository.UpdateFeature(Features("orm:2")[0]);
      _repository.DeleteFeature(Features("uni:1")[0]);
      open.SetResult(true);
      await attached;

      await Holds("ling:2 orm:2");
      Assert.That(Text(_repository.HeldFeatures()), Is.EqualTo("ling:2 orm:2"));
      await store.Close();
    }

    [Test]
    public async Task ARefreshDoesNotUndoWhatFeatureHubHasSentSince([Values] bool isCache)
    {
      _server.Set(Json("ling:1"));
      var store = new Store(_server, isCache);
      await Attach(store);

      var read = new TaskCompletionSource<bool>();
      var reading = new TaskCompletionSource<bool>();
      store.AfterRead = () =>
      {
        reading.TrySetResult(true);
        return read.Task;
      };
      _server.Set(Json("ling:2 chago:1"));
      store.Refresh();
      await reading.Task;
      _repository.UpdateFeatures(Features("ling:3 orm:1"));
      read.SetResult(true);

      // chago was read there, so it is removed
      await Holds("ling:3 orm:1");
      Assert.That(Text(_repository.HeldFeatures()), Is.EqualTo("ling:3 orm:1"));
      await store.Close();
    }

    private string Held => Text(_repository.HeldFeatures());

    /// <summary>
    /// Counts the times this store has notified the repository.
    /// </summary>
    private Func<int> Notified()
    {
      var count = 0;
      _repository.AddFeatureUpdateListener(u =>
      {
        if (u.Source == "tofu-store") System.Threading.Interlocked.Increment(ref count);
      });
      return () => count;
    }

    /// <summary>
    /// Refreshes, and waits until that has been done.
    /// </summary>
    private static async Task Refreshed(Store store)
    {
      var read = new TaskCompletionSource<bool>();
      var before = store.AfterRead;
      store.AfterRead = () =>
      {
        read.TrySetResult(true);
        return before();
      };
      store.Refresh();
      await read.Task.WaitAsync(TimeSpan.FromSeconds(5));
      store.AfterRead = before;
      await Task.Delay(50);
    }

    /// <summary>
    /// Makes an update, and waits until the store has dealt with it: a refresh before then is skipped.
    /// </summary>
    private static async Task Handled(Store store, Action update)
    {
      var reads = store.Reads;
      update();
      await ServerTest.Eventually(() => store.Reads > reads);
      await Task.Delay(50);
    }

    [Test]
    public async Task WhatAnotherProcessWroteArrivesAfterAMerge([Values] bool isCache, [Values] bool unchanged)
    {
      _server.Set(Json("ling:1 orm:1"));
      var store = new Store(_server, isCache);
      await Attach(store);
      var notified = Notified();

      _server.Set(Json(unchanged ? "ling:2 orm:2 uni:1" : "ling:2 orm:1 uni:1"));
      _repository.UpdateFeature(Features("orm:2")[0]);
      await Holds("ling:2 orm:2 uni:1");
      await Task.Delay(50);
      Assert.That(Held, Is.EqualTo("ling:1 orm:2"));

      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:2 orm:2 uni:1"));
      await Refreshed(store);
      Assert.That(notified(), Is.EqualTo(1));
      await store.Close();
    }

    // redis-refresh-keeps-renames and memcache-refresh-keeps-renames
    [Test]
    public async Task ARefreshKeepsARename([Values] bool isCache, [Values] bool alone)
    {
      string Keys(IEnumerable<FeatureState> features) =>
        string.Join(" ", features.Select(f => $"{f.Key}:{f.VarVersion}").OrderBy(f => f, StringComparer.Ordinal));

      FeatureState[] Set(string key, int other) =>
        new[] {SpecVectorsTest.State("ling", 1, key, "tofu"), SpecVectorsTest.State("orm", other)};

      _server.Set(FeatureSetJson.Write(Set("old", 1)));
      var store = new Store(_server, isCache);
      await Attach(store);
      _repository.UpdateFeatures(Set(alone ? "old" : "new", 1));
      if (alone) _repository.UpdateFeature(Set("new", 1)[0]);
      await Refreshed(store);

      _server.Set(FeatureSetJson.Write(Set("old", 2)));
      await Refreshed(store);
      Assert.That(Keys(_repository.HeldFeatures()), Is.EqualTo("new:1 orm:2"));

      // the server loses everything, and is given back what FeatureHub sent
      _server.Set(null);
      _repository.UpdateFeature(SpecVectorsTest.State("orm", 3));
      await ServerTest.Eventually(() => _server.Item != null);
      Assert.That(Keys(FeatureSetJson.Read(_server.Item)), Is.EqualTo("new:1 orm:3"));
      await store.Close();
    }

    // the same, when FeatureHub has yet to send a full set
    [Test]
    public async Task ARefreshKeepsARenameThatCameBeforeAnyFullSet([Values] bool isCache, [Values] bool whileConnecting,
      [Values("key", "lock", "value")] string changes)
    {
      FeatureState Ling(bool sent) => new FeatureState("ling", sent && changes == "key" ? "new" : "old", sent && changes == "lock", 1,
        FeatureValueType.STRING, sent && changes == "value" ? "char-siu" : "tofu");
      string Said(IEnumerable<FeatureState> features) =>
        string.Join(" ", features.Select(f => $"{f.Key}:{f.VarVersion}:{f.L == true}:{f.Value}").OrderBy(f => f, StringComparer.Ordinal));

      _server.Set(FeatureSetJson.Write(new[] {Ling(false), SpecVectorsTest.State("orm", 1)}));
      var open = new TaskCompletionSource<bool>();
      var store = new Store(_server, isCache) {BeforeOpen = () => open.Task};
      var attached = Attach(store);
      if (whileConnecting) _repository.UpdateFeature(Ling(true));
      open.SetResult(true);
      await attached;
      if (!whileConnecting) _repository.UpdateFeature(Ling(true));
      await ServerTest.Eventually(() => Held == "ling:1 orm:1");
      Assert.That(Said(_repository.HeldFeatures()), Is.EqualTo(Said(new[] {Ling(true), SpecVectorsTest.State("orm", 1)})), "the first load");
      await Refreshed(store);

      _server.Set(FeatureSetJson.Write(new[] {Ling(false), SpecVectorsTest.State("orm", 2)}));
      await Refreshed(store);
      Assert.That(Said(_repository.HeldFeatures()), Is.EqualTo(Said(new[] {Ling(true), SpecVectorsTest.State("orm", 2)})));
      Assert.That(_repository.GetFeature("old").Exists, Is.EqualTo(changes != "key"));
      await store.Close();
    }

    [Test]
    public async Task NewerStoredFeaturesArriveWhenFeatureHubAnswersFirstWithOlder([Values] bool isCache)
    {
      _server.Set(Json("ling:5 orm:1"));
      var notified = Notified();
      var open = new TaskCompletionSource<bool>();
      var store = new Store(_server, isCache) {BeforeOpen = () => open.Task};
      var attached = Attach(store);
      _repository.UpdateFeatures(Features("ling:4 orm:1"));
      open.SetResult(true);
      await attached;
      await Task.Delay(50);
      Assert.That(Held, Is.EqualTo("ling:4 orm:1"));

      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:5 orm:1"));
      await Refreshed(store);
      Assert.That(notified(), Is.EqualTo(1));
      Assert.That(Stored, Is.EqualTo("ling:5 orm:1"));
      await store.Close();
    }

    [Test]
    public async Task NothingIsNotifiedAfterAWriteTheRepositoryAlreadyHas([Values] bool isCache)
    {
      _server.Set(Json("ling:1"));
      var store = new Store(_server, isCache);
      await Attach(store);
      var notified = Notified();
      _repository.UpdateFeatures(Features("ling:2 orm:1"));
      await Holds("ling:2 orm:1");
      await Refreshed(store);
      Assert.That(notified(), Is.Zero);
      await store.Close();
    }

    private async Task<Store> GivesUpWriting(bool isCache, Action update, int writes = 1)
    {
      var store = new Store(_server, isCache, new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero, RetryUpdateCount = 1});
      await Attach(store);
      store.BeforeWrite = () => throw new TimeoutException("always wonder");
      update();
      await ServerTest.Eventually(() => _errors.Count(e => e.Contains("gave up")) == writes);
      store.BeforeWrite = () => Task.CompletedTask;
      return store;
    }

    [Test]
    public async Task ARefreshKeepsAFeatureWhoseWriteWasGivenUp([Values] bool isCache)
    {
      _server.Set(Json("ling:1"));
      var store = await GivesUpWriting(isCache, () => _repository.UpdateFeature(Features("orm:1")[0]));
      _server.Set(Json("ling:2"));
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:2 orm:1"));

      // it is dropped once it has been written: another process can then remove it
      _repository.UpdateFeatures(Features("ling:2 orm:1"));
      await Holds("ling:2 orm:1");
      _server.Set(Json("ling:3"));
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:3"));
      await store.Close();
    }

    [Test]
    public async Task ASetWhoseWriteWasGivenUpIsKeptUntilTheNext([Values] bool isCache)
    {
      _server.Set(Json("ling:1 chago:1"));
      var store = await GivesUpWriting(isCache, () => _repository.UpdateFeatures(Features("ling:2 orm:1")));
      _server.Set(Json("ling:1 chago:1 uni:1"));
      await Refreshed(store);
      // FeatureHub had removed chago
      Assert.That(Held, Is.EqualTo("ling:2 orm:1 uni:1"));

      _repository.UpdateFeatures(Features("ling:2"));
      await Holds("ling:2");
      _server.Set(Json("ling:3"));
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:3"));
      await store.Close();
    }

    [Test]
    public async Task ARemovalThatWasGivenUpIsNotUndoneAndIsMadeByTheNextWrite([Values] bool isCache,
      [Values("delete", "delete by key", "set")] string removal)
    {
      _server.Set(Json("ling:1 orm:1"));
      var store = await GivesUpWriting(isCache, () => Remove(removal));

      // another process, which still has it
      _server.Set(Json("ling:2 orm:1"));
      _server.Writes = 0;
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:2"));
      Assert.That(Stored, Is.EqualTo("ling:2 orm:1"));

      // it may be missing for a while
      _server.Set(Json("ling:3"));
      await Refreshed(store);
      _server.Set(Json("ling:4 orm:1"));
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:4"));
      Assert.That(_server.Writes, Is.Zero);

      _repository.UpdateFeature(Features("uni:1")[0]);
      await Holds("ling:4 uni:1");

      // that is the end of it
      _server.Set(Json("ling:4 orm:1 uni:1"));
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:4 orm:1 uni:1"));
      await store.Close();
    }

    private void Remove(string how)
    {
      if (how == "set") _repository.UpdateFeatures(Features("ling:1"));
      if (how == "delete") _repository.DeleteFeature(Features("orm:0")[0]);
      if (how == "delete by key") _repository.DeleteFeature(new FeatureState("", "orm") {Id = null});
    }

    [Test]
    public async Task ARemovalThatWasGivenUpLeavesAFeatureMadeAgain([Values] bool isCache,
      [Values("delete", "delete by key", "set")] string removal, [Values] bool byFeatureHub)
    {
      _server.Set(Json("ling:1 orm:1"));
      var store = await GivesUpWriting(isCache, () => Remove(removal));
      if (byFeatureHub)
      {
        await Handled(store, () => _repository.UpdateFeature(Features("orm:1")[0]));
        await Refreshed(store);
        Assert.That(Held, Is.EqualTo("ling:1 orm:1"));
        _repository.UpdateFeature(Features("uni:1")[0]);
        await Holds("ling:1 orm:1 uni:1");
      }
      else
      {
        _server.Set(Json("ling:1 orm:2"));
        await Refreshed(store);
        Assert.That(Held, Is.EqualTo("ling:1 orm:2"));
        _repository.UpdateFeature(Features("uni:1")[0]);
        await Holds("ling:1 orm:2 uni:1");
      }

      await store.Close();
    }

    [TestCase("ling:1 orm:1", true), TestCase("ling:1 orm:1", false), TestCase("ling:1", true), TestCase("ling:1", false)]
    public async Task ARemovalThatWasGivenUpRemembersAVersionThatWasNotWritten(string last, bool isCache)
    {
      _server.Set(Json(last));
      var store = await GivesUpWriting(isCache, () =>
      {
        _repository.UpdateFeature(Features("orm:3")[0]);
        _repository.UpdateFeatures(Features("ling:2"));
      }, 2);

      _server.Set(Json("ling:3 orm:3"));
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:3"));
      _repository.UpdateFeature(Features("uni:1")[0]);
      await Holds("ling:3 uni:1");
      await store.Close();
    }

    [Test]
    public async Task ARemovalThatWasGivenUpRemembersAVersionItRead([Values] bool isCache,
      [Values("delete", "delete by key", "set")] string removal)
    {
      _server.Set(Json("ling:1 orm:1"));
      var store = await GivesUpWriting(isCache, () =>
      {
        _server.Set(Json("ling:1 orm:2"));
        Remove(removal);
      });
      _server.Set(Json("ling:2 orm:2"));
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:2"));
      _repository.UpdateFeature(Features("uni:1")[0]);
      await Holds("ling:2 uni:1");
      await store.Close();
    }

    [Test]
    public async Task ARemovalThatWasGivenUpOutlivesASetThatIsToo([Values] bool isCache)
    {
      _server.Set(Json("ling:1 orm:1"));
      var store = await GivesUpWriting(isCache, () => _repository.DeleteFeature(Features("orm:1")[0]));
      _server.Set(Json("ling:1"));
      await Refreshed(store);
      _server.Set(Json("ling:1 orm:1 uni:1"));
      _repository.UpdateFeatures(Features("ling:2"));
      await Holds("ling:2 uni:1");
      await store.Close();
    }

    [Test]
    public async Task FeaturesReadFromTheServerAreGivenBackToIt([Values] bool isCache)
    {
      _server.Set(Json("ling:1 orm:1"));
      var store = new Store(_server, isCache);
      await Attach(store);
      await Handled(store, () => _repository.UpdateFeatures(Features("ling:1 orm:1")));
      _server.Set(Json("ling:1 orm:1 uni:1"));
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:1 orm:1 uni:1"));
      _server.Set(null);
      _repository.DeleteFeature(Features("orm:1")[0]);
      await Holds("ling:1 uni:1");
      await store.Close();
    }

    [Test]
    public async Task AGivenUpFeatureThatIsThenDeletedDoesNotComeBack([Values] bool isCache)
    {
      _server.Set(Json("ling:1"));
      var store = await GivesUpWriting(isCache, () => _repository.UpdateFeature(Features("orm:1")[0]));
      await Handled(store, () => _repository.DeleteFeature(Features("orm:1")[0]));
      _server.Set(Json("ling:2"));
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:2"));
      await store.Close();
    }

    [Test]
    public async Task AGivenUpFeatureIsInWhatACacheIsGivenBack()
    {
      _server.Set(Json("ling:1"));
      var store = await GivesUpWriting(true, () => _repository.UpdateFeature(Features("orm:1")[0]));
      _server.Set(Json("ling:2"));
      await Refreshed(store);
      _server.Set(null);
      _repository.UpdateFeature(Features("uni:1")[0]);
      await Holds("ling:2 orm:1 uni:1");
      await store.Close();
    }

    [Test]
    public async Task ARefreshKeepsALoneFeatureThatIsNotWritten([Values] bool isCache)
    {
      var store = new Store(_server, isCache);
      await Attach(store);
      _repository.UpdateFeature(Features("orm:1")[0]);
      await Task.Delay(50);
      Assert.That(_server.Item, Is.Null);
      _server.Set(Json("ling:1"));
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:1 orm:1"));
      await store.Close();
    }

    [Test]
    public async Task StoredFeaturesStillArriveIfFeatureHubOnlySentOne([Values] bool isCache)
    {
      _server.Set(Json("ling:1 orm:1"));
      var open = new TaskCompletionSource<bool>();
      var store = new Store(_server, isCache) {BeforeOpen = () => open.Task};
      var attached = Attach(store);
      _repository.UpdateFeature(Features("tofu:1")[0]);
      open.SetResult(true);
      await attached;

      await ServerTest.Eventually(() => _repository.Readyness == Readyness.Ready);
      Assert.That(Text(_repository.HeldFeatures()), Is.EqualTo("ling:1 orm:1 tofu:1"));
      Assert.That(Stored, Is.EqualTo("ling:1 orm:1 tofu:1"));
      await store.Close();
    }

    [Test]
    public async Task ARefreshOnlyReads([Values] bool isCache)
    {
      _server.Set(Json("ling:1"));
      var store = new Store(_server, isCache, new SharedFeatureStoreOptions {RefreshInterval = TimeSpan.FromMilliseconds(10)});
      await Attach(store);
      _server.Set(null);
      await Task.Delay(100);
      Assert.That(_server.Item, Is.Null);
      Assert.That(_repository.Exists("ling"));

      _server.Set(Json("orm:1"));
      await ServerTest.Eventually(() => Text(_repository.HeldFeatures()) == "orm:1");
      await store.Close();
    }

    [Test]
    public async Task AnotherStoresFeaturesAreNotWritten([Values] bool isCache)
    {
      var store = new Store(_server, isCache);
      await Attach(store);
      _repository.UpdateFeatures(Features("fiona:1"), FeatureSources.LocalYaml);
      _repository.UpdateFeature(Features("juad:1")[0], FeatureSources.LocalYaml);
      _repository.UpdateFeatures(Features("ling:1"));
      await Holds("ling:1");
      Assert.That(_server.Writes, Is.EqualTo(1));
      await store.Close();
    }

    [Test]
    public async Task ALostRaceIsTriedAgain([Values] bool isCache)
    {
      _server.Set(Json("ling:1"));
      var store = new Store(_server, isCache);
      await Attach(store);
      var races = new Queue<string>(new[] {"ling:1 tofu:1", null});
      store.BeforeWrite = () =>
      {
        if (races.Count > 0) _server.Set(Json(races.Dequeue()));
        return Task.CompletedTask;
      };
      _repository.UpdateFeatures(Features("ling:2 orm:1"));
      await Holds("ling:2 orm:1");
      Assert.That(_server.Writes, Is.EqualTo(3));
      await store.Close();
    }

    [Test]
    public async Task WhatCouldNotBeWrittenIsInTheNextWriteAfterTheServerRestarts()
    {
      var store = new Store(_server, true, new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero, RetryUpdateCount = 2});
      await Attach(store);
      store.AfterRead = () => throw new TimeoutException("always wonder");
      _repository.UpdateFeatures(Features("ling:1 orm:1"));
      _repository.UpdateFeature(Features("ling:2")[0]);
      await ServerTest.Eventually(() => _errors.Count(e => e.Contains("gave up") && e.Contains("2 attempt")) == 2);

      store.AfterRead = () => Task.CompletedTask;
      _repository.UpdateFeature(Features("orm:2")[0]);
      await Holds("ling:2 orm:2");
      await store.Close();
    }

    // redis-emptied-after-merge
    [Test]
    public async Task WhatWasWrittenIsWhatIsWrittenAgain([Values] bool isCache)
    {
      _server.Set(Json("ling:1 orm:1"));
      var store = new Store(_server, isCache);
      await Attach(store);

      _server.Set(Json("orm:1 fiona:1"));
      _repository.UpdateFeature(Features("orm:2")[0]);
      await Holds("fiona:1 orm:2");

      _server.Set(null);
      _repository.UpdateFeature(Features("orm:3")[0]);
      await Holds("fiona:1 orm:3");
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("fiona:1 orm:3"));
      await store.Close();
    }

    // store-refused-stays-open
    [Test]
    public async Task AStoreThatRefusedAConfigIsNotClosedByIt([Values("kwong/lingorm", "kwong/other*orm")] string refusedKey)
    {
      var store = new Store(_server, false);
      await Attach(store);
      var second = new EdgeFeatureHubConfig("http://localhost:1", refusedKey).UsePassivePolling(TimeSpan.FromMinutes(1));
      second.AddStore(store);
      await second.AttachStores();
      await second.Close();

      Assert.That(store.ConnectionClosed, Is.False);
      _repository.UpdateFeatures(Features("ling:1"));
      await Holds("ling:1");
      await store.Close();
    }

    // redis_store.attach.on_error. The server is out of reach until every write has been given up
    private async Task<Store> StartsOutOfReach(bool isCache, params Action[] updates)
    {
      var store = new Store(_server, isCache, new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero, RetryUpdateCount = 2})
      {
        AfterRead = () => throw new TimeoutException("always wonder")
      };
      await Attach(store);
      for (var i = 0; i < updates.Length; i++)
      {
        updates[i]();
        await ServerTest.Eventually(() => _errors.Count(e => e.Contains("gave up")) == i + 1);
      }

      store.AfterRead = () => Task.CompletedTask;
      return store;
    }

    [TestCase(null, "ling:2 orm:1", "ling:2 orm:1", TestName = "FirstRead(the server lost everything)")]
    [TestCase("ling:1 tofu:1", "ling:2 orm:1", "ling:2 orm:1", TestName = "FirstRead(the server has an old set)")]
    [TestCase("ling:1 orm:4", "ling:2 orm:4", "ling:2 orm:4", TestName = "FirstRead(the server has a later version)")]
    public async Task WhatArrivedBeforeTheServerCouldBeReachedIsWrittenAtTheFirstRead(string stored, string written, string held)
    {
      foreach (var isCache in new[] {true, false})
      {
        _server.Set(Json(stored));
        _repository = new FeatureHubRepository();
        _errors.Clear();
        var store = await StartsOutOfReach(isCache, () => _repository.UpdateFeatures(Features("ling:1 orm:1")),
          () => _repository.UpdateFeature(Features("ling:2")[0]));
        Assert.That(Stored, Is.EqualTo(stored));

        // with nothing more from FeatureHub
        store.Refresh();
        await Holds(written);
        await ServerTest.Eventually(() => Held == held, held);

        // that was the one time: what the server loses later is not written by a refresh
        _server.Set(null);
        await Refreshed(store);
        Assert.That(_server.Item, Is.Null);
        await store.Close();
      }
    }

    [Test]
    public async Task ItIsAlsoWrittenWithTheNextUpdateIfThatIsFirst([Values] bool isCache)
    {
      _server.Set(Json("ling:1 tofu:1"));
      var store = await StartsOutOfReach(isCache, () => _repository.UpdateFeatures(Features("ling:2 orm:1")));
      _repository.UpdateFeature(Features("fiona:1")[0]);
      await Holds("fiona:1 ling:2 orm:1");
      await store.Close();
    }

    [Test]
    public async Task OneFeatureThatArrivedBeforeTheServerCouldBeReachedIsMerged([Values] bool isCache, [Values] bool isStored)
    {
      if (isStored) _server.Set(Json("ling:1 orm:1"));
      var store = await StartsOutOfReach(isCache, () => _repository.UpdateFeature(Features("ling:2")[0]));
      store.Refresh();
      if (isStored)
      {
        await Holds("ling:2 orm:1");
        await ServerTest.Eventually(() => Held == "ling:2 orm:1" && _repository.Readyness == Readyness.Ready);
      }
      else
      {
        // never one feature as if it was all of them
        await Refreshed(store);
        Assert.That(_server.Item, Is.Null);
      }

      await store.Close();
    }

    // the server is back, but can only be read, as when a replica has not taken over yet
    [Test]
    public async Task TheFirstWriteIsOwedUntilItSucceeds([Values] bool isCache, [Values(null, "ling:1 tofu:1")] string stored,
      [Values] bool anUpdateIsFirst)
    {
      _server.Set(Json(stored));
      var store = await StartsOutOfReach(isCache, () => _repository.UpdateFeatures(Features("ling:2 orm:1")));
      store.BeforeWrite = () => throw new InvalidOperationException("always wonder");
      store.Refresh();
      await ServerTest.Eventually(() => _errors.Count(e => e.Contains("gave up")) == 2);
      await Refreshed(store);
      Assert.That(Stored, Is.EqualTo(stored));
      Assert.That(Held, Is.EqualTo("ling:2 orm:1"));

      store.BeforeWrite = () => Task.CompletedTask;
      if (anUpdateIsFirst) _repository.UpdateFeature(Features("fiona:1")[0]);
      else store.Refresh();
      await Holds(anUpdateIsFirst ? "fiona:1 ling:2 orm:1" : "ling:2 orm:1");

      // that was the one time
      await Refreshed(store);
      _server.Set(null);
      await Refreshed(store);
      Assert.That(_server.Item, Is.Null);
      await store.Close();
    }

    // store-first-write-given-up
    [Test]
    public async Task ARefreshLoadsNothingUntilTheFirstWriteSucceeds([Values] bool isCache, [Values] bool whileConnecting,
      [Values("ling:1 tofu:1", null)] string stored)
    {
      _server.Set(Json(stored));
      Store store;
      if (whileConnecting)
      {
        var connected = new TaskCompletionSource<bool>();
        store = new Store(_server, isCache) {BeforeOpen = () => connected.Task};
        var attached = Attach(store);
        _repository.UpdateFeatures(Features("ling:2 orm:1"));
        store.BeforeWrite = () => throw new InvalidOperationException("always wonder");
        connected.SetResult(true);
        await attached;
        await ServerTest.Eventually(() => _errors.Count(e => e.Contains("gave up")) == 1);
      }
      else
      {
        store = await StartsOutOfReach(isCache, () => _repository.UpdateFeatures(Features("ling:2 orm:1")));
        store.BeforeWrite = () => throw new InvalidOperationException("always wonder");
      }

      var givenUp = _errors.Count(e => e.Contains("gave up"));
      for (var i = 1; i <= 2; i++)
      {
        store.Refresh();
        await ServerTest.Eventually(() => _errors.Count(e => e.Contains("gave up")) == givenUp + i, "tried again");
        await Task.Delay(20);
        Assert.That(Stored, Is.EqualTo(stored));
        Assert.That(Held, Is.EqualTo("ling:2 orm:1"));
      }

      // another process adds one, which is only loaded once ours are written
      _server.Set(Json(stored == null ? "fiona:1 ling:1" : "fiona:1 ling:1 tofu:1"));
      store.Refresh();
      await ServerTest.Eventually(() => _errors.Count(e => e.Contains("gave up")) == givenUp + 3);
      await Task.Delay(20);
      Assert.That(Held, Is.EqualTo("ling:2 orm:1"));

      if (stored != null)
      {
        store.BeforeWrite = () => Task.CompletedTask;
        store.Refresh();
        await Holds("fiona:1 ling:2 orm:1");
        await ServerTest.Eventually(() => Held == "fiona:1 ling:2 orm:1", "loaded");
        await Refreshed(store);
        _server.Set(null);
        await Refreshed(store);
        Assert.That(_server.Item, Is.Null);
      }

      await store.Close();
    }

    // store-first-write-given-up, which is for a full set only
    [Test]
    public async Task StoredFeaturesAreLoadedThoughASingleFeaturesFirstWriteIsGivenUp([Values] bool isCache)
    {
      _server.Set(Json("ling:1 tofu:1"));
      var store = await StartsOutOfReach(isCache, () => _repository.UpdateFeature(Features("ling:2")[0]));
      store.BeforeWrite = () => throw new InvalidOperationException("always wonder");
      store.Refresh();
      await ServerTest.Eventually(() => Held == "ling:2 tofu:1", "loaded");
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("ling:2 tofu:1"));
      Assert.That(Stored, Is.EqualTo("ling:1 tofu:1"));
      await store.Close();
    }

    [Test]
    public async Task AFirstWriteThatIsTooLargeIsNotOwed([Values] bool isCache)
    {
      var store = await StartsOutOfReach(isCache, () => _repository.UpdateFeatures(Features("ling:1")));
      store.Full = true;
      store.Refresh();
      await ServerTest.Eventually(() => _errors.Any(e => e.Contains("too many")));
      await Refreshed(store);
      await Refreshed(store);
      Assert.That(_server.Writes, Is.EqualTo(1));
      await store.Close();
    }

    // store-never-filled
    [Test]
    public async Task AStoreThatWasNeverFilledIsWrittenByARefresh([Values] bool isCache, [Values] bool fails, [Values] bool thenChanges)
    {
      var store = new Store(_server, isCache, new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero, RetryUpdateCount = 2});
      await Attach(store);
      store.BeforeWrite = () =>
      {
        if (fails) throw new InvalidOperationException("always wonder");
        // another process writes, and its features have gone again by the next read
        _server.Version++;
        store.Interrupted = true;
        return Task.CompletedTask;
      };
      _repository.UpdateFeatures(Features("ling:1 orm:1 tofu:1"));
      await GaveUp(1);
      var expected = "ling:1 orm:1 tofu:1";
      if (thenChanges)
      {
        _repository.UpdateFeature(Features("ling:2")[0]);
        await GaveUp(2);
        _repository.DeleteFeature(Features("tofu:1")[0]);
        await GaveUp(3);
        expected = "ling:2 orm:1";
      }

      var givenUp = _errors.Count(e => e.Contains("gave up"));
      store.Refresh();
      await GaveUp(givenUp + 1);
      Assert.That((Stored, Held), Is.EqualTo(((string) null, expected)));

      store.BeforeWrite = () => Task.CompletedTask;
      store.Refresh();
      await Holds(expected);
      Assert.That(Held, Is.EqualTo(expected));

      // that was the one time
      await Refreshed(store);
      _server.Set(null);
      await Refreshed(store);
      Assert.That(_server.Item, Is.Null);
      await store.Close();
    }

    private Task GaveUp(int times) => ServerTest.Eventually(() => _errors.Count(e => e.Contains("gave up")) == times, $"gave up {times}");

    [Test]
    public async Task AStoreThatAnotherProcessFilledIsLoadedAndNotWritten([Values] bool isCache, [Values] bool atTheWrite)
    {
      var store = new Store(_server, isCache, new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero, RetryUpdateCount = 2})
      {
        BeforeWrite = () => throw new InvalidOperationException("always wonder")
      };
      await Attach(store);
      _repository.UpdateFeatures(Features("ling:1 orm:1 tofu:1"));
      await GaveUp(1);

      var others = "fiona:1 ling:2 orm:1";
      if (atTheWrite)
      {
        // it does so after a refresh has read, so ours are merged with them, and nothing is removed
        store.BeforeWrite = () =>
        {
          store.BeforeWrite = () => Task.CompletedTask;
          _server.Set(Json(others));
          return Task.CompletedTask;
        };
        store.Refresh();
        await Holds("fiona:1 ling:2 orm:1 tofu:1");
      }
      else
      {
        store.BeforeWrite = () => Task.CompletedTask;
        _server.Set(Json(others));
        await Refreshed(store);
        Assert.That(Stored, Is.EqualTo(others));
      }

      await Refreshed(store);
      Assert.That(Held, Is.EqualTo("fiona:1 ling:2 orm:1 tofu:1"));
      _server.Set(null);
      await Refreshed(store);
      Assert.That(_server.Item, Is.Null);
      await store.Close();
    }

    // it has seen features there, though it never loaded them, so it could bring back one that was deleted
    [Test]
    public async Task AStoreWhoseFeaturesWereSeenByAWriteIsNotFilled([Values] bool isCache, [Values("fiona:1", "")] string seen)
    {
      var store = new Store(_server, isCache, new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero, RetryUpdateCount = 2});
      await Attach(store);
      store.BeforeWrite = () =>
      {
        _server.Set(Json(seen));
        return Task.CompletedTask;
      };
      _repository.UpdateFeatures(Features("ling:1"));
      await GaveUp(1);
      store.BeforeWrite = () => Task.CompletedTask;
      _server.Set(null);
      await Refreshed(store);
      Assert.That(_server.Item, Is.Null);
      await store.Close();
    }

    // what was there was newer than what FeatureHub sent, and must not go back a version
    [Test]
    public async Task WhatAFailedWriteSawIsWrittenBackByTheNextUpdate([Values] bool isCache, [Values] bool sameWrite)
    {
      var store = new Store(_server, isCache, new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero, RetryUpdateCount = sameWrite ? 3 : 2});
      await Attach(store);
      var writes = 0;
      store.BeforeWrite = () =>
      {
        // another process stores its features, this one reads them and fails, and then they are lost
        if (++writes == 1) _server.Set(Json("fiona:1 ling:2 orm:1"));
        else if (writes == 2) _server.Set(null);
        return Task.CompletedTask;
      };
      _repository.UpdateFeatures(Features("ling:1 orm:1 tofu:1"));
      if (!sameWrite)
      {
        await GaveUp(1);
        await Refreshed(store);
        Assert.That(_server.Item, Is.Null);
        _repository.UpdateFeature(Features("orm:2")[0]);
      }

      await Holds(sameWrite ? "fiona:1 ling:2 orm:1 tofu:1" : "fiona:1 ling:2 orm:2 tofu:1");
      await Refreshed(store);
      Assert.That(Held, Is.EqualTo(Stored));
      await store.Close();
    }

    // connection_events.no_locks: a listener is told of what the store brings, and nothing waits for it to finish
    [Test]
    public async Task NothingWaitsForAListenerToldOfWhatAStoreBrings([Values] bool isCache, [Values] bool readOnly, [Values] bool refreshes,
      [Values("attach", "close", "write")] string what)
    {
      if (what == "attach" && refreshes || what == "write" && readOnly) return;
      using var release = new ManualResetEventSlim();
      using var told = new ManualResetEventSlim();
      var store = new Store(_server, isCache);
      Task Attaches() => readOnly ? AttachReadOnly(store) : Attach(store);
      if (refreshes) await Attaches();
      _server.Set(Json("ling:1"));
      _repository.ReadynessHandler += (sender, now) =>
      {
        told.Set();
        release.Wait(TimeSpan.FromSeconds(8));
      };
      Task attached = Task.CompletedTask;
      if (refreshes) _ = Task.Run(store.Refresh); // as the timer does
      else attached = Attaches();
      Assert.That(told.Wait(TimeSpan.FromSeconds(4)));

      async Task Does()
      {
        await attached;
        if (what == "close") await store.Close();
        if (what != "write") return;
        _repository.UpdateFeature(Features("ling:2")[0]);
        await ServerTest.Eventually(() => Stored == "ling:2");
      }

      var does = Task.Run(Does);
      var inTime = await Task.WhenAny(does, Task.Delay(1500)) == does;
      release.Set();
      await does.WaitAsync(TimeSpan.FromSeconds(10));
      Assert.That(inTime, "it waited for the listener");
      await store.Close();
    }

    // the first writes are still owed if one is given up, whether it has a new version or only a lock
    [Test]
    public async Task AWriteThatIsGivenUpAsTheStoreStartsIsMadeByARefresh([Values] bool isCache, [Values(1, 2)] int version)
    {
      var open = new TaskCompletionSource<bool>();
      var writes = 0;
      var store = new Store(_server, isCache, new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero, RetryUpdateCount = 2}) {BeforeOpen = () => open.Task};
      store.BeforeWrite = () => ++writes == 2 || writes == 3 ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
      var attached = Attach(store);
      _repository.UpdateFeatures(Features("ling:1 orm:1"));
      var changed = new FeatureState("ling", "ling", true, version, FeatureValueType.STRING, "char-siu");
      _repository.UpdateFeature(changed);
      open.SetResult(true);
      await attached;
      await ServerTest.Eventually(() => writes >= 3);
      await Refreshed(store);
      await ServerTest.Eventually(() => Stored == $"ling:{version} orm:1");
      var ling = FeatureSetJson.Read(_server.Item).Single(f => f.Id == "ling");
      Assert.That((ling.L, ling.Value), Is.EqualTo(((bool?) true, (object) "char-siu")));
      await store.Close();
    }

    // redis-follows-first: what FeatureHub sent last is written, though its version is the same, and one that is older is not
    [Test]
    public async Task ASingleFeatureSentAgainAtTheSameVersionIsWhatIsWritten([Values] bool isCache, [Values] bool whileConnecting,
      [Values(0, 1)] int version)
    {
      var open = new TaskCompletionSource<bool>();
      var store = new Store(_server, isCache) {BeforeOpen = () => open.Task};
      var attached = Attach(store);
      if (!whileConnecting)
      {
        open.SetResult(true);
        await attached;
      }

      _repository.UpdateFeatures(Features("ling:1 orm:1"));
      if (!whileConnecting)
      {
        await Holds("ling:1 orm:1");
        _server.Set(null);
      }

      _repository.UpdateFeature(new FeatureState("ling", "ling", true, version, FeatureValueType.STRING, "char-siu"));
      if (whileConnecting)
      {
        open.SetResult(true);
        await attached;
      }

      await ServerTest.Eventually(() => Stored == "ling:1 orm:1");
      await Refreshed(store);
      await Refreshed(store);
      var ling = FeatureSetJson.Read(_server.Item).Single(f => f.Id == "ling");
      Assert.That((ling.L == true, ling.Value), Is.EqualTo((version == 1, version == 1 ? "char-siu" : "ling1")));
      Assert.That(_repository.GetFeature("ling").StringValue, Is.EqualTo(version == 1 ? "char-siu" : "ling1"));
      await store.Close();
    }

    // store-first-write-keeps-others: that write is made until it succeeds, whatever has been seen meanwhile
    [Test]
    public async Task TheFirstWriteIsStillMadeOnceAnothersFeaturesHaveGone([Values] bool isCache)
    {
      var open = new TaskCompletionSource<bool>();
      var store = new Store(_server, isCache, new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero, RetryUpdateCount = 1})
        {BeforeOpen = () => open.Task, BeforeWrite = () => throw new InvalidOperationException("always wonder")};
      var attached = Attach(store);
      _repository.UpdateFeatures(Features("ling:1 orm:1"));
      open.SetResult(true);
      await attached;
      await GaveUp(1);
      _server.Set(Json("tofu:1"));
      store.Refresh();
      await GaveUp(2);
      _server.Set(null);
      store.BeforeWrite = () => Task.CompletedTask;
      store.Refresh();
      await ServerTest.Eventually(() => Stored != null);
      Assert.That(Stored, Does.StartWith("ling:1 orm:1"));
      await store.Close();
    }

    // the read that found them is the refresh's, and they have gone by the time it writes
    [Test]
    public async Task AStoreWhoseFeaturesWereSeenByARefreshIsNotFilled([Values] bool isCache)
    {
      var store = new Store(_server, isCache, new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero, RetryUpdateCount = 1});
      store.AfterRead = () => throw new InvalidOperationException("keep silent");
      await Attach(store);
      _repository.UpdateFeatures(Features("ling:1"));
      await GaveUp(1);

      _server.Set(Json("fiona:1"));
      var reads = 0;
      store.AfterRead = () =>
      {
        // the first is what the refresh reads, and then the server loses them
        if (++reads == 1) _server.Set(null);
        return Task.CompletedTask;
      };
      store.Full = true;
      store.Refresh();
      await ServerTest.Eventually(() => _errors.Any(e => e.Contains("too many")));

      store.Full = false;
      store.BeforeWrite = () => throw new InvalidOperationException("always wonder");
      _repository.UpdateFeatures(Features("ling:2"));
      await GaveUp(2);
      store.BeforeWrite = () => Task.CompletedTask;
      await Refreshed(store);
      Assert.That(_server.Item, Is.Null);
      await store.Close();
    }

    // store-first-write-keeps-others
    [Test]
    public async Task WhatAnotherProcessAddsAfterTheFirstReadIsKept([Values] bool isCache, [Values] bool betweenAttempts,
      [Values(null, "chago:1 ling:1 orm:1")] string stored, [Values] bool outOfReach)
    {
      _server.Set(Json(stored));
      var open = new TaskCompletionSource<bool>();
      var store = new Store(_server, isCache, new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero, RetryUpdateCount = 2})
        {BeforeOpen = () => open.Task};
      var fails = true;
      var others = stored == null ? betweenAttempts ? "tofu:1" : "ling:1 orm:1 tofu:1" : stored + " tofu:1";
      store.BeforeWrite = () =>
      {
        if (!fails) return Task.CompletedTask;
        if (betweenAttempts)
        {
          fails = false;
          _server.Set(Json(others));
        }

        throw new InvalidOperationException("always wonder");
      };
      if (outOfReach) store.AfterRead = () => throw new InvalidOperationException("keep silent");
      var attached = Attach(store);
      _repository.UpdateFeatures(Features("ling:1 orm:1"));
      open.SetResult(true);
      await attached;
      if (outOfReach)
      {
        await GaveUp(1);
        store.AfterRead = () => Task.CompletedTask;
        store.Refresh();
      }

      if (!betweenAttempts)
      {
        await GaveUp(outOfReach ? 2 : 1);
        fails = false;
        _server.Set(Json(others));
        store.Refresh();
      }

      // without chago, which the set leaves out
      await Holds("ling:1 orm:1 tofu:1");
      await Refreshed(store);
      await Refreshed(store);
      Assert.That((Stored, Held), Is.EqualTo(("ling:1 orm:1 tofu:1", "ling:1 orm:1 tofu:1")));
      await store.Close();
    }

    [Test]
    public async Task AStoreIsNotFilledWithASingleFeatureOrASetThatIsTooLarge([Values] bool isCache, [Values] bool single)
    {
      var store = new Store(_server, isCache) {Full = true};
      await Attach(store);
      if (single) _repository.UpdateFeature(Features("ling:1")[0]);
      else
      {
        _repository.UpdateFeatures(Features("ling:1"));
        await ServerTest.Eventually(() => _errors.Any(e => e.Contains("too many")));
      }

      await Refreshed(store);
      await Refreshed(store);
      Assert.That(_server.Writes, Is.EqualTo(single ? 0 : 1));

      if (!single)
      {
        // until FeatureHub changes it
        store.Full = false;
        store.BeforeWrite = () => throw new InvalidOperationException("always wonder");
        _repository.UpdateFeatures(Features("ling:2"));
        await GaveUp(1);
        store.BeforeWrite = () => Task.CompletedTask;
        store.Refresh();
        await Holds("ling:2");
      }

      await store.Close();
    }

    [Test]
    public async Task GivesUp()
    {
      var store = new Store(_server, true, new SharedFeatureStoreOptions {Backoff = TimeSpan.Zero, RetryUpdateCount = 3});
      await Attach(store);
      store.Full = true;
      _repository.UpdateFeatures(Features("ling:1"));
      await ServerTest.Eventually(() => _errors.Any(e => e.Contains("too many")));
      Assert.That(_server.Writes, Is.EqualTo(1));

      store.Full = false;
      store.BeforeWrite = () =>
      {
        _server.Set(Json("orm:1"));
        return Task.CompletedTask;
      };
      _repository.UpdateFeatures(Features("ling:2"));
      await ServerTest.Eventually(() => _errors.Any(e => e.Contains("gave up")));
      Assert.That(_server.Writes, Is.EqualTo(4));
      await store.Close();
    }

    [Test]
    public async Task Closing()
    {
      var store = new Store(_server, true, new SharedFeatureStoreOptions {Backoff = TimeSpan.FromMinutes(1)});
      await Attach(store);
      Assert.That(store.Connected);
      store.AfterRead = () => throw new TimeoutException("keep silent");
      _repository.UpdateFeatures(Features("ling:1"));
      await Task.Delay(50);
      _repository.UpdateFeatures(Features("ling:2"));
      await Task.Delay(50);
      var closed = store.Close();
      Assert.That(await Task.WhenAny(closed, Task.Delay(5000)), Is.SameAs(closed));
      Assert.That(store.Connected, Is.False);
      Assert.That(store.ConnectionClosed);
      await store.Close();

      store.AfterRead = () => Task.CompletedTask;
      _repository.UpdateFeatures(Features("ling:3"));
      await Task.Delay(50);
      Assert.That(_server.Item, Is.Null);
    }

    [Test]
    public void AStoreThatCannotBeOpenedStopsFollowing()
    {
      var store = new Store(_server, true) {BeforeOpen = () => throw new InvalidOperationException("fwend")};
      Assert.ThrowsAsync<InvalidOperationException>(() => Attach(store));
      _repository.UpdateFeatures(Features("ling:1"));
      Assert.That(store.Connected, Is.False);
      Assert.That(_repository.Exists("ling"));
    }

    [TestCase("{\"not\": \"a list\"}"), TestCase("[1, 2]"), TestCase("[{\"isaan\": 1}]"), TestCase("[{")]
    public async Task WhatIsNotFeaturesIsIgnoredThenReplaced(string item)
    {
      _server.Set(item);
      var store = new Store(_server, true);
      await Attach(store);
      Assert.That(_repository.Readyness, Is.EqualTo(Readyness.NotReady));
      _repository.UpdateFeature(Features("orm:1")[0]);
      _repository.UpdateFeatures(Features("ling:1"));
      await Holds("ling:1");
      await store.Close();
    }

    [Test]
    public async Task AnEmptySetIsASet()
    {
      _server.Set("[]");
      var store = new Store(_server, true);
      await Attach(store);
      Assert.That(_repository.Readyness, Is.EqualTo(Readyness.Ready));
      await store.Close();
    }

    [Test]
    public async Task WhatThisSdkDoesNotKnowIsKept()
    {
      const string held = @"{""id"":""ling"",""key"":""ling"",""l"":false,""version"":1,""type"":""STRING"",""value"":""鄺玲玲"",
        ""kohn-kaen"":{},""strategies"":[{""id"":""s"",""value"":""orm"",""omu&co"":[],
        ""attributes"":[{""conditional"":""NEWER"",""fieldName"":""country"",""values"":[""thailand""],""type"":""STRING""}]}]}";
      _server.Set("[" + held + "]");
      var store = new Store(_server, true);
      await Attach(store);
      _repository.UpdateFeature(Features("orm:1")[0]);
      await Holds("ling:1 orm:1");
      Assert.That(JToken.DeepEquals(JArray.Parse(_server.Item).Single(f => (string) f["id"] == "ling"), JObject.Parse(held)),
        _server.Item);
      await store.Close();
    }
  }
}
