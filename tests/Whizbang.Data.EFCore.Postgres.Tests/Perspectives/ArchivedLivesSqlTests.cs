// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// Deleted records archived apart from their stream (#3063, <see cref="DeletedLivesRetention.ArchiveSeparately"/>): the
/// mover moves a table's deleted records older than the window into <c>wh_perspective_archived_lives</c>, never a live
/// one, no more than its limit; the maintenance step moves them for each of this service's tables whose model resolves to
/// ArchiveSeparately, within a budget per cycle, and says when the budget was reached.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
[Category("Integration")]
[Category("Shard3")]
public class ArchivedLivesSqlTests {
  private static readonly Guid _live = PerspectiveLives.LiveKey;
  private static readonly DateTimeOffset _longAgo = DateTimeOffset.UnixEpoch.AddDays(1);

  static ArchivedLivesSqlTests() {
    // The ticket perspective declares its own retention here, as a [DeletedLives] attribute's generated registration
    // does: archived on its own as soon as it is deleted. The orders perspective declares none.
    PerspectiveSoftDeleteRetention.Register(typeof(LivesTicket), DeletedLivesRetention.ArchiveSeparately, 0);
  }

  [Test]
  public async Task TheMover_MovesOnlyDeletedRecordsOlderThanTheWindow_AndNeverALiveOneAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_mover");
    var stream = Guid.CreateVersion7();
    var old = Guid.CreateVersion7();
    var recent = Guid.CreateVersion7();
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, old, _longAgo, "old");
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, recent, DateTimeOffset.UtcNow.AddDays(-1), "recent");
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, _live, null, "live");

    var moved = await _moveAsync(db, LivesDatabase.ORDER_TABLE, TimeSpan.FromDays(30), 100);
    var again = await _moveAsync(db, LivesDatabase.ORDER_TABLE, TimeSpan.FromDays(30), 100);

    await Assert.That(moved).IsEqualTo(1);
    await Assert.That(again).IsEqualTo(0);
    List<Guid> left = [_live, recent];
    await Assert.That((await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream)).Select(l => l.DeletedId).ToList()).IsEquivalentTo(left);
    await Assert.That(await db.ScalarAsync<string>(
      "SELECT row_data->'data'->>'Name' FROM wh_perspective_archived_lives WHERE stream_id = @s AND table_name = @t AND deleted_id = @d",
      ("s", stream), ("t", LivesDatabase.ORDER_TABLE), ("d", old))).IsEqualTo("old");
    await Assert.That(await db.ScalarAsync<DateTime>(
      "SELECT deleted_at FROM wh_perspective_archived_lives WHERE deleted_id = @d", ("d", old))).IsEqualTo(_longAgo.UtcDateTime);
  }

  [Test]
  public async Task TheMover_MovesNoMoreThanItsLimit_AndARecordUnderAHoldStaysAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_limit");
    var stream = Guid.CreateVersion7();
    var held = Guid.CreateVersion7();
    for (var i = 0; i < 3; i++) {
      await SoftDeleteStoreSqlTests._insertAsync(db, stream, Guid.CreateVersion7(), _longAgo.AddMinutes(i), "old-" + i);
    }
    await SoftDeleteStoreSqlTests._insertAsync(db, held, Guid.CreateVersion7(), _longAgo, "held");
    await db.ExecuteAsync("INSERT INTO wh_perspective_row_hold (table_name, row_id, hold_until) VALUES (@t, @r, NOW() + interval '1 hour')",
      ("t", LivesDatabase.ORDER_TABLE), ("r", held));

    var first = await _moveAsync(db, LivesDatabase.ORDER_TABLE, TimeSpan.FromDays(1), 2);
    var second = await _moveAsync(db, LivesDatabase.ORDER_TABLE, TimeSpan.FromDays(1), 2);
    var third = await _moveAsync(db, LivesDatabase.ORDER_TABLE, TimeSpan.FromDays(1), 2);

    await Assert.That(first).IsEqualTo(2);
    await Assert.That(second).IsEqualTo(1);
    await Assert.That(third).IsEqualTo(0);
    await Assert.That((await db.LivesAsync(LivesDatabase.ORDER_TABLE, held)).Count).IsEqualTo(1)
      .Because("a record under an active row hold stays in its table");
  }

  [Test]
  public async Task TheMover_OfATableWithNoLives_OrNoTable_MovesNothingAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_nolives");
    await db.ExecuteAsync("CREATE TABLE wh_per_no_lives__store (id UUID PRIMARY KEY, data JSONB)");
    var stream = Guid.CreateVersion7();
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, Guid.CreateVersion7(), _longAgo, "old");

    await Assert.That(await _moveAsync(db, "wh_per_no_such_table__store", TimeSpan.Zero, 10)).IsEqualTo(0);
    await Assert.That(await _moveAsync(db, "wh_per_no_lives__store", TimeSpan.Zero, 10)).IsEqualTo(0);
    await Assert.That(await _moveAsync(db, LivesDatabase.ORDER_TABLE, TimeSpan.Zero, 0)).IsEqualTo(0)
      .Because("a limit of nothing moves nothing");
  }

  [Test]
  public async Task TheStep_UnderArchiveSeparately_MovesWithinItsBudget_AndSaysWhenItIsDrainingAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_budget");
    var order = Guid.CreateVersion7();
    for (var i = 0; i < 3; i++) {
      await SoftDeleteStoreSqlTests._insertAsync(db, order, Guid.CreateVersion7(), _longAgo.AddMinutes(i), "old-" + i);
    }
    // Each table holds at least the budget, so whichever comes first spends it and the next is not reached.
    var ticket = Guid.CreateVersion7();
    await _insertTicketAsync(db, ticket, Guid.CreateVersion7(), _longAgo);
    await _insertTicketAsync(db, ticket, Guid.CreateVersion7(), _longAgo.AddMinutes(1));
    var step = new PerspectiveDeletedLivesArchiveStep(NullLogger<PerspectiveDeletedLivesArchiveStep>.Instance);
    await using var services = _services(db, DeletedLivesRetention.ArchiveSeparately);
    string[] service = [await _serviceOfAsync(db)];

    var full = await step.ArchiveAsync(services, service, budget: 2, CancellationToken.None);
    var afterFull = await _archivedAsync(db, LivesDatabase.ORDER_TABLE) + await _archivedAsync(db, LivesDatabase.TICKET_TABLE);
    var rest = await step.ArchiveAsync(services, service, budget: 5, CancellationToken.None);

    await Assert.That(full.Moved).IsEqualTo(2);
    await Assert.That(full.Draining).IsTrue();
    await Assert.That(full.Status).Contains("draining");
    await Assert.That(afterFull).IsEqualTo(2L).Because("the budget is the cycle's, across every table, not each table's");
    await Assert.That(rest.Moved).IsEqualTo(3);
    await Assert.That(rest.Draining).IsFalse();
    await Assert.That(rest.Status).IsEqualTo("ok");
    await Assert.That(await _archivedAsync(db, LivesDatabase.ORDER_TABLE)).IsEqualTo(3L);
    await Assert.That(await _archivedAsync(db, LivesDatabase.TICKET_TABLE)).IsEqualTo(2L);
  }

  [Test]
  public async Task TheStep_UnderKeepUntilStreamArchived_MovesNothing_AndAnotherServicesTablesAreNotItsAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_step_keep");
    await SoftDeleteStoreSqlTests._insertAsync(db, Guid.CreateVersion7(), Guid.CreateVersion7(), _longAgo, "old");
    var step = new PerspectiveDeletedLivesArchiveStep(NullLogger<PerspectiveDeletedLivesArchiveStep>.Instance);
    string[] service = [await _serviceOfAsync(db)];

    await using var keeping = _services(db, DeletedLivesRetention.KeepUntilStreamArchived);
    var kept = await step.ArchiveAsync(keeping, service, budget: 10, CancellationToken.None);
    await using var archiving = _services(db, DeletedLivesRetention.ArchiveSeparately);
    var others = await step.ArchiveAsync(archiving, ["another-service"], budget: 10, CancellationToken.None);
    var none = await step.ArchiveAsync(archiving, [], budget: 10, CancellationToken.None);
    await using var unconfigured = _services(db, retention: null);
    var builtIn = await step.ArchiveAsync(unconfigured, service, budget: 10, CancellationToken.None);

    await Assert.That(kept.Moved).IsEqualTo(0).Because("the default keeps deleted records until the stream is archived");
    await Assert.That(others.Moved).IsEqualTo(0).Because("a table registered by another service is that service's to archive");
    await Assert.That(none.Moved).IsEqualTo(0);
    await Assert.That(builtIn.Moved).IsEqualTo(0).Because("a consumer that configures nothing keeps the built-in default");
    await Assert.That(await _archivedAsync(db, LivesDatabase.ORDER_TABLE)).IsEqualTo(0L);
  }

  [Test]
  public async Task TheStep_APerspectivesDeclaration_OutranksTheConsumersDefaultAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_declared");
    await SoftDeleteStoreSqlTests._insertAsync(db, Guid.CreateVersion7(), Guid.CreateVersion7(), _longAgo, "old");
    await _insertTicketAsync(db, Guid.CreateVersion7(), Guid.CreateVersion7(), DateTimeOffset.UtcNow.AddMinutes(-1));
    var step = new PerspectiveDeletedLivesArchiveStep(NullLogger<PerspectiveDeletedLivesArchiveStep>.Instance);
    await using var services = _services(db, DeletedLivesRetention.KeepUntilStreamArchived);

    var cycle = await step.ArchiveAsync(services, [await _serviceOfAsync(db)], budget: 10, CancellationToken.None);

    await Assert.That(cycle.Moved).IsEqualTo(1);
    await Assert.That(await _archivedAsync(db, LivesDatabase.TICKET_TABLE)).IsEqualTo(1L)
      .Because("the ticket perspective's declaration archives a record as soon as it is deleted");
    await Assert.That(await _archivedAsync(db, LivesDatabase.ORDER_TABLE)).IsEqualTo(0L)
      .Because("the orders perspective declares nothing and takes the consumer's default");
  }

  [Test]
  public async Task TheStep_RunsForTheServicesThisHostRegisteredAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_step_run");
    await SoftDeleteStoreSqlTests._insertAsync(db, Guid.CreateVersion7(), Guid.CreateVersion7(), _longAgo, "old");
    IMaintenanceStep step = PerspectiveDeletedLivesArchiveStep.FromServices(new ServiceCollection().BuildServiceProvider());
    await using var services = _services(db, DeletedLivesRetention.ArchiveSeparately);

    await step.RunAsync(services, CancellationToken.None);

    await Assert.That(step.Name).IsEqualTo("perspective-deleted-lives-archive");
    await Assert.That(PerspectiveDeletedLivesArchiveStep.FromServices(new ServiceCollection().AddLogging().BuildServiceProvider()))
      .IsNotNull().Because("a host's logger is used when it has one");
    await Assert.That(await _archivedAsync(db, LivesDatabase.ORDER_TABLE)).IsEqualTo(1L)
      .Because("this test assembly registers its perspectives under its own service name");
  }

  // -------------------------------------------------------------------------------------------

  private static Task<int> _moveAsync(LivesDatabase db, string table, TimeSpan olderThan, int limit) =>
    db.ScalarAsync<int>("SELECT wh_archive_deleted_lives(@t, @o, @l)", ("t", table), ("o", olderThan), ("l", limit));

  private static Task<long> _archivedAsync(LivesDatabase db, string table) =>
    db.ScalarAsync<long>("SELECT count(*) FROM wh_perspective_archived_lives WHERE table_name = @t", ("t", table));

  private static async Task<string> _serviceOfAsync(LivesDatabase db) =>
    (await db.ScalarAsync<string>("SELECT service_name FROM wh_perspective_registry WHERE clr_type_name = @c",
      ("c", TypeNameFormatter.FormatClrTypeName(typeof(LivesOrder)))))!;

  private static Task _insertTicketAsync(LivesDatabase db, Guid stream, Guid deletedId, DateTimeOffset deletedAt) =>
    db.ExecuteAsync($"""
      INSERT INTO {LivesDatabase.TICKET_TABLE} (id, deleted_id, deleted_at, data, metadata, scope, created_at, updated_at, version)
      VALUES (@id, @d, @at, jsonb_build_object('TicketId', @id::text, 'Title', 'closed'), jsonb_build_object(), jsonb_build_object(), NOW(), NOW(), 1)
      """, ("id", stream), ("d", deletedId), ("at", deletedAt));

  private static ServiceProvider _services(LivesDatabase db, DeletedLivesRetention? retention) {
    var services = new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, "public"));
    if (retention is { } configured) {
      services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new PerspectiveSoftDeleteOptions { DeletedLives = configured }));
    }
    return services.BuildServiceProvider();
  }
}
