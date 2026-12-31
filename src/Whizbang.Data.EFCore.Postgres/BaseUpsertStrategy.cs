// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Hooks;
using Whizbang.Core.Serialization;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// Base class for upsert strategies containing shared implementation logic.
/// </summary>
public abstract class BaseUpsertStrategy : IDbUpsertStrategy {
  /// <summary>
  /// When true, clears the change tracker after save to prevent entity tracking conflicts.
  /// Override in derived classes based on provider requirements.
  /// </summary>
  protected virtual bool ClearChangeTrackerAfterSave => false;

  /// <summary>
  /// Groups the row identity and payload data that flow through every upsert overload
  /// into the shared core implementation. <see cref="TableName"/> is forwarded so the
  /// atomic-UPSERT path (Path 1) can issue a raw <c>INSERT … ON CONFLICT DO UPDATE</c>
  /// against the right table without re-querying EF's model metadata.
  /// </summary>
  internal readonly record struct UpsertRowArgs<TModel>(
    string TableName,
    Guid Id,
    TModel Model,
    PerspectiveMetadata Metadata,
    PerspectiveScope Scope,
    IDictionary<string, object?>? PhysicalFieldValues,
    bool ForceUpdateScope,
    PerspectiveRowVersion ExpectedVersion) where TModel : class;

  /// <summary>
  /// Whether this strategy writes a row with the Path 1 atomic <c>INSERT … ON CONFLICT (id) DO UPDATE</c>
  /// where that statement applies. True for every strategy the framework ships.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The atomic statement serializes <c>Data</c>, <c>Metadata</c> and <c>Scope</c> itself, since raw SQL
  /// cannot use Entity Framework's value converters. It takes its options from the serialization
  /// registry's persistence profile (<see cref="Perspectives.PerspectiveDocumentSerialization.Options"/>),
  /// which every assembly's generated contexts join from their own module initializers, so no startup
  /// hook has to run for the path to be available. It still declines, and the Entity Framework path
  /// writes the row, for a provider other than Npgsql, a table or column name that is not a plain
  /// identifier, a type the persistence union cannot resolve, or a value Npgsql cannot bind.
  /// </para>
  /// <para>
  /// This is an instance property rather than process-wide state, so choosing the Entity Framework path
  /// for one strategy (a test that needs that path, for instance) cannot change which path any other
  /// strategy takes.
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BaseUpsertStrategyWritePathTests.cs</tests>
  protected virtual bool UsesAtomicUpsert => true;

  /// <inheritdoc/>
  public Task UpsertPerspectiveRowAsync<TModel>(
      DbContext context,
      string tableName,
      Guid id,
      TModel model,
      PerspectiveMetadata metadata,
      PerspectiveScope scope,
      CancellationToken cancellationToken = default)
      where TModel : class =>
    _upsertCoreAsync(context, new UpsertRowArgs<TModel>(tableName, id, model, metadata, scope, null, false, PerspectiveRowVersion.Unchecked), cancellationToken);

  /// <inheritdoc/>
  public Task UpsertPerspectiveRowAsync<TModel>(
      DbContext context,
      string tableName,
      Guid id,
      TModel model,
      PerspectiveMetadata metadata,
      PerspectiveScope scope,
      bool forceUpdateScope,
      CancellationToken cancellationToken = default)
      where TModel : class =>
    _upsertCoreAsync(context, new UpsertRowArgs<TModel>(tableName, id, model, metadata, scope, null, forceUpdateScope, PerspectiveRowVersion.Unchecked), cancellationToken);

  /// <inheritdoc/>
  /// <remarks>
  /// On PostgreSQL the write lands only on the row version <paramref name="expectedVersion"/> names: an
  /// existing row is updated with <c>UPDATE … WHERE id = @id AND xmin = @expected</c>, a missing one inserted
  /// with <c>ON CONFLICT (id) DO NOTHING</c>, and a write that matches no row is refused with
  /// <see cref="PerspectiveRowConflictException"/> unless the row is still at the expected version, in which
  /// case the commit-sequence (or <see cref="IVersionedApplyTarget"/>) guard refused it and it is skipped
  /// quietly, as before. One statement on the common path; the version read that explains a refusal runs
  /// only when a write was refused. On the EF fallback path the row is locked (<c>SELECT … FOR UPDATE</c>)
  /// and checked inside one transaction with the save. Any other provider ignores the version.
  /// </remarks>
  /// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowVersionIntegrationTests.cs:Upsert_WithAVersionReadBeforeACollective_IsRefused_AndTheCollectiveSurvivesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowVersionIntegrationTests.cs:Upsert_OnTheCurrentVersion_ThatTheCommitSequenceGuardRefuses_IsSkippedQuietlyAsync</tests>
  public Task UpsertPerspectiveRowAsync<TModel>(
      DbContext context,
      string tableName,
      Guid id,
      TModel model,
      PerspectiveMetadata metadata,
      PerspectiveScope scope,
      bool forceUpdateScope,
      PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default)
      where TModel : class =>
    _upsertCoreAsync(context, new UpsertRowArgs<TModel>(tableName, id, model, metadata, scope, null, forceUpdateScope, expectedVersion), cancellationToken);

  /// <inheritdoc/>
  public Task UpsertPerspectiveRowWithPhysicalFieldsAsync<TModel>(
      DbContext context,
      string tableName,
      Guid id,
      TModel model,
      PerspectiveMetadata metadata,
      PerspectiveScope scope,
      IDictionary<string, object?> physicalFieldValues,
      CancellationToken cancellationToken = default)
      where TModel : class =>
    _upsertCoreAsync(context, new UpsertRowArgs<TModel>(tableName, id, model, metadata, scope, physicalFieldValues, false, PerspectiveRowVersion.Unchecked), cancellationToken);

  /// <inheritdoc/>
  public Task UpsertPerspectiveRowWithPhysicalFieldsAsync<TModel>(
      DbContext context,
      string tableName,
      Guid id,
      TModel model,
      PerspectiveMetadata metadata,
      PerspectiveScope scope,
      IDictionary<string, object?> physicalFieldValues,
      bool forceUpdateScope,
      CancellationToken cancellationToken = default)
      where TModel : class =>
    _upsertCoreAsync(context, new UpsertRowArgs<TModel>(tableName, id, model, metadata, scope, physicalFieldValues, forceUpdateScope, PerspectiveRowVersion.Unchecked), cancellationToken);

  /// <inheritdoc/>
  /// <remarks>The physical-fields twin of the versioned overload; the same guard, with the physical columns in the same statement.</remarks>
  /// <docs>fundamentals/perspectives/perspectives#concurrent-writers</docs>
  public Task UpsertPerspectiveRowWithPhysicalFieldsAsync<TModel>(
      DbContext context,
      string tableName,
      Guid id,
      TModel model,
      PerspectiveMetadata metadata,
      PerspectiveScope scope,
      IDictionary<string, object?> physicalFieldValues,
      bool forceUpdateScope,
      PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default)
      where TModel : class =>
    _upsertCoreAsync(context, new UpsertRowArgs<TModel>(tableName, id, model, metadata, scope, physicalFieldValues, forceUpdateScope, expectedVersion), cancellationToken);


  /// <inheritdoc/>
  /// <remarks>Reports <see langword="false"/> when the commit-sequence (or <see cref="IVersionedApplyTarget"/>) guard refused the write (#1342).</remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRowVersionIntegrationTests.cs:TryUpsert_OnTheCurrentVersion_ThatTheCommitSequenceGuardRefuses_ReportsNotWrittenAsync</tests>
  public Task<bool> TryUpsertPerspectiveRowAsync<TModel>(
      DbContext context,
      string tableName,
      Guid id,
      TModel model,
      PerspectiveMetadata metadata,
      PerspectiveScope scope,
      bool forceUpdateScope,
      PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default)
      where TModel : class =>
    _upsertCoreAsync(context, new UpsertRowArgs<TModel>(tableName, id, model, metadata, scope, null, forceUpdateScope, expectedVersion), cancellationToken);

  /// <inheritdoc/>
  /// <remarks>The physical-fields twin of <see cref="TryUpsertPerspectiveRowAsync{TModel}"/>.</remarks>
  public Task<bool> TryUpsertPerspectiveRowWithPhysicalFieldsAsync<TModel>(
      DbContext context,
      string tableName,
      Guid id,
      TModel model,
      PerspectiveMetadata metadata,
      PerspectiveScope scope,
      IDictionary<string, object?> physicalFieldValues,
      bool forceUpdateScope,
      PerspectiveRowVersion expectedVersion,
      CancellationToken cancellationToken = default)
      where TModel : class =>
    _upsertCoreAsync(context, new UpsertRowArgs<TModel>(tableName, id, model, metadata, scope, physicalFieldValues, forceUpdateScope, expectedVersion), cancellationToken);

  /// <summary>
  /// Maximum number of retries for TOCTOU duplicate-key races.
  /// With drain-mode concurrent perspective processing, 3+ threads can race on the same row.
  /// A single retry is insufficient — the retry itself can hit 23505 if yet another thread
  /// inserts between the retry's SELECT and INSERT.
  /// </summary>
  private const int MAX_DUPLICATE_KEY_RETRIES = 3;

  private static long _duplicateKeyRetriesRecovered;

