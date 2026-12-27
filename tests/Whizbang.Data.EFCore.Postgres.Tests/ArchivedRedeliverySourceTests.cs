// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Data.Dapper.Postgres.Tests;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2970 against a real store: <see cref="PostgresArchivedRedeliverySource"/> selects the positions of the archived events
/// this service wrote through an index range per named event, stream or type, and reads their bodies from the archive
/// table and from the archive's objects (<see cref="PostgresObjectArchiveStore"/> over an in-memory object store), reading
/// only the objects that hold them, each once, within the answer's budget, and reporting every object it could not read.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresArchivedRedeliverySource.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresObjectArchiveStore.Redelivery.cs</code-under-test>
/// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
[Category("Integration")]
[Category("Shard3")]
public partial class ArchivedRedeliverySourceTests : EFCoreTestBase {
  private const string TYPE = "Whizbang.Tests.LedgerEntry";
  private const string AUTHOR = "ledger-svc";

  // ── the archive table ─────────────────────────────────────────────────────────────────

  [Test]
  public async Task Select_AStreamArchivedToTheTable_ByItsType_ReturnsItsPositionsInCommitOrder_WithinTheWindowAsync() {
    var (stream, ids) = await _seedAsync(4);
    var seq = await _sequencesAsync(stream);
    await _archiveToTableAsync(stream);

    var selection = await _source().SelectAsync(_selection(types: [TYPE]) with {
      FromCommitSequence = seq[ids[0]],
      ToCommitSequence = seq[ids[2]],
    });

    await Assert.That(selection.Positions.Select(p => p.EventId)).IsEquivalentTo([ids[1], ids[2]])
      .Because("the window is exclusive below and inclusive above, in commit order");
    await Assert.That(selection.Positions.Select(p => p.Version)).IsEquivalentTo([(long?)2, 3])
      .Because("an archive table row says its stream version");
    await Assert.That(selection.Positions.All(p => p.ObjectFirstVersion is null && p.StreamId == stream)).IsTrue();
    await Assert.That(string.Join(',', selection.Positions.Select(p => p.EventId))).IsEqualTo(string.Join(',', ids[1], ids[2]))
      .Because("in commit order");
    await Assert.That(selection.Positions[0].CommitSequence).IsEqualTo(seq[ids[1]]);
  }

  [Test]
  public async Task Select_ByStream_AndByEvent_AndUnderItsBound_ReadsThroughTheirOwnKeysAsync() {
    var (stream, ids) = await _seedAsync(3);
    var (other, _) = await _seedAsync(1);
    await _archiveToTableAsync(stream);
    await _archiveToTableAsync(other);

    var byStream = await _source().SelectAsync(_selection(streams: [stream]));
    var byEvent = await _source().SelectAsync(_selection(eventIds: [ids[2]]));
    var bounded = await _source().SelectAsync(_selection(types: [TYPE]) with { MaxEvents = 2 });

    await Assert.That(byStream.Positions.Select(p => p.EventId)).IsEquivalentTo(ids);
    await Assert.That(byEvent.Positions.Select(p => p.EventId)).IsEquivalentTo([ids[2]]);
    await Assert.That(bounded.Positions.Select(p => p.EventId)).IsEquivalentTo([ids[0], ids[1]])
      .Because("a selection never returns more than its bound, the earliest first");
  }

  [Test]
  public async Task Select_WithoutAnAuthor_OrWithNothingToBoundIt_OrWithNoRoom_SelectsNothingAsync() {
    var (stream, _) = await _seedAsync(2);
    await _archiveToTableAsync(stream);

    var unauthored = await _source().SelectAsync(_selection(types: [TYPE]) with { AuthoredBy = null });
    var unbounded = await _source().SelectAsync(_selection());
    var noRoom = await _source().SelectAsync(_selection(types: [TYPE]) with { MaxEvents = 0 });

    await Assert.That(unauthored.Positions).IsEmpty().Because("only events this service wrote are read through (#2032)");
    await Assert.That(unbounded.Positions).IsEmpty().Because("a request naming no event, stream or type has no index to bound it");
    await Assert.That(noRoom.Positions).IsEmpty();
    await Assert.That(async () => await _source().ReadAsync([], _selection() with { AuthoredBy = " " }, new ArchivedRedeliveryBudget(1, 1)))
      .Throws<ArgumentException>().Because("a read never serves events without knowing whose they must be");
  }

