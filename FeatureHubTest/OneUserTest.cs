using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FeatureHubSDK;
using NUnit.Framework;
using OpenFeature.Constant;
using OpenFeature.Model;

namespace FeatureHubTest
{
  /// <summary>
  /// featurehub-protocol.yaml providers.context_change.single_context.one_user: another user on a server evaluated key
  /// is refused, and changes nothing
  /// </summary>
  class OneUserTest : ServerTest
  {
    private EdgeFeatureHubConfig Connect(ConnectionMode mode, string key = ServerKey)
    {
      Server.Handler = async r =>
      {
        var features = Feature(value: $"\"{r.Header("x-featurehub")}\"");
        if (r.Header("Accept") != "text/event-stream")
        {
          await r.Answer(200, Environment(features));
          return;
        }

        await r.OpenStream();
        await r.Event("features", $"[{features}]", "1");
        await r.Hold();
      };
      var config = Config(key);
      return mode == ConnectionMode.Streaming ? config.UseStreaming()
        : mode == ConnectionMode.ActivePolling ? config.UseActivePolling(TimeSpan.FromMinutes(1))
        : config.UsePassivePolling(TimeSpan.FromMinutes(1));
    }

    private static IClientContext As(IClientContext context, string user) =>
      user == null ? context.Clear() : context.Clear().UserKey(user);

    private static void IsRefused(Func<Task> change)
    {
      var refused = Assert.ThrowsAsync<AnotherUserException>(() => change());
      Assert.That(refused, Is.InstanceOf<InvalidContextException>());
      Assert.That(refused.Message, Does.Contain("close").IgnoreCase.And.Contain("new one"));
      Assert.That(refused.Message, Does.Not.Contain("ling").And.Not.Contain("orm").And.Not.Contain("caf"));
    }

    [Test]
    public async Task AnotherUserIsRefused([Values] ConnectionMode mode, [Values] bool newContext, [Values] bool ownRepository)
    {
      foreach (var (first, second) in new[] {("ling", "orm"), ("ling", null), (null, "orm"), ("ling", "Ling"), ("ling", ""), ("", "orm"),
        ("caf\u00e9", "cafe\u0301")})
      {
        var before = Server.Requests.Length;
        var config = Connect(mode);
        var context = await As(config.NewContext(), first).Attr("plan", "uni").Build();
        var header = first == null ? "plan=uni" : "plan=uni,userkey=" + Uri.EscapeDataString(first); // an empty key is sent, but is no key
        Assert.That(context["pastry"].StringValue, Is.EqualTo(header));

        var other = newContext ? config.NewContext(ownRepository ? new FeatureHubRepository() : null) : context;
        IsRefused(() => As(other, second).Attr("plan", "fwend").Build());
        IsRefused(() => As(other, second).Build());
        Assert.That((config.Repository["pastry"].StringValue, config.Readyness), Is.EqualTo((header, Readyness.Ready)));
        Assert.That(other.GetAttr("plan", "none"), Is.EqualTo(newContext ? "none" : "uni"), "it is what it was");

        await context.Build();
        await Task.Delay(20);
        Assert.That(Server.Requests.Length, Is.EqualTo(before + 1));

        await context.Attr("plan", "fwend").Build();
        Assert.That(context["pastry"].StringValue, Is.EqualTo(header.Replace("uni", "fwend")), "the user's own can change");
        await config.Close();
      }
    }

    // one_user_enforced.no_attributes
    [Test]
    public async Task AContextWithNoAttributesIsAnAnonymousUsers([Values] ConnectionMode mode, [Values] bool newContext,
      [Values] bool initialised)
    {
      var config = Connect(mode);
      if (initialised) await config.Init();
      var context = await config.NewContext().Build();
      var before = Server.Requests.Length;

      var other = newContext ? config.NewContext() : context;
      IsRefused(() => other.UserKey("ling").Build());
      await Task.Delay(20);
      Assert.That((Server.Requests.Length, config.Readyness), Is.EqualTo((before, Readyness.Ready)));

      await context.Attr("plan", "uni").Build();
      Assert.That(context["pastry"].StringValue, Is.EqualTo("plan=uni"));
    }

