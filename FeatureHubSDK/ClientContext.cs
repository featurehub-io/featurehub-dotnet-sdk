using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using IO.FeatureHub.SSE.Model;

namespace FeatureHubSDK
{

  public interface IClientContext
  {
    IClientContext UserKey(string key);
    IClientContext SessionKey(string key);
    IClientContext Device(StrategyAttributeDeviceName device);
    IClientContext Platform(StrategyAttributePlatformName platform);
    IClientContext Country(StrategyAttributeCountryName country);
    /// expects semantic version Maj.Minor.Patch
    IClientContext Version(string version);
    IClientContext Attr(string key, string value);
    IClientContext Attrs(string key, List<string> values);
    IClientContext Clear();

    string GetAttr(string key, string defaultValue);
    
    List<string> GetAttrs(string key);

    string DefaultPercentageKey { get; }

    IFeature this[string name] { get; }

    /// <summary>
    /// Is this feature enabled - it has to be a boolean and true. The same as context[name].IsEnabled
    /// </summary>
    /// <param name="name">the name of the feature.</param>
    /// <returns></returns>
    bool IsEnabled(string name);

    /// <summary>
    /// Does this feature have a value? The same as context[name].IsSet
    /// </summary>
    /// <param name="name">feature name</param>
    /// <returns></returns>
    bool IsSet(string name);

    Task<IClientContext> Build();

    IEdgeService EdgeService { get; }
    IFeatureHubRepository Repository { get; }

    void Close();
  }

  public abstract class BaseClientContext : IClientContext, IAttributeSource
  {
    protected readonly Dictionary<string, List<string>> _attributes = new Dictionary<string,List<string>>();
    protected readonly IFeatureRepositoryContext _repository;
    protected readonly IFeatureHubConfig _config;

    public IFeatureHubRepository Repository => _repository;
    

    public abstract void Close();

    public BaseClientContext(IFeatureRepositoryContext repository, IFeatureHubConfig config)
    {
      _repository = repository;
      _config = config;
    }

    public IClientContext UserKey(string key)
    {
      _attributes["userkey"] = new List<string>{key};
      return this;
    }

    private static string GetEnumMemberValue(Enum enumValue)
    {
      var type = enumValue.GetType();
      var info = type.GetField(enumValue.ToString());
      var da = (EnumMemberAttribute[])(info.GetCustomAttributes(typeof(EnumMemberAttribute), false));

      return da.Length > 0 ? da[0].Value : string.Empty;
    }

    public IClientContext SessionKey(string key)
    {
      _attributes["session"] = new List<string>{key};
      return this;
    }

    public IClientContext Device(StrategyAttributeDeviceName device)
    {
      _attributes["device"] = new List<string>{GetEnumMemberValue(device)};
      return this;
    }

    public IClientContext Platform(StrategyAttributePlatformName platform)
    {
      _attributes["platform"] = new List<string>{GetEnumMemberValue(platform)};
      return this;
    }

    public IClientContext Country(StrategyAttributeCountryName country)
    {
      _attributes["country"] = new List<string>{GetEnumMemberValue(country)};
      return this;
    }

    public IClientContext Version(string version)
    {
      _attributes["version"] = new List<string> {version};

      return this;
    }

    public IClientContext Attr(string key, string value)
    {
      _attributes[key] = new List<string>{value};
      return this;
    }

    public IClientContext Attrs(string key, List<string> values)
    {
      _attributes[key] = values;
      return this;
    }

    public IClientContext Clear()
    {
      _attributes.Clear();
      return this;
    }

    public string GetAttr(string key, string defaultValue)
    {
      if (_attributes.ContainsKey(key) && _attributes[key].Count > 0)
      {
        return _attributes[key][0];
      }

      return defaultValue;
    }

    public List<string> GetAttrs(string key)
    {
      if (_attributes.ContainsKey(key))
      {
        return _attributes[key];
      }
      
      return new List<string>(0);
    }


    EvaluationAttributes IAttributeSource.Attributes => EvaluationAttributes.FromLists(_attributes);

    public string DefaultPercentageKey => ((IAttributeSource) this).Attributes.DefaultPercentageKey;
    public abstract IFeature this[string name] { get; }


    public bool IsEnabled(string name)
    {
      return this[name].IsEnabled;
    }

    public bool IsSet(string name)
    {
      return this[name].IsSet;
    }

    public abstract Task<IClientContext> Build();
    public abstract IEdgeService EdgeService { get; }

    /// <summary>
    /// Closes the connection, if it is this context's own. Null if others use it too.
    /// </summary>
    internal Action<IEdgeService> CloseEdgeService { get; set; }

    /// <summary>
    /// True if the connection is the configuration's, which can replace it.
    /// </summary>
    internal bool SharesConnection { get; set; }

    public override string ToString()
    {
      var s = "CONTEXT: ";
      foreach (var key in _attributes.Keys)
      {
        s += $"key: {key} = ";
        foreach (var val in _attributes[key])
        {
          s += $"`{val}`,";
        }

        s += "\n";
      }
      return s;
    }
  }

  public class ServerEvalFeatureContext : BaseClientContext
  {
    // a stream, or a server that does not answer, could otherwise be waited for without end
    internal static TimeSpan BuildLimit = TimeSpan.FromSeconds(10);

    private readonly EdgeServiceSource _edgeServiceSource;
    private readonly object _connecting = new object();
    private IEdgeService _currentEdgeService;
    private bool _replaces; // the next connection replaces one of this context's own
    private string _xHeader;
    private readonly OneUser _user;
    private Dictionary<string, List<string>> _built = new Dictionary<string, List<string>>();

