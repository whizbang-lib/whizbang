// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Hooks;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Top-level model + perspective stub used only by <see cref="BaseUpsertStrategyCoverageIntegrationTests"/>'s
/// atomic-path physical-field coverage. Dedicated (never referenced by any other test) so its
/// <see cref="PerspectiveTtlRegistry"/> registration can't leak into unrelated suites — mirrors the existing
/// ProductPhysicalModel.cs pattern: MessageJsonContextGenerator only emits JsonTypeInfo for a model that some
/// <see cref="IPerspectiveFor{TModel, TEvent1}"/> stub references.
/// </summary>
public class UpsertCoverageWidgetModel {
  [StreamId]
  public required Guid Id { get; init; }
  public string Name { get; init; } = string.Empty;
}

/// <summary>Sample event for <see cref="UpsertCoverageWidgetPerspective"/>. Purely a discovery hook.</summary>
public record UpsertCoverageWidgetCreatedEvent : IEvent {
  [StreamId]
  public required Guid Id { get; init; }
  public required string Name { get; init; }
}

/// <summary>
/// Stub perspective binding <see cref="UpsertCoverageWidgetModel"/> to the discovery surface so
/// MessageJsonContextGenerator emits JsonTypeInfo for it — Path 1 needs that JsonTypeInfo to serialize the
/// row's <c>data</c> JSONB column. The perspective itself never actually runs in test setup.
/// </summary>
public class UpsertCoverageWidgetPerspective : IPerspectiveFor<UpsertCoverageWidgetModel, UpsertCoverageWidgetCreatedEvent> {
  public UpsertCoverageWidgetModel Apply(UpsertCoverageWidgetModel currentData, UpsertCoverageWidgetCreatedEvent @event) =>
    new() { Id = @event.Id, Name = @event.Name };

  public static Task Update(UpsertCoverageWidgetCreatedEvent @event, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;
}

/// <summary>
/// Pure-logic coverage for <see cref="BaseUpsertStrategy"/> branches that need only fakes: the per-event
/// SetProperty hook path, and the duplicate-key exception classifier's non-matching fall-through. No database.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/BaseUpsertStrategy.cs</code-under-test>
[Category("Shard1")]
public class BaseUpsertStrategyCoverageTests {
  // PerEventApplyHooks.Registry is process-wide, and a test that swaps it in while another is mid-upsert
  // takes the other's hooks away, so every test that swaps it holds this key.
  internal const string REGISTRY_KEY = "PerEventApplyHooks.Registry";

  /// <summary>
  /// The registry a test is about to replace, returned for its restore, once the running test is known to hold
  /// <see cref="REGISTRY_KEY"/>. TUnit runs a test with the class's <c>[NotInParallel]</c> keys when the class has one,
  /// whatever the method's own attribute says, so a key written on the method can be silently dropped; this reads the
  /// keys the test really runs with, and refuses the swap rather than let it race another swapper's restore.
  /// </summary>
  internal static ApplyHookRegistry TakeTheRegistry() {
    var context = TestContext.Current
      ?? throw new InvalidOperationException("The apply-hook registry may only be swapped from a running test.");
    var keys = context.Parallelism.Constraints.OfType<NotInParallelConstraint>()
      .SelectMany(constraint => constraint.NotInParallelConstraintKeys);
    if (!keys.Contains(REGISTRY_KEY, StringComparer.Ordinal)) {
      throw new InvalidOperationException(
        $"The test swaps the process-wide apply-hook registry without holding the '{REGISTRY_KEY}' key, "
        + "so it can run beside a test that restores the registry under it. Put the key on the test's class when the "
        + "class has its own [NotInParallel]: TUnit ignores the method's attribute then.");
    }
    return PerEventApplyHooks.Registry;
  }

  private sealed class HookableModel {
    public string Status { get; set; } = string.Empty;
  }

