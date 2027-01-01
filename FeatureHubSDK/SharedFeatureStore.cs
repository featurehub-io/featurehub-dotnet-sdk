using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IO.FeatureHub.SSE.Model;

namespace FeatureHubSDK
{
  public class SharedFeatureStoreOptions
  {
    /// <summary>
    /// What the names of the keys start with.
    /// </summary>
    public string Prefix { get; set; } = "featurehub";

    /// <summary>
    /// How long to wait before retrying a write that failed, or that another process interrupted.
    /// </summary>
    public TimeSpan Backoff { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How many times to try a write.
    /// </summary>
    public int RetryUpdateCount { get; set; } = 10;

    /// <summary>
    /// How often to look for what other processes have written. If not set, every 5 minutes, or every 5 seconds in
    /// read-only mode (EdgeFeatureHubConfig.ReadOnly), where that is the only way changes arrive.
    /// </summary>
    public TimeSpan? RefreshInterval { get; set; }
  }

  /// <summary>
  /// A store that shares one copy of an environment's features between processes (feature-store.yaml redis_store and
  /// memcache_store). This has the rules for what is read, merged and written; what derives from it has the server's
  /// commands. It needs a client-evaluated API key.
  /// </summary>
  public abstract class SharedFeatureStore : IFeatureStore
  {
    /// <summary>
    /// What the server holds.
    /// </summary>
    protected sealed class StoredFeatures
    {
      /// <summary>
      /// Null if there are none, or they cannot be read.
      /// </summary>
      public IReadOnlyList<FeatureState> Features { get; }

      /// <summary>
      /// The features' SHA.
      /// </summary>
      public string Sha { get; }

      /// <summary>
      /// Says which version this is, so a write only replaces what was read. Null if there is nothing there.
      /// </summary>
      public object Token { get; }

      public StoredFeatures(IReadOnlyList<FeatureState> features, string sha, object token)
      {
        Features = features;
        Sha = sha;
        Token = token;
      }
    }

    protected enum WriteResult
    {
      Written,

      /// <summary>
      /// Another process has written, or the features have gone, since they were read.
      /// </summary>
      Interrupted,

      /// <summary>
      /// The server will never take a set this large.
      /// </summary>
      TooLarge
    }

    private readonly string _name;
    private readonly string _source;
    private readonly bool _isCache;
    private readonly SharedFeatureStoreOptions _options;
    private readonly object _lock = new object();
    private readonly CancellationTokenSource _closing = new CancellationTokenSource();

    private FeatureHubRepository _repository;
    private IDisposable _subscription;
    private Timer _timer;
    private Task _last = Task.CompletedTask;
    private int _refreshing;
    private volatile bool _closed;
    private volatile bool _opened;
    private volatile bool _abandoned;
    private volatile bool _readOnly;

    // the rest is only used by the operations, which run one at a time
    private long _handled;
    private readonly Dictionary<string, long> _again = new Dictionary<string, long>(); // whose stored copies are replaced at this same version
    private long _whileConnecting; // how many updates had arrived by the time it had connected
    private bool _skipped;
    private bool _hasRead;

    // The write that the first read makes, or the one for what FeatureHub sent while connecting, has not succeeded yet.
    // Until it does nothing is loaded, as it may have what that removes.
    private bool _owed;

    // Has this process ever read features from the server, or written any? If not, it cannot bring back one that another
    // process has deleted.
    private bool _hasSeenFeatures;
    private bool _onlySeen; // what is remembered of the server comes from writes that read it and then failed
    private bool _tooLarge; // so there is no use in trying again, until FeatureHub changes them

    private string _lastSha;
    private IReadOnlyList<FeatureState> _lastFeatures;
    private IReadOnlyList<FeatureState> _knownFeatures;

    // What FeatureHub has sent that the server does not have: a refresh must not undo it. The features removed are kept
    // with the version last seen, as one with a later version has been made again.
    private readonly Dictionary<string, FeatureState> _unwritten = new Dictionary<string, FeatureState>();
    private readonly Dictionary<string, long> _unremoved = new Dictionary<string, long>();

    // What FeatureHub has sent this process. It does not give a feature a new version when it is renamed, or its type
    // changes, so the server may still have it as it was.
    private readonly Dictionary<string, FeatureState> _sent = new Dictionary<string, FeatureState>();

