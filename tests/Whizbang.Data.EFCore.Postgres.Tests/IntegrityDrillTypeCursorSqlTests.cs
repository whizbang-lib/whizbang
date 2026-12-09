// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2966: where a stream-level walk of an audit window stopped at the consumer's page budget is kept per (origin, window
/// start, type), so a walk resumes after the smallest cursor of its own types, or from the window's first stream when one
/// of them has none. The drilled types rotate across audits; a cursor kept for the window alone handed one set of types
/// the point another set stopped at, past streams it never compared.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1174_EachTypesWalkResumesWhereItsOwnStopped.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#each-types-walk-resumes-where-its-own-stopped</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityDrillTypeCursorSqlTests : EFCoreTestBase {
  private const string TYPE_A = "Contracts.TypeA";
  private const string TYPE_B = "Contracts.TypeB";
  private static readonly DateTimeOffset _t0 = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
  private readonly List<WorkCoordinationDbContext> _contexts = [];

  [Test]
  public async Task Take_ACursorKeptForAnotherType_IsNotHandedToThisTypesWalkAsync() {
    IWorkCoordinator coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;

    await coordinator.IntegritySaveDrillCursorAsync(origin, 100, [TYPE_A], TrackedGuid.New().Value, _t0);

    await Assert.That(await coordinator.IntegrityTakeDrillCursorAsync(origin, 100, [TYPE_B])).IsNull()
      .Because("TypeB's streams before where TypeA's walk stopped were never compared");
  }

  [Test]
  public async Task Take_ATypesOwnCursor_ReturnsItOnce_ThenNothingAsync() {
    IWorkCoordinator coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var cursor = TrackedGuid.New().Value;

    await coordinator.IntegritySaveDrillCursorAsync(origin, 100, [TYPE_A, TYPE_B], cursor, _t0);
    var first = await coordinator.IntegrityTakeDrillCursorAsync(origin, 100, [TYPE_A, TYPE_B]);
    var second = await coordinator.IntegrityTakeDrillCursorAsync(origin, 100, [TYPE_A, TYPE_B]);

    await Assert.That(first).IsEqualTo(cursor);
    await Assert.That(second).IsNull().Because("a cursor is used once");
  }

  [Test]
  public async Task Take_TypesStoppedAtDifferentPoints_ResumeAfterTheSmallestAsync() {
    IWorkCoordinator coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var (low, high) = await _orderedAsync(Guid.Parse("00000000-0000-0000-0000-000000000001"), Guid.Parse("ffffffff-0000-0000-0000-000000000000"));

    await coordinator.IntegritySaveDrillCursorAsync(origin, 100, [TYPE_A], high, _t0);
    await coordinator.IntegritySaveDrillCursorAsync(origin, 100, [TYPE_B], low, _t0);

    await Assert.That(await coordinator.IntegrityTakeDrillCursorAsync(origin, 100, [TYPE_A, TYPE_B])).IsEqualTo(low)
      .Because("TypeB compared only as far as its own cursor; TypeA compares some streams again, and nothing is skipped");
  }

  [Test]
  public async Task Take_AWalkWithATypeThatHasNoCursor_StartsFromTheFirstStream_AndTakesTheOthersAsync() {
    IWorkCoordinator coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    await coordinator.IntegritySaveDrillCursorAsync(origin, 100, [TYPE_A], TrackedGuid.New().Value, _t0);

    var taken = await coordinator.IntegrityTakeDrillCursorAsync(origin, 100, [TYPE_A, TYPE_B]);

    await Assert.That(taken).IsNull();
    await Assert.That(await coordinator.IntegrityTakeDrillCursorAsync(origin, 100, [TYPE_A])).IsNull()
      .Because("the walk from the first stream covers TypeA's streams too, so its cursor is used up");
  }

  [Test]
  public async Task Save_AgainForATypeAndWindow_KeepsTheLaterCursor_AndTheWindowsAreKeptApartAsync() {
    IWorkCoordinator coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var (later, other) = (TrackedGuid.New().Value, TrackedGuid.New().Value);

    await coordinator.IntegritySaveDrillCursorAsync(origin, 100, [TYPE_A], TrackedGuid.New().Value, _t0);
    await coordinator.IntegritySaveDrillCursorAsync(origin, 100, [TYPE_A, TYPE_A], later, _t0.AddMinutes(1));
    await coordinator.IntegritySaveDrillCursorAsync(origin, 600, [TYPE_A], other, _t0);

    await Assert.That(await coordinator.IntegrityTakeDrillCursorAsync(origin, 100, [TYPE_A])).IsEqualTo(later);
    await Assert.That(await coordinator.IntegrityTakeDrillCursorAsync(origin, 600, [TYPE_A])).IsEqualTo(other);
  }

  [Test]
  public async Task Save_ForgetsTheOriginsCursorsOfWindowsBelowItsSealAsync() {
    IWorkCoordinator coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    await coordinator.IntegritySaveDrillCursorAsync(origin, 100, [TYPE_A], TrackedGuid.New().Value, _t0);
    await coordinator.AdvanceIntegritySealAsync(origin, 500);

    await coordinator.IntegritySaveDrillCursorAsync(origin, 600, [TYPE_A], TrackedGuid.New().Value, _t0.AddMinutes(1));

    await Assert.That(await _rowsAsync(origin, 100)).IsEqualTo(0L)
      .Because("the seal passed that window, so it is never audited again and its cursors are dead");
  }

  [Test]
  public async Task Forget_AnOriginNoLongerAudited_ForgetsItsPerTypeCursorsAsync() {
    IWorkCoordinator coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    await coordinator.AdvanceIntegritySealAsync(origin, 50);
    await coordinator.IntegritySaveDrillCursorAsync(origin, 100, [TYPE_A], TrackedGuid.New().Value, _t0);
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.OpenAsync();
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT count(*) FROM wh_integrity_forget_unaudited_origins(NOW() + INTERVAL '1 day')";
      await cmd.ExecuteScalarAsync();
    }

    await Assert.That(await _rowsAsync(origin, 100)).IsEqualTo(0L)
      .Because("a returning origin starts fresh: a cursor left behind would skip its window's first streams");
  }

  [Test]
  public async Task Cursor_UnreachableStore_TakesNothing_AndKeepingDoesNotThrowAsync() {
    IWorkCoordinator coordinator = _coordinator();
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.OpenAsync();
      await using var drop = conn.CreateCommand();
      drop.CommandText = "DROP TABLE wh_integrity_drill_type_cursors";
      await drop.ExecuteNonQueryAsync();
    }
    var origin = TrackedGuid.New().Value;

    await coordinator.IntegritySaveDrillCursorAsync(origin, 100, [TYPE_A], TrackedGuid.New().Value, _t0);
    var taken = await coordinator.IntegrityTakeDrillCursorAsync(origin, 100, [TYPE_A]);

    await Assert.That(taken).IsNull().Because("a failure is logged and the walk starts from the window's first stream");
  }

  [Test]
  public async Task Cursor_WhenTheHostStops_PropagatesTheCancellationAsync() {
    IWorkCoordinator coordinator = _coordinator();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();
    var origin = TrackedGuid.New().Value;

    await Assert.That(async () => await coordinator.IntegrityTakeDrillCursorAsync(origin, 100, [TYPE_A], stopping.Token))
      .Throws<OperationCanceledException>();
    await Assert.That(async () => await coordinator.IntegritySaveDrillCursorAsync(
      origin, 100, [TYPE_A], TrackedGuid.New().Value, _t0, stopping.Token)).Throws<OperationCanceledException>();
  }

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    return new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
  }

  // The two ids in the store's uuid order: the order the origin pages streams in.
  private async Task<(Guid Low, Guid High)> _orderedAsync(Guid a, Guid b) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT $1::uuid < $2::uuid";
    cmd.Parameters.Add(new NpgsqlParameter { Value = a });
    cmd.Parameters.Add(new NpgsqlParameter { Value = b });
    return (bool)(await cmd.ExecuteScalarAsync())! ? (a, b) : (b, a);
  }

  private async Task<long> _rowsAsync(Guid origin, long since) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM wh_integrity_drill_type_cursors WHERE origin_service_id = $1 AND window_since = $2";
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    cmd.Parameters.Add(new NpgsqlParameter { Value = since });
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }
}
