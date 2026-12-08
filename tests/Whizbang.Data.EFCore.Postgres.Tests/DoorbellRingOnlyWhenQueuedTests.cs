// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Census CPU finding (doorbells rung unconditionally): after each hot-path call the coordinator runs
/// <c>SELECT ring_doorbells()</c> as its own round trip and autocommit transaction, whether or not the call queued a
/// doorbell (<c>DoorbellRinger.RingAsync</c>, called unconditionally from the completion and flush paths). On the census
/// an idle 19-instance environment made about 600 ring calls a minute (2,200 on the live one, about 2.2 per claim).
/// </summary>
/// <remarks>
/// <para>
/// A call count, not a timing: the per-test database's <c>ring_doorbells</c> is wrapped by one that records each call
/// and then rings as before, so every ring the coordinator makes is counted exactly. The calls exercised queue nothing:
/// a flush with nothing in it, and a perspective completion that names only work rows (no cursor, so
/// <c>complete_perspective</c> queues no doorbell).
/// </para>
/// <para>
/// Passes only when neither call rings. The wrapper's own count is checked with a direct call, so a broken wrapper cannot
/// pass the test by counting nothing.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DoorbellRinger.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class DoorbellRingOnlyWhenQueuedTests : EFCoreTestBase {
  [Test]
  public async Task HotPathCallsThatQueueNoDoorbell_RingNothingAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _countRingsAsync(conn);
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());

    await coordinator.FlushCompletionsAsync(new FlushCompletionsRequest(), CancellationToken.None);
    var afterFlush = await _ringsAsync(conn);
    await coordinator.CompletePerspectiveAsync([], [(Guid)TrackedGuid.New()], null, debugMode: false, CancellationToken.None);
    var afterCompletion = await _ringsAsync(conn) - afterFlush;

    await _executeAsync(conn, "SELECT ring_doorbells()");
    await Assert.That(await _ringsAsync(conn)).IsEqualTo(afterFlush + afterCompletion + 1)
      .Because("precondition: the wrapper counts every ring_doorbells call");
    await Assert.That((afterFlush, afterCompletion)).IsEqualTo((0L, 0L))
      .Because($"a call that queued no doorbell has nothing to ring; the flush rang {afterFlush} time(s) and the "
        + $"work-only completion {afterCompletion} time(s), each a round trip and a transaction of its own");
  }

  /// <summary>
  /// #2937: a call that queues doorbells says so, once per transaction, in its own response, and the watch then rings
  /// them: the positive control of the test above, through the same watch the coordinators use.
  /// </summary>
  [Test]
  public async Task AHotPathCallThatQueuesADoorbell_RingsItAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var notices = new List<string>();
    conn.Notice += (_, e) => notices.Add(e.Notice.MessageText);
    using var doorbells = DoorbellRinger.Watch(conn);

    await _executeAsync(conn, "SELECT _queue_doorbell('wh_watch_test', 'a'), _queue_doorbell('wh_watch_test', 'b')");
    var rung = await doorbells.RingIfQueuedAsync(DoorbellRinger.FUNCTION_NAME, logger: null, CancellationToken.None);

    await Assert.That(doorbells.Queued).IsTrue();
    await Assert.That(notices.Count(n => n == DoorbellRinger.QUEUED_NOTICE)).IsEqualTo(1)
      .Because("the notice is raised once per transaction, however many doorbells it queues");
    await Assert.That(rung).IsEqualTo(2).Because("the watch saw the notice and rang both doorbells");
  }

  /// <summary>
  /// #2937: the notice is raised once per transaction: a second transaction that queues raises it again, and a statement
  /// that queues nothing raises nothing.
  /// </summary>
  [Test]
  public async Task ATransactionThatQueuesDoorbells_RaisesTheNoticeOnceAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var notices = 0;
    conn.Notice += (_, e) => notices += e.Notice.MessageText == DoorbellRinger.QUEUED_NOTICE ? 1 : 0;

    await using (var tx = await conn.BeginTransactionAsync()) {
      await _executeAsync(conn, "SELECT _queue_doorbell('wh_watch_test', 'a')", tx);
      await _executeAsync(conn, "SELECT _queue_doorbell('wh_watch_test', 'b')", tx);
      await tx.CommitAsync();
    }
    var afterFirst = notices;
    await _executeAsync(conn, "SELECT 1");
    var afterNothing = notices;
    await _executeAsync(conn, "SELECT _queue_doorbell('wh_watch_test', 'c')");

    await Assert.That((afterFirst, afterNothing, notices)).IsEqualTo((1, 1, 2))
      .Because("one notice per transaction that queued, none for one that queued nothing");
  }

  /// <summary>
  /// #2937: a call inside its caller's own transaction cannot ring what it queued (nothing is committed yet); the doorbell
  /// is owed, and the watched calls that follow ring it although they queued nothing, until the owed window has passed.
  /// The window is measured on a fake clock.
  /// </summary>
  [Test]
  public async Task ADoorbellQueuedInsideACallersTransaction_IsRungByTheNextCallsAsync() {
    var time = new FakeTimeProvider();
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using (var quiet = await conn.BeginTransactionAsync()) {
      using var nothingQueued = DoorbellRinger.Watch(conn);
      await _executeAsync(conn, "SELECT 1", quiet);
      await nothingQueued.RingIfQueuedAsync(DoorbellRinger.FUNCTION_NAME, insideCallersTransaction: true, logger: null, time, CancellationToken.None);
      await quiet.CommitAsync();
    }
    // A doorbell queued outside any watch: only a ring takes it, so a ring here shows something was owed.
    await _executeAsync(conn, "SELECT _queue_doorbell('wh_watch_test', 'unwatched')");
    int rungAfterQuiet;
    using (var afterQuiet = DoorbellRinger.Watch(conn)) {
      rungAfterQuiet = await afterQuiet.RingIfQueuedAsync(
        DoorbellRinger.FUNCTION_NAME, insideCallersTransaction: false, logger: null, time, CancellationToken.None);
    }
    await Assert.That(rungAfterQuiet).IsEqualTo(0)
      .Because("a call inside its caller's transaction that queued nothing owes nothing, so the next call rings nothing");
    await _executeAsync(conn, "SELECT ring_doorbells()");
    await using (var tx = await conn.BeginTransactionAsync()) {
      using var inside = DoorbellRinger.Watch(conn);
      await _executeAsync(conn, "SELECT _queue_doorbell('wh_watch_test', 'owed')", tx);
      var rungInside = await inside.RingIfQueuedAsync(DoorbellRinger.FUNCTION_NAME, insideCallersTransaction: true, logger: null, time, CancellationToken.None);
      await Assert.That(rungInside).IsEqualTo(0).Because("inside the caller's transaction nothing is rung");
      await tx.CommitAsync();
    }

    async Task<int> nextCallAsync() {
      using var watch = DoorbellRinger.Watch(conn);
      return await watch.RingIfQueuedAsync(DoorbellRinger.FUNCTION_NAME, insideCallersTransaction: false, logger: null, time, CancellationToken.None);
    }
    var rungNext = await nextCallAsync();
    await _executeAsync(conn, "SELECT _queue_doorbell('wh_watch_test', 'left')");   // queued without a watch: owed or not, only a ring takes it
    time.Advance(DoorbellRinger.OwedRingWindow - TimeSpan.FromTicks(1));
    var rungInsideWindow = await nextCallAsync();
    await _executeAsync(conn, "SELECT _queue_doorbell('wh_watch_test', 'late')");
    time.Advance(TimeSpan.FromTicks(1));
    var rungAfterWindow = await nextCallAsync();

    await Assert.That(rungNext).IsEqualTo(1).Because("the next call rings the owed doorbell, though it queued nothing");
    await Assert.That(rungInsideWindow).IsEqualTo(1).Because("inside the window every call rings");
    await Assert.That(rungAfterWindow).IsEqualTo(0).Because("past the window nothing is owed, and this call queued nothing");
  }

  /// <summary>
  /// #2937: an inbox store queues no doorbell (the claim that copies its rows does), so it rings nothing, inside its
  /// caller's own transaction (where nothing it queued would be committed yet) or outside one, and owes the next call
  /// nothing.
  /// </summary>
  [Test]
  public async Task AnInboxStore_InsideItsCallersTransactionOrNot_RingsNothingAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _countRingsAsync(conn);
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());

    long inside;
    await using (var tx = await ctx.Database.BeginTransactionAsync()) {
      await coordinator.StoreInboxMessagesAsync([_inboxMessage()], partitionCount: 100);
      inside = await _ringsAsync(conn);
      await tx.CommitAsync();
    }
    await coordinator.StoreInboxMessagesAsync([_inboxMessage()], partitionCount: 100);
    var outside = await _ringsAsync(conn) - inside;

    await _executeAsync(conn, "SELECT ring_doorbells()");
    await Assert.That(await _ringsAsync(conn)).IsEqualTo(inside + outside + 1)
      .Because("precondition: the wrapper counts every ring_doorbells call");
    await Assert.That((inside, outside)).IsEqualTo((0L, 0L))
      .Because("a store that queued no doorbell rings nothing, inside its caller's transaction or after it");
  }

  private static InboxMessage _inboxMessage() {
    var messageId = (Guid)TrackedGuid.New();
    return new() {
      MessageId = messageId,
      HandlerName = "DoorbellProbeHandler",
      Envelope = new MessageEnvelope<System.Text.Json.JsonElement> {
        MessageId = MessageId.From(messageId),
        Payload = System.Text.Json.JsonElement.Parse("""{"probe":1}"""),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
      },
      EnvelopeType = EnvelopeTypeNameHelper.Format(INBOX_TYPE),
      StreamId = (Guid)TrackedGuid.New(),
      IsEvent = true,
      Flags = EventFlags.None,
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
      MessageType = INBOX_TYPE,
    };
  }

  private const string INBOX_TYPE = "Upstream.Contracts.DoorbellProbed, Upstream.Contracts";

  /// <summary>Wraps the database's ring_doorbells with one that records each call, then rings as before.</summary>
  private static Task _countRingsAsync(NpgsqlConnection conn) => _executeAsync(conn, """
    ALTER FUNCTION ring_doorbells(INTEGER) RENAME TO ring_doorbells_counted_inner;
    CREATE TABLE test_ring_calls (called_at TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp());
    CREATE FUNCTION ring_doorbells(p_max INTEGER DEFAULT 1000) RETURNS INTEGER LANGUAGE plpgsql AS $$
    BEGIN
      INSERT INTO test_ring_calls DEFAULT VALUES;
      RETURN ring_doorbells_counted_inner(p_max);
    END;
    $$;
    """);

  [Test]
  public async Task TheWatch_RefusesANullConnectionFunctionOrClockAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    using var watch = DoorbellRinger.Watch(conn);
    await Assert.That(() => DoorbellRinger.Watch(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => watch.RingIfQueuedAsync(null!, logger: null, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => watch.RingIfQueuedAsync(DoorbellRinger.FUNCTION_NAME, false, null, null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  private static async Task<long> _ringsAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COUNT(*) FROM test_ring_calls";
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, NpgsqlTransaction? tx = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Transaction = tx;
    await cmd.ExecuteNonQueryAsync();
  }
}
