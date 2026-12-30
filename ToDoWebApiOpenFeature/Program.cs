using FeatureHubSDK;
using OpenFeature;

FeatureLogging.InfoLogger += (sender, s) => Console.WriteLine("INFO: " + s);
FeatureLogging.WarnLogger += (sender, s) => Console.WriteLine("WARN: " + s);
FeatureLogging.ErrorLogger += (sender, s) => Console.WriteLine("ERROR: " + s);
FeatureLogging.ExceptionLogger += (sender, s) => Console.WriteLine("ERROR: " + s.Message + "\n" + s.Exception);

var builder = WebApplication.CreateBuilder(args);

// This is the only place that knows the features come from FeatureHub: everything else uses OpenFeature.
// Its address, API key and how it connects come from environment variables, such as FEATUREHUB_EDGE_URL and
// FEATUREHUB_CLIENT_API_KEY.
var config = new EdgeFeatureHubConfig();
if (config.ServerEvaluation)
{
    // a server-evaluated key is for one user, and this server has many
    Console.Error.WriteLine("The API key must be client-evaluated (it has a *), as this server has many users.");
    return 1;
}

var provider = new FeatureHubProvider(config);

builder.Services.AddSingleton<IFeatureClient>(Api.Instance.GetClient());
builder.Services.AddSingleton<ITodoServiceRepository, TodoServiceInMemoryRepository>();
builder.Services.AddControllers();

var app = builder.Build();
app.MapControllers();

// connects in the background: the readiness check says when there are features
_ = Api.Instance.SetProviderAsync(provider);

await app.RunAsync();
await Api.Instance.ShutdownAsync();
return 0;
