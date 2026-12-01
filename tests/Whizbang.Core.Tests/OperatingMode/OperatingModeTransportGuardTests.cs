// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

// Expected values are written inline, next to the assertion they belong to.
#pragma warning disable CA1861

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2712: the transport guard. Every publish, send and batch needs relay; every subscribe needs consume; a held one
/// throws and reaches nothing. The registration puts the guard around every transport.
/// </summary>
[Category("OperatingMode")]
public class OperatingModeTransportGuardTests {
  private static readonly TransportDestination _destination = new("topic");

  private static (OperatingModeTransportGuard Guard, RecordingTransport Inner, TestOptionsMonitor Options) _build(string mode = OperatingModes.NORMAL) {
    var options = TestOptionsMonitor.Of(mode);
    var inner = new RecordingTransport();
    return (new OperatingModeTransportGuard(inner, Engines.Build(options)), inner, options);
  }

  [Test]
  public async Task DirectPublishPaths_AllPassTheGuardAsync() {
    // Isolated without a fenced broker: relay and consume are held, and nothing reaches the broker.
    var (guard, inner, _) = _build(OperatingModes.ISOLATED);

    var publish = await Assert.That(async () => await guard.PublishAsync(null!, _destination)).Throws<CapabilityHeldException>();
    await Assert.That(async () => await guard.PublishBatchAsync([], _destination)).Throws<CapabilityHeldException>();
    await Assert.That(async () => await guard.SendAsync<string, string>(null!, _destination)).Throws<CapabilityHeldException>();
    var subscribe = await Assert.That(async () => await guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination, new TransportBatchOptions()))
      .Throws<CapabilityHeldException>();
    await Assert.That(async () => await guard.SubscribeToDeadLetterAsync((_, _) => Task.CompletedTask, _destination))
      .Throws<CapabilityHeldException>();

