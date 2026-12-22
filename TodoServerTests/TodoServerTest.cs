using System.Threading.Tasks;
using FeatureHubSDK;
using NUnit.Framework;

namespace TodoServerTests
{
  /// <summary>
  /// The scenarios of featurehub-sdk-docs specs/todo-server-tests.yaml. See the README for how to run them. They share
  /// an environment, so run one at a time.
  /// </summary>
  [NonParallelizable]
  public class TodoServerTest
  {
    private const string Uppercase = "FEATURE_TITLE_TO_UPPERCASE";
    private const string String = "FEATURE_STRING";
    private const string Number = "FEATURE_NUMBER";
    private const string Json = "FEATURE_JSON";

    private Harness _harness;

    [OneTimeSetUp]
    public async Task Start() => _harness = await Harness.Start();

    [OneTimeTearDown]
    public async Task Stop()
    {
      if (_harness != null) await _harness.Stop();
    }

    [Category("todo-api")]
    [TestCase(Uppercase, true, "Buy eggs", "BUY EGGS", TestName = "boolean-on")]
    [TestCase(Uppercase, false, "Buy eggs", "Buy eggs", TestName = "boolean-off")]
    [TestCase(String, "milk", "buy", "buy milk", TestName = "string-milk")]
    [TestCase(String, "bread", "buy", "buy bread", TestName = "string-bread")]
    [TestCase(String, "foo bar baz", "buy", "buy foo bar baz", TestName = "string-multiple-words")]
    [TestCase(String, "", "buy", "buy ", TestName = "string-empty")]
    [TestCase(String, null, "buy", "buy", TestName = "string-not-set")]
    [TestCase(Number, 1d, "pay", "pay 1", TestName = "number-one")]
    [TestCase(Number, 507598.258978, "pay", "pay 507598.258978", TestName = "number-decimal")]
    [TestCase(Number, 0d, "pay", "pay 0", TestName = "number-zero")]
    [TestCase(Number, -16746.43, "pay", "pay -16746.43", TestName = "number-negative")]
    [TestCase(Number, null, "pay", "pay", TestName = "number-not-set")]
    [TestCase(Json, "{\"foo\":\"bar\"}", "find", "find bar", TestName = "json-bar")]
    [TestCase(Json, "{\"foo\":\"baz\"}", "find", "find baz", TestName = "json-baz")]
    [TestCase(Json, null, "find", "find", TestName = "json-not-set")]
    public async Task TheTodoServerUsesTheFeature(string key, object value, string title, string expected)
    {
      const string user = "lingling";
      var turnsItOn = Equals(value, true);
      if (!turnsItOn) await _harness.Set(Uppercase, false);

      try
      {
        await _harness.Set(key, value);
        await _harness.Add(user, title);
        await _harness.ListContains(user, expected);
      }
      finally
      {
        if (turnsItOn) await _harness.Set(Uppercase, false);
      }
    }

    [Category("featurehub-only")]
    [TestCase(Uppercase, true, false, TestName = "boolean-lock")]
    [TestCase(Number, 26d, 35d, TestName = "number-lock")]
    [TestCase(String, "ugg-boots", "run", TestName = "string-lock")]
    public async Task ALockedFeatureCannotBeChanged(string key, object value, object other)
    {
      await _harness.Set(Uppercase, false);
      try
      {
        await _harness.Set(key, value);
        await _harness.Lock(key, value);

        var result = await _harness.Updater.SetValue(key, other);
        Assert.That(result.Outcome, Is.EqualTo(FeatureUpdateOutcome.NotPossible));
        Assert.That(_harness.Holds(key, value, true), $"{key} should still be locked and {value}");
      }
      finally
      {
        await _harness.Set(key, key == Uppercase ? false : value);
      }
    }

    [Category("featurehub-only")]
    [TestCase(Uppercase, TestName = "boolean-rejects-string")]
    [TestCase(Number, TestName = "number-rejects-string")]
    [TestCase(Json, TestName = "json-rejects-non-json")]
    public async Task AValueOfTheWrongTypeIsRejected(string key)
    {
      await _harness.Set(Uppercase, false);
      var result = await _harness.Updater.SetValue(key, "foo", false);
      Assert.That(result.Outcome, Is.EqualTo(FeatureUpdateOutcome.Invalid));
    }
  }
}
