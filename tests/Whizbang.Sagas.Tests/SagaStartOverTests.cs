// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// A closed run is never revived; starting over is a new run of the same entity, linked to the closed one (#2691,
/// decision 6 of the closing-the-books design). A run that is not closed is refused with
/// <see cref="SagaRunOpenException"/>, so two runs of the same work never overlap.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaRunOpenException.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class SagaStartOverTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

  /// <summary>
  /// Starting a closed run over initiates a new run: a new id, the same entity, its own watchdog, and an initiation
  /// event naming the closed run as its predecessor.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-start-over-never-revive</docs>
  [Test]
  public async Task StartOver_ClosedRun_InitiatesANewRunLinkedToItAsync() {
    var (svc, emitter) = _build();
    var closedRun = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7(), AccountId: Guid.CreateVersion7());
    await svc.InitiateSagaAsync(closedRun, ["a", "b"], null, CancellationToken.None);
    await svc.UpdateItemAsync(closedRun, "a", SagaItemState.Completed, null, CancellationToken.None);
    await svc.FailItemAsync(closedRun, "b", "boom", null, null, CancellationToken.None);
    var published = emitter.Published.Count;

    var next = await svc.StartOverAsync(closedRun, ["b"], ["notify"], "retry the failed item", CancellationToken.None);

    await Assert.That(next.SagaId).IsNotEqualTo(closedRun.SagaId);
    await Assert.That(next.SagaId.Version).IsEqualTo(7).Because("run ids are time-ordered");
    await Assert.That(next.EntityId).IsEqualTo(closedRun.EntityId);
    await Assert.That(next.AccountId).IsEqualTo(closedRun.AccountId);
    var initiated = emitter.Published.Skip(published).OfType<ProbeSaga.InitiatedEvent>().Single();
    await Assert.That(initiated.SagaId).IsEqualTo(next.SagaId);
    await Assert.That(initiated.ItemIdentifiers).IsEquivalentTo(["b"]);
    ISagaInitiatedEvent asContract = initiated;
    await Assert.That(asContract.PredecessorSagaId).IsEqualTo((Guid?)closedRun.SagaId);
    await Assert.That(emitter.Published.Skip(published).OfType<SagaCompletionWatchdogTickEvent>().Single().StreamId)
      .IsEqualTo(next.SagaId).Because("the new run is watched from its own initiation");
    await Assert.That(await svc.GetRunStateAsync(next, CancellationToken.None)).IsEqualTo(SagaRunState.Open);
  }

  /// <summary>
  /// A run that is open, stalled, or final but not yet closed cannot be started over: its books are not final, and a
  /// second run beside it would overlap it.
  /// </summary>
  /// <param name="held">The run's claims, comma-separated.</param>
  /// <param name="expected">The state the refusal reports.</param>
  /// <docs>fundamentals/sagas/closing-the-books#design-start-over-never-revive</docs>
  [Test]
  [Arguments("", SagaRunState.Open)]
  [Arguments("stall", SagaRunState.Stalled)]
  [Arguments("finality", SagaRunState.Final)]
  public async Task StartOver_OpenRun_IsRefusedAsync(string held, SagaRunState expected) {
    var (svc, emitter) = _build();
    var run = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var name in held.Split(',', StringSplitOptions.RemoveEmptyEntries)) {
      var key = name == "stall" ? SagaStallGuard.ClaimKey(svc.Name, run.SagaId) : SagaFinalityGuard.ClaimKey(svc.Name, run.SagaId);
      await emitter.Claims.TryClaimAsync(key, Guid.CreateVersion7(), CancellationToken.None);
    }

    var refused = await Assert.That(() => svc.StartOverAsync(run, ["a"], null, "again", CancellationToken.None))
      .ThrowsExactly<SagaRunOpenException>();

    await Assert.That(refused!.Code).IsEqualTo(SagaRunOpenException.CODE);
    await Assert.That(refused.State).IsEqualTo(expected);
    await Assert.That(refused.SagaId).IsEqualTo(run.SagaId);
    await Assert.That(emitter.Published).IsEmpty();
  }

  /// <summary>The items are required, and so is the reason, which goes in the log beside the link.</summary>
  [Test]
  public async Task StartOver_NoItemsOrBlankReason_ThrowsAsync() {
    var (svc, _) = _build();
    var run = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await Assert.That(() => svc.StartOverAsync(run, null!, null, "again", CancellationToken.None)).ThrowsExactly<ArgumentNullException>();
    await Assert.That(() => svc.StartOverAsync(run, ["a"], null, " ", CancellationToken.None)).ThrowsExactly<ArgumentException>();
    await Assert.That(() => svc.StartOverAsync(run, ["a"], null, "again", new CancellationToken(canceled: true)))
      .ThrowsExactly<OperationCanceledException>();
  }

  /// <summary>
  /// A hand-written service that does not build the linked initiation event still starts the run over; its event
  /// simply records no link.
  /// </summary>
  [Test]
  public async Task StartOver_ServiceThatDoesNotBuildTheLink_StillStartsTheNewRunAsync() {
    var emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(_start)));
    var svc = new ProbeSagaService(emitter, [], new SagaOptions { TimeProvider = emitter.Claims.Clock });
    var run = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await emitter.Claims.TryClaimAsync(SagaClosedGuard.ClaimKey(ProbeSaga.SagaName, run.SagaId), Guid.CreateVersion7(), CancellationToken.None);

    var next = await svc.StartOverAsync(run, ["a"], null, "again", CancellationToken.None);

    var initiated = emitter.Published.OfType<ProbeSaga.InitiatedEvent>().Single();
    await Assert.That(initiated.SagaId).IsEqualTo(next.SagaId);
    await Assert.That(initiated.PredecessorSagaId).IsNull();
  }

  /// <summary>
  /// An initiation event written before start-over existed does not implement the predecessor link, and the contract's
  /// default reads it as a fresh run, so those events need no change.
  /// </summary>
  [Test]
  public async Task PredecessorSagaId_EventThatDoesNotImplementIt_IsNullAsync() {
    ISagaInitiatedEvent legacy = new LegacyInitiatedEvent();

    await Assert.That(legacy.PredecessorSagaId).IsNull()
      .Because("an initiation event that predates start-over names no predecessor");
  }

  private static (ClosingSagaService Service, ClaimTableEmitter Emitter) _build() {
    var clock = new ManualClock(_start);
    var emitter = new ClaimTableEmitter(new ClaimTable(clock));
    var options = new SagaOptions { TimeProvider = clock };
    return (new ClosingSagaService($"StartOver-{Guid.CreateVersion7():N}", emitter, null, (BaseSagaModel?)null, options, null), emitter);
  }

  /// <summary>An initiation event shaped as it was before start-over existed: no predecessor member of its own.</summary>
  private sealed class LegacyInitiatedEvent : ISagaInitiatedEvent {
    public string SagaName => "Legacy";
    public Guid EntityId { get; } = Guid.CreateVersion7();
    public IReadOnlyList<string> ItemIdentifiers => ["a"];
    public int TotalItems => 1;
    public IReadOnlyList<string>? HookNames => null;
  }
}
