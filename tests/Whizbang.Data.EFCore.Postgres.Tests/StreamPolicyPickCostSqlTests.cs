// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Lifecycle;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3383: picking the streams a policy ends reads about the streams it returns, whatever the size of the lifecycle ledger
/// and however the statements are planned, and picks exactly what it picked before, in the same order.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#what-a-pick-reads</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1835_APolicyPickReadsOnlyTheStreamsItsPoliciesReach.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1830_TheStreamsPastTheirPolicyAreCounted.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class StreamPolicyPickCostSqlTests : EFCoreTestBase {
  private const string ORDER = "Whizbang.Tests.PickOrder";
  private const string RUN = "Whizbang.Tests.PickRun";
  private const string RUN_COMPLETED = "Whizbang.Tests.PickRunCompleted";
  private const string CLOSED_PREFIX = "pick-closed:";
  private static readonly DateTimeOffset _t0 = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _idle = TimeSpan.FromDays(30);

  private Task<int> _declareAsync() => ((IStreamDispositionLedger)new PostgresStreamDispositionLedger(
      new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null)))
    .DeclareRunStreamsAsync([new RunStreamDeclaration(RUN, CLOSED_PREFIX)], [new RunStreamEvent(RUN, RUN_COMPLETED)], 500, _t0);

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static async Task _executeAsync(NpgsqlConnection connection, string sql, params object[] arguments) {
    await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
    foreach (var argument in arguments) {
      command.Parameters.Add(new NpgsqlParameter { Value = argument });
    }
    _ = await command.ExecuteNonQueryAsync();
  }

  private static async Task<List<string>> _rowsAsync(NpgsqlConnection connection, string sql) {
    await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
    var rows = new List<string>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(reader.GetString(0));
    }
    return rows;
  }

  // Streams no policy names, open and long idle.
  private static Task _othersAsync(NpgsqlConnection connection, int count) => _executeAsync(connection,
    "INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version) " +
    "SELECT gen_random_uuid(), 'Whizbang.Tests.PickOther' || (g % 6), $1, date_trunc('hour', $1, 'UTC'), 1 FROM generate_series(1, $2) g",
    _t0.AddDays(-300), count);

  [Test]
  [Arguments("auto")]
  [Arguments("force_generic_plan")]
  public async Task APick_ReadsWhatItReturns_NotTheLedger_HoweverItIsPlannedAsync(string planCacheMode, CancellationToken cancellationToken) {
    const int LIMIT = 50;
    _ = await _declareAsync();
    await using var connection = await _openAsync();
    await _othersAsync(connection, 40_000);
    // 4,000 past the policy, a fifth of them long-lived, and 4,000 that are not.
    await _executeAsync(connection,
      "INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version) " +
      "SELECT gen_random_uuid(), $1, f, date_trunc('hour', f + CASE WHEN g % 5 = 0 THEN INTERVAL '20 days' ELSE INTERVAL '5 minutes' END, 'UTC'), 3 " +
      "FROM (SELECT g, $2 - g * INTERVAL '20 minutes' AS f FROM generate_series(1, 8000) g) x", ORDER, _t0.AddDays(5));
    await OpenStreamIndex.BuildAsync(ConnectionString);
    await _executeAsync(connection, "ANALYZE wh_stream_lifecycle");
    await using var sessions = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(ConnectionString) { Options = $"-c plan_cache_mode={planCacheMode}" }.ConnectionString);
    var reads = new ConcurrentQueue<long>();
    IStreamDispositionLedger ledger = new PostgresStreamDispositionLedger(StatementWorkProbe.MeteredSessions(sessions, "wh_stream_policy_", reads));
    var pages = long.Parse((await _rowsAsync(connection,
      "SELECT (pg_relation_size('wh_stream_lifecycle') / current_setting('block_size')::bigint)::text")).Single(), System.Globalization.CultureInfo.InvariantCulture);
    StreamEndOfLifePolicy[] policies = [new(ORDER, _idle, null, null, null, StreamLifecycleAction.Archive)];

    var picked = await ledger.GetPolicyCandidatesAsync(policies, _t0, LIMIT, cancellationToken);
    await _othersAsync(connection, 40_000);
    await _executeAsync(connection, "ANALYZE wh_stream_lifecycle");
    var pickedOfMore = await ledger.GetPolicyCandidatesAsync(policies, _t0, LIMIT, cancellationToken);
    var nothing = await ledger.GetPolicyCandidatesAsync(policies, _t0.AddYears(-1), LIMIT, cancellationToken);
    var waiting = await ledger.GetBacklogAsync(policies, _t0.AddYears(-1), 100_000, cancellationToken);

    await Assert.That(picked.Count).IsEqualTo(LIMIT);
    await Assert.That(pickedOfMore).IsEquivalentTo(picked, CollectionOrdering.Matching);
    await Assert.That(nothing).IsEmpty();
    await Assert.That(waiting!.Waiting.Rows).IsEqualTo(0L);
    var measured = reads.ToArray();
    await Assert.That(measured.Length).IsEqualTo(4);
    await Assert.That(measured[0]).IsLessThan(pages).Because($"the pick used to read the ledger's {pages} pages twice, and it returns {LIMIT} streams");
    await Assert.That(measured[1]).IsBetween(measured[0] - 100, measured[0] + 100).Because("twice the ledger, the same pick: other types' streams are not read");
    await Assert.That(measured[2]).IsLessThan(100L).Because("with nothing to pick and nothing to correct, a call costs a few index pages");
    await Assert.That(measured[3]).IsLessThan(100L).Because("and so does counting what waits");
  }

  // 1790's pick under another name, from the migration itself.
  private static string _formerPick() {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Whizbang.Data.Postgres", "Migrations"))) {
      dir = dir.Parent;
    }
    var sql = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Whizbang.Data.Postgres", "Migrations", "1790_ARunIsNeverEndedByAnotherTypesPolicy.sql"));
    const string END = "$$ LANGUAGE plpgsql STABLE;";
    var from = sql.IndexOf("CREATE OR REPLACE FUNCTION __SCHEMA__._wh_pick_policy_streams(", StringComparison.Ordinal);
    var to = sql.IndexOf(END, from, StringComparison.Ordinal) + END.Length;
    return sql[from..to].Replace("__SCHEMA__._wh_pick_policy_streams", "public.former_pick", StringComparison.Ordinal)
      .Replace("__SCHEMA__", "public", StringComparison.Ordinal);
  }

  /// <summary>
  /// A ledger of 3,000 streams of every kind (drawn from a hash of their number, so the same each time), asked with every
  /// trigger alone and together, for few and for many: the pick answers as 1790's function does, before the index is built and
  /// after, and the count of what waits is the count of it.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task ThePick_IsWhatItWasBeforeTheIndex_ForEveryTriggerAndLimitAsync(bool indexed) {
    _ = await _declareAsync();
    await using var connection = await _openAsync();
    await _executeAsync(connection, _formerPick());
    await _executeAsync(connection, """
      CREATE FUNCTION pg_temp.h(g INTEGER, salt INTEGER, buckets INTEGER) RETURNS INTEGER LANGUAGE sql IMMUTABLE AS
        'SELECT (hashint4extended(g, salt) & 1073741823)::integer % buckets';
      """);
    await _executeAsync(connection, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes,
                                       truncated_through_version, state, sealed_at, disposition_due_at)
      SELECT md5('stream' || g)::uuid, 'T' || h(g, 1, 4), NULLIF('t' || h(g, 2, 3), 't0'), f,
             date_trunc('hour', f + h(g, 3, 5) * h(g, 4, 400) * INTERVAL '1 hour', 'UTC'), 1 + h(g, 5, 12), h(g, 6, 1000),
             NULLIF(h(g, 7, 6), 0), CASE h(g, 8, 10) WHEN 0 THEN 'Archived' WHEN 1 THEN 'Sealed' ELSE 'Active' END,
             CASE WHEN h(g, 8, 10) = 1 THEN f END, CASE WHEN h(g, 9, 8) = 0 THEN f END
      FROM (SELECT g, $1 - h(g, 10, 2400) * INTERVAL '1 hour' - h(g, 11, 3600) * INTERVAL '1 second' AS f FROM generate_series(1, 3000) g) x
      """.Replace("h(", "pg_temp.h(", StringComparison.Ordinal), _t0);
    await _executeAsync(connection,
      "INSERT INTO wh_unique_emission_claims (claim_key, claimed_by_event_id) " +
      "SELECT 'a:' || stream_id, stream_id FROM wh_stream_lifecycle WHERE last_version % 2 = 0 UNION ALL " +
      "SELECT 'b:' || stream_id, stream_id FROM wh_stream_lifecycle WHERE last_version % 3 = 0");
    if (indexed) {
      await OpenStreamIndex.BuildAsync(ConnectionString);
    }
    // One array per trigger, idle | age | version cap | byte cap, each with one entry per type.
    const string NONE = "pg_temp.none()";
    string[] triggers = [
      $"pg_temp.days('{{30,10,NULL,60}}'), {NONE}, {NONE}, {NONE}",
      $"{NONE}, pg_temp.days('{{60,20,NULL,40}}'), {NONE}, {NONE}",
      $"{NONE}, {NONE}, ARRAY[8,NULL,3,NULL]::bigint[], {NONE}",
      $"{NONE}, {NONE}, {NONE}, ARRAY[20000,NULL,NULL,90000]::bigint[]",
      "pg_temp.days('{30,NULL,50,5}'), pg_temp.days('{NULL,20,55,90}'), ARRAY[8,NULL,5,NULL]::bigint[], ARRAY[NULL,NULL,30000,50000]::bigint[]",
      $"{NONE}, {NONE}, {NONE}, {NONE}",
    ];
    const string CLAIMS = "ARRAY['a:','b:','a:'], ARRAY['T1','T1','T3']";
    await _executeAsync(connection,
      "CREATE FUNCTION pg_temp.none() RETURNS bigint[] LANGUAGE sql AS 'SELECT ARRAY[NULL,NULL,NULL,NULL]::bigint[]'; " +
      "CREATE FUNCTION pg_temp.days(a bigint[]) RETURNS bigint[] LANGUAGE sql AS 'SELECT array_agg(x * 86400000000 ORDER BY n) FROM unnest(a) WITH ORDINALITY u(x, n)'");

    var compared = 0;
    foreach (var trigger in triggers) {
      foreach (var claims in (string[])["NULL, NULL", CLAIMS]) {
        foreach (var limit in (int[])[1, 7, 60, 5000]) {
          var arguments = $"TIMESTAMPTZ '2026-11-02 09:00:00+00', {limit}, ARRAY['T0','T1','T2','T3'], {trigger}, {claims}";
          var former = await _rowsAsync(connection, $"SELECT f::text FROM former_pick({arguments}) f");
          var now = await _rowsAsync(connection, $"SELECT f::text FROM _wh_pick_policy_streams({arguments}) f");

          await Assert.That(now).IsEquivalentTo(former, CollectionOrdering.Matching).Because($"asked with {arguments}");
          compared += now.Count;
        }
      }
      var counted = await _rowsAsync(connection,
        $"SELECT b.waiting::text FROM wh_stream_policy_backlog(TIMESTAMPTZ '2026-11-02 09:00:00+00', 100000, ARRAY['T0','T1','T2','T3'], {trigger}, ARRAY['T1','T1','T3'], ARRAY['a:','b:','a:']) b");
      var expected = await _rowsAsync(connection,
        "SELECT ((SELECT count(*) FROM former_pick(TIMESTAMPTZ '2026-11-02 09:00:00+00', 100000, ARRAY['T0','T1','T2','T3'], " + trigger + ", " + CLAIMS + ")) + " +
        "(SELECT count(*) FROM wh_stream_lifecycle WHERE disposition_due_at <= TIMESTAMPTZ '2026-11-02 09:00:00+00' AND state <> 'Archived'))::text");
      await Assert.That(counted).IsEquivalentTo(expected).Because($"what waits is what the picks would return with no limit: {trigger}");
    }
    await Assert.That(compared).IsGreaterThan(5000).Because("precondition: the triggers pick streams of this ledger");
  }

  [Test]
  public async Task AStreamTypedAsAnotherEventOfARun_AfterNothingWasLeftToCorrect_IsStillCorrectedAsync() {
    _ = await _declareAsync();
    await OpenStreamIndex.BuildAsync(ConnectionString);
    await using var connection = await _openAsync();
    IStreamDispositionLedger ledger = new PostgresStreamDispositionLedger(new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null));
    StreamEndOfLifePolicy[] policies = [new(ORDER, _idle, null, null, null, StreamLifecycleAction.Purge)];
    _ = await ledger.GetPolicyCandidatesAsync(policies, _t0, 10);

    // As an instance of the version before, or an append whose first event was the run's completion, leaves it.
    var run = Guid.CreateVersion7();
    await _executeAsync(connection,
      "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, flags, created_at) " +
      "VALUES (gen_random_uuid(), $1, $1, $2, $2, 1, 0, $4), (gen_random_uuid(), $1, $1, $3, $3, 2, 0, $4)", run, RUN_COMPLETED, RUN, _t0.AddDays(-90));
    await _executeAsync(connection,
      "INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version) VALUES ($1, $2, $3, $3, 2)",
      run, RUN_COMPLETED, _t0.AddDays(-90));
    var picked = await ledger.GetPolicyCandidatesAsync(policies, _t0, 10);

    await Assert.That(picked).IsEmpty();
    await Assert.That(await _rowsAsync(connection, $"SELECT stream_type FROM wh_stream_lifecycle WHERE stream_id = '{run}'")).IsEquivalentTo([RUN]);
  }
}
