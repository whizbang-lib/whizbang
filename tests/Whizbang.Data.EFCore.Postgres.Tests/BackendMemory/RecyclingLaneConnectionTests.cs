// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.BackendMemory;

/// <summary>
/// A lane slot's connection against a real server: unpooled and named for its slot, closed after heavy work so the
/// backend that cached the maintenance functions exits, kept across a light loop's cycles, and recycled at its cap.
/// </summary>
[Category("Shard4")]
[NotInParallel("backend-memory")] // waits on the slot's backend in the server's pg_stat_activity, which the memory cases also read
public class RecyclingLaneConnectionTests : EFCoreTestBase {
  private const string SLOT = "maintenance-heavy";

  [Test]
  public async Task TheSlot_OpensOneUnpooledBackend_NamedForTheSlot_AndKeepsItAcrossAcquiresAsync(CancellationToken cancellationToken) {
    await using var slot = _slot(LaneConnectionRecycleSettings.Default, new FakeTimeProvider());

    var first = await slot.AcquireAsync(cancellationToken);
    var pid = await _pidAsync(first, cancellationToken);
    var again = await slot.AcquireAsync(cancellationToken);

    await Assert.That(again).IsSameReferenceAs(first);
    await Assert.That(new NpgsqlConnectionStringBuilder(slot.ConnectionString).Pooling).IsFalse()
      .Because("a pooled connection's close returns it to the pool, and the backend keeps everything it cached");
    await Assert.That(await _applicationNameAsync(pid, cancellationToken)).EndsWith("-" + SLOT);
  }

  [Test]
  public async Task AHeavyCycle_EndsTheBackendThatRanIt_AndTheNextCycleStartsWithNothingCachedAsync(CancellationToken cancellationToken) {
    await using var slot = _slot(LaneConnectionRecycleSettings.Default, new FakeTimeProvider());
    var connection = await slot.AcquireAsync(cancellationToken);
    var heavyPid = await _pidAsync(connection, cancellationToken);
    await _maintenanceOnAsync(connection, cancellationToken);
    var ran = await BackendMemorySnapshot.ReadAsync(connection, cancellationToken);
    await Assert.That(ran.CompiledFunctions().ContainsKey("wh_perform_maintenance")).IsTrue()
      .Because("the cycle ran the maintenance pass on this backend");

    var recycled = await slot.EndCycleAsync(heavyCycleEnded: true);
    await _waitUntilGoneAsync(heavyPid, cancellationToken);
    var next = await slot.AcquireAsync(cancellationToken);
    var fresh = await BackendMemorySnapshot.ReadAsync(next, cancellationToken);

    await Assert.That(recycled).IsTrue();
    await Assert.That(slot.Recycles).IsEqualTo(1);
    await Assert.That(fresh.Pid).IsNotEqualTo(heavyPid);
    await Assert.That(fresh.CompiledFunctions().ContainsKey("wh_perform_maintenance")).IsFalse()
      .Because("the backend that cached the maintenance pass exited; the next cycle's backend starts empty");
    await Assert.That(fresh.TotalBytes).IsLessThan(ran.TotalBytes / 2);
  }

  [Test]
  public async Task ALightCycle_KeepsAYoungConnection_AndTheCapRecyclesItAsync(CancellationToken cancellationToken) {
    var clock = new FakeTimeProvider();
    await using var slot = _slot(new LaneConnectionRecycleSettings(true, TimeSpan.FromMinutes(10)), clock);
    var pid = await _pidAsync(await slot.AcquireAsync(cancellationToken), cancellationToken);

    var keptYoung = await slot.EndCycleAsync(heavyCycleEnded: false);
    var stillPid = await _pidAsync(await slot.AcquireAsync(cancellationToken), cancellationToken);
    clock.Advance(TimeSpan.FromMinutes(10));
    var recycledOld = await slot.EndCycleAsync(heavyCycleEnded: false);
    var nextPid = await _pidAsync(await slot.AcquireAsync(cancellationToken), cancellationToken);

    await Assert.That(keptYoung).IsFalse().Because("a light loop must not reconnect every time it runs");
    await Assert.That(stillPid).IsEqualTo(pid);
    await Assert.That(recycledOld).IsTrue();
    await Assert.That(nextPid).IsNotEqualTo(pid);
  }

  [Test]
  public async Task AnEndedCycleWithNothingOpen_AndRecyclingOff_CloseNothingAsync(CancellationToken cancellationToken) {
    await using var slot = _slot(new LaneConnectionRecycleSettings(false, TimeSpan.Zero), new FakeTimeProvider());

    var nothingOpen = await slot.EndCycleAsync(heavyCycleEnded: true);
    var pid = await _pidAsync(await slot.AcquireAsync(cancellationToken), cancellationToken);
    var off = await slot.EndCycleAsync(heavyCycleEnded: true);

    await Assert.That(nothingOpen).IsFalse();
    await Assert.That(off).IsFalse();
    await Assert.That(await _pidAsync(await slot.AcquireAsync(cancellationToken), cancellationToken)).IsEqualTo(pid);
    await Assert.That(slot.Recycles).IsEqualTo(0);
  }

