// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3069: the return of other services' events from the local lane read every local row of the returned types on each
/// call, evaluating each one's first hop, so on a large consumer it passed the command timeout on every pass and never
/// finished. It now reads one page of the local lane per call, from a cursor kept with the ownership map's fingerprint,
/// and says when it has read the lane through.
/// </summary>
public partial class WrittenHereOriginRestorationSqlTests {
  private const string FINGERPRINT = "map-1";

  [Test]
  public async Task ReturnToWriters_OnALargeLane_ReadsAtMostItsPagePerCallAsync() {
    await using var conn = await _openAsync();
    await _knownOriginAsync(conn, _billing, StoredMetadataCorpus.Billing.ServiceName);
    var early = await _emitAsAsync(conn, StoredMetadataCorpus.Billing, STEP_TYPE);
    await _executeAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence)
      SELECT gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'Bulk', 'MyApp.Billing.StepAssigned, MyApp', 1, NOW(),
             nextval('wh_commit_seq')
      FROM generate_series(1, 2000)
      """);
    var late = await _emitAsAsync(conn, StoredMetadataCorpus.Billing, STEP_TYPE);

    var (firstReturned, firstThrough) = await _pageAsync(conn, [STEP_TYPE], 100, 100);
    await Assert.That((firstReturned, firstThrough)).IsEqualTo((1, false)).Because("the first page held one row to return");
    await Assert.That((await _originOfAsync(conn, early)).Origin).IsEqualTo(_billing);

    // A page of the lane with nothing to return: what the call reads is its page, and only its page.
    var plans = await _lanePlansOfAsync(conn, $"SELECT * FROM wh_integrity_return_to_writers_page(ARRAY['{STEP_TYPE}'], 100, 100, '{FINGERPRINT}')");

    await Assert.That(plans.Where(p => p.Relation == "wh_event_store").Max(p => p.RowsRead)).IsLessThanOrEqualTo(101L)
      .Because("one call reads one page of the local lane, never the lane: "
        + string.Join("; ", plans.Where(p => p.RowsRead > 101).Select(p => $"{p.Type} {p.Relation} {p.Index} {p.RowsRead}")));
    await Assert.That((await _originOfAsync(conn, late)).Origin).IsNull().Because("the last page has not been read yet");

    var calls = 2;
    var readThrough = false;
    while (!readThrough && calls < 50) {
      readThrough = (await _pageAsync(conn, [STEP_TYPE], 100, 100)).ReadThrough;
      calls++;
    }

    await Assert.That(readThrough).IsTrue().Because("the walk reaches the lane's end and says so");
    await Assert.That(calls).IsGreaterThanOrEqualTo(21).Because("two thousand rows, a hundred a page");
    await Assert.That((await _originOfAsync(conn, late)).Origin).IsEqualTo(_billing);
  }

  [Test]
  public async Task ReturnToWriters_ByPage_StopsAtItsLimit_AndResumesThere_AndANewMapStartsAgainAsync() {
    await using var conn = await _openAsync();
    await _knownOriginAsync(conn, _billing, StoredMetadataCorpus.Billing.ServiceName);
    var first = await _emitAsAsync(conn, StoredMetadataCorpus.Billing, STEP_TYPE);
    var second = await _emitAsAsync(conn, StoredMetadataCorpus.Billing, STEP_TYPE);
    var third = await _emitAsAsync(conn, StoredMetadataCorpus.Billing, STEP_TYPE);

    var (returned, through) = await _pageAsync(conn, [STEP_TYPE], 2, 100);

    await Assert.That(returned).IsEqualTo(2).Because("the limit bounds the rows moved");
    await Assert.That(through).IsFalse().Because("it stopped at its limit, not at the lane's end");
    await Assert.That((await _originOfAsync(conn, third)).Origin).IsNull();
    await Assert.That(await _pageAsync(conn, [STEP_TYPE], 2, 100)).IsEqualTo((1, true)).Because("the next call resumes where the limit stopped");
    await Assert.That((await _originOfAsync(conn, first)).Origin).IsEqualTo(_billing);
    await Assert.That((await _originOfAsync(conn, second)).Origin).IsEqualTo(_billing);
    await Assert.That(await _pageAsync(conn, [STEP_TYPE], 0, 100)).IsEqualTo((0, false))
      .Because("a limit of zero moves nothing and cannot say the lane is read through");

    var renewed = await _pageAsync(conn, [STEP_TYPE], 2, 100, fingerprint: "map-2");
    await Assert.That(renewed).IsEqualTo((0, true)).Because("a new ownership map walks the lane again from its start");
  }

  private static async Task<(int Returned, bool ReadThrough)> _pageAsync(
      NpgsqlConnection conn, string[] types, int limit, int maxRead, string fingerprint = FINGERPRINT) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_type, returned_count, read_through FROM wh_integrity_return_to_writers_page($1, $2, $3, $4)";
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = types });
    cmd.Parameters.AddWithValue(limit);
    cmd.Parameters.AddWithValue(maxRead);
    cmd.Parameters.AddWithValue(fingerprint);
    var returned = 0;
    var readThrough = false;
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      returned += reader.GetInt32(1);
      readThrough = reader.GetBoolean(2);
    }
    return (returned, readThrough);
  }

  private sealed record LanePlanNode(string Type, string? Relation, string? Index, long RowsRead);

  // Every statement the call runs, nested ones included, as auto_explain reports it (ANALYZE, so rows are actual).
  private static async Task<IReadOnlyList<LanePlanNode>> _lanePlansOfAsync(NpgsqlConnection conn, string sql) {
    var notices = new List<string>();
    void Collect(object? _, NpgsqlNoticeEventArgs e) => notices.Add(e.Notice.MessageText);
    await _executeAsync(conn, """
      LOAD 'auto_explain';
      SET auto_explain.log_min_duration = 0;
      SET auto_explain.log_analyze = on;
      SET auto_explain.log_timing = off;
      SET auto_explain.log_nested_statements = on;
      SET auto_explain.log_format = 'json';
      SET auto_explain.log_level = 'notice';
      """);
    conn.Notice += Collect;
    await _executeAsync(conn, sql);
    conn.Notice -= Collect;
    await _executeAsync(conn, "SET auto_explain.log_min_duration = -1");
    var nodes = new List<LanePlanNode>();
    foreach (var notice in notices.Where(n => n.Contains("\"Plan\"", StringComparison.Ordinal))) {
      using var document = JsonDocument.Parse(notice[notice.IndexOf('{', StringComparison.Ordinal)..]);
      _flattenLane(document.RootElement.GetProperty("Plan"), nodes);
    }
    return nodes;
  }

  private static void _flattenLane(JsonElement node, List<LanePlanNode> nodes) {
    if (node.TryGetProperty("Plans", out var children)) {
      foreach (var child in children.EnumerateArray()) {
        _flattenLane(child, nodes);
      }
    }
    var loops = node.GetProperty("Actual Loops").GetDouble();
    nodes.Add(new LanePlanNode(
      node.GetProperty("Node Type").GetString()!,
      node.TryGetProperty("Relation Name", out var relation) ? relation.GetString() : null,
      node.TryGetProperty("Index Name", out var index) ? index.GetString() : null,
      (long)((node.GetProperty("Actual Rows").GetDouble()
        + (node.TryGetProperty("Rows Removed by Filter", out var removed) ? removed.GetDouble() : 0)) * loops)));
  }
}
