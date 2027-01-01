// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2722: a receiver that archived a stream it received can still settle a repair of it. The archive keeps the stream's
/// digest (carried) but not its events, so a fold of a window over the stored events reads short for good, the origin
/// answers the repair, and the archived stream refuses every redelivered event. The refusal is settled on receipt with its
/// reason instead of dead-lettered, the answer is recorded, and a row whose stored whole-stream digest equals the origin
/// digest it recorded is healed, window or not.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/855_ARepairAnArchivedStreamRefusesIsAnswered.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#an-archived-stream-is-healed-by-its-stored-digest</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityArchivedStreamRepairSqlTests : EFCoreTestBase {
  private const string EVENT_TYPE = "Probe.Archive.Deposited, Probe.Archive";
  private const string CLOSED = "whizbang.stream_integrity.ledger_buckets_closed";
  private static readonly DateTimeOffset _t0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
  private readonly List<WorkCoordinationDbContext> _contexts = [];

  // ===== the receiver side of the repair =====

  [Test]
  public async Task ARepairOfAStreamArchivedHere_IsNotDeadLettered_AndHealsTheWindowedRowWhoseStoredDigestMatchesAsync() {
    var (coordinator, metrics, conn) = await _arrangeAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var received = _received(origin, stream, originSequence: 150);
    await _receiveAsync(coordinator, conn, received);
    var type = await _textAsync(conn, "SELECT normalize_event_type(@t)", ("t", EVENT_TYPE));
    var (lo, hi) = await _storedDigestAsync(conn, origin, stream);
    await _completeAsync(conn, received.MessageId);
    await _archiveWholeAsync(stream);
    // A closed window reads the stream short (its events are archived), so the comparison recorded a deficit there.
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAsync(coordinator, key, lo, hi);
    // #2861: the comparison stamps its window with its digest of it, which the stored-digest heal compares (978).
    await ((IWorkCoordinator)coordinator).IntegrityStampRepairWindowDigestsAsync(
      origin, [new IntegrityReportObservation(key, lo, hi, 0, 0, IsDeficit: true, DeficitEvents: 1)], 100, 200);

    // The origin answers the repair with the event the archive holds.
    var child = _received(origin, stream, originSequence: 150) with { MessageId = received.MessageId, RestoreIfMissing = true };
    await _receiveAsync(coordinator, conn, child);
    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(origin, [child.MessageId], [150L],
      new RedeliveryAnswerWindow(100, 200), _t0.AddMinutes(5));

    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_dead_letters WHERE source_id = @id", ("id", child.MessageId)))
      .IsEqualTo(0L).Because("the archived stream's refusal answers the repair; it is nothing for an operator to review");
    await Assert.That(answer!.Healed).IsEquivalentTo([key])
      .Because("the stored digest of the whole stream equals the origin's digest of the window: nothing in it is missing");
    await Assert.That(await _rowExistsAsync(conn, origin, stream)).IsFalse();
    await Assert.That(_how(metrics, CLOSED, "healed")).IsEqualTo(1L);
  }

  [Test]
  public async Task ARepairOfAStreamArchivedHere_WhoseStoredDigestDiffers_IsAnswered_NotHealedNorMarkedAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var received = _received(origin, stream, originSequence: 150);
    await _receiveAsync(coordinator, conn, received);
    var type = await _textAsync(conn, "SELECT normalize_event_type(@t)", ("t", EVENT_TYPE));
    await _archiveWholeAsync(stream);
    // The origin holds one more event of the stream than this service ever received.
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAsync(coordinator, key, 0x5151, 0x6161);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [key], 100, 200);

    var child = _received(origin, stream, originSequence: 160) with { RestoreIfMissing = true };
    await _receiveAsync(coordinator, conn, child);
    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(origin, [child.MessageId], [160L],
      new RedeliveryAnswerWindow(100, 200), _t0.AddMinutes(5));

    await Assert.That(answer!.Healed).IsEmpty().Because("the stored digest still disagrees with the origin");
    await Assert.That(answer.MarkedUnchanged).IsEmpty();
    await Assert.That(answer.MarkedRefusedTruncated).IsEmpty();
    await Assert.That(await _countAsync(conn,
        "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = @s AND answered_at IS NOT NULL AND unhealable_at IS NULL",
        ("s", stream)))
      .IsEqualTo(1L).Because("the answer is recorded, so the row is re-checked first; it is not marked as one repair cannot change");
  }

  [Test]
  public async Task ARepairOfHistoryAStreamArchivedHereNeverHad_WaitsForTheRestore_AndTheRowIsAnswered_NotHealedNorMarkedAsync() {
    // #2993: the repair waits for the stream's restore and is stored after it. Until then nothing it brings is stored, so the
    // answer heals nothing and marks nothing the repair cannot change: the row stays open for the audit that finds it whole.
    var (coordinator, _, conn) = await _arrangeAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    await _receiveAsync(coordinator, conn, _received(origin, stream, originSequence: 150));
    var type = await _textAsync(conn, "SELECT normalize_event_type(@t)", ("t", EVENT_TYPE));
    await _archiveWholeAsync(stream);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAsync(coordinator, key, 0x5151, 0x6161);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [key], 100, 200);

    var child = _received(origin, stream, originSequence: 160) with { RestoreIfMissing = true };
    await _receiveAsync(coordinator, conn, child);
    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(origin, [child.MessageId], [160L],
      new RedeliveryAnswerWindow(100, 200), _t0.AddMinutes(5));

    await Assert.That(await _countAsync(conn,
        "SELECT count(*) FROM wh_dead_letters WHERE source_id = @id AND failure_reason = 27", ("id", child.MessageId)))
      .IsEqualTo(1L).Because("the repair waits for the stream's restore");
    await Assert.That(await _countAsync(conn,
        "SELECT count(*) FROM wh_archive_restore_requests WHERE stream_id = @s AND state = 'Pending'", ("s", stream)))
      .IsEqualTo(1L);
    await Assert.That(answer!.Healed).IsEmpty().Because("nothing the repair brings is stored yet");
    await Assert.That(answer.MarkedUnchanged).IsEmpty();
    await Assert.That(answer.MarkedRefusedTruncated).IsEmpty();
    await Assert.That(await _countAsync(conn,
        "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = @s AND unhealable_at IS NULL", ("s", stream)))
      .IsEqualTo(1L);
  }

  // ===== the stored whole-stream digest, read for a re-check =====

  [Test]
  public async Task StoredDigestsMatch_AnswersPerBucket_ByTheStoredWholeStreamDigestAsync() {
    var (coordinator, _, conn) = await _arrangeAsync();
    var origin = (Guid)TrackedGuid.New();
    Guid matching = TrackedGuid.New(), differing = TrackedGuid.New(), absent = TrackedGuid.New(), unscoped = TrackedGuid.New();
    await _storedDigestRowAsync(conn, origin, "tenant-a", "Contracts.TypeX", matching, 7, 9);
    await _storedDigestRowAsync(conn, origin, "tenant-a", "Contracts.TypeX", differing, 7, 9);
    await _storedDigestRowAsync(conn, origin, "", "Contracts.TypeX", unscoped, 3, 4);

    var flags = await ((IWorkCoordinator)coordinator).IntegrityStoredDigestsMatchAsync(origin, [
      _digest(matching, 7, 9), _digest(differing, 7, 8), _digest(absent, 7, 9), _digest(matching, 0, 0),
      _digest(unscoped, 3, 4) with { TenantScope = null }, _digest(Guid.Empty, 7, 9),
    ]);

    await Assert.That(flags).IsEquivalentTo([true, false, false, false, true, false], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("equal digests match, an unscoped stream as the empty scope; a different, an absent and an empty origin "
             + "digest prove nothing, and a type lane is no stream bucket");
  }

  [Test]
  public async Task StoredDigestsMatch_WithNoBuckets_AnswersNoneWithoutAskingAsync() {
    var (coordinator, _, _) = await _arrangeAsync();

    var flags = await ((IWorkCoordinator)coordinator).IntegrityStoredDigestsMatchAsync(TrackedGuid.New(), []);

    await Assert.That(flags).IsEmpty();
  }

  // ===== helpers =====

  private static StreamDigest _digest(Guid stream, long lo, long hi) => new() {
    TenantScope = "tenant-a",
    EventType = "Contracts.TypeX",
    StreamId = stream,
    DigestLo = lo,
    DigestHi = hi,
    EventCount = 1,
  };

  private async Task<(EFCoreWorkCoordinator<WorkCoordinationDbContext> Coordinator, StreamIntegrityMetrics Metrics, NpgsqlConnection Conn)>
      _arrangeAsync() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    var whizbangMetrics = new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
    var metrics = new StreamIntegrityMetrics(whizbangMetrics);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions(),
      metrics: new WorkCoordinatorMetrics(whizbangMetrics, metrics));
    var conn = (NpgsqlConnection)ctx.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) {
      await conn.OpenAsync();
    }
    return (coordinator, metrics, conn);
  }

  [After(Test)]
  public async Task DisposeAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private async Task _archiveWholeAsync(Guid stream) {
    var store = new PostgresTableArchiveStore(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync);
    var result = await store.WriteAsync(ArchiveBatch.WholeStream(stream));
    await Assert.That(result.Status).IsEqualTo(ArchiveStatus.ARCHIVED);
  }

  private static InboxMessage _received(Guid origin, Guid streamId, long originSequence) {
    var messageId = (Guid)TrackedGuid.New();
    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonSerializer.SerializeToElement(new { probe = true }),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
    return new InboxMessage {
      MessageId = messageId,
      HandlerName = "ProbeHandler",
      Envelope = envelope,
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
      MessageType = EVENT_TYPE,
      StreamId = streamId,
      IsEvent = true,
      SourceServiceId = origin,
      SourceCommitSequence = originSequence,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
    };
  }

  // Stores the rows in the inbox, leases them to one instance and runs the claim's emit chain over them.
  private static async Task _receiveAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, NpgsqlConnection conn, params InboxMessage[] rows) {
    await coordinator.StoreInboxMessagesAsync(rows, partitionCount: 100);
    var instanceId = (Guid)TrackedGuid.New();
    Guid[] ids = [.. rows.Select(r => r.MessageId)];
    await _executeAsync(conn,
      "UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@ids)",
      ("inst", instanceId), ("ids", ids));
    await _executeAsync(conn, "SELECT _emit_event_store_chain_for_inbox(@inst, NOW() + INTERVAL '5 minutes', NOW(), 4)",
      ("inst", instanceId));
  }

  // The inbox completion removes a processed row; only deduplication remembers it afterwards.
  private static async Task _completeAsync(NpgsqlConnection conn, Guid messageId) {
    await _executeAsync(conn, "DELETE FROM wh_inbox_state WHERE message_id = @id", ("id", messageId));
    await _executeAsync(conn, "DELETE FROM wh_inbox WHERE message_id = @id", ("id", messageId));
  }

  private static async Task<(long Lo, long Hi)> _storedDigestAsync(NpgsqlConnection conn, Guid origin, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT digest_lo, digest_hi FROM wh_stream_digests WHERE origin_service_id = @o AND stream_id = @s";
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("s", stream);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      throw new InvalidOperationException("the received event was not folded into a stored digest");
    }
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static Task _storedDigestRowAsync(NpgsqlConnection conn, Guid origin, string tenant, string type, Guid stream, long lo, long hi) =>
    _executeAsync(conn, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count)
      VALUES (@o, @t, @ty, @s, @lo, @hi, 1)
      """, ("o", origin), ("t", tenant), ("ty", type), ("s", stream), ("lo", lo), ("hi", hi));

  private static async Task _reportAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key, long lo, long hi) =>
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(
      key.OriginServiceId, [new IntegrityReportObservation(key, lo, hi, 0, 0, IsDeficit: true, DeficitEvents: 1)],
      _t0, TimeSpan.FromMinutes(60))
      ?? throw new InvalidOperationException("the report batch failed");

  private static async Task<bool> _rowExistsAsync(NpgsqlConnection conn, Guid origin, Guid stream) =>
    await _countAsync(conn, "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = @o AND stream_id = @s",
      ("o", origin), ("s", stream)) > 0;

  private static long _how(StreamIntegrityMetrics metrics, string instrument, string how) {
    long total = 0;
    using var listener = new MeterListener {
      InstrumentPublished = (i, l) => {
        if (i.Meter == metrics.LedgerBucketsOpened.Meter && i.Name == instrument) {
          l.EnableMeasurementEvents(i);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      foreach (var tag in tags) {
        if (tag.Key == "how" && Equals(tag.Value, how)) {
          total += value;
        }
      }
    });
    listener.Start();
    listener.RecordObservableInstruments();
    return total;
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task<string> _textAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (string)(await cmd.ExecuteScalarAsync())!;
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
