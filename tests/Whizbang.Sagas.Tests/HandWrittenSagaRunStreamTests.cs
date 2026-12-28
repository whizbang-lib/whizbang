// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// A hand-written saga's run stream is a run stream (#2772), as a <c>[Saga]</c>'s is (#2765): registering the service with
/// <c>AddSagaService</c> registers the stream its initiated event opens, with the saga's closed claim, with no other call.
/// The initiated event is the service's own (<c>TInit</c> of <see cref="BaseSagaService{TInit,TItemsDispatched,TItemStarted,TItemCompleted,TItemFailed,TCompleted,TReset,THookStarted,THookCompleted}"/>),
/// so the registration cannot name the wrong one. Several sagas sharing one initiated event share its stream type, and each
/// keeps its own closed claim.
/// </summary>
/// <docs>fundamentals/sagas/whizbang-sagas#registering-a-saga</docs>
/// <docs>fundamentals/sagas/closing-the-books#archived-runs</docs>
/// <code-under-test>src/Whizbang.Sagas/SagaServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/Services/ISagaRunStreamOwner.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class HandWrittenSagaRunStreamTests {
  private static string _runType<TInitiated>() => _name(typeof(TInitiated));

  private static string _name(Type type) => TypeNameFormatter.FormatClrTypeName(type);

  /// <summary>AddSagaService alone registers the run stream of the service's initiated event under the saga's closed claim.</summary>
  [Test]
  public async Task AddSagaService_RegistersTheRunStreamOfTheServicesInitiatedEvent_WithTheSagasClosedClaimAsync() {
    var services = new ServiceCollection();

    services.AddSagaService<OwnRunSaga>(OwnRunSaga.NAME, TimeSpan.FromHours(1));

    var runs = RunStreamDeclarations.All().Where(d => d.StreamType == _runType<OwnInitiatedEvent>()).ToList();
    await Assert.That(runs).IsEquivalentTo([new RunStreamDeclaration(_runType<OwnInitiatedEvent>(), SagaClosedGuard.ClaimKeyPrefix(OwnRunSaga.NAME))])
      .Because("a hand-written saga's run stream is a run stream with no call beyond its registration (#2772)");
    await Assert.That(RunStreamDeclarations.Endings()).Contains(
      new RunEndingEvent(_runType<OwnInitiatedEvent>(), TypeNameFormatter.Format(typeof(ProbeSaga.CompletedEvent))))
      .Because("its completed event shows that a run which finished before closed claims were taken ended (#3355)");
    await Assert.That(RunStreamDeclarations.Events().Where(e => e.StreamType == _runType<OwnInitiatedEvent>()).Select(e => e.EventType)).IsEquivalentTo([
      _name(typeof(ProbeSaga.ItemsDispatchedEvent)), _name(typeof(ProbeSaga.CompletedEvent)),
      _name(typeof(ProbeSaga.HookStartedEvent)), _name(typeof(ProbeSaga.HookCompletedEvent)),
    ]).Because("each of them makes a stream a run of this saga (#3359); an item's events and its reset may be on the item's own stream");
    var runId = (Guid)TrackedGuid.New();
    await Assert.That(SagaClosedGuard.ClaimKeyPrefix(OwnRunSaga.NAME) + runId).IsEqualTo(SagaClosedGuard.ClaimKey(OwnRunSaga.NAME, runId))
      .Because("the prefix followed by a run's id is the very claim the saga takes when the run closes");
  }

  /// <summary>
  /// The lifecycle options a host resolves after AddSagaService make the run stream AutoRestore and carry the closed claim
  /// of every saga sharing its initiated event, and a saga on a derived initiated event has a run stream of its own.
  /// </summary>
  [Test]
  public async Task TheHostsLifecycleOptions_ResolvedAfterAddSagaService_MakeEverySharedRunStreamARunStreamAsync() {
    var services = new ServiceCollection();
    services.AddSagaService<SharedRunSagaA>(SharedRunSagaA.NAME, TimeSpan.FromHours(1));
    services.AddSagaService<SharedRunSagaB>(SharedRunSagaB.NAME, TimeSpan.FromHours(1));
    services.AddSagaService<DerivedRunSaga>(DerivedRunSaga.NAME, TimeSpan.FromHours(1));
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<IOptions<StreamLifecycleOptions>>().Value;

    var shared = options.Types[_runType<SharedInitiatedEvent>()];
    await Assert.That(shared.AppendToArchived).IsEqualTo(AppendToArchivedPolicy.AutoRestore)
      .Because("a run's own events must always land, so its archived stream restores for them with nothing configured");
    await Assert.That(shared.ClosedClaimKeyPrefixes).IsEquivalentTo(
      [SagaClosedGuard.ClaimKeyPrefix(SharedRunSagaA.NAME), SagaClosedGuard.ClaimKeyPrefix(SharedRunSagaB.NAME)],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("two sagas on one initiated event share its stream type, and a run of either is closed by its own saga's claim");
    var derived = options.Types[_runType<DerivedInitiatedEvent>()];
    await Assert.That(derived.AppendToArchived).IsEqualTo(AppendToArchivedPolicy.AutoRestore);
    await Assert.That(derived.ClosedClaimKeyPrefixes).IsEquivalentTo([SagaClosedGuard.ClaimKeyPrefix(DerivedRunSaga.NAME)])
      .Because("a saga on a derived initiated event opens streams of the derived type, which the ledger records apart");
  }

  /// <summary>
  /// A service whose initiated events are of a type derived from its <c>TInit</c> names that type by implementing
  /// <see cref="ISagaRunStreamOwner"/> itself, and the registration follows it.
  /// </summary>
  [Test]
  public async Task AServiceThatReimplementsTheRunStreamOwner_RegistersTheTypeItNamesAsync() {
    var services = new ServiceCollection();

    services.AddSagaService<ReimplementedRunSaga>(ReimplementedRunSaga.NAME, TimeSpan.FromHours(1));

    var prefixes = RunStreamDeclarations.All().Where(d => d.ClosedClaimKeyPrefix == SagaClosedGuard.ClaimKeyPrefix(ReimplementedRunSaga.NAME));
    await Assert.That(prefixes.Select(d => d.StreamType)).IsEquivalentTo([_runType<ReimplementedInitiatedEvent>()])
      .Because("the service opens its runs with the derived event, so that is the stream type the ledger records");
  }

  // ── Initiated events ─────────────────────────────────────────────────

  internal class OwnInitiatedEvent : ISagaInitiatedEvent {
    public string SagaName { get; set; } = "";
    public Guid EntityId { get; set; }
    public IReadOnlyList<string> ItemIdentifiers { get; set; } = [];
    public int TotalItems { get; set; }
    public IReadOnlyList<string>? HookNames { get; set; }
  }

  internal class SharedInitiatedEvent : OwnInitiatedEvent;

  internal sealed class DerivedInitiatedEvent : SharedInitiatedEvent;

  internal sealed class ReimplementedInitiatedEvent : OwnInitiatedEvent;

  // ── Hand-written saga services ───────────────────────────────────────

  internal sealed class OwnRunSaga() : RunStreamProbeSaga<OwnInitiatedEvent>(NAME) {
    public const string NAME = "HandWrittenOwnRun";
  }

  internal sealed class SharedRunSagaA() : RunStreamProbeSaga<SharedInitiatedEvent>(NAME) {
    public const string NAME = "HandWrittenSharedRunA";
  }

  internal sealed class SharedRunSagaB() : RunStreamProbeSaga<SharedInitiatedEvent>(NAME) {
    public const string NAME = "HandWrittenSharedRunB";
  }

  internal sealed class DerivedRunSaga() : RunStreamProbeSaga<DerivedInitiatedEvent>(NAME) {
    public const string NAME = "HandWrittenDerivedRun";
  }

  /// <summary>Built on one initiated event and opening its runs with a type derived from it, which it names itself.</summary>
  internal sealed class ReimplementedRunSaga() : RunStreamProbeSaga<OwnInitiatedEvent>(NAME), ISagaRunStreamOwner {
    public const string NAME = "HandWrittenReimplementedRun";

    static void ISagaRunStreamOwner.RegisterRunStream(string sagaName) => SagaRunStreams.Register<ReimplementedInitiatedEvent>(sagaName);
  }

  /// <summary>A hand-written saga service on <typeparamref name="TInit"/>; only its registration is exercised.</summary>
  internal abstract class RunStreamProbeSaga<TInit>(string sagaName)
    : BaseSagaService<TInit, ProbeSaga.ItemsDispatchedEvent, ProbeSaga.ItemStartedEvent,
                      ProbeSaga.ItemCompletedEvent, ProbeSaga.ItemFailedEvent, ProbeSaga.CompletedEvent,
                      ProbeSaga.ResetEvent, ProbeSaga.HookStartedEvent, ProbeSaga.HookCompletedEvent>(
        sagaName, new ClaimTableEmitter(new ClaimTable(new ManualClock(DateTimeOffset.UnixEpoch))), itemRepository: null, terminalReader: null, new SagaOptions(), NullLogger.Instance)
    where TInit : class, ISagaInitiatedEvent, new() {
    protected override TInit BuildInitiatedEvent(SagaContext ctx, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ItemsDispatchedEvent BuildItemsDispatchedEvent(SagaContext ctx, int totalItems, int successfullyDispatched, int failedToDispatch, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ItemStartedEvent BuildItemStartedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ItemCompletedEvent BuildItemCompletedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ItemFailedEvent BuildItemFailedEvent(SagaContext ctx, string itemIdentifier, string errorMessage, string? errorDetails, string? displayName, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.CompletedEvent BuildCompletedEvent(SagaContext ctx, SagaStatus finalStatus, string? completedByItemIdentifier, int completedItems, int failedItems, int totalItems, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.ResetEvent BuildResetEvent(SagaContext ctx, string itemIdentifier, SagaItemState previousStatus, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.HookStartedEvent BuildHookStartedEvent(SagaContext ctx, string hookName, string? displayName, DateTimeOffset sentAt) => new();
    protected override ProbeSaga.HookCompletedEvent BuildHookCompletedEvent(SagaContext ctx, string hookName, SagaItemState status, string? errorMessage, string? errorDetails, DateTimeOffset sentAt) => new();
  }
}
