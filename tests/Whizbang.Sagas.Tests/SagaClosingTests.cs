// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Sagas.Generated;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Repositories;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// A run's books close once its ending is decided and every follow-up of that ending is done: the closing
/// event records what happened, and the retained <c>saga-closed:</c> claim is the durable marker every
/// recovery path reads first (#2690, decisions 2, 3 and 8 of the closing-the-books design).
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/SagaClosedEvent.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/Helpers/SagaFinalityGuard.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class SagaClosingTests {
  private static readonly DateTimeOffset _start = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

  /// <summary>
  /// A run whose items all reached the end is final, its follow-ups run, and its books close on the
  /// closing event: status, counts, the failed items and the times, after everything else it published.
  /// </summary>
  [Test]
  public async Task CompletedRun_IsClosedWithTheBooksOnTheClosingEventAsync() {
    var items = new ListedItems(_completed("a"), _failed("b", "boom"), _completed("c"));
    var (svc, emitter, clock) = _build(itemRepository: items);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await svc.InitiateSagaAsync(ctx, ["a", "b", "c"], null, CancellationToken.None);
    clock.Advance(TimeSpan.FromMinutes(5));
    await svc.UpdateItemAsync(ctx, "a", SagaItemState.Completed, null, CancellationToken.None);
    await svc.FailItemAsync(ctx, "b", "boom", "stack", null, CancellationToken.None);
    await svc.UpdateItemAsync(ctx, "c", SagaItemState.Completed, null, CancellationToken.None);

    var closed = emitter.Published.OfType<SagaClosedEvent>().Single();
    await Assert.That(emitter.Published[^1]).IsSameReferenceAs(closed)
      .Because("the books close only after every follow-up of the ending was published");
    await Assert.That(closed.SagaName).IsEqualTo(svc.Name);
    await Assert.That(closed.StreamId).IsEqualTo(ctx.SagaId);
    await Assert.That(closed.EntityId).IsEqualTo(ctx.EntityId);
    await Assert.That(closed.FinalStatus).IsEqualTo(SagaStatus.CompletedWithFailures);
    await Assert.That(closed.Outcome).IsNull().Because("a saga that does not signal its outcome closes with none");
    await Assert.That(closed.Reason).IsNotEmpty();
    await Assert.That((closed.TotalItems, closed.CompletedItems, closed.FailedItems, closed.NotStartedItems)).IsEqualTo((3, 2, 1, 0));
    await Assert.That(closed.Failures).IsEquivalentTo([new SagaClosedItemFailure("b", "boom")]);
    await Assert.That(closed.FailuresOmitted).IsEqualTo(0);
    await Assert.That(closed.InitiatedAt).IsEqualTo((DateTimeOffset?)_start);
    await Assert.That(closed.FinalAt).IsEqualTo(_start.AddMinutes(5));
    await Assert.That(closed.ClosedAt).IsEqualTo(_start.AddMinutes(5));
    await Assert.That(emitter.Claims.IsHeld(SagaClosedGuard.ClaimKey(svc.Name, ctx.SagaId))).IsTrue()
      .Because("the retained closed claim is the durable marker recovery and cleanup read");
    await Assert.That(emitter.Claims.Rows.Single(r => r.Key == SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId)).ClaimedBy)
      .IsEqualTo(SagaFinalityGuard.HolderId(svc.Name, ctx.SagaId, SagaStatus.CompletedWithFailures))
      .Because("the finality claim names the ending that won it, so a later reader can finish that ending");
  }

  /// <summary>
  /// The closing event says why the run ended in words that differ by ending, so a reader of the books can tell a fail
  /// fast from a partly failed run without the status alone.
  /// </summary>
  [Test]
  public async Task ClosingEvent_EachEnding_CarriesItsOwnReasonAsync() {
    var reasons = new Dictionary<SagaStatus, string>();
    foreach (var ending in new[] { SagaStatus.Completed, SagaStatus.CompletedWithFailures, SagaStatus.Failed }) {
      var (svc, emitter, _) = _build();
      var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
      await svc.CompleteSagaAsync(ctx, ending, "a", 1, ending == SagaStatus.Completed ? 0 : 1, 2, CancellationToken.None);
      reasons[ending] = emitter.Published.OfType<SagaClosedEvent>().Single().Reason;
    }

    await Assert.That(reasons[SagaStatus.Failed]).Contains("failed before every item finished");
    await Assert.That(reasons.Values.Distinct().Count()).IsEqualTo(3);
  }

  /// <summary>
  /// A run with more failures than <see cref="SagaOptions.ClosingSummaryFailureLimit"/> carries that many
  /// and counts the rest, so one event's body stays bounded however many items failed.
  /// </summary>
  [Test]
  public async Task ClosingEvent_MoreFailuresThanTheLimit_CarriesTheLimitAndTheRestCountAsync() {
    var items = new ListedItems([.. Enumerable.Range(1, 5).Select(i => _failed($"f{i}", $"error {i}"))]);
    var (svc, emitter, _) = _build(itemRepository: items, failureLimit: 2);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await svc.CompleteSagaAsync(ctx, SagaStatus.CompletedWithFailures, "f5", 0, 5, 5, CancellationToken.None);

    var closed = emitter.Published.OfType<SagaClosedEvent>().Single();
    await Assert.That(closed.FailedItems).IsEqualTo(5);
    await Assert.That(closed.Failures.Select(f => f.ItemIdentifier)).IsEquivalentTo(["f1", "f2"]);
    await Assert.That(closed.FailuresOmitted).IsEqualTo(3);
  }

  /// <summary>
  /// Without an item repository the failed items cannot be named; the closing event still counts them,
  /// all as left out, and the not-started count is what the counts leave over.
  /// </summary>
  [Test]
  public async Task ClosingEvent_NoItemRepository_CountsTheFailuresItCannotNameAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await svc.CompleteSagaAsync(ctx, SagaStatus.CompletedWithFailures, "watchdog", 3, 2, 7, CancellationToken.None);

    var closed = emitter.Published.OfType<SagaClosedEvent>().Single();
    await Assert.That(closed.Failures).IsEmpty();
    await Assert.That(closed.FailuresOmitted).IsEqualTo(2);
    await Assert.That(closed.NotStartedItems).IsEqualTo(2);
    await Assert.That(closed.InitiatedAt).IsNull().Because("a run not initiated on this instance, with no projection, has no known start");
  }

  /// <summary>
  /// A follow-up that failed (here the outcome signal) leaves the run final but not closed: closing would
  /// record books with a follow-up missing, and the next watchdog tick finishes it instead.
  /// </summary>
  [Test]
  public async Task CompletedRun_FollowUpFailed_IsFinalButNotClosedAsync() {
    var (svc, emitter, _) = _build();
    SagaOutcomeRegistry.Register(svc.Name, SagaOutcomePolicy.Default);
    emitter.FailPublishing = typeof(SagaCommittedEvent);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    var won = await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);

    await Assert.That(won).IsTrue();
    await Assert.That(emitter.Published.OfType<SagaClosedEvent>()).IsEmpty();
    await Assert.That(await svc.GetRunStateAsync(ctx, CancellationToken.None)).IsEqualTo(SagaRunState.Final);
  }

  /// <summary>
  /// A completion continuation whose request fails also leaves the run final but not closed.
  /// </summary>
  [Test]
  public async Task CompletedRun_ContinuationRequestFailed_IsFinalButNotClosedAsync() {
    var (svc, emitter, _) = _build();
    SagaContinuationRegistry.Register(svc.Name, new SagaContinuation($"{svc.Name}-next", SagaContinuationTriggers.RanToTheEnd));
    emitter.FailPublishing = typeof(SagaContinuationRequestedEvent);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);

    await Assert.That(emitter.Published.OfType<SagaClosedEvent>()).IsEmpty();
    await Assert.That(await svc.GetRunStateAsync(ctx, CancellationToken.None)).IsEqualTo(SagaRunState.Final);
  }

  /// <summary>
  /// A completer that loses the finality claim to a completion (whose winner may have died before its
  /// follow-ups) finishes that completion's follow-ups and closes the run, under the winner's ending.
  /// </summary>
  [Test]
  public async Task CompletionLoser_HolderIsACompletion_FinishesTheFollowUpsAndClosesAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId),
      SagaFinalityGuard.HolderId(svc.Name, ctx.SagaId, SagaStatus.Completed), CancellationToken.None);

    var won = await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 2, 0, 2, CancellationToken.None);

    await Assert.That(won).IsFalse();
    await Assert.That(emitter.Published.OfType<ProbeSaga.CompletedEvent>()).IsEmpty()
      .Because("the completion event was the winner's to publish");
    await Assert.That(emitter.Published.OfType<SagaClosedEvent>().Single().FinalStatus).IsEqualTo(SagaStatus.Completed);
  }

  /// <summary>
  /// A completer that loses the finality claim to a holder it cannot name (an older instance, or a store
  /// that records no holder) does nothing for the run: it cannot tell a completion from another ending.
  /// </summary>
  [Test]
  public async Task CompletionLoser_HolderUnknown_PublishesNothingAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId), Guid.CreateVersion7(), CancellationToken.None);

    var won = await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 2, 0, 2, CancellationToken.None);

    await Assert.That(won).IsFalse();
    await Assert.That(emitter.Published).IsEmpty();
  }

  /// <summary>
  /// A closed run is never completed again, even after its finality claim was pruned on the claim
  /// retention: the closed claim, never pruned, is read first.
  /// </summary>
  [Test]
  public async Task Completion_ClosedRun_PublishesNothingAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await emitter.Claims.TryClaimAsync(SagaClosedGuard.ClaimKey(svc.Name, ctx.SagaId), Guid.CreateVersion7(), CancellationToken.None);

    var won = await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 2, 0, 2, CancellationToken.None);

    await Assert.That(won).IsFalse();
    await Assert.That(emitter.Published).IsEmpty();
    await Assert.That(emitter.Claims.IsHeld(SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId))).IsFalse()
      .Because("a closed run's finality is not taken a second time");
  }

  /// <summary>
  /// The run's state comes from its claims in one read: closed over final over stalled, and open when it
  /// holds none.
  /// </summary>
  /// <param name="held">Which of the run's claims are held, as a comma-separated list.</param>
  /// <param name="expected">The state they make.</param>
  [Test]
  [Arguments("", SagaRunState.Open)]
  [Arguments("stall", SagaRunState.Stalled)]
  [Arguments("stall,finality", SagaRunState.Final)]
  [Arguments("finality", SagaRunState.Final)]
  [Arguments("finality,closed", SagaRunState.Closed)]
  public async Task GetRunState_IsReadFromTheRunsClaimsInOneCallAsync(string held, SagaRunState expected) {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    var keys = new Dictionary<string, string>(StringComparer.Ordinal) {
      ["stall"] = SagaAbandonGuard.ClaimKey(svc.Name, ctx.SagaId),
      ["finality"] = SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId),
      ["closed"] = SagaClosedGuard.ClaimKey(svc.Name, ctx.SagaId),
    };
    foreach (var name in held.Split(',', StringSplitOptions.RemoveEmptyEntries)) {
      await emitter.Claims.TryClaimAsync(keys[name], Guid.CreateVersion7(), CancellationToken.None);
    }

    var state = await svc.GetRunStateAsync(ctx, CancellationToken.None);

    await Assert.That(state).IsEqualTo(expected);
    await Assert.That(emitter.ClaimReads.Count).IsEqualTo(1);
    await Assert.That(emitter.ClaimReads[0]).IsEquivalentTo(keys.Values);
  }

  /// <summary>
  /// A run this instance closed answers closed, and every recovery attempt on it ends, without reading a
  /// claim or the projection again: the in-memory tracker records the closure.
  /// </summary>
  [Test]
  public async Task ClosedOnThisInstance_RunStateAndRecoveryReadNothingAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    await svc.UpdateItemAsync(ctx, "a", SagaItemState.Completed, null, CancellationToken.None);
    var reads = emitter.ClaimReads.Count;

    var state = await svc.GetRunStateAsync(ctx, CancellationToken.None);
    var recovered = await svc.TryRecoverViaWatchdogAsync(ctx, CancellationToken.None);

    await Assert.That(state).IsEqualTo(SagaRunState.Closed);
    await Assert.That(recovered).IsFalse();
    await Assert.That(emitter.ClaimReads.Count).IsEqualTo(reads);
    await Assert.That(svc.ProjectionLoads).IsEqualTo(0);
  }

  /// <summary>
  /// The closing event crosses the outbox and the transport like the other framework events: it
  /// round-trips through the framework's own JSON context, failures included.
  /// </summary>
  [Test]
  public async Task ClosingEvent_RoundTripsThroughTheFrameworkContextAsync() {
    var closed = new SagaClosedEvent {
      SagaName = "S",
      EntityId = Guid.CreateVersion7(),
      StreamId = Guid.CreateVersion7(),
      FinalStatus = SagaStatus.CompletedWithFailures,
      Outcome = SagaOutcome.Rollback,
      Reason = "r",
      InitiatedAt = _start,
      FinalAt = _start.AddMinutes(1),
      ClosedAt = _start.AddMinutes(2),
      TotalItems = 3,
      CompletedItems = 1,
      FailedItems = 2,
      NotStartedItems = 0,
      Failures = [new SagaClosedItemFailure("x", "boom")],
      FailuresOmitted = 1,
    };

    var json = JsonSerializer.Serialize(closed, SagasJsonContext.Default.SagaClosedEvent);
    var back = JsonSerializer.Deserialize(json, SagasJsonContext.Default.SagaClosedEvent)!;

    await Assert.That(back.FinalStatus).IsEqualTo(closed.FinalStatus);
    await Assert.That(back.Outcome).IsEqualTo(closed.Outcome);
    await Assert.That(back.Failures).IsEquivalentTo(closed.Failures);
    await Assert.That((back.TotalItems, back.CompletedItems, back.FailedItems, back.FailuresOmitted)).IsEqualTo((3, 1, 2, 1));
    await Assert.That((back.InitiatedAt, back.FinalAt, back.ClosedAt)).IsEqualTo((closed.InitiatedAt, closed.FinalAt, closed.ClosedAt));
  }

  /// <summary>
  /// Mixed fleet: an instance of the previous release that overrides the upgrade stand-down knows nothing
  /// of closing, and completes a run the way that release did: the completion claim, then the outcome.
  /// Meeting a run a newer instance already completed and closed, it publishes nothing, because the
  /// finality claim is the very key it completes under.
  /// </summary>
  [Test]
  public async Task OlderInstance_MeetsAClosedEventRow_DoesNotCompleteItSilentlyAsync() {
    var (svc, emitter, _) = _build();
    SagaOutcomeRegistry.Register(svc.Name, SagaOutcomePolicy.Default);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);
    var before = emitter.Published.Count;

    // The previous release's CompleteSagaAsync, against the same claim table.
    var olderCompleted = await emitter.PublishOnceAsync(SagaCompletionGuard.ClaimKey(svc.Name, ctx.SagaId),
      new ProbeSaga.CompletedEvent { SagaId = ctx.SagaId, EntityId = ctx.EntityId, FinalStatus = SagaStatus.Completed }, CancellationToken.None);
    var olderSignaled = await emitter.PublishOnceAsync(SagaOutcomeGuard.ClaimKey(svc.Name, ctx.SagaId),
      new SagaCommittedEvent { SagaName = svc.Name, StreamId = ctx.SagaId, EntityId = ctx.EntityId }, CancellationToken.None);

    await Assert.That(emitter.Published.OfType<SagaClosedEvent>().Count()).IsEqualTo(1)
      .Because("the precondition: a newer instance completed and closed the run");
    await Assert.That(olderCompleted).IsFalse().Because("the older release completes under the finality key, which is held");
    await Assert.That(olderSignaled).IsFalse().Because("the outcome claim is retained, so no second outcome either");
    await Assert.That(emitter.Published.Count).IsEqualTo(before);
  }

  /// <summary>
  /// A close that fails is logged and does not fail the completion: the run is final, and the next
  /// watchdog tick closes it.
  /// </summary>
  [Test]
  public async Task Completion_CloseFails_IsLoggedAndTheCompletionStandsAsync() {
    var logger = new CapturingLogger();
    var (svc, emitter, _) = _build(logger: logger);
    emitter.FailPublishing = typeof(SagaClosedEvent);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    var won = await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);

    await Assert.That(won).IsTrue();
    await Assert.That(await svc.GetRunStateAsync(ctx, CancellationToken.None)).IsEqualTo(SagaRunState.Final);
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Error && e.Message.Contains(ctx.SagaId.ToString(), StringComparison.Ordinal))).IsTrue();
  }

  /// <summary>A second completion on the instance that closed the run returns at once, reading nothing.</summary>
  [Test]
  public async Task Completion_OnTheInstanceThatClosedTheRun_ReadsNothingAsync() {
    var (svc, emitter, _) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);
    var (reads, published) = (emitter.ClaimReads.Count, emitter.Published.Count);

    var again = await svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);

    await Assert.That(again).IsFalse();
    await Assert.That((emitter.ClaimReads.Count, emitter.Published.Count)).IsEqualTo((reads, published));
  }

  /// <summary>
  /// A tick that finishes a final run closes it with the best counts it has: the projection's without an
  /// item repository, the item rows' against the rows' own total without a projection, and this instance's
  /// tracker with neither; and none at all for a run this instance never tracked.
  /// </summary>
  /// <param name="source">Which source the counts come from.</param>
  [Test]
  [Arguments("projection")]
  [Arguments("items")]
  [Arguments("tracker")]
  [Arguments("none")]
  public async Task FinalUnclosedRun_TickClosesWithTheBestCountsItHasAsync(string source) {
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    var projection = source == "projection"
      ? new BaseSagaModel { Id = ctx.SagaId, TotalItems = 4, CompletedItems = 3, FailedItems = 1 }
      : null;
    var items = source == "items" ? new ListedItems(_completed("a"), _completed("b"), _failed("c", "boom"), _completed("d")) : null;
    var (svc, emitter, _) = _build(itemRepository: items, projection: projection);
    if (source == "tracker") {
      await svc.InitiateSagaAsync(ctx, ["a", "b", "c", "d"], null, CancellationToken.None);
    }
    await emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId),
      SagaFinalityGuard.HolderId(svc.Name, ctx.SagaId, SagaStatus.CompletedWithFailures), CancellationToken.None);

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(
      new SagaCompletionWatchdogTickEvent { StreamId = ctx.SagaId, SagaName = svc.Name, EntityId = ctx.EntityId }, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.AlreadyComplete);
    var closed = emitter.Published.OfType<SagaClosedEvent>().Single();
    var expected = source switch {
      "tracker" => (4, 0, 0),
      "none" => (0, 0, 0),
      _ => (4, 3, 1),
    };
    await Assert.That((closed.TotalItems, closed.CompletedItems, closed.FailedItems)).IsEqualTo(expected);
  }

  /// <summary>
  /// A tick whose follow-up fails ends the chain without closing: the run stays final, and a later tick or
  /// completion attempt finishes it.
  /// </summary>
  [Test]
  public async Task FinalUnclosedRun_TickFollowUpFails_LeavesItFinalAsync() {
    var (svc, emitter, _) = _build();
    SagaOutcomeRegistry.Register(svc.Name, SagaOutcomePolicy.Default);
    emitter.FailPublishing = typeof(SagaCommittedEvent);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await emitter.Claims.TryClaimAsync(SagaFinalityGuard.ClaimKey(svc.Name, ctx.SagaId),
      SagaFinalityGuard.HolderId(svc.Name, ctx.SagaId, SagaStatus.Completed), CancellationToken.None);

    var outcome = await svc.TryRecoverViaWatchdogTickAsync(
      new SagaCompletionWatchdogTickEvent { StreamId = ctx.SagaId, SagaName = svc.Name, EntityId = ctx.EntityId }, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.AlreadyComplete);
    await Assert.That(emitter.Published.OfType<SagaClosedEvent>()).IsEmpty();
    await Assert.That(await svc.GetRunStateAsync(ctx, CancellationToken.None)).IsEqualTo(SagaRunState.Final);
  }

  private sealed class CapturingLogger : ILogger {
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

  // ── Fixture ─────────────────────────────────────────────────────────────

  private static (ClosingSagaService Service, ClaimTableEmitter Emitter, ManualClock Clock) _build(
      ISagaItemRepository? itemRepository = null, BaseSagaModel? projection = null, int? failureLimit = null, ILogger? logger = null) {
    var clock = new ManualClock(_start);
    var emitter = new ClaimTableEmitter(new ClaimTable(clock));
    var options = new SagaOptions { TimeProvider = clock };
    if (failureLimit is { } limit) {
      options.ClosingSummaryFailureLimit = limit;
    }
    var name = $"Closing-{Guid.CreateVersion7():N}";
    return (new ClosingSagaService(name, emitter, itemRepository, projection, options, logger), emitter, clock);
  }

  private static SagaItemModel _completed(string id) => new() { ItemIdentifier = id, State = SagaItemState.Completed };

  private static SagaItemModel _failed(string id, string message) =>
    new() { ItemIdentifier = id, State = SagaItemState.Failed, ErrorMessage = message, ErrorDetails = "stack" };

  internal sealed class ListedItems(params SagaItemModel[] items) : ISagaItemRepository {
    public Task<SagaItemAggregate> GetAggregateForSagaAsync(Guid sagaId, CancellationToken cancellationToken) =>
      Task.FromResult(new SagaItemAggregate(
        items.Length,
        items.Count(i => i.State == SagaItemState.Completed),
        items.Count(i => i.State == SagaItemState.Failed),
        items.Count(i => !i.IsTerminal)));

    public Task<IReadOnlyList<SagaItemModel>> GetItemsAsync(Guid sagaId, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<SagaItemModel>>(items);
  }

  /// <summary>A hand-written service over <see cref="ProbeSaga"/>'s events, under a saga name of the test's own.</summary>
  internal sealed class ClosingSagaService(
      string sagaName, ISagaEventEmitter emitter, ISagaItemRepository? itemRepository, BaseSagaModel? projection,
      SagaOptions options, ILogger? logger)
    : BaseSagaService<ProbeSaga.InitiatedEvent, ProbeSaga.ItemsDispatchedEvent, ProbeSaga.ItemStartedEvent,
                      ProbeSaga.ItemCompletedEvent, ProbeSaga.ItemFailedEvent, ProbeSaga.CompletedEvent,
                      ProbeSaga.ResetEvent, ProbeSaga.HookStartedEvent, ProbeSaga.HookCompletedEvent>(
        sagaName, emitter, itemRepository, terminalReader: null, options, logger ?? NullLogger.Instance) {

    private int _projectionLoads;

    public string Name => SagaName;

    public int ProjectionLoads => Volatile.Read(ref _projectionLoads);

    protected override Task<BaseSagaModel?> LoadProjectionAsync(Guid sagaId, CancellationToken cancellationToken) {
      Interlocked.Increment(ref _projectionLoads);
      return Task.FromResult(projection);
    }

    protected override ProbeSaga.InitiatedEvent BuildInitiatedEvent(SagaContext ctx, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifiers = itemIdentifiers, TotalItems = itemIdentifiers.Count };
    protected override ProbeSaga.InitiatedEvent BuildInitiatedEvent(SagaContext ctx, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames, Guid? predecessorSagaId, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifiers = itemIdentifiers, TotalItems = itemIdentifiers.Count, PredecessorSagaId = predecessorSagaId };
    protected override ProbeSaga.ItemsDispatchedEvent BuildItemsDispatchedEvent(SagaContext ctx, int totalItems, int successfullyDispatched, int failedToDispatch, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId };
    protected override ProbeSaga.ItemStartedEvent BuildItemStartedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier };
    protected override ProbeSaga.ItemCompletedEvent BuildItemCompletedEvent(SagaContext ctx, string itemIdentifier, string? displayName, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier };
    protected override ProbeSaga.ItemFailedEvent BuildItemFailedEvent(SagaContext ctx, string itemIdentifier, string errorMessage, string? errorDetails, string? displayName, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier, ErrorMessage = errorMessage };
    protected override ProbeSaga.CompletedEvent BuildCompletedEvent(SagaContext ctx, SagaStatus finalStatus, string? completedByItemIdentifier, int completedItems, int failedItems, int totalItems, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, FinalStatus = finalStatus, CompletedItems = completedItems, FailedItems = failedItems, TotalItems = totalItems };
    protected override ProbeSaga.ResetEvent BuildResetEvent(SagaContext ctx, string itemIdentifier, SagaItemState previousStatus, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, ItemIdentifier = itemIdentifier };
    protected override ProbeSaga.HookStartedEvent BuildHookStartedEvent(SagaContext ctx, string hookName, string? displayName, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, HookName = hookName };
    protected override ProbeSaga.HookCompletedEvent BuildHookCompletedEvent(SagaContext ctx, string hookName, SagaItemState status, string? errorMessage, string? errorDetails, DateTimeOffset sentAt) =>
      new() { EntityId = ctx.EntityId, SagaId = ctx.SagaId, HookName = hookName, Status = status };
  }
}
