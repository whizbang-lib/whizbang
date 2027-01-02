// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Type registry, lifecycle and cursor operations on the Dapper driver, with the contract the EF Core driver keeps: the
/// type-definition catalog, its lineage and its reconcile claim, the ephemeral drift count and snapshot targets, the
/// cursor batch and rewind reads, the local service id, and the lifecycle completion marker with the orphan
/// reconciliation it closes (#2051).
/// </summary>
/// <remarks>
/// <para>
/// This coordinator inherited the interface's inert defaults for every one of them, so on this driver the
/// type-definition reconciler saw an empty catalog, a reclassification reported no drift, no ephemeral body was ever
/// snapshotted ahead of its reap, a cursor flagged for a rewind was never rewound, the service read as having no id, and
/// no orphaned lifecycle was ever replayed. Each member now runs the statement in <c>CoordinatorCatalogSql</c> or
/// <c>OrphanedLifecycleEventsSql</c>, which the EF Core coordinator runs too.
/// </para>
/// <para>
/// Twins on the EF Core driver: <c>TypeDefinitionReconcilerTests</c>, <c>EphemeralReclassifyCoordinatorTests</c>,
/// <c>EphemeralSnapshotTargetSqlTests</c>, <c>GetPerspectiveCursorsCommitSequenceTests</c>,
/// <c>EFCoreWorkCoordinatorLifecycleAndJanitorTests</c>. Design choice documented at data/drivers#dapper-coordinator-parity.
/// </para>
/// </remarks>
/// <docs>data/drivers#dapper-coordinator-parity</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.FleetAndCatalog.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/CoordinatorCatalogSql.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/OrphanedLifecycleEventsSql.cs</code-under-test>
[Category("Integration")]
public class DapperLifecycleAndCatalogTests : PostgresTestBase {
  private const string EVENT_TYPE = "Whizbang.Tests.DapperLifecycleEvent";
  private const string PERSPECTIVE = "Whizbang.Tests.DapperLifecycleProjection";

