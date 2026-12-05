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

  [Test]
  public async Task APostgresDriver_KeepsTheConsumerDirectoryInItsDatabase_WithOrWithoutARegisteredConfigurationAsync() {
    // #2847 (D4): the consumer directory lives in the service's own database; resolving it opens no connection.
    var bare = new ServiceCollection();
    bare.AddWhizbangPostgresCoordination();
    await using var withoutConfiguration = bare.BuildServiceProvider();

    var configured = new ServiceCollection();
    configured.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
    configured.AddWhizbangPostgresCoordination();
    await using var withConfiguration = configured.BuildServiceProvider();

    await Assert.That(withoutConfiguration.GetRequiredService<Whizbang.Core.Addressing.IConsumerDirectoryStore>())
      .IsTypeOf<Whizbang.Data.Postgres.Addressing.PgConsumerDirectoryStore>();
    await Assert.That(withConfiguration.GetRequiredService<Whizbang.Core.Addressing.IConsumerDirectoryStore>())
      .IsTypeOf<Whizbang.Data.Postgres.Addressing.PgConsumerDirectoryStore>();
  }
}
