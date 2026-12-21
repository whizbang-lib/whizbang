// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>
/// <see cref="ICompositeChildPositions"/> over the service's own Postgres store (#3216, migration 1510), for both drivers:
/// <c>wh_composite_child_positions</c> answers each asked id this service wrote and holds with its commit sequence (zero
/// until stamped) and stream version, one primary-key probe per id.
/// </summary>
/// <docs>fundamentals/messaging/composite-events#each-child-carries-its-origin-position</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CompositeChildPositionsSqlTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only the schema prefix is formatted in, built by SqlText.Identifier; every value is a bound parameter.")]
public sealed class PostgresCompositeChildPositions : ICompositeChildPositions {
  private readonly PostgresArchiveConnection _database;
  private readonly string _prefix;

  /// <summary>Creates the lookup over the service's store.</summary>
  /// <param name="database">How to reach the store.</param>
  public PostgresCompositeChildPositions(PostgresArchiveConnection database) {
    ArgumentNullException.ThrowIfNull(database);
    _database = database;
    _prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
  }

  /// <summary>Builds the lookup from a host's services, as both drivers register it.</summary>
  /// <param name="services">The host's services; the store connection is required.</param>
  /// <returns>The lookup.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CompositeChildPositionsSqlTests.cs:ThePostgresDriver_RegistersTheLookup_TurnKeyAsync</tests>
  public static PostgresCompositeChildPositions FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new PostgresCompositeChildPositions(services.GetRequiredService<PostgresArchiveConnection>());
  }

  /// <inheritdoc />
  public async Task<IReadOnlyDictionary<Guid, CompositeChildPosition>> PositionsOfAsync(IReadOnlyList<Guid> childIds,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(childIds);
    var positions = new Dictionary<Guid, CompositeChildPosition>();
    if (childIds.Count == 0) {
      return positions;
    }
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand(
      $"SELECT event_id, commit_sequence, stream_version FROM {_prefix}wh_composite_child_positions($1)", connection);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = childIds.ToArray() });
    await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
      positions[reader.GetGuid(0)] = new CompositeChildPosition(reader.GetInt64(1), reader.GetInt64(2));
    }
    return positions;
  }
}
