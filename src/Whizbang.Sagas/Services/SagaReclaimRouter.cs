// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core;

namespace Whizbang.Sagas.Services;

/// <summary>
/// Delivers each closed run's reclaim trigger to the registered saga service that scheduled it, as
/// <see cref="SagaAbandonDeadlineRouter"/> delivers abandon deadlines.
/// </summary>
/// <remarks>
/// The trigger is framework-owned and shared by every saga, so it carries the saga's name and the router matches on it, in
/// a scope of its own per delivery. A trigger with no matching participant is left alone: a saga declared with
/// <c>[Saga]</c> receives its triggers through its own generated receptor and is deliberately not a participant here.
/// </remarks>
/// <param name="scopeFactory">Creates the scope each delivery runs in.</param>
/// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
/// <tests>tests/Whizbang.Sagas.Component.Tests/Services/SagaWatchdogTickRoutingTests.cs:ReclaimRouter_DeliversATriggerToTheSagaThatScheduledItAsync</tests>
/// <tests>tests/Whizbang.Sagas.Component.Tests/Services/SagaWatchdogTickRoutingTests.cs:ReclaimRouter_WithNoMatchingSaga_DoesNothingAsync</tests>
public sealed class SagaReclaimRouter(IServiceScopeFactory scopeFactory) : IReceptor<SagaReclaimDueEvent> {

  /// <inheritdoc/>
  public async ValueTask HandleAsync(SagaReclaimDueEvent message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);

    await using var scope = scopeFactory.CreateAsyncScope();
    var participant = scope.ServiceProvider.GetServices<ISagaWatchdogParticipant>()
      .FirstOrDefault(p => string.Equals(p.SagaName, message.SagaName, StringComparison.Ordinal));
    if (participant is not null) {
      await participant.ReclaimClosedRunAsync(message, cancellationToken).ConfigureAwait(false);
    }
  }
}
