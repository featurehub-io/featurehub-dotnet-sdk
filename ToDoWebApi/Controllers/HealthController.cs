using FeatureHubSDK;
using Microsoft.AspNetCore.Mvc;

namespace ToDoAspCoreExample.Controllers
{
    public class HealthController : Controller
    {
        private readonly IFeatureHubConfig fhConfig;

        // when they are stale there are still features to use
        private bool HasFeatures => fhConfig.Readyness == Readyness.Ready || fhConfig.Readyness == Readyness.Stale;

        public HealthController(IFeatureHubConfig fhConfig)
        {
            this.fhConfig = fhConfig;
        }

        // GET
        [Route("/health/liveness")]
        public IActionResult Liveness()
        {
            return HasFeatures ? Ok() : StatusCode(503);
        }
        
        [Route("/health/readiness")]
        public IActionResult Readiness()
        {
            return HasFeatures ? Ok() : StatusCode(503);
        }
    }
}
