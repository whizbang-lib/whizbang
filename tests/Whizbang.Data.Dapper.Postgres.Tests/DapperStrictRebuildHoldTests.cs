// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2788, strict order under a rebuild, on the Dapper driver: a hold raises the cursor's generation, the coordinator's
/// cursor reads say the stream is held, and the rebuild's cursor write lands only under its live hold and releases it.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
public class DapperStrictRebuildHoldTests : PostgresTestBase {
  private const string PERSPECTIVE = "DapperStrictRebuildProbe";
  private readonly JsonSerializerOptions _jsonOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();

  [Test]
  public async Task AHold_IsSeenByTheCursorReads_AndTheRebuildsCursorWriteReleasesItAsync() {
    var (stream, lapsed, holder) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var holds = new DapperPerspectiveRebuildHolds(ConnectionString);
    var coordinator = new DapperWorkCoordinator(ConnectionString, _jsonOptions, NullLogger<DapperWorkCoordinator>.Instance);

    var taken = await holds.TakeAsync(PERSPECTIVE, [stream, lapsed], holder, TimeSpan.FromMinutes(5));
    var heldOne = (await coordinator.GetPerspectiveCursorAsync(stream, PERSPECTIVE))!.HeldByRebuild;
    var heldBatch = (await coordinator.GetPerspectiveCursorsBatchAsync([stream])).Single(c => c.PerspectiveName == PERSPECTIVE).HeldByRebuild;
    var (last, lapsedLast) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.ExecuteAsync(
        "UPDATE wh_perspective_cursors SET stream_lock_expiry = now() - interval '1 second' WHERE stream_id = @s AND perspective_name = @p",
        new { s = lapsed, p = PERSPECTIVE });
      foreach (var (eventId, streamId) in new[] { (last, stream), (lapsedLast, lapsed) }) {
        await conn.ExecuteAsync("""
          INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at)
          VALUES (@e, @s, @s, 'StrictRebuildAgg', 1, 'Test.StrictRebuildEvent, Test', '{}'::jsonb, now());
          INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@e, '{}'::jsonb, '{"Hops": []}'::jsonb)
          """, new { e = eventId, s = streamId });
      }
    }
    var lost = await holds.CompleteAsync([_completion(stream, last, taken[stream]), _completion(lapsed, lapsedLast, taken[lapsed])], holder);
    await holds.ReleaseAsync(PERSPECTIVE, [lapsed], holder);
    var after = await coordinator.GetPerspectiveCursorAsync(stream, PERSPECTIVE);

    await Assert.That(taken[stream]).IsEqualTo(1L).Because("the hold made the stream a cursor at generation 1");
    await Assert.That(heldOne).IsTrue();
    await Assert.That(heldBatch).IsTrue();
    await Assert.That(lost).IsEquivalentTo([lapsed]);
    await Assert.That(after!.LastEventId).IsEqualTo(last);
    await Assert.That(after.HeldByRebuild).IsFalse();
    await Assert.That(after.Generation).IsEqualTo(1L);
  }

  [Test]
  public async Task TheHolds_RequireAConnectionStringAsync() {
    await Assert.That(() => new DapperPerspectiveRebuildHolds(null!)).Throws<ArgumentNullException>();
  }

  private static PerspectiveCursorCompletion _completion(Guid stream, Guid last, long generation) => new() {
    StreamId = stream,
    PerspectiveName = PERSPECTIVE,
    LastEventId = last,
    Status = PerspectiveProcessingStatus.Completed,
    Generation = generation,
  };
}
