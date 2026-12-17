// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3193: <c>GetCommitSequenceAsync</c> answers an event's commit sequence wherever the event lives: the hot store, else
/// the table archive, else the position index of an archive in an object store. A replay starts from a snapshot's event
/// and decides "committed after" by commit sequences alone (#3154); an archived event read as unstamped would leave out
/// every stamped collective after it. Null only for an event still waiting for its stamp, or one the store never held.
/// </summary>
/// <tests>src/Whizbang.Data.EFCore.Postgres/EFCoreEventStore.cs</tests>
/// <docs>fundamentals/events/archive-store#version-questions</docs>
[Category("Integration")]
[Category("Shard3")]
public class EventCommitSequenceLookupTests : EFCoreTestBase {
  private EFCoreEventStore<WorkCoordinationDbContext> _store() => new(new WorkCoordinationDbContext(DbContextOptions));

  [Test]
  public async Task AHotEvent_AnswersItsStamp_OrNoneWhileUnstampedAsync() {
    var (_, ids) = await EventCommitSequenceSeed.SeedAsync(ConnectionString, 2);
    await EventCommitSequenceSeed.ExecuteAsync(ConnectionString, $"UPDATE wh_event_store SET commit_sequence = NULL WHERE event_id = '{ids[1]}'");

    await Assert.That(await _store().GetCommitSequenceAsync(ids[0])).IsEqualTo(await EventCommitSequenceSeed.StampOfAsync(ConnectionString, ids[0]));
    await Assert.That(await _store().GetCommitSequenceAsync(ids[1])).IsNull().Because("a hot event not stamped yet has no sequence");
    await Assert.That(await _store().GetCommitSequenceAsync(Guid.CreateVersion7())).IsNull().Because("the control: an event the store never held");
  }

  [Test]
  public async Task InsideTheContextsTransaction_TheLookupReadsWhatThatTransactionWroteAsync() {
    var (_, ids) = await EventCommitSequenceSeed.SeedAsync(ConnectionString, 1);
    var committed = await EventCommitSequenceSeed.StampOfAsync(ConnectionString, ids[0]);
    await using var context = new WorkCoordinationDbContext(DbContextOptions);
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    await using var transaction = await context.Database.BeginTransactionAsync();
    await context.Database.ExecuteSqlRawAsync(
      "UPDATE wh_event_store SET commit_sequence = commit_sequence + 1000000 WHERE event_id = {0}", ids[0]);

    await Assert.That(await store.GetCommitSequenceAsync(ids[0])).IsEqualTo(committed + 1000000)
      .Because("a replay inside the caller's transaction reads the stamp that transaction wrote, on its connection");
    await Assert.That(await _store().GetCommitSequenceAsync(ids[0])).IsEqualTo(committed)
      .Because("the control: another context does not see the uncommitted write");
    await transaction.RollbackAsync();
  }

  [Test]
  public async Task AnEventInTheTableArchive_AnswersTheStampItWasArchivedWithAsync() {
    var (stream, ids) = await EventCommitSequenceSeed.SeedAsync(ConnectionString, 2);
    var stamp = await EventCommitSequenceSeed.StampOfAsync(ConnectionString, ids[0]);
    var archive = new PostgresTableArchiveStore(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync);
    await Assert.That((await archive.WriteAsync(ArchiveBatch.WholeStream(stream))).Status).IsEqualTo(ArchiveStatus.ARCHIVED);

    await Assert.That(await _store().GetCommitSequenceAsync(ids[0])).IsEqualTo(stamp)
      .Because("the event left the hot store for the archive, which keeps its stamp");
  }

  [Test]
  public async Task AnEventInAnObjectArchive_AnswersTheStampItsPositionIndexKeepsAsync() {
    var archived = await EventCommitSequenceSeed.IndexAnObjectArchivedEventAsync(ConnectionString, 424242);

    await Assert.That(await _store().GetCommitSequenceAsync(archived)).IsEqualTo(424242L)
      .Because("an event archived to an object store keeps its stamp in the position index");
  }
}
