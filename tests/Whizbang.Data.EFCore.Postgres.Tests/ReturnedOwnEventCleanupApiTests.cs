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
using Whizbang.Core.Routing;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3246: the operator's step for this service's own events stored as received from another service before the receive
/// boundary refused them (<see cref="IReturnedOwnEventCleanup"/>), on a real store. An origin held copies of its own events
/// in a consumer's lane: composite children under ids the consumer derived, and plain events under its own ids whose own
/// copies it had removed. The cleanup selects the received events of the stored types this service owns, never an event
/// of its own lane and never another service's; it is report-only by default, and applied it queues an integrity exclusion
/// that the maintenance step applies in bounded batches with its audit log.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresReturnedOwnEventCleanup.cs</code-under-test>
/// <docs>resilience/stream-integrity#an-event-this-service-wrote-comes-back</docs>
[Category("Integration")]
[Category("Shard2")]
public class ReturnedOwnEventCleanupApiTests : EFCoreTestBase {
  private const string OWNED_DOMAIN = "Origin.Contracts";
  private const string STEP_APPROVED = "Origin.Contracts.Steps.StepApproved, Origin.Contracts";
  private const string SESSION_ENDED = "Origin.Contracts.Sessions.SessionEnded, Origin.Contracts";
  private const string NOTE_ADDED = "Consumer.Contracts.NoteAdded, Consumer.Contracts";
  private const string OPERATOR = "operator-a";
  private const string THIS_SERVICE = "origin-svc";
  private const string MARKED = "marked";
  private const string EPHEMERAL = "ephemeral";
  private const int FLAG_EPHEMERAL = 8;

  private static readonly DateTimeOffset _storedAt = new(2026, 6, 15, 9, 0, 0, TimeSpan.Zero);
  private static readonly DateTimeOffset _now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

  /// <summary>The shapes a consumer sent back, and the rows beside them the cleanup must leave alone.</summary>
  private sealed record Store(Guid Consumer, Guid Other, Guid ChildUnderConsumersId, Guid OwnEventUnderOwnId, Guid ConsumersEvent,
    Guid OtherOriginsOwnEvent, Guid LocalOwnEvent, Guid EphemeralOwnEvent);

  private static async Task<Store> _seedAsync(NpgsqlConnection conn) {
    var consumer = TrackedGuid.New().Value;
    var other = TrackedGuid.New().Value;
    // A composite's child under the id the consumer derived for it, flagged as a composite's child (NoRebroadcast).
    var child = CompositeChildIdentity.ForChild(Guid.CreateVersion7(_storedAt), 0, STEP_APPROVED);
    await _storeAsync(conn, child, consumer, STEP_APPROVED, originSequence: null, flags: 4);
    // An event of this service under its own id, with the consumer's position, its own copy long removed.
    var ownId = Guid.CreateVersion7(_storedAt.AddMinutes(1));
    await _storeAsync(conn, ownId, consumer, SESSION_ENDED, originSequence: 41, flags: 0);
    // An ephemeral one the consumer sent back too: neither side counts an ephemeral event, so it is never marked (#3289).
    var ephemeral = Guid.CreateVersion7(_storedAt.AddMinutes(5));
    await _storeAsync(conn, ephemeral, consumer, SESSION_ENDED, originSequence: 43, flags: FLAG_EPHEMERAL);
    var consumersEvent = Guid.CreateVersion7(_storedAt.AddMinutes(2));
    await _storeAsync(conn, consumersEvent, consumer, NOTE_ADDED, originSequence: 42, flags: 0);
    var othersCopy = Guid.CreateVersion7(_storedAt.AddMinutes(3));
    await _storeAsync(conn, othersCopy, other, SESSION_ENDED, originSequence: 7, flags: 0);
    var local = Guid.CreateVersion7(_storedAt.AddMinutes(4));
    await _storeAsync(conn, local, null, SESSION_ENDED, originSequence: null, flags: 0);
    return new Store(consumer, other, child, ownId, consumersEvent, othersCopy, local, ephemeral);
  }

  // ── report ──

