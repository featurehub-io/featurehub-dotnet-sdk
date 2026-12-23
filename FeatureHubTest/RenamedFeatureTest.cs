using System;
using System.Collections.Generic;
using System.Linq;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using NUnit.Framework;

namespace FeatureHubTest
{
  /// <summary>
  /// featurehub-protocol.yaml repository: renamed_feature, update_rule and feature_changes
  /// </summary>
  public class RenamedFeatureTest
  {
    private FeatureHubRepository _repository;
    private List<string> _told;

    [SetUp]
    public void Setup()
    {
      _repository = new FeatureHubRepository();
      _told = new List<string>();
      _repository.FeaturesChangedHandler += (s, keys) => _told.Add("changed " + string.Join(",", keys.OrderBy(k => k)));
      foreach (var key in new[] {"new", "old"})
      {
        _repository.GetFeature(key).FeatureUpdateHandler += (s, f) => _told.Add($"{key}={f.StringValue}");
      }
    }

    private static FeatureState State(string id, long version, string key, string value = "tofu", string strategies = null) =>
      SpecVectorsTest.State(id, version, key, value, strategies: strategies);

    private string Held() => string.Join(" ", new[] {"old", "new", "other"}.Where(_repository.Exists)
      .Select(k => $"{k}:{_repository[k].StringValue}"));

    private void Hold(params FeatureState[] features)
    {
      _repository.UpdateFeatures(features);
      _told.Clear();
    }

    // renamed-feature
    [Test]
    public void ARenamedFeatureMovesToItsNewKey([Values(1, 2)] int version, [Values] bool fullSet,
      [Values("old", "new", null)] string deletedAs)
    {
      var (old, renamed) = (_repository.GetFeature("old"), _repository.GetFeature("new"));
      Hold(State("1", 1, "old"));
      var after = State("1", version, "new");
      if (fullSet) _repository.UpdateFeatures(new[] {after});
      else _repository.UpdateFeature(after);

      Assert.That((old.Exists, old.StringValue, renamed.StringValue), Is.EqualTo((false, (string) null, "tofu")));
      Assert.That(_told, Is.EquivalentTo(new[] {"old=", "new=tofu", "changed new,old"}));

      _repository.Notify(SSEResultState.DeleteFeature, deletedAs == null ? "{\"id\":\"1\"}" : $"{{\"id\":\"1\",\"key\":\"{deletedAs}\"}}");
      Assert.That(Held(), Is.Empty);
    }

    // renamed-feature-late-update
    [Test]
    public void ALateUpdateFromBeforeTheRenameChangesNothing([Values] bool storesSet)
    {
      Hold(State("1", 2, "new"));
      if (storesSet) _repository.UpdateFeatures(new[] {State("1", 1, "old")}, FeatureSources.Redis);
      else _repository.UpdateFeature(State("1", 1, "old"));
      Assert.That(Held(), Is.EqualTo("new:tofu"));
      Assert.That(_told, Is.Empty);
    }

    [Test]
    public void AFeatureAlreadyWithTheNewKeyIsReplacedOnlyByANewerOne([Values(1, 5, 9)] int version)
    {
      Hold(State("1", 1, "old"), State("2", 5, "new", "char-siu"));
      _repository.UpdateFeature(State("1", version, "new"));
      Assert.That(Held(), Is.EqualTo(version == 1 ? "old:tofu new:char-siu" : "new:tofu"));
    }

    [Test]
    public void KeysCanBeSwappedAndPassedOn([Values(FeatureSources.Edge, FeatureSources.Redis)] string source)
    {
      Hold(State("1", 1, "old", "one"), State("2", 1, "new", "two"));
      _repository.UpdateFeatures(new[] {State("1", 1, "new", "one"), State("2", 1, "old", "two")}, source);
      Assert.That(Held(), Is.EqualTo("old:two new:one"));
      Assert.That(_told, Is.EquivalentTo(new[] {"old=two", "new=one", "changed new,old"}));

      // 2's version is higher than 1's, but it is leaving
      Hold(State("1", 1, "old", "one"), State("2", 9, "new", "two"));
      _repository.UpdateFeatures(new[] {State("1", 1, "new", "one"), State("2", 9, "other", "two")}, source);
      Assert.That(Held(), Is.EqualTo("new:one other:two"));
    }

    // two environments, one of them read from a cache, before and after the rename
    [Test]
    public void ASetWithBothKeysDoesNotKeepChanging()
    {
      var set = new[] {State("1", 1, "old"), State("1", 1, "new")};
      Hold(State("1", 1, "old"));
      _repository.UpdateFeatures(set);
      Assert.That(Held(), Is.EqualTo("old:tofu new:tofu"));
      _told.Clear();
      _repository.UpdateFeatures(set);
      Assert.That(_told, Is.Empty);
      _repository.Notify(SSEResultState.DeleteFeature, "{\"id\":\"1\"}");
      Assert.That(Held(), Is.Empty);
    }

