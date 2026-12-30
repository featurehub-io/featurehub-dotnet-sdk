using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Enyim.Caching.Configuration;
using Enyim.Caching.Memcached;
using FeatureHubSDK;
using FeatureHubSDK.Memcache;
using IO.FeatureHub.SSE.Model;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace FeatureHubTest
{
  /// <summary>
  /// Needs a memcached, whose address is in FEATUREHUB_TEST_MEMCACHE: docker run --rm -p 11290:11211 memcached:1.6-alpine
  /// </summary>
  class MemcacheStoreTest
  {
    private static readonly string Address = Environment.GetEnvironmentVariable("FEATUREHUB_TEST_MEMCACHE");

    private string _environment;
    private readonly List<MemcacheFeatureStore> _stores = new List<MemcacheFeatureStore>();
    private ConcurrentQueue<string> _errors;
    private EventHandler<string> _errorLogger;
    private EventHandler<ExceptionEvent> _exceptionLogger;

    [SetUp]
    public void Start()
    {
      _environment = Guid.NewGuid().ToString();
      _errors = new ConcurrentQueue<string>();
      var errors = _errors;
      FeatureLogging.ErrorLogger += _errorLogger = (sender, message) => errors.Enqueue(message);
      FeatureLogging.ExceptionLogger += _exceptionLogger = (sender, e) => errors.Enqueue($"{e.Message}: {e.Exception.Message}");
    }

    [TearDown]
    public async Task Close()
    {
      foreach (var store in _stores) await store.Close();
      _stores.Clear();
      FeatureLogging.ErrorLogger -= _errorLogger;
      FeatureLogging.ExceptionLogger -= _exceptionLogger;
    }

    private static void NeedsMemcache()
    {
      if (string.IsNullOrEmpty(Address)) Assert.Ignore("FEATUREHUB_TEST_MEMCACHE is not set");
    }

    private string Key => $"kwong_{_environment}_features";

    /// <summary>
    /// Asks memcached directly, as any other client would.
    /// </summary>
    private static string Ask(string command, string until)
    {
      var address = Address.Split(':');
      using (var client = new TcpClient(address[0], int.Parse(address[1])))
      using (var stream = client.GetStream())
      {
        var bytes = Encoding.UTF8.GetBytes(command + "\r\n");
        stream.Write(bytes, 0, bytes.Length);
        var answer = new MemoryStream();
        var buffer = new byte[65536];
        while (!Encoding.UTF8.GetString(answer.ToArray()).EndsWith(until + "\r\n"))
        {
          var read = stream.Read(buffer, 0, buffer.Length);
          if (read == 0) throw new IOException("memcached closed the connection");
          answer.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(answer.ToArray());
      }
    }

    private void Set(string item) => Ask($"set {Key} 0 0 {Encoding.UTF8.GetByteCount(item)}\r\n{item}", "STORED");

    /// <summary>
    /// The item's flags and value, or null.
    /// </summary>
    private (string flags, string value)? Item()
    {
      var lines = Ask("get " + Key, "END").Split("\r\n");
      return lines[0] == "END" ? ((string, string)?) null : (lines[0].Split(' ')[2], lines[1]);
    }

    private static MemcacheFeatureStoreOptions Options(int refresh = 60000) => new MemcacheFeatureStoreOptions
    {
      Prefix = "kwong", Backoff = TimeSpan.FromMilliseconds(5), RetryUpdateCount = 100,
      RefreshInterval = TimeSpan.FromMilliseconds(refresh)
    };

    private async Task<FeatureHubRepository> Attach(MemcacheFeatureStore store)
    {
      var repository = new FeatureHubRepository();
      _stores.Add(store);
      await store.Attach(new FeatureStoreTarget(repository, "http://localhost", $"{_environment}/ling*orm"));
      return repository;
    }

    [Test]
    public async Task ReadOnly()
    {
      NeedsMemcache();
      var config = EdgeFeatureHubConfig.ReadOnly($"{_environment}/ling*orm", new MemcacheFeatureStore(Address, Options(20)));
      await config.Init();
      Assert.That(config.Readyness, Is.EqualTo(Readyness.NotReady));
      ((FeatureHubRepository) config.Repository).UpdateFeature(F("tofu", 1));
      await Task.Delay(100);
      Assert.That(Item(), Is.Null);

      var writer = await Process();
      writer.UpdateFeatures(new[] {F("ling", 1), F("orm", 1)});
      await ServerTest.Eventually(() => config.Readyness == Readyness.Ready && config.Repository["ling"].StringValue == "ling1");
      writer.UpdateFeature(F("ling", 2));
      await ServerTest.Eventually(() => config.Repository["ling"].StringValue == "ling2");
      await config.Close();
    }

    private Task<FeatureHubRepository> Process(int refresh = 60000) => Attach(new MemcacheFeatureStore(Address, Options(refresh)));

    private static FeatureState F(string id, long version) => SpecVectorsTest.State(id, version, value: id + version);

    private string Stored() => string.Join(" ", (FeatureSetJson.Read(Item()?.value) ?? new List<FeatureState>())
      .Select(f => $"{f.Id}:{f.VarVersion}").OrderBy(f => f, StringComparer.Ordinal));

    private Task Holds(string features) => ServerTest.Eventually(() => Stored() == features, features);

    [Test]
    public async Task FeaturesAreSharedAndSurviveTheProcess()
    {
      NeedsMemcache();
      var first = await Process();
      Assert.That(_stores[0].Connected);
      Assert.That(first.Readyness, Is.EqualTo(Readyness.NotReady));
      first.UpdateFeatures(new[] {F("ling", 1), F("orm", 2)});
      await Holds("ling:1 orm:2");
      await _stores[0].Close();
      Assert.That(_stores[0].Connected, Is.False);

      var second = await Process(20);
      Assert.That(second.Readyness, Is.EqualTo(Readyness.Ready));
      Assert.That(second["orm"].StringValue, Is.EqualTo("orm2"));

      var third = await Process(20);
      third.UpdateFeature(F("ling", 2));
      await ServerTest.Eventually(() => second["ling"].StringValue == "ling2");
      third.DeleteFeature(F("orm", 2));
      await ServerTest.Eventually(() => !second.Exists("orm"));
      Assert.That(_errors, Is.Empty);
    }

    [Test]
    public async Task TheItemIsPlainJson()
    {
      NeedsMemcache();
      // a client whose own way of keeping things others could not read
      var client = new MemcachedClientOptions
      {
        Transcoder = "MessagePackTranscoder", KeyTransformer = typeof(SHA1KeyTransformer).AssemblyQualifiedName
      };
      client.AddServer(Address.Split(':')[0], int.Parse(Address.Split(':')[1]));
      var repository = await Attach(new MemcacheFeatureStore(client, Options()));

      var value = string.Concat(Enumerable.Repeat("หลิงหลิง ศิริลักษณ์ 鄺玲玲 ", 5000));
      repository.UpdateFeatures(new[] {SpecVectorsTest.State("ling", 1, value: value)});
      await Holds("ling:1");
      var item = Item();
      Assert.That(item?.flags, Is.EqualTo("0"));
      Assert.That((string) JArray.Parse(item?.value)[0]["value"], Is.EqualTo(value));

      Set("[]");
      repository.UpdateFeatures(new FeatureState[0]);
      var other = await Process();
      Assert.That(other.Readyness, Is.EqualTo(Readyness.Ready));
    }

    [Test]
    public async Task AnItemThatHasGoneIsWrittenWholeByTheNextUpdate()
    {
      NeedsMemcache();
      var repository = await Process(20);
      repository.UpdateFeature(F("tofu", 1));
      await Task.Delay(100);
      Assert.That(Item(), Is.Null);

      repository.UpdateFeatures(new[] {F("ling", 1), F("orm", 1)});
      await Holds("ling:1 orm:1");
      Ask("delete " + Key, "DELETED");
      await Task.Delay(100);
      Assert.That(Item(), Is.Null);
      repository.UpdateFeature(F("orm", 2));
      await Holds("ling:1 orm:2");
    }

    [Test]
    public async Task WhatAnotherProcessWroteArrivesAfterAMerge()
    {
      NeedsMemcache();
      var first = await Process(200);
      first.UpdateFeatures(new[] {F("ling", 1), F("orm", 1)});
      await Holds("ling:1 orm:1");
      var second = await Process();
      second.UpdateFeature(F("ling", 2));
      await Holds("ling:2 orm:1");
      first.UpdateFeature(F("orm", 2));
      await Holds("ling:2 orm:2");
      await ServerTest.Eventually(() => first["ling"].StringValue == "ling2");
    }

    [Test]
    public async Task ProcessesWritingAtOnceLoseNothing()
    {
      NeedsMemcache();
      var processes = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => Process()));
      processes[0].UpdateFeatures(new FeatureState[0]);
      await ServerTest.Eventually(() => Item() != null);
      Parallel.For(0, 5, i =>
      {
        for (var version = 1; version <= 5; version++) processes[i].UpdateFeature(F("p" + i, version));
      });
      await Holds("p0:5 p1:5 p2:5 p3:5 p4:5");
    }

    [Test]
    public async Task UnreadableFeaturesAreIgnoredThenReplaced()
    {
      NeedsMemcache();
      Set("{char-siu");
      var repository = await Process();
      Assert.That(repository.Readyness, Is.EqualTo(Readyness.NotReady));
      repository.UpdateFeatures(new[] {F("ling", 1)});
      await Holds("ling:1");
    }

    // store-nothing-valid
    [Test]
    public async Task NothingValidIsIgnoredUntilRepaired()
    {
      NeedsMemcache();
      Set(FeatureSetJson.Write(new[] {F("ling", 1)}));
      var repository = await Process(20);
      Set("[{}]");
      await Task.Delay(100);
      Assert.That(repository["ling"].StringValue, Is.EqualTo("ling1"));
      Set(FeatureSetJson.Write(new[] {F("ling", 2)}));
      await ServerTest.Eventually(() => repository["ling"].StringValue == "ling2");
    }

    [Test]
    public async Task TooManyFeaturesAreTriedOnce()
    {
      NeedsMemcache();
      var repository = await Process();
      repository.UpdateFeatures(new[] {SpecVectorsTest.State("ling", 1, value: new string('k', 1100000))});
      await ServerTest.Eventually(() => _errors.Any(e => e.Contains("too many")));
      Assert.That(_errors, Has.Count.EqualTo(1));
      repository.UpdateFeatures(new[] {F("ling", 2)});
      await Holds("ling:2");
    }

    /// <summary>
    /// A connection to memcached that can be cut, or made silent.
    /// </summary>
    private sealed class Proxy : IDisposable
    {
      private readonly TcpListener _listener;
      private readonly ConcurrentBag<TcpClient> _clients = new ConcurrentBag<TcpClient>();
      public volatile bool Silent;
      public volatile bool NeverAnswers;
      public int Port { get; }

      public Proxy(int port = 0)
      {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        Port = ((IPEndPoint) _listener.LocalEndpoint).Port;
        _ = Accept();
      }

      private async Task Accept()
      {
        try
        {
          while (true)
          {
            var client = await _listener.AcceptTcpClientAsync();
            var server = new TcpClient(Address.Split(':')[0], int.Parse(Address.Split(':')[1]));
            _clients.Add(client);
            _clients.Add(server);
            _ = Copy(client, server, false);
            _ = Copy(server, client, true);
          }
        }
        catch (Exception)
        {
          // stopped
        }
      }

      private async Task Copy(TcpClient from, TcpClient to, bool answers)
      {
        try
        {
          var buffer = new byte[65536];
          int read;
          while ((read = await from.GetStream().ReadAsync(buffer, 0, buffer.Length)) > 0)
          {
            // an answer that comes too late
            if (answers && Silent) await Task.Delay(1500);
            if (answers && NeverAnswers) continue;
            await to.GetStream().WriteAsync(buffer, 0, read);
          }
        }
        catch (Exception)
        {
          // cut
        }
      }

      public void Dispose()
      {
        _listener.Stop();
        foreach (var client in _clients) client.Dispose();
      }
    }

    [Test]
    public async Task UpdatesAreWrittenOnceMemcacheComesBack()
    {
      NeedsMemcache();
      var proxy = new Proxy();
      var port = proxy.Port;
      proxy.Dispose();

      var options = Options(50);
      options.Backoff = TimeSpan.FromMilliseconds(50);
      var store = new MemcacheFeatureStore($"127.0.0.1:{port}", options);
      var repository = await Attach(store);
      Assert.That(store.Connected, Is.False);
      Assert.That(_errors.Any(e => e.Contains("could not load the features")), string.Join("\n", _errors));

      repository.UpdateFeatures(new[] {F("ling", 1)});
      await Task.Delay(300);
      using (proxy = new Proxy(port))
      {
        await Holds("ling:1");
        Assert.That(store.Connected);
      }

      repository.UpdateFeature(F("ling", 2));
      await Task.Delay(300);
      using (new Proxy(port)) await Holds("ling:2");
    }

    [Test]
    public async Task ALateAnswerIsNotTakenForAnother()
    {
      NeedsMemcache();
      using (var proxy = new Proxy())
      {
        var client = new MemcachedClientOptions
        {
          SocketPool = new SocketPoolOptions
          {
            MinPoolSize = 1, MaxPoolSize = 1, ConnectionTimeout = TimeSpan.FromSeconds(1), ReceiveTimeout = TimeSpan.FromSeconds(1)
          }
        };
        client.AddServer("127.0.0.1", proxy.Port);
        var repository = await Attach(new MemcacheFeatureStore(client, Options()));
        repository.UpdateFeatures(new[] {F("ling", 1)});
        await Holds("ling:1");

        proxy.Silent = true;
        repository.UpdateFeature(F("ling", 2));
        repository.UpdateFeature(F("orm", 1));
        await Task.Delay(1200);
        proxy.Silent = false;
        await Holds("ling:2 orm:1");
      }
    }

    // as when its container is still starting
    [Test]
    public async Task AServerThatNeverAnswersIsNotWaitedForForever([Values] bool fromTheStart)
    {
      NeedsMemcache();
      using (var proxy = new Proxy {NeverAnswers = fromTheStart})
      {
        var client = new MemcachedClientOptions
        {
          SocketPool = new SocketPoolOptions
          {
            MinPoolSize = 1, MaxPoolSize = 1, ConnectionTimeout = TimeSpan.FromMilliseconds(300), ReceiveTimeout = TimeSpan.FromMilliseconds(300)
          }
        };
        client.AddServer("127.0.0.1", proxy.Port);
        var store = new MemcacheFeatureStore(client, Options());
        var attached = Attach(store);
        Assert.That(await Task.WhenAny(attached, Task.Delay(5000)), Is.SameAs(attached));

        proxy.NeverAnswers = true;
        attached.Result.UpdateFeatures(new[] {F("ling", 1)});
        await Task.Delay(1000);
        Assert.That(store.Connected, Is.False);

        proxy.NeverAnswers = false;
        await Holds("ling:1");
        var closed = store.Close();
        Assert.That(await Task.WhenAny(closed, Task.Delay(5000)), Is.SameAs(closed));
      }
    }

    [TestCase("kwong", null)]
    [TestCase("kwong", "server/evaluated")]
    [TestCase("kwong pastry", "client/ling*orm")]
    [TestCase("กรณ์นภัส", "client/ling*orm")]
    public async Task Refuses(string prefix, string key)
    {
      var store = new MemcacheFeatureStore("localhost", new MemcacheFeatureStoreOptions {Prefix = prefix});
      await store.Attach(new FeatureStoreTarget(new FeatureHubRepository(), key == null ? null : "http://localhost", key));
      Assert.That(store.Connected, Is.False);
      Assert.That(_errors.Single(), Does.Contain("is not used"));
      await store.Close();
    }

    [TestCase(200, true), TestCase(250, false)]
    public async Task TheKeyCanBe250Bytes(int prefix, bool allowed)
    {
      NeedsMemcache();
      var store = new MemcacheFeatureStore(Address, new MemcacheFeatureStoreOptions {Prefix = new string('k', prefix)});
      _stores.Add(store);
      await store.Attach(new FeatureStoreTarget(new FeatureHubRepository(), "http://localhost", $"{_environment}/ling*orm"));
      Assert.That(store.Connected, Is.EqualTo(allowed));
    }

    [Test]
    public void WrongSettings()
    {
      foreach (var address in new[] {"", "a b", "http://localhost", "localhost:x"})
      {
        Assert.Throws<FeatureHubConfigurationException>(() => new MemcacheFeatureStore(address), address);
      }

      Assert.Throws<FeatureHubConfigurationException>(() => new MemcacheFeatureStore(new MemcachedClientOptions()));
      var text = new MemcachedClientOptions {Protocol = MemcachedProtocol.Text};
      text.AddServer("localhost", 11211);
      Assert.Throws<FeatureHubConfigurationException>(() => new MemcacheFeatureStore(text));
      Assert.DoesNotThrow(() => new MemcacheFeatureStore("[::1]:11211"));
    }
  }
}
