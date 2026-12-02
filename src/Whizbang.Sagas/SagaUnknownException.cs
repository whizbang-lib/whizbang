// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;

namespace Whizbang.Sagas;

/// <summary>
/// Refuses a <see cref="CancelSagaCommand"/> naming a saga this service does not host: a command refusal with code
/// <see cref="CODE"/>, so the sender receives <c>CommandRefused</c> and nothing is retried or dead-lettered.
/// </summary>
/// <param name="sagaName">The saga the command named.</param>
/// <docs>fundamentals/sagas/closing-the-books#canceling-from-another-service</docs>
/// <docs>operations/diagnostics/error-reference#saga-unknown</docs>
/// <tests>tests/Whizbang.Sagas.Component.Tests/SagaCancelCommandTests.cs:CancelCommand_UnknownSaga_IsRefusedWithSagaUnknownAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
  Justification = "A refusal always names the saga it refuses; a constructor without it would build one that cannot say what was refused.")]
public sealed class SagaUnknownException(string sagaName)
  : CommandRefusedException(CODE, $"This service hosts no saga '{sagaName}'; send the command to the service that registers it.") {

  /// <summary>The refusal code of a command naming a saga this service does not host.</summary>
  public const string CODE = "saga-unknown";

  /// <summary>The saga the command named.</summary>
  public string SagaName { get; } = sagaName;
}
