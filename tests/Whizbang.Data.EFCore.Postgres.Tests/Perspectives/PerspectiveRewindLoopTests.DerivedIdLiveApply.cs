// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #3153: a versioned apply target orders its writes by the stream position in force, never by the event id. An event
/// derived from an older cause (#2274) carries an id that sorts before the events stored ahead of it, so ordering on the
/// id refused its live apply, rewound the stream once per such event, and stamped the row at the highest id instead of
/// its last event.
/// </summary>
/// <docs>fundamentals/perspectives/versioned-apply</docs>
public partial class PerspectiveRewindLoopTests {
  /// <summary>
  /// E is minted at t=100 and committed first; D is derived from a cause minted at t=50 and committed after it, so D's id
  /// sorts before E's. Both are applied live, in the order the stream holds them: D's apply writes on the first try, with
  /// no rewind, and the row is stamped at D, its last event.
  /// </summary>
  [Test]
  public async Task AVersionedTarget_ADerivedEventAppendedAfterANewerId_IsAppliedLiveWithoutARewind_AndTheRowIsStampedAtItAsync() {
    var ct = CancellationToken.None;
    var streamId = (Guid)TrackedGuid.New();
    var workerLog = new RewindCountingLogger();
    await using var pipeline = _composePipeline(workerLog, snapshots: false);
    await using var conn = await _openAsync(ct);
    await pipeline.RegisterAsync(conn, ct);
    await _registerItemTrailAsync(conn, ct);

    var newer = Guid.CreateVersion7(_minted.AddMilliseconds(100));
    var olderCause = Guid.CreateVersion7(_minted.AddMilliseconds(50));
    var derived = EmissionIdentity.Derive(olderCause, "rewind-loop-svc", "ItemHandler",
      TypeNameFormatter.Format(typeof(ItemProgressCompletedEvent)), 0);
    await Assert.That(string.CompareOrdinal(derived.ToString("D"), newer.ToString("D"))).IsLessThan(0)
      .Because("positive control: the derived event's id sorts before the event stored ahead of it");

    await pipeline.CommitEventsAsync(conn, streamId, [(newer, new ItemProgressStartedEvent { StreamId = streamId })], ct);
    var first = await _workIdsAsync(conn, streamId, ct);
    await pipeline.StartAsync(ct);
    foreach (var workId in first) {
      await pipeline.CompletionOf(workId).WaitAsync(_signalDeadline, ct);
    }

    // Committed in a transaction of the test's, so its work is read before the running pipeline can claim any of it. Started,
    // the pipeline has registered every perspective of the item events, so the derived event is queued for each.
    List<Guid> second;
    long queuedForTheTrail;
    await using (var commit = await conn.BeginTransactionAsync(ct)) {
      await pipeline.CommitEventsAsync(conn, streamId, [(derived, new ItemProgressCompletedEvent { StreamId = streamId })], ct);
      second = await _workIdsAsync(conn, streamId, ct);
      queuedForTheTrail = await _trailScalarAsync<long>(conn,
        "SELECT count(*) FROM wh_perspective_events WHERE stream_id = @id AND perspective_name = @p AND processed_at IS NULL", streamId, ct);
      await commit.CommitAsync(ct);
    }
    await Assert.That(queuedForTheTrail).IsEqualTo(1L).Because("precondition: the derived event's work is queued for the trail");
    foreach (var workId in second) {
      await pipeline.CompletionOf(workId).WaitAsync(_signalDeadline, ct);
    }

    var stamp = await _scalarAsync<string>(conn, "SELECT metadata->>'EventId' FROM wh_per_item_trail__store WHERE id = @id", streamId, ct);
    var row = await _scalarAsync<string>(conn,
      "SELECT format('%s %s', data->>'State', data->>'Trail') FROM wh_per_item_trail__store WHERE id = @id", streamId, ct);
    var cursorEvent = await _trailScalarAsync<Guid>(conn,
      "SELECT last_event_id FROM wh_perspective_cursors WHERE stream_id = @id AND perspective_name = @p", streamId, ct);

    await Assert.That(pipeline.RunnerRewinds.Count).IsEqualTo(0)
      .Because("the derived event follows the row's last event in the stream, so its live write lands and nothing rewinds; "
        + "the runners logged:\n" + pipeline.RunnerRewinds.Warnings);
    await Assert.That(stamp).IsEqualTo(derived.ToString("D")).Because("the row is stamped at its last event in the stream's order");
    await Assert.That(row).IsEqualTo("Completed SC").Because("the row folded the stream in the order it holds the events");
    await Assert.That(cursorEvent).IsEqualTo(derived);
  }
}
