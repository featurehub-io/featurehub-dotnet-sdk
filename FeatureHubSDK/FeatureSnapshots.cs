using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using IO.FeatureHub.SSE.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FeatureHubSDK
{
  /// <summary>
  /// There are no features to serve yet: answer 503.
  /// </summary>
  public class FeaturesNotReadyException : Exception
  {
    public FeaturesNotReadyException() : base("There are no features yet.")
    {
    }
  }

  /// <summary>
  /// The features for one request.
  /// </summary>
  public sealed class FeatureSnapshot
  {
    public string Sha { get; }
    public string ETag => $"\"{Sha}\"";
    public IReadOnlyList<FeatureState> Features { get; }
    private readonly bool _strategies;

    internal FeatureSnapshot(string sha, IReadOnlyList<FeatureState> features, bool strategies)
    {
      Sha = sha;
      Features = features;
      _strategies = strategies;
    }

    /// <summary>
    /// The body to answer with.
    /// </summary>
    public string ToJson() => new JObject
    {
      ["sha"] = Sha, ["features"] = new JArray(Features.Select(f => FeatureStateJson.Write(f, _strategies)))
    }.ToString(Formatting.None);
  }

  /// <summary>
  /// An HTTP response, to write with whatever web framework you use.
  /// </summary>
  public sealed class SnapshotResponse
  {
    public int Status { get; }
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>
    /// Null if there is none.
    /// </summary>
    public string Body { get; }

    internal SnapshotResponse(int status, Dictionary<string, string> headers, string body)
    {
      Status = status;
      Headers = headers;
      Body = body;
    }
  }

  /// <summary>
  /// Serves this server's features to its own clients (EdgeFeatureHubConfig.ForFeaturesUrl, or any other FeatureHub
  /// SDK's), so they need no connection to FeatureHub.
  /// </summary>
  public sealed class FeatureSnapshots
  {
    private readonly FeatureHubRepository _repository;
    private readonly bool _includeStrategies;

    /// <param name="config">it must have a client evaluated API key (one with a *), or features are only those of this
    /// server's own context</param>
    /// <param name="includeStrategies">what Handle answers a request with no context. If false, features evaluated for
    /// an empty context. If true, the features with all their rollout strategies, which clients that evaluate for
    /// themselves need. Only do this for clients you trust with every strategy and its values</param>
    public FeatureSnapshots(EdgeFeatureHubConfig config, bool includeStrategies = false)
    {
      if (config.ServerEvaluation)
      {
        throw new FeatureHubConfigurationException(
          "Serving features needs a client evaluated API key (one with a *), or every client gets the values of this server's own context.");
      }

      _repository = config.OwnRepository;
      _includeStrategies = includeStrategies;
    }

    /// <summary>
    /// The features for a context. Local overrides are not used.
    /// </summary>
    /// <param name="context">as OpenFeature has it. Null or empty is no context</param>
    /// <param name="includeStrategies">with no context, give the features with their rollout strategies rather than
    /// evaluated for an empty context</param>
    /// <exception cref="InvalidContextException">answer 400</exception>
    /// <exception cref="FeaturesNotReadyException">answer 503</exception>
    public FeatureSnapshot Snapshot(IEnumerable<KeyValuePair<string, object>> context = null,
      bool includeStrategies = false) => Take(EvaluationAttributes.FromMap(context), includeStrategies, null);

    private FeatureSnapshot Take(EvaluationAttributes context, bool includeStrategies, string ifNoneMatch)
    {
      if (!_repository.HasFeatures) throw new FeaturesNotReadyException();

      var asDelivered = includeStrategies && context.Header == "";
      var held = _repository.HeldFeatures();
      var sha = ContextHeader.Sha256Hex(FeaturesSha.Input(held) + "|sendContext=" + (asDelivered ? "false" : "true") +
                                        (context.Header == "" ? "" : "|" + context.Header));

      if (ifNoneMatch != null && Matches(ifNoneMatch, $"\"{sha}\""))
      {
        return new FeatureSnapshot(sha, null, false); // the client has it, so it is not evaluated
      }

      return new FeatureSnapshot(sha,
        held.Select(f => asDelivered ? Copy(f, f.Value, f.V) : Evaluate(f, context)).ToList(), asDelivered);
    }

    private FeatureState Evaluate(FeatureState feature, EvaluationAttributes context)
    {
      var evaluation = _repository.Evaluate(feature, context, false);
      var evaluated = Copy(feature, evaluation.Value, evaluation.StrategyId);
      evaluated.Strategies = null;
      return evaluated;
    }

    private static FeatureState Copy(FeatureState f, object value, string strategyId) =>
      new FeatureState(f.Id, f.Key, f.L, f.VarVersion, f.Type, value, environmentId: f.EnvironmentId, strategies: f.Strategies)
      {
        V = strategyId, Fp = f.Fp == null ? null : new Dictionary<string, string>(f.Fp)
      };

    private static bool Matches(string ifNoneMatch, string etag) => ifNoneMatch.Split(',').Select(t => t.Trim())
      .Select(t => t.StartsWith("W/", StringComparison.Ordinal) ? t.Substring(2) : t).Any(t => t == "*" || t == etag);

    /// <summary>
    /// Answers a GET request for features.
    /// </summary>
    /// <param name="query">the request's query parameters, decoded: they are the context</param>
    /// <param name="ifNoneMatch">the request's If-None-Match header, if it has one</param>
    public SnapshotResponse Handle(IEnumerable<KeyValuePair<string, IEnumerable<string>>> query,
      string ifNoneMatch = null)
    {
      try
      {
        var context = (query ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
          .GroupBy(p => p.Key, p => p.Value).Select(g =>
          {
            var values = g.SelectMany(v => v).ToList();
            return new KeyValuePair<string, object>(g.Key, values.Count == 1 ? (object) values[0] : values);
          });

        var snapshot = Take(EvaluationAttributes.FromMap(context), _includeStrategies, ifNoneMatch);
        var headers = new Dictionary<string, string> {["ETag"] = snapshot.ETag, ["Cache-Control"] = "no-cache"};
        if (snapshot.Features == null) return new SnapshotResponse(304, headers, null);

        headers["Content-Type"] = "application/json";
        return new SnapshotResponse(200, headers, snapshot.ToJson());
      }
      catch (InvalidContextException e)
      {
        return Error(400, e.Message);
      }
      catch (FeaturesNotReadyException e)
      {
        return Error(503, e.Message);
      }
    }

    private static SnapshotResponse Error(int status, string message) => new SnapshotResponse(status,
      new Dictionary<string, string> {["Content-Type"] = "text/plain; charset=utf-8", ["Cache-Control"] = "no-cache"},
      message);
  }

  /// <summary>
  /// Polls your own server, which serves its features with FeatureSnapshots.
  /// </summary>
  public sealed class FeatureSnapshotClient : PollingEdgeService
  {
    private readonly string _url;
    private readonly IFeatureRepositoryContext _repository;
    private const int Remembered = 8;
    private readonly List<EvaluationAttributes> _contexts = new List<EvaluationAttributes>(); // the last few given, latest last

    public FeatureSnapshotClient(IFeatureRepositoryContext repository, string featuresUrl, bool sendContext,
      bool active, TimeSpan interval, ConnectionOptions options = null) : base(repository, active, interval,
      options ?? new ConnectionOptions())
    {
      _url = featuresUrl;
      _repository = repository;
      SendsContext = sendContext;
      repository.ServerSideEvaluation = sendContext;
    }

    private protected override bool SendsContext { get; }

    internal override void SetContext(EvaluationAttributes context)
    {
      lock (_contexts)
      {
        _contexts.RemoveAll(c => c.Header == context.Header);
        _contexts.Add(context);
        if (_contexts.Count > Remembered) _contexts.RemoveAt(0);
      }
    }

    // a listener can have changed it again since the latest was given
    internal override EvaluationAttributes Context
    {
      get
      {
        var wanted = (_repository as FeatureHubRepository)?.HeaderToAskFor;
        lock (_contexts) return Given(wanted) ?? _contexts.LastOrDefault();
      }
    }

    private EvaluationAttributes Given(string header)
    {
      lock (_contexts) return _contexts.Find(c => c.Header == header);
    }

    /// <summary>
    /// The server's URL, with the context added to its query, sorted by name so that every SDK sends the same one. An
    /// attribute replaces a parameter of the same name.
    /// </summary>
    private protected override string Url(string header)
    {
      if (header == "") return _url;

      var context = Given(header)?.All ?? FromHeader(header);

      var (path, query) = EdgeHost.Split(_url);
      var parameters = query.Where(p => !context.ContainsKey(EdgeHost.NameOf(p)))
        .Concat(context.Select(a => (Name: QueryEncoding.Encode(a.Key), Values: a.Value))
          .OrderBy(a => a.Name, StringComparer.Ordinal)
          .SelectMany(a => a.Values.Select(v => a.Name + "=" + QueryEncoding.Encode(v))));
      return path + "?" + string.Join("&", parameters);
    }

    // for an IClientContext that only has a header to give us, in which a list looks the same as a value with commas
    private static IReadOnlyDictionary<string, IReadOnlyList<string>> FromHeader(string header) => header.Split(',')
      .Select(a => a.Split('=')).ToDictionary(a => Uri.UnescapeDataString(a[0]),
        a => (IReadOnlyList<string>) Uri.UnescapeDataString(a[1]).Split(','));

    private protected override void Prepare(HttpRequestMessage request, string header)
    {
      Options.AddHeaders(request, false);
      request.Headers.Remove("If-None-Match"); // a 304 to the first request would leave us with no features
    }

    // a server of your own may limit how often it is asked
    private protected override bool IsRejection(int status) => status >= 400 && status < 500 && status != 429;
    private protected override bool IsStale(int status) => false;

    private protected override Body Decode(string json)
    {
      JToken body;
      try
      {
        body = FeatureStateJson.Parse(json);
      }
      catch (JsonException e)
      {
        throw new UnusableAnswerException("the response is not JSON", e);
      }

      if (!((body is JObject snapshot ? snapshot["features"] : body) is JArray features))
      {
        throw new UnusableAnswerException("the response has no list of features");
      }

      var sha = (body as JObject)?["sha"];
      return new Body
      {
        Features = features.Select(f => FeatureStateJson.Read(f)).ToList(),
        Etag = sha?.Type == JTokenType.String ? $"\"{sha}\"" : null
      };
    }
  }
}
