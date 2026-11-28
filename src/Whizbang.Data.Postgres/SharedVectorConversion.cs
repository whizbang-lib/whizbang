// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The schema pass's half of turning <c>[VectorField(Shared = true)]</c> off for a deployed field (#2631): once the
/// perspective registry describes what this build declares, every shared field it no longer declares shared is
/// converted back to its inline form, in committed batches, before the start goes on. A start interrupted part way
/// resumes on the next one: the conversion's cursor is committed with each batch. Each shared vector conversion
/// started this start, in either direction, records the library and application versions, so the rollback gate stands
/// an older build down across it.
/// </summary>
/// <remarks>
/// <para>
/// Turning sharing off runs here, to completion, because the build that no longer shares the field reads the row's
/// column directly: a row still holding only a reference would read no vector. The instances of the build being
/// replaced read through the field's view, which reads either place until the conversion finishes. Turning sharing on
/// needs no wait (the new build reads through the view, which reads either place), so it is converted by the
/// <c>shared-vectors</c> maintenance step instead.
/// </para>
/// <para>
/// A conversion that fails stops the start (<see cref="StoredFormConversionBlockedException"/>): a build that went on
/// would serve rows whose vectors it cannot read.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SharedVectorConversionPhaseTests.cs</tests>
public static partial class SharedVectorConversion {
  /// <summary>The rows one batch converts.</summary>
  public const int BATCH_SIZE = 1000;

  /// <summary>
  /// Starts and finishes every conversion out of sharing this build's registry calls for, and records who started every
  /// shared vector conversion not yet recorded. Returns the rows converted.
  /// </summary>
  /// <param name="connection">An open connection with no transaction; each statement commits on its own.</param>
  /// <param name="schema">The schema, unquoted.</param>
  /// <param name="commandTimeoutSeconds">The budget for one batch.</param>
  /// <param name="logger">Where a conversion is reported.</param>
  /// <param name="cancellationToken">Cancels between batches.</param>
  /// <param name="batchSize">The rows one batch converts.</param>
  /// <exception cref="StoredFormConversionBlockedException">A batch failed; the start stops.</exception>
  public static async Task<long> ConvertOutAsync(
      NpgsqlConnection connection, string schema, int commandTimeoutSeconds, ILogger logger, CancellationToken cancellationToken,
      int batchSize = BATCH_SIZE) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(logger);
    try {
      return await _convertOutAsync(connection, schema, commandTimeoutSeconds, batchSize, logger, cancellationToken).ConfigureAwait(false);
    } catch (PostgresException ex) {
      throw new StoredFormConversionBlockedException(
        $"A shared vector field could not be converted back to its inline form in {schema}: {ex.MessageText}. The start is "
        + "stopped, because this build reads the field's column directly; the next start resumes where this one stopped.", ex);
    }
  }

  private static async Task<long> _convertOutAsync(
      NpgsqlConnection connection, string schema, int commandTimeoutSeconds, int batchSize, ILogger logger,
      CancellationToken cancellationToken) {
    // A schema the shared vector migrations have not reached has nothing shared to convert.
    await using (var present = new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL", connection) { CommandTimeout = commandTimeoutSeconds }) {
      present.Parameters.AddWithValue(PgIdentifier.Qualify(schema, "wh_shared_vector_fields"));
      var exists = (bool)(await present.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
      if (!exists) {
        return 0;
      }
    }
    _ = await _scalarAsync<int>(connection, $"SELECT {PgIdentifier.Qualify(schema, "wh_unshare_undeclared_vector_fields")}()",
      commandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
    if (StoredFormApplier.Current is { } applier) {
      await using var record = new NpgsqlCommand(
        $"SELECT {PgIdentifier.Qualify(schema, "wh_record_shared_vector_conversions")}($1, $2)", connection) {
        CommandTimeout = commandTimeoutSeconds,
      };
      record.Parameters.AddWithValue(applier.LibraryVersion);
      record.Parameters.AddWithValue(applier.ApplicationVersion);
      await record.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    var fields = new List<(string Table, string Column)>();
    await using (var list = new NpgsqlCommand(
      $"SELECT table_name, column_name FROM {PgIdentifier.Qualify(schema, "wh_shared_vector_fields")} "
      + "WHERE state = 'converting_out' ORDER BY table_name, column_name", connection) { CommandTimeout = commandTimeoutSeconds }) {
      await using var reader = await list.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
        fields.Add((reader.GetString(0), reader.GetString(1)));
      }
    }

    long converted = 0;
    foreach (var (table, column) in fields) {
      var finished = false;
      while (!finished) {
        cancellationToken.ThrowIfCancellationRequested();
        var (rows, done) = await BatchAsync(connection, schema, table, column, batchSize, commandTimeoutSeconds, cancellationToken)
          .ConfigureAwait(false);
        converted += rows;
        finished = done;
      }
      LogConvertedOut(logger, schema, table, column);
    }
    return converted;
  }

  /// <summary>One batch of a field's conversion, in its state's direction (<c>wh_convert_shared_vectors</c>).</summary>
  internal static async Task<(long Rows, bool Finished)> BatchAsync(
      NpgsqlConnection connection, string? schema, string table, string column, int batch, int commandTimeoutSeconds,
      CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand(
      $"SELECT rows_converted, finished FROM {PgIdentifier.Qualify(schema, "wh_convert_shared_vectors")}($1, $2, $3)", connection) {
      CommandTimeout = commandTimeoutSeconds,
    };
    command.Parameters.AddWithValue(table);
    command.Parameters.AddWithValue(column);
    command.Parameters.AddWithValue(batch);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    return (reader.GetInt64(0), reader.GetBoolean(1));
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection connection, string sql, int commandTimeoutSeconds, CancellationToken cancellationToken) {
    await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = commandTimeoutSeconds };
    return (T)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "Converted the shared vector field {Schema}.{Table}.{Column} back to its inline form: this build no longer declares it shared")]
  private static partial void LogConvertedOut(ILogger logger, string schema, string table, string column);
}
