// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The archive's replica records (#2870, migration 970) at the SQL level: every object's copy is recorded per location
/// (its home location's copy by a trigger, so a row an instance of the previous release writes during a rolling deploy is
/// recorded too), removing an object queues its deletion in every location that holds a copy, a merge of two locations
/// keeps one copy and queues nothing, a replica the archive has no records for is registered backfilling, and a
/// backfill finishes only once every object has a verified copy there, after any write holding the location has
/// committed.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/970_ArchiveReplicas.sql</code-under-test>
/// <docs>fundamentals/events/archive-store#archive-replicas</docs>
public class ArchiveReplicaSqlTests : PostgresTestBase {
  private const string SHA = "0000000000000000000000000000000000000000000000000000000000000000";

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  // A stream with a lifecycle row (the parent every manifest row needs): one event archived whole by the table store.
  private async Task<Guid> _archivedStreamAsync() {
    await using var connection = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var id = (Guid)TrackedGuid.New();
    var request = $$"""
      {
        "instance_id": "{{(Guid)TrackedGuid.New()}}", "service_name": "test", "host_name": "h", "process_id": 1,
        "new_outbox_messages": [{
          "MessageId": "{{id}}", "Destination": "out", "MessageType": "Whizbang.Tests.LedgerEntry", "EnvelopeType": null,
          "Envelope": {"Payload": {"OrderId": 42}, "MessageId": "{{id}}", "Hops": []},
          "Metadata": {}, "Scope": null, "StreamId": "{{stream}}", "IsEvent": true, "Flags": 0
        }]
      }
      """;
    await connection.ExecuteAsync("SELECT commit_handler_result(@Req::jsonb)", new { Req = request });
    _ = await new PostgresTableArchiveStore(async ct => {
      var c = new NpgsqlConnection(ConnectionString);
      await c.OpenAsync(ct);
      return c;
    }).WriteAsync(ArchiveBatch.WholeStream(stream));
    return stream;
  }

  private static Task<long> _locationAsync(NpgsqlConnection connection, string container) =>
    connection.ExecuteScalarAsync<long>(
      "SELECT wh_archive_location_id('memory', 'memory://account', 'default', @container, true)", new { container });

  // A manifest row written the way every release since 353 writes one: a location and a path, no locator.
  private static async Task _manifestRowAsync(NpgsqlConnection connection, Guid stream, long firstVersion, long location, string path) =>
    _ = await connection.ExecuteAsync(
      "INSERT INTO wh_archive_manifest (stream_id, first_version, last_version, event_count, location_id, relative_path, byte_length, sha256, origin_generation) " +
      "VALUES (@stream, @firstVersion, @firstVersion, 1, @location, @path, 10, @sha, 0)",
      new { stream, firstVersion, location, path, sha = SHA });

  private static async Task<List<string>> _copiesAsync(NpgsqlConnection connection, Guid stream) =>
    [.. await connection.QueryAsync<string>(
      "SELECT concat_ws('|', first_version, location_id, relative_path, sha256, (verified_at IS NOT NULL)::text) FROM wh_archive_object_copies " +
      "WHERE stream_id = @stream ORDER BY first_version, location_id", new { stream })];

  private static async Task<List<string>> _queuedAsync(NpgsqlConnection connection, Guid stream) =>
    [.. await connection.QueryAsync<string>(
      "SELECT concat_ws('|', location_id, relative_path) FROM wh_archive_object_deletions WHERE stream_id = @stream " +
      "ORDER BY location_id, relative_path", new { stream })];

  [Test]
  public async Task OlderInstanceWrite_AManifestRowWithALocation_RecordsItsHomeCopy_VerifiedAsync() {
    var stream = await _archivedStreamAsync();
    await using var connection = await _openAsync();
    var home = await _locationAsync(connection, "primary");

    await _manifestRowAsync(connection, stream, 1, home, $"{stream:D}/1-1-a.jsonl.br");

    await Assert.That(await _copiesAsync(connection, stream)).IsEquivalentTo([$"1|{home}|{stream:D}/1-1-a.jsonl.br|{SHA}|true"])
      .Because("an instance that knows nothing of replicas writes only the manifest row; its home copy is recorded for it");
  }

