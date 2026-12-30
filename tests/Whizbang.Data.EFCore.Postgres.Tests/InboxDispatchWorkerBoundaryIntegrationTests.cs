// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Testing.Workers;

#pragma warning disable CA1707 // Test method names use underscores by convention.

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The definitive ambient-absent BOUNDARY proof for the cascade-context-carry fix: drives the REAL
/// <see cref="InboxDispatchWorker"/> against real PostgreSQL. An inbox message arrives carrying identity
/// (CorrelationId + CausationId + tenant/user scope) ONLY on its envelope hop — the worker's poll-loop
/// context has NO ambient AsyncLocal, exactly as in production. The worker establishes context from the hop
/// (<c>SecurityContextHelper.TryEstablishFullContextWithTimeoutAsync</c>) and fires the inbound event's
/// receptor, which <c>PublishAsync</c>-es a child. The child's PERSISTED outbox hop must inherit co + ca +
/// scope from the carried hop — proving the capture-and-carry design survives the boundary the old
/// pull-from-ambient design could not cross.
/// </summary>
/// <remarks>
/// <para>
/// Real PG via Testcontainers (L6). Real Dispatcher + ReceptorInvoker + ILifecycleMessageDeserializer +
/// EFCoreWorkCoordinator + message-security establishment. Only the inbox CHANNEL/lease plumbing is faked
/// (feeding <see cref="InboxWork"/> straight onto <see cref="IInboxChannelWriter"/>, as
/// <c>InboxDispatchWorkerLeaseIntegrationTests</c> does) — the dispatch, establishment and outbox write all
/// run on the worker's real execution-context flow, which is where a synthetic harness could not reproduce
/// establishment persistence.
/// </para>
/// <para>
/// RED on 0.832 (outbox hop dropped co/ca); GREEN with #1/#2/#4/#5.
/// The receptor fires at <c>PreInboxInline</c> — inline, BEFORE the worker enqueues the EventStored commit —
/// so awaiting the commit signal deterministically guarantees the child is durable in wh_outbox.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
[Category("Integration")]
[Category("Shard1")]
public class InboxDispatchWorkerBoundaryIntegrationTests : EFCoreTestBase {

  /// <summary>Inbound event consumed by the worker — its hop is the ONLY carrier of identity at the boundary.</summary>
  public record ParentEvent([property: StreamId] Guid Id) : IEvent;

  /// <summary>Child published by the receptor while handling the parent — must inherit the parent hop's identity.</summary>
  public record ChildEvent([property: StreamId] Guid Id) : IEvent;

  /// <summary>
  /// Receptor for the inbound event that PUBLISHES a child — the saga-trigger shape. Pinned to
  /// <c>PreInboxInline</c> so it fires inline (awaited) before the worker enqueues its EventStored commit,
  /// making the child write deterministic. PreInbox is also exempt from the same-service PostInbox skip.
  /// </summary>
  [FireAt(LifecycleStage.PreInboxInline)]
  public sealed class ChildEmittingReceptor(IDispatcher dispatcher) : IReceptor<ParentEvent> {
    public async ValueTask HandleAsync(ParentEvent message, CancellationToken cancellationToken = default) {
      await dispatcher.PublishAsync(new ChildEvent(message.Id));
    }
  }

  /// <summary>Inbound event for the DETACHED-stage variant — the exact production saga-trigger shape.</summary>
  public record DetachedParentEvent([property: StreamId] Guid Id) : IEvent;

  /// <summary>Child published by the detached receptor — must inherit the parent hop's identity.</summary>
  public record DetachedChildEvent([property: StreamId] Guid Id) : IEvent;

  /// <summary>
  /// Detached-stage receptor: attributed <c>[FireAt(PostInboxDetached)]</c>, so on the inbox path it is started
  /// fire-and-forget on a fresh task, after the row's handling, and never decides the row's completion. A receptor
  /// with no <c>[FireAt]</c> once ran here too; it now handles the message inline, before the completion (#3427), so
  /// the attribute is what keeps this fixture on the detached hop these tests are about. Signals a TCS after
  /// publishing so the test can await the fire-and-forget completion deterministically.
  /// </summary>
  [FireAt(LifecycleStage.PostInboxDetached)]
  public sealed class DetachedChildEmittingReceptor(IDispatcher dispatcher) : IReceptor<DetachedParentEvent> {
    public static TaskCompletionSource Done { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async ValueTask HandleAsync(DetachedParentEvent message, CancellationToken cancellationToken = default) {
      try {
        await dispatcher.PublishAsync(new DetachedChildEvent(message.Id));
      } finally {
        Done.TrySetResult();
      }
    }
  }

