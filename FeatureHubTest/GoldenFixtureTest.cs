using System.Collections.Generic;
using System.IO;
using System.Linq;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace FeatureHubTest
{
  /// <summary>
  /// The conformance suite every FeatureHub SDK shares (rollout-strategies.yaml golden_fixture). The file is a copy of
  /// featurehub-sdk-docs/specs/fixtures/typescript_golden.json.
  /// </summary>
  public class GoldenFixtureTest
  {
    private static readonly JObject Golden = (JObject) FeatureStateJson.Parse(File.ReadAllText(
      Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures", "typescript_golden.json")));

    private readonly ApplyFeature _apply = new ApplyFeature(new PercentageMurmur3Calculator(), new MatcherRegistry());

    private static object Plain(JToken token) => token switch
    {
      JArray list => list.Select(Plain).ToList(),
      JValue value => value.Value,
      _ => token
    };

    private Applied Apply(JArray strategies, string id, JObject context)
    {
      var feature = FeatureStateJson.Read(new JObject
      {
        ["id"] = id, ["key"] = "kwong", ["version"] = 1, ["type"] = "STRING", ["strategies"] = strategies
      });
      return _apply.Apply(feature.Strategies, feature.Id, EvaluationAttributes.FromMap(
        context.Properties().ToDictionary(p => p.Name, p => Plain(p.Value))));
    }

    private static void Report(int cases, int expected, List<string> failures)
    {
      Assert.That(cases, Is.EqualTo(expected), "the fixture is not the one expected");
      Assert.That(failures, Is.Empty, $"{failures.Count} of {cases}:\n" + string.Join("\n", failures.Take(20)));
    }

    [Test]
    public void Murmur()
    {
      var cases = (JArray) Golden["murmur"];
      Report(cases.Count, 15, cases.Where(c => PercentageMurmur3Calculator.Hash((string) c["key"]) != (uint) c["hash"])
        .Select(c => c.ToString()).ToList());
    }

    [Test]
    public void Percentages()
    {
      var calculator = new PercentageMurmur3Calculator();
      var cases = (JArray) Golden["percentage"];
      Report(cases.Count, 400, cases
        .Where(c => calculator.DetermineClientPercentage((string) c["key"], (string) c["id"]) != (int) c["value"])
        .Select(c => c.ToString()).ToList());
    }

    [Test]
    public void Matchers()
    {
      var cases = (JArray) Golden["matchers"];
      var failures = new List<string>();
      foreach (var c in cases)
      {
        var strategies = new JArray(new JObject
        {
          ["id"] = "orm", ["value"] = "matched",
          ["attributes"] = new JArray(new JObject
          {
            ["conditional"] = c["conditional"], ["type"] = c["type"], ["fieldName"] = "f", ["values"] = c["values"]
          })
        });
        var context = new JObject {["f"] = c["supplied"]};
        // "throw" is where TypeScript fails: an SDK must not match
        var expected = c["result"].Type == JTokenType.Boolean && (bool) c["result"];
        if (Apply(strategies, "fv", context).Matched != expected) failures.Add(c.ToString(Newtonsoft.Json.Formatting.None));
      }

      Report(cases.Count, 9493, failures);
    }

    [Test]
    public void Strategies()
    {
      var cases = (JArray) Golden["apply"];
      var failures = new List<string>();
      foreach (var c in cases)
      {
        // these record TypeScript's own result, which the specification does not follow
        if ((string) c["name"] == "empty strategy first") continue;

        var applied = Apply((JArray) c["strategies"], (string) c["featureValueId"], (JObject) c["context"]);
        if (applied.Matched != (bool) c["matched"] || applied.StrategyId != (string) c["strategyId"] ||
            !Equals(applied.Value, Plain(c["value"])))
        {
          failures.Add($"{applied.Matched} {applied.StrategyId}: {c.ToString(Newtonsoft.Json.Formatting.None)}");
        }
      }

      Report(cases.Count, 465, failures);
    }

    [Test]
    public void AnEmptyStrategyIsSkippedAndLeavesTheOthersTheirShare()
    {
      var strategies = (JArray) FeatureStateJson.Parse(
        "[{\"id\":\"empty\",\"value\":\"a\"},{\"id\":\"all\",\"percentage\":1000000,\"value\":\"b\"}]");

      Assert.That(Apply(strategies, "fv", new JObject {["userkey"] = "ling"}).StrategyId, Is.EqualTo("all"));
      Assert.That(Apply(strategies, "fv", new JObject()).Matched, Is.False);
    }
  }
}