  [Test]
  public async Task OlderInstanceWrite_ALocatorOnlyRow_RecordsItsHomeCopyAtItsContainersLegacyLocationAsync() {
    var stream = await _archivedStreamAsync();
    await using var connection = await _openAsync();

    await connection.ExecuteAsync(
      "INSERT INTO wh_archive_manifest (stream_id, first_version, last_version, event_count, locator, byte_length, sha256, origin_generation) " +
      "VALUES (@stream, 1, 1, 1, @locator, 10, @sha, 0)",
      new { stream, locator = $"azure-blob://legacy/{stream:D}/1-1-a.jsonl.br?codec=brotli&format=1", sha = SHA });

    var legacy = await connection.ExecuteScalarAsync<long>(
      "SELECT location_id FROM wh_archive_locations WHERE container = 'legacy' AND account_endpoint IS NULL");
    await Assert.That(await _copiesAsync(connection, stream)).IsEquivalentTo([$"1|{legacy}|{stream:D}/1-1-a.jsonl.br|{SHA}|true"]);
  }

  [Test]
  public async Task AnObjectWhoseHomeChanges_MovesItsHomeCopy_AndHasNoneWithoutALocation_QueuingNothingAsync() {
    var stream = await _archivedStreamAsync();
    await using var connection = await _openAsync();
    var first = await _locationAsync(connection, "first");
    var second = await _locationAsync(connection, "second");
    var replica = await _locationAsync(connection, "replica");
    await _manifestRowAsync(connection, stream, 1, first, "a");
    await connection.ExecuteAsync(
      "INSERT INTO wh_archive_object_copies (stream_id, first_version, location_id, relative_path, sha256) VALUES (@stream, 1, @replica, 'a', @sha)",
      new { stream, replica, sha = SHA });

    await connection.ExecuteAsync("UPDATE wh_archive_manifest SET location_id = @second WHERE stream_id = @stream", new { stream, second });
    await Assert.That(await _copiesAsync(connection, stream)).IsEquivalentTo([$"1|{second}|a|{SHA}|true", $"1|{replica}|a|{SHA}|true"])
      .Because("the record says where the object's home is; its home copy follows, and a replica's copy stays");

    await connection.ExecuteAsync("UPDATE wh_archive_manifest SET location_id = NULL WHERE stream_id = @stream", new { stream });
    await Assert.That(await _copiesAsync(connection, stream)).IsEquivalentTo([$"1|{replica}|a|{SHA}|true"]);
    await connection.ExecuteAsync("DELETE FROM wh_archive_locations WHERE location_id IN (@first, @second)", new { first, second });
    await Assert.That(await _queuedAsync(connection, stream)).IsEmpty().Because("the object is still listed: nothing is deleted");
  }

  [Test]
  public async Task Backfill_RecordsEveryExistingObjectsHomeCopy_FromItsArchiveTime_AndRunsOnceAsync() {
    var stream = await _archivedStreamAsync();
    await using var connection = await _openAsync();
    var home = await _locationAsync(connection, "primary");
    await _manifestRowAsync(connection, stream, 1, home, "a");
    // As a database migrated before 970 holds it: the object, and no copy record.
    await connection.ExecuteAsync("DELETE FROM wh_archive_object_copies WHERE stream_id = @stream", new { stream });

    var first = await connection.ExecuteScalarAsync<long>("SELECT wh_backfill_archive_object_copies()");
    var again = await connection.ExecuteScalarAsync<long>("SELECT wh_backfill_archive_object_copies()");

    await Assert.That(first).IsGreaterThanOrEqualTo(1L);
    await Assert.That(again).IsEqualTo(0L).Because("a re-run finds every object recorded");
    await Assert.That(await _copiesAsync(connection, stream)).IsEquivalentTo([$"1|{home}|a|{SHA}|true"]);
    await Assert.That(await connection.ExecuteScalarAsync<bool>(
      "SELECT bool_and(c.verified_at = m.archived_at AND c.copied_at = m.archived_at) FROM wh_archive_object_copies c " +
      "JOIN wh_archive_manifest m USING (stream_id, first_version) WHERE c.stream_id = @stream", new { stream }))
      .IsTrue().Because("the write verified the object when it archived it");
  }

