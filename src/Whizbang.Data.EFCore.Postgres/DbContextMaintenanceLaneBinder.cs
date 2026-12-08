// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// Puts a maintenance-lane scope's context on the lane's connection (#2910): the work coordinator and every maintenance
/// step that opens the scoped context's connection then run on the slot, named
/// <c>whizbang-&lt;instance&gt;-maintenance-&lt;n&gt;</c>, instead of on a pooled connection the hot path shares.
/// </summary>
/// <remarks>
/// The context does not own the connection (the slot does), and it was opened before the context saw it, so the
/// context never closes it: a step's <c>OpenConnectionAsync</c> and <c>CloseConnectionAsync</c> pair leaves it open for
/// the next step, and the slot decides when it closes.
/// </remarks>
/// <param name="dbContextType">The context the driver was registered for.</param>
/// <param name="lanes">The host's lanes, which say which one this context's database has (#2939).</param>
/// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/MaintenanceLaneIntegrationTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/MultiDatabaseMaintenanceLaneTests.cs</tests>
internal sealed class DbContextMaintenanceLaneBinder(Type dbContextType, DbContextMaintenanceLanes lanes) : IMaintenanceLaneBinder {
  /// <inheritdoc />
  public IMaintenanceLane? LaneOf(IMaintenanceLane hostLane) => lanes.LaneOf(dbContextType, hostLane);

  /// <inheritdoc />
  public void Bind(IServiceProvider scopeServices, DbConnection connection) {
    ArgumentNullException.ThrowIfNull(scopeServices);
    ArgumentNullException.ThrowIfNull(connection);
    var context = (DbContext)scopeServices.GetRequiredService(dbContextType);
    context.Database.SetDbConnection(connection, contextOwnsConnection: false);
  }
}
