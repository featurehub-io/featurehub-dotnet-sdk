using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IO.FeatureHub.SSE.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FeatureHubSDK
{
  /// <summary>
  /// A connection. If yours is replaced while it is still being made, what it goes on to say about itself is taken for the
  /// newer one's, as the repository cannot tell which of them said it.
  /// </summary>
  public interface IEdgeService
  {
    /// <summary>
    /// The features are now wanted for this context (its x-featurehub header, empty for none). Completes once they
    /// have arrived, or never will. In a connection of your own, give the features to repository.ForContext(header), so
    /// that any which arrive after the context has changed again are not taken for the new one's.
    /// </summary>
    Task ContextChange(string header);
    bool ClientEvaluation { get; }

    bool IsRequiresReplacementOnHeaderChange { get;  }
    void Close();

    /// <summary>
    /// Called to start, and then each time a feature is used.
    /// </summary>
    Task Poll();
  }

  internal static class EdgeServices
  {
    /// <summary>
    /// Polls because a feature is being used. A failure, which only a connection of the application's own can have, is
    /// logged, and the features held are used.
    /// </summary>
    /// <param name="instead">tells it the user's context, if that is to be done instead</param>
    public static Task PollSafely(this IEdgeService edge, Func<Task> instead = null)
    {
      try
      {
        var poll = (instead == null ? edge.Poll() : instead()) ?? Task.CompletedTask;
        if (poll.Status != TaskStatus.RanToCompletion)
        {
          poll.ContinueWith(t => Failed(edge, t.Exception), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        return poll;
      }
      catch (Exception e)
      {
        Failed(edge, e);
        return Task.CompletedTask;
      }
    }

    /// <summary>
    /// Closes, as the configuration has been or another connection is used from now on, so that nothing connects again.
    /// </summary>
    public static void CloseForGood(this IEdgeService edge)
    {
      if (edge is PollingEdgeService polling) polling.CloseForGood();
      else edge.Close();
    }

    /// <summary>
    /// The same, for what there is more to do after. One of the application's own that fails to close is logged.
    /// </summary>
    internal static void CloseSafely(this IEdgeService edge)
    {
      try
      {
        edge.CloseForGood();
      }
      catch (Exception e)
      {
        Log.Exception(edge, "featurehub: a connection failed to close", e);
      }
    }

    /// <summary>
    /// Null for a connection of the application's own.
    /// </summary>
    internal static FeatureHubRepository.Replacement ReplacementOf(IEdgeService edge) =>
      (edge as PollingEdgeService)?.Replacement ?? (edge as EventServiceListener)?.Replacement;

    private static void Failed(IEdgeService edge, Exception e) =>
      Log.Exception(edge, "featurehub: the features could not be refreshed", e);
  }

  /// <summary>
  /// Streams features from FeatureHub, over server sent events.
  /// </summary>
  public class EventServiceListener : IEdgeService
  {
    // FeatureHub never ends a connection sooner than this: something in front of it has
    internal static TimeSpan ShortConnection = TimeSpan.FromSeconds(10);
    private const int ShortConnectionsToWarn = 3;

    private readonly IFeatureRepositoryContext _repository;
    private readonly IFeatureHubConfig _config;
    private readonly ConnectionOptions _options;
    private readonly ReconnectPolicy _policy;
    private readonly TimeSpan _connectTimeout;
    private readonly EdgeHost _host;
    private readonly HttpClient _http;
    private readonly OneUser _user;

    private readonly object _lock = new object();
    private CancellationTokenSource _connection; // null until started
    private TaskCompletionSource<bool> _arrived = NewSignal();
    private string _header; // null until there is one
    private FeatureHubRepository.ContextOf _context; // what it connected for. A later one can have the same header
    private bool _closed;
    private bool _stopped;

    public EventServiceListener(IFeatureRepositoryContext repository, IFeatureHubConfig config)
    {
      _repository = repository;
      _config = config;
      _host = EdgeHost.Of(config);
      _user = ServerEvalFeatureContext.OneUserOf(config);
      _options = EdgeFeatureHubConfig.OptionsOf(config);
      _policy = _options.ReconnectPolicy ?? EnvironmentSettings.ReconnectPolicy();
      _policy.Validate();
      _connectTimeout = _options.ConnectTimeout;
      ReadTimeout = _options.ReadTimeout;
      if (ReadTimeout > TimeSpan.Zero && ReadTimeout <= TimeSpan.FromMinutes(5))
      {
        Log.Warn(this,
          "featurehub: the stream's read timeout should be more than 5 minutes, as FeatureHub can send nothing for that long");
      }

      _http = _options.HttpClient ?? SdkHttp.Streaming;
      _options.CheckHttpClient();

      // tell the repository about how evaluation works
      // this means features don't need to know about the IEdgeService
      _repository.ServerSideEvaluation = config.ServerEvaluation;
    }

    internal TimeSpan ReadTimeout { get; }
    internal IFeatureRepositoryContext Repository => _repository;
    internal FeatureHubRepository.Replacement Replacement { get; } = new FeatureHubRepository.Replacement();

    private static TaskCompletionSource<bool> NewSignal() =>
      new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool ClientEvaluation => !_config.ServerEvaluation;

    // the stream is replaced with one for the new context
    public bool IsRequiresReplacementOnHeaderChange => false;

    /// <summary>
    /// Connects, without waiting for features.
    /// </summary>
    public void Init()
    {
      lock (_lock)
      {
        if (_closed || _stopped || _connection != null) return;

        // a flag can be read before we are told of the context, and so can one with a connection that we replaced
        if (_config.ServerEvaluation && _header == null) _header = (_repository as FeatureHubRepository)?.HeaderToAskFor;
        Connect();
      }
    }

    public Task Poll()
    {
      Init();
      return _repository.Readyness == Readyness.Ready ? Task.CompletedTask : Arrived;
    }

    private Task Arrived
    {
      get
      {
        lock (_lock) return _closed || _stopped ? Task.CompletedTask : _arrived.Task;
      }
    }

    /// <summary>
    /// Connects for this context, and waits for its features. If another context replaces it meanwhile, waits for that
    /// one's, as this one's will not come.
    /// </summary>
    public Task ContextChange(string newHeader) => ContextChange(newHeader, true);

    /// <param name="isNew">false if the repository knows of it already. It can then have been told of a newer one since, which
    /// is connected for instead</param>
    internal Task ContextChange(string newHeader, bool isNew)
    {
      if (_config.ServerEvaluation)
      {
        try
        {
          _user.Check(newHeader);
        }
        catch (AnotherUserException e)
        {
          return Task.FromException(e);
        }

        if (isNew) (_repository as FeatureHubRepository)?.ContextChanging(newHeader);
      }

      CancellationTokenSource unwanted;
      Task change;
      lock (_lock)
      {
        change = Change(newHeader ?? "", out unwanted);
        if (!change.IsCompleted) change = UntilNewest(change, _arrived);
      }

      unwanted?.Cancel(); // not with the lock
      return change;
    }

    private async Task UntilNewest(Task change, TaskCompletionSource<bool> arrived)
    {
      while (true)
      {
        await change.ConfigureAwait(false);
        lock (_lock)
        {
          if (_arrived == arrived) return;
          arrived = _arrived;
          change = arrived.Task;
        }
      }
    }

    /// <param name="unwanted">the last stream, if it is replaced, to be cancelled without the lock</param>
    private Task Change(string newHeader, out CancellationTokenSource unwanted)
    {
      unwanted = null;
      lock (_lock)
      {
        // a listener told that the context changes can have changed it again by now, which is then what is wanted
        var context = _config.ServerEvaluation ? (_repository as FeatureHubRepository)?.ContextToAskFor : null;
        if (context != null) newHeader = context.Header;

        var isOther = newHeader != (_header ?? "") || _connection != null && context != _context;
        if (_config.ServerEvaluation && isOther && !_closed && !_stopped)
        {
          _header = newHeader;
          _arrived.TrySetResult(true); // nothing more will arrive for the last context: see UntilNewest
          _arrived = NewSignal();
          unwanted = _connection;
          Connect();
          return _arrived.Task;
        }
      }

      return Poll();
    }

    public void Close()
    {
      CancellationTokenSource unwanted;
      lock (_lock)
      {
        _closed = true;
        unwanted = _connection;
        _arrived.TrySetResult(true);
      }

      unwanted?.Cancel(); // not with the lock
    }

    private void Connect()
    {
      _connection = new CancellationTokenSource();
      var stream = new Stream(this, _header ?? "", _arrived, _connection.Token);
      _context = stream.Context;
      Task.Run(stream.Run);
    }

    /// <summary>
    /// The connection, and its reconnections, for one context.
    /// </summary>
    private sealed class Stream
    {
      private enum End
      {
        Clean,
        Failed,
        ServerError,
        Permanent,
        Stale
      }

      private readonly EventServiceListener _owner;
      private readonly string _header;
      private readonly TaskCompletionSource<bool> _arrived;
      private readonly CancellationToken _cancel;
      private readonly FeatureReceiver _receiver;

      private string _lastEventId;
      private bool _missedAnEvent;
      private TimeSpan? _serverRetry;
      private int _failures;
      private int _shortConnections;

      public Stream(EventServiceListener owner, string header, TaskCompletionSource<bool> arrived,
        CancellationToken cancel)
      {
        _owner = owner;
        _header = header;
        _arrived = arrived;
        _cancel = cancel;
        _receiver = new FeatureReceiver(owner._repository, owner._config.ServerEvaluation ? header : null, cancel,
          owner.Replacement);
        // until this context's features arrive we have none of its events, and an id would say that we do
        _missedAnEvent = owner._config.ServerEvaluation;
      }

      public FeatureHubRepository.ContextOf Context => _receiver.Context;

      public async Task Run()
      {
        try
        {
          while (!_cancel.IsCancellationRequested)
          {
            var end = await Open().ConfigureAwait(false);
            if (_cancel.IsCancellationRequested) return;

            if (end == End.Stale)
            {
              Stop(_receiver.MarkEnvironmentStale);
              return;
            }

            _failures = end == End.Clean ? 0 : _failures + 1;
            if (end == End.Permanent || _failures > _owner._policy.MaxAttempts)
            {
              if (Stop(_receiver.Fail))
              {
                Log.Error(this, "featurehub: the stream has permanently failed, and will not be reconnected");
              }

              return;
            }

            _receiver.Notify(SSEResultState.Bye, null);
            var delay = _owner._policy.Delay(_failures, end == End.ServerError, _serverRetry);
            Log.Trace(this, $"featurehub: reconnecting in {delay.TotalMilliseconds}ms");
            await Task.Delay(delay, _cancel).ConfigureAwait(false);
          }
        }
        catch (OperationCanceledException)
        {
          // closed, or replaced by a new context's
        }
        catch (Exception e)
        {
          Log.Exception(this, "featurehub: the stream failed unexpectedly", e);
          Stop(_receiver.Fail);
        }
      }

      /// <summary>
      /// Nothing will connect again, unless the context has changed: the new one's stream finds out for itself.
      /// </summary>
      /// <returns>false if it has, or this is closed</returns>
      private bool Stop(Func<Action, bool> notify)
      {
        if (_cancel.IsCancellationRequested) return false;

        using ((_owner._repository as FeatureHubRepository)?.Later())
        {
          if (!notify(() =>
          {
            lock (_owner._lock) _owner._stopped = true;
          })) return false;
        }

        TellListeners();
        _arrived.TrySetResult(true);
        return true;
      }

      private void TellListeners() => (_owner._repository as FeatureHubRepository)?.TellListeners();

      /// <summary>
      /// Makes one connection, and handles its events until it ends.
      /// </summary>
      private async Task<End> Open()
      {
        // measured from the request, as a proxy can hold back the response of a long connection
        var open = Stopwatch.StartNew();
        var streaming = false;
        var works = false;
        var end = End.Failed;

        try
        {
          using (var stop = CancellationTokenSource.CreateLinkedTokenSource(_cancel))
          using (var request = SdkHttp.Request(HttpMethod.Get,
                   _owner._host.StreamUrl(_owner._config.SdkKeys[0], _header)))
          {
            _owner._options.AddHeaders(request);
            request.Headers.Remove("Accept");
            request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
            request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
            if (_header != "") request.Headers.TryAddWithoutValidation("x-featurehub", _header);
            if (!string.IsNullOrEmpty(_lastEventId))
            {
              request.Headers.TryAddWithoutValidation("Last-Event-ID", _lastEventId);
            }

            Log.Info(this, $"featurehub: opening a stream to {_owner._host.ForMessages}");
            if (_owner._connectTimeout > TimeSpan.Zero) stop.CancelAfter(_owner._connectTimeout);

            using (var response = await SdkHttp.Send(
                     client => _owner._http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, client), stop.Token,
                     unwanted => unwanted.Dispose()).ConfigureAwait(false))
            {
              var status = (int) response.StatusCode;
              if (status != 200)
              {
                Log.Warn(this, $"featurehub: the server answered {status} to the stream");
                return !_owner._policy.ShouldRetryStatus(status) ? End.Permanent
                  : status >= 200 && status < 300 ? End.Failed : End.ServerError;
              }

              var type = response.Content.Headers.ContentType?.MediaType;
              if (type != null && !type.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
              {
                // the type is the server's own words, which could repeat the URL
                Log.Warn(this, "featurehub: the server answered with something that is not a stream of events");
                return End.Failed;
              }

              streaming = true;
              using (stop.Token.Register(response.Dispose)) // or a read could wait for ever
              using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
              using (var reader = new StreamReader(stream, Encoding.UTF8))
              {
                end = await Read(reader, stop, () => works = true).ConfigureAwait(false);
              }
            }
          }
        }
        catch (Exception e) when (!_cancel.IsCancellationRequested)
        {
          Log.Info(this, $"featurehub: the stream ended: {SdkHttp.Describe(e)}");
        }

        if (!streaming || end == End.Permanent || end == End.Stale || _cancel.IsCancellationRequested) return end;

        if (open.Elapsed < ShortConnection)
        {
          if (++_shortConnections == ShortConnectionsToWarn)
          {
            Log.Warn(this,
              "featurehub: something in front of FeatureHub is ending its event streams early. They must not be cached: a CDN or proxy has to pass them through.");
          }

          return End.Failed;
        }

        _shortConnections = 0;
        if (works) _failures = 0;
        return end;
      }

      private async Task<End> Read(StreamReader reader, CancellationTokenSource stop, Action works)
      {
        var name = "";
        var id = _lastEventId;
        var data = new StringBuilder();

        while (true)
        {
          stop.CancelAfter(_owner.ReadTimeout > TimeSpan.Zero ? _owner.ReadTimeout : Timeout.InfiniteTimeSpan);
          var line = await reader.ReadLineAsync().ConfigureAwait(false);
          if (line == null) return End.Failed; // it ended without a bye
          _cancel.ThrowIfCancellationRequested();

          if (line == "")
          {
            if (data.Length > 0) data.Length--; // the last new line
            Log.Trace(this, $"featurehub: received {name}");
            var end = Handle(name, data.ToString(), id, works);
            if (end != null) return end.Value;

            name = "";
            data.Clear();
            continue;
          }

          var colon = line.IndexOf(':');
          var field = colon < 0 ? line : line.Substring(0, colon);
          var value = colon < 0 ? "" : line.Substring(colon + 1);
          if (value.StartsWith(" ", StringComparison.Ordinal)) value = value.Substring(1);

          switch (field)
          {
            case "event":
              name = value;
              break;
            case "data":
              data.Append(value).Append('\n');
              break;
            case "id":
              if (value.IndexOf('\0') < 0) id = value;
              break;
            case "retry":
              if (int.TryParse(value, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var milliseconds))
              {
                var retry = TimeSpan.FromMilliseconds(milliseconds);
                _serverRetry = retry < ReconnectPolicy.MinServerRetry ? ReconnectPolicy.MinServerRetry : retry;
              }

              break;
          }
        }
      }

      /// <returns>how the connection ended, if this event ends it</returns>
      private End? Handle(string name, string data, string id, Action works)
      {
        var state = SSEResultState.Ack;
        var valid = true;

        switch (name)
        {
          case "features":
            state = SSEResultState.Features;
            break;
          case "feature":
            state = SSEResultState.Feature;
            break;
          case "delete_feature":
            state = SSEResultState.DeleteFeature;
            break;
          case "ack": // whatever its data is: a heartbeat's is not an object
            works();
            break;
          case "bye":
            works();
            Remember(id);
            return End.Clean;
          case "failure":
            return End.Permanent;
          case "config":
            works();
            if (IsStale(data)) return End.Stale;
            break;
        }

        if (state != SSEResultState.Ack)
        {
          works();
          valid = data != "";
          if (valid)
          {
            using ((_owner._repository as FeatureHubRepository)?.Later()) valid = _receiver.Notify(state, data);
            // first, as one can change the context, and what waits for these features then waits for that one's
            TellListeners();
            if (state == SSEResultState.Features && valid) _arrived.TrySetResult(true);
          }
        }

        if (!valid)
        {
          // A later event's id would also say that we have this one. With none, a reconnection gets everything.
          _missedAnEvent = true;
          _lastEventId = null;
        }
        else if (state == SSEResultState.Features)
        {
          _missedAnEvent = false;
        }

        Remember(id);
        return null;
      }

      private void Remember(string id)
      {
        if (!_missedAnEvent) _lastEventId = id;
      }

      // that the key is there is enough, whatever its value
      private static bool IsStale(string data)
      {
        try
        {
          return FeatureStateJson.Parse(data) is JObject config && config.ContainsKey("edge.stale");
        }
        catch (JsonException)
        {
          return false;
        }
      }
    }
  }
}
