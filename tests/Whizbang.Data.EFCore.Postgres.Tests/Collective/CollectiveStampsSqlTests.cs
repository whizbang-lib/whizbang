// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The reads a replay and a snapshot make of a row's stamps (#3028 phase 2), against the schema migration 1352 creates:
/// the row's stamps of stamped applies in stamp order (a stamp whose apply record is gone too, naming no collective), the
/// stamped applies among the collectives asked about, and whether stamping is in force; the highest stamp a snapshot
/// holds; and the hot stream a collective a stamp names is stored on.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveStamps.cs</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard3")]
public class CollectiveStampsSqlTests : EFCoreTestBase {
  private const string MODEL = "Tests.StampModel";

  [Test]
  public async Task Read_ReturnsTheRowsStampsOfStampedApplies_TheStampedAppliesAsked_AndWhetherStampingIsInForceAsync() {
    var (row, other, life) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var (stamped, partial, notAsked) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var model = await _scalarAsync<int>("SELECT wh_collective_model_key(@m)", ("m", MODEL));
    var stampedApply = await _applyAsync(stamped, "H.Apply:M", stamped: true, tenant: "tenant-a");
    var partialApply = await _applyAsync(partial, "H.Apply:M", stamped: false, tenant: "tenant-a");
    _ = await _applyAsync(notAsked, "H.Apply:M", stamped: true, tenant: "tenant-a");
    var anchor = Guid.CreateVersion7();
    await _stampAsync(model, row, life, stampedApply, anchor, 7);
    await _stampAsync(model, row, life, partialApply, anchor, 8);
    await _stampAsync(model, row, life, applyId: 987654, anchor: null, anchorCommitSequence: null);
    await _stampAsync(model, other, life, stampedApply, anchor, 9);

    var read = await CollectiveStamps.ReadAsync(_database(), MODEL, row, afterSeq: null, [stamped, partial], CancellationToken.None);
    var aboveFirst = await CollectiveStamps.ReadAsync(_database(), MODEL, row, read.Stamps[0].Seq, [], CancellationToken.None);
    await _executeAsync("DELETE FROM wh_settings WHERE setting_key = 'collective_stamping'");
    var upgraded = await CollectiveStamps.ReadAsync(_database(), MODEL, rowId: null, afterSeq: null, [], CancellationToken.None);

    await Assert.That(read.Stamps.Select(s => (s.ApplyId, s.CollectiveId, s.EntryKey, s.AnchorEventId, s.AnchorCommitSequence, s.Tenant)))
      .IsEquivalentTo([(stampedApply, (Guid?)stamped, "H.Apply:M", (Guid?)anchor, (long?)7, "tenant-a"), (987654L, (Guid?)null, (string?)null, (Guid?)null, (long?)null, (string?)null)],
        TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the row's stamps of stamped applies, in stamp order; a partial apply's stamp is the rule before stamping's");
    await Assert.That(read.StampedApplies).IsEquivalentTo([(stamped, "H.Apply:M")]);
    await Assert.That(aboveFirst.Stamps.Select(s => s.ApplyId)).IsEquivalentTo([987654L]).Because("only the stamps above the mark are read");
    await Assert.That(read.StampingInForce).IsTrue().Because("a database no instance registered in starts with stamping in force");
    await Assert.That(upgraded.Stamps).IsEmpty().Because("no row asked, no stamp read");
    await Assert.That(upgraded.StampingInForce).IsFalse();
  }

  [Test]
  public async Task Mark_IsTheRowsHighestStamp_LeavingOutThoseAnchoredAtTheGivenEvent_AndZeroForNoneAsync() {
    var (row, life, last) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var model = await _scalarAsync<int>("SELECT wh_collective_model_key(@m)", ("m", MODEL));
    await _stampAsync(model, row, life, await _applyAsync(Guid.CreateVersion7(), "H.Apply:M", true, "t"), Guid.CreateVersion7(), 1);
    await _stampAsync(model, row, life, await _applyAsync(Guid.CreateVersion7(), "H.Apply:M", true, "t"), last, 2);
    var seqs = await _scalarAsync<long[]>("SELECT array_agg(seq ORDER BY seq) FROM wh_collective_stamps WHERE row_id = @r", ("r", row));

    var all = await CollectiveStamps.MarkAsync(_database(), MODEL, row, lastEventId: null, CancellationToken.None);
    var held = await CollectiveStamps.MarkAsync(_database(), MODEL, row, last, CancellationToken.None);
    var none = await CollectiveStamps.MarkAsync(_database(), MODEL, Guid.CreateVersion7(), null, CancellationToken.None);

    await Assert.That(all).IsEqualTo(seqs![1]);
    await Assert.That(held).IsEqualTo(seqs[0]).Because("a stamp anchored at the row's last event came after the write a snapshot follows");
    await Assert.That(none).IsEqualTo(0L);
  }

  [Test]
  public async Task Streams_NameTheHotStreamOfEachCollectiveTheStoreHoldsAsync() {
    var (stream, collective) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _executeAsync(
      "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version) "
      + "VALUES (@e, @s, @s, 'Collective', 'Tests.Bonus, Tests', 1)", ("e", collective), ("s", stream));

    var streams = await CollectiveStamps.StreamsAsync(_database(), [collective, Guid.CreateVersion7()], CancellationToken.None);

    await Assert.That(streams).IsEquivalentTo(new Dictionary<Guid, Guid> { [collective] = stream })
      .Because("a collective the hot store does not hold is not named");
  }

  // -------------------------------------------------------------------------------------------

  private PostgresArchiveConnection _database() =>
    new(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null);

  private async Task<long> _applyAsync(Guid eventId, string entryKey, bool stamped, string tenant) =>
    await _scalarAsync<long>(
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at, stamped, tenant) "
      + "VALUES (@e, @k, NULL, true, now(), @s, @t) RETURNING apply_id",
      ("e", eventId), ("k", entryKey), ("s", stamped), ("t", tenant));

  private Task _stampAsync(int model, Guid row, Guid life, long applyId, Guid? anchor, long? anchorCommitSequence) =>
    _executeAsync(
      "INSERT INTO wh_collective_stamps (model_key, row_id, life_id, apply_id, anchor_event_id, anchor_commit_sequence) "
      + "VALUES (@m, @r, @l, @a, @anchor, @acs)",
      ("m", model), ("r", row), ("l", life), ("a", applyId),
      ("anchor", (object?)anchor ?? DBNull.Value), ("acs", (object?)anchorCommitSequence ?? DBNull.Value));

  private async Task _executeAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.Add(value is DBNull ? _nullOf(name) : new NpgsqlParameter(name, value));
    }
    await command.ExecuteNonQueryAsync();
  }

  // A null bound with the type of the column it fills: the anchor's commit sequence, or the anchor itself.
  private static NpgsqlParameter _nullOf(string name) =>
    new(name, name == "acs" ? NpgsqlTypes.NpgsqlDbType.Bigint : NpgsqlTypes.NpgsqlDbType.Uuid) { Value = DBNull.Value };

  private async Task<T> _scalarAsync<T>(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    return (T)(await command.ExecuteScalarAsync())!;
  }
}
