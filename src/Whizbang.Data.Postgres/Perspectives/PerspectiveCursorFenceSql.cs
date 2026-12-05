// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Perspectives;

/// <summary>
/// The cursor fence of a strict perspective's row write (#2788, migration 906), carried in the statement that writes the
/// row: the row is written only while its cursor holds the generation the worker read (<c>wh_hold_cursor_generation</c>,
/// FOR SHARE until the write commits). A cursor that moved on raises <see cref="SQL_STATE"/>, the write lands nowhere,
/// and the worker redoes the stream through the rewind. A write that carries no fence binds nothing and is the
/// statement it always was.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StrictOrderWriteFenceSqlTests.cs</tests>
internal static class PerspectiveCursorFenceSql {
  /// <summary>The SQLSTATE a write whose cursor moved on raises.</summary>
  public const string SQL_STATE = "WHF03";

  /// <summary>Whether <paramref name="exception"/> is a write the cursor fence stopped.</summary>
  public static bool IsMoved(Exception exception) => exception is PostgresException { SqlState: SQL_STATE };

  /// <summary>The hold of a row's cursor, for an update's or a purge's predicate; <paramref name="holder"/> is a rebuild's hold (906).</summary>
  public static string Hold(string prefix, string id, string perspective, string generation, string holder) =>
    prefix + "wh_hold_cursor_generation(" + id + ", " + perspective + ", " + generation + ", " + holder + ")";

  /// <summary>The hold of a row's cursor as an insert's id expression, returning the id.</summary>
  public static string HeldId(string prefix, string id, string perspective, string generation, string holder) =>
    prefix + "wh_held_cursor(" + id + ", " + perspective + ", " + generation + ", " + holder + ")";

  /// <summary>The perspective-name parameter of a row's fence, or null when the row carries none.</summary>
  public static NpgsqlParameter PerspectiveParameter(string name, PerspectiveCursorFence? fence) =>
    new(name, NpgsqlDbType.Text) { Value = fence is { } f ? f.PerspectiveName : DBNull.Value };

  /// <summary>The generation parameter of a row's fence, or null when the row carries none (the hold then passes).</summary>
  public static NpgsqlParameter GenerationParameter(string name, PerspectiveCursorFence? fence) =>
    new(name, NpgsqlDbType.Bigint) { Value = fence is { } f ? f.Generation : DBNull.Value };

  /// <summary>The rebuild-hold parameter of a row's fence: the rebuild's hold, or null for a worker's write or no fence.</summary>
  public static NpgsqlParameter HolderParameter(string name, PerspectiveCursorFence? fence) =>
    new(name, NpgsqlDbType.Uuid) { Value = fence?.Holder is { } holder ? holder : DBNull.Value };
}
