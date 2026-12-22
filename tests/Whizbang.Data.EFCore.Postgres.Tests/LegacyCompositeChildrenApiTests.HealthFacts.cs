// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3184 into #3164: the legacy composite children that need an operator are stated by the integrity health report. Each
/// maintenance cycle records the identification's own count (never a second count) of the eligible duplicates per origin,
/// the children an operator can clear now, as a health fact through the report's extension point
/// (<c>wh_integrity_health_facts</c>); so a pair with eligible duplicates is unhealthy for that reason until they are
/// cleared, and an origin the identification no longer names is recorded at zero once a read was complete. Children
/// waiting on the origin's answer are the normal state between its daily re-asks, with nothing for an operator to do, so
/// they are no health fact: they stay countable through the identification.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/LegacyCompositeChildHealthStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1460_LegacyCompositeChildrenAreStatedInTheHealthReport.sql</code-under-test>
/// <docs>resilience/legacy-composite-children#in-the-integrity-health-report</docs>
public partial class LegacyCompositeChildrenApiTests {
  private const int HEALTH_MAX_ATTEMPTS = 6;

  // The name a waiting count would carry, asserted absent: waiting children are never a health fact.
  private const string WAITING_FACT = "legacy_child_waiting";

  [Test]
  public async Task HealthStep_RecordsEachOriginsEligibleDuplicates_AndTheHealthReportStatesThemAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _auditedAsync(conn, origin);
    _ = await _eligibleAsync(conn, origin, 0);
    _ = await _eligibleAsync(conn, origin, 1);
    _ = await _legacyAsync(conn, origin, 2);
    var options = new StreamIntegrityOptions();
    await using var services = _healthServices(options, _connection());

    await new LegacyCompositeChildHealthStep().RunAsync(services, CancellationToken.None);
    var row = await _healthRowAsync(conn, origin);