  private sealed class HookableDbContext(DbContextOptions<HookableDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      base.OnModelCreating(modelBuilder);
      modelBuilder.Entity<PerspectiveRow<HookableModel>>(entity => {
        entity.ToTable("wh_per_hookable_model");
        entity.HasKey(e => e.Id);
        entity.Property<DateTime?>("sys_created_at").HasColumnName("sys_created_at");
        entity.Property<DateTime?>("sys_updated_at").HasColumnName("sys_updated_at");
        entity.OwnsOne(e => e.Data, d => d.WithOwner());
        entity.OwnsOne(e => e.Metadata, m => {
          m.WithOwner();
          m.Property(x => x.EventType).IsRequired();
          m.Property(x => x.EventId).IsRequired();
          m.Property(x => x.Timestamp).IsRequired();
        });
        entity.Property(e => e.Scope)
          .HasConversion(
            v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default),
            v => JsonSerializer.Deserialize<PerspectiveScope>(v, JsonSerializerOptions.Default)!);
      });
    }
  }

  /// <summary>Records whether each saved perspective row's scope was marked modified.</summary>
  private sealed class ScopeModifiedRecorder : SaveChangesInterceptor {
    public List<bool> ScopeModified { get; } = [];

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) {
      foreach (var entry in eventData.Context!.ChangeTracker.Entries<PerspectiveRow<HookableModel>>()) {
        if (entry.State == EntityState.Modified) {
          ScopeModified.Add(entry.Property(e => e.Scope).IsModified);
        }
      }
      return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
  }

  // The Entity Framework path (the fallback when the atomic statement cannot run) leaves a converted scope out of an
  // UPDATE, as it always left the complex one out (dotnet/efcore#40026, #3297): writing back the scope it read would
  // undo a rescoping committed in between.
  [Test]
  public async Task Upsert_UpdateOfARowWithAConvertedScope_LeavesTheScopeUnmodifiedUnlessForcedAsync() {
    var recorder = new ScopeModifiedRecorder();
    var options = new DbContextOptionsBuilder<HookableDbContext>()
      .UseInMemoryDatabase($"hookable-{TrackedGuid.New()}")
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .AddInterceptors(recorder)
      .Options;
    var strategy = new InMemoryUpsertStrategy();
    Guid testId = TrackedGuid.New();
    var metadata = new PerspectiveMetadata { EventType = "Test", EventId = TrackedGuid.New().ToString(), Timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };

    foreach (var (status, force) in new[] { ("Created", false), ("Updated", false), ("Rescoped", true) }) {
      await using var context = new HookableDbContext(options);
      await strategy.UpsertPerspectiveRowAsync(
        context, "wh_per_hookable_model", testId, new HookableModel { Status = status }, metadata,
        new PerspectiveScope { TenantId = "tenant-" + status }, forceUpdateScope: force);
    }

    await Assert.That(recorder.ScopeModified).IsEquivalentTo([false, true])
      .Because("an ordinary update leaves the scope alone and a rescoping update writes it");
  }

  private sealed class RecordingSetPropertyHook(Action<IApplyHookBuilder<HookableModel>, ApplyHookContext> body)
      : IApplyHook<HookableModel> {
    public void Configure(IApplyHookBuilder<HookableModel> builder, ApplyHookContext context) => body(builder, context);
  }

  // A registered per-event SetProperty hook (e.g. status classification, redaction, a derived field) that
  // stops reaching the loaded model would fail silently: the row keeps looking like whatever the caller
  // passed in, the hook is still registered and reports nothing wrong, and every downstream reader trusts a
  // field that was never actually stamped.
  [Test]
  [NotInParallel(REGISTRY_KEY)] // swaps the process-wide apply-hook registry
  public async Task Upsert_WithRegisteredSetPropertyHook_MutatesTheModelBeforePersistingAsync() {
    var previousRegistry = BaseUpsertStrategyCoverageTests.TakeTheRegistry();
    try {
      PerEventApplyHooks.Registry = WhizbangApplyHooks.CreatePerEventWithDefaults()
        .Register<HookableModel>(new RecordingSetPropertyHook((b, _) => b.SetProperty(m => m.Status, "HookApplied")));

      // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
      var options = new DbContextOptionsBuilder<HookableDbContext>()
        .UseInMemoryDatabase($"hookable-{Guid.NewGuid()}")
        .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options;
      await using var context = new HookableDbContext(options);
      var strategy = new InMemoryUpsertStrategy();
      var testId = Guid.NewGuid();

      await strategy.UpsertPerspectiveRowAsync(
        context,
        "wh_per_hookable_model",
        testId,
        new HookableModel { Status = "Original" },
        new PerspectiveMetadata { EventType = "Test", EventId = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow },
        new PerspectiveScope());

      var row = await context.Set<PerspectiveRow<HookableModel>>().FirstOrDefaultAsync(r => r.Id == testId);

      await Assert.That(row).IsNotNull();
      await Assert.That(row!.Data.Status).IsEqualTo("HookApplied")
        .Because("a registered per-event SetProperty hook must mutate the loaded model before it is persisted");
    } finally {
      PerEventApplyHooks.Registry = previousRegistry;
    }
  }

  // A hook that clears updated_at hands the stamp back to the write site, which must use the applied
  // event's business time. Falling back to the wall clock instead would make a replayed row's
  // updated_at differ from the original's, which is the replay variance business time exists to remove.
  [Test]
  [NotInParallel(REGISTRY_KEY)] // swaps the process-wide apply-hook registry
  public async Task Upsert_WithAHookThatClearsUpdatedAt_StampsTheEventsBusinessTimeAsync() {
    var previousRegistry = BaseUpsertStrategyCoverageTests.TakeTheRegistry();
    try {
      PerEventApplyHooks.Registry = WhizbangApplyHooks.CreatePerEventWithDefaults()
        .Register<HookableModel>(new RecordingSetPropertyHook((b, _) => b.SetColumn(ApplyHookColumns.UPDATED_AT, null)));

      // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
      var options = new DbContextOptionsBuilder<HookableDbContext>()
        .UseInMemoryDatabase($"hookable-{Guid.NewGuid()}")
        .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options;
      await using var context = new HookableDbContext(options);
      var strategy = new InMemoryUpsertStrategy();
      var testId = Guid.NewGuid();
      var eventTime = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);

      await strategy.UpsertPerspectiveRowAsync(
        context,
        "wh_per_hookable_model",
        testId,
        new HookableModel { Status = "Original" },
        new PerspectiveMetadata { EventType = "Test", EventId = Guid.NewGuid().ToString(), Timestamp = eventTime },
        new PerspectiveScope());

      var row = await context.Set<PerspectiveRow<HookableModel>>().FirstOrDefaultAsync(r => r.Id == testId);

      await Assert.That(row).IsNotNull();
      await Assert.That(row!.UpdatedAt).IsEqualTo(eventTime)
        .Because("with no hook-supplied stamp, updated_at is the applied event's business time, not the clock");
    } finally {
      PerEventApplyHooks.Registry = previousRegistry;
    }
  }

  // A hook that sets updated_at overrides the write site's own stamp. If the tracked path ignored it, a
  // perspective that stamps updated_at from its own business rule would silently get the event time.
  [Test]
  [NotInParallel(REGISTRY_KEY)] // swaps the process-wide apply-hook registry
  public async Task Upsert_WithAHookThatSetsUpdatedAt_StampsTheHooksValueAsync() {
    var previousRegistry = BaseUpsertStrategyCoverageTests.TakeTheRegistry();
    var sentinel = new DateTimeOffset(2099, 3, 4, 5, 6, 7, TimeSpan.Zero);
    try {
      PerEventApplyHooks.Registry = WhizbangApplyHooks.CreatePerEventWithDefaults()
        .Register<HookableModel>(new RecordingSetPropertyHook((b, _) => b.SetColumn(ApplyHookColumns.UPDATED_AT, sentinel)));

      // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
      var options = new DbContextOptionsBuilder<HookableDbContext>()
        .UseInMemoryDatabase($"hookable-{Guid.NewGuid()}")
        .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options;
      await using var context = new HookableDbContext(options);
      var strategy = new InMemoryUpsertStrategy();
      var testId = Guid.NewGuid();
      var eventTime = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);

      await strategy.UpsertPerspectiveRowAsync(
        context,
        "wh_per_hookable_model",
        testId,
        new HookableModel { Status = "Original" },
        new PerspectiveMetadata { EventType = "Test", EventId = Guid.NewGuid().ToString(), Timestamp = eventTime },
        new PerspectiveScope());

      var row = await context.Set<PerspectiveRow<HookableModel>>().FirstOrDefaultAsync(r => r.Id == testId);

      await Assert.That(row).IsNotNull();
      await Assert.That(row!.UpdatedAt).IsEqualTo(sentinel.UtcDateTime)
        .Because("a hook-supplied updated_at wins over the event's business time");
    } finally {
      PerEventApplyHooks.Registry = previousRegistry;
    }
  }

  // If the exception classifier ever returned true for a DbUpdateException whose cause is NOT a Postgres
  // 23505 duplicate key, the slice-19 retry loop would silently swallow up to three retries of a failure that
  // could never succeed (a different constraint, a validation error), burning round-trips and masking the
  // real cause behind "duplicate key retry" telemetry instead of surfacing it to the caller's failure channel.
  [Test]
  public async Task IsDuplicateKeyException_WithNonPostgresInnerExceptionChain_ReturnsFalseAsync() {
    var innermost = new InvalidOperationException("root cause, not a duplicate key");
    var middle = new InvalidOperationException("wrapping", innermost);
    var dbUpdateException = new DbUpdateException("save failed", middle);

    var result = BaseUpsertStrategy.IsDuplicateKeyException(dbUpdateException);

    await Assert.That(result).IsFalse()
      .Because("walking a multi-level inner-exception chain that never contains a Postgres 23505 must fall "
             + "through to false rather than being mistaken for a recoverable TOCTOU race");
  }
}

