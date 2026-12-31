// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Security.Attributes;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #1996: inbox delivery asks the receptor interceptors before it completes the row, and honors the
/// <see cref="DeniedAction"/> each one chose. DropQuiet completes the row (acknowledged, never retried) and only skips the
/// denied receptor; DeadLetter moves the row to the dead-letter store with no retry; Quarantine holds it there under its
/// own reason; Throw fails the attempt so the attempts bound retries it. No receptor runs for a dead-lettered,
/// quarantined or failed message.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
[Category("Security")]
[NotInParallel("WhizbangBackgroundServiceTests")]
public class InboxDispatchWorkerReceptorDenialTests {
  [Test]
  public async Task Dispatch_DropQuiet_CompletesTheRowWithoutRetryAsync() {
    // The invoker's admission check never reports a quiet drop: it is applied per receptor as that receptor would run
    var invoker = new AdmissionInvoker(InterceptorResult.Allowed);
    var h = new Harness(invoker);
    var work = _work();

    await h.Worker.ProcessOneInnerAsync(work, CancellationToken.None);

    await Assert.That(h.Commits.All.Any(c => (c.InboxCompletion.Status & (int)MessageProcessingStatus.EventStored) != 0)).IsTrue()
      .Because("a quietly dropped receptor still acknowledges the message");
    await Assert.That(h.Failures.All).IsEmpty().Because("nothing failed, so nothing is retried");
    await Assert.That(h.DeadLetters.Moves).IsEmpty();
  }

  [Test]
  public async Task Dispatch_DeadLetter_MovesTheRowToTheDeadLetterStoreWithoutRetryAsync() {
    var invoker = new AdmissionInvoker(InterceptorResult.Deny(DeniedAction.DeadLetter, "Missing required permission: orders:approve"));
    var h = new Harness(invoker);
    var work = _work();

    await h.Worker.ProcessOneInnerAsync(work, CancellationToken.None);

    var (sourceTable, sourceId, reason, errorText) = h.DeadLetters.Moves.Single();
    await Assert.That(sourceTable).IsEqualTo(DeadLetterSourceTable.INBOX);
    await Assert.That(sourceId).IsEqualTo(work.MessageId);
    await Assert.That(reason).IsEqualTo(MessageFailureReason.ReceptorDenied);
    await Assert.That(errorText).Contains("orders:approve");
    await Assert.That(h.Failures.All).IsEmpty().Because("a dead-lettered denial never enters the retry loop");
    await Assert.That(h.Commits.All).IsEmpty().Because("the row is moved, never completed");
    await Assert.That(h.Inbox.Released).Contains(work.MessageId);
    await Assert.That(invoker.Invocations).IsEqualTo(0).Because("no receptor runs for a denied message");
  }

  [Test]
  public async Task Dispatch_DenialWithoutAReason_RecordsThatNoneWasGivenAsync() {
    var h = new Harness(new AdmissionInvoker(InterceptorResult.Deny(DeniedAction.DeadLetter)));

    await h.Worker.ProcessOneInnerAsync(_work(), CancellationToken.None);

    await Assert.That(h.DeadLetters.Moves.Single().ErrorText).Contains("no reason given");
  }

  [Test]
  public async Task Dispatch_Quarantine_HoldsTheRowUnderItsOwnReasonAsync() {
    var invoker = new AdmissionInvoker(InterceptorResult.Deny(DeniedAction.Quarantine, "under review"));
    var h = new Harness(invoker);
    var work = _work();

    await h.Worker.ProcessOneInnerAsync(work, CancellationToken.None);

    await Assert.That(h.DeadLetters.Moves.Single().Reason).IsEqualTo(MessageFailureReason.ReceptorQuarantined);
    await Assert.That(h.Failures.All).IsEmpty();
    await Assert.That(h.Commits.All).IsEmpty();
    await Assert.That(invoker.Invocations).IsEqualTo(0);
  }

  [Test]
  public async Task Dispatch_Throw_FailsTheAttemptForTheRetryPolicyAsync() {
    var invoker = new AdmissionInvoker(InterceptorResult.Deny(DeniedAction.Throw, "try later"));
    var h = new Harness(invoker);
    var work = _work();

    await h.Worker.ProcessOneInnerAsync(work, CancellationToken.None);

    var failure = h.Failures.All.Single();
    await Assert.That(failure.MessageId).IsEqualTo(work.MessageId);
    await Assert.That(failure.Error).Contains("try later");
    await Assert.That(h.Commits.All).IsEmpty().Because("a completed row could not be retried");
    await Assert.That(h.DeadLetters.Moves).IsEmpty();
    await Assert.That(invoker.Invocations).IsEqualTo(0);
  }