  [Test]
  public async Task Select_NamesTheStreamsThatAlsoHoldLiveEventsOfTheSelectionAsync() {
    var (cut, cutIds) = await _seedAsync(4);
    var (whole, _) = await _seedAsync(2);
    var cutAt = await _sequencesAsync(cut);
    await _executeAsync("SELECT * FROM wh_archive_stream(@s, 2, 'test://prefix')", ("s", cut));
    await _archiveToTableAsync(whole);

    var byStream = await _source().SelectAsync(_selection(streams: [cut, whole]));
    var byType = await _source().SelectAsync(_selection(types: [TYPE]));
    var belowTheTail = await _source().SelectAsync(_selection(streams: [cut]) with { ToCommitSequence = cutAt[cutIds[1]] });
    var named = await _source().SelectAsync(_selection(streams: [cut], eventIds: [cutIds[0]]));
    var windowed = await _source().SelectAsync(_selection(types: [TYPE]) with { OrderByCommitSequence = true });
    var nothing = await _source().SelectAsync(_selection(streams: [Guid.CreateVersion7()]));

    await Assert.That(byStream.StreamsWithLiveEvents).IsEquivalentTo([cut])
      .Because("its prefix is archived and its tail is live, so its archived part is not the whole of it; the other is archived whole");
    await Assert.That(byType.StreamsWithLiveEvents).IsEquivalentTo([cut]);
    await Assert.That(belowTheTail.StreamsWithLiveEvents).IsEmpty().Because("the live tail lies past what the request asked for");
    await Assert.That(named.StreamsWithLiveEvents).IsEmpty().Because("the request named one event, and it is archived");
    await Assert.That(windowed.StreamsWithLiveEvents).IsEmpty()
      .Because("a window merges the live and archived events into one page, so there is nothing to ask");
    await Assert.That(nothing.StreamsWithLiveEvents).IsEmpty();
  }

  [Test]
  public async Task Select_AReceivedEvent_AndAnotherTenantsEvent_AreNotSelectedAsync() {
    var (stream, ids) = await _seedAsync(3);
    await _archiveToTableAsync(stream);
    await _executeAsync("UPDATE wh_event_archive SET origin_service_id = @o WHERE event_id = @id",
      ("o", Guid.CreateVersion7()), ("id", ids[0]));

    var mine = await _source().SelectAsync(_selection(types: [TYPE]) with { TenantScope = "tenant-1" });
    var theirs = await _source().SelectAsync(_selection(types: [TYPE]) with { TenantScope = "tenant-2" });

    await Assert.That(mine.Positions.Select(p => p.EventId)).IsEquivalentTo([ids[1], ids[2]])
      .Because("an event received from another service is refused by every receiver, so it is never read through");
    await Assert.That(theirs.Positions).IsEmpty();
  }

  [Test]
  public async Task Read_ArchiveTableRows_ShipsThemAsStored_LeavingOutAtMostOnce_AnotherServicesFirstHop_AndNoBodyAsync() {
    var (stream, ids) = await _seedAsync(6);
    var seq = await _sequencesAsync(stream);
    await _archiveToTableAsync(stream);
    await _executeAsync("UPDATE wh_event_archive SET metadata = NULL, scope = NULL WHERE event_id = @id", ("id", ids[5]));
    await _executeAsync($"UPDATE wh_event_archive SET flags = {(int)EventFlags.AtMostOnce} WHERE event_id = @id", ("id", ids[0]));
    await _executeAsync("""
      UPDATE wh_event_archive SET metadata = jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('si', jsonb_build_object('sn', 'other-svc'))))
      WHERE event_id = @id
      """, ("id", ids[1]));
    await _executeAsync("UPDATE wh_event_archive SET event_data = NULL WHERE event_id = @id", ("id", ids[2]));
    await _executeAsync("UPDATE wh_event_archive SET derivation_fingerprint = 77 WHERE event_id = @id", ("id", ids[3]));
    var selection = await _source().SelectAsync(_selection(streams: [stream]));
    var budget = new ArchivedRedeliveryBudget(1, 1);

    var read = await _source().ReadAsync(selection.Positions, _selection(streams: [stream]), budget);

    await Assert.That(read.Events.Select(e => e.EventId)).IsEquivalentTo([ids[3], ids[4], ids[5]])
      .Because("the live selection's rules hold for archived rows too: no at-most-once event, none another service wrote, none without a body");
    await Assert.That(read.Events[2].Metadata).IsNull().Because("a row archived without metadata or scope is shipped as it was stored");
    await Assert.That(read.Events[2].Scope).IsNull();
    var first = read.Events[0];
    await Assert.That(first.Version).IsEqualTo(4L);
    await Assert.That(first.CommitSequence).IsEqualTo(seq[ids[3]]);
    await Assert.That(first.EventType).IsEqualTo(TYPE);
    await Assert.That(first.EventData).Contains("\"OrderId\": 42");
    await Assert.That(first.Scope).Contains("tenant-1");
    await Assert.That(first.DerivationFingerprint).IsEqualTo(77);
    await Assert.That(read.Unreadable).IsEmpty();
    await Assert.That(budget.ObjectsRead).IsEqualTo(0).Because("archive table rows are read with SQL and cost no object");
  }

  [Test]
  public async Task Read_ARowRestoredSinceItWasSelected_IsLiveAgain_AndNotReportedAsync() {
    var (stream, _) = await _seedAsync(2);
    await _archiveToTableAsync(stream);
    var selection = await _source().SelectAsync(_selection(streams: [stream]));
    await _executeAsync("SELECT * FROM wh_restore_archived_stream(@s)", ("s", stream));

    var read = await _source().ReadAsync(selection.Positions, _selection(streams: [stream]), new ArchivedRedeliveryBudget(1, 1));

    await Assert.That(read.Events).IsEmpty();
    await Assert.That(read.Unreadable).IsEmpty();
  }

