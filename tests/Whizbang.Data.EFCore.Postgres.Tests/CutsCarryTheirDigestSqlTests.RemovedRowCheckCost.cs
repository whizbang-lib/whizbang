// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

public partial class CutsCarryTheirDigestSqlTests {
  private const string CARRIED_INDEX = "idx_stream_digests_carried";

  /// <summary>
  /// #3312: what the check of one group costs is set by the streams of that group a cut carried from, not by the size of the
  /// store. A held-live group's candidate epochs came from a join of the digest table to the event store that read every
  /// event and probed the digest table for each, up to ten seconds a group on a few million events; and a group's carried
  /// buckets were found by reading every bucket it has. The check is metered by its own plans.
  /// </summary>
  [Test]
  public async Task AGroupsCheck_ReadsItsCarriedBucketsAndTheirStreams_NotTheStoreAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    // One group of 60,000 streams, ten of which a cut carried from; their events are held live again, which is a finding.
    await _executeAsync(conn, """
      CREATE TEMP TABLE seeded AS SELECT gen_random_uuid() AS s, g FROM generate_series(1, 60000) g;
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count, carried_at, carried_lo)
      SELECT @o, '', @t, s, 1, 1, 2, CASE WHEN g % 6000 = 0 THEN NOW() END, CASE WHEN g % 6000 = 0 THEN NULL ELSE 0 END FROM seeded;
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, origin_service_id, origin_commit_sequence)
      SELECT gen_random_uuid(), s, s, 'Carried', @t, 1, @o, g FROM seeded;
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state)
      SELECT s, 'Carried', NOW(), NOW(), 1, 'Active' FROM seeded
      ON CONFLICT (stream_id) DO UPDATE SET state = 'Active';
      ANALYZE wh_stream_digests; ANALYZE wh_event_store; ANALYZE wh_stream_lifecycle;
      """, ("o", origin), ("t", TYPE));
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Name == CARRIED_INDEX)) {
      _ = await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 120);
    }
    var eventPages = await StatementWorkProbe.EventTablePagesAsync(conn);
    var bucketPages = await _scalarAsync(conn, "SELECT pg_relation_size('wh_stream_digests') / current_setting('block_size')::bigint");
    var meter = await StatementWorkProbe.AttachAsync(conn);

    var streams = await _scalarAsync(conn, "SELECT streams FROM wh_check_removed_row_group(@o, '', @t, NOW())", ("o", origin), ("t", TYPE));

    var read = meter.Take();
    Console.WriteLine($"removed-row check: {read} buffers, event table {eventPages} pages, digest table {bucketPages} pages");
    await Assert.That(streams).IsEqualTo(10L).Because("precondition: the group's carried streams are held live, so its candidate epochs are read");
    await Assert.That(read).IsLessThan(eventPages).Because("the check reads the events of ten streams, never the event store");
    await Assert.That(read).IsLessThan(bucketPages).Because("and the ten buckets that carried, never every bucket of the group");
  }
}
