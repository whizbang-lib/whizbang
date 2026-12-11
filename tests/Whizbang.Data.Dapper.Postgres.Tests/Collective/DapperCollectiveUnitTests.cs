// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707, CA1859 // tests assert against the interface return type

using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Data;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Dapper.Postgres;
using Whizbang.Data.Dapper.Postgres.Collective;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.Dapper.Postgres.Tests.Collective;

/// <summary>
/// Unit tests (no database) for the Dapper collective apply components: the scope-filter compiler's
/// branch matrix, the applier's validation guards, the executor's session cast, the session accessor,
/// and the DI extensions.
/// </summary>
public class DapperCollectiveUnitTests {

  private sealed class JobModel {
    public string Status { get; set; } = "";
    public int ViewCount { get; }
  }

  // ── CollectivePredicateSqlCompiler (shared) ────────────────────────────

  [Test]
  public async Task ScopeFilter_SingleEquality_CompilesToScopeJsonbShortKeyWhereAsync() {
    const string tenantId = "t-A";
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter = row => row.Scope.TenantId == tenantId;

    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(filter);

    // PerspectiveScope.TenantId is [JsonPropertyName("t")] — the persisted jsonb key is the SHORT key, so the
    // compiler must emit scope->>'t', not scope->>'TenantId' (which matches nothing in production).
    await Assert.That(result.SqlFragment).IsEqualTo("scope->>'t' = @where_tenantid");
    await Assert.That(result.Parameters.Count).IsEqualTo(1);
    await Assert.That(result.Parameters["where_tenantid"]).IsEqualTo("t-A");
  }

  [Test]
  public async Task ScopeFilter_ConstantLiteral_IsEvaluatedAsync() {
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter = row => row.Scope.TenantId == "literal-t";
    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(filter);
    await Assert.That(result.Parameters["where_tenantid"]).IsEqualTo("literal-t");
  }

  [Test]
  public async Task ScopeFilter_AndChain_ComposesBothPredicatesAsync() {
    const string tenantId = "t-A";
    const string customer = "c-1";
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter =
      row => row.Scope.TenantId == tenantId && row.Scope.CustomerId == customer;

    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(filter);

    await Assert.That(result.SqlFragment).IsEqualTo("(scope->>'t' = @where_tenantid AND scope->>'c' = @where_customerid)");
    await Assert.That(result.Parameters.Count).IsEqualTo(2);
  }

  [Test]
  public async Task ScopeFilter_ReversedOperands_StillMatchesScopeMemberAsync() {
    const string tenantId = "t-A";
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter = row => tenantId == row.Scope.TenantId;
    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(filter);
    await Assert.That(result.SqlFragment).IsEqualTo("scope->>'t' = @where_tenantid");
  }

  [Test]
  public async Task ScopeFilter_GreaterThan_CompilesToANumericComparisonAsync() {
    // Once refused; ordering comparisons are supported now (#965), reading the key as its store type (#2823).
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter = row => row.Data.ViewCount > 5;
    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(filter);
    await Assert.That(result.SqlFragment).IsEqualTo("((data ->> 'ViewCount')::integer) > @where_viewcount");
    await Assert.That(result.Parameters["where_viewcount"]).IsEqualTo(5L);
  }

  [Test]
  public async Task ScopeFilter_NotEqual_CompilesToInequalityAsync() {
    // A consumer's cohort handlers use `!=` (e.g. r.Data.Status != "Archived"); the compiler must emit SQL `<>`.
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter = row => row.Data.Status != "Archived";
    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(filter);
    // A null Status is not "Archived" in C#, so the null rows stay in the cohort (#3000).
    await Assert.That(result.SqlFragment).IsEqualTo("(data->>'Status' <> @where_status OR data->>'Status' IS NULL)");
    await Assert.That(result.Parameters["where_status"]).IsEqualTo("Archived");
  }

