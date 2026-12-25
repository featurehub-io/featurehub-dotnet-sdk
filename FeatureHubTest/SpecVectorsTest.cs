using System;
using System.Collections.Generic;
using System.Linq;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace FeatureHubTest
{
  /// <summary>
  /// Test vectors from rollout-strategies.yaml and featurehub-protocol.yaml. Run these in another time zone too.
  /// </summary>
  public class SpecVectorsTest
  {
    private static readonly ApplyFeature Strategies =
      new ApplyFeature(new PercentageMurmur3Calculator(), new MatcherRegistry());

    internal static FeatureState State(string id, long version, string key = null, object value = null,
      FeatureValueType type = FeatureValueType.STRING, string strategies = null) => FeatureStateJson.Read(new JObject
    {
      ["id"] = id, ["key"] = key ?? id, ["version"] = version, ["type"] = FeatureStateJson.EnumName(type),
      ["value"] = value == null ? null : JToken.FromObject(value),
      ["strategies"] = strategies == null ? null : FeatureStateJson.Parse(strategies)
    });

    [TestCase("STRING", "GREATER", "['a','b']", "A", false)]
    [TestCase("STRING", "NOT_EQUALS", "[]", "a", true)]
    [TestCase("STRING", "NOT_EQUALS", "['a','b']", "a", false)]
    [TestCase("STRING", "REGEX", "['1']", "10", true)]
    [TestCase("STRING", "REGEX", "['^1$']", "10", false)]
    [TestCase("STRING", "REGEX", "['(']", "(", false)]
    [TestCase("STRING", "REGEX", "['a++','^orm$']", "orm", true)]
    [TestCase("STRING", "REGEX", "['^orm$','a++']", "orm", true)]
    [TestCase("STRING", "REGEX", "['(','^orm$']", "orm", true)]
    [TestCase("STRING", "REGEX", "['^orm$','(']", "orm", true)]
    [TestCase("STRING", "REGEX", "['[z-a]','^orm$']", "ling", false)]
    [TestCase("STRING", "REGEX", "['^orm$','[z-a]']", "ling", false)]
    [TestCase("STRING", "REGEX", "['^\\\\d+$']", "๑๒", false)]
    [TestCase("STRING", "REGEX", "['^a$']", "a\n", false)]
    [TestCase("STRING", "REGEX", "['^[\\\\w-]+$']", "kwong-pastry", true)]
    [TestCase("STRING", "REGEX", "['^(a+)+$']", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!", false)]
    [TestCase("STRING", "EQUALS", "null", "a", false)]
    [TestCase("STRING", "EXCLUDES", "null", "a", true)]
    [TestCase("NUMBER", "EQUALS", "[1,2]", "1.0", true)]
    [TestCase("NUMBER", "GREATER", "[10]", "12abc", false)]
    [TestCase("NUMBER", "EQUALS", "[1000]", "1e3", false)]
    [TestCase("NUMBER", "EQUALS", "['1e3']", 1000, false)]
    [TestCase("NUMBER", "STARTS_WITH", "[1,2]", "100.0", false)]
    [TestCase("NUMBER", "EXCLUDES", "[1,2]", 0, false)]
    [TestCase("NUMBER", "EQUALS", "['2.50']", 2.5, true)]
    [TestCase("NUMBER", "EQUALS", "[0.1]", "0.10000000000000001", true)]
    [TestCase("NUMBER", "EQUALS", "[0.3]", 0.30000000000000004, false)]
    [TestCase("NUMBER", "NOT_EQUALS", "[1,2]", "abc", false)]
    [TestCase("SEMANTIC_VERSION", "EQUALS", "['2.0']", "2.0.0", true)]
    [TestCase("SEMANTIC_VERSION", "EQUALS", "['1.2.3']", "1.2.3-beta", false)]
    [TestCase("SEMANTIC_VERSION", "GREATER", "['1.2']", "1.2.3-beta", true)]
    [TestCase("SEMANTIC_VERSION", "NOT_EQUALS", "['1.10.0','1.2.0']", "1.10.0", false)]
    [TestCase("SEMANTIC_VERSION", "NOT_EQUALS", "['1.2.3']", "x.y", false)]
    [TestCase("SEMANTIC_VERSION", "INCLUDES", "['^1.2.0']", "1.3.0", true)]
    [TestCase("SEMANTIC_VERSION", "INCLUDES", "['^1.2.0']", "1.2.3-beta.1", false)]
    [TestCase("SEMANTIC_VERSION", "INCLUDES", "['>=1.2.3-beta.2']", "1.2.3-beta.10", true)]
    [TestCase("SEMANTIC_VERSION", "INCLUDES", "['1.2']", "1.2.3", true)]
    [TestCase("SEMANTIC_VERSION", "EXCLUDES", "['1.x || >=3.0.0']", "2.0.0", true)]
    [TestCase("SEMANTIC_VERSION", "INCLUDES", "['^1.2+build']", "1.3.0", true)]
    [TestCase("SEMANTIC_VERSION", "INCLUDES", "['^1.2+build']", "2.0.0", false)]
    [TestCase("SEMANTIC_VERSION", "INCLUDES", "['* || >=1.2.3-beta']", "1.2.3-beta", false)]
    [TestCase("SEMANTIC_VERSION", "INCLUDES", "['>=0.0.0 || >=1.2.3-beta']", "1.2.3-beta", false)]
    [TestCase("SEMANTIC_VERSION", "INCLUDES", "['>=1.2.3-beta || ^3.0.0']", "1.2.3-beta", true)]
    // these are not from the specification: node-semver 7 gives them
    [TestCase("SEMANTIC_VERSION", "INCLUDES", "['>=1.2.3-beta || x']", "1.2.3-beta", false)]
    [TestCase("SEMANTIC_VERSION", "INCLUDES", "['>=1.2.3-beta ||']", "1.2.3-beta", false)]
    [TestCase("SEMANTIC_VERSION", "INCLUDES", "['* || >=1.2.3-beta']", "0.1.0", true)]
    [TestCase("SEMANTIC_VERSION", "INCLUDES", "['* >=1.2.3-beta || ^3.0.0']", "1.2.3-beta", true)]
    [TestCase("DATE", "EQUALS", "['2020-06-15']", "2020-06-15T23:30:00+10:00", true)]
    [TestCase("DATE", "EQUALS", "['2020-06-15']", "2020-06-15T23:30:00", true)]
    [TestCase("DATE", "EQUALS", "['2020-06-15']", 1592179200000L, false)]
    [TestCase("DATETIME", "EQUALS", "['2019-01-01T01:01:01Z']", "2019-01-01T01:01:01.123Z", true)]
    [TestCase("DATETIME", "EQUALS", "['2021-05-05T10:00:00Z']", "2021-05-05T10:00:00+02:00", false)]
    [TestCase("DATETIME", "EQUALS", "['2021-05-05T10:00:00Z']", "2021-05-05T10:00:00", true)]
    [TestCase("DATETIME", "EQUALS", "['2021-05-05T10:00:00']", "2021-05-05T10:00:00Z", true)]
    [TestCase("DATETIME", "GREATER", "['2021-05-05T10:00:00Z']", "2021-05-05T10:00:01.5", true)]
    [TestCase("DATETIME", "EQUALS", "['2021-05-05T10:00:00Z']", "2021-05-05 10:00:00Z", false)]
    [TestCase("BOOLEAN", "EQUALS", "[false]", "x", false)]
    [TestCase("BOOLEAN", "EQUALS", "[true]", "TRUE", true)]
    [TestCase("BOOLEAN", "GREATER", "['true']", "true", false)]
    [TestCase("IP_ADDRESS", "INCLUDES", "['10.0.0.0/8']", "0x0a.0.0.1", true)]
    [TestCase("IP_ADDRESS", "INCLUDES", "['10.0.0.0/8']", "010.0.0.1", false)]
    [TestCase("IP_ADDRESS", "INCLUDES", "['10.0.0.0/24','192.168.0.0/16']", "192.168.0.0/24", true)]
    [TestCase("PLANET", "EQUALS", "['a']", "a", false)]
    [TestCase("STRING", "SOUNDS_LIKE", "['a']", "a", false)]
    // regex_vectors: \p, \P and \k
    [TestCase("STRING", "REGEX", "['^\\\\p{L}$']", "p{L}", true)]
    [TestCase("STRING", "REGEX", "['^\\\\p{L}$']", "o", false)]
    [TestCase("STRING", "REGEX", "['^\\\\pL$']", "pL", true)]
    [TestCase("STRING", "REGEX", "['^\\\\p{2}$']", "pp", true)]
    [TestCase("STRING", "REGEX", "['^[\\\\p{L}]$']", "L", true)]
    [TestCase("STRING", "REGEX", "['^[\\\\p{L}]$']", "o", false)]
    [TestCase("STRING", "REGEX", "['^\\\\P{L}$']", "P{L}", true)]
    [TestCase("STRING", "REGEX", "['^\\\\P{L}$']", "1", false)]
    [TestCase("STRING", "REGEX", "['^\\\\k$']", "k", true)]
    [TestCase("STRING", "REGEX", "['^\\\\k<a>$']", "k<a>", true)]
    // with a group that has a name it is a reference, as in JavaScript. These are not from the specification
    [TestCase("STRING", "REGEX", "['^(?<a>orm|ling)\\\\k<a>$']", "ormorm", true)]
    [TestCase("STRING", "REGEX", "['^(?<a>orm|ling)\\\\k<a>$']", "ormling", false)]
    [TestCase("STRING", "REGEX", "['^\\\\(?<a>\\\\k$']", "<a>k", true)]
    [TestCase("STRING", "REGEX", "['^[(?<a>]\\\\k$']", "ak", true)]
    [TestCase("STRING", "REGEX", "['(?<=orm)\\\\k$']", "ormk", true)]
    // \x and \u without their hex digits
    [TestCase("STRING", "REGEX", "['^\\\\x$']", "x", true)]
    [TestCase("STRING", "REGEX", "['^\\\\x4$']", "x4", true)]
    [TestCase("STRING", "REGEX", "['^\\\\x41$']", "A", true)]
    [TestCase("STRING", "REGEX", "['^\\\\u$']", "u", true)]
    [TestCase("STRING", "REGEX", "['^\\\\u12$']", "u12", true)]
    [TestCase("STRING", "REGEX", "['^\\\\u{2}$']", "uu", true)]
    [TestCase("STRING", "REGEX", "['^\\\\u0041$']", "A", true)]
    [TestCase("STRING", "REGEX", "['^[\\\\u{2}]$']", "2", true)]
    [TestCase("STRING", "REGEX", "['^\\\\\\\\u{2}$']", "\\uu", true)]
    // unicode_vectors
    [TestCase("STRING", "EQUALS", "['\u00e9']", "e\u0301", false)]
    [TestCase("STRING", "NOT_EQUALS", "['\u00e9']", "e\u0301", true)]
    [TestCase("STRING", "ENDS_WITH", "['\u00e9']", "cafe\u0301", false)]
    [TestCase("STRING", "STARTS_WITH", "['e']", "e\u0301", true)]
    [TestCase("STRING", "INCLUDES", "['\u0301']", "e\u0301", true)]
    public void Matcher(string type, string conditional, string values, object supplied, bool expected)
    {
      var feature = State("f", 1, strategies:
        $"[{{'id':'s','value':'x','attributes':[{{'conditional':'{conditional}','type':'{type}','fieldName':'f','values':{values}}}]}}]");
      var context = EvaluationAttributes.FromMap(new Dictionary<string, object> {["f"] = supplied});
      Assert.That(Strategies.Apply(feature.Strategies, feature.Id, context).Matched, Is.EqualTo(expected));
    }

    [Test]
    public void ContextHeaders()
    {
      void Check(string header, string sha, params (string, object)[] context)
      {
        var mapped = EvaluationAttributes.FromMap(context.ToDictionary(c => c.Item1, c => c.Item2));
        Assert.That(mapped.Header, Is.EqualTo(header));
        Assert.That(ContextHeader.ContextSha(mapped.Header), Is.EqualTo(sha));
      }

      Check("", "0");
      Check("country=nz,userkey=fred", "bbaf44b81bc349603f38ece814e9b741fea50e58990db3bd24988ee69eec0603",
        ("targetingKey", "fred"), ("Country", "nz"));
      Check("shop=a%26b%2Cc%20d", "5f2930219932130037f572be9de4ae5cea89983dba663d9400437a63c1dea22c",
        ("shop", new[] {"a&b", "c d"}));
      Check("userkey=fred", "6a1d1fa42d1c1917552a255a940792205cb62cc2efd6613ab5a3f75d0038518b",
        ("userkey", "fred"), ("empty", new string[0]), ("gone", null));
      Check("beta=true,ratio=0.5,version=3", "b8ec246368e079b0f2b84682231065d867c943e964b5d5acfb557c86cb45b0fb",
        ("version", 3.0), ("beta", true), ("ratio", 0.5));

      var at = new DateTime(2026, 11, 17, 2, 47, 28, 456, DateTimeKind.Utc);
      var dates = EvaluationAttributes.FromMap(new Dictionary<string, object>
      {
        ["utc"] = at, ["local"] = at.ToLocalTime(), ["offset"] = new DateTimeOffset(at).ToOffset(TimeSpan.FromHours(7)),
        ["fhubWhenActive"] = "x"
      });
      foreach (var name in new[] {"utc", "local", "offset"})
      {
        Assert.That(dates.Values(name), Is.EqualTo(new[] {"2026-11-17T02:47:28Z"}));
      }

      Assert.That(dates.Values("fhubWhenActive"), Is.EqualTo(new[] {"x"}));
      Assert.Throws<InvalidContextException>(() =>
        EvaluationAttributes.FromMap(new Dictionary<string, object> {["shop"] = new Dictionary<string, int>()}));
      Assert.Throws<InvalidContextException>(() =>
        EvaluationAttributes.FromMap(new Dictionary<string, object> {["shop"] = new object[] {"a", new int[0]}}));
    }

    [Test]
    public void NumbersAreWrittenAsJavaScriptDoes()
    {
      var numbers = new Dictionary<double, string>
      {
        [3] = "3", [-0.0] = "0", [1e21] = "1e+21", [123456789012345680000d] = "123456789012345680000",
        [1e-6] = "0.000001", [1.5e-7] = "1.5e-7", [-12.25] = "-12.25", [double.NaN] = "NaN",
        [double.NegativeInfinity] = "-Infinity", [5e-324] = "5e-324", [double.MaxValue] = "1.7976931348623157e+308"
      };
      foreach (var number in numbers) Assert.That(JsConvert.NumberToString(number.Key), Is.EqualTo(number.Value));
    }

    [Test]
    public void FeatureShas()
    {
      Assert.That(FeaturesSha.Of(new FeatureState[0]), Is.EqualTo("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"));
      Assert.That(FeaturesSha.Of(new[]
      {
        State("f3c1a2b4-1d2e-4c5b-9a8b-7c6d5e4f3a2b", 3), State("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d", 12),
        State("a0000000-0000-4000-8000-000000000000", 1)
      }), Is.EqualTo("ffef4b48076b58be67b0abe8baa76b13915242208613701a2d3a8328e3eb4ef1"));
    }

    [Test]
    public void PercentageKeysUseAllOfAListAndMarkWhatIsMissing()
    {
      var context = EvaluationAttributes.FromMap(new Dictionary<string, object>
        {["session"] = new[] {"ling", "orm"}, ["zero"] = 0, ["shop"] = "omu&co"});
      Assert.That(context.DefaultPercentageKey, Is.EqualTo("ling,orm"));
      Assert.That(context.PercentageValue("shop"), Is.EqualTo("omu&co"));
      Assert.That(context.PercentageValue("zero"), Is.Null);
      Assert.That(context.PercentageValue("chago"), Is.Null);
    }

    [Test]
    public void AContextOfTheApplicationsOwnIsEvaluated()
    {
      var context = new Moq.Mock<IClientContext>();
      context.Setup(c => c.GetAttrs("country")).Returns(new List<string> {"thailand"});
      var feature = State("f", 1, strategies:
        "[{'id':'s','value':'isaan','attributes':[{'conditional':'EQUALS','type':'STRING','fieldName':'country','values':['thailand']}]}]");
      Assert.That(Strategies.Apply(feature.Strategies, "f", Guid.NewGuid(), context.Object).Value, Is.EqualTo("isaan"));
    }
  }
}
