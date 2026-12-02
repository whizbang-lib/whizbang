// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;

namespace Whizbang.Sagas;

/// <summary>
/// Refuses to start a saga run over again while the run it would replace is not closed, so two runs of the same work
/// never overlap.
/// </summary>
/// <remarks>
/// A <see cref="CommandRefusedException"/> with code <see cref="CODE"/>: an operator command asking for a start-over
/// completes with no retry and no dead letter, and the sender learns why from the code. A local caller gets the
/// exception.
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#starting-over</docs>
/// <docs>operations/diagnostics/error-reference#saga-run-open</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaStartOverTests.cs:StartOver_OpenRun_IsRefusedAsync</tests>
/// <param name="sagaName">The name of the saga the run belongs to.</param>
/// <param name="sagaId">The run's stream id.</param>
/// <param name="state">Where the run stands.</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
  Justification = "A refusal always names the saga and the run it refuses; a constructor without them would build one that cannot say what was refused.")]
public sealed class SagaRunOpenException(string sagaName, Guid sagaId, SagaRunState state)
  : CommandRefusedException(CODE, $"Saga '{sagaName}' run {sagaId} is {state}, not closed; it can be started over only once its books are closed.") {

  /// <summary>The refusal code a start-over of a run that is not closed carries.</summary>
  public const string CODE = "saga-run-open";

  /// <summary>The name of the saga the run belongs to.</summary>
  public string SagaName { get; } = sagaName;

  /// <summary>The run's stream id.</summary>
  public Guid SagaId { get; } = sagaId;

  /// <summary>Where the run stood when the start-over was refused.</summary>
  public SagaRunState State { get; } = state;
}