  [Test]
  public async Task Dispatch_DeadLetter_NoDeadLetterStore_FailsTheRowInsteadOfCompletingItAsync() {
    var invoker = new AdmissionInvoker(InterceptorResult.Deny(DeniedAction.DeadLetter, "denied"));
    var h = new Harness(invoker, NullDeadLetterStore.Instance);
    var work = _work();

    await h.Worker.ProcessOneInnerAsync(work, CancellationToken.None);

    await Assert.That(h.Commits.All).IsEmpty();
    await Assert.That(h.Failures.All.Single().Reason).IsEqualTo(MessageFailureReason.ReceptorDenied)
      .Because("without a store the row keeps its body and the attempts bound ends it");
  }

  [Test]
  public async Task Dispatch_Allowed_RunsTheStagesAndCompletesAsync() {
    var invoker = new AdmissionInvoker(InterceptorResult.Allowed);
    var h = new Harness(invoker);
    var work = _work();

    await h.Worker.ProcessOneInnerAsync(work, CancellationToken.None);

    await Assert.That(invoker.Invocations).IsGreaterThan(0);
    await Assert.That(invoker.AdmissionStages).IsEquivalentTo([
      LifecycleStage.PreInboxInline, LifecycleStage.PreInboxDetached,
      LifecycleStage.PostInboxInline, LifecycleStage.PostInboxDetached]);
    await Assert.That(h.DeadLetters.Moves).IsEmpty();
  }

  /// <summary>
  /// #1390 (D10): a command whose lock resolves to Wait and is held is parked on the lock in place of its completion: its
  /// receptors do not run, nothing is committed, and its claim is released; a free key lets it run.
  /// </summary>
  [Test]
  public async Task Dispatch_AWaitCommandWhoseLockIsHeld_IsParked_AndAFreeOneRunsAsync() {
    var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
    var store = new Whizbang.Core.Locks.InMemoryNamedLockStore(time) { CanPark = true };
    var named = new Whizbang.Core.Locks.NamedLocks(store, new Whizbang.Core.Locks.LockOptions(), time, static () => (Guid)TrackedGuid.New(), () => null,
      new NoLockEvents(), NullLogger<Whizbang.Core.Locks.NamedLocks>.Instance);
    _ = await named.AcquireAsync<InboxWaitLock>("held", (Guid)TrackedGuid.New());
    var heldInvoker = new AdmissionInvoker(InterceptorResult.Allowed);
    var held = new Harness(heldInvoker, namedLocks: named);
    var freeInvoker = new AdmissionInvoker(InterceptorResult.Allowed);
    var free = new Harness(freeInvoker, namedLocks: named);
    var parkedWork = _lockedWork("held");

    await held.Worker.ProcessOneInnerAsync(parkedWork, CancellationToken.None);
    await free.Worker.ProcessOneInnerAsync(_lockedWork("free"), CancellationToken.None);

    await Assert.That(heldInvoker.Invocations).IsEqualTo(0);
    await Assert.That(held.Commits.All).IsEmpty();
    await Assert.That(held.Inbox.Released).Contains(parkedWork.MessageId);
    await Assert.That((await store.WaitersAsync(Whizbang.Core.Locks.LockFilter.All, default)).Single().MessageId).IsEqualTo(parkedWork.MessageId);
    await Assert.That(freeInvoker.Invocations).IsGreaterThan(0);
  }

