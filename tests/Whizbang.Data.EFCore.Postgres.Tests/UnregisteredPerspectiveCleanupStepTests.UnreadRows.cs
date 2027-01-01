// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3478: the same step removes the queued rows of an event type a perspective that still runs no longer reads. Nothing
/// applies such a row, so it was leased without end. In a rolling deploy it may be the other release's to apply, so it goes
/// only while every live instance of the service announces that it reads the same as this one, and only once it is old.
/// </summary>
public partial class UnregisteredPerspectiveCleanupStepTests {
  private const string SERVICE = "probe-service";
  private const string NO_LONGER_READ = "Probe.Contracts.ToolRetired, Probe.Contracts";

  [Test]
  public async Task Clean_RemovesTheRowsOfATypeNoLiveInstanceReads_AndLeavesTheRestAsync() {
    await using var conn = await _openAsync();
    await _instanceAsync(conn, _own());
    await _instanceAsync(conn, _own());
    await _instanceAsync(conn, "another service's own", service: "other-service");
    var unread = await _oldRowAsync(conn, REGISTERED, NO_LONGER_READ);
    // A perspective no service runs any more, whose rows were never applied: no cursor leads the rest of the step to them.
    var retired = await _oldRowAsync(conn, RETIRED, EVENT_TYPE);
    await _associateAsync(conn, ELSEWHERE);
    var failed = await _oldRowAsync(conn, REGISTERED, NO_LONGER_READ, "UPDATE wh_perspective_events SET status = 1 | 32768 WHERE event_work_id = $1");
    Guid[] kept = [
      await _oldRowAsync(conn, REGISTERED, EVENT_TYPE),
      await _oldRowAsync(conn, REGISTERED, NO_LONGER_READ, "UPDATE wh_perspective_events SET created_at = NOW() WHERE event_work_id = $1"),
      await _oldRowAsync(conn, REGISTERED, NO_LONGER_READ, "UPDATE wh_perspective_events SET processed_at = NOW() WHERE event_work_id = $1"),
      await _oldRowAsync(conn, ELSEWHERE, NO_LONGER_READ),
      await _oldRowAsync(conn, COLLECTIVE, NO_LONGER_READ),
    ];
    var logger = new ListLogger();
    await using var services = _servicesOf(new UnregisteredPerspectiveCleanupOptions());

    var result = await new UnregisteredPerspectiveCleanupStep(logger).CleanAsync(services, CancellationToken.None);

    await Assert.That(result.UnreadRowsRemoved).IsEqualTo(3);
    await Assert.That(await _leftAsync(conn, [unread, failed, retired])).IsEmpty().Because("nothing would ever apply them, a failed one included");
    await Assert.That(await _leftAsync(conn, kept)).IsEquivalentTo(kept)
      .Because("a type still read, a recent row, a finished one, and the rows of a perspective another service runs and of the collective sink stay");
    await Assert.That(logger.Entries.Count(e => e.Contains($"{REGISTERED} (2)", StringComparison.Ordinal))).IsEqualTo(1);
    var again = await new UnregisteredPerspectiveCleanupStep(logger).CleanAsync(services, CancellationToken.None);
    await Assert.That(again.UnreadRowsRemoved).IsEqualTo(0);
    await Assert.That(logger.Entries.Count).IsEqualTo(1).Because("a cycle that removes nothing logs nothing");
  }

  /// <summary>
  /// Both directions of a deploy look the same from here: an older pod running this step while a newer one reads the type,
  /// and a newer pod that dropped it while older ones still read and apply it. A pod of a release before the announcement
  /// says nothing, and holds the removal back as well.
  /// </summary>
  [Test]
  [Arguments("the digest of what the other release reads")]
  [Arguments(null)]
  public async Task Clean_WhileAnotherReleaseIsLive_LeavesTheRows_AndRemovesThemOnceItIsGoneAsync(string? announced) {
    await using var conn = await _openAsync();
    await _instanceAsync(conn, _own());
    var other = await _instanceAsync(conn, announced);
    var row = await _oldRowAsync(conn, REGISTERED, NO_LONGER_READ);
    await using var services = _servicesOf(new UnregisteredPerspectiveCleanupOptions());
    var step = new UnregisteredPerspectiveCleanupStep(NullLogger.Instance);

    var whileLive = await step.CleanAsync(services, CancellationToken.None);
    await Assert.That((whileLive.UnreadRowsRemoved, (await _leftAsync(conn, [row])).Count)).IsEqualTo((0, 1))
      .Because("the row may be the other release's to apply");

    await _runAsync(conn, "UPDATE wh_service_instances SET last_heartbeat_at = NOW() - INTERVAL '1 day' WHERE instance_id = $1", other);
    var onceGone = await step.CleanAsync(services, CancellationToken.None);
    await Assert.That((onceGone.UnreadRowsRemoved, (await _leftAsync(conn, [row])).Count)).IsEqualTo((1, 0));
  }

