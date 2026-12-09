// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2970 over three real stores (<see cref="ThreeServiceHarness"/>): A writes a stream; B receives all of it, C only part;
/// A seals its epochs and then archives the stream whole, so every event of it lives only in A's archive. C's audit finds
/// the deficit and asks A to repair it. A's answer used to select from its live event store only, so it brought nothing,
/// and C's seal for A stayed below the stream for good. A now reads its archive through for the events it wrote, and C's
/// seal passes the stream.
/// </summary>
/// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/RedeliveryRequestReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresArchivedRedeliverySource.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ThreeServiceArchivedRedeliveryTests : EFCoreTestBase {
  private const string TYPE = "ThreeService.Contracts.CaseFiled, ThreeService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int EVENTS = 30;
  private const int EPOCH_WIDTH = 10;
  private const int WINDOW = 50;
  private const int BULK = 5;

  [Test]
  public async Task AConsumerMissingPartOfAStreamTheOriginArchived_IsRepairedFromTheArchive_AndItsSealPassesItAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE],
      configure: _scaled);
    var (ids, lost) = await _archivedStreamAsync(h);
    var last = await ThreeServiceHarness.CountAsync(h.A.Store,
      "SELECT MAX(commit_sequence) FROM wh_event_archive WHERE event_id = ANY(@ids)", ("ids", ids));

    for (var cycle = 0; cycle < 4; cycle++) {
      await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);
    }

    var ledger = await ThreeServiceHarness.LedgerAsync(h.C);
    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, lost)).IsEqualTo(ThreeServiceHarness.Expected(lost, h.A.Id.ToString()))
      .Because($"A wrote the lost events and still holds them in its archive, so its repair answer carries them; C's ledger: {ledger}");
    await Assert.That(await ThreeServiceHarness.SealAsync(h.C, h.A)).IsGreaterThan(last)
      .Because($"C now holds every event A counts in the window, so its seal for A passes the archived stream; C's ledger: {ledger}");
    await Assert.That(ThreeServiceHarness.RepairsAsked(h.B, h.A)).IsEmpty()
      .Because("B received the whole stream: nothing of it is missing there");
  }

  [Test]
  public async Task AnArchivedEventTheOriginCanNoLongerRead_StaysADeficit_AndTheSealNeverPassesItAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE], configure: _scaled);
    var (_, lost) = await _archivedStreamAsync(h);
    var lostAt = await _commitSequenceAsync(h, lost[0]);
    // Its archived copy is gone (storage lost it): A still counts it, and can no longer send it.
    await ThreeServiceHarness.ExecuteAsync(h.A.Store, "DELETE FROM wh_event_archive WHERE event_id = @id", ("id", lost[0]));

    for (var cycle = 0; cycle < 4; cycle++) {
      await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);
    }

    var ledger = await ThreeServiceHarness.LedgerAsync(h.C);
    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, lost[1..]))
      .IsEqualTo(ThreeServiceHarness.Expected(lost[1..], h.A.Id.ToString()))
      .Because($"every lost event A can still read reaches C; C's ledger: {ledger}");
    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, [lost[0]])).IsEqualTo(ThreeServiceHarness.Expected([lost[0]], "missing"))
      .Because("the event whose archived copy is gone is never invented");
    await Assert.That(await ThreeServiceHarness.SealAsync(h.C, h.A)).IsLessThan(lostAt)
      .Because($"C still misses an event A counts, so its seal for A never passes it: the deficit stays; C's ledger: {ledger}");
    await Assert.That(ledger).IsNotEmpty().Because("the deficit stays recorded");
  }

  [Test]
  public async Task TheRepairedEvents_CarryThePositionsAndVersionsTheOriginRecordedAtArchiveTime_AsLiveRedeliveryWouldAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE],
      configure: _scaled);
    var (_, lost) = await _archivedStreamAsync(h);

    await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);

    await Assert.That(await _positionsAsync(h.C, lost, "origin_commit_sequence, origin_stream_version"))
      .IsEqualTo(await _positionsAsync(h.A, lost, "commit_sequence, version", "wh_event_archive"))
      .Because("each repaired event is stored at the origin position and stream version A recorded for it when it archived it");
  }

  /// <summary>
  /// The real shape scaled down: an audit window of <see cref="WINDOW"/> positions, and a type-level deficit of at least
  /// <see cref="BULK"/> events asked for as one bulk backfill of the type over the window, as the issue's deficits of
  /// thousands were (the default threshold is 1,000).
  /// </summary>
  private static void _scaled(Whizbang.Core.Messaging.StreamIntegrityOptions o) {
    o.MaxAuditWindowSequences = WINDOW;
    o.BulkBackfillThresholdEvents = BULK;
  }

  /// <summary>
  /// A writes <see cref="EVENTS"/> events on one stream; B receives every one, C every one but each fourth. A writes one
  /// more event on another stream, delivered to both, so its settled head lies above the stream; closes the epochs that
  /// hold the stream (width <see cref="EPOCH_WIDTH"/>), so all of it lies under its closed frontier, as on the issue's
  /// origin; and archives the stream whole. Returns the stream's ids and those C never received.
  /// </summary>
  private static async Task<(Guid[] Ids, Guid[] Lost)> _archivedStreamAsync(ThreeServiceHarness h) {
    await ThreeServiceHarness.ExecuteAsync(h.A.Store, $"""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '{EPOCH_WIDTH}', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'false', 'boolean', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      """);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.WriteAsync(h.A, [.. Enumerable.Range(0, EVENTS).Select(_ => new ThreeServiceEmit(stream, TYPE, PAYLOAD))]);
    await h.PublishAsync(h.A, ids);
    await h.DeliverAsync(h.A, h.B, ids);
    Guid[] lost = [.. ids.Where((_, i) => i % 4 == 3)];
    await h.DeliverAsync(h.A, h.C, [.. ids.Except(lost)]);
    // A writes on: its settled head lies above the stream, whose epochs then close, all of it under the closed frontier.
    await h.WriteAndDeliverAsync(h.A, [h.B, h.C], new ThreeServiceEmit((Guid)TrackedGuid.New(), TYPE, PAYLOAD));
    await ThreeServiceHarness.ExecuteAsync(h.A.Store, """
      UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours';
      SELECT close_digest_epochs(NOW(), 0, 1000);
      """);
    await ThreeServiceHarness.ExecuteAsync(h.A.Store, "SELECT * FROM wh_archive_stream(@s, NULL, 'test://origin-archive')", ("s", stream));
    await Assert.That(await ThreeServiceHarness.CountAsync(h.A.Store, "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s",
      ("s", stream))).IsEqualTo(0L).Because("precondition: A archived the stream whole");
    await Assert.That(await ThreeServiceHarness.CountAsync(h.A.Store, "SELECT COUNT(*) FROM wh_event_archive WHERE stream_id = @s",
      ("s", stream))).IsEqualTo((long)EVENTS).Because("precondition: A's archive holds every event of it");
    await h.CheckpointAsync(h.A, h.B);
    await h.CheckpointAsync(h.A, h.C);
    return (ids, lost);
  }

  /// <summary>The commit sequence A recorded for an event it archived.</summary>
  private static Task<long> _commitSequenceAsync(ThreeServiceHarness h, Guid id) =>
    ThreeServiceHarness.CountAsync(h.A.Store, "SELECT commit_sequence FROM wh_event_archive WHERE event_id = @id", ("id", id));

  /// <summary>Each event's two columns, as text ordered by id, from <paramref name="table"/> of the node's store.</summary>
  private static async Task<string> _positionsAsync(IntegrityServiceNode node, Guid[] ids, string columns, string table = "wh_event_store") {
    await using var conn = await IntegrityServiceNode.OpenAsync(node.Store);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT COALESCE(string_agg(event_id::text || '=' || concat_ws('/', {columns}), ',' ORDER BY event_id), '') " +
      $"FROM {table} WHERE event_id = ANY(@ids)";
    cmd.Parameters.AddWithValue(nameof(ids), ids);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }
}
