// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// A windowed audit over a stream one side archived whole, run through the whole engine to its end state.
/// <list type="bullet">
/// <item>#2976: an origin archived a stream whole and a consumer is missing a few of its events, fewer than the bulk
/// threshold, so the consumer drills down to the stream's digests before it asks for the events. The origin answered the
/// drill-down from its live store, which holds none of the stream, so the consumer never learned what it lacked.</item>
/// <item>#2978: a consumer archived a stream and keeps its events only as carried events placed at the origin's positions.
/// Its windowed fold read the store only, so a drill-down over a window holding them recorded a false deficit, which the
/// stored-digest proof healed, and the next drill-down recorded again.</item>
/// </list>
/// </summary>
/// <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
/// <docs>resilience/stream-integrity#a-window-counts-the-carried-events-placed-in-it</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceArchivedStreamWindowTests : EFCoreTestBase {
  private const long WIDTH = 10;

  /// <summary>
  /// #2976: the origin archives a stream of six entries whole, to its table or to its object store, and the consumer never
  /// received three of them: below the bulk threshold, so the consumer asks for the stream's digests, then for the three
  /// events. They arrive, no ledger row is left, and the seal reaches the origin's head and stays there across further
  /// audits.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AStreamItsOriginArchivedWhole_TheConsumerMissingAFewOfItsEvents_IsRepaired_AndStaysSealedAsync(bool objectArchives) {
    var (built, stream, missing) = await _originArchivedAStreamTheConsumerLacksSomeOfAsync(objectArchives);
    await using var pair = built;
    var h = pair.Harness;
    await Assert.That((long)missing.Length).IsLessThan(new StreamIntegrityOptions().BulkBackfillThresholdEvents)
      .Because("precondition: the deficit is below the bulk threshold, so the per-stream path repairs it");

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges)
      .Because($"the drill-down names the archived stream's three missing events and they are repaired\n{result.Report}");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT count(*) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", missing)))
      .IsEqualTo((long)missing.Length).Because($"the three events the consumer never received are held now\n{result.Report}");
    for (var cycle = 1; cycle <= 2; cycle++) {
      _ = await ConvergenceRunner.CycleAsync(pair, result.FixedPointCycle + cycle);
      pair.Clock.Advance(TimeSpan.FromDays(1));
    }
    var after = await ConvergenceCensus.TakeAsync(pair);
    await Assert.That(after.Sealed).IsTrue().Because("further audits keep the seal at the origin's head");
    await Assert.That(await _ledgerRowsAsync(h, stream)).IsEqualTo(0L)
      .Because("no deficit is left, or recorded again, on the repaired stream");
  }

  /// <summary>
  /// #2978: the consumer received a stream's five events without the origin's positions and archived it, so they are
  /// carried, then placed at the origin's positions by the position fill. Another stream in the same window lacks an
  /// event, so the type-level window mismatches and the consumer drills down to stream level over the window holding the
  /// archived stream's events. No ledger row is ever recorded for the archived stream, in any audit, and the pair seals.
  /// </summary>
  [Test]
  public async Task AStreamArchivedHere_ItsCarriedEventsPlacedInTheWindow_IsNeverRecordedAsADeficit_AcrossAuditsAsync() {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    await using var pair = await ConvergencePair.CreateAsync("stream-archived-here-carried-and-placed-in-a-drilled-window",
      ConnectionString, DbContextOptions, types, o => o.MaxAuditWindowSequences = (int)WIDTH);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var fillers = TrackedGuid.New().Value;
    var archived = TrackedGuid.New().Value;
    var gapped = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    var b = ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH;
    await EraFixtures.FillToAsync(h, b, filler, delivered);
    var carried = new List<Guid>();
    for (var n = 1; n <= 5; n++) {
      carried.Add(await EraFixtures.EmitAtAsync(h, ConvergenceEmit.Of(archived, new EntryAppended(archived, n)), b + n));
    }
    var lost = Guid.Empty;
    for (var n = 1; n <= 3; n++) {
      var id = await EraFixtures.EmitAtAsync(h, ConvergenceEmit.Of(gapped, new EntryAppended(gapped, n)), b + 5 + n);
      if (n == 2) {
        lost = id;
      } else {
        delivered.Add(id);
      }
    }
    await EraFixtures.FillToAsync(h, b + (2 * WIDTH) + 2, filler, delivered);
    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
    _ = await EraFixtures.DeliverWithoutOriginPositionAsync(h, carried);
    await EraFixtures.ArchiveOnConsumerAsync(h, archived);
    await Assert.That(await _carriedAsync(h, carried, placed: false)).IsEqualTo((long)carried.Count)
      .Because("precondition: the consumer's archive carried every event of the stream without a position");
    await _recordLedgerOpeningsAsync(h);

    // The audits wait until the position fill has placed every carried event, as on the deployment, where the events had
    // been placed long before the audit that recorded the rows.
    h.Interceptor = async hop => hop.Kind != nameof(RequestIntegrityManifest) || await _carriedAsync(h, carried, placed: false) == 0;
    var log = new List<string>();
    var sealedCycles = 0;
    for (var cycle = 1; cycle <= 30 && sealedCycles < 3; cycle++) {
      _ = await ConvergenceRunner.CycleAsync(pair, cycle);
      pair.Clock.Advance(TimeSpan.FromDays(1));
      var census = await ConvergenceCensus.TakeAsync(pair);
      log.Add($"cycle {cycle}: seal {census.Seal}, sealable {census.SealableHead}, "
        + $"placed {await _carriedAsync(h, carried, placed: true)}, openings on the archived stream {await _openingsAsync(h, archived)}");
      sealedCycles = census.Sealed ? sealedCycles + 1 : 0;
    }

    await Assert.That(await _carriedAsync(h, carried, placed: true)).IsEqualTo((long)carried.Count)
      .Because($"precondition: the position fill placed every carried event\n{string.Join("\n", log)}");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT count(*) FROM wh_event_store WHERE event_id = @e", ("e", lost)))
      .IsEqualTo(1L).Because($"the other stream's missing event was drilled into and repaired\n{string.Join("\n", log)}");
    await Assert.That(await _openingsAsync(h, archived)).IsEqualTo(0L)
      .Because($"the window's fold counts the carried events placed in it, so no audit records a deficit on the stream\n{string.Join("\n", log)}");
    await Assert.That(sealedCycles).IsEqualTo(3).Because($"the pair seals and stays sealed\n{string.Join("\n", log)}");
  }

  // ===== shapes =====

  /// <summary>
  /// An origin's history of one entry type, epoch width 10: fillers, a stream of six entries at B+1 to B+6, fillers to
  /// B+12. Everything is delivered with its position and version but the stream's second, third and fifth entries; then
  /// the origin archives the stream whole.
  /// </summary>
  private async Task<(ConvergencePair Pair, Guid Stream, Guid[] Missing)> _originArchivedAStreamTheConsumerLacksSomeOfAsync(
      bool objectArchives) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync(
      objectArchives ? "stream-the-origin-archived-to-objects-missing-three-events" : "stream-the-origin-archived-missing-three-events",
      ConnectionString, DbContextOptions, types, o => o.MaxAuditWindowSequences = (int)WIDTH, objectArchives);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var fillers = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    var missing = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    var b = ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH;
    await EraFixtures.FillToAsync(h, b, filler, delivered);
    for (var n = 1; n <= 6; n++) {
      var id = await EraFixtures.EmitAtAsync(h, ConvergenceEmit.Of(stream, new EntryAppended(stream, n)), b + n);
      (n is 2 or 3 or 5 ? missing : delivered).Add(id);
    }
    await EraFixtures.FillToAsync(h, b + 12, filler, delivered);
    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
    if (objectArchives) {
      var status = await h.ArchiveWholeStreamAsync(h.Origin, stream);
      if (status != Whizbang.Core.Archival.ArchiveStatus.ARCHIVED) {
        throw new InvalidOperationException($"the origin did not archive {stream} to its objects: {status}");
      }
    } else {
      await EraFixtures.ArchiveOnOriginAsync(h, stream);
    }
    return (pair, stream, [.. missing]);
  }

  private static Task<long> _ledgerRowsAsync(TwoServiceHarness h, Guid stream) => TwoServiceHarness.CountAsync(h.Consumer,
    "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = @o AND stream_id = @s", ("o", h.OriginId), ("s", stream));

  private static Task<long> _carriedAsync(TwoServiceHarness h, List<Guid> carried, bool placed) => TwoServiceHarness.CountAsync(h.Consumer,
    $"SELECT count(*) FROM wh_unplaced_carried_events WHERE event_id = ANY(@ids) AND placed_position IS {(placed ? "NOT " : "")}NULL",
    ("ids", carried.ToArray()));

  /// <summary>
  /// Records every ledger row the consumer opens, by stream: a row an audit records and the proof heals inside one cycle
  /// leaves nothing behind for a count taken between cycles, so the opening itself is what is counted.
  /// </summary>
  private static Task _recordLedgerOpeningsAsync(TwoServiceHarness h) => TwoServiceHarness.ExecuteAsync(h.Consumer, """
    CREATE TABLE IF NOT EXISTS test_ledger_openings (stream_id UUID NOT NULL);
    CREATE OR REPLACE FUNCTION test_record_ledger_opening() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN
      INSERT INTO test_ledger_openings (stream_id) VALUES (NEW.stream_id);
      RETURN NEW;
    END;
    $$;
    DROP TRIGGER IF EXISTS test_ledger_opening ON wh_integrity_ledger;
    CREATE TRIGGER test_ledger_opening AFTER INSERT ON wh_integrity_ledger
      FOR EACH ROW EXECUTE FUNCTION test_record_ledger_opening();
    """);

  private static Task<long> _openingsAsync(TwoServiceHarness h, Guid stream) => TwoServiceHarness.CountAsync(h.Consumer,
    "SELECT count(*) FROM test_ledger_openings WHERE stream_id = @s", ("s", stream));
}
