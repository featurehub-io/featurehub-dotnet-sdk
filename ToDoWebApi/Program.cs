using FeatureHubSDK;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.


// environment variables are used over appsettings.json, which need not exist
var edgeUrl = Environment.GetEnvironmentVariable("FEATUREHUB_EDGE_URL") ?? builder.Configuration["FeatureHub:Host"];
var apiKey = Environment.GetEnvironmentVariable("FEATUREHUB_CLIENT_API_KEY") ??
             builder.Configuration["FeatureHub:ApiKey"];
if (string.IsNullOrEmpty(edgeUrl) || string.IsNullOrEmpty(apiKey))
{
    Console.Error.WriteLine(
        "Set FEATUREHUB_EDGE_URL and FEATUREHUB_CLIENT_API_KEY, or copy appsettings.example.json to appsettings.json and fill it in.");
    return 1;
}

var config = new EdgeFeatureHubConfig(edgeUrl, apiKey);
if (config.ServerEvaluation)
{
    // a server-evaluated key is for one user, and this server has many
    Console.Error.WriteLine("The API key must be client-evaluated (it has a *), as this server has many users.");
    return 1;
}

config.Repository.ReadynessHandler += (sender, readiness) =>
{
    Console.WriteLine($"Readyness is {readiness}");
};

FeatureLogging.DebugLogger += (sender, s) => Console.WriteLine("DEBUG: " + s + "\n");
FeatureLogging.TraceLogger += (sender, s) => Console.WriteLine("TRACE: " + s + "\n");
FeatureLogging.InfoLogger += (sender, s) => Console.WriteLine("INFO: " + s + "\n");
FeatureLogging.WarnLogger += (sender, s) => Console.WriteLine("WARN: " + s + "\n");
FeatureLogging.ErrorLogger += (sender, s) => Console.WriteLine("ERROR: " + s + "\n");
FeatureLogging.ExceptionLogger += (sender, s) => Console.WriteLine("ERROR: " + s.Message + "\n" + s.Exception );

_ = config.Init(); // connects in the background

// add in the ToDo repository 
builder.Services.AddSingleton<ITodoServiceRepository, TodoServiceInMemoryRepository>();
// add in the featurehub config
builder.Services.AddSingleton<IFeatureHubConfig>(config);
// serve this server's features to its own clients
builder.Services.AddSingleton(new FeatureSnapshots(config));

// add in the controllers which use the featurehub and todo config
builder.Services.AddControllers();

// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
// builder.Services.AddEndpointsApiExplorer();
// builder.Services.AddSwaggerGen();

var app = builder.Build();

// Configure the HTTP request pipeline.
// if (app.Environment.IsDevelopment())
// {
//     app.UseSwagger();
//     app.UseSwaggerUI();
// }

app.MapControllers();

app.Run();
return 0;
