using Microsoft.AspNetCore.Mvc;
using OpenFeature;
using OpenFeature.Constant;

namespace ToDoWebApiOpenFeature.Controllers;

[ApiController]
public class HealthController : ControllerBase
{
    private readonly IFeatureClient _features;

    public HealthController(IFeatureClient features)
    {
        _features = features;
    }

    [HttpGet("/health/liveness")]
    public IActionResult Liveness() => Ok();

    // when they are stale there are still features to use
    [HttpGet("/health/readiness")]
    public IActionResult Readiness() =>
        _features.ProviderStatus is ProviderStatus.Ready or ProviderStatus.Stale ? Ok() : StatusCode(503);
}