  /// <summary>
  /// Process-wide counter for TOCTOU dup-key recoveries — incremented each time the retry
  /// loop catches a 23505 and successfully recovers via UPDATE on the next pass. Exposed
  /// for diagnostics + the concurrent-upsert regression test.
  /// </summary>
  /// <docs>extending/internals/event-ordering-invariant</docs>
  public static long DuplicateKeyRetriesRecovered => Interlocked.Read(ref _duplicateKeyRetriesRecovered);

  /// <summary>
  /// Every upsert overload's body: resolves the apply hooks and the row TTL, then writes through the atomic path when it
  /// applies and the Entity Framework path otherwise.
  /// </summary>
  /// <returns>Whether the write landed: false when the ordering guard refused it (#1342).</returns>
  private async Task<bool> _upsertCoreAsync<TModel>(
      DbContext context,
      UpsertRowArgs<TModel> args,
      CancellationToken cancellationToken)
      where TModel : class {
    // #3179: a write given no physical values writes the row the model's runner writes, promoted columns filled, taken
    // before the plan as the runner takes it before it calls the store.
    if (args.PhysicalFieldValues is null) {
      var (document, values) = PerspectiveRowForms.RowOf(args.Model);
      args = args with { Model = document, PhysicalFieldValues = values };
    }
    var (planned, hookPlan, expiresAt, businessTime, mappedTable) = _planRowWrite(context, args);
    args = planned;
    // #2518: the atomic write serializes the document before it opens a connection, so the name the server gives this
    // context's database, which keys its schema's gate, is asked first (once for each connection string). Not for a row
    // a staging load holds: that write sends no statement, and the load's own writes go through this context later.
    if (PerspectiveStagingLoad.For(args.TableName) is null) {
      await Perspectives.StrongIdDocumentTarget.ResolveAsync(context, cancellationToken);
    }

    // Path 1 atomic upsert. When this strategy uses it (see UsesAtomicUpsert) and it applies
    // (Npgsql, plain identifiers, a resolvable model), this single round-trip replaces
    // the SELECT-then-INSERT/UPDATE pattern and structurally eliminates the 23505 dup-key
    // race that slice 19's retry loop was built to recover from. Returns false to signal
    // the caller should fall back to the retry loop (another provider, an unresolvable type,
    // or any other unsupported case).
    if (UsesAtomicUpsert
        && _tryPrepareAtomicWrite(context, args, hookPlan, expiresAt, businessTime) is { } prepared
        && await _stageOrUpsertAsync<TModel>(context, prepared, cancellationToken) is bool atomicLanded) {
      return atomicLanded;
    }
    if (!string.Equals(args.TableName, mappedTable, StringComparison.Ordinal)) {
      throw new InvalidOperationException(
        $"A blue-green rebuild writes {TypeNameFormatter.ForLog(typeof(TModel))} rows to {args.TableName} only through the atomic upsert, and this row " +
        "could not take it (a provider other than PostgreSQL, or a value the upsert cannot bind). The rebuild stops rather than " +
        $"write {mappedTable}, the table readers are using.");
    }

    // #2556: the Entity Framework write cannot carry the fence in its statement, so the stream's partition is held at its
    // claimed epoch in the write's transaction first, and a stale owner's write ends there. With work in flight and no
    // transaction of the caller's, the write opens one under the context's execution strategy, so the hold spans it.
    // #2788: a strict perspective's row holds its cursor the same way, so it opens the transaction too.
    if (context.Database.CurrentTransaction is null
        && (EFCorePerspectiveWriteFence.Holds(context, args.Id) || PerspectiveCursorFences.For(args.Id) is not null)) {
      return await context.Database.CreateExecutionStrategy().ExecuteAsync(async ct => {
        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        var landed = await _heldFallbackAsync(context, args, hookPlan, expiresAt, ct);
        await transaction.CommitAsync(ct);
        return landed;
      }, cancellationToken);
    }
    return await _heldFallbackAsync(context, args, hookPlan, expiresAt, cancellationToken);
  }

  /// <summary>The Entity Framework write, after the stream's partition is held at its claimed epoch (#2556).</summary>
  private async Task<bool> _heldFallbackAsync<TModel>(
      DbContext context,
      UpsertRowArgs<TModel> args,
      PerEventApplyHookPlan hookPlan,
      DateTimeOffset? expiresAt,
      CancellationToken cancellationToken)
      where TModel : class {
    await EFCorePerspectiveWriteFence.HoldAsync(context, args.Id, cancellationToken);
    await EFCorePerspectiveWriteFence.HoldCursorAsync(context, args.Id, cancellationToken);

    if (args.ExpectedVersion.IsChecked) {
      return await _upsertCheckedFallbackAsync(context, args, hookPlan, expiresAt, cancellationToken);
    }

    // Slice 19: retry loop for TOCTOU dup-key races. The SELECT-then-INSERT pattern in
    // _upsertCoreInnerAsync is not atomic; under concurrent perspective apply (slice 17
    // parallel consumers, rewind path re-firing post-snapshot replay) two threads can both
    // see "row absent" and both attempt INSERT. The second one hits 23505. The retry catches,
    // clears change-tracker state, and re-enters — the second-pass SELECT now sees the
    // first thread's committed row and the path goes UPDATE. After MAX retries the exception
    // propagates and the caller routes the work through the failure channel. The loop ends only
    // through that return or that rethrow (the filter stops catching at the last attempt).
    var attempt = 0;
    while (true) {
      try {
        var landed = await _upsertCoreInnerAsync(context, args, hookPlan, expiresAt, cancellationToken);
        if (attempt > 0) {
          Interlocked.Increment(ref _duplicateKeyRetriesRecovered);
        }
        return landed;
      } catch (DbUpdateException ex) when (attempt < MAX_DUPLICATE_KEY_RETRIES && IsDuplicateKeyException(ex)) {
        // TOCTOU race: another thread inserted the row between our SELECT and INSERT.
        // Clear the failed change tracker state and retry as an UPDATE.
        context.ChangeTracker.Clear();
      }
      attempt++;
    }
  }

  /// <summary>
  /// What every write of a row decides before it chooses a path: the version check a provider without row versions
  /// drops, the per-event apply hooks (applied to the model in place), the row's expiry, and the table a blue-green
  /// rebuild redirects the write to.
  /// </summary>
  /// <returns>The arguments to write with, the hook decisions, the expiry, the business time, and the mapped table.</returns>
  private static (UpsertRowArgs<TModel> Args, PerEventApplyHookPlan Hooks, DateTimeOffset? ExpiresAt, DateTime BusinessTime, string MappedTable)
      _planRowWrite<TModel>(DbContext context, UpsertRowArgs<TModel> args) where TModel : class {
    // A row version is a PostgreSQL row's xmin; another provider has none to compare against (and the store
    // never hands one out there), so a version passed in is ignored rather than failing the write.
    if (args.ExpectedVersion.IsChecked && !PerspectiveRowVersionSql.Supports(context)) {
      args = args with { ExpectedVersion = PerspectiveRowVersion.Unchecked };
    }

    // Per-event apply hooks: resolve once, mutate the row's data object (SetProperty) in place, and carry the
    // updated_at / version-bump decision to both write paths below. The default whizbang.timestamps hook yields
    // updated_at = now + a version bump, identical to the prior hardcoded stamping, now overridable.
    // ApplyTimestamp is BUSINESS time, the applied event's own timestamp, because the timestamps
    // hook's job is to stamp the business axis. Feeding it the wall clock would make every hook
    // decision (including the default) replay-variant, which is the defect this split removes.
    // Direct callers with no event metadata (fixtures, seeds) fall back to now.
    var applyAnchor = args.Metadata.Timestamp == default
      ? DateTimeOffset.UtcNow
      : new DateTimeOffset(DateTime.SpecifyKind(args.Metadata.Timestamp, DateTimeKind.Utc));
    var hookPlan = PerEventApplyHooks.Resolve(new ApplyHookContext {
      ModelType = typeof(TModel),
      Scope = args.Scope,
      ApplyTimestamp = applyAnchor,
    });
    if (hookPlan.ModelFieldSetters.Count > 0) {
      PerEventApplyHooks.ApplyModelSetters(args.Model, hookPlan.ModelFieldSetters);
    }

    // Row TTL expiry: a perspective registered in PerspectiveTtlRegistry gets a sliding row TTL. The
    // window ANCHORS TO EVENT TIME, expires_at = the applied event's timestamp (metadata.Timestamp,
    // threaded by the runner) + ttl, never the wall clock at apply time. Event-time anchoring is what
    // makes the stamp replay-safe: re-applying old history (rebuild/rewind) reproduces the original
    // window, so an idle-past-TTL stream rebuilds BORN-EXPIRED instead of resurrecting with a fresh
    // window. Direct callers with no event metadata (fixtures/seeds pass default Timestamp) fall back
    // to now + ttl. An unregistered model resolves to -1 and its rows never expire (expires_at NULL).
    var ttlSeconds = Whizbang.Core.Perspectives.PerspectiveTtlRegistry.ResolveSeconds(typeof(TModel));
    DateTimeOffset? expiresAt = ttlSeconds >= 0 ? applyAnchor.AddSeconds(ttlSeconds) : null;

    // A blue-green rebuild redirects this flow's writes to its shadow table. Only the atomic path takes the table
    // by name; the Entity Framework paths write the mapped (live) table, which the rebuild must never touch.
    // A caller that names the read model writes its store (#2773).
    var mappedTable = PerspectiveRowTables.StoreOf<TModel>(context, args.TableName);
    args = args with { TableName = PerspectiveTableRedirect.Resolve(mappedTable) };
    return (args, hookPlan, expiresAt, applyAnchor.UtcDateTime, mappedTable);
  }

