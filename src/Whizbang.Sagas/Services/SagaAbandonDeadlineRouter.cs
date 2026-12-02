// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core;

namespace Whizbang.Sagas.Services;

/// <summary>
/// Delivers each run's abandon deadline to the registered saga service that armed it, as
/// <see cref="SagaWatchdogTickRouter"/> delivers watchdog ticks.
/// </summary>
/// <remarks>
/// The deadline is framework-owned and shared by every saga, so it carries the saga's name and the router matches on
/// it, in a scope of its own per delivery. A deadline with no matching participant is left alone: a saga declared with
/// <c>[Saga]</c> receives its deadlines through its own generated receptor and is deliberately not a participant here.
/// </remarks>
/// <param name="scopeFactory">Creates the scope each delivery runs in.</param>
/// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
/// <tests>tests/Whizbang.Sagas.Component.Tests/Services/SagaWatchdogTickRoutingTests.cs:DeadlineRouter_DeliversADeadlineToTheSagaThatArmedItAsync</tests>
/// <tests>tests/Whizbang.Sagas.Component.Tests/Services/SagaWatchdogTickRoutingTests.cs:DeadlineRouter_WithNoMatchingSaga_DoesNothingAsync</tests>
public sealed class SagaAbandonDeadlineRouter(IServiceScopeFactory scopeFactory) : IReceptor<SagaAbandonDeadlineEvent> {

  /// <inheritdoc/>
  public async ValueTask HandleAsync(SagaAbandonDeadlineEvent message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);

    await using var scope = scopeFactory.CreateAsyncScope();
    var participant = scope.ServiceProvider.GetServices<ISagaWatchdogParticipant>()
      .FirstOrDefault(p => string.Equals(p.SagaName, message.SagaName, StringComparison.Ordinal));
    if (participant is not null) {
      await participant.AbandonAtDeadlineAsync(message, cancellationToken).ConfigureAwait(false);
    }
  }
}
