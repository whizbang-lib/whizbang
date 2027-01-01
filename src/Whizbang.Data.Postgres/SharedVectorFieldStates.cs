// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Reads the shared vector fields' states into <see cref="SharedVectorFields"/> (#2629, #2631), from which the framework
/// chooses every read path: at start, once the perspective registry describes this build, and after every heartbeat.
/// Nothing here holds the start: turning a field off only records it (<c>wh_unshare_undeclared_vector_fields</c>), and
/// the rows are moved back by the shared-vectors maintenance step while this build reads the table through its view.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#turning-shared-on-or-off</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorTurnOffTests.cs</tests>
public static partial class SharedVectorFieldStates {
  private const string UNDEFINED_FUNCTION = "42883";

  /// <summary>
  /// At start: turns off every field this build's registry no longer declares shared, records who started each
  /// conversion for the rollback gate, records the fields this build declares shared, and reads every state. A read
  /// that fails is logged and leaves the previous reading: a search is then ranked from either place.
  /// </summary>
  /// <param name="connection">An open connection with no transaction.</param>
  /// <param name="schema">The schema, unquoted.</param>
  /// <param name="payloads">This build's perspective registry payloads.</param>
  /// <param name="commandTimeoutSeconds">The budget for one statement.</param>
  /// <param name="logger">Where a failed read is said.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorTurnOffTests.cs:TheStart_RecordsTheTurnOff_AndReadsTheStates_WithoutMovingARowAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorTurnOffTests.cs:AStartOnASchemaWithoutSharedVectors_ReadsNothing_AndAFailedReadIsNotFatalAsync</tests>
  public static async Task StartAsync(
      NpgsqlConnection connection, string schema, IReadOnlyList<PerspectiveRegistryPayload> payloads, int commandTimeoutSeconds,
      ILogger logger, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(payloads);
    ArgumentNullException.ThrowIfNull(logger);
    var store = SharedVectorFields.Store(connection.Database, schema);
    try {
      SharedVectorFields.Declare(DeclaredShared(payloads));
      await using (var present = new WhizbangNpgsqlCommand("SELECT to_regclass($1) IS NOT NULL", connection) { CommandTimeout = commandTimeoutSeconds }) {
        present.Parameters.AddWithValue(PgIdentifier.Qualify(schema, "wh_shared_vector_fields"));
        var exists = (bool)(await present.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        if (!exists) {
          return;
        }
      }
      await using (var unshare = new WhizbangNpgsqlCommand(
        $"SELECT {PgIdentifier.Qualify(schema, "wh_unshare_undeclared_vector_fields")}()", connection) { CommandTimeout = commandTimeoutSeconds }) {
        await unshare.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
      }
      if (StoredFormApplier.Current is { } applier) {
        await using var record = new WhizbangNpgsqlCommand(
          $"SELECT {PgIdentifier.Qualify(schema, "wh_record_shared_vector_conversions")}($1, $2)", connection) {
          CommandTimeout = commandTimeoutSeconds,
        };
        record.Parameters.AddWithValue(applier.LibraryVersion);
        record.Parameters.AddWithValue(applier.ApplicationVersion);
        await record.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
      }
      await using var read = new WhizbangNpgsqlCommand(Select(PgIdentifier.QualifyPrefix(schema)), connection) { CommandTimeout = commandTimeoutSeconds };
      Apply(store, (string?)await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      LogReadFailed(logger, ex, store);
    }
  }

  /// <summary>
  /// After a heartbeat: reads every state on the heartbeat's own command, so the next heartbeat reports what was read.
  /// A schema the shared vector migrations have not reached reads as no fields; any other failure is logged and
  /// leaves the previous reading, and never fails the heartbeat.
  /// </summary>
  /// <param name="command">The heartbeat's command, on its open connection; its text and parameters are replaced.</param>
  /// <param name="prefix">The schema prefix the heartbeat used ("" or <c>"schema".</c>).</param>
  /// <param name="store">The store the heartbeat beat in, from <see cref="SharedVectorFields.Store"/>.</param>
  /// <param name="logger">Where a failed read is said.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorTurnOffTests.cs:AHeartbeatRead_WhereTheFunctionIsMissing_ReadsNone_AndOneThatFails_KeepsTheLastReadingAsync</tests>
  public static async Task RefreshAsync(DbCommand command, string prefix, string store, ILogger? logger, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = Select(prefix);
    try {
      Apply(store, (string?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    } catch (PostgresException ex) when (ex.SqlState == UNDEFINED_FUNCTION) {
      SharedVectorFields.Replace(store, []);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      if (logger is not null) {
        LogReadFailed(logger, ex, store);
      }
    }
  }

  /// <summary>The statement that reads every state as JSON.</summary>
  /// <param name="prefix">The schema prefix ("" or <c>"schema".</c>).</param>
  public static string Select(string prefix) => $"SELECT {prefix}wh_shared_vector_field_states()::text";

  /// <summary>Replaces <see cref="SharedVectorFields"/> with the states <c>wh_shared_vector_field_states</c> returned.</summary>
  /// <param name="store">The store the states were read in.</param>
  /// <param name="json">An array of <c>[table, column, state, view, sequence]</c>; null reads as none.</param>
  public static void Apply(string store, string? json) {
    var states = new List<SharedVectorFieldState>();
    if (json is not null) {
      using var document = JsonDocument.Parse(json);
      foreach (var field in document.RootElement.EnumerateArray()) {
        states.Add(new SharedVectorFieldState(
          field[0].GetString()!, field[1].GetString()!, field[2].GetString()!, field[3].GetString(), field[4].GetInt64()));
      }
    }
    SharedVectorFields.Replace(store, states);
  }

  /// <summary>
  /// The shared fields <paramref name="payloads"/> declare: each table's columns named <c>&lt;column&gt;_hash</c> beside a
  /// column of that name, the reference a shared field adds (the convention <c>wh_unshare_undeclared_vector_fields</c>
  /// reads the stored registry by).
  /// </summary>
  /// <param name="payloads">This build's perspective registry payloads.</param>
  public static IReadOnlyList<(string Table, string Column)> DeclaredShared(IReadOnlyList<PerspectiveRegistryPayload> payloads) {
    ArgumentNullException.ThrowIfNull(payloads);
    var declared = new List<(string, string)>();
    foreach (var payload in payloads) {
      using var document = JsonDocument.Parse(payload.Json);
      foreach (var entry in document.RootElement.EnumerateArray()) {
        if (!entry.TryGetProperty("TableName", out var table)
            || !entry.TryGetProperty("SchemaJson", out var schema)
            || !schema.TryGetProperty("columns", out var columns)) {
          continue;
        }
        // A column is an object naming it; anything else names no reference column.
        var names = columns.EnumerateArray()
          .Where(c => c.ValueKind == JsonValueKind.Object && c.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
          .Select(c => c.GetProperty("name").GetString()!)
          .ToHashSet(StringComparer.Ordinal);
        declared.AddRange(names
          .Where(n => n.EndsWith(SHARED_REFERENCE_SUFFIX, StringComparison.Ordinal) && names.Contains(n[..^SHARED_REFERENCE_SUFFIX.Length]))
          .Select(n => (table.GetString()!, n[..^SHARED_REFERENCE_SUFFIX.Length])));
      }
    }
    return declared;
  }

  private const string SHARED_REFERENCE_SUFFIX = "_hash";

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "Could not read the shared vector fields' states in {Store}; the last reading stands until a later read succeeds")]
  private static partial void LogReadFailed(ILogger logger, Exception exception, string store);
}
