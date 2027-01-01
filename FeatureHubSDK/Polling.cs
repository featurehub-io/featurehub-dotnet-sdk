using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using IO.FeatureHub.SSE.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

/*
 * The purpose of this set of functionality is to allow the system to poll rather that use event streaming. Passive
 * polling asks again when features are used and are older than the interval; active polling asks in the background.
 */
namespace FeatureHubSDK
{
  /// <summary>
  /// What is the same for polling FeatureHub and your own server: one request at a time, and when the next one is.
  /// </summary>
  public abstract class PollingEdgeService : IEdgeService
  {
    private readonly IFeatureRepositoryContext _repository;
    private readonly bool _active;
    private readonly TimeSpan _configuredInterval;
    private readonly TimeSpan _requestTimeout;
    private readonly HttpClient _http;

    private readonly object _lock = new object();
    private readonly SemaphoreSlim _requests = new SemaphoreSlim(1);
    private readonly CancellationTokenSource _closing = new CancellationTokenSource();
    private CancellationTokenSource _context = new CancellationTokenSource();

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _interval;
    private TimeSpan _nextAllowed; // by _clock
    private TimeSpan _lastFinished; // by _clock
    private Task _start;
    private Task _refresh = Task.CompletedTask;
    private Task _firstRequest = Task.CompletedTask;
    private Task _contextRequest = Task.CompletedTask;
    private bool _contextFetched;
    private bool _contextAsked; // a request for the context has finished, whether or not it worked
    private bool _hasSucceeded; // for any context
    private string _header;
    private FeatureHubRepository.ContextOf _for; // what _header was asked for. A later one can have the same header
    private string _etag;
    private string _etagRequest;
    private bool _closed;
    private bool _closedForGood;
    private bool _stale;
    private bool _dead;

    private protected PollingEdgeService(IFeatureRepositoryContext repository, bool active, TimeSpan interval,
      ConnectionOptions options)
    {
      PollingLimits.Validate(interval);

      _repository = repository;
      _active = active;
      _configuredInterval = _interval = interval;
      Options = options;
      _requestTimeout = options.PollingTimeout;
      _http = options.HttpClient ?? SdkHttp.Polling;
      Log.Info(this, $"[featurehub] using polling, interval is {interval.TotalSeconds}s");
    }

    private protected ConnectionOptions Options { get; }
    private protected abstract bool SendsContext { get; }
    internal IFeatureRepositoryContext Repository => _repository;
    internal OneUser User { get; set; } = new OneUser();
    internal FeatureHubRepository.Replacement Replacement { get; } = new FeatureHubRepository.Replacement();

    /// <summary>
    /// The attributes behind the header the next ContextChange is given.
    /// </summary>
    internal virtual void SetContext(EvaluationAttributes context)
    {
    }

    /// <summary>
    /// What SetContext was given, if it is used.
    /// </summary>
    internal virtual EvaluationAttributes Context => null;

    private protected abstract string Url(string header);
    private protected abstract void Prepare(HttpRequestMessage request, string header);

    /// <summary>
    /// The features in a response's body, or an UnusableAnswerException.
    /// </summary>
    private protected abstract Body Decode(string body);

    private protected abstract bool IsRejection(int status);
    private protected abstract bool IsStale(int status);

    private protected sealed class Body
    {
      public List<FeatureState> Features;
      public string Etag;
      public TimeSpan? Interval;
    }

    public bool ClientEvaluation => !SendsContext;

    public bool IsRequiresReplacementOnHeaderChange => false;

    public int TimeoutSeconds
    {
      get
      {
        lock (_lock) return (int) _interval.TotalSeconds;
      }
    }

    public string Etag
    {
      get
      {
        lock (_lock) return _etag;
      }
    }

    /// <summary>
    /// The current context's request, if there is only one as the interval is 0. Otherwise null.
    /// </summary>
    internal Task OnlyRequest
    {
      get
      {
        lock (_lock) return _configuredInterval > TimeSpan.Zero ? null : Task.WhenAll(_firstRequest, _contextRequest);
      }
    }

    /// <summary>
    /// True once closed, or the environment is stale.
    /// </summary>
    public bool Stopped
    {
      get
      {
        lock (_lock) return _closed || _stale;
      }
    }

    /// <summary>
    /// True once the server has rejected us. We do not ask again.
    /// </summary>
    public bool DeadConnection
    {
      get
      {
        lock (_lock) return _dead;
      }
    }

    /// <summary>
    /// When the features become old enough to ask for again.
    /// </summary>
    public DateTime CacheTimeout
    {
      get
      {
        lock (_lock) return DateTime.Now + (_nextAllowed - _clock.Elapsed);
      }
    }

