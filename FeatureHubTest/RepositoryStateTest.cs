using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using NUnit.Framework;

namespace FeatureHubTest
{
  /// <summary>
  /// featurehub-protocol.yaml repository
  /// </summary>
  public class RepositoryStateTest
  {
    private FeatureHubRepository _repository;
    private List<string> _told;

    [SetUp]
    public void Setup()
    {
      _repository = new FeatureHubRepository();
      _told = new List<string>();
      _repository.ReadynessHandler += (s, r) => _told.Add(r.ToString());
    }

    private static string Set(params string[] features) => $"[{string.Join(",", features)}]";

    [Test]
    public void ReadynessIsOnlyToldWhenItChanges()
    {
      var changes = 0;
      _repository.FeatureState("pastry").FeatureUpdateHandler += (s, f) => changes++;
      _repository.Notify(SSEResultState.Features, Set(ServerTest.Feature()));
      _repository.Notify(SSEResultState.Features, Set(ServerTest.Feature(version: 2, value: "\"char-siu\"")));
      _repository.Notify(SSEResultState.Bye, null);
      _repository.ContextChanging("");
      _repository.ContextChanging("userkey=ling");
      _repository.Notify(SSEResultState.Bye, null);
      _repository.Notify(SSEResultState.Features, Set(ServerTest.Feature(version: 2, value: "\"mango\"")));

      Assert.That(_told, Is.EqualTo(new[] {"Ready", "Stale", "Ready"}));
      Assert.That(changes, Is.EqualTo(3));
    }

    [Test]
    public void ConnectionEventsAreToldOnceAfterReadynessAndToLateListeners()
    {
      _repository.AddConnectionEventListener(e => throw new Exception("keep silent"));
      _repository.AddConnectionEventListener(e => _told.Add(e.ToString()));
      _repository.AddConnectionEventListener(e => _told.Add("not told")).Dispose();
      _repository.Notify(SSEResultState.Features, Set());
      _repository.MarkEnvironmentStale();
      _repository.MarkEnvironmentStale();
      _repository.Notify(SSEResultState.Failure, null);
      _repository.Notify(SSEResultState.Failure, null);
      Assert.That(_told, Is.EqualTo(new[] {"Ready", "Stale", "EnvironmentStale", "ConnectionFailed"}));

      _told.Clear();
      _repository.AddConnectionEventListener(e => _told.Add(e.ToString()));
      Assert.That(_told, Is.EqualTo(new[] {"ConnectionFailed", "EnvironmentStale"}));

      _repository.Notify(SSEResultState.Features, Set(ServerTest.Feature()));
      Assert.That(_repository.Exists("pastry"));
      Assert.That(_repository.Readyness, Is.EqualTo(Readyness.Stale));
    }

    [Test]
    public void FailedIsFinalAndOnlyBeforeFeatures()
    {
      _repository.Notify(SSEResultState.Failure, null);
      _repository.Notify(SSEResultState.Features, Set(ServerTest.Feature()));
      Assert.That(_told, Is.EqualTo(new[] {"Failed"}));
      Assert.That(_repository.Exists("pastry"));
    }

    // recreated-feature
    [Test]
    public void AFeatureMadeAgainReplacesTheOld()
    {
      var changed = new System.Collections.Generic.List<string>();
      FeatureHubRepository Holding(long version = 7)
      {
        var holding = new FeatureHubRepository();
        holding.UpdateFeatures(new[] {SpecVectorsTest.State("1", version, "ling-orm", "old")});
        holding.FeaturesChangedHandler += (sender, keys) => changed.AddRange(keys);
        return holding;
      }

      var again = new[] {SpecVectorsTest.State("2", 1, "ling-orm", "new")};
      string After(FeatureHubRepository repository, System.Action<FeatureHubRepository> update)
      {
        update(repository);
        return repository["ling-orm"].StringValue;
      }

      Assert.That(After(Holding(), r => r.UpdateFeature(again[0])), Is.EqualTo("old"));
      Assert.That(After(Holding(), r => r.UpdateFeatures(again, FeatureSources.Redis)), Is.EqualTo("old"));
      Assert.That(After(Holding(), r => r.UpdateFeatures(new[] {SpecVectorsTest.State("1", 6, "ling-orm", "new")})), Is.EqualTo("old"));
      Assert.That(changed, Is.Empty);
      Assert.That(After(Holding(), r => r.UpdateFeatures(again)), Is.EqualTo("new"));
      Assert.That(After(Holding(1), r => r.UpdateFeatures(again)), Is.EqualTo("new"));
      Assert.That(changed, Is.EqualTo(new[] {"ling-orm", "ling-orm"}));
    }

