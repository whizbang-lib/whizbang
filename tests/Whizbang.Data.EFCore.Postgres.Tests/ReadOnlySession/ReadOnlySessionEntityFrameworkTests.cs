// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.ReadOnlySession;

/// <summary>
/// #3019 through Entity Framework Core: a context configured with <c>UseWhizbangFunctions()</c>, as every framework context
/// is, runs its commands as <c>WhizbangNpgsqlCommand</c>s, so a statement EF Core sends on a pooled session another
/// client left read-only is healed as the framework's own are. A statement outside a transaction (raw SQL, a bulk update)
/// runs again within one retry, as does a <c>SaveChanges</c> of one row, which EF Core sends without a transaction. A
/// <c>SaveChanges</c> of several rows is a transaction, which cannot run its statement again: it fails
/// once with the session healed while the failed transaction still holds it, and the retrying execution strategy, which
/// retries 25006, saves on its next attempt. A command the framework creates on the context's connection is healed too.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Observability/WhizbangCommandCreationInterceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/WhizbangNpgsqlCommand.cs</code-under-test>
/// <docs>fundamentals/workers/transient-database-failures#a-read-only-session</docs>
[Category("Shard2")]
[NotInParallel("ReadOnlySessionHeal")]   // the heal's logger and counter are process-wide
public class ReadOnlySessionEntityFrameworkTests : EFCoreTestBase {
  [Test]
  public async Task RawSqlOutsideATransaction_IsHealedWithinOneRetryAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    using var heals = new HealCounter();
    await _poisonAsync(pooled);

    await using (var context = _context(pooled, retrying: false)) {
      await Assert.That(await context.Database.ExecuteSqlRawAsync("INSERT INTO heal_probe (id) VALUES ({0})", 1)).IsEqualTo(1)
        .Because("a statement EF Core sends outside a transaction runs again in one transaction the heal sets read-write");
    }

