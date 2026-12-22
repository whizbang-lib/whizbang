// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3184: the public API over a store's legacy composite children (<see cref="ILegacyCompositeChildren"/>), on a real
/// store. The identification maps each state per origin, tenant and type under the configured bounds, and ignores a state
/// a newer release names. The cleanup is report-only by default; asked to apply, it queues an integrity exclusion of the
/// eligible duplicates that the maintenance step applies in bounded batches with its audit log, and the exclusion is
/// reversed through its request id.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresLegacyCompositeChildren.cs</code-under-test>
/// <docs>resilience/legacy-composite-children</docs>
[Category("Integration")]
[Category("Shard2")]
public partial class LegacyCompositeChildrenApiTests : EFCoreTestBase {
  private const string TYPE = "Contracts.StepRecorded, Contracts";
  private const string OLDER_RENDERING = "Contracts.StepRecorded, Contracts, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
  private const string TENANT = "tenant-a";
  private const string BODY = """{"step": 1}""";
  private const string OPERATOR = "operator-a";
  private const string THIS_SERVICE = "receiver-svc";
  private const string MARKED = "marked";

  private static readonly DateTimeOffset _boundary = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
  private static readonly DateTimeOffset _legacyAt = new(2026, 1, 15, 9, 0, 0, TimeSpan.Zero);
  private static readonly DateTimeOffset _currentAt = new(2026, 9, 1, 9, 0, 0, TimeSpan.Zero);
  private static readonly DateTimeOffset _now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

  // ── identify ──

  [Test]
  public async Task Identify_MapsEachState_PerOriginTenantAndType_UnderTheConfiguredBoundsAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var placed = await _placedAsync(conn, origin);
    var excluded = await _legacyAsync(conn, origin, 0);
    await _executeAsync(conn, "SELECT count(*) FROM wh_integrity_exclude($1, 'by rule', 'integrity (by rule)', NULL, $2, $3)",
      new[] { excluded.Id }, THIS_SERVICE, _now);
    var eligible = await _eligibleAsync(conn, origin, 1);
    var waitingA = await _legacyAsync(conn, origin, 2);
    var waitingB = await _legacyAsync(conn, origin, 3);
    var options = new StreamIntegrityOptions { LegacyCompositeChildren = { MaxRowsRead = 100, SampleSize = 1 } };

    var report = await _children(options).IdentifyAsync();