  [Test]
  public async Task RemovingAnObject_QueuesItsDeletionInEveryLocationThatHoldsACopy_InTheSameTransactionAsync() {
    var stream = await _archivedStreamAsync();
    await using var connection = await _openAsync();
    var home = await _locationAsync(connection, "primary");
    var replica = await _locationAsync(connection, "replica");
    await _manifestRowAsync(connection, stream, 1, home, "a");
    await connection.ExecuteAsync(
      "INSERT INTO wh_archive_object_copies (stream_id, first_version, location_id, relative_path, sha256) VALUES (@stream, 1, @replica, 'a', @sha)",
      new { stream, replica, sha = SHA });

    await using (var rolledBack = await connection.BeginTransactionAsync()) {
      await connection.ExecuteAsync("DELETE FROM wh_archive_manifest WHERE stream_id = @stream", new { stream }, rolledBack);
      await rolledBack.RollbackAsync();
    }
    await Assert.That(await _queuedAsync(connection, stream)).IsEmpty().Because("a removal that rolls back queues nothing");

    await connection.ExecuteAsync("DELETE FROM wh_archive_manifest WHERE stream_id = @stream", new { stream });

    await Assert.That(await _queuedAsync(connection, stream)).IsEquivalentTo([$"{home}|a", $"{replica}|a"]);
    await Assert.That(await _copiesAsync(connection, stream)).IsEmpty();
  }

  [Test]
  public async Task Purge_QueuesEveryReplicasCopy_ByTheCascadeFromTheLifecycleRowAsync() {
    var stream = await _archivedStreamAsync();
    await using var connection = await _openAsync();
    var home = await _locationAsync(connection, "primary");
    var replica = await _locationAsync(connection, "replica");
    await _manifestRowAsync(connection, stream, 1, home, "a");
    await connection.ExecuteAsync(
      "INSERT INTO wh_archive_object_copies (stream_id, first_version, location_id, relative_path, sha256) VALUES (@stream, 1, @replica, 'a', @sha)",
      new { stream, replica, sha = SHA });

    await connection.ExecuteAsync("DELETE FROM wh_stream_lifecycle WHERE stream_id = @stream", new { stream });

    await Assert.That(await _queuedAsync(connection, stream)).IsEquivalentTo([$"{home}|a", $"{replica}|a"]);
  }

  [Test]
  public async Task Merge_MovesEveryCopy_KeepsOneOfAnObjectHeldInBoth_QueuesNothing_AndTheSurvivorIsInSyncUnlessBothBackfillAsync() {
    var stream = await _archivedStreamAsync();
    await using var connection = await _openAsync();
    var from = await _locationAsync(connection, "old");
    var to = await _locationAsync(connection, "new");
    await _manifestRowAsync(connection, stream, 1, from, "a");
    await _manifestRowAsync(connection, stream, 2, from, "b");
    // The object at version 1 is held in both; the target is a replica still being filled.
    await connection.ExecuteAsync(
      "INSERT INTO wh_archive_object_copies (stream_id, first_version, location_id, relative_path, sha256) VALUES (@stream, 1, @to, 'a', @sha)",
      new { stream, to, sha = SHA });
    await connection.ExecuteAsync("UPDATE wh_archive_locations SET backfilling = true WHERE location_id = @to", new { to });

    await connection.ExecuteAsync("SELECT _wh_merge_archive_location(@from, @to)", new { from, to });

    await Assert.That(await _copiesAsync(connection, stream)).IsEquivalentTo([$"1|{to}|a|{SHA}|true", $"2|{to}|b|{SHA}|true"]);
    await Assert.That(await _queuedAsync(connection, stream)).IsEmpty()
      .Because("the copy dropped is the same object in what is now the same location: deleting it would delete the live one");
    await Assert.That(await connection.ExecuteScalarAsync<bool>("SELECT backfilling FROM wh_archive_locations WHERE location_id = @to", new { to }))
      .IsFalse().Because("the merged location held everything, so the survivor does too");
  }

