// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3496: every change that can open a coverage gap below the audit's mark, with no new event, puts the pair on the open
/// list or asks for a full pass, in the transaction that makes it, whichever path makes it.
/// </summary>
/// <docs>resilience/stream-integrity#what-opens-a-coverage-gap-without-an-event</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1982_ARemovedCursorPutsItsPairBackInTheCoverageAudit.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1983_AMovedOrRenamedEventIsBackInTheCoverageAudit.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1984_ARestoreOrARegistrationIsBackInTheCoverageAudit.sql</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class PerspectiveCoverageOpeningsSqlTests : EFCoreTestBase {
  private const string PERSPECTIVE = AuditedStoreHost.PERSPECTIVE;

  [Test]
  public async Task BeforeTheFirstAudit_NothingIsListedAsync() {
    await using var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await host.AppendAsync(3);

    await host.ExecuteAsync("DELETE FROM wh_perspective_cursors");
    await host.AssociateAsync("AddedBeforeTheFirstAudit");

    await Assert.That(await _listedAsync(host)).IsEmpty();
    await Assert.That(await _requestsAsync(host)).IsEqualTo(0)
      .Because("the first audit reads the whole store, and a host that runs no audit collects no rows");
  }

  [Test]
  public async Task ARemovedCursor_ListsItsPairAsync() {
    await using var host = await _openedAsync();
    var streams = await host.AppendAsync(3);

    await host.ExecuteAsync("DELETE FROM wh_perspective_cursors WHERE stream_id = ANY(@ids)", ("ids", streams.Take(2).ToArray()));
    await host.ExecuteAsync("DELETE FROM wh_perspective_cursors WHERE stream_id = @id", ("id", Guid.CreateVersion7()));

    await Assert.That(await _listedAsync(host)).IsEquivalentTo([(streams[0], PERSPECTIVE), (streams[1], PERSPECTIVE)]);
  }

  [Test]
  public async Task ACursorOfAPerspectiveThatFoldsNothing_IsNotListedAsync() {
    await using var host = await _openedAsync();
    var streams = await host.AppendAsync(1);
    await host.FoldAsync(streams, "RetiredPerspective");
    await host.FoldAsync(streams, "__collective__");

    await host.ExecuteAsync("DELETE FROM wh_perspective_cursors WHERE perspective_name <> @name", ("name", PERSPECTIVE));

    await Assert.That(await _listedAsync(host)).IsEmpty();
  }

  [Test]
  public async Task TruncatedCursors_AskForAFullPassAsync() {
    await using var host = await _openedAsync();
    await host.AppendAsync(3);

    await host.ExecuteAsync("TRUNCATE wh_perspective_cursors");

    await Assert.That(await _requestsAsync(host)).IsEqualTo(1);
  }

  [Test]
  public async Task AnEvictedRowsPair_IsListed_AndFoundCoveredByTheNextAuditAsync() {
    await using var host = await _openedAsync();
    var stream = (await host.AppendAsync(1))[0];
    await host.ExecuteAsync("""
      INSERT INTO wh_perspective_registry (clr_type_name, table_name, schema_json, schema_hash, service_name, perspective_names)
      VALUES ('Coverage.Row', 'wh_per_coverage_audit', '{}', 'hash', 'svc', ARRAY[@name])
      """, ("name", PERSPECTIVE));

    await host.ExecuteAsync("SELECT _wh_evict_perspective_row_companions('wh_per_coverage_audit', ARRAY[@id])", ("id", stream));
    var listed = await _listedAsync(host);
    var reported = await host.AuditAsync();

    await Assert.That(listed).IsEquivalentTo([(stream, PERSPECTIVE)]);
    await Assert.That(reported).IsEmpty().Because("an evicted row owes the perspective nothing");
    await Assert.That(await _listedAsync(host)).IsEmpty();
  }

  [Test]
  public async Task APurgedStream_LeavesTheListAtTheNextAuditAsync() {
    await using var host = await _openedAsync();
    var stream = (await host.AppendAsync(1))[0];

    await host.ExecuteAsync("SELECT * FROM wh_purge_streams(ARRAY[@id], FALSE, gen_random_uuid(), 0, 'test', 'test')", ("id", stream));

    await Assert.That(await host.AuditAsync()).IsEmpty();
    await Assert.That(await _listedAsync(host)).IsEmpty();
  }

  [Test]
  public async Task ARestoredStream_ListsThePairsItsCursorsDoNotCoverAsync() {
    await using var host = await _openedAsync();
    var stream = (await host.AppendAsync(1, eventsEach: 2))[0];
    await host.ExecuteAsync("INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('integrity_cut_waits_for_seal', 'false', 'boolean') "
      + "ON CONFLICT (setting_key) DO UPDATE SET setting_value = 'false'");
    var archived = await host.ScalarAsync<string>("SELECT archive_status FROM wh_archive_stream(@id, NULL, 'table')", ("id", stream));
    await host.ExecuteAsync("DELETE FROM wh_perspective_coverage_listed");
    // Registered while the stream was away: the parked cursors say nothing of it.
    await host.AssociateAsync("AddedWhileArchived");

    var restored = await host.ScalarAsync<string>("SELECT restore_status FROM wh_restore_archived_stream(@id)", ("id", stream));

    await Assert.That((archived, restored)).IsEqualTo(("archived", "restored"));
    await Assert.That(await _listedAsync(host)).IsEquivalentTo([(stream, "AddedWhileArchived")])
      .Because("the events are back at their own commit sequences, below the mark, and only the pair with no parked cursor can be a gap");
  }

  [Test]
  public async Task ADeletedArchive_ListsNothingAsync() {
    await using var host = await _openedAsync();
    await host.ExecuteAsync("""
      INSERT INTO wh_event_archive (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at)
      VALUES (gen_random_uuid(), @id, @id, 'Coverage', @type, 1, NOW())
      """, ("id", Guid.CreateVersion7()), ("type", AuditedStoreHost.EVENT_TYPE));

    await host.ExecuteAsync("DELETE FROM wh_event_archive");

    await Assert.That(await _listedAsync(host)).IsEmpty().Because("the store holds no event of the stream");
  }

  [Test]
  public async Task ALiftedPurgeMarker_ListsWhatItCoveredAsync() {
    await using var host = await _openedAsync();
    var streams = await host.AppendAsync(2);
    await host.ExecuteAsync("""
      INSERT INTO wh_stream_purge_markers (stream_id, perspective_name, purged_at) VALUES (@one, @name, NOW()), (@two, '*', NOW())
      """, ("one", streams[0]), ("two", streams[1]), ("name", PERSPECTIVE));

    await host.ExecuteAsync("DELETE FROM wh_stream_purge_markers");

    await Assert.That(await _listedAsync(host)).IsEquivalentTo([(streams[0], PERSPECTIVE), (streams[1], "")]);
  }

  [Test]
  public async Task ARefiledEvent_ListsTheStreamItMovedToAsync() {
    await using var host = await _openedAsync();
    var from = (await host.AppendAsync(1, eventsEach: 2))[0];
    var target = Guid.CreateVersion7();

    await host.ExecuteAsync("""
      SELECT * FROM wh_refile_events(
        ARRAY(SELECT event_id FROM wh_event_store WHERE stream_id = @from AND version = 1), ARRAY[@to])
      """, ("from", from), ("to", target));
    var listed = await _listedAsync(host);
    var reported = await host.AuditAsync();

    await Assert.That(listed).IsEquivalentTo([(target, "")]).Because("the event kept its commit sequence, below the mark");
    await Assert.That(reported).IsEquivalentTo([(target, PERSPECTIVE)]);
  }

  [Test]
  public async Task ARenamedEventType_AsksForAFullPassAsync() {
    await using var host = await _openedAsync();
    await host.AppendAsync(1, folded: false, eventType: "Contracts.OldName");
    await host.ExecuteAsync("UPDATE wh_event_store SET flags = 0");
    var before = await _requestsAsync(host);

    await host.ExecuteAsync("UPDATE wh_event_store SET event_type = @type WHERE event_type = 'Contracts.OldName'", ("type", AuditedStoreHost.EVENT_TYPE));

    await Assert.That(before).IsEqualTo(0).Because("no other update of an event calls the trigger");
    await Assert.That(await _requestsAsync(host)).IsEqualTo(1);
  }

  [Test]
  public async Task APerspectiveAddedToAStoreWithHistory_HasAWholePassAfterItAsync() {
    await using var host = await _openedAsync();

    await host.AssociateAsync("AddedPerspective");

    await Assert.That(await _requestsAsync(host)).IsEqualTo(1);
  }

  [Test]
  public async Task AnAssociationMatchedToAnotherType_AsksForAFullPassAsync() {
    await using var host = await _openedAsync();

    await host.ExecuteAsync("UPDATE wh_message_associations SET updated_at = NOW()");
    var unchanged = await _requestsAsync(host);
    await host.ExecuteAsync("UPDATE wh_message_associations SET normalized_message_type = 'Contracts.Another'");

    await Assert.That((unchanged, await _requestsAsync(host))).IsEqualTo((0L, 1L));
  }

  [Test]
  public async Task ARegistrationThatChangesNothing_AsksForNothingAsync() {
    await using var host = await _openedAsync();
    const string REGISTRATION = """
      SELECT * FROM register_message_associations(
        '[{"MessageType": "Contracts.Registered", "AssociationType": "perspective", "TargetName": "Registered", "ServiceName": "svc"},
          {"MessageType": "Contracts.Registered", "AssociationType": "perspective", "TargetName": "__collective__", "ServiceName": "svc"},
          {"MessageType": "Contracts.Registered", "AssociationType": "receptor", "TargetName": "Receptor", "ServiceName": "svc"}]', 'svc')
      """;

    await host.ExecuteAsync(REGISTRATION);
    var first = await _requestsAsync(host);
    await host.ExecuteAsync(REGISTRATION);
    await host.ExecuteAsync("INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name) "
      + "VALUES ('Contracts.Other', 'Contracts.Other', 'receptor', 'Receptor', 'svc')");

    await Assert.That((first, await _requestsAsync(host))).IsEqualTo((1L, 1L))
      .Because("a host registers at every start, and a start that changes nothing must not have the store read again");
  }

  // ---------------------------------------------------------------------------------------------

  /// <summary>A host whose audit has run, so the store is verified and what happens next is listed.</summary>
  private async Task<AuditedStoreHost> _openedAsync() {
    var host = await AuditedStoreHost.CreateAsync(ConnectionString, DbContextOptions);
    await Assert.That(await host.AuditAsync()).IsEmpty();
    return host;
  }

  private static Task<long> _requestsAsync(AuditedStoreHost host) =>
    host.ScalarAsync<long>("SELECT COUNT(*) FROM wh_perspective_coverage_requests");

  private static async Task<List<(Guid Stream, string Perspective)>> _listedAsync(AuditedStoreHost host) {
    var listed = new List<(Guid, string)>();
    await using var cmd = new Npgsql.NpgsqlCommand("SELECT stream_id, perspective_name FROM wh_perspective_coverage_listed", host.Connection);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      listed.Add((reader.GetGuid(0), reader.GetString(1)));
    }
    return listed;
  }
}
