// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The partition assigner's loop against Postgres (#1254): real role elections, real publishes, the announcement over
/// LISTEN/NOTIFY and the claimer's cache. They run hosted workers against a real database, so they are integration
/// tests and live with the other role tests (CommitOrderStamperRoleTests); the loop's own behavior with in-memory fakes
/// is in Whizbang.Core.Component.Tests. Every wait is on the signal for the exact transition asserted (the worker's,
/// the cache's and the shared connection's public signals); the deadline only bounds it.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment</docs>
[Category("Integration")]
[Category("Shard3")]
public class PartitionAssignerWorkerPostgresTests : EFCoreTestBase {
  private static readonly TimeSpan _signalDeadline = TimeSpan.FromSeconds(60);

  private sealed class Pod(Guid id) : IServiceInstanceProvider {
    public Guid InstanceId { get; } = id;
    public string ServiceName => "test";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }

  private static IConfiguration _config() => new ConfigurationBuilder().AddInMemoryCollection([]).Build();

  private WhizbangNotificationOptions _notification() =>
    new() { DirectConnectionString = ConnectionString, SignalingMode = WorkSignalingMode.ListenNotify };

  private static RoleAssignmentOptions _roles() {
    var options = new RoleAssignmentOptions { RenewInterval = TimeSpan.FromMilliseconds(250) };
    options.Roles.Add(PartitionAssignerOptions.ROLE);
    return options;
  }

  private PgPartitionAssignmentStore _store() => new(Options.Create(_notification()), _config());

  private PartitionAssignerWorker _workerFor(Pod pod, PartitionAssignerOptions? options = null, RoleAssignmentOptions? roleOptions = null) {
    var roles = roleOptions ?? _roles();
    var elector = new PgRoleElector(Options.Create(_notification()), Options.Create(roles), _config(), pod,
      NullLogger<PgRoleElector>.Instance, null);
    return new PartitionAssignerWorker(elector, _store(), NullInstanceConnectionModeSource.Instance, pod,
      Options.Create(options ?? new PartitionAssignerOptions()), Options.Create(roles), NullLogger<PartitionAssignerWorker>.Instance);
  }

