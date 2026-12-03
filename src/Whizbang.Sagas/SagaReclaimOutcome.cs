// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas;

/// <summary>What one delivery of a run's <see cref="SagaReclaimDueEvent"/> did.</summary>
/// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
public enum SagaReclaimOutcome {
  /// <summary>The run's progress was reclaimed (or already had been).</summary>
  Reclaimed = 0,

  /// <summary>The saga's disposition is now <see cref="SagaProgressDisposition.Keep"/>: nothing was reclaimed or scheduled.</summary>
  Kept = 1,

  /// <summary>The bookkeeping does not prove the run closed for the grace yet; the trigger was published again for when it will.</summary>
  NotYetEligible = 2,

  /// <summary>A guard of the removal deferred it (unprocessed work, a hold, debug mode); the trigger was published again after the retry backoff.</summary>
  Deferred = 3,

  /// <summary>The run has no closed claim: nothing was reclaimed and nothing is scheduled.</summary>
  NotClosed = 4,

  /// <summary>The run's stream holds no closing event to keep: nothing was reclaimed and nothing is scheduled.</summary>
  NoClosingEvent = 5,

  /// <summary>No closed-run reclaimer is registered (no Postgres driver): nothing was reclaimed and nothing is scheduled.</summary>
  Unsupported = 6,
}
