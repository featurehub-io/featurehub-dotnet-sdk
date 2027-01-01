using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    /// for those of a new context. Each context has this long of its own, so using a flag takes longer if it first has to wait
    /// for another's. The default is 10 seconds.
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

    private const string HasBeenShutDown =
      "This provider has been shut down, and cannot be used again: create a new FeatureHubProvider, with a new configuration.";

    private static readonly TimeSpan AskAgain = TimeSpan.FromMilliseconds(500);

    private readonly EdgeFeatureHubConfig _config;
    private readonly FeatureHubProviderOptions _options;
    private readonly object _lock = new object();
    private readonly List<Turn> _turns = new List<Turn>(); // the first is the one being used
    private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
    private readonly Channel<Happened> _events = Channel.CreateUnbounded<Happened>();

    private FeatureHubRepository _repository;
    private Task _initialised;
    private bool _refused; // its first context was another user's, so it has yet to be initialised
    private volatile bool _started;
    private volatile bool _becameReady; // after its initialisation had failed. From then on it is running
    private IDisposable _following;
    private volatile Task _sending = Task.CompletedTask;

    /// <summary>
    /// One context's, as only one's features are held at a time. The reads that want it while it waits, or is waited for,
    /// share one request and one wait.
    /// </summary>
    private sealed class Turn
    {
      public readonly EvaluationAttributes Context;
      public readonly TaskCompletionSource<bool> Starts = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      public readonly TaskCompletionSource<bool> Arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      public readonly CancellationTokenSource Unwanted = new CancellationTokenSource();
      public int Readers;
      public bool IsFetching;
      public bool IsOver; // its wait has ended, so a later read has a turn of its own
      public Turn(EvaluationAttributes context) => Context = context;
    }

    /// <summary>
    /// An event to tell OpenFeature of, if it is still true by then.
    /// </summary>
    private sealed class Happened
    {
      public ProviderEventPayload Payload;
      public int? StoppedConnection; // it is stale because this one stopped for good
      public bool EndsStale; // it is only told if we have said we are stale, and no longer are
    }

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
      lock (_lock)
      {
        if (_shutdown.IsCancellationRequested)
        {
          return Task.FromException(new ProviderFatalException(HasBeenShutDown));
        }

        if (_initialised == null || _refused)
        {
          _refused = false;
          // not with the lock, as listeners can be told of something
          return _initialised = Task.Run(() => Initialise(context, cancellationToken));
        }

        var failed = _initialised.IsFaulted || _initialised.IsCanceled;
        if (failed && _started && _repository.Readyness == Readyness.Ready) _becameReady = true;
        var running = !failed || _becameReady; // or about to be

        EvaluationAttributes attributes = null;
        if (_config.ServerEvaluation)
        {
          attributes = InitialAttributes(context) ?? EvaluationAttributes.Empty;
          // one that is running, and is registered for another domain, say, stays its own user's
          if (!(running && !OneUser.IsIn(attributes.Header)) && _config.User.Refuses(attributes.Header))
          {
            return Task.FromException(Refusal(new AnotherUserException()));
          }
        }

        // the next flag used asks for the features of a context that differs
        if (running)
        {
          // unless the one request that its connection makes has failed: its features are a store's, or came from the
          // connection before. That is for the user's current context. Not with the lock, as above
          if (_started) Task.Run(AskOnceMore);
          return failed ? Task.CompletedTask : _initialised;
        }

        // one that never can is not started again
        if (!_started || _repository.Readyness == Readyness.Failed)
        {
          return _initialised;
        }

        return _initialised = Task.Run(() => InitialiseAgain(attributes, cancellationToken));
      }
    }

    private void AskOnceMore()
    {
      try
      {
        if (_config.InitialisedAgain()) _ = _config.PollSafely();
      }
      catch (Exception e)
      {
        Log.Exception(this, "featurehub: the connection could not be made", e);
      }
    }

    private static Exception Refusal(AnotherUserException e) => new OpenFeature.Error.InvalidContextException(e.Message, e);

    /// <summary>
    /// The connection and the stores have carried on since the features did not arrive in time. So this changes the
    /// context if it is another, or asks for its features again, and waits for as long as the first time.
    /// </summary>
    private async Task InitialiseAgain(EvaluationAttributes attributes, CancellationToken cancel)
    {
      if (attributes == null)
      {
        _config.InitialisedAgain();
        _ = _config.PollSafely();
      }
      else
      {
        try
        {
          if (_config.User.Refuses(attributes.Header)) throw new AnotherUserException();
          _config.User.Start(attributes.Header);
        }
        catch (AnotherUserException e)
        {
          // a flag used meanwhile said who the user is
          throw Refusal(e);
        }

        ChangeContext(attributes);
      }

      var settled = await WaitForFeatures(_repository.WaitUntilSettled, cancel).ConfigureAwait(false);
      if (_repository.Readyness == Readyness.Failed) throw Rejected();
      if (!settled) throw NotInTime();
    }

    private async Task Initialise(EvaluationContext context, CancellationToken cancel)
    {
      try
      {
        _repository = _config.OwnRepository;
        EvaluationAttributes attributes = null;
        if (_config.ServerEvaluation)
        {
          attributes = InitialAttributes(context) ?? EvaluationAttributes.Empty;
          if (OneUser.IsIn(attributes.Header) && _config.User.Refuses(attributes.Header)) throw new AnotherUserException();
        }

        await _config.AttachStores().ConfigureAwait(false);
        Connect(attributes);
      }
      catch (AnotherUserException e)
      {
        // the application has used the configuration for its user already, who can go on using it here
        lock (_lock) _refused = _started = true;
        throw Refusal(e);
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

      bool settled;
      try
      {
        settled = await WaitForFeatures(_repository.WaitUntilSettled, cancel).ConfigureAwait(false);
      }
      catch (OperationCanceledException) when (!_shutdown.IsCancellationRequested)
      {
        // the application stopped waiting, which is as if it had run out of time
        CarryOn();
        throw;
      }

      if (_repository.Readyness == Readyness.Failed)
      {
        // the stores stay open, as another connection can replace this one. They are closed with the provider
        _started = true;
        BecomeReadyLater(true);
        SendEvents();
        throw Rejected();
      }

      if (settled)
      {
        _started = true;
        FollowEvents();
        SendEvents();
        return;
      }

      CarryOn();
      throw NotInTime();
    }

    private static Exception Rejected() =>
      new ProviderFatalException("FeatureHub rejected the connection. Is the API key correct?");

    private Exception NotInTime() => new GeneralException(OnlyRequest?.IsCompleted == true
      ? "FeatureHub's features did not arrive: the request failed, and with a polling interval of 0 there is only one"
      : $"FeatureHub did not become ready within {_options.WaitForReady.TotalSeconds} seconds");

    // so do the connection and the stores
    private void CarryOn()
    {
      _started = true;
      BecomeReadyLater();
      SendEvents();
    }

    /// <summary>
    /// Waits for features, for as long as WaitForReady. With passive polling only a read asks for them again if that
    /// fails, and none gets past what is waiting. So this asks, and the connection decides whether it is time to.
    /// </summary>
    /// <param name="wait">waits no longer than this, and says if there is nothing left to wait for</param>
    /// <returns>false if they did not arrive in time, or never will as FeatureHub is only asked once</returns>
    private async Task<bool> WaitForFeatures(Func<TimeSpan, CancellationToken, Task<bool>> wait, CancellationToken cancel)
    {
      var waited = Stopwatch.StartNew();
      using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel, _shutdown.Token))
      {
        while (true)
        {
          var step = AskAgain;
          if (_options.WaitForReady != Timeout.InfiniteTimeSpan)
          {
            var left = _options.WaitForReady - waited.Elapsed;
            if (left < step) step = left > TimeSpan.Zero ? left : TimeSpan.Zero;
          }

          var settled = wait(step, stop.Token);
          var once = OnlyRequest;
          if (once != null && await Task.WhenAny(settled, once).ConfigureAwait(false) == once)
          {
            // what it brought is already held
            step = TimeSpan.Zero;
            settled = wait(step, stop.Token);
          }

          if (await settled.ConfigureAwait(false)) return true;
          if (step < AskAgain) return false;

          using (_repository.Later()) _ = _config.PollSafely();
          TellInBackground();
        }
      }
    }

    private void TellInBackground() => Task.Run(_repository.TellListeners);

    // null if FeatureHub is asked more than once
    private Task OnlyRequest => (_config.EdgeService as PollingEdgeService)?.OnlyRequest;

    private void Connect(EvaluationAttributes attributes)
    {
      _ = _config.EdgeService; // which may be impossible to make
      // without one of their own, a user the configuration already has goes on with the context they built
      if (attributes != null && _config.User.Start(attributes.Header)) ChangeContext(attributes);
      else Observe(_config.Poll());
    }

    // null if FeatureHub cannot represent them
    private EvaluationAttributes InitialAttributes(EvaluationContext context)
    {
      try
      {
        return Map(context);
      }
      catch (InvalidContextException e)
      {
        Log.Warn(this, $"featurehub: the initial context is not used: {e.Message}");
        return null;
      }
    }

    private void ChangeContext(EvaluationAttributes context)
    {
      var edge = _config.EdgeService;
      _repository.ContextChanging(context.Header);
      while (true)
      {
        (edge as PollingEdgeService)?.SetContext(context);
        Observe(_config.ChangeContext(edge, context.Header));

        // one that replaced it meanwhile can have asked for the last context's
        var now = _config.EdgeService;
        if (now == edge || _repository.HeaderWanted != context.Header) return;
        edge = now;
      }
    }

    // we wait for the repository rather than for the connection
    private void Observe(Task task) => task.ContinueWith(
      t => Log.Exception(this, "featurehub: the connection failed unexpectedly", t.Exception),
      CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    /// <param name="fatal">the connection has been rejected, and OpenFeature knows</param>
    private void BecomeReadyLater(bool fatal = false) => Task.Run(async () =>
    {
      try
      {
        string problem = null;
        while (true)
        {
          if (fatal)
          {
            // Only another connection can bring features. OpenFeature asks us for no flags until then, and the application
            // may not either, so this connects, and asks again if that fails or yet another replaces it. The connection
            // decides whether it is time to.
            await _repository.WaitWhileFailed(() => _config.AwaitsConnection, _shutdown.Token).ConfigureAwait(false);
            if (_repository.Readyness == Readyness.Failed)
            {
              // it stays so until the application's own provider has made the next, which can fail
              problem = Ask(problem);
              if (_config.AwaitsConnection) await Task.Delay(AskAgain, _shutdown.Token).ConfigureAwait(false);
              continue;
            }

            Emit(ProviderEventTypes.ProviderError, "The connection that FeatureHub rejected has been replaced", ErrorType.General);
            do problem = Ask(problem);
            while (!await _repository.WaitUntilSettled(AskAgain, _shutdown.Token).ConfigureAwait(false));
          }
          else
          {
            await _repository.WaitUntilSettled(Timeout.InfiniteTimeSpan, _shutdown.Token).ConfigureAwait(false);
          }

          var readyness = _repository.Readyness;
          if (readyness == Readyness.Ready || readyness == Readyness.Stale) break;

          if (readyness != Readyness.Failed)
          {
            problem = Ask(problem); // it has been replaced since
            continue;
          }

          fatal = true;
          Emit(ProviderEventTypes.ProviderError, "FeatureHub rejected the connection", ErrorType.ProviderFatal);
        }
      }
      catch (OperationCanceledException)
      {
        return;
      }

      _becameReady = true;
      Emit(ProviderEventTypes.ProviderReady, "FeatureHub has become ready");
      FollowEvents();
    });

    /// <summary>
    /// Asks the connection there is now for features. If it cannot be made that is logged, once for each problem.
    /// </summary>
    /// <param name="problem">the last one, or null</param>
    /// <returns>what is wrong now, or null</returns>
    private string Ask(string problem)
    {
      try
      {
        _ = _config.PollSafely();
        return null;
      }
      catch (Exception e)
      {
        var now = EdgeFeatureHubConfig.WhatIsWrong(e);
        if (now != problem) Log.Error(this, $"featurehub: the new connection could not be made: {now}");
        return now;
      }
    }

    private void FollowEvents()
    {
      // these only queue events, so nothing waits for them
      _following = _repository.Follow(new FeatureHubRepository.ProviderListener
      {
        Stopped = Stopped, Ready = BroughtUpToDate, FeaturesChanged = FeaturesChanged
      });
    }

    private void Stopped(ConnectionEvent happened, int connection) => Emit(new Happened
    {
      Payload = Event(ProviderEventTypes.ProviderStale, happened == ConnectionEvent.EnvironmentStale
        ? "The environment is stale: its features will not be updated again"
        : "The connection has permanently failed: features will not be updated again"),
      StoppedConnection = connection
    });

    private void FeaturesChanged(IReadOnlyCollection<string> keys)
    {
      var changed = Event(ProviderEventTypes.ProviderConfigurationChanged, "Features have changed");
      changed.FlagsChanged = keys.ToList();
      Emit(new Happened {Payload = changed});
    }

    // it never is once the connection has stopped for good, so another has replaced it
    private void BroughtUpToDate() => Emit(new Happened
    {
      Payload = Event(ProviderEventTypes.ProviderReady, "Another connection has brought the features up to date"), EndsStale = true
    });

    private ProviderEventPayload Event(ProviderEventTypes type, string message, ErrorType? error = null) =>
      new ProviderEventPayload {ProviderName = GetMetadata().Name, Type = type, Message = message, ErrorType = error};

    private void Emit(ProviderEventTypes type, string message, ErrorType? error = null) =>
      Emit(new Happened {Payload = Event(type, message, error)});

    private void Emit(Happened happened) => _events.Writer.TryWrite(happened);

    private void SendEvents() => _sending = Task.Run(async () =>
    {
      var stale = false; // have we said so?
      try
      {
        await Task.Delay(AfterReady, _shutdown.Token).ConfigureAwait(false);
        while (await _events.Reader.WaitToReadAsync(_shutdown.Token).ConfigureAwait(false))
        {
          while (_events.Reader.TryRead(out var happened))
          {
            if (happened.StoppedConnection is int stopped)
            {
              if (stale || !_repository.IsConnection(stopped)) continue;
              stale = true;
            }
            else if (happened.EndsStale)
            {
              // that one can have stopped as well by now, and even been replaced: we are still stale
              if (!stale || !_repository.HasRecovered) continue;
              stale = false;
            }

            await EventChannel.Writer.WriteAsync(happened.Payload, _shutdown.Token).ConfigureAwait(false);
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
      _following?.Dispose();
      await _sending.ConfigureAwait(false); // so that no event comes after this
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
        // OpenFeature does not initialise a provider again that it has shut down, and takes it as ready
        if (_shutdown.IsCancellationRequested) return Error(ErrorType.ProviderNotReady, HasBeenShutDown);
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

        // if there are none, a context that differs from the one they were asked for has its own asked for, below
        if (!_repository.HasFeatures && (attributes == null || _repository.HeaderWanted == attributes.Header && !IsAwaited(attributes)))
        {
          // when polling passively, nothing else asks for them again
          _ = _config.PollSafely();
          return Error(ErrorType.ProviderNotReady, "There are no features yet.");
        }

        attributes = attributes ?? Map(context);
        FeatureEvaluation evaluation;
        if (_config.ServerEvaluation)
        {
          using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel, _shutdown.Token);
          var (state, held) = await Read(key, attributes, stop.Token).ConfigureAwait(false);
          if (state != FeatureHubRepository.ContextState.Held)
          {
            return Error(ErrorType.ProviderNotReady, "The features for this context have not been received.");
          }

          evaluation = held == null ? null : _repository.Evaluate(held, attributes);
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
      catch (OperationCanceledException) when (_shutdown.IsCancellationRequested && !cancel.IsCancellationRequested)
      {
        return Error(ErrorType.ProviderNotReady, HasBeenShutDown);
      }
      catch (Exception e) when (!(e is OperationCanceledException && cancel.IsCancellationRequested))
      {
        return Error(ErrorType.General, e.Message);
      }
    }

    private bool IsAwaited(EvaluationAttributes context)
    {
      lock (_turns) return _turns.Exists(t => !t.IsOver && t.Context.Header == context.Header);
    }

    /// <summary>
    /// Gets a feature evaluated for this context, once it is its turn.
    /// </summary>
    /// <returns>not Held if it did not arrive in time, or the context has changed again since</returns>
    private async Task<(FeatureHubRepository.ContextState State, FeatureState Feature)> Read(string key,
      EvaluationAttributes context, CancellationToken cancel)
    {
      Turn turn;
      lock (_turns)
      {
        turn = _turns.Find(t => !t.IsOver && t.Context.Header == context.Header);
        if (turn == null)
        {
          _turns.Add(turn = new Turn(context));
          if (_turns.Count == 1) turn.Starts.SetResult(true);
        }

        turn.Readers++;
      }

      try
      {
        await UnlessCancelled(turn.Starts.Task, cancel).ConfigureAwait(false);
        bool fetches;
        lock (_turns)
        {
          fetches = !turn.IsFetching;
          turn.IsFetching = true;
        }

        if (fetches) _ = Fetch(turn);
        await UnlessCancelled(turn.Arrived.Task, cancel).ConfigureAwait(false);
        return await _repository.WaitForContext(context.Header, key, TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
      }
      finally
      {
        // the next can only replace the features once all of these have read them
        var isLast = false;
        lock (_turns)
        {
          if (--turn.Readers == 0)
          {
            isLast = turn.IsOver = true;
            _turns.Remove(turn);
            if (_turns.Count > 0) _turns[0].Starts.TrySetResult(true);
          }
        }

        if (isLast) turn.Unwanted.Cancel();
      }
    }

    private async Task Fetch(Turn turn)
    {
      Exception failure = null;
      try
      {
        await HoldContext(turn.Context, turn.Unwanted.Token).ConfigureAwait(false);
      }
      catch (Exception e)
      {
        failure = e;
      }

      lock (_turns) turn.IsOver = true;
      if (failure == null)
      {
        turn.Arrived.SetResult(true);
        return;
      }

      turn.Arrived.SetException(failure);
      _ = turn.Arrived.Task.Exception; // whoever still waits is told of it
    }

    private static async Task UnlessCancelled(Task task, CancellationToken cancel)
    {
      if (!task.IsCompleted)
      {
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancel.Register(() => cancelled.TrySetResult(true)))
        {
          await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false);
        }

        cancel.ThrowIfCancellationRequested();
      }

      await task.ConfigureAwait(false);
    }

    /// <summary>
    /// Has the repository hold the features evaluated for this context, if they arrive in time.
    /// </summary>
    private async Task HoldContext(EvaluationAttributes context, CancellationToken cancel)
    {
      if (_repository.HeaderWanted != context.Header)
      {
        // only one context is used at a time, so a flag that a listener has another thread read must not wait for this
        using (_repository.Later()) ChangeContext(context);
        TellInBackground();
      }
      else
      {
        await Refresh(cancel).ConfigureAwait(false);
      }

      await WaitForFeatures(async (time, stop) =>
      {
        var now = await _repository.WaitForContext(context.Header, "", time, stop).ConfigureAwait(false);
        return now.State != FeatureHubRepository.ContextState.Waiting;
      }, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// When polling passively, waits for old features to be fetched again.
    /// </summary>
    private async Task Refresh(CancellationToken cancel)
    {
      var before = _repository.FeatureHubUpdates;
      Task refresh;
      using (_repository.Later()) refresh = _config.PollSafely();
      TellInBackground();
      if (refresh.IsCompleted || _repository.Readyness != Readyness.Ready) return;

      using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel, _shutdown.Token))
      {
        // the features can be used before listeners have been told of them
        await Task.WhenAny(refresh, _repository.WaitForUpdate(before, stop.Token), Task.Delay(_options.WaitForReady, stop.Token))
          .ConfigureAwait(false);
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
