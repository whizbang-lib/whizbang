// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #2800: the perspective claim orders a stream's queued work by its stream version, so the three indexes its reads walk
/// are rebuilt with the version in them, each replacing the one it supersedes so the queue's inserts pay for no extra
/// index: the per-stream walk reads <c>idx_perspective_stream_order</c> (replacing <c>idx_perspective_stream_pending</c>),
/// the ordering probe reads <c>idx_perspective_stream_probe</c> (replacing <c>idx_perspective_event_order</c>, which
/// duplicated the unique key), and the window reads <c>idx_perspective_event_urgency_versioned</c>, which covers the
/// version (replacing <c>idx_perspective_event_urgency</c>, so the window stays index-only).
/// </summary>
/// <docs>operations/infrastructure/migrations#indexes-built-after-the-migrations</docs>
public partial class ConcurrentIndexBuildTests {
  private const string STREAM_ORDER = "idx_perspective_stream_order";
  private const string STREAM_PENDING = "idx_perspective_stream_pending";
  private const string STREAM_PROBE = "idx_perspective_stream_probe";
  private const string EVENT_ORDER = "idx_perspective_event_order";
  private const string URGENCY_VERSIONED = "idx_perspective_event_urgency_versioned";
  private const string URGENCY = "idx_perspective_event_urgency";

  [Test]
  public async Task ThePerspectiveClaimsIndexes_AreRebuiltWithTheStreamVersion_AndTheQueueKeepsItsIndexCountAsync() {
    await using var conn = await _openAsync();
    var before = await _perspectiveEventsIndexCountAsync(conn);
    var order = ConcurrentIndexBuild.FrameworkIndexes.SingleOrDefault(i => i.Name == STREAM_ORDER);
    var probe = ConcurrentIndexBuild.FrameworkIndexes.SingleOrDefault(i => i.Name == STREAM_PROBE);
    var urgency = ConcurrentIndexBuild.FrameworkIndexes.SingleOrDefault(i => i.Name == URGENCY_VERSIONED);
    await Assert.That(order).IsNotNull().Because("the claim walks a stream in its version order");
    await Assert.That(probe).IsNotNull().Because("the claim probes a perspective's earlier work in the stream's version order");
    await Assert.That(urgency).IsNotNull().Because("the claim's window reads each row's version without a heap fetch");
    await Assert.That(order!.Replaces).IsEqualTo(STREAM_PENDING);
    await Assert.That(probe!.Replaces).IsEqualTo(EVENT_ORDER);
    await Assert.That(urgency!.Replaces).IsEqualTo(URGENCY);

    await _runStepAsync();

    await Assert.That(await _validityAsync(conn, STREAM_ORDER)).IsTrue();
    await Assert.That(await _validityAsync(conn, URGENCY_VERSIONED)).IsTrue();
    await Assert.That(await _validityAsync(conn, STREAM_PROBE)).IsTrue();
    await Assert.That(await _validityAsync(conn, EVENT_ORDER)).IsNull();
    await Assert.That(await _validityAsync(conn, STREAM_PENDING)).IsNull();
    await Assert.That(await _validityAsync(conn, URGENCY)).IsNull();
    var orderDefinition = await _scalarAsync(conn, $"SELECT pg_get_indexdef('public.{STREAM_ORDER}'::regclass)") as string;
    await Assert.That(_streamOrderKey().IsMatch(orderDefinition ?? ""))
      .IsTrue().Because($"a row without a version keys below every versioned row of its stream: {orderDefinition}");
    var probeDefinition = await _scalarAsync(conn, $"SELECT pg_get_indexdef('public.{STREAM_PROBE}'::regclass)") as string;
    await Assert.That(_streamProbeKey().IsMatch(probeDefinition ?? ""))
      .IsTrue().Because($"the probe reads one perspective's rows before another as a range: {probeDefinition}");
    await Assert.That(await _scalarAsync(conn, $"SELECT pg_get_indexdef('public.{URGENCY_VERSIONED}'::regclass)") as string)
      .Contains("stream_version) WHERE (processed_at IS NULL)");
    await Assert.That(await _perspectiveEventsIndexCountAsync(conn)).IsEqualTo(before)
      .Because("every index on wh_perspective_events is paid by every queued row; the rebuild replaces three, it adds none");
  }

  [System.Text.RegularExpressions.GeneratedRegex(@"\(stream_id, COALESCE\(stream_version, .*?-1.*?\), event_id\) WHERE \(processed_at IS NULL\)")]
  private static partial System.Text.RegularExpressions.Regex _streamOrderKey();

  [System.Text.RegularExpressions.GeneratedRegex(@"\(stream_id, perspective_name, COALESCE\(stream_version, .*?-1.*?\), event_id\) WHERE \(processed_at IS NULL\)")]
  private static partial System.Text.RegularExpressions.Regex _streamProbeKey();

  private static async Task<long> _perspectiveEventsIndexCountAsync(NpgsqlConnection conn) =>
    (long)(await _scalarAsync(conn, "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'wh_perspective_events'"))!;
}
