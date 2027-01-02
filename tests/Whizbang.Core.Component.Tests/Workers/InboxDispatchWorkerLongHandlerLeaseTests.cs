// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// An inbox row stays leased to this instance while its inline handler runs (#3427). Since #3364 the row is completed
/// after its <see cref="LifecycleStage.PostInboxInline"/> receptors return, so a long handler (a rebuild, a backfill,
/// an erasure) holds the row's lease for as long as it runs. The worker's keeper renews the lease of every row it
/// holds once half of it is spent, as this instance, and moves the dispatch's own deadline with it: across those
/// renewals the row is never handed back, never failed and its handler's token is never canceled, so no other
/// instance is offered it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The renewals are bounded, and that bound is locked here too.</strong> A row is renewed at most
/// <see cref="LeaseHandleOptions.MaxRenewalsPerWork"/> times per dispatch. Past that the keeper stops renewing it and
/// logs that its handler is still running; one lease later the dispatch's deadline cancels the handler's token and the
/// attempt is reported failed, at the moment the stored lease lapses and another instance may claim the row. With the
/// defaults (a 300 second lease, renewed at half, six renewals) a handler has about twenty minutes.
/// </para>
/// <para>
/// Time is a fake clock and each renewal pass is called directly, so nothing waits. What a peer's claim does with an
/// unexpired or a lapsed lease is the store's, covered by the claim and renewal SQL tests.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/InboxDispatchWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/InboxChannelWriter.cs</code-under-test>
/// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
[Category("Workers")]
public sealed class InboxDispatchWorkerLongHandlerLeaseTests {
  private static readonly TimeSpan _halfLease = TimeSpan.FromSeconds(150);
  private static readonly TimeSpan _lease = TimeSpan.FromSeconds(300);

  private sealed record RebuildEverything : IMessage;

  [Test]
  [Timeout(60_000)]
  public async Task AHandlerHeldOpenAcrossRenewalCycles_KeepsItsRowLeasedToThisInstance_AndCompletesItOnceAsync(CancellationToken testToken) {
    const int CYCLES = 6;
    var (h, writer, coordinator, handler) = _harness(maxRenewals: CYCLES);
    var work = InboxDispatchUnitHarness.Work();
    await writer.WriteAsync(work, testToken);

    var dispatch = h.Worker.DispatchQueuedAsync(work, CancellationToken.None);
    await handler.Entered.Task.WaitAsync(testToken);

    for (var cycle = 1; cycle <= CYCLES; cycle++) {
      h.Time.Advance(_halfLease);
      await h.Worker.RenewHeldLeasesOnceAsync(CancellationToken.None);

      await Assert.That(coordinator.Renewals.Count).IsEqualTo(cycle)
        .Because($"cycle {cycle}: the lease is renewed each time half of it is spent, for as long as the handler runs");
      var (instanceId, ids) = coordinator.Renewals.Last();
      await Assert.That(instanceId).IsEqualTo(h.InstanceId).Because("the renewal is this instance's, so only its own hold is extended");
      await Assert.That(ids).IsEquivalentTo([work.MessageId]);
      await Assert.That(writer.IsInFlight(work.MessageId)).IsTrue();
      await Assert.That(handler.Token.IsCancellationRequested).IsFalse()
        .Because("the dispatch's deadline moves with the stored lease, so the handler is not cut off while its lease is held");
    }
    await Assert.That(coordinator.Releases).IsEmpty().Because("a row whose handler is running is never handed back");
    await Assert.That(h.Failures.All).IsEmpty();
    await Assert.That(h.Commits.All).IsEmpty().Because("the row is completed only after its inline handler returns");
    await Assert.That(dispatch.IsCompleted).IsFalse();

    handler.Release.SetResult();
    await dispatch.WaitAsync(testToken);

    await Assert.That(h.Commits.All.Single().InboxCompletion.MessageId).IsEqualTo(work.MessageId);
    await Assert.That(h.Failures.All).IsEmpty();
  }

