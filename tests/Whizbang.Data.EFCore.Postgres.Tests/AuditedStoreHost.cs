// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// One service whose integrity audit runs over a real store (#3496): the audit worker, the EF Core coordinator and a clock
/// the test moves. Events are written settled (three days old) and stamped, unless a test says otherwise.
/// </summary>
internal sealed class AuditedStoreHost : IAsyncDisposable {
  public const string PERSPECTIVE = "CoverageAuditPerspective";
  public const string EVENT_TYPE = "Contracts.CoverageAuditEvent";

  private readonly PublishedEventLog _reports = new();
  private readonly ServiceProvider _services;
  private IntegrityAuditWorker _worker;

  private AuditedStoreHost(NpgsqlConnection connection, DbContextOptions<WorkCoordinationDbContext> context, StreamIntegrityOptions options) {
    Connection = connection;
    Settings = options;
    var services = new ServiceCollection();
    services.AddSingleton<TimeProvider>(Clock);
    services.AddScoped(_ => new WorkCoordinationDbContext(context));
    services.AddScoped<IWorkCoordinator>(sp => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      sp.GetRequiredService<WorkCoordinationDbContext>(), JsonContextRegistry.CreateCombinedOptions()));
    services.AddScoped<IDispatcher>(_ => new RecordingRebuildDispatcher(_reports));
    _services = services.BuildServiceProvider();
    _worker = _newWorker();
  }

  public NpgsqlConnection Connection { get; }
  public StreamIntegrityOptions Settings { get; }
  public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow); // review-checks:allow the fake clock starts beside the database clock, whose NOW() the audit compares it to; tests move it only with Advance

  /// <summary>Opens the host over a test's database, with the perspective registered for the event type.</summary>
  public static async Task<AuditedStoreHost> CreateAsync(
      string connectionString, DbContextOptions<WorkCoordinationDbContext> context, StreamIntegrityOptions? options = null) {
    var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    var host = new AuditedStoreHost(connection, context, options ?? new StreamIntegrityOptions { AuditIntervalMinutes = 60 });
    await host.AssociateAsync(PERSPECTIVE);
    return host;
  }

  /// <summary>A coordinator of its own, as another instance of the service has.</summary>
  public AsyncServiceScope Instance(out IWorkCoordinator coordinator) {
    var scope = _services.CreateAsyncScope();
    coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    return scope;
  }

  /// <summary>Starts the audit over in a new process: nothing held in memory is left.</summary>
  public void Restart() => _worker = _newWorker();

  /// <summary>Runs one audit an hour after the last, and returns the gaps it reported.</summary>
  public async Task<IReadOnlyList<(Guid Stream, string Perspective)>> AuditAsync(bool onDemand = false) {
    var before = _reports.OfKind<PerspectiveCoverageGapDetected>().Count;
    // The cycle claim is released first, as the claim window's passing releases it on the database's clock.
    await ExecuteAsync("DELETE FROM wh_settings WHERE setting_key = 'integrity_audit_last_run'");
    Clock.Advance(TimeSpan.FromHours(1));
    await (onDemand
      ? _worker.RunOnRequestAsync(fullHistoryCompare: false, originServiceId: null, CancellationToken.None)
      : _worker.RunAuditOnceAsync(CancellationToken.None));
    return [.. _reports.OfKind<PerspectiveCoverageGapDetected>().Skip(before).Select(g => (g.GapStreamId, g.PerspectiveName))];
  }

  public Task AssociateAsync(string perspective, string eventType = EVENT_TYPE) => ExecuteAsync($"""
    INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name)
    VALUES ('{eventType}', '{eventType}', 'perspective', '{perspective}', 'svc-coverage-audit')
    ON CONFLICT DO NOTHING
    """);

  /// <summary>Writes streams of settled, stamped events, and the perspective's cursor on each when they are folded.</summary>
  public async Task<IReadOnlyList<Guid>> AppendAsync(int streams, int eventsEach = 1, bool folded = true, string eventType = EVENT_TYPE) {
    Guid[] ids = [.. Enumerable.Range(0, streams).Select(_ => Guid.CreateVersion7())];
    await using var cmd = new NpgsqlCommand($"""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence)
      SELECT gen_random_uuid(), s.id, s.id, 'Coverage', '{eventType}', v.version, NOW() - INTERVAL '3 days', nextval('wh_commit_seq')
      FROM unnest(@ids) WITH ORDINALITY AS s(id, n) CROSS JOIN generate_series(1, {eventsEach}) AS v(version)
      ORDER BY s.n, v.version
      """, Connection) { CommandTimeout = 300 };
    cmd.Parameters.AddWithValue("ids", ids);
    await cmd.ExecuteNonQueryAsync();
    if (folded) {
      await FoldAsync(ids);
    }
    await ExecuteAsync("ANALYZE wh_event_store; ANALYZE wh_perspective_cursors;");
    return ids;
  }

  /// <summary>Writes the perspective's cursor on each stream, as folding it does.</summary>
  public async Task FoldAsync(IReadOnlyList<Guid> streams, string perspective = PERSPECTIVE) {
    await using var cmd = new NpgsqlCommand($"""
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
      SELECT DISTINCT ON (es.stream_id) es.stream_id, '{perspective}', es.event_id, 0, NOW()
      FROM wh_event_store es WHERE es.stream_id = ANY(@ids) ORDER BY es.stream_id, es.version DESC
      ON CONFLICT DO NOTHING
      """, Connection) { CommandTimeout = 300 };
    cmd.Parameters.AddWithValue("ids", streams.ToArray());
    await cmd.ExecuteNonQueryAsync();
  }

  public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = new NpgsqlCommand(sql, Connection) { CommandTimeout = 300 };
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync();
  }

  public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = new NpgsqlCommand(sql, Connection) { CommandTimeout = 300 };
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>The database blocks every statement of this database has touched so far, the measuring ones left out.</summary>
  public async Task<long> BuffersAsync() {
    await ExecuteAsync("CREATE EXTENSION IF NOT EXISTS pg_stat_statements");
    return await ScalarAsync<long>("""
      SELECT COALESCE(SUM(s.shared_blks_hit + s.shared_blks_read), 0)::bigint
      FROM pg_stat_statements s
      WHERE s.dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
        AND s.toplevel AND s.query NOT LIKE '%pg_stat_statements%' AND s.query NOT LIKE '%integrity_audit_last_run%'
      """);
  }

  public async ValueTask DisposeAsync() {
    await _services.DisposeAsync();
    await Connection.DisposeAsync();
  }

  private IntegrityAuditWorker _newWorker() => new(
    _services.GetRequiredService<IServiceScopeFactory>(), Options.Create(Settings), NullLogger<IntegrityAuditWorker>.Instance);
}
