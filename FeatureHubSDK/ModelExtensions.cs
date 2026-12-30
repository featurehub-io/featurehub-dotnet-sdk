using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace IO.FeatureHub.SSE.Model
{
  public partial class FeatureState
  {
    /// <summary>
    /// The JSON this was read from, if it has anything this SDK does not know, so it can be passed on whole.
    /// </summary>
    internal JObject Json { get; set; }

    /// <summary>
    /// Convenience for ids that are UUIDs, as FeatureHub's are.
    /// </summary>
    public FeatureState(Guid id, string key = default, bool l = default, long varVersion = default,
      FeatureValueType type = default, object value = default, Guid environmentId = default,
      List<FeatureRolloutStrategy> strategies = default) : this(id.ToString(), key, l, varVersion, type, value,
      environmentId: environmentId == default ? null : environmentId.ToString(), strategies: strategies)
    {
    }
  }
}
