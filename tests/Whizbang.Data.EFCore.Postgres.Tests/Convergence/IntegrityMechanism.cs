// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The integrity mechanisms (#3010): the parts of the engine that move stream-integrity state. Each is driven by one or more
/// engine entry points, derived from the shipped assemblies, and the era matrix holds a row for every mechanism and
/// historical data era.
/// </summary>
internal enum IntegrityMechanism {
  /// <summary>Digest folds: stream buckets, type and window folds, epoch closure and sealed epochs, on both sides.</summary>
  Folds,

  /// <summary>The origin's checkpoint: the head it announces, which every consumer's audit compares up to.</summary>
  Checkpoint,

  /// <summary>The audit: the windowed compare, the drill-down to streams, the seal's advance and the narrowed re-answer
  /// toward the first unproven position (#2865).</summary>
  AuditSealAndReAnswer,

  /// <summary>Repair: the ledger of deficits, the paced drain that asks for them, the origin's redelivery and the consumer's
  /// receipt and reconcile of the redelivered events.</summary>
  RepairAndRedelivery,

  /// <summary>The idle ledger re-check: given-up rows re-armed, healed by proof, or re-asked.</summary>
  Recheck,

  /// <summary>The origin-position fill: received events held without their origin's position are asked for it.</summary>
  PositionFill,

  /// <summary>Placement: legacy composite children placed at the origin's copy, and events purged before positions were
  /// kept placed by verification.</summary>
  Placement,

  /// <summary>Exclusion: events taken out of integrity, by an operator's request or by rule.</summary>
  Exclusion,

  /// <summary>
  /// The local rebuild (#3169): the audit's local half finds the settled streams a registered perspective never folded
  /// (LOCAL coverage gaps) and rebuilds a few of them per audit, in this service, never through the transport (#2344).
  /// </summary>
  LocalRebuild,
}