    await Assert.That(inner.Calls).IsEmpty();
    await Assert.That(publish!.Capability).IsEqualTo(OperatingCapabilities.MESSAGING_RELAY);
    await Assert.That(publish.Outcome).IsEqualTo(CapabilityOutcome.Hold);
    await Assert.That(publish.Message).Contains("Isolated");
    await Assert.That(subscribe!.Capability).IsEqualTo(OperatingCapabilities.MESSAGING_CONSUME);
  }

  [Test]
  public async Task Normal_PassesEveryCallThroughAsync() {
    var (guard, inner, _) = _build();

    await guard.InitializeAsync();
    await guard.PublishAsync(null!, _destination);
    _ = await guard.PublishBatchAsync([], _destination);
    _ = await guard.SendAsync<string, string>(null!, _destination);
    _ = await guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination, new TransportBatchOptions());
    _ = await guard.SubscribeToDeadLetterAsync((_, _) => Task.CompletedTask, _destination);
    guard.SetRecoveryHandler(_ => Task.CompletedTask);

    await Assert.That(inner.Calls).IsEquivalentTo(new[] {
      "init", "publish", "batch", "send", "subscribe", "dead-letter", "recovery",
    }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(guard.IsInitialized).IsTrue();
    await Assert.That(guard.Capabilities).IsEqualTo(TransportCapabilities.PublishSubscribe);
    await Assert.That(guard.MaxMessageSizeBytes).IsEqualTo(1024);
    await Assert.That(await guard.CheckConnectivityAsync()).IsTrue();
  }

  [Test]
  public async Task AHeldCall_SucceedsOnceTheCapabilityReturnsAsync() {
    var (guard, inner, options) = _build(OperatingModes.ISOLATED);
    await Assert.That(async () => await guard.PublishAsync(null!, _destination)).Throws<CapabilityHeldException>();

    options.Set(new OperatingModeOptions());
    await guard.PublishAsync(null!, _destination);

    await Assert.That(inner.Calls).IsEquivalentTo(new[] { "publish" });
  }

  [Test]
  public async Task BeforeResolution_TheGuardResolvesFirst_AndAFailedResolutionHoldsAsync() {
    var inner = new RecordingTransport();
    var resolving = Engines.Build(store: new FakeOperatingStateStore());
    var guard = new OperatingModeTransportGuard(inner, resolving);
    await guard.PublishAsync(null!, _destination);
    await Assert.That(inner.Calls).IsEquivalentTo(new[] { "publish" });

    var failing = Engines.Build(fence: Engines.Fence(new FakeBindingStore { AlwaysFail = new InvalidOperationException("db down") }, null));
    var heldGuard = new OperatingModeTransportGuard(new RecordingTransport(), failing);
    var held = await Assert.That(async () => await heldGuard.PublishAsync(null!, _destination)).Throws<CapabilityHeldException>();
    await Assert.That(held!.Message).Contains("not resolved").And.Contains("db down");
    await Assert.That(held.InnerException).IsNotNull();
  }

  [Test]
  public async Task Dispose_DisposesTheInnerTransport_WhicheverWayItDisposesAsync() {
    var asyncInner = new RecordingTransport();
    await new OperatingModeTransportGuard(asyncInner, Engines.Build()).DisposeAsync();
    var syncInner = new SyncDisposableTransport();
    await new OperatingModeTransportGuard(syncInner, Engines.Build()).DisposeAsync();
    var plain = new PlainTransport();
    var guard = new OperatingModeTransportGuard(plain, Engines.Build());
    await guard.DisposeAsync();
    guard.SetRecoveryHandler(null);

    await Assert.That(asyncInner.Calls).Contains("dispose");
    await Assert.That(syncInner.Disposed).IsTrue();
  }

  [Test]
  public async Task Innermost_UnwrapsEveryDecoratorAsync() {
    var inner = new RecordingTransport();
    var guard = new OperatingModeTransportGuard(new OperatingModeTransportGuard(inner, Engines.Build()), Engines.Build());

    await Assert.That(TransportDecorators.Innermost(guard)).IsSameReferenceAs(inner);
    await Assert.That(TransportDecorators.Innermost(inner)).IsSameReferenceAs(inner);
    await Assert.That(() => TransportDecorators.Innermost(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingModeTransportGuard(null!, Engines.Build())).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingModeTransportGuard(inner, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AddWhizbangTransport_RegistersTheGuardAroundTheFactorysTransportAsync() {
    var inner = new RecordingTransport();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangTransport(_ => inner);
    await using var provider = services.BuildServiceProvider();

    var resolved = provider.GetRequiredService<ITransport>();

    await Assert.That(resolved).IsTypeOf<OperatingModeTransportGuard>();
    await Assert.That(TransportDecorators.Innermost(resolved)).IsSameReferenceAs(inner);
    await Assert.That(() => TransportRegistration.AddWhizbangTransport(null!, _ => inner)).Throws<ArgumentNullException>();
    await Assert.That(() => services.AddWhizbangTransport(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task EnsureMayConnect_RefusesANamespaceProtectedForAnotherEnvironmentAsync() {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:EnvironmentId"] = "staging",
      ["Whizbang:EnvironmentFence:ProtectedNamespaces:0:Namespace"] = "production-bus.example",
      ["Whizbang:EnvironmentFence:ProtectedNamespaces:0:Owner"] = "production",
      ["Whizbang:EnvironmentFence:ProtectedNamespaces:1:Namespace"] = "staging-bus.example",
      ["Whizbang:EnvironmentFence:ProtectedNamespaces:1:Owner"] = "staging",
    }).Build();
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddWhizbangOperatingState();
    await using var provider = services.BuildServiceProvider();

    var refused = await Assert.That(() => TransportRegistration.EnsureMayConnect(provider, "PRODUCTION-bus.example"))
      .Throws<ProtectedNamespaceException>();
    TransportRegistration.EnsureMayConnect(provider, "staging-bus.example");
    TransportRegistration.EnsureMayConnect(provider, null);
    await using var bare = new ServiceCollection().BuildServiceProvider();
    TransportRegistration.EnsureMayConnect(bare, "production-bus.example");

    await Assert.That(refused!.Message).Contains("WHIZ706").And.Contains("staging");
    await Assert.That(() => TransportRegistration.EnsureMayConnect(null!, "x")).Throws<ArgumentNullException>();
    await Assert.That(new ProtectedNamespaceException().Message).Contains("WHIZ706");
    await Assert.That(new ProtectedNamespaceException("m", new InvalidOperationException()).InnerException).IsNotNull();
    await Assert.That(new CapabilityHeldException().Message).Contains("does not allow");
    await Assert.That(new CapabilityHeldException("m").Capability).IsNull();
  }

  private class PlainTransport : ITransport {
    public List<string> Calls { get; } = [];
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public long? MaxMessageSizeBytes => 1024;

    public Task InitializeAsync(CancellationToken cancellationToken = default) {
      Calls.Add("init");
      return Task.CompletedTask;
    }

    public ValueTask<bool> CheckConnectivityAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(true);

    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      Calls.Add("publish");
      return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BulkPublishItemResult>> PublishBatchAsync(
        IReadOnlyList<BulkPublishItem> items, TransportDestination destination, CancellationToken cancellationToken = default) {
      Calls.Add("batch");
      return Task.FromResult<IReadOnlyList<BulkPublishItemResult>>([]);
    }

    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
      Calls.Add("subscribe");
      return Task.FromResult<ISubscription>(null!);
    }

    public Task<ISubscription> SubscribeToDeadLetterAsync(Func<TransportMessage, CancellationToken, Task> handler,
        TransportDestination destination, CancellationToken cancellationToken = default) {
      Calls.Add("dead-letter");
      return Task.FromResult<ISubscription>(null!);
    }

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
        CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull {
      Calls.Add("send");
      return Task.FromResult<IMessageEnvelope>(null!);
    }
  }

  private sealed class RecordingTransport : PlainTransport, ITransportWithRecovery, IAsyncDisposable {
    public void SetRecoveryHandler(Func<CancellationToken, Task>? onRecovered) => Calls.Add("recovery");

    public ValueTask DisposeAsync() {
      Calls.Add("dispose");
      return ValueTask.CompletedTask;
    }
  }

  private sealed class SyncDisposableTransport : PlainTransport, IDisposable {
    public bool Disposed { get; private set; }
    public void Dispose() => Disposed = true;
  }
}