  [Test]
  public async Task ScopeFilter_NotOnAny_CompilesToNotExistsAsync() {
    // A consumer's overlay-apply cohorts use `!q.Of<Sibling>().Any(...)` (NOT-in-cohort) → NOT EXISTS.
    var q = new DapperCollectiveQuery(new Dictionary<Type, string> { [typeof(StatusModel)] = "wh_per_status" });
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter =
      r => !q.Of<StatusModel>().Any(s => s.Id == r.Id && s.Data.Status == "Archived");
    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(filter, "where", "wh_per_job");
    await Assert.That(result.SqlFragment).IsEqualTo(
      "NOT (EXISTS (SELECT 1 FROM wh_per_status s WHERE (s.id = wh_per_job.id AND s.data->>'Status' = @where_status)))");
  }

  [Test]
  public async Task ScopeFilter_DataMember_CompilesToDataJsonbWhereAsync() {
    // A handler's per-model Where projects onto its own data columns — the compiler must translate
    // row.Data.<Prop> to data->>'Prop' (the jsonb data column), not just row.Scope.<Prop>.
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter = row => row.Data.Status == "Draft";

    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(filter);

    await Assert.That(result.SqlFragment).IsEqualTo("data->>'Status' = @where_status");
    await Assert.That(result.Parameters["where_status"]).IsEqualTo("Draft");
  }

  [Test]
  public async Task ScopeFilter_ScopeAndDataMix_ComposesBothColumnsAsync() {
    // The Framework path AND-composes a scope-column envelope with a data-column handler Where — both
    // column kinds appear in one predicate tree and must translate side by side.
    const string tenant = "t-A";
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter =
      row => row.Scope.TenantId == tenant && row.Data.Status == "Draft";

    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(filter);

    await Assert.That(result.SqlFragment)
      .IsEqualTo("(scope->>'t' = @where_tenantid AND data->>'Status' = @where_status)");
    await Assert.That(result.Parameters.Count).IsEqualTo(2);
  }

  [Test]
  public async Task ScopeFilter_TopLevelColumn_ThrowsNotSupportedAsync() {
    // Scope/data jsonb columns and the top-level id (for correlation) are translatable; an arbitrary
    // top-level system column (version) is not.
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter = row => row.Version == 5;
    await Assert.That(() => CollectivePredicateSqlCompiler<JobModel>.Compile(filter))
      .Throws<NotSupportedException>();
  }

  [SuppressIndexAdvisory("test fixture; the table holds a handful of rows")]
  private sealed class StatusModel {
    public string Status { get; set; } = "";
  }

  [Test]
  public async Task ScopeFilter_CrossPerspectiveAny_CompilesToExistsSubqueryAsync() {
    // The cross-perspective cohort: q.Of<Sibling>().Any(s => s.Id == r.Id && eligible.Contains(s.Data.X))
    // compiles to a correlated EXISTS subquery — .Any -> EXISTS, Contains -> IN, sibling table resolved
    // via the query context, outer id qualified by the outer table.
    var q = new DapperCollectiveQuery(new Dictionary<Type, string> { [typeof(StatusModel)] = "wh_per_status" });
    var eligible = new[] { "Draft", "Approved" };
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter =
      r => q.Of<StatusModel>().Any(s => s.Id == r.Id && eligible.Contains(s.Data.Status));

    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(
      filter, parameterPrefix: "where", outerTableName: "wh_per_job");

    await Assert.That(result.SqlFragment).IsEqualTo(
      "EXISTS (SELECT 1 FROM wh_per_status s WHERE (s.id = wh_per_job.id AND s.data->>'Status' IN (@where_status_0, @where_status_1)))");
    await Assert.That(result.Parameters["where_status_0"]).IsEqualTo("Draft");
    await Assert.That(result.Parameters["where_status_1"]).IsEqualTo("Approved");
  }

  private enum JobStatusKind { Draft, Approved, Published, Archived }
  [SuppressIndexAdvisory("test fixture; the table holds a handful of rows")]
  private sealed class EnumStatusModel { public JobStatusKind Status { get; } }
  private static readonly JobStatusKind[] _eligibleEnum =
    [JobStatusKind.Draft, JobStatusKind.Approved, JobStatusKind.Published];

