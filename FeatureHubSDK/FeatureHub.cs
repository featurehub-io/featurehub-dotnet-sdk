using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IO.FeatureHub.SSE.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FeatureHubSDK
{
  public enum Readyness
  {
    /// <summary>
    /// NotReady - there have been no features delivered as yet.
    /// </summary>
    NotReady,
    /// <summary>
    /// Ready - the initial set of features has been delivered and we are now ready.
    /// </summary>
    Ready,
    /// <summary>
    /// The connection was rejected, or gave up, before any features were received. This is final.
    /// </summary>
    Failed,
    /// <summary>
    /// Features are held and still being used, but may not be current: they are being fetched again for a new context,
    /// or the connection has permanently stopped.
    /// </summary>
    Stale
  }
  
  public interface IFeature
  {
    /// <summary>
    /// if the value is not null, exists returns true
    /// </summary>
    bool Exists { get; }
    /// <summary>
    /// Type is a bool. It will only be null if the type of Feature is not a bool.
    /// </summary>
    bool? BooleanValue { get; }
    /// <summary>
    /// the type is a string and returned as such
    /// </summary>
    string StringValue { get; }
    /// <summary>
    /// A numeric value. This could be an integer or a double.
    /// </summary>
    double? NumberValue { get; }
    /// <summary>
    /// this is just the same as StringValue, no attempt to decode into JSON is done as it is easier for the end user to decode it into
    /// the format they require.
    /// </summary>
    string JsonValue { get; }
    /// <summary>
    /// The KEY of this feature
    /// </summary>
    string Key { get; }
    /// <summary>
    /// The type of this feature. Null if we start listening for a feature before it is Ready or it never exists.
    /// </summary>
    FeatureValueType? Type { get; }
    /// <summary>
    /// The raw value as it came down the wire.
    /// </summary>
    object Value { get; }
    /// <summary>
    /// The version of the current feature
    /// </summary>
    long? Version { get; }

    /// <summary>
    /// Determines if the feature is boolean and is true
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Determines if the feature has a value (not null)
    /// </summary>
    bool IsSet { get; }

    /// <summary>
    /// Determines if the feature is locked and can't be overridden or updated
    /// </summary>
    bool IsLocked { get; }

    IFeature WithContext(IClientContext context);

    /// <summary>
    /// Triggered when the feature's own value (before any rollout strategies), its rollout strategies or its lock
    /// change. The feature given to the handler has no context. A feature that is renamed has no value under its old key:
    /// handlers stay with the key they were added for.
    /// </summary>
    event EventHandler<IFeature> FeatureUpdateHandler;
  }


  internal class FeatureStateBaseHolder : IFeature
  {
    private readonly string _key;
    private readonly FeatureHubRepository _repository;
    private readonly FeatureStateBaseHolder _base;
    private readonly IClientContext _context;
    private volatile FeatureState _feature;
    private EventHandler<IFeature> _handler;

    public FeatureStateBaseHolder(string key, FeatureHubRepository repository)
    {
      _key = key;
      _repository = repository;
    }

    private FeatureStateBaseHolder(FeatureStateBaseHolder source, IClientContext context)
    {
      _key = source._key;
      _repository = source._repository;
      _base = source._base ?? source;
      _feature = source._feature;
      _context = context;
    }

    public IFeature WithContext(IClientContext context) => new FeatureStateBaseHolder(this, context);

    public event EventHandler<IFeature> FeatureUpdateHandler
    {
      add
      {
        if (_base != null) _base.FeatureUpdateHandler += value;
        else _handler += value;
      }
      remove
      {
        if (_base != null) _base.FeatureUpdateHandler -= value;
        else _handler -= value;
      }
    }

    internal FeatureState State
    {
      get => _feature;
      set => _feature = value;
    }

    internal void TriggerUpdate()
    {
      try
      {
        _handler?.Invoke(this, this);
      }
      catch (Exception e)
      {
        Log.Error(this, $"featurehub: an update handler of {FeatureStateJson.Named(_key)} failed: {e.Message}");
      }
    }

    private object GetValue(FeatureValueType? type)
    {
      var feature = _feature;
      return type == null || feature?.Type != type
        ? null
        : _repository.Evaluate(feature,
          feature.Strategies?.Count > 0 ? EvaluationAttributes.From(_context) : null).Value;
    }

    public bool Exists => _feature != null;
    public bool IsLocked => _feature?.L == true;
    public bool? BooleanValue => JsConvert.ToBool(GetValue(FeatureValueType.BOOLEAN));
    public string StringValue => JsConvert.ToWire(GetValue(FeatureValueType.STRING));
    public double? NumberValue => JsConvert.StrictNumber(GetValue(FeatureValueType.NUMBER));
    public string JsonValue => JsConvert.ToWire(GetValue(FeatureValueType.JSON));
    public string Key => _feature?.Key;
    public FeatureValueType? Type => _feature?.Type;
    public object Value => GetValue(_feature?.Type);
    public bool IsEnabled => BooleanValue == true;
    public bool IsSet => Value != null;
    public long? Version => _feature?.VarVersion;
  }

  public interface IFeatureHubRepository
  {
    IFeature GetFeature(string key);

    IFeature this[string name] { get; }
    bool IsEnabled(string name);

    event EventHandler<Readyness> ReadynessHandler;
    event EventHandler<IFeatureHubRepository> NewFeatureHandler;
    Readyness Readyness { get; }
    bool Exists(string key);
  }

  public interface IFeatureRepositoryContext: IFeatureHubRepository
  {
    bool ServerSideEvaluation { set; get; }
    void Notify(SSEResultState state, string data);
    void NotReady();
    void UpdateFeatures(IEnumerable<FeatureState> states);
  }

  public abstract class AbstractFeatureHubRepository : IFeatureHubRepository
  {
    public abstract IFeature GetFeature(string key);

    public IFeature this[string name] => GetFeature(name);

    public bool IsEnabled(string name)
    {
      return GetFeature(name).IsEnabled;
    }

    public abstract event EventHandler<Readyness> ReadynessHandler;
    public abstract event EventHandler<IFeatureHubRepository> NewFeatureHandler;
    public abstract Readyness Readyness { get; }
    public abstract bool Exists(string key);
  }


  /// <summary>
  /// The features held in memory. Changes are made under a lock, and listeners are told, in order, outside it.
  /// </summary>
  public class FeatureHubRepository : AbstractFeatureHubRepository, IFeatureRepositoryContext
  {
    private readonly ConcurrentDictionary<string, FeatureStateBaseHolder> _features =
      new ConcurrentDictionary<string, FeatureStateBaseHolder>();

    private readonly object _lock = new object();
    private readonly OrderedDispatcher _events = new OrderedDispatcher();
    private readonly OrderedDispatcher _updates = new OrderedDispatcher();
    // the SDK's own listeners are told on their own, as one of the application's can block the others
    private readonly OrderedDispatcher _providerEvents = new OrderedDispatcher();
    private readonly OrderedDispatcher _storeUpdates = new OrderedDispatcher();
    private readonly List<ProviderListener> _providers = new List<ProviderListener>();
    private readonly List<Action<FeatureUpdate>> _stores = new List<Action<FeatureUpdate>>();
    private readonly List<Action<ConnectionEvent>> _connectionListeners = new List<Action<ConnectionEvent>>();
    private readonly List<Action<FeatureUpdate>> _updateListeners = new List<Action<FeatureUpdate>>();
    private readonly ApplyFeature _applyFeature;

    private volatile KeyValuePair<IValueInterceptor, bool>[] _interceptors =
      new KeyValuePair<IValueInterceptor, bool>[0];

    private volatile Readyness _readyness = Readyness.NotReady;
    private bool _hasFeatures;
    private bool _connectionFailed;
    private bool _environmentStale;
    private int _connection; // counts those that have replaced another
    private int _changes;
    private int _readynessChange; // the one that last changed it
    private bool _startsAfresh; // the connection that stopped has been replaced, and the new one's features are to come
    private ContextOf _contextHeldFor; // as it was then, if the features held are for it, though it was left meanwhile
    private Said _said;
    // The context features are wanted for. It is only decided once ContextChanging, or features, say so: until then it is
    // what the first connection asked for.
    private volatile ContextOf _context;
    private bool _contextDecided;
    private ContextOf _featuresContext; // whose features are held
    private long _featureHubUpdates;
    private long _featureHubSets;
    private bool _featureHubHasSentAll;
    private bool _featureHubHasAnswered; // with a full set, for any context
    private bool _onlySourceHasLoaded;
    private TaskCompletionSource<bool> _stateChanged = NewSignal();

    public override event EventHandler<Readyness> ReadynessHandler;
    public override event EventHandler<IFeatureHubRepository> NewFeatureHandler;

    /// <summary>
    /// The keys of features that were added, removed or changed, after the first set of features. Values that are only
    /// different because they are for a new context are not a change.
    /// </summary>
    public event EventHandler<IReadOnlyCollection<string>> FeaturesChangedHandler;

    public override Readyness Readyness => _readyness;

    public FeatureHubRepository() : this(new ApplyFeature(new PercentageMurmur3Calculator(), new MatcherRegistry()))
    {
    }

    public FeatureHubRepository(ApplyFeature applyFeature)
    {
      _applyFeature = applyFeature;
    }

    public bool ServerSideEvaluation { get; set; }

    /// <summary>
    /// True once the connection has permanently failed, until another replaces it. Features already held are kept.
    /// </summary>
    public bool ConnectionFailed
    {
      get
      {
        lock (_lock) return _connectionFailed;
      }
    }

    /// <summary>
    /// True once FeatureHub has said it will not update this environment again, until another connection replaces the one
    /// it said so to.
    /// </summary>
    public bool EnvironmentStale
    {
      get
      {
        lock (_lock) return _environmentStale;
      }
    }

    /// <summary>
    /// Nothing will fetch features again, unless another connection replaces this one.
    /// </summary>
    internal bool StoppedForGood
    {
      get
      {
        lock (_lock) return _connectionFailed || _environmentStale;
      }
    }

    /// <summary>
    /// Has there ever been a full set of features?
    /// </summary>
    internal bool HasFeatures
    {
      get
      {
        lock (_lock) return _hasFeatures;
      }
    }

    /// <summary>
    /// How many updates FeatureHub has sent.
    /// </summary>
    internal long FeatureHubUpdates
    {
      get
      {
        lock (_lock) return _featureHubUpdates;
      }
    }

    /// <summary>
    /// How many full sets FeatureHub, or a connection of the application's own, has sent. Not those of stores.
    /// </summary>
    internal long FeatureHubSets
    {
      get
      {
        lock (_lock) return _featureHubSets;
      }
    }

    #region listeners

    /// <summary>
    /// Calls the listener once for each event, after any change of readyness it causes. Events that have already
    /// happened are told straight away. A connection that replaces another can have events of its own. Dispose of the
    /// result to stop listening.
    /// </summary>
    public IDisposable AddConnectionEventListener(Action<ConnectionEvent> listener)
    {
      if (listener == null) throw new ArgumentNullException(nameof(listener));

      lock (_lock)
      {
        _connectionListeners.Add(listener);
        if (_connectionFailed) Tell(listener, ConnectionEvent.ConnectionFailed);
        if (_environmentStale) Tell(listener, ConnectionEvent.EnvironmentStale);
      }

      _events.Drain();
      return new Subscription(() =>
      {
        lock (_lock) _connectionListeners.Remove(listener);
      });
    }

    /// <summary>
    /// Follows every update as it arrives, with where it came from, as a feature store does. Listeners are called in
    /// order, on another thread. Dispose of the result to stop listening.
    /// </summary>
    public IDisposable AddFeatureUpdateListener(Action<FeatureUpdate> listener)
    {
      if (listener == null) throw new ArgumentNullException(nameof(listener));

      lock (_lock) _updateListeners.Add(listener);
      return new Subscription(() =>
      {
        lock (_lock) _updateListeners.Remove(listener);
      });
    }

    /// <summary>
    /// Follows every update, as AddFeatureUpdateListener does, whatever the application's listeners do.
    /// </summary>
    /// <param name="before">how many updates from FeatureHub there were before those the listener is told of</param>
    internal IDisposable Follow(Action<FeatureUpdate> listener, out long before)
    {
      lock (_lock)
      {
        before = _featureHubUpdates;
        _stores.Add(listener);
      }

      return new Subscription(() =>
      {
        lock (_lock) _stores.Remove(listener);
      });
    }

    /// <summary>
    /// An OpenFeature provider's. What it does must wait for nothing.
    /// </summary>
    internal sealed class ProviderListener
    {
      public Action<ConnectionEvent, int> Stopped; // with the connection it is about, for IsConnection
      public Action Ready;
      public Action<IReadOnlyCollection<string>> FeaturesChanged;
    }

    /// <summary>
    /// Tells a provider what the application's listeners are told, even while one of those is blocked.
    /// </summary>
    internal IDisposable Follow(ProviderListener provider)
    {
      lock (_lock)
      {
        _providers.Add(provider);
        if (_connectionFailed) Tell(provider, ConnectionEvent.ConnectionFailed);
        if (_environmentStale) Tell(provider, ConnectionEvent.EnvironmentStale);
      }

      _providerEvents.DrainHere();
      return new Subscription(() =>
      {
        lock (_lock) _providers.Remove(provider);
      });
    }

    /// <summary>
    /// Overrides features' values. Interceptors are asked in the order they are added.
    /// </summary>
    /// <param name="allowLockOverride">if false, features that are locked are not overridden</param>
    public void AddValueInterceptor(IValueInterceptor interceptor, bool allowLockOverride = true)
    {
      if (interceptor == null) throw new ArgumentNullException(nameof(interceptor));

      lock (_lock)
      {
        _interceptors = _interceptors
          .Concat(new[] {new KeyValuePair<IValueInterceptor, bool>(interceptor, allowLockOverride)}).ToArray();
      }
    }

    private sealed class Subscription : IDisposable
    {
      private Action _remove;

      public Subscription(Action remove)
      {
        _remove = remove;
      }

      public void Dispose() => Interlocked.Exchange(ref _remove, null)?.Invoke();
    }

    private void SetReadyness(Readyness readyness)
    {
      if (_readyness == readyness) return;

      _readyness = readyness;
      var change = _readynessChange = _changes;
      if (readyness == Readyness.Ready)
      {
        foreach (var provider in _providers.ToArray())
        {
          _providerEvents.Enqueue(() =>
          {
            if (IsStillSo(readyness, change)) provider.Ready();
          });
        }
      }

      _events.Enqueue(() =>
      {
        try
        {
          foreach (var listener in ReadynessHandler?.GetInvocationList() ?? new Delegate[0])
          {
            // which the last listener can have seen to
            if (!IsStillSo(readyness, change)) return;

            ((EventHandler<Readyness>) listener)(this, readyness);
          }
        }
        catch (Exception e)
        {
          Log.Exception(this, $"Failed to indicate readyness change to {readyness}", e);
        }
      });
    }

    // What no longer is so is not told: what is so now is queued after it. One change can go through two, and both are told.
    private bool IsStillSo(Readyness readyness, int change)
    {
      lock (_lock) return _readyness == readyness || _readynessChange == change;
    }

    private void TriggerNewUpdate()
    {
      try
      {
        NewFeatureHandler?.Invoke(this, this);
      }
      catch (Exception e)
      {
        Log.Exception(this, "Failed to indicate trigger new feature change.", e);
      }
    }

    private void Broadcast(ConnectionEvent connectionEvent)
    {
      foreach (var provider in _providers.ToArray()) Tell(provider, connectionEvent);
      foreach (var listener in _connectionListeners.ToArray()) Tell(listener, connectionEvent);
    }

    private void Tell(ProviderListener provider, ConnectionEvent connectionEvent)
    {
      var connection = _connection;
      _providerEvents.Enqueue(() =>
      {
        if (IsConnection(connection)) provider.Stopped(connectionEvent, connection);
      });
    }

    // unless another connection has replaced the one it is about by then
    private void Tell(Action<ConnectionEvent> listener, ConnectionEvent connectionEvent)
    {
      var connection = _connection;
      _events.Enqueue(() =>
      {
        if (IsConnection(connection)) listener(connectionEvent);
      });
    }

    /// <summary>
    /// The connection there is now, for IsConnection.
    /// </summary>
    internal int Connection
    {
      get
      {
        lock (_lock) return _connection;
      }
    }

    /// <summary>
    /// Has the connection there is now brought features up to date (or a store has), and not stopped since?
    /// </summary>
    internal bool HasRecovered
    {
      get
      {
        lock (_lock) return !_startsAfresh && !_connectionFailed && !_environmentStale;
      }
    }

    /// <summary>
    /// Is it still this one, as no other has replaced it?
    /// </summary>
    internal bool IsConnection(int connection)
    {
      lock (_lock) return _connection == connection;
    }

    private void Publish(FeatureUpdateKind kind, IReadOnlyList<FeatureState> features, string source)
    {
      if (IsFeatureHub(source)) _featureHubUpdates++;

      var update = new FeatureUpdate(kind, features, source ?? FeatureSources.Edge);
      foreach (var listener in _updateListeners.ToArray())
      {
        _updates.Enqueue(() => listener(update));
      }

      foreach (var store in _stores.ToArray())
      {
        _storeUpdates.Enqueue(() => store(update));
      }
    }

    /// <summary>
    /// Makes a change under the lock, then tells the listeners.
    /// </summary>
    private void Change(Action change)
    {
      TaskCompletionSource<bool> changed;
      lock (_lock) changed = Changing(change);

      // before the listeners are told, as one can wait for another thread that waits for this
      changed.TrySetResult(true);
      _storeUpdates.DrainInBackground();
      TellListeners();
      _updates.DrainInBackground();
    }

    private TaskCompletionSource<bool> Changing(Action change)
    {
      _changes++;
      change();
      var changed = _stateChanged;
      _stateChanged = NewSignal();
      return changed;
    }

    #endregion

    #region updates

    public void UpdateFeatures(IEnumerable<FeatureState> features) => UpdateFeatures(features, FeatureSources.Edge);

    /// <summary>
    /// Replaces all the features held with these.
    /// </summary>
    /// <param name="source">FeatureSources.Edge for a connection. A name that ends in "-store" is a feature store's, whose
    /// features are not taken for FeatureHub's answer</param>
    public void UpdateFeatures(IEnumerable<FeatureState> features, string source) =>
      UpdateFeatures(features, source, null);

    /// <param name="from">what sent the features, if it can be replaced or is sent the context: features for one that has
    /// since changed are ignored</param>
    /// <returns>false if they were ignored</returns>
    internal bool UpdateFeatures(IEnumerable<FeatureState> features, string source, Sender from) =>
      Replace(features, source, () => IsCurrent(from),
        IsFeatureHub(source) ? Replaces.OtherFeatures : Replaces.OlderVersions);

    private static bool IsFeatureHub(string source) => !FeatureSources.IsStore(source);

    /// <summary>
    /// Replaces all the features held with these, whatever their versions, as nothing else is a source of them.
    /// </summary>
    internal void LoadOnlySource(IEnumerable<FeatureState> features, string source) =>
      Replace(features, source, () => _onlySourceHasLoaded = true, Replaces.Everything);

    /// <summary>
    /// Replaces all the features held with a file's, unless FeatureHub has sent its own, whatever the context, or they
    /// have been loaded from the only source there is.
    /// </summary>
    internal bool LoadBeforeFeatureHub(IEnumerable<FeatureState> features, string source) =>
      Replace(features, source, () => !_featureHubHasAnswered && !_onlySourceHasLoaded, Replaces.OlderVersions);

    /// <summary>
    /// Replaces all the features held with stored ones, unless FeatureHub has sent something the store has not seen.
    /// </summary>
    /// <param name="seen">how many updates from FeatureHub there have been, as far as the store knows</param>
    internal bool LoadStored(IEnumerable<FeatureState> features, string source, long seen) =>
      Replace(features, source, () => _featureHubUpdates == seen, Replaces.OlderVersions);

    /// <summary>
    /// What a feature replaces, of those held with its key.
    /// </summary>
    private enum Replaces
    {
      OlderVersions,

      /// <summary>
      /// Also one with another id, whatever its version: it was deleted, and this one made with the same key.
      /// </summary>
      OtherFeatures,
      Everything
    }

    /// <returns>false if they were ignored</returns>
    private bool Replace(IEnumerable<FeatureState> features, string source, Func<bool> isCurrent, Replaces replaces)
    {
      if (features == null)
      {
        Log.Error(this, "featurehub: ignoring features that are not a list");
        return false;
      }

      var states = features.Where(f => f?.Key != null && f.Type != 0).ToList();

      var used = false;
      Change(() =>
      {
        if (!(used = isCurrent())) return;

        var changes = new Changes();
        // whatever the versions, the first set for a new context replaces all of the last one's
        var isNewContext = HoldsLastContexts;
        var applies = isNewContext ? Replaces.Everything : replaces;
        var isStoresCopy = IsStoresCopy(applies, source);
        // an old copy of a feature says nothing if there is a newer one with it
        var current = isStoresCopy ? NewestOfEach(states) : states;
        // before one is chosen for each key, as another feature can have the key that one of these gave up
        var outOfDate = isStoresCopy ? RenamedSince(current) : new HashSet<FeatureState>();
        // Several environments can have the same key: the highest version is used, then the last. A store is for one,
        // and adds to the end, so its last is the one made again.
        var byKey = new Dictionary<string, FeatureState>();
        foreach (var feature in current.Where(f => !outOfDate.Contains(f)))
        {
          if (replaces != Replaces.OtherFeatures || !byKey.TryGetValue(feature.Key, out var other) ||
              feature.VarVersion >= other.VarVersion)
          {
            byKey[feature.Key] = feature;
          }
        }

        var ignored = Apply(byKey.Values.Concat(outOfDate), changes, applies, source);

        foreach (var held in _features)
        {
          // one that is here under another key, from before it was renamed, is not left out
          if (held.Value.State != null && !byKey.ContainsKey(held.Key) && !ignored.Contains(held.Value.State.Id))
          {
            Remove(held.Value, changes);
          }
        }

        var first = !_hasFeatures;
        _hasFeatures = true;
        _featureHubHasSentAll |= IsFeatureHub(source);
        _featureHubHasAnswered |= IsFeatureHub(source);
        _featuresContext = ContextWanted;

        // Failed is final, and nothing brings the features up to date once the connection has stopped
        if (_readyness != Readyness.Failed)
        {
          if (!_connectionFailed && !_environmentStale || _readyness == Readyness.NotReady)
          {
            SetReadyness(Readyness.Ready);
          }

          if (_connectionFailed || _environmentStale)
          {
            SetReadyness(Readyness.Stale);
          }
        }

        _startsAfresh = false;
        _said.Sets++;
        if (IsFeatureHub(source)) _featureHubSets++;

        Tell(changes, first);
        Publish(FeatureUpdateKind.FeaturesReceived, states, source);
      });
      return used;
    }

    /// <summary>
    /// Adds or updates one feature.
    /// </summary>
    public void UpdateFeature(FeatureState feature, string source = FeatureSources.Edge) =>
      UpdateFeature(feature, source, null);

    /// <returns>false if it was ignored</returns>
    internal bool UpdateFeature(FeatureState feature, string source, Sender from)
    {
      if (feature?.Key == null || feature.Type == 0)
      {
        Log.Error(this, "featurehub: ignoring a feature with no key or type");
        return false;
      }

      var used = false;
      Change(() =>
      {
        if (!(used = IsCurrent(from))) return;

        var changes = new Changes();
        if (HoldsLastContexts) used = false;
        else Apply(new[] {feature}, changes, Replaces.OlderVersions, source);
        Tell(changes, !_hasFeatures);
        Publish(FeatureUpdateKind.FeatureReceived, new[] {feature}, source);
      });
      return used;
    }

    /// <summary>
    /// Removes one feature, by its id. If it or the one held has none, by its key.
    /// </summary>
    public void DeleteFeature(FeatureState feature, string source = FeatureSources.Edge) =>
      DeleteFeature(feature, source, null);

    /// <returns>false if it was ignored</returns>
    internal bool DeleteFeature(FeatureState feature, string source, Sender from)
    {
      if (feature == null) return false;

      var used = false;
      Change(() =>
      {
        if (!(used = IsCurrent(from))) return;

        // whatever its key is now, as it may have been renamed
        var holders = string.IsNullOrEmpty(feature.Id)
          ? new List<FeatureStateBaseHolder>()
          : _features.Values.Where(h => h.State?.Id == feature.Id).ToList();

        // the same key with another id was made again since, and a late delete of the old one is not for it
        if (holders.Count == 0 && feature.Key != null && _features.TryGetValue(feature.Key, out var sameKey) &&
            sameKey.State != null && (string.IsNullOrEmpty(feature.Id) || string.IsNullOrEmpty(sameKey.State.Id)))
        {
          holders.Add(sameKey);
        }

        var changes = new Changes();
        if (HoldsLastContexts) used = false;
        else foreach (var holder in holders) Remove(holder, changes);
        Tell(changes, !_hasFeatures);
        Publish(FeatureUpdateKind.FeatureDeleted, new[] {feature}, source);
      });
      return used;
    }

    private sealed class Changes
    {
      public bool Any;
      public readonly HashSet<string> Keys = new HashSet<string>();
    }

    /// <summary>
    /// A change of context. Each counts on its own, so after a change and back again there are two for the same header:
    /// compare the objects to tell if what arrives is still wanted.
    /// </summary>
    internal sealed class ContextOf
    {
      public readonly string Header;
      public ContextOf(string header) => Header = header;
    }

    /// <summary>
    /// Whether another connection has replaced this one.
    /// </summary>
    internal sealed class Replacement
    {
      public volatile bool Made;
    }

    /// <summary>
    /// From now on nothing its connection brings is used. It waits for what is being used already.
    /// </summary>
    internal void Replaced(Replacement replacement)
    {
      lock (_lock) replacement.Made = true;
    }

    /// <summary>
    /// How many times connections have said each of these.
    /// </summary>
    internal struct Said
    {
      public int Sets;
      public int Failures;
      public int Stales;
    }

    internal Said SaidSoFar
    {
      get
      {
        lock (_lock) return _said;
      }
    }

    /// <summary>
    /// Another connection replaces the last one. If that had stopped for good this one has not, so features are fetched
    /// again. Those held are used until then. Call TellListeners afterwards, with no lock.
    /// </summary>
    /// <param name="before">what had been said before the new one was made, if that was just now. Since then it can have
    /// said something of itself, which stays true</param>
    internal void StartAfresh(Said? before = null)
    {
      TaskCompletionSource<bool> changed;
      lock (_lock)
      {
        changed = Changing(() =>
        {
          _connection++;
          if (!_connectionFailed && !_environmentStale) return;

          var since = before ?? _said;
          _connectionFailed = _environmentStale = false;
          _startsAfresh = _said.Sets == since.Sets;
          _contextHeldFor = _featuresContext?.Header == ContextWanted?.Header ? ContextWanted : null;
          // a store can have brought features since it failed
          if (_readyness == Readyness.Failed) SetReadyness(_hasFeatures ? Readyness.Stale : Readyness.NotReady);
          if (!_startsAfresh) SetReadyness(Readyness.Ready);
          // nobody has been told of this yet: see HoldEvents
          if (_said.Failures != since.Failures) Failed();
          if (_said.Stales != since.Stales) BecomeStale();
        });
      }

      changed.TrySetResult(true);
    }

    /// <summary>
    /// The connection that was being made could not be, so what was true of the last one stays so. If this one brought
    /// features first, nothing will bring them up to date. Call TellListeners afterwards, with no lock.
    /// </summary>
    internal void CouldNotBeMade(Said before)
    {
      TaskCompletionSource<bool> changed;
      lock (_lock)
      {
        changed = Changing(() =>
        {
          if (_said.Sets != before.Sets && _readyness == Readyness.Failed) SetReadyness(Readyness.Stale);
        });
      }

      changed.TrySetResult(true);
    }

    /// <summary>
    /// Has whatever waits for a change look again.
    /// </summary>
    internal void Wake()
    {
      TaskCompletionSource<bool> changed;
      lock (_lock) changed = Changing(() => { });
      changed.TrySetResult(true);
    }

    internal void TellListeners()
    {
      _providerEvents.DrainHere();
      _events.Drain();
    }

    /// <summary>
    /// Has what this thread does tell listeners nothing until the result is disposed of. Call TellListeners after that.
    /// </summary>
    internal IDisposable Later() => _events.Later();

    internal Task TellListenersInTime()
    {
      _providerEvents.DrainHere();
      return _events.DrainInTime();
    }

    /// <summary>
    /// Tells nobody anything until this is released, on any thread, as a connection is being made with a lock. Call
    /// TellListeners after that.
    /// </summary>
    internal void HoldEvents()
    {
      _events.Hold();
      _providerEvents.Hold();
    }

    internal void ReleaseEvents()
    {
      _events.Release();
      _providerEvents.Release();
    }

    /// <summary>
    /// Does this once the listeners have been told of everything so far.
    /// </summary>
    internal void OnceTold(Action action) => _events.Enqueue(action);

    /// <summary>
    /// Waits until FeatureHub has sent something since, or never will.
    /// </summary>
    internal Task WaitForUpdate(long since, CancellationToken cancel) =>
      WaitUntil(() => _featureHubUpdates != since || _connectionFailed || _environmentStale, Timeout.InfiniteTimeSpan, cancel);

    /// <summary>
    /// A request or stream of a connection.
    /// </summary>
    internal sealed class Sender
    {
      /// <summary>
      /// What it is for. Null if the context is not sent.
      /// </summary>
      public readonly ContextOf Context;

      /// <summary>
      /// Is nothing it brings wanted, as its connection has been replaced or closed?
      /// </summary>
      public bool IsUnwanted => _unwanted.IsCancellationRequested || _replacement?.Made == true;

      private readonly CancellationToken _unwanted;
      private readonly Replacement _replacement;

      public Sender(ContextOf context, CancellationToken unwanted, Replacement replacement)
      {
        Context = context;
        _unwanted = unwanted;
        _replacement = replacement;
      }
    }

    /// <summary>
    /// What a connection is to ask for now. The same header can be another context: see ContextOf. It takes no lock.
    /// </summary>
    internal ContextOf ContextToAskFor => ContextFor(HeaderToAskFor);

    /// <summary>
    /// What a request that is about to be made with this header is for. It takes no lock.
    /// </summary>
    internal ContextOf ContextFor(string header)
    {
      var asked = new ContextOf(header);
      var current = Interlocked.CompareExchange(ref _context, asked, null) ?? asked;
      return current.Header == header ? current : asked; // which is never the current one
    }

    private ContextOf ContextWanted => _contextDecided ? _context : null;

    /// <summary>
    /// Are the features held the last context's, as the full set for the new one has not arrived? They are still read,
    /// so nothing of the new context's goes among them.
    /// </summary>
    private bool HoldsLastContexts => _hasFeatures && _featuresContext != ContextWanted;

    private bool IsCurrent(Sender from)
    {
      if (!IsNotSuperseded(from)) return false;
      if (from?.Context == null || _contextDecided) return true;

      _contextDecided = true;
      if (_hasFeatures) _featuresContext = _context; // from a store, so the first context's
      return true;
    }

    /// <summary>
    /// As IsCurrent, for what does not bring features, so does not decide whose they are.
    /// </summary>
    private bool IsNotSuperseded(Sender from) => from == null ||
      !from.IsUnwanted && (from.Context == null || _context == from.Context);

    private sealed class Incoming
    {
      public FeatureState Feature;
      public FeatureStateBaseHolder Holder;

      /// <summary>
      /// What holds this feature under another key, which it had until it was renamed. Null if nothing does.
      /// </summary>
      public FeatureStateBaseHolder From;
    }

    /// <summary>
    /// FeatureHub renames a feature, or changes its type, without a new version. A store can still have it as it was.
    /// </summary>
    private bool IsStoresCopy(Replaces replaces, string source) =>
      _featureHubHasSentAll && replaces == Replaces.OlderVersions && !IsFeatureHub(source);

    private Dictionary<string, FeatureStateBaseHolder> HeldById()
    {
      var held = new Dictionary<string, FeatureStateBaseHolder>();
      foreach (var holder in _features.Values)
      {
        if (!string.IsNullOrEmpty(holder.State?.Id)) held[holder.State.Id] = holder;
      }

      return held;
    }

    /// <summary>
    /// Without any that the same feature is newer than, in the order they came.
    /// </summary>
    private static List<FeatureState> NewestOfEach(IReadOnlyCollection<FeatureState> features)
    {
      var newest = new Dictionary<string, long>();
      foreach (var feature in features.Where(f => !string.IsNullOrEmpty(f.Id)))
      {
        if (!newest.TryGetValue(feature.Id, out var version) || feature.VarVersion > version) newest[feature.Id] = feature.VarVersion;
      }

      return features.Where(f => string.IsNullOrEmpty(f.Id) || f.VarVersion == newest[f.Id]).ToList();
    }

    /// <summary>
    /// Those that are held under another key, and are no newer. And any with the key that one of those is held under, as it
    /// is still in use: they are ignored too, though they count as in the set.
    /// </summary>
    private HashSet<FeatureState> RenamedSince(IReadOnlyCollection<FeatureState> features)
    {
      var held = HeldById();
      var renamed = new HashSet<FeatureState>(features.Where(f => !string.IsNullOrEmpty(f.Id) &&
        held.TryGetValue(f.Id, out var holder) && f.VarVersion <= holder.State.VarVersion &&
        !(_features.TryGetValue(f.Key, out var sameKey) && sameKey.State?.Id == f.Id)));
      var inUse = new HashSet<string>(renamed.Select(f => held[f.Id].State.Key));
      renamed.UnionWith(features.Where(f => inUse.Contains(f.Key) && _features[f.Key].State.Id != f.Id));
      return renamed;
    }

    /// <summary>
    /// Adds or replaces features, each with a different key, but for a store's that are out of date. A feature is its id: one held under another key has been
    /// renamed, and moves.
    /// </summary>
    /// <returns>the ids of those that are older than what is held, so are not used</returns>
    private HashSet<string> Apply(IEnumerable<FeatureState> features, Changes changes, Replaces replaces, string source)
    {
      var kept = new HashSet<FeatureStateBaseHolder>();
      var held = HeldById();

      var incoming = features.Select(feature =>
      {
        var holder = Holder(feature.Key);
        FeatureStateBaseHolder from = null;
        if (!string.IsNullOrEmpty(feature.Id) && holder.State?.Id != feature.Id) held.TryGetValue(feature.Id, out from);
        return new Incoming {Feature = feature, Holder = holder, From = from};
      }).ToList();

      if (IsStoresCopy(replaces, source))
      {
        kept.UnionWith(incoming.Where(IsOutOfDate).Select(i => i.From ?? i.Holder));
      }

      // one that stays where it is can be what another cannot replace
      var ignored = new HashSet<string>();
      List<Incoming> older;
      do
      {
        var leaving = new HashSet<FeatureStateBaseHolder>(incoming.Where(i => i.From != null).Select(i => i.From));
        older = incoming.Where(i => kept.Contains(i.From ?? i.Holder) || kept.Contains(i.Holder) ||
                                    IsOlder(i, leaving, replaces)).ToList();
        foreach (var one in older)
        {
          incoming.Remove(one);
          if (one.From != null) ignored.Add(one.Feature.Id);
        }
      } while (older.Count > 0);

      var keys = new HashSet<string>(incoming.Select(i => i.Feature.Key));
      foreach (var one in incoming)
      {
        Apply(one.Holder, one.Feature, changes);
      }

      foreach (var from in incoming.Select(i => i.From).Where(f => f?.State != null && !keys.Contains(f.State.Key)))
      {
        Remove(from, changes);
      }

      return ignored;
    }

    /// <summary>
    /// Is this one held under another key, and no newer? Or the version held, with another type?
    /// </summary>
    private static bool IsOutOfDate(Incoming one)
    {
      var held = (one.From ?? one.Holder).State;
      return held != null && !string.IsNullOrEmpty(held.Id) && held.Id == one.Feature.Id &&
             (one.From != null ? one.Feature.VarVersion <= held.VarVersion
               : one.Feature.VarVersion == held.VarVersion && held.Type != one.Feature.Type);
    }

    private static bool IsOlder(Incoming one, ICollection<FeatureStateBaseHolder> leaving, Replaces replaces)
    {
      if (replaces == Replaces.Everything) return false;

      var feature = one.Feature;
      if (one.From != null)
      {
        if (replaces == Replaces.OtherFeatures) return false;
        if (one.From.State.VarVersion > feature.VarVersion) return true;
      }

      var held = one.Holder.State;
      if (held == null || held.VarVersion <= feature.VarVersion) return false;

      var isOther = held.Id != null && feature.Id != null && held.Id != feature.Id;
      return !isOther || replaces != Replaces.OtherFeatures && !leaving.Contains(one.Holder);
    }

    // a server-evaluated feature changes its value with the context, and not its version
    private void Apply(FeatureStateBaseHolder holder, FeatureState feature, Changes changes)
    {
      var held = holder.State;
      var sameFeature = held != null && held.VarVersion == feature.VarVersion && held.Id == feature.Id &&
                        held.Type == feature.Type && (held.L == true) == (feature.L == true) &&
                        SameStrategies(held.Strategies, feature.Strategies);
      var sameValue = held != null && SameValue(held.Value, feature.Value) && held.V == feature.V;
      if (sameFeature && sameValue) return;

      changes.Any = true;
      // until a new context's features have all arrived, a different value is only that context's
      if (!sameFeature || _featuresContext?.Header == ContextWanted?.Header) changes.Keys.Add(feature.Key);
      Replace(holder, feature);
    }

    private void Remove(FeatureStateBaseHolder holder, Changes changes)
    {
      changes.Any = true;
      changes.Keys.Add(holder.State.Key);
      Replace(holder, null);
    }

    private void Replace(FeatureStateBaseHolder holder, FeatureState feature)
    {
      var held = holder.State;
      holder.State = feature;

      // strategies can give another value, as can a percentage of them when only the id changes
      if (!SameValue(held?.Value, feature?.Value) || (held?.L == true) != (feature?.L == true) ||
          !SameStrategies(held?.Strategies, feature?.Strategies) ||
          held?.Id != feature?.Id && feature?.Strategies?.Count > 0)
      {
        _events.Enqueue(holder.TriggerUpdate);
      }
    }

    private void Tell(Changes changes, bool first)
    {
      if (changes.Any)
      {
        _events.Enqueue(TriggerNewUpdate);
      }

      if (!first && changes.Keys.Count > 0)
      {
        foreach (var provider in _providers.ToArray()) _providerEvents.Enqueue(() => provider.FeaturesChanged(changes.Keys));
        _events.Enqueue(() => FeaturesChangedHandler?.Invoke(this, changes.Keys));
      }
    }

    private static bool SameValue(object a, object b) => Equals(a, b) ||
      JsConvert.IsNumber(a) && JsConvert.IsNumber(b) && Equals(JsConvert.StrictNumber(a), JsConvert.StrictNumber(b));

    private static bool SameList<T>(IReadOnlyList<T> a, IReadOnlyList<T> b, Func<T, T, bool> same)
    {
      var count = a?.Count ?? 0;
      if (count != (b?.Count ?? 0)) return false;
      for (var i = 0; i < count; i++)
      {
        if (!same(a[i], b[i])) return false;
      }

      return true;
    }

    private static bool SameStrategies(IReadOnlyList<FeatureRolloutStrategy> a, IReadOnlyList<FeatureRolloutStrategy> b) =>
      ReferenceEquals(a, b) || SameList(a, b, (x, y) => x.Id == y.Id &&
        x.Percentage.GetValueOrDefault() == y.Percentage.GetValueOrDefault() && SameValue(x.Value, y.Value) &&
        SameList(x.PercentageAttributes, y.PercentageAttributes, (p, q) => p == q) &&
        SameList(x.Attributes, y.Attributes, (p, q) => p.Conditional == q.Conditional && p.Type == q.Type &&
          p.FieldName == q.FieldName && SameList(p.Values, q.Values, SameValue)));

    public void Notify(SSEResultState state, string data) => Notify(state, data, null);

    /// <returns>false if the data could not be used, or was for a context that has since changed</returns>
    internal bool Notify(SSEResultState state, string data, Sender from)
    {
      switch (state)
      {
        case SSEResultState.Failure:
          return Fail(from, null);
        case SSEResultState.Features:
        case SSEResultState.Feature:
        case SSEResultState.DeleteFeature:
          return data == null || NotifyFeatures(state, data, from);
        default:
          // bye: the connection is being made again, and the features held are still the latest
          lock (_lock) return IsNotSuperseded(from);
      }
    }

    /// <summary>
    /// The connection has permanently failed, unless it was for a context that has since changed.
    /// </summary>
    /// <param name="stopping">called if it has, before anyone is told, and before the context can change</param>
    /// <returns>false if it was ignored</returns>
    internal bool Fail(Sender from, Action stopping)
    {
      var used = false;
      Change(() =>
      {
        if (!(used = IsNotSuperseded(from))) return;
        stopping?.Invoke();
        _said.Failures++;
        Failed();
      });
      return used;
    }

    private void Failed()
    {
      if (_connectionFailed) return;
      _connectionFailed = true;

      if (!_hasFeatures) SetReadyness(Readyness.Failed);
      else if (_readyness == Readyness.Ready) SetReadyness(Readyness.Stale);

      Broadcast(ConnectionEvent.ConnectionFailed);
    }

    private bool NotifyFeatures(SSEResultState state, string data, Sender from)
    {
      try
      {
        var json = FeatureStateJson.Parse(data);
        switch (state)
        {
          case SSEResultState.Features:
            if (!(json is JArray features)) throw new FormatException("the features are not a list");
            return UpdateFeatures(FeatureStateJson.ReadValid(features), FeatureSources.Edge, from);
          case SSEResultState.Feature:
            return UpdateFeature(FeatureStateJson.Read(json), FeatureSources.Edge, from);
          default:
            return DeleteFeature(FeatureStateJson.ReadDeleted(json), FeatureSources.Edge, from);
        }
      }
      catch (Exception e) when (e is JsonException || e is FormatException)
      {
        Log.Error(this, $"featurehub: ignoring invalid {state} data: {(e is FormatException ? e.Message : "it is not JSON")}");
        return false;
      }
    }

    /// <summary>
    /// The source says this environment will never change again, after its last features.
    /// </summary>
    public void MarkEnvironmentStale() => MarkEnvironmentStale(null, null);

    /// <param name="stopping">as for Fail</param>
    /// <returns>false if it was ignored, as it was for a context that has since changed</returns>
    internal bool MarkEnvironmentStale(Sender from, Action stopping)
    {
      var used = false;
      Change(() =>
      {
        if (!(used = IsNotSuperseded(from))) return;
        stopping?.Invoke();
        _said.Stales++;
        BecomeStale();
      });
      return used;
    }

    private void BecomeStale()
    {
      if (_environmentStale) return;
      _environmentStale = true;
      if (_readyness == Readyness.Ready) SetReadyness(Readyness.Stale);
      _events.Enqueue(() => Log.Warn(this,
        "featurehub: this environment is stale, its features will not be updated again"));
      Broadcast(ConnectionEvent.EnvironmentStale);
    }

    #endregion

    #region contexts

    /// <summary>
    /// The features are being fetched again, for a new context. Those held are kept, and are now Stale.
    /// </summary>
    public void NotReady() => Change(() =>
    {
      if (_readyness == Readyness.Ready) SetReadyness(Readyness.Stale);
    });

    /// <summary>
    /// Features are now wanted for this context (its x-featurehub header).
    /// </summary>
    internal void ContextChanging(string header)
    {
      header = header ?? "";
      Change(() =>
      {
        var first = !_contextDecided;
        _contextDecided = true;
        // the first may already have been asked for
        if (ContextFor(header) == _context)
        {
          if (!first) return;
        }
        else
        {
          _context = new ContextOf(header);
        }

        if (first)
        {
          // any features came from a store, and count as the first context's
          if (_hasFeatures) _featuresContext = _context;
          return;
        }

        // FeatureHub has sent nothing for this one
        _featureHubHasSentAll = false;
        if (_featuresContext?.Header == header && StoppedForGood)
        {
          // back to the context whose features are held: nothing else will be fetched
        }
        else if (_readyness == Readyness.Ready)
        {
          SetReadyness(Readyness.Stale);
        }
      });
    }

    /// <summary>
    /// The context features are wanted for, or null if there has not been one.
    /// </summary>
    internal string HeaderWanted => LastContext?.Header;

    /// <summary>
    /// The context itself, which another with the same header is not: see ContextOf.
    /// </summary>
    internal ContextOf LastContext
    {
      get
      {
        lock (_lock) return ContextWanted;
      }
    }

    /// <summary>
    /// What a connection that has not been given a context is to ask for: empty for none. It takes no lock, as this one can
    /// be held when a connection's is taken.
    /// </summary>
    internal string HeaderToAskFor => _context?.Header ?? "";

    internal enum ContextState
    {
      Waiting,
      Held,
      Unavailable
    }

    /// <summary>
    /// Waits for the features of this context to arrive, and gives the one with this key, or null if there is none. It
    /// is taken as the context is checked, as another's features could arrive straight after.
    /// </summary>
    internal async Task<(ContextState State, FeatureState Feature)> WaitForContext(string header, string key,
      TimeSpan timeout, CancellationToken cancel)
    {
      var state = ContextState.Waiting;
      FeatureState feature = null;
      await WaitUntil(() =>
      {
        state = _hasFeatures && ContextWanted?.Header == header && _featuresContext?.Header == header &&
                (_readyness == Readyness.Ready || StoppedForGood || _startsAfresh && (ContextWanted == _contextHeldFor || !HoldsLastContexts))
          ? ContextState.Held
          // or a listener, say, has changed it to another since
          : StoppedForGood || ContextWanted != null && ContextWanted.Header != header ? ContextState.Unavailable
          : ContextState.Waiting;
        if (state == ContextState.Held && _features.TryGetValue(key, out var holder)) feature = holder.State;
        return state != ContextState.Waiting;
      }, timeout, cancel).ConfigureAwait(false);
      return (state, feature);
    }

    /// <param name="ends">also ends the wait. It is called with the lock</param>
    internal Task WaitWhileFailed(Func<bool> ends, CancellationToken cancel) =>
      WaitUntil(() => _readyness != Readyness.Failed || ends(), Timeout.InfiniteTimeSpan, cancel);

    /// <summary>
    /// Waits until features have arrived, or never will.
    /// </summary>
    /// <returns>false if it is still waiting at the end of the timeout</returns>
    internal Task<bool> WaitUntilSettled(TimeSpan timeout, CancellationToken cancel) => WaitUntil(
      () => _readyness == Readyness.Ready || _readyness == Readyness.Failed ||
            _readyness == Readyness.Stale && StoppedForGood, timeout, cancel);

    private async Task<bool> WaitUntil(Func<bool> condition, TimeSpan timeout, CancellationToken cancel)
    {
      Task expired = null;
      using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel))
      {
        try
        {
          while (true)
          {
            Task changed;
            lock (_lock)
            {
              if (condition()) return true;
              changed = _stateChanged.Task;
            }

            expired = expired ?? Task.Delay(timeout, stop.Token);
            if (await Task.WhenAny(changed, expired).ConfigureAwait(false) == expired)
            {
              cancel.ThrowIfCancellationRequested();
              lock (_lock) return condition();
            }
          }
        }
        finally
        {
          stop.Cancel();
        }
      }
    }

    private static TaskCompletionSource<bool> NewSignal() =>
      new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    #endregion

    #region reading

    private FeatureStateBaseHolder Holder(string key) =>
      _features.GetOrAdd(key, k => new FeatureStateBaseHolder(k, this));

    /// <summary>
    /// The features held, as they were delivered. They are shared: do not change them.
    /// </summary>
    internal List<FeatureState> HeldFeatures()
    {
      lock (_lock) return _features.Values.Select(h => h.State).Where(f => f != null).ToList();
    }

    /// <summary>
    /// The SHA of the ids and versions of the features held.
    /// </summary>
    public string FeaturesSha => FeatureHubSDK.FeaturesSha.Of(HeldFeatures());

    /// <summary>
    /// Evaluates a feature for a context.
    /// </summary>
    /// <returns>null if there is no such feature</returns>
    public FeatureEvaluation Evaluate(string key, EvaluationAttributes context) =>
      _features.TryGetValue(key, out var holder) && holder.State is FeatureState feature
        ? Evaluate(feature, context)
        : null;

    internal FeatureEvaluation Evaluate(FeatureState feature, EvaluationAttributes context, bool intercept = true)
    {
      if (intercept)
      {
        foreach (var interceptor in _interceptors)
        {
          if ((interceptor.Value || feature.L != true) && interceptor.Key.TryGetValue(feature.Key, feature, out var value))
          {
            return new FeatureEvaluation(feature, value, intercepted: true);
          }
        }
      }

      if (feature.Strategies == null || feature.Strategies.Count == 0)
      {
        return new FeatureEvaluation(feature, feature.Value, string.IsNullOrEmpty(feature.V) ? null : feature.V);
      }

      var applied = _applyFeature.Apply(feature.Strategies, feature.Id, context);
      return applied.Matched
        ? new FeatureEvaluation(feature, applied.Value, applied.StrategyId, applied.Split)
        : new FeatureEvaluation(feature, feature.Value);
    }

    public IFeature FeatureState(string key) => Holder(key);

    public override bool Exists(string key) => _features.TryGetValue(key, out var holder) && holder.Exists;

    public override IFeature GetFeature(string key) => Holder(key);

    public bool IsSet(string key) => Holder(key).IsSet;

    #endregion
  }
}
