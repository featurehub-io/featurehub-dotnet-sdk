using System;
using System.Linq;

namespace FeatureHubSDK
{
  /// <summary>
  /// A server evaluated API key, or your own server when it is sent the context, was given another user's context. It
  /// has been ignored: nothing was asked for, and the features held are still the first user's.
  /// </summary>
  public class AnotherUserException : InvalidContextException
  {
    internal AnotherUserException() : base(
      "This configuration sends its context to be evaluated, so it is for one user, and this context has another user " +
      "key (or has none, or is the first with one). Close the configuration or provider, and create a new one for " +
      "another user. For many users, use a client evaluated API key.", null)
    {
    }
  }

  /// <summary>
  /// Whose features a configuration that sends its context has. The first context says, and having no user key counts
  /// as a user of its own.
  /// </summary>
  internal sealed class OneUser
  {
    private const string UserKey = "userkey=";

    private readonly object _lock = new object();
    private string _user;
    private bool _known;
    private string _notYetKnown;

    /// <summary>
    /// Takes this context's user as ours if there is none yet, and otherwise throws an AnotherUserException if it is
    /// not the same one.
    /// </summary>
    /// <param name="header">the context's x-featurehub header</param>
    public void Claim(string header) => Check(header, true);

    /// <summary>
    /// As Claim, for a connection. It does not take a context a provider only starts with as being anyone's.
    /// </summary>
    public void Check(string header) => Check(header, false);

    private void Check(string header, bool claims)
    {
      header = header ?? "";
      var user = Of(header);
      lock (_lock)
      {
        if (_known)
        {
          if (user != _user) throw new AnotherUserException();
          return;
        }

        if (!claims && header == _notYetKnown) return;
        _known = true;
        _user = user;
      }
    }

    /// <summary>
    /// Is this context another user's than ours? If there is no user yet it is not, and it does not become ours.
    /// </summary>
    public bool Refuses(string header)
    {
      lock (_lock) return _known && Of(header) != _user;
    }

    /// <summary>
    /// Does this context have a user key?
    /// </summary>
    public static bool IsIn(string header) => Of(header) != null;

    /// <summary>
    /// A provider is starting with this context. If it has no user key then it is not anyone's: the first flag used
    /// says who the user is.
    /// </summary>
    /// <returns>false if it is not to be used, as we already have a user, and it is empty or they have a key</returns>
    public bool Start(string header)
    {
      lock (_lock)
      {
        if (Of(header) == null)
        {
          // an anonymous user can start with other attributes than those they had
          if (_known) return _user == null && header != "" && header != UserKey;
          _notYetKnown = header;
          return true;
        }
      }

      Claim(header);
      return true;
    }

    // an empty key is no key. Commas in the values are encoded
    private static string Of(string header)
    {
      var user = header.Split(',').FirstOrDefault(a => a.StartsWith(UserKey, StringComparison.Ordinal));
      return user == null || user.Length == UserKey.Length ? null : user;
    }
  }
}
