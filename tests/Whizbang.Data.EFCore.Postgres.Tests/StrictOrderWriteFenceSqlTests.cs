// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2788, strict order (<see cref="PerspectiveOrderGuarantee.NeverShowsStaleOrder"/>): a row write carries the cursor
/// generation the worker read, and checks it in its own statement. A write whose cursor moved on (a writer asked for a
/// rewind meanwhile) lands nowhere, on every write path: the set-based sink (insert, update and purge), the per-pair
/// upsert, and the Entity Framework write. A write with no fence in scope is written exactly as before.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
[Category("Shard5")]
public class StrictOrderWriteFenceSqlTests : EFCoreTestBase {
  private const string ACTION_TABLE = "wh_per_action_test";
  private const string PERSPECTIVE = "strict_order_probe";

  [Test]
  public async Task TheSink_AStaleFence_LandsNowhere_ACurrentOne_AndAnUnfencedOne_AreWrittenAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (stale, current, unfenced) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    await _cursorAsync(conn, stale, generation: 2);
    await _cursorAsync(conn, current, generation: 2);

    PendingPerspectiveWrite[] writes = [_fenced(context, stale, 1), _fenced(context, current, 2), _write(context, unfenced)];
    var outcomes = await new EFCorePostgresPerspectiveWriteSink(context).WriteAsync(writes);

    await Assert.That(outcomes.Select(o => o.Status)).IsEquivalentTo(
      [PerspectiveWriteStatus.CursorMoved, PerspectiveWriteStatus.Written, PerspectiveWriteStatus.Written],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(await _rowExistsAsync(conn, stale)).IsFalse().Because("a write whose cursor moved on never commits");
    await Assert.That(await _rowExistsAsync(conn, current)).IsTrue();
    await Assert.That(await _rowExistsAsync(conn, unfenced)).IsTrue();
  }

  [Test]
  public async Task TheSink_AnUpdateAndAPurge_WithAStaleFence_LeaveTheRowAsItWasAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var stream = Guid.CreateVersion7();
    await _cursorAsync(conn, stream, generation: 3);
    await new EFCorePostgresPerspectiveWriteSink(context).WriteAsync([_write(context, stream)]);
    var xmin = Convert.ToInt64(await _scalarAsync(conn, $"SELECT xmin::text::bigint FROM {ACTION_TABLE}__store WHERE id = @id", ("id", stream)),
      System.Globalization.CultureInfo.InvariantCulture);

