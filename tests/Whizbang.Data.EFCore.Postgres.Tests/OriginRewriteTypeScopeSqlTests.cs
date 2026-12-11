// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2964: an origin generation bump records which event types its rewrite touched, when it knows them. A sealed epoch of
/// the origin's own lane refolded because events of it changed names exactly the types whose bucket digest changed; any
/// other rewrite (a range of history, whatever it held) is recorded without types, and lowers every consumer's seal as
/// before. The answer since a generation gives the lowest floor per type and the lowest floor of the rewrites without
/// types, beside #2262's lowest floor of all, which an older consumer still reads.
/// </summary>
/// <remarks>The rewrite is shaped as the census found it: events of one type, held under a peer's lane, moved back to the
/// origin's own lane inside a sealed epoch that also holds another type (the #2943 lane-split correction).</remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1172_ARewriteRecordsTheTypesItTouched.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-rewrite-lowers-only-the-seals-of-the-types-it-touched</docs>
[Category("Integration")]
[Category("Shard4")]
public class OriginRewriteTypeScopeSqlTests : EFCoreTestBase {
  private const string REWRITTEN = "Contracts.AgentMessageSent, Contracts";
  private const string UNTOUCHED = "Contracts.JobPosted, Contracts";
  private const long WIDTH = 10;

  [Test]
  public async Task AnOwnEventMovedBackIntoASealedEpoch_RecordsOnlyItsTypeWithTheGenerationAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var moved = await _insertAsync(conn, REWRITTEN, origin: TrackedGuid.New().Value, originSequence: 40, commitSequence: 5);
    var since = await _generationAsync(conn);

    await _execAsync(conn, "UPDATE wh_event_store SET origin_service_id = NULL, origin_commit_sequence = NULL WHERE event_id = $1", moved);

