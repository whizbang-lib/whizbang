// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// How many times this transaction called each function (#3156, #3157, #3158), with every function call tracked
/// (<c>track_functions = 'all'</c>, for this transaction only). A SQL function the planner inlines is never called: its
/// expression is part of the caller's plan. So a count of zero for a helper, beside a count above zero for the function
/// that reads it, says the helper costs its callers nothing.
/// </summary>
internal static class InlinedFunctionCalls {
  /// <summary>Begins a transaction that tracks every function call.</summary>
  /// <param name="connection">An open connection.</param>
  /// <returns>The transaction.</returns>
  public static async Task<NpgsqlTransaction> BeginAsync(NpgsqlConnection connection) {
    var transaction = await connection.BeginTransactionAsync();
    await using var command = new NpgsqlCommand("SET LOCAL track_functions = 'all'", connection, transaction);
    await command.ExecuteNonQueryAsync();
    return transaction;
  }

  /// <summary>The calls of each of <paramref name="functions"/> in the transaction so far.</summary>
  /// <param name="connection">The transaction's connection.</param>
  /// <param name="transaction">The transaction <see cref="BeginAsync"/> began.</param>
  /// <param name="functions">The functions, by name.</param>
  /// <returns>The calls by name; zero for a function never called.</returns>
  /// <exception cref="InvalidOperationException">A function does not exist: a count of zero would say nothing.</exception>
  public static async Task<Dictionary<string, long>> CountAsync(
      NpgsqlConnection connection, NpgsqlTransaction transaction, params string[] functions) {
    var calls = new Dictionary<string, long>(StringComparer.Ordinal);
    foreach (var function in functions) {
      await using var command = new NpgsqlCommand(
        "SELECT to_regproc(@f) IS NOT NULL, COALESCE(pg_stat_get_xact_function_calls(to_regproc(@f)), 0)", connection, transaction);
      command.Parameters.AddWithValue("f", function);
      await using var reader = await command.ExecuteReaderAsync();
      await reader.ReadAsync();
      if (!reader.GetBoolean(0)) {
        throw new InvalidOperationException($"{function} does not exist, so a count of its calls would prove nothing");
      }
      calls[function] = reader.GetInt64(1);
    }
    return calls;
  }
}
