// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3194: the Dapper coordinator forwards <c>InFlightOutboxStreams</c>, <c>InFlightInboxStreams</c>,
/// and <c>InFlightPerspectiveStreams</c> (both empty and non-empty) to <c>claim_work</c> so actively draining
/// leased streams are not re-offered in claim cycles.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
public class DapperClaimInFlightStreamsTests : PostgresTestBase {
  [Test]
  public async Task ClaimWorkAsync_EmptyAndPopulatedInFlightLists_ExcludeLeasedPerspectiveStreamAsync() {
    var instance = Guid.CreateVersion7();
    var streamId = Guid.CreateVersion7();
    var eventId = Guid.CreateVersion7();

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await conn.ExecuteAsync("""
      INSERT INTO wh_perspective_events
        (event_work_id, stream_id, perspective_name, event_id, instance_id, lease_expiry, partition_number, status, attempts, created_at)
      VALUES (gen_random_uuid(), @streamId, 'TestPerspective', @eventId, NULL, NULL, 0, 0, 0, NOW());
      """, new { streamId, eventId });

    var coordinator = new DapperWorkCoordinator(ConnectionString,
      new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default });

    var offeredWithEmptyLists = await coordinator.ClaimWorkAsync(new ClaimWorkRequest(instance, "InFlightSvc", "host", 1) {
      InFlightOutboxStreams = [],
      InFlightInboxStreams = [],
      InFlightPerspectiveStreams = [],
    });

    var excludedWithPopulatedLists = await coordinator.ClaimWorkAsync(new ClaimWorkRequest(instance, "InFlightSvc", "host", 1) {
      InFlightOutboxStreams = [Guid.CreateVersion7()],
      InFlightInboxStreams = [Guid.CreateVersion7()],
      InFlightPerspectiveStreams = [streamId],
    });

    await Assert.That(offeredWithEmptyLists.PerspectiveStreamIds).Contains(streamId)
      .Because("empty in-flight lists pass NULL arrays to claim_work so the leased stream is still re-offered");
    await Assert.That(excludedWithPopulatedLists.PerspectiveStreamIds).DoesNotContain(streamId)
      .Because("passing the actively draining stream excludes it from the re-offer walk");
  }
}