    public ServerEvalFeatureContext(IFeatureRepositoryContext repository, IFeatureHubConfig config, EdgeServiceSource edgeServiceSource) : base(repository, config)
    {
      _edgeServiceSource = edgeServiceSource;
      _user = OneUserOf(config);
    }

    internal static OneUser OneUserOf(IFeatureHubConfig config) => (config as EdgeFeatureHubConfig)?.User ?? new OneUser();

    public override IFeature this[string name]
    {
      get
      {
        // we tell edge to poll if it hasn't already, it also lets the timeout go do an update in the background
        if (_currentEdgeService != null)
        {
          var edgeService = Connection();
          if (SharesConnection && _config is EdgeFeatureHubConfig config) config.PollSafely();
          else edgeService.PollSafely();
        }

        return _repository.GetFeature(name);
      }
    }

    /// <summary>
    /// Gets the features for this context, and waits for them.
    /// </summary>
    /// <exception cref="AnotherUserException">the user key is not the one this configuration was first used with. The
    /// context goes back to what it was when it was last built</exception>
    public override async Task<IClientContext> Build()
    {
      var newHeader = ContextHeader.XFeatureHubHeader(_attributes);
      try
      {
        _user.Claim(newHeader);
      }
      catch (AnotherUserException)
      {
        var built = _built;
        _attributes.Clear();
        foreach (var attribute in built) _attributes[attribute.Key] = attribute.Value;
        throw;
      }

      _built = new Dictionary<string, List<string>>(_attributes);

      if (_repository is FeatureHubRepository repository)
      {
        // another context may have changed it since we last did
        repository.ContextChanging(newHeader);
      }

      if (!newHeader.Equals(_xHeader))
      {
        _xHeader = newHeader;
        if (!(_repository is FeatureHubRepository)) _repository.NotReady();

        if (_currentEdgeService != null && _currentEdgeService.IsRequiresReplacementOnHeaderChange)
        {
          _currentEdgeService.CloseSafely();
          _currentEdgeService = null;
          _replaces = !SharesConnection;
        }
      }

      await WaitFor(GetFeatures(newHeader, ((IAttributeSource) this).Attributes));

      return this;
    }

    private IEdgeService Connection()
    {
      if (SharesConnection) return _currentEdgeService = _edgeServiceSource(_repository, _config);

      var repository = _repository as FeatureHubRepository;
      IEdgeService edgeService;
      var held = false;
      try
      {
        lock (_connecting)
        {
          // one connection, however many threads are the first to build this
          if (_currentEdgeService == null)
          {
            // it can say something as it is made, and listeners must not be told with the lock
            var before = repository?.SaidSoFar;
            repository?.HoldEvents();
            held = true;
            try
            {
              _currentEdgeService = _edgeServiceSource(_repository, _config) ?? throw new NoConnectionException();
            }
            catch (Exception)
            {
              if (before != null) repository.CouldNotBeMade(before.Value);
              throw;
            }

            if (_replaces) repository?.StartAfresh(before);
            _replaces = false;
          }

          edgeService = _currentEdgeService;
        }
      }
      finally
      {
        if (held)
        {
          repository?.ReleaseEvents();
          repository?.TellListeners();
        }
      }

      return edgeService;
    }

    /// <summary>
    /// Has the connection get the features for this context, or the one that replaces it meanwhile.
    /// </summary>
    private async Task GetFeatures(string header, EvaluationAttributes attributes)
    {
      while (true)
      {
        var edgeService = Connection();
        if (attributes != null) (edgeService as PollingEdgeService)?.SetContext(attributes);
        await (_config is EdgeFeatureHubConfig config ? config.ChangeContext(edgeService, header, _repository)
          : edgeService.ContextChange(header)).ConfigureAwait(false);
        if (!SharesConnection || Connection() == edgeService) return;

        // another context may have changed it since
        var wanted = (_repository as FeatureHubRepository)?.HeaderWanted ?? header;
        if (wanted != header) attributes = null;
        header = wanted;
      }
    }

    /// <summary>
    /// Waits for the new features, but only for so long.
    /// </summary>
    private async Task WaitFor(Task features)
    {
      if (!features.IsCompleted)
      {
        using (var stop = new CancellationTokenSource())
        {
          var limit = Task.Delay(BuildLimit, stop.Token);
          if (await Task.WhenAny(features, limit).ConfigureAwait(false) == limit)
          {
            Log.Warn(this,
              "featurehub: the features for the new context have not arrived in time. They will be used when they do.");
            return;
          }

          stop.Cancel();
        }
      }

      await features.ConfigureAwait(false);
    }

    public override IEdgeService EdgeService => _currentEdgeService;
    public override void Close()
    {
      if (_currentEdgeService != null) CloseEdgeService?.Invoke(_currentEdgeService);
    }
  }

  public class ClientEvalFeatureContext : BaseClientContext
  {
    private readonly EdgeServiceSource _edgeServiceSource;
    private readonly IEdgeService _edgeService;

    public ClientEvalFeatureContext(IFeatureRepositoryContext repository, IFeatureHubConfig config,
      EdgeServiceSource edgeServiceSource) : base(repository, config)
    {
      _edgeServiceSource = edgeServiceSource;
      _edgeService = edgeServiceSource(repository, config);
    }

    public override IFeature this[string name]
    {
      get
      {
        // we tell edge to poll if it hasn't already, it also lets the timeout go do an update in the background
        EdgeService?.PollSafely();
        
        return _repository.GetFeature(name).WithContext(this);
      }
    }

#pragma warning disable 1998
    public override async Task<IClientContext> Build()
#pragma warning restore 1998
    {
      return this;
    }

    public override IEdgeService EdgeService => SharesConnection ? _edgeServiceSource(_repository, _config) : _edgeService;

    public override void Close()
    {
      if (_edgeService != null) CloseEdgeService?.Invoke(_edgeService);
    }
  }
}