  [Test]
  public async Task ScopeFilter_EnumArrayContains_CompilesToInWithEnumNamesAsync() {
    // Mirrors a consumer's collective handler: a STATIC enum-array field `.Contains(enum property)`
    // inside a cross-perspective Any. string[] Contains was covered; enum[] Contains is a different shape/value.
    var q = new DapperCollectiveQuery(new Dictionary<Type, string> { [typeof(EnumStatusModel)] = "wh_per_status" });
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter =
      r => q.Of<EnumStatusModel>().Any(s => s.Id == r.Id && _eligibleEnum.Contains(s.Data.Status));

    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(
      filter, parameterPrefix: "where", outerTableName: "wh_per_job");

    await Assert.That(result.SqlFragment).IsEqualTo(
      "EXISTS (SELECT 1 FROM wh_per_status s WHERE (s.id = wh_per_job.id AND ((s.data ->> 'Status')::integer) IN (@where_status_0, @where_status_1, @where_status_2)))");
    // Enum values serialize to their UNDERLYING INT (Draft=0, Approved=1, Published=2) — EF's
    // ComplexProperty().ToJson() stores a plain enum as its number, so the member is read as that number's store type
    // and bound as the number, NOT the name. Compiling to the name would match zero rows (a production collective
    // template bug).
    await Assert.That(result.Parameters["where_status_0"]).IsEqualTo(0L);
    await Assert.That(result.Parameters["where_status_1"]).IsEqualTo(1L);
    await Assert.That(result.Parameters["where_status_2"]).IsEqualTo(2L);
  }

  [Test]
  public async Task ScopeFilter_ScopeAndCrossPerspectiveAny_ComposesEnvelopeAndExistsAsync() {
    var q = new DapperCollectiveQuery(new Dictionary<Type, string> { [typeof(StatusModel)] = "wh_per_status" });
    const string tenant = "t-A";
    var eligible = new[] { "Draft" };
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter =
      r => r.Scope.TenantId == tenant
        && q.Of<StatusModel>().Any(s => s.Id == r.Id && eligible.Contains(s.Data.Status));

    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(
      filter, parameterPrefix: "where", outerTableName: "wh_per_job");

    await Assert.That(result.SqlFragment).IsEqualTo(
      "(scope->>'t' = @where_tenantid AND EXISTS (SELECT 1 FROM wh_per_status s WHERE (s.id = wh_per_job.id AND s.data->>'Status' IN (@where_status_0))))");
  }

  [Test]
  public async Task ScopeFilter_AnyWithoutOuterTableName_ThrowsAsync() {
    // A correlated EXISTS needs the outer table to qualify the correlation; without it the compiler can't
    // disambiguate the outer id.
    var q = new DapperCollectiveQuery(new Dictionary<Type, string> { [typeof(StatusModel)] = "wh_per_status" });
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter =
      r => q.Of<StatusModel>().Any(s => s.Id == r.Id);

    await Assert.That(() => CollectivePredicateSqlCompiler<JobModel>.Compile(filter, "where", outerTableName: null))
      .Throws<NotSupportedException>();
  }

  [Test]
  public async Task ScopeFilter_NullFilter_ThrowsArgumentNullAsync() {
    await Assert.That(() => CollectivePredicateSqlCompiler<JobModel>.Compile(null!))
      .Throws<ArgumentNullException>();
  }

  // ── ReferencedJsonPaths (§7 — drives expression-index creation) ─────────