    private bool Finished => _dead || _stale;

    /// <summary>
    /// Starts polling the first time. After that, when polling passively, polls again if the features are old.
    /// </summary>
    public Task Poll()
    {
      lock (_lock)
      {
        if (_closed || Finished) return Task.CompletedTask;

        if (_start == null)
        {
          // a flag can be read before we are told of the context, and so can one with a connection that we replaced
          if (SendsContext && _header == null)
          {
            _for = (_repository as FeatureHubRepository)?.ContextToAskFor;
            _header = _for?.Header;
          }

          _firstRequest = Task.Run(() => Request(true));
          _start = Start(_firstRequest);
          return _start;
        }

        // an application that has just started waits for the features, whoever asked for them
        if (!_start.IsCompleted) return _start;

        if (_active || _configuredInterval == TimeSpan.Zero || _clock.Elapsed < _nextAllowed)
        {
          return Task.CompletedTask;
        }

        return _refresh.IsCompleted ? _refresh = Task.Run(() => Request(false)) : _refresh;
      }
    }

    /// <summary>
    /// The application initialises again. With an interval of 0 the next Poll asks once more if no request has succeeded, as
    /// nothing else would. With a server-evaluated key it is for the user's current context.
    /// </summary>
    /// <returns>whether it will</returns>
    internal bool InitialisedAgain()
    {
      lock (_lock)
      {
        if (_closed || Finished || _configuredInterval > TimeSpan.Zero) return false;
        if (_start == null || !_firstRequest.IsCompleted || !_contextRequest.IsCompleted || _hasSucceeded) return false;
        _start = null;
        _contextAsked = false;
        return true;
      }
    }

    private Task Start(Task first)
    {
      if (_active && _configuredInterval > TimeSpan.Zero)
      {
        Task.Run(() => PollActively(first));
      }

      // features from a store are good enough to start with
      return _repository.Readyness == Readyness.Ready ? Task.CompletedTask : first;
    }

    private async Task PollActively(Task first)
    {
      await first.ConfigureAwait(false);

      while (true)
      {
        TimeSpan wait;
        lock (_lock)
        {
          if (_closed || Finished) return;
          wait = _lastFinished + _interval - _clock.Elapsed;
        }

        if (wait <= TimeSpan.Zero)
        {
          await Request(false).ConfigureAwait(false);
          continue;
        }

        try
        {
          await Task.Delay(wait + TimeSpan.FromMilliseconds(1), _closing.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
          return;
        }
      }
    }

    /// <summary>
    /// Fetches the features for a new context. Once closed this makes one request, and no more. If another context
    /// replaces it meanwhile, waits for that one's request, as this one's features are not kept.
    /// </summary>
    public Task ContextChange(string header) => ContextChange(header, true);

    /// <param name="isNew">false if the repository knows of it already. It can then have been told of a newer one since, which
    /// is fetched instead</param>
    internal Task ContextChange(string header, bool isNew)
    {
      if (SendsContext)
      {
        try
        {
          User.Check(header);
        }
        catch (AnotherUserException e)
        {
          return Task.FromException(e);
        }

        if (isNew) (_repository as FeatureHubRepository)?.ContextChanging(header);
      }

      var change = Change(header, out var unwanted);
      unwanted?.Cancel(); // not with the lock
      return change.IsCompleted ? change : UntilNewest(change);
    }

    private async Task UntilNewest(Task change)
    {
      while (true)
      {
        await change.ConfigureAwait(false);
        lock (_lock) change = _contextRequest;
        if (change.IsCompleted) return;
      }
    }

    /// <param name="unwanted">what is being fetched, if it no longer is, to be cancelled without the lock</param>
    private Task Change(string header, out CancellationTokenSource unwanted)
    {
      unwanted = null;
      header = header ?? "";
      bool answered;

      lock (_lock)
      {
        if (Finished || _closedForGood) return Task.CompletedTask;

        // a listener told that the context changes can have changed it again by now, which is then what is wanted
        var wanted = SendsContext ? (_repository as FeatureHubRepository)?.ContextToAskFor : null;
        if (wanted != null) header = wanted.Header;

        var isOther = header != (_header ?? "") || _start != null && wanted != _for;
        if (!_contextRequest.IsCompleted && !isOther) return _contextRequest;

        // the application asking again for a context whose request failed is a reason to try again
        if (SendsContext && (isOther ||
                             _start != null && _firstRequest.IsCompleted && !_contextFetched))
        {
          _header = header;
          _for = wanted;
          _contextFetched = _contextAsked = false;
          // even if this context comes back, its features have to be sent again
          _etag = _etagRequest = null;
          unwanted = _context;
          _context = new CancellationTokenSource();
          var request = _contextRequest = Task.Run(() => Request(true, true));

          if (_start == null)
          {
            if (!_closed) Start(request);
            _start = request;
          }

          return request;
        }

        answered = SendsContext && _contextFetched;
      }

      // once this context's features are here, this is as if a flag was read, which waits for no refresh
      var poll = Poll();
      return answered ? Task.CompletedTask : poll;
    }

    /// <summary>
    /// Makes a request, after any already being made. Never fails: errors are logged, and the next poll tries again.
    /// </summary>
    /// <param name="initial">it is the first for this context, so is not needed if another has asked by the time it
    /// can run. Otherwise it is not needed until the interval has passed</param>
    private async Task Request(bool initial, bool evenIfClosed = false)
    {
      Action stale = null;
      await _requests.WaitAsync().ConfigureAwait(false);
      try
      {
        string header;
        CancellationToken context;
        TimeSpan started;
        lock (_lock)
        {
          started = _clock.Elapsed;
          if (Finished || _closedForGood || _closed && !evenIfClosed) return;
          if (initial ? _contextAsked : started < _nextAllowed) return;
          header = _header ?? "";
          context = _context.Token;
        }

        var succeeded = false;
        var abandoned = false;
        try
        {
          using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(context,
                   evenIfClosed ? CancellationToken.None : _closing.Token))
          {
            if (_requestTimeout > TimeSpan.Zero) cancel.CancelAfter(_requestTimeout);
            stale = await Fetch(header, context, cancel.Token).ConfigureAwait(false);
          }

          succeeded = true;
        }
        catch (Exception e)
        {
          abandoned = context.IsCancellationRequested || _closing.IsCancellationRequested && !evenIfClosed;
          if (!abandoned)
          {
            Log.Warn(this,
              $"featurehub: polling failed: {(e is OperationCanceledException ? "the request took too long" : SdkHttp.Describe(e))}");
          }
        }

        lock (_lock)
        {
          _hasSucceeded |= succeeded;
          _lastFinished = _clock.Elapsed;
          // after a failure, wait as long again before trying
          if (context == _context.Token)
          {
            _contextAsked |= !abandoned;
            _nextAllowed = (succeeded ? started : _lastFinished) + _interval;
            _contextFetched |= succeeded;
          }
        }
      }
      finally
      {
        _requests.Release();
      }

      // Now that another request can be made, as a listener can change the context. One told of the last features there will
      // be can also replace this, which is then not stale.
      await TellListeners().ConfigureAwait(false);
      if (stale == null) return;
      using ((_repository as FeatureHubRepository)?.Later()) stale();
      await TellListeners().ConfigureAwait(false);
    }

