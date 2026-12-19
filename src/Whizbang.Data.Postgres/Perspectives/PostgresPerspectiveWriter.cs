// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Perspectives;

/// <summary>
/// Writes a batch of pending perspective writes on one connection: grouped by table and statement shape, one
/// statement per group, with each row's outcome told apart the way the per-stream write tells it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Outcomes.</b> A row the statement returned was written. A row an upsert did not return was refused by the
/// ordering guard. A row an insert or an update did not return is explained by one read of the group's versions:
/// an update whose row is still at the version the apply read was refused by the guard, and anything else (the
/// row moved, or vanished, or an insert found one) is a conflict, as the per-stream write reports it.
/// </para>
/// <para>
/// <b>Failure isolation.</b> A statement the database rejects (a constraint, a value a column cannot take) or a
/// value Npgsql cannot bind is split in halves until the rejected rows stand alone; those are failed and every
/// other row is written. Inside a transaction each attempt runs under a savepoint, so a rejected attempt leaves the
/// transaction usable. Any other error (a broken connection, a cancellation) is not about a row and propagates.
/// </para>
/// <para>
/// <b>Order.</b> Two writes of the same row in one batch go in separate rounds, in batch order, because one
/// statement cannot affect a row twice.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/write-modes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SetBasedPerspectiveWriteSinkTests.cs</tests>
internal static class PostgresPerspectiveWriter {
  /// <summary>The parameters one statement may bind. The protocol allows 65535.</summary>
  internal const int MAX_PARAMETERS = 65_000;

  private const string SAVEPOINT = "wb_perspective_write";

