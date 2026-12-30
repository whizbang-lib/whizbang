// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.RunRequests;

/// <summary>
/// The names of the integrity checks and worker passes the framework registers for on-demand runs (#3290). The registered
/// actions are the authority; these constants are the spellings the framework's own registrations use.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#kinds-and-names</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/RunRequests/RunNowActionsTests.cs</tests>
public static class RunNowActionNames {
  /// <summary>Integrity: one checkpoint emission.</summary>
  public const string CHECKPOINT = "checkpoint";

  /// <summary>Integrity: one audit cycle (the local half, then a manifest ask of each origin).</summary>
  public const string DEEP_AUDIT = "deep-audit";

  /// <summary>Integrity: an audit cycle that runs the full-history compare.</summary>
  public const string FULL_HISTORY_COMPARE = "full-history-compare";

  /// <summary>Integrity: the sealed-history re-check.</summary>
  public const string SEAL_RECHECK = "seal-recheck";

  /// <summary>Integrity: one re-check of stale repair-ledger rows.</summary>
  public const string LEDGER_RECHECK = "ledger-recheck";

  /// <summary>Integrity: one drain of the repair queue.</summary>
  public const string REPAIR_DRAIN = "repair-drain";

  /// <summary>Integrity: one drain of the recorded integrity deliveries.</summary>
  public const string INTEGRITY_DELIVERY = "integrity-delivery";

  /// <summary>Integrity: one pass of the origin re-attribution walk.</summary>
  public const string ORIGIN_REATTRIBUTION = "origin-reattribution";

  /// <summary>Worker: one dead-letter recovery scan.</summary>
  public const string DEAD_LETTER_RECOVERY = "dead-letter-recovery";

  /// <summary>Worker: one drain of the transport's dead-letter queues.</summary>
  public const string TRANSPORT_DEAD_LETTER_DRAIN = "transport-dead-letter-drain";

  /// <summary>Worker: one subscription backfill tick with a full pacing bucket.</summary>
  public const string SUBSCRIPTION_BACKFILL = "subscription-backfill";

  /// <summary>Worker: one subject retention sweep.</summary>
  public const string SUBJECT_RETENTION = "subject-retention";

  /// <summary>Worker: one durable-signal retention sweep.</summary>
  public const string DURABLE_SIGNAL_RETENTION = "durable-signal-retention";

  /// <summary>Worker: one orphan-inbox purge (registered only where the janitor is).</summary>
  public const string ORPHAN_INBOX_JANITOR = "orphan-inbox-janitor";

  /// <summary>Worker: one refresh of the backlog-age reading.</summary>
  public const string BACKLOG_AGE_READING = "backlog-age-reading";

  /// <summary>Worker: one refresh of the sequence-hold reading.</summary>
  public const string SEQUENCE_HOLD_READING = "sequence-hold-reading";

  /// <summary>Worker: perform the recorded table rewrites now, inside the maintenance window only.</summary>
  public const string TABLE_REWRITE = "table-rewrite";
}
