using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FeatureHubSDK
{
  public enum FeatureUpdateOutcome
  {
    /// <summary>
    /// Accepted. It reaches clients, this one included, a little later.
    /// </summary>
    Applied,

    /// <summary>
    /// The feature is already like that.
    /// </summary>
    Unchanged,

    /// <summary>
    /// There was nothing to change, or the value is not one the feature can have.
    /// </summary>
    Invalid,

    /// <summary>
    /// The API key's service account does not have the permission this needs.
    /// </summary>
    Forbidden,

    /// <summary>
    /// The API key, environment or feature does not exist.
    /// </summary>
    NotFound,

    /// <summary>
    /// The feature is locked and this does not unlock it, or this clears a flag's value.
    /// </summary>
    NotPossible,

    /// <summary>
    /// FeatureHub is not accepting updates for now.
    /// </summary>
    Unavailable,

    Failed
  }

  public sealed class FeatureUpdateResult
  {
    public FeatureUpdateOutcome Outcome { get; }

    /// <summary>
    /// The HTTP status, or null if there was no answer.
    /// </summary>
    public int? Status { get; }

    /// <summary>
    /// When Unavailable, how long to wait before trying again, if FeatureHub said.
    /// </summary>
    public TimeSpan? RetryAfter { get; }

    public bool Success => Outcome == FeatureUpdateOutcome.Applied || Outcome == FeatureUpdateOutcome.Unchanged;

    internal FeatureUpdateResult(FeatureUpdateOutcome outcome, int? status, TimeSpan? retryAfter = null)
    {
      Outcome = outcome;
      Status = status;
      RetryAfter = retryAfter;
    }
  }

  /// <summary>
  /// Changes features' values and locks in an environment, for tests and test tools. The API key's service account
  /// needs permission to change values, lock and unlock.
  /// </summary>
  public sealed class FeatureHubFeatureUpdater
  {
    private readonly EdgeHost _host;
    private readonly string _apiKey;
    private readonly ConnectionOptions _options;
    private readonly TimeSpan _timeout;

    public FeatureHubFeatureUpdater(EdgeFeatureHubConfig config, TimeSpan? timeout = null) : this(
      config.Host ?? throw new FeatureHubConfigurationException("Updating features needs a connection to FeatureHub."),
      config.SdkKeys[0], config.Options, timeout)
    {
    }

    /// <param name="timeout">3 seconds if not given</param>
    public FeatureHubFeatureUpdater(string edgeUrl, string apiKey, ConnectionOptions options = null,
      TimeSpan? timeout = null) : this(new EdgeHost(edgeUrl), apiKey, options, timeout)
    {
    }

    private FeatureHubFeatureUpdater(EdgeHost host, string apiKey, ConnectionOptions options, TimeSpan? timeout)
    {
      _host = host;
      _apiKey = apiKey;
      _options = options ?? new ConnectionOptions();
      _timeout = timeout ?? TimeSpan.FromSeconds(3);
    }

    /// <summary>
    /// Changes a feature's value, and perhaps its lock. A locked feature's value can only be changed by unlocking it at
    /// the same time.
    /// </summary>
    /// <param name="value">a boolean, number or string. For a JSON feature its JSON text, or an object to write as
    /// JSON</param>
    /// <param name="lockFeature">true to lock, false to unlock, null to leave it</param>
    public Task<FeatureUpdateResult> SetValue(string key, object value, bool? lockFeature = null)
    {
      if (value == null) throw new ArgumentNullException(nameof(value), "Use ClearValue.");

      return Update(key, new JObject
      {
        ["value"] = value is string || value is bool || JsConvert.IsNumber(value)
          ? new JValue(value)
          : JsConvert.IsPrimitive(value) ? JsConvert.ToWire(value) : JsonConvert.SerializeObject(value)
      }, lockFeature);
    }

    /// <summary>
    /// Leaves a feature with no value. A flag always has one, so cannot be cleared.
    /// </summary>
    public Task<FeatureUpdateResult> ClearValue(string key, bool? lockFeature = null) =>
      Update(key, new JObject {["updateValue"] = true}, lockFeature);

    public Task<FeatureUpdateResult> Lock(string key) => Update(key, new JObject(), true);

    public Task<FeatureUpdateResult> Unlock(string key) => Update(key, new JObject(), false);

    private async Task<FeatureUpdateResult> Update(string key, JObject body, bool? lockFeature)
    {
      if (string.IsNullOrEmpty(key)) throw new ArgumentException("A feature key is needed.", nameof(key));
      if (lockFeature != null) body["lock"] = lockFeature.Value;

      try
      {
        using (var cancel = new CancellationTokenSource(_timeout))
        using (var request = SdkHttp.Request(HttpMethod.Put, _host.UpdateUrl(_apiKey, key)))
        {
          _options.AddHeaders(request);
          request.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
          using (var response = await (_options.HttpClient ?? SdkHttp.Polling).SendAsync(request, cancel.Token)
                   .ConfigureAwait(false))
          {
            var status = (int) response.StatusCode;
            return new FeatureUpdateResult(OutcomeOf(status), status, status == 503 ? RetryAfter(response) : null);
          }
        }
      }
      catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException)
      {
        Log.Warn(this, $"featurehub: the update to {FeatureStateJson.Named(key)} failed: {SdkHttp.Describe(e)}");
        return new FeatureUpdateResult(FeatureUpdateOutcome.Failed, null);
      }
    }

    private static FeatureUpdateOutcome OutcomeOf(int status)
    {
      switch (status)
      {
        case 200:
        case 201: return FeatureUpdateOutcome.Applied;
        case 202: return FeatureUpdateOutcome.Unchanged;
        case 400: return FeatureUpdateOutcome.Invalid;
        case 403: return FeatureUpdateOutcome.Forbidden;
        case 404: return FeatureUpdateOutcome.NotFound;
        case 412: return FeatureUpdateOutcome.NotPossible;
        case 503: return FeatureUpdateOutcome.Unavailable;
        default: return FeatureUpdateOutcome.Failed;
      }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
      var after = response.Headers.RetryAfter;
      var delay = after?.Delta ?? after?.Date - DateTimeOffset.UtcNow;
      return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }
  }
}
