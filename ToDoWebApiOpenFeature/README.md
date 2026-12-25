# Todo server, with OpenFeature

The same server as [`ToDoWebApi`](../ToDoWebApi/README.md), but it only uses [OpenFeature](https://openfeature.dev) to read its
features. FeatureHub is mentioned once, in `Program.cs`, where its provider is given to OpenFeature.

It is configured with environment variables only:

```
export FEATUREHUB_EDGE_URL=http://localhost:8903
export FEATUREHUB_CLIENT_API_KEY=<client-evaluated API key>

dotnet run --project ToDoWebApiOpenFeature
```

or in Docker, from the root of the repository:

```
docker build --build-arg TODO_SERVER=ToDoWebApiOpenFeature -t dotnet-openfeature-example:dev .
docker run --rm -e FEATUREHUB_EDGE_URL -e FEATUREHUB_CLIENT_API_KEY -p 8099:8099 dotnet-openfeature-example:dev
```

It does not start with a server-evaluated key: that is for one user, and this server has many.

It does not serve its features to other clients at `/features`, as OpenFeature has no way to list them.
