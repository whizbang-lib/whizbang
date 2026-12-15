// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Unit.Dispatcher.Tests.Generated;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)

namespace Whizbang.Core.Tests.Dispatcher;

/// <summary>
/// Deriving a locally invoked <c>[GenerateStreamId]</c> event's stream from the handling (#2552) costs nothing outside a
/// handling: a void local invoke that generates the event's stream every time (the default, <c>OnlyIfEmpty = false</c>)
/// allocates exactly what the same invoke allocates when it asks the same questions of the event and then generates
/// nothing (<c>OnlyIfEmpty = true</c> on an event that already names its stream). The difference between the two is the
/// stream generation the void path reaches outside a handling, so it must be zero. Counted by the
/// <see cref="Whizbang.Core.Tests.Helpers.ThreadAllocationMeter"/> after its warm-up invokes, as the dispatch policy's
/// allocation tests are, so the only bytes counted are the invokes' own and the two totals are compared exactly. They
/// once differed by a few hundred bytes of one-off work the invokes did not do (#2678); the meter counts on a runtime
/// that never replaces code after the warm-up invokes, so that work is never counted (#2886, #2955).
/// </summary>
/// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/GeneratedStreamAssignments.cs</code-under-test>
[Category("Dispatcher")]
[NotInParallel] // ThreadAllocationMeter counts only in a test that runs alone: no other test's code on this thread
public class DispatcherLocalInvokeGeneratedStreamAllocationTests {
  private const int ITERATIONS = 1_000;

  /// <summary>An event that starts a stream of its own.</summary>
  public class AllocationProbeStreamEvent : IEvent, IHasStreamId {
    /// <inheritdoc />
    [StreamId]
    [GenerateStreamId]
    public Guid StreamId { get; set; }
  }

  /// <summary>The same event, generating only when it names no stream.</summary>
  public class AllocationProbeNamedStreamEvent : IEvent, IHasStreamId {
    /// <inheritdoc />
    [StreamId]
    [GenerateStreamId(OnlyIfEmpty = true)]
    public Guid StreamId { get; set; }
  }

  /// <summary>Handles the stream-starting event synchronously.</summary>
  public class AllocationProbeStreamEventReceptor : IReceptor<AllocationProbeStreamEvent> {
    /// <inheritdoc />
    public ValueTask HandleAsync(AllocationProbeStreamEvent message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
  }

  /// <summary>Handles the event that names its stream synchronously.</summary>
  public class AllocationProbeNamedStreamEventReceptor : IReceptor<AllocationProbeNamedStreamEvent> {
    /// <inheritdoc />
    public ValueTask HandleAsync(AllocationProbeNamedStreamEvent message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
  }

  [Test]
  public async Task LocalInvokeAsync_Void_GenerateStreamIdEvent_OutsideAHandling_GeneratingTheStreamAllocatesNothingAsync() {
    var dispatcher = _createDispatcher();
    var context = MessageContext.New();
    var streamEvent = new AllocationProbeStreamEvent();
    var namedEvent = new AllocationProbeNamedStreamEvent { StreamId = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New() };
    var named = namedEvent.StreamId;

    var skipped = _measure(dispatcher, namedEvent, context);
    var generated = _measure(dispatcher, streamEvent, context);

    await Assert.That(namedEvent.StreamId).IsEqualTo(named)
      .Because("the baseline invokes asked for the policy and the stream and generated nothing");
    await Assert.That(streamEvent.StreamId).IsNotEqualTo(Guid.Empty)
      .Because("the measured invokes generated the event's stream");
    await Assert.That(generated).IsEqualTo(skipped)
      .Because($"outside a handling the stream is the instance's minted one, read back without allocating: the void path pays nothing for it ({ITERATIONS} invokes generating took {generated} bytes, asking only {skipped})");
  }

