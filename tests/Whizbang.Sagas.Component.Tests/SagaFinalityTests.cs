// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Models;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// One claim decides how a run ends, and completion and cancel compete for it (#2692, decision 3 of the
/// closing-the-books design). Each race is forced in both orders by holding one path at a named point, the moment just
/// before it takes the finality claim, while the other runs to its end; no delay decides who wins.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
/// <code-under-test>src/Whizbang.Sagas/Helpers/SagaFinalityGuard.cs</code-under-test>
[Category("Component")]
[Category("Saga")]
public class SagaFinalityTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

  /// <summary>
  /// Whichever of a completion and a cancel takes the finality claim first decides the run; the loser publishes nothing
  /// for it: no completion event, no commit, no second rollback and no closing event of its own ending.
  /// </summary>
  /// <param name="first">The path that reaches the claim first: "cancel" or "completion".</param>
  /// <docs>fundamentals/sagas/closing-the-books#design-one-claim-decides-the-ending</docs>
  [Test]
  [Arguments("cancel")]
  [Arguments("completion")]
  public async Task CancelAndCompletionRace_ExactlyOneWins_AndALoserPublishesNothingAsync(string first) {
    var claims = new ClaimTable(new ManualClock(_start));
    var held = first == "cancel" ? typeof(ProbeSaga.CompletedEvent) : typeof(SagaCanceledEvent);
    var emitter = new HoldingEmitter(new ClaimTableEmitter(claims), held);
    var name = $"Race-{Guid.CreateVersion7():N}";
    SagaOutcomeRegistry.Register(name, SagaOutcomePolicy.Default);
    var svc = new ClosingSagaService(name, emitter, null, (BaseSagaModel?)null, new SagaOptions { TimeProvider = claims.Clock }, null);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    // The held path starts and stops at the claim; the other path then runs to its end.
    Task<bool> completion;
    Task<SagaCancelResult> cancel;
    if (first == "cancel") {
      completion = svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);
      await emitter.Reached;
      cancel = svc.CancelSagaAsync(ctx, "stop", CancellationToken.None);
      await cancel;
    } else {
      cancel = svc.CancelSagaAsync(ctx, "stop", CancellationToken.None);
      await emitter.Reached;
      completion = svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);
      await completion;
    }
    var publishedByWinner = emitter.Inner.Published.Count;
    emitter.Release();
    var (completed, canceled) = (await completion, await cancel);

    await Assert.That(emitter.Inner.Published.Count).IsEqualTo(publishedByWinner).Because("the loser publishes nothing for the run");
    if (first == "cancel") {
      await Assert.That(completed).IsFalse();
      await Assert.That(canceled.Status).IsEqualTo(SagaCancelStatus.Canceled);
      await Assert.That(emitter.Inner.Published.OfType<ProbeSaga.CompletedEvent>()).IsEmpty();
      await Assert.That(emitter.Inner.Published.OfType<SagaCommittedEvent>()).IsEmpty();
      await Assert.That(emitter.Inner.Published.OfType<SagaRolledBackEvent>().Count()).IsEqualTo(1);
    } else {
      await Assert.That(completed).IsTrue();
      await Assert.That(canceled).IsEqualTo(new SagaCancelResult(SagaCancelStatus.AlreadyFinal, SagaStatus.Completed, IsClosed: true));
      await Assert.That(emitter.Inner.Published.OfType<SagaCanceledEvent>()).IsEmpty();
      await Assert.That(emitter.Inner.Published.OfType<SagaRolledBackEvent>()).IsEmpty();
      await Assert.That(emitter.Inner.Published.OfType<SagaCommittedEvent>().Count()).IsEqualTo(1);
    }
  }

  /// <summary>
  /// Whichever of a completion and the run's deadline takes the finality claim first decides the run; the loser
  /// publishes nothing for it (#2693, decision 14): an abandonment that loses publishes no abandonment and no rollback,
  /// and a completion that loses publishes no completion event and no commit.
  /// </summary>
  /// <param name="first">The path that reaches the claim first: "abandonment" or "completion".</param>
  /// <docs>fundamentals/sagas/closing-the-books#design-one-claim-decides-the-ending</docs>
  [Test]
  [Arguments("abandonment")]
  [Arguments("completion")]
  public async Task AbandonmentAndCompletionRace_ExactlyOneWins_AndALoserPublishesNothingAsync(string first) {
    var claims = new ClaimTable(new ManualClock(_start));
    var held = first == "abandonment" ? typeof(ProbeSaga.CompletedEvent) : typeof(SagaAbandonedEvent);
    var emitter = new HoldingEmitter(new ClaimTableEmitter(claims), held);
    var name = $"Deadline-{Guid.CreateVersion7():N}";
    SagaOutcomeRegistry.Register(name, SagaOutcomePolicy.Default);
    var svc = new ClosingSagaService(name, emitter, null, (BaseSagaModel?)null, new SagaOptions { TimeProvider = claims.Clock }, null);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    var deadline = new SagaAbandonDeadlineEvent {
      SagaName = name,
      StreamId = ctx.SagaId,
      EntityId = ctx.EntityId,
      AbandonAfter = TimeSpan.FromHours(1),
      InitiatedAt = _start,
    };

    // The held path starts and stops at the claim; the other path then runs to its end.
    Task<bool> completion;
    Task<bool> abandonment;
    if (first == "abandonment") {
      completion = svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);
      await emitter.Reached;
      abandonment = svc.AbandonAtDeadlineAsync(deadline, CancellationToken.None);
      await abandonment;
    } else {
      abandonment = svc.AbandonAtDeadlineAsync(deadline, CancellationToken.None);
      await emitter.Reached;
      completion = svc.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);
      await completion;
    }
    var publishedByWinner = emitter.Inner.Published.Count;
    emitter.Release();
    var (completed, abandoned) = (await completion, await abandonment);

    await Assert.That(emitter.Inner.Published.Count).IsEqualTo(publishedByWinner).Because("the loser publishes nothing for the run");
    if (first == "abandonment") {
      await Assert.That((completed, abandoned)).IsEqualTo((false, true));
      await Assert.That(emitter.Inner.Published.OfType<ProbeSaga.CompletedEvent>()).IsEmpty();
      await Assert.That(emitter.Inner.Published.OfType<SagaCommittedEvent>()).IsEmpty();
      await Assert.That(emitter.Inner.Published.OfType<SagaRolledBackEvent>().Single().FinalStatus).IsEqualTo((SagaStatus?)SagaStatus.Abandoned);
    } else {
      await Assert.That((completed, abandoned)).IsEqualTo((true, false));
      await Assert.That(emitter.Inner.Published.OfType<SagaAbandonedEvent>()).IsEmpty();
      await Assert.That(emitter.Inner.Published.OfType<SagaRolledBackEvent>()).IsEmpty();
      await Assert.That(emitter.Inner.Published.OfType<SagaCommittedEvent>().Count()).IsEqualTo(1);
    }
  }

  /// <summary>
  /// An instance of the previous release, which completes runs under the same key with no notion of cancel, loses to a
  /// cancel exactly as a newer instance does: the finality key is the completion key it has always used.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-one-claim-decides-the-ending</docs>
  [Test]
  public async Task OlderReleaseCompleter_LosesToACancelOnTheSameKeyAsync() {
    var claims = new ClaimTable(new ManualClock(_start));
    var emitter = new ClaimTableEmitter(claims);
    var name = $"Older-{Guid.CreateVersion7():N}";
    var svc = new ClosingSagaService(name, emitter, null, (BaseSagaModel?)null, new SagaOptions { TimeProvider = claims.Clock }, null);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.CancelSagaAsync(ctx, "stop", CancellationToken.None);
    var before = emitter.Published.Count;

    // The previous release's CompleteSagaAsync, against the same claim table.
    var olderCompleted = await emitter.PublishOnceAsync(SagaCompletionGuard.ClaimKey(name, ctx.SagaId),
      new ProbeSaga.CompletedEvent { SagaId = ctx.SagaId, EntityId = ctx.EntityId, FinalStatus = SagaStatus.Completed }, CancellationToken.None);
    var olderSignaled = await emitter.PublishOnceAsync(SagaOutcomeGuard.ClaimKey(name, ctx.SagaId),
      new SagaCommittedEvent { SagaName = name, StreamId = ctx.SagaId, EntityId = ctx.EntityId }, CancellationToken.None);

    await Assert.That(olderCompleted).IsFalse();
    await Assert.That(olderSignaled).IsFalse().Because("the cancel's rollback already holds the outcome claim");
    await Assert.That(emitter.Published.Count).IsEqualTo(before);
  }

  /// <summary>
  /// An emitter that stops a once-only publish of one event type at the claim until released, and says when it got
  /// there: the named point a race is forced at.
  /// </summary>
  private sealed class HoldingEmitter(ClaimTableEmitter inner, Type held) : ISagaEventEmitter {
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ClaimTableEmitter Inner { get; } = inner;

    /// <summary>Completes when the held publish reaches the claim.</summary>
    public Task Reached => _reached.Task;

    /// <summary>Lets the held publish take its claim.</summary>
    public void Release() => _release.SetResult();

    public Task PublishAsync<TEvent>(TEvent eventData) where TEvent : IEvent => Inner.PublishAsync(eventData);

    public Task PublishAsync<TEvent>(TEvent eventData, DateTimeOffset? scheduledFor) where TEvent : IEvent => Inner.PublishAsync(eventData, scheduledFor);

    public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, CancellationToken cancellationToken) where TEvent : IEvent =>
      Inner.PublishOnceAsync(claimKey, eventData, cancellationToken);

    public async Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, Guid holderId, CancellationToken cancellationToken) where TEvent : IEvent {
      if (held.IsInstanceOfType(eventData)) {
        _reached.TrySetResult();
        await _release.Task;
      }
      return await Inner.PublishOnceAsync(claimKey, eventData, holderId, cancellationToken);
    }

    public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, DateTimeOffset scheduledFor, CancellationToken cancellationToken) where TEvent : IEvent =>
      Inner.PublishOnceAsync(claimKey, eventData, scheduledFor, cancellationToken);

    public Task<Guid?> GetClaimHolderAsync(string claimKey, CancellationToken cancellationToken) => Inner.GetClaimHolderAsync(claimKey, cancellationToken);

    public Task<IReadOnlySet<string>> FindClaimedAsync(IReadOnlyCollection<string> claimKeys, CancellationToken cancellationToken) =>
      Inner.FindClaimedAsync(claimKeys, cancellationToken);

    public Task<bool> ReleaseClaimAsync(string claimKey, CancellationToken cancellationToken) => Inner.ReleaseClaimAsync(claimKey, cancellationToken);
  }
}