  /// <summary>Inbound event for the COLLECTIVE variant (#6) — a consumer's overlay-activation saga-trigger shape.</summary>
  public record CollectiveParentEvent([property: StreamId] Guid Id) : IEvent;

  /// <summary>
  /// A real collective event (produced via ordinary PublishAsync + EventFlags.Collective). Its cohort Scope is
  /// producer-set (the WHERE predicate); its STORE hop's co+ca+scope must be inherited from the carried inbound
  /// hop the same as any event — that's the lineage identity a consumer currently works around with a manual attach.
  /// </summary>
  public sealed record BoundaryCollectiveChildEvent : CollectiveEventBase;

  /// <summary>
  /// Detached-stage receptor (attributed <c>[FireAt(PostInboxDetached)]</c>, see
  /// <see cref="DetachedChildEmittingReceptor"/>) that imperatively PUBLISHES a collective event, as a handler
  /// emitting an overlay-applied collective event does.
  /// </summary>
  [FireAt(LifecycleStage.PostInboxDetached)]
  public sealed class CollectiveEmittingReceptor(IDispatcher dispatcher) : IReceptor<CollectiveParentEvent> {
    public static TaskCompletionSource Done { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async ValueTask HandleAsync(CollectiveParentEvent message, CancellationToken cancellationToken = default) {
      try {
        await dispatcher.PublishAsync(new BoundaryCollectiveChildEvent { Scope = new TenantCollectiveScope("tenant-456") });
      } finally {
        Done.TrySetResult();
      }
    }
  }