    [Test]
    public async Task AUserCanSignInAfterConnectingWithNoContext([Values] ConnectionMode mode)
    {
      var config = Connect(mode);
      await config.Init();
      var context = await config.NewContext().UserKey("ling").Build();
      Assert.That(context["pastry"].StringValue, Is.EqualTo("userkey=ling"));
    }

    [Test]
    public async Task AConnectionRefusesAnotherUser([Values] ConnectionMode mode)
    {
      var config = Connect(mode);
      await config.EdgeService.ContextChange("userkey=ling");
      IsRefused(() => config.EdgeService.ContextChange("userkey=orm"));
      IsRefused(() => config.EdgeService.ContextChange(""));
      IsRefused(() => config.EdgeService.ContextChange("name=userkey,plan=userkey%3Dling"));
      IsRefused(() => config.NewContext().UserKey("orm").Build());
      Assert.That((config.Repository["pastry"].StringValue, config.Readyness), Is.EqualTo(("userkey=ling", Readyness.Ready)));
      await config.EdgeService.ContextChange("plan=uni,userkey=ling");
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
    }

    [Test]
    public async Task YourOwnServersClientIsForOneUserIfItSendsTheContext([Values] bool sends)
    {
      Server.Handler = r => r.Answer(200, $"{{\"sha\":\"1\",\"features\":[{Feature()}]}}");
      var config = Track(EdgeFeatureHubConfig.ForFeaturesUrl(Server.Url + "/f", sends)).UsePassivePolling(TimeSpan.FromMinutes(1));
      await config.NewContext().UserKey("ling").Build();
      if (sends) IsRefused(() => config.NewContext().UserKey("orm").Build());
      else await config.NewContext().UserKey("orm").Build();
    }

    [Test]
    public async Task AClientEvaluatedKeyIsForAnyNumberOfUsers([Values] ConnectionMode mode)
    {
      var config = Connect(mode, ClientKey);
      await config.Init();
      foreach (var user in new[] {"ling", "orm", null, "ling"}) await As(config.NewContext(), user).Build();
      await config.EdgeService.ContextChange("userkey=ling");
      await config.EdgeService.ContextChange("userkey=orm");
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
    }

    private static EvaluationContext User(string user, string plan = null)
    {
      var context = EvaluationContext.Builder();
      if (user != null) context.SetTargetingKey(user);
      if (plan != null) context.Set("plan", plan);
      return context.Build();
    }

    private static async Task<string> Read(FeatureHubProvider provider, string user, string plan = null)
    {
      var read = await provider.ResolveStringValueAsync("pastry", "x", User(user, plan));
      Assert.That(read.ErrorMessage ?? "", Does.Not.Contain("ling").And.Not.Contain("orm"));
      return read.ErrorType == ErrorType.None ? read.Value : $"{read.Value} {read.ErrorType}";
    }

    [TestCase("ling", "ling", "orm"), TestCase("ling", "ling", null), TestCase(null, "ling", "orm")]
    [TestCase(null, "ling", null), TestCase(null, null, "ling"), TestCase("caf\u00e9", "caf\u00e9", "cafe\u0301")]
    public async Task AProviderRefusesAnotherUsersResolutions(string initial, string first, string second)
    {
      foreach (ConnectionMode mode in Enum.GetValues(typeof(ConnectionMode)))
      {
        var provider = new FeatureHubProvider(Connect(mode));
        await provider.InitializeAsync(User(initial));
        var held = first == null ? "" : "userkey=" + Uri.EscapeDataString(first);
        Assert.That(await Read(provider, first), Is.EqualTo(held));
        var before = Server.Requests.Length;

        Assert.That(await Read(provider, second), Is.EqualTo("x InvalidContext"));
        Assert.That(await Read(provider, second, "fwend"), Is.EqualTo("x InvalidContext"));
        Assert.That(await Read(provider, first), Is.EqualTo(held));
        Assert.That(Server.Requests.Length, Is.EqualTo(before));
        Assert.That(await Read(provider, first, "fwend"), Is.EqualTo(first == null ? "plan=fwend" : "plan=fwend," + held));
        await provider.ShutdownAsync();
      }
    }