  /// <summary>
  /// The row a write puts in place, prepared once for whichever statement writes it: the per-stream atomic upsert
  /// below, or a set-based write of a whole batch (<see cref="IPerspectiveWriteSink"/>). Null when the atomic form
  /// does not apply and the Entity Framework path writes the row instead.
  /// </summary>
  /// <remarks>
  /// <para>
  /// One preparation for both statements is what keeps the one writer rule (<c>ai-docs/perspective-stored-forms.md</c>):
  /// the document, the metadata and the scope are serialized here, with the persistence profile, and the physical
  /// values converted here, so a set-based write stores the same bytes the per-stream write does.
  /// </para>
  /// <para>
  /// It declines when the caller didn't supply a non-empty table name, the provider is not Npgsql, a table or
  /// physical-field name is not a plain identifier, or the persistence union cannot resolve the model.
  /// </para>
  /// </remarks>
  /// <returns>The prepared write, or null.</returns>
  private static PendingPerspectiveWrite? _tryPrepareAtomicWrite<TModel>(
      DbContext context,
      UpsertRowArgs<TModel> args,
      PerEventApplyHookPlan hookPlan,
      DateTimeOffset? expiresAt,
      DateTime businessTime)
      where TModel : class {
    if (string.IsNullOrEmpty(args.TableName)) {
      return null;
    }

    // The atomic upsert path runs raw Postgres-specific SQL via Npgsql commands —
    // it cannot execute against any other EF Core provider (InMemoryDatabase, Sqlite
    // test doubles, etc.). Bail out so the SELECT-then-UPDATE fallback path takes over
    // for those providers (a Postgres-specific perspective store wired against an
    // InMemoryDb fixture would otherwise fail on the JSONB raw SQL).
    if (!_isNpgsqlProvider(context)) {
      return null;
    }

    // Defense-in-depth identifier validation. args.TableName and the keys of
    // args.PhysicalFieldValues are NOT user input — they come from source-generated
    // perspective infrastructure and reflect compile-time table / column definitions.
    // But the atomic UPSERT path interpolates them into raw SQL, which Sonar S2077
    // flags as security-sensitive and could become a real exposure if the caller is
    // ever refactored. The regex matches the unquoted-identifier rule for PostgreSQL
    // (letter or underscore followed by letters, digits, or underscores). Reject
    // anything that doesn't pass — falls back to the SELECT-then-UPDATE retry path.
    if (!IsValidSqlIdentifier(args.TableName)) {
      return null;
    }
    if (args.PhysicalFieldValues?.Keys.Any(k => !IsValidSqlIdentifier(k)) == true) {
      return null;
    }

    // The model's document options (#3139): the persistence profile itself when Entity Framework and the serializer agree
    // on every key, the profile aligned with the model's keys when it opted in, and a refusal otherwise, so a key one
    // writer stores and the other never finds is never written. Built once per model; here a lookup.
    var options = Perspectives.DocumentKeyAgreement.DocumentOptionsFor(context.Model);

    // Graceful fallback: the atomic path is an optimization. If the persistence union
    // can't resolve a type — e.g. an ad-hoc model not registered in any source-gen context — defer to the
    // legacy SELECT-then-INSERT path (which serializes through the DbContext's own, reflection-capable,
    // Npgsql JSON options) instead of throwing. We probe via the resolver, whose GetTypeInfo returns null
    // for an unresolvable type — unlike JsonSerializerOptions.GetTypeInfo, which throws NotSupportedException.
    // The persistence options are built with a combined resolver (JsonContextRegistry.CreateCombinedOptions).
    var resolver = options.TypeInfoResolver!;
    var modelInfo = resolver.GetTypeInfo(typeof(TModel), options);
    var metadataInfo = resolver.GetTypeInfo(typeof(PerspectiveMetadata), options);
    var scopeInfo = resolver.GetTypeInfo(typeof(PerspectiveScope), options);
    if (modelInfo is null || metadataInfo is null || scopeInfo is null) {
      return null;
    }

    // Resolve schema from the EF Core model (set via HasDefaultSchema on the DbContext) and
    // schema-qualify the raw-SQL target. Without this, multi-tenant deployments that put
    // perspective tables in a service-specific schema ("bff", "inventory", ...) get
    // 42P01 "relation does not exist" because raw SQL doesn't honor EF's default schema,
    // the connection's search_path determines what unqualified names resolve to, and that
    // isn't set per-service in all deployments. PerspectiveRow<TModel> is the EF entity
    // registered for the perspective table; its schema comes from HasDefaultSchema().
    var entityType = context.Model.FindEntityType(typeof(PerspectiveRow<TModel>));
    var schema = entityType?.GetSchema();
    var qualifiedTable = string.IsNullOrEmpty(schema)
      ? args.TableName
      : $"{Whizbang.Data.Postgres.PgIdentifier.Quote(schema)}.{args.TableName}";

    // Physical-field columns (vector embeddings, denormalized scalars, etc.) ride alongside the JSONB columns in
    // the same statement, in the dictionary's order, each in the form its column is written with.
    var physicalValues = new List<PerspectivePhysicalValue>(args.PhysicalFieldValues?.Count ?? 0);
    if (args.PhysicalFieldValues is not null) {
      foreach (var (columnName, value) in args.PhysicalFieldValues) {
        physicalValues.Add(PhysicalColumnValue(columnName, entityType?.FindProperty(columnName), value));
      }
    }

    // Opt-in via IVersionedApplyTarget: a model that implements the marker gets a stricter
    // WHERE clause that adds a UUIDv7 EventId tie-breaker on top of the legacy CommitSequence
    // comparison. The legacy permissive contract (null-CommitSeq lets the write through
    // unconditionally) remains the default, so existing consumers that depend on stamper-lag forwarding keep
    // working (see
    // CrossPodStaleReadRegressionRaceTests.StaleSecondWriter_RegressesTerminalRowToEarlierState_StoreFailsToProtectAsync).
    // Models that need strand prevention beyond the v0.740 stream-affinity gate (the first
    // is SagaItemModel) opt in by implementing IVersionedApplyTarget. A production saga
    // showed a small fraction of per-item rows survived the affinity gate and reverted to
    // State=Running, this marker closes that gap at the storage layer.
    // A rebuild's write is the exception (#1819): it re-derived the row from every event and ends on the stream's
    // last event by version, whose id can sort below the stored one, so it is not ordered on the event id.
    var ordersOnEventId = Whizbang.Data.Postgres.Perspectives.PerspectiveRowVersionCommands.OrdersOnEventId(
      typeof(IVersionedApplyTarget).IsAssignableFrom(typeof(TModel)),
      Whizbang.Core.Messaging.ProcessingModeAccessor.Current);

    // #2518: a strongly-typed id in the document is written in the form this schema's gate allows, whatever the
    // process's other schemas say.
    string data, metadata, scope;
    using (Perspectives.StrongIdDocumentTarget.Of(context, schema)) {
      (data, metadata, scope) = (
        JsonSerializer.Serialize(args.Model, modelInfo),
        JsonSerializer.Serialize(args.Metadata, metadataInfo),
        JsonSerializer.Serialize(args.Scope, scopeInfo));
    }
    var row = new PerspectiveRowValues(
      Data: data,
      Metadata: metadata,
      Scope: scope,
      ForceUpdateScope: args.ForceUpdateScope,
      OrdersOnEventId: ordersOnEventId,
      // created_at is written only on insert. A row whose stream no longer holds its first event is dated at the
      // stream's recorded start, which the runner begins for this row (#2152); otherwise at the applied event's
      // business time.
      CreatedAt: Whizbang.Core.Perspectives.PerspectiveRowStart.For(args.Id) ?? businessTime,
      // The timestamps hook may override business time explicitly; its default now yields the
      // applied event's own timestamp rather than the clock.
      UpdatedAt: hookPlan.UpdatedAt?.UtcDateTime ?? businessTime,
      SuppressActivity: hookPlan.SuppressActivity,
      BumpVersion: hookPlan.BumpVersion,
      ExpiresAt: expiresAt?.UtcDateTime,
      PhysicalValues: physicalValues);
    return PendingPerspectiveWrite.Write(qualifiedTable, args.Id, args.ExpectedVersion, row);
  }

  /// <summary>
  /// Prepares a row write for a set-based write of a batch (<see cref="IPerspectiveWriteSink"/>), deciding and
  /// serializing everything exactly as this strategy's per-stream write would.
  /// </summary>
  /// <returns>The pending write, or null when the row must take the per-stream write (see <see cref="UsesAtomicUpsert"/>).</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SetBasedPerspectiveWriteSinkTests.cs</tests>
  internal PendingPerspectiveWrite? PreparePendingWrite<TModel>(DbContext context, UpsertRowArgs<TModel> row)
      where TModel : class {
    if (!UsesAtomicUpsert) {
      return null;
    }
    var (args, hookPlan, expiresAt, businessTime, _) = _planRowWrite(context, row);
    return _tryPrepareAtomicWrite(context, args, hookPlan, expiresAt, businessTime);
  }

