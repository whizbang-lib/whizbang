// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3335: the replay of unfinished lifecycles reads a whole day of events, or more, in pages, and counts the ones before
/// it. Every time is taken from the database's clock.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/OrphanedLifecycleEventsSql.cs</code-under-test>
/// <docs>operations/workers/perspective-worker#startup-sequence</docs>
[Category("Shard4")]
public class OrphanedLifecycleReplaySqlTests : EFCoreTestBase {
  private const string EVENT_TYPE = "Whizbang.Tests.ReplayedEvent";
  private const string PERSPECTIVE = "P.Replayed";
  private static readonly Dictionary<string, IReadOnlyList<string>> _expected = new() { [EVENT_TYPE] = [PERSPECTIVE] };

  /// <summary>
  /// A day of unfinished events, some stored at one moment, some an hour or more apart, comes back page by page: each
  /// event once, oldest first, although none of them gains a completion marker on the way.
  /// </summary>
  [Test]
  public async Task Pages_ReturnEveryEventOfTheWindowOnce_OldestFirstAsync() {
    await using var dbContext = CreateDbContext();
    var connection = await _openAsync(dbContext);
    var coordinator = _coordinator(dbContext);
    var now = await coordinator.GetDatabaseTimeAsync();
    var stored = new List<Guid>();
    foreach (var ago in new[] { 23.5, 23.5, 23.5, 20, 19.9, 6, 1, 0.5, 0.25 }) {
      stored.Add(await _storeAsync(connection, now.AddHours(-ago)));
    }

    var read = new List<Guid>();
    var pages = 0;
    OrphanedLifecyclePosition? position = null;
    do {
      var page = await coordinator.GetOrphanedLifecycleEventsAsync(_expected, new OrphanedLifecycleWindow(now.AddHours(-24), now), position, maxOrphans: 2);
      await Assert.That(page.Events.Count).IsLessThanOrEqualTo(2);
      read.AddRange(page.Events.Select(e => e.EventId));
      position = page.Next;
      pages++;
    } while (position is not null);

    await Assert.That(read.Count).IsEqualTo(stored.Count);
    await Assert.That(read.Take(3)).IsEquivalentTo(stored.Take(3)).Because("three events share their moment, and their ids order them");
    await Assert.That(read.Skip(3).SequenceEqual(stored.Skip(3))).IsTrue();
    await Assert.That(pages).IsEqualTo(5);
  }

  /// <summary>An event stored at the window's first moment is in it; one stored at its end is not.</summary>
  [Test]
  public async Task AnEventIsInTheWindow_FromItsStartUpToItsEndAsync() {
    await using var dbContext = CreateDbContext();
    var connection = await _openAsync(dbContext);
    var coordinator = _coordinator(dbContext);
    var now = await coordinator.GetDatabaseTimeAsync();
    var from = now.AddHours(-24);
    await _storeAsync(connection, from.AddMilliseconds(-1));
    var atTheStart = await _storeAsync(connection, from);
    await _storeAsync(connection, now);

    var page = await coordinator.GetOrphanedLifecycleEventsAsync(_expected, new OrphanedLifecycleWindow(from, now));

    await Assert.That(page.Events.Select(e => e.EventId)).IsEquivalentTo([atTheStart]);
    await Assert.That(page.Next).IsNull();
  }

  /// <summary>The count is of the unfinished events between the two moments: not of a finished one, nor of one outside.</summary>
  [Test]
  public async Task Count_IsOfTheUnfinishedEventsInTheSpanAloneAsync() {
    await using var dbContext = CreateDbContext();
    var connection = await _openAsync(dbContext);
    var coordinator = _coordinator(dbContext);
    var now = await coordinator.GetDatabaseTimeAsync();
    await _storeAsync(connection, now.AddDays(-8));
    await _storeAsync(connection, now.AddDays(-6));
    await _storeAsync(connection, now.AddDays(-2));
    await coordinator.RecordLifecycleCompletionAsync(await _storeAsync(connection, now.AddDays(-2)));
    await _storeAsync(connection, now.AddHours(-1));

    var count = await coordinator.CountOrphanedLifecycleEventsAsync(_expected, now.AddDays(-7), now.AddDays(-1));

    await Assert.That(count).IsEqualTo(2L);
    await Assert.That(await coordinator.CountOrphanedLifecycleEventsAsync([], now.AddDays(-7), now)).IsEqualTo(0L);
  }