    // late-delete, of a feature that was held before the one there now
    [Test]
    public void ALateDeleteLeavesTheFeatureMadeAgain([Values("deleted", "left out", "replaced")] string how)
    {
      Hold(State("1", 5, "old", "one"));
      if (how == "deleted") _repository.DeleteFeature(State("1", 5, "old"));
      if (how == "left out") _repository.UpdateFeatures(new FeatureState[0]);
      _repository.UpdateFeatures(new[] {State("2", 1, "old", "two")});
      _repository.Notify(SSEResultState.DeleteFeature, "{\"id\":\"1\",\"key\":\"old\"}");
      Assert.That(Held(), Is.EqualTo("old:two"));
    }

    [Test]
    public void FeaturesWithNoIdAreKnownByTheirKeys()
    {
      FeatureState NoId(string key, long version, string value)
      {
        var state = State("1", version, key, value);
        state.Id = null;
        return state;
      }

      Hold(NoId("old", 5, "one"), NoId("new", 5, "two"), NoId("other", 5, "three"));
      _repository.UpdateFeatures(new[] {NoId("old", 1, "late"), NoId("new", 6, "tofu")});
      Assert.That(Held(), Is.EqualTo("old:one new:tofu"));
    }

    private static string Strategy(string value, string more = "") => $"[{{'id':'s','value':'{value}'{more}}}]";

    // strategies-only-change
    [Test]
    public void AChangeOfOnlyTheStrategiesIsUsedAndTold([Values] bool fullSet)
    {
      Hold(State("1", 1, "old", strategies: Strategy("durian", ",'percentage':1000000")));
      var context = new ClientEvalFeatureContext(_repository, null, (r, c) => null).UserKey("ling");
      Assert.That(context["old"].StringValue, Is.EqualTo("durian"));

      void Receive()
      {
        var feature = State("1", 1, "old", strategies: Strategy("mango", ",'percentage':1000000"));
        if (fullSet) _repository.UpdateFeatures(new[] {feature});
        else _repository.UpdateFeature(feature);
      }

      Receive();
      Assert.That(context["old"].StringValue, Is.EqualTo("mango"));
      Assert.That(_told.Count(t => t == "changed old"), Is.EqualTo(1));
      Assert.That(_told.Count(t => t.StartsWith("old=")), Is.EqualTo(1));
      Receive();
      Assert.That(_told, Has.Count.EqualTo(2));
    }

    private const string Rule = "{'conditional':'EQUALS','type':'NUMBER','fieldName':'f','values':[1]}";

    [TestCase("[]", null, true)]
    [TestCase("[{'id':'s','value':1}]", "[{'id':'s','value':1.0,'percentage':0,'percentageAttributes':[],'attributes':null}]", true)]
    [TestCase("[{'id':'s','attributes':[" + Rule + "]}]", "[{'id':'s','attributes':[{'conditional':'EQUALS','type':'NUMBER','fieldName':'f','values':[1.0]}]}]", true)]
    [TestCase("[{'id':'a'},{'id':'b'}]", "[{'id':'b'},{'id':'a'}]", false)]
    [TestCase("[{'id':'a'}]", "[{'id':'a'},{'id':'b'}]", false)]
    [TestCase("[{'id':'a','percentage':1}]", "[{'id':'a','percentage':2}]", false)]
    [TestCase("[{'id':'a','percentageAttributes':['ling']}]", "[{'id':'a','percentageAttributes':['orm']}]", false)]
    [TestCase("[{'id':'a','attributes':[" + Rule + "]}]", "[{'id':'a'}]", false)]
    [TestCase("[{'id':'a','attributes':[{'conditional':'EQUALS','type':'STRING','fieldName':'f','values':['ling']}]}]",
      "[{'id':'a','attributes':[{'conditional':'EQUALS','type':'STRING','fieldName':'f','values':['orm']}]}]", false)]
    [TestCase("[{'id':'a','attributes':[{'conditional':'EQUALS','type':'STRING','fieldName':'f','values':['ling']}]}]",
      "[{'id':'a','attributes':[{'conditional':'NOT_EQUALS','type':'STRING','fieldName':'f','values':['ling']}]}]", false)]
    public void StrategiesAreComparedByWhatIsInThem(string before, string after, bool same)
    {
      Hold(State("1", 1, "old", strategies: before));
      _repository.UpdateFeatures(new[] {State("1", 1, "old", strategies: after)});
      Assert.That(_told.Count(t => t == "changed old"), Is.EqualTo(same ? 0 : 1));
    }

    // id-only-change
    [Test]
    public void AChangeOfOnlyTheIdIsToldAsAPercentageDependsOnIt()
    {
      var half = Strategy("durian", ",'percentage':500000");
      string Read(string id)
      {
        var repository = new FeatureHubRepository();
        repository.UpdateFeatures(new[] {State(id, 1, "old", strategies: half)});
        return new ClientEvalFeatureContext(repository, null, (r, c) => null).UserKey("ling")["old"].StringValue;
      }

      var before = Read("1");
      var other = Enumerable.Range(2, 100).Select(i => i.ToString()).First(i => Read(i) != before);
      Hold(State("1", 1, "old", strategies: half));
      var context = new ClientEvalFeatureContext(_repository, null, (r, c) => null).UserKey("ling");
      string read = null;
      context["old"].FeatureUpdateHandler += (s, f) => read = context["old"].StringValue;
      _repository.UpdateFeatures(new[] {State(other, 1, "old", strategies: half)});
      Assert.That(read, Is.EqualTo(Read(other)));
      Assert.That(_told, Does.Contain("changed old"));
    }
  }
}
