// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2666: a stream the "cut waits for seal" gate holds must not keep the end-of-life step from the streams behind it.
/// The step picks idle streams oldest first, a batch per run; a held stream used to be deferred for the base backoff,
/// read back as "not sealed, so done" on its retry, cleared, and picked first again, so held streams filled every batch
/// for good. Now each refusal is counted on the held stream's row (<c>wh_integrity_cuts_awaiting_seal.refusals</c>,
/// migration 795) and the stream backs off by its own refusals in a row; the row also names the origin whose seal holds
/// it and the highest position it waits on, so a seal that advances past that position makes the stream due at once.
/// </summary>
/// <docs>resilience/stream-integrity#a-held-stream-backs-off</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/795_AStreamTheSealHoldsBacksOff.sql</code-under-test>
/// <code-under-test>src/Whizbang.Core/Lifecycle/StreamDispositionStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class HeldStreamBackoffSqlTests : EFCoreTestBase {
  private const string TYPE = "Whizbang.Tests.HeldBackoffEvent, Whizbang.Tests";
  private const int BACKOFF_SECONDS = 300;
  private static readonly DateTimeOffset _t0 = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task Record_CountsEachRefusalInARow_NamesTheOriginWhoseSealHoldsIt_AndForgetsOnAnyOtherAnswerAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    await _receiveAsync(conn, origin, stream, [1, 2]);
    await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), [3, 4, 5, 6]);
    await _sealAsync(conn, width: 2);
    await _auditAsync(conn, origin, sealedThrough: 0);
    var coordinator = _coordinator();

    var first = await coordinator.RecordCutAwaitingSealAsync(stream, "archive", null, _t0);
    var second = await coordinator.RecordCutAwaitingSealAsync(stream, "archive", null, _t0.AddMinutes(5));
    var row = await _heldRowAsync(conn, stream);
    var forgotten = await coordinator.RecordCutAwaitingSealAsync(stream, null, null, _t0.AddMinutes(10));

    await Assert.That(first).IsEqualTo(1);
    await Assert.That(second).IsEqualTo(2).Because("the step backs the stream off by its refusals in a row");
    await Assert.That(row).IsEqualTo(((Guid?)origin, (long?)2L, _t0))
      .Because("the origin whose seal holds it, the highest of its positions the seal must pass, and when it was first held");
    await Assert.That(forgotten).IsEqualTo(0);
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_integrity_cuts_awaiting_seal WHERE stream_id = @s", ("s", stream)))
      .IsEqualTo(0L).Because("any other answer forgets the stream, so a later hold starts counting again");
  }

  [Test]
  public async Task Record_OfAPrefix_NamesOnlyThePositionsTheCutWouldRemove_AndALaneHoldNamesNoOriginAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var unaudited = (Guid)TrackedGuid.New();
    var laneHeld = (Guid)TrackedGuid.New();
    await _receiveAsync(conn, origin, stream, [1, 2, 9]);
    await _receiveAsync(conn, unaudited, laneHeld, [1]);
    await _auditAsync(conn, origin, sealedThrough: 0);
    var coordinator = _coordinator();

    _ = await coordinator.RecordCutAwaitingSealAsync(stream, "truncate", 2, _t0);
    _ = await coordinator.RecordCutAwaitingSealAsync(laneHeld, "archive", null, _t0);

    await Assert.That(await _heldRowAsync(conn, stream)).IsEqualTo(((Guid?)origin, (long?)2L, _t0))
      .Because("position 9 stays hot, so the seal need only pass position 2");
    await Assert.That(await _heldRowAsync(conn, laneHeld)).IsEqualTo(((Guid?)null, (long?)null, _t0))
      .Because("nothing audits that origin, so its seal holds nothing; the lane's open epoch held the cut");
  }

  /// <summary>
  /// The acceptance test of #2666: more held streams than a batch, oldest first, and archivable streams behind them. The
  /// archivable ones are archived within a bounded number of runs, and the held ones stay hot.
  /// </summary>
  [Test]
  public async Task Step_MoreHeldStreamsThanABatch_StillReachesTheArchivableStreamsBehindThem_WithinBoundedRunsAsync() {
    await using var conn = await _openAsync();
    var audited = (Guid)TrackedGuid.New();
    var unaudited = (Guid)TrackedGuid.New();
    var held = new List<Guid>();
    for (var i = 0; i < 3; i++) {
      var stream = (Guid)TrackedGuid.New();
      await _receiveAsync(conn, audited, stream, [(2 * i) + 1, (2 * i) + 2]);
      held.Add(stream);
    }
    var archivable = new List<Guid> { (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New() };
    await _receiveAsync(conn, unaudited, archivable[0], [1, 2]);
    await _receiveAsync(conn, unaudited, archivable[1], [3, 4]);
    var fresh = (Guid)TrackedGuid.New();
    await _receiveAsync(conn, unaudited, fresh, [5, 6, 7, 8, 9, 10]);
    await _receiveAsync(conn, audited, (Guid)TrackedGuid.New(), [7, 8, 9, 10]);
    await _sealAsync(conn, width: 2);
    await _auditAsync(conn, audited, sealedThrough: 0);
    for (var i = 0; i < held.Count; i++) {
      await _idleSinceAsync(conn, held[i], _t0.AddDays(-30 + i));
    }
    await _idleSinceAsync(conn, archivable[0], _t0.AddDays(-20));
    await _idleSinceAsync(conn, archivable[1], _t0.AddDays(-19));
    await _executeAsync(conn, "UPDATE wh_stream_lifecycle SET last_appended_bucket = @b, first_appended_at = LEAST(first_appended_at, @b) WHERE stream_id <> ALL(@ids)",
      ("b", _t0), ("ids", held.Concat(archivable).ToArray()));
    var clock = new FakeTimeProvider(_t0);
    var services = _services(await _typeAsync(conn, held[0]), batch: 2);
    var step = new StreamDispositionStep(clock, NullLogger<StreamDispositionStep>.Instance);

    var runs = 0;
    while (runs < 8 && await _activeAsync(conn, archivable) > 0) {
      await step.RunAsync(services, CancellationToken.None);
      clock.Advance(TimeSpan.FromSeconds(BACKOFF_SECONDS));
      runs++;
    }

    await Assert.That(await _activeAsync(conn, archivable)).IsEqualTo(0L)
      .Because("three held streams and a batch of two: before #2666 the two oldest held streams filled every run");
    await Assert.That(runs).IsLessThanOrEqualTo(5);
    await Assert.That(await _activeAsync(conn, held)).IsEqualTo((long)held.Count).Because("the gate still holds them");
    await Assert.That(await _scalarAsync(conn,
        "SELECT COALESCE(MAX(refusals), 0) FROM wh_integrity_cuts_awaiting_seal WHERE stream_id = ANY(@ids)", ("ids", held.ToArray())))
      .IsGreaterThan(1L).Because("a stream held again backs off further each time");
  }

  [Test]
  public async Task AdvancingTheSeal_PastAHeldStream_MakesItDueAtOnce_AndTheNextRunArchivesIt_AndLeavesOneStillHeldAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var released = (Guid)TrackedGuid.New();
    var stillHeld = (Guid)TrackedGuid.New();
    await _receiveAsync(conn, origin, released, [1, 2]);
    await _receiveAsync(conn, origin, stillHeld, [5, 6]);
    await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), [7, 8, 9, 10]);
    await _sealAsync(conn, width: 2);
    await _auditAsync(conn, origin, sealedThrough: 0);
    await _idleSinceAsync(conn, released, _t0.AddDays(-30));
    await _idleSinceAsync(conn, stillHeld, _t0.AddDays(-29));
    await _executeAsync(conn, "UPDATE wh_stream_lifecycle SET last_appended_bucket = @b, first_appended_at = LEAST(first_appended_at, @b) WHERE stream_id <> ALL(@ids)",
      ("b", _t0), ("ids", new[] { released, stillHeld }));
    var clock = new FakeTimeProvider(_t0);
    var services = _services(await _typeAsync(conn, released), batch: 10);
    var step = new StreamDispositionStep(clock, NullLogger<StreamDispositionStep>.Instance);
    await step.RunAsync(services, CancellationToken.None);
    var heldDue = await _dueAsync(conn, stillHeld);

    await _coordinator().AdvanceIntegritySealAsync(origin, 3);
    clock.Advance(TimeSpan.FromSeconds(1));
    await step.RunAsync(services, CancellationToken.None);

    await Assert.That(await _stateAsync(conn, released)).IsEqualTo("Archived")
      .Because("the seal passed every position it waited on, so it was retried at once, not after its backoff");
    await Assert.That(await _stateAsync(conn, stillHeld)).IsEqualTo("Active");
    await Assert.That(await _dueAsync(conn, stillHeld)).IsEqualTo(heldDue)
      .Because("the seal has not passed positions 5 and 6, so that stream keeps its backoff");
    await Assert.That(heldDue).IsEqualTo((DateTimeOffset?)_t0.AddSeconds(BACKOFF_SECONDS));
  }

  // ===== helpers =====

  private IWorkCoordinator _coordinator() =>
    new EFCoreWorkCoordinator<WorkCoordinationDbContext>(new WorkCoordinationDbContext(DbContextOptions),
      Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  private ServiceProvider _services(string streamType, int batch) {
    var lifecycle = new StreamLifecycleOptions { Enabled = true, SweepBatchSize = batch };
    lifecycle.Types[streamType] = new StreamTypeLifecycleOptions { IdleTtl = TimeSpan.FromDays(1) };
    var connection = new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null);
    return new ServiceCollection()
      .AddSingleton<IStreamDispositionLedger>(new PostgresStreamDispositionLedger(connection))
      .AddSingleton<IArchiveStore>(new PostgresTableArchiveStore(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync))
      .AddSingleton(_coordinator())
      .AddSingleton(Options.Create(lifecycle))
      .AddSingleton(Options.Create(new MaintenanceWorkerOptions { DestructionRetryBackoffSeconds = BACKOFF_SECONDS }))
      .BuildServiceProvider();
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  // A seal at sealedThrough for an origin this service audits: a known origin with a request address, and the gate on.
  private static async Task _auditAsync(NpgsqlConnection conn, Guid origin, long sealedThrough) {
    await _executeAsync(conn,
      "INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES (@o, @t, NOW())",
      ("o", origin), ("t", sealedThrough));
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES (@o, 'origin-svc', 'origin.requests', NOW())
      """, ("o", origin));
    await _setAsync(conn, "integrity_cut_waits_for_seal", "true", "boolean");
  }

  private static Task _idleSinceAsync(NpgsqlConnection conn, Guid stream, DateTimeOffset bucket) =>
    _executeAsync(conn, "UPDATE wh_stream_lifecycle SET last_appended_bucket = @b, first_appended_at = LEAST(first_appended_at, @b) WHERE stream_id = @s", ("b", bucket), ("s", stream));

  private static async Task<string> _typeAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT stream_type FROM wh_stream_lifecycle WHERE stream_id = @s";
    cmd.Parameters.AddWithValue("s", stream);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<string> _stateAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT state FROM wh_stream_lifecycle WHERE stream_id = @s";
    cmd.Parameters.AddWithValue("s", stream);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<DateTimeOffset?> _dueAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT disposition_due_at FROM wh_stream_lifecycle WHERE stream_id = @s";
    cmd.Parameters.AddWithValue("s", stream);
    return await cmd.ExecuteScalarAsync() is DateTime due ? new DateTimeOffset(DateTime.SpecifyKind(due, DateTimeKind.Utc)) : null;
  }

  private static Task<long> _activeAsync(NpgsqlConnection conn, IEnumerable<Guid> streams) =>
    _scalarAsync(conn, "SELECT COUNT(*) FROM wh_stream_lifecycle WHERE stream_id = ANY(@ids) AND state = 'Active'",
      ("ids", streams.ToArray()));

  private static async Task<(Guid? Origin, long? HeldThrough, DateTimeOffset Since)> _heldRowAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT origin_service_id, held_through, since FROM wh_integrity_cuts_awaiting_seal WHERE stream_id = @s";
    cmd.Parameters.AddWithValue("s", stream);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      throw new InvalidOperationException($"stream {stream} is not recorded as held");
    }
    return (await reader.IsDBNullAsync(0) ? null : reader.GetGuid(0),
      await reader.IsDBNullAsync(1) ? null : reader.GetInt64(1),
      reader.GetFieldValue<DateTimeOffset>(2));
  }

  /// <summary>Stores events received from an origin through the inbox, each at the given origin position.</summary>
  private static async Task _receiveAsync(NpgsqlConnection conn, Guid origin, Guid stream, long[] sequences) {
    Guid[] ids = [.. Enumerable.Range(0, sequences.Length).Select(_ => (Guid)TrackedGuid.New()).Order()];
    var instance = (Guid)TrackedGuid.New();
    for (var i = 0; i < ids.Length; i++) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = """
        SELECT * FROM store_inbox_messages(
          jsonb_build_array(jsonb_build_object(
            'MessageId', @id::text, 'HandlerName', 'HeldHandler', 'MessageType', @type::text,
            'Envelope', jsonb_build_object('MessageId', @id::text, 'Payload', '{}'::jsonb, 'Hops', '[]'::jsonb),
            'EnvelopeType', 'env', 'StreamId', @sid::text, 'IsEvent', true, 'Flags', 0,
            'Metadata', '{}'::jsonb, 'SourceServiceId', @o::text, 'SourceCommitSequence', @seq)),
          @inst, NOW() + INTERVAL '5 minutes', NOW(), 100)
        """;
      cmd.Parameters.AddWithValue("id", ids[i]);
      cmd.Parameters.AddWithValue("type", TYPE);
      cmd.Parameters.AddWithValue("sid", stream);
      cmd.Parameters.AddWithValue("o", origin);
      cmd.Parameters.Add(new NpgsqlParameter("seq", NpgsqlDbType.Bigint) { Value = sequences[i] });
      cmd.Parameters.AddWithValue("inst", (Guid)TrackedGuid.New());
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        // Drained.
      }
    }
    await _executeAsync(conn,
      "UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@ids)",
      ("inst", instance), ("ids", ids));
    await _executeAsync(conn, "SELECT _emit_event_store_chain_for_inbox(@inst, NOW() + INTERVAL '5 minutes', NOW() - INTERVAL '1 hour', 10)",
      ("inst", instance));
    await _executeAsync(conn, "DELETE FROM wh_inbox_state WHERE message_id = ANY(@ids)", ("ids", ids));
    await _executeAsync(conn, "DELETE FROM wh_inbox WHERE message_id = ANY(@ids)", ("ids", ids));
    await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    await _executeAsync(conn, "UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 hour' WHERE event_id = ANY(@ids)", ("ids", ids));
    var stored = await _scalarAsync(conn,
      "SELECT COUNT(*) FROM wh_event_store WHERE event_id = ANY(@ids) AND origin_service_id = @o AND origin_commit_sequence IS NOT NULL",
      ("ids", ids), ("o", origin));
    var ledgered = await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_stream_lifecycle WHERE stream_id = @s", ("s", stream));
    if (stored != ids.Length || ledgered != 1) {
      throw new InvalidOperationException($"the setup stored {stored} of {ids.Length} positioned received events and {ledgered} ledger rows");
    }
  }

  private static async Task _sealAsync(NpgsqlConnection conn, int width) {
    await _setAsync(conn, "integrity_epoch_width", width.ToString(CultureInfo.InvariantCulture), "integer");
    await _executeAsync(conn, "UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours'");
    await _executeAsync(conn, "SELECT close_digest_epochs(NOW(), 0, 1000)");
  }

  private static Task _setAsync(NpgsqlConnection conn, string key, string value, string type) =>
    _executeAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES (@k, @v, @t, 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, ("k", key), ("v", value), ("t", type));

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      // Drained: run for its effect, every row read so a failure surfaces.
    }
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }
}
