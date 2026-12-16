// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3070 follow-up (owner's decision): an operator settles the identity-unresolved rows of an origin that will never name
/// its children's ids (a retired service), through an explicit, audited command. Never automatic: nothing but the command
/// settles them. It names the origin and a reason, records a loss for each row it releases (<c>operator-settled</c>, with
/// the operator's note and the time), keeps an audit record of the call, and is bounded per call with a cursor to resume.
/// A settled row is a recorded loss as the re-ask's timeout records one: it still explains its window, and it is released
/// if the origin names the ids after all.
/// </summary>
/// <docs>resilience/stream-integrity#settling-an-origin-that-never-names-ids</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresIdentityUnresolvedSettlement.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class IdentityUnresolvedSettlementTests : EFCoreTestBase {
  private const string TYPE = "Contracts.IdentityProbe, Contracts";
  private static readonly DateTimeOffset _now = new(2026, 12, 12, 15, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task Settle_RecordsEachUnresolvedRowOfTheNamedOrigin_AsAnOperatorSettledLoss_WithTheNoteAndTimeAsync() {
    var (retired, other) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    Guid[] unresolved = [TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value];
    var (lost, uncomparable, others) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    foreach (var stream in unresolved) {
      await _rowAsync(retired, stream, "identity_unresolved");
    }
    await _rowAsync(retired, lost, "identity");
    await _rowAsync(retired, uncomparable, "uncomparable");
    await _rowAsync(other, others, "identity_unresolved");
    var logger = new ListLogger();

    var result = await _settlement(logger).SettleAsync(new IdentityUnresolvedSettlementRequest {
      OriginServiceId = retired,
      Reason = "the service was retired",
      RequestedBy = "operator-a",
    });

    await Assert.That(result.Settled).IsEqualTo(3);
    await Assert.That(result.Remaining).IsEqualTo(0L);
    await Assert.That(result.NextCursor).IsNull().Because("nothing is left to resume");
    foreach (var stream in unresolved) {
      await Assert.That(await _ledgerAsync(stream))
        .IsEqualTo("operator-settled|2026-12-12 15:00|operator-a: the service was retired|t");
    }
    await Assert.That(await _ledgerAsync(lost)).StartsWith("identity|").Because("a loss already recorded stays as it is");
    await Assert.That(await _ledgerAsync(uncomparable)).StartsWith("uncomparable|");
    await Assert.That(await _ledgerAsync(others)).StartsWith("identity_unresolved|").Because("only the named origin's rows");
    await Assert.That(await _textAsync("""
      SELECT concat_ws('|', origin_service_id, reason, requested_by, settled_rows, to_char(settled_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI'))
      FROM wh_integrity_operator_settlements
      """)).IsEqualTo($"{retired}|the service was retired|operator-a|3|2026-12-12 15:00").Because("the call is audited");
    await Assert.That(await _textAsync(
      "SELECT string_agg(origin_service_id::text, ',') FROM wh_integrity_identity_unresolved_by_origin()"))
      .IsEqualTo(other.ToString()).Because("the settled origin is no longer counted unresolved, so it is no longer named to an operator");
    var (_, warning) = logger.Entries.Single(e => e.Level == LogLevel.Warning);
    await Assert.That(warning).Contains(retired.ToString()).And.Contains("operator-a").And.Contains("the service was retired")
      .And.Contains("3");
  }

  [Test]
  public async Task Settle_IsBoundedPerCall_AndResumesFromItsCursorAsync() {
    var retired = TrackedGuid.New().Value;
    for (var i = 0; i < 5; i++) {
      await _rowAsync(retired, TrackedGuid.New().Value, "identity_unresolved");
    }
    var settlement = _settlement(new ListLogger());
    var request = new IdentityUnresolvedSettlementRequest {
      OriginServiceId = retired,
      Reason = "retired",
      RequestedBy = "operator-a",
      MaxRows = 2,
    };

    var first = await settlement.SettleAsync(request);
    var second = await settlement.SettleAsync(request with { Cursor = first.NextCursor });
    var third = await settlement.SettleAsync(request with { Cursor = second.NextCursor });

    await Assert.That((first.Settled, first.Remaining, first.NextCursor is null)).IsEqualTo((2, 3L, false));
    await Assert.That((second.Settled, second.Remaining, second.NextCursor is null)).IsEqualTo((2, 1L, false));
    await Assert.That((third.Settled, third.Remaining, third.NextCursor is null)).IsEqualTo((1, 0L, true));
    await Assert.That(string.CompareOrdinal(first.NextCursor!.StreamId.ToString(), second.NextCursor!.StreamId.ToString()))
      .IsLessThan(0).Because("each call resumes after the last row the one before it settled");
    await Assert.That(await _textAsync("SELECT count(*)::text FROM wh_integrity_operator_settlements")).IsEqualTo("3");
  }

  [Test]
  public async Task Settle_RefusesWithoutAnOriginAReasonOrWhoAsked_OrPastItsBoundsAsync() {
    var settlement = _settlement(new ListLogger());
    var origin = TrackedGuid.New().Value;
    IdentityUnresolvedSettlementRequest valid = new() { OriginServiceId = origin, Reason = "retired", RequestedBy = "operator-a" };

    await Assert.That(async () => await settlement.SettleAsync(valid with { OriginServiceId = Guid.Empty })).Throws<ArgumentException>();
    await Assert.That(async () => await settlement.SettleAsync(valid with { Reason = " " })).Throws<ArgumentException>();
    await Assert.That(async () => await settlement.SettleAsync(valid with { RequestedBy = "" })).Throws<ArgumentException>();
    await Assert.That(async () => await settlement.SettleAsync(valid with { MaxRows = 0 })).Throws<ArgumentException>();
    await Assert.That(async () => await settlement.SettleAsync(valid with { MaxRows = IdentityUnresolvedSettlementRequest.MAX_ROWS + 1 }))
      .Throws<ArgumentException>();
    await Assert.That(async () => await settlement.SettleAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new PostgresIdentityUnresolvedSettlement(null!, new FakeTimeProvider(), new ListLogger())).Throws<ArgumentNullException>();
    await Assert.That(() => new PostgresIdentityUnresolvedSettlement(_connection(), null!, new ListLogger())).Throws<ArgumentNullException>();
    await Assert.That(() => new PostgresIdentityUnresolvedSettlement(_connection(), new FakeTimeProvider(), null!)).Throws<ArgumentNullException>();
    await Assert.That(await _textAsync("SELECT count(*)::text FROM wh_integrity_operator_settlements")).IsEqualTo("0")
      .Because("a refused call records nothing");
  }

  [Test]
  public async Task Settle_RefusesInTheStoreWhatItCannotAuditAsync() {
    var origin = TrackedGuid.New().Value;
    await _rowAsync(origin, TrackedGuid.New().Value, "identity_unresolved");

    await Assert.That(async () => await _textAsync(
        "SELECT settled::text FROM wh_integrity_settle_identity_unresolved(@o, ' ', 'operator-a', 10, NULL, NULL, NULL, NOW())", ("o", origin)))
      .Throws<PostgresException>();
    await Assert.That(async () => await _textAsync(
        "SELECT settled::text FROM wh_integrity_settle_identity_unresolved(@o, 'retired', 'operator-a', 0, NULL, NULL, NULL, NOW())", ("o", origin)))
      .Throws<PostgresException>();
    await Assert.That(await _textAsync("SELECT count(*)::text FROM wh_integrity_ledger WHERE lost_reason = 'identity_unresolved'"))
      .IsEqualTo("1").Because("a refused call, even one that reached the store directly, settles nothing");
  }

  [Test]
  public async Task ASettledRow_IsNamedAgainAsARecordedRowIs_NotMarkedAgainAsync() {
    var (retired, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await _rowAsync(retired, stream, "identity_unresolved");
    _ = await _settlement(new ListLogger()).SettleAsync(new IdentityUnresolvedSettlementRequest {
      OriginServiceId = retired,
      Reason = "retired",
      RequestedBy = "operator-a",
    });

    var named = await _textAsync("""
      SELECT string_agg(stream_id::text || ':' || recorded_now::text, ',')
      FROM wh_integrity_record_settled_identity_differences(@o, ARRAY[''], ARRAY[@t], ARRAY[@s], ARRAY[1::bigint], ARRAY[2::bigint],
                                                            ARRAY[3::bigint], ARRAY[4::bigint], 20, 30, NOW())
      """, ("o", retired), ("t", TYPE), ("s", stream));

    await Assert.That(named).IsEqualTo($"{stream}:false").Because("named again, so the audit leaves it out of its report again");
    await Assert.That(await _ledgerAsync(stream)).StartsWith("operator-settled|").Because("never marked again");
  }

  [Test]
  public async Task ASettledRow_ExplainsItsWindowAsALossDoes_AndIsReleasedIfTheOriginNamesTheIdsAfterAllAsync() {
    var (retired, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var child = TrackedGuid.New().Value;
    await _rowAsync(retired, stream, "identity_unresolved");
    await _execAsync("""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, commit_sequence, created_at,
                                  origin_service_id, origin_commit_sequence, flags)
      VALUES (@id, @s, @s, 'Probe', 1, @t, nextval('wh_commit_seq'), NOW(), @o, 21, 4)
      """, ("id", child), ("s", stream), ("t", TYPE), ("o", retired));
    _ = await _settlement(new ListLogger()).SettleAsync(new IdentityUnresolvedSettlementRequest {
      OriginServiceId = retired,
      Reason = "retired",
      RequestedBy = "operator-a",
    });

    await Assert.That(await _textAsync(
      "SELECT wh_integrity_window_mismatch_is_uncomparable(@o, NULL, @t, 20, 30, 5, 6, 0)::text", ("o", retired), ("t", TYPE)))
      .IsEqualTo("true").Because("a settled row explains its window as the loss it records");
    await Assert.That(await _textAsync("SELECT wh_integrity_release_identity_rows(@o, @ids)::text", ("o", retired), ("ids", new[] { child })))
      .IsEqualTo("1").Because("an origin that names the id after all releases the row, as it releases any identity row");
  }

  [Test]
  public async Task ThePostgresDriver_RegistersTheSettlement_AndNoMaintenanceStepSettlesAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    services.AddSingleton(_connection());
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IIdentityUnresolvedSettlement>()).IsTypeOf<PostgresIdentityUnresolvedSettlement>();
  }

  /// <summary>
  /// The settlement a host builds from its services stamps settled rows with the host's clock when one is registered, and
  /// needs no logger: a host that registers no logging still settles.
  /// </summary>
  [Test]
  public async Task FromServices_StampsWithTheHostsClock_AndSettlesWithoutALoggerAsync() {
    var retired = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await _rowAsync(retired, stream, "identity_unresolved");
    await using var services = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton<TimeProvider>(new FakeTimeProvider(_now))
      .BuildServiceProvider();

    var result = await PostgresIdentityUnresolvedSettlement.FromServices(services).SettleAsync(new IdentityUnresolvedSettlementRequest {
      OriginServiceId = retired,
      Reason = "the service was retired",
      RequestedBy = "operator-a",
    });

    await Assert.That(result.Settled).IsEqualTo(1);
    await Assert.That(await _ledgerAsync(stream))
      .IsEqualTo("operator-settled|2026-12-12 15:00|operator-a: the service was retired|t")
      .Because("the row is stamped with the host's clock, not the machine's");
  }

  /// <summary>A host that registers no clock still settles: the settlement falls back to the system clock.</summary>
  [Test]
  public async Task FromServices_WithNoClockRegistered_SettlesOnTheSystemClockAsync() {
    var retired = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await _rowAsync(retired, stream, "identity_unresolved");
    await using var services = new ServiceCollection().AddLogging().AddSingleton(_connection()).BuildServiceProvider();

    var result = await PostgresIdentityUnresolvedSettlement.FromServices(services).SettleAsync(new IdentityUnresolvedSettlementRequest {
      OriginServiceId = retired,
      Reason = "the service was retired",
      RequestedBy = "operator-a",
    });

    await Assert.That(result.Settled).IsEqualTo(1);
    await Assert.That(await _ledgerAsync(stream)).StartsWith("operator-settled|")
      .Because("the row is settled whether or not the host registers a clock");
  }

  // ===== helpers =====

  private PostgresIdentityUnresolvedSettlement _settlement(ILogger logger) =>
    new(_connection(), new FakeTimeProvider(_now), logger);

  private PostgresArchiveConnection _connection() =>
    new(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public");

  private Task _rowAsync(Guid origin, Guid stream, string reason) => _execAsync("""
    INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
      last_reported_at, repair_attempts, last_touched, first_seen_at, is_deficit, deficit_events, given_up_rearms,
      window_from, window_until, unhealable_at, lost_at, lost_reason)
    VALUES (@o, '', @t, @s, 1, 2, 3, 4, NOW(), 0, NOW(), NOW(), false, 0, 0, 20, 30, NOW(), TIMESTAMPTZ '2026-06-01Z', @r)
    """, ("o", origin), ("t", TYPE), ("s", stream), ("r", reason));

  private Task<string> _ledgerAsync(Guid stream) => _textAsync("""
    SELECT concat_ws('|', lost_reason, to_char(lost_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI'), lost_note, unhealable_at IS NOT NULL)
    FROM wh_integrity_ledger WHERE stream_id = @s
    """, ("s", stream));

  private async Task _execAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private async Task<string> _textAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
  }

  private sealed class ListLogger : ILogger {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
  }
}