  [Test]
  public async Task Select_OnceItsIndexesAreBuilt_ReadsEachKeyThroughItsOwnIndexAsync() {
    await using (var connection = new NpgsqlConnection(ConnectionString)) {
      await connection.OpenAsync();
      foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Table is "wh_event_archive" or "wh_archived_event_positions")) {
        await Assert.That(await ConcurrentIndexBuild.EnsureAsync(connection, "public", index, 120)).IsEqualTo(ConcurrentIndexOutcome.Built);
      }
    }
    var source = _source();

    var byType = await _planAsync(source, _selection(types: [TYPE]));
    var byStream = await _planAsync(source, _selection(streams: [Guid.CreateVersion7()]));

    await Assert.That(byType).Contains("idx_event_archive_written_type_commit", StringComparison.Ordinal);
    await Assert.That(byType).Contains("idx_archived_event_positions_type_commit", StringComparison.Ordinal)
      .Because("a type's archived history is read in commit order under the limit, never fetched whole and sorted");
    await Assert.That(byStream).Contains("idx_event_archive_written_stream_commit", StringComparison.Ordinal);
    await Assert.That(byStream).Contains("idx_archived_event_positions_stream_commit", StringComparison.Ordinal);
  }

  [Test]
  public async Task TheSource_RefusesToBeBuiltWithoutADatabaseAsync() {
    await Assert.That(() => new PostgresArchivedRedeliverySource(null!)).Throws<ArgumentNullException>();
  }

  // ── harness ───────────────────────────────────────────────────────────────────────────

  private static RedeliveryRequest _selection(
      IReadOnlyList<string>? types = null, IReadOnlyList<Guid>? streams = null, IReadOnlyList<Guid>? eventIds = null) => new() {
        EventTypes = types,
        StreamIds = streams,
        EventIds = eventIds,
        AuthoredBy = AUTHOR,
        MaxEvents = 100,
      };

  private PostgresArchiveConnection _database() => new(async ct => {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(ct);
    return connection;
  }, Schema: null);

  private PostgresArchivedRedeliverySource _source(PostgresObjectArchiveStore? objects = null) => new(_database(), objects);

  private async Task<string> _planAsync(PostgresArchivedRedeliverySource source, RedeliveryRequest request) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using (var off = new NpgsqlCommand("SET enable_seqscan = off", connection)) {
      await off.ExecuteNonQueryAsync();
    }
    await using var explain = new NpgsqlCommand("EXPLAIN " + source.SelectSql(request), connection);
    PostgresArchivedRedeliverySource.AddFilters(explain, request);
    var lines = new List<string>();
    await using var reader = await explain.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      lines.Add(reader.GetString(0));
    }
    return string.Join("\n", lines);
  }

  // Events written here through the emit chain (versions 1, 2, 3...), tenant-1, their commit positions stamped.
  private async Task<(Guid Stream, Guid[] Ids)> _seedAsync(int count) {
    var stream = Guid.CreateVersion7();
    var ids = Enumerable.Range(0, count).Select(_ => Guid.CreateVersion7()).Order().ToArray();
    foreach (var id in ids) {
      var request = $$"""
        {
          "instance_id": "{{Guid.NewGuid()}}", "service_name": "test", "host_name": "h", "process_id": 1,
          "new_outbox_messages": [{
            "MessageId": "{{id}}", "Destination": "out", "MessageType": "{{TYPE}}", "EnvelopeType": null,
            "Envelope": {"Payload": {"OrderId": 42}, "MessageId": "{{id}}", "Hops": []},
            "Metadata": {"z": 1}, "Scope": {"t": "tenant-1"}, "StreamId": "{{stream}}", "IsEvent": true, "Flags": 0
          }]
        }
        """;
      await _executeAsync("SELECT commit_handler_result(@req::jsonb)", ("req", request));
    }
    await _executeAsync("SELECT stamp_pending_commit_sequences(1000)");
    return (stream, ids);
  }

  private async Task<Dictionary<Guid, long>> _sequencesAsync(Guid stream) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand("SELECT event_id, commit_sequence FROM wh_event_store WHERE stream_id = @s", connection);
    command.Parameters.AddWithValue("s", stream);
    var sequences = new Dictionary<Guid, long>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      sequences[reader.GetGuid(0)] = reader.GetInt64(1);
    }
    return sequences;
  }

  private Task _archiveToTableAsync(Guid stream) =>
    _executeAsync("SELECT * FROM wh_archive_stream(@s, NULL, 'postgres-table:wh_event_archive')", ("s", stream));

  private async Task _executeAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    await command.ExecuteNonQueryAsync();
  }

  private async Task<long> _scalarAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static InMemoryArchiveObjectStore _objects() =>
    new(new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
      new ArchiveObjectStoreSettings { MaxEventsPerChunk = 2 });

  private PostgresObjectArchiveStore _coordinator(InMemoryArchiveObjectStore objects) =>
    new(_database(), objects, logger: null, new FakeTimeProvider(), metrics: null);
}
