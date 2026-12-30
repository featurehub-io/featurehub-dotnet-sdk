using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FeatureHubSDK;
using FeatureHubSDK.Redis;
using IO.FeatureHub.SSE.Model;
using NUnit.Framework;
using OpenFeature.Error;
using OpenFeature.Model;
using StackExchange.Redis;

namespace FeatureHubTest
{
  /// <summary>
  /// Needs a Redis, whose address is in FEATUREHUB_TEST_REDIS: docker run --rm -p 6390:6379 redis:7.2-alpine
  /// </summary>
  class RedisStoreTest
  {
    private static readonly string Address = Environment.GetEnvironmentVariable("FEATUREHUB_TEST_REDIS");

    private ConnectionMultiplexer _redis;
    private IDatabase _database;
    private string _environment;
    private readonly List<RedisFeatureStore> _stores = new List<RedisFeatureStore>();

    [SetUp]
    public async Task Connect()
    {
      if (string.IsNullOrEmpty(Address)) Assert.Ignore("FEATUREHUB_TEST_REDIS is not set");
      _redis = await ConnectionMultiplexer.ConnectAsync(Address);
      _database = _redis.GetDatabase();
      _environment = Guid.NewGuid().ToString();
    }

    [TearDown]
    public async Task Close()
    {
      foreach (var store in _stores) await store.Close();
      _stores.Clear();
      if (_redis == null) return;
      await _database.KeyDeleteAsync(new RedisKey[] {Key, Key + "_sha"});
      await _redis.CloseAsync();
    }

    private string Key => "kwong_" + _environment;

    private async Task<(FeatureHubRepository, RedisFeatureStore)> Process(int refresh = 60000)
    {
      var repository = new FeatureHubRepository();
      var store = new RedisFeatureStore(Address, new RedisFeatureStoreOptions
      {
        Prefix = "kwong", Backoff = TimeSpan.FromMilliseconds(5), RetryUpdateCount = 50,
        RefreshInterval = TimeSpan.FromMilliseconds(refresh)
      });
      _stores.Add(store);
      await store.Attach(new FeatureStoreTarget(repository, "http://localhost", $"{_environment}/ling*orm"));
      return (repository, store);
    }

    private static FeatureState F(string id, long version) => SpecVectorsTest.State(id, version, value: id + version);

    private string Stored() => string.Join(" ", (FeatureSetJson.Read(_database.StringGet(Key)) ?? new List<FeatureState>())
      .Select(f => $"{f.Id}:{f.VarVersion}").OrderBy(f => f, StringComparer.Ordinal));

    private Task Holds(string features) => ServerTest.Eventually(() => Stored() == features &&
      _database.StringGet(Key + "_sha") == ContextHeader.Sha256Hex(features.Replace(' ', '|')), features);

    [Test]
    public async Task FeaturesAreSharedAndSurviveTheProcess()
    {
      var (first, store) = await Process();
      Assert.That(store.Connected);
      Assert.That(first.Readyness, Is.EqualTo(Readyness.NotReady));
      first.UpdateFeatures(new[] {F("ling", 1), F("orm", 2)});
      await Holds("ling:1 orm:2");
      await store.Close();
      Assert.That(store.Connected, Is.False);

      var (second, _) = await Process();
      Assert.That(second.Readyness, Is.EqualTo(Readyness.Ready));
      Assert.That(second["orm"].StringValue, Is.EqualTo("orm2"));
    }

