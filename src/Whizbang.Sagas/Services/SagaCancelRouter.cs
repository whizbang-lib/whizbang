// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core;

namespace Whizbang.Sagas.Services;

/// <summary>
/// Delivers a <see cref="CancelSagaCommand"/> to the hand-written saga service it names, and refuses one naming a saga
/// this service does not host.
/// </summary>
/// <remarks>
/// <para>
/// The command is framework-owned and shared by every saga, so the router matches on its saga name, in a scope of its
/// own per delivery. A saga declared with <c>[Saga]</c> answers through its own generated receptor and is deliberately
/// not a participant here; the router recognizes it by its declared abandon timeframe, which every <c>[Saga]</c>
/// registers, and leaves the command to it.
/// </para>
/// <para>
/// A command naming neither is refused with <see cref="SagaUnknownException"/> (<c>saga-unknown</c>): the sender sent
/// it to a service that does not own the run, and nothing here can cancel it.
/// </para>
/// </remarks>
/// <param name="scopeFactory">Creates the scope each delivery runs in.</param>
/// <docs>fundamentals/sagas/closing-the-books#canceling-from-another-service</docs>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_HandWrittenSaga_RoutesThroughTheParticipantAsync</tests>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_UnknownSaga_IsRefusedWithSagaUnknownAsync</tests>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_GeneratedSaga_IsLeftToItsOwnReceptorAsync</tests>
public sealed class SagaCancelRouter(IServiceScopeFactory scopeFactory) : IReceptor<CancelSagaCommand> {

  /// <inheritdoc/>
  /// <exception cref="SagaUnknownException">This service hosts no saga of the command's name.</exception>
  public async ValueTask HandleAsync(CancelSagaCommand message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);

    await using var scope = scopeFactory.CreateAsyncScope();
    var participant = scope.ServiceProvider.GetServices<ISagaWatchdogParticipant>()
      .FirstOrDefault(p => string.Equals(p.SagaName, message.SagaName, StringComparison.Ordinal));
    if (participant is not null) {
      await participant.CancelAsync(message, cancellationToken).ConfigureAwait(false);
      return;
    }
    if (SagaAbandonRegistry.For(message.SagaName) is null) {
      throw new SagaUnknownException(message.SagaName);
    }
  }
}