    private Task TellListeners() => (_repository as FeatureHubRepository)?.TellListenersInTime() ?? Task.CompletedTask;

    /// <returns>says that the environment is stale, if it is. Null if not</returns>
    private async Task<Action> Fetch(string header, CancellationToken context, CancellationToken cancel)
    {
      var receiver = new FeatureReceiver(_repository, SendsContext ? header : null, context, Replacement);
      var url = Url(header);
      using (var request = SdkHttp.Request(HttpMethod.Get, url))
      {
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        Prepare(request, header);

        lock (_lock)
        {
          // an ETag is only good for the context it came with
          if (_etag != null && _etagRequest == url)
          {
            request.Headers.Remove("If-None-Match");
            request.Headers.TryAddWithoutValidation("If-None-Match", _etag);
          }
        }

        string answer = null;
        using (var response = await SdkHttp.Send(async client =>
               {
                 var received = await _http.SendAsync(request, client).ConfigureAwait(false);
                 try
                 {
                   var code = (int) received.StatusCode;
                   if (code == 200 || IsStale(code)) answer = await received.Content.ReadAsStringAsync().ConfigureAwait(false);
                   return received;
                 }
                 catch (Exception)
                 {
                   received.Dispose();
                   throw;
                 }
               }, cancel, unwanted => unwanted.Dispose()).ConfigureAwait(false))
        {
          var status = (int) response.StatusCode;
          if (status == 304)
          {
            Log.Trace(this, "[featurehub] received 304, no state updates");
          }
          else if (status == 200 || IsStale(status))
          {
            var body = Decode(answer);
            cancel.ThrowIfCancellationRequested();
            Apply(response, body, url, context, receiver);
            if (IsStale(status))
            {
              return () => receiver.MarkEnvironmentStale(() =>
              {
                lock (_lock) _stale = true;
              });
            }
          }
          else if (IsRejection(status))
          {
            // for an earlier context it means nothing: the new one's request finds out for itself
            bool failed;
            using ((_repository as FeatureHubRepository)?.Later())
            {
              failed = receiver.Fail(() =>
              {
                lock (_lock) _dead = true;
              });
            }

            if (failed)
            {
              Log.Error(this, $"featurehub: the server answered {status}: there is a problem with the API key or configuration, and it will not be asked again");
            }
          }
          else
          {
            throw new UnusableAnswerException($"the server answered {status}");
          }
        }
      }

      return null;
    }

