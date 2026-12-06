// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2866: a consumer forgets its integrity state for an origin it no longer audits. An origin is no longer audited when no
/// checkpoint from it announced a request address (it is not known here, or known without one): its seal cannot advance,
/// and before this the maintenance cycle warned about it on every pass, forever. Once nothing has been heard from it for
/// <see cref="StreamIntegrityOptions.UnauditedOriginRetentionDays"/> (its last checkpoint, else its seal's last move), the
/// cycle forgets its seal, drill cursors, pending checkpoint gaps and known-origin row, and logs it. An audited origin is
/// never forgotten, and an origin that returns starts fresh.
/// </summary>
/// <docs>resilience/stream-integrity#an-origin-no-longer-audited-is-forgotten</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/UnauditedSealReportStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/939_AnOriginNoLongerAuditedIsForgotten.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class UnauditedOriginForgettingTests : EFCoreTestBase {
  private static readonly DateTimeOffset _now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _retention = TimeSpan.FromDays(30);

  [Test]
  public async Task Forget_AnOriginWithASealNothingAudits_SilentPastTheBound_ForgetsItsStateAsync() {
    await using var conn = await _openAsync();
    var unknown = (Guid)TrackedGuid.New();      // a seal, and no checkpoint ever recorded
    var noAddress = (Guid)TrackedGuid.New();    // known, without a request address, with a seal
    var knownOnly = (Guid)TrackedGuid.New();    // known, without a request address, with no seal
    await _sealAsync(conn, unknown, 12, _now.AddDays(-40));
    await _sealAsync(conn, noAddress, 7, _now.AddDays(-45));
    await _knowAsync(conn, noAddress, null, _now.AddDays(-31));
    await _knowAsync(conn, knownOnly, null, _now.AddDays(-90));
    foreach (var origin in new[] { unknown, noAddress, knownOnly }) {
      await _cursorAndGapAsync(conn, origin);
    }
    await using var services = _services();
    var logger = new ListLogger();
    var step = new UnauditedSealReportStep(logger, _retention, new FakeTimeProvider(_now));

    var forgotten = await step.ForgetAsync(services, CancellationToken.None);

    await Assert.That(forgotten.Select(f => f.OriginServiceId).ToList())
      .IsEquivalentTo(new[] { unknown, noAddress, knownOnly }.ToList());
    var byId = forgotten.ToDictionary(f => f.OriginServiceId);
    await Assert.That((byId[unknown].SealedThrough, byId[unknown].LastHeardAt, byId[unknown].Known))
      .IsEqualTo((12L, _now.AddDays(-40), false)).Because("with no checkpoint, the seal's last move is the last word heard");
    await Assert.That((byId[noAddress].SealedThrough, byId[noAddress].LastHeardAt, byId[noAddress].Known))
      .IsEqualTo((7L, _now.AddDays(-31), true)).Because("the later of its last checkpoint and its seal's last move");
    await Assert.That(byId[knownOnly].SealedThrough).IsEqualTo(0L);
    foreach (var table in new[] { "wh_integrity_seals", "wh_integrity_known_origins", "wh_integrity_drill_cursors", "wh_integrity_pending_gaps", "wh_integrity_seal_narrowing_pins" }) {
      await Assert.That(await _scalarAsync(conn, $"SELECT COUNT(*) FROM {table}")).IsEqualTo(0L)
        .Because($"{table} keeps nothing of an origin this service forgot");
    }
    foreach (var origin in forgotten) {
      await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Information
          && e.Message.Contains(origin.OriginServiceId.ToString(), StringComparison.Ordinal)
          && e.Message.Contains("forgotten", StringComparison.Ordinal))).IsEqualTo(1)
        .Because("every origin forgotten is named in the log");
    }
    await Assert.That(await step.ReportAsync(services, CancellationToken.None)).IsEmpty()
      .Because("a forgotten origin is no longer warned about on every cycle");
  }

  [Test]
  public async Task Forget_AnAuditedOrigin_IsNeverForgotten_HoweverLongItIsSilentAsync() {
    await using var conn = await _openAsync();
    var audited = (Guid)TrackedGuid.New();
    await _sealAsync(conn, audited, 40, _now.AddDays(-400));
    await _knowAsync(conn, audited, "origin.requests", _now.AddDays(-400));
    await _cursorAndGapAsync(conn, audited);
    await using var services = _services();

    var forgotten = await new UnauditedSealReportStep(NullLogger.Instance, _retention, new FakeTimeProvider(_now))
      .ForgetAsync(services, CancellationToken.None);

    await Assert.That(forgotten).IsEmpty();
    foreach (var table in new[] { "wh_integrity_seals", "wh_integrity_known_origins", "wh_integrity_drill_cursors", "wh_integrity_pending_gaps", "wh_integrity_seal_narrowing_pins" }) {
      await Assert.That(await _scalarAsync(conn, $"SELECT COUNT(*) FROM {table}")).IsEqualTo(1L)
        .Because("the audit still asks this origin: its seal holds cuts and it must not restart from the beginning");
    }
  }

  [Test]
  public async Task Forget_AnUnauditedOriginHeardFromInsideTheBound_IsKeptAsync() {
    await using var conn = await _openAsync();
    var recentSeal = (Guid)TrackedGuid.New();
    var recentCheckpoint = (Guid)TrackedGuid.New();
    var atTheBound = (Guid)TrackedGuid.New();
    await _sealAsync(conn, recentSeal, 3, _now.AddDays(-10));
    await _sealAsync(conn, recentCheckpoint, 3, _now.AddDays(-100));
    await _knowAsync(conn, recentCheckpoint, "", _now.AddDays(-1));
    await _sealAsync(conn, atTheBound, 3, _now - _retention);
    await using var services = _services();

    var forgotten = await new UnauditedSealReportStep(NullLogger.Instance, _retention, new FakeTimeProvider(_now))
      .ForgetAsync(services, CancellationToken.None);

    await Assert.That(forgotten).IsEmpty().Because("each was heard from no longer ago than the retention");
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_integrity_seals")).IsEqualTo(3L);
  }

  [Test]
  public async Task Forget_AReturningOrigin_StartsFreshAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _sealAsync(conn, origin, 900, _now.AddDays(-60));
    // A connection that names no schema reaches the function through the search path.
    await using var services = new ServiceCollection().AddSingleton(_connection(schema: null)).BuildServiceProvider();
    _ = await new UnauditedSealReportStep(NullLogger.Instance, _retention, new FakeTimeProvider(_now))
      .ForgetAsync(services, CancellationToken.None);

    // It returns: its checkpoint makes it known, with its address, and its audit reads the seal it starts from.
    await _knowAsync(conn, origin, "origin.requests", _now);
    await using var context = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      context, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(0L)
      .Because("nothing of the history it left behind is taken as verified: the audit verifies from the beginning");
  }

  [Test]
  public async Task Forget_WithNoRetention_ForgetsNothingAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _sealAsync(conn, origin, 5, _now.AddDays(-4000));
    await using var services = _services();

    var forgotten = await new UnauditedSealReportStep(NullLogger.Instance).ForgetAsync(services, CancellationToken.None);

    await Assert.That(forgotten).IsEmpty();
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_integrity_seals")).IsEqualTo(1L);
    await Assert.That(async () => await new UnauditedSealReportStep(NullLogger.Instance).ForgetAsync(null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new UnauditedSealReportStep(NullLogger.Instance, _retention, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new UnauditedSealReportStep(null!, _retention, new FakeTimeProvider(_now))).Throws<ArgumentNullException>();
  }

  [Test]
  [Arguments(1, 1L)]
  [Arguments(0, 0L)]
  [Arguments(-5, 0L)]
  public async Task FromServices_ReadsTheRetentionFromTheOptions_AndTheClockFromTheHostAsync(int days, long expectedForgotten) {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    await _sealAsync(conn, origin, 5, _now.AddDays(-2));
    await using var services = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton<TimeProvider>(new FakeTimeProvider(_now))
      .AddSingleton(Options.Create(new StreamIntegrityOptions { UnauditedOriginRetentionDays = days }))
      .BuildServiceProvider();

    var forgotten = await UnauditedSealReportStep.FromServices(services).ForgetAsync(services, CancellationToken.None);

    await Assert.That((long)forgotten.Count).IsEqualTo(expectedForgotten)
      .Because("a retention of one day forgets an origin silent for two; zero or less never forgets");
  }

  [Test]
  public async Task Run_ForgetsFirst_ThenWarnsAboutWhatIsLeftAsync() {
    await using var conn = await _openAsync();
    var stale = (Guid)TrackedGuid.New();
    var fresh = (Guid)TrackedGuid.New();
    await _sealAsync(conn, stale, 5, _now.AddDays(-31));
    await _sealAsync(conn, fresh, 5, _now.AddDays(-1));
    await using var services = _services();
    var logger = new ListLogger();

    await new UnauditedSealReportStep(logger, _retention, new FakeTimeProvider(_now)).RunAsync(services, CancellationToken.None);

    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(stale.ToString(), StringComparison.Ordinal)))
      .IsEqualTo(0).Because("the forgotten origin is logged once as forgotten, not warned about");
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(fresh.ToString(), StringComparison.Ordinal)))
      .IsEqualTo(1);
  }

  // ===== helpers =====

  private sealed class ListLogger : ILogger {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }

  private ServiceProvider _services() => new ServiceCollection().AddSingleton(_connection()).BuildServiceProvider();

  private PostgresArchiveConnection _connection(string? schema = "public") =>
    new(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, schema);

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static Task _sealAsync(NpgsqlConnection conn, Guid origin, long sealedThrough, DateTimeOffset updatedAt) =>
    _executeAsync(conn, "INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES (@o, @s, @u)",
      ("o", origin), ("s", sealedThrough), ("u", updatedAt));

  private static Task _knowAsync(NpgsqlConnection conn, Guid origin, string? topic, DateTimeOffset lastCheckpointAt) =>
    _executeAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES (@o, 'origin-svc', @t, @at)
      ON CONFLICT (origin_service_id) DO UPDATE SET request_topic = EXCLUDED.request_topic, last_checkpoint_at = EXCLUDED.last_checkpoint_at
      """, ("o", origin), ("t", (object?)topic ?? DBNull.Value), ("at", lastCheckpointAt));

  private static async Task _cursorAndGapAsync(NpgsqlConnection conn, Guid origin) {
    await _executeAsync(conn, "SELECT wh_integrity_record_seal_pin(@o, 0, 1, 2, 3, 0, 0, 0, @at)", ("o", origin), ("at", _now.AddDays(-50)));
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_drill_cursors (origin_service_id, window_since, resume_after_stream_id, saved_at)
      VALUES (@o, 0, @s, @at)
      """, ("o", origin), ("s", (Guid)TrackedGuid.New()), ("at", _now.AddDays(-50)));
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_pending_gaps
        (origin_service_id, origin_service_name, tenant_scope, event_type, from_commit_sequence, to_commit_sequence, expected_count)
      VALUES (@o, 'origin-svc', '', 'Contracts.TypeX', 0, 10, 3)
      """, ("o", origin));
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }
}