  [Test]
  public async Task ReferencedJsonPaths_ScopeAndData_RecordsBothColumnsForOuterTableAsync() {
    // Every value-comparison on a scope/data jsonb column is a candidate for a btree expression index.
    // The scope->>'t' tenant filter (added on every apply after the D0 fix) is the single most important one.
    const string tenant = "t-A";
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter =
      row => row.Scope.TenantId == tenant && row.Data.Status == "Draft";

    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(
      filter, parameterPrefix: "where", outerTableName: "wh_per_job");

    await Assert.That(result.ReferencedJsonPaths).Contains(
      p => p.Table == "wh_per_job" && p.ColumnExpression == "scope->>'t'")
      .Because("The tenant scope filter must be indexable — scope->>'t' equality can't use gin(scope).");
    await Assert.That(result.ReferencedJsonPaths).Contains(
      p => p.Table == "wh_per_job" && p.ColumnExpression == "data->>'Status'")
      .Because("A handler cohort filter on data->>'Status' must be indexable — gin(data) can't serve ->> equality.");
  }

  [Test]
  public async Task ReferencedJsonPaths_ContainsInClause_RecordsTheColumnAsync() {
    var eligible = new[] { "Draft", "Approved" };
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter = row => eligible.Contains(row.Data.Status);

    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(
      filter, parameterPrefix: "where", outerTableName: "wh_per_job");

    await Assert.That(result.ReferencedJsonPaths).Contains(
      p => p.Table == "wh_per_job" && p.ColumnExpression == "data->>'Status'")
      .Because("An IN (…) membership filter benefits from the same expression index as equality.");
  }

  [Test]
  public async Task ReferencedJsonPaths_CrossPerspectiveAny_RecordsSiblingTableColumnAsync() {
    // The inner EXISTS filters the SIBLING table — the index belongs on the sibling, not the outer table.
    var q = new DapperCollectiveQuery(new Dictionary<Type, string> { [typeof(StatusModel)] = "wh_per_status" });
    const string tenant = "t-A";
    var eligible = new[] { "Draft" };
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter =
      r => r.Scope.TenantId == tenant
        && q.Of<StatusModel>().Any(s => s.Id == r.Id && eligible.Contains(s.Data.Status));

    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(
      filter, parameterPrefix: "where", outerTableName: "wh_per_job");

    await Assert.That(result.ReferencedJsonPaths).Contains(
      p => p.Table == "wh_per_job" && p.ColumnExpression == "scope->>'t'");
    await Assert.That(result.ReferencedJsonPaths).Contains(
      p => p.Table == "wh_per_status" && p.ColumnExpression == "data->>'Status'")
      .Because("The correlated cohort filter scans the sibling table by data->>'Status' — it must be indexed there.");
  }

  [Test]
  public async Task ReferencedJsonPaths_IdCorrelationOnly_RecordsNothingIndexableAsync() {
    // A pure id-correlation (s.id = outer.id) needs no expression index — id is the primary key. And when no
    // outer table is supplied, outer columns can't be attributed to a table, so nothing is recorded.
    Expression<Func<PerspectiveRow<JobModel>, bool>> filter = row => row.Data.Status == "Draft";

    var result = CollectivePredicateSqlCompiler<JobModel>.Compile(filter);

    await Assert.That(result.ReferencedJsonPaths.Count).IsEqualTo(0)
      .Because("Without an outer table name the compiler can't attribute a column to a table, so it records nothing (graceful — no index, statement_timeout still backstops).");
  }

  // ── DapperCollectiveEventApplier validation guards (no DB reached) ──────

  private sealed record EvtA : ICollectiveEvent { public required CollectiveScope Scope { get; init; } }
  private sealed record EvtB : ICollectiveEvent { public required CollectiveScope Scope { get; init; } }
  private sealed class Handler {
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1172:Unused method parameters should be removed", Justification = "The executor discovers a collective handler by its signature; the event parameter is part of that contract.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Invoked through the instance invoker the generator emits; a static member does not compile there.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S2325:Methods and properties that don't access instance data should be static", Justification = "The executor discovers a collective handler by its signature and invokes it on an instance; the event parameter is part of that contract.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S1172:Unused method parameters should be removed", Justification = "The executor discovers a collective handler by its signature and invokes it on an instance; the event parameter is part of that contract.")]
    public ICollectiveSpec<JobModel> Apply(EvtA _) => new Spec(s => s.SetProperty(j => j.Status, "x"));
  }
  private sealed record Spec(Expression<Action<ICollectiveSetters<JobModel>>> Setters) : ICollectiveSpec<JobModel>;

