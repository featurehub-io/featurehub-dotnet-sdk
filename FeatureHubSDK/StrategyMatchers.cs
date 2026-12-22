using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using IO.FeatureHub.SSE.Model;

namespace FeatureHubSDK
{
  public interface IPercentageCalculator
  {
    int DetermineClientPercentage(string percentageText, string featureId);
  }

  public class PercentageMurmur3Calculator : IPercentageCalculator
  {
    private const int MaxPercentage = 1000000;

    public int DetermineClientPercentage(string percentageText, Guid featureId) =>
      DetermineClientPercentage(percentageText, featureId.ToString());

    public int DetermineClientPercentage(string percentageText, string featureId)
    {
      return (int) Math.Floor(Hash(percentageText + featureId) / 4294967296d * MaxPercentage);
    }

    /// <summary>
    /// MurmurHash3, x86, 32 bit, with a seed of 0, of the text's UTF-8 bytes.
    /// </summary>
    internal static uint Hash(string text)
    {
      const uint c1 = 0xcc9e2d51, c2 = 0x1b873593;
      var data = Encoding.UTF8.GetBytes(text);
      uint h = 0, k = 0;

      unchecked
      {
        var blocks = data.Length / 4 * 4;
        for (var i = 0; i < blocks; i += 4)
        {
          k = (uint) (data[i] | data[i + 1] << 8 | data[i + 2] << 16 | data[i + 3] << 24);
          h ^= Rotate(k * c1, 15) * c2;
          h = Rotate(h, 13) * 5 + 0xe6546b64;
        }

        k = 0;
        for (var i = data.Length - 1; i >= blocks; i--)
        {
          k = k << 8 | data[i];
        }

        h ^= Rotate(k * c1, 15) * c2;

        h ^= (uint) data.Length;
        h = (h ^ h >> 16) * 0x85ebca6b;
        h = (h ^ h >> 13) * 0xc2b2ae35;
        return h ^ h >> 16;
      }
    }

    private static uint Rotate(uint value, int by) => value << by | value >> (32 - by);
  }

  public class Applied
  {
    internal static readonly Applied NotMatched = new Applied(false, null);

    public bool Matched { get; }
    public object Value { get; }

    /// <summary>
    /// The id of the strategy that matched.
    /// </summary>
    public string StrategyId { get; }

    /// <summary>
    /// True if the strategy that matched is a percentage rollout.
    /// </summary>
    public bool Split { get; }

    public Applied(bool matched, object value, string strategyId = null, bool split = false)
    {
      Matched = matched;
      Value = value;
      StrategyId = strategyId;
      Split = split;
    }
  }

  /// <summary>
  /// Applies a feature's rollout strategies to a context, as rollout-strategies.yaml 2.0.0 specifies.
  /// </summary>
  public class ApplyFeature
  {
    private readonly IPercentageCalculator _percentageCalculator;
    private readonly IMatcherRepository _matcherRepository;

    public ApplyFeature(IPercentageCalculator percentageCalculator, IMatcherRepository matcherRepository)
    {
      _percentageCalculator = percentageCalculator;
      _matcherRepository = matcherRepository;
    }

    public Applied Apply(List<FeatureRolloutStrategy> strategies, string key, Guid featureValueId,
      IClientContext context) => Apply(strategies, key, featureValueId.ToString(), context);

    public Applied Apply(List<FeatureRolloutStrategy> strategies, string key, string featureValueId,
      IClientContext context) => Apply(strategies, featureValueId, EvaluationAttributes.From(context));

