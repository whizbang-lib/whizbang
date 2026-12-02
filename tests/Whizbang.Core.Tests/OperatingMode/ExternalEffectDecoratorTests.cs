// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using static Whizbang.Core.OperatingMode.OperatingModes;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>A mail client, as an application's SDK might expose one.</summary>
internal interface IGatedMailClient : IGatedMailClientBase {
  Task SendAsync(string to, CancellationToken cancellationToken);
  Task<int> CountAsync();
  ValueTask PingAsync();
  ValueTask<string> NameAsync(CancellationToken @checked);
  void Log(string line);
  int Add(int a, params int[] more);
  string Region { get; set; }
  string this[int index] { get; }
  event EventHandler? Sent;
}

/// <summary>A base interface: its members are gated too.</summary>
internal interface IGatedMailClientBase {
  Task<bool> VerifyAsync(string domain);
}

/// <summary>A client registered in no test, to show what happens when no decorator was generated.</summary>
internal interface INeverDecoratedClient;

internal sealed class RecordingMailClient : IGatedMailClient {
  public List<string> Calls { get; } = [];
  public string Region { get; set; } = "eu";
  public string this[int index] => "line " + index;
  public event EventHandler? Sent;

  public Task SendAsync(string to, CancellationToken cancellationToken) {
    Calls.Add("send");
    Sent?.Invoke(this, EventArgs.Empty);
    return Task.CompletedTask;
  }

  public Task<int> CountAsync() {
    Calls.Add("count");
    return Task.FromResult(3);
  }

  public ValueTask PingAsync() {
    Calls.Add("ping");
    return ValueTask.CompletedTask;
  }

  public ValueTask<string> NameAsync(CancellationToken @checked) {
    Calls.Add("name");
    return ValueTask.FromResult("smtp");
  }

  public void Log(string line) => Calls.Add("log");

  public int Add(int a, params int[] more) {
    Calls.Add("add");
    return a + more.Sum();
  }

  public Task<bool> VerifyAsync(string domain) {
    Calls.Add("verify");
    return Task.FromResult(true);
  }
}