    [Test]
    public async Task AUserIsKnownBeforeTheFeaturesArrive([Values("ling", "", null)] string initial)
    {
      var up = false;
      var config = Connect(ConnectionMode.PassivePolling);
      var answer = Server.Handler;
      Server.Handler = r => up ? answer(r) : r.Answer(503);
      config.UsePassivePolling(TimeSpan.Zero);
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(50)});
      Assert.CatchAsync(() => provider.InitializeAsync(User(initial)));
      Assert.That(await Read(provider, "ling"), Is.EqualTo("x ProviderNotReady"));
      await Task.Delay(50);
      var before = Server.Requests.Length;
      Assert.That(await Read(provider, "orm"), Is.EqualTo("x InvalidContext"));
      Assert.That(Server.Requests.Length, Is.EqualTo(before));
      Assert.That(await Read(provider, "ling"), Is.EqualTo("x ProviderNotReady"));
      up = true;
      await config.NewContext().UserKey("ling").Build();
      Assert.That(await Read(provider, "ling"), Is.EqualTo("userkey=ling"));
      await provider.ShutdownAsync();
    }

    // user-known-before-initialisation: an application can use its configuration before it gives it to the provider
    [Test]
    public async Task AProviderIsForTheUserItsConfigurationHas([Values] ConnectionMode mode, [Values("ling", null)] string known,
      [Values(null, "", "fwend")] string initialPlan)
    {
      var config = Connect(mode);
      await As(config.NewContext(), known).Attr("plan", "uni").Build();
      var provider = new FeatureHubProvider(config);
      // OpenFeature's global context. Its attributes can be an anonymous user's own
      await provider.InitializeAsync(User(initialPlan == "" ? "" : null, initialPlan == "" ? null : initialPlan));
      var held = known == null ? "plan=uni" : "plan=uni,userkey=ling";
      var changes = known == null && initialPlan == "fwend";
      if (changes) Assert.That(await Read(provider, null, "fwend"), Is.EqualTo("plan=fwend"));
      else Assert.That(await Read(provider, known, "uni"), Is.EqualTo(held));
      Assert.That(await Read(provider, "orm"), Is.EqualTo("x InvalidContext"));
      if (known != null) Assert.That(await Read(provider, null), Is.EqualTo("x InvalidContext"));
      Assert.That(Server.Requests.Select(r => r.Header("x-featurehub")), Is.EqualTo(changes ? new[] {held, "plan=fwend"} : new[] {held}));
      await provider.ShutdownAsync();
    }

    [Test]
    public async Task AProviderCannotStartAsAnotherUserThanItsConfigurations([Values] ConnectionMode mode, [Values("ling", null)] string known)
    {
      var config = Connect(mode);
      await As(config.NewContext(), known).Attr("plan", "uni").Build();
      var held = known == null ? "plan=uni" : "plan=uni,userkey=ling";
      var provider = new FeatureHubProvider(config);
      for (var i = 0; i < 2; i++)
      {
        IsRefused(provider, "orm");
        await Task.Delay(20);
        Assert.That(await Read(provider, "orm"), Is.EqualTo("x InvalidContext"));
        Assert.That(await Read(provider, known, "uni"), Is.EqualTo(held), "it still serves its own user");
        Assert.That((Server.Requests.Length, config.Readyness), Is.EqualTo((1, Readyness.Ready)));
      }

      await provider.InitializeAsync(User(known, "uni"));
      Assert.That(await Read(provider, known, "uni"), Is.EqualTo(held));
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
      config.EdgeService.Close();
      ((FeatureHubRepository) config.Repository).MarkEnvironmentStale();
      using (var limit = new System.Threading.CancellationTokenSource(2000))
      {
        var told = (ProviderEventPayload) await provider.GetEventChannel().Reader.ReadAsync(limit.Token);
        Assert.That(told.Type, Is.EqualTo(ProviderEventTypes.ProviderStale), "it has started as usual");
      }

      await provider.ShutdownAsync();
    }

    [Test]
    public async Task FeaturesHeldAreNotTakenForAnInitialContextThatDiffers([Values] ConnectionMode mode)
    {
      var config = Connect(mode);
      await config.NewContext().UserKey("ling").Attr("plan", "free").Build();
      Server.Handler = r => r.Hold();
      var provider = new FeatureHubProvider(config, new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(200)});
      Assert.ThrowsAsync<OpenFeature.Error.GeneralException>(() => provider.InitializeAsync(User("ling", "paid")));
      Assert.That(await Read(provider, "ling", "paid"), Is.EqualTo("x ProviderNotReady"));
      Assert.That(config.Readyness, Is.Not.EqualTo(Readyness.Ready));
      await provider.ShutdownAsync();
    }

    // already-running
    [Test]
    public async Task InitialisingARunningProviderChangesNothing([Values] ConnectionMode mode, [Values("ling", null)] string initial,
      [Values] bool late)
    {
      var config = Connect(mode);
      var answer = Server.Handler;
      var up = new TaskCompletionSource<bool>();
      if (!late) up.SetResult(true);
      Server.Handler = async r =>
      {
        await up.Task;
        await answer(r);
      };
      var options = new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(late ? 100 : 5000)};
      var provider = new FeatureHubProvider(config, options);
      if (late)
      {
        Assert.ThrowsAsync<OpenFeature.Error.GeneralException>(() => provider.InitializeAsync(User(initial)));
        options.WaitForReady = TimeSpan.FromSeconds(5); // the next is meant to succeed
        up.SetResult(true);
        await Eventually(() => config.Readyness == Readyness.Ready);
      }
      else
      {
        await provider.InitializeAsync(User(initial));
      }

      var connection = config.EdgeService;
      await provider.InitializeAsync(User(null));
      await provider.InitializeAsync(User("", "fwend"));
      if (initial != null) IsRefused(provider, "orm");
      await Task.Delay(20);
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
      Assert.That(config.EdgeService, Is.SameAs(connection));

      Assert.That(await Read(provider, "ling"), Is.EqualTo("userkey=ling"));
      await provider.InitializeAsync(User(null));
      IsRefused(provider, "orm");
      Assert.That(await Read(provider, "orm"), Is.EqualTo("x InvalidContext"));
      Assert.That(await Read(provider, null), Is.EqualTo("x InvalidContext"));
      Assert.That(await Read(provider, "ling"), Is.EqualTo("userkey=ling"));
      Assert.That(Server.Requests.Length, Is.EqualTo(initial == null ? 2 : 1));
      await provider.ShutdownAsync();
    }

    // already-running: a needless poll is only seen once the interval has passed
    [Test]
    public async Task ARunningProvidersOwnUserCanInitialiseItAgain([Values] ConnectionMode mode, [Values] bool late,
      [Values("", "closed", "replaced", "stale", "changed plan")] string since, [Values] bool clientEvaluated)
    {
      var interval = TimeSpan.FromMilliseconds(200);
      var config = Connect(mode, clientEvaluated ? ClientKey : ServerKey);
      if (mode == ConnectionMode.PassivePolling) config.UsePassivePolling(interval);
      var answer = Server.Handler;
      var up = new TaskCompletionSource<bool>();
      if (!late) up.SetResult(true);
      Server.Handler = async r =>
      {
        await up.Task;
        await answer(r);
      };
      var options = new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(late ? 100 : 5000)};
      var provider = new FeatureHubProvider(config, options);
      if (late)
      {
        Assert.ThrowsAsync<OpenFeature.Error.GeneralException>(() => provider.InitializeAsync(User("ling", "free")));
        options.WaitForReady = TimeSpan.FromSeconds(5);
        up.SetResult(true);
        await Eventually(() => config.Readyness == Readyness.Ready);
        await Task.Delay(50); // for the provider to have seen it
      }
      else
      {
        await provider.InitializeAsync(User("ling", "free"));
      }

      if (since == "closed") config.EdgeService.Close();
      if (since == "replaced") config.EdgeService = null;
      if (since == "stale") ((FeatureHubRepository) config.Repository).MarkEnvironmentStale();
      if (since == "changed plan")
      {
        Server.Handler = r => r.Answer(503);
        options.WaitForReady = TimeSpan.FromMilliseconds(100);
        await Read(provider, "ling", "uni");
        options.WaitForReady = TimeSpan.FromSeconds(5);
        Server.Handler = answer;
        if (mode == ConnectionMode.Streaming) config.EdgeService.Close(); // or it reconnects by itself
      }

      await Task.Delay(interval + TimeSpan.FromMilliseconds(50));
      var before = Server.Requests.Length;
      await provider.InitializeAsync(User(null));
      await provider.InitializeAsync(User("ling", "free"));
      await provider.InitializeAsync(User("ling", "paid"));
      if (!clientEvaluated) IsRefused(provider, "orm");
      await Task.Delay(50);
      Assert.That(Server.Requests.Length, Is.EqualTo(before));

      if (since == "" && !clientEvaluated)
      {
        Assert.That(await Read(provider, "ling", "paid"), Is.EqualTo("plan=paid,userkey=ling"));
        await Task.Delay(50);
        Assert.That(Server.Requests.Length, Is.EqualTo(before + 1), "the read asked for it, once");
      }

      await provider.ShutdownAsync();
    }

    // another-user-after-restart
    [Test]
    public async Task AnotherUserIsRefusedAfterARestart([Values] ConnectionMode mode, [Values] bool setToNull, [Values] bool newContext)
    {
      var config = Connect(mode);
      var context = await config.NewContext().UserKey("ling").Attr("plan", "uni").Build();
      IClientContext Other() => newContext ? config.NewContext() : context;
      async Task OthersAreRefused(string held)
      {
        var before = Server.Requests.Length;
        foreach (var other in new[] {"orm", null, ""}) IsRefused(() => As(Other(), other).Build());
        IsRefused(() => config.EdgeService.ContextChange("userkey=orm"));
        IsRefused(() => config.EdgeService.ContextChange(""));
        await Task.Delay(20);
        Assert.That((Server.Requests.Length, config.Repository["pastry"].StringValue), Is.EqualTo((before, held)));
      }

      config.EdgeService.Close();
      await OthersAreRefused("plan=uni,userkey=ling");

      if (setToNull) config.EdgeService = null;
      else if (mode == ConnectionMode.PassivePolling) config.UseActivePolling(TimeSpan.FromMinutes(1));
      else config.UsePassivePolling(TimeSpan.FromMinutes(1));
      foreach (var other in new[] {"orm", null}) IsRefused(() => As(Other(), other).Build());
      Assert.That(Server.Requests.Length, Is.EqualTo(1), "it has not been started again");

      await context.Attr("plan", "fwend").Build();
      Assert.That(context["pastry"].StringValue, Is.EqualTo("plan=fwend,userkey=ling"));
      await OthersAreRefused("plan=fwend,userkey=ling");

      await config.Close();
      await OthersAreRefused("plan=fwend,userkey=ling");
      await context.Attr("plan", "uni").Build();

      var another = await Connect(mode).NewContext().UserKey("orm").Build();
      Assert.That(another["pastry"].StringValue, Is.EqualTo("userkey=orm"));
    }

    // a provider cannot be started again, but its configuration can be given to another
    [Test]
    public async Task AnotherUserIsRefusedByTheNextProvider([Values] ConnectionMode mode, [Values("ling", "orm", null)] string initial,
      [Values] bool restarts)
    {
      var config = Connect(mode);
      var options = new FeatureHubProviderOptions {CloseConfigOnShutdown = false};
      var provider = new FeatureHubProvider(config, options);
      await provider.InitializeAsync(User("ling"));
      Assert.That(await Read(provider, "ling"), Is.EqualTo("userkey=ling"));
      await provider.ShutdownAsync();
      if (restarts) config.EdgeService = null;

      provider = new FeatureHubProvider(config, options);
      if (initial == "orm") IsRefused(provider, initial);
      else await provider.InitializeAsync(User(initial));
      Assert.That(await Read(provider, "orm"), Is.EqualTo("x InvalidContext"));
      Assert.That(await Read(provider, null), Is.EqualTo("x InvalidContext"));
      Assert.That(await Read(provider, "ling"), Is.EqualTo("userkey=ling"));
      Assert.That(await Read(provider, "ling", "fwend"), Is.EqualTo("plan=fwend,userkey=ling"));
      Assert.That(Server.Requests.Select(r => r.Header("x-featurehub")).Distinct(),
        Is.EqualTo(new[] {"userkey=ling", "plan=fwend,userkey=ling"}));
      await provider.ShutdownAsync();
    }

    private static void IsRefused(FeatureHubProvider provider, string user)
    {
      var refused = Assert.CatchAsync<OpenFeature.Error.FeatureProviderException>(() => provider.InitializeAsync(User(user)));
      Assert.That(refused.ErrorType, Is.EqualTo(ErrorType.InvalidContext));
      Assert.That(refused.Message, Does.Contain("create a new one").And.Not.Contain("ling").And.Not.Contain("orm"));
    }

    // one_user_enforced.afterwards.no_user_key, where the features never came
    [Test]
    public async Task InitialisingAgainIsForTheSameUser([Values] ConnectionMode mode, [Values("ling", null)] string initial,
      [Values] bool resolved)
    {
      var config = Connect(mode);
      var answer = Server.Handler;
      Server.Handler = r => r.Hold();
      var options = new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(200)};
      var provider = new FeatureHubProvider(config, options);
      Assert.ThrowsAsync<OpenFeature.Error.GeneralException>(() => provider.InitializeAsync(User(initial)));
      if (resolved) Assert.That(await Read(provider, "ling"), Is.EqualTo("x ProviderNotReady"));
      options.WaitForReady = TimeSpan.FromSeconds(5); // the next is meant to succeed
      Server.Handler = answer;

      var known = initial != null || resolved;
      if (known)
      {
        await Task.Delay(20);
        var before = Server.Requests.Length;
        foreach (var other in new[] {null, "", "orm"}) IsRefused(provider, other);
        await Task.Delay(20);
        Assert.That(Server.Requests.Length, Is.EqualTo(before));
      }

      await provider.InitializeAsync(User("ling", "uni"));
      Assert.That(await Read(provider, "ling", "uni"), Is.EqualTo("plan=uni,userkey=ling"));
      Assert.That(await Read(provider, "orm"), Is.EqualTo("x InvalidContext"));
      await provider.ShutdownAsync();
    }

    [Test]
    public async Task InitialisingAgainWithNoUserKeyIsNobodysYet([Values] ConnectionMode mode)
    {
      var config = Connect(mode);
      var answer = Server.Handler;
      var up = new TaskCompletionSource<bool>();
      Server.Handler = async r =>
      {
        await up.Task;
        await answer(r);
      };
      var options = new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(200)};
      var provider = new FeatureHubProvider(config, options);
      Assert.ThrowsAsync<OpenFeature.Error.GeneralException>(() => provider.InitializeAsync(User(null)));
      options.WaitForReady = TimeSpan.FromSeconds(5); // the next is meant to succeed
      up.SetResult(true);
      await provider.InitializeAsync(User(null));
      Assert.That(await Read(provider, "ling"), Is.EqualTo("userkey=ling"));
      Assert.That(await Read(provider, "orm"), Is.EqualTo("x InvalidContext"));
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
      await provider.ShutdownAsync();
    }

    // it asks at once, though the interval has not passed, or there would be no more requests
    [Test]
    public async Task InitialisingAgainAsksAgainAfterAFailedRequest([Values(0, 60)] int interval, [Values] bool samePlan)
    {
      var config = Connect(ConnectionMode.PassivePolling).UsePassivePolling(TimeSpan.FromSeconds(interval));
      var answer = Server.Handler;
      Server.Handler = r => r.Answer(503);
      var options = new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(300)};
      var provider = new FeatureHubProvider(config, options);
      Assert.ThrowsAsync<OpenFeature.Error.GeneralException>(() => provider.InitializeAsync(User("ling", "uni")));
      options.WaitForReady = TimeSpan.FromSeconds(5); // the next is meant to succeed
      Server.Handler = answer;
      var plan = samePlan ? "uni" : "fwend";
      await provider.InitializeAsync(User("ling", plan));
      Assert.That(await Read(provider, "ling", plan), Is.EqualTo($"plan={plan},userkey=ling"));
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
      await provider.ShutdownAsync();
    }

    // only the provider's own shutdown stops it
    [Test]
    public async Task InitialisingAgainAfterItsConnectionWasClosedIsForTheSameUser([Values] ConnectionMode mode, [Values] bool setToNull)
    {
      var config = Connect(mode);
      var provider = new FeatureHubProvider(config);
      await provider.InitializeAsync(User(null));
      Assert.That(await Read(provider, "ling"), Is.EqualTo("userkey=ling"));
      config.EdgeService.Close();
      if (setToNull) config.EdgeService = null;
      IsRefused(provider, "orm");
      await provider.InitializeAsync(User(null));
      await provider.InitializeAsync(User("ling"));
      await Task.Delay(20);
      Assert.That(Server.Requests.Length, Is.EqualTo(2));
      Assert.That(await Read(provider, "orm"), Is.EqualTo("x InvalidContext"));
      Assert.That(await Read(provider, null), Is.EqualTo("x InvalidContext"));
      Assert.That(await Read(provider, "ling"), Is.EqualTo("userkey=ling"));
      await provider.ShutdownAsync();
    }

    [Test]
    public async Task InitialisingAgainWithAClientEvaluatedKeyIsForAnyone([Values] ConnectionMode mode)
    {
      var config = Connect(mode, ClientKey);
      var answer = Server.Handler;
      var up = new TaskCompletionSource<bool>();
      Server.Handler = async r =>
      {
        await up.Task;
        await answer(r);
      };
      var options = new FeatureHubProviderOptions {WaitForReady = TimeSpan.FromMilliseconds(200)};
      var provider = new FeatureHubProvider(config, options);
      Assert.ThrowsAsync<OpenFeature.Error.GeneralException>(() => provider.InitializeAsync(User("ling")));
      options.WaitForReady = TimeSpan.FromSeconds(5); // the next is meant to succeed
      up.SetResult(true);
      foreach (var user in new[] {"orm", null, "ling"}) await provider.InitializeAsync(User(user));
      Assert.That(await Read(provider, "orm"), Is.EqualTo(""));
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
      await provider.ShutdownAsync();
    }

    [Test]
    public async Task AClientEvaluatedKeyIsForAnyNumberOfUsersAfterARestart([Values] ConnectionMode mode)
    {
      var config = Connect(mode, ClientKey);
      await config.Init();
      async Task AllAreAccepted()
      {
        foreach (var user in new[] {"ling", "orm", null}) await As(config.NewContext(), user).Build();
      }

      await AllAreAccepted();
      config.EdgeService.Close();
      await AllAreAccepted();
      config.EdgeService = null;
      await AllAreAccepted();
      await config.EdgeService.Poll();
      await AllAreAccepted();
    }

    [Test]
    public async Task OnlyOneOfManyUsersAtOnceIsAccepted()
    {
      var config = Connect(ConnectionMode.PassivePolling);
      var builds = Enumerable.Range(0, 20).Select(i => Task.Run(() => config.NewContext().UserKey("ling" + i).Build())).ToArray();
      try
      {
        await Task.WhenAll(builds);
      }
      catch (InvalidContextException)
      {
      }

      Assert.That(builds.Count(b => b.IsFaulted), Is.EqualTo(19));
      Assert.That(Server.Requests.Length, Is.EqualTo(1));
    }
  }
}