  [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1859:Use concrete types when possible for improved performance", Justification = "Deliberate: the interface is what the workers call through, so an unimplemented member reaches its default here as it does there.")]
  private IWorkCoordinator _coordinator() =>
    new DapperWorkCoordinator(ConnectionString, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  [Test]
  public async Task TypeDefinitions_RegisterReadRelateAndClaimTheReconcileAsync() {
    var coordinator = _coordinator();

    var first = await coordinator.RegisterTypeDefinitionAsync(EVENT_TYPE, "aa", "bb", 1);
    var same = await coordinator.RegisterTypeDefinitionAsync(EVENT_TYPE, "aa", "bb", 1);
    var changed = await coordinator.RegisterTypeDefinitionAsync(EVENT_TYPE, "aa", "cc", 2);
    await coordinator.RecordDefinitionLineageAsync(first.DefinitionId, changed.DefinitionId, DefinitionRelationship.SchemaUpgradedTo, "migration-1");
    var catalog = await coordinator.GetTypeDefinitionsAsync();

    await Assert.That(first.IsNew).IsTrue();
    await Assert.That(same.IsNew).IsFalse().Because("the same fingerprints resolve to the definition already registered");
    await Assert.That(same.DefinitionId).IsEqualTo(first.DefinitionId);
    await Assert.That(changed.IsNew).IsTrue();
    await Assert.That(changed.PreviousDefinitionId).IsEqualTo(first.DefinitionId);
    await Assert.That(catalog.Count).IsGreaterThanOrEqualTo(1);
    await Assert.That(catalog.Single(d => d.DefinitionId == changed.DefinitionId).SchemaHashHex).IsEqualTo("cc");
    await Assert.That(await _scalarAsync<long>(
        "SELECT count(*) FROM wh_definition_lineage WHERE from_definition_id = @from AND to_definition_id = @to AND migration_ref = 'migration-1'",
        new { from = first.DefinitionId, to = changed.DefinitionId }))
      .IsEqualTo(1L);
    await Assert.That(await coordinator.TryClaimTypeDefinitionReconcileAsync(TimeSpan.FromHours(1))).IsTrue();
    await Assert.That(await coordinator.TryClaimTypeDefinitionReconcileAsync(TimeSpan.FromHours(1))).IsFalse();
  }

  [Test]
  public async Task CountSourcedEventsForTypes_CountsOnlyTheNotYetEphemeralHistoryAsync() {
    var coordinator = _coordinator();
    await _commitAsync(Guid.NewGuid(), Guid.NewGuid(), EVENT_TYPE, flags: 0);
    await _commitAsync(Guid.NewGuid(), Guid.NewGuid(), EVENT_TYPE, flags: 0);
    await _commitAsync(Guid.NewGuid(), Guid.NewGuid(), EVENT_TYPE, flags: 8);

    await Assert.That(await coordinator.CountSourcedEventsForTypesAsync([EVENT_TYPE])).IsEqualTo(2L);
    await Assert.That(await coordinator.CountSourcedEventsForTypesAsync([])).IsEqualTo(0L);
  }

  [Test]
  public async Task EphemeralPairsNeedingSnapshot_NamesAConsumedBodyPastItsGraceThatNoSnapshotCoversAsync() {
    var coordinator = _coordinator();
    var stream = Guid.NewGuid();
    var eventId = Guid.NewGuid();
    await _commitAsync(eventId, stream, EVENT_TYPE, flags: 8);
    await _executeAsync("DELETE FROM wh_perspective_events WHERE stream_id = @stream", new { stream });
    await _executeAsync("UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 hour' WHERE event_id = @eventId", new { eventId });
    await _associateAsync();
    await _cursorAsync(stream, eventId, status: 0);

    var targets = await coordinator.GetEphemeralPairsNeedingSnapshotAsync();

    await Assert.That(targets).IsEquivalentTo([new EphemeralSnapshotTarget(stream, PERSPECTIVE, eventId, BoundaryEventId: eventId)])
      .Because("the body is ephemeral, consumed, past its grace, and no snapshot covers its version");
  }

  [Test]
  public async Task EphemeralPairsNeedingSnapshot_APairWhoseRowThePerspectivePurged_IsNotATargetAsync() {
    // #2294: a purged row has nothing to snapshot; the pair was selected again on every cycle. Same SQL as the EF Core
    // driver (CoordinatorCatalogSql), proved here on this driver's connection.
    var coordinator = _coordinator();
    var stream = Guid.NewGuid();
    var eventId = Guid.NewGuid();
    await _commitAsync(eventId, stream, EVENT_TYPE, flags: 8);
    await _executeAsync("DELETE FROM wh_perspective_events WHERE stream_id = @stream", new { stream });
    await _executeAsync("UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 hour' WHERE event_id = @eventId", new { eventId });
    await _associateAsync();
    await _cursorAsync(stream, eventId, status: 0);
    await _executeAsync(
      "INSERT INTO wh_stream_purge_markers (stream_id, perspective_name, purge_event_id) VALUES (@stream, @perspective, @eventId)",
      new { stream, perspective = PERSPECTIVE, eventId });

    var targets = await coordinator.GetEphemeralPairsNeedingSnapshotAsync();

    await Assert.That(targets).IsEmpty()
      .Because("the perspective purged the row, which covers the stream's bodies without a snapshot");
  }

  [Test]
  public async Task EphemeralPairsNeedingSnapshot_AReadModelThatKeepsNoRewindFloor_IsNotATargetAsync() {
    // #2295: a perspective that applies only ephemeral events (the no_rewind_floor marker) is never bootstrapped for the
    // reap. Same SQL as the EF Core driver, proved here on this driver's connection.
    var coordinator = _coordinator();
    var stream = Guid.NewGuid();
    var eventId = Guid.NewGuid();
    await _commitAsync(eventId, stream, EVENT_TYPE, flags: 8);
    await _executeAsync("DELETE FROM wh_perspective_events WHERE stream_id = @stream", new { stream });
    await _executeAsync("UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 hour' WHERE event_id = @eventId", new { eventId });
    await _associateAsync();
    await _cursorAsync(stream, eventId, status: 0);
    await _executeAsync(
      "INSERT INTO wh_message_associations (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at) " +
      "VALUES (gen_random_uuid(), @perspective, @marker, @perspective, 'test', @perspective, NOW(), NOW())",
      new { perspective = PERSPECTIVE, marker = Whizbang.Core.Perspectives.EphemeralRewindFloor.NO_FLOOR_ASSOCIATION_TYPE });

    var targets = await coordinator.GetEphemeralPairsNeedingSnapshotAsync();

    await Assert.That(targets).IsEmpty().Because("the read model keeps no rewind floor, so no snapshot is taken for the reap");
  }

  [Test]
  public async Task Cursors_AreReadInABatch_AndThoseFlaggedForARewindAreListedAsync() {
    var coordinator = _coordinator();
    var stream = Guid.NewGuid();
    var eventId = Guid.NewGuid();
    await _commitAsync(eventId, stream, EVENT_TYPE, flags: 0);
    await _cursorAsync(stream, eventId, status: 32, trigger: eventId);
    await _executeAsync("UPDATE wh_event_store SET commit_sequence = 7 WHERE event_id = @eventId", new { eventId });

    var none = await coordinator.GetPerspectiveCursorsBatchAsync([]);
    var batch = await coordinator.GetPerspectiveCursorsBatchAsync([stream]);
    var rewinds = await coordinator.GetCursorsRequiringRewindAsync();

    await Assert.That(none).IsEmpty();
    await Assert.That(batch.Count).IsEqualTo(1);
    await Assert.That(batch[0].PerspectiveName).IsEqualTo(PERSPECTIVE);
    await Assert.That(batch[0].LastEventId).IsEqualTo(eventId);
    await Assert.That(batch[0].LastCommitSequence).IsEqualTo(7L)
      .Because("the commit sequence of the cursor's last event warms the cursor cache's inversion check");
    await Assert.That(rewinds).IsEquivalentTo([new RewindCursorInfo(stream, PERSPECTIVE, eventId, eventId)]);
  }

  [Test]
  public async Task AFlagWithNoQueuedWork_IsCarried_ByQueueingItsTriggerAsync() {
    var coordinator = _coordinator();
    var stream = Guid.NewGuid();
    var eventId = Guid.NewGuid();
    await _commitAsync(eventId, stream, EVENT_TYPE, flags: 0);
    await _executeAsync("DELETE FROM wh_perspective_events WHERE stream_id = @stream", new { stream });
    await _cursorAsync(stream, eventId, status: 2 | 32, trigger: eventId);
    await _associateAsync();

    var carry = await coordinator.CarryFlaggedRewindsAsync(10, TimeSpan.FromHours(1));

    await Assert.That(carry).IsEqualTo(new FlaggedRewindCarry(1, 0));
    await Assert.That(await _scalarAsync<long>(
      "SELECT COUNT(*) FROM wh_perspective_events WHERE stream_id = @stream AND event_id = @eventId AND processed_at IS NULL",
      new { stream, eventId })).IsEqualTo(1L).Because("the trigger is queued, so a drain pair forms and rewinds the cursor");
  }

  [Test]
  public async Task AnEmptyRewind_IsSettledWithItsRow_AndNotTwiceUnderAnOldGenerationAsync() {
    var coordinator = _coordinator();
    var queued = await _queuedEmptyRewindAsync();
    var stream = queued.StreamId;
    var generation = await _scalarAsync<long>("SELECT COALESCE(generation, 0) FROM wh_perspective_cursors WHERE stream_id = @stream", new { stream });
    var rewind = queued with { Generation = generation - 1 };

    var fenced = await coordinator.SettleEmptyRewindAsync(rewind);
    var settled = await coordinator.SettleEmptyRewindAsync(rewind with { Generation = generation });

    await Assert.That((fenced, settled)).IsEqualTo((false, true));
    await Assert.That(await _scalarAsync<long>("SELECT COUNT(*) FROM wh_perspective_events WHERE stream_id = @stream", new { stream })).IsEqualTo(0L);
    await Assert.That(await _scalarAsync<long>("SELECT COUNT(*) FROM wh_perspective_cursors WHERE stream_id = @stream AND (status & 32) = 0", new { stream }))
      .IsEqualTo(1L);
  }

  [Test]
  public async Task AnEmptyRewind_WithNoGeneration_IsNotFencedAsync() {
    var rewind = await _queuedEmptyRewindAsync();
    var stream = rewind.StreamId;

    await Assert.That(await _coordinator().SettleEmptyRewindAsync(rewind)).IsTrue()
      .Because("a reader that tracks no generation names none, and the store then compares none");

    await Assert.That(await _scalarAsync<long>("SELECT COUNT(*) FROM wh_perspective_events WHERE stream_id = @stream", new { stream })).IsEqualTo(0L);
    await Assert.That(await _scalarAsync<long>("SELECT COUNT(*) FROM wh_perspective_cursors WHERE stream_id = @stream AND (status & 32) = 0", new { stream }))
      .IsEqualTo(1L);
  }

  [Test]
  public async Task ARefusedRewind_IsSettledWithItsRow_AndNotUnderAnOldGenerationAsync() {
    var coordinator = _coordinator();
    var queued = await _queuedEmptyRewindAsync();
    var stream = queued.StreamId;
    var generation = await _scalarAsync<long>("SELECT COALESCE(generation, 0) FROM wh_perspective_cursors WHERE stream_id = @stream", new { stream });
    var rewind = new RefusedRewind(stream, queued.PerspectiveName, queued.TriggerEventId, queued.EventWorkIds, generation - 1);

    var fenced = await coordinator.SettleRefusedRewindAsync(rewind);
    var settled = await coordinator.SettleRefusedRewindAsync(rewind with { Generation = generation });

    await Assert.That((fenced, settled)).IsEqualTo((false, true));
    await Assert.That(await _scalarAsync<long>("SELECT COUNT(*) FROM wh_perspective_events WHERE stream_id = @stream", new { stream })).IsEqualTo(0L);
    await Assert.That(await _scalarAsync<long>("SELECT COUNT(*) FROM wh_perspective_cursors WHERE stream_id = @stream AND (status & 32) = 0", new { stream }))
      .IsEqualTo(1L);
  }

  /// <summary>A flagged cursor with its trigger queued and nothing for the perspective to replay, named with no generation.</summary>
  private async Task<EmptyRewind> _queuedEmptyRewindAsync() {
    var stream = Guid.NewGuid();
    var eventId = Guid.NewGuid();
    var workId = Guid.NewGuid();
    await _commitAsync(eventId, stream, EVENT_TYPE, flags: 0);
    await _executeAsync("DELETE FROM wh_perspective_events WHERE stream_id = @stream", new { stream });
    await _cursorAsync(stream, eventId, status: 2 | 32, trigger: eventId);
    await _executeAsync("""
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
      VALUES (@workId, @stream, @perspective, @eventId, 0, 1, 0, NOW())
      """, new { workId, stream, perspective = PERSPECTIVE, eventId });
    return new EmptyRewind(stream, PERSPECTIVE, eventId, [workId], Generation: null);
  }

  [Test]
  public async Task ThePostgresDriver_RegistersTheFlaggedRewindCarryStepAsync() {
    var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddWhizbangPostgres(
      ConnectionString, Whizbang.Data.Dapper.Postgres.Tests.Generated.WhizbangJsonContext.CreateOptions(), false, (string?)null, null);
    Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(services);
    await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
    await using var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateAsyncScope(provider);

    var steps = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
      .GetServices<Whizbang.Core.Workers.IMaintenanceStep>(scope.ServiceProvider)
      .OfType<Whizbang.Core.Workers.FlaggedRewindCarryStep>().ToList();

    await Assert.That(steps.Count).IsEqualTo(1).Because("a flag no queued work carries is carried in every Postgres host's maintenance cycle");
  }

  [Test]
  public async Task ThePostgresDriver_RegistersTheReplayOrderCatchUpStepAsync() {
    var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddWhizbangPostgres(
      ConnectionString, Whizbang.Data.Dapper.Postgres.Tests.Generated.WhizbangJsonContext.CreateOptions(), false, (string?)null, null);
    await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
    await using var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateAsyncScope(provider);

    var steps = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
      .GetServices<Whizbang.Core.Workers.IMaintenanceStep>(scope.ServiceProvider)
      .OfType<Whizbang.Data.Postgres.ReplayOrderCatchUpStep>().ToList();

    await Assert.That(steps.Count).IsEqualTo(1).Because("the transitional catch-up runs, declaring by default, in every Postgres host");
  }

  [Test]
  public async Task GetLocalServiceId_ReadsTheSeededServiceIdentityAsync() {
    var id = await _coordinator().GetLocalServiceIdAsync();

    await Assert.That(id).IsNotEqualTo(Guid.Empty);
    await Assert.That(id).IsEqualTo(await _scalarAsync<Guid>("SELECT service_id FROM wh_service_config"));
  }

  [Test]
  public async Task OrphanedLifecycles_AreFoundUntilTheirCompletionIsRecordedAsync() {
    var coordinator = _coordinator();
    var stream = Guid.NewGuid();
    var eventId = Guid.NewGuid();
    await _commitAsync(eventId, stream, EVENT_TYPE, flags: 0);
    await _cursorAsync(stream, eventId, status: 0);
    var expected = new Dictionary<string, IReadOnlyList<string>> { [EVENT_TYPE] = [PERSPECTIVE] };

    var now = await coordinator.GetDatabaseTimeAsync();
    var nothingExpected = await coordinator.OrphansOfTheLastAsync([], TimeSpan.FromHours(1));
    var noneExpectedCount = await coordinator.CountOrphanedLifecycleEventsAsync([], null, now);
    var orphaned = await coordinator.OrphansOfTheLastAsync(expected, TimeSpan.FromHours(1));
    var counted = await coordinator.CountOrphanedLifecycleEventsAsync(expected, now.AddHours(-1), now);
    var completedBefore = await coordinator.IsLifecycleCompletedAsync(eventId);
    await coordinator.RecordLifecycleCompletionAsync(eventId);
    await coordinator.RecordLifecycleCompletionAsync(eventId);
    var afterCompletion = await coordinator.OrphansOfTheLastAsync(expected, TimeSpan.FromHours(1));

    await Assert.That(nothingExpected).IsEmpty();
    await Assert.That((noneExpectedCount, counted)).IsEqualTo((0L, 1L));
    await Assert.That((completedBefore, await coordinator.IsLifecycleCompletedAsync(eventId))).IsEqualTo((false, true));
    await Assert.That(await coordinator.CountOrphanedLifecycleEventsAsync(expected, now.AddHours(-1), now)).IsEqualTo(0L);
    await Assert.That(orphaned.Count).IsEqualTo(1)
      .Because("every expected perspective has a cursor past the event and no completion was recorded");
    await Assert.That(orphaned[0].EventId).IsEqualTo(eventId);
    await Assert.That(orphaned[0].StreamId).IsEqualTo(stream);
    await Assert.That(((Whizbang.Core.Observability.MessageEnvelope<JsonElement>)orphaned[0].Envelope).Payload.GetProperty("OrderId").GetInt32())
      .IsEqualTo(42).Because("the replayed envelope carries the stored payload");
    await Assert.That(afterCompletion).IsEmpty().Because("a recorded completion closes the lifecycle");
    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_lifecycle_completions WHERE event_id = @eventId", new { eventId }))
      .IsEqualTo(1L).Because("recording a completion twice keeps one marker");
  }

  [Test]
  public async Task OrphanedLifecycles_AFailedQuery_ThrowsRatherThanAnswerThereAreNoneAsync() {
    var coordinator = _coordinator();
    await _executeAsync("ALTER TABLE wh_lifecycle_completions RENAME TO wh_lifecycle_completions_gone");

    await Assert.That(async () => await coordinator.OrphansOfTheLastAsync(
        new Dictionary<string, IReadOnlyList<string>> { [EVENT_TYPE] = [PERSPECTIVE] }, TimeSpan.FromHours(1)))
      .Throws<PostgresException>()
      .Because("an empty page would tell the replay it had read everything; the worker logs the failure and the next start replays");
  }

  [Test]
  public async Task OrphanedLifecycles_AnUnreadableBodyIsSkipped_AndAnUnreadableScopeReplaysUnscopedAsync() {
    var coordinator = new DapperWorkCoordinator(
      ConnectionString, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(),
      Microsoft.Extensions.Logging.Abstractions.NullLogger<DapperWorkCoordinator>.Instance);
    var bodiless = Guid.NewGuid();
    var badScope = Guid.NewGuid();
    foreach (var eventId in new[] { bodiless, badScope }) {
      var stream = Guid.NewGuid();
      await _commitAsync(eventId, stream, EVENT_TYPE, flags: 0);
      await _cursorAsync(stream, eventId, status: 0);
    }
    await _executeAsync("DELETE FROM wh_event_body WHERE event_id = @bodiless", new { bodiless });
    await _executeAsync("UPDATE wh_event_store SET scope = '[1, 2]' WHERE event_id = @badScope", new { badScope });

    var orphaned = await coordinator.OrphansOfTheLastAsync(
      new Dictionary<string, IReadOnlyList<string>> { [EVENT_TYPE] = [PERSPECTIVE] }, TimeSpan.FromHours(1));

    await Assert.That(orphaned.Select(o => o.EventId)).IsEquivalentTo([badScope])
      .Because("an event whose body cannot be read is logged and skipped, and one whose scope cannot be read replays without it");
    await Assert.That(orphaned[0].Envelope.Hops).IsEmpty();
  }

  [Test]
  public async Task OrphanedLifecycles_AnEventWithNoScope_ReplaysUnscopedAsync() {
    var coordinator = _coordinator();
    var stream = Guid.NewGuid();
    var eventId = Guid.NewGuid();
    await _commitAsync(eventId, stream, EVENT_TYPE, flags: 0);
    await _cursorAsync(stream, eventId, status: 0);
    await _executeAsync("UPDATE wh_event_store SET scope = NULL WHERE event_id = @eventId", new { eventId });

    var orphaned = await coordinator.OrphansOfTheLastAsync(
      new Dictionary<string, IReadOnlyList<string>> { [EVENT_TYPE] = [PERSPECTIVE] }, TimeSpan.FromHours(1));

    await Assert.That(orphaned.Select(o => o.EventId)).IsEquivalentTo([eventId])
      .Because("an event stored without a scope is still an orphaned lifecycle, replayed without one");
  }

  private Task _commitAsync(Guid eventId, Guid streamId, string eventType, int flags) =>
    _executeAsync("SELECT commit_handler_result(@Req::jsonb)", new {
      Req = DapperStreamPrefixTruncateTests.Commit(eventId, streamId, eventType).Replace("\"Flags\": 0", $"\"Flags\": {flags}", StringComparison.Ordinal)
    });

  private Task _associateAsync() =>
    _executeAsync(@"
      INSERT INTO wh_message_associations
        (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
      VALUES (gen_random_uuid(), @EVENT_TYPE, 'perspective', @PERSPECTIVE, 'test-service', @EVENT_TYPE, NOW(), NOW())
      ON CONFLICT DO NOTHING", new { EVENT_TYPE, PERSPECTIVE });

  private Task _cursorAsync(Guid stream, Guid lastEvent, int status, Guid? trigger = null) =>
    _executeAsync(@"
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at, rewind_trigger_event_id)
      VALUES (@stream, @PERSPECTIVE, @lastEvent, @status, NOW(), @trigger::uuid)", new { stream, PERSPECTIVE, lastEvent, status, trigger });

  private async Task _executeAsync(string sql, object? parameters = null) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.ExecuteAsync(sql, parameters);
  }

  private async Task<T> _scalarAsync<T>(string sql, object? parameters = null) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    return (await connection.ExecuteScalarAsync<T>(sql, parameters))!;
  }
}
