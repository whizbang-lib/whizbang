// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Lenses;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Write-only abstraction for perspective data storage.
/// Hides underlying database implementation (EF Core, Dapper, Marten, etc.).
/// Perspectives use this to update read models without knowing storage details.
/// </summary>
/// <typeparam name="TModel">The read model type to store</typeparam>
/// <docs>fundamentals/perspectives/perspectives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertAsync_WhenRecordDoesNotExist_CreatesNewRecordAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertAsync_WhenRecordExists_UpdatesExistingRecordAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertAsync_IncrementsVersionNumber_OnEachUpdateAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:Constructor_WithNullContext_ThrowsArgumentNullExceptionAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:Constructor_WithNullTableName_ThrowsArgumentNullExceptionAsync</tests>
public interface IPerspectiveStore<TModel> where TModel : class {
  /// <summary>
  /// Get a read model by stream ID.
  /// Returns null if the model doesn't exist yet.
  /// </summary>
  /// <param name="streamId">Stream ID (aggregate ID) to retrieve model for</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>The read model, or null if not found</returns>
  Task<TModel?> GetByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default);

  /// <summary>
  /// Get the metadata of the perspective row for a stream ID.
  /// Returns null when the row does not exist.
  /// </summary>
  /// <remarks>
  /// Used by generated runners to detect which events have already been applied
  /// (via <see cref="PerspectiveMetadata.EventId"/>) so a re-run after a worker
  /// crash between row upsert and cursor advance does not double-apply events.
  /// Default implementation returns null so test fakes that bypass metadata
  /// remain compatible — the runner falls back to "apply all events".
  /// </remarks>
  /// <param name="streamId">Stream ID (aggregate ID)</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>The metadata of the existing row, or null if no row exists</returns>
  Task<PerspectiveMetadata?> GetMetadataByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default)
    => Task.FromResult<PerspectiveMetadata?>(null);

  /// <summary>
  /// Read what a per-stream apply needs before it loads the model: the row's version and the metadata the
  /// runner's idempotency filter reads, in one statement.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The generated runner calls this first, then loads the model (unless the row is absent), folds the
  /// batch's events onto it and writes it back through the <see cref="UpsertAsync(Guid, TModel, PerspectiveScope, bool, PerspectiveMetadata, PerspectiveRowVersion, CancellationToken)"/>
  /// overload with the version this returned. Reading the version before the model means the model is never
  /// older than the version: a writer that commits between the two reads moves the version, so the write is
  /// refused and retried rather than landing on top of it.
  /// </para>
  /// <para>
  /// The default reports <see cref="PerspectiveApplyRead.Unchecked"/> without reading anything, and the runner
  /// then reads the model and <see cref="GetMetadataByStreamIdAsync"/> exactly as it always did.
  /// </para>
  /// </remarks>
  /// <param name="streamId">Stream ID (aggregate ID)</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>The row's version and metadata, or <see cref="PerspectiveApplyRead.Unchecked"/> when the store does not track versions.</returns>
  /// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowVersionTests.cs:ReadForApplyAsync_Default_IsUncheckedAndDoesNoReadAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowVersionIntegrationTests.cs:ReadForApplyAsync_ReportsAbsence_ThenTheRowsVersionAndMetadata_AndSeesACollectiveAsync</tests>
  Task<PerspectiveApplyRead> ReadForApplyAsync(Guid streamId, CancellationToken cancellationToken = default)
    => Task.FromResult(PerspectiveApplyRead.Unchecked);

  /// <summary>
  /// Reads what <see cref="ReadForApplyAsync"/> and <see cref="GetByStreamIdAsync"/> read, for many streams at once: the
  /// batched row read of a set-based batch (<see cref="IPerspectiveStateSource"/>).
  /// </summary>
  /// <remarks>
  /// The versions are read before the models, as the per-stream read does, so no model is older than the version its
  /// write is checked against. A stream whose row is absent is left out of the result. The default returns null, and
  /// the runner then reads each stream on its own.
  /// </remarks>
  /// <param name="streamIds">The streams.</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>The present rows by stream, or null when the store does not read rows in batches.</returns>
  /// <docs>fundamentals/perspectives/write-modes#state-source</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/IPerspectiveStoreDefaultsTests.cs:ReadForApplyManyAsync_Default_ReturnsNullAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectivePrepareCompleteIntegrationTests.StateSource.cs</tests>
  Task<IReadOnlyDictionary<Guid, PerspectiveStoredRow<TModel>>?> ReadForApplyManyAsync(
      IReadOnlyCollection<Guid> streamIds, CancellationToken cancellationToken = default)
    => Task.FromResult<IReadOnlyDictionary<Guid, PerspectiveStoredRow<TModel>>?>(null);

  /// <summary>
  /// Insert or update a read model.
  /// Creates new row if id doesn't exist, updates if it does.
  /// Automatically increments version for optimistic concurrency.
  /// Uses database-specific optimizations (e.g., ON CONFLICT for PostgreSQL) for single-roundtrip performance.
  /// </summary>
  /// <param name="streamId">Stream ID (aggregate ID) to store model for</param>
  /// <param name="model">The read model data to store</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertAsync_WhenRecordDoesNotExist_CreatesNewRecordAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertAsync_WhenRecordExists_UpdatesExistingRecordAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertAsync_IncrementsVersionNumber_OnEachUpdateAsync</tests>
  Task UpsertAsync(Guid streamId, TModel model, CancellationToken cancellationToken = default);

  /// <summary>
  /// Insert or update a read model with scope information.
  /// Same as UpsertAsync but populates the scope column for query filtering.
  /// </summary>
  /// <param name="streamId">Stream ID (aggregate ID) to store model for</param>
  /// <param name="model">The read model data to store</param>
  /// <param name="scope">Multi-tenancy and security scope to store</param>
  /// <param name="cancellationToken">Cancellation token</param>
  Task UpsertAsync(Guid streamId, TModel model, PerspectiveScope scope, CancellationToken cancellationToken = default)
    => UpsertAsync(streamId, model, cancellationToken);

  /// <summary>
  /// Insert or update a read model with scope information and optional forced scope update.
  /// When <paramref name="forceUpdateScope"/> is true, the scope column is updated even on existing rows.
  /// Used by the generated perspective runner when processing <see cref="IScopeEvent"/> events.
  /// </summary>
  /// <param name="streamId">Stream ID (aggregate ID) to store model for</param>
  /// <param name="model">The read model data to store</param>
  /// <param name="scope">Multi-tenancy and security scope to store</param>
  /// <param name="forceUpdateScope">When true, scope is written on UPDATE (for IScopeEvent). Default: false (scope set only on INSERT).</param>
  /// <param name="cancellationToken">Cancellation token</param>
  Task UpsertAsync(Guid streamId, TModel model, PerspectiveScope scope, bool forceUpdateScope, CancellationToken cancellationToken = default)
    => UpsertAsync(streamId, model, scope, cancellationToken);

  /// <summary>
  /// Upsert a read model, persisting <paramref name="metadata"/> alongside it.
  /// </summary>
  /// <remarks>
  /// Generated perspective runners call this overload so the row's
  /// <see cref="PerspectiveMetadata.EventId"/> records the last applied event.
  /// On a re-run, the runner reads that id via <see cref="GetMetadataByStreamIdAsync"/>
  /// and skips events with id ≤ the persisted value, making projection runs
  /// idempotent across worker crashes between row upsert and cursor advance.
  /// Default implementation drops <paramref name="metadata"/> so test fakes keep working.
  /// </remarks>
  /// <param name="streamId">Stream ID (aggregate ID)</param>
  /// <param name="model">The read model data to store</param>
  /// <param name="scope">Multi-tenancy and security scope</param>
  /// <param name="forceUpdateScope">When true, scope is written on UPDATE (for IScopeEvent).</param>
  /// <param name="metadata">Metadata of the last applied event (EventId, EventType, Timestamp, etc.)</param>
  /// <param name="cancellationToken">Cancellation token</param>
  Task UpsertAsync(
      Guid streamId,
      TModel model,
      PerspectiveScope scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      CancellationToken cancellationToken = default)
    => UpsertAsync(streamId, model, scope, forceUpdateScope, cancellationToken);

  /// <summary>
  /// Upsert a read model with <paramref name="metadata"/>, but only onto the row version the apply read.
  /// </summary>
  /// <remarks>
  /// A store that tracks row versions refuses the write with <see cref="PerspectiveRowConflictException"/>
  /// when the row is no longer at <paramref name="expectedVersion"/> (it changed, appeared or was deleted since
  /// <see cref="ReadForApplyAsync"/> read it), and writes nothing. A write whose version is current but whose
  /// metadata the store's own ordering guards refuse is skipped quietly, as it always was.
  /// <see cref="PerspectiveRowVersion.Unchecked"/> writes unconditionally. The default ignores the version.
  /// </remarks>
  /// <param name="streamId">Stream ID (aggregate ID)</param>
  /// <param name="model">The read model data to store</param>
  /// <param name="scope">Multi-tenancy and security scope</param>
  /// <param name="forceUpdateScope">When true, scope is written on UPDATE (for IScopeEvent).</param>
  /// <param name="metadata">Metadata of the last applied event</param>
  /// <param name="expectedVersion">The version <see cref="ReadForApplyAsync"/> returned for this apply.</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowVersionTests.cs:UpsertAsync_WithExpectedVersion_Default_ForwardsToTheMetadataOverloadAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowVersionIntegrationTests.cs:Upsert_WithAVersionReadBeforeACollective_IsRefused_AndTheCollectiveSurvivesAsync</tests>
  [global::System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Public store surface: the versioned twin of the metadata overload, which already carries six parameters; each is a distinct write concern and a parameter object would break every store implementation.")]
  Task UpsertAsync(
      Guid streamId,
      TModel model,
      PerspectiveScope scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default)
    => UpsertAsync(streamId, model, scope, forceUpdateScope, metadata, cancellationToken);

  /// <summary>
  /// The versioned upsert, reporting whether the write landed.
  /// </summary>
  /// <remarks>
  /// A write the store's ordering guard refuses on the row version the apply read is skipped, as it always was, and
  /// reported as <see langword="false"/>; a row that changed still throws <see cref="PerspectiveRowConflictException"/>.
  /// Generated runners use this so a row the store left untouched is not reported as changed (#1342). The default
  /// performs the versioned upsert and reports <see langword="true"/>, so a store written before this member keeps
  /// its behavior.
  /// </remarks>
  /// <param name="streamId">Stream ID (aggregate ID)</param>
  /// <param name="model">The read model data to store</param>
  /// <param name="scope">Multi-tenancy and security scope</param>
  /// <param name="forceUpdateScope">When true, scope is written on UPDATE (for IScopeEvent).</param>
  /// <param name="metadata">Metadata of the last applied event</param>
  /// <param name="expectedVersion">The version <see cref="ReadForApplyAsync"/> returned for this apply.</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Whether the row was written.</returns>
  /// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowVersionTests.cs:TryUpsertAsync_Default_WritesAndReportsWrittenAsync</tests>
  [global::System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Public store surface: the reporting twin of the versioned upsert; same parameters, each a distinct write concern.")]
  async Task<bool> TryUpsertAsync(
      Guid streamId,
      TModel model,
      PerspectiveScope scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default) {
    await UpsertAsync(streamId, model, scope, forceUpdateScope, metadata, expectedVersion, cancellationToken).ConfigureAwait(false);
    return true;
  }

  /// <summary>
  /// Insert or update a read model with physical field values.
  /// Creates new row if id doesn't exist, updates if it does.
  /// Physical field values are applied to shadow properties or split columns.
  /// Used for [PhysicalField] and [VectorField] properties that are stored outside JSONB.
  /// </summary>
  /// <param name="streamId">Stream ID (aggregate ID) to store model for</param>
  /// <param name="model">The read model data to store</param>
  /// <param name="physicalFieldValues">Dictionary mapping column names to values for physical fields</param>
  /// <param name="scope">The perspective scope (tenant/user context) extracted from event hops</param>
  /// <param name="cancellationToken">Cancellation token</param>
  Task UpsertWithPhysicalFieldsAsync(
      Guid streamId,
      TModel model,
      IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope = null,
      CancellationToken cancellationToken = default);

  /// <summary>
  /// Insert or update a read model with physical field values and optional forced scope update.
  /// When <paramref name="forceUpdateScope"/> is true, the scope column is updated even on existing rows.
  /// </summary>
  /// <param name="streamId">Stream ID (aggregate ID) to store model for</param>
  /// <param name="model">The read model data to store</param>
  /// <param name="physicalFieldValues">Dictionary mapping column names to values for physical fields</param>
  /// <param name="scope">The perspective scope (tenant/user context) extracted from event hops</param>
  /// <param name="forceUpdateScope">When true, scope is written on UPDATE (for IScopeEvent). Default: false.</param>
  /// <param name="cancellationToken">Cancellation token</param>
  Task UpsertWithPhysicalFieldsAsync(
      Guid streamId,
      TModel model,
      IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope,
      bool forceUpdateScope,
      CancellationToken cancellationToken = default)
    => UpsertWithPhysicalFieldsAsync(streamId, model, physicalFieldValues, scope, cancellationToken);

  /// <summary>
  /// Upsert a read model with physical field values, persisting <paramref name="metadata"/> alongside it.
  /// Same idempotency contract as the non-physical overload.
  /// Default implementation drops <paramref name="metadata"/> so test fakes keep working.
  /// </summary>
  Task UpsertWithPhysicalFieldsAsync(
      Guid streamId,
      TModel model,
      IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      CancellationToken cancellationToken = default)
    => UpsertWithPhysicalFieldsAsync(streamId, model, physicalFieldValues, scope, forceUpdateScope, cancellationToken);

  /// <summary>
  /// Upsert a read model with physical field values and <paramref name="metadata"/>, but only onto the row
  /// version the apply read. Same contract as the versioned non-physical overload. The default ignores the version.
  /// </summary>
  /// <param name="streamId">Stream ID (aggregate ID)</param>
  /// <param name="model">The read model data to store</param>
  /// <param name="physicalFieldValues">Dictionary mapping column names to values for physical fields</param>
  /// <param name="scope">The perspective scope (tenant/user context) extracted from event hops</param>
  /// <param name="forceUpdateScope">When true, scope is written on UPDATE (for IScopeEvent).</param>
  /// <param name="metadata">Metadata of the last applied event</param>
  /// <param name="expectedVersion">The version <see cref="ReadForApplyAsync"/> returned for this apply.</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowVersionTests.cs:UpsertWithPhysicalFieldsAsync_WithExpectedVersion_Default_ForwardsToTheMetadataOverloadAsync</tests>
  [global::System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Public store surface: the versioned twin of the physical-fields metadata overload; each parameter is a distinct write concern and a parameter object would break every store implementation.")]
  Task UpsertWithPhysicalFieldsAsync(
      Guid streamId,
      TModel model,
      IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default)
    => UpsertWithPhysicalFieldsAsync(streamId, model, physicalFieldValues, scope, forceUpdateScope, metadata, cancellationToken);

  /// <summary>
  /// The physical-fields twin of <see cref="TryUpsertAsync(Guid, TModel, PerspectiveScope, bool, PerspectiveMetadata, PerspectiveRowVersion, CancellationToken)"/>.
  /// The default performs the versioned upsert and reports <see langword="true"/>.
  /// </summary>
  /// <param name="streamId">Stream ID (aggregate ID)</param>
  /// <param name="model">The read model data to store</param>
  /// <param name="physicalFieldValues">Dictionary mapping column names to values for physical fields</param>
  /// <param name="scope">The perspective scope (tenant/user context) extracted from event hops</param>
  /// <param name="forceUpdateScope">When true, scope is written on UPDATE (for IScopeEvent).</param>
  /// <param name="metadata">Metadata of the last applied event</param>
  /// <param name="expectedVersion">The version <see cref="ReadForApplyAsync"/> returned for this apply.</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Whether the row was written.</returns>
  /// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowVersionTests.cs:TryUpsertWithPhysicalFieldsAsync_Default_WritesAndReportsWrittenAsync</tests>
  [global::System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Public store surface: the reporting twin of the versioned upsert; same parameters, each a distinct write concern.")]
  async Task<bool> TryUpsertWithPhysicalFieldsAsync(
      Guid streamId,
      TModel model,
      IDictionary<string, object?> physicalFieldValues,
      PerspectiveScope? scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default) {
    await UpsertWithPhysicalFieldsAsync(streamId, model, physicalFieldValues, scope, forceUpdateScope, metadata, expectedVersion, cancellationToken).ConfigureAwait(false);
    return true;
  }

  /// <summary>
  /// Prepares the row write <see cref="TryUpsertAsync"/> (or, with physical field values,
  /// <see cref="TryUpsertWithPhysicalFieldsAsync"/>) would make, for an <see cref="IPerspectiveWriteSink"/> to write
  /// together with the rest of its batch, without writing anything.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The prepared write holds the same document, metadata, scope, physical columns, version check and ordering guard
  /// the per-stream write stores, decided by the same code, so whichever path writes a row writes the same bytes. The
  /// apply hooks run here, as they run in the per-stream write.
  /// </para>
  /// <para>
  /// Null means the set-based write cannot take this row (a provider other than PostgreSQL, a model or column it
  /// cannot write set-based), and the runner writes it through the per-stream write instead. The default returns null,
  /// so a store written before this member keeps its behavior.
  /// </para>
  /// </remarks>
  /// <param name="streamId">Stream ID (aggregate ID)</param>
  /// <param name="model">The read model data to store</param>
  /// <param name="scope">Multi-tenancy and security scope</param>
  /// <param name="forceUpdateScope">When true, scope is written on UPDATE (for IScopeEvent).</param>
  /// <param name="metadata">Metadata of the last applied event</param>
  /// <param name="expectedVersion">The version <see cref="ReadForApplyAsync"/> returned for this apply.</param>
  /// <param name="physicalFieldValues">The physical column values, or null for a model with none.</param>
  /// <returns>The prepared write, or null.</returns>
  /// <docs>fundamentals/perspectives/write-modes#prepare-and-commit</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/IPerspectiveStoreDefaultsTests.cs:PrepareWrite_Default_ReturnsNullAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectivePrepareCompleteIntegrationTests.cs</tests>
  [global::System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "Public store surface: the preparing twin of the reporting upsert, with the same write concerns plus the physical values.")]
  PendingPerspectiveWrite? PrepareWrite(
      Guid streamId,
      TModel model,
      PerspectiveScope scope,
      bool forceUpdateScope,
      PerspectiveMetadata metadata,
      PerspectiveRowVersion expectedVersion,
      IDictionary<string, object?>? physicalFieldValues)
    => null;

  /// <summary>
  /// Prepares the delete <see cref="PurgeAsync"/> would make, for an <see cref="IPerspectiveWriteSink"/> to write with
  /// the rest of its batch. Null when the set-based write cannot take it; the default returns null.
  /// </summary>
  /// <param name="streamId">Stream ID (aggregate ID) of the model to purge</param>
  /// <returns>The prepared purge, or null.</returns>
  /// <docs>fundamentals/perspectives/write-modes#prepare-and-commit</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/IPerspectiveStoreDefaultsTests.cs:PreparePurge_Default_ReturnsNullAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectivePrepareCompleteIntegrationTests.cs</tests>
  PendingPerspectiveWrite? PreparePurge(Guid streamId) => null;

  /// <summary>
  /// Get a read model by partition key (for multi-stream/global perspectives).
  /// Returns null if the model doesn't exist yet.
  /// </summary>
  /// <param name="partitionKey">Partition key to retrieve model for</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>The read model, or null if not found</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:GetByPartitionKeyAsync_WhenRecordExists_ReturnsModelAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:GetByPartitionKeyAsync_WhenRecordDoesNotExist_ReturnsNullAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:GetByPartitionKeyAsync_WithStringPartitionKey_ReturnsModelAsync</tests>
  Task<TModel?> GetByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default)
    where TPartitionKey : notnull;

  /// <summary>
  /// Insert or update a read model by partition key (for multi-stream/global perspectives).
  /// Creates new row if partition key doesn't exist, updates if it does.
  /// Automatically increments version for optimistic concurrency.
  /// Uses database-specific optimizations (e.g., ON CONFLICT for PostgreSQL) for single-roundtrip performance.
  /// </summary>
  /// <param name="partitionKey">Partition key to store model for</param>
  /// <param name="model">The read model data to store</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertByPartitionKeyAsync_WhenRecordDoesNotExist_CreatesNewRecordAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertByPartitionKeyAsync_WhenRecordExists_UpdatesExistingRecordAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:UpsertByPartitionKeyAsync_IncrementsVersionNumber_OnEachUpdateAsync</tests>
  Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, TModel model, CancellationToken cancellationToken = default)
    where TPartitionKey : notnull;

  /// <summary>
  /// Insert or update a read model by partition key with scope information.
  /// Same as UpsertByPartitionKeyAsync but populates the scope column for query filtering.
  /// </summary>
  /// <param name="partitionKey">Partition key to store model for</param>
  /// <param name="model">The read model data to store</param>
  /// <param name="scope">Multi-tenancy and security scope to store</param>
  /// <param name="cancellationToken">Cancellation token</param>
  Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, TModel model, PerspectiveScope scope, CancellationToken cancellationToken = default)
    where TPartitionKey : notnull
    => UpsertByPartitionKeyAsync(partitionKey, model, cancellationToken);

  /// <summary>
  /// Insert or update a read model by partition key with scope information and optional forced scope update.
  /// When <paramref name="forceUpdateScope"/> is true, the scope column is updated even on existing rows.
  /// </summary>
  Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, TModel model, PerspectiveScope scope, bool forceUpdateScope, CancellationToken cancellationToken = default)
    where TPartitionKey : notnull
    => UpsertByPartitionKeyAsync(partitionKey, model, scope, cancellationToken);

  /// <summary>
  /// Ensures all pending changes are committed to the database.
  /// This is critical for PostPerspectiveInline lifecycle stage, which guarantees
  /// that perspective data is persisted and queryable before receptors fire.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <remarks>
  /// For EF Core implementations, this calls SaveChangesAsync() to commit the transaction.
  /// For other implementations (Dapper, raw SQL), this may be a no-op if changes are already committed.
  /// </remarks>
  Task FlushAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Hard deletes (purges) a model by removing it from the store entirely.
  /// This is a permanent deletion - the row is physically removed from the database.
  /// For soft delete, use UpsertAsync with a model that has DeletedAt set.
  /// </summary>
  /// <param name="streamId">Stream ID (aggregate ID) of the model to purge</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <remarks>
  /// This method is idempotent - purging a non-existent model does not throw.
  /// Use this for ModelAction.Purge scenarios where data must be permanently removed.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:PurgeAsync_WhenRecordExists_RemovesRecordAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:PurgeAsync_WhenRecordDoesNotExist_DoesNotThrowAsync</tests>
  Task PurgeAsync(Guid streamId, CancellationToken cancellationToken = default);

  /// <summary>
  /// Hard deletes (purges) a model by partition key, removing it from the store entirely.
  /// This is a permanent deletion - the row is physically removed from the database.
  /// For soft delete, use UpsertByPartitionKeyAsync with a model that has DeletedAt set.
  /// </summary>
  /// <param name="partitionKey">Partition key of the model to purge</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <remarks>
  /// This method is idempotent - purging a non-existent model does not throw.
  /// Use this for ModelAction.Purge scenarios in global perspectives.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:PurgeByPartitionKeyAsync_WhenRecordExists_RemovesRecordAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:PurgeByPartitionKeyAsync_WhenRecordDoesNotExist_DoesNotThrowAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCorePostgresPerspectiveStoreTests.cs:PurgeByPartitionKeyAsync_WithStringPartitionKey_RemovesRecordAsync</tests>
  Task PurgeByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default)
    where TPartitionKey : notnull;

  /// <summary>
  /// The stream's most recent soft-deleted record (#3063), read when the stream has no live record, so a batch knows it
  /// continues a deleted stream rather than starting a new one. Null when the stream has no deleted record.
  /// </summary>
  /// <remarks>The default is for a store that keeps no deleted records.</remarks>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The most recent deleted record, or null.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRunnerTests.cs:LaterBatch_AfterDelete_IsSkipped_AndCountedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteStoreSqlTests.cs:ReadLatestDeletedLife_ReadsTheMostRecentlyDeletedRecordAsync</tests>
  Task<PerspectiveStoredLife<TModel>?> ReadLatestDeletedLifeAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    Task.FromResult<PerspectiveStoredLife<TModel>?>(null);

  /// <summary>
  /// Removes deleted records of the stream (#3063): those whose <c>deleted_id</c> is in <paramref name="deletedIds"/>,
  /// or every one when it is null. A replay removes the lives its events reproduce before it writes them again; a purge
  /// inside a batch that resurrects removes them all.
  /// </summary>
  /// <remarks>The default is for a store that keeps no deleted records.</remarks>
  /// <param name="streamId">The stream.</param>
  /// <param name="deletedIds">The deleting events whose records go, or null for every deleted record.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when they are removed.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteStoreSqlTests.cs:RemoveDeletedLives_RemovesTheNamedLives_OrEveryOne_AndNeverTheLiveRecordAsync</tests>
  Task RemoveDeletedLivesAsync(Guid streamId, IReadOnlyCollection<Guid>? deletedIds, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  /// <summary>
  /// The streams among <paramref name="streamIds"/> that hold a deleted record (#3063), answered with one query, or null
  /// when the store cannot answer for many streams at once. A set-based batch asks it of the rows its read found missing,
  /// so a stream with no live record is asked once with the rest, never on its own.
  /// </summary>
  /// <remarks>The default is for a store that cannot answer: each stream is then asked on its own.</remarks>
  /// <param name="streamIds">The streams.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The streams with a deleted record, or null.</returns>
  /// <docs>fundamentals/perspectives/write-modes#state-source</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/BatchedPerspectiveStateSourceTests.cs:DeletedAmongAsync_Default_CannotAnswerAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteStoreSqlTests.cs:DeletedAmong_NamesTheStreamsWithADeletedRecord_InOneQueryAsync</tests>
  Task<IReadOnlySet<Guid>?> DeletedAmongAsync(IReadOnlyCollection<Guid> streamIds, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlySet<Guid>?>(null);

  /// <summary>
  /// The stream's deleted records that were moved out of the table under
  /// <see cref="DeletedLivesRetention.ArchiveSeparately"/> (#3063), newest deletion first. A lens's <c>IncludeDeleted</c>
  /// and <c>OnlyDeleted</c> read the table, so they do not read these; this is how they are read.
  /// </summary>
  /// <remarks>The default is for a store that archives no deleted records: it returns none.</remarks>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The archived records, newest deletion first.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/IPerspectiveStoreDefaultsTests.cs:TheArchiveMembers_Default_ArchiveNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStoreTests.cs:ReadArchivedLives_ReadsTheStreamsArchivedRecords_NewestDeletionFirstAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperArchivedLivesTests.cs:ReadArchivedLives_ReadsTheStreamsArchivedRecords_NewestDeletionFirstAsync</tests>
  Task<IReadOnlyList<PerspectiveArchivedLife<TModel>>> ReadArchivedLivesAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<PerspectiveArchivedLife<TModel>>>([]);

  /// <summary>
  /// Which of <paramref name="deletedIds"/>, deleting events of the stream, name a record that was archived apart from the
  /// table (#3063). A replay, rewind or rebuild that reproduces one of these leaves it archived and writes nothing back.
  /// </summary>
  /// <remarks>The default is for a store that archives no deleted records: none is archived.</remarks>
  /// <param name="streamId">The stream.</param>
  /// <param name="deletedIds">The deleting events to ask about.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The deleting events whose records are archived.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/IPerspectiveStoreDefaultsTests.cs:TheArchiveMembers_Default_ArchiveNothingAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRunnerTests.cs:Rebuild_OfAStreamThatEndsDeleted_LeavesItsArchivedRecordArchived_AndWritesNothingAsync</tests>
  Task<IReadOnlySet<Guid>> ArchivedLivesAmongAsync(Guid streamId, IReadOnlyCollection<Guid> deletedIds, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

  /// <summary>
  /// Removes every archived deleted record of the stream (#3063): a batch that purges and resurrects in one apply removes
  /// the stream's earlier lives, archived ones included, as a purge does.
  /// </summary>
  /// <remarks>The default is for a store that archives no deleted records.</remarks>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when they are removed.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/IPerspectiveStoreDefaultsTests.cs:TheArchiveMembers_Default_ArchiveNothingAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRunnerTests.cs:PurgeThenResurrect_InOneBatch_RemovesTheArchivedRecordsTooAsync</tests>
  Task RemoveArchivedLivesAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;
}
