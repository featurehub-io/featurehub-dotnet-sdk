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
var provider = new FeatureHubProvider(new EdgeFeatureHubConfig());

builder.Services.AddSingleton<IFeatureClient>(Api.Instance.GetClient());
builder.Services.AddSingleton<ITodoServiceRepository, TodoServiceInMemoryRepository>();
builder.Services.AddControllers();

var app = builder.Build();
app.MapControllers();

// connects in the background: the readiness check says when there are features
_ = Api.Instance.SetProviderAsync(provider);

await app.RunAsync();
await Api.Instance.ShutdownAsync();
