# FeatureHub Redis feature store for .NET

Shares one copy of an environment's features between the processes that use it. Each starts with the features in
Redis, and gets the changes the others write there even if its own connection to FeatureHub fails.

```c#
var config = new EdgeFeatureHubConfig("https://featurehub.example.com", "<client-evaluated API key>")
  .AddStore(new RedisFeatureStore("localhost:6379"));
await config.Init();
```

You can give it an `IConnectionMultiplexer` you already have instead. The store then leaves it open when it is closed.
If you gave that connection a logger, it can write your server's address and error messages there, which can repeat a command, its
keys or a password. Keeping those out of your logs is your application's responsibility.

It needs one client-evaluated API key (one with a `*` in it): the features for one user's context cannot be shared.
Redis Cluster is not supported.

`RedisFeatureStoreOptions` has:

| Option | Default | |
| --- | --- | --- |
| `Prefix` | `featurehub` | the keys are `<prefix>_<environment id>`, and the same with `_sha` |
| `RefreshInterval` | 5 minutes, or 5 seconds when [only reading](#only-reading) | how often to look for changes other processes have written |
| `RetryUpdateCount` | 10 | how many times to try a write that other processes interrupt |
| `Backoff` | 500ms | how long to wait between them |

If Redis is out of reach, that is logged and your features still come from FeatureHub. The store connects once Redis is
back. If Redis loses the features, the next update from FeatureHub writes them again. Only what FeatureHub sends is
written, not the features of another store, such as a local YAML file.

The data is in the format FeatureHub's other SDKs use, so they can share it.

## Only reading

A process can take its features from Redis alone. It makes no connection to FeatureHub, and never writes:

```c#
var config = EdgeFeatureHubConfig.ReadOnly("<client-evaluated API key>",
  new RedisFeatureStore("localhost:6379", new RedisFeatureStoreOptions {RefreshInterval = TimeSpan.FromSeconds(10)}));
await config.Init();
```

It looks for changes every `RefreshInterval`, by default 5 seconds in this mode. At least one other process, using any
FeatureHub SDK with a connection and the same Redis, prefix and environment, has to keep the features there up to date.

A Redis user for this only needs to read: `+get +mget`, and `+ping +echo +info` for the connection, on the keys
`~featurehub_*`.