  private static InboxWork _lockedWork(string key) {
    var messageId = (Guid)TrackedGuid.New();
    return _work() with {
      MessageId = messageId,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(messageId),
        Payload = JsonElement.Parse($$"""{"Key":"{{key}}","OperationId":"{{TrackedGuid.New()}}"}"""),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
      },
      MessageType = TypeNameFormatter.Format(typeof(InboxLockProbeCommand)),
    };
  }

  private sealed class NoLockEvents : Whizbang.Core.Locks.ILockEventSink {
    public ValueTask PublishAsync(Whizbang.Core.Locks.ILockEvent lockEvent, CancellationToken cancellationToken) => ValueTask.CompletedTask;
  }

  /// <summary>The lock tables in memory: records each park.</summary>
  private sealed class ParkingLockStore : Whizbang.Core.Locks.ILockStore {
    public bool Parks { get; set; } = true;
    public ConcurrentQueue<(Guid MessageId, string? LockKey)> Parked { get; } = new();

    public Task<long> AcquireHoldAsync(string lockName, string scopeKey, string lockKey, Whizbang.Core.Locks.LockHolderKind holderKind,
        Guid instanceId, CancellationToken cancellationToken) => Task.FromResult(1L);

    public Task<bool> ReleaseAsync(long token, string reason, string actor, CancellationToken cancellationToken) => Task.FromResult(true);

    public Task<bool> ForceReleaseAsync(long token, string actor, string reason, CancellationToken cancellationToken) => Task.FromResult(true);

    public Task<bool> ParkInboxMessageAsync(Guid messageId, string? lockName, string? lockKey, Whizbang.Core.Locks.LockHolderKind? holdAs,
        Guid instanceId, CancellationToken cancellationToken) {
      Parked.Enqueue((messageId, lockKey));
      return Task.FromResult(Parks);
    }

    public Task<IReadOnlyList<Guid>> RedispatchParkedAsync(int maxRuns, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<Guid>>([]);

    public Task<Whizbang.Core.Locks.ParkedMessages> ParkedAsync(CancellationToken cancellationToken) =>
      Task.FromResult(Whizbang.Core.Locks.ParkedMessages.None);

    public Task<IReadOnlyList<Whizbang.Core.Locks.LockHolding>> ListHoldingsAsync(string? lockName, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<Whizbang.Core.Locks.LockHolding>>([]);
  }

  private static (Whizbang.Core.OperatingMode.OperatingModeLocks Locks, ParkingLockStore Store) _locks() {
    var store = new ParkingLockStore();
    var engine = new Whizbang.Core.OperatingMode.OperatingStateEngine(
      new OptionsMonitorOf(new Whizbang.Core.OperatingMode.OperatingModeOptions()), [], null, null, [], null, null, null, null, null, null);
    return (new Whizbang.Core.OperatingMode.OperatingModeLocks(store, engine, static () => (Guid)TrackedGuid.New(), () => null, new FakeTimeProvider(DateTimeOffset.UnixEpoch),
      NullLogger<Whizbang.Core.OperatingMode.OperatingModeLocks>.Instance, null), store);
  }

  private sealed class OptionsMonitorOf(Whizbang.Core.OperatingMode.OperatingModeOptions value)
      : IOptionsMonitor<Whizbang.Core.OperatingMode.OperatingModeOptions> {
    public Whizbang.Core.OperatingMode.OperatingModeOptions CurrentValue { get; } = value;
    public Whizbang.Core.OperatingMode.OperatingModeOptions Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<Whizbang.Core.OperatingMode.OperatingModeOptions, string?> listener) => null;
  }

  [Test]
  public async Task Dispatch_HeldCapability_ParksTheMessage_WithNoFailureCompletionOrDeadLetterAsync() {
    var (locks, store) = _locks();
    var invoker = new AdmissionInvoker(InterceptorResult.Deny(DeniedAction.Throw, "held") with { HeldCapability = "billing.email" });
    var h = new Harness(invoker, locks: locks);
    var work = _work();

    await h.Worker.ProcessOneInnerAsync(work, CancellationToken.None);

    await Assert.That(store.Parked.Single()).IsEqualTo((work.MessageId, (string?)"billing.email"));
    await Assert.That(h.Failures.All).IsEmpty().Because("a parked message spends no attempt");
    await Assert.That(h.Commits.All).IsEmpty().Because("the park replaces the completion");
    await Assert.That(h.DeadLetters.Moves).IsEmpty().Because("a hold is not a failure");
    await Assert.That(h.Inbox.Released).Contains(work.MessageId);
    await Assert.That(invoker.Invocations).IsEqualTo(0);
    await Assert.That(locks.HasParked(work.StreamId)).IsTrue();
  }

  [Test]
  public async Task Dispatch_AMessageOfAParkedStream_ParksBehindIt_BeforeAnyReceptorIsAskedAsync() {
    var (locks, store) = _locks();
    var invoker = new AdmissionInvoker(InterceptorResult.Allowed);
    var h = new Harness(invoker, locks: locks);
    var first = _work();
    _ = await locks.ParkAsync(first.MessageId, "billing.email", first.StreamId, CancellationToken.None);
    var later = _work() with { StreamId = first.StreamId };

    await h.Worker.ProcessOneInnerAsync(later, CancellationToken.None);

    await Assert.That(store.Parked.Last()).IsEqualTo((later.MessageId, (string?)null));
    await Assert.That(invoker.AdmissionStages).IsEmpty().Because("it parks before any receptor is asked about");
    await Assert.That(h.Commits.All).IsEmpty();
    await Assert.That(h.Failures.All).IsEmpty();
  }

  [Test]
  public async Task Dispatch_AStateOnlyDeliveryOfAParkedStream_IsNotParked_ItRunsNoReceptorAnywayAsync() {
    var (locks, store) = _locks();
    var h = new Harness(new AdmissionInvoker(InterceptorResult.Allowed), locks: locks);
    var first = _work();
    _ = await locks.ParkAsync(first.MessageId, "billing.email", first.StreamId, CancellationToken.None);
    var backfill = _work() with { StreamId = first.StreamId };
    ((MessageEnvelope<JsonElement>)backfill.Envelope).StateOnly = true;

    await h.Worker.ProcessOneInnerAsync(backfill, CancellationToken.None);

    await Assert.That(store.Parked.Select(p => p.MessageId)).DoesNotContain(backfill.MessageId);
    await Assert.That(h.Commits.All).IsNotEmpty().Because("a state-only delivery stores its state as usual");
  }

  [Test]
  public async Task Dispatch_HeldCapability_ThatCannotPark_FailsTheAttemptAsBeforeAsync() {
    var held = InterceptorResult.Deny(DeniedAction.Throw, "held") with { HeldCapability = "billing.email" };

    // No locks registered (no database driver): the attempt fails for the retry policy.
    var withoutLocks = new Harness(new AdmissionInvoker(held));
    await withoutLocks.Worker.ProcessOneInnerAsync(_work(), CancellationToken.None);
    await Assert.That(withoutLocks.Failures.All).Count().IsEqualTo(1);

    // The row was gone when it came to park: the same.
    var (locks, store) = _locks();
    store.Parks = false;
    var refused = new Harness(new AdmissionInvoker(held), locks: locks);
    await refused.Worker.ProcessOneInnerAsync(_work(), CancellationToken.None);
    await Assert.That(refused.Failures.All).Count().IsEqualTo(1);
    await Assert.That(refused.Commits.All).IsEmpty();
  }

  private static InboxWork _work() {
    var messageId = (Guid)TrackedGuid.New();
    return new InboxWork {
      MessageId = messageId,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(messageId),
        Payload = JsonElement.Parse($$"""{"Id":"{{TrackedGuid.New()}}"}"""),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
      },
      MessageType = TypeNameFormatter.Format(typeof(InboxDenialProbeEvent)),
      StreamId = (Guid)TrackedGuid.New(),
      PartitionNumber = 1,
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None,
    };
  }

  /// <summary>An invoker whose admission check answers a fixed result; counts the stages it is asked to run.</summary>
  private sealed class AdmissionInvoker(InterceptorResult admission) : IReceptorInvoker {
    private int _invocations;
    public int Invocations => Volatile.Read(ref _invocations);
    public List<LifecycleStage> AdmissionStages { get; } = [];

    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null,
        CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _invocations);
      return ValueTask.CompletedTask;
    }

    public ValueTask<InterceptorResult> EvaluateAdmissionAsync(IMessageEnvelope envelope, IReadOnlyList<LifecycleStage> stages,
        CancellationToken cancellationToken = default) {
      AdmissionStages.AddRange(stages);
      return new ValueTask<InterceptorResult>(admission);
    }
  }

  internal sealed class Harness {
    public CapturingCommitChannel Commits { get; } = new();
    public CapturingFailureChannel Failures { get; } = new();
    public CapturingDeadLetterStore DeadLetters { get; } = new();
    public ReleasingInboxChannelWriter Inbox { get; } = new();
    public InboxDispatchWorker Worker { get; }

    public Harness(IReceptorInvoker invoker, IDeadLetterStore? deadLetters = null, Whizbang.Core.OperatingMode.OperatingModeLocks? locks = null,
        Whizbang.Core.Locks.NamedLocks? namedLocks = null, LifecycleStageTracker? claims = null) {
      var services = new ServiceCollection();
      services.AddSingleton(invoker);
      if (locks is not null) {
        services.AddSingleton(locks);
      }
      if (namedLocks is not null) {
        services.AddSingleton(namedLocks);
      }
      if (claims is not null) {
        services.AddSingleton(claims);
      }
      var sp = services.BuildServiceProvider();
      Worker = new InboxDispatchWorker(
        scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
        instanceProvider: new FakeInstanceProvider(),
        inboxChannelWriter: Inbox,
        handlerCommitChannel: Commits,
        failureChannel: Failures,
        options: Options.Create(new InboxDispatchWorkerOptions()),
        coordinatorOptions: Options.Create(new WorkCoordinatorOptions()),
        logger: NullLogger<InboxDispatchWorker>.Instance,
        integrityOptions: Options.Create(new StreamIntegrityOptions()),
        lifecycleMessageDeserializer: new JsonLifecycleMessageDeserializer(),
        leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
        leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
        receptorRegistry: new PermissiveReceptorRegistryQuery(),
        discardPolicy: new MessageDiscardPolicy(new PermissiveReceptorRegistryQuery(), NullLogger<MessageDiscardPolicy>.Instance, new System.Diagnostics.Metrics.Meter("test"), Options.Create(new RoutingOptions()), new EventMarkerResolver(NullMessageTypeCatalog.Instance), global::Microsoft.Extensions.Options.Options.Create(new global::Whizbang.Core.Messaging.RetiredEventTypesOptions()), global::Whizbang.Core.NullMessageTypeCatalog.Instance),
        runtimeReceptorRegistry: NullReceptorRegistry.Instance,
        deadLetterStore: deadLetters ?? DeadLetters,
        generationProvider: new DefaultGenerationProvider(),
        claimOptions: Options.Create(new ClaimWorkerOptions()));
    }
  }

  private sealed class FakeInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "consumer-svc";
    public string HostName => "consumer-host";
    public int ProcessId => 12;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }

  internal sealed class ReleasingInboxChannelWriter : IInboxChannelWriter {
    private readonly Channel<InboxWork> _channel = Channel.CreateUnbounded<InboxWork>();
    public ConcurrentQueue<Guid> Released { get; } = new();
    public ChannelReader<InboxWork> Reader => _channel.Reader;
    public ValueTask WriteAsync(InboxWork work, CancellationToken ct = default) => _channel.Writer.WriteAsync(work, ct);
    public bool TryWrite(InboxWork work) => _channel.Writer.TryWrite(work);
    public bool IsInFlight(Guid messageId) => false;
    public void RemoveInFlight(Guid messageId) => Released.Enqueue(messageId);
    public bool ShouldRenewLease(Guid messageId) => false;
    public void Complete() => _channel.Writer.Complete();
    public event Action? OnNewInboxWorkAvailable;
    public void SignalNewInboxWorkAvailable() => OnNewInboxWorkAvailable?.Invoke();
  }

  internal sealed class CapturingCommitChannel : IInboxHandlerCommitChannel {
    public ConcurrentQueue<HandlerCommitRequest> All { get; } = new();
    public ValueTask EnqueueAsync(HandlerCommitRequest request, CancellationToken cancellationToken = default) {
      All.Enqueue(request);
      return ValueTask.CompletedTask;
    }
  }

  internal sealed class CapturingFailureChannel : IFailureChannel {
    public ConcurrentQueue<MessageFailure> All { get; } = new();
    public ValueTask EnqueueAsync(WorkCategory category, MessageFailure failure, CancellationToken cancellationToken = default) {
      All.Enqueue(failure);
      return ValueTask.CompletedTask;
    }
  }

  internal sealed class CapturingDeadLetterStore : IDeadLetterStore {
    public ConcurrentQueue<(string SourceTable, Guid SourceId, MessageFailureReason Reason, string? ErrorText)> Moves { get; } = new();
    public Task<Guid?> MoveAsync(Guid deadLetterId, string sourceTable, Guid sourceId,
        MessageFailureReason failureReason, string? errorText, Guid instanceId, string generation, CancellationToken ct = default) {
      Moves.Enqueue((sourceTable, sourceId, failureReason, errorText));
      return Task.FromResult<Guid?>(deadLetterId);
    }
  }
}

/// <summary>The inbox message the receptor denial tests deliver (outside the class for source generator discovery).</summary>
public record InboxDenialProbeEvent([property: StreamId] Guid Id) : IEvent;

/// <summary>A lock a queued command waits for (#1390).</summary>
[Whizbang.Core.Locks.LockDefinition("inbox-wait", Order = 1, Scope = Whizbang.Core.Locks.LockScope.Global,
  OnContention = Whizbang.Core.Locks.LockContention.Wait, WaitTimeout = "00:01:00")]
public sealed partial class InboxWaitLock;

/// <summary>An inbox command that takes <see cref="InboxWaitLock"/>.</summary>
[Whizbang.Core.Locks.TakesLock<InboxWaitLock>(Key = nameof(Key), OperationId = nameof(OperationId))]
public record InboxLockProbeCommand(string Key, Guid OperationId) : ICommand;
