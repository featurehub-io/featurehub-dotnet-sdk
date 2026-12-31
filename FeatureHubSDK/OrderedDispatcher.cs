using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace FeatureHubSDK
{
  /// <summary>
  /// Tells listeners things one at a time, in the order they were queued. What happened is queued while a lock is
  /// held, and told once it is not, so a listener can call back into the SDK.
  /// </summary>
  internal sealed class OrderedDispatcher
  {
    private readonly Queue<Action> _queue = new Queue<Action>();
    private bool _draining;
    private int _held;
    [ThreadStatic] private static int _later;

    /// <summary>
    /// What this thread does, until the result is disposed of, tells nobody anything, as it is done with a lock (or
    /// something else that others wait for), which a listener, or a thread it waits for, may need. Drain after that.
    /// </summary>
    public static IDisposable Later() => new Scope();

    private sealed class Scope : IDisposable
    {
      public Scope() => _later++;
      public void Dispose() => _later--;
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
    /// Tells everything queued, unless that is already being done (by another thread, or by our caller).
    /// </summary>
    public void Drain()
    {
      if (_later > 0) return;

      lock (_queue)
      {
        if (_draining || _held > 0) return;
        _draining = true;
      }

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

    public void DrainInBackground() => Task.Run(Drain);
  }
}