    await Assert.That(heals.Healed).IsEqualTo(1L);
    _clear(pooled);
  }

  /// <summary>
  /// A save of one row is one statement, which EF Core runs without a transaction: it is healed within one retry, and EF
  /// Core reads the row it wrote from the statement's own row count.
  /// </summary>
  [Test]
  public async Task SaveChanges_OfOneRow_IsHealedWithinOneRetryAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    using var heals = new HealCounter();
    await _poisonAsync(pooled);

    await using (var context = _context(pooled, retrying: false)) {
      context.Rows.Add(new HealProbeRow { Id = 6 });
      await Assert.That(await context.SaveChangesAsync()).IsEqualTo(1);
    }

    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM heal_probe")).IsEqualTo(1L);
    await Assert.That(heals.Healed).IsEqualTo(1L);
    _clear(pooled);
  }

  [Test]
  public async Task SaveChanges_OfSeveralRows_FailsOnce_AndTheRetryingStrategySavesOnTheHealedSessionAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    using var heals = new HealCounter();
    await _poisonAsync(pooled);

    await using (var context = _context(pooled, retrying: true)) {
      context.Rows.AddRange(new HealProbeRow { Id = 7 }, new HealProbeRow { Id = 8 });
      await Assert.That(await context.SaveChangesAsync()).IsEqualTo(2)
        .Because("the first attempt's transaction healed the session as it failed, and the strategy retried 25006");
    }

    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM heal_probe")).IsEqualTo(2L);
    await Assert.That(heals.Healed).IsEqualTo(1L);
    _clear(pooled);
  }

  [Test]
  public async Task SaveChanges_OfSeveralRows_WithoutARetryingStrategy_FailsOnce_AndTheNextSavesAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    await _poisonAsync(pooled);

    await using (var context = _context(pooled, retrying: false)) {
      context.Rows.AddRange(new HealProbeRow { Id = 9 }, new HealProbeRow { Id = 10 });
      var failure = await Assert.That(async () => await context.SaveChangesAsync()).Throws<DbUpdateException>();
      await Assert.That((failure!.InnerException as PostgresException)?.SqlState).IsEqualTo("25006")
        .Because("a save of several rows is a transaction, which cannot run its statement again");
    }
    await using (var context = _context(pooled, retrying: false)) {
      context.Rows.AddRange(new HealProbeRow { Id = 9 }, new HealProbeRow { Id = 10 });
      await Assert.That(await context.SaveChangesAsync()).IsEqualTo(2)
        .Because("the failed save left its session healed, so the caller's own retry saves");
    }
    _clear(pooled);
  }

  /// <summary>A command the framework creates on the context's own connection (the dead-letter store's route).</summary>
  [Test]
  public async Task ACommandCreatedOnTheContextsConnection_IsHealedAsync() {
    var pooled = await _pooledWithTableAsync();
    ReadOnlySessionHeal.Configure(null);
    using var heals = new HealCounter();
    await _poisonAsync(pooled);

    await using (var context = _context(pooled, retrying: false)) {
      var connection = context.Database.GetDbConnection();
      await connection.OpenAsync();
      await using var insert = connection.CreateWhizbangCommand();
      insert.CommandText = "INSERT INTO heal_probe (id) VALUES (9)";
      await Assert.That(await insert.ExecuteNonQueryAsync()).IsEqualTo(1);
    }

    await Assert.That(heals.Healed).IsEqualTo(1L);
    _clear(pooled);
  }

  // ===== Helpers =====

  private async Task<string> _pooledWithTableAsync() {
    await _executeAsync(ConnectionString, "CREATE TABLE heal_probe (id INTEGER PRIMARY KEY)");
    return new NpgsqlConnectionStringBuilder(ConnectionString) {
      NoResetOnClose = true,
      MaxPoolSize = 1,
      ApplicationName = "heal-" + Guid.NewGuid().ToString("N")[..12],
    }.ConnectionString;
  }

  private static HealProbeContext _context(string pooled, bool retrying) =>
    new(new DbContextOptionsBuilder<HealProbeContext>()
      .UseNpgsql(pooled, npgsql => {
        npgsql.UseWhizbangFunctions();
        if (retrying) {
          npgsql.ExecutionStrategy(dependencies => new ImmediateRetryingStrategy(dependencies));
        }
      })
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

  private static Task _poisonAsync(string pooled) => _executeAsync(pooled, "SET default_transaction_read_only = on");

  private static void _clear(string pooled) {
    using var conn = new NpgsqlConnection(pooled);
    NpgsqlConnection.ClearPool(conn);
  }

  private static async Task _executeAsync(string connectionString, string sql) {
    await using var conn = new NpgsqlConnection(connectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateWhizbangCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task<T> _scalarAsync<T>(string sql) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateWhizbangCommand();
    cmd.CommandText = sql;
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>The production strategy's rule (25006 among the codes it retries), with no wait between attempts.</summary>
  private sealed class ImmediateRetryingStrategy(ExecutionStrategyDependencies dependencies)
      : NpgsqlRetryingExecutionStrategy(dependencies, 3, TimeSpan.Zero, [ReadOnlySessionHeal.READ_ONLY_SQL_STATE]) {
    protected override TimeSpan? GetNextDelay(Exception lastException) =>
      base.GetNextDelay(lastException) is null ? null : TimeSpan.Zero;
  }

  /// <summary>Counts the heals the process records while it is alive.</summary>
  private sealed class HealCounter : IDisposable {
    private readonly MeterListener _listener = new();
    private long _healed;

    public HealCounter() {
      _listener.InstrumentPublished = (instrument, listener) => {
        if (instrument.Meter.Name == DbStatementMetrics.METER_NAME && instrument.Name == ReadOnlySessionHeal.HEALS) {
          listener.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _healed, value));
      _listener.Start();
    }

    public long Healed => Interlocked.Read(ref _healed);

    public void Dispose() => _listener.Dispose();
  }

  internal sealed class HealProbeRow {
    public int Id { get; set; }
  }

  internal sealed class HealProbeContext(DbContextOptions<HealProbeContext> options) : DbContext(options) {
    public DbSet<HealProbeRow> Rows => Set<HealProbeRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<HealProbeRow>(row => {
        row.ToTable("heal_probe");
        row.HasKey(r => r.Id);
        row.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever();
      });
  }
}
