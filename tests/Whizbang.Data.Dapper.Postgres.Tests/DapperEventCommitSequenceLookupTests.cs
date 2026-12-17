// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Data;
using Whizbang.Core.Messaging;
using Whizbang.Core.Policies;
using Whizbang.Data.Dapper.Custom;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3193 on the Dapper driver: <c>GetCommitSequenceAsync</c> answers an event's commit sequence wherever the event lives,
/// through the same statement as the EF Core driver (<c>EventCommitSequenceLookupTests</c>). The driver answered none
/// before, so every replay start on it read as unstamped, and under #3154's commit-order rule no stamped collective after
/// a snapshot folded.
/// </summary>
/// <docs>fundamentals/events/archive-store#version-questions</docs>
public class DapperEventCommitSequenceLookupTests : PostgresTestBase {
#pragma warning disable CA1859 // Interface typing is the point: callers hold an IEventStore.
  private IEventStore _store() {
#pragma warning restore CA1859
    var jsonOptions = JsonOptionsHelper.CreateOptions();
    return new DapperPostgresEventStore(
      ConnectionFactory,
      Executor,
      jsonOptions,
      new EventEnvelopeJsonbAdapter(jsonOptions),
      new JsonbSizeValidator(NullLogger<JsonbSizeValidator>.Instance),
      new PolicyEngine(),
      null,
      NullLogger<DapperPostgresEventStore>.Instance);
  }

  [Test]
  public async Task AHotEvent_AnswersItsStamp_OrNoneWhileUnstampedAsync() {
    var (_, ids) = await EventCommitSequenceSeed.SeedAsync(ConnectionString, 2);
    await EventCommitSequenceSeed.ExecuteAsync(ConnectionString, $"UPDATE wh_event_store SET commit_sequence = NULL WHERE event_id = '{ids[1]}'");

    await Assert.That(await _store().GetCommitSequenceAsync(ids[0])).IsEqualTo(await EventCommitSequenceSeed.StampOfAsync(ConnectionString, ids[0]));
    await Assert.That(await _store().GetCommitSequenceAsync(ids[1])).IsNull().Because("a hot event not stamped yet has no sequence");
    await Assert.That(await _store().GetCommitSequenceAsync(Guid.CreateVersion7())).IsNull().Because("the control: an event the store never held");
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
