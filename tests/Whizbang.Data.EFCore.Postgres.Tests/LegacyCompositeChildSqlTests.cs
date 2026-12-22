// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3184: a receiver that held composite children under the ids it derived before #2266 holds them in one of four states,
/// and only one needs work. <c>wh_legacy_composite_children</c> names them per origin, tenant and type with a count and a
/// sample of ids, through bounded reads of three indexes: <c>placed</c> by correspondence (corrected by design, never
/// re-keyed), <c>excluded</c> (a duplicate the origin never stored, already settled), <c>eligible_duplicate</c> (its stream
/// holds the origin's copy, so the #2818 rule will exclude it after its re-asks) and <c>waiting</c> (on the origin's
/// answer). The selection kind 8 of <c>wh_integrity_exclusion_select</c> picks exactly the eligible duplicates, through
/// the one predicate the #2818 rule reads.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1400_LegacyCompositeChildrenAreIdentifiedAndTheirDuplicatesClearedNow.sql</code-under-test>
/// <docs>resilience/legacy-composite-children</docs>
[Category("Integration")]
[Category("Shard4")]
public partial class LegacyCompositeChildSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.StepRecorded, Contracts";
  private const string OTHER_TYPE = "Contracts.ItemStarted, Contracts";
  private const string OLDER_RENDERING = "Contracts.StepRecorded, Contracts, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
  private const string TENANT = "tenant-a";
  private const string BODY = """{"step": 1, "note": "x"}""";
  private const int LEGACY_DUPLICATES = 8;

  /// <summary>EventFlags.NoRebroadcast, which composite fan-out stamps on every child it expands, legacy ones included.</summary>
  private const int COMPOSITE_CHILD = 4;

  /// <summary>The legacy-child boundary every test records: the store ran migration 984 then.</summary>
  private static readonly DateTimeOffset _boundary = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

  /// <summary>When the legacy composites were emitted: before the boundary.</summary>
  private static readonly DateTimeOffset _legacyAt = new(2026, 1, 15, 9, 0, 0, TimeSpan.Zero);

  /// <summary>When current events were emitted: after the boundary.</summary>
  private static readonly DateTimeOffset _currentAt = new(2026, 9, 1, 9, 0, 0, TimeSpan.Zero);

  private static readonly DateTimeOffset _now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

  // ── the four kinds ──

  [Test]
  public async Task Identify_NamesEachKind_PerOriginTenantAndType_WithACountAndASampleAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var other = TrackedGuid.New().Value;
    var placed = await _placedAsync(conn, origin, TENANT);
    var excluded = await _legacyAsync(conn, origin, TENANT, ordinal: 0);
    await _excludeByRuleAsync(conn, excluded.Id);
    var eligible = await _legacyAsync(conn, origin, TENANT, ordinal: 1);
    _ = await _copyAsync(conn, origin, eligible.Stream, TENANT);
    var waiting = await _legacyAsync(conn, origin, TENANT, ordinal: 2);
    var waitingOtherType = await _legacyAsync(conn, origin, TENANT, ordinal: 3, type: OTHER_TYPE);
    var waitingOtherTenant = await _legacyAsync(conn, origin, null, ordinal: 4);
    var otherOrigin = await _legacyAsync(conn, other, TENANT, ordinal: 5);
    // Not legacy children: an event held under the id its origin stored, a current event held without its position, and one
    // of this service's own.
    _ = await _storeAsync(conn, Guid.CreateVersion7(_legacyAt), origin, TrackedGuid.New().Value, 1, 7, TENANT);
    _ = await _storeAsync(conn, Guid.CreateVersion7(_currentAt), origin, TrackedGuid.New().Value, 1, null, TENANT);
    _ = await _storeAsync(conn, Guid.CreateVersion7(_legacyAt), null, TrackedGuid.New().Value, 1, null, TENANT);

    var rows = await _identifyAsync(conn, null, 100, 5);

    await Assert.That(rows.ConvertAll(r => r.Key)).IsEquivalentTo([
      $"{origin}|{TENANT}|{TYPE}|placed|1|{placed}|False",
      $"{origin}|{TENANT}|{TYPE}|excluded|1|{excluded.Id}|False",
      $"{origin}|{TENANT}|{TYPE}|eligible_duplicate|1|{eligible.Id}|False",
      $"{origin}|{TENANT}|{TYPE}|waiting|1|{waiting.Id}|False",
      $"{origin}|{TENANT}|{OTHER_TYPE}|waiting|1|{waitingOtherType.Id}|False",
      $"{origin}||{TYPE}|waiting|1|{waitingOtherTenant.Id}|False",
      $"{other}|{TENANT}|{TYPE}|waiting|1|{otherOrigin.Id}|False",
    ]).Because("each legacy child is in exactly one state, grouped by origin, tenant and type; an event under its origin's id, "
               + "a current event and this service's own are no legacy children");
    await Assert.That((await _identifyAsync(conn, other, 100, 5)).ConvertAll(r => r.Key))
      .IsEquivalentTo([$"{other}|{TENANT}|{TYPE}|waiting|1|{otherOrigin.Id}|False"]).Because("one origin is asked for alone");
  }

  [Test]
  public async Task Identify_CountsEveryChildOfAGroup_AndSamplesTheFirstIdsAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    List<Guid> waiting = [];
    for (var k = 0; k < 4; k++) {
      waiting.Add((await _legacyAsync(conn, origin, TENANT, ordinal: k)).Id);
    }

    var row = (await _identifyAsync(conn, origin, 100, 2)).Single();
    var none = (await _identifyAsync(conn, origin, 100, 0)).Single();

    await Assert.That(row.Count).IsEqualTo(4L);
    await Assert.That(row.Sample).IsEquivalentTo(waiting.OrderBy(g => g.ToString(), StringComparer.Ordinal).Take(2).ToList())
      .Because("the sample is the first ids of the group in the store's order, at most the sample size");
    await Assert.That(none.Sample).IsEmpty().Because("a sample of none names no id");
  }

  [Test]
  [Arguments("copy", "eligible_duplicate")]
  [Arguments("other body", "waiting")]
  [Arguments("other type", "waiting")]
  [Arguments("copy unpositioned", "waiting")]
  [Arguments("copy of another origin", "waiting")]
  [Arguments("copy in another stream", "waiting")]
  [Arguments("no copy", "waiting")]
  public async Task Identify_AChildWhoseStreamHoldsTheOriginsCopy_IsEligible_AndAnyOtherWaitsAsync(string variant, string state) {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var child = await _legacyAsync(conn, origin, TENANT, ordinal: 1);
    if (variant != "no copy") {
      _ = await _copyAsync(conn,
        variant == "copy of another origin" ? TrackedGuid.New().Value : origin,
        variant == "copy in another stream" ? TrackedGuid.New().Value : child.Stream, TENANT,
        sequence: variant == "copy unpositioned" ? null : 4_200,
        type: variant == "other type" ? OTHER_TYPE : TYPE,
        body: variant == "other body" ? """{"step": 2, "note": "x"}""" : """{"note": "x", "step": 1}""");
    }

    var rows = await _identifyAsync(conn, origin, 100, 5);

    await Assert.That(rows.Single(r => r.Sample.Contains(child.Id)).State).IsEqualTo(state)
      .Because("only the origin's positioned copy in the same stream, of the same type and body (the #2818 predicate), makes a "
               + "legacy child a duplicate the cleanup may exclude now");
  }

  [Test]
  public async Task Identify_APlacedChildExcludedAfterItsPlacement_IsCountedOnce_AsExcludedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var placed = await _placedAsync(conn, origin, TENANT);
    await _excludeByRuleAsync(conn, placed);

    var rows = await _identifyAsync(conn, origin, 100, 5);

    await Assert.That(rows.ConvertAll(r => $"{r.State}|{r.Count}")).IsEquivalentTo(["excluded|1"])
      .Because("an exclusion takes the child out of integrity whatever placed it, so it is counted where an operator acts");
  }

  // ── bounded ──

  [Test]
  public async Task Identify_ReadsEachSourceUpToItsBound_AndSaysWhenItStoppedThereAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    for (var k = 0; k < 4; k++) {
      _ = await _legacyAsync(conn, origin, TENANT, ordinal: k);
    }
    // Held composite children that are no legacy children fill the next read.
    var currentOrigin = TrackedGuid.New().Value;
    for (var k = 0; k < 3; k++) {
      _ = await _storeAsync(conn, Guid.CreateVersion7(_currentAt.AddMinutes(k)), currentOrigin, TrackedGuid.New().Value, 1, null, TENANT,
        flags: COMPOSITE_CHILD);
    }

    var stopped = (await _identifyAsync(conn, origin, 3, 5)).Single();
    var whole = (await _identifyAsync(conn, origin, 4, 5)).Single();
    var nothingClassified = await _identifyAsync(conn, currentOrigin, 2, 5);
    var nothingAtAll = await _identifyAsync(conn, TrackedGuid.New().Value, 2, 5);

    await Assert.That(stopped.Count).IsEqualTo(3L);
    await Assert.That(stopped.Truncated).IsTrue().Because("the read stopped at its bound, so the count is a floor");
    await Assert.That(whole.Count).IsEqualTo(4L);
    await Assert.That(whole.Truncated).IsFalse();
    await Assert.That(nothingClassified.ConvertAll(r => r.Key)).IsEquivalentTo([$"{currentOrigin}||||0||True"])
      .Because("a read that stopped at its bound with nothing to classify still says so, naming the origin whose read it was "
               + "(#3267), so an empty answer is never taken for a complete one");
    await Assert.That(nothingAtAll).IsEmpty();
  }

  [Test]
  public async Task Identify_OnALargeStore_ReadsItsBoundThroughTheIndexes_NeverTheStoreAsync() {
    const int HELD = 20_000;
    const int BOUND = 200;
    await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
    await using var conn = await dataSource.OpenConnectionAsync();
    await _boundaryAsync(conn);
    var origin = TrackedGuid.New().Value;
    // Held and positioned history of the origin, every id embedded before the boundary, each event in a stream of its own.
    await _executeAsync(conn, $"""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope,
                                  commit_sequence, created_at, origin_service_id, origin_commit_sequence, flags)
      SELECT ('01940000-0000-7000-8000-' || lpad(to_hex(x.g), 12, '0'))::uuid, x.s, x.s, 'TestAggregate', 1, '{TYPE}', NULL,
             nextval('wh_commit_seq'), $1 + make_interval(secs => x.g), '{origin}'::uuid, CASE WHEN x.g % 2 = 0 THEN x.g END,
             {COMPOSITE_CHILD}
      FROM (SELECT g, gen_random_uuid() AS s FROM generate_series(1, {HELD * 2}) AS g) x
      """, _legacyAt);
    await _executeAsync(conn, "ANALYZE wh_event_store");

    var nodes = await _plansOfAsync(conn, $"SELECT * FROM wh_legacy_composite_children(NULL, {BOUND}, 5)");

    var reads = nodes.Where(n => n.Relation == "wh_event_store").ToList();
    Console.WriteLine($"#3184 identify: wh_event_store rows read {reads.Sum(n => n.RowsRead)} over {HELD} held rows");
    await Assert.That(reads.Any(n => n.Type == "Seq Scan")).IsFalse().Because("every read goes through an index");
    await Assert.That(reads.Sum(n => n.RowsRead)).IsLessThanOrEqualTo((BOUND + 1) * 8)
      .Because($"the held read takes its {BOUND} rows (and one to know it stopped) by the held index, and each held child "
               + "probes its own row and its stream (measured at four rows) and (#3267) its composite prefix for another "
               + "event (at most two rows), never the store's whole history");
  }

  // ── the selection the cleanup queues ──

  [Test]
  public async Task Select_LegacyDuplicates_PicksExactlyTheEligibleDuplicates_InBoundedBatchesAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    List<Guid> eligible = [];
    for (var k = 0; k < 5; k++) {
      var child = await _legacyAsync(conn, origin, TENANT, ordinal: k);
      _ = await _copyAsync(conn, origin, child.Stream, TENANT);
      eligible.Add(child.Id);
    }
    _ = await _legacyAsync(conn, origin, TENANT, ordinal: 6);
    _ = await _placedAsync(conn, origin, TENANT);
    var excluded = await _legacyAsync(conn, origin, TENANT, ordinal: 7);
    _ = await _copyAsync(conn, origin, excluded.Stream, TENANT);
    await _excludeByRuleAsync(conn, excluded.Id);
    // A current event with a copy beside it is no legacy child: the #2818 rule asks the origin about it first.
    var current = await _storeAsync(conn, Guid.CreateVersion7(_currentAt), origin, TrackedGuid.New().Value, 1, null, TENANT);
    _ = await _copyAsync(conn, origin, await _streamOfAsync(conn, current), TENANT);
    var selection = JsonSerializer.Serialize(new { originServiceId = origin, unresolved = LEGACY_DUPLICATES });

    var batches = await _walkAsync(conn, selection, limit: 2);
    var identified = (await _identifyAsync(conn, origin, 100, 100)).Single(r => r.State == "eligible_duplicate");

    await Assert.That(batches.ConvertAll(b => b.Count)).IsEquivalentTo([2, 2, 1]).Because("each batch is bounded");
    await Assert.That(batches.SelectMany(b => b).ToList()).IsEquivalentTo(eligible);
    await Assert.That(identified.Sample).IsEquivalentTo(eligible)
      .Because("the cleanup selects exactly what the identification counts as eligible, no more and no fewer");
  }

  [Test]
  public async Task Select_AnEarlierReleasesKinds_PickAsBefore_AndABitItDoesNotKnowPicksNothingAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var eligible = await _legacyAsync(conn, origin, TENANT, ordinal: 0);
    _ = await _copyAsync(conn, origin, eligible.Stream, TENANT);
    var waiting = await _legacyAsync(conn, origin, TENANT, ordinal: 1);
    var unknownBits = JsonSerializer.Serialize(new { originServiceId = origin, unresolved = 16 });
    var undecided = JsonSerializer.Serialize(new { originServiceId = origin, unresolved = 2 });

    var byUnknown = (await _walkAsync(conn, unknownBits, limit: 10)).SelectMany(b => b).ToList();
    var byUndecided = (await _walkAsync(conn, undecided, limit: 10)).SelectMany(b => b).ToList();

    await Assert.That(byUnknown).IsEmpty().Because("a bit the selection does not know picks nothing, as before");
    await Assert.That(byUndecided).IsEquivalentTo([eligible.Id, waiting.Id])
      .Because("an earlier release's Undecided still picks every held row; the new kind narrows nothing it had");
  }

  [Test]
  public async Task TheRule_ExcludesAtItsBound_ExactlyWhatTheCleanupSelectsNowAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    List<Guid> legacy = [];
    foreach (var (ordinal, copy) in new[] { (0, true), (1, false), (2, true) }) {
      var child = await _legacyAsync(conn, origin, TENANT, ordinal);
      if (copy) {
        _ = await _copyAsync(conn, origin, child.Stream, TENANT);
      }
      legacy.Add(child.Id);
    }
    var selection = JsonSerializer.Serialize(new { originServiceId = origin, unresolved = LEGACY_DUPLICATES });
    var selected = (await _walkAsync(conn, selection, limit: 10)).SelectMany(b => b).ToList();
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers)
      SELECT id, $2, $3, 2 FROM unnest($1::uuid[]) AS id
      """, legacy.ToArray(), origin, _now);

    var resolved = await _listAsync(conn,
      "SELECT event_id FROM wh_origin_position_resolve_unknown($1, $2, 3, 'receiver-svc', $3) WHERE excluded",
      origin, legacy.ToArray(), _now);

    await Assert.That(resolved).IsEquivalentTo(selected)
      .Because("the cleanup and the #2818 rule read one predicate, so the cleanup excludes now what the rule would after its re-asks");
  }

  // ── fixture ──

  private sealed record Row(Guid? Origin, string? Tenant, string? Type, string? State, long Count, List<Guid> Sample, bool Truncated) {
    public string Key => $"{Origin}|{Tenant}|{Type}|{State}|{Count}|{string.Join(",", Sample)}|{Truncated}";
  }

  private static async Task<List<Row>> _identifyAsync(NpgsqlConnection conn, Guid? origin, int maxRows, int sample) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT origin_service_id, tenant_scope, event_type, state, event_count, sample_event_ids, truncated
      FROM wh_legacy_composite_children($1, $2, $3)
      """;
    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)origin ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter { Value = maxRows });
    cmd.Parameters.Add(new NpgsqlParameter { Value = sample });
    List<Row> rows = [];
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(new Row(
        reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4),
        reader.IsDBNull(5) ? [] : [.. reader.GetFieldValue<Guid[]>(5)], reader.GetBoolean(6)));
    }
    return rows;
  }

  private static async Task<List<List<Guid>>> _walkAsync(NpgsqlConnection conn, string selection, int limit) {
    List<List<Guid>> batches = [];
    Guid? after = null;
    for (var guard = 0; guard < 100; guard++) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT event_ids, next_after, done FROM wh_integrity_exclusion_select($1::jsonb, $2, $3, $4)";
      cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = selection });
      cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)after ?? DBNull.Value });
      cmd.Parameters.Add(new NpgsqlParameter { Value = limit });
      cmd.Parameters.Add(new NpgsqlParameter { Value = limit * 10 });
      await using var reader = await cmd.ExecuteReaderAsync();
      _ = await reader.ReadAsync();
      var ids = reader.GetFieldValue<Guid[]>(0);
      after = reader.GetGuid(1);
      var done = reader.GetBoolean(2);
      if (ids.Length > 0) {
        batches.Add([.. ids]);
      }
      if (done) {
        return batches;
      }
    }
    throw new InvalidOperationException("the selection walk never finished");
  }

  /// <summary>A legacy composite child held from <paramref name="origin"/> without its position, in a stream of its own.</summary>
  private static async Task<(Guid Id, Guid Stream)> _legacyAsync(NpgsqlConnection conn, Guid origin, string? tenant, int ordinal,
      string type = TYPE) {
    await _boundaryAsync(conn);
    var composite = Guid.CreateVersion7(_legacyAt.AddSeconds(ordinal));
    var id = EraFixtures.LegacyChildId(composite, ordinal, OLDER_RENDERING);
    var stream = TrackedGuid.New().Value;
    _ = await _storeAsync(conn, id, origin, stream, 1, null, tenant, type, flags: COMPOSITE_CHILD, metadata: LineageHop(composite));
    return (id, stream);
  }

  /// <summary>
  /// The metadata a fan-out child carries: a first hop whose cause is the composite it was expanded from
  /// (<c>CompositeInboxFanout</c>'s lineage hop), the structure that names it a composite's child (#3267).
  /// </summary>
  internal static string LineageHop(Guid composite) => $$"""{"Hops": [{"CausationId": "{{composite}}"}]}""";

  /// <summary>A legacy composite child placed by correspondence: positioned, with the origin's id recorded.</summary>
  private static async Task<Guid> _placedAsync(NpgsqlConnection conn, Guid origin, string? tenant) {
    await _boundaryAsync(conn);
    var composite = Guid.CreateVersion7(_legacyAt.AddHours(1));
    var id = EraFixtures.LegacyChildId(composite, 0, OLDER_RENDERING);
    _ = await _storeAsync(conn, id, origin, TrackedGuid.New().Value, 1, 900, tenant, flags: COMPOSITE_CHILD);
    await _executeAsync(conn, """
      INSERT INTO wh_placed_child_origin_ids (event_id, origin_service_id, origin_event_id, origin_commit_sequence, recorded_at)
      VALUES ($1, $2, $3, 900, $4)
      """, id, origin, CompositeChildIdentity.ForChild(composite, 0, TYPE), _now);
    return id;
  }

  /// <summary>The origin's own copy of a child, positioned, in <paramref name="stream"/>.</summary>
  private static Task<Guid> _copyAsync(NpgsqlConnection conn, Guid origin, Guid stream, string? tenant, long? sequence = 4_200,
      string type = TYPE, string body = BODY) =>
    _storeAsync(conn, Guid.CreateVersion7(_currentAt), origin, stream, 2, sequence, tenant, type, body);

  private static async Task<Guid> _storeAsync(NpgsqlConnection conn, Guid id, Guid? origin, Guid stream, int version,
      long? originSequence, string? tenant, string type = TYPE, string body = BODY, int flags = 0, DateTimeOffset? createdAt = null,
      string metadata = "{}") {
    await _executeAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope,
                                  commit_sequence, created_at, origin_service_id, origin_commit_sequence, flags)
      VALUES ($1, $2, $2, 'TestAggregate', $3, $4, $5::jsonb, nextval('wh_commit_seq'), $6, $7, $8, $9);
      """, id, stream, version, type,
      new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = tenant is null ? DBNull.Value : $$"""{"t": "{{tenant}}"}""" },
      createdAt ?? _legacyAt, new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)origin ?? DBNull.Value },
      new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)originSequence ?? DBNull.Value }, flags);
    await _executeAsync(conn, "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES ($1, $2::jsonb, $3::jsonb)",
      id, body, metadata);
    return id;
  }

  private static async Task<Guid> _streamOfAsync(NpgsqlConnection conn, Guid id) =>
    (await _listAsync(conn, "SELECT stream_id FROM wh_event_store WHERE event_id = $1", id)).Single();

  private static Task _excludeByRuleAsync(NpgsqlConnection conn, Guid id) =>
    _executeAsync(conn, "SELECT count(*) FROM wh_integrity_exclude($1, $2, 'integrity (by rule)', NULL, 'receiver-svc', $3)",
      new[] { id }, EraFixtures.DUPLICATE_RULE_REASON, _now);

  private static Task _boundaryAsync(NpgsqlConnection conn) =>
    _executeAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = $1", _boundary);

  private sealed record PlanNode(string Type, string? Relation, long RowsRead);

  // Every statement the call runs, nested ones included, as auto_explain reports it (ANALYZE, so rows are actual).
  private static async Task<IReadOnlyList<PlanNode>> _plansOfAsync(NpgsqlConnection conn, string sql) {
    List<string> notices = [];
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
    List<PlanNode> nodes = [];
    foreach (var notice in notices.Where(n => n.Contains("\"Plan\"", StringComparison.Ordinal))) {
      using var document = JsonDocument.Parse(notice[notice.IndexOf('{', StringComparison.Ordinal)..]);
      _flatten(document.RootElement.GetProperty("Plan"), nodes);
    }
    return nodes;
  }

  private static void _flatten(JsonElement node, List<PlanNode> nodes) {
    if (node.TryGetProperty("Plans", out var children)) {
      foreach (var child in children.EnumerateArray()) {
        _flatten(child, nodes);
      }
    }
    var loops = node.GetProperty("Actual Loops").GetDouble();
    nodes.Add(new PlanNode(
      node.GetProperty("Node Type").GetString()!,
      node.TryGetProperty("Relation Name", out var relation) ? relation.GetString() : null,
      (long)((node.GetProperty("Actual Rows").GetDouble()
        + (node.TryGetProperty("Rows Removed by Filter", out var removed) ? removed.GetDouble() : 0)) * loops)));
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static NpgsqlCommand _command(NpgsqlConnection conn, string sql, object[] args) {
    var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(arg as NpgsqlParameter ?? new NpgsqlParameter { Value = arg });
    }
    return cmd;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = _command(conn, sql, args);
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<List<Guid>> _listAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = _command(conn, sql, args);
    List<Guid> ids = [];
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }
}
