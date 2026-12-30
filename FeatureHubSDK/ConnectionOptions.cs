using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace FeatureHubSDK
{
  /// <summary>
  /// The configuration given, in code or in environment variables, cannot be used.
  /// </summary>
  public class FeatureHubConfigurationException : Exception
  {
    public FeatureHubConfigurationException(string message) : base(message)
    {
    }

    public FeatureHubConfigurationException(string message, Exception innerException) : base(message, innerException)
    {
    }
  }

  /// <summary>
  /// How features are kept up to date.
  /// </summary>
  public enum ConnectionMode
  {
    /// <summary>
    /// FeatureHub sends changes as they happen.
    /// </summary>
    Streaming,

    /// <summary>
    /// Polls in the background, waiting the interval after each poll finishes.
    /// </summary>
    ActivePolling,

    /// <summary>
    /// Polls when a feature is used, if the features are older than the interval.
    /// </summary>
    PassivePolling
  }

  /// <summary>
  /// When to reconnect a stream that has failed: each consecutive failure waits longer, up to a maximum.
  /// </summary>
  public class ReconnectPolicy
  {
    internal static readonly TimeSpan MinDelay = TimeSpan.FromMilliseconds(100);
    internal static readonly TimeSpan MinServerRetry = TimeSpan.FromSeconds(1);

    [ThreadStatic] private static Random _random;

    /// <summary>
    /// The wait after a first network error or dropped connection. The default is 3 seconds.
    /// </summary>
    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The wait after a first error response from the server. The default is ten times InitialDelay.
    /// </summary>
    public TimeSpan? ServerErrorDelay { get; set; }

    /// <summary>
    /// The longest wait. The default is 5 minutes.
    /// </summary>
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How much longer each wait is than the last. The default is 2.
    /// </summary>
    public double BackoffMultiplier { get; set; } = 2;

    /// <summary>
    /// Up to this fraction of a wait is added to it at random, so many clients do not all reconnect together. The
    /// default is 0.5.
    /// </summary>
    public double Jitter { get; set; } = 0.5;

    /// <summary>
    /// Stop, for good, once this many reconnections in a row have failed. The default is to keep trying.
    /// </summary>
    public int? MaxAttempts { get; set; }

    /// <summary>
    /// Should this HTTP status be retried? One that is not is a permanent failure. The default is all but 4xx.
    /// </summary>
    public Func<int, bool> ShouldRetryStatus { get; set; } = status => status < 400 || status >= 500;

    internal void Validate()
    {
      if (InitialDelay < TimeSpan.Zero || ServerErrorDelay < TimeSpan.Zero || MaxDelay < TimeSpan.Zero ||
          !(BackoffMultiplier >= 1) || !(Jitter >= 0) || MaxAttempts < 0 || ShouldRetryStatus == null)
      {
        throw new FeatureHubConfigurationException(
          "The reconnect policy is invalid: delays and jitter cannot be negative, nor can the maximum attempts, and the multiplier must be at least 1.");
      }
    }

    internal TimeSpan Delay(int attempt, bool serverError, TimeSpan? serverRetry)
    {
      var first = serverError
        ? ServerErrorDelay ?? TimeSpan.FromTicks(InitialDelay.Ticks * 10)
        : serverRetry ?? InitialDelay;

      var random = _random ?? (_random = new Random(Guid.NewGuid().GetHashCode()));
      // not infinity, as 0 times that is not a number
      var growth = Math.Min(double.MaxValue, Math.Pow(BackoffMultiplier, Math.Max(0, attempt - 1)));
      var milliseconds = first.TotalMilliseconds * growth *
                         (1 + random.NextDouble() * Jitter);

      return TimeSpan.FromMilliseconds(
        Math.Max(MinDelay.TotalMilliseconds, Math.Min(milliseconds, MaxDelay.TotalMilliseconds)));
    }
  }

  /// <summary>
  /// How to talk to FeatureHub, or your own server. What is not set here comes from an environment variable, if there
  /// is one, and then a default.
  /// </summary>
  public class ConnectionOptions
  {
    /// <summary>
    /// Sent with every request, for a gateway or proxy for example. The SDK's own headers (x-featurehub,
    /// If-None-Match and Last-Event-ID) cannot be replaced.
    /// </summary>
    public IDictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();

    /// <summary>
    /// Your own client, to use a proxy for example. You dispose of it. Do not give it x-featurehub, If-None-Match or
    /// Last-Event-ID as default headers: they would be sent whenever the SDK has no value of its own to send.
    /// </summary>
    public HttpClient HttpClient { get; set; }

    /// <summary>
    /// How long a poll may take. The default is 30 seconds, or FEATUREHUB_POLLING_REQ_TIMEOUT.
    /// </summary>
    public TimeSpan? PollingRequestTimeout { get; set; }

    /// <summary>
    /// How long opening a stream may take. The default is 30 seconds, or FEATUREHUB_SSE_CONNECT_TIMEOUT.
    /// </summary>
    public TimeSpan? StreamConnectTimeout { get; set; }

    /// <summary>
    /// How long a stream may be silent before it is taken as dropped. FeatureHub can be silent for 5 minutes, so this
    /// should be longer. The default is 6 minutes, or FEATUREHUB_SSE_READ_TIMEOUT.
    /// </summary>
    public TimeSpan? StreamReadTimeout { get; set; }

    /// <summary>
    /// When to reconnect a stream. The default is a policy with any FEATUREHUB_SSE_ delays that are set.
    /// </summary>
    public ReconnectPolicy ReconnectPolicy { get; set; }

    // these throw if the environment's is not a duration
    internal TimeSpan PollingTimeout => PollingRequestTimeout ??
      EnvironmentSettings.Duration("FEATUREHUB_POLLING_REQ_TIMEOUT") ?? TimeSpan.FromSeconds(30);

    internal TimeSpan ConnectTimeout => StreamConnectTimeout ??
      EnvironmentSettings.Duration("FEATUREHUB_SSE_CONNECT_TIMEOUT") ?? TimeSpan.FromSeconds(30);

    internal TimeSpan ReadTimeout => StreamReadTimeout ??
      EnvironmentSettings.Duration("FEATUREHUB_SSE_READ_TIMEOUT") ?? TimeSpan.FromMinutes(6);

    private static readonly HashSet<string> ProtocolHeaders =
      new HashSet<string>(StringComparer.OrdinalIgnoreCase) {"x-featurehub", "if-none-match", "last-event-id"};

    /// <summary>
    /// The SDK's own headers replace an HttpClient's defaults, but nothing can stop it sending those when there are none.
    /// </summary>
    internal void CheckHttpClient()
    {
      var defaults = HttpClient?.DefaultRequestHeaders;
      if (defaults != null && ProtocolHeaders.Any(defaults.Contains))
      {
        Log.Warn(this,
          "featurehub: remove x-featurehub, If-None-Match and Last-Event-ID from your HttpClient's default headers: they are the SDK's own, and can stop features arriving");
      }
    }

    internal void AddHeaders(HttpRequestMessage request, bool protectProtocol = true)
    {
      foreach (var header in Headers ?? new Dictionary<string, string>())
      {
        if (protectProtocol && ProtocolHeaders.Contains(header.Key)) continue;

        request.Headers.Remove(header.Key);
        if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
        {
          Log.Warn(this, $"featurehub: the header {header.Key} cannot be sent");
        }
      }
    }
  }

  /// <summary>
  /// The limits on polling, which only the SDK's tests and test mode (FEATUREHUB_TEST_POLLING) lower.
  /// </summary>
  internal static class PollingLimits
  {
    public static bool TestMode = string.Equals(EnvironmentSettings.Get("FEATUREHUB_TEST_POLLING"), "true",
      StringComparison.OrdinalIgnoreCase);

    static PollingLimits()
    {
      if (TestMode)
      {
        Log.Warn(typeof(PollingLimits), "featurehub: test mode is on, and there is no minimum polling interval");
      }
    }

    public static int MinServerInterval => TestMode ? 1 : 5;

    public static void Validate(TimeSpan interval)
    {
      if (interval < TimeSpan.Zero)
      {
        throw new FeatureHubConfigurationException("The polling interval cannot be negative.");
      }

      if (interval > TimeSpan.Zero && interval < TimeSpan.FromSeconds(5) && !TestMode)
      {
        throw new FeatureHubConfigurationException(
          "The polling interval must be at least 5 seconds, or 0 to poll once.");
      }

      if (interval.TotalMilliseconds > int.MaxValue)
      {
        throw new FeatureHubConfigurationException("The polling interval is too long.");
      }
    }
  }

  internal static class EnvironmentSettings
  {
    private static readonly Regex DurationPattern =
      new Regex(@"\A(0|([0-9]+(\.[0-9]+)?)(ms|s|m|h))\z", RegexOptions.CultureInvariant);

    private static readonly Regex MultiplierPattern =
      new Regex(@"\A[0-9]+(\.[0-9]+)?\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// The variable's value, trimmed, or null if it is not set or empty.
    /// </summary>
    public static string Get(string name)
    {
      var value = Environment.GetEnvironmentVariable(name)?.Trim();
      return string.IsNullOrEmpty(value) ? null : value;
    }

    public static TimeSpan? ParseDuration(string value)
    {
      var match = DurationPattern.Match(value.Trim());
      if (!match.Success) return null;
      if (!match.Groups[2].Success) return TimeSpan.Zero;

      var number = double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
      var unit = match.Groups[4].Value;
      var milliseconds = number * (unit == "ms" ? 1 : unit == "s" ? 1000 : unit == "m" ? 60000 : 3600000);

      // longer than a timer can wait
      return milliseconds > int.MaxValue ? (TimeSpan?) null : TimeSpan.FromMilliseconds(milliseconds);
    }

    public static TimeSpan? Duration(string name)
    {
      var value = Get(name);
      return value == null
        ? (TimeSpan?) null
        : ParseDuration(value) ?? throw new FeatureHubConfigurationException(
          $"{name} is `{value}`, which is not a duration such as 30s, 500ms or 5m.");
    }

    public static ReconnectPolicy ReconnectPolicy()
    {
      var policy = new ReconnectPolicy();

      if (Duration("FEATUREHUB_SSE_INITIAL_RETRY_DELAY") is TimeSpan initial) policy.InitialDelay = initial;
      else if (Get("FEATUREHUB_DELAY_RETRY_MS") is string legacy &&
               int.TryParse(legacy, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds))
      {
        Deprecated("FEATUREHUB_DELAY_RETRY_MS", "FEATUREHUB_SSE_INITIAL_RETRY_DELAY");
        policy.InitialDelay = TimeSpan.FromMilliseconds(milliseconds);
      }

      if (Duration("FEATUREHUB_SSE_MAX_RETRY_DELAY") is TimeSpan max) policy.MaxDelay = max;

      if (Get("FEATUREHUB_SSE_BACKOFF_MULTIPLIER") is string multiplier)
      {
        policy.BackoffMultiplier = MultiplierPattern.IsMatch(multiplier) &&
                                   double.TryParse(multiplier, NumberStyles.Float, CultureInfo.InvariantCulture,
                                     out var number) && number >= 1
          ? number
          : throw new FeatureHubConfigurationException(
            $"FEATUREHUB_SSE_BACKOFF_MULTIPLIER is `{multiplier}`, which is not a number of at least 1.");
      }

      if (Get("FEATUREHUB_BACKOFF_RESET_THRESHOLD") != null)
      {
        Log.Warn(typeof(EnvironmentSettings),
          "featurehub: FEATUREHUB_BACKOFF_RESET_THRESHOLD is no longer used: the wait to reconnect is reset once FeatureHub has sent something on a connection");
      }

      return policy;
    }

    public static void Deprecated(string name, string replacement) =>
      Log.Warn(typeof(EnvironmentSettings), $"featurehub: {name} is deprecated, use {replacement}");
  }
}