/// <summary>
/// #2714: AddExternalEffect wraps a registered interface in a decorator the generator writes, so every call goes through
/// the external-effect gate.
/// </summary>
[Category("OperatingMode")]
public class ExternalEffectDecoratorTests {
  private static ServiceProvider _provider(string mode, Action<IServiceCollection> register) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { [OperatingModeOptions.MODE_KEY] = mode }).Build());
    services.AddOperatingCapability("billing.email", c => c.When(ISOLATED, CapabilityOutcome.Suppress));
    register(services);
    services.AddExternalEffect<IGatedMailClient>("billing.email");
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task AddExternalEffect_WrapsEveryMethod_AndSuppressedCallsReturnDefaultsAsync() {
    var inner = new RecordingMailClient();
    // A keyed registration of the same interface is not the one decorated.
    await using var provider = _provider(ISOLATED, s => s.AddSingleton<IGatedMailClient>(inner).AddKeyedSingleton<IGatedMailClient>("other", inner));
    var client = provider.GetRequiredService<IGatedMailClient>();

    await client.SendAsync("a@example.com", CancellationToken.None);
    var count = await client.CountAsync();
    await client.PingAsync();
    var name = await client.NameAsync(CancellationToken.None);
    client.Log("x");
    var sum = client.Add(1, 2, 3);
    var verified = await client.VerifyAsync("example.com");

    await Assert.That(client).IsNotSameReferenceAs(inner);
    await Assert.That(inner.Calls).IsEmpty();
    await Assert.That(count).IsEqualTo(0);
    await Assert.That(name).IsNull();
    await Assert.That(sum).IsEqualTo(0);
    await Assert.That(verified).IsFalse();
    // Properties, indexers and events are not effects: they pass straight through.
    client.Region = "us";
    await Assert.That(inner.Region).IsEqualTo("us");
    await Assert.That(client.Region).IsEqualTo("us");
    await Assert.That(client[2]).IsEqualTo("line 2");
    static void handler(object? sender, EventArgs e) {
      // Never raised: the test only subscribes and unsubscribes it through the decorator.
    }
    client.Sent += handler;
    client.Sent -= handler;
    await Assert.That(provider.GetServices<ExternalEffectRegistration>().Single().ServiceType).IsEqualTo(typeof(IGatedMailClient));
    await Assert.That(provider.GetRequiredKeyedService<IGatedMailClient>("other")).IsSameReferenceAs(inner);
  }

  [Test]
  public async Task AddExternalEffect_InNormal_CallsTheClient_WhateverHowItWasRegisteredAsync() {
    await using var byType = _provider(NORMAL, s => s.AddScoped<IGatedMailClient, RecordingMailClient>());
    await using var scope = byType.CreateAsyncScope();
    var scoped = scope.ServiceProvider.GetRequiredService<IGatedMailClient>();
    await Assert.That(await scoped.CountAsync()).IsEqualTo(3);
    await Assert.That(scope.ServiceProvider.GetRequiredService<IGatedMailClient>()).IsSameReferenceAs(scoped);

    var inner = new RecordingMailClient();
    await using var byFactory = _provider(NORMAL, s => s.AddTransient<IGatedMailClient>(_ => inner));
    var client = byFactory.GetRequiredService<IGatedMailClient>();
    await client.SendAsync("a@example.com", CancellationToken.None);
    await client.PingAsync();
    await Assert.That(await client.NameAsync(CancellationToken.None)).IsEqualTo("smtp");
    client.Log("x");
    await Assert.That(client.Add(1, 2, 3)).IsEqualTo(6);
    await Assert.That(await client.VerifyAsync("example.com")).IsTrue();
    await Assert.That(inner.Calls).IsEquivalentTo(["send", "ping", "name", "log", "add", "verify"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task AddExternalEffect_RefusesAnUnregisteredService_AndAServiceWithNoGeneratedDecoratorAsync() {
    var services = new ServiceCollection();
    await Assert.That(() => services.AddExternalEffect<IGatedMailClient>("billing.email")).Throws<InvalidOperationException>()
      .WithMessageContaining("before AddExternalEffect");
    // Called through a method group, so no call site names the type and no decorator is generated.
    Func<IServiceCollection, string, IServiceCollection> add = ExternalEffectServiceCollectionExtensions.AddExternalEffect<INeverDecoratedClient>;
    await Assert.That(() => add(services, "billing.email")).Throws<InvalidOperationException>().WithMessageContaining("No external-effect decorator");
    await Assert.That(ExternalEffectDecorators.IsRegistered<INeverDecoratedClient>()).IsFalse();
    var gate = ExternalEffectGateTests.Build(CapabilityOutcome.Allow).Gate;
    await Assert.That(() => ExternalEffectDecorators.Create<INeverDecoratedClient>(new NeverDecorated(), gate, "x"))
      .Throws<InvalidOperationException>();
    await Assert.That(() => ExternalEffectDecorators.Create<INeverDecoratedClient>(null!, gate, "x")).Throws<ArgumentNullException>();
    await Assert.That(() => ExternalEffectDecorators.Create<INeverDecoratedClient>(new NeverDecorated(), null!, "x")).Throws<ArgumentNullException>();
    await Assert.That(() => ExternalEffectDecorators.Register<INeverDecoratedClient>(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => ((IServiceCollection)null!).AddExternalEffect<IGatedMailClient>("x")).Throws<ArgumentNullException>();
    await Assert.That(() => services.AddExternalEffect<IGatedMailClient>(" ")).Throws<ArgumentException>();
  }

  private sealed class NeverDecorated : INeverDecoratedClient;

  [Test]
  public async Task Helpers_RefuseMissingArgumentsAsync() {
    await Assert.That(async () => await ExternalEffectDecorators.RunTaskAsync(null!, "c", "t", () => Task.CompletedTask, default)).Throws<ArgumentNullException>();
    await Assert.That(async () => await ExternalEffectDecorators.RunTaskAsync(null!, "c", "t", () => Task.FromResult(1), default)).Throws<ArgumentNullException>();
    await Assert.That(async () => await ExternalEffectDecorators.RunValueTaskAsync(null!, "c", "t", () => ValueTask.CompletedTask, default)).Throws<ArgumentNullException>();
    await Assert.That(async () => await ExternalEffectDecorators.RunValueTaskAsync(null!, "c", "t", () => ValueTask.FromResult(1), default)).Throws<ArgumentNullException>();
    await Assert.That(() => ExternalEffectDecorators.Run(null!, "c", "t", () => { })).Throws<ArgumentNullException>();
    await Assert.That(() => ExternalEffectDecorators.Run(ExternalEffectGateTests.Build(CapabilityOutcome.Allow).Gate, "c", "t", null!)).Throws<ArgumentNullException>();
    await Assert.That(() => ExternalEffectDecorators.Run(null!, "c", "t", () => 1)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AddExternalEffectSubstitute_RegistersASubstituteTheGateRunsAsync() {
    var services = new ServiceCollection();
    services.AddExternalEffectSubstitute("billing.email", (target, _) => Task.FromResult<object?>(target + " handled"));
    await using var provider = services.BuildServiceProvider();

    var substitute = provider.GetServices<IExternalEffectSubstitute>().Single();
    await Assert.That(substitute.Capability).IsEqualTo("billing.email");
    await Assert.That(await substitute.RunAsync("smtp", CancellationToken.None)).IsEqualTo("smtp handled");
    await Assert.That(() => services.AddExternalEffectSubstitute(" ", (_, _) => Task.FromResult<object?>(null))).Throws<ArgumentException>();
    await Assert.That(() => services.AddExternalEffectSubstitute("x", null!)).Throws<ArgumentNullException>();
    await Assert.That(() => ((IServiceCollection)null!).AddExternalEffectSubstitute("x", (_, _) => Task.FromResult<object?>(null)))
      .Throws<ArgumentNullException>();
  }
}
