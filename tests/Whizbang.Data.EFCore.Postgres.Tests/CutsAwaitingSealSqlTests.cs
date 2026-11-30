// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2365, owner decision: <c>eligible_not_yet_deleted</c> counts the streams due for a cut that the seal gate holds (this
/// service's own seal, or a consumer's when the cut waits for consumers). The truncator records a stream when its cut
/// answers <c>awaiting_seal</c> and forgets it on any other answer; the reading is a bounded count per task.
/// </summary>
/// <docs>resilience/stream-integrity#integrity-instruments</docs>
[Category("Integration")]
[Category("Shard2")]
public class CutsAwaitingSealSqlTests : EFCoreTestBase {
  private static readonly DateTimeOffset _now = new(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);

  private IWorkCoordinator _coordinator() =>
    new EFCoreWorkCoordinator<WorkCoordinationDbContext>(new WorkCoordinationDbContext(DbContextOptions),
      Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  [Test]
  public async Task AStreamHeldByTheSeal_IsCountedPerTask_UntilItsCutAnswersOtherwiseAsync() {
    var coordinator = _coordinator();
    var (a, b, c) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);

    await coordinator.RecordCutAwaitingSealAsync(a, "truncate", null, _now);
    await coordinator.RecordCutAwaitingSealAsync(b, "truncate", null, _now);
    await coordinator.RecordCutAwaitingSealAsync(c, "archive", null, _now);
    await coordinator.RecordCutAwaitingSealAsync(a, "truncate", null, _now.AddMinutes(1));   // asked again: still one stream
    var held = await coordinator.GetCutsAwaitingSealAsync(cap: 100);

    await Assert.That(held.Reported).IsTrue();
    await Assert.That(held.Tasks["truncate"]).IsEqualTo(new Whizbang.Core.Observability.PendingRows(2, false));
    await Assert.That(held.Tasks["archive"]).IsEqualTo(new Whizbang.Core.Observability.PendingRows(1, false));

    await coordinator.RecordCutAwaitingSealAsync(a, null, null, _now.AddMinutes(2));
    await coordinator.RecordCutAwaitingSealAsync(c, null, null, _now.AddMinutes(2));
    var after = await coordinator.GetCutsAwaitingSealAsync(cap: 100);

    await Assert.That(after.Tasks["truncate"].Rows).IsEqualTo(1L).Because("a cut that answered otherwise is no longer held");
    await Assert.That(after.Tasks.ContainsKey("archive")).IsFalse();
  }

  /// <summary>
  /// #2666: the record call the driver published before refusals were counted still binds on the concrete coordinator,
  /// and records a whole-stream cut the reading counts.
  /// </summary>
  [Test]
  public async Task ThePublishedFourValueRecordOnTheDriver_StillRecordsAHeldWholeStreamCutAsync() {
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(new WorkCoordinationDbContext(DbContextOptions),
      Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
    var stream = TrackedGuid.New().Value;

    Task published = coordinator.RecordCutAwaitingSealAsync(stream, "archive", _now, CancellationToken.None);
    await published;
    var held = await ((IWorkCoordinator)coordinator).GetCutsAwaitingSealAsync(cap: 100);

    await Assert.That(held.Tasks["archive"].Rows).IsEqualTo(1L)
      .Because("the published call records the held cut through the counting one");
  }

  /// <summary>
  /// #2667: the same reading counts, per origin, the streams that origin's seal holds (the origin the record named), each
  /// count stopping at the cap. A stream held only by a lane's open epoch or a consumer's seal names no origin.
  /// </summary>
  [Test]
  public async Task TheReading_CountsTheStreamsEachOriginsSealHolds_UpToTheCap_AndAStreamNoOriginHoldsUnderNoneAsync() {
    var coordinator = _coordinator();
    var (pinned, other, quiet) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = new Npgsql.NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    foreach (var origin in new[] { pinned, other, quiet }) {
      await using var seal = conn.CreateCommand();
      seal.CommandText = "INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES (@o, 0, NOW())";
      seal.Parameters.AddWithValue("o", origin);
      _ = await seal.ExecuteNonQueryAsync();
    }
    foreach (var origin in new Guid?[] { pinned, pinned, pinned, other, null }) {
      await using var held = conn.CreateCommand();
      held.CommandText = """
        INSERT INTO wh_integrity_cuts_awaiting_seal (stream_id, task, since, refusals, origin_service_id, held_through)
        VALUES (@s, 'archive', NOW(), 1, @o, 5)
        """;
      held.Parameters.AddWithValue("s", TrackedGuid.New().Value);
      held.Parameters.Add(new Npgsql.NpgsqlParameter("o", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)origin ?? DBNull.Value });
      _ = await held.ExecuteNonQueryAsync();
    }

    var reading = await coordinator.GetCutsAwaitingSealAsync(cap: 2);

    await Assert.That(reading.Tasks["archive"]).IsEqualTo(new Whizbang.Core.Observability.PendingRows(2, true));
    await Assert.That(reading.Origins[pinned]).IsEqualTo(new Whizbang.Core.Observability.PendingRows(2, true));
    await Assert.That(reading.Origins[other]).IsEqualTo(new Whizbang.Core.Observability.PendingRows(1, false));
    await Assert.That(reading.Origins.ContainsKey(quiet)).IsFalse().Because("an origin that holds nothing reports no series");
    await Assert.That(reading.Origins.Count).IsEqualTo(2);
  }

  [Test]
  public async Task TheCount_StopsAtItsCap_AndSaysSoAsync() {
    var coordinator = _coordinator();
    for (var i = 0; i < 3; i++) {
      await coordinator.RecordCutAwaitingSealAsync(TrackedGuid.New().Value, "truncate", null, _now);
    }

    var held = await coordinator.GetCutsAwaitingSealAsync(cap: 2);

    await Assert.That(held.Tasks["truncate"]).IsEqualTo(new Whizbang.Core.Observability.PendingRows(2, true))
      .Because("the count reads at most the cap's worth of the index, so a large backlog costs the same as a small one");
  }
}
