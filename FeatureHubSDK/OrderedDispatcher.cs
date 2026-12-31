using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FeatureHubSDK
{
  /// <summary>
  /// Tells listeners things one at a time, in the order they were queued. What happened is queued while a lock is
  /// held, and told once it is not, so a listener can call back into the SDK.
  /// </summary>
  internal sealed class OrderedDispatcher
  {
    private static readonly TimeSpan ForListeners = TimeSpan.FromMilliseconds(100);

    private readonly Queue<Action> _queue = new Queue<Action>();
    private bool _draining;
    private int _held;
    private readonly ThreadLocal<int> _later = new ThreadLocal<int>();

    /// <summary>
    /// What this thread does, until the result is disposed of, tells none of our listeners anything, as it is done with a lock (or
    /// something else that others wait for), which a listener, or a thread it waits for, may need. Drain after that.
    /// </summary>
    public IDisposable Later() => new Scope(_later);

    private sealed class Scope : IDisposable
    {
      private readonly ThreadLocal<int> _later;

      public Scope(ThreadLocal<int> later)
      {
        _later = later;
        _later.Value++;
      }

      public void Dispose() => _later.Value--;
    }

    /// <summary>
    /// The same, whichever thread it is on. Release it, and then Drain.
    /// </summary>
    public void Hold()
    {
      lock (_queue) _held++;
    }

    public void Release()
    {
      lock (_queue) _held--;
    }

    public void Enqueue(Action action)
    {
      lock (_queue)
      {
        _queue.Enqueue(action);
      }
    }

    /// <summary>
    /// Tells everything queued, unless that is already being done (by another thread, or by our caller), and waits for it.
    /// That is only for so long, as a listener can wait for another thread, which can wait for what our caller does next.
    /// </summary>
    public void Drain() => DrainInTime().Wait();

    public Task DrainInTime()
    {
      if (_later.Value > 0 || !Begin()) return Task.CompletedTask;

      // on a thread of its own, as a listener that blocks one of the pool's would hold up what else the SDK does there
      var told = Task.Factory.StartNew(TellAll, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
      return Task.WhenAny(told, Task.Delay(ForListeners));
    }

    private bool Begin()
    {
      lock (_queue)
      {
        if (_draining || _held > 0 || _queue.Count == 0) return false;
        return _draining = true;
      }
    }

    private void TellAll()
    {
      while (true)
      {
        Action action;
        lock (_queue)
        {
          if (_queue.Count == 0 || _held > 0)
          {
            _draining = false;
            return;
          }

          action = _queue.Dequeue();
        }

        try
        {
          action();
        }
        catch (Exception e)
        {
          Log.Exception(this, "featurehub: a listener failed", e);
        }
      }
    }

    /// <summary>
    /// Tells everything queued on this thread. Only for our own listeners, which wait for nothing, so locks do not matter.
    /// </summary>
    public void DrainHere()
    {
      if (Begin()) TellAll();
    }

    public void DrainInBackground()
    {
      if (Begin()) Task.Run(TellAll);
    }
  }
}