    // what is documented as enough for a user that only reads
    [Test]
    public async Task ReadOnlyWithAUserWhoCanOnlyRead()
    {
      var user = "fwend-" + _environment;
      await _database.ExecuteAsync("ACL", "SETUSER", user, "on", ">charsiu", "~kwong_*",
        "+get", "+mget", "+ping", "+echo", "+info");
      var provider = new FeatureHubProvider(EdgeFeatureHubConfig.ReadOnly($"{_environment}/ling*orm",
        new RedisFeatureStore($"{Address},user={user},password=charsiu",
          new RedisFeatureStoreOptions {Prefix = "kwong", RefreshInterval = TimeSpan.FromMilliseconds(20)})),
        new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(300)});
      try
      {
        // nothing is there yet
        Assert.ThrowsAsync<GeneralException>(() => provider.InitializeAsync(EvaluationContext.Empty));

        var (writer, _) = await Process();
        writer.UpdateFeatures(new[] {F("ling", 1), F("orm", 1)});
        await ServerTest.Eventually(() => Value(provider, "ling") == "ling1");
        writer.UpdateFeature(F("ling", 2));
        writer.DeleteFeature(F("orm", 1));
        await ServerTest.Eventually(() => Value(provider, "ling") == "ling2" && Value(provider, "orm") == "pastry");

        await _database.KeyDeleteAsync(new RedisKey[] {Key, Key + "_sha"});
        await Task.Delay(100);
        Assert.That(Value(provider, "ling"), Is.EqualTo("ling2"));
        Assert.That(Stored(), Is.Empty);
      }
      finally
      {
        await provider.ShutdownAsync();
        await _database.ExecuteAsync("ACL", "DELUSER", user);
      }
    }

    private static string Value(FeatureHubProvider provider, string key) =>
      provider.ResolveStringValueAsync(key, "pastry").Result.Value;

    [Test]
    public async Task AnotherProcesssWritesArriveWithARefresh()
    {
      var (first, _) = await Process(20);
      var (second, _) = await Process(20);
      first.UpdateFeatures(new[] {F("ling", 1)});
      await ServerTest.Eventually(() => second.Exists("ling"));
      second.UpdateFeature(F("ling", 2));
      await ServerTest.Eventually(() => first["ling"].StringValue == "ling2");
    }

    [Test]
    public async Task AMergeKeepsTheNewestOfEach()
    {
      var (first, _) = await Process();
      var (second, _) = await Process();
      first.UpdateFeatures(new[] {F("ling", 5), F("orm", 1)});
      await Holds("ling:5 orm:1");
      second.UpdateFeatures(new[] {F("ling", 4), F("orm", 3), F("uni", 1)});
      await Holds("ling:5 orm:3 uni:1");
    }

    [Test]
    public async Task WhatAnotherProcessWroteArrivesAfterAMerge()
    {
      var (first, _) = await Process(200);
      first.UpdateFeatures(new[] {F("ling", 1), F("orm", 1)});
      await Holds("ling:1 orm:1");
      var (second, _) = await Process();
      second.UpdateFeature(F("ling", 2));
      await Holds("ling:2 orm:1");
      first.UpdateFeature(F("orm", 2));
      await Holds("ling:2 orm:2");
      await ServerTest.Eventually(() => first["ling"].StringValue == "ling2");
    }

    [Test]
    public async Task Removals()
    {
      var (first, _) = await Process();
      var (second, _) = await Process();
      first.UpdateFeatures(new[] {F("ling", 1), F("orm", 1)});
      await Holds("ling:1 orm:1");
      second.UpdateFeature(F("fiona", 1));
      await Holds("fiona:1 ling:1 orm:1");

      // it saw orm there, but not fiona
      first.UpdateFeatures(new[] {F("ling", 1)});
      await Holds("fiona:1 ling:1");

      second.UpdateFeature(F("ling", 1));
      second.DeleteFeature(F("ling", 1));
      await Holds("fiona:1");

      // a feature made again with the key has a new id
      second.DeleteFeature(SpecVectorsTest.State("old", 1, "fiona"));
      second.UpdateFeature(F("uni", 1));
      await Holds("fiona:1 uni:1");
    }

