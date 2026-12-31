// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Observability;

/// <summary>
/// The streams an end-of-life policy or a finished grace says should go, that the disposition step has not reached yet
/// (#3378), counted up to a cap.
/// </summary>
/// <param name="Waiting">The streams, at most the cap; when the count stopped there, there are at least that many.</param>
/// <param name="OldestDueAt">When the one that came due first did; null when none waits, or none that came due at a known time
/// (a version cap and a tenant byte cap name no time). With a count that stopped at the cap, the oldest of those counted.</param>
/// <docs>operations/observability/metrics#stream-end-of-life</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/MaintenanceMetricsDispositionTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamPolicyBacklogSqlTests.cs</tests>
public sealed record StreamDispositionBacklog(PendingRows Waiting, DateTimeOffset? OldestDueAt);

/// <summary>
/// The <c>outcome</c> tag of <c>whizbang.maintenance.stream_disposition.streams</c> and <c>.events</c> (#3378): what the
/// step did with a stream.
/// </summary>
/// <docs>operations/observability/metrics#stream-end-of-life</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionStepTests.cs</tests>
public static class StreamDispositionOutcome {
  /// <summary>The whole stream was archived.</summary>
  public const string ARCHIVED = "archived";

  /// <summary>The whole stream was purged, a crypto-shredded one included.</summary>
  public const string PURGED = "purged";

  /// <summary>The compaction handler ran and the stream was then purged.</summary>
  public const string COMPACTED = "compacted";

  /// <summary>A version cap cut the stream's prefix, archiving or discarding it; the stream stays.</summary>
  public const string TRUNCATED = "truncated";
}

/// <summary>
/// The <c>reason</c> tag of <c>whizbang.maintenance.stream_disposition.put_off</c> (#3378), beside the statuses an archive
/// store (<see cref="Archival.ArchiveStatus"/>) or a prefix truncate answers with, which are used as they are.
/// </summary>
/// <docs>operations/observability/metrics#stream-end-of-life</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionStepTests.cs</tests>
public static class StreamPutOffReason {
  /// <summary>The destruction hook canceled it.</summary>
  public const string HOOK_CANCELED = "hook_canceled";

  /// <summary>The destruction hook deferred it to a time of its own.</summary>
  public const string HOOK_DEFERRED = "hook_deferred";

  /// <summary>A key one of its events is sealed under is not destroyed, or cannot be checked.</summary>
  public const string KEYS_LIVE = "keys_live";

  /// <summary>It was appended to after a policy picked it, so it is left open.</summary>
  public const string APPENDED_SINCE = "appended_since";

  /// <summary>Its disposition needs a service the host does not register.</summary>
  public const string UNAVAILABLE = "unavailable";

  /// <summary>The book-closing handler was not ready.</summary>
  public const string BOOKS_NOT_PREPARED = "books_not_prepared";

  /// <summary>Its books were not closed: it was appended to meanwhile, or is sealed or archived already.</summary>
  public const string BOOKS_NOT_CLOSED = "books_not_closed";

  /// <summary>It is a run that has not ended.</summary>
  public const string RUN_OPEN = "run_open";

  /// <summary>It is a run that ended, with a message of its stream still waiting.</summary>
  public const string RUN_WORK_PENDING = "run_work_pending";

  /// <summary>Its disposition failed; the log says why.</summary>
  public const string FAILED = "failed";
}
