using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IO.FeatureHub.SSE.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace FeatureHubSDK
{
  /// <summary>
  /// Somewhere features are kept, so they are there before FeatureHub answers.
  /// </summary>
  public interface IFeatureStore
  {
    /// <summary>
    /// Loads the features held, if any, into target.Repository with UpdateFeatures and a source of its own,
    /// whose name must end in "-store" ("my-cache-store", say), as its features are taken for FeatureHub's if not. It also
    /// follows AddFeatureUpdateListener to keep its copy up to date, ignoring updates from its own source. Completes
    /// once the features are loaded.
    /// </summary>
    Task Attach(FeatureStoreTarget target);

    /// <summary>
    /// Is it attached and working?
    /// </summary>
    bool Connected { get; }

    /// <summary>
    /// Stops following updates. A closed store is not attached again.
    /// </summary>
    Task Close();
  }

  /// <summary>
  /// What a feature store is for.
  /// </summary>
  public sealed class FeatureStoreTarget
  {
    private const string NoEnvironment = "3ea0f571-c153-48bf-9543-df76c6f9ca50";

    public FeatureHubRepository Repository { get; }

    /// <summary>
    /// FeatureHub's URL, or null without a FeatureHub connection.
    /// </summary>
    public string Host { get; }

    public string ApiKey { get; }

    /// <summary>
    /// Your own server's features, if they come from there.
    /// </summary>
    public string FeaturesUrl { get; }

    /// <summary>
    /// True if a store that processes share must only read: it neither follows updates nor writes.
    /// </summary>
    public bool ReadOnly { get; }

    /// <summary>
    /// True if ApiKey is only the first of several, so the features are of several environments.
    /// </summary>
    public bool SeveralApiKeys { get; }

    public FeatureStoreTarget(FeatureHubRepository repository, string host = null, string apiKey = null,
      string featuresUrl = null, bool readOnly = false, bool severalApiKeys = false)
    {
      Repository = repository;
      Host = host;
      ApiKey = apiKey;
      FeaturesUrl = featuresUrl;
      ReadOnly = readOnly;
      SeveralApiKeys = severalApiKeys;
    }

    public bool ConnectsToFeatureHub => Host != null && ApiKey != null;

    public bool ClientEvaluated => ApiKey?.Contains("*") == true;

    /// <summary>
    /// The environment's id, from the API key. Without one it is the same for everyone.
    /// </summary>
    public string EnvironmentId
    {
      get
      {
        var parts = ApiKey?.Split('/');
        return parts?.Length == 3 ? parts[1] : parts?.Length == 2 ? parts[0] : NoEnvironment;
      }
    }

    /// <summary>
    /// Unique to the environment and key, or null.
    /// </summary>
    public string FeatureUrl => ConnectsToFeatureHub ? new EdgeHost(Host).FeatureUrl(ApiKey) : FeaturesUrl;
  }

  /// <summary>
  /// The YAML file of features used in local development.
  /// </summary>
  internal static class LocalYaml
  {
    public static string FileName(string fileName) =>
      fileName ?? EnvironmentSettings.Get("FEATUREHUB_LOCAL_YAML") ?? "featurehub-features.yaml";

    /// <summary>
    /// The file's flagValues. A file that cannot be read has none.
    /// </summary>
    public static Dictionary<string, JToken> Read(string fileName)
    {
      try
      {
        var yaml = new YamlStream();
        using (var reader = new StreamReader(fileName))
        {
          yaml.Load(reader);
        }

        if (yaml.Documents.Count > 0 && yaml.Documents[0].RootNode is YamlMappingNode root &&
            root.Children.TryGetValue(new YamlScalarNode("flagValues"), out var node) &&
            node is YamlMappingNode flags)
        {
          return flags.Children.ToDictionary(f => (f.Key as YamlScalarNode)?.Value ?? f.Key.ToString(),
            f => Convert(f.Value));
        }

        Log.Error(typeof(LocalYaml), $"featurehub: {fileName} has no flagValues");
      }
      catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is YamlException ||
                                e is ArgumentException || e is NotSupportedException)
      {
        Log.Error(typeof(LocalYaml), $"featurehub: {fileName} cannot be read: {Describe(e)}");
      }

      return new Dictionary<string, JToken>();
    }

    // What the parser says can quote the file. For an alias it does not know, it gives no position.
    private static string Describe(Exception error) => SdkHttp.Describe(error) +
      (error is YamlException yaml && !yaml.Start.Equals(Mark.Empty) ? $" at line {yaml.Start.Line}" : "");

    private static JToken Convert(YamlNode node)
    {
      switch (node)
      {
        case YamlMappingNode map:
          var json = new JObject();
          foreach (var entry in map.Children)
          {
            json[(entry.Key as YamlScalarNode)?.Value ?? entry.Key.ToString()] = Convert(entry.Value);
          }

          return json;
        case YamlSequenceNode list:
          return new JArray(list.Children.Select(Convert));
        case YamlScalarNode scalar:
          return scalar.Style == ScalarStyle.Plain || scalar.Style == ScalarStyle.Any
            ? Plain(scalar.Value)
            : new JValue(scalar.Value);
        default:
          return JValue.CreateNull();
      }
    }

    // the types a plain scalar has in YAML 1.2's core schema
    private static JToken Plain(string value)
    {
      switch (value)
      {
        case null:
        case "":
        case "~":
        case "null":
        case "Null":
        case "NULL":
          return JValue.CreateNull();
        case "true":
        case "True":
        case "TRUE":
          return new JValue(true);
        case "false":
        case "False":
        case "FALSE":
          return new JValue(false);
      }

      if (System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?\z") &&
          double.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var number) && !double.IsInfinity(number))
      {
        // 1.0 is 1
        return Math.Floor(number) == number && Math.Abs(number) <= 9007199254740991
          ? new JValue((long) number)
          : new JValue(number);
      }

      return new JValue(value);
    }
  }

  /// <summary>
  /// Loads the features in a YAML file, so they exist without FeatureHub. For local development, with
  /// LocalYamlValueInterceptor.
  /// </summary>
  public sealed class LocalYamlFeatureStore : IFeatureStore
  {
    private readonly string _fileName;

    /// <param name="fileName">if not given, the FEATUREHUB_LOCAL_YAML environment variable, or
    /// featurehub-features.yaml</param>
    public LocalYamlFeatureStore(string fileName = null)
    {
      _fileName = LocalYaml.FileName(fileName);
    }

    public bool Connected { get; private set; }

    public Task Attach(FeatureStoreTarget target)
    {
      var features = LocalYaml.Read(_fileName).Select(f => Feature(f.Key, f.Value, target.EnvironmentId)).ToList();
      Connected = features.Count == 0 || target.Repository.LoadBeforeFeatureHub(features, FeatureSources.LocalYaml);
      if (!Connected)
      {
        Log.Warn(this, $"featurehub: {_fileName} is ignored, as FeatureHub's features are already here. Add the store before connecting");
      }

      return Task.CompletedTask;
    }

    private static FeatureState Feature(string key, JToken value, string environmentId)
    {
      var isBoolean = value.Type == JTokenType.Boolean ||
                      value.Type == JTokenType.String && JsConvert.ToBool((string) value) != null;
      var type = isBoolean ? FeatureValueType.BOOLEAN
        : value.Type == JTokenType.Integer || value.Type == JTokenType.Float ? FeatureValueType.NUMBER
        : value is JContainer ? FeatureValueType.JSON
        : FeatureValueType.STRING;

      return new FeatureState(ContextHeader.Sha256Hex(key).Substring(0, 8), key, false, 0, type,
        isBoolean ? JsConvert.ToBool(((JValue) value).Value)
        : value is JValue scalar ? scalar.Value
        : value.ToString(Formatting.None), environmentId);
    }

    public Task Close()
    {
      Connected = false;
      return Task.CompletedTask;
    }
  }

  /// <summary>
  /// Overrides the values of features with those in a YAML file, and picks up changes to it. For local development.
  /// </summary>
  public sealed class LocalYamlValueInterceptor : IValueInterceptor
  {
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMilliseconds(500);

    private readonly string _fileName;
    private readonly bool _watch;
    private readonly object _lock = new object();
    private Dictionary<string, JToken> _values;
    private (bool, DateTime, long) _version;
    private DateTime _checked;

    /// <param name="fileName">if not given, the FEATUREHUB_LOCAL_YAML environment variable, or
    /// featurehub-features.yaml</param>
    /// <param name="watchForChanges">read the file again when it changes</param>
    public LocalYamlValueInterceptor(string fileName = null, bool watchForChanges = true)
    {
      _fileName = LocalYaml.FileName(fileName);
      _watch = watchForChanges;
      _version = FileVersion();
      _checked = DateTime.UtcNow;
      _values = LocalYaml.Read(_fileName);
    }

    private (bool, DateTime, long) FileVersion()
    {
      var file = new FileInfo(_fileName);
      return file.Exists ? (true, file.LastWriteTimeUtc, file.Length) : (false, default(DateTime), 0);
    }

    // there is nothing to stop, as it only looks when a feature is used
    private Dictionary<string, JToken> Values()
    {
      lock (_lock)
      {
        if (_watch && (DateTime.UtcNow - _checked).Duration() >= CheckEvery)
        {
          _checked = DateTime.UtcNow;
          var version = FileVersion();
          if (!version.Equals(_version))
          {
            _version = version;
            _values = LocalYaml.Read(_fileName);
          }
        }

        return _values;
      }
    }

    public bool TryGetValue(string key, FeatureState feature, out object value)
    {
      value = null;
      if (!Values().TryGetValue(key, out var held)) return false;

      var scalar = (held as JValue)?.Value;
      switch (feature.Type)
      {
        case FeatureValueType.BOOLEAN:
          value = JsConvert.ToBool(scalar) == true;
          break;
        case FeatureValueType.NUMBER:
          value = JsConvert.IsNumber(scalar) ? scalar : JsConvert.StrictNumber(scalar);
          break;
        case FeatureValueType.STRING:
          value = JsConvert.ToWire(scalar);
          break;
        case FeatureValueType.JSON:
          value = held.Type == JTokenType.Null ? null : scalar is string text ? text : held.ToString(Formatting.None);
          break;
      }

      return true;
    }
  }
}