  [Test]
  public async Task InboxWorker_Boundary_NoAmbient_ChildInheritsIdentityFromHopAsync() {
    // Arrange — real services over real PG + the real InboxDispatchWorker.
    var (serviceProvider, jsonOptions) = await _createServicesAsync();

    var expectedCorrelation = CorrelationId.New();
    var causation = MessageId.New();
    var streamId = (Guid)TrackedGuid.New();
    var messageId = (Guid)TrackedGuid.New();
    var parent = new ParentEvent(streamId);

    // The inbound envelope: identity + scope ride ONLY the Current hop. The ServiceName is a FOREIGN service
    // (so any same-service skip never applies), mimicking a message transported in from another service.
    var hop = new MessageHop {
      Type = HopType.Current,
      Timestamp = DateTimeOffset.UtcNow,
      ServiceInstance = new ServiceInstanceInfo {
        InstanceId = Guid.CreateVersion7(),
        ServiceName = "upstream-service",
        HostName = "upstream-host",
        ProcessId = 1
      },
      CorrelationId = expectedCorrelation,
      CausationId = causation,
      Scope = ScopeDelta.FromSecurityContext(new SecurityContext { TenantId = "tenant-456", UserId = "user-123" })
    };
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonSerializer.SerializeToElement(parent, jsonOptions),
      Hops = [hop],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox }
    };
    var work = new InboxWork {
      MessageId = messageId,
      Envelope = envelope,
      MessageType = typeof(ParentEvent).AssemblyQualifiedName!,
      StreamId = streamId,
      PartitionNumber = 0,
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    var inbox = new FakeInboxChannelWriter();
    var handlerCommit = new FakeHandlerCommitChannel();
    var failure = new FakeFailureChannel();

    // Boundary invariant: the worker's poll loop never establishes an ambient context. Clear both AsyncLocals
    // so the ONLY identity the worker can carry is what it reads off the inbound hop.
    ScopeContextAccessor.CurrentInitiatingContext = null;
    ScopeContextAccessor.CurrentContext = null;

    var worker = new InboxDispatchWorker(
      scopeFactory: serviceProvider.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: serviceProvider.GetRequiredService<IServiceInstanceProvider>(),
      inboxChannelWriter: inbox,
      handlerCommitChannel: handlerCommit,
      failureChannel: failure,
      options: Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: serviceProvider.GetRequiredService<ILifecycleMessageDeserializer>(),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions { LeaseGraceSeconds = 30, MaxRenewalsPerWork = 6 }),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions { LeaseSeconds = 60 }),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()),
      leaseRegistry: new LeaseRegistry());

    using var cts = new CancellationTokenSource();
    try {
      // Act — start the real worker, feed one inbox message, wait for the (post-PreInbox) commit signal.
      await worker.StartAsync(cts.Token);
      await inbox.WriteAsync(work, cts.Token);
      await handlerCommit.First.Task.WaitAsync(TimeSpan.FromSeconds(30));

      // Assert — the child the receptor published carries identity inherited from the inbound hop.
      await using var dbContext = CreateDbContext();
      var outboxMessages = await dbContext.Outbox.ToListAsync();
      var expectedType = typeof(ChildEvent).AssemblyQualifiedName;
      var child = outboxMessages.FirstOrDefault(m => m.MessageType == expectedType);
      await Assert.That(child).IsNotNull()
        .Because("The receptor's PublishAsync'd child must be durable in the outbox after the inbox worker dispatched the parent.");

      var childEnvelope = new MessageEnvelope<JsonElement> {
        MessageId = child!.MessageData.MessageId,
        Payload = child.MessageData.Payload,
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
        Hops = child.MessageData.Hops
      };
      await Assert.That(childEnvelope.GetCorrelationId()).IsEqualTo(expectedCorrelation)
        .Because("At the worker boundary (no ambient), the child must inherit correlation from the CARRIED inbound hop, not fabricate a fresh root (the production signature).");
      await Assert.That(childEnvelope.GetCausationId().HasValue).IsTrue()
        .Because("Causation must survive the boundary on the carried hop, not be left ca=None.");
      await Assert.That(childEnvelope.GetCurrentScope()?.Scope?.TenantId).IsEqualTo("tenant-456")
        .Because("Tenant scope must survive the boundary on the carried hop, with no manual attach.");
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
      ScopeContextAccessor.CurrentInitiatingContext = null;
      ScopeContextAccessor.CurrentContext = null;
      await serviceProvider.DisposeAsync();
    }
  }

  [Test]
  public async Task InboxWorker_DetachedStage_NoAmbient_ChildInheritsIdentityFromHopAsync() {
    // The detached cell: a receptor attributed to PostInboxDetached fires FIRE-AND-FORGET on a fresh task
    // (ambient absent), then PublishAsync-es a child.
    // Even through that detached hop, the child must inherit co + ca + scope from the carried inbound hop —
    // proving the establish-side fix reaches receptors on the detached-Task.Run path too (not just inline).
    DetachedChildEmittingReceptor.Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var childWritten = new OutboxWriteSignal(typeof(DetachedChildEvent));
    var (serviceProvider, jsonOptions) = await _createServicesAsync(childWritten);

    var expectedCorrelation = CorrelationId.New();
    var streamId = (Guid)TrackedGuid.New();
    var messageId = (Guid)TrackedGuid.New();
    var parent = new DetachedParentEvent(streamId);

    var hop = new MessageHop {
      Type = HopType.Current,
      Timestamp = DateTimeOffset.UtcNow,
      ServiceInstance = new ServiceInstanceInfo {
        InstanceId = Guid.CreateVersion7(),
        ServiceName = "upstream-service",
        HostName = "upstream-host",
        ProcessId = 1
      },
      CorrelationId = expectedCorrelation,
      CausationId = MessageId.New(),
      Scope = ScopeDelta.FromSecurityContext(new SecurityContext { TenantId = "tenant-456", UserId = "user-123" })
    };
    var work = new InboxWork {
      MessageId = messageId,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(messageId),
        Payload = JsonSerializer.SerializeToElement(parent, jsonOptions),
        Hops = [hop],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox }
      },
      MessageType = typeof(DetachedParentEvent).AssemblyQualifiedName!,
      StreamId = streamId,
      PartitionNumber = 0,
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    var inbox = new FakeInboxChannelWriter();
    var handlerCommit = new FakeHandlerCommitChannel();
    var failure = new FakeFailureChannel();

    ScopeContextAccessor.CurrentInitiatingContext = null;
    ScopeContextAccessor.CurrentContext = null;

    var worker = new InboxDispatchWorker(
      scopeFactory: serviceProvider.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: serviceProvider.GetRequiredService<IServiceInstanceProvider>(),
      inboxChannelWriter: inbox,
      handlerCommitChannel: handlerCommit,
      failureChannel: failure,
      options: Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: serviceProvider.GetRequiredService<ILifecycleMessageDeserializer>(),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions { LeaseGraceSeconds = 30, MaxRenewalsPerWork = 6 }),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions { LeaseSeconds = 60 }),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()),
      leaseRegistry: new LeaseRegistry());

    using var cts = new CancellationTokenSource();
    try {
      await worker.StartAsync(cts.Token);
      await inbox.WriteAsync(work, cts.Token);
      // The detached receptor fires fire-and-forget AFTER the commit. Its writes are held until its body returns
      // (#2653), so its own completion signal comes before the child is written: wait for the child's flush itself.
      await DetachedChildEmittingReceptor.Done.Task.WaitAsync(TimeSpan.FromSeconds(30));
      await childWritten.Written.WaitAsync(TimeSpan.FromSeconds(30));

      await using var dbContext = CreateDbContext();
      var outboxMessages = await dbContext.Outbox.ToListAsync();
      var child = outboxMessages.FirstOrDefault(m => m.MessageType == typeof(DetachedChildEvent).AssemblyQualifiedName);
      await Assert.That(child).IsNotNull()
        .Because("The detached receptor's PublishAsync'd child must be durable in the outbox.");

      var childEnvelope = new MessageEnvelope<JsonElement> {
        MessageId = child!.MessageData.MessageId,
        Payload = child.MessageData.Payload,
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
        Hops = child.MessageData.Hops
      };
      await Assert.That(childEnvelope.GetCorrelationId()).IsEqualTo(expectedCorrelation)
        .Because("Through the detached Task.Run hop (ambient absent), the child must inherit correlation from the carried inbound hop, not fabricate a fresh root.");
      await Assert.That(childEnvelope.GetCausationId().HasValue).IsTrue()
        .Because("Causation must survive the detached boundary on the carried hop.");
      await Assert.That(childEnvelope.GetCurrentScope()?.Scope?.TenantId).IsEqualTo("tenant-456")
        .Because("Tenant scope must survive the detached boundary on the carried hop.");
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
      ScopeContextAccessor.CurrentInitiatingContext = null;
      ScopeContextAccessor.CurrentContext = null;
      await serviceProvider.DisposeAsync();
    }
  }

  [Test]
  public async Task InboxWorker_DetachedStage_CollectiveChild_InheritsIdentityFromHopAsync() {
    // #6: a collective event is produced via ORDINARY PublishAsync (+ EventFlags.Collective) — there is no special
    // collective-produce path. Emitted imperatively from a detached saga-trigger receptor at the worker boundary
    // (a consumer's overlay-applied shape), its persisted STORE hop must inherit co+ca+scope from the carried inbound
    // hop, same as any event. Proves #6's produce-side is covered by the #1/#2/#7 carry — so a consumer's manual
    // lineage-scope attach for the collective event is no longer needed.
    CollectiveEmittingReceptor.Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var collectiveWritten = new OutboxWriteSignal(typeof(BoundaryCollectiveChildEvent));
    var (serviceProvider, jsonOptions) = await _createServicesAsync(collectiveWritten);

    var expectedCorrelation = CorrelationId.New();
    var streamId = (Guid)TrackedGuid.New();
    var messageId = (Guid)TrackedGuid.New();
    var parent = new CollectiveParentEvent(streamId);

    var hop = new MessageHop {
      Type = HopType.Current,
      Timestamp = DateTimeOffset.UtcNow,
      ServiceInstance = new ServiceInstanceInfo {
        InstanceId = Guid.CreateVersion7(),
        ServiceName = "upstream-service",
        HostName = "upstream-host",
        ProcessId = 1
      },
      CorrelationId = expectedCorrelation,
      CausationId = MessageId.New(),
      Scope = ScopeDelta.FromSecurityContext(new SecurityContext { TenantId = "tenant-456", UserId = "user-123" })
    };
    var work = new InboxWork {
      MessageId = messageId,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(messageId),
        Payload = JsonSerializer.SerializeToElement(parent, jsonOptions),
        Hops = [hop],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox }
      },
      MessageType = typeof(CollectiveParentEvent).AssemblyQualifiedName!,
      StreamId = streamId,
      PartitionNumber = 0,
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None
    };

    var inbox = new FakeInboxChannelWriter();
    var handlerCommit = new FakeHandlerCommitChannel();
    var failure = new FakeFailureChannel();

    ScopeContextAccessor.CurrentInitiatingContext = null;
    ScopeContextAccessor.CurrentContext = null;

    var worker = new InboxDispatchWorker(
      scopeFactory: serviceProvider.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: serviceProvider.GetRequiredService<IServiceInstanceProvider>(),
      inboxChannelWriter: inbox,
      handlerCommitChannel: handlerCommit,
      failureChannel: failure,
      options: Options.Create(new InboxDispatchWorkerOptions()),
      coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
      logger: NullLogger<InboxDispatchWorker>.Instance,
      integrityOptions: Options.Create(new StreamIntegrityOptions()),
      lifecycleMessageDeserializer: serviceProvider.GetRequiredService<ILifecycleMessageDeserializer>(),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions { LeaseGraceSeconds = 30, MaxRenewalsPerWork = 6 }),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions { LeaseSeconds = 60 }),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      claimOptions: Options.Create(new ClaimWorkerOptions()),
      leaseRegistry: new LeaseRegistry());

    using var cts = new CancellationTokenSource();
    try {
      await worker.StartAsync(cts.Token);
      await inbox.WriteAsync(work, cts.Token);
      await CollectiveEmittingReceptor.Done.Task.WaitAsync(TimeSpan.FromSeconds(30));
      // The receptor's writes are held until its body returns (#2653): wait for the collective event's flush itself
      await collectiveWritten.Written.WaitAsync(TimeSpan.FromSeconds(30));

      await using var dbContext = CreateDbContext();
      var outboxMessages = await dbContext.Outbox.ToListAsync();
      var child = outboxMessages.FirstOrDefault(m => m.MessageType == typeof(BoundaryCollectiveChildEvent).AssemblyQualifiedName);
      await Assert.That(child).IsNotNull()
        .Because("The detached receptor's PublishAsync'd collective event must be durable in the outbox.");

      var childEnvelope = new MessageEnvelope<JsonElement> {
        MessageId = child!.MessageData.MessageId,
        Payload = child.MessageData.Payload,
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
        Hops = child.MessageData.Hops
      };
      await Assert.That(childEnvelope.GetCorrelationId()).IsEqualTo(expectedCorrelation)
        .Because("A collective event emitted at the worker boundary must inherit correlation from the carried hop (the lineage bug a consumer worked around by fabricating fresh).");
      await Assert.That(childEnvelope.GetCausationId().HasValue).IsTrue()
        .Because("Causation must survive onto the collective event's store hop.");
      await Assert.That(childEnvelope.GetCurrentScope()?.Scope?.TenantId).IsEqualTo("tenant-456")
        .Because("The collective event's STORE-hop scope must inherit the tenant from the carried hop — no manual attach — so a consumer can drop its ForCurrentTenant lineage workaround.");
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
      ScopeContextAccessor.CurrentInitiatingContext = null;
      ScopeContextAccessor.CurrentContext = null;
      await serviceProvider.DisposeAsync();
    }
  }

  private async Task<(ServiceProvider Provider, JsonSerializerOptions JsonOptions)> _createServicesAsync(OutboxWriteSignal? outboxWrites = null) {
    await base.SetupAsync();

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddScoped(_ => CreateDbContext());

    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    services.AddSingleton(jsonOptions);
    services.AddSingleton<IEnvelopeSerializer, EnvelopeSerializer>();
    services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));

    services.AddScoped<IWorkCoordinator>(sp =>
      new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
        sp.GetRequiredService<WorkCoordinationDbContext>(), jsonOptions));

    services.AddScoped<IWorkCoordinatorStrategy>(sp => {
      var strategy = new ScopedWorkCoordinatorStrategy(
        coordinator: sp.GetRequiredService<IWorkCoordinator>(),
        instanceProvider: sp.GetRequiredService<IServiceInstanceProvider>(),
        workChannelWriter: null,
        options: new WorkCoordinatorOptions { LeaseSeconds = 30, AbandonStaleInstanceThresholdSeconds = 300, PartitionCount = 4 },
        logger: sp.GetRequiredService<ILogger<ScopedWorkCoordinatorStrategy>>(),
        inboxChannelWriter: new InboxChannelWriter(), detachedWork: new DetachedLifecycleWork());
      return outboxWrites is null ? strategy : new OutboxWriteSignalingStrategy(strategy, outboxWrites);
    });

    services.AddReceptors();
    services.AddWhizbangDispatcher();                  // IDispatcher, IReceptorInvoker
    services.AddWhizbangLifecycleMessageDeserializer(); // JsonLifecycleMessageDeserializer (deserializes the inbox payload)
    services.AddWhizbangMessageSecurity();             // establishment of co/ca/scope from the hop
    services.AddSingleton<IScopeContextAccessor, ScopeContextAccessor>();

    return (services.BuildServiceProvider(), jsonOptions);
  }

  // ============================================================
  // Inbox channel/lease fakes — feed InboxWork + capture the commit signal (real PG for the outbox write).
  // ============================================================

  /// <summary>Completes once a flush has written a message of the watched type to the outbox.</summary>
  private sealed class OutboxWriteSignal(Type watched) {
    private readonly TaskCompletionSource _written = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string WatchedType { get; } = watched.AssemblyQualifiedName!;
    public Task Written => _written.Task;
    public void Signal() => _written.TrySetResult();
  }

  /// <summary>
  /// The real scoped strategy, signaling once a flush that carried a message of the watched type returns: the exact
  /// transition the detached-stage tests assert on, since a receptor's held writes are flushed after its body returns.
  /// </summary>
  private sealed class OutboxWriteSignalingStrategy(ScopedWorkCoordinatorStrategy inner, OutboxWriteSignal signal)
    : IWorkCoordinatorStrategy, IAsyncDisposable {
    private int _watchedQueued;

    public void QueueOutboxMessage(OutboxMessage message) {
      _note(message);
      inner.QueueOutboxMessage(message);
    }

    public Task QueueOutboxMessageAsync(OutboxMessage message, CancellationToken cancellationToken = default) {
      _note(message);
      return ((IWorkCoordinatorStrategy)inner).QueueOutboxMessageAsync(message, cancellationToken);
    }

    public void QueueInboxMessage(InboxMessage message) => inner.QueueInboxMessage(message);
    public void QueueOutboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) => inner.QueueOutboxCompletion(messageId, completedStatus);
    public void QueueInboxCompletion(Guid messageId, MessageProcessingStatus completedStatus) => inner.QueueInboxCompletion(messageId, completedStatus);
    public void QueueOutboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) =>
      inner.QueueOutboxFailure(messageId, completedStatus, errorMessage);
    public void QueueInboxFailure(Guid messageId, MessageProcessingStatus completedStatus, string errorMessage) =>
      inner.QueueInboxFailure(messageId, completedStatus, errorMessage);

    public async Task FlushAsync(WorkBatchOptions flags, CancellationToken ct = default) {
      await inner.FlushAsync(flags, ct);
      _signalIfWritten();
    }

    public async Task<WorkBatch> FlushAndGetBatchAsync(WorkBatchOptions flags, CancellationToken ct = default) {
      var batch = await inner.FlushAndGetBatchAsync(flags, ct);
      _signalIfWritten();
      return batch;
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    private void _note(OutboxMessage message) {
      if (message.MessageType == signal.WatchedType) {
        Interlocked.Exchange(ref _watchedQueued, 1);
      }
    }

    private void _signalIfWritten() {
      if (Interlocked.Exchange(ref _watchedQueued, 0) == 1) {
        signal.Signal();
      }
    }
  }

  private sealed class FakeInboxChannelWriter : IInboxChannelWriter {
    private readonly Channel<InboxWork> _channel = Channel.CreateUnbounded<InboxWork>();
    public ChannelReader<InboxWork> Reader => _channel.Reader;
    public ValueTask WriteAsync(InboxWork work, CancellationToken ct = default) => _channel.Writer.WriteAsync(work, ct);
    public bool TryWrite(InboxWork work) => _channel.Writer.TryWrite(work);
    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) { }
    public bool ShouldRenewLease(Guid messageId) => false;
    public void Complete() => _channel.Writer.Complete();
    public event Action? OnNewInboxWorkAvailable;
    public void SignalNewInboxWorkAvailable() => OnNewInboxWorkAvailable?.Invoke();
  }

  private sealed class FakeHandlerCommitChannel : IInboxHandlerCommitChannel {
    public TaskCompletionSource<HandlerCommitRequest> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
      First.TrySetResult(request);
      return ValueTask.CompletedTask;
    }
  }

  private sealed class FakeFailureChannel : IFailureChannel {
    public ConcurrentBag<MessageFailure> All { get; } = [];
    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      All.Add(failure);
      return ValueTask.CompletedTask;
    }
  }
}
