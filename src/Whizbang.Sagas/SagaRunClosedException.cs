// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;

namespace Whizbang.Sagas;

/// <summary>
/// Refuses new work on a saga run whose ending is decided (final) or whose books are closed: an item starting or
/// finishing, an item reset, a dispatch record, a re-drive, or a second initiation of the same run.
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="CommandRefusedException"/> with code <see cref="CODE"/>, so inside a receptor it is a business outcome,
/// not a failure: the command completes with no retry and no dead letter, anything the receptor queued before refusing
/// is dropped, and the sender gets <see cref="CommandRefused"/> with the code to branch on. A local caller gets the
/// exception.
/// </para>
/// <para>
/// That is what an item that starts after a cancel or after the run's deadline, or finishes after one, needs: it does
/// no work, nobody retries it, and what it queued never lands after the compensators ran.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#refusing-new-work</docs>
/// <docs>operations/diagnostics/error-reference#saga-run-closed</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaRefusalTests.cs:SagaRunClosedException_IsACommandRefusalWithTheSagaCodeAsync</tests>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaRefusalTests.cs:ItemStart_AfterFinality_IsRefusedWithoutRetryOrDeadLetterAsync</tests>
/// <param name="sagaName">The name of the saga the run belongs to.</param>
/// <param name="sagaId">The run's stream id.</param>
/// <param name="isClosed">
/// <see langword="true"/> when the run's books are closed; <see langword="false"/> while it is final but not yet closed.
/// </param>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
  Justification = "A refusal always names the saga and the run it refuses; a constructor without them would build one that cannot say what was refused.")]
public sealed class SagaRunClosedException(string sagaName, Guid sagaId, bool isClosed)
  : CommandRefusedException(CODE, _reason(sagaName, sagaId, isClosed)) {

  /// <summary>The refusal code every refusal of new work on a final or closed run carries.</summary>
  public const string CODE = "saga-run-closed";

  /// <summary>The name of the saga the run belongs to.</summary>
  public string SagaName { get; } = sagaName;

  /// <summary>The run's stream id.</summary>
  public Guid SagaId { get; } = sagaId;

  /// <summary>Whether the run's books are closed; <see langword="false"/> while it is final but not yet closed.</summary>
  public bool IsClosed { get; } = isClosed;

  private static string _reason(string sagaName, Guid sagaId, bool isClosed) => isClosed
    ? $"Saga '{sagaName}' run {sagaId} is closed and accepts no new work; start a new run instead."
    : $"Saga '{sagaName}' run {sagaId} has decided how it ends and accepts no new work.";
}