  [Test]
  public async Task Release_ClosesTheConnection_AndTheNextAcquireOpensAFreshOne_AndDisposeRefusesMoreAsync(CancellationToken cancellationToken) {
    var configured = 0;
    var slot = new RecyclingLaneConnection(ConnectionString, SLOT, new LaneConnectionRecyclePolicy(LaneConnectionRecycleSettings.Default),
      new FakeTimeProvider(), builder => {
        configured++;
        builder.ConfigureJsonOptions(JsonContextRegistry.CreateCombinedOptions());
      });
    var first = await slot.AcquireAsync(cancellationToken);
    var pid = await _pidAsync(first, cancellationToken);

    await slot.ReleaseAsync();
    await slot.ReleaseAsync();
    var second = await slot.AcquireAsync(cancellationToken);
    var secondPid = await _pidAsync(second, cancellationToken);
    await slot.DisposeAsync();
    await slot.DisposeAsync();

    await Assert.That(first.State).IsEqualTo(System.Data.ConnectionState.Closed);
    await Assert.That(secondPid).IsNotEqualTo(pid);
    await Assert.That(second.State).IsEqualTo(System.Data.ConnectionState.Closed);
    await Assert.That(configured).IsEqualTo(1).Because("the slot builds its data source once and opens every connection from it");
    await Assert.That(async () => await slot.AcquireAsync(cancellationToken)).Throws<ObjectDisposedException>();
  }

  /// <summary>
  /// #2910: a connection the slot handed out can be closed under it (a retrying EF Core execution strategy closes a
  /// broken one and reopens it itself, then closes what it opened). The next acquire replaces a connection that is not
  /// open, so a cycle never starts on a dead one; and the role-loss release closes the connection without awaiting.
  /// </summary>
  [Test]
  public async Task AConnectionClosedUnderTheSlot_IsReplacedOnTheNextAcquire_AndReleaseClosesItAtOnceAsync(CancellationToken cancellationToken) {
    await using var slot = _slot(LaneConnectionRecycleSettings.Default, new FakeTimeProvider());
    await Assert.That(slot.HoldsConnection).IsFalse();
    var first = await slot.AcquireAsync(cancellationToken);
    var pid = await _pidAsync(first, cancellationToken);
    await first.CloseAsync();

    var second = await slot.AcquireAsync(cancellationToken);
    var secondPid = await _pidAsync(second, cancellationToken);
    await Assert.That(second).IsNotSameReferenceAs(first);
    await Assert.That(secondPid).IsNotEqualTo(pid);
    await Assert.That(slot.HoldsConnection).IsTrue();

#pragma warning disable S6966 // the synchronous release is what the role-loss path calls, so it is the one under test
    slot.Release();
    slot.Release();
#pragma warning restore S6966
    await _waitUntilGoneAsync(secondPid, cancellationToken);
    await Assert.That(slot.HoldsConnection).IsFalse();
    await Assert.That(second.State).IsEqualTo(System.Data.ConnectionState.Closed);
  }

  [Test]
  public async Task TheSlotsConnectionString_IsUnpooled_AndSuffixesTheApplicationNameAsync() {
    var named = new NpgsqlConnectionStringBuilder(
      RecyclingLaneConnection.ShapeConnectionString("Host=h;Database=d;Application Name=svc;Pooling=true", "maintenance-light"));
    var unnamed = new NpgsqlConnectionStringBuilder(RecyclingLaneConnection.ShapeConnectionString("Host=h;Database=d", "maintenance-light"));

    await Assert.That(named.Pooling).IsFalse();
    await Assert.That(named.ApplicationName).IsEqualTo("svc-maintenance-light");
    await Assert.That(unnamed.ApplicationName).IsEqualTo("whizbang-maintenance-light");
    await Assert.That(() => RecyclingLaneConnection.ShapeConnectionString(" ", "x")).Throws<ArgumentException>();
    await Assert.That(() => RecyclingLaneConnection.ShapeConnectionString("Host=h", " ")).Throws<ArgumentException>();
  }

  [Test]
  public async Task TheSlot_RefusesNoPolicyOrClockAsync() {
    await Assert.That(() => new RecyclingLaneConnection(ConnectionString, SLOT, null!, new FakeTimeProvider()))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new RecyclingLaneConnection(ConnectionString, SLOT, new LaneConnectionRecyclePolicy(LaneConnectionRecycleSettings.Default), null!))
      .Throws<ArgumentNullException>();
  }

  private RecyclingLaneConnection _slot(LaneConnectionRecycleSettings settings, TimeProvider clock) =>
    new(ConnectionString, SLOT, new LaneConnectionRecyclePolicy(settings), clock);

  private static async Task _maintenanceOnAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    var options = new DbContextOptionsBuilder<WorkCoordinationDbContext>()
      .UseNpgsql(connection, npgsql => npgsql.UseWhizbangFunctions())
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;
    await using var context = new WorkCoordinationDbContext(options);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, JsonContextRegistry.CreateCombinedOptions());
    _ = await coordinator.PerformMaintenanceAsync(cancellationToken);
  }

  private static async Task<int> _pidAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand("SELECT pg_backend_pid()", connection);
    return (int)(await cmd.ExecuteScalarAsync(cancellationToken))!;
  }

  private async Task<string> _applicationNameAsync(int pid, CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await using var cmd = new NpgsqlCommand("SELECT application_name FROM pg_stat_activity WHERE pid = @pid", conn);
    cmd.Parameters.AddWithValue(nameof(pid), pid);
    return (string)(await cmd.ExecuteScalarAsync(cancellationToken))!;
  }

  // The backend exits once the server reads the client's terminate message; pg_stat_activity is where that
  // transition shows, so the wait is on it (bounded by the test's own timeout), never on a delay.
  private async Task _waitUntilGoneAsync(int pid, CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await using var cmd = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE pid = @pid", conn);
    cmd.Parameters.AddWithValue(nameof(pid), pid);
    while ((long)(await cmd.ExecuteScalarAsync(cancellationToken))! > 0) {
      cancellationToken.ThrowIfCancellationRequested();
    }
  }
}
