// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.OperatingMode;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2713, #2714: a Postgres driver keeps the fleet-state view and the dry-run ledger in its database, in place of the
/// in-process ones, whichever registration ran first. Resolving them opens no connection.
/// </summary>
[Category("OperatingMode")]
public class PostgresOperatingModeRegistrationTests {
  [Test]
  public async Task APostgresDriver_KeepsTheFleetViewAndTheLedgerInItsDatabase_InEitherOrderAsync() {
    var coreFirst = new ServiceCollection();
    coreFirst.AddWhizbangOperatingState();
    coreFirst.AddWhizbangPostgresCoordination();
    await using var withoutLogging = coreFirst.BuildServiceProvider();

    await Assert.That(withoutLogging.GetRequiredService<IOperatingFleetStore>()).IsTypeOf<PgOperatingStateStore>();
    await Assert.That(withoutLogging.GetRequiredService<IDryRunLedger>()).IsTypeOf<PgDryRunLedger>();

    var driverFirst = new ServiceCollection();
    driverFirst.AddLogging();
    driverFirst.AddWhizbangPostgresCoordination();
    driverFirst.AddWhizbangOperatingState();
    await using var withLogging = driverFirst.BuildServiceProvider();

    await Assert.That(withLogging.GetRequiredService<IOperatingFleetStore>()).IsTypeOf<PgOperatingStateStore>();
    await Assert.That(withLogging.GetRequiredService<IDryRunLedger>()).IsTypeOf<PgDryRunLedger>();
  }
}