  [Test]
  public async Task Clear_ByDefault_ReportsThisServicesOwnEventsStoredAsReceived_PerOrigin_AndChangesNothingAsync() {
    await using var conn = await _openAsync();
    var store = await _seedAsync(conn);

    var result = await _cleanup([OWNED_DOMAIN]).ClearAsync(new ReturnedOwnEventCleanupRequest { RequestedBy = OPERATOR });

    await Assert.That(result.OwnTypes).IsEquivalentTo([SESSION_ENDED, STEP_APPROVED])
      .Because("the stored types whose namespace this service owns, and no other");
    await Assert.That(result.Applied).IsFalse();
    await Assert.That(result.RequestId).IsNull();
    await Assert.That(result.Capped).IsFalse();
    await Assert.That(result.Outcomes).IsEquivalentTo([
      new IntegrityExclusionOutcome(store.Consumer, MARKED, 2),
      new IntegrityExclusionOutcome(store.Consumer, EPHEMERAL, 1),
      new IntegrityExclusionOutcome(store.Other, MARKED, 1),
    ]).Because("the composite child and the plain event the consumer sent back, and the other origin's copy; the ephemeral "
      + "copy is refused, since neither side counts it; never the consumer's own event, and never this service's own lane");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_integrity_exclusions")).IsEqualTo(0L);
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_integrity_exclusion_requests")).IsEqualTo(0L)
      .Because("report-only is the default: nothing is excluded and nothing is queued");
  }

  [Test]
  public async Task Clear_WhenThisServiceOwnsNoDomain_SelectsNothing_EvenAskedToApplyAsync() {
    await using var conn = await _openAsync();
    _ = await _seedAsync(conn);

    var result = await _cleanup([]).ClearAsync(new ReturnedOwnEventCleanupRequest { RequestedBy = OPERATOR, Apply = true });

    await Assert.That(result.OwnTypes).IsEmpty();
    await Assert.That(result.Applied).IsFalse().Because("there is nothing to select by, so nothing is queued");
    await Assert.That(result.Outcomes).IsEmpty();
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_integrity_exclusion_requests")).IsEqualTo(0L);
  }

  [Test]
  public async Task Clear_WhenTheStoreHoldsNoneOfThisServicesTypes_SelectsNothingAsync() {
    await using var conn = await _openAsync();
    _ = await _seedAsync(conn);

    var result = await _cleanup(["Unstored.Contracts"]).ClearAsync(new ReturnedOwnEventCleanupRequest { RequestedBy = OPERATOR, Apply = true });

    await Assert.That(result.OwnTypes).IsEmpty();
    await Assert.That(result.Applied).IsFalse();
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_integrity_exclusion_requests")).IsEqualTo(0L);
  }

  // ── apply ──

