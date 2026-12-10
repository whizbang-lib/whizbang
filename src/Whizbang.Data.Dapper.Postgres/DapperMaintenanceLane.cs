// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Configuration;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.Dapper.Postgres;

/// <summary>
/// The Dapper driver's connection (#2940): the string every store opens with, and the <c>ConnectionStrings</c> entry it
/// came from when the host named one.
/// </summary>
/// <param name="ConnectionString">The connection string the driver was registered with.</param>
/// <param name="Name">The <c>ConnectionStrings</c> entry it came from, or null for a string given directly.</param>
internal sealed record DapperConnectionTarget(string ConnectionString, string? Name);

/// <summary>
/// The Dapper driver's maintenance lane (#2940), as the EF Core driver has one (#2910): the maintainer-role holder's
/// unpooled slots, named <c>whizbang-&lt;instance&gt;-maintenance-&lt;n&gt;</c>, that its role-gated workers and
/// maintenance steps run on. A named connection's lane opens on its <c>&lt;name&gt;-maintenance</c>, then
/// <c>&lt;name&gt;-direct</c>, then <c>&lt;name&gt;</c> entry; a string given directly is the lane's string. With no
/// credential in it there is no lane, and the work stays on the pooled path, as before.
/// </summary>
/// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperMaintenanceLaneTests.cs</tests>
internal static class DapperMaintenanceLane {
  /// <summary>Builds the lane. Opens nothing.</summary>
  /// <param name="sp">The service provider.</param>
  /// <returns>The lane, or the unavailable lane when the string carries no credential.</returns>
  internal static IMaintenanceLane Build(IServiceProvider sp) {
    var target = sp.GetRequiredService<DapperConnectionTarget>();
    var logger = ConnectionLaneRegistration.MaintenanceLaneLogger(sp);
    var (connectionString, name) = target.Name is { } named
      ? _resolve(sp.GetService<IConfiguration>(), named, logger)
      : (target.ConnectionString, null);
    if (!ConnectionStringCredentialMarkerSummary.Summarize(connectionString).HasSecret) {
      MaintenanceLaneLog.NoCredentialBearingString(logger);
      return UnavailableMaintenanceLane.Instance;
    }
    return ConnectionLaneRegistration.CreateMaintenanceLane(sp, connectionString, name, configure: null);
  }

  // The maintenance role's entry for the named connection; the named entry itself was read at registration, so one
  // always resolves.
  private static (string ConnectionString, string? Name) _resolve(IConfiguration? configuration, string name, ILogger logger) {
    var resolution = WhizbangConnectionStrings.Resolve(configuration, new ConnectionStringRequest(ConnectionRole.Maintenance, name), logger);
    return (resolution.ConnectionString!, resolution.Name);
  }
}

/// <summary>
/// How the Dapper driver's stores open a connection (#2940): in a maintenance-lane scope's flow, a clone of the slot's
/// connection, named for the slot and unpooled, so a maintenance step that opens and disposes its own connections stays
/// on the lane; anywhere else, a pooled connection on the driver's string, as before.
/// </summary>
/// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperMaintenanceLaneTests.cs:InALaneScope_TheConnectionFactory_OpensOnTheLaneAsync</tests>
internal static class DapperConnections {
  /// <summary>Opens a connection to the driver's database.</summary>
  /// <param name="connectionString">The driver's connection string.</param>
  /// <param name="cancellationToken">Cancels the open.</param>
  /// <returns>The open connection, which the caller owns and disposes.</returns>
  internal static async ValueTask<NpgsqlConnection> OpenAsync(string connectionString, CancellationToken cancellationToken) {
    if (PostgresArchiveConnection.AmbientLaneConnection() is { } lane) {
      return await PostgresArchiveConnection.OpenCloneAsync(lane, cancellationToken).ConfigureAwait(false);
    }
    var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
    return connection;
  }

  /// <summary>
  /// Opens a connection to hand Dapper: every command it creates is a <see cref="WhizbangNpgsqlCommand"/>, so a statement
  /// Dapper sends is attributed, and healed when it meets a pooled session another client left read-only (#3019).
  /// Disposing it closes the connection.
  /// </summary>
  /// <param name="connectionString">The driver's connection string.</param>
  /// <param name="cancellationToken">Cancels the open.</param>
  /// <returns>The open connection, which the caller owns and disposes.</returns>
  internal static async ValueTask<System.Data.Common.DbConnection> OpenForDapperAsync(
      string connectionString, CancellationToken cancellationToken) =>
    new AttributedDbConnection(await OpenAsync(connectionString, cancellationToken).ConfigureAwait(false), ownsInner: true);
}