    await Assert.That(report.Truncated).IsFalse();
    await Assert.That(report.Counts.Select(c => $"{c.OriginServiceId}|{c.TenantScope}|{c.EventType}|{c.State}|{c.Count}|{c.SampleEventIds.Count}").ToList())
      .IsEquivalentTo([
        $"{origin}|{TENANT}|{TYPE}|{LegacyCompositeChildState.Placed}|1|1",
        $"{origin}|{TENANT}|{TYPE}|{LegacyCompositeChildState.Excluded}|1|1",
        $"{origin}|{TENANT}|{TYPE}|{LegacyCompositeChildState.EligibleDuplicate}|1|1",
        $"{origin}|{TENANT}|{TYPE}|{LegacyCompositeChildState.Waiting}|2|1",
      ]).Because("each state is mapped, and the configured sample size bounds the ids named");
    await Assert.That(report.Counts.Single(c => c.State == LegacyCompositeChildState.Placed).SampleEventIds).IsEquivalentTo([placed]);
    await Assert.That(report.Counts.Single(c => c.State == LegacyCompositeChildState.EligibleDuplicate).SampleEventIds)
      .IsEquivalentTo([eligible]);
    Guid[] waiting = [waitingA.Id, waitingB.Id];
    await Assert.That(waiting)
      .Contains(report.Counts.Single(c => c.State == LegacyCompositeChildState.Waiting).SampleEventIds[0]);
    await Assert.That((await _children(options).IdentifyAsync(TrackedGuid.New().Value)).Counts).IsEmpty()
      .Because("one origin is asked for alone");
  }

  [Test]
  public async Task Identify_AReadThatStoppedAtItsBoundWithNothingClassified_SaysSo_AndNamesNoGroupAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _boundaryAsync(conn);
    for (var k = 0; k < 2; k++) {
      _ = await _storeAsync(conn, Guid.CreateVersion7(_currentAt.AddMinutes(k)), origin, TrackedGuid.New().Value, null);
    }
    var options = new StreamIntegrityOptions { LegacyCompositeChildren = { MaxRowsRead = 1 } };

    var report = await _children(options).IdentifyAsync(origin);

    await Assert.That(report.Counts).IsEmpty();
    await Assert.That(report.Truncated).IsTrue().Because("an empty answer from a read that stopped at its bound is not complete");
    await Assert.That(report.TruncatedOrigins).IsEquivalentTo([origin]).Because("#3267: the origin whose own read stopped is named");
  }

  /// <summary>
  /// #3267: the row an earlier definition writes to say only that a read stopped names no origin; the report still says it
  /// stopped, and names no origin for it.
  /// </summary>
  [Test]
  public async Task Identify_AnEarlierDefinitionsTruncatedRowWithNoOrigin_StillSaysTheReadStoppedAsync() {
    await using var conn = await _openAsync();
    await _executeAsync(conn, """
      SELECT drop_all_overloads('wh_legacy_composite_children');
      CREATE OR REPLACE FUNCTION wh_legacy_composite_children(p_origin UUID DEFAULT NULL, p_max_rows INTEGER DEFAULT 10000,
                                                              p_sample INTEGER DEFAULT 5, p_unknown_recheck INTERVAL DEFAULT NULL,
                                                              p_unknown_bound INTEGER DEFAULT NULL,
                                                              p_backoff_factor DOUBLE PRECISION DEFAULT NULL)
      RETURNS TABLE(origin_service_id UUID, tenant_scope TEXT, event_type TEXT, state TEXT, event_count BIGINT,
                    sample_event_ids UUID[], truncated BOOLEAN, next_ask_at TIMESTAMPTZ) AS $$
        VALUES (NULL::uuid, NULL::text, NULL::text, NULL::text, 0::bigint, ARRAY[]::uuid[], true, NULL::timestamptz)
      $$ LANGUAGE sql;
      """);

    var report = await _children(new StreamIntegrityOptions()).IdentifyAsync();

    await Assert.That((report.Truncated, report.TruncatedOrigins.Count, report.Counts.Count)).IsEqualTo((true, 0, 0));
  }

  [Test]
  public async Task Identify_AStateANewerReleaseNames_IsIgnoredByThisOneAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    // A newer release's function, as a rolling deploy can leave in place: it names a state this release does not know.
    await _executeAsync(conn, $$"""
      SELECT drop_all_overloads('wh_legacy_composite_children');
      CREATE OR REPLACE FUNCTION wh_legacy_composite_children(p_origin UUID DEFAULT NULL, p_max_rows INTEGER DEFAULT 10000,
                                                              p_sample INTEGER DEFAULT 5, p_unknown_recheck INTERVAL DEFAULT NULL,
                                                              p_unknown_bound INTEGER DEFAULT NULL,
                                                              p_backoff_factor DOUBLE PRECISION DEFAULT NULL)
      RETURNS TABLE(origin_service_id UUID, tenant_scope TEXT, event_type TEXT, state TEXT, event_count BIGINT,
                    sample_event_ids UUID[], truncated BOOLEAN, next_ask_at TIMESTAMPTZ) AS $$
        VALUES ('{{origin}}'::uuid, '', 'T', 'a_later_state', 4::bigint, ARRAY[]::uuid[], false, NULL::timestamptz),
               ('{{origin}}'::uuid, '', 'T', 'waiting', 2::bigint, ARRAY[]::uuid[], false, NULL::timestamptz)
      $$ LANGUAGE sql;
      """);

    var report = await _children(new StreamIntegrityOptions()).IdentifyAsync();

    await Assert.That(report.Counts.Select(c => $"{c.State}|{c.Count}").ToList()).IsEquivalentTo([$"{LegacyCompositeChildState.Waiting}|2"])
      .Because("a release reads the states it knows and leaves any newer one out, rather than failing the read");
  }

  /// <summary>
  /// #3244: a child escalated to an operator is reported awaiting one, not waiting; a waiting group says when the origin is
  /// next asked about one of its children, by the fill's own recheck interval, bound and backoff factor.
  /// </summary>
  [Test]
  public async Task Identify_MapsAwaitingOperator_AndSaysWhenAWaitingGroupIsAskedAgain_UnderTheFillsBackoffAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var escalated = await _legacyAsync(conn, origin, 0);
    var waiting = await _legacyAsync(conn, origin, 1);
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at)
      VALUES ($1, $3, $4, 5, $4), ($2, $3, $4, 5, NULL)
      """, escalated.Id, waiting.Id, origin, _now);
    var options = new StreamIntegrityOptions {
      OriginPositionFill = { UnknownRecheckAfter = TimeSpan.FromHours(6), UnknownAnswersBeforeResolution = 4, UnknownRecheckBackoffFactor = 3.0 },
    };

    var report = await _children(options).IdentifyAsync(origin);

    await Assert.That(report.Counts.Select(c => $"{c.State}|{c.Count}|{c.SampleEventIds.Single()}|{c.NextAskAt?.ToUniversalTime():O}").ToList())
      .IsEquivalentTo([
        $"{LegacyCompositeChildState.AwaitingOperator}|1|{escalated.Id}|",
        $"{LegacyCompositeChildState.Waiting}|1|{waiting.Id}|{_now.AddHours(6 * 9):O}",
      ]).Because("five answers against a bound of four back off by 3^2: nine recheck intervals of six hours");
    await Assert.That(PostgresLegacyCompositeChildren.TryParseState("awaiting_operator", out var state)).IsTrue();
    await Assert.That(state).IsEqualTo(LegacyCompositeChildState.AwaitingOperator);
  }

  /// <summary>
  /// #3267: an event held under an id older than the boundary with no composite structure (nothing else under its prefix, a
  /// first hop naming no composite) is no legacy child; once its origin answered it unknown it is reported in a state of its
  /// own, never as a child awaiting an operator.
  /// </summary>
  [Test]
  public async Task Identify_MapsAnEventTheOriginAnsweredUnknownThatIsNoChild_ToItsOwnStateAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _boundaryAsync(conn);
    var lone = await _storeAsync(conn, Guid.CreateVersion7(_legacyAt.AddMinutes(1)), origin, TrackedGuid.New().Value, null);
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at) VALUES ($1, $2, $3, 3, $3)
      """, lone, origin, _now);

    var report = await _children(new StreamIntegrityOptions()).IdentifyAsync(origin);
    var parsed = PostgresLegacyCompositeChildren.TryParseState("unknown_to_origin", out var state);

    await Assert.That(report.Counts.Select(c => $"{c.State}|{c.Count}|{c.SampleEventIds.Single()}").ToList())
      .IsEquivalentTo([$"UnknownToOrigin|1|{lone}"]).Because("held, answered unknown, and no composite's child");
    await Assert.That((parsed, state.ToString())).IsEqualTo((true, "UnknownToOrigin"));
  }

  [Test]
  public async Task Identify_ReachesItsFunctionThroughTheSearchPath_WhenNoSchemaIsNamedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    _ = await _legacyAsync(conn, origin, 0);
    var searchPath = new PostgresArchiveConnection(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, null);
    var options = new StreamIntegrityOptions();

    var report = await new PostgresLegacyCompositeChildren(searchPath, _exclusions(options), options, new ListLogger()).IdentifyAsync(origin);

    await Assert.That(report.CountOf(LegacyCompositeChildState.Waiting)).IsEqualTo(1L);
  }

  // ── clear ──

  [Test]
  public async Task Clear_ByDefault_ReportsTheEligibleDuplicates_AndChangesNothingAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    List<Guid> eligible = [];
    for (var k = 0; k < 3; k++) {
      eligible.Add(await _eligibleAsync(conn, origin, k));
    }
    _ = await _legacyAsync(conn, origin, 5);

    var result = await _children(new StreamIntegrityOptions()).ClearDuplicatesAsync(
      new LegacyDuplicateCleanupRequest { RequestedBy = OPERATOR });

    await Assert.That(result.Applied).IsFalse();
    await Assert.That(result.RequestId).IsNull();
    await Assert.That(result.Capped).IsFalse();
    await Assert.That(result.Outcomes).IsEquivalentTo([new IntegrityExclusionOutcome(origin, MARKED, 3)])
      .Because("a report counts the eligible duplicates only, never the child still waiting");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_integrity_exclusions")).IsEqualTo(0L);
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_integrity_exclusion_requests")).IsEqualTo(0L)
      .Because("report-only is the default: nothing is excluded and nothing is queued");
  }

  [Test]
  public async Task Clear_WhenApplied_QueuesAnExclusion_ThatTheStepAppliesInBoundedBatches_WithItsAuditLogAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    List<Guid> eligible = [];
    for (var k = 0; k < 5; k++) {
      eligible.Add(await _eligibleAsync(conn, origin, k));
    }
    var waiting = await _legacyAsync(conn, origin, 6);
    var options = new StreamIntegrityOptions { Exclusions = { BatchSize = 2 } };
    var logger = new ListLogger();

    var result = await _children(options, logger).ClearDuplicatesAsync(new LegacyDuplicateCleanupRequest {
      RequestedBy = OPERATOR,
      OriginServiceId = origin,
      Apply = true,
    });
    await using var services = _services(options);
    var cycle = await new IntegrityExclusionStep(new ListLogger()).ApplyAsync(services, CancellationToken.None);
    var report = await _children(options).IdentifyAsync(origin);

    await Assert.That(result.Applied).IsTrue();
    await Assert.That(result.RequestId.HasValue).IsTrue();
    await Assert.That(cycle.Batches).IsEqualTo(3).Because("five duplicates at a batch size of two are three bounded batches");
    await Assert.That(cycle.Applied).IsEqualTo(5);
    await Assert.That(await _countAsync(conn,
        "SELECT count(*) FROM wh_integrity_exclusions WHERE selection_id = $1 AND marked_by = $2 AND reason = $3",
        result.RequestId!.Value, OPERATOR, LegacyDuplicateCleanupRequest.DEFAULT_REASON))
      .IsEqualTo(5L).Because("each exclusion records who asked, why, and the request that made it");
    await Assert.That(await _countAsync(conn,
        "SELECT COALESCE(sum(event_count), 0)::bigint FROM wh_integrity_exclusion_log WHERE selection_id = $1 AND action = 'exclude'",
        result.RequestId!.Value)).IsEqualTo(5L).Because("the audit log records every batch");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_integrity_exclusions WHERE event_id = $1", waiting.Id))
      .IsEqualTo(0L).Because("a child still waiting is never excluded by the cleanup");
    await Assert.That(report.CountOf(LegacyCompositeChildState.Excluded)).IsEqualTo(5L);
    await Assert.That(report.CountOf(LegacyCompositeChildState.EligibleDuplicate)).IsEqualTo(0L);
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains(result.RequestId!.Value.ToString(), StringComparison.Ordinal)))
      .IsTrue().Because("applying the cleanup is an operator's act on integrity, logged at Warning with its request");
  }

  [Test]
  public async Task Clear_AnAppliedExclusion_IsReversedByItsRequest_AndTheDuplicatesAreEligibleAgainAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    for (var k = 0; k < 2; k++) {
      _ = await _eligibleAsync(conn, origin, k);
    }
    var options = new StreamIntegrityOptions();
    var applied = await _children(options).ClearDuplicatesAsync(new LegacyDuplicateCleanupRequest { RequestedBy = OPERATOR, Apply = true });
    await using var services = _services(options);
    _ = await new IntegrityExclusionStep(new ListLogger()).ApplyAsync(services, CancellationToken.None);

    var reversal = await _exclusions(options).UnexcludeAsync(new IntegrityUnexclusionRequest {
      Reason = "reverse the cleanup",
      RequestedBy = OPERATOR,
      RequestId = applied.RequestId,
    });
    _ = await new IntegrityExclusionStep(new ListLogger()).ApplyAsync(services, CancellationToken.None);
    var report = await _children(options).IdentifyAsync(origin);

    await Assert.That(reversal.Queued).IsTrue();
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_integrity_exclusions")).IsEqualTo(0L);
    await Assert.That(report.CountOf(LegacyCompositeChildState.EligibleDuplicate)).IsEqualTo(2L)
      .Because("the existing reversal undoes the cleanup exactly, and the duplicates are eligible again");
  }

  [Test]
  public async Task Clear_ValidatesTheRequestAsync() {
    await using var conn = await _openAsync();
    var local = await _scalarAsync(conn, "SELECT service_id FROM wh_service_config LIMIT 1");
    var children = _children(new StreamIntegrityOptions());

    await Assert.That(async () => await children.ClearDuplicatesAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await children.ClearDuplicatesAsync(new LegacyDuplicateCleanupRequest { RequestedBy = " " }))
      .Throws<ArgumentException>().Because("the exclusion records who asked");
    await Assert.That(async () => await children.ClearDuplicatesAsync(new LegacyDuplicateCleanupRequest { RequestedBy = OPERATOR, Reason = "" }))
      .Throws<ArgumentException>().Because("the exclusion records why");
    await Assert.That(async () => await children.ClearDuplicatesAsync(
        new LegacyDuplicateCleanupRequest { RequestedBy = OPERATOR, OriginServiceId = local, Apply = true }))
      .Throws<ArgumentException>().Because("only received history is excluded, never this service's own");
  }

  // ── turn-key ──

  [Test]
  public async Task ThePostgresDriver_RegistersTheLegacyChildrenAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    services.AddSingleton(_connection());
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<ILegacyCompositeChildren>()).IsTypeOf<PostgresLegacyCompositeChildren>();
  }

  [Test]
  public async Task FromServices_ReadsTheHostsOptions_AndLogsToTheHostsLoggerAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    for (var k = 0; k < 3; k++) {
      _ = await _legacyAsync(conn, origin, k);
    }
    var logger = new ListLogger();
    await using var services = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton(Options.Create(new StreamIntegrityOptions { LegacyCompositeChildren = { MaxRowsRead = 2 } }))
      .AddSingleton<IIntegrityExclusions>(_exclusions(new StreamIntegrityOptions()))
      .AddSingleton<ILogger<PostgresLegacyCompositeChildren>>(new TypedLogger(logger))
      .BuildServiceProvider();
    var children = PostgresLegacyCompositeChildren.FromServices(services);

    var report = await children.IdentifyAsync(origin);
    _ = await children.ClearDuplicatesAsync(new LegacyDuplicateCleanupRequest { RequestedBy = OPERATOR });

    await Assert.That(report.Truncated).IsTrue().Because("the host's bound of two rows was read");
    await Assert.That(logger.Entries).IsNotEmpty().Because("the host's logger is used");
  }

  [Test]
  public async Task FromServices_WithNoOptionsOrLogger_UsesTheDefaultsAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    for (var k = 0; k < 3; k++) {
      _ = await _legacyAsync(conn, origin, k);
    }
    await using var services = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton<IIntegrityExclusions>(_exclusions(new StreamIntegrityOptions()))
      .BuildServiceProvider();
    var children = PostgresLegacyCompositeChildren.FromServices(services);

    var report = await children.IdentifyAsync(origin);
    var cleanup = await children.ClearDuplicatesAsync(new LegacyDuplicateCleanupRequest { RequestedBy = OPERATOR });

    await Assert.That(report.CountOf(LegacyCompositeChildState.Waiting)).IsEqualTo(3L);
    await Assert.That(report.Truncated).IsFalse();
    await Assert.That(cleanup.Outcomes).IsEmpty();
  }

  [Test]
  public async Task Constructor_RejectsMissingDependenciesAsync() {
    var options = new StreamIntegrityOptions();
    var exclusions = _exclusions(options);

    await Assert.That(() => new PostgresLegacyCompositeChildren(null!, exclusions, options, new ListLogger())).Throws<ArgumentNullException>();
    await Assert.That(() => new PostgresLegacyCompositeChildren(_connection(), null!, options, new ListLogger())).Throws<ArgumentNullException>();
    await Assert.That(() => new PostgresLegacyCompositeChildren(_connection(), exclusions, null!, new ListLogger())).Throws<ArgumentNullException>();
    await Assert.That(() => new PostgresLegacyCompositeChildren(_connection(), exclusions, options, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => PostgresLegacyCompositeChildren.FromServices(null!)).Throws<ArgumentNullException>();
  }

  // ── fixture ──

  private PostgresLegacyCompositeChildren _children(StreamIntegrityOptions options, ILogger? logger = null) =>
    new(_connection(), _exclusions(options), options, logger ?? new ListLogger());

  private PostgresIntegrityExclusions _exclusions(StreamIntegrityOptions options) =>
    new(_connection(), options, new FakeTimeProvider(_now), THIS_SERVICE, new ListLogger());

  private ServiceProvider _services(StreamIntegrityOptions options) =>
    new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton(Options.Create(options))
      .AddSingleton<TimeProvider>(new FakeTimeProvider(_now))
      .AddSingleton<IServiceInstanceProvider>(new IntegrityWireInstance(THIS_SERVICE))
      .BuildServiceProvider();

  private static async Task<Guid> _eligibleAsync(NpgsqlConnection conn, Guid origin, int ordinal) {
    var child = await _legacyAsync(conn, origin, ordinal);
    _ = await _storeAsync(conn, Guid.CreateVersion7(_currentAt.AddSeconds(ordinal)), origin, child.Stream, 4_200 + ordinal, version: 2);
    return child.Id;
  }

  private static async Task<(Guid Id, Guid Stream)> _legacyAsync(NpgsqlConnection conn, Guid origin, int ordinal) {
    await _boundaryAsync(conn);
    var composite = Guid.CreateVersion7(_legacyAt.AddSeconds(ordinal));
    var id = EraFixtures.LegacyChildId(composite, ordinal, OLDER_RENDERING);
    var stream = TrackedGuid.New().Value;
    _ = await _storeAsync(conn, id, origin, stream, null, metadata: LegacyCompositeChildSqlTests.LineageHop(composite));
    return (id, stream);
  }

  private static async Task<Guid> _placedAsync(NpgsqlConnection conn, Guid origin) {
    await _boundaryAsync(conn);
    var composite = Guid.CreateVersion7(_legacyAt.AddHours(1));
    var id = EraFixtures.LegacyChildId(composite, 0, OLDER_RENDERING);
    _ = await _storeAsync(conn, id, origin, TrackedGuid.New().Value, 900);
    await _executeAsync(conn, """
      INSERT INTO wh_placed_child_origin_ids (event_id, origin_service_id, origin_event_id, origin_commit_sequence, recorded_at)
      VALUES ($1, $2, $3, 900, $4)
      """, id, origin, CompositeChildIdentity.ForChild(composite, 0, TYPE), _now);
    return id;
  }

  // Every row is a composite child, stamped EventFlags.NoRebroadcast as composite fan-out stamps each child (#3244).
  private static async Task<Guid> _storeAsync(NpgsqlConnection conn, Guid id, Guid origin, Guid stream, long? originSequence,
      int version = 1, string metadata = "{}") {
    await _executeAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope,
                                  commit_sequence, created_at, origin_service_id, origin_commit_sequence, flags)
      VALUES ($1, $2, $2, 'TestAggregate', $3, $4, $5::jsonb, nextval('wh_commit_seq'), $6, $7, $8, 4)
      """, id, stream, version, TYPE, $$"""{"t": "{{TENANT}}"}""", _legacyAt, origin,
      new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)originSequence ?? DBNull.Value });
    await _executeAsync(conn, "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES ($1, $2::jsonb, $3::jsonb)", id, BODY,
      metadata);
    return id;
  }

  private static Task _boundaryAsync(NpgsqlConnection conn) =>
    _executeAsync(conn, "UPDATE wh_legacy_child_id_boundary SET written_before = $1", _boundary);

  private PostgresArchiveConnection _connection() =>
    new(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public");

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

  private static async Task<long> _countAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = _command(conn, sql, args);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<Guid> _scalarAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = _command(conn, sql, []);
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }

  private sealed class ListLogger : ILogger {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }

  private sealed class TypedLogger(ListLogger inner) : ILogger<PostgresLegacyCompositeChildren> {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      inner.Log(logLevel, eventId, state, exception, formatter);
  }
}