    /// <param name="name">the server's, for messages</param>
    /// <param name="source">what updates from this store are marked with</param>
    /// <param name="isCache">true if the server is expected to lose the features. What other processes wrote, found when
    /// this one writes, is then also used to write them again.</param>
    protected SharedFeatureStore(string name, string source, bool isCache, SharedFeatureStoreOptions options)
    {
      _name = name;
      _source = source;
      _isCache = isCache;
      _options = options;
      if (string.IsNullOrEmpty(options.Prefix) || options.Backoff < TimeSpan.Zero || options.RetryUpdateCount < 1 ||
          options.RefreshInterval <= TimeSpan.Zero)
      {
        throw new FeatureHubConfigurationException($"The {name} store's options are invalid.");
      }
    }

    /// <summary>
    /// Why the features cannot be kept under this name, or null if they can.
    /// </summary>
    protected virtual string Refuses(string name) => null;

    /// <summary>
    /// Gets ready to read and write. A server that cannot be reached yet is not an error.
    /// </summary>
    /// <param name="name">the prefix and environment's id, which the keys are made from</param>
    protected abstract Task Open(string name);

    /// <exception cref="Exception">if the server did not answer</exception>
    protected abstract Task<StoredFeatures> Read();

    /// <summary>
    /// Writes the features, only if what is there is still what was read.
    /// </summary>
    /// <exception cref="Exception">if the server did not answer</exception>
    protected abstract Task<WriteResult> Write(string features, string sha, StoredFeatures read);

    protected abstract bool ServerConnected { get; }

    protected abstract Task CloseConnection();

    /// <summary>
    /// True if this only reads: Write is never called.
    /// </summary>
    protected bool ReadOnly => _readOnly;

    /// <summary>
    /// It may have refused, or be another repository's.
    /// </summary>
    internal bool IsFor(FeatureHubRepository repository) => _repository == repository;

    public bool Connected => _opened && !_closed && ServerConnected;

