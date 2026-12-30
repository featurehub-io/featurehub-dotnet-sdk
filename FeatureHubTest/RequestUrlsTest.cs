using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FeatureHubSDK;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace FeatureHubTest
{
  /// <summary>
  /// The URLs every FeatureHub SDK sends, so they share a cache (featurehub-protocol.yaml request_url). They are compared
  /// as a server receives them. The fixture is a copy of featurehub-sdk-docs/specs/fixtures/request_urls.json.
  /// </summary>
  class RequestUrlsTest : ServerTest
  {
    private static IEnumerable<TestCaseData> Entries(string section) => JObject.Parse(File.ReadAllText(
        Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures", "request_urls.json")))[section]
      .Select(e => new TestCaseData((JObject) e).SetArgDisplayNames((string) e["name"]));

    private static IEnumerable<TestCaseData> Edge => Entries("edge");
    private static IEnumerable<TestCaseData> Snapshot => Entries("snapshot");

    [SetUp]
    public void AnswerEverything() => Server.Handler = async r =>
    {
      if (r.Header("Accept") != "text/event-stream")
      {
        await r.Answer(200, r.Method == "PUT" ? "" : Environment());
        return;
      }

      await r.OpenStream();
      await r.Event("features", $"[{Feature()}]");
      await r.Hold();
    };

    [TestCaseSource(nameof(Edge))]
    public async Task EdgeRequests(JObject entry)
    {
      var host = Regex.Match((string) entry["host"], "^https?://[^/?#]+").Value;
      // a host whose name matters is sent to the server by its address
      var named = host.StartsWith("http:");
      using var client = new HttpClient(new SocketsHttpHandler {ConnectCallback = async (_, cancel) =>
      {
        var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", new Uri(Server.Url).Port, cancel);
        return tcp.GetStream();
      }});
      var options = new ConnectionOptions {HttpClient = named ? client : null};
      if (named) Server.Handler = CheckTheHost(Server.Handler, new Uri(host).Authority);

      EdgeFeatureHubConfig NewConfig()
      {
        var keys = entry["api_keys"].Values<string>().ToList();
        var config = Track(new EdgeFeatureHubConfig(named ? (string) entry["host"] : Here(entry["host"], host), keys[0])
          {Options = options});
        config.SdkKeys.AddRange(keys.Skip(1));
        return config;
      }

      await Connect(NewConfig().UsePassivePolling(TimeSpan.FromMinutes(1)), entry);
      Received("GET", entry["poll"], host, (string) entry["x_featurehub"]);
      if (entry["stream"] == null) return;

      await Connect(NewConfig().UseStreaming(), entry);
      Received("GET", entry["stream"], host, (string) entry["x_featurehub"]);

      await new FeatureHubFeatureUpdater(NewConfig()).SetValue((string) entry["feature_key"], "tofu");
      Received("PUT", entry["update"], host, null);
    }

    [TestCaseSource(nameof(Snapshot))]
    public async Task SnapshotRequests(JObject entry)
    {
      const string host = "https://my.app";
      Server.Handler = r => r.Answer(200, $"{{\"features\":[{Feature()}]}}");
      await Connect(Track(EdgeFeatureHubConfig.ForFeaturesUrl(Here(entry["url"], host), true))
        .UsePassivePolling(TimeSpan.FromMinutes(1)), entry);
      Received("GET", entry["request"], host, null);
    }

    [TestCase("/edge#top?tenant=omuco", "/edge/features")]
    public async Task HostsTheFixtureDoesNotHave(string path, string sent)
    {
      await Track(new EdgeFeatureHubConfig(Server.Url + path, ClientKey)).UsePassivePolling(TimeSpan.FromMinutes(1)).Init();
      Received("GET", Server.Url + sent + "?apiKey=kwong%2Fling*orm&contextSha=0&sdk_version=2", Server.Url, null);
    }

    // request-urls.path-escapes
    [Test]
    public async Task TheEscapesInTheHostsPathAreSentAsGiven()
    {
      var host = Server.Url + "/a%7eb%7E%2d";
      EdgeFeatureHubConfig NewConfig() => Track(new EdgeFeatureHubConfig(host, ClientKey));
      await NewConfig().UsePassivePolling(TimeSpan.FromMinutes(1)).Init();
      Received("GET", host + "/features?apiKey=kwong%2Fling*orm&contextSha=0&sdk_version=2", Server.Url, null);
      await NewConfig().UseStreaming().Init();
      Received("GET", host + "/features/kwong/ling*orm?contextSha=0&sdk_version=2", Server.Url, null);
      await new FeatureHubFeatureUpdater(NewConfig()).SetValue("pastry", "tofu");
      Received("PUT", host + "/features/kwong/ling*orm/pastry", Server.Url, null);
    }

    // what a URL cannot have is encoded, and the rest is left as it is
    [TestCase("/edge?shop=ร้าน %7e%e0", "/edge?shop=%E0%B8%A3%E0%B9%89%E0%B8%B2%E0%B8%99%20%7e%e0")]
    [TestCase("/edge?shop=%7e\u212A", "/edge?shop=%7e%E2%84%AA")]
    [TestCase("/edge?shop=%7e\r\nX-Shop: kwong", "/edge?shop=%7eX-Shop:%20kwong")]
    [TestCase("/edge?shop=%7e%zz%", "/edge?shop=%7e%25zz%25")]
    [TestCase("/edge?shop=😀%7e\"<>", "/edge?shop=%F0%9F%98%80%7e%22%3C%3E")]
    [TestCase("/edge?shop[]={a|b}^`'%7e", "/edge?shop%5B%5D=%7Ba%7Cb%7D%5E%60%27%7e")]
    [TestCase("/edge?shop=%7e#orm", "/edge?shop=%7e")]
    [TestCase("/isaan/../edge?shop=%7e", "/edge?shop=%7e")]
    [TestCase("/isaan/%2e%2e/edge?shop=%7e/../", "/edge?shop=%7e/../")]
    [TestCase("/edge?s=\\%4", "/edge?s=%5C%254")]
    [TestCase("/edge?-._~!$()*+,;=:@/?&%20", "/edge?-._~!$()*+,;=:@/?&%20")]
    [TestCase("?shop=%7e", "/?shop=%7e")]
    [TestCase("/orm's?shop=\0\u001f\u007f\t", "/orm's?shop=%00%1F%7F")]
    [TestCase("/%7eling%41", "/%7eling%41")]
    public async Task OnlyWhatAUrlCannotHaveIsEncoded(string target, string sent)
    {
      await SdkHttp.Polling.SendAsync(SdkHttp.Request(HttpMethod.Get, Server.Url + target));
      Received("GET", Server.Url + sent, Server.Url, null);
      Assert.That(Server.Requests, Is.Empty);
    }

    private static Func<FakeRequest, Task> CheckTheHost(Func<FakeRequest, Task> handler, string host) =>
      r => r.Header("Host") == host ? handler(r) : r.Answer(400);

    private string Here(JToken url, string host) => ((string) url).Replace(host, Server.Url);

    private static async Task Connect(EdgeFeatureHubConfig config, JObject entry)
    {
      var context = config.NewContext();
      foreach (var attribute in (JObject) entry["context"])
      {
        context.Attrs(attribute.Key, attribute.Value.Values<string>().ToList());
      }

      if (!config.ServerEvaluation) await config.Init();
      await context.Build();
      Assert.That(context["pastry"].StringValue, Is.EqualTo("tofu"));
    }

    private void Received(string method, JToken url, string host, string header)
    {
      var request = Server.Requests.Single();
      Assert.That($"{request.Method} {request.Url}", Is.EqualTo($"{method} {((string) url).Substring(host.Length)}"));
      Assert.That(request.Header("x-featurehub"), Is.EqualTo(header));
      Assert.That(request.Header("X-Shop"), Is.Null);
      Server.Received.Clear();
    }
  }
}
