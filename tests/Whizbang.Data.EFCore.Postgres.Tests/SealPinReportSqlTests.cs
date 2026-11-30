// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Configuration;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2667: an origin's seal advances only when the whole window above it matches, so a discrepancy repair gave up on
/// (exhausted or unhealable) at or above the seal pins it, and the "cut waits for seal" gate then holds every stream
/// holding that origin's events from archiving. <see cref="SealPinReportStep"/> names each pinned origin once, with the
/// lowest such discrepancy's tenant, type and positions, and warns about it once per origin: not once per stream, and not
/// again on later runs while the pin stands. A pin that clears and returns is warned about again.
/// </summary>
/// <docs>resilience/stream-integrity#a-seal-repair-gave-up-on</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/SealPinReportStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/796_ASealRepairGaveUpOnIsNamed.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class SealPinReportSqlTests : EFCoreTestBase {
  private const string TYPE = "Shop.Orders.OrderPlaced";

  [Test]
  public async Task Pins_NameTheLowestDiscrepancyRepairGaveUpOn_AtOrAboveTheSeal_OfEachAuditedOriginAsync() {
    await using var conn = await _openAsync();
    var pinned = (Guid)TrackedGuid.New();
    var unaudited = (Guid)TrackedGuid.New();
    var clean = (Guid)TrackedGuid.New();
    await _auditAsync(conn, pinned, sealedThrough: 10);
    await _auditAsync(conn, clean, sealedThrough: 10);
    await _sealAsync(conn, unaudited, 0);
    await _ledgerAsync(conn, pinned, "tenant-b", TYPE, from: 30, until: 40, unhealable: true);
    await _ledgerAsync(conn, pinned, "tenant-a", TYPE, from: 12, until: 20, exhausted: true);
    await _ledgerAsync(conn, pinned, "tenant-a", TYPE, from: 2, until: 5, exhausted: true);    // below the seal
    await _ledgerAsync(conn, pinned, "tenant-a", TYPE, from: 11, until: 15);                    // repair still trying
    await _ledgerAsync(conn, pinned, "tenant-c", "Shop.Orders.OrderShipped", from: 15, until: 25, attempts: 6);
    await _ledgerAsync(conn, clean, "tenant-a", TYPE, from: 11, until: 15);
    await _ledgerAsync(conn, unaudited, "tenant-a", TYPE, from: 1, until: 5, exhausted: true);
    await _heldAsync(conn, pinned, 3);
    await _heldAsync(conn, clean, 1);
    var logger = new ListLogger();

    var pins = await new SealPinReportStep(logger, new SealPinMemory()).ReportAsync(_services(maxAttempts: 6), CancellationToken.None);

    await Assert.That(pins.Count).IsEqualTo(1)
      .Because("an origin repair is still working on is not pinned, and an origin nothing audits holds no cut");
    var pin = pins[0];
    await Assert.That(pin.OriginServiceId).IsEqualTo(pinned);
    await Assert.That(pin.OriginServiceName).IsEqualTo("origin-svc");
    await Assert.That(pin.SealedThrough).IsEqualTo(10L);
    await Assert.That((pin.TenantScope, pin.EventType, pin.WindowFrom, pin.WindowUntil, pin.State))
      .IsEqualTo(("tenant-a", TYPE, (long?)12L, (long?)20L, "exhausted"))
      .Because("the lowest discrepancy at or above the seal is the first the seal cannot pass");
    await Assert.That(pin.PinningBuckets).IsEqualTo(3L).Because("the unhealable one and the one at its repair budget count too");
    await Assert.That((pin.HeldStreams, pin.HeldCapped)).IsEqualTo((3L, false));
  }

  [Test]
  public async Task Step_WarnsOncePerPinnedOrigin_NotPerStreamOrRun_AndAgainOnlyOnceThePinClearedAndReturnedAsync() {
    await using var conn = await _openAsync();
    var pinned = (Guid)TrackedGuid.New();
    await _auditAsync(conn, pinned, sealedThrough: 0);
    await _ledgerAsync(conn, pinned, "tenant-a", TYPE, from: null, until: null, unhealable: true);
    await _ledgerAsync(conn, pinned, "tenant-a", "Shop.Orders.OrderShipped", from: 0, until: 4400, exhausted: true);
    await _heldAsync(conn, pinned, 5);
    var logger = new ListLogger();
    var memory = new SealPinMemory();
    var services = _services(maxAttempts: 8);

    for (var run = 0; run < 3; run++) {
      await new SealPinReportStep(logger, memory).RunAsync(services, CancellationToken.None);
    }
    var warnings = _warnings(logger, pinned);

    await Assert.That(warnings.Count).IsEqualTo(1).Because("one warning per origin, whatever the streams held or the runs since");
    await Assert.That(warnings[0]).Contains("origin-svc");
    await Assert.That(warnings[0]).Contains("tenant-a");
    await Assert.That(warnings[0]).Contains(TYPE);
    await Assert.That(warnings[0]).Contains("the whole history").Because("an unstamped discrepancy was compared over all of it");
    await Assert.That(warnings[0]).Contains("unhealable");
    await Assert.That(warnings[0]).Contains("5 streams");

    await _executeAsync(conn, "DELETE FROM wh_integrity_ledger WHERE origin_service_id = @o", ("o", pinned));
    await new SealPinReportStep(logger, memory).RunAsync(services, CancellationToken.None);
    await Assert.That(_warnings(logger, pinned).Count).IsEqualTo(1).Because("a cleared pin is not warned about");

    await _ledgerAsync(conn, pinned, "tenant-z", TYPE, from: 7, until: 9, exhausted: true);
    await new SealPinReportStep(logger, memory).RunAsync(services, CancellationToken.None);
    var again = _warnings(logger, pinned);
    await Assert.That(again.Count).IsEqualTo(2).Because("a pin that cleared and returned is news again");
    await Assert.That(again[1]).Contains("positions after 7 through 9");
  }

  [Test]
  public async Task Step_WithNoIntegrityOptions_CountsTheDefaultRepairBudget_AndFromServicesUsesTheHostsMemoryAsync() {
    await using var conn = await _openAsync();
    var pinned = (Guid)TrackedGuid.New();
    await _auditAsync(conn, pinned, sealedThrough: 0);
    await _ledgerAsync(conn, pinned, "tenant-a", TYPE, from: 0, until: 9, attempts: 8);
    var memory = new SealPinMemory();
    await using var services = new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null))
      .AddSingleton(memory)
      .BuildServiceProvider();

    var first = await SealPinReportStep.FromServices(services).ReportAsync(services, CancellationToken.None);
    _ = await SealPinReportStep.FromServices(services).ReportAsync(services, CancellationToken.None);

    await Assert.That(first.Select(p => p.State).ToList()).IsEquivalentTo(["exhausted"])
      .Because("with no options registered, a bucket at the default budget of 8 attempts is exhausted");
    await Assert.That(SealPinReportStep.FromServices(services).Name).IsEqualTo("seal-pin-report");
    await Assert.That(() => SealPinReportStep.FromServices(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new SealPinReportStep(null!, memory)).Throws<ArgumentNullException>();
    await Assert.That(() => new SealPinReportStep(NullLogger.Instance, null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await new SealPinReportStep(NullLogger.Instance, memory).ReportAsync(null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task ThePostgresDriver_RegistersTheSealPinReportStep_OverOneMemoryAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    await using var provider = services.BuildServiceProvider();
    await using var first = provider.CreateAsyncScope();
    await using var second = provider.CreateAsyncScope();

    var steps = first.ServiceProvider.GetServices<IMaintenanceStep>().OfType<SealPinReportStep>().ToList();

    await Assert.That(steps.Count).IsEqualTo(1).Because("the report runs in every maintenance cycle, turnkey");
    await Assert.That(first.ServiceProvider.GetRequiredService<SealPinMemory>())
      .IsSameReferenceAs(second.ServiceProvider.GetRequiredService<SealPinMemory>())
      .Because("what was warned about outlives each cycle's scope, or every run would warn again");
  }

  // ===== helpers =====

  private sealed class ListLogger : ILogger {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }

  private static List<string> _warnings(ListLogger logger, Guid origin) =>
    logger.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains(origin.ToString(), StringComparison.Ordinal))
      .Select(e => e.Message).ToList();

  private PostgresArchiveConnection _connection() =>
    new(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public");

  private ServiceProvider _services(int maxAttempts) =>
    new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton(Options.Create(new StreamIntegrityOptions { MaxRepairAttemptsPerBucket = maxAttempts }))
      .BuildServiceProvider();

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static Task _sealAsync(NpgsqlConnection conn, Guid origin, long sealedThrough) =>
    _executeAsync(conn, "INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES (@o, @t, NOW())",
      ("o", origin), ("t", sealedThrough));

  private static async Task _auditAsync(NpgsqlConnection conn, Guid origin, long sealedThrough) {
    await _sealAsync(conn, origin, sealedThrough);
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES (@o, 'origin-svc', 'origin.requests', NOW())
      """, ("o", origin));
  }

  private static async Task _ledgerAsync(NpgsqlConnection conn, Guid origin, string tenant, string type, long? from, long? until,
      bool exhausted = false, bool unhealable = false, int attempts = 0) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo,
                                       local_hi, repair_attempts, window_from, window_until, exhausted_at, unhealable_at)
      VALUES (@o, @t, @ty, @s, 1, 1, 0, 0, @a, @f, @u,
              CASE WHEN @ex THEN NOW() END, CASE WHEN @un THEN NOW() END)
      """;
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("t", tenant);
    cmd.Parameters.AddWithValue("ty", type);
    cmd.Parameters.AddWithValue("s", (Guid)TrackedGuid.New());
    cmd.Parameters.AddWithValue("a", attempts);
    cmd.Parameters.Add(new NpgsqlParameter("f", NpgsqlDbType.Bigint) { Value = (object?)from ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("u", NpgsqlDbType.Bigint) { Value = (object?)until ?? DBNull.Value });
    cmd.Parameters.AddWithValue("ex", exhausted);
    cmd.Parameters.AddWithValue("un", unhealable);
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _heldAsync(NpgsqlConnection conn, Guid origin, int streams) {
    for (var i = 0; i < streams; i++) {
      await _executeAsync(conn, """
        INSERT INTO wh_integrity_cuts_awaiting_seal (stream_id, task, since, refusals, origin_service_id, held_through)
        VALUES (@s, 'archive', NOW(), 1, @o, 5)
        """, ("s", (Guid)TrackedGuid.New()), ("o", origin));
    }
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