    await Assert.That(row.Eligible).IsEqualTo(2L).Because("the report states the eligible duplicates the identification counted");
    await Assert.That(row.Waiting).IsNull()
      .Because("a child waiting on the origin's answer is the normal state between re-asks, never a health fact");
    await Assert.That(row.Healthy).IsFalse();
    await Assert.That(row.Reason).IsEqualTo(IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES)
      .Because("the duplicates an operator can clear now are the first reason the pair is not healthy");
    await Assert.That(row.RecordedAt).IsEqualTo(_now).Because("the facts are recorded at the maintenance pass's start");
  }

  [Test]
  public async Task HealthStep_AStoreWithOnlyWaitingChildren_ReportsTheirOriginHealthyAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _auditedAsync(conn, origin);
    _ = await _legacyAsync(conn, origin, 0);
    _ = await _legacyAsync(conn, origin, 1);
    var options = new StreamIntegrityOptions();
    await using var services = _healthServices(options, _connection());

    await new LegacyCompositeChildHealthStep().RunAsync(services, CancellationToken.None);
    var row = await _healthRowAsync(conn, origin);
    var identified = await _children(options).IdentifyAsync(origin);

    await Assert.That((row.Healthy, row.Reason, row.Eligible, row.Waiting)).IsEqualTo((true, (string?)null, (long?)0L, (long?)null))
      .Because("children waiting for the origin's daily re-ask need nothing from an operator, so the pair is not warned about for days");
    await Assert.That(identified.CountOf(LegacyCompositeChildState.Waiting)).IsEqualTo(2L)
      .Because("the waiting count stays available through the identification");
  }

  [Test]
  public async Task HealthStep_OnceTheDuplicatesAreCleared_RecordsZero_AndAnOriginNoLongerCounted_IsRecordedZeroAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var gone = TrackedGuid.New().Value;
    await _auditedAsync(conn, origin);
    await _auditedAsync(conn, gone);
    _ = await _eligibleAsync(conn, origin, 0);
    _ = await _eligibleAsync(conn, origin, 1);
    // An earlier cycle's count for an origin that holds no legacy children now.
    await _executeAsync(conn, "SELECT wh_integrity_record_health_fact($1, $2, 4, $3)",
      gone, IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES, _now.AddDays(-1));
    var options = new StreamIntegrityOptions();
    await using var services = _healthServices(options, _connection());
    var step = new LegacyCompositeChildHealthStep();

    await step.RunAsync(services, CancellationToken.None);
    var before = await _healthRowAsync(conn, origin);
    var goneRow = await _healthRowAsync(conn, gone);
    _ = await _children(options).ClearDuplicatesAsync(new LegacyDuplicateCleanupRequest { RequestedBy = OPERATOR, Apply = true });
    await using (var exclusionServices = _services(options)) {
      _ = await new IntegrityExclusionStep(new ListLogger()).ApplyAsync(exclusionServices, CancellationToken.None);
    }
    await step.RunAsync(services, CancellationToken.None);
    var after = await _healthRowAsync(conn, origin);

    await Assert.That((before.Eligible, before.Reason)).IsEqualTo(((long?)2L, (string?)IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES));
    await Assert.That((goneRow.Eligible, goneRow.Healthy)).IsEqualTo(((long?)0L, true))
      .Because("after a complete read, an origin the identification no longer names is recorded at zero, not left at its old count");
    await Assert.That(after.Eligible).IsEqualTo(0L)
      .Because("cleared duplicates are excluded, so the next cycle records none eligible");
    await Assert.That((after.Healthy, after.Reason)).IsEqualTo((true, (string?)null))
      .Because("a recorded zero says nothing needs attention, so the pair is healthy again");
  }

  /// <summary>
  /// A finder whose read stopped at its bound (<c>wh_integrity_replace_health_fact</c> with <c>p_complete</c> false) records the
  /// origins it counted and leaves every other origin's count as it was: a stale count beats a false zero. #3267: the legacy
  /// children's identification reads every origin to its own bound, so its read is always complete across origins; this is
  /// the extension point's own contract, for a finder that cannot say so.
  /// </summary>
  [Test]
  public async Task HealthStep_AfterAReadThatStoppedAtItsBound_LeavesTheOriginsItDidNotReachAsTheyWereAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var unreached = TrackedGuid.New().Value;
    await _auditedAsync(conn, origin);
    await _auditedAsync(conn, unreached);
    await _executeAsync(conn, "SELECT wh_integrity_record_health_fact($1, $2, 3, $3)",
      unreached, IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES, _now.AddDays(-1));

    await _executeAsync(conn, "SELECT wh_integrity_replace_health_fact($1, $2, $3, false, $4)",
      IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES, new[] { origin }, _zero, _now);
    var reached = await _healthRowAsync(conn, origin);
    var kept = await _healthRowAsync(conn, unreached);

    await Assert.That((reached.Eligible, reached.Healthy)).IsEqualTo(((long?)0L, true))
      .Because("an origin the read reached is recorded at the read's count");
    await Assert.That((kept.Eligible, kept.Healthy)).IsEqualTo(((long?)3L, false))
      .Because("a read that stopped at its bound cannot say an origin it did not reach has none: a stale count beats a false zero");
  }

  /// <summary>
  /// #3267: each origin is read to its own bound, so a read that stopped at one origin's bound still reaches every other origin:
  /// one holding no legacy children any more is recorded at zero, and each origin's own truncation is stated for it.
  /// </summary>
  [Test]
  public async Task HealthStep_AReadThatStoppedAtOneOriginsBound_StillRecordsEveryOtherOriginAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var emptied = TrackedGuid.New().Value;
    await _auditedAsync(conn, origin);
    await _auditedAsync(conn, emptied);
    _ = await _legacyAsync(conn, origin, 0);
    _ = await _legacyAsync(conn, origin, 1);
    await _executeAsync(conn, "SELECT wh_integrity_record_health_fact($1, $2, 3, $3)",
      emptied, IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES, _now.AddDays(-1));
    var options = new StreamIntegrityOptions { LegacyCompositeChildren = { MaxRowsRead = 1 } };
    await using var services = _healthServices(options, _connection());

    _ = await LegacyCompositeChildHealthStep.RecordAsync(services, _now, CancellationToken.None);
    var emptiedRow = await _healthRowAsync(conn, emptied);

    await Assert.That((emptiedRow.Eligible, emptiedRow.Healthy)).IsEqualTo(((long?)0L, true))
      .Because("every origin is read to its own bound, so one with nothing left holds none: zero, not an earlier count");
    await Assert.That(await _factAsync(conn, origin, TRUNCATED_FACT)).IsEqualTo(1L)
      .Because("the origin whose read stopped at its bound says so for itself");
    await Assert.That(await _factAsync(conn, emptied, TRUNCATED_FACT) ?? 0L).IsEqualTo(0L)
      .Because("an origin holding nothing is read completely: no truncation is stated for it");
  }

  /// <summary>
  /// #3267: one origin's escalated children never hide another's. Two origins each holding more than the bound both state
  /// their children awaiting an operator, each as many as its own read reached.
  /// </summary>
  [Test]
  public async Task HealthStep_TwoOriginsEachPastTheBound_BothStateTheirChildrenAwaitingAnOperatorAsync() {
    await using var conn = await _openAsync();
    var first = new Guid("00000000-0000-7000-8000-000000000001");
    var second = new Guid("00000000-0000-7000-8000-000000000002");
    foreach (var (origin, from) in new[] { (first, 0), (second, 10) }) {
      await _auditedAsync(conn, origin);
      for (var k = 0; k < 3; k++) {
        var child = await _legacyAsync(conn, origin, from + k);
        await _executeAsync(conn, """
          INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at) VALUES ($1, $2, $3, 3, $3)
          """, child.Id, origin, _now);
      }
    }
    var options = new StreamIntegrityOptions { LegacyCompositeChildren = { MaxRowsRead = 2 } };
    await using var services = _healthServices(options, _connection());

    _ = await LegacyCompositeChildHealthStep.RecordAsync(services, _now, CancellationToken.None);

    await Assert.That(await _factAsync(conn, first, AWAITING_FACT)).IsEqualTo(2L);
    await Assert.That(await _factAsync(conn, second, AWAITING_FACT)).IsEqualTo(2L)
      .Because("the second origin's read has a bound of its own: the first origin's rows never use it up");
    await Assert.That((await _factAsync(conn, first, TRUNCATED_FACT), await _factAsync(conn, second, TRUNCATED_FACT)))
      .IsEqualTo(((long?)1L, (long?)1L)).Because("each origin says its own read stopped at its bound, so its count is a floor");
  }

  /// <summary>
  /// #3244: the report carries what an operator must act on, not only what a bounded SQL read shows: per origin the legacy
  /// children escalated to an operator (<c>legacy_child_awaiting_operator</c>), and whether the identification's read stopped
  /// at its bound (<c>legacy_child_report_truncated</c>), so its counts are floors; #3267: per origin, for each origin's own read.
  /// </summary>
  [Test]
  public async Task HealthStep_RecordsEachOriginsChildrenAwaitingAnOperator_AndWhetherTheReadStoppedAtItsBoundAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _auditedAsync(conn, origin);
    var escalated = await _legacyAsync(conn, origin, 0);
    _ = await _legacyAsync(conn, origin, 1);
    _ = await _legacyAsync(conn, origin, 2);
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at) VALUES ($1, $2, $3, 3, $3)
      """, escalated.Id, origin, _now);

    var complete = new StreamIntegrityOptions();
    await using (var services = _healthServices(complete, _connection())) {
      _ = await LegacyCompositeChildHealthStep.RecordAsync(services, _now, CancellationToken.None);
    }
    var awaiting = await _factAsync(conn, origin, AWAITING_FACT);
    var completeRead = await _factAsync(conn, origin, TRUNCATED_FACT);
    var bounded = new StreamIntegrityOptions { LegacyCompositeChildren = { MaxRowsRead = 1 } };
    await using (var services = _healthServices(bounded, _connection())) {
      _ = await LegacyCompositeChildHealthStep.RecordAsync(services, _now, CancellationToken.None);
    }
    var stoppedRead = await _factAsync(conn, origin, TRUNCATED_FACT);

    await Assert.That(awaiting).IsEqualTo(1L).Because("the escalated child awaits an operator; the other two wait on the origin");
    await Assert.That(completeRead).IsEqualTo(0L).Because("a complete read records that it was complete");
    await Assert.That(stoppedRead).IsEqualTo(1L)
      .Because("a read that stopped at its bound is stated, so its counts are not taken for the whole store");
  }

  private const string AWAITING_FACT = "legacy_child_awaiting_operator";
  private static readonly long[] _zero = [0L];
  private const string TRUNCATED_FACT = "legacy_child_report_truncated";

  private static async Task<long?> _factAsync(NpgsqlConnection conn, Guid origin, string fact) {
    await using var cmd = _command(conn, "SELECT value FROM wh_integrity_health_facts WHERE origin_service_id = $1 AND fact = $2",
      [origin, fact]);
    return await cmd.ExecuteScalarAsync() is long value ? value : null;
  }

  [Test]
  public async Task HealthStep_RejectsAMissingContextOrServicesAsync() {
    var step = new LegacyCompositeChildHealthStep();

    await Assert.That(step.Name).IsEqualTo("legacy-composite-child-health");
    await Assert.That(async () => await step.RunAsync((MaintenanceRunContext)null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await LegacyCompositeChildHealthStep.RecordAsync(null!, _now, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task ThePostgresDriver_RegistersTheHealthStep_AfterTheExclusionStepAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    _ = new Whizbang.Core.Perspectives.WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    var steps = scope.ServiceProvider.GetServices<IMaintenanceStep>().ToList();

    await Assert.That(steps.OfType<LegacyCompositeChildHealthStep>().Count()).IsEqualTo(1)
      .Because("turnkey: the health report states the legacy composite children with nothing configured");
    await Assert.That(steps.FindIndex(s => s is LegacyCompositeChildHealthStep))
      .IsGreaterThan(steps.FindIndex(s => s is IntegrityExclusionStep))
      .Because("a cleanup the exclusion step applies in a cycle is counted in the same cycle");
  }

  // ── fixture ──

  private sealed record HealthRow(bool Healthy, string? Reason, long? Eligible, long? Waiting, DateTimeOffset? RecordedAt);

  private ServiceProvider _healthServices(StreamIntegrityOptions options, PostgresArchiveConnection connection) =>
    new ServiceCollection()
      .AddSingleton(connection)
      .AddSingleton(Options.Create(options))
      .AddSingleton<TimeProvider>(new FakeTimeProvider(_now))
      .AddSingleton<ILegacyCompositeChildren>(new PostgresLegacyCompositeChildren(connection, _exclusions(options), options, new ListLogger()))
      .BuildServiceProvider();

  // An origin the audit compares: a seal and a request address (wh_integrity_health_findings reports only these).
  private static async Task _auditedAsync(NpgsqlConnection conn, Guid origin) {
    await _executeAsync(conn, "INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES ($1, 1, $2)",
      origin, _now);
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES ($1, 'origin-a', 'origin.requests', $2)
      """, origin, _now);
  }

  private static async Task<HealthRow> _healthRowAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = _command(conn, $"""
      SELECT r.healthy, r.reason, (r.facts ->> '{IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES}')::bigint,
             (r.facts ->> '{WAITING_FACT}')::bigint,
             (SELECT max(f.recorded_at) FROM wh_integrity_health_facts f WHERE f.origin_service_id = r.origin_service_id)
      FROM wh_integrity_health_report($2, 100) r
      WHERE r.origin_service_id = $1
      """, [origin, HEALTH_MAX_ATTEMPTS]);
    await using var reader = await cmd.ExecuteReaderAsync();
    _ = await reader.ReadAsync();
    return new HealthRow(reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetString(1),
      reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3),
      reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4));
  }
}