    public Applied Apply(List<FeatureRolloutStrategy> strategies, string featureValueId, EvaluationAttributes context)
    {
      if (context == null || strategies == null)
      {
        return Applied.NotMatched;
      }

      int? percentage = null;
      string percentageKey = null;
      var used = new Dictionary<string, int>(); // how much of 100% earlier strategies have taken, per percentage key
      var defaultPercentageKey = context.DefaultPercentageKey;

      foreach (var strategy in strategies)
      {
        var hasAttributes = strategy.Attributes != null && strategy.Attributes.Count > 0;
        var share = strategy.Percentage ?? 0;

        if (share == 0)
        {
          if (hasAttributes && MatchAttributes(context, strategy))
          {
            return new Applied(true, strategy.Value, strategy.Id);
          }

          continue;
        }

        var hasPercentageAttributes = strategy.PercentageAttributes != null && strategy.PercentageAttributes.Count > 0;
        if (!hasPercentageAttributes && string.IsNullOrEmpty(defaultPercentageKey))
        {
          continue;
        }

        var newPercentageKey = hasPercentageAttributes
          ? string.Join("$", strategy.PercentageAttributes.Select(name => context.PercentageValue(name) ?? "<none>"))
          : defaultPercentageKey;

        if (percentage == null || newPercentageKey != percentageKey)
        {
          percentageKey = newPercentageKey;
          percentage = _percentageCalculator.DetermineClientPercentage(percentageKey, featureValueId);
        }

        used.TryGetValue(percentageKey, out var alreadyUsed);

        if (hasAttributes)
        {
          // one with attributes stands alone: it does not stack on the strategies before it
          if (percentage <= share && MatchAttributes(context, strategy))
          {
            return new Applied(true, strategy.Value, strategy.Id, true);
          }
        }
        else
        {
          if (percentage <= alreadyUsed + share)
          {
            return new Applied(true, strategy.Value, strategy.Id, true);
          }

          used[percentageKey] = alreadyUsed + share;
        }
      }

      return Applied.NotMatched;
    }

    private bool MatchAttributes(EvaluationAttributes context, FeatureRolloutStrategy strategy) =>
      strategy.Attributes.All(attribute => MatchAttribute(context, attribute));

    private bool MatchAttribute(EvaluationAttributes context, FeatureRolloutStrategyAttribute attribute)
    {
      var supplied = context.Values(attribute.FieldName);

      if (supplied == null ||
          supplied.Count == 0 && string.Equals(attribute.FieldName, "now", StringComparison.OrdinalIgnoreCase))
      {
        switch (attribute.Type)
        {
          case RolloutStrategyFieldType.DATE:
            supplied = new[] {JsConvert.DateToString(DateTime.UtcNow)};
            break;
          case RolloutStrategyFieldType.DATETIME:
            supplied = new[] {JsConvert.DateTimeToString(DateTime.UtcNow)};
            break;
          default:
            return false;
        }
      }

      var matcher = _matcherRepository.FindMatcher(attribute);

      // what is not a value of the attribute's type is dropped, as if it had not been supplied
      var elements = supplied.Where(matcher.Converts).ToList();
      if (elements.Count == 0)
      {
        return false;
      }

      // an exclusion has to hold for all of the user's values, anything else for just one of them
      return attribute.Conditional == RolloutStrategyAttributeConditional.NOTEQUALS ||
             attribute.Conditional == RolloutStrategyAttributeConditional.EXCLUDES
        ? elements.All(value => matcher.Match(value, attribute))
        : elements.Any(value => matcher.Match(value, attribute));
    }
  }

  public interface IStrategyMatcher
  {
    /// <summary>
    /// Is this a value of the matcher's type? One that is not is ignored, whatever the conditional.
    /// </summary>
    bool Converts(string suppliedValue);

    bool Match(string suppliedValue, FeatureRolloutStrategyAttribute attr);
  }

  public interface IMatcherRepository
  {
    IStrategyMatcher FindMatcher(FeatureRolloutStrategyAttribute attr);
  }

  public class MatcherRegistry : IMatcherRepository
  {
    private static readonly Dictionary<RolloutStrategyFieldType, IStrategyMatcher> Matchers =
      new Dictionary<RolloutStrategyFieldType, IStrategyMatcher>
      {
        [RolloutStrategyFieldType.STRING] = new StringMatcher(),
        [RolloutStrategyFieldType.SEMANTICVERSION] = new SemanticVersionMatcher(),
        [RolloutStrategyFieldType.NUMBER] = new NumberMatcher(),
        [RolloutStrategyFieldType.DATE] = new DateMatcher(),
        [RolloutStrategyFieldType.DATETIME] = new DateTimeMatcher(),
        [RolloutStrategyFieldType.BOOLEAN] = new BooleanMatcher(),
        [RolloutStrategyFieldType.IPADDRESS] = new IPNetworkMatcher()
      };

    private static readonly IStrategyMatcher Fallthrough = new FallthroughMatcher();

    public IStrategyMatcher FindMatcher(FeatureRolloutStrategyAttribute attr) =>
      Matchers.TryGetValue(attr.Type, out var matcher) ? matcher : Fallthrough;

