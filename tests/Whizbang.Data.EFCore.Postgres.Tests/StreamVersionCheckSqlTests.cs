// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

#pragma warning disable CA1707 // Test method names use underscores by convention.

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Optimistic concurrency on appends, in the store (#2659, migration 840): an awaited write whose event names the stream
/// version its unit of work read is appended only if the stream is still there, checked in the emit chain's append under
/// its per-stream locks; otherwise the whole write rolls back and the caller gets
/// <see cref="StreamVersionConflictException"/>. A write that names no version, or that nobody awaits, appends as before.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/840_AnAppendChecksTheStreamVersionItsReaderSaw.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/StreamVersionConflictRefusal.cs</code-under-test>
/// <docs>fundamentals/event-store/optimistic-concurrency</docs>
[Category("Integration")]
[Category("Shard2")]
public class StreamVersionCheckSqlTests : EFCoreTestBase {
  private const string EVENT_TYPE = "Probe.Contracts.Deposited, Probe.Contracts";

  [Test]
  public async Task Store_AnAwaitedEventNamingTheHeadItRead_IsStoredAtTheNextVersionAsync() {
    var stream = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream), _event(stream)]);
    var checkedEvent = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = 2 };

    await _storeAsync([checkedEvent]);

    await Assert.That(await _versionsAsync(stream)).IsEquivalentTo([1L, 2L, 3L]);
    await Assert.That(await _versionOfAsync(checkedEvent.MessageId)).IsEqualTo(3L);
  }

  [Test]
  public async Task Store_AnAwaitedEventNamingAnOlderVersion_RaisesAndStoresNothingAsync() {
    var stream = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream), _event(stream)]);
    var stale = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = 1 };
    var unrelated = _event((Guid)TrackedGuid.New()) with { RaiseOnMixedStream = true };

    var thrown = await Assert.That(async () => await _storeAsync([stale, unrelated])).Throws<StreamVersionConflictException>();

    await Assert.That(thrown!.StreamId).IsEqualTo(stream);
    await Assert.That(thrown.ExpectedVersion).IsEqualTo(1L);
    await Assert.That(thrown.ActualVersion).IsEqualTo(2L);
    await Assert.That(await _versionsAsync(stream)).IsEquivalentTo([1L, 2L]);
    await Assert.That(await _outboxHoldsAsync(stale.MessageId)).IsFalse();
    await Assert.That(await _outboxHoldsAsync(unrelated.MessageId)).IsFalse()
      .Because("an awaited write is all or nothing: its caller sees the conflict and nothing of the write is kept");
  }

  [Test]
  public async Task Store_TwoWritesNamingTheSameVersion_ExactlyOneIsStoredAsync() {
    // Two units of work read the stream at version 1 and both append. The per-stream lock orders the appends; whichever
    // runs second finds the stream at 2. Exactly one wins whatever the order, so the outcome needs no timing.
    var stream = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream)]);
    var first = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = 1 };
    var second = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = 1 };

    var outcomes = await Task.WhenAll(_outcomeAsync(first), _outcomeAsync(second));

    await Assert.That(outcomes.Count(o => o is null)).IsEqualTo(1);
    await Assert.That(outcomes.Count(o => o is StreamVersionConflictException)).IsEqualTo(1);
    await Assert.That(await _versionsAsync(stream)).IsEquivalentTo([1L, 2L]);
  }

  [Test]
  public async Task Store_TwoCreatorsOfANewStream_NamingVersionZero_ExactlyOneIsStoredAsync() {
    var stream = (Guid)TrackedGuid.New();
    var first = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = 0 };
    var second = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = 0 };

    var outcomes = await Task.WhenAll(_outcomeAsync(first), _outcomeAsync(second));

    await Assert.That(outcomes.Count(o => o is null)).IsEqualTo(1);
    await Assert.That(await _versionsAsync(stream)).IsEquivalentTo([1L]);
  }

  [Test]
  public async Task Store_TheUnitsLaterEventsInTheWrite_FollowTheCheckedOneAsync() {
    var stream = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream)]);
    var checkedEvent = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = 1 };
    var next = _event(stream) with { RaiseOnMixedStream = true };

    await _storeAsync([checkedEvent, next]);

    await Assert.That(await _versionOfAsync(checkedEvent.MessageId)).IsEqualTo(2L);
    await Assert.That(await _versionOfAsync(next.MessageId)).IsEqualTo(3L);
  }

  [Test]
  public async Task Store_AnotherUnitsEventEarlierInTheSameWrite_IsAConflictAsync() {
    // A batch can carry several units' messages; another unit's event ahead of the checked one moved the stream.
    var stream = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream)]);
    var other = _event(stream) with { RaiseOnMixedStream = true };
    var checkedEvent = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = 1 };

    await Assert.That(async () => await _storeAsync([other, checkedEvent])).Throws<StreamVersionConflictException>();

    await Assert.That(await _versionsAsync(stream)).IsEquivalentTo([1L]);
  }

  [Test]
  public async Task Store_AWriteNobodyAwaits_IsNotChecked_AndAppendsAsBeforeAsync() {
    // A background flush carries many callers' messages; one caller's stale read must not roll the others back.
    var stream = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream), _event(stream)]);
    var notAwaited = _event(stream) with { ExpectedStreamVersion = 0 };

    await _storeAsync([notAwaited]);

    await Assert.That(await _versionOfAsync(notAwaited.MessageId)).IsEqualTo(3L);
  }

  [Test]
  public async Task Store_AnElementWithNoExpectedVersion_AppendsAsBefore_TheRollingDeployCaseAsync() {
    // A producer built before 840 sends no ExpectedStreamVersion field at all: it is never checked.
    var stream = (Guid)TrackedGuid.New();
    await _storeAsync([_event(stream)]);
    var olderProducer = _event(stream) with { RaiseOnMixedStream = true };

    await _storeAsync([olderProducer]);

    await Assert.That(await _versionOfAsync(olderProducer.MessageId)).IsEqualTo(2L);
  }

  [Test]
  public async Task Store_TheElementThatCarriesTheVersion_IsNotStoredAnywhereAsync() {
    var stream = (Guid)TrackedGuid.New();
    var checkedEvent = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = 0 };

    await _storeAsync([checkedEvent]);

    await using var dbContext = CreateDbContext();
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
      "SELECT (o.metadata::text || o.event_data::text) LIKE '%ExpectedStreamVersion%' FROM wh_outbox o WHERE o.message_id = @id", conn);
    cmd.Parameters.AddWithValue("id", checkedEvent.MessageId);
    await Assert.That((bool)(await cmd.ExecuteScalarAsync())!).IsFalse()
      .Because("the version rides the call that stores the batch; the stored rows keep their shape");
  }

  [Test]
  public async Task Store_ARestoreOfAnEventAlreadyStored_IsNotRefusedAsync() {
    // The same id stored again (a retry's republish) is skipped by the append; it is not a stream that moved.
    var stream = (Guid)TrackedGuid.New();
    var once = _event(stream);
    await _storeAsync([once, _event(stream)]);
    await _deleteOutboxAsync(once.MessageId);

    await _storeAsync([once with { RaiseOnMixedStream = true, ExpectedStreamVersion = 0 }]);

    await Assert.That(await _versionsAsync(stream)).IsEquivalentTo([1L, 2L]);
  }

  // ===== A stream whose hot events are gone while its ledger row records a version (#2659) =====

  [Test]
  public async Task Store_AStreamOnlyItsLedgerRowRecords_ReadThroughTheEventStore_ThenAppended_IsStoredAsync() {
    var stream = (Guid)TrackedGuid.New();
    await _ledgerOnlyAsync(stream, lastVersion: 5, state: "Active");
    var head = await _headAsync(stream);
    var checkedEvent = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = head };

    await _storeAsync([checkedEvent]);

    await Assert.That(head).IsEqualTo(0L)
      .Because("the append numbers an open stream with no hot events from 0, and the read reads the head the check reads");
    await Assert.That(await _versionOfAsync(checkedEvent.MessageId)).IsEqualTo(1L);
  }

  [Test]
  public async Task Store_AStreamOnlyItsLedgerRowRecords_AStaleReadOfIt_StillConflictsAsync() {
    var stream = (Guid)TrackedGuid.New();
    await _ledgerOnlyAsync(stream, lastVersion: 5, state: "Active");
    var head = await _headAsync(stream);
    await _storeAsync([_event(stream)]);
    var stale = _event(stream) with { RaiseOnMixedStream = true, ExpectedStreamVersion = head };

    var thrown = await Assert.That(async () => await _storeAsync([stale])).Throws<StreamVersionConflictException>();

    await Assert.That(thrown!.ExpectedVersion).IsEqualTo(0L);
    await Assert.That(thrown.ActualVersion).IsEqualTo(1L);
    await Assert.That(await _versionsAsync(stream)).IsEquivalentTo([1L]);
  }

  [Test]
  public async Task GetStreamHead_OfAStreamArchivedWhole_IsTheVersionItsLedgerRowRecordsAsync() {
    // An archived stream's next generation continues from its ledger row's last version, and its head says so.
    var stream = (Guid)TrackedGuid.New();
    await _ledgerOnlyAsync(stream, lastVersion: 5, state: "Archived");

    await Assert.That(await _headAsync(stream)).IsEqualTo(5L);
  }

  private async Task<long> _headAsync(Guid stream) {
    await using var dbContext = CreateDbContext();
    IEventStore store = new EFCoreEventStore<WorkCoordinationDbContext>(dbContext);
    return await store.GetStreamHeadAsync(stream);
  }

  private async Task _ledgerOnlyAsync(Guid stream, long lastVersion, string state) {
    await using var dbContext = CreateDbContext();
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state)
      VALUES (@stream, 'Probe.Contracts.Account', NOW(), date_trunc('hour', NOW()), @last, @state)
      """, conn);
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue("last", lastVersion);
    cmd.Parameters.AddWithValue(nameof(state), state);
    await cmd.ExecuteNonQueryAsync();
  }

  private static OutboxMessage _event(Guid stream) =>
    CreateTestOutboxMessage((Guid)TrackedGuid.New(), "version-topic", stream, isEvent: true) with { MessageType = EVENT_TYPE };

  private async Task _storeAsync(OutboxMessage[] messages) {
    await using var dbContext = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(dbContext, JsonContextRegistry.CreateCombinedOptions());
    await coordinator.StoreOutboxMessagesAsync(messages, partitionCount: 10000);
  }

  private async Task<Exception?> _outcomeAsync(OutboxMessage message) {
    try {
      await _storeAsync([message]);
      return null;
    } catch (StreamVersionConflictException conflict) {
      return conflict;
    }
  }

  private async Task<List<long>> _versionsAsync(Guid stream) {
    await using var dbContext = CreateDbContext();
    var versions = await dbContext.Events.AsNoTracking().Where(e => e.StreamId == stream).OrderBy(e => e.Version)
      .Select(e => e.Version).ToListAsync();
    return [.. versions.Select(v => (long)v)];
  }

  private async Task<long?> _versionOfAsync(Guid eventId) {
    await using var dbContext = CreateDbContext();
    var version = await dbContext.Events.AsNoTracking().Where(e => e.Id == eventId).Select(e => (int?)e.Version).FirstOrDefaultAsync();
    return version;
  }

  private async Task<bool> _outboxHoldsAsync(Guid messageId) {
    await using var dbContext = CreateDbContext();
    return await dbContext.Outbox.AsNoTracking().AnyAsync(o => o.MessageId == messageId);
  }

  private async Task _deleteOutboxAsync(Guid messageId) {
    await using var dbContext = CreateDbContext();
    await dbContext.Outbox.Where(o => o.MessageId == messageId).ExecuteDeleteAsync();
  }
}
