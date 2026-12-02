// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// #2742: when the idle ledger re-check gives a ledger row repair gave up on (marked unhealable or exhausted, or at
/// <see cref="MaxRepairAttempts"/>) a fresh repair ladder, so the origin is asked again. A row gave up at the latest of
/// its exhausted mark, its unhealable mark and its last repair; it is re-armed once <see cref="FirstWait"/> has passed
/// since then, and each re-arm it has already had doubles that wait, up to <see cref="MaxWait"/>. A row that gives up
/// again after a re-arm therefore waits progressively longer, never longer than the cap, so a repairable gap is asked for
/// again without the row bouncing between asking and giving up. A row still being repaired (under the budget, or with an
/// answer still awaited) is never re-armed.
/// </summary>
/// <param name="MaxRepairAttempts">A row at this many repair attempts has given up, marked or not
/// (<see cref="StreamIntegrityOptions.MaxRepairAttemptsPerBucket"/>).</param>
/// <param name="FirstWait">The wait after a row gives up before its first re-arm
/// (<see cref="StreamIntegrityOptions.GivenUpRearmAfterMinutes"/>).</param>
/// <param name="MaxWait">The longest wait between giving up and a re-arm, however often the row was re-armed
/// (<see cref="StreamIntegrityOptions.GivenUpRearmMaxMinutes"/>).</param>
/// <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityGivenUpRearmSqlTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/LedgerRecheckWorkerTests.cs:RecheckTick_ClaimsReArmRowsRepairGaveUpOn_OnTheConfiguredBackOffAsync</tests>
public readonly record struct IntegrityGivenUpRearm(int MaxRepairAttempts, TimeSpan FirstWait, TimeSpan MaxWait) {
  /// <summary>The re-arm the options configure: their attempt budget and their back-off.</summary>
  /// <param name="options">The stream integrity options.</param>
  /// <returns>The re-arm for the idle ledger re-check's claims.</returns>
  /// <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/LedgerRecheckWorkerTests.cs:RecheckTick_ClaimsReArmRowsRepairGaveUpOn_OnTheConfiguredBackOffAsync</tests>
  public static IntegrityGivenUpRearm From(StreamIntegrityOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    return new IntegrityGivenUpRearm(
      options.MaxRepairAttemptsPerBucket,
      TimeSpan.FromMinutes(options.GivenUpRearmAfterMinutes),
      TimeSpan.FromMinutes(options.GivenUpRearmMaxMinutes));
  }
}
