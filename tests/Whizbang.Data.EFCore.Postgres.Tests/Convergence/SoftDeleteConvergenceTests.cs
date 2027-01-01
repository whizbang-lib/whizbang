// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// Framework-owned soft delete in the convergence harness (#3063, the first phase of #3028): every scenario runs a
/// stream's history live, in the batches a deployed host would see, and asserts the read-model verdict: the records live
/// left equal the records a rewind from each snapshot produces and the records a rebuild produces, at quiescence.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
[Category("Integration")]
[Category("Shard15")]
public class SoftDeleteConvergenceTests {
  private static readonly Guid _live = PerspectiveLives.LiveKey;

  [Test]
  public async Task Delete_MovesTheRecordAside_AndConvergesAsync() {
    await using var db = await LivesDatabase.CreateAsync("conv_delete");
    var order = Guid.CreateVersion7();
    var history = new[] {
      await db.StoreAsync(order, new LivesOrderCreated(order, "order")),
      await db.StoreAsync(order, new LivesOrderRenamed(order, "order-2")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
    };

    await _liveAsync(db, order, history[..2], history[2..]);
    var verdict = await ReadModelVerdict.OfOrdersAsync(db, order, history);

    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(verdict.Live.Single().DeletedId).IsEqualTo(history[2].MessageId.Value);
    await Assert.That(verdict.RewoundSnapshots).IsGreaterThan(0).Because("a verdict with no rewind proves nothing about snapshots");
  }

  [Test]
  public async Task EventsAfterADelete_AreSkipped_AndConvergeAsync() {
    await using var db = await LivesDatabase.CreateAsync("conv_after_del");
    var order = Guid.CreateVersion7();
    var history = new[] {
      await db.StoreAsync(order, new LivesOrderCreated(order, "order")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderRenamed(order, "late")),
      await db.StoreAsync(order, new LivesOrderRenamed(order, "later")),
    };

    await _liveAsync(db, order, history[..2], history[2..3], history[3..]);
    var verdict = await ReadModelVerdict.OfOrdersAsync(db, order, history);

    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(verdict.Live.Single().Data).DoesNotContain("late");
  }

  [Test]
  public async Task ResurrectAfterADelete_StartsANewLife_AndConvergesAsync() {
    await using var db = await LivesDatabase.CreateAsync("conv_resurrect");
    var order = Guid.CreateVersion7();
    var history = new[] {
      await db.StoreAsync(order, new LivesOrderCreated(order, "first")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderReopened(order, "second")),
      await db.StoreAsync(order, new LivesOrderRenamed(order, "second-2")),
    };

    await _liveAsync(db, order, history[..2], history[2..]);
    var verdict = await ReadModelVerdict.OfOrdersAsync(db, order, history);

    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    List<Guid> expected = [_live, history[1].MessageId.Value];
    await Assert.That(verdict.Live.Select(l => l.DeletedId).ToList())
      .IsEquivalentTo(expected);
  }

  [Test]
  public async Task Undelete_RestoresTheRecord_AndConvergesAsync() {
    await using var db = await LivesDatabase.CreateAsync("conv_undelete");
    var order = Guid.CreateVersion7();
    var history = new[] {
      await db.StoreAsync(order, new LivesOrderCreated(order, "order")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderRenamed(order, "skipped")),
      await db.StoreAsync(order, new LivesOrderReinstated(order)),
      await db.StoreAsync(order, new LivesOrderRenamed(order, "restored")),
    };

    await _liveAsync(db, order, history[..2], history[2..3], history[3..]);
    var verdict = await ReadModelVerdict.OfOrdersAsync(db, order, history);

    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(verdict.Live.Single().DeletedId).IsEqualTo(_live);
    await Assert.That(verdict.Live.Single().Data).Contains("restored");
  }

  [Test]
  public async Task UndeleteConflict_ChangesNothing_AndConvergesAsync() {
    await using var db = await LivesDatabase.CreateAsync("conv_undel_conf");
    var order = Guid.CreateVersion7();
    var history = new[] {
      await db.StoreAsync(order, new LivesOrderCreated(order, "first")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderReopened(order, "second")),
      await db.StoreAsync(order, new LivesOrderReinstated(order)),
      await db.StoreAsync(order, new LivesOrderRenamed(order, "second-2")),
    };

    await _liveAsync(db, order, history[..3], history[3..]);
    var verdict = await ReadModelVerdict.OfOrdersAsync(db, order, history);

    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(verdict.Live.Count).IsEqualTo(2).Because("the refused undelete left the deleted record where it was");
  }

  [Test]
  public async Task DeleteThenPurge_RemovesEveryLife_AndConvergesAsync() {
    await using var db = await LivesDatabase.CreateAsync("conv_purge");
    var order = Guid.CreateVersion7();
    var history = new[] {
      await db.StoreAsync(order, new LivesOrderCreated(order, "first")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderReopened(order, "second")),
      await db.StoreAsync(order, new LivesOrderErased(order)),
      await db.StoreAsync(order, new LivesOrderRenamed(order, "after-purge")),
    };

    await _liveAsync(db, order, history[..3], history[3..]);
    var verdict = await ReadModelVerdict.OfOrdersAsync(db, order, history);

    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(verdict.Live).IsEmpty();
  }

  [Test]
  public async Task SeveralLives_AcrossBatches_ConvergeAsync() {
    await using var db = await LivesDatabase.CreateAsync("conv_lives");
    var order = Guid.CreateVersion7();
    var history = new[] {
      await db.StoreAsync(order, new LivesOrderCreated(order, "a")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderReopened(order, "b")),
      await db.StoreAsync(order, new LivesOrderRenamed(order, "b-2")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderReinstated(order)),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderReopened(order, "c")),
    };

    // One event per batch: every life boundary is also a batch boundary.
    await _liveAsync(db, order, [.. history.Select(e => new[] { e })]);
    var verdict = await ReadModelVerdict.OfOrdersAsync(db, order, history);

    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    List<Guid> expected = [_live, history[1].MessageId.Value, history[6].MessageId.Value];
    await Assert.That(verdict.Live.Select(l => l.DeletedId).ToList()).IsEquivalentTo(
      expected);
  }