  [Test]
  [Timeout(60_000)]
  public async Task PastItsRenewals_ARunningHandlersLeaseIsLeftToLapse_AndTheDispatchIsCanceledAndFailedWhenItDoesAsync(CancellationToken testToken) {
    // The documented bound (#3427, item 4): renewal is capped per dispatch. This test fails if the cap is removed or if
    // a handler past it is no longer canceled, so neither can change without a decision.
    var (h, writer, coordinator, handler) = _harness(maxRenewals: 2);
    var work = InboxDispatchUnitHarness.Work(messageType: "Contracts.Maintenance.RebuildEverything, Contracts");
    await writer.WriteAsync(work, testToken);
    var dispatch = h.Worker.DispatchQueuedAsync(work, CancellationToken.None);
    await handler.Entered.Task.WaitAsync(testToken);
    for (var cycle = 1; cycle <= 2; cycle++) {
      h.Time.Advance(_halfLease);
      await h.Worker.RenewHeldLeasesOnceAsync(CancellationToken.None);
    }
    await Assert.That(coordinator.Renewals.Count).IsEqualTo(2);

    h.Time.Advance(_halfLease);
    await h.Worker.RenewHeldLeasesOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.Renewals.Count).IsEqualTo(2).Because("the row has used its renewals and is not renewed again");
    await Assert.That(coordinator.Releases).IsEmpty()
      .Because("its handler ran, so the row is not handed back uncharged; its lease is left to lapse");
    await Assert.That(h.Logs.Any(l => l.Level == LogLevel.Warning
        && l.Message.Contains(work.MessageId.ToString(), StringComparison.Ordinal)
        && l.Message.Contains("still running", StringComparison.Ordinal))).IsTrue();
    await Assert.That(handler.Token.IsCancellationRequested).IsFalse().Because("the last renewal's lease has not run out yet");

    // The last renewal set the stored lease and the dispatch's deadline one lease ahead; half of it is spent.
    h.Time.Advance(_lease);
    await dispatch.WaitAsync(testToken);