  [Test]
  public async Task Clear_WhenApplied_QueuesAnExclusion_ThatTheStepApplies_ToTheOwnEventsOfTheNamedOriginOnlyAsync() {
    await using var conn = await _openAsync();
    var store = await _seedAsync(conn);
    var options = new StreamIntegrityOptions { Exclusions = { BatchSize = 1 } };
    var logger = new ListLogger();

    var result = await _cleanup([OWNED_DOMAIN], options, logger).ClearAsync(new ReturnedOwnEventCleanupRequest {
      RequestedBy = OPERATOR,
      OriginServiceId = store.Consumer,
      Apply = true,
    });
    await using var services = _services(options);
    var cycle = await new IntegrityExclusionStep(new ListLogger()).ApplyAsync(services, CancellationToken.None);

    await Assert.That(result.Applied).IsTrue();
    await Assert.That(result.RequestId.HasValue).IsTrue();
    await Assert.That(cycle.Applied).IsEqualTo(2).Because("the consumer's two returned copies, a batch at a time");
    await Assert.That(await _excludedAsync(conn)).IsEquivalentTo([store.ChildUnderConsumersId, store.OwnEventUnderOwnId]);
    await Assert.That(await _countAsync(conn,
        "SELECT count(*) FROM wh_integrity_exclusions WHERE selection_id = $1 AND marked_by = $2 AND reason = $3",
        result.RequestId!.Value, OPERATOR, ReturnedOwnEventCleanupRequest.DEFAULT_REASON))
      .IsEqualTo(2L).Because("each exclusion records who asked, why, and the request that made it");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_event_store WHERE event_id = ANY($1)",
        new[] { store.ChildUnderConsumersId, store.OwnEventUnderOwnId })).IsEqualTo(2L)
      .Because("nothing is deleted: the rows leave every integrity comparison and stay in the store");
    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Warning
        && e.Message.Contains(result.RequestId!.Value.ToString(), StringComparison.Ordinal)
        && e.Message.Contains(store.Consumer.ToString(), StringComparison.Ordinal)))
      .IsTrue().Because("applying the cleanup is an operator's act on integrity, logged at Warning with its request");
  }

  [Test]
  public async Task Clear_AReport_IsLoggedWithWhatItWouldExcludeAsync() {
    await using var conn = await _openAsync();
    _ = await _seedAsync(conn);
    var logger = new ListLogger();

    _ = await _cleanup([OWNED_DOMAIN], logger: logger).ClearAsync(new ReturnedOwnEventCleanupRequest { RequestedBy = OPERATOR });

    await Assert.That(logger.Entries.Any(e => e.Level == LogLevel.Information && e.Message.Contains("3 event(s)", StringComparison.Ordinal)))
      .IsTrue();
  }

  [Test]
  public async Task Clear_ValidatesTheRequestAsync() {
    await using var conn = await _openAsync();
    _ = await _seedAsync(conn);
    var local = await _scalarAsync(conn, "SELECT service_id FROM wh_service_config LIMIT 1");
    var cleanup = _cleanup([OWNED_DOMAIN]);
    var ownsNothing = _cleanup([]);

    await Assert.That(async () => await cleanup.ClearAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await ownsNothing.ClearAsync(new ReturnedOwnEventCleanupRequest { RequestedBy = " " }))
      .Throws<ArgumentException>().Because("the exclusion records who asked, whatever there is to select");
    await Assert.That(async () => await ownsNothing.ClearAsync(new ReturnedOwnEventCleanupRequest { RequestedBy = OPERATOR, Reason = "" }))
      .Throws<ArgumentException>().Because("the exclusion records why");
    await Assert.That(async () => await cleanup.ClearAsync(
        new ReturnedOwnEventCleanupRequest { RequestedBy = OPERATOR, OriginServiceId = local, Apply = true }))
      .Throws<ArgumentException>().Because("only received history is excluded, never this service's own");
  }

  // ── turn-key ──

  [Test]
  public async Task ThePostgresDriver_RegistersTheCleanupAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    services.AddSingleton(_connection());
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IReturnedOwnEventCleanup>()).IsTypeOf<PostgresReturnedOwnEventCleanup>();
  }

  [Test]
  public async Task FromServices_ReadsTheHostsOwnedDomains_AndLogsToTheHostsLoggerAsync() {
    await using var conn = await _openAsync();
    var store = await _seedAsync(conn);
    var routing = new RoutingOptions();
    routing.OwnDomains(OWNED_DOMAIN);
    var logger = new ListLogger();
    await using var services = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton(Options.Create(routing))
      .AddSingleton<IIntegrityExclusions>(_exclusions(new StreamIntegrityOptions()))
      .AddSingleton<ILogger<PostgresReturnedOwnEventCleanup>>(new TypedLogger(logger))
      .BuildServiceProvider();

    var result = await PostgresReturnedOwnEventCleanup.FromServices(services).ClearAsync(
      new ReturnedOwnEventCleanupRequest { RequestedBy = OPERATOR, OriginServiceId = store.Consumer });

    await Assert.That(result.Outcomes).IsEquivalentTo([
      new IntegrityExclusionOutcome(store.Consumer, MARKED, 2),
      new IntegrityExclusionOutcome(store.Consumer, EPHEMERAL, 1),
    ]);
    await Assert.That(logger.Entries).IsNotEmpty().Because("the host's logger is used");
  }

  [Test]
  public async Task FromServices_WithNoRoutingOrLogger_OwnsNothingAsync() {
    await using var conn = await _openAsync();
    _ = await _seedAsync(conn);
    await using var services = new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton<IIntegrityExclusions>(_exclusions(new StreamIntegrityOptions()))
      .BuildServiceProvider();

    var result = await PostgresReturnedOwnEventCleanup.FromServices(services).ClearAsync(
      new ReturnedOwnEventCleanupRequest { RequestedBy = OPERATOR });

    await Assert.That(result.OwnTypes).IsEmpty();
  }

  [Test]
  public async Task Clear_OverAConnectionThatNamesNoSchema_ReadsTheConnectionsOwnAsync() {
    await using var conn = await _openAsync();
    var store = await _seedAsync(conn);
    var unqualified = new PostgresArchiveConnection(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, null);

    var result = await new PostgresReturnedOwnEventCleanup(unqualified, _exclusions(new StreamIntegrityOptions()), [OWNED_DOMAIN],
      new ListLogger()).ClearAsync(new ReturnedOwnEventCleanupRequest { RequestedBy = OPERATOR, OriginServiceId = store.Other });

    await Assert.That(result.OwnTypes).IsEquivalentTo([SESSION_ENDED, STEP_APPROVED]);
    await Assert.That(result.Outcomes).IsEquivalentTo([new IntegrityExclusionOutcome(store.Other, MARKED, 1)]);
  }

  [Test]
  public async Task Constructor_RejectsMissingDependenciesAsync() {
    var exclusions = _exclusions(new StreamIntegrityOptions());
    string[] owned = [OWNED_DOMAIN];

    await Assert.That(() => new PostgresReturnedOwnEventCleanup(null!, exclusions, owned, new ListLogger())).Throws<ArgumentNullException>();
    await Assert.That(() => new PostgresReturnedOwnEventCleanup(_connection(), null!, owned, new ListLogger())).Throws<ArgumentNullException>();
    await Assert.That(() => new PostgresReturnedOwnEventCleanup(_connection(), exclusions, null!, new ListLogger())).Throws<ArgumentNullException>();
    await Assert.That(() => new PostgresReturnedOwnEventCleanup(_connection(), exclusions, owned, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => PostgresReturnedOwnEventCleanup.FromServices(null!)).Throws<ArgumentNullException>();
  }

  // ── fixture ──

  private PostgresReturnedOwnEventCleanup _cleanup(string[] ownedDomains, StreamIntegrityOptions? options = null, ILogger? logger = null) =>
    new(_connection(), _exclusions(options ?? new StreamIntegrityOptions()), ownedDomains, logger ?? new ListLogger());

  private PostgresIntegrityExclusions _exclusions(StreamIntegrityOptions options) =>
    new(_connection(), options, new FakeTimeProvider(_now), THIS_SERVICE, new ListLogger());

  private ServiceProvider _services(StreamIntegrityOptions options) =>
    new ServiceCollection()
      .AddSingleton(_connection())
      .AddSingleton(Options.Create(options))
      .AddSingleton<TimeProvider>(new FakeTimeProvider(_now))
      .AddSingleton<IServiceInstanceProvider>(new IntegrityWireInstance(THIS_SERVICE))
      .BuildServiceProvider();

  private static async Task _storeAsync(NpgsqlConnection conn, Guid id, Guid? origin, string type, long? originSequence, int flags) {
    var stream = TrackedGuid.New().Value;
    await _executeAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope,
                                  commit_sequence, created_at, origin_service_id, origin_commit_sequence, flags)
      VALUES ($1, $2, $2, 'TestAggregate', 1, $3, '{"t": "tenant-a"}'::jsonb, nextval('wh_commit_seq'), $4, $5, $6, $7)
      """, id, stream, type, _storedAt,
      new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)origin ?? DBNull.Value },
      new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)originSequence ?? DBNull.Value }, flags);
    await _executeAsync(conn, "INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES ($1, '{}'::jsonb, '{}'::jsonb)", id);
  }

  private static async Task<List<Guid>> _excludedAsync(NpgsqlConnection conn) {
    await using var cmd = _command(conn, "SELECT event_id FROM wh_integrity_exclusions ORDER BY event_id", []);
    await using var reader = await cmd.ExecuteReaderAsync();
    List<Guid> ids = [];
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }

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

  private sealed class TypedLogger(ListLogger inner) : ILogger<PostgresReturnedOwnEventCleanup> {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      inner.Log(logLevel, eventId, state, exception, formatter);
  }
}
