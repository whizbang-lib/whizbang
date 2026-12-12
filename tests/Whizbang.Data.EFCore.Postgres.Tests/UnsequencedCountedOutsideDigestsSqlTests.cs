// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3045: the events a store holds from an origin without its commit sequence that the continuity checkpoint counts and
/// no digest folds. The checkpoint's recount adds them after the held fold (a digest), so an ephemeral event the origin's
/// count includes is not counted short. Exactly one (tenant, type) of one origin, only rows without a sequence, only what
/// the checkpoint counts and the digests leave out, and never more rows than the limit.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/UnsequencedCountedOutsideDigests.cs</code-under-test>
/// <docs>resilience/stream-integrity#events-held-without-an-origin-sequence</docs>
[Category("Integration")]
[Category("Shard2")]
public class UnsequencedCountedOutsideDigestsSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.PingProbe, Contracts";
  private const string OTHER_TYPE = "Contracts.OtherProbe, Contracts";
  private const string EXEMPT_TYPE = "Whizbang.Core.SystemEvents.EventAudited, Whizbang.Core";
  private const int EPHEMERAL = (int)EventFlags.Ephemeral;

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private ServiceProvider _services(string? schema) =>
    new ServiceCollection().AddSingleton(new PostgresArchiveConnection(async ct => {
      var conn = new NpgsqlConnection(ConnectionString);
      await conn.OpenAsync(ct);
      return conn;
    }, schema)).BuildServiceProvider();

  private static async Task _seedAsync(NpgsqlConnection conn, Guid? origin, Guid stream, string type, long? originSeq,
      int flags = 0, string tenant = "tenant-a") {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
         commit_sequence, flags, created_at, origin_service_id, origin_commit_sequence)
      VALUES (@event, @stream, @stream, 'TestAggregate', @type, jsonb_build_object('t', @tenant),
              (SELECT COALESCE(MAX(version), 0) + 1 FROM wh_event_store WHERE stream_id = @stream),
              nextval('wh_commit_seq'), @flags, NOW() - INTERVAL '2 hours', @origin, @oseq)
      """;
    cmd.Parameters.AddWithValue("event", TrackedGuid.New().Value);
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue(nameof(type), type);
    cmd.Parameters.AddWithValue(nameof(tenant), tenant);
    cmd.Parameters.AddWithValue(nameof(flags), flags);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(origin), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)origin ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("oseq", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = (object?)originSeq ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
  }

  [Test]
  public async Task Count_CountsTheHeldEventsTheCheckpointCountsAndNoDigestFolds_OnlyAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await _seedAsync(conn, origin, stream, TYPE, null, EPHEMERAL);                                         // counted
    await _seedAsync(conn, origin, TrackedGuid.New().Value, TYPE, null, EPHEMERAL);                        // counted
    await _seedAsync(conn, origin, stream, TYPE, null);                                                    // a digest folds it
    await _seedAsync(conn, origin, stream, TYPE, 41, EPHEMERAL);                                           // positioned
    await _seedAsync(conn, origin, stream, TYPE, null, EPHEMERAL | (int)EventFlags.AtMostOnce);            // no count
    await _seedAsync(conn, origin, stream, TYPE, null, EPHEMERAL | (int)EventFlags.IntegrityExcluded);     // excluded
    await _seedAsync(conn, origin, stream, EXEMPT_TYPE, null, EPHEMERAL);                                  // exempt type
    await _seedAsync(conn, origin, stream, OTHER_TYPE, null, EPHEMERAL);                                   // another type
    await _seedAsync(conn, origin, stream, TYPE, null, EPHEMERAL, tenant: "tenant-b");                     // another tenant
    await _seedAsync(conn, TrackedGuid.New().Value, stream, TYPE, null, EPHEMERAL);                        // another origin
    await _seedAsync(conn, null, stream, TYPE, null, EPHEMERAL);                                           // written here
    await using var services = _services(schema: null);

    var count = await UnsequencedCountedOutsideDigests.CountAsync(services, origin, "tenant-a", TYPE, 100, CancellationToken.None);
    var otherTenant = await UnsequencedCountedOutsideDigests.CountAsync(services, origin, "tenant-b", TYPE, 100, CancellationToken.None);

    await Assert.That(count).IsEqualTo(2)
      .Because("only the origin's ephemeral events of the tenant and type held without a position are counted by the checkpoint and folded by no digest");
    await Assert.That(otherTenant).IsEqualTo(1);
  }

  [Test]
  public async Task Count_ReadsNoMoreThanItsLimitAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    for (var i = 0; i < 5; i++) {
      await _seedAsync(conn, origin, TrackedGuid.New().Value, TYPE, null, EPHEMERAL, tenant: "");
    }
    await using var services = _services(schema: "public");

    var limited = await UnsequencedCountedOutsideDigests.CountAsync(services, origin, null, TYPE, 3, CancellationToken.None);
    var none = await UnsequencedCountedOutsideDigests.CountAsync(services, origin, null, TYPE, 0, CancellationToken.None);

    await Assert.That(limited).IsEqualTo(3).Because("the read stops at the deficit the count can still close");
    await Assert.That(none).IsEqualTo(0).Because("a bucket with no deficit reads nothing");
  }

  [Test]
  public async Task Count_WithoutAStoreConnection_IsZeroAsync() {
    await using var services = new ServiceCollection().BuildServiceProvider();

    var count = await UnsequencedCountedOutsideDigests.CountAsync(services, TrackedGuid.New().Value, null, TYPE, 10, CancellationToken.None);

    await Assert.That(count).IsEqualTo(0);
  }
}
