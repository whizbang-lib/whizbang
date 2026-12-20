// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// #3219: what one drain of the sealed-epoch refold queue did, and what still waits in it. A commit that writes into a
/// sealed digest epoch while another transaction holds that epoch's lock queues the refold instead of waiting for the lock
/// (#3205); <see cref="IWorkCoordinator.DrainSealedEpochRefoldsAsync"/> drains the queue on every maintenance tick and
/// answers with this reading, which the maintenance worker publishes to its gauges and counters.
/// </summary>
/// <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
public sealed record SealedEpochRefoldDrain {
  /// <summary>No reading: the engine keeps no refold queue, or the drain failed.</summary>
  public static SealedEpochRefoldDrain NotReported { get; } = new();

  /// <summary>Whether the drain ran and this is its reading.</summary>
  public bool Reported { get; init; }

  /// <summary>The queued epochs this drain took off the queue, whether or not their fold had drifted.</summary>
  public int Drained { get; init; }

  /// <summary>Of <see cref="Drained"/>, the epochs whose fold had drifted and was rewritten.</summary>
  public int Refolded { get; init; }

  /// <summary>The distinct epochs still queued after the drain.</summary>
  public long Waiting { get; init; }

  /// <summary>How long, in seconds, the oldest entry still queued has waited; null when nothing waits.</summary>
  public double? OldestAgeSeconds { get; init; }

  /// <summary>
  /// The epochs still queued that were queued longer ago than the drain's stale bound: a queue that is not draining. It is
  /// also recorded as the service's health fact
  /// <see cref="Whizbang.Core.Observability.IntegrityHealthFacts.SEALED_EPOCH_REFOLDS_UNDRAINED"/>.
  /// </summary>
  public long Undrained { get; init; }
}