/// <summary>
/// Live-Postgres coverage for <see cref="BaseUpsertStrategy"/> branches that need a real Npgsql connection:
/// the atomic path's table-name and physical-field guards, its ambient-transaction plumbing, its TTL
/// expires_at parameter, its graceful fallback on an unbindable CLR type, and the physical-fields overload's
/// forceUpdateScope forwarding.
/// </summary>
/// <remarks>
/// <para>
/// Two tests register a TTL for the widget model in the process-wide <see cref="PerspectiveTtlRegistry"/> and the
/// teardown takes it away again, while the others need it absent, so the class's tests serialize on that one
/// registration (<see cref="WIDGET_TTL_KEY"/>). No other class registers the widget model; BaseUpsertStrategyProviderGuardTests upserts it, so it waits on the key too.
/// </para>
/// <para>
/// Two tests swap the process-wide apply-hook registry, and every test here upserts through it, so the class also
/// holds <see cref="BaseUpsertStrategyCoverageTests.REGISTRY_KEY"/>. Both keys are on the class because TUnit runs
/// a test with its class's <c>[NotInParallel]</c> keys and ignores the method's: a key on the method was dropped, and
/// a swap here ran beside another class's restore (ParallelismPolicyGuardTests holds the rule).
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/BaseUpsertStrategy.cs</code-under-test>
[NotInParallel([BaseUpsertStrategyCoverageIntegrationTests.WIDGET_TTL_KEY, BaseUpsertStrategyCoverageTests.REGISTRY_KEY])] // the widget model's TTL registration and the apply-hook registry are process-wide
[Category("Shard1")]
public class BaseUpsertStrategyCoverageIntegrationTests : EFCoreTestBase {
  /// <summary>The widget model's entry in the process-wide TTL registry, which these tests set and take away.</summary>
  internal const string WIDGET_TTL_KEY = "PerspectiveTtlRegistry.UpsertCoverageWidgetModel";

  private const string WIDGET_TABLE = "wh_per_upsert_coverage_widget__store";

  // The widget model's name as the collective tables key it.
  private static readonly string _widgetModel = TypeNameFormatter.FormatClrTypeName(typeof(UpsertCoverageWidgetModel));

  [After(Test)]
  public Task ResetProcessWideStateAsync() {
    PerspectiveTtlRegistry.Register(typeof(UpsertCoverageWidgetModel), -1);
    return Task.CompletedTask;
  }

  // Raw DDL rather than EnsureCreatedAsync(): EFCoreTestBase already created this test's database via its
  // own raw-SQL schema script, so EnsureCreatedAsync (a database-existence check, not a per-table one) would
  // no-op and never create this table.
  private async Task _createWidgetTableAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand($@"
      DROP TABLE IF EXISTS {WIDGET_TABLE} CASCADE;
      CREATE TABLE {WIDGET_TABLE} (
        id UUID NOT NULL PRIMARY KEY,
        data JSONB NOT NULL, metadata JSONB NOT NULL, scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL, updated_at TIMESTAMPTZ NOT NULL,
        sys_created_at TIMESTAMPTZ, sys_updated_at TIMESTAMPTZ,
        expires_at TIMESTAMPTZ, version INTEGER NOT NULL,
        upsert_coverage_bad_key TEXT, ref_id UUID);", conn);
    await cmd.ExecuteNonQueryAsync();
  }

  private UpsertCoverageWidgetDbContext _createWidgetDbContext(EntityFrameworkCommandCounter? counter = null) {
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    var builder = new DbContextOptionsBuilder<UpsertCoverageWidgetDbContext>().UseNpgsql(ConnectionString).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    if (counter is not null) {
      builder.AddInterceptors(counter);
    }
    return new(builder.Options);
  }

