// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3478, in a rolling deploy: the newer release registers an event type its perspective now reads and rows are queued for
/// it; a pod of the older release restarts and registers its own set again. The rows are the newer release's work: deleted
/// with the registration, its read model would miss those events, with nothing to say so, until someone rebuilt it.
/// </summary>
public partial class ReapedBodyBatchIsolationTests {
  [Test]
  [Timeout(180_000)]
  public async Task AnOlderPodThatRegistersItsOwnSetAgain_LeavesTheNewerReleasesRows_AndTheyAreAppliedAsync(CancellationToken cancellationToken) {
    await using var pipeline = _composePipeline(maxFailures: 10, RewindStartupMode.Background);
    await using var conn = await _openAsync(cancellationToken);
    await pipeline.RegisterAsync(conn, cancellationToken);
    // The schema pass registered this assembly's perspectives too, under a name of its own: one service runs here.
    await _execAsync(conn, "DELETE FROM wh_message_associations WHERE service_name <> 'reaped-body-svc'", cancellationToken);
    var stream = (Guid)TrackedGuid.New();
    var eventId = (await pipeline.CommitAsync(conn, [(stream, 42m)], cancellationToken))[0];
    var work = await _workIdForEventAsync(conn, eventId, cancellationToken);

    await _registerAsTheOlderReleaseAsync(conn, cancellationToken);
    await Assert.That(await _pendingRowExistsAsync(conn, work, cancellationToken)).IsTrue()
      .Because("the row is still to be applied by the release that reads its type");

    await pipeline.StartAsync(cancellationToken);
    await pipeline.Completed.WaitAsync(items => items.Contains(work), cancellationToken);
    await Assert.That(await _readAmountAsync(conn, stream, cancellationToken)).IsEqualTo(42m);
  }

  /// <summary>The older release's startup registration: the same service and perspective, reading another type only.</summary>
  private static Task _registerAsTheOlderReleaseAsync(NpgsqlConnection conn, CancellationToken ct) =>
    _runAsync(conn, """
      SELECT register_message_associations(jsonb_build_array(jsonb_build_object(
        'MessageType', 'Contracts.OrderArchived, Contracts', 'AssociationType', 'perspective', 'TargetName', $1,
        'ServiceName', 'reaped-body-svc')), 'reaped-body-svc')
      """, ct, _orders);
}
