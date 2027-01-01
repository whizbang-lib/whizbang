// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3047 through the whole engine: the deployed lane split (<see cref="ConvergenceScenarios.OriginLaneSplitAsync"/>). A
/// consumer that is itself an origin held copies of another service's events (a composite's children under their legacy
/// ids) under that service's lane, and that service held the same copies under the consumer's lane, shipped there by an
/// earlier release's repair. An earlier release's lane return (#2657, #2943) took them for the consumer's own and moved them
/// into its own lane, one type per answer, each move a rewrite of its history. Nothing ever moved them back: the
/// re-attribution walk had passed them. Their first hop names the service that wrote them; that word decides where they
/// belong. The run is judged on that alone: the legacy children the scenario holds keep the pair's verdict red for #3035,
/// which is not this change's.
/// </summary>
/// <docs>resilience/stream-integrity#another-services-events-leave-the-local-lane-together</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceLaneSplitTests : EFCoreTestBase {
  /// <summary>
  /// Copies an earlier release already moved into the consumer's own lane go back to the origin's lane in one pass, so the
  /// consumer records one rewrite of its history for them, scoped to their types, and none after.
  /// </summary>
  [Test]
  public async Task OriginEventsAnEarlierReleaseMovedIntoTheConsumersOwnLane_GoBackToTheOrigin_InOneRewriteAsync() {
    var (pair, shippedBack, stream) = await ConvergenceScenarios.OriginLaneSplitAsync(ConnectionString, DbContextOptions);
    await using var _ = pair;
    await Assert.That(await _inTheConsumersOwnLaneAsync(pair)).IsEqualTo((long)shippedBack.Length)
      .Because("precondition: an earlier release moved the copies into the consumer's own lane");

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(await _inTheConsumersOwnLaneAsync(pair)).IsEqualTo(0L)
      .Because($"every copy whose first hop names the origin goes back to the origin's lane\n{await _streamAsync(pair, stream)}\n{result.Report}");
    await Assert.That(await _consumerRewritesAsync(pair)).IsEqualTo(1L)
      .Because($"the copies leave the consumer's sealed epochs together, in one rewrite\n{await _rewritesAsync(pair)}\n"
               + $"{await TwoServiceHarness.DescribeTableAsync(pair.Harness.Consumer, "wh_digest_epoch_frontiers")}\n"
               + $"positions: {await _textAsync(pair.Harness.Consumer, "SELECT string_agg(event_id::text || '@' || commit_sequence, ', ') FROM wh_event_store WHERE event_id = ANY(@s)", shippedBack)}\n"
               + $"{await _streamAsync(pair, stream)}\n{result.Report}");
    var types = await TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT COALESCE(MAX(cardinality(rewritten_types)), 0) FROM wh_integrity_origin_rewrites WHERE scoped");
    await Assert.That(types).IsEqualTo(2L).Because($"the rewrite names the two types it moved\n{await _rewritesAsync(pair)}");
  }

  private static Task<long> _inTheConsumersOwnLaneAsync(ConvergencePair pair) =>
    TwoServiceHarness.CountAsync(pair.Harness.Consumer, EraFixtures.ORIGIN_WRITTEN_IN_THE_CONSUMERS_LANE,
      ("writer", TwoServiceHarness.ORIGIN_NAME));

  /// <summary>The composite's stream on both sides: each row's version, lane, origin position, flags and first hop's service.</summary>
  private static async Task<string> _streamAsync(ConvergencePair pair, Guid stream) {
    const string ROWS = """
      SELECT COALESCE(string_agg(format('%s v%s lane %s oseq %s flags %s hop %s', e.event_id, e.version,
        COALESCE(e.origin_service_id::text, 'own'), e.origin_commit_sequence, e.flags, _wh_first_hop_service(e.event_id, b.metadata)),
        E'\n    ' ORDER BY e.version), '')
      FROM wh_event_store e LEFT JOIN wh_event_body b ON b.event_id = e.event_id WHERE e.stream_id = @s
      """;
    return $"origin {pair.Harness.OriginId}, consumer {pair.Harness.ConsumerId}\n  origin:\n    "
      + await _textAsync(pair.Harness.Origin, ROWS, stream)
      + "\n  consumer:\n    " + await _textAsync(pair.Harness.Consumer, ROWS, stream);
  }

  private static async Task<string> _textAsync(TwoServiceStore store, string sql, object arg) {
    await using var conn = await IntegrityServiceNode.OpenAsync(store);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue("s", arg);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static Task<long> _consumerRewritesAsync(ConvergencePair pair) =>
    TwoServiceHarness.CountAsync(pair.Harness.Consumer, "SELECT count(*) FROM wh_integrity_origin_rewrites");

  private static Task<string> _rewritesAsync(ConvergencePair pair) =>
    TwoServiceHarness.DescribeTableAsync(pair.Harness.Consumer, "wh_integrity_origin_rewrites");
}