    private class FallthroughMatcher : IStrategyMatcher
    {
      public bool Converts(string suppliedValue) => false;
      public bool Match(string suppliedValue, FeatureRolloutStrategyAttribute attr) => false;
    }
  }

  internal static class MatcherValues
  {
    public static IEnumerable<object> NonNull(FeatureRolloutStrategyAttribute attr) =>
      attr.Values == null ? Enumerable.Empty<object>() : attr.Values.Where(v => v != null);

    public static IEnumerable<string> Strings(FeatureRolloutStrategyAttribute attr) =>
      NonNull(attr).Select(JsConvert.ToWire);
  }

  internal class BooleanMatcher : IStrategyMatcher
  {
    public bool Converts(string suppliedValue) => JsConvert.ToBool(suppliedValue) != null;

    public bool Match(string suppliedValue, FeatureRolloutStrategyAttribute attr)
    {
      var supplied = JsConvert.ToBool(suppliedValue);
      // only the first value counts
      var value = MatcherValues.NonNull(attr).Select(JsConvert.ToBool).FirstOrDefault(v => v != null);

      if (supplied == null || value == null)
      {
        return false;
      }

      switch (attr.Conditional)
      {
        case RolloutStrategyAttributeConditional.EQUALS:
          return supplied == value;
        case RolloutStrategyAttributeConditional.NOTEQUALS:
          return supplied != value;
        default:
          return false;
      }
    }
  }

  internal class StringMatcher : IStrategyMatcher
  {
    public virtual bool Converts(string suppliedValue) => suppliedValue != null;

    /// <summary>
    /// The supplied value in the form it is compared in. Only called with one that Converts.
    /// </summary>
    protected virtual string Supplied(string suppliedValue) => suppliedValue;

    protected virtual string Value(object value) => JsConvert.ToWire(value);

    public bool Match(string suppliedValue, FeatureRolloutStrategyAttribute attr)
    {
      if (!Converts(suppliedValue))
      {
        return false;
      }

      var supplied = Supplied(suppliedValue);
      var vals = MatcherValues.NonNull(attr).Select(Value);

      switch (attr.Conditional)
      {
        case RolloutStrategyAttributeConditional.EQUALS:
          return vals.Any(v => v == supplied);
        case RolloutStrategyAttributeConditional.NOTEQUALS:
          return vals.All(v => v != supplied);
        case RolloutStrategyAttributeConditional.ENDSWITH:
          return vals.Any(v => supplied.EndsWith(v, StringComparison.Ordinal));
        case RolloutStrategyAttributeConditional.STARTSWITH:
          return vals.Any(v => supplied.StartsWith(v, StringComparison.Ordinal));
        case RolloutStrategyAttributeConditional.GREATER:
          return vals.Any(v => string.CompareOrdinal(supplied, v) > 0);
        case RolloutStrategyAttributeConditional.GREATEREQUALS:
          return vals.Any(v => string.CompareOrdinal(supplied, v) >= 0);
        case RolloutStrategyAttributeConditional.LESS:
          return vals.Any(v => string.CompareOrdinal(supplied, v) < 0);
        case RolloutStrategyAttributeConditional.LESSEQUALS:
          return vals.Any(v => string.CompareOrdinal(supplied, v) <= 0);
        case RolloutStrategyAttributeConditional.INCLUDES:
          return vals.Any(supplied.Contains);
        case RolloutStrategyAttributeConditional.EXCLUDES:
          return !vals.Any(supplied.Contains);
        case RolloutStrategyAttributeConditional.REGEX:
          return vals.Any(v => JsRegex.IsMatch(supplied, v));
        default:
          return false;
      }
    }
  }

  internal class DateMatcher : StringMatcher
  {
    public override bool Converts(string suppliedValue) => JsConvert.ParseIsoDateTime(suppliedValue) != null;

    protected override string Supplied(string suppliedValue) =>
      JsConvert.DateToString(JsConvert.ParseIsoDateTime(suppliedValue).Value);
  }

  internal class DateTimeMatcher : StringMatcher
  {
    public override bool Converts(string suppliedValue) => JsConvert.ParseIsoDateTime(suppliedValue) != null;

    protected override string Supplied(string suppliedValue) =>
      JsConvert.DateTimeToString(JsConvert.ParseIsoDateTime(suppliedValue).Value);

