# Todo server

An example ASP.NET Core server that uses the FeatureHub .NET SDK. The end-to-end tests (`TodoServerTests`) run against it.

It changes the titles of the todos it returns, for the user in the URL:

| Feature | |
| --- | --- |
| `FEATURE_STRING` (string) | added to the title `buy` |
| `FEATURE_NUMBER` (number) | added to the title `pay` |
| `FEATURE_JSON` (JSON) | its `foo` field is added to the title `find` |
| `FEATURE_TITLE_TO_UPPERCASE` (boolean) | puts every title in upper case |

## Configuring it

It needs FeatureHub's address and a client-evaluated API key, from the API Keys page of the Admin Console. Either set
environment variables:

```
export FEATUREHUB_EDGE_URL=http://localhost:8903
export FEATUREHUB_CLIENT_API_KEY=<key>
```

or copy `appsettings.example.json` to `appsettings.json` and fill it in. That file is not in git, nor in the Docker image, so
your key stays on your computer. Environment variables are used over it.

It does not start with a server-evaluated key: that is for one user, and this server has many.

The SDK's other variables work too, such as `FEATUREHUB_CONNECT_INTERVAL=30s` to poll.

## Running it

```
dotnet run --project ToDoWebApi
```

or in Docker, from the root of the repository:

```
./make-image.sh
./run-image.sh
```

Then:

```
curl -X POST http://localhost:8099/todo/fred -H 'Content-Type: application/json' -d '{"id": "1", "title": "buy"}'
curl http://localhost:8099/todo/fred
curl "http://localhost:8099/features?userkey=fred"
```

## Where to look

- `Program.cs` - sets up FeatureHub
- `Controllers/TodoServiceApi.cs` - uses the features
- `Controllers/HealthController.cs` - the health checks
- `Controllers/FeaturesController.cs` - serves the features to clients
