// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2977 over three real stores (<see cref="ThreeServiceHarness"/>): what an answer that reads the origin's archive through
/// may conclude at the consumer. A cut or incomplete answer never gives up on a type, a stream whose archived prefix and
/// live tail ride different bundles is never given up on from one of them, and a backfill window's head counts the history
/// the origin archived.
/// </summary>
/// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/RedeliveryRequestReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/RedeliveryReconciliation.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ThreeServiceArchivedEdgeCaseTests : EFCoreTestBase {
  private const string TYPE = "ThreeService.Contracts.CaseFiled, ThreeService.Contracts";
  private const string UNCONSUMED = "ThreeService.Contracts.LedgerNoted, ThreeService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int EVENTS_PER_STREAM = 5;
  private const int EPOCH_WIDTH = 10;
  private const string GIVEN_UP_TYPE_LANES =
    "SELECT COUNT(*) FROM wh_integrity_ledger WHERE stream_id = '00000000-0000-0000-0000-000000000000' AND unhealable_at IS NOT NULL";

  [Test]
  public async Task AnAnswerTheArchiveBudgetCut_NeverGivesUpOnTheType_AndTheSealPassesItAsync() {
    // Two objects an answer: the first two streams, which C holds whole. What C lacks is in the last one.
    await using var h = await _createAsync(new RedeliveryPumpOptions { MaxArchiveObjectsPerAnswer = 2 });
    var (streams, ids) = await _archivedStreamsAsync(h, streams: 6, lostStream: 5);
    var lost = ids[streams[5]];

    await _auditUntilAskedAsync(h);

    await Assert.That(await ThreeServiceHarness.CountAsync(h.C.Store, GIVEN_UP_TYPE_LANES)).IsEqualTo(0L)
      .Because($"the answer stopped at the archive budget before the stream C lacks; that it brought nothing says nothing of the rest; {await ThreeServiceHarness.LedgerAsync(h.C)}");

    await _auditAsync(h, cycles: 6);

    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, lost)).IsEqualTo(ThreeServiceHarness.Expected(lost, h.A.Id.ToString()))
      .Because($"A still holds what C lacks, past the budget of one answer; {await ThreeServiceHarness.LedgerAsync(h.C)}");
    await Assert.That(await ThreeServiceHarness.SealAsync(h.C, h.A)).IsGreaterThanOrEqualTo(await _lastArchivedAsync(h))
      .Because($"C holds every event A counts, so its seal passes the archived history; {await ThreeServiceHarness.LedgerAsync(h.C)}");
  }

  [Test]
  public async Task AnAnswerThatSkippedAnUnreadableObject_NeverGivesUpOnTheType_AndRepairsItOnceReadableAsync() {
    await using var h = await _createAsync(new RedeliveryPumpOptions());
    var objects = h.ArchiveObjectsOf(h.A);
    var (streams, ids) = await _archivedStreamsAsync(h, streams: 3, lostStream: 2);
    var lost = ids[streams[2]];
    var path = objects.Paths.Single(p => p.Contains(streams[2].ToString("N"), StringComparison.OrdinalIgnoreCase)
      || p.Contains(streams[2].ToString(), StringComparison.OrdinalIgnoreCase));
    var held = await objects.GetAsync(path);
    await objects.DeleteAsync(path);

    await _auditUntilAskedAsync(h);

    await Assert.That(await ThreeServiceHarness.CountAsync(h.C.Store, GIVEN_UP_TYPE_LANES)).IsEqualTo(0L)
      .Because($"the answer left out the object that holds what C lacks; that the rest was present says nothing of it; {await ThreeServiceHarness.LedgerAsync(h.C)}");

    // Storage serves the object again.
    await objects.PutAsync(path, held);
    await _auditAsync(h, cycles: 6);

    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, lost)).IsEqualTo(ThreeServiceHarness.Expected(lost, h.A.Id.ToString()))
      .Because($"the object can be read again; {await ThreeServiceHarness.LedgerAsync(h.C)}");
    await Assert.That(await ThreeServiceHarness.SealAsync(h.C, h.A)).IsGreaterThanOrEqualTo(await _lastArchivedAsync(h))
      .Because($"C holds every event A counts, so its seal passes the archived history; {await ThreeServiceHarness.LedgerAsync(h.C)}");
  }

  [Test]
  public async Task AStreamWhosePrefixIsArchivedAndTailIsLive_IsNeverGivenUpOnFromItsArchivedPartAsync() {
    // Every deficit is asked for by stream.
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE],
      configure: o => o.BulkBackfillThresholdEvents = 0);
    await _settingsAsync(h);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.WriteAsync(h.A, [.. Enumerable.Range(0, 6).Select(_ => new ThreeServiceEmit(stream, TYPE, PAYLOAD))]);
    await h.PublishAsync(h.A, ids);
    await h.DeliverAsync(h.A, h.B, ids);
    // C holds the prefix A archives, and lacks two events of the tail that stays live.
    Guid[] lost = ids[4..];
    await h.DeliverAsync(h.A, h.C, ids[..4]);
    await _writeOnAndCloseAsync(h);
    await ThreeServiceHarness.ExecuteAsync(h.A.Store, "SELECT * FROM wh_archive_stream(@s, 3, 'test://origin-archive')", ("s", stream));
    await Assert.That(await ThreeServiceHarness.CountAsync(h.A.Store, "SELECT COUNT(*) FROM wh_event_archive WHERE stream_id = @s",
      ("s", stream))).IsBetween(1L, 4L).Because("precondition: a prefix C holds whole is archived and the rest is live");
    await h.CheckpointAsync(h.A, h.B);
    await h.CheckpointAsync(h.A, h.C);

    // Whole-history buckets, asked for and answered over the whole history.
    await h.AuditAsync(h.C, h.A, TwoServiceAudit.Streams, TYPE);

    var bundles = ThreeServiceHarness.BundlesFrom(h.A).Where(b => b.InnerEventIds.Count > 0).ToList();
    await Assert.That(bundles.Count).IsGreaterThanOrEqualTo(2).Because("precondition: the archived part and the live part ride different bundles");
    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, lost)).IsEqualTo(ThreeServiceHarness.Expected(lost, h.A.Id.ToString()))
      .Because("the live part brought what C lacked");
    await Assert.That(h.C.GivenUpFromBundles).IsEqualTo(0)
      .Because($"the archived part carried nothing new and was only part of the stream, so it proves nothing of the bucket; {await ThreeServiceHarness.LedgerAsync(h.C)}");
    await Assert.That(bundles.All(b => b.AnsweredPartialStreamIds?.Contains(stream) == true)).IsTrue()
      .Because("each bundle carries only part of the stream and says so");
  }

  [Test]
  public async Task AWindowAnswersHead_CountsTheHistoryTheOriginArchivedAsync() {
    await using var h = await _createAsync(new RedeliveryPumpOptions { MaxArchiveObjectsPerAnswer = 1, ArchiveBudgetsPerBackfillAnswer = 1 });
    var (_, ids) = await _archivedStreamsAsync(h, streams: 3, lostStream: 2);
    var last = await _lastArchivedAsync(h);
    await Assert.That(ids.Count).IsEqualTo(3);

    await h.A.RedeliveryRequests.HandleAsync(new RequestRedeliveryCommand {
      RequesterService = h.C.Name,
      Topic = h.C.InboxTopic,
      EventTypes = [TYPE],
      BackfillId = (Guid)TrackedGuid.New(),
      BackfillWindow = 1,
      StateOnly = true,
      AcceptsStreamSpanningBundles = true,
    });

    var answer = h.A.PublishedOf<BackfillWindowAnswer>().Single();
    await Assert.That(answer.HasMore).IsTrue().Because("precondition: the window stopped at its budget with more left");
    await Assert.That(answer.HeadCommitSequence).IsEqualTo(last)
      .Because("the origin's newest history of the type is archived; the head says how far it reaches");
  }

  // ===== the shape =====

  private Task<ThreeServiceHarness> _createAsync(RedeliveryPumpOptions pump) =>
    ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE], configure: o => {
      // One window over all of it: a write's positions lie far from the last one's.
      o.MaxAuditWindowSequences = 100_000;
      o.BulkBackfillThresholdEvents = EVENTS_PER_STREAM;
      // The type's next ask waits out its back-off, as on a deployed consumer; the audits meanwhile compare its streams.
      o.RepairRequestBackoffSeconds = new StreamIntegrityOptions().RepairRequestBackoffSeconds;
    }, pump: pump, objectArchives: true);

  /// <summary>
  /// A writes <paramref name="streams"/> streams of <see cref="EVENTS_PER_STREAM"/> events; B receives every one, C every
  /// one but the stream at <paramref name="lostStream"/>. A writes on, closes its epochs, archives every stream
  /// whole, each to one object, and announces its head. Returns the streams in id order, the order an answer reads them in.
  /// </summary>
  private static async Task<(Guid[] Streams, Dictionary<Guid, Guid[]> Ids)> _archivedStreamsAsync(ThreeServiceHarness h, int streams, int lostStream) {
    await _settingsAsync(h);
    Guid[] ordered = [.. Enumerable.Range(0, streams).Select(_ => (Guid)TrackedGuid.New()).Order()];
    var ids = new Dictionary<Guid, Guid[]>();
    foreach (var stream in ordered) {
      ids[stream] = await h.WriteAsync(h.A, [.. Enumerable.Range(0, EVENTS_PER_STREAM).Select(_ => new ThreeServiceEmit(stream, TYPE, PAYLOAD))]);
      await h.PublishAsync(h.A, ids[stream]);
      await h.DeliverAsync(h.A, h.B, ids[stream]);
      if (stream != ordered[lostStream]) {
        await h.DeliverAsync(h.A, h.C, ids[stream]);
      }
    }
    await _writeOnAndCloseAsync(h);
    foreach (var stream in ordered) {
      await ThreeServiceHarness.ArchiveWholeAsync(h.A, stream);
    }
    await Assert.That(await ThreeServiceHarness.CountAsync(h.A.Store, "SELECT COUNT(*) FROM wh_archive_manifest")).IsEqualTo((long)streams)
      .Because("precondition: one archive object a stream");
    await h.CheckpointAsync(h.A, h.B);
    await h.CheckpointAsync(h.A, h.C);
    return (ordered, ids);
  }

  /// <summary>Narrow epochs, and the cut gate on, as a host has it while sealing runs: A archives only what its epochs hold.</summary>
  private static Task _settingsAsync(ThreeServiceHarness h) => ThreeServiceHarness.ExecuteAsync(h.A.Store, $"""
    INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '{EPOCH_WIDTH}', 'integer', 'test')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
    INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'true', 'boolean', 'test')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
    """);

  /// <summary>
  /// A writes on, an epoch's worth of events of a type no one here consumes, so its settled head lies past the epoch of everything
  /// written before it, and closes the epochs below: what it then archives lies wholly under its closed frontier, as the cut gate
  /// requires.
  /// </summary>
  private static async Task _writeOnAndCloseAsync(ThreeServiceHarness h) {
    await h.PublishAsync(h.A, await h.WriteAsync(h.A,
      [.. Enumerable.Range(0, EPOCH_WIDTH).Select(_ => new ThreeServiceEmit((Guid)TrackedGuid.New(), UNCONSUMED, PAYLOAD))]));
    await ThreeServiceHarness.ExecuteAsync(h.A.Store, """
      UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours';
      SELECT close_digest_epochs(NOW(), 0, 1000);
      """);
  }

  /// <summary>
  /// C's audit walks A's history a window at a time from its seal; cycles until the window that holds the deficit is
  /// compared, which asks for it as one whole-type backfill and hears the answer in the same cycle.
  /// </summary>
  private static async Task _auditUntilAskedAsync(ThreeServiceHarness h) {
    for (var cycle = 0; cycle < 10 && ThreeServiceHarness.RepairsAsked(h.C, h.A).Count == 0; cycle++) {
      await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);
    }
    await Assert.That(ThreeServiceHarness.RepairsAsked(h.C, h.A).Select(r => r.StreamIds is null)).IsEquivalentTo([true])
      .Because("precondition: the deficit is asked for as one whole-type backfill");
  }

  private static async Task _auditAsync(ThreeServiceHarness h, int cycles) {
    for (var cycle = 0; cycle < cycles; cycle++) {
      await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);
    }
  }

  private static Task<long> _lastArchivedAsync(ThreeServiceHarness h) =>
    ThreeServiceHarness.CountAsync(h.A.Store, "SELECT MAX(commit_sequence) FROM wh_archived_event_positions");
}