  [Test]
  public async Task LocalInvokeAsync_Void_DefaultOptions_MessageWithNoTags_TakesZeroAllocationFastPathAsync() {
    await using var defaultProvider = _createDefaultOptionsProvider();
    await using var disabledProvider = _createDefaultOptionsProvider(configure: o => o.EnableTagProcessing = false);
    var fastDispatcher = new ZeroAllocFastPathDispatcher(defaultProvider);
    var defaultDispatcher = defaultProvider.GetRequiredService<IDispatcher>();
    var disabledDispatcher = disabledProvider.GetRequiredService<IDispatcher>();
    var context = MessageContext.New();
    var untaggedEvent = new AllocationProbeNamedStreamEvent { StreamId = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New() };

    var withDefaults = _measure(defaultDispatcher, untaggedEvent, context);
    var withTagsOff = _measure(disabledDispatcher, untaggedEvent, context);
    var fastAsync = _measure(fastDispatcher, new FastPathAsyncProbeCommand(), context);
    var fastSync = _measure(fastDispatcher, new FastPathSyncProbeCommand(), context);

    await Assert.That(withDefaults).IsEqualTo(withTagsOff)
      .Because($"an untagged message with default options must take the same fast path as when tag processing is off ({ITERATIONS} invokes: default={withDefaults} B, tags-off={withTagsOff} B)");
    await Assert.That(fastAsync).IsEqualTo(0L)
      .Because("the async void fast path with default options and an untagged message must allocate zero bytes");
    await Assert.That(fastSync).IsEqualTo(0L)
      .Because("the sync void fast path with default options and an untagged message must allocate zero bytes");
  }

  public sealed record FastPathAsyncProbeCommand;

  public sealed record FastPathSyncProbeCommand;

  private sealed class ZeroAllocFastPathDispatcher(IServiceProvider sp)
      : global::Whizbang.Core.Dispatcher(
        sp,
        new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
        receptorRegistry: sp.GetService<Whizbang.Core.Messaging.IReceptorRegistry>()) {
    private static readonly VoidReceptorInvoker _asyncInvoker = static _ => ValueTask.CompletedTask;
    private static readonly VoidSyncReceptorInvoker _syncInvoker = static _ => { };

    protected override ReceptorInvoker<TResult>? GetReceptorInvoker<TResult>(object message, Type messageType) => null;
    protected override VoidReceptorInvoker? GetVoidReceptorInvoker(object message, Type messageType) =>
      messageType == typeof(FastPathAsyncProbeCommand) ? _asyncInvoker : null;
    protected override VoidSyncReceptorInvoker? GetVoidSyncReceptorInvoker(object message, Type messageType) =>
      messageType == typeof(FastPathSyncProbeCommand) ? _syncInvoker : null;
    protected override ReceptorPublisher<TEvent> GetReceptorPublisher<TEvent>(TEvent eventData, Type eventType) =>
      static _ => Task.CompletedTask;
    protected override Func<object, IMessageEnvelope?, CancellationToken, Task>? GetUntypedReceptorPublisher(Type eventType) => null;
    protected override SyncReceptorInvoker<TResult>? GetSyncReceptorInvoker<TResult>(object message, Type messageType) => null;
    protected override Func<object, ValueTask<object?>>? GetReceptorInvokerAny(object message, Type messageType) => null;
    protected override DispatchModes? GetReceptorDefaultRouting(Type messageType) => null;
    protected override Task CascadeToOutboxAsync(IMessage message, Type messageType, IMessageEnvelope? sourceEnvelope = null, Guid? eventId = null) =>
      Task.CompletedTask;
  }

  /// <summary>Bytes the current thread allocates over <see cref="ITERATIONS"/> void invokes of one instance, after two warm-up invokes.</summary>
  private static long _measure(IDispatcher dispatcher, object message, IMessageContext context) =>
    Whizbang.Core.Tests.Helpers.ThreadAllocationMeter.AllocatedBy(() => _invokeSynchronously(dispatcher, message, context), ITERATIONS);

  private static void _invokeSynchronously(IDispatcher dispatcher, object message, IMessageContext context) {
    var pending = dispatcher.LocalInvokeAsync(message, context);
    if (!pending.IsCompletedSuccessfully) {
      throw new InvalidOperationException("The measured invoke must complete synchronously, on the thread being measured.");
    }
  }

  private static ServiceProvider _createDefaultOptionsProvider(Action<WhizbangCoreOptions>? configure = null) {
    var services = new ServiceCollection();
    services.AddWhizbang(configure);
    services.AddWhizbangMessageSecurity(o => {
      o.ExemptMessageTypes.Add(typeof(AllocationProbeNamedStreamEvent));
      o.ExemptMessageTypes.Add(typeof(FastPathAsyncProbeCommand));
      o.ExemptMessageTypes.Add(typeof(FastPathSyncProbeCommand));
    });
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    var sp = services.BuildServiceProvider();
    sp.GetService<Whizbang.Core.Workers.ISchemaReadyGate>()?.MarkReady();
    return sp;
  }

  private static IDispatcher _createDispatcher() {
    var services = new ServiceCollection();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    return services.BuildServiceProvider().GetRequiredService<IDispatcher>();
  }
}
