// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707, CA1859 // tests assert against the interface return type

using System.Data.Common;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Hooks;
using Whizbang.Core.Serialization;
using Whizbang.Data.EFCore.Postgres.Collective;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.Postgres.Collective;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// End-to-end integration tests for the scope-only
/// <see cref="CollectiveDispatcher"/> against a real Postgres
/// testcontainer. The dispatched event carries ONLY a scope; the SQL
/// UPDATE's <c>WHERE</c> is exactly the resolver's <c>ScopeFilter</c>
/// — no captured matched-id set, no audit-pointer column write.
/// </summary>
/// <remarks>
/// <para>
/// This file pins the central invariants of the scope-level
/// determinism design:
/// </para>
/// <list type="bullet">
///   <item><description>The resolver's scope filter is the SOLE predicate (tenant B rows are entirely untouched on a tenant-A event).</description></item>
///   <item><description>Predicate re-evaluates against the current projection state at apply time — rows materialized between original "what the producer saw" and apply time ARE included (the canonical late-arrival case the 11-stream replay scenario protects).</description></item>
/// </list>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard3")]
public class CollectiveDispatcherEFCoreIntegrationTests {
  static CollectiveDispatcherEFCoreIntegrationTests() {
    AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", false);
  }

  private string? _testDatabaseName;
  private NpgsqlDataSource? _dataSource;
  private JobDbContext? _ctx;
  private string _connectionString = null!;

  // ── Scope-only WHERE: tenant filter restricts to scope ────────────────

  [Test]
  public async Task DispatchAsync_TenantScoped_AffectsAllRowsInScopeOnlyAsync() {
    // Seed: two tenants × two jobs each = four rows.
    var jobA1 = Guid.NewGuid();
    var jobA2 = Guid.NewGuid();
    var jobB1 = Guid.NewGuid();
    var jobB2 = Guid.NewGuid();

    await _seedJobAsync(jobA1, tenantId: "t-A", status: "Active");
    await _seedJobAsync(jobA2, tenantId: "t-A", status: "Active");
    await _seedJobAsync(jobB1, tenantId: "t-B", status: "Active");
    await _seedJobAsync(jobB2, tenantId: "t-B", status: "Active");

    var result = await _buildDispatcher().DispatchAsync(
      evt: new ArchiveJobsCollectiveEvent {
        Scope = new TenantCollectiveScope("t-A"),
        OccurredAt = DateTimeOffset.UtcNow,
      },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);

    await Assert.That(result.HandlerCount).IsEqualTo(1);
    await Assert.That(result.AffectedRowCount).IsEqualTo(2)
      .Because("Tenant A has two rows; both must be archived. The scope predicate is the SOLE filter — the event carries no subset enumeration.");

    await Assert.That(await _readStatusAsync(jobA1)).IsEqualTo("Archived");
    await Assert.That(await _readStatusAsync(jobA2)).IsEqualTo("Archived");
    await Assert.That(await _readStatusAsync(jobB1)).IsEqualTo("Active")
      .Because("Tenant B rows must be entirely untouched — the resolver's scope filter restricts by row.Scope.TenantId.");
    await Assert.That(await _readStatusAsync(jobB2)).IsEqualTo("Active");
  }

  // ── Per-batch progress: the lease-renewal seam fires once per committed batch ────────────────

  [Test]
  public async Task DispatchAsync_MultiBatchApply_InvokesOnBatchAppliedPerBatchAsync() {
    // 5 rows with BatchSize=2 → 3 committed batches. The callback is the lease-renewal seam: a
    // long apply that outlives its work lease gets redelivered (idempotent but wasted work), so
    // the owning worker must be able to renew DURING the apply — once per batch.
    for (var i = 0; i < 5; i++) {
      await _seedJobAsync(Guid.NewGuid(), tenantId: "t-batch", status: "Active");
    }

    var progressCalls = 0;
    var result = await _buildDispatcher(new CollectiveApplyOptions { BatchSize = 2 }).DispatchAsync(
      evt: new ArchiveJobsCollectiveEvent {
        Scope = new TenantCollectiveScope("t-batch"),
        OccurredAt = DateTimeOffset.UtcNow,
      },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      onBatchApplied: _ => {
        progressCalls++;
        return ValueTask.CompletedTask;
      },
      cancellationToken: default);

    await Assert.That(result.AffectedRowCount).IsEqualTo(5);
    await Assert.That(progressCalls).IsEqualTo(3)
      .Because("5 rows at BatchSize=2 commit in 3 batches; the progress callback must fire after " +
               "each one so the caller can renew its work lease for the apply's true duration.");
  }

  // ── Store-managed columns: a collective apply bumps updated_at + version like a per-event apply ──

  [Test]
  public async Task DispatchAsync_BumpsStoreManagedUpdatedAtAndVersionAsync() {
    // A collective apply is a set-based SQL UPDATE. If it only writes `data`, updated_at/version stay stale and
    // downstream change-detection (delta sync, mirrors, "recently changed" reads) misses the flip. It must stamp
    // both, exactly like the per-event upsert (BaseUpsertStrategy: updated_at = now, version = version + 1).
    var job = Guid.NewGuid();
    var stale = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    await using (var conn = new NpgsqlConnection(_connectionString)) {
      await conn.OpenAsync();
      await conn.ExecuteAsync("""
        INSERT INTO wh_per_collective_job (id, data, metadata, scope, created_at, updated_at, version)
        VALUES (@id, @data::jsonb, '{}'::jsonb, @scope::jsonb, @createdAt, @updatedAt, 1);
        """, new {
        id = job,
        data = JsonSerializer.Serialize(new JobModel { Status = "Active" }),
        scope = JsonSerializer.Serialize(new PerspectiveScope { TenantId = "t-stamp" }),
        createdAt = stale,
        updatedAt = stale,
      });
    }

    var before = DateTime.UtcNow;
    var result = await _buildDispatcher().DispatchAsync(
      evt: new ArchiveJobsCollectiveEvent {
        Scope = new TenantCollectiveScope("t-stamp"),
        OccurredAt = DateTimeOffset.UtcNow,
      },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);
    await Assert.That(result.AffectedRowCount).IsEqualTo(1);

    var (updatedAt, version) = await _readUpdatedAtVersionAsync(job);
    await Assert.That(version).IsEqualTo(2)
      .Because("A collective UPDATE must bump the store-managed version, like a per-event apply.");
    await Assert.That(updatedAt).IsGreaterThanOrEqualTo(before)
      .Because("A collective UPDATE must stamp updated_at = now, not leave the stale seed value.");
    await Assert.That(updatedAt.Year).IsNotEqualTo(2020)
      .Because("updated_at must no longer be the stale 2020 seed — change-detection relies on the fresh stamp.");
  }

  // ── Predicate re-evaluates at apply time (no snapshot) ────────────────

  [Test]
  public async Task DispatchAsync_RowsMaterializedAfterEventEmitted_AreIncludedAsync() {
    // Models the canonical scope-determinism case: a stream's CREATE
    // event was emitted earlier in the event sequence but didn't
    // materialize in the projection until AFTER the producer "would have
    // seen" the matched set. Replay re-orders to log order; the
    // collective event applies AFTER the create event; the late
    // materialization is included.
    //
    // We simulate the apply-time projection state by seeding the
    // late-materialized rows BEFORE calling DispatchAsync. The
    // collective event has no captured set — it sees the projection
    // state at dispatch time, period.

    // "Original" set: rows the producer saw at write time.
    var earlyA = Guid.NewGuid();
    var earlyB = Guid.NewGuid();
    await _seedJobAsync(earlyA, tenantId: "t-late", status: "Active");
    await _seedJobAsync(earlyB, tenantId: "t-late", status: "Active");

    // "Late-arriving" rows: these would have been missed by a snapshot-
    // determinism model (their stream events were emitted earlier in the
    // log but their projection materialization came later in real time).
    // In the scope-determinism model, replay puts events in log order,
    // so by the time the collective applies, these rows EXIST and the
    // predicate covers them.
    var late1 = Guid.NewGuid();
    var late2 = Guid.NewGuid();
    var late3 = Guid.NewGuid();
    await _seedJobAsync(late1, tenantId: "t-late", status: "Active");
    await _seedJobAsync(late2, tenantId: "t-late", status: "Active");
    await _seedJobAsync(late3, tenantId: "t-late", status: "Active");

    var result = await _buildDispatcher().DispatchAsync(
      evt: new ArchiveJobsCollectiveEvent {
        Scope = new TenantCollectiveScope("t-late"),
        OccurredAt = DateTimeOffset.UtcNow,
      },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);

    await Assert.That(result.AffectedRowCount).IsEqualTo(5)
      .Because("Scope-level determinism: the predicate evaluates against current projection state. The five rows visible at apply time are all affected, including the three that materialized after the original write-time enumeration. This IS the 11-stream replay invariant in miniature.");

    foreach (var id in new[] { earlyA, earlyB, late1, late2, late3 }) {
      await Assert.That(await _readStatusAsync(id)).IsEqualTo("Archived")
        .Because("Every tenant-A row at apply time gets archived, regardless of when it materialized relative to the producer's wall-clock view.");
    }
  }

  // ── Scope with no rows: 0 affected, no error ──────────────────────────

  [Test]
  public async Task DispatchAsync_ScopeWithNoRows_AffectsZeroRowsAsync() {
    var result = await _buildDispatcher().DispatchAsync(
      evt: new ArchiveJobsCollectiveEvent {
        Scope = new TenantCollectiveScope("t-empty"),
        OccurredAt = DateTimeOffset.UtcNow,
      },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);

    await Assert.That(result.HandlerCount).IsEqualTo(1)
      .Because("The handler still fires — zero affected rows is a valid outcome, not an absent subscriber.");
    await Assert.That(result.AffectedRowCount).IsEqualTo(0);
  }

  // ── Per-model Where projection: Framework refines within scope ────────

  [Test]
  public async Task DispatchAsync_FrameworkWithHandlerWhere_RefinesWithinScopeAsync() {
    // The handler projects the cohort onto its own column (Status == "Draft") via spec.Where. Under the
    // Framework default, the resolver's tenant envelope is AND-ed with it: only tenant-A Draft rows mutate.
    var draftA = Guid.NewGuid();
    var approvedA = Guid.NewGuid();
    var draftB = Guid.NewGuid();

    await _seedJobAsync(draftA, tenantId: "t-A", status: "Draft");
    await _seedJobAsync(approvedA, tenantId: "t-A", status: "Approved");
    await _seedJobAsync(draftB, tenantId: "t-B", status: "Draft");

    var result = await _buildDraftDispatcher(CollectiveScopeHandling.Framework).DispatchAsync(
      evt: new ArchiveJobsCollectiveEvent {
        Scope = new TenantCollectiveScope("t-A"),
        OccurredAt = DateTimeOffset.UtcNow,
      },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);

    await Assert.That(result.AffectedRowCount).IsEqualTo(1)
      .Because("Framework AND-composes the tenant envelope with the handler's Status=='Draft' projection — only tenant-A's single Draft row qualifies.");
    await Assert.That(await _readStatusAsync(draftA)).IsEqualTo("Archived");
    await Assert.That(await _readStatusAsync(approvedA)).IsEqualTo("Approved")
      .Because("The handler Where refines within the scope — an Approved row in the same tenant falls out.");
    await Assert.That(await _readStatusAsync(draftB)).IsEqualTo("Draft")
      .Because("The scope envelope still binds — a Draft row in a different tenant is excluded.");
  }

  // ── Per-model Where projection: Custom refines the cohort but scope STILL binds (D0 fix) ────────────

