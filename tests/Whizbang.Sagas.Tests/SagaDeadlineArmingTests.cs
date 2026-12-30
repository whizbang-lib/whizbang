// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Sagas.Helpers;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// #3412: a run arms its abandon deadline through the emitter's deadline call, by name, and cancels it by that name when
/// its books close, so a host with the temporal engine does not deliver a deadline that has nothing left to do.
/// </summary>
/// <docs>fundamentals/temporal/saga-deadlines</docs>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.cs</code-under-test>
public class SagaDeadlineArmingTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _twoDays = TimeSpan.FromDays(2);

  private static (ClosingSagaService Service, ClaimTableEmitter Emitter, ManualClock Clock) _build(ILogger? logger = null) {
    var clock = new ManualClock(_start);
    var emitter = new ClaimTableEmitter(new ClaimTable(clock));
    var options = new SagaOptions { TimeProvider = clock };
    var name = $"Deadline-{Guid.CreateVersion7():N}";
    options.DeclareAbandonAfter(name, _twoDays);
    return (new ClosingSagaService(name, emitter, null, null, options, logger), emitter, clock);
  }

  // Abandons the run at its deadline and lets its quiet period pass, which closes its books.
  private static async Task _closeAsync(ClosingSagaService svc, ClaimTableEmitter emitter, ManualClock clock) {
    clock.Advance(_twoDays);
    var deadline = emitter.Published.OfType<SagaAbandonDeadlineEvent>().Single();
    _ = await svc.AbandonAtDeadlineAsync(deadline, CancellationToken.None);
    var tick = emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Last();
    clock.Advance(TimeSpan.FromSeconds(30));
    _ = await svc.TryRecoverViaWatchdogTickAsync(tick, CancellationToken.None);
  }

  [Test]
  public async Task ARun_ArmsItsAbandonDeadlineByName_AndCancelsItByThatNameWhenItsBooksCloseAsync() {
    var (svc, emitter, clock) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());

    await svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    await svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    var armed = emitter.DeadlinesArmed.ToList();
    var canceledWhileOpen = emitter.DeadlinesCanceled.ToList();
    await _closeAsync(svc, emitter, clock);

    await Assert.That(armed.Single()).IsEqualTo((ctx.SagaId, SagaDeadlineGuard.ABANDON_DEADLINE, _start + _twoDays))
      .Because("armed once, under the run's deadline claim, for its initiation plus its timeframe");
    await Assert.That(SagaDeadlineGuard.ABANDON_DEADLINE).IsEqualTo("abandon").Because("the name is part of the stored schedule's key");
    await Assert.That(canceledWhileOpen).IsEmpty();
    await Assert.That(emitter.Published.OfType<SagaClosedEvent>().Count()).IsEqualTo(1);
    await Assert.That(emitter.DeadlinesCanceled.Single()).IsEqualTo((ctx.SagaId, SagaDeadlineGuard.ABANDON_DEADLINE))
      .Because("the instance that closed the books cancels the deadline");
  }

  [Test]
  public async Task ACancelThatFails_IsLogged_AndTheBooksStillCloseAsync() {
    var logger = new SagaCancelTests.CapturingLogger();
    var (svc, emitter, clock) = _build(logger);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    emitter.CancelDeadlineFails = new InvalidOperationException("database down");

    await _closeAsync(svc, emitter, clock);

    await Assert.That(emitter.Published.OfType<SagaClosedEvent>().Count()).IsEqualTo(1)
      .Because("a deadline that still arrives finds the run closed and does nothing, so the close does not depend on the cancel");
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("could not be canceled", StringComparison.Ordinal)
        && e.Message.Contains(svc.Name, StringComparison.Ordinal))).IsEqualTo(1);
  }

  [Test]
  public async Task ACancelThatTimesOutOnItsOwn_IsLoggedToo_AndTheBooksStillCloseAsync() {
    var logger = new SagaCancelTests.CapturingLogger();
    var (svc, emitter, clock) = _build(logger);
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    // Canceled by something other than the caller: a command timeout, not the host stopping.
    emitter.CancelDeadlineFails = new OperationCanceledException("the statement timed out");

    await _closeAsync(svc, emitter, clock);

    await Assert.That(emitter.Published.OfType<SagaClosedEvent>().Count()).IsEqualTo(1);
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("could not be canceled", StringComparison.Ordinal)))
      .IsEqualTo(1).Because("only the caller's own cancellation stops the close");
  }

  [Test]
  public async Task ACancelInterruptedByTheCallersCancellation_IsNotSwallowedAsync() {
    var (svc, emitter, clock) = _build();
    var ctx = new SagaContext(Guid.CreateVersion7(), Guid.CreateVersion7());
    await svc.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    clock.Advance(_twoDays);
    _ = await svc.AbandonAtDeadlineAsync(emitter.Published.OfType<SagaAbandonDeadlineEvent>().Single(), CancellationToken.None);
    var tick = emitter.Published.OfType<SagaCompletionWatchdogTickEvent>().Last();
    clock.Advance(TimeSpan.FromSeconds(30));
    using var stopping = new CancellationTokenSource();
    emitter.CancelDeadlineFails = new OperationCanceledException(stopping.Token);
    emitter.BeforeCancelDeadline = stopping.Cancel;

    await Assert.That(() => svc.TryRecoverViaWatchdogTickAsync(tick, stopping.Token)).Throws<OperationCanceledException>();
  }
}
