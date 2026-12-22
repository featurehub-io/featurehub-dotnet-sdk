using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FeatureHubSDK;
using IO.FeatureHub.SSE.Model;
using NUnit.Framework;

namespace FeatureHubTest
{
  public class FakeRequest
  {
    public int Number; // the first is 1
    public string Method;
    public string Url;
    public string Body;
    public TimeSpan At;
    public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public CancellationToken Closed;
    private readonly NetworkStream _stream;

    public FakeRequest(NetworkStream stream) => _stream = stream;

    public string Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    public async Task Write(string text)
    {
      var bytes = Encoding.UTF8.GetBytes(text);
      await _stream.WriteAsync(bytes, 0, bytes.Length, Closed);
    }

    public Task Answer(int status, string body = "", params string[] headers) => Write(
      $"HTTP/1.1 {status} X\r\nConnection: close\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
      string.Concat(headers.Select(h => h + "\r\n")) + "\r\n" + body);

    public Task OpenStream(string contentType = "Content-Type: text/event-stream\r\n") =>
      Write($"HTTP/1.1 200 OK\r\nConnection: close\r\n{contentType}\r\n");

    public Task Event(string name, string data, string id = null) =>
      Write($"event: {name}\n{(id == null ? "" : $"id: {id}\n")}data: {data}\n\n");

    /// <summary>Holds the connection open until the client or the test goes away.</summary>
    public Task Hold() => Task.Delay(Timeout.Infinite, Closed);
  }

  /// <summary>
  /// A real HTTP server, whose test decides every byte that is sent.
  /// </summary>
  public sealed class FakeServer : IDisposable
  {
    private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _closed = new CancellationTokenSource();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _count;

    public readonly ConcurrentQueue<FakeRequest> Received = new ConcurrentQueue<FakeRequest>();
    public Func<FakeRequest, Task> Handler;

    public FakeServer(Func<FakeRequest, Task> handler)
    {
      Handler = handler;
      _listener.Start();
      _ = Accept();
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint) _listener.LocalEndpoint).Port}";
    public FakeRequest[] Requests => Received.ToArray();

    private async Task Accept()
    {
      try
      {
        while (true) _ = Serve(await _listener.AcceptTcpClientAsync());
      }
      catch (Exception)
      {
        // stopped
      }
    }

    private async Task Serve(TcpClient client)
    {
      using (client)
      using (var gone = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token))
      {
        try
        {
          var stream = client.GetStream();
          var request = new FakeRequest(stream) {Closed = gone.Token};
          var head = new List<byte>();
          var one = new byte[1];
          while (head.Count < 4 || !(head[^4] == 13 && head[^3] == 10 && head[^2] == 13 && head[^1] == 10))
          {
            if (await stream.ReadAsync(one, 0, 1) == 0) return;
            head.Add(one[0]);
          }

          var lines = Encoding.UTF8.GetString(head.ToArray()).Split("\r\n");
          request.Method = lines[0].Split(' ')[0];
          request.Url = lines[0].Split(' ')[1];
          foreach (var line in lines.Skip(1).Where(l => l != ""))
          {
            request.Headers[line.Substring(0, line.IndexOf(':'))] = line.Substring(line.IndexOf(':') + 1).Trim();
          }

          var body = new byte[int.Parse(request.Header("Content-Length") ?? "0")];
          for (var read = 0; read < body.Length;) read += await stream.ReadAsync(body, read, body.Length - read);
          request.Body = Encoding.UTF8.GetString(body);
          request.At = _clock.Elapsed;
          request.Number = Interlocked.Increment(ref _count);
          Received.Enqueue(request);

          var hangup = stream.ReadAsync(one, 0, 1).ContinueWith(t => gone.Cancel());
          await Handler(request);
        }
        catch (Exception)
        {
          // the client has gone
        }
      }
    }

    public void Dispose()
    {
      _closed.Cancel();
      _listener.Stop();
    }
  }

  /// <summary>
  /// What the tests that talk to a server share.
  /// </summary>
  public abstract class ServerTest
  {
    protected const string ClientKey = "kwong/ling*orm";
    protected const string ServerKey = "kwong/lingorm";

    protected FakeServer Server;
    protected ConcurrentQueue<string> Warnings;
    private readonly List<EdgeFeatureHubConfig> _configs = new List<EdgeFeatureHubConfig>();

    [SetUp]
    public void StartServer()
    {
      PollingLimits.TestMode = true;
      EventServiceListener.ShortConnection = TimeSpan.Zero;
      Warnings = new ConcurrentQueue<string>();
      var warnings = Warnings;
      FeatureLogging.WarnLogger = (sender, message) => warnings.Enqueue(message);
      Server = new FakeServer(r => r.Answer(200, Environment()));
    }

    [TearDown]
    public async Task StopServer()
    {
      foreach (var config in _configs) await config.Close();
      _configs.Clear();
      Server.Dispose();
      PollingLimits.TestMode = false;
      EventServiceListener.ShortConnection = TimeSpan.FromSeconds(10);
      FeatureLogging.WarnLogger = (sender, message) => { };
    }

    protected EdgeFeatureHubConfig Config(string key = ClientKey, ConnectionOptions options = null) =>
      Track(new EdgeFeatureHubConfig(Server.Url, key) {Options = options ?? new ConnectionOptions()});

    protected EdgeFeatureHubConfig Track(EdgeFeatureHubConfig config)
    {
      _configs.Add(config);
      return config;
    }

    /// <summary>One feature as FeatureHub sends it; value is JSON.</summary>
    public static string Feature(string key = "pastry", string value = "\"tofu\"", int version = 1,
      string type = "STRING", string more = "") =>
      $"{{\"id\":\"id-{key}\",\"key\":\"{key}\",\"l\":false,\"version\":{version},\"type\":\"{type}\",\"value\":{value}{more}}}";

    public static string Environment(string features = null, string more = "") =>
      $"[{{\"id\":\"e1\",\"features\":[{features ?? Feature()}]{more}}}]";

    protected static ReconnectPolicy Quickly(int? attempts = null) => new ReconnectPolicy
    {
      InitialDelay = TimeSpan.FromMilliseconds(1), ServerErrorDelay = TimeSpan.FromMilliseconds(1), MaxAttempts = attempts
    };

    public static async Task Eventually(Func<bool> condition, string what = null, int milliseconds = 5000)
    {
      var clock = Stopwatch.StartNew();
      while (!condition())
      {
        if (clock.ElapsedMilliseconds > milliseconds) Assert.Fail($"it never happened: {what}");
        await Task.Delay(5);
      }
    }
  }
}
