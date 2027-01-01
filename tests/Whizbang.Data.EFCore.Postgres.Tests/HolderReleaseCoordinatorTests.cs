// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Serialization;
using Whizbang.Data.Postgres.Notifications;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The callers of the one release function ring what it queued (#2958): the EF Core coordinator's safety sweep,
/// handover acknowledgement and deregistration, and the assigner store's deadline sweep each watch for the queued
/// doorbell and ring it after the call commits, so the instance that may now claim the released work hears one
/// 'orphan' wake. The ring is lossy by design; these tests prove only that a ring is sent when one was queued.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#the-safety-sweep</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgPartitionAssignmentStore.cs</code-under-test>
[Category("Shard5")]
public class HolderReleaseCoordinatorTests : EFCoreTestBase {
  [Test]
  public async Task ReleaseLapsedLeases_ThroughTheCoordinator_ReleasesTheStray_AndTheOwnerHearsItAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await HeartbeatAsync(conn, C);
    var stray = await HoldAsync(conn, C, MOVED, leaseAge: TimeSpan.FromMinutes(20));
    var coordinator = _coordinator();

    var (released, heard) = await _listenAsync(B, () => ((IWorkCoordinator)coordinator).ReleaseLapsedLeasesAsync(TimeSpan.FromMinutes(10)));

    await Assert.That(released).IsEqualTo(3);
    await Assert.That((await InboxAsync(conn, stray.Inbox)).Holder).IsNull();
    await Assert.That(heard).IsEquivalentTo(["orphan"]);
    await Assert.That(await ScalarAsync<bool>(conn, "SELECT wh_lapsed_lease_sweep_is_fresh()")).IsTrue();
  }

  [Test]
  public async Task ReleaseLapsedLeases_WithNothingToRelease_RingsNothingAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    var coordinator = _coordinator();

    var (released, heard) = await _listenAsync(B, () => ((IWorkCoordinator)coordinator).ReleaseLapsedLeasesAsync(TimeSpan.FromMinutes(10)));

    await Assert.That(released).IsEqualTo(0);
    await Assert.That(heard).IsEmpty();
  }

  [Test]
  public async Task AcknowledgeHandover_ThroughTheCoordinator_TheNewOwnerHearsItAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    await PublishAsync(conn, role, [A, B]);
    var epoch = await EpochAsync(conn, MOVED);
    var coordinator = _coordinator();

    var (flipped, heard) = await _listenAsync(B, () => coordinator.AcknowledgeHandoverAsync(A, [new PartitionHandover(MOVED, epoch, B)]));

    await Assert.That(flipped).IsEquivalentTo([MOVED]);
    await Assert.That(heard).IsEquivalentTo(["orphan"]);
  }

  [Test]
  public async Task Deregister_ThroughTheCoordinator_TheOwnerOfWhatItReleasedHearsItAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await HeartbeatAsync(conn, C);
    var held = await HoldAsync(conn, C, MOVED);
    var coordinator = _coordinator();

    var (_, heard) = await _listenAsync(B, async () => {
      await coordinator.DeregisterInstanceAsync(C);
      return 0;
    });

    await Assert.That((await InboxAsync(conn, held.Inbox)).Holder).IsNull();
    await Assert.That(heard).IsEquivalentTo(["orphan"]);
  }

  [Test]
  public async Task CompleteExpiredHandovers_ThroughTheAssignerStore_TheNewOwnerHearsItAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    await PublishAsync(conn, role, [A, B]);
    await MakeHandoverDueAsync(conn, MOVED);
    // #3004: more rows than one batch, so the store has the rest to finish.
    await ExecAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('bulk_writer_batch_rows', '1', 'integer', 'test')
      """);
    for (var i = 0; i < 3; i++) {
      _ = await HoldAsync(conn, A, MOVED);
    }
    await ExecAsync(conn, "UPDATE wh_outbox SET intake_owner = @a; UPDATE wh_inbox_state SET intake_owner = @a", ("a", A));
    var store = new PgPartitionAssignmentStore(
      Options.Create(new WhizbangNotificationOptions { DirectConnectionString = ConnectionString, SignalingMode = WorkSignalingMode.ListenNotify }),
      new ConfigurationBuilder().AddInMemoryCollection([]).Build());

    var (flipped, heard) = await _listenAsync(B, () => store.CompleteExpiredHandoversAsync(A, role, CancellationToken.None));

    await Assert.That(flipped).IsEqualTo(1);
    await Assert.That(heard).IsEquivalentTo(["orphan"]);
    await Assert.That(await ScalarAsync<long>(conn,
      "SELECT (SELECT count(*) FROM wh_outbox WHERE intake_owner = @b) + (SELECT count(*) FROM wh_inbox_state WHERE intake_owner = @b)", ("b", B)))
      .IsEqualTo(6L).Because("the flip's rewrite is finished, batch after batch, before the new owner is rung");
  }

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator() =>
    new(CreateDbContext(), JsonContextRegistry.CreateCombinedOptions());

  /// <summary>
  /// Runs <paramref name="call"/> while a separate session listens on <paramref name="instance"/>'s work channel, and
  /// returns what the call returned and the payloads the listener heard. A ring is sent after the call's commit, before
  /// it returns, so one round trip on the listener afterwards delivers it.
  /// </summary>
  private async Task<(T Result, List<string> Heard)> _listenAsync<T>(Guid instance, Func<Task<T>> call) {
    await using var listener = await OpenAsync(ConnectionString);
    var heard = new List<string>();
    var channel = $"wh_work_i_{instance}";
    listener.Notification += (_, e) => {
      if (e.Channel == channel) {
        heard.Add(e.Payload);
      }
    };
    await ExecAsync(listener, $"LISTEN \"{channel}\"");
    var result = await call();
    await ExecAsync(listener, "SELECT 1");
    return (result, heard);
  }
}
