using System.Collections.Generic;
using System.Linq;

namespace FeatureHubSDK
{
  /// <summary>
  /// Something other than the use of a feature that an application has recorded, such as a purchase.
  /// </summary>
  public sealed class UsageEvent
  {
    public string Name { get; }

    /// <summary>
    /// The context's user key, or its session if it has none. May be null.
    /// </summary>
    public string UserKey { get; }

    /// <summary>
    /// The rest of the context.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ContextAttributes { get; }

    public IReadOnlyDictionary<string, object> AdditionalParams { get; }

    /// <summary>
    /// The value each feature had for the context.
    /// </summary>
    public IReadOnlyDictionary<string, object> FeatureValues { get; }

    internal UsageEvent(string name, EvaluationAttributes context, IReadOnlyDictionary<string, object> additionalParams,
      IReadOnlyDictionary<string, object> featureValues)
    {
      Name = name;
      UserKey = context.UserKey ?? context.Values("session")?.FirstOrDefault();
      ContextAttributes = context.All.Where(a => a.Key != "userkey").ToDictionary(a => a.Key, a => a.Value);
      AdditionalParams = additionalParams;
      FeatureValues = featureValues;
    }
  }

  /// <summary>
  /// Sends usage events somewhere, such as an analytics tool.
  /// </summary>
  public interface IUsagePlugin
  {
    /// <summary>
    /// Called on the application's thread, so it should not take long.
    /// </summary>
    void Send(UsageEvent usage);
  }
}
