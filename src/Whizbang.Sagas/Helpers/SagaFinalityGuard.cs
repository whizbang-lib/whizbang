// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas.Helpers;

/// <summary>
/// The run's finality claim: the one claim that decides how a run ends, and the holder id each ending
/// takes it under.
/// </summary>
/// <remarks>
/// <para>
/// The key is the completion claim's, <c>"saga-completed:{sagaName}:{sagaId}"</c>
/// (<see cref="SagaCompletionGuard"/>): an instance of an earlier release still completes runs under it during
/// a rolling deploy, so a new key would let it and a newer instance both decide one run.
/// </para>
/// <para>
/// Every ending takes the claim under a holder id that names it, derived from the saga, the run and the
/// ending (a name-based UUID, so the same ending of the same run always has the same holder). A caller
/// that loses the claim reads the holder back and learns which ending won, and the watchdog finishes the
/// follow-ups of a run whose winner died before them. A holder that names no ending (one taken by an
/// earlier release, or by a dispatcher that does not record holders) is "cannot tell", never a guess.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#one-claim-decides-how-a-run-ends</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:CompletionLoser_HolderIsACompletion_FinishesTheFollowUpsAndClosesAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/SagaClosingTests.cs:CompletionLoser_HolderUnknown_PublishesNothingAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/Services/TryRecoverViaWatchdogTickAsyncTests.cs:FinalUnclosedRun_TickReadsTheHolderAndFinishesThatDecisionAsync</tests>
public static class SagaFinalityGuard {

  /// <summary>The namespace the holder ids are derived under.</summary>
  private static readonly Guid _holderNamespace = Guid.Parse("4f3d9b1e-6a2c-4c8e-b7d5-0e9a1f2c3b4d");

  /// <summary>The endings that take the finality claim.</summary>
  private static readonly SagaStatus[] _endings = [SagaStatus.Completed, SagaStatus.CompletedWithFailures, SagaStatus.Failed, SagaStatus.Canceled, SagaStatus.Abandoned];

  /// <summary>Builds the finality claim key for a run: the completion claim key.</summary>
  /// <param name="sagaName">The name of the saga the run belongs to.</param>
  /// <param name="sagaId">The run's stream id.</param>
  /// <returns>The claim key.</returns>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  public static string ClaimKey(string sagaName, Guid sagaId) => SagaCompletionGuard.ClaimKey(sagaName, sagaId);

  /// <summary>The holder id an ending takes a run's finality claim under.</summary>
  /// <param name="sagaName">The name of the saga the run belongs to.</param>
  /// <param name="sagaId">The run's stream id.</param>
  /// <param name="ending">How the run ends.</param>
  /// <returns>The holder id: the same for the same saga, run and ending, different for any other.</returns>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  public static Guid HolderId(string sagaName, Guid sagaId, SagaStatus ending) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    return SagaItemStreams.Of(_holderNamespace, sagaId, $"{sagaName}/finality/{(int)ending}");
  }

  /// <summary>The ending a holder id names, or <see langword="null"/> when it names none for this run.</summary>
  internal static SagaStatus? EndingOf(string sagaName, Guid sagaId, Guid? holder) {
    if (holder is not { } id) {
      return null;
    }
    foreach (var ending in _endings) {
      if (HolderId(sagaName, sagaId, ending) == id) {
        return ending;
      }
    }
    return null;
  }

  /// <summary>
  /// Whether an ending is a completion (it ran to the end, or failed fast), whose follow-ups a losing completer may
  /// finish; a cancel's and an abandonment's are their own and the watchdog's.
  /// </summary>
  internal static bool IsCompletion(SagaStatus ending) => ending is not (SagaStatus.Canceled or SagaStatus.Abandoned);

  /// <summary>
  /// Whether an ending was imposed on the run from outside (a cancel or its deadline) rather than reached by its items:
  /// it rolls back for every saga, and it closes only once the run's in-flight items are quiet.
  /// </summary>
  internal static bool IsStopped(SagaStatus ending) => ending is SagaStatus.Canceled or SagaStatus.Abandoned;

  /// <summary>Whether a status is one of the endings that take the finality claim.</summary>
  internal static bool IsEnding(SagaStatus status) => Array.IndexOf(_endings, status) >= 0;
}
