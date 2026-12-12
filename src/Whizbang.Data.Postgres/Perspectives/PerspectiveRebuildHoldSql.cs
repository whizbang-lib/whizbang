// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres.Perspectives;

/// <summary>
/// The rebuild holds of a strict perspective (#2788, migration 906), shared by both drivers: each statement on the
/// connection and transaction the driver hands in, under the framework schema's prefix.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderRebuildHoldSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStrictRebuildHoldTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Identifiers cannot be parameterized: the schema prefix is built by PgIdentifier and the function names are constants. Every value is a bound parameter.")]
internal static class PerspectiveRebuildHoldSql {
  /// <summary>Where a hold statement runs: the connection, the transaction it joins (if any) and the schema prefix.</summary>
  internal readonly record struct HoldTarget(NpgsqlConnection Connection, NpgsqlTransaction? Transaction, string Prefix);

  /// <summary>Takes the holds; returns each held stream's generation (a stream archived whole is absent).</summary>
  public static async Task<IReadOnlyDictionary<Guid, long>> TakeAsync(
      HoldTarget target, string perspectiveName,
      IReadOnlyList<Guid> streamIds, Guid holder, TimeSpan holdFor, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT out_stream_id, out_generation FROM {target.Prefix}wh_take_rebuild_holds(@p, @s, @h, @t)", target.Connection, target.Transaction);
    command.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Text) { Value = perspectiveName });
    command.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = streamIds.ToArray() });
    command.Parameters.Add(new NpgsqlParameter("h", NpgsqlDbType.Uuid) { Value = holder });
    command.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Double) { Value = holdFor.TotalSeconds });
    var held = new Dictionary<Guid, long>(streamIds.Count);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      held[reader.GetGuid(0)] = reader.GetInt64(1);
    }
    return held;
  }

  /// <summary>
  /// Writes the rebuild's cursors under its holds and releases them; returns the streams it could not write. A
  /// completion with no event processed is left out, as the unheld completers leave it out.
  /// </summary>
  public static async Task<IReadOnlyList<Guid>> CompleteAsync(
      HoldTarget target,
      IReadOnlyList<PerspectiveCursorCompletion> completions, Guid holder, CancellationToken cancellationToken) {
    var written = completions.Where(static c => c.LastEventId != Guid.Empty).ToArray();
    if (written.Length == 0) {
      return [];
    }
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT out_stream_id FROM {target.Prefix}wh_complete_held_rebuilt_cursors(@s, @p, @e, @st, @g, @h)", target.Connection, target.Transaction);
    command.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = written.Select(static c => c.StreamId).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = written.Select(static c => c.PerspectiveName).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = written.Select(static c => c.LastEventId).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("st", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { Value = written.Select(static c => (short)c.Status).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("g", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = written.Select(static c => c.Generation ?? 0).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("h", NpgsqlDbType.Uuid) { Value = holder });
    var lost = new List<Guid>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      lost.Add(reader.GetGuid(0));
    }
    return lost;
  }

  /// <summary>Releases the holder's holds on the streams.</summary>
  public static async Task ReleaseAsync(
      HoldTarget target, string perspectiveName,
      IReadOnlyList<Guid> streamIds, Guid holder, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand($"SELECT {target.Prefix}wh_release_rebuild_holds(@p, @s, @h)", target.Connection, target.Transaction);
    command.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Text) { Value = perspectiveName });
    command.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = streamIds.ToArray() });
    command.Parameters.Add(new NpgsqlParameter("h", NpgsqlDbType.Uuid) { Value = holder });
    _ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
  }
}
