// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres.Observability;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The event-type census reads a bounded number of rows (#2912): each table is sampled at the share that reads about
/// <see cref="TableStatisticsOptions.EventTypeSampleMaxRows"/> rows by the catalog's estimate, never more than the share
/// asked for. One percent of a large store was tens of thousands of random index lookups, and a minute and a half of
/// reading, every fifteen minutes in every database.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Observability/EventTypeSampleShares.cs</code-under-test>
/// <docs>operations/observability/metrics#event-type-bytes</docs>
[Category("Integration")]
[Category("Shard5")]
public class EventTypeSampleSharesTests : EFCoreTestBase {
  [Test]
  [Arguments(1d, 5_000, 75_000_000d, 5_000 * 100d / 75_000_000d)]
  [Arguments(1d, 5_000, 100_000d, 1d)]
  [Arguments(100d, 10, 40d, 25d)]
  [Arguments(2.5, 5_000, 0d, 2.5)]
  [Arguments(2.5, 5_000, -1d, 2.5)]
  public async Task TheShare_ReadsAboutTheCap_AndNeverMoreThanAskedAsync(double asked, int maxRows, double estimatedRows, double expected) {
    await Assert.That(EventTypeSampleShares.For(asked, maxRows, estimatedRows)).IsEqualTo(expected).Within(1e-9);
  }

  [Test]
  public async Task TheShares_AreReadFromTheCatalogsEstimate_PerTableAsync() {
    await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
    await using var connection = await dataSource.OpenConnectionAsync();
    for (var i = 0; i < 40; i++) {
      await _seedEventAsync(connection);
    }
    await using (var analyze = new NpgsqlCommand("ANALYZE wh_event_body; ANALYZE wh_event_store; ANALYZE wh_outbox", connection)) {
      await analyze.ExecuteNonQueryAsync();
    }

    var shares = await EventTypeSampleShares.ReadAsync(connection, "\"public\"", new EventTypeSampleRequest("probe:shares", 100, 50, 10));

    await Assert.That(shares.Body).IsEqualTo(25d).Within(1e-9).Because("ten rows of the forty the catalog counts");
    await Assert.That(shares.Pointer).IsEqualTo(25d).Within(1e-9);
    await Assert.That(shares.Outbox).IsEqualTo(100d).Within(1e-9)
      .Because("an empty outbox is read at the share asked for: there is nothing to bound");
  }

  [Test]
  public async Task AFullShare_StillReportsTheStoredBytesExactlyAsync() {
    await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
    await using (var connection = await dataSource.OpenConnectionAsync()) {
      await _seedEventAsync(connection);
      await _seedEventAsync(connection);
    }
    var provider = new PostgresTableStatisticsProvider(dataSource);

    var sample = await provider.SampleEventTypeBytesAsync(new EventTypeSampleRequest("probe:bounded-full", 100, 50, 5_000));

    await Assert.That(sample!["Shop.ShareProbe, Shop"].Data.SampledRows).IsEqualTo(2L)
      .Because("a store smaller than the cap is read whole at a full share, as before");
  }

  private static async Task _seedEventAsync(NpgsqlConnection connection) {
    var eventId = (Guid)TrackedGuid.New();
    var streamId = (Guid)TrackedGuid.New();
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, created_at)
      VALUES (@evt, @stream, @stream, 'agg', 'Shop.ShareProbe, Shop', '{}'::jsonb, 1, NOW());
      INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@evt, '{"n":1}'::jsonb, '{"MessageId":"m","Hops":[]}'::jsonb)
      """, connection);
    cmd.Parameters.AddWithValue("evt", eventId);
    cmd.Parameters.AddWithValue("stream", streamId);
    await cmd.ExecuteNonQueryAsync();
  }
}