  /// <summary>Writes the batch.</summary>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The ambient transaction, or null to let each statement commit on its own.</param>
  /// <param name="writes">The writes.</param>
  /// <param name="writeClock">The system time stamped on every row (<c>sys_created_at</c>, <c>sys_updated_at</c>).</param>
  /// <param name="cancellationToken">Cancels the write.</param>
  /// <param name="maxParameters">The parameter budget of one statement; a group that needs more is split.</param>
  /// <param name="fence">
  /// The write fence (#2556), when the process keeps a tenure ledger: a statement any of whose rows has perspective work in
  /// flight holds each such row's partition at its epoch, and a row whose epoch moved on is <see cref="PerspectiveWriteStatus.Fenced"/>.
  /// </param>
  /// <returns>One outcome per write, at the write's index.</returns>
  internal static async Task<IReadOnlyList<PerspectiveWriteOutcome>> WriteAsync(
      NpgsqlConnection connection,
      NpgsqlTransaction? transaction,
      IReadOnlyList<PendingPerspectiveWrite> writes,
      DateTime writeClock,
      CancellationToken cancellationToken,
      int maxParameters = MAX_PARAMETERS,
      PerspectiveWriteFence? fence = null) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(writes);
    var outcomes = new PerspectiveWriteOutcome[writes.Count];
    // Each write's tenure, read once: null for every write off map mode or with no work in flight.
    var tenures = writes.Select(w => fence?.TenureOf(w.StreamId)).ToArray();
    // #2788: a strict perspective's row holds its cursor through the framework's functions, under the fence's prefix.
    var context = new WriteContext(connection, transaction, writes, writeClock, outcomes, fence, tenures, fence?.Prefix ?? "");
    // A fenced row binds its partition and epoch as well.
    var epochPerRow = tenures.Any(t => t.HasValue) ? 2 : 0;
    // 581 (#2557): in the caller's transaction every partition is held first, in partition order, so the statements
    // below re-take only partitions already held and a flip cannot deadlock against the write.
    if (epochPerRow > 0 && transaction is not null) {
      await _holdAllAsync(context, cancellationToken).ConfigureAwait(false);
    }
    // #2788: a strict perspective's row binds its perspective and generation too.
    var fencedPerRow = epochPerRow + (writes.Any(w => w.CursorFence is not null) ? 2 : 0);
    foreach (var (shape, rows) in Plan(writes, outcomes, maxParameters, fencedPerRow)) {
      await _writeAsync(context, shape, rows, cancellationToken).ConfigureAwait(false);
    }
    return outcomes;
  }

  /// <summary>
  /// The statements a batch is written with, in order: its writes grouped by round and shape, each group cut to the
  /// parameter budget. A write whose physical column cannot be written into a statement is failed here instead.
  /// </summary>
  internal static List<(PerspectiveWriteShape Shape, List<int> Rows)> Plan(
      IReadOnlyList<PendingPerspectiveWrite> writes, PerspectiveWriteOutcome[] outcomes, int maxParameters, int fencedPerRow = 0) {
    var occurrences = new Dictionary<(string, Guid), int>();
    var groups = new Dictionary<(int, (string, PerspectiveWriteOperation, bool, bool, bool, bool, bool, string)), (PerspectiveWriteShape Shape, List<int> Rows)>();
    var order = new List<(int Round, int First, (int, (string, PerspectiveWriteOperation, bool, bool, bool, bool, bool, string)) Key)>();
    for (var i = 0; i < writes.Count; i++) {
      var write = writes[i];
      var shape = PerspectiveWriteShape.Of(write);
      if (_unwritable(shape) is { } error) {
        outcomes[i] = PerspectiveWriteOutcome.Failed(error);
        continue;
      }
      var row = (write.Table, write.StreamId);
      var round = occurrences.GetValueOrDefault(row);
      occurrences[row] = round + 1;
      var key = (round, shape.Key);
      if (!groups.TryGetValue(key, out var group)) {
        group = (shape, []);
        groups[key] = group;
        order.Add((round, i, key));
      }
      group.Rows.Add(i);
    }

    var statements = new List<(PerspectiveWriteShape, List<int>)>();
    foreach (var (_, _, key) in order.OrderBy(g => g.Round).ThenBy(g => g.First)) {
      var (shape, rows) = groups[key];
      var perStatement = shape.Operation == PerspectiveWriteOperation.Purge
        ? rows.Count
        : Math.Max(1, (maxParameters - PerspectiveWriteSql.GROUP_PARAMETERS) / (PerspectiveWriteSql.ParametersPerRow(shape) + fencedPerRow));
      for (var start = 0; start < rows.Count; start += perStatement) {
        statements.Add((shape, rows.GetRange(start, Math.Min(perStatement, rows.Count - start))));
      }
    }
    return statements;
  }

  private static ArgumentException? _unwritable(PerspectiveWriteShape shape) {
    foreach (var column in shape.PhysicalColumns) {
      if (column.StoreType is { } storeType && !PerspectiveWriteSql.IsPlainStoreType(storeType)) {
        return new ArgumentException(
          $"The store type '{storeType}' of column {column.Column} on {shape.Table} is not a plain type name, so it is not written into a statement.");
      }
    }
    return null;
  }

  private sealed record WriteContext(
      NpgsqlConnection Connection,
      NpgsqlTransaction? Transaction,
      IReadOnlyList<PendingPerspectiveWrite> Writes,
      DateTime WriteClock,
      PerspectiveWriteOutcome[] Outcomes,
      PerspectiveWriteFence? Fence,
      PartitionTenure?[] Tenures,
      string FrameworkPrefix) {
    /// <summary>The fence a statement of <paramref name="rows"/> carries: none unless a row has work in flight.</summary>
    public PerspectiveWriteFence? FenceOf(List<int> rows) => rows.Any(i => Tenures[i].HasValue) ? Fence : null;

    /// <summary>#2788: the framework prefix a statement of <paramref name="rows"/> holds cursors with: null unless a row is strict.</summary>
    public string? CursorPrefixOf(List<int> rows) => rows.Any(i => Writes[i].CursorFence is not null) ? FrameworkPrefix : null;
  }

  private static async Task _holdAllAsync(WriteContext context, CancellationToken cancellationToken) {
    var held = context.Tenures.OfType<PartitionTenure>().Select(t => (Partition: t.Partition % 10000, t.Epoch)).Distinct().ToList();
    await using var command = context.Connection.CreateWhizbangCommand();
    command.Transaction = context.Transaction;
    command.CommandText = context.Fence!.HoldAllStatement();
    command.Parameters.Add(new NpgsqlParameter("wb_hp", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = held.Select(h => h.Partition).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("wb_he", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = held.Select(h => h.Epoch).ToArray() });
    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
  }

  // #2556: a row whose partition moved on raised in its own statement; it is fenced, not failed.
  // #2788: a strict row whose cursor moved on raised in its own statement too; it landed nowhere and is redone.
  private static PerspectiveWriteOutcome _rejected(Exception ex) {
    if (PerspectiveWriteFence.IsFenced(ex)) {
      return PerspectiveWriteOutcome.Fenced;
    }
    return PerspectiveCursorFenceSql.IsMoved(ex) ? PerspectiveWriteOutcome.CursorMoved : PerspectiveWriteOutcome.Failed(ex);
  }

  /// <summary>#3063: a statement whose conflict target the table's key swap made stale reads the table's shape again.</summary>
  private static void _forgetStaleKey(WriteContext context, PerspectiveWriteShape shape, Exception ex) {
    if (ex is PostgresException stale && PerspectiveLifeKeys.IsStaleConflictTarget(stale)) {
      PerspectiveLifeKeys.Forget(context.Connection, shape.Table);
    }
  }

  private static async Task _writeAsync(
      WriteContext context, PerspectiveWriteShape shape, List<int> rows, CancellationToken cancellationToken) {
    HashSet<Guid> written;
    try {
      written = await _attemptAsync(context, shape, rows, cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) when (ex is PostgresException or InvalidCastException) {
      // Inside a transaction the rejected attempt is undone to its savepoint, so the transaction stays usable.
      if (context.Transaction is { } transaction) {
        await transaction.RollbackAsync(SAVEPOINT, cancellationToken).ConfigureAwait(false);
      }
      _forgetStaleKey(context, shape, ex);
      if (rows.Count == 1) {
        context.Outcomes[rows[0]] = _rejected(ex);
        return;
      }
      var half = rows.Count / 2;
      await _writeAsync(context, shape, rows.GetRange(0, half), cancellationToken).ConfigureAwait(false);
      await _writeAsync(context, shape, rows.GetRange(half, rows.Count - half), cancellationToken).ConfigureAwait(false);
      return;
    }

    var unwritten = new List<int>();
    foreach (var index in rows) {
      if (shape.Operation == PerspectiveWriteOperation.Purge || written.Contains(context.Writes[index].StreamId)) {
        context.Outcomes[index] = PerspectiveWriteOutcome.Written;
      } else if (shape.Operation == PerspectiveWriteOperation.Upsert) {
        // The upsert writes any row it reaches; one it did not write was refused by the ordering guard (#1342).
        context.Outcomes[index] = PerspectiveWriteOutcome.Refused;
      } else {
        unwritten.Add(index);
      }
    }
    if (unwritten.Count > 0) {
      await _explainAsync(context, shape, unwritten, cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// One attempt at a statement. Inside a transaction it runs under a savepoint, released when it succeeds; a rejected
  /// attempt is rolled back to it by the caller, which isolates the row.
  /// </summary>
  private static async Task<HashSet<Guid>> _attemptAsync(
      WriteContext context, PerspectiveWriteShape shape, List<int> rows, CancellationToken cancellationToken) {
    if (context.Transaction is not { } transaction) {
      return await _executeAsync(context, shape, rows, cancellationToken).ConfigureAwait(false);
    }
    await transaction.SaveAsync(SAVEPOINT, cancellationToken).ConfigureAwait(false);
    var written = await _executeAsync(context, shape, rows, cancellationToken).ConfigureAwait(false);
    await transaction.ReleaseAsync(SAVEPOINT, cancellationToken).ConfigureAwait(false);
    return written;
  }

  private static async Task<HashSet<Guid>> _executeAsync(
      WriteContext context, PerspectiveWriteShape shape, List<int> rows, CancellationToken cancellationToken) {
    await using var command = context.Connection.CreateWhizbangCommand();
    command.Transaction = context.Transaction;
    var written = new HashSet<Guid>();
    var fence = context.FenceOf(rows);
    if (fence is not null) {
      // 581 (#2557): the statement holds its rows' partitions in partition order, the order every flip takes them in.
      rows = [.. rows.OrderBy(i => context.Tenures[i]?.Partition % 10000 ?? -1)];
    }
    var cursorPrefix = context.CursorPrefixOf(rows);
    if (shape.Operation == PerspectiveWriteOperation.Purge) {
      _bindPurge(command, shape, rows, context, fence, cursorPrefix);
      await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
      return written;
    }

    // #3063: the conflict target and the live predicate follow the table's key shape, read once per table.
    shape = shape with {
      KeyShape = await PerspectiveLifeKeys.ShapeAsync(context.Connection, context.Transaction, shape.Table, cancellationToken).ConfigureAwait(false),
    };
    // #3153: a versioned row's ordering guard reads the stream positions from the framework schema's event store.
    command.CommandText = PerspectiveWriteSql.RowStatement(shape, rows.Count, fence, cursorPrefix, context.FrameworkPrefix);
    command.Parameters.Add(new NpgsqlParameter("wb_sys", context.WriteClock));
    command.Parameters.Add(new NpgsqlParameter("wb_suppressactivity", shape.SuppressActivity));
    command.Parameters.Add(new NpgsqlParameter("wb_versionbump", shape.BumpVersion ? 1 : 0));
    for (var r = 0; r < rows.Count; r++) {
      _bindRow(command, shape, r, context.Writes[rows[r]]);
      if (fence is not null) {
        command.Parameters.Add(PerspectiveWriteFence.PartitionParameter("fp" + r, context.Tenures[rows[r]]));
        command.Parameters.Add(PerspectiveWriteFence.EpochParameter("fe" + r, context.Tenures[rows[r]]));
      }
      if (cursorPrefix is not null) {
        command.Parameters.Add(PerspectiveCursorFenceSql.PerspectiveParameter("cn" + r, context.Writes[rows[r]].CursorFence));
        command.Parameters.Add(PerspectiveCursorFenceSql.GenerationParameter("cg" + r, context.Writes[rows[r]].CursorFence));
        command.Parameters.Add(PerspectiveCursorFenceSql.HolderParameter("ch" + r, context.Writes[rows[r]].CursorFence));
      }
    }
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      written.Add(reader.GetGuid(0));
    }
    return written;
  }

  private static void _bindPurge(
      NpgsqlCommand command, PerspectiveWriteShape shape, List<int> rows, WriteContext context, PerspectiveWriteFence? fence,
      string? cursorPrefix) {
    command.CommandText = PerspectiveWriteSql.PurgeStatement(shape.Table, fence, cursorPrefix);
    command.Parameters.Add(new NpgsqlParameter("wb_store", NpgsqlDbType.Text) { Value = PerspectiveLifeSql.ArchiveKeyOf(shape.Table) });
    if (cursorPrefix is not null) {
      command.Parameters.Add(new NpgsqlParameter("cns", NpgsqlDbType.Array | NpgsqlDbType.Text) {
        Value = rows.Select(i => context.Writes[i].CursorFence?.PerspectiveName).ToArray(),
      });
      command.Parameters.Add(new NpgsqlParameter("cgs", NpgsqlDbType.Array | NpgsqlDbType.Bigint) {
        Value = rows.Select(i => context.Writes[i].CursorFence?.Generation).ToArray(),
      });
      command.Parameters.Add(new NpgsqlParameter("chs", NpgsqlDbType.Array | NpgsqlDbType.Uuid) {
        Value = rows.Select(i => context.Writes[i].CursorFence?.Holder).ToArray(),
      });
    }
    command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) {
      Value = rows.Select(i => context.Writes[i].StreamId).ToArray(),
    });
    if (fence is not null) {
      command.Parameters.Add(new NpgsqlParameter("fps", NpgsqlDbType.Array | NpgsqlDbType.Integer) {
        Value = rows.Select(i => context.Tenures[i] is { } t ? (int?)(t.Partition % 10000) : null).ToArray(),
      });
      command.Parameters.Add(new NpgsqlParameter("fes", NpgsqlDbType.Array | NpgsqlDbType.Bigint) {
        Value = rows.Select(i => context.Tenures[i]?.Epoch).ToArray(),
      });
    }
  }

  private static void _bindRow(NpgsqlCommand command, PerspectiveWriteShape shape, int r, PendingPerspectiveWrite write) {
    // The shape of a non-purge write was taken from its row, so the row is there.
    var row = write.Row!;
    command.Parameters.Add(new NpgsqlParameter("i" + r, write.StreamId));
    command.Parameters.Add(new NpgsqlParameter("d" + r, row.Data));
    command.Parameters.Add(new NpgsqlParameter("m" + r, row.Metadata));
    command.Parameters.Add(new NpgsqlParameter("s" + r, row.Scope));
    command.Parameters.Add(new NpgsqlParameter("u" + r, row.UpdatedAt));
    if (shape.Operation == PerspectiveWriteOperation.Update) {
      command.Parameters.Add(PerspectiveRowVersionCommands.ExpectedVersionParameter("x" + r, write.ExpectedVersion));
    } else {
      command.Parameters.Add(new NpgsqlParameter("c" + r, row.CreatedAt));
    }
    if (shape.HasExpiry) {
      command.Parameters.Add(new NpgsqlParameter("e" + r, NpgsqlDbType.TimestampTz) { Value = row.ExpiresAt!.Value });
    }
    for (var p = 0; p < row.PhysicalValues.Count; p++) {
      command.Parameters.Add(PerspectiveWriteSql.PhysicalParameter("p" + r + "_" + p, row.PhysicalValues[p]));
    }
  }

  /// <summary>
  /// The rows a checked statement did not write, explained by their current version: an update whose row is still at
  /// the version the apply read was refused by the ordering guard; anything else is a conflict.
  /// </summary>
  private static async Task _explainAsync(
      WriteContext context, PerspectiveWriteShape shape, List<int> rows, CancellationToken cancellationToken) {
    var actual = new Dictionary<Guid, PerspectiveRowVersion>();
    await using (var command = context.Connection.CreateWhizbangCommand()) {
      command.Transaction = context.Transaction;
      command.CommandText = PerspectiveWriteSql.VersionsStatement(
        shape.Table,
        await PerspectiveLifeKeys.ShapeAsync(context.Connection, context.Transaction, shape.Table, cancellationToken).ConfigureAwait(false));
      command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) {
        Value = rows.Select(i => context.Writes[i].StreamId).ToArray(),
      });
      await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        actual[reader.GetGuid(0)] = PerspectiveRowVersion.Of(await reader.GetFieldValueAsync<uint>(1, cancellationToken).ConfigureAwait(false));
      }
    }
    foreach (var index in rows) {
      var write = context.Writes[index];
      var version = actual.GetValueOrDefault(write.StreamId, PerspectiveRowVersion.Absent);
      context.Outcomes[index] = shape.Operation == PerspectiveWriteOperation.Update && version == write.ExpectedVersion
        ? PerspectiveWriteOutcome.Refused
        : PerspectiveWriteOutcome.Conflict(version);
    }
  }
}
