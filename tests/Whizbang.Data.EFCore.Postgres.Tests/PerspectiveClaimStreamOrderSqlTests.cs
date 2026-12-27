// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Performance;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2800: <c>claim_orphaned_perspective_events</c> orders and blocks a stream's queued work by the stream version each
/// row carries, a row without one (queued by an older instance) first, and the id only between rows of one version.
/// Ids derived inside a nested cascade sort by a hash, so every case is arranged with ids sorting against the stream's
/// order: by id, each would be claimed out of order.
/// </summary>
/// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/923_APerspectiveClaimFollowsItsStreamsVersions.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1430_APerspectiveClaimKeepsTheStreamOrderWithoutItsIndexes.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/ConcurrentIndexBuild.cs</code-under-test>
[Category("Shard4")]
public partial class PerspectiveClaimStreamOrderSqlTests : EFCoreTestBase {
  private const string PERSPECTIVE = "claim_order_probe";

  /// <summary>A queue of other streams beside the scenario's, each fanned out to ten perspectives with a history (#2887).</summary>
  private const string BACKGROUND_QUEUE = """
    INSERT INTO wh_perspective_events
      (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at, priority, stream_version)
    SELECT gen_random_uuid(), stream.id, 'claim_order_background_' || perspective, event.id, 0, 1, 0, NOW(), 150, event.version
    FROM (SELECT gen_random_uuid() AS id FROM generate_series(1, 200)) AS stream
    CROSS JOIN LATERAL (
      SELECT gen_random_uuid() AS id, version FROM generate_series(1, 10) AS version WHERE stream.id IS NOT NULL) AS event
    CROSS JOIN generate_series(1, 10) AS perspective
    """;

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task TheClaim_TakesAStreamsWorkInItsVersionOrder_WhateverTheIdsAsync(bool indexesBuilt) {
    await using var s = await _scenarioAsync(indexesBuilt);
    var rows = await s.QueueAsync(s.Stream, 1, 2, 3);

    var claimed = await s.ClaimAsync(maxRows: 1);

    await Assert.That(claimed).IsEquivalentTo([rows[1]])
      .Because("version 1 is the stream's head; by id the claim would take version 3, whose id sorts first");
  }

  [Test]
  public async Task AnEventBehindALeasedEarlierVersion_IsNotClaimed_ThoughItsIdSortsFirstAsync() {
    await using var s = await _scenarioAsync();
    var rows = await s.QueueAsync(s.Stream, 1, 2, 3);
    await s.LeaseElsewhereAsync(rows[2]);

    var claimed = await s.ClaimAsync(maxRows: 10);

    await Assert.That(claimed).IsEquivalentTo([rows[1]])
      .Because("version 3 waits for version 2, leased to another instance, whatever its id");
  }

  [Test]
  public async Task AStreamWhoseOnlyClaimableWorkIsBehindALease_IsNotSelectedAsync() {
    await using var s = await _scenarioAsync();
    var rows = await s.QueueAsync(s.Stream, 1, 2);
    await s.LeaseElsewhereAsync(rows[1]);

    var claimed = await s.ClaimAsync(maxRows: 10);

    await Assert.That(claimed).IsEmpty()
      .Because("version 2 is behind version 1's live lease, so the window finds nothing claimable on the stream");
  }

  [Test]
  public async Task WorkQueuedWithoutAVersion_IsClaimedBeforeTheStreamsVersionedWorkAsync() {
    await using var s = await _scenarioAsync();
    await s.QueueAsync(s.Stream, 1);
    var older = await s.QueueUnversionedAsync(s.Stream, tail: 900);

    var claimed = await s.ClaimAsync(maxRows: 1);

    await Assert.That(claimed).IsEquivalentTo([older])
      .Because("an older instance's row carries no version and comes first, as every row was claimed before; by id the "
        + "versioned row would be taken first");
  }

