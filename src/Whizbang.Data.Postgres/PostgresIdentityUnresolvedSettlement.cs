// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>
/// <see cref="IIdentityUnresolvedSettlement"/> over the service's own Postgres store (#3070 follow-up, migration 1342), for
/// both drivers: one call of <c>wh_integrity_settle_identity_unresolved</c>, which settles the rows, records the loss of
/// each and audits the call in one transaction. Each call is logged at Warning, naming the origin, the operator and the
/// reason.
/// </summary>
/// <docs>resilience/stream-integrity#settling-an-origin-that-never-names-ids</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdentityUnresolvedSettlementTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed partial class PostgresIdentityUnresolvedSettlement : IIdentityUnresolvedSettlement {
  private readonly PostgresArchiveConnection _database;
  private readonly TimeProvider _time;
  private readonly ILogger _logger;
  private readonly string _prefix;

  /// <summary>Creates the settlement over the service's store.</summary>
  /// <param name="database">How to reach the store.</param>
  /// <param name="time">The clock settled rows are stamped with.</param>
  /// <param name="logger">Logs each call at Warning.</param>
  public PostgresIdentityUnresolvedSettlement(PostgresArchiveConnection database, TimeProvider time, ILogger logger) {
    ArgumentNullException.ThrowIfNull(database);
    ArgumentNullException.ThrowIfNull(time);
    ArgumentNullException.ThrowIfNull(logger);
    _database = database;
    _time = time;
    _logger = logger;
    _prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
  }

  /// <summary>Builds the settlement from a host's services, as both drivers register it.</summary>
  /// <param name="services">The host's services; the store connection is required.</param>
  /// <returns>The settlement.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdentityUnresolvedSettlementTests.cs:ThePostgresDriver_RegistersTheSettlement_AndNoMaintenanceStepSettlesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdentityUnresolvedSettlementTests.cs:FromServices_StampsWithTheHostsClock_AndSettlesWithoutALoggerAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdentityUnresolvedSettlementTests.cs:FromServices_WithNoClockRegistered_SettlesOnTheSystemClockAsync</tests>
  public static PostgresIdentityUnresolvedSettlement FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new PostgresIdentityUnresolvedSettlement(
      services.GetRequiredService<PostgresArchiveConnection>(),
      services.GetService<TimeProvider>() ?? TimeProvider.System,
      services.GetService<ILogger<PostgresIdentityUnresolvedSettlement>>() ?? (ILogger)NullLogger.Instance);
  }

  /// <inheritdoc />
  public async Task<IdentityUnresolvedSettlementResult> SettleAsync(
      IdentityUnresolvedSettlementRequest request, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(request);
    if (request.OriginServiceId == Guid.Empty) {
      throw new ArgumentException("Name the origin whose identity-unresolved rows are settled (OriginServiceId).", nameof(request));
    }
    if (string.IsNullOrWhiteSpace(request.Reason) || string.IsNullOrWhiteSpace(request.RequestedBy)) {
      throw new ArgumentException("A settlement is audited: give the reason and who asked (Reason, RequestedBy).", nameof(request));
    }
    if (request.MaxRows is < 1 or > IdentityUnresolvedSettlementRequest.MAX_ROWS) {
      throw new ArgumentException(
        $"MaxRows bounds one call: from 1 to {IdentityUnresolvedSettlementRequest.MAX_ROWS} (was {request.MaxRows}).", nameof(request));
    }
    var now = _time.GetUtcNow();
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      "SELECT settled, last_stream_id, last_tenant_scope, last_event_type, remaining " +
      $"FROM {_prefix}wh_integrity_settle_identity_unresolved($1, $2, $3, $4, $5, $6, $7, $8)", connection);
    command.Parameters.AddWithValue(request.OriginServiceId);
    command.Parameters.AddWithValue(request.Reason);
    command.Parameters.AddWithValue(request.RequestedBy);
    command.Parameters.AddWithValue(request.MaxRows);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)request.Cursor?.StreamId ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)request.Cursor?.TenantScope ?? DBNull.Value });
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)request.Cursor?.EventType ?? DBNull.Value });
    command.Parameters.AddWithValue(now);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
    var settled = reader.GetInt32(0);
    var result = new IdentityUnresolvedSettlementResult {
      Settled = settled,
      Remaining = reader.GetInt64(4),
      // A full slice may have more after it; a shorter one reached the end of the origin's rows.
      NextCursor = settled == request.MaxRows
        ? new IdentityUnresolvedSettlementCursor(reader.GetGuid(1), reader.GetString(2), reader.GetString(3))
        : null,
    };
    LogSettled(_logger, settled, request.OriginServiceId, request.RequestedBy, request.Reason, result.Remaining);
    return result;
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Operator settlement: {Settled} identity-unresolved row(s) of origin {OriginServiceId} recorded as lost " +
              "(operator-settled) by {RequestedBy}: {Reason}. {Remaining} left. Settled rows are no longer counted unresolved or " +
              "named to an operator; each is kept in the ledger with the note, and the call in wh_integrity_operator_settlements.")]
  private static partial void LogSettled(ILogger logger, int settled, Guid originServiceId, string requestedBy, string reason, long remaining);
}
