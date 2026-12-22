using FeatureHubSDK;
using Microsoft.AspNetCore.Mvc;

namespace ToDoAspCoreExample.Controllers
{
    /// <summary>
    /// Serves this server's features, evaluated for the context in the query, to its own clients. The context is
    /// whatever the caller says it is: only do this with features that anyone may see.
    /// </summary>
    public class FeaturesController : Controller
    {
        private readonly FeatureSnapshots? _snapshots;

        public FeaturesController(FeatureSnapshots? snapshots = null)
        {
            _snapshots = snapshots;
        }

        [HttpGet]
        [Route("/features")]
        public async Task Features()
        {
            if (_snapshots == null)
            {
                Response.StatusCode = 404;
                return;
            }

            var snapshot = _snapshots.Handle(
                Request.Query.Select(q => new KeyValuePair<string, IEnumerable<string>>(q.Key, q.Value!)),
                Request.Headers.IfNoneMatch);

            Response.StatusCode = snapshot.Status;
            foreach (var header in snapshot.Headers) Response.Headers[header.Key] = header.Value;
            if (snapshot.Body != null) await Response.WriteAsync(snapshot.Body);
        }
    }
}
