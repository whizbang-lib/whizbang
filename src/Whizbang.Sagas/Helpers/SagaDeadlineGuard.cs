// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas.Helpers;

/// <summary>
/// The claim-key convention for a run's abandon deadline: <c>"saga-deadline:{sagaName}:{sagaId}"</c>.
/// </summary>
/// <remarks>
/// The deadline (<see cref="SagaAbandonDeadlineEvent"/>) is published under this claim, so it is armed once per run
/// however often the run's initiation is redelivered or a watchdog tick arms it for a run open before this release.
/// A spent claim: pruned with the saga's other spent claims after <c>SagaOptions.ClaimRetention</c>.
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaAbandonmentTests.cs:Deadline_ArmedOnceAcrossRedeliveredInitiationAsync</tests>
public static class SagaDeadlineGuard {

  /// <summary>
  /// The name of a run's abandon deadline in the saga deadline scheduler (#3412): with the run's stream it is the key of
  /// the deadline's schedule, so arming it again moves it and it is canceled by name.
  /// </summary>
  /// <docs>fundamentals/temporal/saga-deadlines</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaDeadlineArmingTests.cs:ARun_ArmsItsAbandonDeadlineByName_AndCancelsItByThatNameWhenItsBooksCloseAsync</tests>
  public const string ABANDON_DEADLINE = "abandon";

  /// <summary>Builds the deadline claim key for a run.</summary>
  /// <param name="sagaName">The saga's name.</param>
  /// <param name="sagaId">The run's stream id.</param>
  /// <returns>The claim key.</returns>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  public static string ClaimKey(string sagaName, Guid sagaId) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    return $"saga-deadline:{sagaName}:{sagaId}";
  }
}
