# Official FeatureHub .Net SDK

Welcome to the .Net SDK implementation for [FeatureHub.io](https://featurehub.io) - Open source Feature flags management, A/B testing and remote configuration platform.

## SDK features 
Details about what general features are available in FeatureHub SDKs are [available here](https://docs.featurehub.io/#_sdks).

## Getting started

Find and copy your API Key from the FeatureHub Admin Console on the API Keys page. There are two kinds,
[Server Evaluated and Client Evaluated](https://docs.featurehub.io/#_client_and_server_api_keys):

- use a **client-evaluated** key (it has a `*` in it) in a server, batch or any other application with many users. The
 SDK holds the rollout strategies and evaluates them for each user.
- use a **server-evaluated** key in an application with a single user, such as a desktop one. FeatureHub evaluates the
 features for that user, and the SDK never sees the strategies. It is for one user, one configuration (or OpenFeature
 provider) and one context: never, ever use more. When another user signs in, close the configuration or provider and
 create a new one.

There are two ways to use the SDK: through [OpenFeature](https://openfeature.dev), or directly.

### With OpenFeature

`FeatureHubProvider` is an OpenFeature provider, included in this package.

```c#
using FeatureHubSDK;
using OpenFeature;
using OpenFeature.Model;

var config = new EdgeFeatureHubConfig("http://localhost:8903",
  "default/82afd7ae-e7de-4567-817b-dd684315adf7/SJXBRyGCe1dZ*PNYGy7iOFeKE");

await Api.Instance.SetProviderAsync(new FeatureHubProvider(config));

var client = Api.Instance.GetClient();
var context = EvaluationContext.Builder()
  .SetTargetingKey("user-1234")
  .Set("country", "new_zealand")
  .Build();

if (await client.GetBooleanValueAsync("new-checkout", false, context)) {
  // ...
}
```

- The targeting key is the `userkey` in FeatureHub's strategies. Other attributes are matched by their name in lower case.
- The variant is the id of the rollout strategy that matched. The flag metadata has the feature's `featureVersion` and
 `featureType`, and any properties it has in FeatureHub.
- A feature that exists but has no value gives your default, with the reason `DISABLED`. For a flag it is a type
 mismatch, as a flag always has a value.
- Events: `READY`, `CONFIGURATION_CHANGED` with the keys that changed, `STALE` when features will no longer be updated, and
 `ERROR`. A rejected API key or invalid configuration is fatal.
- `client.Track(...)` sends usage events to the plugins you add (see [usage](#usage-events)).
- `new FeatureHubProviderOptions { WaitForReady = ... }` sets how long initialising waits for features (10 seconds). If they
 arrive later than that, the provider becomes ready then. With passive polling, it is using a flag that asks for them again.
- Shutting the provider down closes the config. Set `CloseConfigOnShutdown = false` if you use the config elsewhere. A
  provider that has been shut down cannot be used again: create a new one.
- If the features do not arrive while initialising, you can initialise the same provider again. With a server-evaluated key
  that is for the same user: once the provider knows who that is, from its context or the first evaluation, initialising it
  with no targeting key, or another one, fails and makes no request. Once it is running, initialising it with no targeting key
  changes nothing, and nor does doing so with the same user's changed attributes: the next evaluation fetches their features.
  With a polling interval of 0 either makes one more request, for the user's current context, if none of the connection's has succeeded.
- With a server-evaluated key, a configuration you have already built a context with is for that user. The provider then starts
  with that context if you give it no targeting key, and fails to initialise with another user's.

There is an example ASP.NET server in the [`ToDoWebApiOpenFeature`](https://github.com/featurehub-io/featurehub-dotnet-sdk/tree/master/ToDoWebApiOpenFeature) folder.

With a server-evaluated key only one context's features are held at a time. When that user's
context changes, the next evaluation fetches its features and waits for them, for as long as `WaitForReady`. An evaluation that
first has to wait for an earlier context's features can take longer than that, as each context has a wait of its own. If the
context changes again before a flag is read you get your default straight away, with a `PROVIDER_NOT_READY` error. Evaluations take their
turn, so an event handler or listener must not wait for one, on its own thread or another. It can start one. If you have more than one user you must use
a client-evaluated key: the first evaluation (or the context you initialise with, if it has a targeting key) says who the user
is, and any with another targeting key, or without one, gives your default and an `INVALID_CONTEXT` error. So give the targeting
key with every evaluation, or in OpenFeature's global context: if the first has none then the user is anonymous, and your real
user is refused.

### Directly

```c#
// tell it where your FeatureHub server is, and your client-evaluated API Key
var config = new EdgeFeatureHubConfig("http://localhost:8903",
  "default/82afd7ae-e7de-4567-817b-dd684315adf7/SJXBRyGCe1dZ*PNYGy7iOFeKE");

await config.Init(); // connect, and wait for the features

var context = await config.NewContext().UserKey("ideally-unique-id")
        .Country(StrategyAttributeCountryName.Australia)
        .Device(StrategyAttributeDeviceName.Desktop)
        .Build();

if (context.IsEnabled("new-checkout")) {
  // ...
}

// listen for changes to a feature
config.Repository.GetFeature("button-colour").FeatureUpdateHandler += (sender, feature) =>
{
  Console.WriteLine($"{feature.Key} is now {feature.StringValue}");
};
```

`IClientContext` also has:

- `IsSet` - does this feature have a value?
- `context["key"]` - the feature itself, with `BooleanValue`, `StringValue`, `NumberValue`, `JsonValue`, `Version`, `IsLocked` and `Exists`.

There is an example in the [`ConsoleAppExample`](https://github.com/featurehub-io/featurehub-dotnet-sdk/tree/master/ConsoleAppExample) folder. You can use the same config directly and through OpenFeature.

### ASP.NET

```c#
var config = new EdgeFeatureHubConfig(builder.Configuration["FeatureHub:Host"], builder.Configuration["FeatureHub:ApiKey"]);
_ = config.Init(); // connects in the background
builder.Services.AddSingleton<IFeatureHubConfig>(config);
```

It can then be injected into your controllers or filters. For a health check, `config.Readyness` is:

- `NotReady` - there are no features yet
- `Ready`
- `Stale` - there are features to use, but they may be out of date. A server in this state is still healthy.
- `Failed` - the connection was rejected before there were any features

Code that waits for the first features should carry on when it is `Stale` as well as when it is `Ready`: an environment can already be
stale when its first features arrive. `ReadynessHandler` is then told that it is `Ready`, and then that it is `Stale`.

There is an example in the [`ToDoWebApi`](https://github.com/featurehub-io/featurehub-dotnet-sdk/tree/master/ToDoWebApi) folder.

## How features are updated

| | | |
| --- | --- | --- |
| Streaming | `config.UseStreaming()` | The default. FeatureHub sends changes as they happen. |
| Active polling | `config.UseActivePolling(TimeSpan.FromSeconds(60))` | Polls in the background. |
| Passive polling | `config.UsePassivePolling(TimeSpan.FromMinutes(3))`, or `config.UsePolling(180)` in seconds | Polls when you use a feature, if the features are older than the interval. |

The interval is at least 5 seconds, or 0 to get the features once only. FeatureHub can set a different interval.

Calling `config.Init()` again keeps the connection you have. With passive polling it makes one request if the interval has passed,
with the user's current context if the key is server-evaluated. With an interval of 0 it makes one more if none of this connection's
has succeeded yet, and so does initialising the OpenFeature provider again. Otherwise it makes none.

With a server-evaluated key, building the same context again does the same, but does not wait for the request. With a client-evaluated
key, building a context never makes a request.

An application can find out that it will get no more updates:

```c#
config.AddConnectionEventListener(e => Console.WriteLine(e)); // ConnectionFailed or EnvironmentStale
```

That is true for as long as you keep that connection. Replacing it starts afresh, as below: `ConnectionFailed` and `EnvironmentStale`
become false, the features you have are still used, and `Readyness` is `Ready` again once the new connection's features arrive, or
newer ones from a store. An OpenFeature provider that was `STALE`, or whose key was rejected at the start, is then `READY`. One
whose key was rejected goes from `FATAL` to `ERROR` as soon as the connection is replaced. If the new connection stops too,
listeners are told again.

Feature stores stay open when the connection stops, and work with the new one. They are closed when you close the configuration, or
when OpenFeature shuts the provider down.

If the new settings are not valid that is logged, and what `ConnectionFailed`, `EnvironmentStale` and `Readyness` say does not change.
The old connection is still closed, and you get an exception when the new one is needed, until you correct the settings.

If you set `FeatureHubConfig.defaultEdgeProvider` to make connections of your own, whether it can is only known once it is asked.
So `ConnectionFailed`, `EnvironmentStale` and `Readyness` change when the new connection is made, not as soon as you replace the
old one. If it returns `null` that is an error, and it is not asked again until you replace the connection.

You can change how a configuration connects at any time, by calling one of the `Use` methods again. Setting `config.EdgeService = null`
also replaces the connection, with a new one of the same kind. Either closes the old connection. The new one is made, and connects,
when it is next needed: when you read a feature through a context or evaluate a flag through the OpenFeature provider, when you
call `config.Init()`, or, with a server-evaluated key, when you `Build()` a context.

`config.EdgeService.Close()` only closes the connection. Reading features does not connect again: you keep the values you have until
you replace the connection in one of those ways. With a server-evaluated key and polling, a context whose attributes change
still makes one request for its features. After `config.Close()` nothing connects again.

### Environment variables

`new EdgeFeatureHubConfig()` gets its URL and API key from the environment. What you set in code is used over any of these.

| Variable | |
| --- | --- |
| `FEATUREHUB_EDGE_URL` | FeatureHub's URL |
| `FEATUREHUB_CLIENT_API_KEY`, `FEATUREHUB_SERVER_API_KEY` | the API key. If both are set the client-evaluated one is used |
| `FEATUREHUB_CONNECT_TYPE` | `streaming`, `active` or `passive` |
| `FEATUREHUB_CONNECT_INTERVAL` | the polling interval. On its own, it means active polling |
| `FEATUREHUB_POLLING_REQ_TIMEOUT` | how long a poll may take (30s) |
| `FEATUREHUB_SSE_CONNECT_TIMEOUT` | how long opening a stream may take (30s) |
| `FEATUREHUB_SSE_READ_TIMEOUT` | how long a stream may be silent (6m) |
| `FEATUREHUB_SSE_INITIAL_RETRY_DELAY` | the first wait to reconnect (3s) |
| `FEATUREHUB_SSE_MAX_RETRY_DELAY` | the longest wait to reconnect (5m) |
| `FEATUREHUB_SSE_BACKOFF_MULTIPLIER` | how much longer each wait is than the last (2) |
| `FEATUREHUB_LOCAL_YAML` | the file of local features (`featurehub-features.yaml`) |

Times are a number and a unit: `500ms`, `30s`, `5m` or `1h`.

`FEATUREHUB_API_KEY`, `FEATUREHUB_POLL_TIMEOUT` (in seconds) and `FEATUREHUB_DELAY_RETRY_MS` still work, but are deprecated.

### Connection options

```c#
config.Options = new ConnectionOptions
{
  Headers = { ["X-Gateway-Token"] = "abc" },
  HttpClient = myHttpClient,          // to use a proxy, for example
  ReconnectPolicy = new ReconnectPolicy { InitialDelay = TimeSpan.FromSeconds(1), MaxAttempts = 20 }
};
```

Set these before you connect. An `HttpClient` used for streaming needs a `Timeout` longer than `StreamConnectTimeout`.
Do not give your `HttpClient` default headers called `x-featurehub`, `If-None-Match` or `Last-Event-ID`. They are the SDK's own, and
`HttpClient` would send yours whenever the SDK has none to send, which can stop features arriving.

If you write your own connection (`IEdgeService`) and use a server-evaluated key, give what you receive to
`repository.ForContext(header)`, with the header that `ContextChange` was given, rather than to the repository itself. Features that
arrive after the context has changed again are then ignored, not taken for the new context's. If your connection replaces another,
the first time it is needed the SDK calls `ContextChange` with your user's current context, in place of `Poll`. If that fails
it is not called again until you `Build()` the context, or an OpenFeature evaluation has other attributes. Once your connection
has brought a full set of features for the context, even an empty one, building the same context again calls `Poll` instead, and does
not wait for it. If you name a source when you give the repository features, use `FeatureSources.Edge`. Never use a name
that ends in `-store`: the features would be taken for a feature store's, and not for FeatureHub's answer.

If your connection is replaced while it is still being made (by your own code, in its constructor), say nothing more from it. The SDK
cannot tell which connection reported something, so it would take that for the newer one's.

The SDK waits for your code that makes a connection: your `FeatureHubConfig.defaultEdgeProvider`, and your connection's constructor.
Neither must wait for another thread that uses the same configuration, as that thread can be waiting for the connection.

## Rollout strategies
FeatureHub supports rollout strategies that are applied to individual feature values in a specific environment. This includes support of preset rules, e.g. per **_user key_**, **_country_**, **_device type_**, **_platform type_** as well as **_percentage splits_** rules and custom rules that you can create according to your application needs.

For more details on rollout strategies, targeting rules and feature experiments see the [core documentation](https://docs.featurehub.io/#_rollout_strategies_and_targeting_rules).

### Coding for rollout strategies
There are several preset strategies rules we track specifically: `user key`, `country`, `device` and `platform`. However, if those do not satisfy your requirements you also have an ability to attach a custom rule. Custom rules can be created as following types: `string`, `number`, `boolean`, `date`, `date-time`, `semantic-version`, `ip-address`

FeatureHub SDK will match your users according to those rules, so you need to provide attributes to match on in the SDK:

**Sending preset attributes:**

Provide the following attribute to support `userKey` rule:

```c#
    await context.UserKey("ideally-unique-id").Build(); 
```

to support `country` rule:
```c#
    await context.Country(StrategyAttributeCountryName.Australia).Build(); 
```

to support `device` rule:
```c#
    await context.Device(StrategyAttributeDeviceName.Desktop).Build(); 
```

to support `platform` rule:
```c#
    await context.Platform(StrategyAttributePlatformName.Android).Build(); 
```

to support `semantic-version` rule:
```c#
    await context.Version("1.2.0").Build(); 
```
or if you are using multiple rules, you can combine attributes as follows:

```c#
    await context.UserKey("ideally-unique-id")
      .Country(StrategyAttributeCountryName.NewZealand)
      .Device(StrategyAttributeDeviceName.Browser)
      .Platform(StrategyAttributePlatformName.Android)
      .Version("1.2.0")
      .Build(); 
```

For *Server Evaluated keys*, the  `Build()` method will trigger the regeneration of a 
special header (`x-featurehub`), get the features for the new context, and wait for them.

> **Warning:** a server-evaluated key is for **one user, one configuration (or OpenFeature provider) and one context**.
> Never, ever use more. A server that handles many users needs a **client-evaluated** key.
>
> The SDK enforces this. The first context you build says who the user is, and `Build()` with another user key then throws an
> `AnotherUserException`: nothing is fetched, and the context goes back to what it was. Having no user key counts as a user of
> its own, so signing in and signing out are refused too. Close the configuration and create a new one for the new user:
> closing it, or replacing its connection, does not make it anyone else's. The user's other attributes, such as their
> country, can change.
>
> When you change that context's attributes, reading a feature gives its _previous_ value until the new features arrive.
> That is so while `Build()` is running, and also after it returns if the features did not arrive, as `Build()` does not
> throw: a poll can fail, and `Build()` waits no longer than 10 seconds. Features that arrive later are
> still used. The values from before are the same user's own.
>
> To know that the values are for the new attributes, wait for `Build()` and then check that `config.Readyness` is
> `Ready`. The OpenFeature provider gives your default until the right features arrive.

For *Client Evaluated API keys*, the `Build()` method does nothing, as all
the necessary decision making information is already available.

**Sending custom attributes:**

To add a custom key/value pair, use `Attr(key, value)`

```C#
    await context.Attr("first-language", "french").Build();
```

Or with array of values (only applicable to custom rules):

```C#
   await context.Attrs("languages", new List<string> {"French", "English", "German"}).Build();
```

You can also use `context.Clear()` to empty your context.

In all cases, you need to call `Build()` to re-trigger passing of the new attributes to the server for recalculation.

## Feature stores

A store loads features before FeatureHub has answered, and may keep a copy of them. Add stores before calling `Init`, or before
giving the config to the OpenFeature provider.

If you do not use the OpenFeature provider, stores are only used once you call `Init`, so await that before you create a context or
read a feature: either can connect to FeatureHub. A store that starts after the connection does not get what FeatureHub has already
sent. It could then give a renamed feature its old key back, and an empty Redis or Memcache would stay empty until FeatureHub next has a
change.

### Redis

The package `FeatureHub.SDK.Redis` shares features between your processes, so they can start when FeatureHub is unavailable:

```c#
config.AddStore(new RedisFeatureStore("localhost:6379"));
```

It needs one client-evaluated API key, not several. See [its own README](FeatureHubSDK.Redis/README.md) for the options.

### Memcache

The package `FeatureHub.SDK.Memcache` does the same with Memcache. It needs .NET 8 or later, and the ASP.NET Core runtime:

```c#
config.AddStore(new MemcacheFeatureStore("localhost:11211"));
```

See [its own README](FeatureHubSDK.Memcache/README.md) for the options.

### Reading from a store, without FeatureHub

A process can read its features from Redis or Memcache alone, with no connection to FeatureHub. It never writes there:

```c#
var config = EdgeFeatureHubConfig.ReadOnly("<client-evaluated API key>", new RedisFeatureStore("localhost:6379",
  new RedisFeatureStoreOptions {RefreshInterval = TimeSpan.FromSeconds(10)}));
```

Use the config as any other, with `Init` or the OpenFeature provider. The API key only names the environment; give `null` to
take it from `FEATUREHUB_CLIENT_API_KEY`. `FEATUREHUB_EDGE_URL` and the connection settings are ignored.

Changes are looked for every `RefreshInterval`, by default 5 seconds. If the store fails or is emptied, the features already
read are kept. Something else must keep the store up to date: at least one other process, using any FeatureHub SDK with a
connection and the same store, prefix and environment. Until there are features there, the config is not ready.

### Local development

A YAML file of features can be used with no FeatureHub at all:

```yaml
flagValues:
  new-checkout: true
  button-colour: blue
  page-size: 20
  banner:
    title: Welcome
```

```c#
var config = EdgeFeatureHubConfig.ForStores(new LocalYamlFeatureStore("featurehub-features.yaml"))
  .AddValueInterceptor(new LocalYamlValueInterceptor("featurehub-features.yaml"));
```

The interceptor overrides the values of features that exist, and picks up changes to the file. You can also use it with a
connection to FeatureHub, to override some of its features. Write your own with `IValueInterceptor` or `IFeatureStore`.

A feature store of your own must name its source when it gives the repository features, and that name must end in `-store`:
`repository.UpdateFeatures(features, "my-cache-store")`, say. With any other name its features are taken for FeatureHub's.

`config.Init()`, and initialising the OpenFeature provider, wait for each store's `Attach`, which loads its features. So `Attach`, and
what it uses to connect, must not wait for another thread that is doing either. Closing the configuration waits for `Attach` to
finish, and closes each store and connection once. One that fails to close is logged, and the rest are still closed.

## Serving features to your own clients

A server can serve its features, already evaluated, to its clients, so they need no connection to FeatureHub. It must use a
client-evaluated API key.

```c#
var snapshots = new FeatureSnapshots(config);

app.MapGet("/features", async (HttpContext http) =>
{
  var snapshot = snapshots.Handle(
    http.Request.Query.Select(q => new KeyValuePair<string, IEnumerable<string>>(q.Key, q.Value)),
    http.Request.Headers.IfNoneMatch);

  http.Response.StatusCode = snapshot.Status;
  foreach (var header in snapshot.Headers) http.Response.Headers[header.Key] = header.Value;
  if (snapshot.Body != null) await http.Response.WriteAsync(snapshot.Body);
});
```

The context is the query, such as `/features?userkey=user-1234&country=new_zealand`. A caller can claim to be anyone,
so where that matters build the context from the signed-in user, with `snapshots.Snapshot(context)`.

`new FeatureSnapshots(config, includeStrategies: true)` gives a request with no context the features with all their
strategies. These can include the user keys and other details in your targeting rules, so only do that for clients you trust.

A .NET client gets its features from there with:

```c#
var config = EdgeFeatureHubConfig.ForFeaturesUrl("https://example.com/features", sendContext: true)
  .UseActivePolling(TimeSpan.FromSeconds(60));
```

`sendContext` has the server evaluate the features for the client's context. Without it the client evaluates them, which
needs `includeStrategies` on the server.

## Usage events

Record that something happened, along with the value each feature had for that user, and send it to an analytics tool of yours:

```c#
class ConsoleUsage : IUsagePlugin
{
  public void Send(UsageEvent usage) => Console.WriteLine($"{usage.Name} by {usage.UserKey}");
}

config.AddUsagePlugin(new ConsoleUsage());
config.RecordNamedUsage("checkout-complete",
  EvaluationAttributes.FromMap(new Dictionary<string, object> { ["userkey"] = "user-1234" }),
  new Dictionary<string, object> { ["value"] = 99.95 });
```

With OpenFeature, use `client.Track("checkout-complete", context, details)`.

## Unit testing

To test code that uses an `IFeatureHubConfig`, give it a real `EdgeFeatureHubConfig` with a stub connection, and put the features
into its repository. Nothing goes over the network, and there are no contexts to mock. This example uses Moq for the stub:

```c#
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using Moq;

// any made-up client-evaluated key will do: it needs a / and a *
var config = new EdgeFeatureHubConfig("http://localhost", "test/client*key")
{
  EdgeService = Mock.Of<IEdgeService>(e => e.Poll() == Task.CompletedTask)
};

config.Repository.UpdateFeatures(new[]
{
  new FeatureState(id: Guid.NewGuid(), key: "new-checkout", varVersion: 1, type: FeatureValueType.BOOLEAN, value: true)
});

var controller = new CheckoutController(config);
```

Set `EdgeService` before calling `NewContext()`, or the SDK tries to connect. To change a feature during a test, call
`UpdateFeatures` again with a higher `varVersion`. Create a new config for each test, so that they do not affect each other.

## Changing features in tests

```c#
var updater = new FeatureHubFeatureUpdater(config);
var result = await updater.SetValue("button-colour", "green", lockFeature: false);
if (!result.Success) Console.WriteLine(result.Outcome);
```

It also has `ClearValue`, `Lock` and `Unlock`. The API key's service account needs the permissions to change values, lock and
unlock. Clients see a change a little after the update succeeds.

## Upgrading from 3.x

Most applications need no changes: configuring with `EdgeFeatureHubConfig`, contexts, features, events and `UsePolling` are used as before.
Check these:

**Behaviour**

- `Readyness` has a new value, `Stale`. If you check for `Readyness.Ready`, in a health check for example, accept `Stale` too.
 It is `Stale` while a server-evaluated context changes, once the environment is stale, and once a connection that
 had features has failed. `Failed` now only means there never were any features, and FeatureHub closing a stream to
 reconnect no longer makes it `NotReady`.
- Contexts from one config share one connection. With a server-evaluated key they therefore share one set of features: those of the
 last context built. Use such a key with one user, one configuration and one context only.
- A server-evaluated key now refuses a second user: `Build()` throws an `AnotherUserException` if the user key is not the first
 one. An application where users sign in and out must close the configuration and create a new one each time.
- `Build()` with a server-evaluated key waits at most 10 seconds for the features, and if the context changes again
 meanwhile it waits for the newest one's.
- Polling intervals must be at least 5 seconds, or 0, which now means only once.
- The first wait to reconnect a stream is 3 seconds, not 10. `FEATUREHUB_BACKOFF_RESET_THRESHOLD` is no longer used: the
 wait is reset once FeatureHub has sent something.
- A feature that is missing from a full set of features is removed.
- A feature that is renamed moves to its new key, and has no value under the old one.
- `FeatureUpdateHandler` is also called when only a feature's rollout strategies change.
- Some rollout strategies match differently, to agree with FeatureHub and its other SDKs. The most likely to matter: a number can
 only be compared with the number conditions (not `STARTS_WITH`, `EXCLUDES` and so on), a value that is not valid for the
 rule's type never matches, and dates without a time zone are UTC.

**Code**

- `FeatureState.Id` and `FeatureEnvironmentCollection.Id` are a `string` rather than a `Guid`, as they are not always one.
- The models are generated from version 1.1.10 of FeatureHub's Edge API. If you create `FeatureState`, `FeatureRolloutStrategy` or
 `FeatureRolloutStrategyAttribute` yourself, their constructors' parameters are in a different order, so name them. `L` and `Percentage` can be null, and
 `FeatureState.Type` cannot.
- `IPercentageCalculator` takes the feature's id as a `string`, and `IStrategyMatcher` has changed.
- `FeatureHubRepository.NotReady()` leaves features that are held as `Stale`.
- The package no longer depends on LaunchDarkly.EventSource, NodaTime, SemanticVersioning, IPNetwork2 or murmurhash. Reference them yourself if
 you relied on that.

## Logging

This library doesn't "use" any of the various .NET logging systems, it simply exposes a static logger class, and
if you add events to this, you can see what is going on. This can be especially useful diagnosing connection issues
if you are having them. 

```c#
public static class FeatureLogging
{
  // Attach event handler to receive Trace level logs
  public static EventHandler<String> TraceLogger;
  // Attach event handler to receive Debug level logs
  public static EventHandler<String> DebugLogger;
  // Attach event handler to receive Info level logs
  public static EventHandler<String> InfoLogger;
  // Attach event handler to receive Warn level logs
  public static EventHandler<String> WarnLogger;
  // Attach event handler to receive Error level logs
  public static EventHandler<String> ErrorLogger;
  // Attach event handler to receive errors with their exceptions
  public static EventHandler<ExceptionEvent> ExceptionLogger;
}
```

So a full diagnostic, as we have in our ASP.NET example looks like this:

```c#
  FeatureLogging.DebugLogger += (sender, s) => Console.WriteLine("DEBUG: " + s + "\n"); 
  FeatureLogging.TraceLogger += (sender, s) => Console.WriteLine("TRACE: " + s + "\n"); 
  FeatureLogging.InfoLogger += (sender, s) => Console.WriteLine("INFO: " + s + "\n"); 
  FeatureLogging.WarnLogger += (sender, s) => Console.WriteLine("WARN: " + s + "\n"); 
  FeatureLogging.ErrorLogger += (sender, s) => Console.WriteLine("ERROR: " + s + "\n"); 
  FeatureLogging.ExceptionLogger += (sender, s) => Console.WriteLine("ERROR: " + s.Message + "\n" + s.Exception); 
```

You can connect it to the logger of your choice. A logger must not wait for another thread that uses the SDK, as the SDK can hold a
lock while it logs. One that blocks can also hold up a request, or a retry, that has yet to be sent.

The SDK keeps API keys, the user's context, passwords and URLs with any of these out of what it logs. It cannot do so for a client
that you give it. What that logs, and what an error's stack trace or a trace can reach through it, is your application's
responsibility:

- `HttpClient`: one from `IHttpClientFactory` logs the URL of each request, and tracing (OpenTelemetry's, say) records it.
  FeatureHub's URLs have the API key in them, in the path when streaming and in the query when polling. Filter these out, or
  turn logging off for the client you give the SDK.
- Redis: a connection you make yourself and give to `RedisFeatureStore` can log your server's address and the server's own error
  messages, which can repeat a command, its keys or a password.

## Changelog
- 4.0.0 - see [upgrading](#upgrading-from-3x)
  * An OpenFeature provider
  * Rollout strategies are evaluated the same way as in FeatureHub's other SDKs
  * Active polling, and streaming that reconnects with a growing delay. Settings for headers, timeouts, reconnection and your own `HttpClient`
  * New environment variables, shared with the other SDKs
  * Tells you when the connection has failed for good, and when an environment is stale
  * Feature stores: a local YAML file, Redis in the package `FeatureHub.SDK.Redis`, and Memcache in `FeatureHub.SDK.Memcache`
  * A context made with its own repository has its own connection, which `context.Close()` or closing the config now stops
  * Read-only mode: features from Redis or Memcache alone, with no connection to FeatureHub
  * Serve evaluated features from your own server to its clients, and use them from there
  * Value interceptors, usage events, and an updater to change features in tests
- 3.0.1 
  * Documentation updates 
- 3.0.0
  * Updated for .NET 8+
  * Updated library support
  * Updated examples to match latest style
- 2.5.1
  * Add support for a concurrent dictionary for features. This prevents features which are requested before the Repository is ready from
    clashing in a concurrent situation.
- 2.5.0
  * Update dependency - EventSource library to version 4.2
  * Remove Google Listener as it is for the old standard which expired mid-2023. There is currently no replacement for it until the new usage API comes in.
- 2.4.0
  * fixed backoff delay in SSE
  * added support for polling API
  * added support for configuration using environment variables
- 2.3.0 - Support for preventing badly formatted API keys from being passed in. Support for API keys and cause 4xx errors
to stop polling. Support for overriding the number of backoff attempts made (`FEATUREHUB_BACKOFF_RETRY_LIMIT` - defaults to 100),
and delay retry timeout (was zero, now 10s, controlled by `FEATUREHUB_DELAY_RETRY_MS`). [DO NOT USE THIS VERSION]
- 2.2.0 - FeatureHub 1.5.9 support - supporting Fastly integration, server side polling period control, stale environments.
 We have upgraded to the 6.0.1 OpenAPI compiler, but gone no further because it generates code that does not work.
- 2.1.5 - FeatureHub 1.5.6 is not returning the name of the feature and this is causing the 2.1.4 to version to break.
- 2.1.4 - Bump dependencies version. Update source repository reference. 
- 2.1.3 - logging support (see below) and fixing of the backoff for the eventsource (it was randomly increasing the time, making features go out of date)
- 2.0.0 - client side evaluation support for feature strategies
- 1.1.0 - analytics support
- 1.0.0 - initial functionality with near-realtime event updates, full feature repository, server side rollout strategies.
