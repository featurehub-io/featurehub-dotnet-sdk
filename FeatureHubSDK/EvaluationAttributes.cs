using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace FeatureHubSDK
{
  /// <summary>
  /// A context cannot be used: it has a value that is an object, or a list holding one, or see AnotherUserException.
  /// </summary>
  public class InvalidContextException : Exception
  {
    public InvalidContextException(string key) : base(
      $"Context attribute '{key}' must be a string, number, boolean or date-time, or a list of those.")
    {
    }

    private protected InvalidContextException(string message, Exception cause) : base(message, cause)
    {
    }
  }

  /// <summary>
  /// The attributes of one evaluation context, in the form they are compared with rollout strategies and sent to a
  /// server. Immutable.
  /// </summary>
  public sealed class EvaluationAttributes
  {
    private const string UserKeyName = "userkey";

    private static readonly HashSet<string> WellKnown =
      new HashSet<string> {"device", "country", "platform", "session", "version"};

    public static readonly EvaluationAttributes Empty =
      new EvaluationAttributes(new Dictionary<string, IReadOnlyList<string>>(), new HashSet<string>());

    private readonly Dictionary<string, IReadOnlyList<string>> _values;

    // JavaScript's falsy values (false, 0, NaN and ""), which count as absent in a percentage key
    private readonly HashSet<string> _falsy;

    private readonly Lazy<string> _header;

    // an application's own IClientContext, which can only be asked for attributes by name
    private readonly IClientContext _source;

    private EvaluationAttributes(IClientContext source) : this(new Dictionary<string, IReadOnlyList<string>>(),
      new HashSet<string>())
    {
      _source = source;
    }

    private EvaluationAttributes(Dictionary<string, IReadOnlyList<string>> values, HashSet<string> falsy)
    {
      _values = values;
      _falsy = falsy;
      _header = new Lazy<string>(() => ContextHeader.XFeatureHubHeader(values));
    }

    /// <summary>
    /// Maps a context as OpenFeature has it: `targetingKey` (or `userkey`) is the user key, and device, country,
    /// platform, session and version are recognised in any case. Nulls are left out.
    /// </summary>
    /// <exception cref="InvalidContextException">for a value that is an object, or a list with one in it</exception>
    public static EvaluationAttributes FromMap(IEnumerable<KeyValuePair<string, object>> context)
    {
      var values = new Dictionary<string, IReadOnlyList<string>>();
      var falsy = new HashSet<string>();

      foreach (var entry in context ?? Enumerable.Empty<KeyValuePair<string, object>>())
      {
        if (entry.Value == null) continue;

        var lower = entry.Key.ToLowerInvariant();
        var isUserKey = lower == "targetingkey" || lower == UserKeyName;
        var key = isUserKey ? UserKeyName : WellKnown.Contains(lower) ? lower : entry.Key;

        List<string> wire;
        var isFalsy = false;
        if (JsConvert.IsPrimitive(entry.Value))
        {
          wire = new List<string> {JsConvert.ToWire(entry.Value)};
          isFalsy = wire[0] == "" || !isUserKey &&
            (entry.Value is false || JsConvert.IsNumber(entry.Value) && (wire[0] == "0" || wire[0] == "NaN"));
        }
        else if (entry.Value is IEnumerable list && !(entry.Value is IDictionary))
        {
          wire = new List<string>();
          foreach (var element in list)
          {
            if (element == null) continue;
            if (!JsConvert.IsPrimitive(element)) throw new InvalidContextException(entry.Key);
            wire.Add(JsConvert.ToWire(element));
          }

          if (isUserKey) wire = new List<string> {string.Join(",", wire)};
        }
        else
        {
          throw new InvalidContextException(entry.Key);
        }

        values[key] = wire;
        falsy.Remove(key);
        if (isFalsy) falsy.Add(key);
      }

      return new EvaluationAttributes(values, falsy);
    }

    /// <summary>
    /// From attributes whose keys are already FeatureHub's own.
    /// </summary>
    public static EvaluationAttributes FromLists(IEnumerable<KeyValuePair<string, List<string>>> attributes)
    {
      var values = new Dictionary<string, IReadOnlyList<string>>();
      var falsy = new HashSet<string>();

      foreach (var attribute in attributes)
      {
        var wire = (attribute.Value ?? new List<string>()).Where(v => v != null).ToList();
        values[attribute.Key] = wire;
        if (wire.Count == 0 || wire.Count == 1 && wire[0] == "") falsy.Add(attribute.Key);
      }

      return new EvaluationAttributes(values, falsy);
    }

    internal static EvaluationAttributes From(IClientContext context) =>
      context == null ? null : (context as IAttributeSource)?.Attributes ?? new EvaluationAttributes(context);

    /// <summary>
    /// The attribute's values, or null if the context does not have it.
    /// </summary>
    public IReadOnlyList<string> Values(string name)
    {
      if (name == null) return null;
      if (_source == null) return _values.TryGetValue(name, out var values) ? values : null;

      var supplied = _source.GetAttrs(name);
      return supplied == null || supplied.Count == 0 ? null : supplied.Where(v => v != null).ToList();
    }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> All => _values;

    /// <summary>
    /// The attribute as part of a percentage key, or null if it is absent or empty.
    /// </summary>
    internal string PercentageValue(string name)
    {
      var values = Values(name);
      if (values == null || _falsy.Contains(name)) return null;
      var joined = string.Join(",", values);
      return _source != null && joined == "" ? null : joined;
    }

    internal string DefaultPercentageKey
    {
      get
      {
        if (_source != null) return _source.DefaultPercentageKey;
        var values = Values("session") ?? Values(UserKeyName);
        return values == null ? null : string.Join(",", values);
      }
    }

    /// <summary>
    /// The user key, or null.
    /// </summary>
    public string UserKey => Values(UserKeyName)?.FirstOrDefault();

    /// <summary>
    /// The x-featurehub header. Empty when no attribute has a value.
    /// </summary>
    public string Header => _header.Value;
  }

  internal interface IAttributeSource
  {
    EvaluationAttributes Attributes { get; }
  }
}
