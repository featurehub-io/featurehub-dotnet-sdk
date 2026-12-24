using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using IO.FeatureHub.SSE.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenFeature;
using OpenFeature.Constant;
using OpenFeature.Error;
using OpenFeature.Model;
using Metadata = OpenFeature.Model.Metadata;

namespace FeatureHubSDK
{
  public sealed class FeatureHubProviderOptions
  {
    /// <summary>
    /// How long initialisation waits for features, and, with a server evaluated API key, how long using a flag waits
    /// for those of a new context. The default is 10 seconds.
    /// </summary>
    public TimeSpan WaitForReady { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Close the FeatureHub configuration when OpenFeature shuts the provider down. Set this to false if you also use
    /// it yourself. The default is true.
    /// </summary>
    public bool CloseConfigOnShutdown { get; set; } = true;
  }

  /// <summary>
  /// FeatureHub as an OpenFeature provider.
  /// </summary>
  public sealed class FeatureHubProvider : FeatureProvider
  {
    // OpenFeature says we are ready once InitializeAsync has returned, and our own events have to come after that
    private static readonly TimeSpan AfterReady = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan AskAgain = TimeSpan.FromMilliseconds(500);

    private readonly EdgeFeatureHubConfig _config;
    private readonly FeatureHubProviderOptions _options;
    private readonly object _lock = new object();
    private readonly SemaphoreSlim _oneContext = new SemaphoreSlim(1);
    private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
    private readonly Channel<ProviderEventPayload> _events = Channel.CreateUnbounded<ProviderEventPayload>();

    private FeatureHubRepository _repository;
    private Task _initialised;
    private volatile bool _started;
    private IDisposable _connectionEvents;
    private int _stale;

    /// <param name="config">not yet connected: the provider does that when OpenFeature initialises it</param>
    public FeatureHubProvider(EdgeFeatureHubConfig config, FeatureHubProviderOptions options = null)
    {
      _config = config ?? throw new ArgumentNullException(nameof(config));
      _options = options ?? new FeatureHubProviderOptions();
    }

    public override Metadata GetMetadata() => new Metadata("FeatureHub");

    #region lifecycle and events

    public override Task InitializeAsync(EvaluationContext context, CancellationToken cancellationToken = default)
    {
      lock (_lock) return _initialised ?? (_initialised = Initialise(context, cancellationToken));
    }

    private async Task Initialise(EvaluationContext context, CancellationToken cancel)
    {
      try
      {
        _repository = _config.OwnRepository;
        await _config.AttachStores().ConfigureAwait(false);
        Connect(context);
      }
      catch (FeatureHubConfigurationException e)
      {
        await _config.CloseStores().ConfigureAwait(false);
        throw new ProviderFatalException(e.Message, e);
      }
      catch (Exception)
      {
        // a connection of the application's own could not start
        await _config.CloseStores().ConfigureAwait(false);
        throw;
      }

      var settled = await WaitUntilSettled(cancel).ConfigureAwait(false);

      if (_repository.Readyness == Readyness.Failed)
      {
        _started = true;
        await _config.CloseStores().ConfigureAwait(false);
        throw new ProviderFatalException("FeatureHub rejected the connection. Is the API key correct?");
      }

      _started = true;
      if (settled)
      {
        FollowEvents();
        SendEvents();
        return;
      }

      // the connection and the stores carry on
      BecomeReadyLater();
      SendEvents();
      throw new GeneralException(
        $"FeatureHub did not become ready within {_options.WaitForReady.TotalSeconds} seconds");
    }

    private async Task<bool> WaitUntilSettled(CancellationToken cancel)
    {
      if (_options.WaitForReady != Timeout.InfiniteTimeSpan)
      {
        return await _repository.WaitUntilSettled(_options.WaitForReady, cancel).ConfigureAwait(false);
      }

      // OpenFeature uses no flag until this ends, and with passive polling only that asks for features again. The
      // connection decides whether it is time to.
      using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel, _shutdown.Token))
      {
        while (!await _repository.WaitUntilSettled(AskAgain, stop.Token).ConfigureAwait(false))
        {
          _ = _config.EdgeService.PollSafely();
        }
      }

      return true;
    }

    private void Connect(EvaluationContext context)
    {
      var edge = _config.EdgeService;
      if (!_config.ServerEvaluation)
      {
        Observe(edge.Poll());
        return;
      }

      var attributes = EvaluationAttributes.Empty;
      try
      {
        attributes = Map(context);
      }
      catch (InvalidContextException e)
      {
        Log.Warn(this, $"featurehub: the initial context is not used: {e.Message}");
      }

      var used = false;
      try
      {
        used = _config.User.Start(attributes.Header);
      }
      catch (AnotherUserException e)
      {
        Log.Warn(this, $"featurehub: the initial context is not used: {e.Message}");
      }

      if (used) ChangeContext(edge, attributes);
      else Observe(edge.Poll()); // the application has already used the configuration
    }