  [Test]
  public async Task RebuildAcrossLives_InOneBatch_ConvergesAsync() {
    await using var db = await LivesDatabase.CreateAsync("conv_one_batch");
    var order = Guid.CreateVersion7();
    var history = new[] {
      await db.StoreAsync(order, new LivesOrderCreated(order, "a")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderReopened(order, "b")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderReopened(order, "c")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
    };

    // The whole history in one batch: one apply closes three lives.
    await _liveAsync(db, order, history);
    var verdict = await ReadModelVerdict.OfOrdersAsync(db, order, history);

    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(verdict.Live.Count).IsEqualTo(3);
    await Assert.That(verdict.Live.Any(l => l.DeletedId == _live)).IsFalse().Because("the history ends deleted");
  }

  [Test]
  public async Task AnArchivedLife_StaysArchivedThroughEveryRewindAndTheRebuild_AndConvergesAsync() {
    await using var db = await LivesDatabase.CreateAsync("conv_archived");
    var order = Guid.CreateVersion7();
    var history = new[] {
      await db.StoreAsync(order, new LivesOrderCreated(order, "first")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderReopened(order, "second")),
      await db.StoreAsync(order, new LivesOrderRenamed(order, "second-2")),
    };

    // One event per batch, so the live record has a snapshot before the delete for a rewind to start from.
    await _liveAsync(db, order, [.. history.Select(e => new[] { e })]);
    await _archiveDeletedLivesAsync(db);
    var verdict = await ReadModelVerdict.OfOrdersAsync(db, order, history);

    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(verdict.Live.Single().DeletedId).IsEqualTo(_live);
    await Assert.That(verdict.RewoundSnapshots).IsGreaterThan(0).Because("a rewind across the archived life is what this proves");
    await Assert.That(await _archivedAsync(db, order)).IsEqualTo(1L)
      .Because("no rewind or rebuild that reproduced the archived life wrote it back or lost it");
  }

  [Test]
  public async Task EventsAfterAnArchivedDelete_AreSkipped_AndConvergeAsync() {
    await using var db = await LivesDatabase.CreateAsync("conv_arch_skip");
    var order = Guid.CreateVersion7();
    var history = new[] {
      await db.StoreAsync(order, new LivesOrderCreated(order, "order")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderRenamed(order, "late")),
    };

    var cursor = await _liveAsync(db, order, history[..2]);
    await _archiveDeletedLivesAsync(db);
    await _liveAsync(db, order, cursor, history[2..]);
    var verdict = await ReadModelVerdict.OfOrdersAsync(db, order, history);

    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(verdict.Live).IsEmpty().Because("a stream whose deleted record is archived is still deleted");
    await Assert.That(await _archivedAsync(db, order)).IsEqualTo(1L);
  }

  /// <summary>
  /// An undelete of a record archived apart from its stream puts it back from the archive rather than starting it anew,
  /// so the live result and the rebuild's agree: the rebuild replays the same Undelete onto the same record.
  /// </summary>
  [Test]
  public async Task UndeleteOfAnArchivedLife_PutsItBack_AndConvergesAsync() {
    await using var db = await LivesDatabase.CreateAsync("conv_arch_undel");
    var order = Guid.CreateVersion7();
    var history = new[] {
      await db.StoreAsync(order, new LivesOrderCreated(order, "order")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderReinstated(order)),
      await db.StoreAsync(order, new LivesOrderRenamed(order, "restored")),
    };

    var cursor = await _liveAsync(db, order, history[..2]);
    await _archiveDeletedLivesAsync(db);
    await _liveAsync(db, order, cursor, history[2..]);
    var verdict = await ReadModelVerdict.OfOrdersAsync(db, order, history);

    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(verdict.Live.Single().DeletedId).IsEqualTo(_live);
    await Assert.That(verdict.Live.Single().Data).Contains("restored");
    await Assert.That(await _archivedAsync(db, order)).IsEqualTo(0L).Because("the undelete took the record back out of the archive");
  }

  [Test]
  public async Task TheRollingDeployEra_AnEarlierReleaseWritesWhileTheKeyMigrationRuns_AndTheStreamConvergesAsync() {
    await using var db = await LivesDatabase.CreateAsync("conv_era", openLivesGate: false);
    // The orders table as an earlier release left it before the schema pass added the life columns: keyed by id.
    await db.ExecuteAsync($"ALTER TABLE {LivesDatabase.ORDER_TABLE} DROP CONSTRAINT {LivesDatabase.ORDER_TABLE}_pkey");
    await db.ExecuteAsync($"ALTER TABLE {LivesDatabase.ORDER_TABLE} ADD CONSTRAINT {LivesDatabase.ORDER_TABLE}_pkey PRIMARY KEY (id)");
    var earlier = await _registerAsync(db, livesLevel: null);
    await _registerAsync(db, livesLevel: 1);
    var order = Guid.CreateVersion7();
    var bystanders = new List<Guid>();
    var history = new[] {
      await db.StoreAsync(order, new LivesOrderCreated(order, "a")),
      await db.StoreAsync(order, new LivesOrderRenamed(order, "a-2")),
      await db.StoreAsync(order, new LivesOrderCanceled(order)),
      await db.StoreAsync(order, new LivesOrderReopened(order, "b")),
    };

    // Before the gate opens: ordinary events apply, written through the single-record key.
    var cursor = await _liveAsync(db, order, history[..2]);
    await using (var services = _gateServices(db)) {
      for (var step = 0; step < 3; step++) {
        await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, LivesDatabase.ORDER_TABLE, CancellationToken.None);
        bystanders.Add(await _writeAsEarlierReleaseAsync(db));
      }
      await db.ExecuteAsync("DELETE FROM wh_service_instances WHERE instance_id = @i", ("i", earlier));
      await new PerspectiveLivesGateStep(NullLogger<PerspectiveLivesGateStep>.Instance).OpenAsync(services, CancellationToken.None);
      await PerspectiveLifeKeyMigrationStep.StepTableAsync(services, LivesDatabase.ORDER_TABLE, CancellationToken.None);
    }
    // After the gate and the swap: the delete and the new life.
    await _liveAsync(db, order, cursor, history[2..]);
    var verdict = await ReadModelVerdict.OfOrdersAsync(db, order, history);

    await Assert.That(verdict.Converges).IsTrue().Because(verdict.ToString());
    await Assert.That(verdict.Live.Count).IsEqualTo(2);
    foreach (var bystander in bystanders) {
      await Assert.That((await db.LivesAsync(LivesDatabase.ORDER_TABLE, bystander)).Single().DeletedId).IsEqualTo(_live)
        .Because("a record the earlier release wrote during the migration is a live record after it");
    }
  }

