using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using FeatureHubSDK;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace TodoServerTests
{
  /// <summary>
  /// Changes features in FeatureHub with this SDK's updater, watches for the changes with this SDK's client, and calls
  /// a todo server, in any language (featurehub-sdk-docs specs/todo-server-tests.yaml harness).
  /// </summary>
  internal sealed class Harness
  {
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http = new HttpClient {Timeout = TimeSpan.FromSeconds(10)};
    private readonly string _server;
    private readonly EdgeFeatureHubConfig _config;
    private readonly TimeSpan _awaitTimeout;

    public FeatureHubFeatureUpdater Updater { get; }

    private static string Variable(string name)
    {
      var value = Environment.GetEnvironmentVariable(name)?.Trim();
      return string.IsNullOrEmpty(value) ? null : value;
    }

    private Harness(string server, string edgeUrl, string apiKey)
    {
      _server = server.TrimEnd('/');
      Updater = new FeatureHubFeatureUpdater(edgeUrl, apiKey, timeout: TimeSpan.FromSeconds(10));

      // set when the todo server polls: we then poll at the same interval, which the SDK reads for itself
      var polling = Variable("FEATUREHUB_CONNECT_INTERVAL") != null;
      var snapshotUrl = Variable("FEATUREHUB_SNAPSHOT_URL");

      if (snapshotUrl != null)
      {
        _config = EdgeFeatureHubConfig.ForFeaturesUrl(snapshotUrl)
          .UseActivePolling(polling ? (TimeSpan?) null : MinInterval);
      }
      else
      {
        _config = new EdgeFeatureHubConfig(edgeUrl, apiKey);
        if (polling) _config.UseActivePolling();
        else _config.UseStreaming();
      }

      var interval = (_config.EdgeService as PollingEdgeService)?.TimeoutSeconds;
      _awaitTimeout = TimeSpan.FromSeconds(interval == null ? 7
        : snapshotUrl == null ? interval.Value + 4
        : interval.Value * 2 + 4);
    }

    /// <summary>
    /// Connects, or ignores the tests if there is nothing to test. If APP_SERVER_URL is set there should be, so
    /// anything missing is a failure.
    /// </summary>
    public static async Task<Harness> Start()
    {
      var server = Variable("APP_SERVER_URL");
      var edgeUrl = Variable("FEATUREHUB_EDGE_URL");
      var apiKey = Variable("FEATUREHUB_CLIENT_API_KEY");
      if (edgeUrl == null || apiKey == null)
      {
        const string missing = "Set FEATUREHUB_EDGE_URL and FEATUREHUB_CLIENT_API_KEY to run the todo server tests.";
        if (server == null) Assert.Ignore(missing);
        Assert.Fail(missing);
      }

      FeatureLogging.WarnLogger += (sender, message) => TestContext.Progress.WriteLine(message);
      FeatureLogging.ErrorLogger += (sender, message) => TestContext.Progress.WriteLine(message);

      var harness = new Harness(server ?? "http://localhost:8099", edgeUrl, apiKey);
      await Until(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(1), harness.TodoServerIsReady,
        () => $"the todo server at {harness._server} is not ready");
      await harness._config.Init().WaitAsync(TimeSpan.FromSeconds(30));
      Assert.That(harness._config.Readyness, Is.EqualTo(Readyness.Ready), "the harness has no features");
      return harness;
    }

    public Task Stop()
    {
      _http.Dispose();
      return _config.Close();
    }

    private async Task<bool> TodoServerIsReady()
    {
      try
      {
        using var response = await _http.GetAsync(_server + "/health/readiness");
        return response.IsSuccessStatusCode;
      }
      catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException)
      {
        return false;
      }
    }

    private static async Task Until(TimeSpan timeout, TimeSpan wait, Func<Task<bool>> done, Func<string> failure)
    {
      var deadline = DateTime.UtcNow + timeout;
      while (!await done())
      {
        if (DateTime.UtcNow > deadline) Assert.Fail($"{failure()} after {timeout.TotalSeconds}s");
        await Task.Delay(wait);
      }
    }

    #region features

    /// <summary>
    /// Sets a feature's value, or with null leaves it not set, unlocked, and waits for that to arrive.
    /// </summary>
    public async Task Set(string key, object value)
    {
      var result = value == null ? await Updater.ClearValue(key, false) : await Updater.SetValue(key, value, false);
      Assert.That(result.Success, $"setting {key} to {value ?? "not set"}: {result.Outcome} {result.Status}");
      await Await(key, value, false);
    }

    public async Task Lock(string key, object value)
    {
      async Task Send()
      {
        var result = await Updater.Lock(key);
        Assert.That(result.Success, $"locking {key}: {result.Outcome} {result.Status}");
      }

      await Send();
      await Await(key, value, true, Send);
    }

    private async Task Await(string key, object value, bool locked, Func<Task> resend = null)
    {
      var reads = 0;
      await Until(_awaitTimeout, TimeSpan.FromMilliseconds(500), async () =>
      {
        if (Holds(key, value, locked)) return true;

        // concurrent updates can be lost
        if (resend != null && ++reads % 3 == 0) await resend();
        return false;
      }, () => $"{key} is not {(locked ? "locked" : "unlocked")} and {value ?? "not set"}, but {_config.Repository.GetFeature(key).Value ?? "not set"}");
    }

    public bool Holds(string key, object value, bool locked)
    {
      var feature = _config.Repository.GetFeature(key);
      return feature.Exists && feature.IsLocked == locked && value switch
      {
        null => !feature.IsSet,
        bool flag => feature.BooleanValue == flag,
        double number => feature.NumberValue == number,
        string text when feature.JsonValue != null => JToken.DeepEquals(JToken.Parse(feature.JsonValue), JToken.Parse(text)),
        string text => feature.StringValue == text,
        _ => throw new ArgumentException($"{value} is not a feature's value")
      };
    }

    #endregion

    #region the todo server

    private async Task<string> Call(HttpMethod method, string user, JObject body = null)
    {
      using var request = new HttpRequestMessage(method, $"{_server}/todo/{Uri.EscapeDataString(user)}");
      if (body != null) request.Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json");
      using var response = await _http.SendAsync(request);
      Assert.That(response.IsSuccessStatusCode, $"{method} {request.RequestUri}: {(int) response.StatusCode}");
      return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// Gives the user a list of just this todo.
    /// </summary>
    public async Task Add(string user, string title)
    {
      await Call(HttpMethod.Delete, user);
      await Call(HttpMethod.Post, user, new JObject {["id"] = "1", ["title"] = title, ["resolved"] = false});
    }

    public async Task ListContains(string user, string title)
    {
      var titles = new List<string>();
      await Until(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(1), async () =>
      {
        titles = JArray.Parse(await Call(HttpMethod.Get, user)).Select(todo => (string) todo["title"]).ToList();
        return titles.Contains(title);
      }, () => $"the list should contain `{title}`, but has `{string.Join("`, `", titles)}`");
    }

    #endregion
  }
}
