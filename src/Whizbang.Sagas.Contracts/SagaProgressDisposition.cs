// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas;

/// <summary>
/// What happens to a closed saga run's progress (its item events and the lifecycle events before its closing event) once
/// its books have been closed for the reclaim grace.
/// </summary>
/// <remarks>
/// Declared per saga on <c>[Saga]</c> (<c>Progress = SagaProgressDisposition.Archive</c>) or in configuration
/// (<c>Whizbang:Sagas:Types:&lt;SagaName&gt;:ProgressDisposition</c>), configuration winning. Whatever the disposition, the
/// run's closing event and its projection row remain, and nothing is touched until the run's own bookkeeping proves it
/// closed for the grace.
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
public enum SagaProgressDisposition {
  /// <summary>The default: item streams are purged and the saga stream is truncated to its closing event.</summary>
  Delete = 0,

  /// <summary>
  /// Item streams are sealed and archived by the scheduled stream disposition, and the saga stream's prefix is archived,
  /// so a rebuild can still read them.
  /// </summary>
  Archive = 1,

  /// <summary>Nothing is reclaimed: no reclaim is scheduled when the run closes.</summary>
  Keep = 2,
}