  [Test]
  public async Task DispatchAsync_CustomHandlerWhere_StillHonorsTenantScopeAsync() {
    // D0 data-safety fix: perspective tables are SHARED multi-tenant. Even under Custom — where the handler
    // owns the cohort predicate — the framework MUST still AND the tenant scope envelope, or a tenant-A event
    // rewrites tenant-B rows (cross-tenant corruption). The handler declares only its cohort (Status=='Draft') —
    // the framework guarantees the tenant filter.
    var draftA = Guid.NewGuid();
    var draftB = Guid.NewGuid();
    var approvedB = Guid.NewGuid();

    await _seedJobAsync(draftA, tenantId: "t-A", status: "Draft");
    await _seedJobAsync(draftB, tenantId: "t-B", status: "Draft");
    await _seedJobAsync(approvedB, tenantId: "t-B", status: "Approved");

    var result = await _buildDraftDispatcher(CollectiveScopeHandling.Custom).DispatchAsync(
      evt: new ArchiveJobsCollectiveEvent {
        Scope = new TenantCollectiveScope("t-A"),
        OccurredAt = DateTimeOffset.UtcNow,
      },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);

    await Assert.That(result.AffectedRowCount).IsEqualTo(1)
      .Because("Custom refines the cohort (Status=='Draft') but the framework still ANDs the tenant envelope — only tenant-A's single Draft row qualifies.");
    await Assert.That(await _readStatusAsync(draftA)).IsEqualTo("Archived");
    await Assert.That(await _readStatusAsync(draftB)).IsEqualTo("Draft")
      .Because("D0 FIX: a Draft row in tenant B must be UNTOUCHED even under Custom — the scope envelope always binds on a shared multi-tenant table.");
    await Assert.That(await _readStatusAsync(approvedB)).IsEqualTo("Approved")
      .Because("The handler Where (Status=='Draft') excludes the Approved row anyway.");
  }

  // ── Cross-perspective cohort: scope by a sibling table (correlated EXISTS) ──

  [Test]
  public async Task DispatchAsync_CrossPerspectiveCohort_ScopesBySiblingTableAsync() {
    // OrderModel-style split: the cohort's status lives on a SIBLING table (same id). The handler's
    // Where uses q.Of<JobStatusModel>().Any(...), which EF funcletizes + translates to a correlated EXISTS
    // in the ExecuteUpdate — proving cross-perspective projection end-to-end on EF Core.
    var eligible = Guid.NewGuid();   // sibling status Draft → in cohort
    var ineligible = Guid.NewGuid(); // sibling status Published → out
    var noSibling = Guid.NewGuid();  // no sibling row → out

    await _seedJobAsync(eligible, tenantId: "t-A", status: "Active");
    await _seedJobAsync(ineligible, tenantId: "t-A", status: "Active");
    await _seedJobAsync(noSibling, tenantId: "t-A", status: "Active");
    await _seedJobStatusAsync(eligible, "Draft");
    await _seedJobStatusAsync(ineligible, "Published");

    var result = await _buildCrossDispatcher().DispatchAsync(
      evt: new ArchiveJobsCollectiveEvent {
        Scope = new TenantCollectiveScope("t-A"),
        OccurredAt = DateTimeOffset.UtcNow,
      },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);

    await Assert.That(result.AffectedRowCount).IsEqualTo(1)
      .Because("Only the job whose sibling status is Draft is in the cohort (correlated EXISTS over the status table).");
    await Assert.That(await _readStatusAsync(eligible)).IsEqualTo("Archived");
    await Assert.That(await _readStatusAsync(ineligible)).IsEqualTo("Active")
      .Because("Sibling status Published is not in the eligible set.");
    await Assert.That(await _readStatusAsync(noSibling)).IsEqualTo("Active")
      .Because("No sibling row → the EXISTS correlation finds nothing.");
  }

  private static CollectiveDispatcher _buildCrossDispatcher() {
    var services = new ServiceCollection();
    var handler = new CrossPerspective();
    services.AddSingleton(handler);

    var entries = new CollectiveApplyEntry[] {
      new(
        ModelType: typeof(JobModel),
        EventType: typeof(ArchiveJobsCollectiveEvent),
        HandlerType: typeof(CrossPerspective),
        MethodName: nameof(CrossPerspective.Archive),
        ScopeHandling: CollectiveScopeHandling.Framework,
        SpecKind: CollectiveSpecKind.Linq,
        Invoker: static (h, e, q) => ((CrossPerspective)h).Archive((ArchiveJobsCollectiveEvent)e, q)
      ),
    };

    return new CollectiveDispatcher(
      services.BuildServiceProvider(),
      entries,
      [new TenantCollectiveScopeResolver()],
      [new EFCoreCollectiveEventExecutor<JobModel>()]);
  }

  // Scopes the mutated job table by a status that lives on the sibling status perspective.
  internal sealed class CrossPerspective {
    private static readonly string[] _eligible = ["Draft"];

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Invoked through the instance invoker the generator emits; a static member does not compile there.")]
    public ICollectiveSpec<JobModel> Archive(ArchiveJobsCollectiveEvent e, ICollectiveQuery q) =>
      new WhereSpec(
        s => s.SetProperty(j => j.Status, "Archived"),
        r => q.Of<JobStatusModel>().Any(st => st.Id == r.Id && _eligible.Contains(st.Data.Status)));

    private sealed record WhereSpec(
        Expression<Action<ICollectiveSetters<JobModel>>> Setters,
        Expression<Func<PerspectiveRow<JobModel>, bool>>? Where) : ICollectiveSpec<JobModel>;
  }

  // ── Setup / teardown / DbContext ──────────────────────────────────────

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _testDatabaseName = (await PerTestDatabaseFactory.CreateAsync("collective")).Name;