    PendingPerspectiveWrite update, purge;
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(stream, PERSPECTIVE, 1))) {
      update = _write(context, stream, PerspectiveRowVersion.Of(xmin), "stale update");
      purge = PendingPerspectiveWrite.Purge(update.Table, stream);
    }
    var updated = await new EFCorePostgresPerspectiveWriteSink(context).WriteAsync([update]);
    var purged = await new EFCorePostgresPerspectiveWriteSink(context).WriteAsync([purge]);

    await Assert.That(updated.Single().Status).IsEqualTo(PerspectiveWriteStatus.CursorMoved);
    await Assert.That(purged.Single().Status).IsEqualTo(PerspectiveWriteStatus.CursorMoved);
    await Assert.That(await _nameAsync(conn, stream)).IsEqualTo("set-based").Because("neither the update nor the purge landed");
  }

  [Test]
  public async Task ThePerPairUpsert_AStaleFenceThrows_ACurrentOneWrites_AndAPairWithNoCursorWritesAtZeroAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (stale, current, noCursor) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    await _cursorAsync(conn, stale, generation: 5);
    await _cursorAsync(conn, current, generation: 5);
    var strategy = new PostgresUpsertStrategy();

    PerspectiveCursorMovedException? thrown;
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(stale, PERSPECTIVE, 4))) {
      thrown = await Assert.ThrowsAsync<PerspectiveCursorMovedException>(() => _upsertAsync(strategy, context, stale));
    }
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(current, PERSPECTIVE, 5))) {
      await _upsertAsync(strategy, context, current);
    }
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(noCursor, PERSPECTIVE, 0))) {
      await _upsertAsync(strategy, context, noCursor);
    }

    await Assert.That(thrown!.StreamId).IsEqualTo(stale);
    await Assert.That(thrown.PerspectiveName).IsEqualTo(PERSPECTIVE);
    await Assert.That(await _rowExistsAsync(conn, stale)).IsFalse();
    await Assert.That(await _rowExistsAsync(conn, current)).IsTrue();
    await Assert.That(await _rowExistsAsync(conn, noCursor)).IsTrue().Because("a pair with no cursor yet reads generation 0");
  }

  [Test]
  public async Task TheEntityFrameworkWrite_AStaleFenceThrows_ACurrentOneWritesAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (stale, current) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _cursorAsync(conn, stale, generation: 2);
    await _cursorAsync(conn, current, generation: 2);
    var strategy = new EntityFrameworkOnlyStrategy();

    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(stale, PERSPECTIVE, 1))) {
      await Assert.ThrowsAsync<PerspectiveCursorMovedException>(() => _upsertAsync(strategy, context, stale));
    }
    context.ChangeTracker.Clear();
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(current, PERSPECTIVE, 2))) {
      await _upsertAsync(strategy, context, current);
    }

    await Assert.That(await _rowExistsAsync(conn, stale)).IsFalse();
    await Assert.That(await _rowExistsAsync(conn, current)).IsTrue();
  }

  /// <summary>
  /// The A/B: a rewind is asked for after the worker read the cursor (the receive chain declares a straggler). Under
  /// RepairsAfter (no fence) the worker's write lands, and the row shows the arrival order until the rewind repairs it;
  /// under NeverShowsStaleOrder the same write lands nowhere, so the row never shows it.
  /// </summary>
  [Test]
  public async Task AfterARewindIsAskedFor_RepairsAfterWritesTheArrivalOrderRow_NeverShowsStaleOrderWritesNothingAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (relaxed, strict) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _cursorAsync(conn, relaxed, generation: 0);
    await _cursorAsync(conn, strict, generation: 0);
    // The worker read both cursors at generation 0; then the receive chain declares a straggler on each.
    await _execAsync(conn, "UPDATE wh_perspective_cursors SET status = status | 32, rewind_flagged_at = now() WHERE perspective_name = @p AND stream_id = ANY(@s)",
      ("p", PERSPECTIVE), ("s", new[] { relaxed, strict }));
    var strategy = new PostgresUpsertStrategy();

    await _upsertAsync(strategy, context, relaxed);
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(strict, PERSPECTIVE, 0))) {
      await Assert.ThrowsAsync<PerspectiveCursorMovedException>(() => _upsertAsync(strategy, context, strict));
    }

    await Assert.That(await _rowExistsAsync(conn, relaxed)).IsTrue().Because("RepairsAfter shows the arrival-order fold until the rewind");
    await Assert.That(await _rowExistsAsync(conn, strict)).IsFalse().Because("NeverShowsStaleOrder never commits it");
  }

  /// <summary>
  /// A strict write whose hold cannot be taken for any other reason (here a read-only transaction, 25006, which the
  /// existing write fence also met) is a failed write on every route, never a written one, and lands nothing.
  /// </summary>
  [Test]
  public async Task AStrictWriteWhoseHoldFailsForAnotherReason_IsAFailedWriteOnEveryRoute_NeverAWrittenOneAsync() {
    await using var conn = await _openAsync();
    var (sinkRow, pairRow, trackedRow) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var stream in new[] { sinkRow, pairRow, trackedRow }) {
      await _cursorAsync(conn, stream, generation: 2);
    }

    var sinkStatus = await _readOnlyAsync(async context =>
      (await new EFCorePostgresPerspectiveWriteSink(context).WriteAsync([_fenced(context, sinkRow, 2)])).Single());
    var pairFailure = await _readOnlyFailureAsync(context => _fencedUpsertAsync(new PostgresUpsertStrategy(), context, pairRow, 2));
    var trackedFailure = await _readOnlyFailureAsync(context => _fencedUpsertAsync(new EntityFrameworkOnlyStrategy(), context, trackedRow, 2));

    await Assert.That(sinkStatus.Status).IsEqualTo(PerspectiveWriteStatus.Failed);
    await Assert.That((sinkStatus.Error as PostgresException)?.SqlState).IsEqualTo("25006");
    await Assert.That(pairFailure?.SqlState).IsEqualTo("25006");
    await Assert.That(trackedFailure?.SqlState).IsEqualTo("25006");
    foreach (var stream in new[] { sinkRow, pairRow, trackedRow }) {
      await Assert.That(await _rowExistsAsync(conn, stream)).IsFalse();
    }
  }

  /// <summary>
  /// The per-stream store's purge carries the fence too, in its own transaction or the caller's: a stale one throws and
  /// leaves the row, a current one removes it.
  /// </summary>
  [Test]
  public async Task TheStoresPurge_WithAStaleFence_LeavesTheRow_AndACurrentOneRemovesIt_InItsOwnTransactionOrTheCallersAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (stale, current, callers) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    await new EFCorePostgresPerspectiveWriteSink(context).WriteAsync([_write(context, stale), _write(context, current), _write(context, callers)]);
    foreach (var stream in new[] { stale, current, callers }) {
      await _cursorAsync(conn, stream, generation: 2);
    }
    var store = new EFCorePostgresPerspectiveStore<ActionTestModel>(context, ACTION_TABLE, new PostgresUpsertStrategy());

    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(stale, PERSPECTIVE, 1))) {
      await Assert.ThrowsAsync<PerspectiveCursorMovedException>(() => store.PurgeAsync(stale));
    }
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(current, PERSPECTIVE, 2))) {
      await store.PurgeAsync(current);
    }
    await using (var transaction = await context.Database.BeginTransactionAsync()) {
      using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(callers, PERSPECTIVE, 2))) {
        await store.PurgeAsync(callers);
      }
      await transaction.CommitAsync();
    }

    await Assert.That(await _rowExistsAsync(conn, stale)).IsTrue().Because("a purge whose cursor moved on never commits");
    await Assert.That(await _rowExistsAsync(conn, current)).IsFalse();
    await Assert.That(await _rowExistsAsync(conn, callers)).IsFalse();
  }

  [Test]
  public async Task TheSinksPurge_OfAFencedAndAnUnfencedRowInOneStatement_RemovesBothAsync() {
    await using var conn = await _openAsync();
    await using var context = CreateDbContext();
    var (fenced, unfenced) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var sink = new EFCorePostgresPerspectiveWriteSink(context);
    var written = _write(context, fenced);
    await sink.WriteAsync([written, _write(context, unfenced)]);
    await _cursorAsync(conn, fenced, generation: 3);

    PendingPerspectiveWrite fencedPurge;
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(fenced, PERSPECTIVE, 3))) {
      fencedPurge = PendingPerspectiveWrite.Purge(written.Table, fenced);
    }
    var outcomes = await sink.WriteAsync([fencedPurge, PendingPerspectiveWrite.Purge(written.Table, unfenced)]);

    await Assert.That(outcomes.Select(o => o.Status)).IsEquivalentTo([PerspectiveWriteStatus.Written, PerspectiveWriteStatus.Written])
      .Because(string.Join("; ", outcomes.Select(o => $"{o.Status} {o.Error?.Message}")));
    await Assert.That(await _rowExistsAsync(conn, fenced)).IsFalse();
    await Assert.That(await _rowExistsAsync(conn, unfenced)).IsFalse().Because("a row with no fence binds none and is purged as before");
  }

  // ===== Helpers =====

  private sealed class EntityFrameworkOnlyStrategy : PostgresUpsertStrategy {
    protected override bool UsesAtomicUpsert => false;
  }

  private static Task _upsertAsync(PostgresUpsertStrategy strategy, DbContext context, Guid id) =>
    strategy.UpsertPerspectiveRowAsync(
      context, ACTION_TABLE, id, new ActionTestModel { Id = id, Name = "per-pair", Value = 1 }, _meta(), new PerspectiveScope());

  private static async Task _fencedUpsertAsync(PostgresUpsertStrategy strategy, DbContext context, Guid id, long generation) {
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(id, PERSPECTIVE, generation))) {
      await _upsertAsync(strategy, context, id);
    }
  }

  // Runs the write inside a transaction the test made read-only, as a pooler or a failover can hand one out.
  private async Task<T> _readOnlyAsync<T>(Func<DbContext, Task<T>> write) {
    await using var context = CreateDbContext();
    await using var transaction = await context.Database.BeginTransactionAsync();
    await context.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
    return await write(context);
  }

  private async Task<PostgresException?> _readOnlyFailureAsync(Func<DbContext, Task> write) {
    try {
      await _readOnlyAsync(async context => {
        await write(context);
        return 0;
      });
      return null;
    } catch (PostgresException failure) {
      return failure;
    }
  }

  private static PendingPerspectiveWrite _fenced(DbContext context, Guid id, long generation) {
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(id, PERSPECTIVE, generation))) {
      return _write(context, id);
    }
  }

  private static PendingPerspectiveWrite _write(DbContext context, Guid id) => _write(context, id, PerspectiveRowVersion.Absent, "set-based");

  private static PendingPerspectiveWrite _write(DbContext context, Guid id, PerspectiveRowVersion version, string name) =>
    new PostgresUpsertStrategy().PreparePendingWrite(context, new BaseUpsertStrategy.UpsertRowArgs<ActionTestModel>(ACTION_TABLE, id,
      new ActionTestModel { Id = id, Name = name, Value = 1 }, _meta(), new PerspectiveScope(), null, false, version))!;

  private static PerspectiveMetadata _meta() => new() {
    EventType = "StrictOrderTestEvent",
    EventId = Guid.CreateVersion7().ToString("D"),
    Timestamp = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc),
  };

  private static async Task _cursorAsync(NpgsqlConnection conn, Guid stream, long generation) {
    await _execAsync(conn, "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, status) VALUES (@s, @p, 2)",
      ("s", stream), ("p", PERSPECTIVE));
    await _execAsync(conn, "UPDATE wh_perspective_cursors SET generation = @g WHERE stream_id = @s AND perspective_name = @p",
      ("g", generation), ("s", stream), ("p", PERSPECTIVE));
  }

  private static async Task<bool> _rowExistsAsync(NpgsqlConnection conn, Guid id) =>
    (long)(await _scalarAsync(conn, $"SELECT count(*) FROM {ACTION_TABLE} WHERE id = @id", ("id", id)))! > 0;

  private static async Task<string?> _nameAsync(NpgsqlConnection conn, Guid id) =>
    await _scalarAsync(conn, $"SELECT data->>'Name' FROM {ACTION_TABLE} WHERE id = @id", ("id", id)) as string;

  private static async Task<object?> _scalarAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return await cmd.ExecuteScalarAsync();
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }
}