  /// <summary>
  /// With no start, the count begins at the oldest completion marker, so events from before markers were kept are not taken
  /// for lost ones; with no marker at all it counts nothing.
  /// </summary>
  [Test]
  public async Task Count_WithNoStart_BeginsAtTheOldestMarkerAsync() {
    await using var dbContext = CreateDbContext();
    var connection = await _openAsync(dbContext);
    var coordinator = _coordinator(dbContext);
    var now = await coordinator.GetDatabaseTimeAsync();
    await _storeAsync(connection, now.AddDays(-30));
    await _storeAsync(connection, now.AddDays(-2));

    var withNoMarker = await coordinator.CountOrphanedLifecycleEventsAsync(_expected, null, now.AddDays(-1));
    var finished = await _storeAsync(connection, now.AddDays(-3));
    await _executeAsync(connection, "INSERT INTO wh_lifecycle_completions (event_id, instance_id, completed_at) VALUES (@id, @id, @at)",
      ("id", finished), ("at", now.AddDays(-3)));
    var withOne = await coordinator.CountOrphanedLifecycleEventsAsync(_expected, null, now.AddDays(-1));

    await Assert.That((withNoMarker, withOne)).IsEqualTo((0L, 1L));
  }

  /// <summary>
  /// Under a coordinator gate each statement takes a slot of its own: with one slot in all, a day of slices, the count and
  /// the recheck each run to their end, and the slot is free after them.
  /// </summary>
  [Test]
  public async Task UnderAGateOfOneSlot_EveryReadRuns_AndTheSlotIsFreeAfterwardsAsync() {
    await using var dbContext = CreateDbContext();
    var connection = await _openAsync(dbContext);
    using var gate = new WorkCoordinatorGate(maxConcurrent: 1, logger: NullLogger<WorkCoordinatorGate>.Instance);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(dbContext, JsonContextRegistry.CreateCombinedOptions(), gate: gate);
    var now = await coordinator.GetDatabaseTimeAsync();
    var eventId = await _storeAsync(connection, now.AddHours(-3));

    var page = await coordinator.GetOrphanedLifecycleEventsAsync(_expected, new OrphanedLifecycleWindow(now.AddHours(-24), now));
    var count = await coordinator.CountOrphanedLifecycleEventsAsync(_expected, now.AddHours(-24), now);

    await Assert.That(page.Events.Select(e => e.EventId)).IsEquivalentTo([eventId]);
    await Assert.That(count).IsEqualTo(1L);
    using var free = await gate.AcquireAsync(CancellationToken.None);
  }

  /// <summary>The recheck before an event is replayed sees its marker as soon as it is recorded.</summary>
  [Test]
  public async Task IsLifecycleCompleted_IsTrueOnceTheMarkerIsRecordedAsync() {
    await using var dbContext = CreateDbContext();
    var connection = await _openAsync(dbContext);
    var coordinator = _coordinator(dbContext);
    var eventId = await _storeAsync(connection, await coordinator.GetDatabaseTimeAsync());

    var before = await coordinator.IsLifecycleCompletedAsync(eventId);
    await coordinator.RecordLifecycleCompletionAsync(eventId);

    await Assert.That((before, await coordinator.IsLifecycleCompletedAsync(eventId))).IsEqualTo((false, true));
  }

  /// <summary>The window's clock is the one that stamps <c>created_at</c>, not the host's.</summary>
  [Test]
  public async Task DatabaseTime_IsTheDatabasesClockAsync() {
    await using var dbContext = CreateDbContext();
    var connection = await _openAsync(dbContext);
    var coordinator = _coordinator(dbContext);

    var before = await _clockAsync(connection);
    var read = await coordinator.GetDatabaseTimeAsync();
    var after = await _clockAsync(connection);

    await Assert.That(read).IsGreaterThanOrEqualTo(before);
    await Assert.That(read).IsLessThanOrEqualTo(after);
  }

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext dbContext) =>
    new(dbContext, JsonContextRegistry.CreateCombinedOptions());

  private static async Task<NpgsqlConnection> _openAsync(DbContext dbContext) {
    var connection = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    if (connection.State != System.Data.ConnectionState.Open) {
      await connection.OpenAsync();
    }
    return connection;
  }

  /// <summary>Stores an event of a stream of its own at <paramref name="at"/>, applied by its one perspective.</summary>
  private static async Task<Guid> _storeAsync(NpgsqlConnection connection, DateTimeOffset at) {
    var eventId = (Guid)TrackedGuid.New();
    await _executeAsync(connection, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, created_at)
      VALUES (@id, @id, @id, 'agg', @type, '{}'::jsonb, 1, @at);
      INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@id, '{}'::jsonb, '{}'::jsonb);
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
      VALUES (@id, @perspective, @id, 1, @at)
      """, ("id", eventId), ("type", EVENT_TYPE), ("perspective", PERSPECTIVE), ("at", at));
    return eventId;
  }

  private static async Task<DateTimeOffset> _clockAsync(NpgsqlConnection connection) {
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = "SELECT clock_timestamp()";
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return reader.GetFieldValue<DateTimeOffset>(0);
  }

  private static async Task _executeAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync();
  }
}