    // late-delete
    [TestCase("{\"id\":\"id-ling\",\"key\":\"ling-orm\",\"version\":9}", true)]
    [TestCase("{\"id\":\"id-ling\",\"version\":9}", true)]
    [TestCase("{\"id\":\"id-orm\",\"key\":\"ling-orm\"}", false)]
    [TestCase("{\"id\":\"id-orm\"}", false)]
    [TestCase("{\"key\":\"ling-orm\"}", false)]
    [TestCase("{\"id\":\"\",\"key\":\"ling-orm\"}", false)]
    public void ADeleteIsOfTheFeatureWithItsId(string deleted, bool kept)
    {
      _repository.UpdateFeatures(new[] {SpecVectorsTest.State("id-orm", 1, "ling-orm", "new")});
      _repository.Notify(SSEResultState.DeleteFeature, deleted);
      Assert.That(_repository.Exists("ling-orm"), Is.EqualTo(kept));
    }

    // value-changes-without-version
    [Test]
    public void AChangeWithNoNewVersionIsTold()
    {
      var changed = new List<string>();
      _repository.FeaturesChangedHandler += (s, keys) => changed.AddRange(keys.OrderBy(k => k));
      var others = ServerTest.Feature("uni");
      _repository.Notify(SSEResultState.Features, Set(ServerTest.Feature("ling"), ServerTest.Feature("orm"), ServerTest.Feature("chago"), others));

      var after = Set(ServerTest.Feature("ling", "\"char-siu\""), ServerTest.Feature("orm").Replace("\"l\":false", "\"l\":true"),
        ServerTest.Feature("chago", more: ",\"v\":\"fiona\""), others);
      _repository.Notify(SSEResultState.Features, after);
      Assert.That(changed, Is.EqualTo(new[] {"chago", "ling", "orm"}));
      _repository.Notify(SSEResultState.Features, after);
      Assert.That(changed.Count, Is.EqualTo(3));
    }

    [Test]
    public void ANewContextsValuesAreNotAChange()
    {
      var changed = new List<string>();
      _repository.FeaturesChangedHandler += (s, keys) => changed.AddRange(keys);
      void Receive(string context, string ling, int version = 1) => _repository.ForContext(context)
        .Notify(SSEResultState.Features, Set(ServerTest.Feature("ling", ling), ServerTest.Feature("orm", version: version)));

      _repository.ContextChanging("userkey=ling");
      Receive("userkey=ling", "1");
      _repository.ContextChanging("userkey=orm");
      Receive("userkey=orm", "2");
      Assert.That(_repository["ling"].StringValue, Is.EqualTo("2"));
      Assert.That(changed, Is.Empty);

      Receive("userkey=orm", "3");
      Assert.That(changed, Is.EqualTo(new[] {"ling"}));

      changed.Clear();
      _repository.ContextChanging("userkey=ling");
      Receive("userkey=ling", "1", 2);
      Assert.That(changed, Is.EqualTo(new[] {"orm"}), "it has a new version");
    }

    [Test]
    public void AFailedContextChangeKeepsTheOldFeatures()
    {
      _repository.Notify(SSEResultState.Features, Set(ServerTest.Feature()));
      _repository.ContextChanging("userkey=orm");
      _repository.ContextChanging("userkey=ling");
      _repository.Notify(SSEResultState.Failure, null);
      Assert.That(_repository.ConnectionFailed);
      Assert.That(_repository.Readyness, Is.EqualTo(Readyness.Stale));
      Assert.That(_repository["pastry"].StringValue, Is.EqualTo("tofu"));
    }

    [TestCase("\"kwong\""), TestCase("{}"), TestCase("1"), TestCase("null"), TestCase("[")]
    public void FeaturesThatAreNotAListChangeNothing(string data)
    {
      _repository.Notify(SSEResultState.Features, data);
      Assert.That(_repository.Readyness, Is.EqualTo(Readyness.NotReady));
      _repository.Notify(SSEResultState.Features, Set(ServerTest.Feature()));
      _repository.Notify(SSEResultState.Features, data);
      Assert.That(_repository.Exists("pastry"));
    }

    [Test]
    public void AFullSetRemovesWhatItLeavesOutAndSkipsWhatIsInvalid()
    {
      IReadOnlyCollection<string> changed = null;
      _repository.FeaturesChangedHandler += (s, keys) => changed = keys;
      _repository.Notify(SSEResultState.Features, Set(ServerTest.Feature("ling"), ServerTest.Feature("orm"), ServerTest.Feature("uni")));
      Assert.That(changed, Is.Null);

      string removed = "not told";
      _repository.FeatureState("orm").FeatureUpdateHandler += (s, f) => removed = f.StringValue;
      _repository.Notify(SSEResultState.Features, Set(ServerTest.Feature("ling"), "{\"id\":\"id-uni\",\"key\":\"uni\",\"type\":\"STRING\",\"version\":null}", ServerTest.Feature("fiona")));

      Assert.That(changed, Is.EquivalentTo(new[] {"orm", "uni", "fiona"}));
      Assert.That(removed, Is.Null);
      Assert.That(_repository.Exists("orm") || _repository.Exists("uni"), Is.False);
      Assert.That(_repository.FeaturesSha, Is.EqualTo(ContextHeader.Sha256Hex("id-fiona:1|id-ling:1")));
    }