  private async Task _registerAsync(Guid instance) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, '{}'::jsonb, NULL, NULL, NULL, 'pooled')";
    cmd.Parameters.AddWithValue("inst", instance);
    await cmd.ExecuteNonQueryAsync();
  }

  private static Task<T> _signal<T>(Action<Action<T>> subscribe, Func<T, bool>? when = null) {
    var signal = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
    subscribe(value => {
      if (when is null || when(value)) {
        signal.TrySetResult(value);
      }
    });
    return signal.Task;
  }

  /// <summary>Registers an instance in a startup phase, as its own registration records it.</summary>
  private async Task _registerInPhaseAsync(Guid instance, string phase) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_service_instances
        (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, connection_mode, lifecycle_phase)
      VALUES (@id, 'test', 'test-host', 1, NOW(), NOW(), 'pooled', @phase)
      """;
    cmd.Parameters.AddWithValue("id", instance);
    cmd.Parameters.AddWithValue(nameof(phase), phase);
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task _recordPhaseAsync(Guid instance, string phase) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT record_instance_state('{instance}'::uuid, '{phase}')";
    if (await cmd.ExecuteScalarAsync() is not true) {
      throw new InvalidOperationException($"the phase of {instance} was not recorded");
    }
  }

  [Test]
  [Timeout(120000)]
  public async Task AJoiningInstance_GetsPartitions_OnlyOnceItsStartupReportsReadyAsync(CancellationToken cancellationToken) {
    // #2558, ready before assigned: the assigner's candidates are the instances eligible for work, so an instance still
    // migrating is no member and the map gives it nothing; the transition into AcceptingCommands makes it one.
    var pod = new Pod(Guid.CreateVersion7());
    var joiner = Guid.CreateVersion7();
    await _registerAsync(pod.InstanceId);
    await _registerInPhaseAsync(joiner, nameof(Whizbang.Core.RunControl.LifecyclePhase.Migrating));
    var worker = _workerFor(pod, new PartitionAssignerOptions { SettleWindow = TimeSpan.Zero });
    var first = _signal<PartitionAssignment>(handler => worker.OnPublished += handler);
    var withJoiner = _signal<PartitionAssignment>(handler => worker.OnPublished += handler, a => a.Members.Contains(joiner));

    await worker.StartAsync(cancellationToken);
    try {
      var whileStarting = await first.WaitAsync(_signalDeadline, cancellationToken);
      await _recordPhaseAsync(joiner, nameof(Whizbang.Core.RunControl.LifecyclePhase.AcceptingCommands));
      var onceReady = await withJoiner.WaitAsync(_signalDeadline, cancellationToken);

      await Assert.That(whileStarting.Members).DoesNotContain(joiner);
      await Assert.That(PartitionMap.FromPublished(whileStarting).CountOf(joiner)).IsEqualTo(0);
      var map = PartitionMap.FromPublished(onceReady);
      await Assert.That(map.CountOf(joiner)).IsEqualTo(PartitionMap.PARTITION_COUNT / 2);
      await Assert.That(map.MovesTo(PartitionMap.FromPublished(whileStarting))).IsEqualTo(PartitionMap.PARTITION_COUNT / 2)
        .Because("only the joiner's share moves");
    } finally {
      await worker.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  [Timeout(120000)]
  public async Task TwoInstances_OneIsElected_AndPublishesBothAsync(CancellationToken cancellationToken) {
    var podA = new Pod(Guid.CreateVersion7());
    var podB = new Pod(Guid.CreateVersion7());
    await _registerAsync(podA.InstanceId);
    await _registerAsync(podB.InstanceId);
    var a = _workerFor(podA);
    var b = _workerFor(podB);
    var published = new TaskCompletionSource<(PartitionAssignerWorker Worker, PartitionAssignment Assignment)>(
      TaskCreationOptions.RunContinuationsAsynchronously);
    a.OnPublished += assignment => published.TrySetResult((a, assignment));
    b.OnPublished += assignment => published.TrySetResult((b, assignment));

    await a.StartAsync(cancellationToken);
    await b.StartAsync(cancellationToken);
    try {
      var (assigner, assignment) = await published.Task.WaitAsync(_signalDeadline, cancellationToken);

      await Assert.That(assignment.Members.Order()).IsEquivalentTo(new[] { podA.InstanceId, podB.InstanceId }.Order())
        .Because("both instances beat within the pooled window, so the assigner includes both");
      await Assert.That(assigner.IsAssigner).IsTrue();
      await Assert.That((assigner == a ? b : a).IsAssigner).IsFalse().Because("one election, one assigner");
      await Assert.That(assignment.Epoch).IsEqualTo(assigner.Epoch!.Value);
      var read = await _store().ReadAsync(cancellationToken);
      await Assert.That(read!.Assignment).IsEqualTo(assignment);
    } finally {
      await a.StopAsync(CancellationToken.None);
      await b.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  [Timeout(120000)]
  public async Task TheAssignerStopping_HandsTheRoleOn_AndTheNextPublishesAtANewEpochAsync(CancellationToken cancellationToken) {
    var podA = new Pod(Guid.CreateVersion7());
    var podB = new Pod(Guid.CreateVersion7());
    await _registerAsync(podA.InstanceId);
    var a = _workerFor(podA);
    var firstPublish = _signal<PartitionAssignment>(h => a.OnPublished += h);
    await a.StartAsync(cancellationToken);
    var first = await firstPublish.WaitAsync(_signalDeadline, cancellationToken);

    await _registerAsync(podB.InstanceId);
    var b = _workerFor(podB);
    var aStopped = _signal<long>(h => a.OnStoppedAssigning += h);
    var bPublished = _signal<PartitionAssignment>(h => b.OnPublished += h);
    await b.StartAsync(cancellationToken);
    try {
      // Stopping is the cause, not the wait: the test waits for A's tenure to end and for B's publish.
      await a.StopAsync(CancellationToken.None);
      var endedEpoch = await aStopped.WaitAsync(_signalDeadline, cancellationToken);
      var next = await bPublished.WaitAsync(_signalDeadline, cancellationToken);

      await Assert.That(endedEpoch).IsEqualTo(first.Epoch);
      await Assert.That(next.Epoch).IsGreaterThan(first.Epoch).Because("a new tenure fences with a new epoch");
      await Assert.That(next.Revision).IsEqualTo(1);
      await Assert.That(next.AssignerInstanceId).IsEqualTo(podB.InstanceId);
    } finally {
      await b.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  [Timeout(120000)]
  public async Task APublish_IsHeardByTheClaimersCache_WhichThenPresentsTheNewVersionAsync(CancellationToken cancellationToken) {
    var pod = new Pod(Guid.CreateVersion7());
    await _registerAsync(pod.InstanceId);
    var cache = new PartitionAssignmentCache(_store(), NullLogger<PartitionAssignmentCache>.Instance);
    // #2046: the cache hears a publish through the bus, as the host wires it.
    await using var stack = PgSignalBusStack.Create(ConnectionString, pod);
    var subscriber = new PartitionAssignmentSubscriber(stack.Bus, cache);
    await subscriber.StartAsync(cancellationToken);
    await stack.StartAsync(cancellationToken);
    await stack.ListenedAsync(PgSignalWire.PARTITION_ASSIGNMENT_CHANNEL, cancellationToken);
    await Assert.That(await cache.ForClaimAsync(pod.InstanceId, cancellationToken)).IsNull().Because("nothing is published yet");

    var worker = _workerFor(pod);
    var announced = _signal<string>(h => cache.OnPublishAnnounced += h);
    var published = _signal<PartitionAssignment>(h => worker.OnPublished += h);
    await worker.StartAsync(cancellationToken);
    try {
      var assignment = await published.WaitAsync(_signalDeadline, cancellationToken);
      var payload = await announced.WaitAsync(_signalDeadline, cancellationToken);
      var version = await cache.ForClaimAsync(pod.InstanceId, cancellationToken);

      await Assert.That(payload).IsEqualTo($"{assignment.Epoch}:{assignment.Revision}");
      await Assert.That(version).IsEqualTo(assignment.Version);
      await Assert.That(cache.Current).IsEqualTo(assignment);
    } finally {
      await worker.StopAsync(CancellationToken.None);
      await subscriber.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  [Timeout(60000)]
  public async Task SharedConnection_OnADirectConnection_ReportsTheDirectModeAsync(CancellationToken cancellationToken) {
    var pod = new Pod(Guid.CreateVersion7());
    await using var stack = PgSignalBusStack.Create(ConnectionString, pod);
    var shared = stack.Shared;
    var cache = new PartitionAssignmentCache(_store(), NullLogger<PartitionAssignmentCache>.Instance);
    var subscriber = new PartitionAssignmentSubscriber(stack.Bus, cache);
    await Assert.That(shared.ConnectionMode).IsEqualTo(InstanceConnectionMode.Pooled).Because("nothing is resolved before it starts");

    await subscriber.StartAsync(cancellationToken);
    await stack.StartAsync(cancellationToken);
    try {
      // The signal: the shared connection has resolved its connection and listens on the assignment channel.
      await stack.ListenedAsync(PgSignalWire.PARTITION_ASSIGNMENT_CHANNEL, cancellationToken).WaitAsync(_signalDeadline, cancellationToken);

      await Assert.That(shared.ConnectionMode).IsEqualTo(InstanceConnectionMode.Direct)
        .Because("a connection of its own, not the pooled fallback, makes the instance's alive-lock visible to its peers");
    } finally {
      await subscriber.StopAsync(CancellationToken.None);
      await subscriber.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  [Timeout(60000)]
  public async Task WithoutTheRoleInTheDutyLoop_TheWorkerNeverVotesAsync(CancellationToken cancellationToken) {
    // #2559: nothing turns the assigner off; the driver always adds its role. A host that builds the worker over role
    // options without it (no duty loop holds the role) still gets a worker that stands aside rather than vote.
    var pod = new Pod(Guid.CreateVersion7());
    var worker = _workerFor(pod, roleOptions: new RoleAssignmentOptions { RenewInterval = TimeSpan.FromMilliseconds(250) });

    await worker.StartAsync(cancellationToken);
    // The signal for this transition: the worker's own task completes when it decides not to run.
    await worker.ExecuteTask!.WaitAsync(_signalDeadline, cancellationToken);

    await Assert.That(worker.IsAssigner).IsFalse();
    await Assert.That(await _store().ReadAsync(cancellationToken)).IsNull();
  }

  // --- #2873: a lone instance has a valid map within a tick, at start and after its map is removed under it ---------

  private async Task _registerSupportingMapAsync(Guid instance) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, '{\"partition_ownership_level\":1}'::jsonb, NULL, NULL, NULL, 'pooled')";
    cmd.Parameters.AddWithValue("inst", instance);
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task<T> _scalarAsync<T>(string sql, Guid? instance = null) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    if (instance is { } id) {
      cmd.Parameters.AddWithValue("inst", id);
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private async Task _execAsync(string sql) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  // Whether claims may decide through the map now, and whether the instance owns every partition of it.
  private async Task<(bool MapValid, bool SwitchOn, long Owned)> _ownershipOfAsync(Guid instance) => (
    await _scalarAsync<bool>("SELECT wh_partition_map_is_valid()"),
    await _scalarAsync<bool>("SELECT wh_partition_ownership_by_map()"),
    await _scalarAsync<long>(
      "SELECT count(*) FROM wh_partition_ownership WHERE owner_instance_id = @inst AND state = 'active'", instance));

  [Test]
  [Timeout(120000)]
  public async Task ALoneAssigner_WhoseMapIsRemovedUnderIt_PublishesItAgainOnItsNextTick_AndOwnsEveryPartitionAgainAsync(
      CancellationToken cancellationToken) {
    // #2873: the published map, the ownership table and the switch are removed under a running lone instance (a
    // cleanup of the service's tables, say). Its claims find no valid map until the assigner publishes one, so the
    // assigner must not wait for a membership change or the five-minute backstop: its next tick publishes again.
    var pod = new Pod(Guid.CreateVersion7());
    await _registerSupportingMapAsync(pod.InstanceId);
    var worker = _workerFor(pod);
    var first = _signal<PartitionAssignerEvaluation>(h => worker.OnEvaluated += h);
    await worker.StartAsync(cancellationToken);
    try {
      await first.WaitAsync(_signalDeadline, cancellationToken);
      var before = await _ownershipOfAsync(pod.InstanceId);
      var again = _signal<PartitionAssignment>(h => worker.OnPublished += h);
      await _execAsync("""
        DELETE FROM wh_published_partition_assignment;
        DELETE FROM wh_partition_ownership;
        DELETE FROM wh_settings WHERE setting_key = 'partition_ownership_mode'
        """);
      var removed = await _ownershipOfAsync(pod.InstanceId);
      var republished = await again.WaitAsync(_signalDeadline, cancellationToken);
      var settled = _signal<PartitionAssignerEvaluation>(h => worker.OnEvaluated += h);
      await settled.WaitAsync(_signalDeadline, cancellationToken);
      var after = await _ownershipOfAsync(pod.InstanceId);

      await Assert.That(before).IsEqualTo((true, true, (long)PartitionMap.PARTITION_COUNT));
      await Assert.That(removed).IsEqualTo((false, false, 0L));
      await Assert.That(republished.Members).IsEquivalentTo([pod.InstanceId]);
      await Assert.That(after).IsEqualTo((true, true, (long)PartitionMap.PARTITION_COUNT))
        .Because("the lone instance has a valid map, the switch and every partition back within a tick");
    } finally {
      await worker.StopAsync(CancellationToken.None);
    }
  }

  [Test]
  [Timeout(120000)]
  public async Task AnInstanceStartingOnADatabaseWhoseMapNamesAGoneInstance_PublishesOnItsFirstTenure_AndOwnsEveryPartitionAsync(
      CancellationToken cancellationToken) {
    // #2873: a host restarted against the same database. The map, the ownership and the role are its predecessor's,
    // which stopped and is gone. The new instance is the first and only one: it publishes a valid map on its first
    // tenure and owns every partition at once, a sole holder with no peer to wait for.
    var gone = new Pod(Guid.CreateVersion7());
    await _registerSupportingMapAsync(gone.InstanceId);
    var previous = _workerFor(gone);
    var previousEvaluated = _signal<PartitionAssignerEvaluation>(h => previous.OnEvaluated += h);
    await previous.StartAsync(cancellationToken);
    await previousEvaluated.WaitAsync(_signalDeadline, cancellationToken);
    await previous.StopAsync(CancellationToken.None);
    await _execAsync($"DELETE FROM wh_service_instances WHERE instance_id = '{gone.InstanceId}'");

    var pod = new Pod(Guid.CreateVersion7());
    await _registerSupportingMapAsync(pod.InstanceId);
    var worker = _workerFor(pod);
    var published = _signal<PartitionAssignment>(h => worker.OnPublished += h);
    var evaluated = _signal<PartitionAssignerEvaluation>(h => worker.OnEvaluated += h);
    await worker.StartAsync(cancellationToken);
    try {
      var assignment = await published.WaitAsync(_signalDeadline, cancellationToken);
      await evaluated.WaitAsync(_signalDeadline, cancellationToken);
      var owned = await _ownershipOfAsync(pod.InstanceId);

      await Assert.That(assignment.Members).IsEquivalentTo([pod.InstanceId]);
      await Assert.That(owned).IsEqualTo((true, true, (long)PartitionMap.PARTITION_COUNT))
        .Because("the gone predecessor finishes nothing, so its partitions are flipped on the publishing tick");
    } finally {
      await worker.StopAsync(CancellationToken.None);
    }
  }
}
