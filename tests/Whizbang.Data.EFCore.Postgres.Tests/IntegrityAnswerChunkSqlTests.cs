// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3293: the consumer's record of an origin's answer in several chunks, against the real schema
/// (<c>wh_integrity_record_answer_chunk</c>). The window of such an answer is certified once every chunk of that one answer
/// matched, so the store answers "complete" to exactly one call per answer, whatever order the chunks come in and whichever
/// instance compares each; a chunk recorded twice, a chunk that disagrees with its answer's shape, and chunks of another
/// answer never stand in for a missing one.
/// </summary>
/// <docs>resilience/stream-integrity#an-answer-in-several-chunks-is-assembled</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1640_AnAnswerInSeveralChunksIsAssembled.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityAnswerChunkSqlTests : EFCoreTestBase {
  private static readonly DateTimeOffset _at = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);
  private readonly List<WorkCoordinationDbContext> _contexts = [];

  [Test]
  public async Task AnAnswer_CompletesOnce_OnItsLastDistinctChunk_InAnyOrderAsync() {
    var coordinator = _coordinator();
    var origin = (Guid)TrackedGuid.New();
    var answer = (Guid)TrackedGuid.New();

    var first = await coordinator.IntegrityRecordAnswerChunkAsync(origin, answer, 2, 3, 0, 100, _at);
    var again = await coordinator.IntegrityRecordAnswerChunkAsync(origin, answer, 2, 3, 0, 100, _at);
    var second = await coordinator.IntegrityRecordAnswerChunkAsync(origin, answer, 0, 3, 0, 100, _at);
    var last = await coordinator.IntegrityRecordAnswerChunkAsync(origin, answer, 1, 3, 0, 100, _at);

    await Assert.That((first.Completed, again.Completed, second.Completed)).IsEqualTo((false, false, false))
      .Because("a chunk recorded twice counts once, so two of three chunks never complete the answer");
    await Assert.That(last).IsEqualTo(new IntegrityAnswerChunkRecorded(true, false));
    await Assert.That(await _rowsAsync(origin)).IsEqualTo(0L).Because("a completed answer is forgotten");
  }

  [Test]
  public async Task AChunkThatDisagreesWithItsAnswersShape_IsNotCountedAsync() {
    var coordinator = _coordinator();
    var origin = (Guid)TrackedGuid.New();
    var answer = (Guid)TrackedGuid.New();
    await coordinator.IntegrityRecordAnswerChunkAsync(origin, answer, 0, 2, 0, 100, _at);

    var otherCount = await coordinator.IntegrityRecordAnswerChunkAsync(origin, answer, 1, 3, 0, 100, _at);
    var otherWindow = await coordinator.IntegrityRecordAnswerChunkAsync(origin, answer, 1, 2, 0, 200, _at);
    var right = await coordinator.IntegrityRecordAnswerChunkAsync(origin, answer, 1, 2, 0, 100, _at);

    await Assert.That((otherCount.Completed, otherWindow.Completed)).IsEqualTo((false, false));
    await Assert.That(right.Completed).IsTrue().Because("only a chunk of the answer's own count and window counts");
  }

  [Test]
  public async Task AChunkOutsideItsAnswer_IsRefused_AndRecordsNothingAsync() {
    var coordinator = _coordinator();
    var origin = (Guid)TrackedGuid.New();
    var answer = (Guid)TrackedGuid.New();

    List<IntegrityAnswerChunkRecorded> refused = [
      await coordinator.IntegrityRecordAnswerChunkAsync(origin, answer, 2, 2, 0, 100, _at),
      await coordinator.IntegrityRecordAnswerChunkAsync(origin, answer, -1, 2, 0, 100, _at),
      await coordinator.IntegrityRecordAnswerChunkAsync(origin, answer, 0, 1, 0, 100, _at),
      await coordinator.IntegrityRecordAnswerChunkAsync(origin, answer, 0, 2, 100, 100, _at),
    ];

    await Assert.That(refused.TrueForAll(r => r == default)).IsTrue();
    await Assert.That(await _rowsAsync(origin)).IsEqualTo(0L);
  }

  [Test]
  public async Task ChunksOfTwoAnswersForOneWindow_NeverCompleteEachOther_AndTheLaterSaysAnEarlierIsIncompleteAsync() {
    var coordinator = _coordinator();
    var origin = (Guid)TrackedGuid.New();
    var earlier = (Guid)TrackedGuid.New();
    var later = (Guid)TrackedGuid.New();
    await coordinator.IntegrityRecordAnswerChunkAsync(origin, earlier, 0, 2, 0, 100, _at);
    var otherWindow = await coordinator.IntegrityRecordAnswerChunkAsync(origin, (Guid)TrackedGuid.New(), 0, 2, 100, 200, _at);
    var otherOrigin = await coordinator.IntegrityRecordAnswerChunkAsync((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), 0, 2, 0, 100, _at);

    var next = await coordinator.IntegrityRecordAnswerChunkAsync(origin, later, 1, 2, 0, 100, _at.AddHours(1));
    var completes = await coordinator.IntegrityRecordAnswerChunkAsync(origin, later, 0, 2, 0, 100, _at.AddHours(1));

    await Assert.That((otherWindow.EarlierIncomplete, otherOrigin.EarlierIncomplete)).IsEqualTo((false, false))
      .Because("only another answer of the same origin and window is an earlier answer for it");
    await Assert.That(next).IsEqualTo(new IntegrityAnswerChunkRecorded(false, true))
      .Because("the earlier answer's chunk 0 does not complete the later answer's chunk 1");
    await Assert.That(completes.Completed).IsTrue();
    await Assert.That(await _rowsAsync(origin)).IsEqualTo(1L)
      .Because("certifying the window forgets every answer for it; another window's is kept");
  }

  [Test]
  public async Task AnAnswerWhoseFirstChunkIsADayOld_IsForgotten_AndNeverCompletesAsync() {
    var coordinator = _coordinator();
    var origin = (Guid)TrackedGuid.New();
    var stale = (Guid)TrackedGuid.New();
    var other = (Guid)TrackedGuid.New();
    await coordinator.IntegrityRecordAnswerChunkAsync(origin, stale, 0, 2, 0, 100, _at);
    await coordinator.IntegrityRecordAnswerChunkAsync(origin, other, 0, 2, 100, 200, _at);

    var late = await coordinator.IntegrityRecordAnswerChunkAsync(origin, stale, 1, 2, 0, 100, _at.AddDays(1).AddSeconds(1));

    await Assert.That(late.Completed).IsFalse().Because("chunks a day apart are not one answer compared together");
    await Assert.That(await _rowsAsync(origin)).IsEqualTo(0L).Because("the forgotten answer and every other a day old are pruned");
  }

  [Test]
  public async Task AnEarlierAnswerADayOld_IsStillReportedOnce_ThenPrunedAsync() {
    var coordinator = _coordinator();
    var origin = (Guid)TrackedGuid.New();
    await coordinator.IntegrityRecordAnswerChunkAsync(origin, (Guid)TrackedGuid.New(), 0, 2, 0, 100, _at);

    var next = await coordinator.IntegrityRecordAnswerChunkAsync(origin, (Guid)TrackedGuid.New(), 0, 2, 0, 100, _at.AddDays(2));
    var after = await coordinator.IntegrityRecordAnswerChunkAsync(origin, (Guid)TrackedGuid.New(), 0, 2, 0, 100, _at.AddDays(2));

    await Assert.That(next.EarlierIncomplete).IsTrue()
      .Because("an audit that asks the stuck window again a day later still learns the earlier answer was never certified");
    await Assert.That(after.EarlierIncomplete).IsTrue().Because("the answer just before it is incomplete too");
    await Assert.That(await _rowsAsync(origin)).IsEqualTo(2L).Because("the day-old answer was pruned once reported");
  }

  [Test]
  public async Task RecordingAChunk_HoldsItsAnswersRowUntilItsTransactionEnds_SoTwoLastChunksCannotBothCompleteAsync() {
    var origin = (Guid)TrackedGuid.New();
    var answer = (Guid)TrackedGuid.New();
    // The answer's row exists (its first chunk committed). The same chunk is recorded again in a transaction still open: it
    // changes nothing, so only the read of the row under its lock (FOR UPDATE) can hold it, and the second call to decide an
    // answer's last chunk waits for the first.
    await _coordinator().IntegrityRecordAnswerChunkAsync(origin, answer, 0, 3, 0, 100, _at);
    await using var holder = new NpgsqlConnection(ConnectionString);
    await holder.OpenAsync();
    await using var tx = await holder.BeginTransactionAsync();
    await using (var record = holder.CreateCommand()) {
      record.Transaction = tx;
      record.CommandText = "SELECT * FROM wh_integrity_record_answer_chunk(@o, @a, 0, 3, 0, 100, @at)";
      record.Parameters.AddWithValue("o", origin);
      record.Parameters.AddWithValue("a", answer);
      record.Parameters.AddWithValue("at", _at);
      await record.ExecuteNonQueryAsync();
    }

    await using var other = new NpgsqlConnection(ConnectionString);
    await other.OpenAsync();
    await using var probe = other.CreateCommand();
    probe.CommandText = "SELECT 1 FROM wh_integrity_answer_chunks WHERE origin_service_id = @o AND answer_id = @a FOR UPDATE NOWAIT";
    probe.Parameters.AddWithValue("o", origin);
    probe.Parameters.AddWithValue("a", answer);

    var refused = await Assert.That(async () => await probe.ExecuteScalarAsync()).Throws<PostgresException>();
    await Assert.That(refused!.SqlState).IsEqualTo(PostgresErrorCodes.LockNotAvailable)
      .Because("the row lock serializes the chunks of one answer: the last chunk is decided by one call only");
    await tx.RollbackAsync();
  }

  private async Task<long> _rowsAsync(Guid origin) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COUNT(*) FROM wh_integrity_answer_chunks WHERE origin_service_id = @o";
    cmd.Parameters.AddWithValue("o", origin);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private IWorkCoordinator _coordinator() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    var whizbangMetrics = new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
    return new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions(),
      metrics: new WorkCoordinatorMetrics(whizbangMetrics, new StreamIntegrityMetrics(whizbangMetrics)));
  }

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }
}
