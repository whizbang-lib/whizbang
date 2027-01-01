// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Observability;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Observability;
using Whizbang.Sagas.Repositories;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// Cancel is a first-class saga operation (#2692, decisions 3, 4, 11 and 12 of the closing-the-books design): it decides
/// the run's ending under the one finality claim, signals the rollback at once for every saga, refuses new work from
/// that moment, and closes the run once its in-flight items have been quiet for
/// <see cref="SagaOptions.CanceledRunQuietPeriod"/>.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaCanceledEvent.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaCancelResult.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class SagaCancelTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

  /// <summary>
  /// A cancel decides the run's ending and signals the rollback before it returns, with the caller's reason; the books
  /// close only once no item has moved for the quiet period, and a tick that finds recent activity waits again.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-cancel-signals-at-once</docs>
  [Test]
  public async Task Cancel_SignalsRollbackImmediately_AndClosesOnlyAfterTheQuietPeriodAsync() {
    var items = new ActivityItems(_item("a", SagaItemState.Completed), _item("b", SagaItemState.Running), _item("c", SagaItemState.Failed));
    var (svc, emitter, clock) = _build(itemRepository: items);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.InitiateSagaAsync(ctx, ["a", "b", "c", "d"], null, CancellationToken.None);
    var before = emitter.Published.Count;

    var result = await svc.CancelSagaAsync(ctx, "the operator stopped the import", CancellationToken.None);

    await Assert.That(result).IsEqualTo(new SagaCancelResult(SagaCancelStatus.Canceled, SagaStatus.Canceled, IsClosed: false));
    var decided = emitter.Published.Skip(before).ToList();
    var canceled = await Assert.That(decided[0]).IsTypeOf<SagaCanceledEvent>();
    await Assert.That(canceled!.Reason).IsEqualTo("the operator stopped the import");
    await Assert.That(canceled.RequestedAt).IsEqualTo(_start);
    await Assert.That(canceled.StreamId).IsEqualTo(ctx.SagaId);
    var rolledBack = await Assert.That(decided[1]).IsTypeOf<SagaRolledBackEvent>();
    await Assert.That(rolledBack!.FinalStatus).IsEqualTo((SagaStatus?)SagaStatus.Canceled);
    await Assert.That(rolledBack.Reason).IsEqualTo("the operator stopped the import");
    var tick = await Assert.That(decided[2]).IsTypeOf<SagaCompletionWatchdogTickEvent>();
    await Assert.That(emitter.Scheduled[tick!]).IsEqualTo(_start + TimeSpan.FromSeconds(30));
    await Assert.That(decided.OfType<SagaClosedEvent>()).IsEmpty().Because("in-flight items may still be finishing");
    await Assert.That(emitter.Claims.Rows.Single(r => r.Key == SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId)).ClaimedBy)
      .IsEqualTo(SagaFinalityGuard.HolderId(svc.Name, ctx.SagaId, SagaStatus.Canceled));

    // An item moved 20 seconds in: the tick at 30 seconds finds the run not yet quiet and waits a quiet period more.
    items.LastActivity = _start.AddSeconds(20);
    clock.Advance(TimeSpan.FromSeconds(30));
    var early = await svc.TryRecoverViaWatchdogTickAsync(tick!, CancellationToken.None);
    await Assert.That(early).IsEqualTo(WatchdogTickOutcome.ReArmed);
    await Assert.That(emitter.Published.OfType<SagaClosedEvent>()).IsEmpty();
    var next = emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Last();
    await Assert.That(emitter.Scheduled[next]).IsEqualTo(_start.AddSeconds(50))
      .Because("the next look is a quiet period after the last activity");

    clock.Advance(TimeSpan.FromSeconds(20));
    var quiet = await svc.TryRecoverViaWatchdogTickAsync(next, CancellationToken.None);

    await Assert.That(quiet).IsEqualTo(WatchdogTickOutcome.AlreadyComplete);
    var closed = emitter.Published.OfType<SagaClosedEvent>().Single();
    await Assert.That(closed.FinalStatus).IsEqualTo(SagaStatus.Canceled);
    await Assert.That(closed.Outcome).IsEqualTo((SagaOutcome?)SagaOutcome.Rollback)
      .Because("a canceled run is rolled back whether or not its saga declared [SignalsOutcome]");
    await Assert.That((closed.TotalItems, closed.CompletedItems, closed.FailedItems, closed.NotStartedItems)).IsEqualTo((4, 1, 1, 2))
      .Because("an item still running had its terminal update refused, so it counts as not started, as does one with no row");
    await Assert.That(emitter.Published.OfType<SagaRolledBackEvent>().Count()).IsEqualTo(1);
  }

  /// <summary>A repeated cancel finds the claim held by a cancel and changes nothing.</summary>
  [Test]
  public async Task Cancel_Repeated_IsAlreadyCanceledAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.CancelSagaAsync(ctx, "first", CancellationToken.None);
    var published = emitter.Published.Count;

    var again = await svc.CancelSagaAsync(ctx, "second", CancellationToken.None);

    await Assert.That(again).IsEqualTo(new SagaCancelResult(SagaCancelStatus.AlreadyCanceled, SagaStatus.Canceled, IsClosed: false));
    await Assert.That(emitter.Published.Count).IsEqualTo(published);
  }

  /// <summary>A run that committed first cannot be canceled: the cancel reports the ending that won, and publishes nothing.</summary>
  [Test]
  public async Task Cancel_CommittedRun_IsAlreadyFinalAsync() {
    var (svc, emitter, _) = _build();
    SagaOutcomeRegistry.Register(svc.Name, SagaOutcomePolicy.Default);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);
    var published = emitter.Published.Count;

    var result = await svc.CancelSagaAsync(ctx, "too late", CancellationToken.None);

    await Assert.That(result).IsEqualTo(new SagaCancelResult(SagaCancelStatus.AlreadyFinal, SagaStatus.Completed, IsClosed: true));
    await Assert.That(emitter.Published.Count).IsEqualTo(published);
    await Assert.That(emitter.Published.OfType<SagaRolledBackEvent>()).IsEmpty();
  }

  /// <summary>
  /// A run final but not closed, or closed after its finality claim was pruned, still reports how it stands: the
  /// winner's ending when its holder can be read, none when it cannot, and closure when the closed claim is held.
  /// </summary>
  /// <param name="holder">The finality claim's holder: failed, canceled, unknown or none.</param>
  /// <param name="closed">Whether the closed claim is held.</param>
  /// <param name="expectedStatus">The ending reported.</param>
  /// <param name="expectedClosed">Whether the run is reported closed.</param>
  [Test]
  [Arguments("failed", false, SagaStatus.Failed, false)]
  [Arguments("unknown", false, null, false)]
  [Arguments("none", true, null, true)]
  [Arguments("canceled", true, SagaStatus.Canceled, true)]
  public async Task Cancel_FinalOrClosedRun_ReportsHowItStandsAndPublishesNothingAsync(
      string holder, bool closed, SagaStatus? expectedStatus, bool expectedClosed) {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    var finalityKey = SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId);
    switch (holder) {
      case "failed":
        await emitter.Claims.TryClaimAsync(finalityKey, SagaFinalityGuard.HolderId(svc.Name, ctx.SagaId, SagaStatus.Failed), CancellationToken.None);
        break;
      case "canceled":
        await emitter.Claims.TryClaimAsync(finalityKey, SagaFinalityGuard.HolderId(svc.Name, ctx.SagaId, SagaStatus.Canceled), CancellationToken.None);
        break;
      case "unknown":
        await emitter.Claims.TryClaimAsync(finalityKey, Guid.CreateVersion7(), CancellationToken.None);
        break;
    }
    if (closed) {
      await emitter.Claims.TryClaimAsync(SagaClosedGuard.ClaimKey(svc.Name, ctx.SagaId), Guid.CreateVersion7(), CancellationToken.None);
    }

    var result = await svc.CancelSagaAsync(ctx, "stop", CancellationToken.None);

    var expected = holder == "canceled" ? SagaCancelStatus.AlreadyCanceled : SagaCancelStatus.AlreadyFinal;
    await Assert.That(result).IsEqualTo(new SagaCancelResult(expected, expectedStatus, expectedClosed));
    await Assert.That(emitter.Published).IsEmpty();
    await Assert.That(emitter.Claims.IsHeld(finalityKey)).IsEqualTo(holder != "none")
      .Because("a closed run's finality is never taken again, even once its claim was pruned");
  }

  /// <summary>
  /// Cancel signals the rollback for every saga, including one that did not declare <c>[SignalsOutcome]</c>: the
  /// caller decided.
  /// </summary>
  [Test]
  public async Task Cancel_SagaWithoutSignalsOutcome_StillSignalsRollbackAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await svc.CancelSagaAsync(ctx, "stop", CancellationToken.None);

    await Assert.That(SagaOutcomeRegistry.For(svc.Name)).IsNull().Because("the precondition: the saga signals no outcome");
    await Assert.That(emitter.Published.OfType<SagaRolledBackEvent>().Single().FinalStatus).IsEqualTo((SagaStatus?)SagaStatus.Canceled);
  }

  /// <summary>
  /// A cancel whose process died after deciding (the finality claim held by a cancel, nothing else published) is
  /// finished by the next watchdog tick: the rollback is signaled and, the items being quiet, the run closes.
  /// </summary>
  [Test]
  public async Task Cancel_DiedAfterDeciding_TickFinishesTheSignalAndCloseAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId),
      SagaFinalityGuard.HolderId(svc.Name, ctx.SagaId, SagaStatus.Canceled), CancellationToken.None);

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(
      new SagaCompletionWatchdogTickEvent { StreamId = ctx.SagaId, SagaName = svc.Name, EntityId = ctx.EntityId }, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.AlreadyComplete);
    await Assert.That(emitter.Published.OfType<SagaRolledBackEvent>().Single().FinalStatus).IsEqualTo((SagaStatus?)SagaStatus.Canceled);
    await Assert.That(emitter.Published.OfType<SagaClosedEvent>().Single().FinalStatus).IsEqualTo(SagaStatus.Canceled);
  }

  /// <summary>
  /// A tick on a canceled run reads the projection's last change when no item repository is wired; a projection that
  /// changed inside the quiet period keeps the run open a little longer.
  /// </summary>
  [Test]
  public async Task CanceledRun_NoItemRepository_TheProjectionsLastChangeDecidesQuietAsync() {
    var projection = new BaseSagaModel { TotalItems = 2, Status = SagaStatus.Canceled, UpdatedAt = _start };
    var (svc, emitter, clock) = _build(projection: projection);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    projection.Id = ctx.SagaId;
    await emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId),
      SagaFinalityGuard.HolderId(svc.Name, ctx.SagaId, SagaStatus.Canceled), CancellationToken.None);
    var tick = new SagaCompletionWatchdogTickEvent { StreamId = ctx.SagaId, SagaName = svc.Name, EntityId = ctx.EntityId };

    clock.Advance(TimeSpan.FromSeconds(10));
    var early = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);
    clock.Advance(TimeSpan.FromSeconds(20));
    var late = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);

    await Assert.That(early).IsEqualTo(WatchdogTickOutcome.ReArmed);
    await Assert.That(late).IsEqualTo(WatchdogTickOutcome.AlreadyComplete);
    await Assert.That(emitter.Published.OfType<SagaClosedEvent>().Single().TotalItems).IsEqualTo(2);
  }

  /// <summary>
  /// With both an item repository and a projection, the later of their last changes decides: an item that moved after
  /// the projection last changed keeps the run open, and one that moved before it does not.
  /// </summary>
  /// <param name="itemSecondsAfterProjection">When the last item moved, relative to the projection's last change.</param>
  /// <param name="expected">What the tick 30 seconds after the projection's last change does.</param>
  [Test]
  [Arguments(20, WatchdogTickOutcome.ReArmed)]
  [Arguments(-20, WatchdogTickOutcome.AlreadyComplete)]
  public async Task CanceledRun_ItemsAndProjection_TheLaterChangeDecidesQuietAsync(int itemSecondsAfterProjection, WatchdogTickOutcome expected) {
    var projection = new BaseSagaModel { TotalItems = 1, Status = SagaStatus.Canceled, UpdatedAt = _start };
    var items = new ActivityItems(_item("a", SagaItemState.Running)) { LastActivity = _start.AddSeconds(itemSecondsAfterProjection) };
    var (svc, emitter, clock) = _build(itemRepository: items, projection: projection);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    projection.Id = ctx.SagaId;
    await emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId),
      SagaFinalityGuard.HolderId(svc.Name, ctx.SagaId, SagaStatus.Canceled), CancellationToken.None);
    clock.Advance(TimeSpan.FromSeconds(30));

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(
      new SagaCompletionWatchdogTickEvent { StreamId = ctx.SagaId, SagaName = svc.Name, EntityId = ctx.EntityId }, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(expected);
  }

  /// <summary>
  /// The recovery surface the per-item receptors call does not close a canceled run that is still settling, and does
  /// not arm ticks: that is the watchdog's.
  /// </summary>
  [Test]
  public async Task CanceledRun_NotYetQuiet_ItemRecoveryNeitherClosesNorArmsAsync() {
    var items = new ActivityItems(_item("a", SagaItemState.Running)) { LastActivity = _start };
    var (svc, emitter, _) = _build(itemRepository: items);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId),
      SagaFinalityGuard.HolderId(svc.Name, ctx.SagaId, SagaStatus.Canceled), CancellationToken.None);

    var recovered = await svc.TryRecoverViaWatchdogAsync(ctx, CancellationToken.None);

    await Assert.That(recovered).IsFalse();
    await Assert.That(emitter.Published.OfType<SagaClosedEvent>()).IsEmpty();
    await Assert.That(emitter.Published.OfType<SagaCompletionWatchdogTickEvent>()).IsEmpty();
  }

  /// <summary>
  /// A rollback signal that fails during the cancel is logged, and the cancel still stands: the run is final, and the
  /// watchdog's repair signals it again.
  /// </summary>
  [Test]
  public async Task Cancel_SignalFails_IsLoggedAndTheCancelStandsAsync() {
    var logger = new CapturingLogger();
    var (svc, emitter, _) = _build(logger: logger);
    emitter.FailPublishing = typeof(SagaRolledBackEvent);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    var result = await svc.CancelSagaAsync(ctx, "stop", CancellationToken.None);

    await Assert.That(result.Status).IsEqualTo(SagaCancelStatus.Canceled);
    await Assert.That(await svc.GetRunStateAsync(ctx, CancellationToken.None)).IsEqualTo(SagaRunState.Final);
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Error && e.Message.Contains(ctx.SagaId.ToString(), StringComparison.Ordinal))).IsTrue();
  }

  /// <summary>The reason is required, as it was for the explicit rollback cancel replaces.</summary>
  [Test]
  public async Task Cancel_BlankReason_ThrowsAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await Assert.That(async () => await svc.CancelSagaAsync(ctx, " ", CancellationToken.None)).ThrowsExactly<ArgumentException>();
    await Assert.That(async () => await svc.CancelSagaAsync(ctx, "stop", new CancellationToken(canceled: true))).ThrowsExactly<OperationCanceledException>();
    await Assert.That(emitter.Published).IsEmpty();
  }

  /// <summary>
  /// An item that reports after its run was canceled is refused, logged at Warning naming the run, and counted on
  /// <c>whizbang.sagas.items_after_final</c> tagged by saga name, so late work is visible.
  /// </summary>
  [Test]
  public async Task LateItem_AfterCancel_IsCountedAndLoggedAsync() {
    var logger = new CapturingLogger();
    var meterFactory = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();
    var metrics = new SagaMetrics(new WhizbangMetrics(meterFactory: meterFactory));
    var (svc, _, _) = _build(logger: logger, metrics: metrics);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.CancelSagaAsync(ctx, "stop", CancellationToken.None);
    var counted = new List<(long Value, string? Saga)>();
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument, metrics.ItemsAfterFinal.Instrument)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      foreach (var tag in tags) {
        if (tag.Key == "saga_name") {
          counted.Add((value, tag.Value as string));
        }
      }
    });
    listener.Start();

    await Assert.That(() => svc.UpdateItemAsync(ctx, "a", SagaItemState.Completed, null, CancellationToken.None))
      .ThrowsExactly<SagaRunClosedException>();
    await Assert.That(() => svc.FailItemAsync(ctx, "b", "boom", null, null, CancellationToken.None))
      .ThrowsExactly<SagaRunClosedException>();
    await Assert.That(() => svc.ItemsDispatchedAsync(ctx, 1, 1, 0, CancellationToken.None))
      .ThrowsExactly<SagaRunClosedException>();
    listener.RecordObservableInstruments();

    await Assert.That(counted).Contains((2L, svc.Name)).Because("two items reported late; a dispatch record is not an item");
    var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
    await Assert.That(warnings.Count).IsEqualTo(2);
    await Assert.That(warnings[0].Message).Contains(ctx.SagaId.ToString()).And.Contains("a");
  }

  /// <summary>A service built without the host's metrics still refuses and logs a late item; it just counts nothing.</summary>
  [Test]
  public async Task LateItem_NoMetrics_IsStillRefusedAndLoggedAsync() {
    var logger = new CapturingLogger();
    var (svc, _, _) = _build(logger: logger);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.CancelSagaAsync(ctx, "stop", CancellationToken.None);

    await Assert.That(() => svc.UpdateItemAsync(ctx, "a", SagaItemState.Running, null, CancellationToken.None))
      .ThrowsExactly<SagaRunClosedException>();

    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(1);
  }

  /// <summary>
  /// <c>RollbackSagaAsync</c>, an explicit rollback that left the run running, is obsolete as an error and names its
  /// replacement; what it does now is cancel the run.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-cancel-replaces-rollback</docs>
  [Test]
  public async Task RollbackSagaAsync_IsObsoleteAsAnErrorAsync() {
    var method = typeof(ClosingSagaService).GetMethod("RollbackSagaAsync", BindingFlags.Public | BindingFlags.Instance)!;
    var obsolete = method.GetCustomAttribute<ObsoleteAttribute>();

    await Assert.That(obsolete).IsNotNull();
    await Assert.That(obsolete!.IsError).IsTrue();
    await Assert.That(obsolete.Message).Contains("CancelSagaAsync");

    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    var won = await (Task<bool>)method.Invoke(svc, [ctx, "stop", CancellationToken.None])!;
    var again = await (Task<bool>)method.Invoke(svc, [ctx, "stop", CancellationToken.None])!;

    await Assert.That((won, again)).IsEqualTo((true, false));
    await Assert.That(emitter.Published.OfType<SagaCanceledEvent>().Count()).IsEqualTo(1);
  }

  /// <summary>The canceled event crosses the outbox and the transport through the framework's own JSON context.</summary>
  [Test]
  public async Task CanceledEvent_RoundTripsThroughTheFrameworkContextAsync() {
    var canceled = new SagaCanceledEvent { SagaName = "S", EntityId = Guid.CreateVersion7(), StreamId = Guid.CreateVersion7(), Reason = "r", RequestedAt = _start };

    var json = System.Text.Json.JsonSerializer.Serialize(canceled, Whizbang.Sagas.Tests.Generated.FrameworkContextJson.Of<SagaCanceledEvent>());
    var back = System.Text.Json.JsonSerializer.Deserialize(json, Whizbang.Sagas.Tests.Generated.FrameworkContextJson.Of<SagaCanceledEvent>())!;

    await Assert.That((back.SagaName, back.EntityId, back.StreamId, back.Reason, back.RequestedAt))
      .IsEqualTo((canceled.SagaName, canceled.EntityId, canceled.StreamId, canceled.Reason, canceled.RequestedAt));
  }

  /// <summary>
  /// The cross-service cancel answers like a local one (#2694): a run the cancel decides, or one an earlier cancel
  /// decided, is answered as accepted; a run another ending won first is refused with <c>saga-run-closed</c>.
  /// </summary>
  [Test]
  public async Task CancelCommand_AnswersAcceptedOrRefusesAsALocalCancelDecidesAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    var command = new CancelSagaCommand(svc.Name, ctx.SagaId, ctx.EntityId, "stop");

    var first = await svc.CancelAsync(command, CancellationToken.None);
    var again = await svc.CancelAsync(command, CancellationToken.None);
    var committed = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.CompleteSagaAsync(committed, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);
    var refused = await Assert.That(async () => await svc.CancelAsync(command with { SagaId = committed.SagaId }, CancellationToken.None))
      .ThrowsExactly<SagaRunClosedException>();

    await Assert.That((first.Status, again.Status)).IsEqualTo((SagaCancelStatus.Canceled, SagaCancelStatus.AlreadyCanceled));
    await Assert.That(emitter.Published.OfType<SagaCancelAccepted>().Count()).IsEqualTo(2);
    await Assert.That((refused!.SagaId, refused.IsClosed)).IsEqualTo((committed.SagaId, true));
    await Assert.That(async () => await svc.CancelAsync(null!, CancellationToken.None)).ThrowsExactly<ArgumentNullException>();
  }

  /// <summary>
  /// The answer's stream is derived from the run and is never the run's own stream; the command and the answer cross the transport through the framework's own JSON context.
  /// </summary>
  [Test]
  public async Task CancelCommandTypes_RoundTripThroughTheFrameworkContextAsync() {
    var sagaId = Guid.CreateVersion7();
    var command = new CancelSagaCommand("S", sagaId, Guid.CreateVersion7(), "stop");
    var accepted = new SagaCancelAccepted { SagaName = "S", SagaId = sagaId, Status = SagaCancelStatus.AlreadyCanceled, IsClosed = true, StreamId = SagaCancelAccepted.StreamOf(sagaId) };

    var commandBack = System.Text.Json.JsonSerializer.Deserialize(
      System.Text.Json.JsonSerializer.Serialize(command, Whizbang.Sagas.Tests.Generated.FrameworkContextJson.Of<CancelSagaCommand>()),
      Whizbang.Sagas.Tests.Generated.FrameworkContextJson.Of<CancelSagaCommand>());
    var acceptedBack = System.Text.Json.JsonSerializer.Deserialize(
      System.Text.Json.JsonSerializer.Serialize(accepted, Whizbang.Sagas.Tests.Generated.FrameworkContextJson.Of<SagaCancelAccepted>()),
      Whizbang.Sagas.Tests.Generated.FrameworkContextJson.Of<SagaCancelAccepted>());

    await Assert.That(commandBack).IsEqualTo(command);
    await Assert.That(acceptedBack).IsEqualTo(accepted);
    await Assert.That(SagaCancelAccepted.StreamOf(sagaId)).IsEqualTo(accepted.StreamId);
    await Assert.That(accepted.StreamId).IsNotEqualTo(sagaId);
  }

  // ── Fixture ─────────────────────────────────────────────────────────────

  private static (ClosingSagaService Service, ClaimTableEmitter Emitter, ManualClock Clock) _build(
      ISagaItemRepository? itemRepository = null, BaseSagaModel? projection = null, ILogger? logger = null, SagaMetrics? metrics = null) {
    var clock = new ManualClock(_start);
    var emitter = new ClaimTableEmitter(new ClaimTable(clock));
    var options = new SagaOptions { TimeProvider = clock, Metrics = metrics };
    var name = $"Cancel-{Guid.CreateVersion7():N}";
    return (new ClosingSagaService(name, emitter, itemRepository, projection, options, logger), emitter, clock);
  }

  private static SagaItemModel _item(string id, SagaItemState state) => new() { ItemIdentifier = id, State = state };

  /// <summary>Item rows whose last activity the test sets.</summary>
  internal sealed class ActivityItems(params SagaItemModel[] items) : ISagaItemRepository {
    public DateTimeOffset? LastActivity { get; set; }

    public Task<SagaItemAggregate> GetAggregateForSagaAsync(Guid sagaId, CancellationToken cancellationToken) =>
      Task.FromResult(new SagaItemAggregate(
        items.Length,
        items.Count(i => i.State == SagaItemState.Completed),
        items.Count(i => i.State == SagaItemState.Failed),
        items.Count(i => !i.IsTerminal)));

    public Task<IReadOnlyList<SagaItemModel>> GetItemsAsync(Guid sagaId, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<SagaItemModel>>(items);

    public Task<DateTimeOffset?> GetLastActivityAsync(Guid sagaId, CancellationToken cancellationToken) => Task.FromResult(LastActivity);
  }

  internal sealed class CapturingLogger : ILogger {
    private readonly Lock _lock = new();
    private readonly List<(LogLevel Level, string Message)> _entries = [];
    public IReadOnlyList<(LogLevel Level, string Message)> Entries {
      get {
        lock (_lock) {
          return [.. _entries];
        }
      }
    }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      lock (_lock) {
        _entries.Add((logLevel, formatter(state, exception)));
      }
    }
  }
}