    private void ChangeContext(IEdgeService edge, EvaluationAttributes context)
    {
      _repository.ContextChanging(context.Header);
      (edge as PollingEdgeService)?.SetContext(context);
      Observe(edge.ContextChange(context.Header));
    }

    // we wait for the repository rather than for the connection
    private void Observe(Task task) => task.ContinueWith(
      t => Log.Exception(this, "featurehub: the connection failed unexpectedly", t.Exception),
      CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    private void BecomeReadyLater() => Task.Run(async () =>
    {
      try
      {
        await _repository.WaitUntilSettled(Timeout.InfiniteTimeSpan, _shutdown.Token).ConfigureAwait(false);
      }
      catch (OperationCanceledException)
      {
        return;
      }

      if (_repository.Readyness == Readyness.Failed)
      {
        Emit(ProviderEventTypes.ProviderError, "FeatureHub rejected the connection", ErrorType.ProviderFatal);
        await _config.CloseStores().ConfigureAwait(false);
        return;
      }

      Emit(ProviderEventTypes.ProviderReady, "FeatureHub has become ready");
      FollowEvents();
    });

    private void FollowEvents()
    {
      _repository.FeaturesChangedHandler += FeaturesChanged;
      _connectionEvents = _repository.AddConnectionEventListener(happened =>
      {
        // it will never be anything else
        if (Interlocked.Exchange(ref _stale, 1) == 0)
        {
          Emit(ProviderEventTypes.ProviderStale, happened == ConnectionEvent.EnvironmentStale
            ? "The environment is stale: its features will not be updated again"
            : "The connection has permanently failed: features will not be updated again");
        }
      });
    }

    private void FeaturesChanged(object sender, IReadOnlyCollection<string> keys) => _events.Writer.TryWrite(
      new ProviderEventPayload
      {
        ProviderName = GetMetadata().Name,
        Type = ProviderEventTypes.ProviderConfigurationChanged,
        Message = "Features have changed",
        FlagsChanged = keys.ToList()
      });

    private void Emit(ProviderEventTypes type, string message, ErrorType? error = null) => _events.Writer.TryWrite(
      new ProviderEventPayload {ProviderName = GetMetadata().Name, Type = type, Message = message, ErrorType = error});

    private void SendEvents() => Task.Run(async () =>
    {
      try
      {
        await Task.Delay(AfterReady, _shutdown.Token).ConfigureAwait(false);
        while (await _events.Reader.WaitToReadAsync(_shutdown.Token).ConfigureAwait(false))
        {
          while (_events.Reader.TryRead(out var payload))
          {
            await EventChannel.Writer.WriteAsync(payload, _shutdown.Token).ConfigureAwait(false);
          }
        }
      }
      catch (Exception e) when (e is OperationCanceledException || e is ChannelClosedException)
      {
        // shut down, or replaced by another provider
      }
    });

    public override async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
      _started = false;
      _shutdown.Cancel();
      _connectionEvents?.Dispose();
      if (_repository != null) _repository.FeaturesChangedHandler -= FeaturesChanged;
      if (_options.CloseConfigOnShutdown) await _config.Close().ConfigureAwait(false);
    }

    #endregion

    #region resolution

    /// <summary>
    /// What a value converts to, or the error it is.
    /// </summary>
    private readonly struct Converted<T>
    {
      public readonly T Value;
      public readonly ErrorType Error;

      private Converted(T value, ErrorType error)
      {
        Value = value;
        Error = error;
      }

      public static implicit operator Converted<T>(T value) => new Converted<T>(value, ErrorType.None);
      public static implicit operator Converted<T>(ErrorType error) => new Converted<T>(default, error);
    }

    public override Task<ResolutionDetails<bool>> ResolveBooleanValueAsync(string flagKey, bool defaultValue,
      EvaluationContext context = null, CancellationToken cancellationToken = default) => Resolve(flagKey,
      defaultValue, context, FeatureValueType.BOOLEAN, ToBoolean, cancellationToken);

    public override Task<ResolutionDetails<string>> ResolveStringValueAsync(string flagKey, string defaultValue,
      EvaluationContext context = null, CancellationToken cancellationToken = default) => Resolve(flagKey,
      defaultValue, context, FeatureValueType.STRING, value => JsConvert.ToWire(value), cancellationToken);