    await Assert.That(await _generationAsync(conn)).IsEqualTo(since + 1).Because("precondition: the refold of sealed epoch 0 bumped");
    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite).IsNotNull();
    await Assert.That(rewrite!.RewrittenFrom).IsEqualTo(0L).Because("#2262's floor of all: the epoch's start, for an older consumer");
    await Assert.That(rewrite.Scope).IsNotNull();
    await Assert.That(rewrite.Scope!.UnscopedFrom).IsNull().Because("the refold knows exactly which buckets changed");
    await Assert.That(rewrite.Scope.Types).IsEquivalentTo([new IntegrityTypeRewrite(await _normalizedAsync(conn, REWRITTEN), 0)])
      .Because($"only the moved type's bucket changed; {UNTOUCHED}, in the same epoch, kept its digest");
  }

  [Test]
  public async Task ARangeRewrite_IsRecordedWithoutTypes_AndLowersEveryConsumerAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var since = await _generationAsync(conn);

    // #3046 (migration 1250): above the sealed end (20), where no epoch fold says which types changed. A range inside
    // sealed epochs is recorded by each epoch's refold, by the types whose bucket changed.
    await _rangeRewriteAsync(conn, 23, 24);

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite!.Scope).IsNotNull();
    await Assert.That(rewrite.Scope!.UnscopedFrom).IsEqualTo(23L)
      .Because("a range of history may hold any type: the rewrite counts for every consumer, from the range's start");
    await Assert.That(rewrite.RewrittenFrom!.Value).IsLessThanOrEqualTo(23L);
  }

  [Test]
  public async Task TheAnswer_IsTheLowestFloorPerType_AndOfTheRewritesWithoutTypes_AcrossGenerationsAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var since = await _generationAsync(conn);
    var relay = TrackedGuid.New().Value;
    var inEpoch1 = await _insertAsync(conn, REWRITTEN, origin: relay, originSequence: 40, commitSequence: 16);
    var inEpoch0 = await _insertAsync(conn, REWRITTEN, origin: relay, originSequence: 41, commitSequence: 6);

    await _execAsync(conn, "UPDATE wh_event_store SET origin_service_id = NULL, origin_commit_sequence = NULL WHERE event_id = $1", inEpoch1);
    await _rangeRewriteAsync(conn, 23, 24);
    await _execAsync(conn, "UPDATE wh_event_store SET origin_service_id = NULL, origin_commit_sequence = NULL WHERE event_id = $1", inEpoch0);

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite!.Scope!.UnscopedFrom).IsEqualTo(23L);
    await Assert.That(rewrite.Scope.Types).IsEquivalentTo([new IntegrityTypeRewrite(await _normalizedAsync(conn, REWRITTEN), 0)])
      .Because("epoch 1's rewrite of the type at 10 and epoch 0's at 0: the lower floor stands");
    await Assert.That(rewrite.RewrittenFrom).IsEqualTo(0L);
  }

  [Test]
  public async Task ARewriteRecordedBeforeTypesWereKept_CountsAsARewriteWithoutTypesAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var since = await _generationAsync(conn);
    // A generation an older release recorded: a floor and no scope.
    await _execAsync(conn, "UPDATE wh_settings SET setting_value = (setting_value::bigint + 1)::text WHERE setting_key = 'integrity_origin_generation'");
    await _execAsync(conn, "INSERT INTO wh_integrity_origin_rewrites (generation, rewritten_from) VALUES ($1, 7)", since + 1);

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);

    await Assert.That(rewrite!.Scope!.UnscopedFrom).IsEqualTo(7L)
      .Because("a row that names no types may have touched any: it lowers every consumer, as it did when it was written");
    await Assert.That(rewrite.Scope.Types).IsEmpty();
  }

  [Test]
  public async Task ARefoldThatChangesNoBucket_NamesNoTypeAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var since = await _generationAsync(conn);

    // An explicit refold of a sealed epoch whose events did not change (a path that refolds what it might have touched).
    await using (var tx = await conn.BeginTransactionAsync()) {
      await _execAsync(conn, "SELECT refold_digest_epochs('00000000-0000-0000-0000-000000000000'::uuid, 0, 0)");
      await _execAsync(conn, "SELECT _wh_bump_origin_generation()");
      await tx.CommitAsync();
    }

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite!.RewrittenFrom).IsEqualTo(0L).Because("the bump itself is unchanged: an older consumer lowers as before");
    await Assert.That(rewrite.Scope!.UnscopedFrom).IsNull();
    await Assert.That(rewrite.Scope.Types).IsEmpty().Because("no bucket's digest changed, so no consumer verified anything that moved");
  }

  // ── helpers ──────────────────────────────────────────────────────────

  private readonly List<WorkCoordinationDbContext> _contexts = [];

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    return new(ctx, JsonContextRegistry.CreateCombinedOptions());
  }

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  /// <summary>Epoch width 10; the local lane holds both types in epoch 0 (at 1 and 2), one at 15 (epoch 1) and one at 25
  /// (open epoch 2); epochs 0 and 1 are sealed.</summary>
  private static async Task _sealLocalLaneAsync(NpgsqlConnection conn) {
    await _execAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', $1, 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, WIDTH.ToString(CultureInfo.InvariantCulture));
    foreach (var (seq, type) in new (long, string)[] { (1, REWRITTEN), (2, UNTOUCHED), (15, UNTOUCHED), (25, REWRITTEN) }) {
      var id = await _insertAsync(conn, type, origin: null, originSequence: null, commitSequence: seq);
      await EmitChainDigestFold.FoldAsync(conn, id);
    }
    await _execAsync(conn, "SELECT close_digest_epochs(NOW(), 3600, 100)");
  }

  private static async Task<Guid> _insertAsync(NpgsqlConnection conn, string type, Guid? origin, long? originSequence, long commitSequence) {
    var id = TrackedGuid.New().Value;
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, flags,
                                  commit_sequence, created_at, origin_service_id, origin_commit_sequence)
      VALUES (@id, @id, @id, 'TestAggregate', 1, @t, NULL, 0, @cs, NOW() - INTERVAL '2 hours', @o, @seq)
      """;
    cmd.Parameters.AddWithValue("id", id);
    cmd.Parameters.AddWithValue("t", type);
    cmd.Parameters.AddWithValue("cs", commitSequence);
    cmd.Parameters.Add(new NpgsqlParameter("o", NpgsqlDbType.Uuid) { Value = (object?)origin ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("seq", NpgsqlDbType.Bigint) { Value = (object?)originSequence ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  /// <summary>A rewrite of a range of the local lane, as the truncate and reclassification paths make it: the range's
  /// refold and the bump in one transaction.</summary>
  private static async Task _rangeRewriteAsync(NpgsqlConnection conn, long from, long to) {
    await using var tx = await conn.BeginTransactionAsync();
    await _execAsync(conn, "SELECT _wh_refold_epochs_covering('00000000-0000-0000-0000-000000000000'::uuid, $1, $2)", from, to);
    await _execAsync(conn, "SELECT _wh_bump_origin_generation()");
    await tx.CommitAsync();
  }

  private static async Task<string> _normalizedAsync(NpgsqlConnection conn, string type) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_type FROM wh_digest_epochs WHERE origin_service_id = '00000000-0000-0000-0000-000000000000'::uuid AND event_type LIKE $1 LIMIT 1";
    cmd.Parameters.Add(new NpgsqlParameter { Value = type.Split(',')[0] + "%" });
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<long> _generationAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE((SELECT setting_value::bigint FROM wh_settings WHERE setting_key = 'integrity_origin_generation'), 0)";
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await using var reader = await cmd.ExecuteReaderAsync();
    do {
      while (await reader.ReadAsync()) {
        // Drained: run for its effect.
      }
    } while (await reader.NextResultAsync());
  }
}
