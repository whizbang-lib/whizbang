// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// <para>
/// Integration tests for the associations-set hash drift detection added to
/// EnsureWhizbangDatabaseInitializedAsync. These lock in that adding or removing
/// an Apply(TEvent) method on a perspective re-syncs wh_message_associations on
/// the next startup, even when the perspective table DDL didn't change.
/// </para>
/// <para>
/// Tests simulate "code changed since last init" by mutating the stored hash row
/// (or the wh_message_associations rows) directly, since C# perspectives in the
/// test assembly are fixed at compile time.
/// </para>
/// </summary>
[Category("Integration")]
[Category("Shard2")]
public class MessageAssociationsHashSyncTests : EFCoreTestBase {

  private const string ServiceName = "Whizbang.Data.EFCore.Postgres.Tests";
  private const string HashFileName = "associations:WorkCoordinationDbContext";

  // ════════════════════════════════════════════════════════════════════════
  // Baseline: the hash row lands on the very first init.
  // ════════════════════════════════════════════════════════════════════════

  [Test]
  public async Task FirstInit_WritesAssociationHashRowAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();

    var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
      $"SELECT content_hash, owner FROM wh_schema_migrations WHERE file_name = '{HashFileName}'");

    await Assert.That((object?)row).IsNotNull()
      .Because("First init must record a wh_schema_migrations row with owner='association' so subsequent startups can short-circuit");
    var dict = (IDictionary<string, object?>)row!;
    await Assert.That((string?)dict["owner"]).IsEqualTo("association");
    await Assert.That((string?)dict["content_hash"]).IsNotEmpty();
  }

  // ════════════════════════════════════════════════════════════════════════
  // Add: simulate "new Apply method was added since last init" by wiping the
  // hash row and removing a known association — re-init must re-add the row.
  // ════════════════════════════════════════════════════════════════════════

  [Test]
  public async Task StaleHash_TriggersReRegistration_AddsMissingAssociationAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();

    // Simulate drift: wipe the hash row and delete a known association.
    // The stored hash going missing is the canonical "DB was last touched by an
    // older build that didn't track this" state.
    await conn.ExecuteAsync(
      $"DELETE FROM wh_schema_migrations WHERE file_name = '{HashFileName}'");
    await conn.ExecuteAsync(@"
      DELETE FROM wh_message_associations
      WHERE message_type LIKE '%ActionTestCreatedEvent%'
        AND service_name = '" + ServiceName + "'");

    var missing = await conn.QueryFirstOrDefaultAsync<dynamic>(
      "SELECT * FROM wh_message_associations WHERE message_type LIKE '%ActionTestCreatedEvent%'");
    await Assert.That((object?)missing).IsNull()
      .Because("Precondition: the row must be absent before re-init");

    // Re-run init — should detect missing hash row and re-register
    await using var dbContext = CreateDbContext();
    await dbContext.EnsureWhizbangDatabaseInitializedAsync(logger: null);

    var restored = await conn.QueryFirstOrDefaultAsync<dynamic>(
      "SELECT * FROM wh_message_associations WHERE message_type LIKE '%ActionTestCreatedEvent%'");
    await Assert.That((object?)restored).IsNotNull()
      .Because("Missing hash row must trigger Step 5 re-registration and restore the deleted association");

    var hashRow = await conn.QueryFirstOrDefaultAsync<dynamic>(
      $"SELECT content_hash FROM wh_schema_migrations WHERE file_name = '{HashFileName}'");
    await Assert.That((object?)hashRow).IsNotNull()
      .Because("Hash row must be upserted after successful re-registration");
  }

  // ════════════════════════════════════════════════════════════════════════
  // Remove: simulate "an Apply method was removed" by inserting an orphan row
  // and wiping the hash — re-init must delete the orphan via Step 5's DELETE.
  // ════════════════════════════════════════════════════════════════════════

  [Test]
  public async Task StaleHash_TriggersReRegistration_DeletesOrphanAssociationAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();

    await conn.ExecuteAsync(
      $"DELETE FROM wh_schema_migrations WHERE file_name = '{HashFileName}'");
    await conn.ExecuteAsync(@"
      INSERT INTO wh_message_associations
        (message_type, association_type, target_name, service_name, created_at, updated_at)
      VALUES
        ('GhostEventThatNoLongerExists', 'perspective',
         'Whizbang.Data.EFCore.Postgres.Tests.Perspectives.ActionTestPerspective',
         '" + ServiceName + "', NOW(), NOW())");

    var orphanBefore = await conn.QueryFirstOrDefaultAsync<dynamic>(
      "SELECT * FROM wh_message_associations WHERE message_type = 'GhostEventThatNoLongerExists'");
    await Assert.That((object?)orphanBefore).IsNotNull()
      .Because("Precondition: the orphan row must exist before re-init");

    await using var dbContext = CreateDbContext();
    await dbContext.EnsureWhizbangDatabaseInitializedAsync(logger: null);

    var orphanAfter = await conn.QueryFirstOrDefaultAsync<dynamic>(
      "SELECT * FROM wh_message_associations WHERE message_type = 'GhostEventThatNoLongerExists'");
    await Assert.That((object?)orphanAfter).IsNull()
      .Because("Re-init with drifted hash must prune orphaned associations");
  }

  // ════════════════════════════════════════════════════════════════════════
  // Idempotency: second init with matching hash must NOT touch associations.
  // ════════════════════════════════════════════════════════════════════════

  [Test]
  public async Task HashMatch_SkipsStep5_LeavesUpdatedAtUnchangedAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();

    var firstCreatedAt = await conn.QueryFirstAsync<DateTime>(@"
      SELECT updated_at FROM wh_message_associations
      WHERE service_name = '" + ServiceName + @"'
      ORDER BY message_type LIMIT 1");

    // Sleep substitute — drive the DB clock forward by issuing a trivial statement.
    // We just need two separate points-in-time in wh_schema_migrations to tell if
    // Step 5 re-touched the row. No Task.Delay (per project test-timing rules).
    await conn.ExecuteAsync("SELECT pg_sleep(0.01)");

    await using var dbContext = CreateDbContext();
    await dbContext.EnsureWhizbangDatabaseInitializedAsync(logger: null);

    var secondUpdatedAt = await conn.QueryFirstAsync<DateTime>(@"
      SELECT updated_at FROM wh_message_associations
      WHERE service_name = '" + ServiceName + @"'
      ORDER BY message_type LIMIT 1");

    await Assert.That(secondUpdatedAt).IsEqualTo(firstCreatedAt)
      .Because("When the associations hash is unchanged, Step 5 must skip and leave updated_at alone");
  }

  // ════════════════════════════════════════════════════════════════════════
  // service_name scoping: a different service's rows must be preserved when
  // this service re-registers. Defense-in-depth in case a schema is shared.
  // ════════════════════════════════════════════════════════════════════════

  [Test]
  public async Task ReRegistration_PreservesRowsFromOtherServicesAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();

    await conn.ExecuteAsync(@"
      INSERT INTO wh_message_associations
        (message_type, association_type, target_name, service_name, created_at, updated_at)
      VALUES
        ('OtherServiceEvent', 'perspective', 'OtherServicePerspective',
         'SomeOtherService', NOW(), NOW())");

    // Simulate drift on THIS service so Step 5 runs
    await conn.ExecuteAsync(
      $"DELETE FROM wh_schema_migrations WHERE file_name = '{HashFileName}'");

    await using var dbContext = CreateDbContext();
    await dbContext.EnsureWhizbangDatabaseInitializedAsync(logger: null);

    var otherService = await conn.QueryFirstOrDefaultAsync<dynamic>(@"
      SELECT * FROM wh_message_associations
      WHERE service_name = 'SomeOtherService'
        AND message_type = 'OtherServiceEvent'");

    await Assert.That((object?)otherService).IsNotNull()
      .Because("Step 5's orphan DELETE must be scoped to the calling service_name and leave other services' rows alone");
  }

  // ════════════════════════════════════════════════════════════════════════
  // Cascade cleanup: pending wh_perspective_events rows for a removed
  // association must be cleared; non-pending rows must be preserved (audit).
  // ════════════════════════════════════════════════════════════════════════

  [Test]
  public async Task RemovedAssociation_ClearsPendingPerspectiveEventsOnlyAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();

    const string OrphanPerspectiveName =
      "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.OrphanPerspective";
    // Canonical "TypeName, AssemblyName" form — normalize_event_type passes this through
    // unchanged, so wh_message_associations.normalized_message_type and
    // wh_event_store.event_type end up equal and the cascade JOIN matches.
    const string OrphanMessageType = "Whizbang.Tests.GhostRemovedEvent, Whizbang.Tests";

    var streamId = Guid.NewGuid();
    var pendingEventId = Guid.NewGuid();
    var completedEventId = Guid.NewGuid();
    var pendingWorkId = Guid.NewGuid();
    var completedWorkId = Guid.NewGuid();

    await conn.ExecuteAsync(
      $"DELETE FROM wh_schema_migrations WHERE file_name = '{HashFileName}'");
    await conn.ExecuteAsync(@"
      INSERT INTO wh_message_associations
        (message_type, association_type, target_name, service_name,
         normalized_message_type, created_at, updated_at)
      VALUES
        ('" + OrphanMessageType + "', 'perspective', '" + OrphanPerspectiveName + @"',
         '" + ServiceName + "', '" + OrphanMessageType + "', NOW(), NOW())");
    // Two separate events so the (stream_id, perspective_name, event_id) uniqueness on
    // wh_perspective_events doesn't trip — we need one pending row and one completed row.
    await conn.ExecuteAsync(@"
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type,
         version, created_at)
      VALUES
        ('" + pendingEventId + "', '" + streamId + "', '" + streamId + @"',
         'TestAggregate', '" + OrphanMessageType + @"',
         1, NOW()),
        ('" + completedEventId + "', '" + streamId + "', '" + streamId + @"',
         'TestAggregate', '" + OrphanMessageType + @"',
         2, NOW())");
    await conn.ExecuteAsync(@"
      INSERT INTO wh_perspective_events
        (event_work_id, stream_id, perspective_name, event_id, status, attempts, created_at)
      VALUES
        ('" + pendingWorkId + "', '" + streamId + "', '" + OrphanPerspectiveName + @"',
         '" + pendingEventId + @"', 0, 0, NOW()),
        ('" + completedWorkId + "', '" + streamId + "', '" + OrphanPerspectiveName + @"',
         '" + completedEventId + "', 2, 0, NOW())");

    await using var dbContext = CreateDbContext();
    await dbContext.EnsureWhizbangDatabaseInitializedAsync(logger: null);

    var pending = await conn.QueryFirstOrDefaultAsync<dynamic>(
      $"SELECT * FROM wh_perspective_events WHERE event_work_id = '{pendingWorkId}'");
    var completed = await conn.QueryFirstOrDefaultAsync<dynamic>(
      $"SELECT * FROM wh_perspective_events WHERE event_work_id = '{completedWorkId}'");

    await Assert.That((object?)pending).IsNull()
      .Because("Pending (status=0) perspective_events rows for a removed association must be cleaned up");
    await Assert.That((object?)completed).IsNotNull()
      .Because("Non-pending (status!=0) perspective_events rows must be preserved as audit state");
  }

  // ════════════════════════════════════════════════════════════════════════
  // Rename: a type renamed through its ledger is not a removed one. Work queued
  // under the former name is still this perspective's work, and an event that
  // arrives under it (an older sender) must still be queued.
  // ════════════════════════════════════════════════════════════════════════

  [Test]
  public async Task RenamedType_KeepsItsFormerNamesAssociation_AndTheWorkQueuedUnderItAsync() {
    const string former = "Legacy.Contracts.ActionTestCreatedEvent";
    var stored = TypeNameFormatter.FormatFormerName(typeof(ActionTestCreatedEvent), former);
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var perspective = await conn.QueryFirstAsync<string>(
      "SELECT target_name FROM wh_message_associations WHERE association_type = 'perspective' "
      + $"AND message_type LIKE '%ActionTestCreatedEvent%' AND service_name = '{ServiceName}' ORDER BY target_name LIMIT 1");
    var stream = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();
    var workId = Guid.CreateVersion7();
    // The state the release before the rename leaves: its association, a stored event and its queued work.
    await conn.ExecuteAsync($"DELETE FROM wh_schema_migrations WHERE file_name = '{HashFileName}'");
    await conn.ExecuteAsync(
      "INSERT INTO wh_message_associations (message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at) "
      + $"VALUES ('{stored}', 'perspective', '{perspective}', '{ServiceName}', '{stored}', NOW(), NOW())");
    await conn.ExecuteAsync(
      "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at) "
      + $"VALUES ('{eventId}', '{stream}', '{stream}', 'TestAggregate', '{stored}', 1, NOW())");
    await conn.ExecuteAsync(
      "INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, status, attempts, created_at) "
      + $"VALUES ('{workId}', '{stream}', '{perspective}', '{eventId}', 0, 0, NOW())");

    await using var provider = new ServiceCollection()
      .AddSingleton<IMessageTypeCatalog>(new RenamedCatalog(former)).BuildServiceProvider();
    await using var dbContext = CreateDbContext();
    await dbContext.EnsureWhizbangDatabaseInitializedAsync(serviceProvider: provider);

    var work = await conn.QueryFirstAsync<long>($"SELECT COUNT(*) FROM wh_perspective_events WHERE event_work_id = '{workId}'");
    var associations = await conn.QueryFirstAsync<long>(
      $"SELECT COUNT(*) FROM wh_message_associations WHERE normalized_message_type = '{stored}' AND target_name = '{perspective}'");
    using (Assert.Multiple()) {
      await Assert.That(work).IsEqualTo(1L)
        .Because("the event was waiting to be applied; a rename must not drop it from the read model");
      await Assert.That(associations).IsEqualTo(1L)
        .Because("an older sender still emits the former name, and events are queued by the association that names them");
    }
  }

  /// <summary>
  /// A service that has not been released since the rename still sends the former name. Its event is stored through the
  /// normal receive path and queued for the perspective, in the same way as one sent under the current name.
  /// </summary>
  [Test]
  public async Task AnEventReceivedUnderAFormerName_IsStoredAsSent_AndQueuedForThePerspectiveAsync() {
    const string former = "Legacy.Contracts.ReceivedActionTestCreatedEvent";
    var current = TypeNameFormatter.Format(typeof(ActionTestCreatedEvent));
    var stored = TypeNameFormatter.FormatFormerName(typeof(ActionTestCreatedEvent), former);
    await using var provider = new ServiceCollection()
      .AddSingleton<IMessageTypeCatalog>(new RenamedCatalog(former)).BuildServiceProvider();
    await using var dbContext = CreateDbContext();
    await dbContext.EnsureWhizbangDatabaseInitializedAsync(serviceProvider: provider);
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var instance = Guid.CreateVersion7();
    var underFormer = DrainStorePassFixture.Received(Guid.CreateVersion7()) with { MessageType = stored };
    var underCurrent = DrainStorePassFixture.Received(Guid.CreateVersion7()) with { MessageType = current };

    await DrainStorePassFixture.StoreAsync(dbContext, conn, underFormer, underCurrent);
    await DrainStorePassFixture.LeaseAsync(conn, instance, underFormer, underCurrent);
    await DrainStorePassFixture.FetchStoredAsync(conn, instance, underFormer.StreamId!.Value, underCurrent.StreamId!.Value);

    var queuedForCurrent = await _perspectivesQueuedAsync(conn, underCurrent.MessageId);
    using (Assert.Multiple()) {
      await Assert.That(queuedForCurrent).IsNotEmpty().Because("otherwise nothing here queues work and the comparison proves nothing");
      await Assert.That(await _perspectivesQueuedAsync(conn, underFormer.MessageId)).IsEquivalentTo(queuedForCurrent);
      await Assert.That(await conn.QueryFirstAsync<string>($"SELECT event_type FROM wh_event_store WHERE event_id = '{underFormer.MessageId}'"))
        .IsEqualTo(stored).Because("the name a sender used is what is stored");
    }
  }

  /// <summary>
  /// #3374: an event this service only has a local type for, received through the normal path: stored as its sender sent it,
  /// and queued for every perspective that applies the local type.
  /// </summary>
  [Test]
  public async Task AnEventALocalTypeRepresents_IsStoredAsSent_AndQueuedForThePerspectiveAsync() {
    const string sent = "Elsewhere.Associations.ActionCreated, Elsewhere.Contracts";
    await using var dbContext = CreateDbContext();
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var instance = Guid.CreateVersion7();
    var represented = DrainStorePassFixture.Received(Guid.CreateVersion7()) with { MessageType = sent };
    var local = DrainStorePassFixture.Received(Guid.CreateVersion7()) with { MessageType = TypeNameFormatter.Format(typeof(ActionTestCreatedEvent)) };

    await DrainStorePassFixture.StoreAsync(dbContext, conn, represented, local);
    await DrainStorePassFixture.LeaseAsync(conn, instance, represented, local);
    await DrainStorePassFixture.FetchStoredAsync(conn, instance, represented.StreamId!.Value, local.StreamId!.Value);

    var queuedForLocal = await _perspectivesQueuedAsync(conn, local.MessageId);
    using (Assert.Multiple()) {
      await Assert.That(queuedForLocal).IsNotEmpty().Because("otherwise nothing here queues work and the comparison proves nothing");
      await Assert.That(await _perspectivesQueuedAsync(conn, represented.MessageId)).IsEquivalentTo(queuedForLocal);
      await Assert.That(await conn.QueryFirstAsync<string>($"SELECT event_type FROM wh_event_store WHERE event_id = '{represented.MessageId}'")).IsEqualTo(sent);
    }
  }

  private static async Task<List<string>> _perspectivesQueuedAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT perspective_name FROM wh_perspective_events WHERE event_id = @e ORDER BY 1";
    cmd.Parameters.AddWithValue("e", eventId);
    var names = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      names.Add(reader.GetString(0));
    }
    return names;
  }

  private sealed class RenamedCatalog(string formerName) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [
      new MessageTypeCatalogEntry(typeof(ActionTestCreatedEvent),
        TypeNameFormatter.GetFullName(TypeNameFormatter.Format(typeof(ActionTestCreatedEvent))), "event", null) {
        FormerNames = [formerName],
      },
    ];
  }
}
