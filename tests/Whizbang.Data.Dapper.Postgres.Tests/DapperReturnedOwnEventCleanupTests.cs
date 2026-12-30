// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3246: on the Dapper driver too, the operator's cleanup of this service's own events stored as received from another
/// service is registered, reads the host's owned domains, and reports the received events of this service's own types.
/// </summary>
/// <docs>resilience/stream-integrity#an-event-this-service-wrote-comes-back</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresReturnedOwnEventCleanup.cs</code-under-test>
public class DapperReturnedOwnEventCleanupTests : PostgresTestBase {
  private const string SESSION_ENDED = "Origin.Contracts.Sessions.SessionEnded, Origin.Contracts";
  private const string NOTE_ADDED = "Consumer.Contracts.NoteAdded, Consumer.Contracts";

  [Test]
  public async Task TheRegisteredCleanup_ReportsThisServicesOwnEventsAConsumerSentBackAsync() {
    var consumer = (Guid)TrackedGuid.New();
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    foreach (var type in new[] { SESSION_ENDED, NOTE_ADDED }) {
      var stream = (Guid)TrackedGuid.New();
      _ = await conn.ExecuteAsync("""
        INSERT INTO wh_event_store
          (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, created_at,
           origin_service_id, origin_commit_sequence)
        VALUES (@eventId, @stream, @stream, 'Thing', @type, jsonb_build_object('t', 'tenant-a'), 1, nextval('wh_commit_seq'),
                NOW(), @consumer, 7);
        """, new { eventId = (Guid)TrackedGuid.New(), stream, type, consumer });
    }
    var services = new ServiceCollection().AddWhizbangPostgres(
      ConnectionString, Whizbang.Data.Dapper.Postgres.Tests.Generated.WhizbangJsonContext.CreateOptions(), false, (string?)null, null);
    services.AddLogging();
    services.Configure<RoutingOptions>(routing => routing.OwnDomains("Origin.Contracts"));
    await using var provider = services.BuildServiceProvider();

    var cleanup = provider.GetRequiredService<IReturnedOwnEventCleanup>();
    var result = await cleanup.ClearAsync(new ReturnedOwnEventCleanupRequest { RequestedBy = "operator-a" });

    await Assert.That(cleanup).IsTypeOf<PostgresReturnedOwnEventCleanup>();
    await Assert.That(result.OwnTypes).IsEquivalentTo([SESSION_ENDED]);
    await Assert.That(result.Outcomes).IsEquivalentTo([new IntegrityExclusionOutcome(consumer, "marked", 1)])
      .Because("the consumer's copy of this service's own event, never the consumer's own");
  }
}
