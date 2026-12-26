using System.Collections.Generic;
using System.Linq;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using NUnit.Framework;
using NUnit.Framework.Legacy;

namespace FeatureHubTest
{
  class StrategyMatcherTest
  {
    private MatcherRegistry registry;

    [SetUp]
    public void Setup()
    {
      registry = new MatcherRegistry();
    }

    // need to include mocking library
    // public void MatcherTest()
    // {
    //   var rsa = new FeatureRolloutStrategyAttribute();
    //   rsa.Conditional = RolloutStrategyAttributeConditional.LESS;
    //   rsa.Type = RolloutStrategyFieldType.STRING;
    //   rsa.Values = new List<object> {"a", "b"};
    //
    //
    //
    // }

    [Test, TestCaseSource("StringMatcherProvider")]
    public void StringMatcher(RolloutStrategyAttributeConditional conditional, List<object> vals, string suppliedVal,
      bool matches)
    {
      var rsa = new FeatureRolloutStrategyAttribute(conditional: conditional, fieldName: "fred", 
        type: RolloutStrategyFieldType.STRING, values: vals.Select(v => v as object).ToList());
      
      ClassicAssert.AreEqual(registry.FindMatcher(rsa).Match(suppliedVal, rsa), matches);
    }

    public static IEnumerable<TestCaseData> StringMatcherProvider()
    {
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"a", "b"}, null, false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"a", "b"}, "a", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS, new List<object> {"a", "b"}, "a",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.INCLUDES, new List<object> {"a", "b"}, "a",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.INCLUDES, new List<object> {"a", "b"}, "c",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EXCLUDES, new List<object> {"a", "b"}, "a",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EXCLUDES, new List<object> {"a", "b"}, "c",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATER, new List<object> {"a", "b"}, "a",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATER, new List<object> {"a", "b"}, "c",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATEREQUALS, new List<object> {"a", "b"}, "a",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESS, new List<object> {"a", "b"}, "a", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESS, new List<object> {"a", "b"}, "b", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESS, new List<object> {"a", "b"}, "c", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESSEQUALS, new List<object> {"a", "b"}, "a",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESSEQUALS, new List<object> {"a", "b"}, "b",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESSEQUALS, new List<object> {"a", "b"}, "1",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESSEQUALS, new List<object> {"a", "b"}, "c",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.STARTSWITH, new List<object> {"fr"}, "fred",
      true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.STARTSWITH, new List<object> {"fred"}, "mar",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.ENDSWITH, new List<object> {"ed"}, "fred",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.ENDSWITH, new List<object> {"fred"}, "mar",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.REGEX, new List<object> {"(.*)gold(.*)"},
        "actapus (gold)", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.REGEX, new List<object> {"(.*)gold(.*)"},
        "(.*)purple(.*)", false);
    }

    // rollout-strategies.yaml invalid_date_vectors
    [TestCase("2020-13-45", false), TestCase("2020-00-10", false), TestCase("2020-02-30", false),
     TestCase("2021-02-29", false), TestCase("2020-04-31", false), TestCase("2020-02-30T10:00:00Z", false),
     TestCase("2021-05-05T24:00:00Z", false), TestCase("2021-05-05T10:60:00Z", false),
     TestCase("2021-05-05T23:59:60Z", false), TestCase("2021-05-05T10:00:00+24:00", false),
     TestCase("2021-05-05T10:00:00+05:75", false), TestCase("2021-05-05T10:00:00+99:99", false),
     TestCase("2020-02-29", true), TestCase("2021-05-05T23:59:59Z", true), TestCase("2021-05-05T10:00:00+23:59", true)]
    public void OnlyRealDatesAreDates(string text, bool real) =>
      Assert.That(JsConvert.ParseIsoDateTime(text) != null, Is.EqualTo(real));

    // rollout-strategies.yaml matchers.regex_vectors
    [TestCase("^[\\w-\\.]+$", "kwong-pastry.co", true)]
    [TestCase("^[\\w-.]+$", "kwong-pastry.co", true)]
    [TestCase("^a\\_b$", "a_b", true)]
    [TestCase("^a[^]b$", "a\u000ab", true)]
    [TestCase("^\\s$", "\u00a0", true)]
    [TestCase("^\\s$", "\ufeff", true)]
    [TestCase("^\\s$", "\u0085", false)]
    [TestCase("^a++$", "aa", false)]
    [TestCase("^a{2}+$", "aa", false)]
    [TestCase("(?i)ling", "LING", false)]
    [TestCase("[]", "a", false)]
    [TestCase("^[^\\S\\n]$", " ", true)]
    [TestCase("^[^\\S\\n]$", "\u000a", false)]
    [TestCase("^\\Z$", "Z", true)]
    [TestCase("^\\a$", "a", true)]
    [TestCase("^\\h$", "h", true)]
    [TestCase("^[\\d-a-c]$", "-", true)]
    [TestCase("^[\\d-a-c]$", "b", false)]
    [TestCase("^.$", "\u000d", false)]
    [TestCase("^.$", "\u2028", false)]
    [TestCase("^\\w$", "\u00e9", false)]
    [TestCase("\u00e9\\b", "\u00e9", false)]
    [TestCase("^[a&&b]$", "&", true)]
    [TestCase("^a{,2}$", "a{,2}", true)]
    [TestCase(@"^[\s]$", "\ufeff", true)]
    [TestCase(@"^\S$", "\u0085", true)]
    [TestCase(@"^[\S]$", "\ufeff", false)]
    // what JavaScript does with each
    // what JavaScript does with each
    [TestCase(@"^[\w-\.]+@([\w-]+\.)+[\w-]{2,4}$", "ling@omu.co", true)]
    [TestCase(@"^[\w-.]+$", "char-siu", true)]
    [TestCase(@"^[\d-a]+$", "1-a", true)]
    [TestCase(@"^[+-\d]+$", "+-1", true)]
    [TestCase(@"^[+-\d]+$", ",", false)]
    [TestCase(@"^[\s-_]+$", "- _", true)]
    [TestCase(@"^[\d-a-z]$", "z", true)]
    [TestCase(@"^[\d-a-z]$", "b", false)]
    [TestCase(@"^[\x61-\x63]$", "b", true)]
    [TestCase(@"^[\u0061-\u0063]$", "b", true)]
    [TestCase(@"^[a-c-e]+$", "b-e", true)]
    [TestCase(@"^[^\w-]$", "-", false)]
    [TestCase(@"^[--/]$", ".", true)]
    [TestCase(@"^[\--/]$", ".", true)]
    [TestCase(@"^kwong\_pastry$", "kwong_pastry", true)]
    [TestCase(@"^[\_]$", "_", true)]
    [TestCase(@"^\ห\玲$", "ห玲", true)]
    [TestCase(@"^[\ห]$", "ห", true)]
    public void RegularExpressionsAreJavaScripts(string pattern, string text, bool matches) =>
      Assert.That(JsRegex.IsMatch(text, pattern), Is.EqualTo(matches));

    [Test, TestCaseSource("BooleanMatcherProvider")]
    public void BooleanMatcher(RolloutStrategyAttributeConditional conditional, List<object> vals, string suppliedVal,
      bool matches)
    {
      var rsa = new FeatureRolloutStrategyAttribute(conditional: conditional, fieldName: "fred", 
        type: RolloutStrategyFieldType.BOOLEAN, values: vals.Select(v => v as object).ToList());

      ClassicAssert.AreEqual(registry.FindMatcher(rsa).Match(suppliedVal?.ToString(), rsa), matches);
    }

    public static IEnumerable<TestCaseData> BooleanMatcherProvider()
    {
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"true"}, "true",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS, new List<object> {"true"}, "true",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS, new List<object> {"true"}, "false",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {true}, "true", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"true"}, "false",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {true}, "false",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"false"}, "false",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {false}, "false",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"false"}, "true",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {false}, "true",
        false);
    }

    [Test, TestCaseSource("SemanticVersionMatcherProvider")]
    public void SemanticVersionMatcher(RolloutStrategyAttributeConditional conditional, List<object> vals,
      string suppliedVal,
      bool matches)
    {
      var rsa = new FeatureRolloutStrategyAttribute(conditional: conditional, fieldName: "fred", 
        type: RolloutStrategyFieldType.SEMANTICVERSION, values: vals.Select(v => v as object).ToList());

      ClassicAssert.AreEqual(registry.FindMatcher(rsa).Match(suppliedVal, rsa), matches);
    }

    public static IEnumerable<TestCaseData> SemanticVersionMatcherProvider()
    {
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"2.0.3"}, "2.0.3",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"2.0.3", "2.0.1"},
        "2.0.3", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"2.0.3"}, "2.0.1",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS, new List<object> {"2.0.3"}, "2.0.3",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS, new List<object> {"2.0.3"}, "2.0.1",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATER, new List<object> {"2.0.0"}, "2.1.0",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATER, new List<object> {"2.0.0"}, "2.0.1",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATEREQUALS, new List<object> {"7.1.0"},
        "7.1.6", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATEREQUALS, new List<object> {"7.1.6"},
        "7.1.6", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATER, new List<object> {"8.1.0"}, "7.1.6",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESS, new List<object> {"8.1.0"}, "7.1.6",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESS, new List<object> {"6.1.0"}, "7.1.6",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESS, new List<object> {"7.1.6"}, "7.1.6",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESSEQUALS, new List<object> {"7.1.6"}, "7.1.6",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESSEQUALS, new List<object> {"7.1.6"}, "6.1.6",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESSEQUALS, new List<object> {"7.1.6"}, "8.1.6",
        false);
    }


    [Test, TestCaseSource("IPAddressMatcherProvider")]
    public void IPAddressMatcher(RolloutStrategyAttributeConditional conditional, List<object> vals, string suppliedVal,
      bool matches)
    {
      var rsa = new FeatureRolloutStrategyAttribute(conditional: conditional, fieldName: "fred", 
        type: RolloutStrategyFieldType.IPADDRESS, values: vals.Select(v => v as object).ToList());

      ClassicAssert.AreEqual(matches, registry.FindMatcher(rsa).Match(suppliedVal, rsa));
    }

    public static IEnumerable<TestCaseData> IPAddressMatcherProvider()
    {
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"192.168.86.75"},
        "192.168.86.75", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS, new List<object> {"192.168.86.75"},
        "192.168.86.75", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"192.168.86.75"},
        "192.168.86.72", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS, new List<object> {"192.168.86.75"},
        "192.168.86.72", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"192.168.0.0/16"},
        "192.168.86.75", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"192.168.0.0/16"},
        "192.162.86.75", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS,
        new List<object> {"10.0.0.0/24", "192.168.0.0/16"}, "192.168.86.75", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS,
        new List<object> {"10.0.0.0/24", "192.168.0.0/16"}, "172.168.86.75", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS,
        new List<object> {"10.7.4.8", "192.168.86.75"}, "192.168.86.75", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.INCLUDES,
        new List<object> {"10.7.4.8", "192.168.86.75"}, "192.168.86.75", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS,
        new List<object> {"10.7.4.8", "192.168.86.75"}, "192.168.83.75", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EXCLUDES,
        new List<object> {"10.7.4.8", "192.168.86.75"}, "192.168.83.75", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EXCLUDES,
        new List<object> {"10.7.4.8", "192.168.86.75"}, "192.168.86.75", false);

      // mixed_ip_vectors: some of the values are not IPv4 blocks
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"2001:db8::/32", "10.0.0.0/8"},
        "10.1.1.1", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"10.0.0.0/8", "2001:db8::/32"},
        "10.1.1.1", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.INCLUDES, new List<object> {"10.0.0.0/33", "10.0.0.0/8"},
        "10.1.1.1", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.INCLUDES, new List<object> {"10.0.0.0/8", "10.0.0.0/33"},
        "10.1.1.1", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"2001:db8::/32", "10.0.0.0/8"},
        "8.8.8.8", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {"10.0.0.0/8", "2001:db8::/32"},
        "8.8.8.8", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS, new List<object> {"2001:db8::/32", "10.0.0.0/8"},
        "8.8.8.8", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS, new List<object> {"10.0.0.0/8", "2001:db8::/32"},
        "8.8.8.8", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EXCLUDES, new List<object> {"10.0.0.0/33", "10.0.0.0/8"},
        "8.8.8.8", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EXCLUDES, new List<object> {"10.0.0.0/8", "10.0.0.0/33"},
        "8.8.8.8", false);

      // library can't handle padded zeros
      // yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object>{"192.168.86.75"}, "192.168.086.075", true);
    }

    [Test, TestCaseSource("NumberMatcherProvider")]
    public void NumberMatcher(RolloutStrategyAttributeConditional conditional, List<object> vals, string suppliedVal,
      bool matches)
    {
      var rsa = new FeatureRolloutStrategyAttribute(conditional: conditional, fieldName: "fred", 
        type: RolloutStrategyFieldType.NUMBER, values: vals.Select(v => v as object).ToList());

      ClassicAssert.AreEqual(matches, registry.FindMatcher(rsa).Match(suppliedVal, rsa));
    }

    public static IEnumerable<TestCaseData> NumberMatcherProvider()
    {
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {10, 5}, "5", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {5}, "5", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {4}, "5", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS, new List<object> {4, 7}, "5", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.INCLUDES, new List<object> {4, 7}, "5", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS, new List<object> {23, 100923}, "5",
        true);
      // the string conditionals never match a number
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EXCLUDES, new List<object> {23, 100923}, "5",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS, new List<object> {5}, "5", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATER, new List<object> {2, 4}, "5", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATEREQUALS, new List<object> {2, 5}, "5",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATEREQUALS, new List<object> {6, 5}, "5",
        true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESSEQUALS, new List<object> {2, 5}, "5", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESS, new List<object> {8, 7}, "5", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATER, new List<object> {7, 10}, "5", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATEREQUALS, new List<object> {6, 7}, "5",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESSEQUALS, new List<object> {2, 3}, "5",
        false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESS, new List<object> {1, -1}, "5", false);
    }

    [Test, TestCaseSource("DateMatcherProvider")]
    public void DateMatcher(RolloutStrategyAttributeConditional conditional, List<object> vals, string suppliedVal,
      bool matches)
    {
      var rsa = new FeatureRolloutStrategyAttribute(conditional: conditional, fieldName: "fred", 
        type: RolloutStrategyFieldType.DATE, values: vals.Select(v => v as object).ToList());

      ClassicAssert.AreEqual(matches, registry.FindMatcher(rsa).Match(suppliedVal, rsa));
    }

    public static IEnumerable<TestCaseData> DateMatcherProvider()
    {
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-01", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.INCLUDES,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-01", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-01", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EXCLUDES,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-01", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-07", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.INCLUDES,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-07", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-07", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EXCLUDES,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-07", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATER,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-07", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATER,
        new List<object> {"2019-01-01", "2019-02-01"}, "2017-02-07", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATEREQUALS,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-07", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.GREATEREQUALS,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-01", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESS,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-07", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESS,
        new List<object> {"2019-01-01", "2019-02-01"}, "2018-02-07", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESSEQUALS,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-07", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESSEQUALS,
        new List<object> {"2019-01-01", "2019-02-01"}, "2019-02-01", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.REGEX,
        new List<object> {"2019-.*"}, "2019-07-06", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.REGEX,
        new List<object> {"2019-.*"}, "2017-07-06", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.REGEX,
        new List<object> {"2019-.*", "(.*)-03-(.*)"}, "2017-03-06", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.STARTSWITH,
        new List<object> {"2019", "2017"}, "2017-02-01", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.STARTSWITH,
        new List<object> {"2019"}, "2017-02-01", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.ENDSWITH,
        new List<object> {"01"}, "2017-02-01", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.ENDSWITH,
        new List<object> {"03", "02", "2017"}, "2017-02-01", false);
    }

    [Test, TestCaseSource("DateTimeMatcherProvider")]
    public void DateTimeMatcher(RolloutStrategyAttributeConditional conditional, List<object> vals, string suppliedVal,
      bool matches)
    {
      var rsa = new FeatureRolloutStrategyAttribute(conditional: conditional, fieldName: "fred", 
        type: RolloutStrategyFieldType.DATETIME, values: vals.Select(v => v as object).ToList());

      ClassicAssert.AreEqual(matches, registry.FindMatcher(rsa).Match(suppliedVal, rsa));
    }

    public static IEnumerable<TestCaseData> DateTimeMatcherProvider()
    {
      // test equals
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS,
        new List<object> {"2019-01-01T01:01:01Z", "2019-02-01T01:01:01Z"},"2019-02-01T01:01:01Z", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.INCLUDES,
        new List<object> {"2019-01-01T01:01:01Z", "2019-02-01T01:01:01Z"},"2019-02-01T01:01:01Z", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS,
        new List<object> {"2019-01-01T01:01:01Z", "2019-02-01T01:01:01Z"},"2019-02-01T01:01:01Z", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EXCLUDES,
        new List<object> {"2019-01-01T01:01:01Z", "2019-02-01T01:01:01Z"},"2019-02-01T01:01:01Z", false);

      // test not equals
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EQUALS,
        new List<object> {"2019-01-01T01:01:01Z", "2019-02-01T01:01:01Z"},"2017-02-01T01:01:01Z", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.INCLUDES,
        new List<object> {"2019-01-01T01:01:01Z", "2019-02-01T01:01:01Z"},"2017-02-01T01:01:01Z", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.NOTEQUALS,
        new List<object> {"2019-01-01T01:01:01Z", "2019-02-01T01:01:01Z"},"2017-02-01T01:01:01Z", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.EXCLUDES,
        new List<object> {"2019-01-01T01:01:01Z", "2019-02-01T01:01:01Z"},"2017-02-01T01:01:01Z", true);

      // test  less & less =
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESS,
        new List<object> {"2019-01-01T01:01:01Z", "2019-02-01T01:01:01Z"},"2016-02-01T01:01:01Z", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESS,
        new List<object> {"2019-01-01T01:01:01Z", "2019-02-01T01:01:01Z"},"2020-02-01T01:01:01Z", false);

      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESSEQUALS,
        new List<object> {"2019-01-01T01:01:01Z", "2019-02-01T01:01:01Z"},"2019-02-01T01:01:01Z", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.LESSEQUALS,
        new List<object> {"2019-01-01T01:01:01Z", "2019-02-01T01:01:01Z"},"2019-02-02T01:01:01Z", false);

      // regex
      yield return new TestCaseData(RolloutStrategyAttributeConditional.REGEX,
        new List<object> {"2019-.*"}, "2019-07-06T01:01:01Z", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.REGEX,
        new List<object> {"2019-.*"}, "2016-07-06T01:01:01Z", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.REGEX,
        new List<object> {"2019-.*", "(.*)-03-(.*)"}, "2019-07-06T01:01:01Z", true);

      // starts with / ends with
      yield return new TestCaseData(RolloutStrategyAttributeConditional.STARTSWITH,
        new List<object> {"2019", "2017"}, "2017-03-06T01:01:01Z", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.STARTSWITH,
        new List<object> {"2019"}, "2017-03-06T01:01:01Z", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.ENDSWITH,
        new List<object> {":01Z"}, "2017-03-06T01:01:01Z", true);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.ENDSWITH,
        new List<object> {"03", "2017", "01:01"}, "2017-03-06T01:01:01Z", false);
      yield return new TestCaseData(RolloutStrategyAttributeConditional.ENDSWITH,
        new List<object> {"rubbish"}, "2017-03-06T01:01:01Z", false);
    }

    /*
      "2017-03-06T01:01:01Z"      | RolloutStrategyAttributeConditional.STARTS_WITH    | ["2019", "2017"]                                       | true
      "2017-03-06T01:01:01Z"      | RolloutStrategyAttributeConditional.STARTS_WITH    | ["2019"]                                               | false
      "2017-03-06T01:01:01Z"      | RolloutStrategyAttributeConditional.ENDS_WITH      | [":01Z"]                                               | true
      "2017-03-06T01:01:01Z"      | RolloutStrategyAttributeConditional.ENDS_WITH      | ["03", "2017", "01:01"]                                | false
      "2017-03-06T01:01:01Z"      | RolloutStrategyAttributeConditional.ENDS_WITH      | ["rubbish"]                                            | false
     */

  }
}
