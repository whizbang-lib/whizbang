// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2979: the fact verified placement stands on. A consumer places an event its origin can no longer position between
/// the event's positioned neighbours in its stream, by stream version. That is sound only if, within one stream, the
/// origin's commit order follows the stream's versions: a later version always receives a higher commit sequence. The
/// origin's stamper numbers each stream from its lowest unstamped version and admits a row only while every lower version
/// of its stream is stamped or admitted with it (migrations 197, 205 and 850), so the order holds whatever order the rows
/// were inserted in, however the stamping is batched and whatever other streams' rows are interleaved with them.
/// </summary>
/// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/850_TheStampRecordsEachEventsPublishedPredecessor.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class VerifiedPlacementOrderSqlTests : EFCoreTestBase {
  private const int STREAMS = 6;
  private const int VERSIONS = 8;

  [Test]
  [Arguments(1)]
  [Arguments(3)]
  [Arguments(1000)]
  public async Task Stamp_WithinOneStream_TheCommitOrderFollowsTheVersion_WhateverTheInsertOrderBatchingAndInterleavingAsync(int batchSize) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var streams = Enumerable.Range(0, STREAMS).Select(_ => TrackedGuid.New().Value).ToArray();
    // Every (stream, version) once, in a fixed scrambled order: versions of one stream arrive out of order, later
    // versions sometimes in an earlier transaction, and the streams interleave.
    var rows = new List<(Guid Stream, int Version)>();
    for (var v = 1; v <= VERSIONS; v++) {
      rows.AddRange(streams.Select(s => (s, v)));
    }
    var scrambled = rows.OrderBy(r => ((r.Version * 7919) + (Array.IndexOf(streams, r.Stream) * 104729)) % 97).ToList();

    // Four transactions, each inserting a quarter of the scrambled rows.
    foreach (var chunk in scrambled.Chunk((scrambled.Count + 3) / 4)) {
      await using var tx = await conn.BeginTransactionAsync();
      foreach (var (stream, version) in chunk) {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
          INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at)
          VALUES (@id, @s, @s, 'SagaItem', @v, 'TestEvent', NULL, NOW())
          """;
        cmd.Parameters.AddWithValue("id", TrackedGuid.New().Value);
        cmd.Parameters.AddWithValue("s", stream);
        cmd.Parameters.AddWithValue("v", version);
        await cmd.ExecuteNonQueryAsync();
      }
      await tx.CommitAsync();
    }

    // Stamped in batches of the given size until nothing is left.
    for (var guard = 0; guard < 1000; guard++) {
      await using var stamp = conn.CreateCommand();
      stamp.CommandText = "SELECT stamp_pending_commit_sequences(@b)";
      stamp.Parameters.AddWithValue("b", batchSize);
      if (Convert.ToInt32(await stamp.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == 0) {
        break;
      }
    }

    foreach (var stream in streams) {
      var sequences = new List<long>();
      await using var read = conn.CreateCommand();
      read.CommandText = "SELECT commit_sequence FROM wh_event_store WHERE stream_id = @s ORDER BY version";
      read.Parameters.AddWithValue("s", stream);
      await using var reader = await read.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        sequences.Add(reader.GetInt64(0));
      }
      await Assert.That(sequences.Count).IsEqualTo(VERSIONS).Because("every version of the stream was stamped");
      await Assert.That(sequences.Zip(sequences.Skip(1)).All(p => p.First < p.Second)).IsTrue()
        .Because("within one stream a later version always commits later, so an event's position lies strictly between "
          + "the positions of its stream's neighbours by version: the bound verified placement relies on");
    }
  }
}