  [Test]
  public async Task Register_ANewReplica_IsBackfillingWhenTheArchiveHoldsObjects_InSyncWhenItHoldsNone_AndIsFoundAgainAsync() {
    await using var connection = await _openAsync();
    const string sql = "SELECT replica_location_id, is_backfilling, is_paused, was_created FROM wh_register_archive_replica('memory', 'memory://account', 'default', @container)";

    var (_, firstBackfilling, _, firstCreated) =
      await connection.QuerySingleAsync<(long Id, bool Backfilling, bool Paused, bool Created)>(sql, new { container = "first" });
    await Assert.That(firstBackfilling).IsFalse().Because("an archive that holds no object has nothing to fill");
    await Assert.That(firstCreated).IsTrue();

    var stream = await _archivedStreamAsync();
    await _manifestRowAsync(connection, stream, 1, await _locationAsync(connection, "primary"), "a");

    var (addedId, addedBackfilling, addedPaused, _) =
      await connection.QuerySingleAsync<(long Id, bool Backfilling, bool Paused, bool Created)>(sql, new { container = "LATER " });
    await Assert.That(addedBackfilling).IsTrue().Because("a replica added after archiving ran has every earlier object to fill");
    await Assert.That(addedPaused).IsFalse();
    var (againId, _, _, againCreated) =
      await connection.QuerySingleAsync<(long Id, bool Backfilling, bool Paused, bool Created)>(sql, new { container = "later" });
    await Assert.That(againId).IsEqualTo(addedId).Because("registration finds the location by its normalized form");
    await Assert.That(againCreated).IsFalse();
    await Assert.That(await connection.ExecuteScalarAsync<bool>(
      "SELECT replica_state_changed_at IS NOT NULL FROM wh_archive_locations WHERE location_id = @id", new { id = addedId })).IsTrue();
  }

  [Test]
  public async Task FinishBackfill_OnlyOnceEveryObjectHasAVerifiedCopy_AndAfterAWriteHoldingTheLocationCommitsAsync() {
    var stream = await _archivedStreamAsync();
    await using var connection = await _openAsync();
    var home = await _locationAsync(connection, "primary");
    var replica = await connection.ExecuteScalarAsync<long>(
      "SELECT replica_location_id FROM wh_register_archive_replica('memory', 'memory://account', 'default', 'replica')");
    await _manifestRowAsync(connection, stream, 1, home, "a");
    await connection.ExecuteAsync("UPDATE wh_archive_locations SET backfilling = true WHERE location_id = @replica", new { replica });
    const string finish = "SELECT wh_finish_archive_replica_backfill(@replica)";

    await Assert.That(await connection.ExecuteScalarAsync<bool>(finish, new { replica })).IsFalse().Because("the object has no copy there");

    await connection.ExecuteAsync(
      "INSERT INTO wh_archive_object_copies (stream_id, first_version, location_id, relative_path, sha256, verified_at) VALUES (@stream, 1, @replica, 'a', @sha, NULL)",
      new { stream, replica, sha = SHA });
    await Assert.That(await connection.ExecuteScalarAsync<bool>(finish, new { replica })).IsFalse().Because("a copy that failed its check is not a copy");
    await connection.ExecuteAsync("UPDATE wh_archive_object_copies SET verified_at = NOW() WHERE location_id = @replica", new { replica });

    // A write holds the location (FOR SHARE) while it adds an object the replica lacks: the finish waits for it.
    await using var writer = await _openAsync();
    await using var write = await writer.BeginTransactionAsync();
    await writer.ExecuteAsync("SELECT 1 FROM wh_archive_locations WHERE location_id = @replica FOR SHARE", new { replica }, write);
    await _manifestRowAsync(writer, stream, 2, home, "b");
    await using var finisher = await _openAsync();
    var finisherPid = finisher.ProcessID;
    var finishing = finisher.ExecuteScalarAsync<bool>(finish, new { replica });
    await _waitUntilBlockedAsync(connection, finisherPid);
    await write.CommitAsync();

    await Assert.That(await finishing).IsFalse().Because("the object the write added is seen once the write commits");
    await connection.ExecuteAsync(
      "INSERT INTO wh_archive_object_copies (stream_id, first_version, location_id, relative_path, sha256) VALUES (@stream, 2, @replica, 'b', @sha)",
      new { stream, replica, sha = SHA });
    await Assert.That(await connection.ExecuteScalarAsync<bool>(finish, new { replica })).IsTrue();
    await Assert.That(await connection.ExecuteScalarAsync<bool>("SELECT backfilling FROM wh_archive_locations WHERE location_id = @replica", new { replica }))
      .IsFalse();
    await Assert.That(await connection.ExecuteScalarAsync<bool>(finish, new { replica })).IsFalse().Because("a replica already in sync has nothing to finish");
  }

  // Waits on the exact signal: the backend is waiting on a lock.
  private static async Task _waitUntilBlockedAsync(NpgsqlConnection observer, int pid) {
    while (!await observer.ExecuteScalarAsync<bool>(
        "SELECT COALESCE(bool_or(wait_event_type = 'Lock'), false) FROM pg_stat_activity WHERE pid = @pid", new { pid })) {
      await Task.Yield();
    }
  }
}