    [Test]
    public async Task ProcessesWritingAtOnceLoseNothing()
    {
      var processes = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => Process()));
      processes[0].Item1.UpdateFeatures(new FeatureState[0]);
      await ServerTest.Eventually(() => _database.KeyExists(Key));
      Parallel.For(0, 5, i =>
      {
        for (var version = 1; version <= 5; version++) processes[i].Item1.UpdateFeature(F("p" + i, version));
      });
      await Holds("p0:5 p1:5 p2:5 p3:5 p4:5");
    }

    [Test]
    public async Task UnreadableFeaturesAreIgnoredThenReplaced()
    {
      await _database.StringSetAsync(Key + "_sha", "tofu");
      await _database.StringSetAsync(Key, "{char-siu");
      var (repository, _) = await Process();
      Assert.That(repository.Readyness, Is.EqualTo(Readyness.NotReady));
      repository.UpdateFeatures(new[] {F("ling", 1)});
      await Holds("ling:1");
    }

    // store-nothing-valid
    [Test]
    public async Task ARepairedSetIsLoadedThoughItsShaIsTheSame([Values] bool readOnly, [Values("[{}]", "{char-siu")] string unreadable)
    {
      var (writer, _) = await Process();
      writer.UpdateFeatures(new[] {F("ling", 1)});
      await Holds("ling:1");

      var repository = new FeatureHubRepository();
      var store = new RedisFeatureStore(Address,
        new RedisFeatureStoreOptions {Prefix = "kwong", RefreshInterval = TimeSpan.FromMilliseconds(20)});
      _stores.Add(store);
      await store.Attach(new FeatureStoreTarget(repository, readOnly ? null : "http://localhost", $"{_environment}/ling*orm", readOnly: readOnly));
      Assert.That(repository["ling"].StringValue, Is.EqualTo("ling1"));

      async Task Set(string features) => await _database.StringSetAsync(new[]
      {
        new KeyValuePair<RedisKey, RedisValue>(Key, features),
        new KeyValuePair<RedisKey, RedisValue>(Key + "_sha", ContextHeader.Sha256Hex("ling:2"))
      });

      await Set(unreadable);
      await Task.Delay(100);
      Assert.That(repository["ling"].StringValue, Is.EqualTo("ling1"));
      await Set(FeatureSetJson.Write(new[] {F("ling", 2)}));
      await ServerTest.Eventually(() => repository["ling"].StringValue == "ling2");
    }

    [Test]
    public async Task FeaturesThatRedisLostAreWrittenWholeByTheNextUpdate()
    {
      var (first, _) = await Process(20);
      first.UpdateFeature(F("tofu", 1));
      await Task.Delay(100);
      Assert.That(_database.KeyExists(Key), Is.False);

      first.UpdateFeatures(new[] {F("ling", 1), F("orm", 1)});
      await Holds("ling:1 orm:1");
      await _database.KeyDeleteAsync(new RedisKey[] {Key, Key + "_sha"});
      await Task.Delay(100);
      Assert.That(_database.KeyExists(Key + "_sha"), Is.False);

      first.UpdateFeature(F("orm", 2));
      await Holds("ling:1 orm:2");

      // the sha without the features
      await _database.KeyDeleteAsync(Key);
      first.UpdateFeatures(new[] {F("ling", 1), F("orm", 2)});
      await Holds("ling:1 orm:2");
    }

    [Test]
    public async Task RedisOutOfReachDoesNotStopAnything()
    {
      var errors = new ConcurrentQueue<string>();
      EventHandler<ExceptionEvent> logger = (sender, e) => errors.Enqueue(e.Message);
      FeatureLogging.ExceptionLogger += logger;
      try
      {
        var repository = new FeatureHubRepository();
        var store = new RedisFeatureStore("localhost:1,connectTimeout=200", new RedisFeatureStoreOptions
        {
          Backoff = TimeSpan.Zero, RetryUpdateCount = 2
        });
        _stores.Add(store);
        await store.Attach(new FeatureStoreTarget(repository, "http://localhost", $"{_environment}/ling*orm"));
        Assert.That(store.Connected, Is.False);
        repository.UpdateFeatures(new[] {F("ling", 1)});
        Assert.That(repository["ling"].StringValue, Is.EqualTo("ling1"));
        await ServerTest.Eventually(() => errors.Any(e => e.Contains("gave up")));
        Assert.That(errors.Any(e => e.Contains("could not load the features")));
      }
      finally
      {
        FeatureLogging.ExceptionLogger -= logger;
      }
    }

    [TestCase(null), TestCase("server/evaluated")]
    public async Task RefusesWithoutAClientEvaluatedKey(string key)
    {
      var store = new RedisFeatureStore(_redis);
      var repository = new FeatureHubRepository();
      await store.Attach(new FeatureStoreTarget(repository, key == null ? null : "http://localhost", key));
      Assert.That(store.Connected, Is.False);
      await store.Close();
      Assert.That(_redis.IsConnected);
    }
  }
}