    await Assert.That(handler.Token.IsCancellationRequested).IsTrue()
      .Because("the dispatch's deadline is the stored lease's: when another instance may claim the row, this handler is canceled");
    await Assert.That(h.Failures.All.Single().MessageId).IsEqualTo(work.MessageId);
    await Assert.That(h.Commits.All).IsEmpty();
    await Assert.That(writer.IsInFlight(work.MessageId)).IsFalse();
    handler.Release.SetResult();
  }

  // ========================================
  // A receptor declared long-running (#3427, #3433: the inline mode)
  // ========================================

  [Test]
  [Timeout(60_000)]
  public async Task ADeclaredHandlerHeldOpenPastTheDefaultCap_KeepsItsRowLeasedToThisInstance_AndCompletesItOnceAsync(CancellationToken testToken) {
    // The default cap is two renewals; the handler states one hour, which is 24 half-leases.
    var (h, writer, coordinator, handler) = _harness(maxRenewals: 2, declared: [TimeSpan.FromHours(1)]);
    var work = InboxDispatchUnitHarness.Work();
    await writer.WriteAsync(work, testToken);
    var dispatch = h.Worker.DispatchQueuedAsync(work, CancellationToken.None);
    await handler.Entered.Task.WaitAsync(testToken);

    const int CYCLES = 20;
    for (var cycle = 1; cycle <= CYCLES; cycle++) {
      h.Time.Advance(_halfLease);
      await h.Worker.RenewHeldLeasesOnceAsync(CancellationToken.None);

      await Assert.That(coordinator.Renewals.Count).IsEqualTo(cycle)
        .Because($"cycle {cycle}: a declared handler's lease is renewed past the default cap, for as long as it stated");
      await Assert.That(coordinator.Renewals.Last().InstanceId).IsEqualTo(h.InstanceId);
      await Assert.That(writer.IsInFlight(work.MessageId)).IsTrue();
      await Assert.That(handler.Token.IsCancellationRequested).IsFalse();
    }
    await Assert.That(coordinator.Releases).IsEmpty();
    await Assert.That(h.Failures.All).IsEmpty();
    await Assert.That(h.Commits.All).IsEmpty();

    handler.Release.SetResult();
    await dispatch.WaitAsync(testToken);

    await Assert.That(h.Commits.All.Single().InboxCompletion.MessageId).IsEqualTo(work.MessageId);
    await Assert.That(h.Failures.All).IsEmpty();
  }

  [Test]
  [Timeout(60_000)]
  public async Task AtItsStatedMaximum_ADeclaredHandlersTokenIsCanceled_AndTheAttemptFailsAsync(CancellationToken testToken) {
    var (h, writer, coordinator, handler) = _harness(maxRenewals: 2, declared: [TimeSpan.FromMinutes(30)]);
    var work = InboxDispatchUnitHarness.Work();
    await writer.WriteAsync(work, testToken);
    var dispatch = h.Worker.DispatchQueuedAsync(work, CancellationToken.None);
    await handler.Entered.Task.WaitAsync(testToken);

    // 1,799 of the 1,800 seconds: eleven half-leases, then 149 seconds.
    for (var cycle = 1; cycle <= 11; cycle++) {
      h.Time.Advance(_halfLease);
      await h.Worker.RenewHeldLeasesOnceAsync(CancellationToken.None);
    }
    h.Time.Advance(TimeSpan.FromSeconds(149));
    await Assert.That(coordinator.Renewals.Count).IsEqualTo(11);
    await Assert.That(handler.Token.IsCancellationRequested).IsFalse().Because("the stated maximum has not been reached");
    await Assert.That(writer.IsInFlight(work.MessageId)).IsTrue();

    h.Time.Advance(TimeSpan.FromSeconds(1));
    await dispatch.WaitAsync(testToken);

    await Assert.That(handler.Token.IsCancellationRequested).IsTrue()
      .Because("the stated maximum is the handler's limit: at it the token is canceled, as at the default cap");
    await Assert.That(h.Failures.All.Single().MessageId).IsEqualTo(work.MessageId)
      .Because("the attempt is reported failed, so the row is retried after its backoff and dead-lettered at its cap");
    await Assert.That(h.Commits.All).IsEmpty();
    await Assert.That(coordinator.Releases).IsEmpty();
    await Assert.That(writer.IsInFlight(work.MessageId)).IsFalse();
    handler.Release.SetResult();
  }

  /// <summary>
  /// A design choice, locked here (#3427): a stated maximum is the handler's limit in both directions. One shorter
  /// than the default cap is honored, so the handler is canceled at what it stated and not at the cap. A declaration
  /// is the receptor's own statement of how long it may run; it is never read as "at least the default".
  /// </summary>
  [Test]
  [Timeout(60_000)]
  public async Task AStatedMaximumShorterThanTheDefaultCap_IsHonored_TheHandlerIsCanceledAtItAsync(CancellationToken testToken) {
    // The default cap is six renewals of a 300 second lease, about twenty minutes; the handler states ten.
    var (h, writer, coordinator, handler) = _harness(maxRenewals: 6, declared: [TimeSpan.FromMinutes(10)]);
    var work = InboxDispatchUnitHarness.Work();
    await writer.WriteAsync(work, testToken);
    var dispatch = h.Worker.DispatchQueuedAsync(work, CancellationToken.None);
    await handler.Entered.Task.WaitAsync(testToken);

    // 599 of the 600 seconds: three half-leases, then 149 seconds.
    for (var cycle = 1; cycle <= 3; cycle++) {
      h.Time.Advance(_halfLease);
      await h.Worker.RenewHeldLeasesOnceAsync(CancellationToken.None);
    }
    h.Time.Advance(TimeSpan.FromSeconds(149));
    await Assert.That(handler.Token.IsCancellationRequested).IsFalse().Because("the stated maximum has not been reached");

    h.Time.Advance(TimeSpan.FromSeconds(1));
    await dispatch.WaitAsync(testToken);

    await Assert.That(handler.Token.IsCancellationRequested).IsTrue()
      .Because("ten minutes were stated, so the handler is canceled at ten minutes, well inside the default cap's twenty");
    await Assert.That(coordinator.Renewals.Count).IsLessThan(6).Because("the default cap's renewals are not what bounds a declared handler");
    await Assert.That(h.Failures.All.Single().MessageId).IsEqualTo(work.MessageId)
      .Because("the attempt is reported failed, so the row is retried after its backoff");
    await Assert.That(h.Commits.All).IsEmpty();
    await Assert.That(writer.IsInFlight(work.MessageId)).IsFalse();
    handler.Release.SetResult();
  }

  [Test]
  [Timeout(60_000)]
  public async Task WithSeveralDeclarationsInOneDispatch_TheLargestMaximumGovernsAsync(CancellationToken testToken) {
    // Two stages of the one dispatch each allow a maximum; the smaller, given second, shortens nothing.
    var (h, writer, coordinator, handler) = _harness(maxRenewals: 2, declared: [TimeSpan.FromHours(1), TimeSpan.FromMinutes(10)]);
    var work = InboxDispatchUnitHarness.Work();
    await writer.WriteAsync(work, testToken);
    var dispatch = h.Worker.DispatchQueuedAsync(work, CancellationToken.None);
    await handler.Entered.Task.WaitAsync(testToken);

    // Twenty minutes: past the smaller maximum and past the default cap.
    for (var cycle = 1; cycle <= 8; cycle++) {
      h.Time.Advance(_halfLease);
      await h.Worker.RenewHeldLeasesOnceAsync(CancellationToken.None);
    }

    await Assert.That(coordinator.Renewals.Count).IsEqualTo(8);
    await Assert.That(handler.Token.IsCancellationRequested).IsFalse();
    handler.Release.SetResult();
    await dispatch.WaitAsync(testToken);
    await Assert.That(h.Commits.All.Single().InboxCompletion.MessageId).IsEqualTo(work.MessageId);
  }

  [Test]
  [Timeout(60_000)]
  public async Task AReceptorRegisteredAsLongRunning_RunThroughTheInvoker_OutlivesTheDefaultCap_AndIsCanceledAtItsMaximumAsync(CancellationToken testToken) {
    // The whole path, with the real invoker: the registry entry's declaration reaches the dispatch's lease with no
    // lookup of its own. The default cap is two renewals (ten minutes); the receptor states 25 minutes.
    var time = new FakeTimeProvider(InboxDispatchUnitHarness.Start);
    var writer = new InboxChannelWriter(time);
    var coordinator = new LeaseCoordinator();
    var registry = new DeclaredRegistry(TimeSpan.FromMinutes(25));
    var services = new ServiceCollection()
      .AddSingleton<IWorkCoordinator>(coordinator)
      .AddScoped<IReceptorInvoker>(sp => new ReceptorInvoker(registry, sp));
    var h = new InboxDispatchUnitHarness(inbox: writer, services: services, leaseRegistry: new LeaseRegistry(),
      leaseHandleOptions: new LeaseHandleOptions { MaxRenewalsPerWork = 2 }, time: time, deserializer: new FixedDeserializer());
    var work = InboxDispatchUnitHarness.Work();
    await writer.WriteAsync(work, testToken);
    var dispatch = h.Worker.DispatchQueuedAsync(work, CancellationToken.None);
    await registry.Entered.Task.WaitAsync(testToken);

    // 1,350 seconds: nine half leases, far past the default cap's two renewals.
    for (var cycle = 1; cycle <= 9; cycle++) {
      h.Time.Advance(_halfLease);
      await h.Worker.RenewHeldLeasesOnceAsync(CancellationToken.None);
      await Assert.That(coordinator.Renewals.Count).IsEqualTo(cycle);
      await Assert.That(registry.Token.IsCancellationRequested).IsFalse();
    }
    await Assert.That(h.Failures.All).IsEmpty();

    // The stated maximum is 1,500 seconds.
    h.Time.Advance(TimeSpan.FromSeconds(149));
    await Assert.That(registry.Token.IsCancellationRequested).IsFalse();
    h.Time.Advance(TimeSpan.FromSeconds(1));
    await dispatch.WaitAsync(testToken);

    await Assert.That(registry.Token.IsCancellationRequested).IsTrue();
    await Assert.That(h.Failures.All.Single().MessageId).IsEqualTo(work.MessageId);
    await Assert.That(h.Commits.All).IsEmpty();
  }

  [Test]
  [Timeout(60_000)]
  public async Task WithoutALeaseRegistry_ADeclarationChangesNothingAsync(CancellationToken testToken) {
    // No registry means no keeper moves a dispatch's deadline at all: the declaration has nothing to extend.
    var (h, writer, _, handler) = _harness(maxRenewals: 2, declared: [TimeSpan.FromHours(1)], withLeaseRegistry: false);
    var work = InboxDispatchUnitHarness.Work();
    await writer.WriteAsync(work, testToken);
    var dispatch = h.Worker.DispatchQueuedAsync(work, CancellationToken.None);
    await handler.Entered.Task.WaitAsync(testToken);

    h.Time.Advance(TimeSpan.FromSeconds(270));
    await dispatch.WaitAsync(testToken);

    await Assert.That(handler.Token.IsCancellationRequested).IsTrue();
    await Assert.That(h.Failures.All.Single().MessageId).IsEqualTo(work.MessageId);
    handler.Release.SetResult();
  }

  [Test]
  public async Task AnAllowanceForARowThatIsNotBeingDispatched_IsIgnoredAsync() {
    var (h, writer, _, _) = _harness(maxRenewals: 2);
    var notDispatching = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New();

    ((IInlineRunBudget)h.Worker).Allow(notDispatching, TimeSpan.FromHours(1));

    await Assert.That(writer.IsInFlight(notDispatching)).IsFalse();
  }

  [Test]
  [Arguments(1800, 300, 12)]
  [Arguments(7200, 300, 48)]
  [Arguments(1, 300, 1)]
  [Arguments(151, 300, 2)]
  [Arguments(600, 0, 1200)]
  public async Task TheRenewalsAStatedMaximumNeeds_AreOnePerHalfLease_RoundedUpAsync(int maxSeconds, int leaseSeconds, int expected) {
    // The first renewal can fall the moment the dispatch starts, so N renewals keep the lease for N half-leases at least.
    await Assert.That(InboxDispatchWorker.RenewalsFor(TimeSpan.FromSeconds(maxSeconds), leaseSeconds)).IsEqualTo(expected);
  }

  [Test]
  public async Task TheRenewalsOfAMaximumTooLongToCount_AreTheMostThereAreAsync() {
    await Assert.That(InboxDispatchWorker.RenewalsFor(TimeSpan.MaxValue, 1)).IsEqualTo(int.MaxValue);
  }

  // ========================================
  // Helpers
  // ========================================

  private static (InboxDispatchUnitHarness H, InboxChannelWriter Writer, LeaseCoordinator Coordinator, HeldHandler Handler) _harness(
      int maxRenewals, TimeSpan[]? declared = null, bool withLeaseRegistry = true) {
    var time = new FakeTimeProvider(InboxDispatchUnitHarness.Start);
    var writer = new InboxChannelWriter(time);
    var coordinator = new LeaseCoordinator();
    var handler = new HeldHandler(declared ?? []);
    var services = new ServiceCollection()
      .AddSingleton<IWorkCoordinator>(coordinator)
      .AddScoped<IReceptorInvoker>(_ => handler);
    var h = new InboxDispatchUnitHarness(inbox: writer, services: services, leaseRegistry: withLeaseRegistry ? new LeaseRegistry() : null,
      leaseHandleOptions: new LeaseHandleOptions { MaxRenewalsPerWork = maxRenewals }, time: time,
      deserializer: new FixedDeserializer());
    return (h, writer, coordinator, handler);
  }

  /// <summary>
  /// Stands for a long-running PostInboxInline receptor: entered, then held until released or canceled. With declared
  /// maximums it does what the invoker does for a stage with a receptor declared long-running: it tells the dispatch's
  /// allowance each maximum, in order, before the handler starts.
  /// </summary>
  private sealed class HeldHandler(TimeSpan[] declared) : IReceptorInvoker {
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken Token { get; private set; }

    public async ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage,
        ILifecycleContext? context = null, CancellationToken cancellationToken = default) {
      if (stage != LifecycleStage.PostInboxInline) {
        return;
      }
      foreach (var maximum in declared) {
        var allowance = ((LifecycleExecutionContext)context!).RunAllowance!.Value;
        allowance.Budget.Allow(allowance.WorkId, maximum);
      }
      Token = cancellationToken;
      Entered.SetResult();
      await Release.Task.WaitAsync(cancellationToken);
    }
  }

  /// <summary>A registry with one receptor for the message at PostInboxInline, declared long-running, that holds until canceled.</summary>
  private sealed class DeclaredRegistry(TimeSpan maximum) : IReceptorRegistry {
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken Token { get; private set; }

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) =>
      messageType == typeof(RebuildEverything) && stage == LifecycleStage.PostInboxInline
        ? [new ReceptorInfo(typeof(RebuildEverything), "Maintenance.RebuildEverythingReceptor", async (_, _, _, _, ct) => {
          Token = ct;
          Entered.SetResult();
          // Held until the handler's token is canceled; no clock is involved.
          var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
          await using var registration = ct.Register(() => canceled.TrySetCanceled(ct));
          await canceled.Task;
          return null;
        }) { LongRunning = LongRunningDeclaration.Inline(maximum) }]
        : [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
  }

  private sealed class LeaseCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    public ConcurrentQueue<(Guid InstanceId, Guid[] Ids)> Renewals { get; } = new();
    public ConcurrentQueue<Guid[]> Releases { get; } = new();

    public Task<IReadOnlyList<Guid>> RenewHeldLeasesAsync(WorkCategory category, Guid instanceId, IReadOnlyList<Guid> ids,
        int leaseSeconds = 300, CancellationToken cancellationToken = default) {
      Renewals.Enqueue((instanceId, [.. ids]));
      // Every row is still this instance's: none is reported as held elsewhere.
      return Task.FromResult<IReadOnlyList<Guid>>([]);
    }

    public Task<int> ReleaseUnprocessedInboxAsync(Guid instanceId, IReadOnlyList<Guid> messageIds, CancellationToken cancellationToken = default) {
      Releases.Enqueue([.. messageIds]);
      return Task.FromResult(messageIds.Count);
    }
  }

  private sealed class FixedDeserializer : ILifecycleMessageDeserializer {
    private static readonly RebuildEverything _message = new();
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope, string envelopeTypeName) => _message;
    public object DeserializeFromEnvelope(IMessageEnvelope<JsonElement> envelope) => _message;
    public object DeserializeFromBytes(byte[] jsonBytes, string messageTypeName) => _message;
    public object DeserializeFromJsonElement(JsonElement jsonElement, string messageTypeName) => _message;
  }
}
