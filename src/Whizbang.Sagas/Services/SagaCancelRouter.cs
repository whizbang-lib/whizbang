// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core;

namespace Whizbang.Sagas.Services;

/// <summary>
/// Delivers a <see cref="CancelSagaCommand"/> to the hand-written saga service it names, and drops one for a saga this
/// service does not own.
/// </summary>
/// <remarks>
/// <para>
/// The command is framework-owned and shared by every saga, so the router matches on its saga name, in a scope of its
/// own per delivery. A saga declared with <c>[Saga]</c> answers through its own generated receptor and is deliberately
/// not a participant here.
/// </para>
/// <para>
/// Every saga host subscribes to the command, so every one receives each cancel until commands are routed to their
/// owner alone (#2740). A host that does not own the named saga therefore drops it: the command completes, nothing is
/// refused, and a Debug line names the saga. Only the owner answers, so the sender gets one answer; a cancel naming a saga
/// no host owns gets none, and the sender times out.
/// </para>
/// </remarks>
/// <param name="scopeFactory">Creates the scope each delivery runs in.</param>
/// <param name="logger">Receives the Debug line for a command this service does not own.</param>
/// <docs>fundamentals/sagas/closing-the-books#canceling-from-another-service</docs>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_HandWrittenSaga_RoutesThroughTheParticipantAsync</tests>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_NonOwner_CompletesWithoutRefusingAndLogsAtDebugAsync</tests>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_TwoHostsWithDifferentSagas_ExactlyOneAnswersAndNoneRefusesAsync</tests>
public sealed partial class SagaCancelRouter(IServiceScopeFactory scopeFactory, ILogger<SagaCancelRouter> logger) : IReceptor<CancelSagaCommand> {

  /// <inheritdoc/>
  public async ValueTask HandleAsync(CancelSagaCommand message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);

    await using var scope = scopeFactory.CreateAsyncScope();
    var participant = scope.ServiceProvider.GetServices<ISagaWatchdogParticipant>()
      .FirstOrDefault(p => string.Equals(p.SagaName, message.SagaName, StringComparison.Ordinal));
    if (participant is null) {
      LogNotOwned(logger, message.SagaName, message.SagaId, null);
      return;
    }
    await participant.CancelAsync(message, cancellationToken).ConfigureAwait(false);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Cancel of {SagaName} run {SagaId} dropped: no saga service registered here owns {SagaName}; a [Saga] of that name answers through its own receptor")]
  private static partial void LogNotOwned(ILogger logger, string SagaName, Guid SagaId, Exception? exception);
}
