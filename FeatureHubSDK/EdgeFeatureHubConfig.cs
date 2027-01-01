using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureHubSDK
{
  public delegate IEdgeService EdgeServiceSource(IFeatureRepositoryContext repository, IFeatureHubConfig config);

  public class FeatureHubConfig
  {
    internal static readonly EdgeServiceSource Streaming =
      (repository, config) => new EventServiceListener(repository, config);

    /// <summary>
    /// Replace this to get features some other way. It is used unless the application chooses a mode in code.
    /// </summary>
    public static EdgeServiceSource defaultEdgeProvider = Streaming;
  }

  public interface IFeatureHubConfig
  {

    /// <summary>
    /// This is the fully constructed EventSource url
    /// </summary>
    string Url { get; }
    /// <summary>
    ///  this is the URL of the GET edit service
    /// </summary>
    string EdgeUrl { get;  }
    List<string> SdkKeys { get;  }
    
    bool ServerEvaluation { get; }

    /// <summary>
    /// Tells the client to use passive polling: when a feature is used and the features are older than the timeout.
    /// </summary>
    /// <param name="timeout">in seconds, at least 5, or 0 to poll only once</param>
    /// <returns></returns>
    IFeatureHubConfig UsePolling(int timeout = 360);

    /*
     * Initialise the configuration. This will kick off the event source to connect and attempt to start
     * pushing data into the FeatureHub repository for use in contexts.
     */
    Task Init();

    IFeatureRepositoryContext Repository { get; set; }
    IEdgeService EdgeService { get; set; }

    IClientContext NewContext(IFeatureRepositoryContext repository = null, EdgeServiceSource edgeServiceSource = null);

    // is the system ready? use this in your liveness/health check
    Readyness Readyness { get; }
  }
  
  public class FeatureHubKeyInvalidException : FeatureHubConfigurationException
  {
    public FeatureHubKeyInvalidException(string message)
      : base(message)
    {
    }

    public FeatureHubKeyInvalidException(string message, Exception innerException)
      : base(message, innerException)
    {
    }
  }

  internal sealed class NoConnectionException : FeatureHubConfigurationException
  {
    public NoConnectionException() : base("The application's own provider of connections returned no connection.")
    {
    }
  }

  public class EdgeFeatureHubConfig : IFeatureHubConfig
  {
    private readonly object _lock = new object();
    private readonly string _featuresUrl;
    private readonly bool _storesOnly;
    private readonly List<IFeatureStore> _stores = new List<IFeatureStore>();
    private readonly List<IFeatureStore> _attached = new List<IFeatureStore>(); // only these are ours to close
    private readonly List<IUsagePlugin> _usagePlugins = new List<IUsagePlugin>();

    private ConnectionMode? _mode;
    private TimeSpan? _interval;
    private IEdgeService _edgeService;
    private bool _edgeServiceGiven;
    private bool _replaces; // the next connection replaces one, and the repository has not been told
    private IEdgeService _untold; // one of the application's own, which has not been told the user's context
    private int _making; // connections being made
    private int _changes; // how many times the connection has been replaced or made
    private bool _givenNone; // the application's own provider of connections returned nothing, and is not asked again
    private volatile bool _awaitsOwn;
    private IEdgeService _new; // the listeners have yet to be told of what it said as it was made
    private readonly List<IEdgeService> _leftOpen = new List<IEdgeService>(); // such ones, if another was given meanwhile
    private int _made; // how many connections have been
    private readonly ConditionalWeakTable<IEdgeService, Told> _told = new ConditionalWeakTable<IEdgeService, Told>();
    private EvaluationAttributes _replacedContext; // the last one, for a connection that is not given it again
    private readonly HashSet<IEdgeService> _contextEdgeServices = new HashSet<IEdgeService>();
    private IFeatureRepositoryContext _repository;
    private Task _storesAttached;
    private bool _closed;
    private bool _storesClosed;

    /// <param name="edgeUrl">FeatureHub's URL</param>
    /// <param name="sdkKey">an API key. One with a * is evaluated here, for any number of contexts. One without is
    /// evaluated by FeatureHub, for one context at a time</param>
    public EdgeFeatureHubConfig(string edgeUrl, string sdkKey)
    {
      if (string.IsNullOrWhiteSpace(edgeUrl) || string.IsNullOrWhiteSpace(sdkKey))
      {
        throw new FeatureHubKeyInvalidException($"The edge url or sdk key are null.");
      }

      ServerEvaluation = !sdkKey.Contains("*"); // two part keys are server evaluated

      if (!sdkKey.Contains("/") || sdkKey.StartsWith("\""))
      {
        throw new FeatureHubKeyInvalidException("The SDK key is invalid");
      }

      SdkKeys.Add(sdkKey);

      Host = new EdgeHost(edgeUrl);
      EdgeUrl = Host.ToString();
      Url = Host.FeatureUrl(sdkKey);
    }

    /// <summary>
    /// Use this constructor if you set the environment variables: FEATUREHUB_EDGE_URL, and FEATUREHUB_CLIENT_API_KEY
    /// or FEATUREHUB_SERVER_API_KEY.
    /// </summary>
    public EdgeFeatureHubConfig() : this(EnvironmentSettings.Get("FEATUREHUB_EDGE_URL"), ApiKeyFromEnvironment())
    {
    }

    private EdgeFeatureHubConfig(string featuresUrl, bool sendContext, bool storesOnly)
    {
      _featuresUrl = featuresUrl;
      _storesOnly = storesOnly;
      ServerEvaluation = sendContext;
      Url = featuresUrl;
    }

    /// <summary>
    /// Gets features from your own server, which serves them with FeatureSnapshots, rather than from FeatureHub. It
    /// is polled, so needs an interval: call UseActivePolling or UsePassivePolling, or set FEATUREHUB_CONNECT_INTERVAL.
    /// </summary>
    /// <param name="featuresUrl">the full URL of the server's features</param>
    /// <param name="sendContext">true for the server to evaluate the features for this client's one context. If false
    /// they are evaluated here, and the server must include their strategies</param>
    public static EdgeFeatureHubConfig ForFeaturesUrl(string featuresUrl, bool sendContext = false)
    {
      if (string.IsNullOrWhiteSpace(featuresUrl))
      {
        throw new FeatureHubConfigurationException("The features url is empty.");
      }

      return new EdgeFeatureHubConfig(featuresUrl, sendContext, false);
    }

    /// <summary>
    /// Has no connection: features only come from the stores added to it.
    /// </summary>
    public static EdgeFeatureHubConfig ForStores(params IFeatureStore[] stores)
    {
      if (stores.Length == 0) throw new FeatureHubConfigurationException("There are no stores to get features from.");

      var config = new EdgeFeatureHubConfig(null, false, true);
      foreach (var store in stores) config.AddStore(store);
      return config;
    }

    /// <summary>
    /// Has no connection to FeatureHub, and never writes: features are only read from a store that processes share,
    /// such as RedisFeatureStore or MemcacheFeatureStore, at the start and then every RefreshInterval (5 seconds unless
    /// the store's options say otherwise). Another process, with a connection and the same store, has to keep it filled.
    /// </summary>
    /// <param name="apiKey">a client-evaluated API key, which names the environment. If null, the environment variable
    /// FEATUREHUB_CLIENT_API_KEY</param>
    public static EdgeFeatureHubConfig ReadOnly(string apiKey, params IFeatureStore[] stores)
    {
      if (string.IsNullOrWhiteSpace(apiKey)) apiKey = EnvironmentSettings.Get("FEATUREHUB_CLIENT_API_KEY");
      if (apiKey == null)
      {
        throw new FeatureHubConfigurationException(
          "Reading features from a store needs an API key, which names the environment: give one, or set FEATUREHUB_CLIENT_API_KEY.");
      }

      apiKey = apiKey.Trim();
      var parts = apiKey.Split('/');
      if (parts.Length < 2 || parts.Length > 3 || parts[parts.Length - 2] == "")
      {
        throw new FeatureHubKeyInvalidException("The SDK key is invalid: it names no environment");
      }

      if (!apiKey.Contains("*"))
      {
        throw new FeatureHubConfigurationException(
          "Reading features from a store needs a client-evaluated API key (one with a *), as features evaluated for one context cannot be shared.");
      }

      if (!stores.OfType<SharedFeatureStore>().Any())
      {
        throw new FeatureHubConfigurationException("Read-only mode needs a store that processes share, such as Redis or Memcache.");
      }

      var config = new EdgeFeatureHubConfig(null, false, true) {IsReadOnly = true};
      config.SdkKeys.Add(apiKey);
      foreach (var store in stores) config.AddStore(store);
      return config;
    }

    /// <summary>
    /// True if features are only read from a shared store.
    /// </summary>
    public bool IsReadOnly { get; private set; }

    private static string ApiKeyFromEnvironment()
    {
      if (EnvironmentSettings.Get("FEATUREHUB_CLIENT_API_KEY") is string client)
      {
        if (!client.Contains("*"))
        {
          Log.Warn(typeof(EdgeFeatureHubConfig),
            "featurehub: FEATUREHUB_CLIENT_API_KEY is not a client evaluated key, as it has no *");
        }

        return client;
      }

      if (EnvironmentSettings.Get("FEATUREHUB_SERVER_API_KEY") is string server) return server;

      var legacy = EnvironmentSettings.Get("FEATUREHUB_API_KEY");
      if (legacy != null)
      {
        EnvironmentSettings.Deprecated("FEATUREHUB_API_KEY",
          legacy.Contains("*") ? "FEATUREHUB_CLIENT_API_KEY" : "FEATUREHUB_SERVER_API_KEY");
      }

      return legacy;
    }

    internal static ConnectionOptions OptionsOf(IFeatureHubConfig config) =>
      (config as EdgeFeatureHubConfig)?.Options ?? new ConnectionOptions();

    /// <summary>
    /// Headers, timeouts, reconnection and the HTTP client. Set these before connecting.
    /// </summary>
    public ConnectionOptions Options { get; set; } = new ConnectionOptions();

    internal EdgeHost Host { get; } // null if FeatureHub is not connected to
    public string EdgeUrl { get; }
    public List<string> SdkKeys { get; } = new List<string>();
    public string Url { get; }

    /// <summary>
    /// True if the features are evaluated by the server, for one context at a time.
    /// </summary>
    public bool ServerEvaluation { get; }

    internal OneUser User { get; } = new OneUser();

    #region how to connect

    public IFeatureHubConfig UsePolling(int timeout = 360) => UsePassivePolling(TimeSpan.FromSeconds(timeout));

    /// <summary>
    /// Polls when a feature is used and the features are older than the interval.
    /// </summary>
    /// <param name="interval">at least 5 seconds, or 0 to poll only once. FEATUREHUB_CONNECT_INTERVAL if not
    /// given</param>
    public EdgeFeatureHubConfig UsePassivePolling(TimeSpan? interval = null) =>
      Use(ConnectionMode.PassivePolling, interval);

    /// <summary>
    /// Polls in the background, waiting the interval after each poll.
    /// </summary>
    /// <param name="interval">at least 5 seconds, or 0 to poll only once. FEATUREHUB_CONNECT_INTERVAL if not
    /// given</param>
    public EdgeFeatureHubConfig UseActivePolling(TimeSpan? interval = null) =>
      Use(ConnectionMode.ActivePolling, interval);

    /// <summary>
    /// Has FeatureHub send changes as they happen. This is the default.
    /// </summary>
    public EdgeFeatureHubConfig UseStreaming() => Use(ConnectionMode.Streaming, null);

    private EdgeFeatureHubConfig Use(ConnectionMode mode, TimeSpan? interval)
    {
      if (interval != null) PollingLimits.Validate(interval.Value);
      if (mode == ConnectionMode.Streaming && _featuresUrl != null)
      {
        throw new FeatureHubConfigurationException("Your own server's features can only be polled, not streamed.");
      }

      IEdgeService replaced;
      lock (_lock)
      {
        _mode = mode;
        _interval = interval;
        replaced = Replace();
      }

      replaced?.CloseSafely();
      TellListeners();
      return this;
    }

    /// <summary>
    /// Has another connection made when it is next needed. Called with the lock, so that nothing the last one still
    /// brings is used once there is another.
    /// </summary>
    /// <returns>the last one, to be closed without the lock. Null if there was none</returns>
    private IEdgeService Replace()
    {
      var replaced = _edgeService;
      _replacedContext = (replaced as PollingEdgeService)?.Context ?? _replacedContext;
      _edgeService = null;
      _edgeServiceGiven = _givenNone = false;
      _changes++;

      var replacement = EdgeServices.ReplacementOf(replaced);
      if (replacement != null) (_repository as FeatureHubRepository)?.Replaced(replacement);

      _replaces |= replaced != null || _making > 0;
      // Whether one of the application's own can be made is only known once it has been. Until then what is true of the last
      // one stays so.
      _awaitsOwn = _replaces && !_storesOnly && HasOwnProvider;
      if (_awaitsOwn) (_repository as FeatureHubRepository)?.Wake();
      else if (CanConnect()) StartAfresh();
      return replaced;
    }

    /// <summary>
    /// The connection has been replaced, and the application's own provider has yet to be asked for the next, or failed to
    /// make it.
    /// </summary>
    internal bool AwaitsConnection => _awaitsOwn;

    // With settings that are not valid the next connection cannot be made, and what is true of the last one stays so.
    // This checks all that its constructor does.
    private bool CanConnect()
    {
      try
      {
        if (_storesOnly) return true;

        var (mode, interval) = ChooseMode(false);
        if (mode != ConnectionMode.Streaming)
        {
          PollingLimits.Validate(interval);
          _ = Options.PollingTimeout;
        }
        else
        {
          (Options.ReconnectPolicy ?? EnvironmentSettings.ReconnectPolicy()).Validate();
          _ = (Options.ConnectTimeout, Options.ReadTimeout);
        }

        return true;
      }
      catch (Exception e)
      {
        // nothing need read a flag, which would throw this: OpenFeature does not for a provider that was rejected
        if (_replaces) Log.Error(this, $"featurehub: the new connection cannot be made: {WhatIsWrong(e)}");
        return false;
      }
    }

    // only what we say of it: another's message could have anything in it
    internal static string WhatIsWrong(Exception e) => e is FeatureHubConfigurationException ? e.Message : e.GetType().Name;

    // called with the lock, so call TellListeners without it
    private void StartAfresh(FeatureHubRepository.Said? before = null)
    {
      if (!_replaces || _closed) return;

      _replaces = false;
      (_repository as FeatureHubRepository)?.StartAfresh(before);
    }

    private void TellListeners() => (_repository as FeatureHubRepository)?.TellListeners();

    // the application's
    private bool HasOwnProvider => _mode == null && _featuresUrl == null &&
                                   FeatureHubConfig.defaultEdgeProvider != FeatureHubConfig.Streaming;

    private IEdgeService CreateEdgeService(IFeatureRepositoryContext repository)
    {
      if (_storesOnly) return new NoEdgeService();

      if (HasOwnProvider)
      {
        return FeatureHubConfig.defaultEdgeProvider(repository, this) ?? throw new NoConnectionException();
      }

      var (mode, interval) = ChooseMode();
      if (mode == ConnectionMode.Streaming)
      {
        Log.Trace(this, "connecting via SSE");
        return FeatureHubConfig.Streaming(repository, this);
      }

      var active = mode == ConnectionMode.ActivePolling;
      return _featuresUrl != null
        ? (IEdgeService) new FeatureSnapshotClient(repository, _featuresUrl, ServerEvaluation, active, interval, Options) {User = User}
        : new EdgeClientPoll(repository, this, active, interval);
    }

    private (ConnectionMode, TimeSpan) ChooseMode(bool warns = true)
    {
      const string typeName = "FEATUREHUB_CONNECT_TYPE", intervalName = "FEATUREHUB_CONNECT_INTERVAL";
      const string legacyName = "FEATUREHUB_POLL_TIMEOUT";

      var type = _mode == null ? EnvironmentSettings.Get(typeName) : null;
      var environmentInterval = _interval == null ? EnvironmentSettings.Get(intervalName) : null;
      var legacy = EnvironmentSettings.Get(legacyName);
      var mode = _mode;

      if (mode == null && type != null)
      {
        switch (type.ToLowerInvariant())
        {
          case "active":
            mode = ConnectionMode.ActivePolling;
            break;
          case "passive":
            mode = ConnectionMode.PassivePolling;
            break;
          case "streaming":
            mode = ConnectionMode.Streaming;
            break;
          default:
            throw new FeatureHubConfigurationException(
              $"{typeName} is `{type}`, but must be active, passive or streaming.");
        }
      }

      if (mode == null && environmentInterval == null && legacy != null)
      {
        if (warns) EnvironmentSettings.Deprecated(legacyName, $"{typeName} and {intervalName}");
        return int.TryParse(legacy, out var seconds)
          ? (ConnectionMode.PassivePolling, TimeSpan.FromSeconds(seconds))
          : throw new FeatureHubConfigurationException($"{legacyName} is `{legacy}`, but must be a number of seconds.");
      }

      if (mode == null)
      {
        mode = environmentInterval != null || _featuresUrl != null
          ? ConnectionMode.ActivePolling
          : ConnectionMode.Streaming;
      }

      if (mode == ConnectionMode.Streaming)
      {
        if (_featuresUrl != null)
        {
          throw new FeatureHubConfigurationException(
            $"{typeName} is streaming, but your own server's features can only be polled.");
        }

        if (environmentInterval != null && warns)
        {
          Log.Warn(this, $"featurehub: {intervalName} is not used when streaming");
        }

        return (ConnectionMode.Streaming, TimeSpan.Zero);
      }

      var interval = _interval ?? EnvironmentSettings.Duration(intervalName) ??
        throw new FeatureHubConfigurationException(
          $"Polling needs an interval, in code or from {intervalName}." +
          (legacy != null ? $" ({legacyName} is ignored when a mode is chosen.)" : ""));
      PollingLimits.Validate(interval);
      return (mode.Value, interval);
    }

    private sealed class NoEdgeService : IEdgeService
    {
      public Task ContextChange(string header) => Task.CompletedTask;
      public bool ClientEvaluation => true;
      public bool IsRequiresReplacementOnHeaderChange => false;

      public void Close()
      {
      }

      public Task Poll() => Task.CompletedTask;
    }

    /// <summary>
    /// Makes the connection, unless a listener told of something it says meanwhile replaces it. Called with the lock.
    /// </summary>
    /// <returns>the one that was made, if it is to be closed as it has been replaced already</returns>
    private IEdgeService Make()
    {
      if (_givenNone) throw new NoConnectionException();

      var repository = Repository as FeatureHubRepository;
      var before = repository?.SaidSoFar;
      var change = _changes;
      IEdgeService made;
      _making++;
      try
      {
        made = CreateEdgeService(Repository);
      }
      catch (Exception e)
      {
        if (change != _changes)
        {
          Log.Error(this, $"featurehub: a connection that has been replaced could not be made: {WhatIsWrong(e)}");
          return null;
        }

        _givenNone = e is NoConnectionException;
        if (_givenNone) _awaitsOwn = false;
        if (before != null) repository.CouldNotBeMade(before.Value);
        throw;
      }
      finally
      {
        _making--;
      }

      if (change != _changes)
      {
        if (made == _edgeService) return null;
        var replacement = EdgeServices.ReplacementOf(made);
        if (replacement != null) repository?.Replaced(replacement);
        return made;
      }

      _changes++;
      _awaitsOwn = false;
      _edgeService = _untold = made;
      _told.Remove(made); // it can be one that was used before
      _made++;
      if (_replacedContext != null) (made as PollingEdgeService)?.SetContext(_replacedContext);
      // one of the application's own is closed without the lock
      var isOwn = !(made is PollingEdgeService) && !(made is EventServiceListener);
      if (_closed && !isOwn) made.CloseSafely();
      StartAfresh(before);
      if (repository != null)
      {
        _new = made;
        repository.OnceTold(() => IsNoLongerNew(made));
      }

      return _closed && isOwn ? made : null;
    }

    private void IsNoLongerNew(IEdgeService made)
    {
      lock (_lock)
      {
        if (_new == made) _new = null;
        // unless it is used again
        if (!_leftOpen.Remove(made) || _edgeService == made) return;
      }

      made.CloseSafely();
    }

    /// <summary>
    /// The connection, made when it is first needed. Every context shares it, and uses the new one if it is replaced.
    /// Setting it to null closes it, and has another made.
    /// </summary>
    public IEdgeService EdgeService
    {
      get
      {
        while (true)
        {
          IEdgeService replaced;
          FeatureHubRepository held = null;
          try
          {
            lock (_lock)
            {
              if (_edgeService != null) return _edgeService;

              // it can say something as it is made, and listeners must not be told with the lock
              held = Repository as FeatureHubRepository;
              held?.HoldEvents();
              replaced = Make();
            }
          }
          finally
          {
            held?.ReleaseEvents();
            held?.TellListeners();
          }

          // a listener can have replaced it once more
          replaced?.CloseSafely();
        }
      }
      set
      {
        IEdgeService replaced = null;
        var before = Volatile.Read(ref _made);
        lock (_lock)
        {
          if (value == null)
          {
            replaced = Replace();
          }
          else
          {
            // which can be one that uses the last one, so that stays open, unless a listener replaces one that has only
            // just been made
            _replaces |= _edgeService != null && (_edgeService != value || _new == value) || _making > 0;
            if (_edgeService != value)
            {
              // or that was being made while this waited to replace it
              if (_made != before) replaced = _edgeService;
              else if (_new != null && _edgeService == _new) _leftOpen.Add(_new);
              _untold = value;
            }

            _told.Remove(value);
            _edgeService = value;
            _edgeServiceGiven = true;
            _givenNone = _awaitsOwn = false;
            _changes++;
            StartAfresh();
          }
        }

        replaced?.CloseSafely();
        TellListeners();
      }
    }

    #endregion

    public IFeatureRepositoryContext Repository
    {
      get
      {
        lock (_lock) return _repository ?? (_repository = new FeatureHubRepository());
      }
      set
      {
        lock (_lock) _repository = value;
      }
    }

    internal FeatureHubRepository OwnRepository => Repository as FeatureHubRepository ??
      throw new FeatureHubConfigurationException("This needs the repository to be a FeatureHubRepository.");

    /// <summary>
    /// Loads features from any stores, then connects and waits for the features, or for the connection to be
    /// rejected.
    /// </summary>
    public async Task Init()
    {
      bool isFirst;
      lock (_lock) isFirst = _storesAttached == null;
      await AttachStores().ConfigureAwait(false);
      // building a context before this has already asked for the features of a server-evaluated key
      if (!isFirst || !ServerEvaluation) InitialisedAgain();
      await Poll().ConfigureAwait(false);
    }

    internal bool InitialisedAgain() => (EdgeService as PollingEdgeService)?.InitialisedAgain() == true;

    internal Task Poll() => Fetch(EdgeService);

    /// <summary>
    /// Has the connection there is now fetch features, if it is time to. A failure is logged.
    /// </summary>
    internal Task PollSafely()
    {
      var edgeService = EdgeService;
      return edgeService.PollSafely(() => Fetch(edgeService));
    }

    // Ours ask the repository for the user's context. One of the application's own cannot, so if it replaces another it is
    // told, once, in place of its first poll. Otherwise it would not know it until the context is built again. If that fails
    // it is for the application to build it again.
    private Task Fetch(IEdgeService edgeService)
    {
      var repository = _repository as FeatureHubRepository;
      FeatureHubRepository.ContextOf context = null;
      lock (_lock)
      {
        if (_untold == edgeService)
        {
          _untold = null;
          if (ServerEvaluation && !(edgeService is PollingEdgeService) && !(edgeService is EventServiceListener))
          {
            context = repository?.LastContext;
          }
        }
      }

      if (context == null) return edgeService.Poll();

      var told = Tell(edgeService, context.Header, repository);
      // the user's plan can have changed by the time that was told, by another thread that told it sooner
      var wanted = repository.LastContext;
      return wanted == context ? told : Task.WhenAll(told, Tell(edgeService, wanted.Header, repository, true));
    }

    /// <summary>
    /// Tells this connection the user's context, which the repository has been told of.
    /// </summary>
    /// <param name="repository">the one it fills, if not this config's</param>
    internal Task ChangeContext(IEdgeService edgeService, string header, IFeatureRepositoryContext repository = null)
    {
      lock (_lock)
      {
        if (_untold == edgeService) _untold = null;
      }

      return Tell(edgeService, header, repository ?? Repository);
    }

    /// <summary>
    /// What one of the application's own connections was last told, and what came of it.
    /// </summary>
    private sealed class Told
    {
      public string Header;
      public FeatureHubRepository.ContextOf Context; // a later one can have the same header
      public long Before; // how many full sets it, or another, had brought
      public TaskCompletionSource<bool> Answer;
    }

    // Ours know what they have asked for. One of the application's own is told the same context again until it has brought a
    // full set for it: neither a store's features nor a single one is an answer.
    private Task Tell(IEdgeService edgeService, string header, IFeatureRepositoryContext repository, bool evenIfTold = false)
    {
      var own = repository as FeatureHubRepository;
      if (edgeService is PollingEdgeService polling) return polling.ContextChange(header, polling.Repository != repository);
      if (edgeService is EventServiceListener stream) return stream.ContextChange(header, stream.Repository != repository);
      if (!ServerEvaluation) return edgeService.ContextChange(header);

      var told = _told.GetOrCreateValue(edgeService);
      TaskCompletionSource<bool> answer;
      FeatureHubRepository.ContextOf context;
      var polls = false;
      lock (told)
      {
        // a listener told that the context changes can have changed it again by now, which is then what is wanted
        context = own?.LastContext;
        header = context?.Header ?? header;
        if (!evenIfTold && told.Header == header && told.Context == context)
        {
          var last = told.Answer.Task;
          var answered = own == null ? last.Status == TaskStatus.RanToCompletion : own.FeatureHubSets != told.Before;
          if (!last.IsCompleted) return answered ? Task.CompletedTask : last;
          if (own != null && own.StoppedForGood) return Task.CompletedTask;
          polls = answered;
        }

        if (!polls)
        {
          told.Header = header;
          told.Context = context;
          told.Before = own?.FeatureHubSets ?? 0;
          told.Answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        answer = told.Answer;
      }

      if (polls)
      {
        // it may be time to ask for them again, as with ours, which nothing waits for
        _ = edgeService.PollSafely();
        return Task.CompletedTask;
      }

      Task change;
      try
      {
        change = edgeService.ContextChange(header);
      }
      catch (Exception e)
      {
        answer.TrySetException(e);
        _ = answer.Task.Exception; // whoever asked is told of it here
        throw;
      }

      change.ContinueWith(t =>
      {
        if (t.IsFaulted) answer.TrySetException(t.Exception.InnerExceptions);
        else if (t.IsCanceled) answer.TrySetCanceled();
        else answer.TrySetResult(true);
        _ = answer.Task.Exception;
      }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

      // another thread can have told it a newer one meanwhile, which it may have heard before this one
      string newer = null;
      lock (told)
      {
        if (told.Header != header || told.Context != context) newer = told.Header;
      }

      return newer == null ? change : Task.WhenAll(change, Tell(edgeService, newer, repository, true));
    }

    /// <param name="repository">if not this config's, the context has its own connection to fill it, which closing
    /// the context or this config closes</param>
    /// <param name="edgeServiceSource">makes a connection of your own, which you close</param>
    public IClientContext NewContext(IFeatureRepositoryContext repository = null, EdgeServiceSource edgeServiceSource = null)
    {
      Action<IEdgeService> close = null;
      var shares = false;
      if (edgeServiceSource == null)
      {
        lock (_lock)
        {
          if (repository == null || repository == Repository || _edgeServiceGiven)
          {
            edgeServiceSource = (repo, config) => EdgeService;
            shares = true;
          }
          else
          {
            edgeServiceSource = (repo, config) => ContextEdgeService(repo);
            close = CloseContextEdgeService;
          }
        }
      }

      if (repository == null)
      {
        repository = Repository;
      }

      if (ServerEvaluation)
      {
        return new ServerEvalFeatureContext(repository, this, edgeServiceSource) {CloseEdgeService = close, SharesConnection = shares};
      }

      return new ClientEvalFeatureContext(repository, this, edgeServiceSource) {CloseEdgeService = close, SharesConnection = shares};
    }

    private IEdgeService ContextEdgeService(IFeatureRepositoryContext repository)
    {
      var edgeService = CreateEdgeService(repository);
      lock (_lock)
      {
        if (!_closed)
        {
          _contextEdgeServices.Add(edgeService);
          return edgeService;
        }
      }

      edgeService.CloseSafely();
      return edgeService;
    }

    private void CloseContextEdgeService(IEdgeService edgeService)
    {
      lock (_lock)
      {
        if (!_contextEdgeServices.Remove(edgeService)) return; // it has been closed
      }

      edgeService.Close();
    }

    public Readyness Readyness => Repository.Readyness;

    /// <summary>
    /// True once the connection has permanently failed, until you replace it. Features already received are still used.
    /// </summary>
    public bool ConnectionFailed => OwnRepository.ConnectionFailed;

    /// <summary>
    /// True once FeatureHub has said it will not update this environment again, until you replace the connection.
    /// </summary>
    public bool EnvironmentStale => OwnRepository.EnvironmentStale;

    /// <summary>
    /// Tells the listener, once each, if the connection fails for good or the environment becomes stale. What has
    /// already happened is told straight away. A connection that replaces another can have events of its own. Dispose of the result to stop listening.
    /// </summary>
    public IDisposable AddConnectionEventListener(Action<ConnectionEvent> listener) =>
      OwnRepository.AddConnectionEventListener(listener);

    #region stores, interceptors and usage

    /// <summary>
    /// Adds somewhere to load features from, and perhaps keep them, before connecting. Add stores before calling Init.
    /// </summary>
    public EdgeFeatureHubConfig AddStore(IFeatureStore store)
    {
      lock (_lock)
      {
        if (_storesAttached != null) throw new InvalidOperationException("Add stores before calling Init.");
        _stores.Add(store ?? throw new ArgumentNullException(nameof(store)));
      }

      return this;
    }

    /// <summary>
    /// Overrides the values of features that exist, for local development.
    /// </summary>
    public EdgeFeatureHubConfig AddValueInterceptor(IValueInterceptor interceptor, bool allowLockOverride = true)
    {
      OwnRepository.AddValueInterceptor(interceptor, allowLockOverride);
      return this;
    }

    /// <summary>
    /// Adds somewhere to send usage events, such as an analytics tool.
    /// </summary>
    public EdgeFeatureHubConfig AddUsagePlugin(IUsagePlugin plugin)
    {
      lock (_lock) _usagePlugins.Add(plugin ?? throw new ArgumentNullException(nameof(plugin)));
      return this;
    }

    internal IReadOnlyList<IUsagePlugin> UsagePlugins
    {
      get
      {
        lock (_lock) return _usagePlugins.ToList();
      }
    }

    /// <summary>
    /// Records that something happened, such as a purchase, with the usage plugins. It uses the features held, and
    /// fetches nothing.
    /// </summary>
    public void RecordNamedUsage(string name, EvaluationAttributes context,
      IReadOnlyDictionary<string, object> additionalParams = null)
    {
      var plugins = UsagePlugins;
      if (plugins.Count == 0) return;

      var repository = OwnRepository;
      var usage = new UsageEvent(name, context, additionalParams ?? new Dictionary<string, object>(),
        repository.HeldFeatures().ToDictionary(f => f.Key, f => repository.Evaluate(f, context).Value));

      foreach (var plugin in plugins)
      {
        try
        {
          plugin.Send(usage);
        }
        catch (Exception e)
        {
          Log.Exception(this, "featurehub: a usage plugin failed", e);
        }
      }
    }

    internal Task AttachStores()
    {
      if (IsReadOnly && SdkKeys.Count > 1)
      {
        throw new FeatureHubConfigurationException("Read-only mode is for one environment, and there are several API keys.");
      }

      // not with the lock, as a store can bring features at once, which listeners are told of
      lock (_lock) return _storesAttached ?? (_storesAttached = Task.Run(() => Attach(_stores.ToList())));
    }

    private async Task Attach(List<IFeatureStore> stores)
    {
      if (stores.Count == 0) return;

      var target = new FeatureStoreTarget(OwnRepository, EdgeUrl, SdkKeys.FirstOrDefault(), _featuresUrl, IsReadOnly,
        SdkKeys.Count > 1);
      // The shared store is only loaded again once it changes, so another store must not replace its features. OrderBy
      // keeps the order otherwise.
      if (IsReadOnly) stores = stores.OrderBy(s => s is SharedFeatureStore).ToList();
      foreach (var store in stores)
      {
        try
        {
          await store.Attach(target).ConfigureAwait(false);
          if (!(store is SharedFeatureStore shared) || shared.IsFor(target.Repository)) _attached.Add(store);
        }
        catch (Exception e)
        {
          Log.Exception(this, "featurehub: a feature store could not be attached, and is not used", e);
        }
      }
    }

    #endregion

    /// <summary>
    /// Disconnects from FeatureHub, and closes the stores. The features already received can still be used.
    /// </summary>
    public async Task Close()
    {
      IEdgeService edgeService;
      List<IEdgeService> contexts;
      lock (_lock)
      {
        if (_closed) return;
        _closed = true;
        edgeService = _edgeService;
        contexts = _contextEdgeServices.Concat(_leftOpen).Where(e => e != edgeService).Distinct().ToList();
        _contextEdgeServices.Clear();
        _leftOpen.Clear();
      }

      foreach (var context in contexts) context.CloseSafely();
      edgeService?.CloseSafely();
      await CloseStores().ConfigureAwait(false);
    }

    internal async Task CloseStores()
    {
      Task attached;
      lock (_lock)
      {
        if (_storesClosed) return;
        _storesClosed = true;
        attached = _storesAttached;
        if (attached == null) _storesAttached = Task.CompletedTask;
      }

      if (attached == null) return;

      await attached.ConfigureAwait(false);
      foreach (var store in _attached.Distinct().ToList())
      {
        try
        {
          await store.Close().ConfigureAwait(false);
        }
        catch (Exception e)
        {
          Log.Exception(this, "featurehub: a feature store failed to close", e);
        }
      }
    }
  }
}