    protected override string Value(object value)
    {
      var text = JsConvert.ToWire(value);
      var parsed = JsConvert.ParseIsoDateTime(text);
      return parsed == null ? text : JsConvert.DateTimeToString(parsed.Value);
    }
  }

  internal class NumberMatcher : IStrategyMatcher
  {
    public bool Converts(string suppliedValue) => JsConvert.StrictNumber(suppliedValue) != null;

    public bool Match(string suppliedValue, FeatureRolloutStrategyAttribute attr)
    {
      if (!(JsConvert.StrictNumber(suppliedValue) is double supplied))
      {
        return false;
      }

      var vals = MatcherValues.NonNull(attr).Select(JsConvert.StrictNumber).Where(v => v != null)
        .Select(v => v.Value);

      switch (attr.Conditional)
      {
        case RolloutStrategyAttributeConditional.EQUALS:
          return vals.Any(v => supplied == v);
        case RolloutStrategyAttributeConditional.NOTEQUALS:
          return vals.All(v => supplied != v);
        case RolloutStrategyAttributeConditional.GREATER:
          return vals.Any(v => supplied > v);
        case RolloutStrategyAttributeConditional.GREATEREQUALS:
          return vals.Any(v => supplied >= v);
        case RolloutStrategyAttributeConditional.LESS:
          return vals.Any(v => supplied < v);
        case RolloutStrategyAttributeConditional.LESSEQUALS:
          return vals.Any(v => supplied <= v);
        default:
          return false; // the string conditionals mean nothing for a number
      }
    }
  }

  internal class SemanticVersionMatcher : IStrategyMatcher
  {
    public bool Converts(string suppliedValue) => SemVer.TryParse(suppliedValue) != null;

    public bool Match(string suppliedValue, FeatureRolloutStrategyAttribute attr)
    {
      var supplied = SemVer.TryParse(suppliedValue);
      if (supplied == null)
      {
        return false;
      }

      // values that are not versions, or ranges for INCLUDES and EXCLUDES, are ignored
      var compared = MatcherValues.Strings(attr).Select(SemVer.TryParse).Where(v => v != null)
        .Select(v => supplied.CompareTo(v));
      var included = MatcherValues.Strings(attr).Select(SemVerRange.TryParse).Where(r => r != null)
        .Select(r => r.Includes(supplied));

      switch (attr.Conditional)
      {
        case RolloutStrategyAttributeConditional.EQUALS:
          return compared.Any(c => c == 0);
        case RolloutStrategyAttributeConditional.NOTEQUALS:
          return compared.All(c => c != 0);
        case RolloutStrategyAttributeConditional.GREATER:
          return compared.Any(c => c > 0);
        case RolloutStrategyAttributeConditional.GREATEREQUALS:
          return compared.Any(c => c >= 0);
        case RolloutStrategyAttributeConditional.LESS:
          return compared.Any(c => c < 0);
        case RolloutStrategyAttributeConditional.LESSEQUALS:
          return compared.Any(c => c <= 0);
        case RolloutStrategyAttributeConditional.INCLUDES:
          return included.Any(i => i);
        case RolloutStrategyAttributeConditional.EXCLUDES:
          return !included.Any(i => i);
        default:
          return false;
      }
    }
  }

  internal class IPNetworkMatcher : IStrategyMatcher
  {
    public bool Converts(string suppliedValue) => suppliedValue != null && Netmask.TryParse(suppliedValue) != null;

    public bool Match(string suppliedValue, FeatureRolloutStrategyAttribute attr)
    {
      if (!Converts(suppliedValue))
      {
        return false;
      }

      var supplied = Netmask.TryParse(suppliedValue);
      var blocks = MatcherValues.Strings(attr).Select(Netmask.TryParse).ToList();

      switch (attr.Conditional)
      {
        case RolloutStrategyAttributeConditional.EQUALS:
        case RolloutStrategyAttributeConditional.INCLUDES:
          return blocks.Any(b => b != null && b.Contains(supplied));
        case RolloutStrategyAttributeConditional.NOTEQUALS:
        case RolloutStrategyAttributeConditional.EXCLUDES:
          // an address cannot be said to be outside a block that cannot be read
          return blocks.All(b => b != null && !b.Contains(supplied));
        default:
          return false;
      }
    }
  }
}
