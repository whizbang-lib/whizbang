// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The drill-down that names no stream (#3034, #3037), found by a whole run: a consumer that holds every event of its
/// origin, with a removed part in one of its epochs that no stream accounts for. The type-level fold of that epoch
/// mismatches the origin's for good, and the stream-level drill-down finds every stream equal, so it names none. The
/// runner reports that finding by name, not only as a pair that did not converge.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#liveness-findings</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceDrillDownFindingTests : EFCoreTestBase {
  private const long WIDTH = 10;

  [Test]
  public async Task ATypeFoldNoStreamAccountsFor_IsReportedAsADrillDownThatNamedNoStreamAsync() {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    await using var pair = await ConvergencePair.CreateAsync("type-fold-no-stream-accounts-for", ConnectionString, DbContextOptions,
      types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var stream = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    await EraFixtures.FillToAsync(h, (3 * WIDTH) + 2, n => ConvergenceEmit.Of(stream, new EntryAppended(stream, n)), delivered);
    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
    // The consumer's first epoch of the origin's lane records one event as removed that no stream of it ever held.
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_digest_epoch_removed
        (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at,
         removed_from, removed_through)
      VALUES (@o, '', @t, 0, 7, 11, 1, NOW(), 1, 1)
      """, ("o", h.OriginId), ("t", types[0]));

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict.Outcome).IsEqualTo(ConvergenceOutcome.Stopped)
      .Because($"precondition: the epoch's fold mismatches the origin's for good\n{result.Report}");
    await Assert.That(result.Verdict.Liveness.HasFlag(LivenessFinding.DrillDownNamedNoStream)).IsTrue()
      .Because($"the type fold mismatches and the drill-down names no stream: that is its own finding\n{result.Report}");
    await Assert.That(result.Report).Contains("drill-down named no stream");
  }
}