    public async Task Attach(FeatureStoreTarget target)
    {
      var name = $"{_options.Prefix}_{target.EnvironmentId}";
      var refused = target.ApiKey == null ? "it needs an API key, which names the environment"
        : !target.ClientEvaluated ? "it needs a client-evaluated API key, as features evaluated for one context cannot be shared"
        : target.SeveralApiKeys ? "it is for one environment, and there are several API keys"
        : Refuses(name);
      if (refused != null)
      {
        Log.Error(this, $"featurehub: the {_name} store is not used: {refused}");
        return;
      }

      Task opened, loaded;
      lock (_lock)
      {
        if (_closed) return;
        if (_repository != null) throw new InvalidOperationException($"The {_name} store is already attached.");

        // FeatureHub may answer before the server does, and may only send its full set once. What arrives while
        // connecting and loading waits, in order, to be written after that.
        _repository = target.Repository;
        _readOnly = target.ReadOnly;
        if (!_readOnly) _subscription = _repository.Follow(OnUpdate, out _handled);
        opened = Task.Run(() => Open(name));
        _last = opened.ContinueWith(o =>
          {
            _whileConnecting = _repository.FeatureHubUpdates;
            _abandoned = o.Status != TaskStatus.RanToCompletion;
          },
          CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        loaded = Run("load the features", Refresh);
      }

      try
      {
        await opened.ConfigureAwait(false);
      }
      catch (Exception)
      {
        _subscription?.Dispose();
        throw;
      }

      _opened = true;
      await loaded.ConfigureAwait(false);
      lock (_lock)
      {
        var interval = _options.RefreshInterval ?? (_readOnly ? TimeSpan.FromSeconds(5) : TimeSpan.FromMinutes(5));
        if (!_closed) _timer = new Timer(_ => RefreshSoon(), null, interval, interval);
      }
    }

    /// <summary>
    /// Runs an operation after those before it. One that fails is logged.
    /// </summary>
    private Task Run(string what, Func<Task> operation)
    {
      async Task After(Task previous)
      {
        await previous.ConfigureAwait(false);
        if (_abandoned) return;
        try
        {
          await operation().ConfigureAwait(false);
        }
        catch (Exception e)
        {
          Log.Exception(this, $"featurehub: the {_name} store could not {what}", e);
        }
      }

      lock (_lock)
      {
        return _last = After(_last);
      }
    }

    /// <summary>
    /// Looks for what other processes have written, unless that is already waiting to be done.
    /// </summary>
    protected void RefreshSoon()
    {
      if (_closed || Interlocked.Exchange(ref _refreshing, 1) == 1) return;

      Run("refresh the features", () =>
      {
        Interlocked.Exchange(ref _refreshing, 0);
        return Refresh();
      });
    }

    private async Task<StoredFeatures> ReadStored()
    {
      var stored = await Read().ConfigureAwait(false);
      _hasSeenFeatures |= stored.Features != null;
      return stored;
    }

    // Once what arrived before the server first answered is written, or it has been seen to have features, this only reads:
    // this process may have been disconnected, and hold features that have since been deleted
    private async Task Refresh()
    {
      if (_closed) return;

      var stored = await ReadStored().ConfigureAwait(false);
      if (_owed && !MoreIsWaiting || !_hasRead && (_knownFeatures != null || _unwritten.Count > 0))
      {
        // The server was out of reach when these arrived, and FeatureHub may not send any more for a long time. It can
        // also answer before it can be written to.
        await Save(new FeatureState[0], f => false).ConfigureAwait(false);
        // with no full set from anywhere, what is stored is better than nothing
        if (!_hasRead || _owed && _repository.HasFeatures) return;
        stored = await ReadStored().ConfigureAwait(false);
      }

      if (!_hasRead && !_readOnly) _owed = MoreIsWaiting;
      _hasRead = true;
      if (stored.Features == null)
      {
        if (stored.Token != null) Log.Error(this, $"featurehub: the features in {_name} cannot be read, and are ignored");
        // The write of FeatureHub's full set was given up, and it may not send another for a long time. Other processes may
        // have no features until then.
        if (_knownFeatures != null && !_hasSeenFeatures && !_tooLarge && !MoreIsWaiting && !_closed)
        {
          await Save(_knownFeatures, f => false).ConfigureAwait(false);
        }

        return;
      }

      if (_closed || stored.Sha == _lastSha) return;

      if (_readOnly)
      {
        _repository.LoadOnlySource(stored.Features, _source);
        _lastSha = stored.Sha;
        return;
      }

      // a stored copy with the version FeatureHub sent can have another lock, type or strategies, and does not replace it
      var features = AsSent(WithUnwritten(stored.Features));
      if (_repository.LoadStored(features, _source, _handled))
      {
        _lastSha = stored.Sha;
        _lastFeatures = stored.Features;
        _knownFeatures = features;
        _onlySeen = _skipped = false;
        return;
      }

      // FeatureHub has sent something since, which is waiting to be written, and these may be older. A full set still
      // removes from them what it leaves out.
      _lastFeatures = stored.Features;
      if (!_repository.HasFeatures)
      {
        // It was not a full set, so what is stored is still needed, once it has been brought up to date. After that
        // the repository may yet have to tell this store of another, so do not ask the server over and over.
        if (_skipped) await Task.Delay(50).ConfigureAwait(false);
        _skipped = true;
        RefreshSoon();
      }
    }

    /// <summary>
    /// Has FeatureHub sent something that this has yet to write?
    /// </summary>
    private bool MoreIsWaiting => _repository.FeatureHubUpdates != _handled;

    /// <summary>
    /// Remembers what the server has after a write. If that is not what the repository has, such as something another
    /// process wrote, the next refresh is to load it, so it does not count as seen.
    /// </summary>
    private void RememberWritten(IReadOnlyList<FeatureState> features, string sha)
    {
      _lastSha = FeaturesSha.Of(_repository.HeldFeatures()) == sha ? sha : null;
      _lastFeatures = features;
      _onlySeen = false;
      _unremoved.Clear();
      foreach (var feature in features)
      {
        if (_unwritten.TryGetValue(feature.Id, out var sent) && feature.VarVersion >= sent.VarVersion) _unwritten.Remove(feature.Id);
      }

      // without what other processes removed, and with what they added
      _knownFeatures = AsSent(WithUnwritten(features));
    }

    private IReadOnlyList<FeatureState> AsSent(IEnumerable<FeatureState> features) => features.Select(f =>
      _sent.TryGetValue(f.Id, out var sent) && sent.VarVersion == f.VarVersion ? sent : f).ToList();

    private void RememberSent(IEnumerable<FeatureState> features)
    {
      foreach (var feature in features)
      {
        if (!_sent.TryGetValue(feature.Id, out var older) || feature.VarVersion >= older.VarVersion) _sent[feature.Id] = feature;
      }
    }

    private IEnumerable<FeatureState> WithoutUnremoved(IEnumerable<FeatureState> stored) =>
      stored.Where(f => !_unremoved.TryGetValue(f.Id, out var version) || f.VarVersion > version);

    private IReadOnlyList<FeatureState> WithUnwritten(IEnumerable<FeatureState> stored) =>
      Merge(_unwritten.Values, WithoutUnremoved(stored));

    private void ToRemove(IEnumerable<FeatureState> features)
    {
      foreach (var feature in features)
      {
        _unwritten.Remove(feature.Id);
        _unremoved[feature.Id] = _unremoved.TryGetValue(feature.Id, out var version)
          ? Math.Max(version, feature.VarVersion)
          : feature.VarVersion;
      }
    }

    private void ToWrite(IEnumerable<FeatureState> features)
    {
      foreach (var feature in features)
      {
        _unremoved.Remove(feature.Id);
        if (!_unwritten.TryGetValue(feature.Id, out var older) || feature.VarVersion >= older.VarVersion)
        {
          _unwritten[feature.Id] = feature;
        }
      }
    }

    private void OnUpdate(FeatureUpdate update)
    {
      // what another store supplied is not FeatureHub's
      if (_closed || FeatureSources.IsStore(update.Source)) return;

      Run("write the features", () =>
      {
        _handled++;
        return Save(update);
      });
    }

    private async Task Save(FeatureUpdate update)
    {
      _tooLarge = false;
      switch (update.Kind)
      {
        case FeatureUpdateKind.FeaturesReceived:
          // what this process has had so far, though some may not have been written, nor a full set have arrived
          var before = Merge(_unwritten.Values, _knownFeatures ?? new FeatureState[0]);
          var set = WithNewer(update.Features, before);
          var kept = new HashSet<string>(set.Select(f => f.Id));
          var leftOut = (_lastFeatures ?? new FeatureState[0]).Where(f => !kept.Contains(f.Id)).ToList();
          var removed = new HashSet<string>(leftOut.Select(f => f.Id));
          _knownFeatures = set;
          _unwritten.Clear();
          _sent.Clear();
          RememberSent(set);
          ToRemove(leftOut);
          // Another process may have stored one that this could not, or FeatureHub have sent a later version than the
          // server was last seen to have. A stored copy that is newer still has been made again, and is kept.
          ToRemove(before.Where(f => !kept.Contains(f.Id)));
          ToWrite(set);
          await Save(set, f => removed.Contains(f.Id)).ConfigureAwait(false);
          break;
        case FeatureUpdateKind.FeatureReceived:
          // These are written one after the other, though they arrived before any could be, so the server has just been given
          // the copy that this one replaces
          if (_handled <= _whileConnecting && _knownFeatures != null &&
              _sent.TryGetValue(update.Features[0].Id, out var earlier) && earlier.VarVersion == update.Features[0].VarVersion)
          {
            _again[update.Features[0].Id] = update.Features[0].VarVersion;
          }

          RememberSent(update.Features);
          if (_knownFeatures != null) _knownFeatures = AsSent(Merge(update.Features, _knownFeatures));
          ToWrite(update.Features);
          await Save(update.Features, f => false).ConfigureAwait(false);
          break;
        default:
          var deleted = update.Features[0];
          bool IsDeleted(FeatureState f) => deleted.Id != null ? f.Id == deleted.Id : f.Key == deleted.Key;
          ToRemove((_lastFeatures ?? new FeatureState[0]).Concat(_knownFeatures ?? new FeatureState[0])
            .Concat(_unwritten.Values).Where(IsDeleted).ToList());
          foreach (var sent in _sent.Values.Where(IsDeleted).ToList()) _sent.Remove(sent.Id);
          _knownFeatures = _knownFeatures?.Where(f => !IsDeleted(f)).ToList();
          await Save(new FeatureState[0], IsDeleted).ConfigureAwait(false);
          break;
      }
    }

    private async Task Save(IReadOnlyList<FeatureState> incoming, Func<FeatureState, bool> isRemoved)
    {
      if (_owed) incoming = Merge(incoming, _unwritten.Values);

      for (var attempt = 1;; attempt++)
      {
        Exception failure = null;
        try
        {
          var stored = await ReadStored().ConfigureAwait(false);
          if (!_hasRead)
          {
            _hasRead = _owed = true;
            (incoming, isRemoved) = BeforeFirstRead(incoming, isRemoved, stored.Features);
          }

          IReadOnlyList<FeatureState> features;
          var again = false;
          if (stored.Features != null)
          {
            ToRemove(stored.Features.Where(isRemoved));
            features = Merge(incoming, WithoutUnremoved(stored.Features));
            bool IsOwed(FeatureState f) => _again.TryGetValue(f.Id, out var version) && version == f.VarVersion;
            again = features.Any(IsOwed);
            if (again) features = features.Select(f => IsOwed(f) ? AsSent(new[] {f})[0] : f).ToList();
            // If this then fails, and the server loses them, they are written again with the next update: what FeatureHub sent
            // can be older. Not while the first write is owed, which is for what the first read found.
            if (!_owed && _knownFeatures != null && (_lastFeatures == null || _onlySeen))
            {
              _onlySeen = true;
              _lastFeatures = stored.Features;
              _knownFeatures = AsSent(WithUnwritten(stored.Features));
            }
          }
          else
          {
            // never one feature on its own, as another process would take it for all of them
            var known = _knownFeatures ?? (_isCache ? null : _lastFeatures);
            if (known == null)
            {
              _owed &= MoreIsWaiting;
              return;
            }

            features = Merge(incoming, WithoutUnremoved(known));
          }

          var sha = FeaturesSha.Of(features);
          var result = stored.Features != null && stored.Sha == sha && !again
            ? WriteResult.Written
            : await Write(FeatureSetJson.Write(features), sha, stored).ConfigureAwait(false);

          if (result == WriteResult.Written)
          {
            _hasSeenFeatures = true;
            _again.Clear();
            RememberWritten(features, sha);
            _owed &= MoreIsWaiting;
            return;
          }

          if (result == WriteResult.TooLarge)
          {
            _tooLarge = true;
            Log.Error(this, $"featurehub: the features are not written to {_name}, as there are too many for it to hold");
            _owed &= MoreIsWaiting;
            return;
          }
        }
        catch (Exception e)
        {
          failure = e;
        }

        if (_closed)
        {
          // there is no use in what is left trying a server that does not answer
          if (failure != null) _abandoned = true;
        }
        else if (attempt < _options.RetryUpdateCount)
        {
          try
          {
            await Task.Delay(_options.Backoff, _closing.Token).ConfigureAwait(false);
            continue;
          }
          catch (OperationCanceledException)
          {
            // closed meanwhile
          }
        }

        var message = $"featurehub: gave up writing the features to {_name} after {attempt} attempt(s)";
        if (failure == null)
        {
          Log.Error(this, message + ", as other processes keep writing there");
        }
        else
        {
          Log.Exception(this, message, failure);
        }

        return;
      }
    }

    /// <summary>
    /// Everything that has arrived before the server was first read, to be written as it would have been when attaching:
    /// a full set replaces what is stored, and single features are added to it.
    /// </summary>
    /// <param name="stored">what that read found. Only this is removed, and not what another process adds before this one
    /// has written. Null if there was nothing</param>
    private (IReadOnlyList<FeatureState>, Func<FeatureState, bool>) BeforeFirstRead(IReadOnlyList<FeatureState> incoming,
      Func<FeatureState, bool> isRemoved, IReadOnlyList<FeatureState> stored)
    {
      if (_knownFeatures == null) return (Merge(incoming, _unwritten.Values), isRemoved);

      var kept = new HashSet<string>(_knownFeatures.Select(f => f.Id));
      var leftOut = new HashSet<string>((stored ?? new FeatureState[0]).Select(f => f.Id).Where(id => !kept.Contains(id)));
      return (_knownFeatures, f => leftOut.Contains(f.Id));
    }

    /// <summary>
    /// A full set can be out of date, from a cache for example. The repository keeps a newer version that it holds, unless
    /// the feature was renamed, and so does the store.
    /// </summary>
    private static IReadOnlyList<FeatureState> WithNewer(IEnumerable<FeatureState> set, IEnumerable<FeatureState> held)
    {
      var newest = held.ToDictionary(f => f.Id);
      return set.Select(f => newest.TryGetValue(f.Id, out var newer) && newer.Key == f.Key && newer.VarVersion > f.VarVersion
        ? newer
        : f).ToList();
    }

    private static IReadOnlyList<FeatureState> Merge(IEnumerable<FeatureState> incoming,
      IEnumerable<FeatureState> held)
    {
      var features = new Dictionary<string, FeatureState>();
      foreach (var feature in held)
      {
        features[feature.Id] = feature;
      }

      foreach (var feature in incoming)
      {
        if (!features.TryGetValue(feature.Id, out var older) || feature.VarVersion > older.VarVersion)
        {
          features[feature.Id] = feature;
        }
      }

      return features.Values.ToList();
    }

    /// <summary>
    /// Stops following updates. Those already received are tried once more.
    /// </summary>
    public async Task Close()
    {
      Task last;
      lock (_lock)
      {
        if (_closed) return;
        _closed = true;
        _subscription?.Dispose();
        _timer?.Dispose();
        last = _last;
      }

      _closing.Cancel();
      await last.ConfigureAwait(false);
      await CloseConnection().ConfigureAwait(false);
    }
  }
}
