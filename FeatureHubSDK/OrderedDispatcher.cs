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
      lock (_queue)
      {
        if (_draining) return;
        _draining = true;
      }

      while (true)
      {
        Action action;
        lock (_queue)
        {
          if (_queue.Count == 0)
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