    [Test]
    public void TheUpdateRuleComparesVersionValueStrategyIdAndType()
    {
      _repository.Notify(SSEResultState.Features, Set(ServerTest.Feature(version: 3, value: "1", type: "NUMBER")));
      var news = 0;
      _repository.NewFeatureHandler += (s, r) => news++;

      _repository.Notify(SSEResultState.Feature, ServerTest.Feature(version: 2, value: "9", type: "NUMBER"));
      _repository.Notify(SSEResultState.Feature, ServerTest.Feature(version: 3, value: "1.0", type: "NUMBER"));
      Assert.That(news, Is.Zero);
      _repository.Notify(SSEResultState.Feature, ServerTest.Feature(version: 3, value: "1", type: "NUMBER", more: ",\"v\":\"chago\""));
      Assert.That(news, Is.EqualTo(1));
      Assert.That(_repository.Evaluate("pastry", EvaluationAttributes.Empty).StrategyId, Is.EqualTo("chago"));
    }

    [Test]
    public void StrategiesMayHaveNullsAndDatesAreNotChanged()
    {
      _repository.Notify(SSEResultState.Features, Set(ServerTest.Feature(value: "\"2026-11-17T02:47:28+07:00\"",
        more: ",\"l\":null,\"strategies\":[{\"id\":\"a\",\"percentage\":null,\"percentageAttributes\":null,\"attributes\":null,\"value\":\"x\"}," +
              "{\"id\":\"b\",\"attributes\":[{\"conditional\":\"EQUALS\",\"fieldName\":\"f\",\"type\":\"STRING\",\"values\":null}],\"value\":\"y\"}," +
              "{\"id\":\"c\",\"percentage\":1000000,\"value\":\"z\"}]")));
      Assert.That(_repository["pastry"].StringValue, Is.EqualTo("2026-11-17T02:47:28+07:00"));
      Assert.That(new ClientEvalFeatureContext(_repository, null, (r, c) => null).UserKey("ling")["pastry"].StringValue, Is.EqualTo("z"));
    }

    [Test]
    public void InterceptorsOverrideFeaturesThatExist()
    {
      _repository.Notify(SSEResultState.Features, Set(ServerTest.Feature("on", "false", type: "BOOLEAN"),
        ServerTest.Feature("locked", "false", type: "BOOLEAN").Replace("\"l\":false", "\"l\":true")));
      _repository.AddValueInterceptor(new Always("true"), false);
      Assert.That(_repository.IsEnabled("on"));
      Assert.That(_repository.IsEnabled("locked"), Is.False);
      Assert.That(_repository.Exists("missing") || _repository.IsEnabled("missing"), Is.False);
    }

    internal class Always : IValueInterceptor
    {
      private readonly object _value;
      public Always(object value) => _value = value;

      public bool TryGetValue(string key, FeatureState feature, out object value)
      {
        value = _value;
        return true;
      }
    }

    [Test]
    public async Task UpdatesAreFollowedInOrderWithTheirSource()
    {
      var updates = new ConcurrentQueue<string>();
      _repository.AddFeatureUpdateListener(u => updates.Enqueue($"{u.Kind} {u.Features.Count} {u.Source}"));
      _repository.UpdateFeatures(new[] {SpecVectorsTest.State("ling", 1)}, FeatureSources.Redis);
      _repository.UpdateFeature(SpecVectorsTest.State("orm", 1));
      _repository.DeleteFeature(SpecVectorsTest.State("orm", 1));
      await ServerTest.Eventually(() => updates.Count == 3);
      Assert.That(updates, Is.EqualTo(new[]
        {"FeaturesReceived 1 redis-store", "FeatureReceived 1 featurehub-edge", "FeatureDeleted 1 featurehub-edge"}));
    }

    [Test]
    public void AListenerCanCallBackAndAnotherThreadCanRead()
    {
      _repository.NewFeatureHandler += (s, r) =>
      {
        if (!_repository.Exists("orm")) _repository.UpdateFeature(SpecVectorsTest.State("orm", 1));
        Assert.That(Task.Run(() => _repository.FeaturesSha).Wait(2000));
      };
      _repository.UpdateFeatures(new[] {SpecVectorsTest.State("ling", 1)});
      Assert.That(_repository.Exists("orm"));
    }

    [Test]
    public void ConcurrentUpdatesAndReadsAreSafe()
    {
      Parallel.For(0, 2000, i =>
      {
        if (i % 2 == 0) _repository.UpdateFeatures(Enumerable.Range(0, 5).Select(k => SpecVectorsTest.State("f" + k, i)));
        else _repository["f" + i % 5].WithContext(null).StringValue?.ToString();
      });
      Assert.That(_repository["f1"].Version, Is.EqualTo(1998));
    }
  }
}