  private static CollectiveApplyEntry _entryFor<TEvent>() => new(
    ModelType: typeof(JobModel), EventType: typeof(TEvent), HandlerType: typeof(Handler),
    MethodName: nameof(Handler.Apply), ScopeHandling: CollectiveScopeHandling.Framework,
    SpecKind: CollectiveSpecKind.Linq, Invoker: static (h, e, _) => ((Handler)h).Apply((EvtA)e));

  private sealed class Factory : IDbConnectionFactory {
    public Task<System.Data.IDbConnection> CreateConnectionAsync(CancellationToken cancellationToken = default)
      => throw new InvalidOperationException("validation should fail before a connection is needed");
  }

  private static readonly IReadOnlyDictionary<Type, string> _noSiblings = new Dictionary<Type, string>();

  [Test]
  public async Task Applier_EventTypeMismatch_ThrowsArgumentAsync() {
    var entry = _entryFor<EvtB>(); // entry says EvtB but we pass EvtA
    await Assert.That(() => DapperCollectiveEventApplier<JobModel>.ApplyAsync(
        entry, new Handler(), new EvtA { Scope = new TenantCollectiveScope("t") },
        new TenantCollectiveScopeResolver(), new Factory(), "wh_per_x", _noSiblings, CollectiveApplyOptions.Default, default))
      .Throws<ArgumentException>();
  }

  [Test]
  public async Task Applier_ScopeKindMismatch_ThrowsArgumentAsync() {
    var entry = _entryFor<EvtA>();
    await Assert.That(() => DapperCollectiveEventApplier<JobModel>.ApplyAsync(
        entry, new Handler(), new EvtA { Scope = new OtherScope() },
        new TenantCollectiveScopeResolver(), new Factory(), "wh_per_x", _noSiblings, CollectiveApplyOptions.Default, default))
      .Throws<ArgumentException>();
  }

  [Test]
  public async Task Applier_NullArgs_ThrowAsync() {
    var entry = _entryFor<EvtA>();
    await Assert.That(() => DapperCollectiveEventApplier<JobModel>.ApplyAsync(
        entry, new Handler(), new EvtA { Scope = new TenantCollectiveScope("t") },
        new TenantCollectiveScopeResolver(), null!, "wh_per_x", _noSiblings, CollectiveApplyOptions.Default, default))
      .Throws<ArgumentNullException>();
  }

  private sealed record OtherScope : CollectiveScope {
    public override string ScopeKind => "other";
    /// <inheritdoc/>
    /// <remarks>Nothing narrows this scope beyond its kind, so the kind is the whole identity.</remarks>
    public override string ScopeIdentity => ScopeKind;
  }

  // ── DapperCollectiveEventExecutor ──────────────────────────────────────

  [Test]
  public async Task Executor_ReportsModelTypeAsync() {
    var ex = new DapperCollectiveEventExecutor<JobModel>("wh_per_job", _noSiblings);
    await Assert.That(ex.ModelType).IsEqualTo(typeof(JobModel));
  }

  [Test]
  public async Task Executor_NonFactorySession_ThrowsArgumentAsync() {
    var ex = new DapperCollectiveEventExecutor<JobModel>("wh_per_job", _noSiblings);
    await Assert.That(() => ex.ApplyAsync(
        _entryFor<EvtA>(), new Handler(), new EvtA { Scope = new TenantCollectiveScope("t") },
        new TenantCollectiveScopeResolver(), dbContextOrSession: "not-a-factory", Guid.NewGuid(), default))
      .Throws<ArgumentException>();
  }

  [Test]
  public async Task Executor_NullTableName_ThrowsAsync() {
    await Assert.That(() => new DapperCollectiveEventExecutor<JobModel>("", _noSiblings))
      .Throws<ArgumentException>();
  }

