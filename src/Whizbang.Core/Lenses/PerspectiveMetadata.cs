// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Lenses;

/// <summary>
/// Event metadata stored in perspective rows.
/// Contains information about the event that created/updated this perspective.
/// Stored as JSONB/JSON in metadata column.
/// </summary>
/// <remarks>
/// <para>
/// <strong>EF Core 10 Compatibility:</strong>
/// This type is a <c>class</c> (not <c>record</c>) with default values to enable
/// <c>ComplexProperty().ToJson()</c> mapping. Records have generated copy-constructors
/// that can cause NullReferenceException in EF Core query materialization.
/// </para>
/// </remarks>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_StoresDefaultMetadataAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs</tests>
public class PerspectiveMetadata {
  /// <summary>
  /// Parameterless constructor for EF Core ComplexProperty materialization.
  /// </summary>
  public PerspectiveMetadata() { }

  /// <summary>
  /// Fully qualified event type name (e.g., "ECommerce.Contracts.Events.OrderCreatedEvent").
  /// Used to filter perspectives by event source.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_StoresDefaultMetadataAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs</tests>
  public string EventType { get; set; } = string.Empty;

  /// <summary>
  /// Unique identifier for the event.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_StoresDefaultMetadataAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs</tests>
  public string EventId { get; set; } = string.Empty;

  /// <summary>
  /// When the event occurred.
  /// Useful for time-range queries (e.g., orders created in last 30 days).
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_StoresDefaultMetadataAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs</tests>
  public DateTime Timestamp { get; set; }

  /// <summary>
  /// Correlation ID for distributed tracing.
  /// Links related events across service boundaries.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs</tests>
  public string? CorrelationId { get; set; }

  /// <summary>
  /// Causation ID (the event that caused this event).
  /// Builds event causality chains.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs</tests>
  public string? CausationId { get; set; }

  /// <summary>
  /// <c>wh_event_store.commit_sequence</c> of the last applied event. Monotonic per database,
  /// stamped at commit completion (slice 26). When both this and an incoming event's local
  /// commit_sequence are present, the runner's idempotency filter compares commit_sequence
  /// instead of event_id — needed because UUIDv7 event_ids can invert under concurrent
  /// emission while commit_sequence cannot.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertAsync_WithMetadata_PersistsCommitSequenceForOrderedIdempotencyAsync</tests>
  public long? CommitSequence { get; set; }

  /// <summary>
  /// The record's life (#3028, #3063): the id of the event that started it, the stream's first or a Resurrect. Stable
  /// across a delete and an undelete, so a collective's stamp on the record names it whatever deleted it since. Null on a
  /// record written before life ids were recorded.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events</docs>
  public string? LifeId { get; set; }

  /// <summary>
  /// The events applied to the stream since its newest snapshot was taken on the perspective's interval (#3360). The
  /// runner carries it forward in each row write, which is what makes
  /// <see cref="Perspectives.PerspectiveSnapshotOptions.SnapshotEveryNEvents"/> hold across drains, instances and restarts
  /// with no read or write of its own. Null on a record written before the count was recorded, or while the perspective
  /// takes no snapshots: counting then starts at the stream's next event.
  /// </summary>
  /// <docs>fundamentals/perspectives/snapshots#the-interval</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseSnapshotIntervalTests.cs:EventsThatArriveOnePerDrain_AreSnapshottedAtEveryIntervalAsync</tests>
  public int? EventsSinceSnapshot { get; set; }
}