    private void Apply(HttpResponseMessage response, Body body, string url, CancellationToken context, FeatureReceiver receiver)
    {
      lock (_lock)
      {
        if (context.IsCancellationRequested || context != _context.Token) return; // it has changed

        _etag = response.Headers.TryGetValues("ETag", out var etags) ? etags.First() : body.Etag;
        _etagRequest = url;
        _interval = body.Interval ?? _configuredInterval;
      }

      using ((_repository as FeatureHubRepository)?.Later()) receiver.UpdateFeatures(body.Features);
    }

    public void Close()
    {
      lock (_lock)
      {
        if (_closed) return;
        _closed = true;
      }

      _closing.Cancel();
    }

    /// <summary>
    /// Closes, as the configuration has been or another connection is used from now on: not even a new context's features
    /// are fetched after this, and what is still being fetched is not used.
    /// </summary>
    internal void CloseForGood()
    {
      CancellationTokenSource context;
      lock (_lock)
      {
        _closedForGood = true;
        context = _context;
      }

      context.Cancel();
      Close();
    }
  }

  /// <summary>
  /// Polls FeatureHub.
  /// </summary>
  public class EdgeClientPoll : PollingEdgeService
  {
    private const int StaleEnvironment = 236;

    private readonly EdgeHost _host;
    private readonly IFeatureHubConfig _config;

    /// <summary>
    /// Polls passively: when features are used and are older than the timeout, in seconds.
    /// </summary>
    public EdgeClientPoll(IFeatureRepositoryContext repositoryContext, IFeatureHubConfig config, int timeout = 360) :
      this(repositoryContext, config, false, TimeSpan.FromSeconds(timeout))
    {
    }

    public EdgeClientPoll(IFeatureRepositoryContext repositoryContext, IFeatureHubConfig config, bool active,
      TimeSpan interval) : base(repositoryContext, active, interval, EdgeFeatureHubConfig.OptionsOf(config))
    {
      _config = config;
      _host = EdgeHost.Of(config);
      User = ServerEvalFeatureContext.OneUserOf(config);
      Options.CheckHttpClient();
      repositoryContext.ServerSideEvaluation = config.ServerEvaluation;
    }

    [Obsolete("use ContextHeader.ContextSha, which also gives 0 for an empty header")]
    public static string Sha256(string shaString) => ContextHeader.ContextSha(shaString);

    private protected override bool SendsContext => _config.ServerEvaluation;

    private protected override string Url(string header) => _host.PollUrl(_config.SdkKeys, header);

    private protected override void Prepare(HttpRequestMessage request, string header)
    {
      Options.AddHeaders(request);
      if (header != "") request.Headers.TryAddWithoutValidation("x-featurehub", header);
    }

    private protected override bool IsRejection(int status) => status >= 400 && status < 500;
    private protected override bool IsStale(int status) => status == StaleEnvironment;

    /// <summary>
    /// A list of environments, whose features together are one full set.
    /// </summary>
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

      if (!(body is JArray environments)) throw new UnusableAnswerException("the response is not a list of environments");

      var features = new List<FeatureState>();
      TimeSpan? interval = null;

      foreach (var entry in environments.Where(e => e.Type != JTokenType.Null))
      {
        if (!(entry is JObject environment)) throw new UnusableAnswerException("the response has something not an environment");

        var list = environment["features"];
        if (list != null && list.Type != JTokenType.Null)
        {
          if (!(list is JArray array)) throw new UnusableAnswerException("an environment's features are not a list");
          features.AddRange(FeatureStateJson.ReadValid(array,
            environment["id"]?.Type == JTokenType.String ? (string) environment["id"] : null));
        }

        // the most frequent polling any of the environments wants
        var wanted = environment["pollInterval"];
        if ((wanted?.Type == JTokenType.Integer || wanted?.Type == JTokenType.Float) &&
            (double) wanted is double seconds && Math.Floor(seconds) == seconds &&
            seconds >= PollingLimits.MinServerInterval && seconds * 1000 < int.MaxValue &&
            (interval == null || seconds < interval.Value.TotalSeconds))
        {
          interval = TimeSpan.FromSeconds(seconds);
        }
      }

      return new Body {Features = features, Interval = interval};
    }
  }
}