    public override Task<ResolutionDetails<int>> ResolveIntegerValueAsync(string flagKey, int defaultValue,
      EvaluationContext context = null, CancellationToken cancellationToken = default) => Resolve(flagKey,
      defaultValue, context, FeatureValueType.NUMBER, ToInteger, cancellationToken);

    public override Task<ResolutionDetails<double>> ResolveDoubleValueAsync(string flagKey, double defaultValue,
      EvaluationContext context = null, CancellationToken cancellationToken = default) => Resolve(flagKey,
      defaultValue, context, FeatureValueType.NUMBER, ToDouble, cancellationToken);

    public override Task<ResolutionDetails<Value>> ResolveStructureValueAsync(string flagKey, Value defaultValue,
      EvaluationContext context = null, CancellationToken cancellationToken = default) => Resolve(flagKey,
      defaultValue, context, FeatureValueType.JSON, ToStructure, cancellationToken);

    private async Task<ResolutionDetails<T>> Resolve<T>(string key, T defaultValue, EvaluationContext context,
      FeatureValueType type, Func<object, Converted<T>> convert, CancellationToken cancel)
    {
      ResolutionDetails<T> Error(ErrorType error, string message, ImmutableMetadata metadata = null) =>
        new ResolutionDetails<T>(key, defaultValue, error, Reason.Error, null, message, metadata);

      try
      {
        if (!_started) return Error(ErrorType.ProviderNotReady, "The provider has not been initialised.");
        if (_repository.Readyness == Readyness.Failed)
        {
          return Error(ErrorType.ProviderFatal, "FeatureHub rejected the connection.");
        }

        EvaluationAttributes attributes = null;
        if (_config.ServerEvaluation)
        {
          attributes = Map(context);
          _config.User.Claim(attributes.Header);
        }

        if (!_repository.HasFeatures)
        {
          // when polling passively, nothing else asks for them again
          _ = _config.EdgeService.PollSafely();
          return Error(ErrorType.ProviderNotReady, "There are no features yet.");
        }

        attributes = attributes ?? Map(context);
        FeatureEvaluation evaluation;
        if (_config.ServerEvaluation)
        {
          await _oneContext.WaitAsync(cancel).ConfigureAwait(false);
          try
          {
            var (state, held) = await HoldContext(key, attributes, cancel).ConfigureAwait(false);
            if (state != FeatureHubRepository.ContextState.Held)
            {
              return Error(ErrorType.ProviderNotReady, "The features for this context have not been received.");
            }

            evaluation = held == null ? null : _repository.Evaluate(held, attributes);
          }
          finally
          {
            _oneContext.Release();
          }
        }
        else
        {
          await Refresh(cancel).ConfigureAwait(false);
          evaluation = _repository.Evaluate(key, attributes);
        }

        if (evaluation == null) return Error(ErrorType.FlagNotFound, $"There is no feature {key}.");

        var feature = evaluation.Feature;
        var metadata = MetadataOf(feature);
        if (feature.Type != type)
        {
          return Error(ErrorType.TypeMismatch, $"The feature is a {FeatureStateJson.EnumName(feature.Type)}.", metadata);
        }

        if (evaluation.Value == null)
        {
          return new ResolutionDetails<T>(key, defaultValue, ErrorType.None, Reason.Disabled, evaluation.StrategyId,
            null, metadata);
        }

        var converted = convert(evaluation.Value);
        if (converted.Error != ErrorType.None)
        {
          return Error(converted.Error, "The feature's value cannot be converted.", metadata);
        }

        return new ResolutionDetails<T>(key, converted.Value, ErrorType.None,
          evaluation.StrategyId == null ? Reason.Static : evaluation.Split ? Reason.Split : Reason.TargetingMatch,
          evaluation.StrategyId, null, metadata);
      }
      catch (InvalidContextException e)
      {
        return Error(ErrorType.InvalidContext, e.Message);
      }
      catch (Exception e) when (!(e is OperationCanceledException && cancel.IsCancellationRequested))
      {
        return Error(ErrorType.General, e.Message);
      }
    }