  [Test]
  public async Task BackfillMarker_MovesThePreUpgradeDeletedRowsAside_AndConvergesWithARebuildAsync() {
    await using var db = await LivesDatabase.CreateAsync("conv_backfill");
    var closedTicket = Guid.CreateVersion7();
    var openTicket = Guid.CreateVersion7();
    var opened = await db.StoreAsync(closedTicket, new LivesTicketOpened(closedTicket, "printer"));
    var closedAt = DateTimeOffset.UnixEpoch.AddDays(3);
    var closed = await db.StoreAsync(closedTicket, new LivesTicketClosed(closedTicket, closedAt));
    var openOnly = await db.StoreAsync(openTicket, new LivesTicketOpened(openTicket, "network"));
    // What the release before the upgrade stored: the closed ticket is a live row whose own marker says deleted.
    await _writePreUpgradeTicketAsync(db, closedTicket, "printer", closedAt, closed);
    await _writePreUpgradeTicketAsync(db, openTicket, "network", closedAt: null, openOnly);

    await using (var services = _gateServices(db)) {
      await PerspectiveSoftDeleteBackfill.RunAsync(services, CancellationToken.None);
      await PerspectiveSoftDeleteBackfill.RunAsync(services, CancellationToken.None);
    }
    var backfilled = await db.LivesAsync(LivesDatabase.TICKET_TABLE, closedTicket);
    var untouched = await db.LivesAsync(LivesDatabase.TICKET_TABLE, openTicket);

    await Assert.That(backfilled.Single().DeletedId).IsEqualTo(closed.MessageId.Value)
      .Because("the row is keyed by the last event it applied, the one that set its marker");
    await Assert.That(untouched.Single().DeletedId).IsEqualTo(_live);
    await Assert.That(await db.ScalarAsync<long>("SELECT count(*) FROM wh_soft_delete_backfills WHERE table_name = @t",
      ("t", LivesDatabase.TICKET_TABLE))).IsEqualTo(1L).Because("the backfill runs once per table and is recorded");

    await using (var services = db.Services()) {
      await using var scope = services.CreateAsyncScope();
      var sp = scope.ServiceProvider;
      var runner = new LivesTicketsRunner(sp, sp.GetRequiredService<ILogger<LivesTicketsRunner>>(), db.Events,
        sp.GetRequiredService<IPerspectiveStore<LivesTicket>>(), sp.GetRequiredService<IServiceScopeFactory>());
      await runner.RunRebuildAsync(closedTicket, LivesDatabase.TICKETS);
      await runner.RunRebuildAsync(openTicket, LivesDatabase.TICKETS);
    }
    await Assert.That(await db.LivesAsync(LivesDatabase.TICKET_TABLE, closedTicket)).IsEquivalentTo(backfilled)
      .Because("the backfill produced what the upgraded perspective's rebuild produces");
    await Assert.That(await db.LivesAsync(LivesDatabase.TICKET_TABLE, openTicket)).IsEquivalentTo(untouched);
    _ = opened;
  }