    var builder = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _testDatabaseName,
      Timezone = "UTC",
      IncludeErrorDetail = true,
    };
    _connectionString = builder.ConnectionString;

    var dataSourceBuilder = new NpgsqlDataSourceBuilder(_connectionString);
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    dataSourceBuilder.ConfigureJsonOptions(jsonOptions);
    dataSourceBuilder.EnableDynamicJson();
    _dataSource = dataSourceBuilder.Build();

    _ctx = _newContext();
    await _initSchemaAsync();
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_ctx is not null) {
      await _ctx.DisposeAsync();
      _ctx = null;
    }
    if (_dataSource is not null) {
      await _dataSource.DisposeAsync();
      _dataSource = null;
    }
    if (_testDatabaseName is not null) {
      await PerTestDatabaseFactory.DropAsync(_testDatabaseName);
      _testDatabaseName = null;
    }
  }

  internal sealed class JobModel {
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset? ArchivedAt { get; set; }
  }

  [SuppressIndexAdvisory("test fixture; the table holds a handful of rows")]
  internal sealed class JobStatusModel {
    public string Status { get; set; } = string.Empty;
  }

  internal sealed class OverlayModel {
    public Guid Id { get; set; }
    public bool IsActive { get; set; }
    public Guid GlobalTemplateId { get; set; }
    public bool Marked { get; set; }
  }

  private sealed class JobDbContext(DbContextOptions<JobDbContext> options) : DbContext(options) {

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      base.OnModelCreating(modelBuilder);
      _mapRow<JobModel>(modelBuilder, "wh_per_collective_job");
      _mapRow<JobStatusModel>(modelBuilder, "wh_per_collective_job_status");
      _mapRow<OverlayModel>(modelBuilder, "wh_per_collective_overlay");
      _mapRow<StrongIdOverlayModel>(modelBuilder, "wh_per_collective_strong_id_overlay");
      // POLYMORPHIC model mapping: Data is a SCALAR jsonb column (Property + HasColumnType), NOT
      // ComplexProperty().ToJson(). This is exactly what a consumer's generator produces for perspective models with
      // [JsonPolymorphic] members (e.g. a tenant-fields model whose field cells are polymorphic). EF Core 10
      // rejects native nested SetProperty(j => j.Data.Sub, …) on this shape — there is no complex
      // sub-property — with "does not represent a valid property to be set".
      modelBuilder.Entity<PerspectiveRow<CellsModel>>(e => {
        e.ToTable("wh_per_collective_cells");
        e.HasKey(x => x.Id);
        e.Property(x => x.Id).HasColumnName("id");
        e.Property(x => x.Data).HasColumnName("data").HasColumnType("jsonb");
        e.Property(x => x.Metadata).HasColumnName("metadata").HasColumnType("jsonb");
        e.Property(x => x.Scope).HasColumnName("scope").HasColumnType("jsonb");
        e.Property(x => x.CreatedAt).HasColumnName("created_at");
        e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        e.Property(x => x.Version).HasColumnName("version");
      });
      modelBuilder.Entity<PerspectiveRow<PolymorphicStrongIdModel>>(e => {
        e.ToTable("wh_per_collective_poly_strong_id");
        e.HasKey(x => x.Id);
        e.Property(x => x.Id).HasColumnName("id");
        e.Property(x => x.Data).HasColumnName("data").HasColumnType("jsonb")
          .HasConversion(Whizbang.Data.EFCore.Postgres.Perspectives.PerspectiveDocumentSerialization.ConverterFor<PolymorphicStrongIdModel>());
        e.Property(x => x.Metadata).HasColumnName("metadata").HasColumnType("jsonb");
        e.Property(x => x.Scope).HasColumnName("scope").HasColumnType("jsonb");
        e.Property(x => x.CreatedAt).HasColumnName("created_at");
        e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        e.Property(x => x.Version).HasColumnName("version");
      });
    }

    private static void _mapRow<TModel>(ModelBuilder modelBuilder, string table) where TModel : class {
      modelBuilder.Entity<PerspectiveRow<TModel>>(e => {
        e.ToTable(table);
        e.HasKey(x => x.Id);
        e.Property(x => x.Id).HasColumnName("id");
        // Mirror the PRODUCTION turnkey mapping (EFCoreSnippets): Data is an EF Core 10
        // ComplexProperty().ToJson() complex type, NOT a scalar jsonb column. This is the mapping a
        // consumer's generator actually produces, and the one the collective rewriter must support. (Metadata/Scope stay
        // scalar jsonb here — they are not mutated or materialized by these tests, so keeping them simple
        // avoids unrelated complex-collection materialization noise.)
        e.ComplexProperty(x => x.Data, d => d.ToJson("data"));
        e.Property(x => x.Metadata).HasColumnName("metadata").HasColumnType("jsonb");
        e.Property(x => x.Scope).HasColumnName("scope").HasColumnType("jsonb");
        e.Property(x => x.CreatedAt).HasColumnName("created_at");
        e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        e.Property(x => x.Version).HasColumnName("version");
      });
    }
  }

  private readonly List<string> _capturedSql = [];

  // A batch statement (#1969): it selects the batch, moves the apply's progress record and updates the batch.
  private static bool _isBatchStatement(string sql) => sql.Contains("wb_applied AS (UPDATE", StringComparison.Ordinal);

  private JobDbContext _newContext() {
    var optionsBuilder = new DbContextOptionsBuilder<JobDbContext>();
    optionsBuilder.UseNpgsql(_dataSource!, npg => npg.UseWhizbangFunctions())
      .AddInterceptors(new SqlCaptureInterceptor(_capturedSql))
      .ConfigureWarnings(w => w.Ignore(
        Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning));
    return new JobDbContext(optionsBuilder.Options);
  }

  // A production-shaped context with EnableRetryOnFailure (NpgsqlRetryingExecutionStrategy), which forbids a
  // user-initiated BeginTransaction outside strategy.ExecuteAsync.
  private JobDbContext _newRetryingContext() {
    var optionsBuilder = new DbContextOptionsBuilder<JobDbContext>();
    optionsBuilder.UseNpgsql(_dataSource!, npg => npg.UseWhizbangFunctions().EnableRetryOnFailure())
      .ConfigureWarnings(w => w.Ignore(
        Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning));
    return new JobDbContext(optionsBuilder.Options);
  }

  private async Task _initSchemaAsync() {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    await CollectiveApplyProgressTable.CreateAsync(conn);
    await conn.ExecuteAsync("""
      CREATE TABLE IF NOT EXISTS wh_per_collective_job (
        id UUID PRIMARY KEY,
        data JSONB NOT NULL,
        metadata JSONB NOT NULL,
        scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL,
        updated_at TIMESTAMPTZ NOT NULL,
        sys_created_at TIMESTAMPTZ,
        sys_updated_at TIMESTAMPTZ,
        version INTEGER NOT NULL
      );
      CREATE TABLE IF NOT EXISTS wh_per_collective_job_status (
        id UUID PRIMARY KEY,
        data JSONB NOT NULL,
        metadata JSONB NOT NULL,
        scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL,
        updated_at TIMESTAMPTZ NOT NULL,
        sys_created_at TIMESTAMPTZ,
        sys_updated_at TIMESTAMPTZ,
        version INTEGER NOT NULL
      );
      CREATE TABLE IF NOT EXISTS wh_per_collective_cells (
        id UUID PRIMARY KEY,
        data JSONB NOT NULL,
        metadata JSONB NOT NULL,
        scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL,
        updated_at TIMESTAMPTZ NOT NULL,
        sys_created_at TIMESTAMPTZ,
        sys_updated_at TIMESTAMPTZ,
        version INTEGER NOT NULL
      );
      CREATE TABLE IF NOT EXISTS wh_per_collective_overlay (
        id UUID PRIMARY KEY,
        data JSONB NOT NULL,
        metadata JSONB NOT NULL,
        scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL,
        updated_at TIMESTAMPTZ NOT NULL,
        sys_created_at TIMESTAMPTZ,
        sys_updated_at TIMESTAMPTZ,
        version INTEGER NOT NULL
      );
      CREATE TABLE IF NOT EXISTS wh_per_collective_strong_id_overlay (
        id UUID PRIMARY KEY,
        data JSONB NOT NULL,
        metadata JSONB NOT NULL,
        scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL,
        updated_at TIMESTAMPTZ NOT NULL,
        sys_created_at TIMESTAMPTZ,
        sys_updated_at TIMESTAMPTZ,
        version INTEGER NOT NULL
      );
      CREATE TABLE IF NOT EXISTS wh_per_collective_poly_strong_id (
        id UUID PRIMARY KEY,
        data JSONB NOT NULL,
        metadata JSONB NOT NULL,
        scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL,
        updated_at TIMESTAMPTZ NOT NULL,
        sys_created_at TIMESTAMPTZ,
        sys_updated_at TIMESTAMPTZ,
        version INTEGER NOT NULL
      );
      """);
  }

  private async Task _seedJobStatusAsync(Guid id, string status) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    await conn.ExecuteAsync("""
      INSERT INTO wh_per_collective_job_status
        (id, data, metadata, scope, created_at, updated_at, version)
      VALUES
        (@id, @data::jsonb, '{}'::jsonb, '{}'::jsonb, @createdAt, @updatedAt, 1);
      """, new {
      id,
      data = JsonSerializer.Serialize(new JobStatusModel { Status = status }),
      createdAt = DateTime.UtcNow,
      updatedAt = DateTime.UtcNow,
    });
  }

  private async Task _seedJobAsync(Guid id, string tenantId, string status) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();

    var dataJson = JsonSerializer.Serialize(new JobModel { Status = status });
    var scopeJson = JsonSerializer.Serialize(new PerspectiveScope { TenantId = tenantId });

    await conn.ExecuteAsync("""
      INSERT INTO wh_per_collective_job
        (id, data, metadata, scope, created_at, updated_at, version)
      VALUES
        (@id, @data::jsonb, '{}'::jsonb, @scope::jsonb, @createdAt, @updatedAt, 1);
      """, new {
      id,
      data = dataJson,
      scope = scopeJson,
      createdAt = DateTime.UtcNow,
      updatedAt = DateTime.UtcNow,
    });
  }

  private async Task<string> _readStatusAsync(Guid id) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT data->>'Status' FROM wh_per_collective_job WHERE id = @id;";
    cmd.Parameters.AddWithValue(nameof(id), id);
    var result = await cmd.ExecuteScalarAsync();
    return (string)result!;
  }

  private async Task<(DateTime UpdatedAt, int Version)> _readUpdatedAtVersionAsync(Guid id) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT updated_at, version FROM wh_per_collective_job WHERE id = @id;";
    cmd.Parameters.AddWithValue(nameof(id), id);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (await reader.GetFieldValueAsync<DateTime>(0), reader.GetInt32(1));
  }

  private static CollectiveDispatcher _buildDispatcher(CollectiveApplyOptions? applyOptions = null) {
    var services = new ServiceCollection();
    var handler = new JobPerspective();
    services.AddSingleton(handler);

    var entries = new CollectiveApplyEntry[] {
      new(
        ModelType: typeof(JobModel),
        EventType: typeof(ArchiveJobsCollectiveEvent),
        HandlerType: typeof(JobPerspective),
        MethodName: nameof(JobPerspective.ArchiveJobs),
        ScopeHandling: CollectiveScopeHandling.Framework,
        SpecKind: CollectiveSpecKind.Linq,
        Invoker: static (h, e, _) => ((JobPerspective)h).ArchiveJobs((ArchiveJobsCollectiveEvent)e)
      ),
    };

    return new CollectiveDispatcher(
      services.BuildServiceProvider(),
      entries,
      [new TenantCollectiveScopeResolver()],
      [new EFCoreCollectiveEventExecutor<JobModel>(applyOptions)]);
  }

  // ── Apply hooks (collective path, EF Core) ────────────────────────────

  private static CollectiveDispatcher _buildDispatcherWithHooks(CollectiveApplyHookRegistry hooks) {
    var services = new ServiceCollection();
    services.AddSingleton(new JobPerspective());
    var entries = new CollectiveApplyEntry[] {
      new(typeof(JobModel), typeof(ArchiveJobsCollectiveEvent), typeof(JobPerspective),
        nameof(JobPerspective.ArchiveJobs), CollectiveScopeHandling.Framework, CollectiveSpecKind.Linq,
        static (h, e, _) => ((JobPerspective)h).ArchiveJobs((ArchiveJobsCollectiveEvent)e)),
    };
    return new CollectiveDispatcher(
      services.BuildServiceProvider(), entries,
      [new TenantCollectiveScopeResolver()],
      [new EFCoreCollectiveEventExecutor<JobModel>(hookRegistry: hooks)]);
  }

  private sealed class CollectiveHook<TMarker>(Action<ICollectiveApplyHookBuilder<TMarker>, ApplyHookContext> body)
      : ICollectiveApplyHook<TMarker> {
    public void Configure(ICollectiveApplyHookBuilder<TMarker> builder, ApplyHookContext context) => body(builder, context);
  }

  private interface IUnrelatedMarker; // a marker JobModel does NOT implement

  private static async Task<int> _dispatchArchiveAsync(CollectiveDispatcher dispatcher, JobDbContext ctx, string tenant) {
    var result = await dispatcher.DispatchAsync(
      new ArchiveJobsCollectiveEvent { Scope = new TenantCollectiveScope(tenant), OccurredAt = DateTimeOffset.UtcNow },
      Guid.NewGuid(), ctx, default);
    return result.AffectedRowCount;
  }

  [Test]
  public async Task Hook_SetProperty_OverridesSpecField_AndLastRegisteredWinsAsync() {
    var job = Guid.NewGuid();
    await _seedJobAsync(job, tenantId: "t-A", status: "Active");

    // Two hooks both set Status; hook setters append after the spec's Status="Archived", and the last-registered
    // hook wins (nested jsonb_set) — proving accumulation + registration order end-to-end.
    var hooks = WhizbangApplyHooks.CreateCollectiveWithDefaults()
      .Register<JobModel>(new CollectiveHook<JobModel>((b, _) => b.SetProperty(j => j.Status, "first")))
      .Register<JobModel>(new CollectiveHook<JobModel>((b, _) => b.SetProperty(j => j.Status, "second")));

    await _dispatchArchiveAsync(_buildDispatcherWithHooks(hooks), _ctx!, "t-A");

    await Assert.That(await _readStatusAsync(job)).IsEqualTo("second")
      .Because("Hook SetProperty is appended after the spec setter and the last-registered hook wins.");
  }

  [Test]
  public async Task Hook_SetColumn_OverridesDefaultUpdatedAt_AndSkipsVersionBumpAsync() {
    var job = Guid.NewGuid();
    await _seedJobAsync(job, tenantId: "t-A", status: "Active");
    var sentinel = new DateTimeOffset(2099, 3, 4, 5, 6, 7, TimeSpan.Zero);

    // Override the documented default key: stamp a sentinel updated_at and deliberately DO NOT bump version.
    var hooks = WhizbangApplyHooks.CreateCollectiveWithDefaults()
      .Register<object>(new CollectiveHook<object>((b, _) => b.SetColumn(ApplyHookColumns.UPDATED_AT, sentinel)),
        key: WhizbangApplyHookKeys.TIMESTAMPS);

    await _dispatchArchiveAsync(_buildDispatcherWithHooks(hooks), _ctx!, "t-A");

    var (updatedAt, version) = await _readUpdatedAtVersionAsync(job);
    await Assert.That(updatedAt.Year).IsEqualTo(2099)
      .Because("Re-registering whizbang.timestamps replaces the default stamp — updated_at is the sentinel.");
    await Assert.That(version).IsEqualTo(1)
      .Because("The override sets updated_at but does not BumpVersion, so version stays 1 — the default bump was replaced.");
  }

  /// <summary>
  /// A hook may clear a nullable store column: the null is bound as SQL NULL, so the column ends up
  /// NULL rather than the bind failing on a parameter with no value.
  /// </summary>
  [Test]
  public async Task Hook_SetColumnToNull_ClearsANullableStoreColumnAsync() {
    var job = Guid.NewGuid();
    await _seedJobAsync(job, tenantId: "t-A", status: "Active");
    await using (var seed = new NpgsqlConnection(_connectionString)) {
      await seed.OpenAsync();
      await seed.ExecuteAsync("UPDATE wh_per_collective_job SET sys_created_at = NOW() WHERE id = @job", new { job });
    }

    var hooks = WhizbangApplyHooks.CreateCollectiveWithDefaults()
      .Register<JobModel>(new CollectiveHook<JobModel>((b, _) => b.SetColumn("sys_created_at", null)));

    await _dispatchArchiveAsync(_buildDispatcherWithHooks(hooks), _ctx!, "t-A");

    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    var cleared = await conn.ExecuteScalarAsync<bool>(
      "SELECT sys_created_at IS NULL FROM wh_per_collective_job WHERE id = @job", new { job });
    await Assert.That(cleared).IsTrue();
    await Assert.That(await _readStatusAsync(job)).IsEqualTo("Archived")
      .Because("the spec still applies alongside the hook's column");
  }

  [Test]
  public async Task Hook_RemoveSetter_DropsASpecFieldSetterAsync() {
    var job = Guid.NewGuid();
    await _seedJobAsync(job, tenantId: "t-A", status: "Active");

    var hooks = WhizbangApplyHooks.CreateCollectiveWithDefaults()
      .Register<JobModel>(new CollectiveHook<JobModel>((b, _) => b.RemoveSetter(j => j.Status)));

    await _dispatchArchiveAsync(_buildDispatcherWithHooks(hooks), _ctx!, "t-A");

    await Assert.That(await _readStatusAsync(job)).IsEqualTo("Active")
      .Because("RemoveSetter(Status) drops the spec's Status=\"Archived\" setter — Status stays its seeded value.");
  }

  [Test]
  public async Task Hook_AndWhere_RefinesTheCohortAsync() {
    var active = Guid.NewGuid();
    var draft = Guid.NewGuid();
    await _seedJobAsync(active, tenantId: "t-A", status: "Active");
    await _seedJobAsync(draft, tenantId: "t-A", status: "Draft");

    var hooks = WhizbangApplyHooks.CreateCollectiveWithDefaults()
      .Register<JobModel>(new CollectiveHook<JobModel>((b, _) => b.AndWhere(j => j.Status == "Active")));

    var affected = await _dispatchArchiveAsync(_buildDispatcherWithHooks(hooks), _ctx!, "t-A");

    await Assert.That(affected).IsEqualTo(1)
      .Because("AndWhere(Status==\"Active\") narrows the scope cohort to just the Active row.");
    await Assert.That(await _readStatusAsync(active)).IsEqualTo("Archived");
    await Assert.That(await _readStatusAsync(draft)).IsEqualTo("Draft")
      .Because("The Draft row falls out of the hook-refined cohort — untouched.");
  }

  [Test]
  public async Task Hook_ReplaceWhere_SwapsCohortButScopeStillBindsAsync() {
    var activeA = Guid.NewGuid();
    var draftA = Guid.NewGuid();
    var draftB = Guid.NewGuid();
    await _seedJobAsync(activeA, tenantId: "t-A", status: "Active");
    await _seedJobAsync(draftA, tenantId: "t-A", status: "Draft");
    await _seedJobAsync(draftB, tenantId: "t-B", status: "Draft");

    var hooks = WhizbangApplyHooks.CreateCollectiveWithDefaults()
      .Register<JobModel>(new CollectiveHook<JobModel>((b, _) => b.ReplaceWhere(j => j.Status == "Draft")));

    var affected = await _dispatchArchiveAsync(_buildDispatcherWithHooks(hooks), _ctx!, "t-A");

    await Assert.That(affected).IsEqualTo(1)
      .Because("ReplaceWhere(Status==\"Draft\") swaps the cohort to Draft rows, but the tenant scope still binds.");
    await Assert.That(await _readStatusAsync(draftA)).IsEqualTo("Archived");
    await Assert.That(await _readStatusAsync(activeA)).IsEqualTo("Active")
      .Because("Active is no longer in the replaced cohort.");
    await Assert.That(await _readStatusAsync(draftB)).IsEqualTo("Draft")
      .Because("D0: the scope envelope still binds under ReplaceWhere — tenant B is untouched.");
  }

  [Test]
  public async Task Hook_NonMatchingMarker_IsNotAppliedAsync() {
    var job = Guid.NewGuid();
    await _seedJobAsync(job, tenantId: "t-A", status: "Active");
    var sentinel = new DateTimeOffset(1999, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // A hook gated on a marker JobModel does NOT implement must not fire — updated_at stays the default stamp.
    // Registered UNKEYED (appends) so the default whizbang.timestamps hook stays in place and still fires.
    var hooks = WhizbangApplyHooks.CreateCollectiveWithDefaults()
      .Register<IUnrelatedMarker>(new CollectiveHook<IUnrelatedMarker>((b, _) => b.SetColumn(ApplyHookColumns.UPDATED_AT, sentinel)));

    var before = DateTime.UtcNow.AddSeconds(-5);
    await _dispatchArchiveAsync(_buildDispatcherWithHooks(hooks), _ctx!, "t-A");

    var (updatedAt, version) = await _readUpdatedAtVersionAsync(job);
    await Assert.That(updatedAt.Year).IsNotEqualTo(1999)
      .Because("The IUnrelatedMarker hook does not match JobModel, so its sentinel stamp never applies.");
    await Assert.That(updatedAt).IsGreaterThanOrEqualTo(before)
      .Because("The default whizbang.timestamps hook still stamps updated_at ~now for JobModel.");
    await Assert.That(version).IsEqualTo(2)
      .Because("Only the default hook fired — it bumped version 1 → 2.");
  }

  internal sealed class JobPerspective {
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Invoked through the instance invoker the generator emits; a static member does not compile there.")]
    public ICollectiveSpec<JobModel> ArchiveJobs(ArchiveJobsCollectiveEvent e) =>
      new Spec(s => s
        .SetProperty(j => j.Status, "Archived")
        .SetProperty(j => j.ArchivedAt, e.OccurredAt));

    private sealed record Spec(Expression<Action<ICollectiveSetters<JobModel>>> Setters)
      : ICollectiveSpec<JobModel>;
  }

  // ── Computed comparison setter: single-active flip on the EF Core driver ───────────────────────────────

  [Test]
  public async Task DispatchAsync_ComputedComparisonSetter_FlipsSingleActive_AtomicallyAsync() {
    var gid = Guid.NewGuid();
    var otherGid = Guid.NewGuid();
    var target = Guid.NewGuid();     // becomes active
    var sibling = Guid.NewGuid();    // currently active → deactivated
    var unrelated = Guid.NewGuid();  // different global template → untouched

    await _seedOverlayAsync(target, "t-A", isActive: false, gid);
    await _seedOverlayAsync(sibling, "t-A", isActive: true, gid);
    await _seedOverlayAsync(unrelated, "t-A", isActive: true, otherGid);

    var result = await _buildOverlayDispatcher().DispatchAsync(
      evt: new SetActiveEvent { OverlayId = target, GlobalTemplateId = gid, Scope = new TenantCollectiveScope("t-A") },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);

    await Assert.That(result.AffectedRowCount).IsEqualTo(2)
      .Because("Both siblings under the global template are updated by the one computed set-based UPDATE.");
    await Assert.That(await _readIsActiveAsync(target)).IsTrue()
      .Because("SET IsActive = (Id == target) → true for the target on EF Core's ComplexProperty ToJson mapping.");
    await Assert.That(await _readIsActiveAsync(sibling)).IsFalse()
      .Because("Same computed setter → false for the sibling, atomically deactivating the prior active.");
    await Assert.That(await _readIsActiveAsync(unrelated)).IsTrue()
      .Because("A different global template is outside the Where cohort → untouched.");
  }

  private static CollectiveDispatcher _buildOverlayDispatcher() {
    var services = new ServiceCollection();
    services.AddSingleton(new OverlayActivePerspective());
    var entries = new CollectiveApplyEntry[] {
      new(
        ModelType: typeof(OverlayModel),
        EventType: typeof(SetActiveEvent),
        HandlerType: typeof(OverlayActivePerspective),
        MethodName: nameof(OverlayActivePerspective.SetActive),
        ScopeHandling: CollectiveScopeHandling.Custom,
        SpecKind: CollectiveSpecKind.Linq,
        Invoker: static (h, e, _) => ((OverlayActivePerspective)h).SetActive((SetActiveEvent)e)),
    };
    return new CollectiveDispatcher(
      services.BuildServiceProvider(),
      entries,
      [new TenantCollectiveScopeResolver()],
      [new EFCoreCollectiveEventExecutor<OverlayModel>()]);
  }

  internal sealed class OverlayActivePerspective {
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Invoked through the instance invoker the generator emits; a static member does not compile there.")]
    public ICollectiveSpec<OverlayModel> SetActive(SetActiveEvent e) =>
      new WhereSpec(
        s => s.SetProperty(o => o.IsActive, o => o.Id == e.OverlayId),
        r => r.Data.GlobalTemplateId == e.GlobalTemplateId);

    // A SECOND apply for the SAME (event, model) — proves the dispatcher fans out to multiple
    // [CollectiveApplyFor] methods per (event, model), which a consumer's overlay redesign (apply + clear on the
    // jobs perspective off one event) depends on.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Invoked through the instance invoker the generator emits; a static member does not compile there.")]
    public ICollectiveSpec<OverlayModel> MarkAll(SetActiveEvent e) =>
      new WhereSpec(
        s => s.SetProperty(o => o.Marked, true),
        r => r.Data.GlobalTemplateId == e.GlobalTemplateId);

    private sealed record WhereSpec(
        Expression<Action<ICollectiveSetters<OverlayModel>>> Setters,
        Expression<Func<PerspectiveRow<OverlayModel>, bool>>? Where) : ICollectiveSpec<OverlayModel>;
  }

  internal sealed class StrongIdOverlayModel {
    public TestOrderId OrderId { get; set; }
    public bool IsActive { get; set; }
    public Guid GlobalTemplateId { get; set; }
  }

  internal sealed class StrongIdOverlayActivePerspective {
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Invoked through the instance invoker the generator emits; a static member does not compile there.")]
    public ICollectiveSpec<StrongIdOverlayModel> SetActive(SetActiveEvent e) {
      var activated = TestOrderId.From(e.OverlayId);
      return new WhereSpec(
        s => s.SetProperty(o => o.IsActive, o => o.OrderId == activated),
        r => r.Data.GlobalTemplateId == e.GlobalTemplateId);
    }

    private sealed record WhereSpec(
        Expression<Action<ICollectiveSetters<StrongIdOverlayModel>>> Setters,
        Expression<Func<PerspectiveRow<StrongIdOverlayModel>, bool>>? Where) : ICollectiveSpec<StrongIdOverlayModel>;
  }

  /// <summary>
  /// A computed setter that compares a strong id finds the row whatever form the id is stored in, the object form an
  /// earlier release wrote or the UUID string (#2518).
  /// </summary>
  [Test]
  public async Task DispatchAsync_AComparisonOnAStrongId_MatchesItInEitherStoredFormAsync() {
    var gid = Guid.CreateVersion7();
    var (objectForm, uuidString) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _seedStrongIdOverlayAsync(objectForm, $$"""{"Value": "{{objectForm}}"}""", gid);
    await _seedStrongIdOverlayAsync(uuidString, $"\"{uuidString}\"", gid);
    var services = new ServiceCollection();
    services.AddSingleton(new StrongIdOverlayActivePerspective());
    var dispatcher = new CollectiveDispatcher(
      services.BuildServiceProvider(),
      [new(typeof(StrongIdOverlayModel), typeof(SetActiveEvent), typeof(StrongIdOverlayActivePerspective),
        nameof(StrongIdOverlayActivePerspective.SetActive), CollectiveScopeHandling.Custom, CollectiveSpecKind.Linq,
        static (h, e, _) => ((StrongIdOverlayActivePerspective)h).SetActive((SetActiveEvent)e))],
      [new TenantCollectiveScopeResolver()],
      [new EFCoreCollectiveEventExecutor<StrongIdOverlayModel>()]);
    async Task<bool> activateAsync(Guid target) {
      await dispatcher.DispatchAsync(
        new SetActiveEvent { OverlayId = target, GlobalTemplateId = gid, Scope = new TenantCollectiveScope("t-A") },
        Guid.NewGuid(), _ctx!, default);
      return await _readStrongIdOverlayActiveAsync(target);
    }

    var objectFormMatched = await activateAsync(objectForm);
    var uuidStringMatched = await activateAsync(uuidString);

    await Assert.That(objectFormMatched).IsTrue().Because("the comparison reads the object form's Value");
    await Assert.That(uuidStringMatched).IsTrue();
    await Assert.That(await _readStrongIdOverlayActiveAsync(objectForm)).IsFalse()
      .Because("the second event's comparison is false for the first row");
  }

  public class PolymorphicStrongIdBase {
    public TestOrderId OrderId { get; set; }
  }

  public sealed class PolymorphicStrongIdModel : PolymorphicStrongIdBase {
    public bool IsActive { get; set; }
    public TestOrderId GroupId { get; set; }
  }

  internal sealed class PolymorphicStrongIdPerspective {
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Invoked through the instance invoker the generator emits; a static member does not compile there.")]
    public ICollectiveSpec<PolymorphicStrongIdModel> SetActiveAndGroup(SetActiveEvent e) {
      var activated = TestOrderId.From(e.OverlayId);
      var group = TestOrderId.From(e.GlobalTemplateId);
      return new WhereSpec(
        s => s.SetProperty(o => o.IsActive, o => o.OrderId == activated)
              .SetProperty(o => o.GroupId, group),
        r => r.Data.GroupId == group);
    }

    private sealed record WhereSpec(
        Expression<Action<ICollectiveSetters<PolymorphicStrongIdModel>>> Setters,
        Expression<Func<PerspectiveRow<PolymorphicStrongIdModel>, bool>>? Where) : ICollectiveSpec<PolymorphicStrongIdModel>;
  }

  /// <summary>
  /// On a polymorphic table (scalar <c>jsonb</c> mapping), collective setters and predicates handle strongly-typed
  /// ids (including inherited properties) in both stored forms (#3096).
  /// </summary>
  [Test]
  public async Task DispatchAsync_PolymorphicTableWithStrongIds_MatchesBothFormsAndWritesGateFormAsync() {
    var group = Guid.CreateVersion7();
    var (objectForm, uuidString) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await using (var conn = new NpgsqlConnection(_connectionString)) {
      await conn.OpenAsync();
      var scopeJson = JsonSerializer.Serialize(new PerspectiveScope { TenantId = "t-A" });
      await conn.ExecuteAsync("""
        INSERT INTO wh_per_collective_poly_strong_id (id, data, metadata, scope, created_at, updated_at, version)
        VALUES
          (@id1, @d1::jsonb, '{}'::jsonb, @scope::jsonb, now(), now(), 1),
          (@id2, @d2::jsonb, '{}'::jsonb, @scope::jsonb, now(), now(), 1);
        """, new {
        id1 = objectForm,
        d1 = $$$"""{"OrderId": {"Value": "{{{objectForm}}}"}, "IsActive": false, "GroupId": {"Value": "{{{group}}}"}}""",
        id2 = uuidString,
        d2 = $$"""{"OrderId": "{{uuidString}}", "IsActive": false, "GroupId": "{{group}}"}""",
        scope = scopeJson,
      });
    }
    var services = new ServiceCollection();
    services.AddSingleton(new PolymorphicStrongIdPerspective());
    var dispatcher = new CollectiveDispatcher(
      services.BuildServiceProvider(),
      [new(typeof(PolymorphicStrongIdModel), typeof(SetActiveEvent), typeof(PolymorphicStrongIdPerspective),
        nameof(PolymorphicStrongIdPerspective.SetActiveAndGroup), CollectiveScopeHandling.Custom, CollectiveSpecKind.Linq,
        static (h, e, _) => ((PolymorphicStrongIdPerspective)h).SetActiveAndGroup((SetActiveEvent)e))],
      [new TenantCollectiveScopeResolver()],
      [new EFCoreCollectiveEventExecutor<PolymorphicStrongIdModel>()]);

    var result = await dispatcher.DispatchAsync(
      new SetActiveEvent { OverlayId = objectForm, GlobalTemplateId = group, Scope = new TenantCollectiveScope("t-A") },
      Guid.NewGuid(), _ctx!, default);

    await Assert.That(result.AffectedRowCount).IsEqualTo(2);
    await using var check = new NpgsqlConnection(_connectionString);
    await check.OpenAsync();
    var active1 = await check.ExecuteScalarAsync<bool>("SELECT (data->>'IsActive')::bool FROM wh_per_collective_poly_strong_id WHERE id = @id;", new { id = objectForm });
    var active2 = await check.ExecuteScalarAsync<bool>("SELECT (data->>'IsActive')::bool FROM wh_per_collective_poly_strong_id WHERE id = @id;", new { id = uuidString });
    var storedGroup = await check.ExecuteScalarAsync<string>("SELECT (data->'GroupId')::text FROM wh_per_collective_poly_strong_id WHERE id = @id;", new { id = objectForm });
    await Assert.That(active1).IsTrue();
    await Assert.That(active2).IsFalse();
    await Assert.That(storedGroup).IsEqualTo($$"""{"Value": "{{group}}"}""");

    // When the gate is open (or scoped to UUID string), the collective setter writes the UUID string instead.
    using (Whizbang.Data.Postgres.StrongIdDocumentForms.ScopeTo(uuidString: true)) {
      var openResult = await dispatcher.DispatchAsync(
        new SetActiveEvent { OverlayId = uuidString, GlobalTemplateId = group, Scope = new TenantCollectiveScope("t-A") },
        Guid.NewGuid(), _ctx!, default);
      await Assert.That(openResult.AffectedRowCount).IsEqualTo(2);
    }
    var storedGroupAfterOpen = await check.ExecuteScalarAsync<string>("SELECT (data->'GroupId')::text FROM wh_per_collective_poly_strong_id WHERE id = @id;", new { id = objectForm });
    await Assert.That(storedGroupAfterOpen).IsEqualTo($"\"{group}\"");
  }

  private async Task _seedStrongIdOverlayAsync(Guid id, string storedOrderId, Guid globalTemplateId) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    var data = $$"""{"OrderId": {{storedOrderId}}, "IsActive": false, "GlobalTemplateId": "{{globalTemplateId}}"}""";
    var scopeJson = JsonSerializer.Serialize(new PerspectiveScope { TenantId = "t-A" });
    await conn.ExecuteAsync("""
      INSERT INTO wh_per_collective_strong_id_overlay (id, data, metadata, scope, created_at, updated_at, version)
      VALUES (@id, @data::jsonb, '{}'::jsonb, @scope::jsonb, now(), now(), 1);
      """, new { id, data, scope = scopeJson });
  }

  private async Task<bool> _readStrongIdOverlayActiveAsync(Guid id) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT (data->>'IsActive')::bool FROM wh_per_collective_strong_id_overlay WHERE id = @id;";
    cmd.Parameters.AddWithValue(nameof(id), id);
    return (bool)(await cmd.ExecuteScalarAsync())!;
  }

  [Test]
  public async Task DispatchAsync_TwoAppliesSameModelSameEvent_BothApplyAsync() {
    var gid = Guid.NewGuid();
    var target = Guid.NewGuid();
    var sibling = Guid.NewGuid();
    await _seedOverlayAsync(target, "t-A", isActive: false, gid);
    await _seedOverlayAsync(sibling, "t-A", isActive: true, gid);

    var services = new ServiceCollection();
    services.AddSingleton(new OverlayActivePerspective());
    // TWO entries, same event, same model, different methods.
    var entries = new CollectiveApplyEntry[] {
      new(typeof(OverlayModel), typeof(SetActiveEvent), typeof(OverlayActivePerspective),
        nameof(OverlayActivePerspective.SetActive), CollectiveScopeHandling.Custom, CollectiveSpecKind.Linq,
        static (h, e, q) => ((OverlayActivePerspective)h).SetActive((SetActiveEvent)e)),
      new(typeof(OverlayModel), typeof(SetActiveEvent), typeof(OverlayActivePerspective),
        nameof(OverlayActivePerspective.MarkAll), CollectiveScopeHandling.Custom, CollectiveSpecKind.Linq,
        static (h, e, q) => ((OverlayActivePerspective)h).MarkAll((SetActiveEvent)e)),
    };
    var dispatcher = new CollectiveDispatcher(
      services.BuildServiceProvider(), entries,
      [new TenantCollectiveScopeResolver()], [new EFCoreCollectiveEventExecutor<OverlayModel>()]);

    var result = await dispatcher.DispatchAsync(
      new SetActiveEvent { OverlayId = target, GlobalTemplateId = gid, Scope = new TenantCollectiveScope("t-A") },
      Guid.NewGuid(), _ctx!, default);

    await Assert.That(result.HandlerCount).IsEqualTo(2)
      .Because("Two [CollectiveApplyFor] entries for the same (event, model) both run.");
    // SetActive fired:
    await Assert.That(await _readIsActiveAsync(target)).IsTrue();
    await Assert.That(await _readIsActiveAsync(sibling)).IsFalse();
    // MarkAll fired too (proves BOTH applies on the same model+event landed):
    await Assert.That(await _readMarkedAsync(target)).IsTrue();
    await Assert.That(await _readMarkedAsync(sibling)).IsTrue();
  }

  private async Task<bool> _readMarkedAsync(Guid id) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT (data->>'Marked')::bool FROM wh_per_collective_overlay WHERE id = @id;";
    cmd.Parameters.AddWithValue(nameof(id), id);
    return (bool)(await cmd.ExecuteScalarAsync())!;
  }

  internal sealed record SetActiveEvent : ICollectiveEvent {
    public required Guid OverlayId { get; init; }
    public required Guid GlobalTemplateId { get; init; }
    public required CollectiveScope Scope { get; init; }
  }

  private async Task _seedOverlayAsync(Guid id, string tenantId, bool isActive, Guid globalTemplateId) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    var dataJson = JsonSerializer.Serialize(new OverlayModel { Id = id, IsActive = isActive, GlobalTemplateId = globalTemplateId });
    var scopeJson = JsonSerializer.Serialize(new PerspectiveScope { TenantId = tenantId });
    await conn.ExecuteAsync("""
      INSERT INTO wh_per_collective_overlay (id, data, metadata, scope, created_at, updated_at, version)
      VALUES (@id, @data::jsonb, '{}'::jsonb, @scope::jsonb, @createdAt, @updatedAt, 1);
      """, new { id, data = dataJson, scope = scopeJson, createdAt = DateTime.UtcNow, updatedAt = DateTime.UtcNow });
  }

  private async Task<bool> _readIsActiveAsync(Guid id) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT (data->>'IsActive')::bool FROM wh_per_collective_overlay WHERE id = @id;";
    cmd.Parameters.AddWithValue(nameof(id), id);
    return (bool)(await cmd.ExecuteScalarAsync())!;
  }

  private static CollectiveDispatcher _buildDraftDispatcher(CollectiveScopeHandling handling) {
    var services = new ServiceCollection();
    var handler = new ArchiveDraftPerspective();
    services.AddSingleton(handler);

    var entries = new CollectiveApplyEntry[] {
      new(
        ModelType: typeof(JobModel),
        EventType: typeof(ArchiveJobsCollectiveEvent),
        HandlerType: typeof(ArchiveDraftPerspective),
        MethodName: nameof(ArchiveDraftPerspective.ArchiveDrafts),
        ScopeHandling: handling,
        SpecKind: CollectiveSpecKind.Linq,
        Invoker: static (h, e, _) => ((ArchiveDraftPerspective)h).ArchiveDrafts((ArchiveJobsCollectiveEvent)e)
      ),
    };

    return new CollectiveDispatcher(
      services.BuildServiceProvider(),
      entries,
      [new TenantCollectiveScopeResolver()],
      [new EFCoreCollectiveEventExecutor<JobModel>()]);
  }

  // Projects the cohort onto its own Status column via spec.Where — the per-perspective projection capability.
  internal sealed class ArchiveDraftPerspective {
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Invoked through the instance invoker the generator emits; a static member does not compile there.")]
    public ICollectiveSpec<JobModel> ArchiveDrafts(ArchiveJobsCollectiveEvent e) =>
      new WhereSpec(
        s => s.SetProperty(j => j.Status, "Archived").SetProperty(j => j.ArchivedAt, e.OccurredAt),
        r => r.Data.Status == "Draft");

    private sealed record WhereSpec(
        Expression<Action<ICollectiveSetters<JobModel>>> Setters,
        Expression<Func<PerspectiveRow<JobModel>, bool>>? Where) : ICollectiveSpec<JobModel>;
  }

  internal sealed record ArchiveJobsCollectiveEvent : ICollectiveEvent {
    public required CollectiveScope Scope { get; init; }
    public required DateTimeOffset OccurredAt { get; init; }
  }

  // ── Null-valued setter: clears a JSON sub-property to jsonb null ──────────────────────────────
  // EF Core 10 cannot set a ComplexProperty().ToJson() sub-property to null via ExecuteUpdate (bare null ->
  // untyped-NULL 42804; value-selector null -> nulls the whole column). The adapter must fall back to a raw
  // jsonb_set(data, '{Prop}', 'null'::jsonb) for null-valued setters. This is the Overlay-Clear shape.

  [Test]
  public async Task DispatchAsync_NullValuedSetter_ClearsJsonSubPropertyToNullAsync() {
    var jobId = Guid.NewGuid();
    await _seedJobAsync(jobId, tenantId: "t-clear", status: "Archived");

    // First set ArchivedAt to a real value so we can prove the clear nulls it.
    await _buildDispatcher().DispatchAsync(
      evt: new ArchiveJobsCollectiveEvent {
        Scope = new TenantCollectiveScope("t-clear"),
        OccurredAt = DateTimeOffset.UtcNow,
      },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);
    await Assert.That(await _readArchivedAtAsync(jobId)).IsNotNull()
      .Because("Precondition: the archive set ArchivedAt to a non-null value.");

    // Now clear ArchivedAt to null via a null-valued collective setter.
    var result = await _buildClearArchivedDispatcher().DispatchAsync(
      evt: new ClearArchivedCollectiveEvent { Scope = new TenantCollectiveScope("t-clear") },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);

    await Assert.That(result.AffectedRowCount).IsEqualTo(1);
    await Assert.That(await _readArchivedAtAsync(jobId)).IsNull()
      .Because("A null-valued collective setter must null the JSON sub-property (jsonb null) — not throw or null the whole column.");
  }

  private async Task<string?> _readArchivedAtAsync(Guid id) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT data->>'ArchivedAt' FROM wh_per_collective_job WHERE id = @id;";
    cmd.Parameters.AddWithValue(nameof(id), id);
    var result = await cmd.ExecuteScalarAsync();
    return result == DBNull.Value || result is null ? null : (string)result;
  }

  private static CollectiveDispatcher _buildClearArchivedDispatcher() {
    var services = new ServiceCollection();
    var handler = new ClearArchivedPerspective();
    services.AddSingleton(handler);

    var entries = new CollectiveApplyEntry[] {
      new(
        ModelType: typeof(JobModel),
        EventType: typeof(ClearArchivedCollectiveEvent),
        HandlerType: typeof(ClearArchivedPerspective),
        MethodName: nameof(ClearArchivedPerspective.ClearArchivedAt),
        ScopeHandling: CollectiveScopeHandling.Framework,
        SpecKind: CollectiveSpecKind.Linq,
        Invoker: static (h, e, _) => ((ClearArchivedPerspective)h).ClearArchivedAt((ClearArchivedCollectiveEvent)e)
      ),
    };

    return new CollectiveDispatcher(
      services.BuildServiceProvider(),
      entries,
      [new TenantCollectiveScopeResolver()],
      [new EFCoreCollectiveEventExecutor<JobModel>()]);
  }

  internal sealed class ClearArchivedPerspective {
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Invoked through the instance invoker the generator emits; a static member does not compile there.")]
    public ICollectiveSpec<JobModel> ClearArchivedAt(ClearArchivedCollectiveEvent e) =>
      new Spec(s => s.SetProperty(j => j.ArchivedAt, (DateTimeOffset?)null));

    private sealed record Spec(Expression<Action<ICollectiveSetters<JobModel>>> Setters)
      : ICollectiveSpec<JobModel>;
  }

  internal sealed record ClearArchivedCollectiveEvent : ICollectiveEvent {
    public required CollectiveScope Scope { get; init; }
  }

  // ── Polymorphic model: Data is a SCALAR jsonb column (OrderTenantFields shape) ────────────────
  // EF Core 10's native nested SetProperty(j => j.Tag, ...) throws "does not represent a valid property to be
  // set" because there is no complex sub-property to target. The adapter must detect the non-complex Data
  // mapping and fall back to the raw jsonb_set path.

  [Test]
  public async Task DispatchAsync_PolymorphicScalarJsonbModel_AppliesViaRawPathAsync() {
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-cells", tag: "before");

    var result = await _buildSetTagDispatcher().DispatchAsync(
      evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-cells"), Tag = "after" },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);

    await Assert.That(result.AffectedRowCount).IsEqualTo(1);
    await Assert.That(await _readCellsTagAsync(id)).IsEqualTo("after")
      .Because("A scalar set on a polymorphic model (Data mapped as a scalar jsonb column, not ComplexProperty) must apply via the raw jsonb_set path — EF Core 10's native SetProperty rejects it.");
  }

  // ── §1 OTel: the apply emits a "Collective Apply" span tagged with table/rows/batches (child of the
  // "Collective Dispatch" span) so a slow apply is pinpointable to a table, not just an event ──────────
  [Test]
  public async Task DispatchAsync_EmitsCollectiveApplySpanWithTableAndRowTagsAsync() {
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-span", tag: "before");
    var collectiveEventId = Guid.NewGuid();

    var captured = new List<Activity>();
    using var listener = new ActivityListener {
      ShouldListenTo = src => src.Name == "Whizbang.Tracing",
      Sample = (ref _) => ActivitySamplingResult.AllData,
      ActivityStopped = a => { lock (captured) { captured.Add(a); } },
    };
    ActivitySource.AddActivityListener(listener);

    await _buildSetTagDispatcher().DispatchAsync(
      evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-span"), Tag = "after" },
      collectiveEventId: collectiveEventId, dbContextOrSession: _ctx!, cancellationToken: default);

    Activity? span;
    lock (captured) {
      span = captured.SingleOrDefault(a => a.OperationName == "Collective Apply"
        && string.Equals(a.GetTagItem("whizbang.collective.event_id")?.ToString(), collectiveEventId.ToString(), StringComparison.Ordinal));
    }
    await Assert.That(span).IsNotNull()
      .Because("The keyset-batched apply must emit a child span so a slow apply is visible per table/batch.");
    await Assert.That(span!.GetTagItem("whizbang.collective.table")?.ToString()).IsEqualTo("wh_per_collective_cells");
    await Assert.That(span.GetTagItem("whizbang.collective.affected_rows")?.ToString()).IsEqualTo("1")
      .Because("The span reports how many rows the apply touched (1 seeded cell in this tenant).");
    await Assert.That(span.GetTagItem("whizbang.collective.batches")?.ToString()).IsNotNull()
      .Because("The span reports the batch count so a cohort that fans into many batches is visible.");
  }

  private async Task _seedCellsAsync(Guid id, string tenantId, string tag) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    var dataJson = JsonSerializer.Serialize(new CellsModel {
      Tag = tag,
      Cells = [new Cell { Key = "k1", Value = "v1" }, new Cell { Key = "k2", Value = "v2" }],
    });
    var scopeJson = JsonSerializer.Serialize(new PerspectiveScope { TenantId = tenantId });
    await conn.ExecuteAsync("""
      INSERT INTO wh_per_collective_cells (id, data, metadata, scope, created_at, updated_at, version)
      VALUES (@id, @data::jsonb, '{}'::jsonb, @scope::jsonb, @createdAt, @updatedAt, 1);
      """, new { id, data = dataJson, scope = scopeJson, createdAt = DateTime.UtcNow, updatedAt = DateTime.UtcNow });
  }

  private async Task<string?> _readCellsTagAsync(Guid id) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT data->>'Tag' FROM wh_per_collective_cells WHERE id = @id;";
    cmd.Parameters.AddWithValue(nameof(id), id);
    var result = await cmd.ExecuteScalarAsync();
    return result == DBNull.Value || result is null ? null : (string)result;
  }

  private static CollectiveDispatcher _buildSetTagDispatcher(CollectiveApplyOptions? options = null) {
    var services = new ServiceCollection();
    var handler = new SetTagPerspective();
    services.AddSingleton(handler);

    var entries = new CollectiveApplyEntry[] {
      new(
        ModelType: typeof(CellsModel),
        EventType: typeof(SetTagCollectiveEvent),
        HandlerType: typeof(SetTagPerspective),
        MethodName: nameof(SetTagPerspective.SetTag),
        ScopeHandling: CollectiveScopeHandling.Framework,
        SpecKind: CollectiveSpecKind.Linq,
        Invoker: static (h, e, _) => ((SetTagPerspective)h).SetTag((SetTagCollectiveEvent)e)
      ),
    };

    return new CollectiveDispatcher(
      services.BuildServiceProvider(),
      entries,
      [new TenantCollectiveScopeResolver()],
      [new EFCoreCollectiveEventExecutor<CellsModel>(options)]);
  }

  // ── §3: server-side statement_timeout (SET LOCAL / set_config) bounds the apply ───────────────────

  [Test]
  public async Task DispatchAsync_WithStatementTimeout_BoundsApplyServerSideAsync() {
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-timeout", tag: "before");
    _capturedSql.Clear();

    await _buildSetTagDispatcher(new CollectiveApplyOptions { StatementTimeoutSeconds = 30 }).DispatchAsync(
      evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-timeout"), Tag = "after" },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);

    await Assert.That(_capturedSql.Any(c => c.Contains("set_config('statement_timeout'", StringComparison.OrdinalIgnoreCase))).IsTrue()
      .Because("With StatementTimeoutSeconds set, the apply must bound itself server-side (set_config('statement_timeout', …, true) — the SET LOCAL equivalent, transaction-scoped so it survives PgBouncer pooling) so a runaway UPDATE is canceled by Postgres, not left a zombie when the client gives up.");
    await Assert.That(await _readCellsTagAsync(id)).IsEqualTo("after")
      .Because("The apply still completes within the timeout.");
  }

  internal sealed class SetTagPerspective {
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Invoked through the instance invoker the generator emits; a static member does not compile there.")]
    public ICollectiveSpec<CellsModel> SetTag(SetTagCollectiveEvent e) =>
      new Spec(s => s.SetProperty(j => j.Tag, e.Tag));

    private sealed record Spec(Expression<Action<ICollectiveSetters<CellsModel>>> Setters)
      : ICollectiveSpec<CellsModel>;
  }

  internal sealed record SetTagCollectiveEvent : ICollectiveEvent {
    public required CollectiveScope Scope { get; init; }
    public required string Tag { get; init; }
  }

  // ── §1: the raw jsonb_set path is a single set-based UPDATE — no SELECT-id materialization ────────

  [Test]
  public async Task DispatchAsync_RawPath_SelectsAreBoundedNoWholeCohortGatherAsync() {
    // The apply must never materialize the WHOLE cohort's ids (the old `SELECT id … ToList` seq scan). Every
    // id selection is a bounded keyset batch (LIMIT), and the mutation is a set-based UPDATE. Prove it by
    // capturing the SQL: every SELECT against the table carries a LIMIT (no unbounded whole-cohort scan), and
    // an UPDATE is issued.
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-raw", tag: "before");
    _capturedSql.Clear();

    await _buildSetTagDispatcher().DispatchAsync(
      evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-raw"), Tag = "after" },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);

    var tableCmds = _capturedSql
      .Where(c => c.Contains("wh_per_collective_cells", StringComparison.OrdinalIgnoreCase))
      .ToList();
    var batchStatements = tableCmds.Where(_isBatchStatement).ToList();
    await Assert.That(batchStatements.Count).IsGreaterThan(0)
      .Because("A keyset batch selects the batch ids and updates them in one statement (#1969).");
    await Assert.That(batchStatements.All(c => c.Contains("ORDER BY id LIMIT", StringComparison.OrdinalIgnoreCase))).IsTrue()
      .Because("Every id selection is bounded by LIMIT (at most BatchSize) — the whole-cohort seq-scan gather is gone.");
    await Assert.That(batchStatements.All(c => c.Contains("WHERE id IN (SELECT id FROM wb_batch)", StringComparison.Ordinal))).IsTrue()
      .Because("The mutation is a set-based UPDATE over the batch ids.");
  }

  [Test]
  public async Task DispatchAsync_CohortLargerThanBatchSize_UpdatesAllInMultipleBatchesAsync() {
    // Keyset batching: a cohort bigger than BatchSize is applied in ⌈N/BatchSize⌉ short-transaction batches,
    // and every row is updated exactly once (id > cursor guarantees forward progress, no gaps, no repeats).
    var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();
    foreach (var id in ids) {
      await _seedCellsAsync(id, tenantId: "t-batch", tag: "before");
    }
    _capturedSql.Clear();

    await _buildSetTagDispatcher(new CollectiveApplyOptions { BatchSize = 2 }).DispatchAsync(
      evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-batch"), Tag = "after" },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: _ctx!,
      cancellationToken: default);

    foreach (var id in ids) {
      await Assert.That(await _readCellsTagAsync(id)).IsEqualTo("after")
        .Because("Every row in the cohort must be updated exactly once across the batches.");
    }
    var updateBatches = _capturedSql.Count(c =>
      c.Contains("wh_per_collective_cells", StringComparison.OrdinalIgnoreCase) && _isBatchStatement(c));
    await Assert.That(updateBatches).IsEqualTo(3)
      .Because("5 rows at BatchSize=2 → ⌈5/2⌉ = 3 batched UPDATEs, each a short transaction (brief lock hold).");
  }

  [Test]
  public async Task DispatchAsync_TakesExclusiveAdvisoryLockPerBatchAsync() {
    // Each batch takes an exclusive pg_advisory_xact_lock keyed on (table, scope) so collective applies to the
    // same table+scope serialize across pods instead of convoying. Opt-out disables it.
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-lock", tag: "before");

    _capturedSql.Clear();
    await _buildSetTagDispatcher().DispatchAsync(
      evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-lock"), Tag = "a" },
      collectiveEventId: Guid.NewGuid(), dbContextOrSession: _ctx!, cancellationToken: default);
    await Assert.That(_capturedSql.Any(c => c.Contains("pg_advisory_xact_lock", StringComparison.OrdinalIgnoreCase))).IsTrue()
      .Because("By default a collective apply serializes per (table, scope) via an exclusive advisory lock.");

    _capturedSql.Clear();
    await _buildSetTagDispatcher(new CollectiveApplyOptions { SerializeApplies = false }).DispatchAsync(
      evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-lock"), Tag = "b" },
      collectiveEventId: Guid.NewGuid(), dbContextOrSession: _ctx!, cancellationToken: default);
    await Assert.That(_capturedSql.Any(c => c.Contains("pg_advisory_xact_lock", StringComparison.OrdinalIgnoreCase))).IsFalse()
      .Because("SerializeApplies = false opts out of the advisory lock.");
    await Assert.That(await _readCellsTagAsync(id)).IsEqualTo("b")
      .Because("The apply still runs correctly without the lock.");
  }

  /// <summary>A batch that cannot get its apply lock says so, in seconds, and applies nothing.</summary>
  /// <remarks>
  /// <para>
  /// Nothing is wrong with the event or the perspective: another batch holds the lock for the same table
  /// and scope, and this one arrived while it did. Reported as a failure, the caller counts an attempt,
  /// moves the work toward dead-lettering and loses its lease -- none of which a busy lock warrants.
  /// </para>
  /// <para>
  /// Before the wait was bounded the two could not be told apart: the wait sat for the whole statement
  /// timeout and surfaced as a timeout, indistinguishable from an apply that hung on its own account.
  /// Asserted on the type and on the elapsed time because both are the point.
  /// </para>
  /// </remarks>
  [Test]
  public async Task DispatchAsync_WhenAnotherBatchHoldsTheLock_FailsFastAsABusyLockAsync(
      CancellationToken cancellationToken) {
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-lockbusy", tag: "before");

    // Hold the exact lock this apply will ask for, on a separate connection, for the whole test.
    var lockKey = CollectiveApplyLockKey.Compute(
      "wh_per_collective_cells", new TenantCollectiveScope("t-lockbusy").ScopeIdentity);
    await using var holder = new NpgsqlConnection(_connectionString);
    await holder.OpenAsync(cancellationToken);
    await using var holdTx = await holder.BeginTransactionAsync(cancellationToken);
    await using (var hold = holder.CreateCommand()) {
      hold.Transaction = holdTx;
      hold.CommandText = "SELECT pg_advisory_xact_lock(@k)";
      hold.Parameters.AddWithValue("k", lockKey);
      await hold.ExecuteNonQueryAsync(cancellationToken);
    }

    var started = Stopwatch.StartNew();
    var busy = await Assert.That(async () =>
        await _buildSetTagDispatcher(new CollectiveApplyOptions { LockWaitSeconds = 2, LockWaitRenewals = 0 }).DispatchAsync(
          evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-lockbusy"), Tag = "after" },
          collectiveEventId: Guid.NewGuid(), dbContextOrSession: _ctx!, cancellationToken: cancellationToken))
      .Throws<CollectiveApplyLockBusyException>()
      .Because("another batch holds the lock for this table and scope; the apply is not broken");
    started.Stop();

    await Assert.That(busy!.Table).IsEqualTo("wh_per_collective_cells")
      .Because("the message names where the contention is, which is the first thing an operator asks");
    await Assert.That(busy.WaitedSeconds).IsEqualTo(2);
    await Assert.That(started.Elapsed).IsLessThan(TimeSpan.FromSeconds(60))
      .Because("the wait is bounded now; unbounded it sat for the whole statement timeout");
    await Assert.That(await _readCellsTagAsync(id)).IsEqualTo("before")
      .Because("a batch that never got the lock applied nothing");
  }

  /// <summary>
  /// A batch waiting for its apply lock keeps its work lease (#964): each bounded wait that ends without the lock
  /// reports progress through the same callback the worker renews the lease from, and the batch waits again.
  /// </summary>
  [Test]
  public async Task DispatchAsync_WhileAnotherBatchHoldsTheLock_RenewsTheLeaseAndThenAppliesAsync(
      CancellationToken cancellationToken) {
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-lockwait", tag: "before");
    var lockKey = CollectiveApplyLockKey.Compute(
      "wh_per_collective_cells", new TenantCollectiveScope("t-lockwait").ScopeIdentity);
    await using var holder = new NpgsqlConnection(_connectionString);
    await holder.OpenAsync(cancellationToken);
    var holdTx = await holder.BeginTransactionAsync(cancellationToken);
    await using (var hold = holder.CreateCommand()) {
      hold.Transaction = holdTx;
      hold.CommandText = "SELECT pg_advisory_xact_lock(@k)";
      hold.Parameters.AddWithValue("k", lockKey);
      await hold.ExecuteNonQueryAsync(cancellationToken);
    }

    var reports = 0;
    await _buildSetTagDispatcher(new CollectiveApplyOptions { LockWaitSeconds = 1, LockWaitRenewals = 3 }).DispatchAsync(
      evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-lockwait"), Tag = "after" },
      collectiveEventId: Guid.NewGuid(), dbContextOrSession: _ctx!,
      onBatchApplied: async ct => {
        // The first report is the renewal after the first wait: release the lock there, deterministically.
        if (Interlocked.Increment(ref reports) == 1) {
          await holdTx.CommitAsync(ct);
        }
      },
      cancellationToken: cancellationToken);
    await holdTx.DisposeAsync();

    await Assert.That(reports).IsEqualTo(2)
      .Because("one report renewed the lease during the wait, and one reported the batch that then applied");
    await Assert.That(await _readCellsTagAsync(id)).IsEqualTo("after");
  }

  /// <summary>A batch whose lock stays held through every renewal gives up as busy, having waited every slice.</summary>
  [Test]
  public async Task DispatchAsync_WhenTheLockStaysHeldThroughEveryRenewal_GivesUpAsBusyAsync(
      CancellationToken cancellationToken) {
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-lockheld", tag: "before");
    var lockKey = CollectiveApplyLockKey.Compute(
      "wh_per_collective_cells", new TenantCollectiveScope("t-lockheld").ScopeIdentity);
    await using var holder = new NpgsqlConnection(_connectionString);
    await holder.OpenAsync(cancellationToken);
    await using var holdTx = await holder.BeginTransactionAsync(cancellationToken);
    await using (var hold = holder.CreateCommand()) {
      hold.Transaction = holdTx;
      hold.CommandText = "SELECT pg_advisory_xact_lock(@k)";
      hold.Parameters.AddWithValue("k", lockKey);
      await hold.ExecuteNonQueryAsync(cancellationToken);
    }

    var reports = 0;
    var busy = await Assert.That(async () =>
        await _buildSetTagDispatcher(new CollectiveApplyOptions { LockWaitSeconds = 1, LockWaitRenewals = 2 }).DispatchAsync(
          evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-lockheld"), Tag = "after" },
          collectiveEventId: Guid.NewGuid(), dbContextOrSession: _ctx!,
          onBatchApplied: _ => { Interlocked.Increment(ref reports); return ValueTask.CompletedTask; },
          cancellationToken: cancellationToken))
      .Throws<CollectiveApplyLockBusyException>();

    await Assert.That(reports).IsEqualTo(2).Because("the lease was renewed after each wait but the last");
    await Assert.That(busy!.WaitedSeconds).IsEqualTo(3);
    await Assert.That(await _readCellsTagAsync(id)).IsEqualTo("before");
  }

  /// <summary>With no wait configured the apply waits as it always did, and narrows nothing.</summary>
  /// <remarks>
  /// The bound is opt-out, and opting out has to mean the behavior that shipped before it: take the lock
  /// and wait. Setting <c>lock_timeout</c> anyway -- to 0, or at all -- would either change how the
  /// statements after the lock behave or leave the session carrying a setting nobody asked for.
  /// </remarks>
  [Test]
  public async Task DispatchAsync_WithNoWaitBound_TakesTheLockWithoutTouchingLockTimeoutAsync() {
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-nobound", tag: "before");
    _capturedSql.Clear();

    await _buildSetTagDispatcher(new CollectiveApplyOptions { LockWaitSeconds = null }).DispatchAsync(
      evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-nobound"), Tag = "after" },
      collectiveEventId: Guid.NewGuid(), dbContextOrSession: _ctx!, cancellationToken: default);

    await Assert.That(_capturedSql.Any(c => c.Contains("pg_advisory_xact_lock", StringComparison.OrdinalIgnoreCase))).IsTrue()
      .Because("opting out of the bound is not opting out of the lock");
    await Assert.That(_capturedSql.Any(c => c.Contains("lock_timeout", StringComparison.OrdinalIgnoreCase))).IsFalse()
      .Because("with no bound configured the apply must not set lock_timeout at all");
    await Assert.That(await _readCellsTagAsync(id)).IsEqualTo("after")
      .Because("the apply still runs; only the wait is unbounded");
  }

  // ── §7: index creation is a STARTUP concern, never in the apply hot path ──────────────────────────

  [Test]
  public async Task DispatchAsync_NeverCreatesIndexesInTheApplyHotPathAsync() {
    // §7 redesign: the btree `((scope->>'t'))` expression index the WHERE needs is created at SERVICE
    // STARTUP by the schema generator (EFCoreServiceRegistrationGenerator._appendStandardIndexes), NOT by
    // the apply. An earlier design ran `CREATE INDEX IF NOT EXISTS` inside the apply on the first call per
    // process — taking a SHARE lock on the table in a live path (a production hazard). The apply must
    // now emit ZERO DDL: only the keyset SELECT + UPDATE. Captured SQL is instance-isolated (this test's
    // own interceptor).
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-noindex", tag: "before");
    _capturedSql.Clear();

    await _buildSetTagDispatcher().DispatchAsync(
      evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-noindex"), Tag = "after" },
      collectiveEventId: Guid.NewGuid(), dbContextOrSession: _ctx!, cancellationToken: default);

    await Assert.That(_capturedSql.Any(c => c.Contains("CREATE INDEX", StringComparison.OrdinalIgnoreCase))).IsFalse()
      .Because("Index creation must never happen in the apply hot path — it takes a SHARE lock on the table. " +
        "The `((scope->>'t'))` expression index is created at service startup by the schema generator instead.");
    await Assert.That(await _readCellsTagAsync(id)).IsEqualTo("after")
      .Because("The apply still runs correctly; it just no longer ensures indexes.");
  }

  [Test]
  public async Task DispatchAsync_UnderRetryingExecutionStrategy_AppliesWithoutUserTxErrorAsync() {
    // A production DbContext enables EnableRetryOnFailure (NpgsqlRetryingExecutionStrategy), which forbids a
    // user-initiated BeginTransaction outside strategy.ExecuteAsync ("does not support user-initiated
    // transactions"). The keyset-batch apply must run each batch transaction inside the context's execution
    // strategy — otherwise it throws and updates nothing (caught only against a real production-shaped context).
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-retry", tag: "before");

    await using var retryingCtx = _newRetryingContext();
    await _buildSetTagDispatcher().DispatchAsync(
      evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-retry"), Tag = "after" },
      collectiveEventId: Guid.NewGuid(),
      dbContextOrSession: retryingCtx,
      cancellationToken: default);

    await Assert.That(await _readCellsTagAsync(id)).IsEqualTo("after")
      .Because("The per-batch transaction runs inside CreateExecutionStrategy().ExecuteAsync, so the apply completes under a retrying execution strategy instead of throwing 'does not support user-initiated transactions'.");
  }

  // ── §6: per-[CollectiveApplyFor]-handler knob overrides beat the global default ───────────────────

  [Test]
  public async Task DispatchAsync_PerHandlerBatchSizeOverride_WinsOverGlobalDefaultAsync() {
    // The entry carries BatchSizeOverride=2 (from [CollectiveApplyFor(BatchSize=2)]) while the global default
    // stays 1000. A 5-row cohort must apply in ⌈5/2⌉=3 batched UPDATEs — proving the per-handler knob reached
    // the adapter and won over the global default.
    var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();
    foreach (var id in ids) {
      await _seedCellsAsync(id, tenantId: "t-knob", tag: "before");
    }
    _capturedSql.Clear();

    await _buildSetTagDispatcherWithBatchOverride(batchSizeOverride: 2).DispatchAsync(
      evt: new SetTagCollectiveEvent { Scope = new TenantCollectiveScope("t-knob"), Tag = "after" },
      collectiveEventId: Guid.NewGuid(), dbContextOrSession: _ctx!, cancellationToken: default);

    foreach (var id in ids) {
      await Assert.That(await _readCellsTagAsync(id)).IsEqualTo("after")
        .Because("Every row applies regardless of batch size.");
    }
    var updateBatches = _capturedSql.Count(c =>
      c.Contains("wh_per_collective_cells", StringComparison.OrdinalIgnoreCase) && _isBatchStatement(c));
    await Assert.That(updateBatches).IsEqualTo(3)
      .Because("5 rows at the per-handler BatchSize override of 2 → 3 batched UPDATEs, even though the global default is 1000. The [CollectiveApplyFor] knob on the entry reached the adapter.");
  }

  // Global options stay at the framework defaults (BatchSize 1000); the ENTRY carries the per-handler override.
  private static CollectiveDispatcher _buildSetTagDispatcherWithBatchOverride(int batchSizeOverride) {
    var services = new ServiceCollection();
    services.AddSingleton(new SetTagPerspective());
    var entries = new CollectiveApplyEntry[] {
      new(
        ModelType: typeof(CellsModel),
        EventType: typeof(SetTagCollectiveEvent),
        HandlerType: typeof(SetTagPerspective),
        MethodName: nameof(SetTagPerspective.SetTag),
        ScopeHandling: CollectiveScopeHandling.Framework,
        SpecKind: CollectiveSpecKind.Linq,
        Invoker: static (h, e, _) => ((SetTagPerspective)h).SetTag((SetTagCollectiveEvent)e),
        BatchSizeOverride: batchSizeOverride
      ),
    };
    return new CollectiveDispatcher(
      services.BuildServiceProvider(),
      entries,
      [new TenantCollectiveScopeResolver()],
      [new EFCoreCollectiveEventExecutor<CellsModel>(null)]);
  }

  private sealed class SqlCaptureInterceptor(List<string> captured) : DbCommandInterceptor {
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default) {
      lock (captured) { captured.Add(command.CommandText); }
      return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default) {
      lock (captured) { captured.Add(command.CommandText); }
      return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default) {
      lock (captured) { captured.Add(command.CommandText); }
      return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }
  }

  // ── Keyed-array element upsert: a rendered copy of a field inside Cells follows the collective ────────

  [Test]
  public async Task DispatchAsync_UpsertElement_ReplacesTheMatchingElement_KeepingOrderAsync() {
    var id = Guid.NewGuid();
    var otherTenant = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-up", tag: "t");
    await _seedCellsAsync(otherTenant, tenantId: "t-other", tag: "t");

    var result = await _buildUpsertCellDispatcher().DispatchAsync(
      evt: new UpsertCellCollectiveEvent { Scope = new TenantCollectiveScope("t-up"), Key = "k1", Value = "new" },
      collectiveEventId: Guid.NewGuid(), dbContextOrSession: _ctx!, cancellationToken: default);

    await Assert.That(result.AffectedRowCount).IsEqualTo(1);
    await Assert.That(await _readCellsAsync(id)).IsEquivalentTo(["k1=new", "k2=v2"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the element keyed k1 is replaced where it stands; the others keep their values and their order");
    await Assert.That(await _readCellsAsync(otherTenant)).IsEquivalentTo(["k1=v1", "k2=v2"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the scope still binds: another tenant's rows are untouched");
  }

  [Test]
  public async Task DispatchAsync_UpsertElement_AppendsWhenNoElementHasTheKeyAsync() {
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-add", tag: "t");

    await _buildUpsertCellDispatcher().DispatchAsync(
      evt: new UpsertCellCollectiveEvent { Scope = new TenantCollectiveScope("t-add"), Key = "k3", Value = "v3" },
      collectiveEventId: Guid.NewGuid(), dbContextOrSession: _ctx!, cancellationToken: default);

    await Assert.That(await _readCellsAsync(id)).IsEquivalentTo(["k1=v1", "k2=v2", "k3=v3"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  [Arguments("""{"Tag":"t"}""")]
  [Arguments("""{"Tag":"t","Cells":null}""")]
  public async Task DispatchAsync_UpsertElement_OnAMissingArray_WritesAOneElementArrayAsync(string dataJson) {
    var id = Guid.NewGuid();
    await _seedCellsRawAsync(id, tenantId: "t-missing", dataJson);

    await _buildUpsertCellDispatcher().DispatchAsync(
      evt: new UpsertCellCollectiveEvent { Scope = new TenantCollectiveScope("t-missing"), Key = "k1", Value = "v1" },
      collectiveEventId: Guid.NewGuid(), dbContextOrSession: _ctx!, cancellationToken: default);

    await Assert.That(await _readCellsAsync(id)).IsEquivalentTo(["k1=v1"])
      .Because("a row written before the array existed, or with it null, gets the element rather than an error or a skip");
  }

  [Test]
  public async Task DispatchAsync_UpsertElement_ComposesWithSetProperty_InOneUpdateAsync() {
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-both", tag: "before");
    _capturedSql.Clear();

    await _buildUpsertCellDispatcher().DispatchAsync(
      evt: new UpsertCellCollectiveEvent { Scope = new TenantCollectiveScope("t-both"), Key = "k2", Value = "new", Tag = "after" },
      collectiveEventId: Guid.NewGuid(), dbContextOrSession: _ctx!, cancellationToken: default);

    await Assert.That(await _readCellsTagAsync(id)).IsEqualTo("after");
    await Assert.That(await _readCellsAsync(id)).IsEquivalentTo(["k1=v1", "k2=new"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(_capturedSql.Count(c => _isBatchStatement(c)
      && c.Contains("wh_per_collective_cells", StringComparison.OrdinalIgnoreCase))).IsEqualTo(1)
      .Because("the top-level property and the element are written by the same set-based UPDATE");
  }

  [Test]
  [Arguments("k1", "k2", "k1=a,k2=b")]
  [Arguments("k1", "k3", "k1=a,k2=v2,k3=b")]
  [Arguments("k3", "k4", "k1=v1,k2=v2,k3=a,k4=b")]
  [Arguments("k1", "k1", "k1=b,k2=v2")]
  public async Task DispatchAsync_TwoUpsertsOnOneList_BothApply_InCallOrderAsync(string first, string second, string expected) {
    // Each upsert rewrites the whole list, so a second one that read the row's original list would
    // silently undo the first: the later call has to see the earlier one's result.
    var id = Guid.NewGuid();
    await _seedCellsAsync(id, tenantId: "t-two", tag: "t");

    await _buildUpsertCellDispatcher().DispatchAsync(
      evt: new UpsertCellCollectiveEvent {
        Scope = new TenantCollectiveScope("t-two"),
        Key = first,
        Value = "a",
        SecondKey = second,
        SecondValue = "b",
      },
      collectiveEventId: Guid.NewGuid(), dbContextOrSession: _ctx!, cancellationToken: default);

    await Assert.That(await _readCellsAsync(id)).IsEquivalentTo(expected.Split(','), TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  private async Task _seedCellsRawAsync(Guid id, string tenantId, string dataJson) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    var scopeJson = JsonSerializer.Serialize(new PerspectiveScope { TenantId = tenantId });
    await conn.ExecuteAsync("""
      INSERT INTO wh_per_collective_cells (id, data, metadata, scope, created_at, updated_at, version)
      VALUES (@id, @data::jsonb, '{}'::jsonb, @scope::jsonb, @createdAt, @updatedAt, 1);
      """, new { id, data = dataJson, scope = scopeJson, createdAt = DateTime.UtcNow, updatedAt = DateTime.UtcNow });
  }

  private async Task<List<string>> _readCellsAsync(Guid id) {
    await using var conn = new NpgsqlConnection(_connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE(data->'Cells', '[]'::jsonb)::text FROM wh_per_collective_cells WHERE id = @id;";
    cmd.Parameters.AddWithValue(nameof(id), id);
    var json = (string)(await cmd.ExecuteScalarAsync())!;
    using var doc = JsonDocument.Parse(json);
    return doc.RootElement.ValueKind == JsonValueKind.Array
      ? [.. doc.RootElement.EnumerateArray().Select(e => $"{e.GetProperty("Key").GetString()}={e.GetProperty("Value").GetString()}")]
      : [];
  }

  private static CollectiveDispatcher _buildUpsertCellDispatcher() {
    var services = new ServiceCollection();
    services.AddSingleton(new UpsertCellPerspective());
    var entries = new CollectiveApplyEntry[] {
      new(
        ModelType: typeof(CellsModel),
        EventType: typeof(UpsertCellCollectiveEvent),
        HandlerType: typeof(UpsertCellPerspective),
        MethodName: nameof(UpsertCellPerspective.UpsertCell),
        ScopeHandling: CollectiveScopeHandling.Framework,
        SpecKind: CollectiveSpecKind.Linq,
        Invoker: static (h, e, _) => ((UpsertCellPerspective)h).UpsertCell((UpsertCellCollectiveEvent)e)
      ),
    };
    return new CollectiveDispatcher(
      services.BuildServiceProvider(), entries, [new TenantCollectiveScopeResolver()],
      [new EFCoreCollectiveEventExecutor<CellsModel>()]);
  }

  internal sealed class UpsertCellPerspective {
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S2325:Methods and properties that don't access instance data should be static", Justification = "Invoked through the instance invoker the generator emits; a static member does not compile there.")]
    public ICollectiveSpec<CellsModel> UpsertCell(UpsertCellCollectiveEvent e) {
      var cell = new Cell { Key = e.Key, Value = e.Value };
      if (e.SecondKey is not null) {
        var second = new Cell { Key = e.SecondKey, Value = e.SecondValue! };
        return new Spec(s => s.UpsertElement(m => m.Cells, c => c.Key, cell).UpsertElement(m => m.Cells, c => c.Key, second));
      }
      return e.Tag is null
        ? new Spec(s => s.UpsertElement(m => m.Cells, c => c.Key, cell))
        : new Spec(s => s.SetProperty(m => m.Tag, e.Tag).UpsertElement(m => m.Cells, c => c.Key, cell));
    }

    private sealed record Spec(Expression<Action<ICollectiveSetters<CellsModel>>> Setters)
      : ICollectiveSpec<CellsModel>;
  }

  internal sealed record UpsertCellCollectiveEvent : ICollectiveEvent {
    public required CollectiveScope Scope { get; init; }
    public required string Key { get; init; }
    public required string Value { get; init; }
    public string? Tag { get; init; }
    public string? SecondKey { get; init; }
    public string? SecondValue { get; init; }
  }

  public sealed class CellsModel {
    public string? Tag { get; set; }
    public List<Cell> Cells { get; set; } = [];
  }

  public sealed class Cell {
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
  }
}
