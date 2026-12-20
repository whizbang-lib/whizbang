// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using Whizbang.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>Where a maintenance-cycle stored-form rewrite opens its connections, shared by every batched rewrite step.</summary>
/// <docs>fundamentals/identity/whizbang-ids#stored-form</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/StrongIdScalarRewriteIntegrationTests.cs:TheMaintenanceStep_FinishesWhatStartupLeft_ThenDoesNothingAsync</tests>
internal static class RewriteConnection {
  /// <summary>
  /// The connection string a rewrite's timeout is resolved from, and the factory its batches open connections with.
  /// </summary>
  /// <remarks>
  /// The role startup migrations use, when one is configured. Otherwise, on the maintenance lane (#2910), each
  /// connection is a clone of the lane slot's (named for the slot, unpooled, with its credentials, which an open
  /// connection's string no longer carries); off the lane, the context's own string.
  /// </remarks>
  internal static (string ConnectionString, Func<NpgsqlConnection> Open) For(IServiceProvider services, Type dbContextType, DbContext context) {
    var initConnectionString = SchemaInitConnection.For(services, dbContextType);
    var lane = initConnectionString is null ? PostgresArchiveConnection.LaneConnectionOf(services) : null;
    if (lane is null) {
      var connectionString = initConnectionString ?? context.Database.GetConnectionString()
        ?? throw new InvalidOperationException($"{TypeNameFormatter.SimpleName(dbContextType)} has no connection string to rewrite with.");
      return (connectionString, () => new NpgsqlConnection(connectionString));
    }
    var laneString = lane.ConnectionString;
    return (laneString, () => lane.CloneWith(laneString));
  }

  /// <summary>The schema a context's framework tables live in: its outbox's, or <c>public</c>.</summary>
  internal static string SchemaOf(DbContext context) {
    var schema = context.Model.FindEntityType(typeof(Whizbang.Core.Messaging.OutboxRecord))?.GetSchema();
    return string.IsNullOrWhiteSpace(schema) ? "public" : schema;
  }
}
