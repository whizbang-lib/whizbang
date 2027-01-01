// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3169 scenario 6, beside the era <see cref="IntegrityEra.ReceivedStreamsOutOfOriginOrder"/>: a received stream whose
/// tail is an event with a derived id (#3132). A derived id keeps its cause's timestamp (#2274), so the tail's id sorts
/// just after the stream's first event, below every event it commits after: its id is out of its commit order. Each
/// arrangement delivers the stream to the consumer in another order, and the whole engine runs to its fixed point under
/// either stream order rule. At the fixed point the re-sequence window marks no stream, so a second pass moves nothing:
/// the window and the plan ask the same order, and an id never decides it.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#the-era-matrix</docs>
/// <docs>operations/infrastructure/resequencing-received-streams#the-order</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceReceivedDerivedIdTailTests : EFCoreTestBase {
  /// <summary>How the consumer receives the origin's four entries (e1 to e4) and the derived tail (d), in commit order e1, e2, e3, e4, d.</summary>
  public enum Arrangement {
    /// <summary>e1 e2 e3 e4 d: stored in commit order; only the tail's id is out of it.</summary>
    InCommitOrder,

    /// <summary>e1 e2 e3 d e4: the tail received before the event it commits after.</summary>
    TailBeforeTheEventItFollows,

    /// <summary>e1 e2 e4 d e3: an event received after the tail, without its origin stream version, as the era's fixture delivers it.</summary>
    AnEventAfterTheTail,

    /// <summary>d e1 e2 e3 e4: the tail received first.</summary>
    TailFirst,
  }

  [Test]
  [Arguments(Arrangement.InCommitOrder, false)]
  [Arguments(Arrangement.InCommitOrder, true)]
  [Arguments(Arrangement.TailBeforeTheEventItFollows, false)]
  [Arguments(Arrangement.TailBeforeTheEventItFollows, true)]
  [Arguments(Arrangement.AnEventAfterTheTail, false)]
  [Arguments(Arrangement.AnEventAfterTheTail, true)]
  [Arguments(Arrangement.TailFirst, false)]
  [Arguments(Arrangement.TailFirst, true)]
  public async Task AReceivedStreamWithADerivedIdAtItsTail_ReachesAFixedPoint_WhereASecondResequencePassMarksNoStreamAsync(
      Arrangement arrangement, bool ruleTwo) {
    await using var pair = await IntegrityEraFixtureTests.EraPairAsync(IntegrityEra.ReceivedStreamsOutOfOriginOrder, ConnectionString, DbContextOptions);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, 10);
    var stream = TrackedGuid.New().Value;
    var entries = await h.EmitAsync([.. Enumerable.Range(1, 4).Select(n => ConvergenceEmit.Of(stream, new EntryAppended(stream, n)))]);
    var derivedId = EmissionIdentity.Derive(entries[0], "OriginService", "CascadeHandler", ConvergenceEmit.TypeOf<EntryAppended>(), 0);
    var tail = (await h.EmitAsync(ConvergenceEmit.Of(stream, new EntryAppended(stream, 5), derivedId)))[0];
    var fillers = TrackedGuid.New().Value;
    var filled = new List<Guid>();
    await EraFixtures.FillToAsync(h, 12, n => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n)), filled);
    var (e1, e2, e3, e4) = (entries[0], entries[1], entries[2], entries[3]);

    await Assert.That(string.CompareOrdinal(tail.ToString("D"), e2.ToString("D"))).IsLessThan(0)
      .Because("precondition: the tail's derived id sorts below events it commits after");
    await Assert.That(await _originSequenceAsync(pair, tail)).IsGreaterThan(await _originSequenceAsync(pair, e4))
      .Because("precondition: the tail commits last on the origin");

    switch (arrangement) {
      case Arrangement.InCommitOrder:
        _ = await h.DeliverAsync([e1, e2, e3, e4, tail, .. filled], withStreamVersion: true);
        break;
      case Arrangement.TailBeforeTheEventItFollows:
        _ = await h.DeliverAsync([e1, e2, e3, tail, e4, .. filled], withStreamVersion: true);
        break;
      case Arrangement.AnEventAfterTheTail:
        _ = await h.DeliverAsync([e1, e2, e4, tail, .. filled], withStreamVersion: true);
        _ = await EraFixtures.DeliverAfterALaterEventAsync(h, [e3]);
        break;
      default:
        _ = await h.DeliverAsync([tail, e1, e2, e3, e4, .. filled], withStreamVersion: true);
        break;
    }
    // Under rule 1, before any pass: only an arrangement stored out of the origin's commit order is marked. The tail's id
    // alone marks nothing (#3132).
    await Assert.That(await _markedAsync(pair)).IsEqualTo(arrangement == Arrangement.InCommitOrder ? 0L : 1L)
      .Because($"precondition: {arrangement} is marked exactly when it is stored out of the origin's commit order");
    if (ruleTwo) {
      await pair.UpgradeTheFleetAsync();
    }

    var result = await ConvergenceRunner.RunAsync(pair);

    string[] switched = ruleTwo ? ["origin", "consumer"] : [];
    await Assert.That(await pair.SidesOrderingByOriginStreamVersionAsync()).IsEquivalentTo(switched)
      .Because($"the run is under stream order rule {(ruleTwo ? 2 : 1)} on both sides");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges)
      .Because($"{arrangement} under rule {(ruleTwo ? 2 : 1)} through the whole engine\n{result.Report}");
    await Assert.That(await _markedAsync(pair)).IsEqualTo(0L)
      .Because("at the fixed point a second re-sequence pass marks no stream: the window asks the order the plan stores");
    await Assert.That(await _storedOrderAsync(pair, stream)).IsEquivalentTo([e1, e2, e3, e4, tail],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the consumer holds the stream in the origin's commit order, the derived tail last, whatever its id");
  }

  // The streams the re-sequence window marks on the consumer: what its next pass would re-sequence.
  private static Task<long> _markedAsync(ConvergencePair pair) =>
    TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT count(*) FROM wh_received_stream_order_window('00000000-0000-0000-0000-000000000000'::uuid, 100000) WHERE out_of_order");

  private static Task<long> _originSequenceAsync(ConvergencePair pair, Guid eventId) =>
    TwoServiceHarness.CountAsync(pair.Harness.Origin, $"SELECT commit_sequence FROM wh_event_store WHERE event_id = '{eventId}'");

  private static async Task<List<Guid>> _storedOrderAsync(ConvergencePair pair, Guid stream) {
    var order = new List<Guid>();
    await using var conn = await IntegrityServiceNode.OpenAsync(pair.Harness.Consumer);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_id FROM wh_event_store WHERE stream_id = @s ORDER BY version";
    cmd.Parameters.AddWithValue("s", stream);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      order.Add(reader.GetGuid(0));
    }
    return order;
  }
}