    /// <summary>
    /// Has the repository hold the features evaluated for this context, and gets one of them.
    /// </summary>
    /// <returns>not Held if it cannot, or not in time</returns>
    private async Task<(FeatureHubRepository.ContextState State, FeatureState Feature)> HoldContext(string key,
      EvaluationAttributes context, CancellationToken cancel)
    {
      if (_repository.HeaderWanted != context.Header)
      {
        ChangeContext(_config.EdgeService, context);
      }
      else
      {
        await Refresh(cancel).ConfigureAwait(false);
      }

      return await _repository.WaitForContext(context.Header, key, _options.WaitForReady, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// When polling passively, waits for old features to be fetched again.
    /// </summary>
    private async Task Refresh(CancellationToken cancel)
    {
      var refresh = _config.EdgeService.PollSafely();
      if (refresh.IsCompleted || _repository.Readyness != Readyness.Ready) return;

      using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel))
      {
        await Task.WhenAny(refresh, Task.Delay(_options.WaitForReady, stop.Token)).ConfigureAwait(false);
        stop.Cancel();
        cancel.ThrowIfCancellationRequested();
      }
    }

    private static ImmutableMetadata MetadataOf(FeatureState feature)
    {
      var metadata = new Dictionary<string, object>();
      foreach (var property in feature.Fp ?? new Dictionary<string, string>()) metadata[property.Key] = property.Value;

      var version = feature.VarVersion;
      // these are the only numbers ImmutableMetadata gives back
      if (version >= 0) metadata["featureVersion"] = version <= int.MaxValue ? (object) (int) version : (double) version;
      metadata["featureType"] = FeatureStateJson.EnumName(feature.Type);
      return new ImmutableMetadata(metadata);
    }

    private static Converted<bool> ToBoolean(object value)
    {
      if (value is bool boolean) return boolean;
      if (value is string text && (text == "true" || text == "false")) return text == "true";
      return ErrorType.TypeMismatch;
    }

    private static Converted<int> ToInteger(object value) =>
      JsConvert.StrictNumber(value) is double number && Math.Floor(number) == number && number >= int.MinValue &&
      number <= int.MaxValue
        ? (int) number
        : (Converted<int>) ErrorType.TypeMismatch;

    private static Converted<double> ToDouble(object value) =>
      JsConvert.StrictNumber(value) is double number ? number : (Converted<double>) ErrorType.TypeMismatch;

    private static Converted<Value> ToStructure(object value)
    {
      try
      {
        var json = value is string text ? FeatureStateJson.Parse(text) : JToken.FromObject(value);
        return json is JObject ? ToValue(json) : (Converted<Value>) ErrorType.TypeMismatch;
      }
      catch (JsonException)
      {
        return ErrorType.ParseError;
      }
    }

    private static Value ToValue(JToken json)
    {
      switch (json.Type)
      {
        case JTokenType.Object:
          return new Value(new Structure(((JObject) json).Properties().ToDictionary(p => p.Name, p => ToValue(p.Value))));
        case JTokenType.Array:
          return new Value(json.Select(ToValue).ToList());
        case JTokenType.Boolean:
          return new Value((bool) json);
        case JTokenType.Integer:
        case JTokenType.Float:
          return new Value((double) json);
        case JTokenType.Null:
          return new Value();
        default:
          return new Value((string) json);
      }
    }

    #endregion

    #region contexts and tracking

    internal static EvaluationAttributes Map(EvaluationContext context) => context == null
      ? EvaluationAttributes.Empty
      : EvaluationAttributes.FromMap(context.AsDictionary()
        .Select(a => new KeyValuePair<string, object>(a.Key, Plain(a.Value))));

    private static object Plain(Value value)
    {
      if (value == null || value.IsNull) return null;
      if (value.IsBoolean) return value.AsBoolean;
      if (value.IsNumber) return value.AsDouble;
      if (value.IsString) return value.AsString;
      if (value.IsDateTime) return value.AsDateTime;
      if (value.IsList) return value.AsList.Select(Plain).ToList();
      return value.AsStructure.AsDictionary().ToDictionary(p => p.Key, p => Plain(p.Value));
    }

    /// <summary>
    /// Records an event with the configuration's usage plugins. It is not sent to FeatureHub.
    /// </summary>
    public override void Track(string trackingEventName, EvaluationContext evaluationContext = null,
      TrackingEventDetails trackingEventDetails = null)
    {
      if (!_started || _config.UsagePlugins.Count == 0) return;

      try
      {
        var details = trackingEventDetails?.AsDictionary().ToDictionary(p => p.Key, p => Plain(p.Value)) ??
                      new Dictionary<string, object>();
        if (trackingEventDetails?.Value is double value) details["value"] = value;

        _config.RecordNamedUsage(trackingEventName, Map(evaluationContext), details);
      }
      catch (Exception e)
      {
        Log.Exception(this, $"featurehub: {trackingEventName} could not be tracked", e);
      }
    }

    #endregion
  }
}
