using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;

namespace FeatureHubSDK
{
  /// <summary>
  /// FeatureHub's URLs. A cache in front of it keys on them, so every SDK writes them in exactly the same way.
  /// </summary>
  internal sealed class EdgeHost
  {
    /// <summary>
    /// The protocol generation this SDK implements (featurehub-protocol.yaml sdk_version). It is not a release.
    /// </summary>
    private const string SdkVersion = "sdk_version=2";

    private static readonly HashSet<string> OwnParameters =
      new HashSet<string> {"apiKey", "contextSha", "sdk_version", "xfeaturehub"};

    /// <summary>
    /// Without a trailing slash, /features or a query.
    /// </summary>
    public string Base { get; }
    private readonly List<string> _query;

    public EdgeHost(string host)
    {
      var at = host.IndexOf('?');
      var path = (at < 0 ? host : host.Substring(0, at)).TrimEnd('/');
      Base = path.EndsWith("/features") ? path.Substring(0, path.Length - "/features".Length) : path;
      _query = at < 0
        ? new List<string>()
        : host.Substring(at + 1).Split('&').Where(p => p != "" && !OwnParameters.Contains(NameOf(p))).ToList();
    }

    public static string NameOf(string parameter) => Uri.UnescapeDataString(parameter.Split('=')[0].Replace('+', ' '));

    public override string ToString() => WithQuery(Base, Enumerable.Empty<string>());

    public string FeatureUrl(string apiKey) => WithQuery($"{Base}/features/{apiKey}", Enumerable.Empty<string>());

    public string StreamUrl(string apiKey, string header) => WithQuery($"{Base}/features/{apiKey}",
      new[] {"contextSha=" + ContextHeader.ContextSha(header), SdkVersion});

    public string PollUrl(IEnumerable<string> apiKeys, string header) => WithQuery($"{Base}/features",
      apiKeys.Select(k => "apiKey=" + ContextHeader.EncodeUriComponent(k))
        .Concat(new[] {"contextSha=" + ContextHeader.ContextSha(header), SdkVersion}));

    public string UpdateUrl(string apiKey, string featureKey) => WithQuery(
      $"{Base}/features/{apiKey}/{ContextHeader.EncodeUriComponent(featureKey)}", Enumerable.Empty<string>());

    private string WithQuery(string url, IEnumerable<string> parameters)
    {
      var query = string.Join("&", _query.Concat(parameters));
      return query == "" ? url : url + "?" + query;
    }
  }

  internal static class SdkHttp
  {
    private static readonly Lazy<HttpClient> PollingClient = new Lazy<HttpClient>(() => Create(
      new HttpClientHandler {AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate}));

    // a redirect is not a valid answer to a request for a stream
    private static readonly Lazy<HttpClient> StreamingClient =
      new Lazy<HttpClient>(() => Create(new HttpClientHandler {AllowAutoRedirect = false}));

    public static HttpClient Polling => PollingClient.Value;
    public static HttpClient Streaming => StreamingClient.Value;

    // every request has a timeout of its own
    private static HttpClient Create(HttpMessageHandler handler) =>
      new HttpClient(handler) {Timeout = Timeout.InfiniteTimeSpan};

    public static HttpRequestMessage Request(HttpMethod method, string url) =>
      new HttpRequestMessage(method, AsWritten(url));

    // everything from the host on, if it is already valid: it needs no encoding, and has no fragment
    private static readonly Regex Written = new Regex(
      @"^[Hh][Tt][Tt][Pp][Ss]?://[^/?#]+(?<target>/(?:[A-Za-z0-9\-._~!$&'()*+,;=:@/?]|%[0-9A-Fa-f]{2})*)\z",
      RegexOptions.CultureInvariant);

    /// <summary>
    /// Uri decodes some of what need not have been encoded, such as %7E, but a cache keys on the URL as it was given.
    /// Before .NET 6 that cannot be avoided.
    /// </summary>
    internal static Uri AsWritten(string url)
    {
      var uri = new UriBuilder(url).Uri;
      var written = Written.Match(url);
      if (!written.Success) return uri;

      var target = written.Groups["target"].Value;
      // it also resolves /../, which has to stay so
      if (uri.PathAndQuery == target || target.Split('?')[0].Split('/').Any(IsDots)) return uri;

      return VerbatimUri.Value?.Invoke(uri.GetLeftPart(UriPartial.Authority) + target) ?? uri;
    }

    private static bool IsDots(string segment)
    {
      var name = Uri.UnescapeDataString(segment);
      return name == "." || name == "..";
    }

    // new Uri(url, new UriCreationOptions {DangerousDisablePathAndQueryCanonicalization = true}), or null without it
    private static readonly Lazy<Func<string, Uri>> VerbatimUri = new Lazy<Func<string, Uri>>(() =>
    {
      var type = typeof(Uri).Assembly.GetType("System.UriCreationOptions");
      var verbatim = type?.GetProperty("DangerousDisablePathAndQueryCanonicalization");
      var constructor = type == null ? null : typeof(Uri).GetConstructor(new[] {typeof(string), type.MakeByRefType()});
      if (verbatim == null || constructor == null) return null;

      var options = Activator.CreateInstance(type);
      verbatim.SetValue(options, true);
      return url => (Uri) constructor.Invoke(new[] {url, options});
    });
  }
}