  /// <summary>
  /// Writes a prepared row: held by the staging load of a blue-green rebuild's first pass when one writes its table and
  /// the row is new to it (#2248), and otherwise with the atomic statement. A row the load holds is loaded before it is
  /// written again, so that write meets the row and the ordering guard as the per-row path always does.
  /// </summary>
  /// <returns>Whether the write landed (a held row has), or null to fall back to the Entity Framework path.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/BlueGreenRebuildIntegrationTests.Staging.cs</tests>
  private static async Task<bool?> _stageOrUpsertAsync<TModel>(
      DbContext context, PendingPerspectiveWrite write, CancellationToken cancellationToken)
      where TModel : class {
    if (PerspectiveStagingLoad.For(write.Table) is { } load) {
      // #3063: a record moving between lives is written with its life, never staged as a live record.
      if (PerspectiveRowLife.For(write.StreamId) is null && load.TryStage(write, new EFCorePostgresPerspectiveWriteSink(context))) {
        return true;
      }
      if (load.StateOf(write.StreamId) == PerspectiveStagedRowState.Staged) {
        await load.FlushAsync(cancellationToken);
      }
    }
    return await _tryAtomicUpsertAsync<TModel>(context, write, cancellationToken);
  }

  /// <summary>
  /// Writes a prepared row with the Path 1 atomic statement against the underlying Npgsql connection: an upsert for
  /// an unchecked version, a conditional update for a present one, an insert-if-missing for an absent one. Returns
  /// whether the write landed (false when the ordering guard refused it), or null when Npgsql could not bind a value,
  /// so the caller falls back to the Entity Framework path.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Single atomic UPSERT contains the physical-field interpolation + retry-or-fallback control flow on purpose; splitting would force passing several pieces of state across helpers and obscure the SQL composition.")]
  private static async Task<bool?> _tryAtomicUpsertAsync<TModel>(
      DbContext context,
      PendingPerspectiveWrite write,
      CancellationToken cancellationToken)
      where TModel : class {
    var row = write.Row!;
    var qualifiedTable = write.Table;

    // forceUpdateScope toggles whether scope participates in the DO UPDATE SET clause:
    // the INSERT path always sets scope so a new row carries the caller's scope verbatim,
    // while the UPDATE path preserves the existing row's scope unless the event is an
    // IScopeEvent.
    var scopeUpdateClause = row.ForceUpdateScope ? ", scope = EXCLUDED.scope" : string.Empty;

    // Physical-field columns (vector embeddings, denormalized scalars, etc.) ride
    // alongside the JSONB columns in the same atomic statement. We double-quote the column names
    // to handle mixed case + reserved-word collisions and bind values as ordinary parameters
    // (Vector + scalar types are handled natively by Npgsql once UseVector is on).
    var pfColumnsClause = string.Empty;
    var pfValuesClause = string.Empty;
    var pfUpdateClause = string.Empty;
    var pfCount = row.PhysicalValues.Count;
    if (pfCount > 0) {
      var pfColumns = new StringBuilder();
      var pfValues = new StringBuilder();
      var pfUpdates = new StringBuilder();
      for (var i = 0; i < pfCount; i++) {
        if (i > 0) {
          pfColumns.Append(", ");
          pfValues.Append(", ");
          pfUpdates.Append(", ");
        }
        // Double-quote the column to preserve case and dodge keyword collisions.
        var quoted = Whizbang.Data.Postgres.Perspectives.PerspectiveWriteSql.QuoteColumn(row.PhysicalValues[i].Column);
        pfColumns.Append(quoted);
        pfValues.Append("@pf_").Append(i);
        pfUpdates.Append(quoted).Append(" = EXCLUDED.").Append(quoted);
      }
      pfColumnsClause = ", " + pfColumns;
      pfValuesClause = ", " + pfValues;
      pfUpdateClause = ", " + pfUpdates;
    }

    // The ordering guard, written against the incoming metadata: EXCLUDED.metadata in the upsert, the bound
    // parameter in the conditional UPDATE. The unconditional text is byte-identical to what it always was.
    // #3028 I3: a replay write that consults its row's change point lowers the recorded position to a frontier at or
    // above it, while a removal's rewind flag is set; every other write keeps the guard as it is.
    var historyPerspective = Whizbang.Core.Perspectives.PerspectiveRowHistoryChange.For(write.StreamId);
    // #3153: a versioned row's guard reads stream positions from the framework schema's event store; no other write needs it.
    var eventStorePrefix = row.OrdersOnEventId || historyPerspective is not null ? EFCorePerspectiveWriteFence.PrefixOf(context) : "";
    string guard(string incoming) {
      var ordering = Whizbang.Data.Postgres.Perspectives.PerspectiveRowVersionCommands.OrderingGuard(
        qualifiedTable, incoming, row.OrdersOnEventId, eventStorePrefix);
      return historyPerspective is null
        ? ordering
        : $"({ordering}) OR " + Whizbang.Data.Postgres.Perspectives.PerspectiveRowVersionCommands.HistoryChangeGuard(
          eventStorePrefix, "@id", "@wb_hcp", incoming, row.OrdersOnEventId);
    }
    var whereClause = $@"
        WHERE {guard("EXCLUDED.metadata")}";

    // updated_at + the version bump come from the resolved per-event hook plan (default whizbang.timestamps:
    // updated_at = now, bump = 1). created_at is always the real now on insert (a hook cannot rewrite it).
    // expires_at is TtlRow-only (E2-4d). For a non-TtlRow model (no expiry) the clause is omitted
    // entirely, so the SQL is byte-identical to the pre-E2-4d form — a perspective table that never carries
    // the column (the common case + hand-written test schemas) is unaffected. A TtlRow perspective uses the
    // generated schema, which has the column.
    var hasExpiry = row.ExpiresAt.HasValue;
    var expiresColumn = hasExpiry ? ", expires_at" : "";
    var expiresValue = hasExpiry ? ", @wb_expires" : "";
    var expiresUpdate = hasExpiry ? "\n          expires_at = EXCLUDED.expires_at," : "";
    // #2556: with work in flight, the statement holds the stream's partition at its claimed epoch: the inserted id is
    // the held stream, and the update carries the hold as a predicate. A flip committed first raises WHF02.
    var fence = EFCorePerspectiveWriteFence.Of(context);
    var tenure = fence?.TenureOf(write.StreamId);
    var held = tenure is null ? null : fence;
    var idValue = held is null ? "@id" : held.HeldStream("@id", "@wb_fp", "@wb_fe");
    var holdPredicate = held is null ? "" : " AND " + held.Hold("@wb_fp", "@wb_fe");
    // #2788: a strict perspective's row is written only while its cursor holds the generation the worker read.
    var cursorFence = write.CursorFence;
    if (cursorFence is not null) {
      var prefix = EFCorePerspectiveWriteFence.PrefixOf(context);
      idValue = Whizbang.Data.Postgres.Perspectives.PerspectiveCursorFenceSql.HeldId(prefix, idValue, "@wb_cn", "@wb_cg", "@wb_ch");
      holdPredicate += " AND " + Whizbang.Data.Postgres.Perspectives.PerspectiveCursorFenceSql.Hold(prefix, "@id", "@wb_cn", "@wb_cg", "@wb_ch");
    }
    var connection = context.Database.GetDbConnection();
    var openedHere = false;
    if (connection.State != System.Data.ConnectionState.Open) {
      await connection.OpenAsync(cancellationToken);
      openedHere = true;
    }
    // #3063: the write lands on the live record unless the runner named another life; the conflict target and the live
    // predicate follow the table's key shape, read once per table.
    var npgsql = (NpgsqlConnection)connection;
    var transaction = (NpgsqlTransaction?)context.Database.CurrentTransaction?.GetDbTransaction();
    var life = PerspectiveRowLife.For(write.StreamId);
    var shape = life is null
      ? await Whizbang.Data.Postgres.Perspectives.PerspectiveLifeKeys.ShapeAsync(npgsql, transaction, qualifiedTable, cancellationToken)
      : await Whizbang.Data.Postgres.Perspectives.PerspectiveLifeSql.RequireLivesAsync(npgsql, transaction, qualifiedTable, write.StreamId, cancellationToken);
    if (shape == Whizbang.Data.Postgres.Perspectives.PerspectiveLifeKeyShape.NoLives) {
      // A table with no life columns keeps no lives: the write is the live record's, as before lives.
      life = null;
    }
    // #3063: an undelete of a record archived apart from its stream puts it back first, so the move finds it; it is put
    // back from the archive rather than started anew, because a rebuild replays the same Undelete onto the same record, so
    // the live result and the rebuild's agree.
    await Whizbang.Data.Postgres.Perspectives.PerspectiveLifeSql.RestoreArchivedAsync(
      npgsql, transaction, qualifiedTable, PerspectiveRowVersionSql.StoreTable<TModel>(context, qualifiedTable), write.StreamId, life, cancellationToken);
    var live = Whizbang.Data.Postgres.Perspectives.PerspectiveLifeKeys.LivePredicate(shape, qualifiedTable + ".");
    var conflictTarget = Whizbang.Data.Postgres.Perspectives.PerspectiveLifeKeys.ConflictTarget(shape);
    var lifeColumns = life is null ? "" : ", deleted_id, deleted_at";
    var lifeValues = life is null ? "" : ", @wb_lifeto, @wb_lifeat";
    var insert = $@"
        INSERT INTO {qualifiedTable} (id, data, metadata, scope, created_at, updated_at, sys_created_at, sys_updated_at, version{lifeColumns}{expiresColumn}{pfColumnsClause})
        VALUES ({idValue}, @data::jsonb, @metadata::jsonb, @scope::jsonb, @wb_created, @wb_updated, @wb_syscreated, @wb_sysupdated, 1{lifeValues}{expiresValue}{pfValuesClause})";
    // Issue #928: a checked write lands only on the version the apply read. An existing row is updated in
    // place on that exact version; a missing one is inserted only if it is still missing. Either affects no
    // row when the row moved, which the refusal check below turns into a conflict.
    var expected = write.ExpectedVersion;
    var liveSql = expected.State switch {
      PerspectiveRowVersionState.Present => $@"
        UPDATE {qualifiedTable} SET
          data = @data::jsonb,
          metadata = @metadata::jsonb,
          updated_at = CASE WHEN @wb_suppressactivity THEN {qualifiedTable}.updated_at ELSE @wb_updated END,
          sys_updated_at = @wb_sysupdated,{(hasExpiry ? "\n          expires_at = @wb_expires," : "")}
          version = {qualifiedTable}.version + @wb_versionbump{(row.ForceUpdateScope ? ", scope = @scope::jsonb" : "")}{_physicalFieldAssignments(row.PhysicalValues)}
        WHERE {qualifiedTable}.id = @id{live} AND {qualifiedTable}.xmin = @wb_expected_version
          AND ({guard("@metadata::jsonb")}){holdPredicate}",
      PerspectiveRowVersionState.Absent => insert + $@"
        ON CONFLICT {conflictTarget} DO NOTHING",
      _ => insert + $@"
        ON CONFLICT {conflictTarget} DO UPDATE SET
          data = EXCLUDED.data,
          metadata = EXCLUDED.metadata,
          updated_at = CASE WHEN @wb_suppressactivity THEN {qualifiedTable}.updated_at ELSE EXCLUDED.updated_at END,
          sys_updated_at = EXCLUDED.sys_updated_at,{expiresUpdate}
          version = {qualifiedTable}.version + @wb_versionbump{scopeUpdateClause}{pfUpdateClause}{whereClause}",
    };
    var sql = life is { } moving ? _lifeSql(moving, insert, qualifiedTable, row, hasExpiry, expected, holdPredicate) : liveSql;
    // #3028 I3: a rewind that decided collectives again writes the decisions in the row's own statement, only when the row
    // write lands; on the record whose life they were made on, which a replay that deletes it writes on its own life (H43).
    var decisions = Whizbang.Core.Perspectives.CollectiveRowDecisions.For(write.StreamId);
    // #3028 A.7: a write that moves the record between lives records its departure from the covered set, or its return;
    // one that writes a deleted record a replay deferred an apply for records that too (H43).
    var absence = Whizbang.Core.Perspectives.CollectiveRowAbsences.For(write.StreamId);
    // The schema the context maps the row to, or none when it maps none: the atomic path writes a table by its name, so the
    // decision and absence tables then resolve through the search path, as the row's table does.
    var schema = context.Model.FindEntityType(typeof(PerspectiveRow<TModel>))?.GetSchema();
    if (decisions is not null) {
      sql = Whizbang.Data.Postgres.Collective.CollectiveDecisionSql.Wrap(
        sql, schema,
        Whizbang.Data.Postgres.Collective.CollectiveApplyStamping.For(
          schema, shape != Whizbang.Data.Postgres.Perspectives.PerspectiveLifeKeyShape.NoLives, qualifiedTable).LifeExpression, "id",
        recordsAbsence: absence is not null);
    } else if (absence is not null) {
      sql = Whizbang.Data.Postgres.Collective.CollectiveAbsenceSql.Wrap(sql, schema);
    }

    try {
      await using var cmd = connection.CreateWhizbangCommand();
      cmd.CommandText = sql;
      // Honor an ambient EF transaction so the atomic upsert participates in it.
      var currentTx = context.Database.CurrentTransaction;
      if (currentTx is not null) {
        cmd.Transaction = currentTx.GetDbTransaction();
      }
      cmd.Parameters.Add(new NpgsqlParameter("id", write.StreamId));
      cmd.Parameters.Add(new NpgsqlParameter("data", row.Data));
      cmd.Parameters.Add(new NpgsqlParameter("metadata", row.Metadata));
      cmd.Parameters.Add(new NpgsqlParameter("scope", row.Scope));
      var writeClock = DateTime.UtcNow;
      if (expected.State == PerspectiveRowVersionState.Present) {
        cmd.Parameters.Add(PerspectiveRowVersionSql.ExpectedVersionParameter("wb_expected_version", expected));
      }
      cmd.Parameters.Add(new NpgsqlParameter("wb_created", row.CreatedAt));
      cmd.Parameters.Add(new NpgsqlParameter("wb_updated", row.UpdatedAt));
      cmd.Parameters.Add(new NpgsqlParameter("wb_suppressactivity", row.SuppressActivity));
      cmd.Parameters.Add(new NpgsqlParameter("wb_syscreated", writeClock));
      cmd.Parameters.Add(new NpgsqlParameter("wb_sysupdated", writeClock));
      if (hasExpiry) {
        cmd.Parameters.Add(new NpgsqlParameter("wb_expires", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = row.ExpiresAt!.Value });
      }
      cmd.Parameters.Add(new NpgsqlParameter("wb_versionbump", row.BumpVersion ? 1 : 0));
      if (held is not null) {
        cmd.Parameters.Add(PerspectiveWriteFence.PartitionParameter("wb_fp", tenure));
        cmd.Parameters.Add(PerspectiveWriteFence.EpochParameter("wb_fe", tenure));
      }
      if (cursorFence is not null) {
        cmd.Parameters.Add(Whizbang.Data.Postgres.Perspectives.PerspectiveCursorFenceSql.PerspectiveParameter("wb_cn", cursorFence));
        cmd.Parameters.Add(Whizbang.Data.Postgres.Perspectives.PerspectiveCursorFenceSql.GenerationParameter("wb_cg", cursorFence));
        cmd.Parameters.Add(Whizbang.Data.Postgres.Perspectives.PerspectiveCursorFenceSql.HolderParameter("wb_ch", cursorFence));
      }
      for (var i = 0; i < pfCount; i++) {
        // The value is what the consumer's source generator already coerced to the EF-mapped CLR type (Vector for
        // embedding columns, string/decimal/etc. for scalars), or a jsonb column's converted document. Null values
        // bind as DBNull so nullable columns work.
        cmd.Parameters.Add(Whizbang.Data.Postgres.Perspectives.PerspectiveWriteSql.PhysicalParameter("pf_" + i, row.PhysicalValues[i]));
      }
      if (life is { } bound) {
        Whizbang.Data.Postgres.Perspectives.PerspectiveLifeSql.BindLife(cmd, bound, "wb_life");
      }
      if (historyPerspective is not null) {
        cmd.Parameters.Add(new NpgsqlParameter("wb_hcp", NpgsqlTypes.NpgsqlDbType.Text) { Value = historyPerspective });
      }
      Whizbang.Data.Postgres.Collective.CollectiveDecisionSql.Bind(cmd, decisions);
      Whizbang.Data.Postgres.Collective.CollectiveAbsenceSql.Bind(cmd, absence);
      // A statement that writes decisions or an absence too selects the count of rows its write affected.
      var affected = decisions is null && absence is null
        ? await cmd.ExecuteNonQueryAsync(cancellationToken)
        : (int)(await cmd.ExecuteScalarAsync(cancellationToken))!;
      if (life is not null && affected == 0) {
        // A move whose record changed or went since the batch read it (#3063).
        throw new PerspectiveRowConflictException(typeof(TModel), write.StreamId, expected, PerspectiveRowVersion.Unchecked);
      }
      if (affected == 0 && expected.IsChecked) {
        await _explainRefusedWriteAsync<TModel>(context, qualifiedTable, write.StreamId, expected, cancellationToken);
      }
      // No row affected and no conflict thrown: the ordering guard refused the write (#1342).
      return affected > 0;
    } catch (PostgresException ex) when (PerspectiveWriteFence.IsFenced(ex)) {
      EFCorePerspectiveWriteFence.Report(context, 1);
      throw new PartitionOwnershipLostException(write.StreamId);
    } catch (PostgresException ex) when (life is { Inserts: true } && ex.SqlState == PostgresErrorCodes.UniqueViolation) {
      // #3063: a record already holds the key: the table still has the single-record key, or the stream moved.
      throw await Whizbang.Data.Postgres.Perspectives.PerspectiveLifeSql.ExplainInsertViolationAsync(
        npgsql, transaction, qualifiedTable, write.StreamId, typeof(TModel), ex, cancellationToken);
    } catch (PostgresException ex) when (life is null && Whizbang.Data.Postgres.Perspectives.PerspectiveLifeKeys.IsStaleConflictTarget(ex)) {
      // #3063: the table's key was swapped since its shape was read: read it again and write again.
      Whizbang.Data.Postgres.Perspectives.PerspectiveLifeKeys.Forget(npgsql, qualifiedTable);
      return await _tryAtomicUpsertAsync<TModel>(context, write, cancellationToken);
    } catch (PostgresException ex) when (Whizbang.Data.Postgres.Perspectives.PerspectiveCursorFenceSql.IsMoved(ex)) {
      // #2788: the cursor moved on since the worker read it; the write landed nowhere, and the worker redoes the stream.
      throw new PerspectiveCursorMovedException(write.StreamId, cursorFence!.Value.PerspectiveName, ex);
    } catch (Exception ex) when (life is null && ex is InvalidCastException or System.Text.Json.JsonException) {
      // The atomic path couldn't serialize or bind this row — e.g. a CLR type Npgsql can't map to its
      // column (a WhizbangId physical-field value bound to a uuid column), or a model the persistence
      // union can serialize but Npgsql can't parameterize. Npgsql reports every value it cannot write as an
      // InvalidCastException, its NotSupportedException only the inner one (BaseUpsertStrategyCoverageTests pins
      // that), so no NotSupportedException reaches here. Defer to the legacy SELECT-then-INSERT path,
      // whose EF value converters handle those CLR↔column mappings. INSERT … ON CONFLICT is a single
      // atomic statement, so a throw here means nothing was committed — falling back is safe (no
      // double-write). The atomic path stays a best-effort optimization.
      return null;
    } finally {
      if (openedHere && connection.State == System.Data.ConnectionState.Open) {
        await connection.CloseAsync();
      }
    }
  }

