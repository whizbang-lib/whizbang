// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.Sagas;

/// <summary>
/// Asks the service that owns a saga run to cancel it: the cross-service form of <c>CancelSagaAsync</c>.
/// </summary>
/// <remarks>
/// <para>
/// A run belongs to the service that registers its saga: its claims, outbox and projection live in that service's
/// store. Another service cancels it by sending this command, routed like any command; the owning service's generated
/// receptor (for a <c>[Saga]</c>) or the framework's router (for a saga service registered with <c>AddSagaService</c>)
/// cancels the run. The framework never reaches into another service's store.
/// </para>
/// <para>
/// A run that the cancel decided, or that a cancel already decided, completes the command and answers
/// <see cref="SagaCancelAccepted"/>. A run another ending won first (it committed, failed, completed or was abandoned)
/// refuses it with <see cref="SagaRunClosedException"/>, so the sender receives <c>CommandRefused</c> with code
/// <c>saga-run-closed</c>. Every saga host receives the command until it is routed to its owner alone (#2740); a host
/// that does not own the saga drops it without answering, so a cancel naming a saga no host owns gets no answer and the
/// sender times out. The run's end arrives as <see cref="SagaRolledBackEvent"/> and <see cref="SagaClosedEvent"/>.
/// </para>
/// </remarks>
/// <param name="SagaName">The saga the run belongs to, as declared in <c>[Saga("Name")]</c>.</param>
/// <param name="SagaId">The run's stream id.</param>
/// <param name="EntityId">The run's entity id.</param>
/// <param name="Reason">Why the run is canceled, for the compensators and the audit trail. Required.</param>
/// <docs>fundamentals/sagas/closing-the-books#canceling-from-another-service</docs>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_AcceptedRun_RespondsAcceptedAsync</tests>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_FinalRun_IsRefusedWithSagaRunClosedAsync</tests>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_TwoHostsWithDifferentSagas_ExactlyOneAnswersAndNoneRefusesAsync</tests>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_HandWrittenSaga_RoutesThroughTheParticipantAsync</tests>
[PinnedId("41d93ba4-84c1-42b9-a103-4c117eca8a3f")]
public sealed record CancelSagaCommand(string SagaName, Guid SagaId, Guid EntityId, string Reason) : ICommand;
