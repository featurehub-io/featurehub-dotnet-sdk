using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using IO.FeatureHub.SSE.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FeatureHubSDK
{
  /// <summary>
  /// Reads and writes features as JSON (featurehub-protocol.yaml encoding.feature_state). Reading accepts nulls where
  /// other SDKs write them, and never turns a string that looks like a date into one.
  /// </summary>
  internal static class FeatureStateJson
  {
    public static JToken Parse(string json)
    {
      using (var reader = new JsonTextReader(new StringReader(json)) {DateParseHandling = DateParseHandling.None})
      {
        var token = JToken.ReadFrom(reader);
        while (reader.Read())
        {
          if (reader.TokenType != JsonToken.Comment)
          {
            throw new JsonReaderException("There is more after the end of the JSON.");
          }
        }

        return token;
      }
    }

    /// <summary>
    /// Reads a list of features. One that is not valid is skipped, as if it was not there.
    /// </summary>
    public static List<FeatureState> ReadValid(JArray features, string environmentId = null)
    {
      var states = new List<FeatureState>();
      foreach (var feature in features)
      {
        try
        {
          states.Add(Read(feature, environmentId));
        }
        catch (FormatException e)
        {
          Log.Error(typeof(FeatureStateJson), $"featurehub: ignoring an invalid feature: {e.Message}");
        }
      }

      return states;
    }

    /// <summary>
    /// For messages. A damaged answer can have a URL as a feature's key, and so an API key or the user's context.
    /// </summary>
    public static string Named(string key) =>
      key != null && Regex.IsMatch(key, @"\A[A-Za-z0-9_.-]+\z") ? $"the feature {key}" : "a feature";

    /// <exception cref="FormatException">if it is not a feature, with a key, version and type</exception>
    public static FeatureState Read(JToken token, string environmentId = null)
    {
      if (!(token is JObject json))
      {
        throw new FormatException("a feature must be a JSON object");
      }

      var key = Text(json, "key") ?? throw new FormatException("a feature has no key");
      var id = Text(json, "id") ?? throw new FormatException($"{Named(key)} has no id");

      var feature = new FeatureState(id, key,
        json["l"]?.Type == JTokenType.Boolean && (bool) json["l"],
        Integer(json["version"]) ?? throw new FormatException($"{Named(key)} has no version"),
        Enum<FeatureValueType>(json["type"]) ?? throw new FormatException($"{Named(key)} has no valid type"),
        Value(json["value"]),
        environmentId: Text(json, "environmentId") ?? environmentId,
        strategies: (json["strategies"] as JArray)?.OfType<JObject>().Select(ReadStrategy).ToList())
      {
        V = Text(json, "v"),
        Fp = (json["fp"] as JObject)?.Properties().Where(p => p.Value.Type != JTokenType.Null)
          .ToDictionary(p => p.Name, p => Text(p.Value))
      };

      if (!JToken.DeepEquals(json, Write(feature))) feature.Json = (JObject) json.DeepClone();
      return feature;
    }

    /// <summary>
    /// Reads a deleted feature, of which only the key or the id matters.
    /// </summary>
    public static FeatureState ReadDeleted(JToken token)
    {
      var json = token as JObject;
      var key = json == null ? null : Text(json, "key");
      var id = json == null ? null : Text(json, "id");
      if (key == null && id == null) throw new FormatException("a deleted feature has no key or id");

      // the generated constructor insists on both
      return new FeatureState(id ?? "", key ?? "", false, Integer(json["version"]) ?? 0) {Id = id, Key = key};
    }

    private static FeatureRolloutStrategy ReadStrategy(JObject json) => new FeatureRolloutStrategy(
      id: Text(json, "id") ?? throw new FormatException("a rollout strategy has no id"),
      percentage: (int) (Integer(json["percentage"]) ?? 0),
      percentageAttributes: (json["percentageAttributes"] as JArray)?.Select(Text).Where(a => a != null).ToList(),
      value: Value(json["value"]),
      attributes: (json["attributes"] as JArray)?.OfType<JObject>().Select(ReadAttribute).ToList());

    // a conditional or type this SDK does not know is left as 0, which never matches
    private static FeatureRolloutStrategyAttribute ReadAttribute(JObject json) => new FeatureRolloutStrategyAttribute(
      conditional: Enum<RolloutStrategyAttributeConditional>(json["conditional"]) ?? 0,
      fieldName: Text(json, "fieldName") ?? throw new FormatException("a rollout strategy attribute has no fieldName"),
      values: (json["values"] as JArray)?.Select(Value).ToList(),
      type: Enum<RolloutStrategyFieldType>(json["type"]) ?? 0);

    public static JObject Write(FeatureState feature, bool strategies = true)
    {
      var json = new JObject
      {
        ["id"] = feature.Id,
        ["key"] = feature.Key,
        ["l"] = feature.L == true,
        ["version"] = feature.VarVersion,
        ["type"] = feature.Type == 0 ? null : EnumName(feature.Type)
      };

      if (feature.Value != null) json["value"] = JToken.FromObject(feature.Value);
      if (feature.V != null) json["v"] = feature.V;
      if (feature.Fp != null) json["fp"] = JObject.FromObject(feature.Fp);
      if (feature.EnvironmentId != null) json["environmentId"] = feature.EnvironmentId;
      if (strategies && feature.Strategies != null)
      {
        json["strategies"] = new JArray(feature.Strategies.Select(WriteStrategy));
      }

      return json;
    }

    private static JObject WriteStrategy(FeatureRolloutStrategy strategy)
    {
      var json = new JObject {["id"] = strategy.Id};
      if (strategy.Percentage.GetValueOrDefault() != 0) json["percentage"] = strategy.Percentage;
      if (strategy.PercentageAttributes != null) json["percentageAttributes"] = new JArray(strategy.PercentageAttributes);
      json["value"] = strategy.Value == null ? JValue.CreateNull() : JToken.FromObject(strategy.Value);
      json["attributes"] = new JArray((strategy.Attributes ?? new List<FeatureRolloutStrategyAttribute>())
        .Where(a => a.Conditional != 0 && a.Type != 0).Select(a => new JObject
        {
          ["conditional"] = EnumName(a.Conditional),
          ["fieldName"] = a.FieldName,
          ["values"] = new JArray((a.Values ?? new List<object>()).Select(v =>
            v == null ? JValue.CreateNull() : JToken.FromObject(v))),
          ["type"] = EnumName(a.Type)
        }));
      return json;
    }

    private static string Text(JObject json, string name) => json[name] == null ? null : Text(json[name]);

    private static string Text(JToken token) => token.Type == JTokenType.Null ? null
      : token is JValue value ? JsConvert.ToWire(value.Value)
      : token.ToString(Formatting.None);

    private static object Value(JToken token)
    {
      switch (token)
      {
        case null: return null;
        case JValue value: return value.Value;
        // a JSON feature's value is text, but an object is clear enough
        default: return token.ToString(Formatting.None);
      }
    }

    private static long? Integer(JToken token)
    {
      if (token == null || token.Type != JTokenType.Integer && token.Type != JTokenType.Float) return null;
      try
      {
        return token.Type == JTokenType.Integer ? (long) token : checked((long) Math.Truncate((double) token));
      }
      catch (OverflowException)
      {
        return null;
      }
    }

    private static T? Enum<T>(JToken token) where T : struct
    {
      if (token?.Type != JTokenType.String) return null;
      return EnumNames<T>.ByName.TryGetValue((string) token, out var value) ? value : (T?) null;
    }

    internal static string EnumName(Enum value) =>
      value.GetType().GetField(value.ToString())?.GetCustomAttributes(typeof(EnumMemberAttribute), false)
        .Cast<EnumMemberAttribute>().FirstOrDefault()?.Value ?? "";

    private static class EnumNames<T> where T : struct
    {
      public static readonly Dictionary<string, T> ByName =
        System.Enum.GetValues(typeof(T)).Cast<T>().ToDictionary(v => EnumName((Enum) (object) v));
    }
  }

  /// <summary>
  /// Sets of features as JSON, for a feature store to keep.
  /// </summary>
  public static class FeatureSetJson
  {
    /// <summary>
    /// Writes a set of features. One that was read from JSON keeps what this SDK does not know.
    /// </summary>
    public static string Write(IEnumerable<FeatureState> features) =>
      new JArray(features.Select(f => f.Json ?? FeatureStateJson.Write(f))).ToString(Formatting.None);

    /// <summary>
    /// Reads a set of features, skipping any that is not valid.
    /// </summary>
    /// <returns>the features, or null if the JSON is not a list, or has entries and none of them is a feature</returns>
    public static List<FeatureState> Read(string json)
    {
      try
      {
        if (json == null || !(FeatureStateJson.Parse(json) is JArray list)) return null;

        var features = FeatureStateJson.ReadValid(list);
        return features.Count == 0 && list.Count > 0 ? null : features;
      }
      catch (JsonException)
      {
        return null;
      }
    }
  }

  /// <summary>
  /// The SHA of a set of features' ids and versions (featurehub-protocol.yaml encoding.sha).
  /// </summary>
  public static class FeaturesSha
  {
    internal static string Input(IEnumerable<FeatureState> features) => string.Join("|",
      features.OrderBy(f => f.Id, StringComparer.Ordinal)
        .Select(f => f.Id + ":" + f.VarVersion.ToString(CultureInfo.InvariantCulture)));

    public static string Of(IEnumerable<FeatureState> features) => ContextHeader.Sha256Hex(Input(features));
  }
}