  /// <summary>
  /// The statement of a write that moves a record between lives (#3063): a record the runner inserts is inserted at its
  /// key with no conflict target, so a record already there is a unique violation the caller explains; a record that
  /// changes life is updated from the key it had, on the version the batch read when it read one.
  /// </summary>
  private static string _lifeSql(
      PerspectiveLifeWrite life, string insert, string qualifiedTable, PerspectiveRowValues row, bool hasExpiry,
      PerspectiveRowVersion expected, string holdPredicate) {
    if (life.Inserts) {
      return insert;
    }
    var expiry = hasExpiry ? "\n          expires_at = @wb_expires," : "";
    var scope = row.ForceUpdateScope ? ", scope = @scope::jsonb" : "";
    var version = expected.State == PerspectiveRowVersionState.Present ? $" AND {qualifiedTable}.xmin = @wb_expected_version" : "";
    return $@"
        UPDATE {qualifiedTable} SET
          deleted_id = @wb_lifeto,
          deleted_at = @wb_lifeat,
          data = @data::jsonb,
          metadata = @metadata::jsonb,
          updated_at = CASE WHEN @wb_suppressactivity THEN {qualifiedTable}.updated_at ELSE @wb_updated END,
          sys_updated_at = @wb_sysupdated,{expiry}
          version = {qualifiedTable}.version + @wb_versionbump{scope}{_physicalFieldAssignments(row.PhysicalValues)}
        WHERE {qualifiedTable}.id = @id AND {qualifiedTable}.deleted_id = @wb_lifefrom{version}{holdPredicate}";
  }

