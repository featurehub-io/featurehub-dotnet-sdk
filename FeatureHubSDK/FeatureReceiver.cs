using System;
using System.Collections.Generic;
using System.Threading;
using IO.FeatureHub.SSE.Model;

namespace FeatureHubSDK
{
  public static class FeatureReceivers
  {
    /// <summary>
    /// For a connection of your own (IEdgeService) with a server evaluated API key: takes the features for one
    /// context. Get one for each request or connection, as you make it: once the context has changed what it is given is
    /// ignored, even if the context then changes back.
    /// </summary>
    /// <param name="repository">the one your EdgeServiceSource was given</param>
    /// <param name="header">what IEdgeService.ContextChange was given</param>
    public static FeatureReceiver ForContext(this IFeatureRepositoryContext repository, string header) =>
      new FeatureReceiver(repository, header ?? "");
  }

  /// <summary>
  /// Takes what a connection receives for one context. Once the context has changed, everything is ignored, so features
  /// that arrive late are never taken for the new context's. Each method returns false if it was ignored, or could not be
  /// used.
  /// </summary>
  public sealed class FeatureReceiver
  {
    private readonly IFeatureRepositoryContext _repository;
    private readonly FeatureHubRepository _own; // null if the application has one of its own, which is told everything
    private readonly FeatureHubRepository.Sender _from;

    /// <param name="header">null if the context is not sent, so that everything is used</param>
    /// <param name="unwanted">cancelled once what it receives is no longer wanted, though the context is the same</param>
    /// <param name="replacement">whether another connection has replaced the one it is for</param>
    internal FeatureReceiver(IFeatureRepositoryContext repository, string header, CancellationToken unwanted = default,
      FeatureHubRepository.Replacement replacement = null)
    {
      _repository = repository;
      _own = repository as FeatureHubRepository;
      _from = new FeatureHubRepository.Sender(header == null ? null : _own?.ContextFor(header), unwanted, replacement);
    }

    internal FeatureHubRepository.ContextOf Context => _from.Context;

    /// <summary>
    /// Replaces all the features held with these.
    /// </summary>
    public bool UpdateFeatures(IEnumerable<FeatureState> features)
    {
      if (_own != null) return _own.UpdateFeatures(features, FeatureSources.Edge, _from);
      if (_from.IsUnwanted) return false;
      _repository.UpdateFeatures(features);
      return true;
    }

    /// <summary>
    /// Adds or updates one feature.
    /// </summary>
    public bool UpdateFeature(FeatureState feature) => _own != null
      ? _own.UpdateFeature(feature, FeatureSources.Edge, _from)
      : Notify(SSEResultState.Feature, FeatureStateJson.Write(feature).ToString());

    /// <summary>
    /// Removes one feature, by its id. If it or the one held has none, by its key.
    /// </summary>
    public bool DeleteFeature(FeatureState feature) => _own != null
      ? _own.DeleteFeature(feature, FeatureSources.Edge, _from)
      : Notify(SSEResultState.DeleteFeature, FeatureStateJson.Write(feature).ToString());

    /// <summary>
    /// Says what has happened, as FeatureHub's events do. A Failure is permanent: nothing more will be sent.
    /// </summary>
    public bool Notify(SSEResultState state, string data)
    {
      if (_own != null) return _own.Notify(state, data, _from);
      if (_from.IsUnwanted) return false;
      _repository.Notify(state, data);
      return true;
    }

    /// <summary>
    /// This environment will never change again, after its last features.
    /// </summary>
    public bool MarkEnvironmentStale() => MarkEnvironmentStale(null);

    /// <param name="stopping">called if it is not ignored, before anyone is told, and before the context can change</param>
    internal bool MarkEnvironmentStale(Action stopping)
    {
      if (_own != null) return _own.MarkEnvironmentStale(_from, stopping);
      if (_from.IsUnwanted) return false;
      stopping?.Invoke();
      return true;
    }

    /// <param name="stopping">as for MarkEnvironmentStale</param>
    internal bool Fail(Action stopping)
    {
      if (_own != null) return _own.Fail(_from, stopping);
      if (_from.IsUnwanted) return false;
      stopping?.Invoke();
      _repository.Notify(SSEResultState.Failure, null);
      return true;
    }
  }
}
