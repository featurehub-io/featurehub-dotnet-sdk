using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Enyim.Caching;
using Enyim.Caching.Configuration;
using Enyim.Caching.Memcached;
using Enyim.Caching.Memcached.Results;
using NullLoggerFactory = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory;

namespace FeatureHubSDK.Memcache
{
  public class MemcacheFeatureStoreOptions : SharedFeatureStoreOptions
  {
  }

  /// <summary>
  /// Shares a copy of an environment's features between processes, in Memcache (feature-store.yaml memcache_store). It
  /// needs a client-evaluated API key.
  /// </summary>
  public sealed class MemcacheFeatureStore : SharedFeatureStore
  {
    // memcached's answers
    private const int NotFound = 1;
    private const int Exists = 2;
    private const int TooLarge = 3;
    private const int NotStored = 5;

    private readonly MemcachedClientConfiguration _configuration;
    private Client _client;
    private string _key;
    private volatile bool _answering;

    /// <param name="server">its address, such as localhost:11211</param>
    public MemcacheFeatureStore(string server, MemcacheFeatureStoreOptions options = null) : this(ForServer(server), options)
    {
    }

    /// <param name="client">EnyimMemcachedCore's options, for more than an address: a login, TLS, timeouts or several
    /// servers. The store makes a client of its own from them, and does not use their transcoder or key transformer, as
    /// other SDKs could not read the result.</param>
    public MemcacheFeatureStore(MemcachedClientOptions client, MemcacheFeatureStoreOptions options = null) : base(
      "Memcache", FeatureSources.Memcache, true, options ?? new MemcacheFeatureStoreOptions())
    {
      if (client == null) throw new ArgumentNullException(nameof(client));
      if (client.Servers.Count == 0) throw new FeatureHubConfigurationException("The Memcache store has no servers.");
      if (client.Protocol != MemcachedProtocol.Binary)
      {
        throw new FeatureHubConfigurationException("The Memcache store needs the binary protocol.");
      }

      _configuration = new MemcachedClientConfiguration(NullLoggerFactory.Instance, client);
    }

    private static MemcachedClientOptions ForServer(string server)
    {
      if (server == null) throw new ArgumentNullException(nameof(server));
      if (!Uri.TryCreate("memcache://" + server, UriKind.Absolute, out var address) || address.Host == "" ||
          address.PathAndQuery.Trim('/') != "" || address.UserInfo != "")
      {
        throw new FeatureHubConfigurationException("That is not a Memcache server's address, such as localhost:11211.");
      }

      var options = new MemcachedClientOptions
      {
        // the store does one thing at a time
        SocketPool = new SocketPoolOptions
        {
          MinPoolSize = 1, MaxPoolSize = 2,
          ConnectionTimeout = TimeSpan.FromSeconds(5), ReceiveTimeout = TimeSpan.FromSeconds(5),
          QueueTimeout = TimeSpan.FromSeconds(1)
        }
      };
      options.AddServer(address.DnsSafeHost, address.IsDefaultPort ? 11211 : address.Port);
      return options;
    }

    protected override bool ServerConnected => _answering;

    protected override string Refuses(string name)
    {
      var key = name + "_features";
      return key.Length <= 250 && key.All(c => c > ' ' && c <= '~')
        ? null
        : "Memcache does not allow its key, which starts with the prefix and must be 1 to 250 printable ASCII characters without spaces";
    }

    protected override Task Open(string name)
    {
      _key = name + "_features";
      return Task.CompletedTask;
    }

    protected override async Task<StoredFeatures> Read()
    {
      _client = _client ?? new Client(_configuration);
      var get = _client.Operations.Get(_key);
      var result = await Execute(get).ConfigureAwait(false);
      if (!result.Success)
      {
        return get.StatusCode == NotFound ? new StoredFeatures(null, null, null) : throw Failed("read", get, result);
      }

      if (get.CasValue == 0 && !ReadOnly)
      {
        // writing with this would replace whatever is there
        throw new MemcacheException("Memcache gives no CAS tokens, which the store needs. Was it started with -C?");
      }

      var data = get.Result.Data;
      var features = FeatureSetJson.Read(data.Array == null ? "" : Encoding.UTF8.GetString(data.Array, data.Offset, data.Count));
      return new StoredFeatures(features, features == null ? null : FeaturesSha.Of(features), get.CasValue);
    }

    // follows a Read, so there is a client
    protected override async Task<WriteResult> Write(string features, string sha, StoredFeatures read)
    {
      // stored as it is, so other SDKs can read it: flags of 0, and it does not expire
      var item = new CacheItem(0, new ArraySegment<byte>(Encoding.UTF8.GetBytes(features)));
      var store = read.Token == null
        ? _client.Operations.Store(StoreMode.Add, _key, item, 0, 0)
        : _client.Operations.Store(StoreMode.Set, _key, item, 0, (ulong) read.Token);

      var result = await Execute(store).ConfigureAwait(false);
      if (result.Success) return WriteResult.Written;

      switch (store.StatusCode)
      {
        case NotFound:
        case Exists:
        case NotStored:
          return WriteResult.Interrupted;
        case TooLarge:
          return WriteResult.TooLarge;
        default:
          throw Failed("written", store, result);
      }
    }

    private async Task<IOperationResult> Execute(ISingleItemOperation operation)
    {
      var answered = false;
      try
      {
        var node = _client.Servers.Locate(_key) ?? throw new MemcacheException("Memcache cannot be reached.");
        IOperationResult result;
        try
        {
          result = await node.ExecuteAsync(operation).ConfigureAwait(false);
        }
        catch (Exception e)
        {
          throw new MemcacheException($"Memcache cannot be reached: {Kinds(e)}");
        }

        answered = result.Success || operation.StatusCode > 0;
        return result;
      }
      finally
      {
        _answering = answered;
        if (!answered)
        {
          // The client uses a connection again even if an answer to this may still arrive on it, which would be taken
          // for the answer to something else. It also stops trying a server that fails, for a while.
          _client.Dispose();
          _client = null;
        }
      }
    }

    private static MemcacheException Failed(string what, IOperation operation, IOperationResult result)
    {
      // the text that comes with it is the server's own, and could repeat a login
      if (operation.StatusCode > 0)
      {
        return new MemcacheException($"The features could not be {what}: Memcache answered with status {operation.StatusCode}");
      }

      while (result.InnerResult != null && result.Exception == null) result = result.InnerResult;
      return new MemcacheException($"The features could not be {what}: Memcache did not answer" +
                                   (result.Exception == null ? "" : ", " + Kinds(result.Exception)));
    }

    // the client's own messages can have the server's address, or the item's key
    private static string Kinds(Exception error)
    {
      var kinds = new List<string>();
      for (var e = error; e != null; e = e.InnerException)
      {
        kinds.Add(e is SocketException socket ? $"{e.GetType().Name} {socket.SocketErrorCode}" : e.GetType().Name);
      }

      return string.Join(", ", kinds);
    }

    protected override Task CloseConnection()
    {
      _client?.Dispose();
      return Task.CompletedTask;
    }

    /// <summary>
    /// Gives access to the items as they are, and to memcached's answers.
    /// </summary>
    private sealed class Client : MemcachedClient
    {
      public Client(IMemcachedClientConfiguration configuration) : base(NullLoggerFactory.Instance, configuration)
      {
      }

      public IServerPool Servers => Pool;
      public IOperationFactory Operations => Pool.OperationFactory;
    }
  }

  public class MemcacheException : Exception
  {
    internal MemcacheException(string message) : base(message)
    {
    }
  }
}