  // ── DapperCollectiveSessionAccessor ────────────────────────────────────

  [Test]
  public async Task SessionAccessor_ReturnsConnectionFactoryAsync() {
    var factory = new Factory();
    var sp = new ServiceCollection().AddSingleton<IDbConnectionFactory>(factory).BuildServiceProvider();
    var session = new DapperCollectiveSessionAccessor().GetSession(sp);
    await Assert.That(session).IsSameReferenceAs(factory);
  }

  // ── DI extensions ──────────────────────────────────────────────────────

  [Test]
  public async Task AddCollectiveEventsDapper_RegistersDispatcherResolverAccessorAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IDbConnectionFactory>(new Factory());
    services.AddCollectiveEventsDapper();
    services.AddCollectiveExecutorDapper<JobModel>("wh_per_job");
    var sp = services.BuildServiceProvider();

    await Assert.That(sp.GetService<ICollectiveDispatcher>()).IsNotNull();
    await Assert.That(sp.GetService<ICollectiveSessionAccessor>()).IsTypeOf<DapperCollectiveSessionAccessor>();
    await Assert.That(sp.GetServices<ICollectiveScopeResolver>().Any(r => r.ScopeKind == "tenant")).IsTrue();
    await Assert.That(sp.GetServices<ICollectiveScopeResolver>().Any(r => r.ScopeKind == FanOutScope.KIND)).IsTrue()
      .Because("#2620: the perspectives' fan-outs run through the same dispatcher, scoped to their key and tenant");
    await Assert.That(sp.GetServices<ICollectiveEventExecutor>().Any(e => e.ModelType == typeof(JobModel))).IsTrue();
  }

  [Test]
  public async Task AddCollectiveEventsDapper_NullEntries_ThrowsAsync() {
#pragma warning disable CS0618 // the hand-passed overload is obsolete; its guard still holds
    await Assert.That(() => new ServiceCollection().AddCollectiveEventsDapper(null!))
      .Throws<ArgumentNullException>();
#pragma warning restore CS0618
  }

  [Test]
  public async Task AddCollectiveExecutorDapper_NullTableName_ThrowsAsync() {
    await Assert.That(() => new ServiceCollection().AddCollectiveExecutorDapper<JobModel>(""))
      .Throws<ArgumentException>();
  }

  /// <summary>Inert event store: the replay-applier factory below only needs IEventStore to resolve, never
  /// to be read from.</summary>
  private sealed class NoOpEventStore : IEventStore {
    public Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope,
      CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task AppendAsync<TMessage>(Guid streamId, TMessage message,
      CancellationToken cancellationToken = default) where TMessage : notnull => Task.CompletedTask;

    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
      Guid streamId, long fromSequence, CancellationToken cancellationToken = default) =>
      System.Linq.AsyncEnumerable.Empty<MessageEnvelope<TMessage>>();

    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
      Guid streamId, Guid? fromEventId, CancellationToken cancellationToken = default) =>
      System.Linq.AsyncEnumerable.Empty<MessageEnvelope<TMessage>>();

    public IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
      Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken = default) =>
      System.Linq.AsyncEnumerable.Empty<MessageEnvelope<IEvent>>();

    public Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(
      Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<MessageEnvelope<TMessage>>());

    public Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(
      Guid streamId, Guid? afterEventId, Guid upToEventId, IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<MessageEnvelope<IEvent>>());

    public Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      Task.FromResult(0L);

    public List<MessageEnvelope<IEvent>> DeserializeStreamEvents(
      IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) => [];
  }

  /// <summary>Inert event-store query over an empty set: the replay-applier factory below only needs
  /// IEventStoreQuery to resolve.</summary>
  private sealed class NoOpEventStoreQuery : IEventStoreQuery {
    public IQueryable<EventStoreRecord> Query => Array.Empty<EventStoreRecord>().AsQueryable();
    public IQueryable<EventStoreRecord> GetStreamEvents(Guid streamId) => Query;
    public IQueryable<EventStoreRecord> GetEventsByType(string eventType) => Query;
  }

  [Test]
  public async Task AddCollectiveEventsDapper_ResolvingReplayApplier_ConstructsWithoutADatabaseAsync() {
    // ICollectiveReplayApplier is TryAddScoped, so its factory body only runs once something actually
    // resolves it — a perspective rebuild, not registration time. If IEventStore/IEventStoreQuery weren't
    // both resolvable, or the factory captured the wrong collaborators, a rebuild would fail deep inside
    // DI at rebuild time instead of at startup, which is far harder to diagnose.
    var services = new ServiceCollection();
    services.AddSingleton<IEventStore>(new NoOpEventStore());
    services.AddSingleton<IEventStoreQuery>(new NoOpEventStoreQuery());
    services.AddCollectiveEventsDapper();
    var sp = services.BuildServiceProvider();

    var applier = sp.GetService<ICollectiveReplayApplier>();

    await Assert.That(applier).IsTypeOf<CollectiveReplayApplier>();
  }

  [Test]
  public async Task AddCollectiveTableDapper_RegistersTableForQueryOnlySiblingAsync() {
    // A query-only sibling has no executor, so this call is the only place its table name gets recorded.
    // Without it a handler's q.Of<TModel>() cohort filter can't resolve the sibling's table, and the
    // apply SQL fails at runtime instead of compiling correctly.
    var services = new ServiceCollection();
    services.AddCollectiveTableDapper<JobModel>("wh_per_job");
    var sp = services.BuildServiceProvider();

    var registry = sp.GetRequiredService<DapperCollectiveTableRegistry>();

    await Assert.That(registry.Tables[typeof(JobModel)]).IsEqualTo("wh_per_job__store").Because("#2773: the read model's name resolves to its store");
  }

  [Test]
  public async Task AddCollectiveTableDapper_NullTableName_ThrowsAsync() {
    await Assert.That(() => new ServiceCollection().AddCollectiveTableDapper<JobModel>(""))
      .Throws<ArgumentException>();
  }

  [Test]
  public async Task AddCollectiveExecutorDapper_ThenAddCollectiveTableDapper_ShareOneTableRegistryAsync() {
    // The table registry must be the SAME shared instance across every AddCollective*Dapper call on one
    // IServiceCollection, whatever the order or mix of executor/table-only registrations — each SQL
    // executor closes over its live Tables map at construction time, so a second registry here would
    // leave the first executor blind to tables registered afterward.
    var services = new ServiceCollection();
    services.AddCollectiveExecutorDapper<JobModel>("wh_per_job");
    services.AddCollectiveTableDapper<StatusModel>("wh_per_status");
    var sp = services.BuildServiceProvider();

    var registry = sp.GetRequiredService<DapperCollectiveTableRegistry>();

    await Assert.That(registry.Tables[typeof(JobModel)]).IsEqualTo("wh_per_job__store").Because("#2773: the read model's name resolves to its store");
    await Assert.That(registry.Tables[typeof(StatusModel)]).IsEqualTo("wh_per_status__store");
  }

  // ============================================================
  // The remaining dispatch-routing guards
  // ============================================================
  //
  // All three of these fire only when the dispatcher routed to the wrong applier, so their value
  // is entirely in the message: each names the routing decision that was wrong. Failing silently
  // — or with a cast exception from deep inside the batch loop — would leave the author looking
  // at Dapper rather than at the registry lookup that mis-routed.

  [Test]
  public async Task Applier_ModelTypeMismatch_NamesTheApplierItShouldHaveGoneToAsync() {
    // The entry belongs to a different model, so this applier's TModel cannot serve it. The
    // message names the applier the dispatcher should have used.
    var wrongModelEntry = new CollectiveApplyEntry(
      ModelType: typeof(OtherModel), EventType: typeof(EvtA), HandlerType: typeof(Handler),
      MethodName: nameof(Handler.Apply), ScopeHandling: CollectiveScopeHandling.Framework,
      SpecKind: CollectiveSpecKind.Linq, Invoker: static (h, e, q) => ((Handler)h).Apply((EvtA)e));

    await Assert.That(() => DapperCollectiveEventApplier<JobModel>.ApplyAsync(
        wrongModelEntry, new Handler(), new EvtA { Scope = new TenantCollectiveScope("t") },
        new TenantCollectiveScopeResolver(), new Factory(), "wh_per_x", _noSiblings,
        CollectiveApplyOptions.Default, default))
      .Throws<ArgumentException>()
      .WithMessageContaining(nameof(OtherModel));
  }

  [Test]
  public async Task Applier_HandlerReturningNull_SaysWhichHandlerAsync() {
    // A handler whose Apply fell through a branch returns null. Without this guard the null
    // reaches the batch loop and fails as a cast, pointing at the SQL layer instead of at the
    // handler method that produced nothing.
    var nullSpecEntry = new CollectiveApplyEntry(
      ModelType: typeof(JobModel), EventType: typeof(EvtA), HandlerType: typeof(Handler),
      MethodName: nameof(Handler.Apply), ScopeHandling: CollectiveScopeHandling.Framework,
      SpecKind: CollectiveSpecKind.Linq, Invoker: static (_, _, _) => null!);

    await Assert.That(() => DapperCollectiveEventApplier<JobModel>.ApplyAsync(
        nullSpecEntry, new Handler(), new EvtA { Scope = new TenantCollectiveScope("t") },
        new TenantCollectiveScopeResolver(), new Factory(), "wh_per_x", _noSiblings,
        CollectiveApplyOptions.Default, default))
      .Throws<InvalidOperationException>()
      .WithMessageContaining(nameof(Handler));
  }

  [Test]
  public async Task Applier_HandlerReturningAForeignSpec_IsRejectedAsync() {
    // A spec for a different model type. Casting it would apply one model's SET clause against
    // another model's table.
    var wrongSpecEntry = new CollectiveApplyEntry(
      ModelType: typeof(JobModel), EventType: typeof(EvtA), HandlerType: typeof(Handler),
      MethodName: nameof(Handler.Apply), ScopeHandling: CollectiveScopeHandling.Framework,
      SpecKind: CollectiveSpecKind.Linq, Invoker: static (h, e, q) => new object());

    await Assert.That(() => DapperCollectiveEventApplier<JobModel>.ApplyAsync(
        wrongSpecEntry, new Handler(), new EvtA { Scope = new TenantCollectiveScope("t") },
        new TenantCollectiveScopeResolver(), new Factory(), "wh_per_x", _noSiblings,
        CollectiveApplyOptions.Default, default))
      .Throws<InvalidOperationException>();
  }

  [Test]
  public async Task Applier_ValidationHappensBeforeAnyConnectionIsOpenedAsync() {
    // The connection factory in this file throws if asked. Every guard above relies on that:
    // validating after opening a connection would take a pooled connection to discover a
    // routing bug that is knowable from the arguments alone.
    var wrongModelEntry = new CollectiveApplyEntry(
      ModelType: typeof(OtherModel), EventType: typeof(EvtA), HandlerType: typeof(Handler),
      MethodName: nameof(Handler.Apply), ScopeHandling: CollectiveScopeHandling.Framework,
      SpecKind: CollectiveSpecKind.Linq, Invoker: static (h, e, _) => ((Handler)h).Apply((EvtA)e));

    await Assert.That(() => DapperCollectiveEventApplier<JobModel>.ApplyAsync(
        wrongModelEntry, new Handler(), new EvtA { Scope = new TenantCollectiveScope("t") },
        new TenantCollectiveScopeResolver(), new Factory(), "wh_per_x", _noSiblings,
        CollectiveApplyOptions.Default, default))
      .Throws<ArgumentException>()
      .Because("the factory throws when used — reaching it would mean validation ran too late");
  }

  private sealed record OtherModel {
  }
}