  // -------------------------------------------------------------------------------------------

  private static async Task<Guid?> _liveAsync(LivesDatabase db, Guid order, params MessageEnvelope<IEvent>[][] batches) {
    await using var runner = await OrdersRunner.CreateAsync(db);
    return await runner.LiveAsync(order, null, batches);
  }

  private static async Task<Guid?> _liveAsync(LivesDatabase db, Guid order, Guid? cursor, params MessageEnvelope<IEvent>[][] batches) {
    await using var runner = await OrdersRunner.CreateAsync(db);
    return await runner.LiveAsync(order, cursor, batches);
  }

  // The ArchiveSeparately mover, as the maintenance step runs it: the scenarios' events are dated in 1970, long past any window.
  private static Task _archiveDeletedLivesAsync(LivesDatabase db) =>
    db.ExecuteAsync("SELECT wh_archive_deleted_lives(@t, interval '1 day', 1000)", ("t", LivesDatabase.ORDER_TABLE));

  private static Task<long> _archivedAsync(LivesDatabase db, Guid order) =>
    db.ScalarAsync<long>("SELECT count(*) FROM wh_perspective_archived_lives WHERE stream_id = @s", ("s", order));

  private static ServiceProvider _gateServices(LivesDatabase db) =>
    new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, "public"))
      .BuildServiceProvider();

  // The earlier release's upsert of an order of its own, whose conflict target is id alone.
  private static async Task<Guid> _writeAsEarlierReleaseAsync(LivesDatabase db) {
    var id = Guid.CreateVersion7();
    await db.ExecuteAsync($"""
      INSERT INTO {LivesDatabase.ORDER_TABLE} (id, data, metadata, scope, created_at, updated_at, version)
      VALUES (@id, jsonb_build_object('OrderId', @id::text, 'Name', 'earlier', 'Changes', 1), jsonb_build_object(), jsonb_build_object(), NOW(), NOW(), 1)
      ON CONFLICT (id) DO UPDATE SET data = EXCLUDED.data
      """, ("id", id));
    return id;
  }

  // A ticket as the release before the upgrade stored it: a live row, its marker in its own document, its last event in
  // its metadata and that event's business time as its updated_at.
  private static async Task _writePreUpgradeTicketAsync(
      LivesDatabase db, Guid ticket, string title, DateTimeOffset? closedAt, MessageEnvelope<IEvent> last) {
    await using var services = db.Services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesTicket>>();
    await store.UpsertAsync(ticket, new LivesTicket { TicketId = ticket, Title = title, ClosedAt = closedAt },
      new PerspectiveScope(), false, new PerspectiveMetadata {
        EventId = last.MessageId.Value.ToString("D"),
        EventType = last.Payload.GetType().FullName ?? "",
        Timestamp = last.Hops[^1].Timestamp.UtcDateTime,
      });
    await db.ExecuteAsync($"UPDATE {LivesDatabase.TICKET_TABLE} SET updated_at = @at WHERE id = @id",
      ("at", last.Hops[^1].Timestamp), ("id", ticket));
  }

  private static async Task<Guid> _registerAsync(LivesDatabase db, int? livesLevel) {
    var id = (Guid)TrackedGuid.New();
    var metadata = livesLevel is { } level ? $$"""{"{{HeartbeatRequest.PERSPECTIVE_LIVES_LEVEL_KEY}}": {{level}}}""" : "{}";
    await db.ExecuteAsync("SELECT record_heartbeat(@i, 'svc', 'instance', 2, @m::jsonb)", ("i", id), ("m", metadata));
    return id;
  }
}