  [Test]
  public async Task Clean_LeavesRowsItCannotJudgeAsync() {
    await using var conn = await _openAsync();
    var row = await _oldRowAsync(conn, REGISTERED, NO_LONGER_READ);
    var step = new UnregisteredPerspectiveCleanupStep(NullLogger.Instance);
    await using var unnamed = _services(new UnregisteredPerspectiveCleanupOptions());
    await using var services = _servicesOf(new UnregisteredPerspectiveCleanupOptions());

    var noName = await step.CleanAsync(unnamed, CancellationToken.None);
    var noneLive = await step.CleanAsync(services, CancellationToken.None);
    await _instanceAsync(conn, _own());
    await _associateTypeAsync(conn, NO_LONGER_READ, "probe-assembly");
    var registered = await step.CleanAsync(services, CancellationToken.None);
    await _runAsync(conn, "DELETE FROM wh_message_associations");
    await _associateTypeAsync(conn, EVENT_TYPE, "probe-assembly");
    await _associateTypeAsync(conn, EVENT_TYPE, "another-assembly");
    var shared = await step.CleanAsync(services, CancellationToken.None);

    await Assert.That(noName.UnreadRowsRemoved).IsEqualTo(0).Because("a host that names no service cannot tell which instances are its own");
    await Assert.That(noneLive.UnreadRowsRemoved).IsEqualTo(0).Because("no live instance has said what it reads, this one included");
    await Assert.That(registered.UnreadRowsRemoved).IsEqualTo(0).Because("a registration still names the pair");
    await Assert.That(shared.UnreadRowsRemoved).IsEqualTo(0).Because("another service runs the perspective too, and its instances answer for themselves");
    await Assert.That(await _leftAsync(conn, [row])).IsEquivalentTo([row]);
  }

  [Test]
  public async Task Clean_TakesUnreadRowsWithinTheCycleBudgetAsync() {
    await using var conn = await _openAsync();
    await _instanceAsync(conn, _own());
    for (var i = 0; i < 3; i++) {
      await _oldRowAsync(conn, REGISTERED, NO_LONGER_READ);
    }
    await using var services = _servicesOf(new UnregisteredPerspectiveCleanupOptions { BatchRows = 1, MaxBatchesPerCycle = 2 });
    var step = new UnregisteredPerspectiveCleanupStep(NullLogger.Instance);

    var first = await step.CleanAsync(services, CancellationToken.None);
    var second = await step.CleanAsync(services, CancellationToken.None);

    await Assert.That((first.UnreadRowsRemoved, second.UnreadRowsRemoved)).IsEqualTo((2, 1));
  }

  // ===== Helpers =====

  private static string _own() => PerspectiveReads.DigestOf(new OneRegistered())!;

  private ServiceProvider _servicesOf(UnregisteredPerspectiveCleanupOptions cleanup) => new ServiceCollection()
    .AddSingleton(new PostgresArchiveConnection(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public"))
    .AddSingleton(Options.Create(new PerspectiveWorkerOptions { UnregisteredPerspectiveCleanup = cleanup }))
    .AddSingleton<IPerspectiveRunnerRegistry>(new OneRegistered())
    .AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(TrackedGuid.New(), SERVICE, "probe-host", 1))
    .BuildServiceProvider();

  /// <summary>A live instance whose beat announces what its perspectives read; null announces nothing.</summary>
  private static async Task<Guid> _instanceAsync(NpgsqlConnection conn, string? reads, string service = SERVICE) {
    var id = (Guid)TrackedGuid.New();
    var metadata = new HeartbeatRequest(id, service, "probe-host", 1) { PerspectiveReads = reads }.MetadataJson();
    await _runAsync(conn, """
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES ($1, $2, 'probe-host', 1, NOW(), NOW(), $3::text::jsonb)
      """, id, service, metadata);
    return id;
  }

  /// <summary>A row queued two days ago, as the store queues one, of an event of the type.</summary>
  private static async Task<Guid> _oldRowAsync(NpgsqlConnection conn, string perspective, string type, string? then = null) {
    var (stream, work) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var eventId = await _seedEventAsync(conn, stream);
    await _runAsync(conn, "UPDATE wh_event_store SET event_type = $2 WHERE event_id = $1", eventId, type);
    await _runAsync(conn, """
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
      VALUES ($1, $2, $3, $4, 0, 1, 5600, NOW() - INTERVAL '2 days')
      """, work, stream, perspective, eventId);
    if (then is not null) {
      await _runAsync(conn, then, work);
    }
    return work;
  }

  private static Task _associateTypeAsync(NpgsqlConnection conn, string type, string service) => _runAsync(conn, """
    INSERT INTO wh_message_associations
      (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
    VALUES (gen_random_uuid(), $1, 'perspective', $2, $3, $1, NOW(), NOW())
    """, type, REGISTERED, service);

  private static async Task<List<Guid>> _leftAsync(NpgsqlConnection conn, Guid[] rows) {
    await using var command = new NpgsqlCommand("SELECT event_work_id FROM wh_perspective_events WHERE event_work_id = ANY($1)", conn);
    command.Parameters.AddWithValue(rows);
    var left = new List<Guid>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      left.Add(reader.GetGuid(0));
    }
    return left;
  }

  private static async Task _runAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var command = new NpgsqlCommand(sql, conn);
    foreach (var arg in args) {
      command.Parameters.AddWithValue(arg);
    }
    await command.ExecuteNonQueryAsync();
  }
}