  /// <summary>
  /// The parameter for one physical column's value in the atomic upsert.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A jsonb column is bound as jsonb text produced by the column's own converter, the one the model
  /// reads it back with, so the atomic write and the change-tracker write store the same bytes under the
  /// persistence profile. Left to Npgsql's inference, a list of strings becomes a <c>text[]</c> the column
  /// refuses, a <c>Dictionary&lt;string, string&gt;</c> becomes an <c>hstore</c>, and any other object is
  /// written with the data source's options rather than the document's.
  /// </para>
  /// <para>
  /// Every other column binds the value as it is, which is what the generated runner already coerced it to.
  /// </para>
  /// </remarks>
  /// <param name="name">The parameter name.</param>
  /// <param name="property">The column's property in the model, if the model has one.</param>
  /// <param name="value">The value.</param>
  /// <returns>The parameter.</returns>
  internal static NpgsqlParameter PhysicalColumnParameter(string name, IReadOnlyProperty? property, object? value) =>
    Whizbang.Data.Postgres.Perspectives.PerspectiveWriteSql.PhysicalParameter(name, PhysicalColumnValue(name, property, value));

  /// <summary>
  /// One physical column's value in the form both the per-stream and the set-based statement write it: a jsonb
  /// column's value as the jsonb text its own converter produces, any other value as it is, with the column's store
  /// type for a statement that has to name it.
  /// </summary>
  /// <param name="column">The column name.</param>
  /// <param name="property">The column's property in the model, if the model has one.</param>
  /// <param name="value">The value.</param>
  /// <returns>The value to write.</returns>
  internal static PerspectivePhysicalValue PhysicalColumnValue(string column, IReadOnlyProperty? property, object? value) {
    var storeType = property?.GetColumnType();
    // The property's own converter, or its type mapping's: a dictionary column takes its stored form, an array of
    // key/value pairs, from its mapping (#1911), the same form the collective apply and the document write.
    if (value is not null
        && (property?.GetValueConverter() ?? property?.FindTypeMapping()?.Converter) is { } converter
        && string.Equals(storeType, "jsonb", StringComparison.OrdinalIgnoreCase)) {
      return new PerspectivePhysicalValue(column, converter.ConvertToProvider(value), storeType, IsJsonDocument: true);
    }

    return new PerspectivePhysicalValue(column, value, storeType, IsJsonDocument: false);
  }

  /// <summary>
  /// The physical-column assignments of the conditional <c>UPDATE</c>: <c>, "col" = @pf_i</c> per value, in
  /// column order, bound to the same <c>@pf_i</c> parameters the insert form binds.
  /// </summary>
  private static string _physicalFieldAssignments(IReadOnlyList<PerspectivePhysicalValue> physicalValues) {
    var assignments = new StringBuilder();
    for (var i = 0; i < physicalValues.Count; i++) {
      assignments.Append(", ").Append(Whizbang.Data.Postgres.Perspectives.PerspectiveWriteSql.QuoteColumn(physicalValues[i].Column))
        .Append(" = @pf_").Append(i);
    }
    return assignments.ToString();
  }

  /// <summary>
  /// A checked write affected no row. Either the row moved since the apply read it (a conflict: throw, and
  /// nothing was written), or it is still at the expected version and the ordering guard refused the write,
  /// which is the quiet skip it always was. Runs only after a refused write, never on the common path.
  /// </summary>
  private static async Task _explainRefusedWriteAsync<TModel>(
      DbContext context, string qualifiedTable, Guid id, PerspectiveRowVersion expected, CancellationToken cancellationToken)
      where TModel : class {
    var actual = await PerspectiveRowVersionSql.ReadVersionAsync(context, qualifiedTable, id, lockRow: false, EFCorePerspectiveLives.LivePredicate<TModel>(context), cancellationToken);
    if (expected.State == PerspectiveRowVersionState.Present && actual == expected) {
      return;
    }
    throw new PerspectiveRowConflictException(typeof(TModel), id, expected, actual);
  }

  /// <summary>
  /// The EF fallback write, checked: lock the row, compare its version with the expected one, and save, all
  /// in one transaction, so no writer can move the row between the check and the save. Joins an ambient
  /// transaction when there is one; otherwise opens its own inside the context's execution strategy (a
  /// retrying strategy forbids a user transaction outside it).
  /// </summary>
  /// <remarks>
  /// A missing row cannot be locked. When the version expected no row and a concurrent insert of the same id
  /// commits between the check and the save, the save fails on the primary key: loudly, with nothing
  /// written, which is what the guard promises. The stream-ownership claim keeps that to a second apply of
  /// the same stream.
  /// </remarks>
  private async Task<bool> _upsertCheckedFallbackAsync<TModel>(
      DbContext context,
      UpsertRowArgs<TModel> args,
      PerEventApplyHookPlan hookPlan,
      DateTimeOffset? expiresAt,
      CancellationToken cancellationToken)
      where TModel : class {
    var qualifiedTable = PerspectiveRowVersionSql.QualifiedTable<TModel>(context);
    if (context.Database.CurrentTransaction is not null) {
      return await _checkThenUpsertAsync(context, qualifiedTable, args, hookPlan, expiresAt, cancellationToken);
    }
    return await context.Database.CreateExecutionStrategy().ExecuteAsync(async ct => {
      await using var transaction = await context.Database.BeginTransactionAsync(ct);
      var landed = await _checkThenUpsertAsync(context, qualifiedTable, args, hookPlan, expiresAt, ct);
      await transaction.CommitAsync(ct);
      return landed;
    }, cancellationToken);
  }

  private async Task<bool> _checkThenUpsertAsync<TModel>(
      DbContext context,
      string qualifiedTable,
      UpsertRowArgs<TModel> args,
      PerEventApplyHookPlan hookPlan,
      DateTimeOffset? expiresAt,
      CancellationToken cancellationToken)
      where TModel : class {
    var actual = await PerspectiveRowVersionSql.ReadVersionAsync(context, qualifiedTable, args.Id, lockRow: true, EFCorePerspectiveLives.LivePredicate<TModel>(context), cancellationToken);
    if (actual != args.ExpectedVersion) {
      throw new PerspectiveRowConflictException(typeof(TModel), args.Id, args.ExpectedVersion, actual);
    }
    return await _upsertCoreInnerAsync(context, args, hookPlan, expiresAt, cancellationToken);
  }