  [Test]
  public async Task WorkQueuedWithoutAVersion_IsClaimedAmongItselfByIdAsync() {
    await using var s = await _scenarioAsync();
    await s.QueueUnversionedAsync(s.Stream, tail: 902);
    var earlier = await s.QueueUnversionedAsync(s.Stream, tail: 901);

    var claimed = await s.ClaimAsync(maxRows: 1);

    await Assert.That(claimed).IsEquivalentTo([earlier]).Because("between rows of one version the id is the tie-break");
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task TheRowBound_TakesAPrefixOfEachStream_NeverALaterEventWithoutAnEarlierOneAsync(bool indexesBuilt) {
    await using var s = await _scenarioAsync(indexesBuilt);
    var other = (Guid)TrackedGuid.New();
    var first = await s.QueueAsync(s.Stream, 1, 2, 3);
    var second = await s.QueueAsync(other, 1, 2, 3);

    var claimed = await s.ClaimAsync(maxRows: 4);

    await Assert.That(claimed).Count().IsEqualTo(4).Because("precondition: the bound cuts the second stream");
    foreach (var stream in new[] { first, second }) {
      var taken = stream.Where(r => claimed.Contains(r.Value)).Select(r => r.Key).Order().ToList();
      await Assert.That(taken).IsEquivalentTo(Enumerable.Range(1, taken.Count).Select(v => (long)v).ToList())
        .Because("a stream is captured from its head: the bound never takes a version without every version before it");
    }
  }

  /// <summary>
  /// With the stream-order indexes built and without them (#3053): the immediate completion marks an applied row processed
  /// and leaves its lease, and the query that ran before the indexes were built read that row as one still in flight.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task AnAppliedEarlierRow_DoesNotBlock_EvenWithItsLeaseStillLiveAsync(bool indexesBuilt) {
    await using var s = await _scenarioAsync(indexesBuilt);
    // Ids in the stream's order here, so the row behind the applied one is not merely ahead of it by id.
    var applied = await s.QueueWithIdAsync(s.Stream, tail: 101, version: 1);
    var next = await s.QueueWithIdAsync(s.Stream, tail: 102, version: 2);
    await s.LeaseElsewhereAsync(applied);
    await s.ExecAsync("UPDATE wh_perspective_events SET processed_at = NOW() WHERE event_work_id = @w", ("w", applied));

    var claimed = await s.ClaimAsync(maxRows: 10);

    await Assert.That(claimed).IsEquivalentTo([next])
      .Because("a processed row (debug mode keeps it) was applied; it holds nothing back");
  }

  /// <summary>
  /// The outbox's rule (1692): a failed row scheduled for <c>infinity</c> is never tried again, so nothing waits for it; a
  /// failed row waiting out its backoff holds the rows behind it.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ARowParkedForGood_HoldsBackNothing_AndARetryOnItsWayHoldsItsStreamAsync(bool indexesBuilt) {
    await using var s = await _scenarioAsync(indexesBuilt);
    var parked = await s.QueueAsync(s.Stream, 1, 2);
    var other = (Guid)TrackedGuid.New();
    var retrying = await s.QueueAsync(other, 1, 2);
    await s.ExecAsync("UPDATE wh_perspective_events SET status = status | 32768, scheduled_for = 'infinity' WHERE event_work_id = @w", ("w", parked[1]));
    await s.ExecAsync("UPDATE wh_perspective_events SET status = status | 32768, scheduled_for = NOW() + INTERVAL '1 minute' WHERE event_work_id = @w", ("w", retrying[1]));

    var claimed = await s.ClaimAsync(maxRows: 10);

