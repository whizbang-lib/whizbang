// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3087: the window the re-sequence walks the store by read every received event of the store on each call, under the
/// generic plan a prepared caller settles into: it joined its streams to a scan of the whole event table, so at production
/// volume every window read the store, once more per window. It now finds its streams one index descent at a time and reads
/// each stream's events by the stream's own index probe, so one call reads its window and only its window.
/// </summary>
/// <docs>operations/infrastructure/resequencing-received-streams#finding-the-streams</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1328_TheResequenceWindowReadsOnlyItsStreams.sql</code-under-test>
public partial class ReceivedStreamResequenceSqlTests {
  private const int WINDOW_STREAMS = 2_000;
  private const int WINDOW_EVENTS_PER_STREAM = 5;
  private const int WINDOW = 100;

  [Test]
  public async Task Window_OnALargeStore_ReadsAtMostItsWindowPerCallAsync() {
    await using var conn = await _openAsync();
    // Received streams in their origin's order, and as many local streams beside them: twenty thousand events.
    await _executeAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence,
                                  origin_service_id, origin_commit_sequence, origin_stream_version)
      SELECT gen_random_uuid(), s.stream_id, s.stream_id, 'Bulk', 'Test.Event, Test', v.version, NOW(), nextval('wh_commit_seq'),
             $1, s.n * 10 + v.version, v.version
      FROM (SELECT gen_random_uuid() AS stream_id, n FROM generate_series(1, $2) AS n) s
      CROSS JOIN generate_series(1, $3) AS v(version)
      """, _originA, WINDOW_STREAMS, WINDOW_EVENTS_PER_STREAM);
    await _executeAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence)
      SELECT gen_random_uuid(), s.stream_id, s.stream_id, 'Bulk', 'Test.Event, Test', v.version, NOW(), nextval('wh_commit_seq')
      FROM (SELECT gen_random_uuid() AS stream_id FROM generate_series(1, $1)) s
      CROSS JOIN generate_series(1, $2) AS v(version)
      """, WINDOW_STREAMS, WINDOW_EVENTS_PER_STREAM);
    var capture = new EventStorePlanCapture();
    var resequencer = new PostgresReceivedStreamResequencer(capture.Connection(ConnectionString).Open);

    var report = await resequencer.ResequenceAsync(_request() with { DryRun = true, BatchSize = WINDOW, MaxStreams = WINDOW });

    await Assert.That(report.StreamsExamined).IsEqualTo(WINDOW).Because("one call reads one window of streams");
    await Assert.That(report.Resequenced).IsEmpty().Because("every stream is stored in its origin's order");
    var scans = capture.Scans();
    var page = WINDOW * WINDOW_EVENTS_PER_STREAM;
    await Assert.That(scans.Sum(s => s.RowsFetched)).IsLessThanOrEqualTo(page + WINDOW)
      .Because($"a window reads its streams' events and one index entry per stream, never the store ({2 * WINDOW_STREAMS * WINDOW_EVENTS_PER_STREAM} events): "
        + string.Join("; ", scans.Select(s => $"{s.Node} [{s.IndexConditions}] {s.RowsFetched}")));
  }
}
