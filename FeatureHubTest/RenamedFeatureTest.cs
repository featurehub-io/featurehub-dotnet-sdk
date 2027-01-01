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

    private string Held() => string.Join(" ", new[] {"old", "new", "other", "third"}.Where(_repository.Exists)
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

    private void FromStore(bool fullSet, params FeatureState[] features)
    {
      if (fullSet) _repository.UpdateFeatures(features, FeatureSources.Redis);
      else foreach (var feature in features) _repository.UpdateFeature(feature, FeatureSources.Redis);
    }

    // renamed-feature-store
    [Test]
    public void AStoresOldCopyDoesNotUndoARename([Values] bool fullSet)
    {
      Hold(State("1", 1, "new"));
      FromStore(fullSet, State("1", 1, "old"));
      Assert.That(Held(), Is.EqualTo("new:tofu"));
      Assert.That(_told, Is.Empty);

      FromStore(fullSet, State("1", 2, "other"));
      Assert.That(Held(), Is.EqualTo("other:tofu"));
    }

    [Test]
    public void AStoresOldCopyDoesNotUndoAChangeOfType([Values] bool fullSet)
    {
      Hold(SpecVectorsTest.State("1", 1, "old", 1, FeatureValueType.NUMBER));
      FromStore(fullSet, State("1", 1, "old"));
      Assert.That(_repository["old"].Type, Is.EqualTo(FeatureValueType.NUMBER));
      Assert.That(_told, Is.Empty);
      FromStore(fullSet, State("1", 2, "old"));
      Assert.That(_repository["old"].Type, Is.EqualTo(FeatureValueType.STRING));
    }

    [Test]
    public void FeatureHubRenamesAStoresFeature([Values] bool fullSet)
    {
      FromStore(true, State("1", 1, "new"));
      FromStore(fullSet, State("1", 1, "old"));
      Assert.That(Held(), Is.EqualTo("old:tofu"), "FeatureHub has sent nothing yet");
      _repository.UpdateFeatures(new[] {State("1", 1, "new")});
      Assert.That(Held(), Is.EqualTo("new:tofu"));
    }

    // 2 was deleted, and then 1 was given its key
    [Test]
    public void AStoresDeletedFeatureDoesNotTakeTheKeyBack([Values(1, 5)] int version, [Values] bool storedFirst)
    {
      Hold(State("1", 1, "new"));
      var stored = new[] {State("1", 1, "old"), State("2", version, "new", "char-siu")};
      FromStore(true, storedFirst ? stored : stored.Reverse().ToArray());
      Assert.That(Held(), Is.EqualTo("new:tofu"));
      Assert.That(_told, Is.Empty);
    }

    // the key is the same, so 2 may be 1 made again. The last in a store's set is the one that was
    [TestCase(1, false, "char-siu"), TestCase(5, false, "char-siu"), TestCase(1, true, "1"), TestCase(5, true, "1")]
    public void AStoresFeatureMadeAgainReplacesOneOfAnotherType(int version, bool madeAgainFirst, string expected)
    {
      Hold(SpecVectorsTest.State("1", 1, "new", 1, FeatureValueType.NUMBER));
      var stored = new[] {State("1", 1, "new"), State("2", version, "new", "char-siu")};
      FromStore(true, madeAgainFirst ? stored.Reverse().ToArray() : stored);
      Assert.That(_repository["new"].Value.ToString(), Is.EqualTo(expected));
      Assert.That(_told.Count, Is.EqualTo(madeAgainFirst ? 0 : 2));
    }

    // found by C++: whatever keys FeatureHub has moved them between, an old copy changes nothing
    [Test]
    public void NoOldCopyOfAStoresUndoesAnyRename([Values] bool fullSet)
    {
      var keys = new[] {"old", "new", "other"};
      var layouts = (from a in keys from b in keys from c in keys where a != b && b != c && a != c select new[] {a, b, c}).ToList();
      foreach (var size in new[] {2, 3})
      foreach (var now in layouts)
      foreach (var before in layouts)
      foreach (var reversed in new[] {false, true})
      for (var older = 0; older < 1 << size; older++) // which of them also have an older version
      {
        Setup();
        FeatureState[] Set(string[] layout, int old) => Enumerable.Range(0, size)
          .Select(i => State((i + 1).ToString(), (old >> i & 1) == 1 ? 1 : 2, layout[i], "id" + i)).ToArray();
        Hold(Set(now, 0));
        var expected = Held();
        var stored = Set(before, older);
        FromStore(fullSet, reversed ? stored.Reverse().ToArray() : stored);
        Assert.That(Held(), Is.EqualTo(expected), $"{string.Join(",", now)} was {string.Join(",", before)}, {size}");
        Assert.That(_told, Is.Empty);
      }
    }

    // out_of_date_store.key_in_use: the store's set is from before the rename, whatever version its copy has
    [Test]
    public void AStoresOlderCopyDoesNotLoseTheNewKey([Values(1, 2)] int older, [Values(1, 5)] int version, [Values] bool storedFirst)
    {
      Hold(State("1", 2, "new"));
      var stored = new[] {State("1", older, "old"), State("2", version, "new", "char-siu")};
      FromStore(true, storedFirst ? stored : stored.Reverse().ToArray());
      Assert.That(Held(), Is.EqualTo("new:tofu"));
      Assert.That(_told, Is.Empty);
    }

    // out_of_date_store.key_held_twice: 1 and 2 were renamed with no new version, and 1 has changed since
    [Test]
    public void AnOutOfDateCopyIsSetAsideBeforeOneIsChosenForAKey([Values] bool changedFirst, [Values(1, 2)] int older)
    {
      Hold(State("1", older, "new", "one"), State("2", older, "other", "two"));
      var stored = new[] {State("1", 3, "new", "newer"), State("2", 1, "new", "two")};
      FromStore(true, changedFirst ? stored : stored.Reverse().ToArray());
      Assert.That(Held(), Is.EqualTo("new:newer other:two"));
      Assert.That(_told, Is.EquivalentTo(new[] {"new=newer", "changed new"}));
    }

    // key_in_use: one that is ignored still counts as in the store's set, so what is held of it is kept
    [Test]
    public void AFeatureIgnoredAsItsNewKeyIsInUseIsKeptUnderItsOwn([Values] bool withAnother, [Values(0, 1, 2)] int first)
    {
      Hold(State("1", 2, "new", "ling"), State("2", 1, "other", "orm"));
      var stored = new[] {State("1", 1, "old", "ling"), State("2", 2, "new", "orm two"), State("3", 1, "new", "fiona")}
        .Take(withAnother ? 3 : 2).ToList();
      FromStore(true, stored.Skip(first).Concat(stored.Take(first)).ToArray());
      Assert.That(Held(), Is.EqualTo("new:ling other:orm"));
      Assert.That(_told, Is.Empty);
    }

    // renamed-feature-store, with two others under the key
    [Test]
    public void EveryOtherFeatureUnderAKeyInUseIsIgnored([Values(1, 2)] int version, [Values(0, 1, 2)] int first, [Values] bool reversed)
    {
      Hold(State("1", 2, "new", "ling"), State("2", 1, "other", "orm"), State("3", 1, "third", "fiona"));
      var stored = new[] {State("1", 1, "old", "x"), State("2", 2, "new", "y"), State("3", version, "new", "z")};
      var set = stored.Skip(first).Concat(stored.Take(first));
      FromStore(true, (reversed ? set.Reverse() : set).ToArray());
      Assert.That(Held(), Is.EqualTo("new:ling other:orm third:fiona"));
      Assert.That(_told, Is.Empty);
    }

    [Test]
    public void AStoresSetCanHaveAnOldCopyTwice()
    {
      Hold(State("1", 2, "new", "ling"));
      FromStore(true, State("1", 1, "old"), State("1", 2, "other"), State("2", 1, "new", "orm"));
      Assert.That(Held(), Is.EqualTo("new:ling"));
      Assert.That(_told, Is.Empty);
    }

    [Test]
    public void TheNewestOfTwoCopiesInAStoresSetIsUsed([Values] bool newestFirst, [Values("old", "older")] string key)
    {
      Hold(State("1", 2, "new", "ling"), State("2", 1, "other", "orm"));
      var set = new[] {State("1", 1, key, "x"), State("2", 1, "other", "orm"), State("1", 3, "old", "kwong")};
      FromStore(true, newestFirst ? set.Reverse().ToArray() : set);
      Assert.That(Held(), Is.EqualTo("old:kwong other:orm"));
    }

    // update_rule_other_feature: a store adds to the end, an application's own too
    [Test]
    public void TheLastInAStoresSetIsTaken([Values(FeatureSources.Redis, "my-cache-store")] string source, [Values] bool newerFirst)
    {
      var set = new[] {State("1", 5, "new", "ling"), State("2", 1, "new", "orm")};
      _repository.UpdateFeatures(newerFirst ? set : set.Reverse().ToArray(), source);
      Assert.That(Held(), Is.EqualTo(newerFirst ? "new:orm" : "new:ling"));
    }

    // renamed-feature-store, every set of old copies, with keys held twice
    [Test]
    public void NoSetOfOldCopiesChangesAnything([Values] bool fullSet)
    {
      var keys = new[] {"old", "new", "other", "fwend"};
      var orders = new[] {new[] {0, 1, 2}, new[] {0, 2, 1}, new[] {1, 0, 2}, new[] {1, 2, 0}, new[] {2, 0, 1}, new[] {2, 1, 0}};
      for (var layout = 0; layout < 64; layout++)
      for (var older = 0; older < 8; older++)
      foreach (var order in orders)
      {
        var at = new[] {layout % 4, layout / 4 % 4, layout / 16};
        // a copy with the key held is the one held
        if (Enumerable.Range(0, 3).Any(i => at[i] == i && (older >> i & 1) == 1)) continue;
        Setup();
        Hold(Enumerable.Range(0, 3).Select(i => State(i.ToString(), 2, keys[i], "id" + i)).ToArray());
        FromStore(fullSet, order.Select(i => State(i.ToString(), (older >> i & 1) == 1 ? 1 : 2, keys[at[i]], "id" + i)).ToArray());
        Assert.That(Held(), Is.EqualTo("old:id0 new:id1 other:id2"), $"{string.Join(",", at)} older {older}, {string.Join(",", order)}");
        Assert.That(_repository.Exists("fwend"), Is.False);
        Assert.That(_told, Is.Empty);
      }
    }

    [Test]
    public void AReadOnlyStoreRenamesAtTheSameVersion()
    {
      _repository.LoadOnlySource(new[] {State("1", 1, "new")}, FeatureSources.Redis);
      _repository.LoadOnlySource(new[] {State("1", 1, "old")}, FeatureSources.Redis);
      Assert.That(Held(), Is.EqualTo("old:tofu"));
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
      var newer = source == FeatureSources.Edge ? 0 : 1; // a store's copy at the same version is out of date
      Hold(State("1", 1, "old", "one"), State("2", 1, "new", "two"));
      _repository.UpdateFeatures(new[] {State("1", 1 + newer, "new", "one"), State("2", 1 + newer, "old", "two")}, source);
      Assert.That(Held(), Is.EqualTo("old:two new:one"));
      Assert.That(_told, Is.EquivalentTo(new[] {"old=two", "new=one", "changed new,old"}));

      // 2's version is higher than 1's, but it is leaving
      Hold(State("1", 1, "old", "one"), State("2", 9, "new", "two"));
      _repository.UpdateFeatures(new[] {State("1", 1 + newer, "new", "one"), State("2", 9 + newer, "other", "two")}, source);
      Assert.That(Held(), Is.EqualTo("new:one other:two"));
    }

    // renamed_feature.versions and new_key_in_use
    [Test]
    public void OnlyFeatureHubsSetRenamesWhateverTheVersions()
    {
      Hold(State("1", 5, "old"));
      _repository.UpdateFeatures(new[] {State("1", 4, "new")});
      Assert.That(Held(), Is.EqualTo("new:tofu"));
      _repository.UpdateFeatures(new[] {State("1", 3, "new", "late")});
      Assert.That(Held(), Is.EqualTo("new:tofu"));

      Hold(State("1", 1, "old", "one"), State("2", 9, "new", "two"));
      _repository.UpdateFeatures(new[] {State("1", 2, "new", "one")}, FeatureSources.Redis);
      Assert.That(Held(), Is.EqualTo("old:one new:two"), "a store's set changes neither key");
      Assert.That(_told, Is.Empty);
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
