# FeatureHub Memcache feature store for .NET

Shares one copy of an environment's features between the processes that use it. Each starts with the features in
Memcache, and gets the changes the others write there even if its own connection to FeatureHub fails.

```c#
var config = new EdgeFeatureHubConfig("https://featurehub.example.com", "<client-evaluated API key>")
  .AddStore(new MemcacheFeatureStore("localhost:11211"));
await config.Init();
```

It needs:

- one client-evaluated API key (one with a `*` in it): the features for one user's context cannot be shared
- .NET 8 or later, with the ASP.NET Core runtime, which its Memcache client
  [EnyimMemcachedCore](https://github.com/cnblogs/EnyimMemcachedCore) uses. In a container, use the `aspnet` image rather
  than `runtime`, even for a console application
- a server that supports memcached's binary protocol and CAS, as memcached does unless it is started with `-C`

For a login, TLS, timeouts or several servers, give it EnyimMemcachedCore's options instead of an address:

```c#
var memcache = new MemcachedClientOptions();
memcache.AddServer("cache.example.com", 11211);
memcache.AddPlainTextAuthenticator("", "user", "password");
config.AddStore(new MemcacheFeatureStore(memcache));
```

The store makes a client of its own from these. It ignores their `Transcoder` and `KeyTransformer`, as other SDKs could
not read the result. Use one server if you share the features with other SDKs, as each may choose a different one of
several.

`MemcacheFeatureStoreOptions` has:

| Option | Default | |
| --- | --- | --- |
| `Prefix` | `featurehub` | the key is `<prefix>_<environment id>_features`: at most 250 printable ASCII characters, with no spaces |
| `RefreshInterval` | 5 minutes, or 5 seconds when [only reading](#only-reading) | how often to look for changes other processes have written |
| `RetryUpdateCount` | 10 | how many times to try a write that fails, or that other processes interrupt |
| `Backoff` | 500ms | how long to wait between them |

If Memcache is out of reach, that is logged and your features still come from FeatureHub. If Memcache evicts the features,
the next update from FeatureHub writes them again. They have to fit in one item, which memcached limits to 1 MB unless you
raise it with `-I`: a larger set is logged, and not written.

The features are kept as plain JSON, in the format FeatureHub's other SDKs use, so they can share it.

## Only reading

A process can take its features from Memcache alone. It makes no connection to FeatureHub, and never writes:

```c#
var config = EdgeFeatureHubConfig.ReadOnly("<client-evaluated API key>",
  new MemcacheFeatureStore("localhost:11211", new MemcacheFeatureStoreOptions {RefreshInterval = TimeSpan.FromSeconds(10)}));
await config.Init();
```

It looks for changes every `RefreshInterval`, by default 5 seconds in this mode. At least one other process, using any
FeatureHub SDK with a connection and the same Memcache, prefix and environment, has to keep the features there up to date.
