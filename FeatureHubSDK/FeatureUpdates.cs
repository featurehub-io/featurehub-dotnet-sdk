using System;
using System.Collections.Generic;
using IO.FeatureHub.SSE.Model;

namespace FeatureHubSDK
{
  /// <summary>
  /// Something that has happened to the connection the features come from, after which it will send nothing more.
  /// </summary>
  public enum ConnectionEvent
  {
    /// <summary>
    /// The connection was rejected, or has stopped trying to reconnect.
    /// </summary>
    ConnectionFailed,

    /// <summary>
    /// The environment is stale: FeatureHub will not update its features again.
    /// </summary>
    EnvironmentStale
  }

  public enum FeatureUpdateKind
  {
    /// <summary>
    /// A complete set, replacing all previous features.
    /// </summary>
    FeaturesReceived,

    /// <summary>
    /// One feature added or changed.
    /// </summary>
    FeatureReceived,

    /// <summary>
    /// One feature deleted.
    /// </summary>
    FeatureDeleted
  }

  /// <summary>
  /// The names of where features come from. A feature store's ends in "-store", your own store's included. Any other is
  /// FeatureHub, or stands for it.
  /// </summary>
  public static class FeatureSources
  {
    /// <summary>
    /// FeatureHub, your own server, or a custom IEdgeService: anything that does not say otherwise.
    /// </summary>
    public const string Edge = "featurehub-edge";

    public const string Redis = "redis-store";
    public const string Memcache = "memcache-store";
    public const string LocalYaml = "local-yaml-store";

    internal static bool IsStore(string source) => source?.EndsWith("-store", StringComparison.Ordinal) == true;
  }

  /// <summary>
  /// A change as it reached the repository, for a feature store to follow. The features are shared: do not change them.
  /// </summary>
  public sealed class FeatureUpdate
  {
    public FeatureUpdateKind Kind { get; }
    public IReadOnlyList<FeatureState> Features { get; }
    public string Source { get; }

    internal FeatureUpdate(FeatureUpdateKind kind, IReadOnlyList<FeatureState> features, string source)
    {
      Kind = kind;
      Features = features;
      Source = source;
    }
  }

  /// <summary>
  /// Overrides the values of features that exist, for local development and tests. It cannot create a feature.
  /// </summary>
  public interface IValueInterceptor
  {
    /// <summary>
    /// Gives a value for this feature, if this interceptor has one.
    /// </summary>
    bool TryGetValue(string key, FeatureState feature, out object value);
  }

  /// <summary>
  /// A feature's value for a context, and where it came from.
  /// </summary>
  public sealed class FeatureEvaluation
  {
    public FeatureState Feature { get; }
    public object Value { get; }

    /// <summary>
    /// The rollout strategy that gave the value, or null.
    /// </summary>
    public string StrategyId { get; }

    /// <summary>
    /// True if that strategy is a percentage rollout, evaluated here.
    /// </summary>
    public bool Split { get; }

    public bool Intercepted { get; }

    internal FeatureEvaluation(FeatureState feature, object value, string strategyId = null, bool split = false,
      bool intercepted = false)
    {
      Feature = feature;
      Value = value;
      StrategyId = strategyId;
      Split = split;
      Intercepted = intercepted;
    }
  }
}
