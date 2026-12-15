// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3087: the cell at production volume. Harness lanes hold hundreds of rows, so a maintenance statement whose cost grows with
/// the lane (#3067, #3069) passed every scenario and timed out on every pass in production. Here the pair shares an origin
/// lane of 100,000 events in 10,000 streams, the consumer writes a lane of its own as large, and the whole engine runs to its
/// fixed point. The assertion is on the work each statement does, never on the wall clock: a statement whose call touches
/// at least one pass over its store's event table in shared buffers (<see cref="StatementWorkMeter"/>) is a finding,
/// however fast the machine ran it; closing digest epochs, which must read every event of the epoch it closes, is held to
/// one epoch's fold instead (<see cref="StatementWorkMeter.EpochBound"/>). The production command timeout (30 seconds)
/// and a 10-second lock timeout stay on both stores only as a backstop that must never fire: a step that fails twice in a
/// row, whether a statement ran past the timeout or waited on a lock, is a liveness finding
/// (<see cref="LivenessFinding.MaintenanceStepFailed"/>). The pair must seal.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#the-production-volume-cell</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceProductionVolumeTests : EFCoreTestBase {
  private const int EVENTS = 100_000;
  private const int PER_STREAM = 10;

  [Test]
  [Timeout(1_800_000)]   // a backstop: the seed and the run take minutes at this volume, past the default test timeout
  public async Task AtProductionVolume_NoStatementReadsTheLanePerCall_AndThePairSealsAsync(CancellationToken cancellationToken) {
    await using var pair = await ConvergencePair.CreateAsync("production-volume", ConnectionString, DbContextOptions,
      [ConvergenceEmit.TypeOf<EntryAppended>()]);
    var h = pair.Harness;
    await _seedSharedLaneAsync(h, ConvergenceEmit.TypeOf<EntryAppended>(), cancellationToken);
    foreach (var store in new[] { h.Origin, h.Consumer }) {
      var database = new NpgsqlConnectionStringBuilder(store.ConnectionString).Database;
      await TwoServiceHarness.ExecuteAsync(store, $"ALTER DATABASE \"{database}\" SET statement_timeout = '30s'");
      await TwoServiceHarness.ExecuteAsync(store, $"ALTER DATABASE \"{database}\" SET lock_timeout = '10s'");
    }
    NpgsqlConnection.ClearAllPools();
    var meter = new StatementWorkMeter();

    var result = await ConvergenceRunner.RunAsync(pair, new ConvergenceRunOptions(Capabilities: [meter]));

    await Assert.That(meter.Findings).IsEmpty()
      .Because("no statement may read a pass over its store's event table per call (bounds "
        + $"{string.Join(", ", meter.Bounds)}), and closing digest epochs no more than one epoch's fold (bounds "
        + $"{string.Join(", ", meter.EpochBounds)}):\n" + string.Join("\n", meter.Findings));
    await Assert.That(result.Verdict.Liveness & LivenessFinding.MaintenanceStepFailed).IsEqualTo(LivenessFinding.None)
      .Because($"the timeouts are a backstop: no step may fail on one at this volume\n{result.Report}");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
  }

  /// <summary>
  /// The origin's lane, written straight to its store as history it holds, the same events received at the consumer with
  /// the origin's positions and stream versions, and a lane of the consumer's own of the same size, so the steps that read
  /// the local lane (the return of other services' events among them) run at volume too. Each store's digests are then
  /// folded from its events, as the heal folds them.
  /// </summary>
  private static async Task _seedSharedLaneAsync(TwoServiceHarness h, string type, CancellationToken cancellationToken) {
    await using (var origin = new NpgsqlConnection(h.Origin.ConnectionString)) {
      await origin.OpenAsync(cancellationToken);
      await using var seed = new NpgsqlCommand("""
        INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence)
        SELECT gen_random_uuid(), s.stream_id, s.stream_id, 'Bulk', @type, v.version, NOW() - INTERVAL '3 days', nextval('wh_commit_seq')
        FROM (SELECT gen_random_uuid() AS stream_id FROM generate_series(1, @streams)) s
        CROSS JOIN generate_series(1, @per) AS v(version)
        ORDER BY s.stream_id, v.version;
        SELECT count(*) FROM _wh_heal_stream_digests(NULL, INTERVAL '0 seconds', true);
        """, origin) { CommandTimeout = 600 };
      seed.Parameters.AddWithValue(nameof(type), type);
      seed.Parameters.AddWithValue("streams", EVENTS / PER_STREAM);
      seed.Parameters.AddWithValue("per", PER_STREAM);
      await using var drained = await seed.ExecuteReaderAsync(cancellationToken);
      while (await drained.ReadAsync(cancellationToken)) {
        // drained: run for its effect
      }
    }

    var ids = new List<Guid>(EVENTS);
    var streams = new List<Guid>(EVENTS);
    var versions = new List<int>(EVENTS);
    var sequences = new List<long>(EVENTS);
    await using (var origin = new NpgsqlConnection(h.Origin.ConnectionString)) {
      await origin.OpenAsync(cancellationToken);
      await using var read = new NpgsqlCommand(
        "SELECT event_id, stream_id, version, commit_sequence FROM wh_event_store WHERE aggregate_type = 'Bulk' ORDER BY commit_sequence", origin);
      await using var reader = await read.ExecuteReaderAsync(cancellationToken);
      while (await reader.ReadAsync(cancellationToken)) {
        ids.Add(reader.GetGuid(0));
        streams.Add(reader.GetGuid(1));
        versions.Add(reader.GetInt32(2));
        sequences.Add(reader.GetInt64(3));
      }
    }

    await using var consumer = new NpgsqlConnection(h.Consumer.ConnectionString);
    await consumer.OpenAsync(cancellationToken);
    await using (var write = new NpgsqlCommand("""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence,
                                  origin_service_id, origin_commit_sequence, origin_stream_version)
      SELECT r.id, r.stream, r.stream, 'Bulk', @type, r.version, NOW() - INTERVAL '3 days', nextval('wh_commit_seq'),
             @origin, r.sequence, r.version
      FROM unnest(@ids, @streams, @versions, @sequences) AS r(id, stream, version, sequence)
      ORDER BY r.sequence;
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence)
      SELECT gen_random_uuid(), s.stream_id, s.stream_id, 'Bulk', @type, v.version, NOW() - INTERVAL '3 days', nextval('wh_commit_seq')
      FROM (SELECT gen_random_uuid() AS stream_id FROM generate_series(1, @own_streams)) s
      CROSS JOIN generate_series(1, @own_per) AS v(version)
      ORDER BY s.stream_id, v.version;
      SELECT count(*) FROM _wh_heal_stream_digests(NULL, INTERVAL '0 seconds', true);
      """, consumer) { CommandTimeout = 600 }) {
      write.Parameters.AddWithValue(nameof(type), type);
      write.Parameters.AddWithValue("origin", h.OriginId);
      write.Parameters.AddWithValue("own_streams", EVENTS / PER_STREAM);
      write.Parameters.AddWithValue("own_per", PER_STREAM);
      write.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids.ToArray() });
      write.Parameters.Add(new NpgsqlParameter("streams", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = streams.ToArray() });
      write.Parameters.Add(new NpgsqlParameter("versions", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = versions.ToArray() });
      write.Parameters.Add(new NpgsqlParameter("sequences", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = sequences.ToArray() });
      await using var reader = await write.ExecuteReaderAsync(cancellationToken);
      while (await reader.ReadAsync(cancellationToken)) {
        // drained: run for its effect
      }
    }
  }
}