    await Assert.That(claimed).IsEquivalentTo([parked[2]])
      .Because("a retry that never comes holds nothing back, and one that will come holds the rows behind it");
  }

  [Test]
  public async Task OnceTheIndexesAreBuilt_TheWalkAndItsProbesReadTheStreamOrderIndexesAsync() {
    await using var s = await _scenarioAsync();
    await s.QueueAsync(s.Stream, [.. Enumerable.Range(1, 300).Select(v => (long)v)]);
    // A queue of other streams beside it, so the planner prices the table as a queue and not as a page it may scan whole,
    // in the shape both indexes are for (#2887): each stream's events fan out to several perspectives, each with a history
    // on the stream, and a stream holds more work than one claim takes. A probe then reads one range of
    // idx_perspective_stream_probe, where idx_perspective_stream_order would read every perspective's rows of the stream
    // and the unique key every version of the perspective, and the walk stops at the bound in the stream's order instead
    // of reading the stream whole to sort it. With one perspective and one version per stream, all three indexes priced a
    // probe at one row and the planner took whichever had the shallower tree after the page splits of that run's random
    // ids; with streams no deeper than the bound, reading the whole stream and sorting it is the cheaper walk.
    await s.ExecAsync(BACKGROUND_QUEUE);
    await s.ExecAsync("VACUUM (ANALYZE) wh_perspective_events");

    // A tenth of a background stream's 100 rows.
    var plans = await s.ClaimPlansAsync(maxRows: 10);

    var claim = plans.Single(p => p.Contains("Update on wh_perspective_events", StringComparison.Ordinal));
    await Assert.That(claim).Contains("Index Scan using idx_perspective_stream_order on wh_perspective_events pe")
      .Because("the walk reads the stream in its version order from the index, never the whole stream sorted");
    await Assert.That(claim).Contains("on idx_perspective_stream_probe").Or.Contains("using idx_perspective_stream_probe")
      .Because("each ordering probe reads the perspective's rows before one as a range of the index");
    // #2958: the window's index is split by intake owner; this queue's work records none, so the window reads the
    // no-owner half, which covers the version as the single index did.
    await Assert.That(claim).Contains("Index Only Scan using idx_perspective_event_no_intake")
      .Because("the window reads each row's version from the index it walks");
    await Assert.That(claim).DoesNotContain("using idx_perspective_stream_pending").And.DoesNotContain("on idx_perspective_stream_pending")
      .Because("the plan, not the query text, which names the earlier index in its comments");
    await Assert.That(claim).DoesNotContain("using idx_perspective_event_order").And.DoesNotContain("on idx_perspective_event_order");
  }

  /// <summary>
  /// #3155: between the migration and the build of its indexes the claim takes a stream in its version order all the same,
  /// and says the indexes are missing. Until 1430 it ran 566's query there, which took the stream by id.
  /// </summary>
  [Test]
  public async Task BeforeTheIndexesAreBuilt_TheClaimTakesTheStreamInItsOrder_AndSaysTheIndexesAreMissingAsync() {
    await using var s = await _scenarioAsync(indexesBuilt: false);
    var rows = await s.QueueAsync(s.Stream, 1, 2, 3);

    var claimed = await s.ClaimAsync(maxRows: 1);

    await Assert.That(claimed).IsEquivalentTo([rows[1]])
      .Because("one order, with or without the indexes: version 1 is the stream's head, whatever its id");
    await Assert.That(s.Notices).Contains(PerspectiveClaimIndexNotices.UNINDEXED)
      .Because("a claim that runs without its indexes says so, so a build that failed is not silent");
  }

  /// <summary>
  /// #3155, the issue's case: with <c>idx_perspective_stream_probe</c> dropped or invalid, version 2 (the lower id) is never
  /// claimed ahead of version 1 (the higher id) while version 1 is leased elsewhere.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task WithoutTheProbeIndex_AnEventBehindALeasedEarlierVersion_IsNotClaimed_ThoughItsIdSortsFirstAsync(bool dropped) {
    await using var s = await _scenarioAsync();
    await s.ExecAsync(dropped
      ? "DROP INDEX idx_perspective_stream_probe"
      : "UPDATE pg_index SET indisvalid = FALSE WHERE indexrelid = 'idx_perspective_stream_probe'::regclass");
    var rows = await s.QueueAsync(s.Stream, 1, 2);
    await s.LeaseElsewhereAsync(rows[1]);

    var claimed = await s.ClaimAsync(maxRows: 10);

    await Assert.That(claimed).IsEmpty()
      .Because("version 2 waits for version 1, leased to another instance, whatever its id and whatever indexes there are");
    await Assert.That(s.Notices).Contains(PerspectiveClaimIndexNotices.UNINDEXED);
  }

  /// <summary>
  /// #3155: with its indexes built the claim chooses its rows by 1231's stream-order query, token for token, in the claim's
  /// latest definition: 1430 removed the fallback around it and added a notice before it, and the no-index branch a later
  /// migration put back beside it is a query of its own. 1712 changed what follows the choice (the rows are cut by read and
  /// then locked in order) and one test: a row parked for good holds nothing back. So choosing costs what 1231's did.
  /// </summary>
  [Test]
  public async Task TheQueryTheIndexedClaimRuns_Is1231sStreamOrderQuery_TokenForTokenAsync() {
    // Both read as the provider gives them, with the schema and the constants substituted alike.
    var migrations = new PostgresMigrationProvider().GetMigrations();
    var earlier = _streamOrderQuery(
      migrations.Single(m => m.Name.StartsWith("1231_APerspectiveRowItsClaimerStillHoldsIsRetakenWithoutAnAttempt", StringComparison.Ordinal)).Sql);
    var latest = migrations.Last(m => _definesTheClaim().IsMatch(m.Sql));
    var now = _streamOrderQuery(latest.Sql);

    const string parkedForGood = " AND NOT ((earlier.status & 32768) <> 0 AND earlier.scheduled_for = 'infinity'::TIMESTAMPTZ)";
    await Assert.That(now.Split(parkedForGood).Length - 1).IsEqualTo(2).Because("precondition: 1712's test is in the window's probe and in the walk's");
    now = now.Replace(parkedForGood, "", StringComparison.Ordinal).Replace("c.c_perspective_name, ", "", StringComparison.Ordinal)
      .Replace("pe.perspective_name AS c_perspective_name, ", "", StringComparison.Ordinal);
    // The choice ends where the candidates are ranked for the cut.
    const string ranked = "candidate_order AS (";
    now = now[..now.IndexOf(ranked, StringComparison.Ordinal)];
    earlier = earlier[..earlier.IndexOf(ranked, StringComparison.Ordinal)];

    await Assert.That(now.Length).IsGreaterThan(1000).Because($"precondition: the query was found in {latest.Name}");
    await Assert.That(now).IsEqualTo(earlier).Because($"{latest.Name} chooses its rows as 1231 did when the indexes are valid");
  }

  /// <summary>
  /// #3155: measured, the indexed claim reads exactly what 1231's did: one claim under 1231's definition, one under 1430's
  /// and one under 1231's again, each on the same table state, and it raises no notice.
  /// </summary>
  /// <remarks>
  /// Each measured claim is rolled back, and its update is not a HOT update (the indexes cover the lease columns), so it
  /// leaves dead entries in the indexes the next claim walks. A plain <c>VACUUM</c> skips index vacuuming when that few
  /// pages hold dead rows, so the next measurement read them: 10 more probe entries each time, the primary key twice its
  /// first reading, and the window's index 80 or 90 by where the dead entries fell. The readings then drifted by the
  /// order they were taken in, and a band between the two 1231 readings failed whenever the drift did not rise steadily.
  /// The measurement vacuums with <c>INDEX_CLEANUP ON</c>, which removes those entries, so every claim reads the same
  /// state and the three readings are equal: the 1231 pair proves the measurement repeats, and 1430 is held to it exactly.
  /// </remarks>
  [Test]
  public async Task WithTheIndexesBuilt_TheClaimReadsWhat1231Read_AndRaisesNoNoticeAsync() {
    await using var s = await _scenarioAsync();
    await s.QueueAsync(s.Stream, [.. Enumerable.Range(1, 300).Select(v => (long)v)]);
    await s.ExecAsync(BACKGROUND_QUEUE);

    var before = await s.MeasureClaimAsync("1231_APerspectiveRowItsClaimerStillHoldsIsRetakenWithoutAnAttempt", maxRows: 10);
    var after = await s.MeasureClaimAsync("1430_APerspectiveClaimKeepsTheStreamOrderWithoutItsIndexes", maxRows: 10);
    var ordered = await s.MeasureClaimAsync("1712_APerspectiveClaimLocksItsRowsInOnePass", maxRows: 10);
    var beforeAgain = await s.MeasureClaimAsync("1231_APerspectiveRowItsClaimerStillHoldsIsRetakenWithoutAnAttempt", maxRows: 10);
    Console.WriteLine($"indexed claim under 1231: {before}\nindexed claim under 1430: {after}\nindexed claim under 1231 again: {beforeAgain}");

    await Assert.That(beforeAgain.ToString()).IsEqualTo(before.ToString())
      .Because($"a control: the same definition on the same state reads the same rows; 1231: {before}; 1231 again: {beforeAgain}");
    await Assert.That(after.ToString()).IsEqualTo(before.ToString())
      .Because($"1430 runs 1231's query, so it reads the same rows of each index; 1231: {before}; 1430: {after}");
    await Assert.That(ordered.ToString()).IsEqualTo(before.ToString())
      .Because($"1712 locks the rows it chose in order, each found by its key as before; 1231: {before}; 1712: {ordered}");
    await Assert.That(after.Total).IsGreaterThan(0).Because("a positive control: the measurement saw the claim");
    await Assert.That(s.Notices).DoesNotContain(PerspectiveClaimIndexNotices.UNINDEXED);
  }

  [System.Text.RegularExpressions.GeneratedRegex(@"CREATE\s+OR\s+REPLACE\s+FUNCTION\s+\S*claim_orphaned_perspective_events\s*\(")]
  private static partial System.Text.RegularExpressions.Regex _definesTheClaim();

  [System.Text.RegularExpressions.GeneratedRegex(@"--[^\n]*")]
  private static partial System.Text.RegularExpressions.Regex _lineComment();

  // The query a definition runs with its indexes valid, comments and whitespace aside: the branch under IF v_ordered when
  // the definition has one, else the one query after the notice (1430).
  private static string _streamOrderQuery(string sql) {
    const string branch = "  IF v_ordered THEN\n    RETURN QUERY";
    const string single = "  END IF;\n  RETURN QUERY";
    var branched = sql.IndexOf(branch, StringComparison.Ordinal);
    var (start, to) = branched >= 0 ? (branched + branch.Length, "  ELSE\n") : (sql.IndexOf(single, StringComparison.Ordinal) + single.Length, "END;\n$$ LANGUAGE plpgsql;");
    var end = sql.IndexOf(to, start, StringComparison.Ordinal);
    var body = _lineComment().Replace(sql[start..end], "");
    return string.Join(' ', body.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries));
  }

  /// <summary>
  /// #3155: without its indexes the claim reads the selected streams' depth, never another stream's backlog: a claim of the
  /// one stream reads the same rows whether 2,000 rows of other streams' work, none of them selectable, sit beside it.
  /// </summary>
  [Test]
  public async Task WithoutTheIndexes_TheClaimReadsTheSelectedStreams_NeverTheOthersBacklogAsync() {
    // The case the issue names: the framework's other indexes built, the stream-order pair lost (a build that failed after
    // the indexes they replace were dropped).
    await using var s = await _scenarioAsync();
    await s.ExecAsync("DROP INDEX idx_perspective_stream_probe; DROP INDEX idx_perspective_stream_order");
    await s.QueueAsync(s.Stream, [.. Enumerable.Range(1, 50).Select(v => (long)v)]);
    var alone = await s.MeasureClaimAsync(migration: null, maxRows: 10);
    // Other streams' work, leased elsewhere, so the window passes over none of it and no stream of it is selected.
    await s.ExecAsync("""
      INSERT INTO wh_perspective_events
        (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at, priority,
         stream_version, instance_id, lease_expiry)
      SELECT gen_random_uuid(), stream.id, 'claim_order_probe', gen_random_uuid(), 0, 1, 0, NOW(), 150, version,
             gen_random_uuid(), NOW() + INTERVAL '5 minutes'
      FROM (SELECT gen_random_uuid() AS id FROM generate_series(1, 200)) AS stream
      CROSS JOIN generate_series(1, 10) AS version
      """);
    var beside = await s.MeasureClaimAsync(migration: null, maxRows: 10);
    Console.WriteLine($"unindexed claim alone: {alone}\nunindexed claim beside 2,000 leased rows: {beside}");

    await Assert.That(beside.Total).IsLessThanOrEqualTo(alone.Total + 10)
      .Because($"the claim reads its selected stream, not the other streams' work: alone {alone}, beside {beside}");
  }

  [Test]
  public async Task ASecondClaimOnTheSameSession_DoesNotReadTheCatalogAgainAsync() {
    await using var s = await _scenarioAsync();
    await s.QueueAsync(s.Stream, 1, 2, 3);
    _ = await s.ClaimAsync(maxRows: 1);

    var plans = await s.ClaimPlansAsync(maxRows: 1);

    await Assert.That(plans.Where(p => p.Contains("pg_index", StringComparison.Ordinal)).ToList()).IsEmpty()
      .Because("once a session has seen both indexes valid it keeps that fact: a valid index stays valid until a "
        + "migration changes it, and the claim is a hot path that must not read the catalog on every call");
    await Assert.That(plans.Any(p => p.Contains("Update on wh_perspective_events", StringComparison.Ordinal))).IsTrue()
      .Because("precondition: the second claim ran");
  }

  [Test]
  public async Task AnIndexDroppedAfterTheSessionSawItValid_TheClaimKeepsItsOrder_AndDoesNotFail_LockInAsync() {
    await using var s = await _scenarioAsync();
    await s.QueueAsync(s.Stream, 1);
    _ = await s.ClaimAsync(maxRows: 1);
    await s.ExecAsync("DROP INDEX idx_perspective_stream_probe");
    var other = (Guid)TrackedGuid.New();
    var rows = await s.QueueAsync(other, 1, 2, 3);

    var claimed = await s.ClaimAsync(maxRows: 1);

    await Assert.That(claimed).IsEquivalentTo([rows[1]])
      .Because("#3155: without its probe index the claim still takes the stream in its version order, and does not fail "
        + "on an index that is not there");
  }

  [Test]
  public async Task AnIndexRebuiltUnderItsName_IsCheckedAgain_AndUsedOnceValid_LockInAsync() {
    await using var s = await _scenarioAsync();
    await s.QueueAsync(s.Stream, 1);
    _ = await s.ClaimAsync(maxRows: 1);
    await s.ExecAsync("DROP INDEX idx_perspective_stream_probe");
    await using (var build = new NpgsqlConnection(ConnectionString)) {
      await build.OpenAsync();
      await ConcurrentIndexBuild.EnsureAsync(build, "public",
        ConcurrentIndexBuild.FrameworkIndexes.Single(i => i.Name == "idx_perspective_stream_probe"), 120);
    }
    var other = (Guid)TrackedGuid.New();
    var rows = await s.QueueAsync(other, 1, 2, 3);

    var plans = await s.ClaimPlansAsync(maxRows: 1);
    var claimed = await s.ClaimAsync(maxRows: 1);

    await Assert.That(plans.Any(p => p.Contains("pg_index", StringComparison.Ordinal))).IsTrue()
      .Because("the rebuilt index is another index under the same name, so the session checks it before trusting it");
    await Assert.That(claimed).IsEquivalentTo([rows[1]]).Because("once it is valid the claim takes the stream in version order");
  }

  [Test]
  public async Task AnIndexPresentButNotYetValid_KeepsTheOrder_AndIsNotRemembered_LockInAsync() {
    await using var s = await _scenarioAsync();
    // A concurrent build in progress (or interrupted) leaves the index in the catalog but not valid.
    await s.ExecAsync("""
      UPDATE pg_index SET indisvalid = FALSE WHERE indexrelid = 'idx_perspective_stream_probe'::regclass
      """);
    var rows = await s.QueueAsync(s.Stream, 1, 2, 3);

    var claimed = await s.ClaimAsync(maxRows: 1);

    await Assert.That(claimed).IsEquivalentTo([rows[1]])
      .Because("#3155: an index not yet valid serves no read, and the claim takes the stream in its order all the same");
    await Assert.That(await s.ScalarAsync<string?>("SELECT current_setting('whizbang.claim_stream_order_ready', TRUE)") ?? "")
      .IsEqualTo("").Because("a pair not yet valid is not remembered, so the session sees the build finish");

    await s.ExecAsync("""
      UPDATE pg_index SET indisvalid = TRUE WHERE indexrelid = 'idx_perspective_stream_probe'::regclass
      """);
    // The first stream is done, so the next claim can only take the second one.
    await s.ExecAsync("UPDATE wh_perspective_events SET processed_at = NOW() WHERE stream_id = @s", ("s", s.Stream));
    var other = (Guid)TrackedGuid.New();
    var later = await s.QueueAsync(other, 1, 2, 3);

    await Assert.That(await s.ClaimAsync(maxRows: 1)).IsEquivalentTo([later[1]])
      .Because("once valid, the next call on the same session takes the stream in version order");
  }

  private ServiceProvider _services() {
    var services = new ServiceCollection();
    services.AddScoped(_ => CreateDbContext());
    return services.BuildServiceProvider();
  }

  // ===== Helpers =====

  /// <summary>A scenario on the queue as a running service has it: the indexes built after the migrations are built.</summary>
  private async Task<Scenario> _scenarioAsync(bool indexesBuilt = true) {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    if (indexesBuilt) {
      await using var scope = _services().CreateAsyncScope();
      await new FrameworkIndexBuildMaintenanceStep(typeof(WorkCoordinationDbContext)).RunAsync(scope.ServiceProvider, CancellationToken.None);
    }
    return new Scenario(conn);
  }

  private sealed class Scenario : IAsyncDisposable {
    private readonly NpgsqlConnection conn;

    public Scenario(NpgsqlConnection connection) {
      conn = connection;
      conn.Notice += (_, e) => Notices.Add(e.Notice.MessageText);
    }

    public ValueTask DisposeAsync() => conn.DisposeAsync();

    /// <summary>Every notice the scenario's connection received.</summary>
    public List<string> Notices { get; } = [];

    /// <summary>
    /// The rows one claim reads (rolled back, after a vacuum), with <paramref name="migration"/>'s definition installed
    /// first when one is named.
    /// </summary>
    public async Task<RowsReadResult> MeasureClaimAsync(string? migration, int maxRows) {
      if (migration is not null) {
        var stream = typeof(PostgresMigrationProvider).Assembly.GetManifestResourceStream(
          $"Whizbang.Data.Postgres.Migrations.{migration}.sql") ?? throw new InvalidOperationException($"{migration} is not embedded");
        using var reader = new StreamReader(stream);
        await ExecAsync(MigrationConstants.Apply((await reader.ReadToEndAsync()).Replace("__SCHEMA__", "public", StringComparison.Ordinal)));
      }
      // The whole schema: a measured claim is rolled back, and the rows its writes left dead in any table (the ledger too)
      // would be read again by the next measurement (RowsRead). INDEX_CLEANUP ON, because by default a vacuum skips the
      // indexes when few pages hold dead rows, as after one claim, and leaves the claim's dead index entries to be read.
      await ExecAsync("VACUUM (ANALYZE, INDEX_CLEANUP ON)");
      return await RowsRead.MeasureAsync(conn, () => ClaimAsync(maxRows), commit: false, CancellationToken.None);
    }

    private readonly string _prefix = ((Guid)TrackedGuid.New()).ToString("D")[..19];
    private int _next = 500;
    public Guid Stream { get; } = (Guid)TrackedGuid.New();
    public Guid Instance { get; } = (Guid)TrackedGuid.New();

    /// <summary>A version 7 id of the scenario's millisecond, ordered by its last digits.</summary>
    private Guid _id(int tail) => Guid.Parse($"{_prefix}8000-{tail:D12}");

    /// <summary>
    /// Queues one work row per version on <paramref name="stream"/>, unleased, with ids that sort against the versions;
    /// returns each version's work id.
    /// </summary>
    public async Task<Dictionary<long, Guid>> QueueAsync(Guid stream, params long[] versions) {
      var rows = new Dictionary<long, Guid>();
      _next -= versions.Length + 1;
      foreach (var version in versions) {
        rows[version] = await _queueAsync(stream, _id(_next + versions.Length - (int)version + 1), version);
      }
      return rows;
    }

    /// <summary>Queues one row without a version, as an older instance queues it.</summary>
    public Task<Guid> QueueUnversionedAsync(Guid stream, int tail) => _queueAsync(stream, _id(tail), null);

    /// <summary>Queues one row at <paramref name="version"/> with the id the tail gives it.</summary>
    public Task<Guid> QueueWithIdAsync(Guid stream, int tail, long version) => _queueAsync(stream, _id(tail), version);

    private async Task<Guid> _queueAsync(Guid stream, Guid eventId, long? version) {
      var work = (Guid)TrackedGuid.New();
      await ExecAsync("""
        INSERT INTO wh_perspective_events
          (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at, priority, stream_version)
        VALUES (@w, @s, @p, @e, compute_partition(@s, 10000), 1, 0, NOW() - INTERVAL '1 minute', 150, @v)
        """, ("w", work), ("s", stream), ("p", PERSPECTIVE), ("e", eventId),
        ("v", version is { } v ? v : DBNull.Value));
      return work;
    }

    public Task LeaseElsewhereAsync(Guid work) => ExecAsync(
      "UPDATE wh_perspective_events SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE event_work_id = @w",
      ("i", (Guid)TrackedGuid.New()), ("w", work));

    public async Task<List<Guid>> ClaimAsync(int maxRows) {
      var claimed = new List<Guid>();
      await using var cmd = new NpgsqlCommand(
        "SELECT event_work_id FROM claim_orphaned_perspective_events(@i, NOW() + INTERVAL '5 minutes', NOW(), 10, 0, 1, @r, FALSE, NULL)", conn);
      cmd.Parameters.AddWithValue("i", Instance);
      cmd.Parameters.AddWithValue("r", maxRows);
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) {
        claimed.Add(r.GetGuid(0));
      }
      return claimed;
    }

    /// <summary>The plans of every statement one claim runs, as auto_explain logs them, with the claim rolled back.</summary>
    public async Task<List<string>> ClaimPlansAsync(int maxRows) {
      var plans = new List<string>();
      void Capture(object? _, NpgsqlNoticeEventArgs e) => plans.Add(e.Notice.MessageText);
      await using var transaction = await conn.BeginTransactionAsync();
      await ExecAsync("LOAD 'auto_explain'; SET LOCAL auto_explain.log_min_duration = 0; SET LOCAL auto_explain.log_nested_statements = on; "
        + "SET LOCAL auto_explain.log_analyze = on; SET LOCAL auto_explain.log_timing = off; SET LOCAL client_min_messages = log");
      conn.Notice += Capture;
      try {
        await ClaimAsync(maxRows);
      } finally {
        conn.Notice -= Capture;
        await transaction.RollbackAsync();
      }
      return plans;
    }

    public async Task<T?> ScalarAsync<T>(string sql) {
      await using var cmd = new NpgsqlCommand(sql, conn);
      var value = await cmd.ExecuteScalarAsync();
      return value is DBNull or null ? default : (T)value;
    }

    public async Task ExecAsync(string sql, params (string Name, object Value)[] args) {
      await using var cmd = new NpgsqlCommand(sql, conn);
      foreach (var (name, value) in args) {
        if (value is DBNull) {
          cmd.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Bigint) { Value = DBNull.Value });
        } else {
          cmd.Parameters.AddWithValue(name, value);
        }
      }
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) { /* drain */ }
    }
  }
}