  /// <summary>
  /// Detects PostgreSQL unique-constraint violation (23505) inside a DbUpdateException.
  /// </summary>
  internal static bool IsDuplicateKeyException(DbUpdateException ex) {
    for (var inner = ex.InnerException; inner != null; inner = inner.InnerException) {
      // Npgsql.PostgresException exposes SqlState; check via reflection-free duck typing
      if (inner is Npgsql.PostgresException pg && pg.SqlState == "23505") {
        return true;
      }
    }
    return false;
  }

  /// <summary>
  /// Defense-in-depth check for SQL identifiers (table + column names) interpolated into
  /// the atomic UPSERT raw SQL. PostgreSQL unquoted identifier rule: letter or underscore
  /// followed by letters, digits, or underscores. Hand-rolled (no regex) to avoid any
  /// regex-timeout concern and to keep the check zero-allocation on the hot path.
  /// </summary>
  /// <summary>
  /// Returns true when the DbContext is wired to the Npgsql provider. The atomic UPSERT
  /// path issues raw `INSERT … ON CONFLICT DO UPDATE` SQL that only PostgreSQL supports;
  /// other providers (InMemoryDatabase, Sqlite) must fall back to the SELECT-then-UPDATE
  /// retry path. The provider name comes from EF Core's `Database.ProviderName` and
  /// matches the assembly name of the active provider package.
  /// </summary>
  private static bool _isNpgsqlProvider(DbContext context) {
    // A context that can run a command has a provider, and every provider has a name.
    return context.Database.ProviderName!.Contains("Npgsql", StringComparison.Ordinal);
  }

