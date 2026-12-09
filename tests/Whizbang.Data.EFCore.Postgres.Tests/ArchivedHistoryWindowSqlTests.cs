// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2961, the rules of the fix in one store: a cut records where the history it removed sat, so the settled head a
/// windowed answer is capped at (<c>integrity_settled_max</c>) still reaches it, never past an unsettled event of the
/// lane, and the window's fold counts what was removed from an epoch no seal answers for, only when every position it
/// removed lies inside the window. A removed row with no recorded positions (written before 1090) is never vouched for.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1090_ArchivedHistoryStillSettlesItsWindow.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class ArchivedHistoryWindowSqlTests : EFCoreTestBase {
  private const string TYPE = "ArchivedHistory.Contracts.Noted, ArchivedHistory.Contracts";

  [Test]
  public async Task ASettledHead_ReachesHistoryOnlyAnArchiveHolds_AndTheWindowCountsItAsync() {
    var stream = (Guid)TrackedGuid.New();
    var ids = await _writeAsync(stream, 5);
    var last = await _scalarAsync("SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", ids));
    await _archiveWholeAsync(stream);

    await Assert.That(await _scalarAsync("SELECT COALESCE(integrity_settled_max(NULL, NOW(), 0), -1)")).IsEqualTo(last)
      .Because("the archived events were settled and stay at their positions; the lane's settled head still reaches them");
    await Assert.That(await _windowCountAsync(0, last + 1)).IsEqualTo(5L)
      .Because("a window over them counts what the archive removed from the epoch no seal answers for yet");
  }

  [Test]
  public async Task ASettledHead_StopsBelowAnUnsettledEventOfTheLane_EvenWhenArchivedHistorySitsAboveItAsync() {
    var live = (Guid)TrackedGuid.New();
    var liveIds = await _writeAsync(live, 2);
    var archived = (Guid)TrackedGuid.New();
    await _writeAsync(archived, 3);
    // The newer live event is not settled yet: a window must not reach it, whatever was archived above it.
    await _executeAsync("UPDATE wh_event_store SET created_at = NOW() + INTERVAL '1 day' WHERE event_id = @id", ("id", liveIds[1]));
    var unsettledAt = await _scalarAsync("SELECT commit_sequence FROM wh_event_store WHERE event_id = @id", ("id", liveIds[1]));
    var settledLive = await _scalarAsync("SELECT commit_sequence FROM wh_event_store WHERE event_id = @id", ("id", liveIds[0]));
    await _archiveWholeAsync(archived);

    var head = await _scalarAsync("SELECT COALESCE(integrity_settled_max(NULL, NOW(), 0), -1)");

    await Assert.That(head).IsEqualTo(settledLive)
      .Because($"the archived history above {unsettledAt} cannot carry the head past the unsettled event there");
  }

  [Test]
  public async Task ARemovedRowWithNoRecordedPositions_IsNeverVouchedForAsync() {
    var stream = (Guid)TrackedGuid.New();
    var ids = await _writeAsync(stream, 4);
    var last = await _scalarAsync("SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", ids));
    await _archiveWholeAsync(stream);
    // As a row a cut wrote before 1090 holds it: what was removed, and nothing of where.
    await _executeAsync("UPDATE wh_digest_epoch_removed SET removed_from = NULL, removed_through = NULL");

    await Assert.That(await _scalarAsync("SELECT COALESCE(integrity_settled_max(NULL, NOW(), 0), -1)")).IsEqualTo(-1L)
      .Because("nothing records where that history sat, so nothing vouches for any position of it");
    await Assert.That(await _windowCountAsync(0, last + 1)).IsEqualTo(0L).Because("nor is it counted in any window");
  }

  [Test]
  public async Task AWindowThatEndsInsideWhatACutRemovedFromAnEpoch_DoesNotCountItAsync() {
    var stream = (Guid)TrackedGuid.New();
    var ids = await _writeAsync(stream, 4);
    var first = await _scalarAsync("SELECT MIN(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", ids));
    var last = await _scalarAsync("SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", ids));
    await _archiveWholeAsync(stream);

    await Assert.That(await _windowCountAsync(first, last)).IsEqualTo(0L)
      .Because("the epoch's removed row cannot be split, and part of it lies past the window's end");
    await Assert.That(await _windowCountAsync(first + 1, last + 1)).IsEqualTo(0L)
      .Because("nor when part of it lies before the window's start");
    await Assert.That(await _windowCountAsync(first, last + 1)).IsEqualTo(4L).Because("whole inside the window, it counts");
  }

  [Test]
  public async Task ALaterCutIntoTheSameEpoch_WidensWhereItsRemovedHistorySatAsync() {
    var a = (Guid)TrackedGuid.New();
    var b = (Guid)TrackedGuid.New();
    var first = await _writeAsync(a, 2);
    var second = await _writeAsync(b, 2);
    await _archiveWholeAsync(b);
    await _archiveWholeAsync(a);

    await Assert.That(await _scalarAsync("SELECT MIN(removed_from) FROM wh_digest_epoch_removed")).IsEqualTo(
      await _scalarAsync("SELECT MIN(commit_sequence) FROM wh_event_archive WHERE event_id = ANY(@ids)", ("ids", first)))
      .Because("the second cut's lower positions widen the row");
    await Assert.That(await _scalarAsync("SELECT MAX(removed_through) FROM wh_digest_epoch_removed")).IsEqualTo(
      await _scalarAsync("SELECT MAX(commit_sequence) FROM wh_event_archive WHERE event_id = ANY(@ids)", ("ids", second)))
      .Because("and the first cut's higher ones stay");
  }

  // ===== the store =====

  /// <summary>Writes the events as a dispatch flush does, and stamps their commit sequences.</summary>
  private async Task<Guid[]> _writeAsync(Guid stream, int count) {
    Guid[] ids = [.. Enumerable.Range(0, count).Select(_ => (Guid)TrackedGuid.New()).Order()];
    var messages = ids.Select(id => new OutboxMessage {
      MessageId = id,
      Destination = "archived-history",
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(id),
        Payload = JsonElement.Parse("""{"k":"v"}"""),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      },
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(id), Hops = [] },
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
      MessageType = TYPE,
      StreamId = stream,
      IsEvent = true,
    }).ToArray();
    await using (var ctx = CreateDbContext()) {
      await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions())
        .StoreOutboxMessagesAsync(messages, partitionCount: 100);
    }
    await _executeAsync("SELECT stamp_pending_commit_sequences(1000)");
    return ids;
  }

  private Task _archiveWholeAsync(Guid stream) => _executeAsync("""
    INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'false', 'boolean', 'test')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
    SELECT * FROM wh_archive_stream(@s, NULL, 'test://archive');
    """, ("s", stream));

  private Task<long> _windowCountAsync(long since, long until) => _scalarAsync(
    "SELECT COALESCE(SUM(event_count), 0) FROM compute_type_digests_epoch_window(NULL, ARRAY[@t], @since, @until, NOW(), 0)",
    ("t", TYPE), ("since", since), ("until", until));

  private async Task _executeAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await IntegrityServiceNode.ExecuteAsync(conn, sql, parameters);
  }

  private async Task<long> _scalarAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return await IntegrityServiceNode.ScalarAsync(conn, sql, parameters);
  }
}
