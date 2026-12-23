// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Lenses;

/// <summary>
/// Complete perspective row including model data, metadata, scope, and system fields.
/// Represents the full structure stored in perspective tables.
/// Used in LINQ queries to access any column (data, metadata, scope, created_at, etc.).
/// </summary>
/// <typeparam name="TModel">The read model type</typeparam>
/// <remarks>
/// Every member is <c>{ get; set; }</c> and none is <c>required</c> (#3176). In a native AOT build, EF Core's precompiled
/// queries materialize the row, and the generated configuration has them reach each member through its property:
/// through a backing field the precompiler names an accessor after this generic type, with a backtick, and the code does
/// not compile (upstream-workaround: dotnet/efcore#40022). Precompiled code assigns each member outside an object
/// initializer, which an <c>init</c> or <c>required</c> member refuses. Object initializers still compile.
/// </remarks>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowSettableMembersTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_WithOrderCreatedEvent_SavesOrderModelAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_StoresDefaultMetadataAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_StoresDefaultScopeAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_SetsTimestampsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_MultipleEvents_IncrementsVersionAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:GetByIdAsync_WhenModelExists_ReturnsModelAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_ReturnsIQueryable_WithCorrectTypeAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_CanFilterByDataFields_ReturnsMatchingRowsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_CanFilterByMetadataFields_ReturnsMatchingRowsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_CanFilterByScopeFields_ReturnsMatchingRowsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_CanProjectAcrossColumns_ReturnsAnonymousTypeAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_SupportsCombinedFilters_FromAllColumnsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_SupportsComplexLinqOperations_WithOrderByAndSkipTakeAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SchemaDefinitionTests.cs:PerspectiveTable_ShouldHaveCorrectSchemaAsync</tests>
public class PerspectiveRow<TModel> where TModel : class {
  /// <summary>
  /// Unique identifier for this perspective row.
  /// Typically matches the aggregate root ID (e.g., OrderId, CustomerId).
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_WithOrderCreatedEvent_SavesOrderModelAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:GetByIdAsync_WhenModelExists_ReturnsModelAsync</tests>
  public Guid Id { get; set; }

  /// <summary>
  /// The denormalized read model data.
  /// Stored as JSONB in PostgreSQL, JSON in SQL Server.
  /// Contains all queryable business data.
  /// </summary>
  /// <remarks>
  /// Uses <c>set</c> accessor (not <c>init</c>) to allow in-place updates during perspective upserts.
  /// This avoids EF Core tracking issues with complex type collections when doing remove+add patterns.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_WithOrderCreatedEvent_SavesOrderModelAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_MultipleEvents_IncrementsVersionAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:GetByIdAsync_WhenModelExists_ReturnsModelAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_CanFilterByDataFields_ReturnsMatchingRowsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_CanProjectAcrossColumns_ReturnsAnonymousTypeAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_SupportsCombinedFilters_FromAllColumnsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_SupportsComplexLinqOperations_WithOrderByAndSkipTakeAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SchemaDefinitionTests.cs:PerspectiveTable_ShouldHaveCorrectSchemaAsync</tests>
  public TModel Data { get; set; } = null!;

  /// <summary>
  /// Event metadata (event type, correlation, causation, timestamp).
  /// Stored as JSONB/JSON.
  /// Useful for filtering by event source or time range.
  /// </summary>
  /// <remarks>
  /// Uses <c>set</c> accessor (not <c>init</c>) for EF Core ComplexProperty materialization compatibility.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_StoresDefaultMetadataAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_CanFilterByMetadataFields_ReturnsMatchingRowsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_CanProjectAcrossColumns_ReturnsAnonymousTypeAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_SupportsCombinedFilters_FromAllColumnsAsync</tests>
  public PerspectiveMetadata Metadata { get; set; } = null!;

  /// <summary>
  /// Multi-tenancy and security scope (tenant ID, user ID, org ID).
  /// Stored as JSONB/JSON.
  /// Enables efficient tenant isolation queries.
  /// </summary>
  /// <remarks>
  /// Uses <c>set</c> accessor (not <c>init</c>) for EF Core OwnsOne/ComplexProperty materialization compatibility.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_StoresDefaultScopeAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_CanFilterByScopeFields_ReturnsMatchingRowsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_CanProjectAcrossColumns_ReturnsAnonymousTypeAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresLensQueryTests.cs:Query_SupportsCombinedFilters_FromAllColumnsAsync</tests>
  public PerspectiveScope Scope { get; set; } = null!;

