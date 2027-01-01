using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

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

    /// <summary>
    /// For messages: only the server and port. The rest can hold a password or a token, and if it is not a URL we can
    /// connect to then so can any of it.
    /// </summary>
    public string ForMessages
    {
      get
      {
        try
        {
          var uri = Parse(Base);
          if (uri.Scheme == "http" || uri.Scheme == "https") return uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        }
        catch (UriFormatException)
        {
        }

        return "FeatureHub, whose URL is not valid";
      }
    }

    // up to the host name, with what a mistyped URL can have before it
    private static readonly Regex HostName = new Regex(
      @"^\s*(?:[A-Za-z][A-Za-z0-9+.\-]*:(?=[/\\]))?[/\\]*(?:[^/\\?#]*@)?(?<name>[^/\\?#]*)", RegexOptions.CultureInvariant);

    /// <summary>
    /// A host name with a % in it is most likely a password, and Uri would decode it. An IPv6 address can have one.
    /// </summary>
    /// <exception cref="UriFormatException">it is not a URL. The message has none of it</exception>
    public static Uri Parse(string url)
    {
      var name = HostName.Match(url).Groups["name"].Value;
      if (name.Contains("%") && !name.StartsWith("[", StringComparison.Ordinal))
      {
        throw new UriFormatException("the URL's host name is not valid");
      }

      return new UriBuilder(url).Uri;
    }

    public EdgeHost(string host)
    {
      var (path, query) = Split(host);
      path = path.TrimEnd('/');
      // http://features is a server with that name
      Base = path.EndsWith("/features", StringComparison.Ordinal) && !path.EndsWith("://features", StringComparison.Ordinal)
        ? path.Substring(0, path.Length - "/features".Length).TrimEnd('/')
        : path;
      _query = query.Where(p => !OwnParameters.Contains(NameOf(p))).ToList();
    }

    /// <summary>
    /// The host the application gave. Its EdgeUrl is already shortened, which must not be done twice.
    /// </summary>
    public static EdgeHost Of(IFeatureHubConfig config) =>
      (config as EdgeFeatureHubConfig)?.Host ?? new EdgeHost(config.EdgeUrl);

    /// <summary>
    /// What is before a URL's query, and the parts of the query that are not empty, with what a query cannot have
    /// encoded. A fragment is dropped.
    /// </summary>
    public static (string, IEnumerable<string>) Split(string url)
    {
      url = url.Split('#')[0];
      var at = url.IndexOf('?');
      return at < 0
        ? (url, Enumerable.Empty<string>())
        : (url.Substring(0, at), QueryEncoding.Correct(url.Substring(at + 1)).Split('&').Where(p => p != ""));
    }

    public static string NameOf(string parameter) => Uri.UnescapeDataString(parameter.Split('=')[0].Replace('+', ' '));

    public override string ToString() => WithQuery(Base, Enumerable.Empty<string>());

    public string FeatureUrl(string apiKey) => WithQuery($"{Base}/features/{apiKey}", Enumerable.Empty<string>());

    public string StreamUrl(string apiKey, string header) => WithQuery($"{Base}/features/{apiKey}",
      new[] {"contextSha=" + ContextHeader.ContextSha(header), SdkVersion});

    public string PollUrl(IEnumerable<string> apiKeys, string header) => WithQuery($"{Base}/features",
      apiKeys.Select(k => "apiKey=" + QueryEncoding.Encode(k))
        .Concat(new[] {"contextSha=" + ContextHeader.ContextSha(header), SdkVersion}));

    public string UpdateUrl(string apiKey, string featureKey) => WithQuery(
      $"{Base}/features/{apiKey}/{ContextHeader.EncodeUriComponent(featureKey)}", Enumerable.Empty<string>());

    private string WithQuery(string url, IEnumerable<string> parameters)
    {
      var query = string.Join("&", _query.Concat(parameters));
      return query == "" ? url : url + "?" + query;
    }
  }

  /// <summary>
  /// What goes in a query, exactly as every SDK sends it (featurehub-protocol.yaml request_url).
  /// </summary>
  internal static class QueryEncoding
  {
    private static readonly Regex Removed = new Regex("[\t\r\n]+", RegexOptions.CultureInvariant);
    private static readonly Regex Invalid = new Regex(
      @"(?:[^A-Za-z0-9\-._~!$()*+,;=:@/?&%]|%(?![0-9A-Fa-f]{2}))+", RegexOptions.CultureInvariant);

    /// <summary>
    /// A name or value of the SDK's own.
    /// </summary>
    public static string Encode(string value) => ContextHeader.EncodeUriComponent(value).Replace("'", "%27");

    /// <summary>
    /// A query the application gave: only what a query cannot have is changed. Doing it again changes nothing.
    /// </summary>
    public static string Correct(string query) => Invalid.Replace(Removed.Replace(query, ""),
      m => Encode(m.Value));
  }

  /// <summary>
  /// The server answered, but not with something that can be used. Its message is the SDK's own.
  /// </summary>
  internal sealed class UnusableAnswerException : Exception
  {
    public UnusableAnswerException(string message, Exception cause = null) : base(message, cause)
    {
    }
  }

  internal static class SdkHttp
  {
    private static readonly Lazy<HttpClient> PollingClient = new Lazy<HttpClient>(() => Create(
      new HttpClientHandler {AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate}));

    /// <summary>
    /// What went wrong with a request. HTTP clients can put the URL in their messages, and it can hold an API key, the
    /// user's context and tokens, so only the kinds of error are given.
    /// </summary>
    public static string Describe(Exception error)
    {
      if (error is UnusableAnswerException) return error.Message;

      var kinds = new List<string>();
      for (var e = error; e != null; e = e.InnerException)
      {
        kinds.Add(e is SocketException socket ? $"{e.GetType().Name} {socket.SocketErrorCode}" : e.GetType().Name);
      }

      return string.Join(", ", kinds);
    }

    // a redirect is not a valid answer to a request for a stream
    private static readonly Lazy<HttpClient> StreamingClient =
      new Lazy<HttpClient>(() => Create(new HttpClientHandler {AllowAutoRedirect = false}));

    /// <summary>
    /// Makes a request, until it is cancelled. The HttpClient can be the application's own. That may ignore being cancelled, so
    /// the request is abandoned, and it may wait for a flag as it is told, so nothing waits for that.
    /// </summary>
    /// <param name="unwanted">disposes of an answer that comes after that</param>
    public static async Task<T> Send<T>(Func<CancellationToken, Task<T>> send, CancellationToken cancel, Action<T> unwanted)
    {
      cancel.ThrowIfCancellationRequested();
      var client = new CancellationTokenSource(); // not disposed of, as it can still be telling the client
      var abandoned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      using (cancel.Register(() =>
      {
        abandoned.TrySetResult(true);
        Task.Run(() => Cancel(client));
      }))
      {
        var sent = Task.Run(() => send(client.Token)); // it may not even return until there is an answer
        if (await Task.WhenAny(sent, abandoned.Task).ConfigureAwait(false) == sent) return await sent.ConfigureAwait(false);

        _ = sent.ContinueWith(t =>
        {
          if (t.Status == TaskStatus.RanToCompletion) unwanted(t.Result);
          else _ = t.Exception; // nobody is left to tell
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        throw new OperationCanceledException(cancel);
      }
    }

    private static void Cancel(CancellationTokenSource client)
    {
      try
      {
        client.Cancel();
      }
      catch (Exception e)
      {
        Log.Warn(typeof(SdkHttp), $"featurehub: the HttpClient failed as a request was cancelled: {Describe(e)}");
      }
    }

    public static HttpClient Polling => PollingClient.Value;
    public static HttpClient Streaming => StreamingClient.Value;

    // every request has a timeout of its own
    private static HttpClient Create(HttpMessageHandler handler) =>
      new HttpClient(handler) {Timeout = Timeout.InfiniteTimeSpan};

    public static HttpRequestMessage Request(HttpMethod method, string url) =>
      new HttpRequestMessage(method, AsWritten(url));

    private static readonly Regex Absolute =
      new Regex(@"^[Hh][Tt][Tt][Pp][Ss]?://[^/?#\\]+(?<path>/[^?#]*)?(?<query>\?[^#]*)?", RegexOptions.CultureInvariant);

    /// <summary>
    /// Uri rewrites some of a URL, such as %7E as ~, but a cache keys on it as it was given. So this only encodes what a
    /// URL cannot have. Before .NET 6 the rewriting cannot be avoided.
    /// </summary>
    internal static Uri AsWritten(string url)
    {
      var uri = EdgeHost.Parse(url);
      var written = Absolute.Match(url.Trim());
      if (!written.Success) return uri;

      var path = written.Groups["path"].Value;
      // Uri also resolves /../, which has to stay so
      path = path == "" || path.Split('/').Any(IsDots)
        ? uri.AbsolutePath
        : InvalidInPath.Replace(path, m => ContextHeader.EncodeUriComponent(m.Value));
      var target = path + QueryEncoding.Correct(written.Groups["query"].Value);
      if (uri.PathAndQuery == target) return uri;

      var corrected = uri.GetLeftPart(UriPartial.Authority) + target;
      return VerbatimUri.Value?.Invoke(corrected) ?? new Uri(corrected);
    }

    private static bool IsDots(string segment)
    {
      var name = Uri.UnescapeDataString(segment);
      return name == "." || name == "..";
    }

    private static readonly Regex InvalidInPath =
      new Regex("[^!-~]+|[\"<>]|%(?![0-9A-Fa-f]{2})", RegexOptions.CultureInvariant);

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
