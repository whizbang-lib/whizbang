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
/// maintenance cycle records the identification's own counts (never a second count) as two health facts per origin, the
/// eligible duplicates and the children waiting on the origin's answer, through the report's extension point
/// (<c>wh_integrity_health_facts</c>); so a pair with eligible duplicates is unhealthy for that reason until they are
/// cleared, and an origin the identification no longer names is recorded at zero once a read was complete.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/LegacyCompositeChildHealthStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1460_LegacyCompositeChildrenAreStatedInTheHealthReport.sql</code-under-test>
/// <docs>resilience/legacy-composite-children#in-the-integrity-health-report</docs>
public partial class LegacyCompositeChildrenApiTests {
  private const int HEALTH_MAX_ATTEMPTS = 6;

  [Test]
  public async Task HealthStep_RecordsEachOriginsEligibleDuplicatesAndWaitingChildren_AndTheHealthReportStatesThemAsync() {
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
    await Assert.That(row.Waiting).IsEqualTo(1L).Because("and the children still waiting on the origin's answer");
    await Assert.That(row.Healthy).IsFalse();
    await Assert.That(row.Reason).IsEqualTo(IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES)
      .Because("the duplicates an operator can clear now are the first reason the pair is not healthy");
    await Assert.That(row.RecordedAt).IsEqualTo(_now).Because("the facts are recorded at the maintenance pass's start");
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
    await Assert.That((after.Eligible, after.Waiting)).IsEqualTo(((long?)0L, (long?)0L))
      .Because("cleared duplicates are excluded, so the next cycle records none eligible and none waiting");
    await Assert.That((after.Healthy, after.Reason)).IsEqualTo((true, (string?)null))
      .Because("a recorded zero says nothing needs attention, so the pair is healthy again");
  }

  [Test]
  public async Task HealthStep_AfterAReadThatStoppedAtItsBound_LeavesTheOriginsItDidNotReachAsTheyWereAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var unreached = TrackedGuid.New().Value;
    await _auditedAsync(conn, origin);
    await _auditedAsync(conn, unreached);
    _ = await _legacyAsync(conn, origin, 0);
    _ = await _legacyAsync(conn, origin, 1);
    await _executeAsync(conn, "SELECT wh_integrity_record_health_fact($1, $2, 3, $3)",
      unreached, IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES, _now.AddDays(-1));
    var options = new StreamIntegrityOptions { LegacyCompositeChildren = { MaxRowsRead = 1 } };
    var searchPath = new PostgresArchiveConnection(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, null);
    await using var services = _healthServices(options, searchPath);

    var report = await LegacyCompositeChildHealthStep.RecordAsync(services, _now, CancellationToken.None);
    var reached = await _healthRowAsync(conn, origin);
    var kept = await _healthRowAsync(conn, unreached);

    await Assert.That(report.Truncated).IsTrue().Because("one of the origin's two held children was read");
    await Assert.That((reached.Eligible, reached.Waiting, reached.Reason))
      .IsEqualTo(((long?)0L, (long?)1L, (string?)IntegrityHealthFacts.LEGACY_CHILD_WAITING))
      .Because("an origin the read reached is recorded at the read's count, a floor");
    await Assert.That((kept.Eligible, kept.Healthy)).IsEqualTo(((long?)3L, false))
      .Because("a read that stopped at its bound cannot say an origin it did not reach has none: a stale count beats a false zero");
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
             (r.facts ->> '{IntegrityHealthFacts.LEGACY_CHILD_WAITING}')::bigint,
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