  /// <summary>
  /// A plain, unquoted Postgres identifier: a letter or underscore, then letters, digits or
  /// underscores, at most 63 characters. Internal so the character classes can be asserted directly.
  /// </summary>
  internal static bool IsValidSqlIdentifier(string s) {
    if (string.IsNullOrEmpty(s) || s.Length > 63) {
      return false; // PG identifier max is 63 bytes
    }
    var first = s[0];
    if (!((first >= 'a' && first <= 'z') || (first >= 'A' && first <= 'Z') || first == '_')) {
      return false;
    }
    for (var i = 1; i < s.Length; i++) {
      var c = s[i];
      if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_')) {
        return false;
      }
    }
    return true;
  }

  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "An upsert decides between insert and update, and along the way whether the stored commit sequence is newer, whether the scope is a complex property, whether an expiry applies, whether the system timestamp column exists, and whether physical field values were supplied. Each is a property of the model being written rather than a step in a sequence.")]
  private async Task<bool> _upsertCoreInnerAsync<TModel>(
      DbContext context,
      UpsertRowArgs<TModel> args,
      PerEventApplyHookPlan hookPlan,
      DateTimeOffset? expiresAt,
      CancellationToken cancellationToken)
      where TModel : class {
    var id = args.Id;
    var model = args.Model;
    var metadata = args.Metadata;
    var scope = args.Scope;
    var physicalFieldValues = args.PhysicalFieldValues;
    var forceUpdateScope = args.ForceUpdateScope;
    // Check if entity exists in local tracker and detach it to avoid tracking conflicts.
    // EF Core 10's ComplexProperty().ToJson() maintains internal indexes for collections
    // inside complex types. Any modification to tracked complex type collections corrupts
    // these indexes, causing ArgumentOutOfRangeException during AcceptChanges.
    // By detaching tracked entities and using AsNoTracking() for queries, we ensure
    // no corrupted tracking state exists when we attach the updated entity.
    var localRow = context.Set<PerspectiveRow<TModel>>().Local
        .FirstOrDefault(r => r.Id == id && !r.IsDeleted);

    if (localRow != null) {
      context.Entry(localRow).State = EntityState.Detached;
    }

    // Query database WITHOUT tracking to get a clean entity with no internal tracking state. #3063: the stream's live
    // record; a deleted one is not this write's.
    var existingRow = await EFCorePerspectiveLives.Live(context.Set<PerspectiveRow<TModel>>().AsNoTracking(), context)
        .OrderBy(r => r.Id)
        .FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

    var now = DateTime.UtcNow;
    // BUSINESS time comes from the applied event (replay-invariant); SYSTEM time is this write's
    // clock. The version bump still comes from the hook plan.
    var businessTime = args.Metadata.Timestamp == default
      ? now
      : DateTime.SpecifyKind(args.Metadata.Timestamp, DateTimeKind.Utc);
    // The hook now receives business time as ApplyTimestamp, so its default yields the event's own
    // timestamp; an explicit override still wins.
    var updatedAt = hookPlan.UpdatedAt?.UtcDateTime ?? businessTime;

    PerspectiveRow<TModel> row;
    if (existingRow != null) {
      // Cross-pod lost-update guard: refuse a write whose commit_sequence is strictly below the
      // stored row's. A staler concurrent apply from a second instance (which loaded an empty/older
      // row and never saw the fresher write) must not overwrite a newer apply — this is what reverted
      // a per-item row from Completed to Running and stranded a production saga. A NULL on either
      // side can't be ordered, so it falls through to the stream-ownership guarantee in the claim path.
      // A row's metadata is a required complex property over a NOT NULL column, so it is always there.
      if (existingRow.Metadata.CommitSequence is long storedCommitSequence
          && metadata.CommitSequence is long incomingCommitSequence
          && incomingCommitSequence < storedCommitSequence) {
        if (ClearChangeTrackerAfterSave) {
          context.ChangeTracker.Clear();
        }
        return false;
      }

      // Create updated row with new complex type instances.
      // We use Update() to attach as Modified, which will update all columns.
      row = BuildUpdatedRow(existingRow, model, metadata, scope, forceUpdateScope, hookPlan, updatedAt);
      context.Set<PerspectiveRow<TModel>>().Update(row);
      if (!forceUpdateScope) {
        // SECURITY: Exclude scope from UPDATE SQL. Scope is set only on INSERT.
        // When forceUpdateScope is true (IScopeEvent), scope IS included in UPDATE.
        // Scope is a complex property, one converted value, or not mapped at all (an owned or hand-configured context).
        var entityType = context.Entry(row).Metadata;
        if (entityType.FindComplexProperty(nameof(PerspectiveRow<>.Scope)) != null) {
          context.Entry(row).ComplexProperty(e => e.Scope).IsModified = false;
        } else if (entityType.FindProperty(nameof(PerspectiveRow<>.Scope)) != null) {
          // upstream-workaround: dotnet/efcore#40026. The converted scope (#3297), left out of the UPDATE as the
          // complex one is. Remove the branch with the converted scope.
          context.Entry(row).Property(e => e.Scope).IsModified = false;
        }
      }
    } else {
      // A row whose stream no longer holds its first event is dated at the stream's recorded start (#2152).
      row = _createNewRow(id, model, metadata, scope, Whizbang.Core.Perspectives.PerspectiveRowStart.For(id) ?? businessTime, updatedAt);
      context.Set<PerspectiveRow<TModel>>().Add(row);
    }

    // TtlRow perspective-row expiry (E2-4d): set the expires_at SHADOW property (a sliding last-activity
    // window). ONLY for TtlRow models (expiresAt.HasValue) so a context that never declares the shadow
    // property (every non-TtlRow / hand-configured test context) is untouched — no CLR property, no auto-map.
    if (expiresAt.HasValue) {
      context.Entry(row).Property("expires_at").CurrentValue = expiresAt.Value.UtcDateTime;
    }

    // System time as SHADOW properties, guarded on the MODEL declaring them.
    //
    // This is deliberately not the conditional the uniform-column work removed. That one keyed off
    // runtime CONFIGURATION (the TTL registry, hence the kill switch), so the emitted statement
    // changed shape when an operator toggled a setting. This keys off a context's model, which is
    // fixed at startup and cannot vary per write. EF cannot infer a shadow property by convention,
    // so contexts configured without an explicit declaration legitimately have none.
    // Each column is guarded on its own declaration, and the insert is read from the entry's state
    // rather than from `existingRow is null`. The two used to be one guard on sys_updated_at that
    // wrote sys_created_at as well, so a model declaring one and not the other wrote a null into a
    // NOT NULL column -- and `existingRow is null` is a proxy for "Entity Framework will insert"
    // that can disagree with what it actually does.
    var rowEntry = context.Entry(row);
    if (rowEntry.State == EntityState.Added && rowEntry.Metadata.FindProperty("sys_created_at") is not null) {
      rowEntry.Property("sys_created_at").CurrentValue = now;
    }
    if (rowEntry.Metadata.FindProperty("sys_updated_at") is not null) {
      rowEntry.Property("sys_updated_at").CurrentValue = now;
    }

    if (physicalFieldValues != null) {
      var entry = context.Entry(row);
      foreach (var (columnName, value) in physicalFieldValues) {
        // Values should already be the correct type (Vector, not float[])
        // The source generator converts float[] to Vector at compile time
        entry.Property(columnName).CurrentValue = value;
      }
    }

    var copyStatement = DocumentCopySql<TModel>(context, physicalFieldValues);
    // #2518: the document's strongly-typed ids in the form the gates of every schema this save writes into allow.
    await Perspectives.StrongIdDocumentTarget.ResolveAsync(context, cancellationToken);
    using (Perspectives.StrongIdDocumentTarget.OfTracked(context)) {
      if (copyStatement is null) {
        await context.SaveChangesAsync(cancellationToken);
      } else {
        await _saveWithDocumentCopyAsync(context, copyStatement, id, cancellationToken);
      }
    }

    if (ClearChangeTrackerAfterSave) {
      context.ChangeTracker.Clear();
    }
    return true;
  }

  /// <summary>
  /// Saves the row and then restores the document's copy of its jsonb columns, in one transaction.
  /// </summary>
  /// <remarks>
  /// Joins the caller's transaction when there is one; otherwise opens its own under the context's execution
  /// strategy, so a row is never left saved with a document missing a copy the next statement would add.
  /// </remarks>
  private static async Task _saveWithDocumentCopyAsync(
      DbContext context, string copyStatement, Guid id, CancellationToken cancellationToken) {
    if (context.Database.CurrentTransaction is not null) {
      await context.SaveChangesAsync(cancellationToken);
      await context.Database.ExecuteSqlRawAsync(copyStatement, [new NpgsqlParameter("wb_id", id)], cancellationToken);
      return;
    }

    await context.Database.CreateExecutionStrategy().ExecuteAsync(async ct => {
      await using var transaction = await context.Database.BeginTransactionAsync(ct);
      await context.SaveChangesAsync(ct);
      await context.Database.ExecuteSqlRawAsync(copyStatement, [new NpgsqlParameter("wb_id", id)], ct);
      await transaction.CommitAsync(ct);
    }, cancellationToken);
  }

  /// <summary>
  /// The statement that writes the document's copy of each jsonb column this write set, or null when there is
  /// none to write.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The change-tracker write stores the document through its mapping, which leaves a jsonb field out (the
  /// column is its mapped home), while the atomic upsert serializes the whole model and so keeps the field in
  /// the document too. Demotion, the backfill of a new column and any reader of the document assume the copy is
  /// there, so this path puts it back: from the column itself, so the two hold the same bytes, and removed for
  /// a null, as the persistence profile omits a null member.
  /// </para>
  /// <para>
  /// A Split model's document holds no copy, so it has no fields here. The key is the member's stored name.
  /// </para>
  /// </remarks>
  internal static string? DocumentCopySql<TModel>(DbContext context, IDictionary<string, object?>? physicalFieldValues)
      where TModel : class {
    if (physicalFieldValues is null || physicalFieldValues.Count == 0) {
      return null;
    }

    var document = "data";
    var options = DocumentKeyAgreement.DocumentOptionsFor(context.Model);
    foreach (var field in PerspectivePhysicalFieldRegistry.JsonbDocumentFields(typeof(TModel))) {
      if (!physicalFieldValues.ContainsKey(field.ColumnName)) {
        continue;
      }

      var key = PerspectiveDocumentSerialization.StoredName(options, typeof(TModel), field.PropertyName).Replace("'", "''");
      var column = Whizbang.Data.Postgres.PgIdentifier.QuoteFolded(field.ColumnName);
      document = $"CASE WHEN {column} IS NULL THEN ({document}) - '{key}' "
        + $"ELSE jsonb_set({document}, ARRAY['{key}'], {column}) END";
    }

    return document == "data"
      ? null
      : $"UPDATE {PerspectiveRowVersionSql.QualifiedTable<TModel>(context)} SET data = {document} WHERE id = @wb_id"
        + EFCorePerspectiveLives.LivePredicate<TModel>(context);
  }

  private static PerspectiveRow<TModel> _createNewRow<TModel>(
      Guid id, TModel model, PerspectiveMetadata metadata, PerspectiveScope scope, DateTime createdAt, DateTime updatedAt)
      where TModel : class =>
    new() {
      Id = id,
      Data = model,
      Metadata = CloneMetadata(metadata),
      Scope = CloneScope(scope),
      CreatedAt = createdAt,
      UpdatedAt = updatedAt,
      Version = 1
    };

  /// <summary>
  /// Creates a clone of PerspectiveMetadata to avoid EF Core tracking issues.
  /// </summary>
  protected static PerspectiveMetadata CloneMetadata(PerspectiveMetadata metadata) {
    return new PerspectiveMetadata {
      EventType = metadata.EventType,
      EventId = metadata.EventId,
      Timestamp = metadata.Timestamp,
      CorrelationId = metadata.CorrelationId,
      CausationId = metadata.CausationId,
      CommitSequence = metadata.CommitSequence,
      LifeId = metadata.LifeId,
      EventsSinceSnapshot = metadata.EventsSinceSnapshot
    };
  }

  /// <summary>
  /// The row the SELECT-then-UPDATE path writes over an existing one: the new model and metadata, the
  /// existing identity and creation time, and the scope, business time and version the event and its
  /// hooks decide.
  /// </summary>
  /// <remarks>
  /// The scope is replaced only when the event is allowed to change it (an <c>IScopeEvent</c>). A hook
  /// may declare the event non-activity (integrity repair, backfill, reclassification): the row is still
  /// written, but business time stays where it was. The version moves only when a hook asks for it.
  /// </remarks>
  /// <typeparam name="TModel">The perspective model.</typeparam>
  /// <param name="existingRow">The stored row.</param>
  /// <param name="model">The new model.</param>
  /// <param name="metadata">The applied event's metadata.</param>
  /// <param name="scope">The applied event's scope.</param>
  /// <param name="forceUpdateScope">Whether the event may replace the stored scope.</param>
  /// <param name="hookPlan">The per-event hooks' decisions.</param>
  /// <param name="updatedAt">The business time this write would stamp.</param>
  /// <returns>The row to attach as modified.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BaseUpsertStrategyUpdatedRowTests.cs</tests>
  internal static PerspectiveRow<TModel> BuildUpdatedRow<TModel>(
      PerspectiveRow<TModel> existingRow,
      TModel model,
      PerspectiveMetadata metadata,
      PerspectiveScope scope,
      bool forceUpdateScope,
      PerEventApplyHookPlan hookPlan,
      DateTime updatedAt)
      where TModel : class =>
    new() {
      Id = existingRow.Id,
      Data = model,
      Metadata = CloneMetadata(metadata),
      Scope = CloneScope(forceUpdateScope ? scope : existingRow.Scope),
      CreatedAt = existingRow.CreatedAt,
      UpdatedAt = hookPlan.SuppressActivity ? existingRow.UpdatedAt : updatedAt,
      Version = hookPlan.BumpVersion ? existingRow.Version + 1 : existingRow.Version
    };

  /// <summary>
  /// Creates a clone of PerspectiveScope to avoid EF Core tracking issues.
  /// </summary>
  protected static PerspectiveScope CloneScope(PerspectiveScope scope) {
    return new PerspectiveScope {
      TenantId = scope.TenantId,
      CustomerId = scope.CustomerId,
      UserId = scope.UserId,
      OrganizationId = scope.OrganizationId,
      AllowedPrincipals = [.. (scope.AllowedPrincipals ?? [])],
      Extensions = [.. (scope.Extensions ?? [])]
    };
  }

  /// <summary>
  /// Updates PerspectiveMetadata in place for tracked entities.
  /// Required for EF Core 10 ComplexProperty().ToJson() to avoid index corruption.
  /// </summary>
  /// <docs>data/efcore-complex-types#in-place-updates</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BaseUpsertStrategyInPlaceUpdateTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BaseUpsertStrategyInPlaceUpdateTests.cs:UpdateMetadataInPlace_AllProperties_UpdatesTargetCorrectlyAsync</tests>
  protected static void UpdateMetadataInPlace(PerspectiveMetadata target, PerspectiveMetadata source) {
    target.EventType = source.EventType;
    target.EventId = source.EventId;
    target.Timestamp = source.Timestamp;
    target.CorrelationId = source.CorrelationId;
    target.CausationId = source.CausationId;
    target.CommitSequence = source.CommitSequence;
    target.LifeId = source.LifeId;
    target.EventsSinceSnapshot = source.EventsSinceSnapshot;
  }

  /// <summary>
  /// Updates PerspectiveScope in place for tracked entities.
  /// CRITICAL: Must clear and re-add collection items, NOT replace the List instances.
  /// EF Core 10's InternalComplexCollectionEntry maintains indexes into collections.
  /// Replacing List instances corrupts those indexes causing ArgumentOutOfRangeException.
  /// </summary>
  /// <docs>data/efcore-complex-types#in-place-updates</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BaseUpsertStrategyInPlaceUpdateTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BaseUpsertStrategyInPlaceUpdateTests.cs:UpdateScopeInPlace_ScalarProperties_UpdatesTargetCorrectlyAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BaseUpsertStrategyInPlaceUpdateTests.cs:UpdateScopeInPlace_AllowedPrincipals_ClearsAndAddsNewItemsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/BaseUpsertStrategyInPlaceUpdateTests.cs:UpdateScopeInPlace_AllowedPrincipals_EmptySource_ClearsTargetAsync</tests>
  protected static void UpdateScopeInPlace(PerspectiveScope target, PerspectiveScope source) {
    target.TenantId = source.TenantId;
    target.CustomerId = source.CustomerId;
    target.UserId = source.UserId;
    target.OrganizationId = source.OrganizationId;

    // Clear and re-add collection items - DO NOT replace the List instances
    target.AllowedPrincipals.Clear();
    target.AllowedPrincipals.AddRange(source.AllowedPrincipals);

    target.Extensions.Clear();
    foreach (var extension in source.Extensions) {
      target.Extensions.Add(new ScopeExtension(extension.Key, extension.Value));
    }
  }
}