  private sealed class UpsertCoverageWidgetDbContext(DbContextOptions<UpsertCoverageWidgetDbContext> options) : DbContext(options) {
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) {
      base.ConfigureConventions(configurationBuilder);
      configurationBuilder.UseTrackedGuidConversion();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      base.OnModelCreating(modelBuilder);
      modelBuilder.Entity<PerspectiveRow<UpsertCoverageWidgetModel>>(entity => {
        entity.ToTable(WIDGET_TABLE);
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        entity.ComplexProperty(e => e.Scope, s => {
          s.ToJson("scope");
          s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
        });
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
        entity.Property(e => e.Version).HasColumnName("version").IsRequired();
        entity.Property<DateTime?>("expires_at").HasColumnName("expires_at");
        entity.Property<DateTime?>("sys_created_at").HasColumnName("sys_created_at");
        entity.Property<DateTime?>("sys_updated_at").HasColumnName("sys_updated_at");
        // Deliberately mismatched EF property name vs. column name: the DICTIONARY KEY / atomic-path
        // identifier check operates on the EF shadow-property name, never the physical column.
        entity.Property<string?>("bad-key").HasColumnName("upsert_coverage_bad_key");
        entity.Property<TrackedGuid>("ref_id").HasColumnName("ref_id");
      });
    }
  }

  // If the physical-fields overload stopped forwarding forceUpdateScope through to the shared core, an
  // IScopeEvent-driven re-scoping applied through this overload would silently keep serving the OLD
  // tenant/user scope after a legitimate change — an authorization-boundary bug disguised as a successful
  // write.
  [Test]
  public async Task UpsertPerspectiveRowWithPhysicalFieldsAsync_WithForceUpdateScopeTrue_UpdatesScopeColumnAsync() {
    var strategy = new PostgresUpsertStrategy();
    var testId = Guid.CreateVersion7();
    var metadata = new PerspectiveMetadata {
      EventType = "OrderRescoped",
      EventId = Guid.NewGuid().ToString(),
      Timestamp = DateTime.UtcNow
    };
    var originalScope = new PerspectiveScope { TenantId = "tenant-phys-force-old" };
    var newScope = new PerspectiveScope { TenantId = "tenant-phys-force-new" };

    await using (var context = CreateDbContext()) {
      await strategy.UpsertPerspectiveRowAsync(
        context, "wh_per_order", testId,
        new Order { OrderId = new TestOrderId(testId), Amount = 10m, Status = "Created" },
        metadata, originalScope);
    }

    await using (var context = CreateDbContext()) {
      await strategy.UpsertPerspectiveRowWithPhysicalFieldsAsync(
        context, "wh_per_order", testId,
        new Order { OrderId = new TestOrderId(testId), Amount = 20m, Status = "Rescoped" },
        metadata, newScope,
        new Dictionary<string, object?>(),
        forceUpdateScope: true);
    }

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var tenantId = await conn.QuerySingleAsync<string>(
      "SELECT scope->>'t' FROM wh_per_order WHERE id = @id",
      new { id = testId });

    await Assert.That(tenantId).IsEqualTo("tenant-phys-force-new")
      .Because("forceUpdateScope on the physical-fields overload must reach the shared core exactly like the plain overload's does");
  }

  // If the atomic path's empty/null table-name guard were removed, an empty string would ride straight into
  // the raw INSERT INTO SQL text as the target table, producing either a hard SQL syntax error or (if a
  // future refactor supplied a fallback default) a write to the wrong table — instead the row must still
  // land via the EF-mapped fallback, which never consults this string.
  [Test]
  public async Task Upsert_WithAnEmptyTableName_DeclinesTheAtomicPathAndStillPersistsAsync() {
    await using var context = CreateDbContext();
    var strategy = new PostgresUpsertStrategy();
    var testId = Guid.CreateVersion7();

    await strategy.UpsertPerspectiveRowAsync(
      context, string.Empty, testId,
      new Order { OrderId = new TestOrderId(testId), Amount = 15m, Status = "EmptyTableNameGuard" },
      new PerspectiveMetadata { EventType = "OrderCreated", EventId = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow },
      new PerspectiveScope());

    await using var readContext = CreateDbContext();
    var row = await readContext.Set<PerspectiveRow<Order>>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == testId);

    await Assert.That(row).IsNotNull()
      .Because("declining the atomic path for an empty table name must not drop the write");
    await Assert.That(row!.Data.Status).IsEqualTo("EmptyTableNameGuard");
  }

  // If the atomic path stopped honoring an ambient EF transaction, issuing its raw command on the same
  // physical connection while a transaction is open would throw (every ADO.NET command on a transacted
  // connection must declare that transaction) — so a caller who wrapped several writes together for
  // atomicity would see the whole operation fail instead of joining the transaction as intended.
  [Test]
  public async Task Upsert_InsideAnAmbientTransaction_JoinsItAndPersistsOnCommitAsync() {
    await using var context = CreateDbContext();
    var strategy = new PostgresUpsertStrategy();
    var testId = Guid.CreateVersion7();

    await using var transaction = await context.Database.BeginTransactionAsync();
    await strategy.UpsertPerspectiveRowAsync(
      context, "wh_per_order", testId,
      new Order { OrderId = new TestOrderId(testId), Amount = 30m, Status = "AmbientTx" },
      new PerspectiveMetadata { EventType = "OrderCreated", EventId = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow },
      new PerspectiveScope());
    await transaction.CommitAsync();

    await using var readContext = CreateDbContext();
    var row = await readContext.Set<PerspectiveRow<Order>>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == testId);

    await Assert.That(row).IsNotNull()
      .Because("the atomic upsert must join the caller's ambient transaction rather than fail or write outside it");
    await Assert.That(row!.Version).IsEqualTo(1);
  }

  // If this guard were removed, a caller-supplied physical-field column name containing characters outside
  // the unquoted-identifier alphabet would be interpolated directly into the raw atomic-UPSERT SQL text — the
  // exact SQL-injection-shaped exposure Sonar S2077 flags on this code path — instead of falling back to the
  // EF-mapped write, which never places the caller's string into SQL.
  [Test]
  public async Task UpsertPerspectiveRowWithPhysicalFieldsAsync_WithAMalformedPhysicalFieldKey_DeclinesTheAtomicPathAndStillPersistsAsync() {
    await _createWidgetTableAsync();
    await using var context = _createWidgetDbContext();
    var strategy = new PostgresUpsertStrategy();
    var testId = Guid.CreateVersion7();

    await strategy.UpsertPerspectiveRowWithPhysicalFieldsAsync(
      context, WIDGET_TABLE, testId,
      new UpsertCoverageWidgetModel { Id = testId, Name = "Guarded" },
      new PerspectiveMetadata { EventType = "WidgetCreated", EventId = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow },
      new PerspectiveScope(),
      new Dictionary<string, object?> { ["bad-key"] = "irrelevant" });

    await using var readContext = _createWidgetDbContext();
    var row = await readContext.Set<PerspectiveRow<UpsertCoverageWidgetModel>>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == testId);

    await Assert.That(row).IsNotNull()
      .Because("declining the atomic path for a malformed physical-field key must not drop the write");
    await Assert.That(row!.Data.Name).IsEqualTo("Guarded");
  }

  private static readonly DateTimeOffset _hookStamp = new(2099, 3, 4, 5, 6, 7, TimeSpan.Zero);

  private sealed class StampUpdatedAtWidgetHook : IApplyHook<UpsertCoverageWidgetModel> {
    public void Configure(IApplyHookBuilder<UpsertCoverageWidgetModel> builder, ApplyHookContext context) =>
      builder.SetColumn(ApplyHookColumns.UPDATED_AT, _hookStamp);
  }

  // The atomic path binds updated_at itself, so it must honor a hook-supplied stamp exactly as the tracked
  // path does; binding the event time instead would silently discard the hook's decision.
  [Test]
  public async Task Upsert_WithAHookThatSetsUpdatedAt_StampsTheHooksValueViaTheAtomicPathAsync() {
    var previousRegistry = BaseUpsertStrategyCoverageTests.TakeTheRegistry();
    PerEventApplyHooks.Registry = WhizbangApplyHooks.CreatePerEventWithDefaults()
      .Register<UpsertCoverageWidgetModel>(new StampUpdatedAtWidgetHook());
    try {
      await _createWidgetTableAsync();
      await using var context = _createWidgetDbContext();
      var strategy = new PostgresUpsertStrategy();
      var testId = Guid.CreateVersion7();
      var eventTime = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);

      await strategy.UpsertPerspectiveRowAsync(
        context, WIDGET_TABLE, testId,
        new UpsertCoverageWidgetModel { Id = testId, Name = "Stamped" },
        new PerspectiveMetadata { EventType = "WidgetCreated", EventId = Guid.NewGuid().ToString(), Timestamp = eventTime },
        new PerspectiveScope());

      await using var conn = new NpgsqlConnection(ConnectionString);
      await conn.OpenAsync();
      var updatedAt = await conn.QuerySingleAsync<DateTime>(
        $"SELECT updated_at FROM {WIDGET_TABLE} WHERE id = @id",
        new { id = testId });

      await Assert.That(updatedAt.ToUniversalTime()).IsEqualTo(_hookStamp.UtcDateTime);
    } finally {
      PerEventApplyHooks.Registry = previousRegistry;
    }
  }

  private sealed class ClearUpdatedAtWidgetHook : IApplyHook<UpsertCoverageWidgetModel> {
    public void Configure(IApplyHookBuilder<UpsertCoverageWidgetModel> builder, ApplyHookContext context) =>
      builder.SetColumn(ApplyHookColumns.UPDATED_AT, null);
  }

  // A hook that clears the stamp leaves the atomic path to bind the applied event's business time, never a
  // null the column cannot hold and never the clock, which would make a replayed row differ from the original.
  [Test]
  public async Task Upsert_WithAHookThatClearsUpdatedAt_StampsTheEventsBusinessTimeViaTheAtomicPathAsync() {
    var previousRegistry = BaseUpsertStrategyCoverageTests.TakeTheRegistry();
    PerEventApplyHooks.Registry = WhizbangApplyHooks.CreatePerEventWithDefaults()
      .Register<UpsertCoverageWidgetModel>(new ClearUpdatedAtWidgetHook());
    try {
      await _createWidgetTableAsync();
      await using var context = _createWidgetDbContext();
      var strategy = new PostgresUpsertStrategy();
      var testId = Guid.CreateVersion7();
      var eventTime = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);

      await strategy.UpsertPerspectiveRowAsync(
        context, WIDGET_TABLE, testId,
        new UpsertCoverageWidgetModel { Id = testId, Name = "Cleared" },
        new PerspectiveMetadata { EventType = "WidgetCreated", EventId = Guid.NewGuid().ToString(), Timestamp = eventTime },
        new PerspectiveScope());

      await using var conn = new NpgsqlConnection(ConnectionString);
      await conn.OpenAsync();
      var updatedAt = await conn.QuerySingleAsync<DateTime>(
        $"SELECT updated_at FROM {WIDGET_TABLE} WHERE id = @id",
        new { id = testId });

      await Assert.That(updatedAt.ToUniversalTime()).IsEqualTo(eventTime);
    } finally {
      PerEventApplyHooks.Registry = previousRegistry;
    }
  }

  private sealed class UnmappedDbContext(DbContextOptions<UnmappedDbContext> options) : DbContext(options);

  // The atomic path takes the table by name, so a context that does not map the perspective row at all can
  // still write it: there is no EF schema to qualify the table with, and no EF property to type a physical
  // column's parameter by, so both fall back to what the value and the connection's search path provide.
  [Test]
  public async Task Upsert_ThroughAContextThatDoesNotMapTheRow_WritesTheNamedTableViaTheAtomicPathAsync() {
    await _createWidgetTableAsync();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    await using var context = new UnmappedDbContext(
      new DbContextOptionsBuilder<UnmappedDbContext>().UseNpgsql(ConnectionString).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    var strategy = new PostgresUpsertStrategy();
    var testId = Guid.CreateVersion7();
    var reference = Guid.CreateVersion7();

    await strategy.UpsertPerspectiveRowWithPhysicalFieldsAsync(
      context, WIDGET_TABLE, testId,
      new UpsertCoverageWidgetModel { Id = testId, Name = "Unmapped" },
      new PerspectiveMetadata { EventType = "WidgetCreated", EventId = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow },
      new PerspectiveScope(),
      new Dictionary<string, object?> { ["ref_id"] = reference });

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var (name, refId) = await conn.QuerySingleAsync<(string Name, Guid RefId)>(
      $"SELECT data->>'Name', ref_id FROM {WIDGET_TABLE} WHERE id = @id",
      new { id = testId });

    await Assert.That(name).IsEqualTo("Unmapped");
    await Assert.That(refId).IsEqualTo(reference);
  }

  // The branches of the atomic write that a scope in flight turns on (#3028 decisions and absences, #3063 lives, #928
  // versions) take the table by name too, so each still writes through a context that maps no row. With no mapping
  // there is no EF schema, and the framework tables they touch resolve through the search path, as the row's table does.
  [Test]
  public async Task Upsert_ThroughAContextThatDoesNotMapTheRow_WritesTheDecisionsItCarriesAsync() {
    await _createWidgetTableAsync();
    var row = Guid.CreateVersion7();
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var model = await _scalarAsync<int>(conn, "SELECT wh_collective_model_key($1)", _widgetModel);
    var apply = await _scalarAsync<long>(conn,
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, completed, applied_at, stamped) "
      + "VALUES ($1, 'H.Apply:M', true, now(), true) RETURNING apply_id", Guid.CreateVersion7());
    await _executeAsync(conn,
      "INSERT INTO wh_collective_stamps (model_key, row_id, life_id, apply_id, anchor_event_id) VALUES ($1, $2, $3, $4, NULL)",
      model, row, Guid.Empty, apply);
    var decisions = new CollectiveRowDecisionSet(_widgetModel, "Tests.UnmappedPerspective", null, [
      new CollectiveRowDecision(apply, Reached: false, WasReached: true, null, null),
    ]);

    using (CollectiveRowDecisions.Begin(row, decisions)) {
      await _upsertThroughUnmappedContextAsync(ConnectionString, WIDGET_TABLE, row, new UpsertCoverageWidgetModel { Id = row, Name = "decided" });
    }

    await Assert.That(await _scalarAsync<string>(conn, $"SELECT data->>'Name' FROM {WIDGET_TABLE} WHERE id = $1", row)).IsEqualTo("decided");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_collective_stamps WHERE apply_id = $1", apply))
      .IsEqualTo(0L).Because("the decision of not reached rode in the row's statement and deleted the apply's stamp");
  }

  [Test]
  public async Task Upsert_ThroughAContextThatDoesNotMapTheRow_RecordsTheAbsenceItCarriesAsync() {
    await _createWidgetTableAsync();
    var row = Guid.CreateVersion7();
    var left = Guid.CreateVersion7();
    var change = new CollectiveRowAbsenceChange(_widgetModel, ["Tests.Collective"], "Tests.UnmappedPerspective") {
      Departure = new CollectiveAbsenceDeparture(CollectiveAbsenceKind.SoftDeleted, Guid.Empty, "tenant-a", left, null),
    };

    using (CollectiveRowAbsences.Begin(row, change)) {
      await _upsertThroughUnmappedContextAsync(ConnectionString, WIDGET_TABLE, row, new UpsertCoverageWidgetModel { Id = row, Name = "deleted" });
    }

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await Assert.That(await _scalarAsync<string>(conn, $"SELECT data->>'Name' FROM {WIDGET_TABLE} WHERE id = $1", row)).IsEqualTo("deleted");
    await Assert.That(await _scalarAsync<string>(conn,
        "SELECT kind || ':' || (left_event_id = $2) || ':' || tenant FROM wh_collective_absences WHERE row_id = $1 AND returned_mark IS NULL",
        row, left))
      .IsEqualTo("1:true:tenant-a").Because("the record's departure was recorded in the row's statement");
  }

  [Test]
  public async Task Upsert_ThroughAContextThatDoesNotMapTheRow_PutsAnArchivedRecordBack_UnderTheNamedTableAsync() {
    await using var db = await Perspectives.LivesDatabase.CreateAsync("unmap_undel");
    var stream = Guid.CreateVersion7();
    var deleting = Guid.CreateVersion7();
    await Perspectives.SoftDeleteStoreSqlTests._insertAsync(db, stream, deleting, DateTimeOffset.UnixEpoch.AddDays(1), "archived");
    await db.ExecuteAsync("SELECT wh_archive_deleted_lives(@t, interval '1 day', 1000)", ("t", Perspectives.LivesDatabase.ORDER_TABLE));

    using (PerspectiveRowLife.Begin(stream, new PerspectiveLifeWrite(deleting, PerspectiveLives.LiveKey, null))) {
      await _upsertThroughUnmappedContextAsync(db.ConnectionString, Perspectives.LivesDatabase.ORDER_TABLE, stream,
        new LivesOrder { OrderId = stream, Name = "restored", Changes = 2 });
    }

    var lives = await db.LivesAsync(Perspectives.LivesDatabase.ORDER_TABLE, stream);
    await Assert.That(lives.Count).IsEqualTo(1);
    await Assert.That(lives[0].DeletedId).IsEqualTo(PerspectiveLives.LiveKey).Because("the undelete put the archived record back, then moved it");
    await Assert.That(await db.ScalarAsync<long>("SELECT count(*) FROM wh_perspective_archived_lives WHERE stream_id = @id", ("id", stream)))
      .IsEqualTo(0L).Because("with no mapping, the named table is the store the record was archived under");
  }

  [Test]
  public async Task Upsert_ThroughAContextThatDoesNotMapTheRow_OnAVersionTheRowNoLongerHas_IsRefusedAsAConflictAsync() {
    await _createWidgetTableAsync();
    var row = Guid.CreateVersion7();
    await _upsertThroughUnmappedContextAsync(ConnectionString, WIDGET_TABLE, row, new UpsertCoverageWidgetModel { Id = row, Name = "first" });
    await using var context = _unmappedContext(ConnectionString);
    var stale = PerspectiveRowVersion.Of(1);

    await Assert.That(async () => await new PostgresUpsertStrategy().UpsertPerspectiveRowAsync(
        context, WIDGET_TABLE, row, new UpsertCoverageWidgetModel { Id = row, Name = "second" },
        new PerspectiveMetadata { EventType = "WidgetRenamed", EventId = Guid.CreateVersion7().ToString(), Timestamp = DateTime.UnixEpoch },
        new PerspectiveScope(), forceUpdateScope: false, stale))
      .Throws<PerspectiveRowConflictException>().Because("the refused write is explained from the named table, live record or not");
  }

  // A write that moves a record between lives (#3063) never falls back to the Entity Framework path, which cannot write a
  // life: its failure, here a move onto a key another record holds, is the database's own error, raised as it is.
  [Test]
  public async Task ALifeWriteThatFails_IsRaisedAsTheDatabasesError_NeverFallenBackFromAsync() {
    await using var db = await Perspectives.LivesDatabase.CreateAsync("cov_life_fail");
    var stream = Guid.CreateVersion7();
    var deleting = Guid.CreateVersion7();
    await Perspectives.SoftDeleteStoreSqlTests._insertAsync(db, stream, PerspectiveLives.LiveKey, null, "live");
    await Perspectives.SoftDeleteStoreSqlTests._insertAsync(db, stream, deleting, DateTimeOffset.UnixEpoch, "deleted");
    await using var context = db.Context();

    PostgresException? moved;
    using (PerspectiveRowLife.Begin(stream, new PerspectiveLifeWrite(PerspectiveLives.LiveKey, deleting, DateTimeOffset.UnixEpoch))) {
      moved = await Assert.ThrowsAsync<PostgresException>(() => new PostgresUpsertStrategy().UpsertPerspectiveRowAsync(
        context, Perspectives.LivesDatabase.ORDER_TABLE, stream, new LivesOrder { OrderId = stream, Name = "moved" },
        new PerspectiveMetadata { EventType = "Deleted", EventId = deleting.ToString("D"), Timestamp = DateTime.UnixEpoch },
        new PerspectiveScope()));
    }

    await Assert.That(moved!.SqlState).IsEqualTo(PostgresErrorCodes.UniqueViolation);
  }

  // The atomic write falls back to the Entity Framework path when Npgsql cannot write a value, and catches only the exception
  // Npgsql reports that with: an InvalidCastException, whose inner NotSupportedException (a jsonb value it cannot serialize)
  // never reaches the catch on its own. If Npgsql ever threw it bare, this fails, and the catch must take it again.
  [Test]
  public async Task Npgsql_ReportsAValueItCannotWrite_AsAnInvalidCastException_NeverABareNotSupportedExceptionAsync() {
    async Task<Exception?> writeAsync(NpgsqlParameter parameter) {
      await using var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync();
      await using var command = new NpgsqlCommand("SELECT @p IS NULL", connection);
      command.Parameters.Add(parameter);
      try {
        await command.ExecuteScalarAsync();
        return null;
      } catch (Exception ex) {
        return ex;
      }
    }

    var untyped = await writeAsync(new NpgsqlParameter("p", new { Unwritable = 1 }));
    var jsonb = await writeAsync(new NpgsqlParameter("p", NpgsqlTypes.NpgsqlDbType.Jsonb) { Value = new { Unwritable = 1 } });

    await Assert.That(untyped).IsTypeOf<InvalidCastException>();
    await Assert.That(jsonb).IsTypeOf<InvalidCastException>();
    await Assert.That(jsonb!.InnerException).IsTypeOf<NotSupportedException>();
  }

  private static UnmappedDbContext _unmappedContext(string connectionString) =>
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    new(new DbContextOptionsBuilder<UnmappedDbContext>().UseNpgsql(connectionString)
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);

  private static async Task _upsertThroughUnmappedContextAsync<TModel>(string connectionString, string table, Guid id, TModel model)
      where TModel : class {
    await using var context = _unmappedContext(connectionString);
    await new PostgresUpsertStrategy().UpsertPerspectiveRowAsync(
      context, table, id, model,
      new PerspectiveMetadata { EventType = "Changed", EventId = Guid.CreateVersion7().ToString(), Timestamp = DateTime.UnixEpoch },
      new PerspectiveScope());
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await command.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    return (T)(await command.ExecuteScalarAsync())!;
  }

  // If the atomic path stopped binding the expires_at parameter for a TTL-registered model, a TtlRow
  // perspective upserted through the (now-default) atomic path would never get its sliding expiry stamped —
  // the row would live forever even though the lens-visibility filter and reaper both expect it to age out,
  // defeating the perspective's retention contract while the write itself still "succeeds".
  [Test]
  public async Task Upsert_ForATtlRegisteredModel_StampsExpiresAtViaTheAtomicPathAsync() {
    PerspectiveTtlRegistry.Register(typeof(UpsertCoverageWidgetModel), 3600);
    await _createWidgetTableAsync();
    await using var context = _createWidgetDbContext();
    var strategy = new PostgresUpsertStrategy();
    var testId = Guid.CreateVersion7();

    await strategy.UpsertPerspectiveRowAsync(
      context, WIDGET_TABLE, testId,
      new UpsertCoverageWidgetModel { Id = testId, Name = "Ttl" },
      new PerspectiveMetadata { EventType = "WidgetCreated", EventId = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow },
      new PerspectiveScope());

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var expiresAt = await conn.QuerySingleAsync<DateTime>(
      $"SELECT expires_at FROM {WIDGET_TABLE} WHERE id = @id",
      new { id = testId });

    var expected = DateTime.UtcNow.AddSeconds(3600);
    await Assert.That(Math.Abs((expiresAt - expected).TotalSeconds)).IsLessThanOrEqualTo(60)
      .Because("expires_at = now + the registered TTL must ride through the atomic path's own INSERT, not only the legacy fallback");
  }

  // Issue #928: a checked write on an existing row is a conditional UPDATE rather than an upsert, and it must
  // slide the TTL window exactly as the upsert does. If it dropped expires_at, a TtlRow perspective whose
  // row is only ever updated would age out while it was still active.
  [Test]
  public async Task Upsert_OnTheVersionItRead_ForATtlRegisteredModel_SlidesExpiresAtAsync() {
    PerspectiveTtlRegistry.Register(typeof(UpsertCoverageWidgetModel), 3600);
    await _createWidgetTableAsync();
    await using var context = _createWidgetDbContext();
    var strategy = new PostgresUpsertStrategy();
    var testId = Guid.CreateVersion7();
    var table = PerspectiveRowVersionSql.QualifiedTable<UpsertCoverageWidgetModel>(context);
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();

    await strategy.UpsertPerspectiveRowAsync(
      context, WIDGET_TABLE, testId, new UpsertCoverageWidgetModel { Id = testId, Name = "Ttl" },
      new PerspectiveMetadata { EventType = "WidgetCreated", EventId = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow.AddDays(-1) },
      new PerspectiveScope(), forceUpdateScope: false, PerspectiveRowVersion.Absent);
    var firstExpiry = await conn.QuerySingleAsync<DateTime>($"SELECT expires_at FROM {WIDGET_TABLE} WHERE id = @id", new { id = testId });
    var read = await PerspectiveRowVersionSql.ReadVersionAsync(context, table, testId, lockRow: false, CancellationToken.None);

    await strategy.UpsertPerspectiveRowAsync(
      context, WIDGET_TABLE, testId, new UpsertCoverageWidgetModel { Id = testId, Name = "Ttl-updated" },
      new PerspectiveMetadata { EventType = "WidgetRenamed", EventId = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow },
      new PerspectiveScope(), forceUpdateScope: false, read);

    var secondExpiry = await conn.QuerySingleAsync<DateTime>($"SELECT expires_at FROM {WIDGET_TABLE} WHERE id = @id", new { id = testId });
    await Assert.That(secondExpiry - firstExpiry).IsGreaterThan(TimeSpan.FromHours(23))
      .Because("the update's event is a day later, so the sliding window must move a day later with it");
  }

  // Issue #928 on the EF fallback: a physical value the atomic path cannot bind sends the write down the EF
  // path, and a checked version must be honored there too, or a stale write would land through the back door.
  [Test]
  public async Task UpsertPerspectiveRowWithPhysicalFieldsAsync_OnTheFallbackPath_HonorsTheVersionAsync() {
    await _createWidgetTableAsync();
    var strategy = new PostgresUpsertStrategy();
    var testId = Guid.CreateVersion7();
    var metadata = new PerspectiveMetadata { EventType = "WidgetCreated", EventId = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow };
    PerspectiveRowVersion read;
    await using (var context = _createWidgetDbContext()) {
      await strategy.UpsertPerspectiveRowWithPhysicalFieldsAsync(
        context, WIDGET_TABLE, testId, new UpsertCoverageWidgetModel { Id = testId, Name = "First" }, metadata,
        new PerspectiveScope(), new Dictionary<string, object?> { ["ref_id"] = TrackedGuid.New() },
        forceUpdateScope: false, PerspectiveRowVersion.Absent);
      read = await PerspectiveRowVersionSql.ReadVersionAsync(
        context, PerspectiveRowVersionSql.QualifiedTable<UpsertCoverageWidgetModel>(context), testId, lockRow: false, CancellationToken.None);
    }

    await using (var context = _createWidgetDbContext()) {
      await strategy.UpsertPerspectiveRowWithPhysicalFieldsAsync(
        context, WIDGET_TABLE, testId, new UpsertCoverageWidgetModel { Id = testId, Name = "Second" }, metadata,
        new PerspectiveScope(), new Dictionary<string, object?> { ["ref_id"] = TrackedGuid.New() },
        forceUpdateScope: false, read);
    }

    await using (var context = _createWidgetDbContext()) {
      await Assert.That(async () => await strategy.UpsertPerspectiveRowWithPhysicalFieldsAsync(
          context, WIDGET_TABLE, testId, new UpsertCoverageWidgetModel { Id = testId, Name = "Stale" }, metadata,
          new PerspectiveScope(), new Dictionary<string, object?> { ["ref_id"] = TrackedGuid.New() },
          forceUpdateScope: false, read))
        .Throws<PerspectiveRowConflictException>();
    }

    await using var readContext = _createWidgetDbContext();
    var row = await readContext.Set<PerspectiveRow<UpsertCoverageWidgetModel>>().AsNoTracking().SingleAsync(r => r.Id == testId);
    await Assert.That(row.Data.Name).IsEqualTo("Second");
  }

  // If this catch were removed, a physical-field value whose CLR type the atomic path's raw parameter
  // binding cannot map (no NpgsqlDbType, no native handler registered for it) would blow up the whole
  // upsert instead of deferring to the EF-mapped write, whose own value converter knows how to store it —
  // turning a routine CLR/column mismatch into an apply failure that stalls the perspective's checkpoint.
  [Test]
  public async Task UpsertPerspectiveRowWithPhysicalFieldsAsync_WithAnUnbindableClrType_FallsBackToTheLegacyPathAndPersistsAsync() {
    await _createWidgetTableAsync();
    var counter = new EntityFrameworkCommandCounter();
    await using var context = _createWidgetDbContext(counter);
    var strategy = new PostgresUpsertStrategy();
    var testId = Guid.CreateVersion7();
    var refId = TrackedGuid.New();

    await strategy.UpsertPerspectiveRowWithPhysicalFieldsAsync(
      context, WIDGET_TABLE, testId,
      new UpsertCoverageWidgetModel { Id = testId, Name = "Fallback" },
      new PerspectiveMetadata { EventType = "WidgetCreated", EventId = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow },
      new PerspectiveScope(),
      new Dictionary<string, object?> { ["ref_id"] = refId });

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var storedRefId = await conn.ExecuteScalarAsync<Guid>(
      $"SELECT ref_id FROM {WIDGET_TABLE} WHERE id = @id",
      new { id = testId });

    await Assert.That(storedRefId).IsEqualTo(refId.Value)
      .Because("the legacy fallback's own value converter must still land the value the atomic path's raw binding rejected");
    await Assert.That(counter.Created).IsGreaterThan(0)
      .Because("a physical-field value Npgsql cannot bind is a case that still legitimately falls back: the "
        + "Entity Framework path wrote this row, through the context");
  }
}