  /// <summary>
  /// BUSINESS time: when the entity came into being, taken from the first applied event.
  /// </summary>
  /// <remarks>
  /// Replay-invariant — a rebuild re-applies the same events and reproduces the same value, so a
  /// displayed "created" date survives projection maintenance. The wall clock at which the ROW was
  /// first written is the separate <c>sys_created_at</c> column.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_SetsTimestampsAsync</tests>
  public DateTime CreatedAt { get; set; }

  /// <summary>
  /// BUSINESS time: the last business activity on this record, taken from the applied event.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Replay-invariant, which is what lets retention anchor on it and lets recency ordering survive a
  /// rebuild. The wall clock at which the ROW was last written is the separate
  /// <c>sys_updated_at</c> column — that one legitimately changes on every rebuild.
  /// </para>
  /// <para>
  /// An apply hook may declare an event NOT to be business activity (integrity repairs, backfills),
  /// in which case the row is written but this value is left where it was.
  /// </para>
  /// <para>Uses <c>set</c> accessor to allow in-place updates during perspective upserts.</para>
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_SetsTimestampsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SchemaDefinitionTests.cs:PerspectiveTable_ShouldHaveCorrectSchemaAsync</tests>
  public DateTime UpdatedAt { get; set; }

  /// <summary>
  /// Optimistic concurrency version number.
  /// Increments on each update.
  /// </summary>
  /// <remarks>
  /// Uses <c>set</c> accessor to allow in-place updates during perspective upserts.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_WithOrderCreatedEvent_SavesOrderModelAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OrderPerspectiveTests.cs:OrderPerspective_Update_MultipleEvents_IncrementsVersionAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SchemaDefinitionTests.cs:PerspectiveTable_ShouldHaveCorrectSchemaAsync</tests>
  public int Version { get; set; }

  // The storage key of the record's life (#3063): the live record holds PerspectiveLives.LiveKey, a deleted one the id of
  // the event that deleted it. A field, mapped by the generated configuration as the deleted_id key column, so the
  // sentinel never surfaces: the public surface is DeletedId, DeletedAt and IsDeleted.
  private Guid _deletedId = global::Whizbang.Core.Perspectives.PerspectiveLives.LiveKey;

  /// <summary>
  /// The id of the event whose Apply soft-deleted this record, or null for the stream's live record. Together with
  /// <see cref="Id"/> it is the record's key: a stream has at most one live record and any number of deleted ones.
  /// </summary>
  /// <remarks>
  /// Not mapped by convention, so a hand-configured context sees no new column; the generated configuration maps the
  /// record's life as the <c>deleted_id</c> key column. Lens reads return live records unless asked for deleted ones.
  /// </remarks>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveLivesTests.cs:PerspectiveRow_LiveRecord_HasNoDeletedId_AndIsNotDeletedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveLivesTests.cs:PerspectiveRow_DeletedRecord_ExposesItsDeletingEventAsync</tests>
  [global::System.ComponentModel.DataAnnotations.Schema.NotMapped]
  public Guid? DeletedId {
    get => global::Whizbang.Core.Perspectives.PerspectiveLives.ToDeletedId(_deletedId);
    set => _deletedId = global::Whizbang.Core.Perspectives.PerspectiveLives.ToKey(value);
  }

  /// <summary>
  /// When the record was soft-deleted: the business time of the event whose Apply deleted it, so a rebuild reproduces
  /// it. Null for the live record.
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveLivesTests.cs:PerspectiveRow_DeletedRecord_ExposesItsDeletingEventAsync</tests>
  [global::System.ComponentModel.DataAnnotations.Schema.NotMapped]
  public DateTimeOffset? DeletedAt { get; set; }

  /// <summary>Whether this is a soft-deleted record rather than the stream's live record.</summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveLivesTests.cs:PerspectiveRow_LiveRecord_HasNoDeletedId_AndIsNotDeletedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveLivesTests.cs:PerspectiveRow_DeletedRecord_ExposesItsDeletingEventAsync</tests>
  public bool IsDeleted => DeletedId.HasValue;

  // NOTE (E2-4d): the row's TTL expiry (expires_at) is deliberately NOT a CLR property here. A public property
  // would be auto-mapped by EF Core convention in EVERY hand-configured perspective context (25+ test
  // contexts, plus consumers), breaking reads against tables that lack the column. Instead expires_at is a
  // SHADOW property declared only in the generated production config; the upsert sets it (conditionally, for
  // TtlRow perspectives) via context.Entry(row).Property("expires_at"), and the lens filter + reaper read it
  // as a column. So a non-TtlRow context never touches it. See PerspectiveTtlRegistry + BaseUpsertStrategy.
}
