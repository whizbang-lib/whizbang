// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3354: an origin and a consumer each prune the framework's ephemeral streams on their own schedule, so for a while one
/// holds streams the other let go of whole. The pair must stay sealed to the origin's head throughout, ask for nothing and
/// bring no pruned event back.
/// </summary>
/// <docs>fundamentals/events/ephemeral-events#a-framework-stream-leaves-whole</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceEphemeralStreamPruneTests : EFCoreTestBase {
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task TheTwoSidesPruneWholeStreamsAtDifferentTimes_AndThePairStaysConvergedAsync(bool originFirst) {
    await using var pair = await ConvergenceScenarios.FrameworkEphemeralStreamsAsync(ConnectionString, DbContextOptions);
    var h = pair.Harness;
    var settled = await ConvergenceRunner.RunAsync(pair);
    await Assert.That(settled.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because("precondition: " + settled.Report);
    var (first, second) = originFirst ? (h.Origin, h.Consumer) : (h.Consumer, h.Origin);

    foreach (var side in new[] { first, second }) {
      var held = await _ephemeralAsync(side);
      await Assert.That(held).IsGreaterThan(0L).Because("precondition: this side still holds its ephemeral streams");
      await _pruneAsync(side);
      await Assert.That(await _ephemeralAsync(side)).IsEqualTo(0L).Because("every ephemeral stream leaves whole; left: " + await _leftAsync(side));

      var result = await ConvergenceRunner.RunAsync(pair);

      await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
      await Assert.That(result.Census.Seal).IsGreaterThanOrEqualTo(settled.Census.Seal);
      await Assert.That(await _ephemeralAsync(side)).IsEqualTo(0L).Because("nothing asks for a pruned event, so none comes back");
    }
  }

  private static Task<long> _ephemeralAsync(TwoServiceStore side) =>
    TwoServiceHarness.CountAsync(side, "SELECT count(*) FROM wh_event_store WHERE (flags & 8) = 8");

  private static async Task<string> _leftAsync(TwoServiceStore side) {
    await using var conn = await IntegrityServiceNode.OpenAsync(side);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE(string_agg((to_jsonb(e) - 'scope')::text, E'\\n'), 'none') FROM wh_event_store e WHERE (flags & 8) = 8";
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _pruneAsync(TwoServiceStore side) {
    await TwoServiceHarness.ExecuteAsync(side, """
      DELETE FROM wh_event_body b USING wh_event_store e WHERE e.event_id = b.event_id AND (e.flags & 8) = 8;
      DELETE FROM wh_outbox o USING wh_event_store e WHERE e.event_id = o.message_id AND (e.flags & 8) = 8;
      DELETE FROM wh_inbox i USING wh_event_store e WHERE e.event_id = i.message_id AND (e.flags & 8) = 8;
      UPDATE wh_event_store SET created_at = NOW() - INTERVAL '200 days' WHERE (flags & 8) = 8;
      UPDATE wh_settings SET setting_value = 'true' WHERE setting_key = 'ephemeral_deep_maintenance_enabled';
      """);
    await TwoServiceHarness.ExecuteAsync(side, "SELECT * FROM prune_ancient_ephemeral_pointers()");
  }
}
