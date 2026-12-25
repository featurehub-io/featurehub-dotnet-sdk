using System;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace FeatureHubSDK.Redis
{
  public class RedisFeatureStoreOptions : SharedFeatureStoreOptions
  {
  }

  /// <summary>
  /// Shares a copy of an environment's features between processes, in Redis (feature-store.yaml redis_store). It needs
  /// a client-evaluated API key. Redis Cluster is not supported.
  /// </summary>
  public sealed class RedisFeatureStore : SharedFeatureStore
  {
    private readonly Func<Task<IConnectionMultiplexer>> _connect;
    private readonly bool _ownsConnection;

    private IConnectionMultiplexer _connection;
    private IDatabase _database;
    private RedisKey _featuresKey;
    private RedisKey _shaKey;

    /// <param name="configuration">as StackExchange.Redis has it, such as localhost:6379</param>
    public RedisFeatureStore(string configuration, RedisFeatureStoreOptions options = null) : this(options)
    {
      if (configuration == null) throw new ArgumentNullException(nameof(configuration));
      ConfigurationOptions settings;
      try
      {
        settings = ConfigurationOptions.Parse(configuration);
      }
      catch (Exception e) when (e is ArgumentException || e is FormatException)
      {
        // its message can have some of the password
        throw new FeatureHubConfigurationException(
          "The Redis configuration cannot be read. It is written as StackExchange.Redis has it, such as localhost:6379,password=...");
      }

      // if Redis is not there yet, the connection is made once it is
      settings.AbortOnConnectFail = false;
      _connect = async () => await ConnectionMultiplexer.ConnectAsync(settings).ConfigureAwait(false);
      _ownsConnection = true;
    }

    /// <param name="connection">your own connection, which you close</param>
    public RedisFeatureStore(IConnectionMultiplexer connection, RedisFeatureStoreOptions options = null) : this(options)
    {
      if (connection == null) throw new ArgumentNullException(nameof(connection));
      _connect = () => Task.FromResult(connection);
    }

    private RedisFeatureStore(RedisFeatureStoreOptions options) : base("Redis", FeatureSources.Redis, false,
      options ?? new RedisFeatureStoreOptions())
    {
    }

    protected override bool ServerConnected => _connection.IsConnected;

    protected override async Task Open(string name)
    {
      _featuresKey = name;
      _shaKey = name + "_sha";
      _connection = await _connect().ConfigureAwait(false);
      _database = _connection.GetDatabase();
      _connection.ConnectionRestored += Reconnected;
    }

    private void Reconnected(object sender, ConnectionFailedEventArgs e) => RefreshSoon();

    // without this each command would wait for its timeout
    private void MustBeConnected()
    {
      if (!_connection.IsConnected)
      {
        throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None,
          "There is no connection to Redis.");
      }
    }

    protected override async Task<StoredFeatures> Read()
    {
      MustBeConnected();
      var values = await _database.StringGetAsync(new[] {_shaKey, _featuresKey}).ConfigureAwait(false);
      string sha = values[0];
      return new StoredFeatures(sha == null ? null : FeatureSetJson.Read(values[1]), sha, sha);
    }

    protected override async Task<WriteResult> Write(string features, string sha, StoredFeatures read)
    {
      MustBeConnected();
      var transaction = _database.CreateTransaction();
      transaction.AddCondition(read.Token == null
        ? Condition.KeyNotExists(_shaKey)
        : Condition.StringEqual(_shaKey, (string) read.Token));
      var writes = new Task[]
      {
        transaction.StringSetAsync(_shaKey, sha), transaction.StringSetAsync(_featuresKey, features)
      };

      if (!await transaction.ExecuteAsync().ConfigureAwait(false)) return WriteResult.Interrupted;

      await Task.WhenAll(writes).ConfigureAwait(false);
      return WriteResult.Written;
    }

    protected override async Task CloseConnection()
    {
      if (_connection == null) return;

      _connection.ConnectionRestored -= Reconnected;
      if (_ownsConnection) await _connection.CloseAsync().ConfigureAwait(false);
    }
  }
}
