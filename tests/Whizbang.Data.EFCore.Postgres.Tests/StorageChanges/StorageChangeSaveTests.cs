// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.StorageChanges;
using Whizbang.Data.EFCore.Postgres.Tests.StreamModels;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.StorageChanges;
using Whizbang.Data.Postgres.Tests.StorageChangeSaves;

namespace Whizbang.Data.EFCore.Postgres.Tests.StorageChanges;

/// <summary>
/// #3241 on the EF Core driver: a storage change's event, its provider id and the source's position are saved in one
/// transaction. The scenarios are shared with the Dapper driver (<see cref="StorageChangeSaveScenarios"/>).
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#one-save</docs>
[Category("Shard2")]
public class StorageChangeSaveTests : EFCoreTestBase {
  private ServiceProvider _services() => Services(CreateDbContext, ConnectionString);

  /// <summary>A real dispatcher and ledger over the test's database, and no worker.</summary>
  internal static ServiceProvider Services(Func<WorkCoordinationDbContext> createDbContext, string connectionString) => StreamModelHost.Compose(createDbContext, services => {
    services.AddWhizbangStorageChanges();
    services.AddSingleton(new Whizbang.Core.Messaging.WorkCoordinatorOptions { PartitionCount = 4 });
    services.AddSingleton<IStorageChangeLedger>(new PgStorageChangeLedger(
      Options.Create(new WhizbangNotificationOptions()), new ConfigurationBuilder().Build(), new DriverConnectionStringFallback(connectionString)));
  });

  public static IEnumerable<string> WrittenTables() => StorageChangeSaveScenarios.WrittenTables;

  [Test]
  [MethodDataSource(nameof(WrittenTables))]
  public async Task ACrash_WhileATableIsWritten_LosesNothing_AndDispatchesOnceAsync(string table, CancellationToken cancellationToken) {
    await using var services = _services();
    await StorageChangeSaveScenarios.ACrash_WhileATableIsWritten_LosesNothing_AndDispatchesOnceAsync(services, ConnectionString, table, cancellationToken);
  }

  [Test]
  public async Task ACrash_BetweenTheSaveAndTheAcknowledgment_DispatchesNothingAgainAsync(CancellationToken cancellationToken) {
    await using var services = _services();
    await StorageChangeSaveScenarios.ACrash_BetweenTheSaveAndTheAcknowledgment_DispatchesNothingAgainAsync(services, ConnectionString, cancellationToken);
  }

  [Test]
  public async Task TwoCallers_WithTheSamePushedChange_DispatchItOnceAsync(CancellationToken cancellationToken) {
    await using var services = _services();
    await StorageChangeSaveScenarios.TwoCallers_WithTheSamePushedChange_DispatchItOnceAsync(services, ConnectionString, cancellationToken);
  }

  [Test]
  public async Task TwoCallers_WithOverlappingBatches_DispatchEveryChangeOnceAsync(CancellationToken cancellationToken) {
    await using var services = _services();
    await StorageChangeSaveScenarios.TwoCallers_WithOverlappingBatches_DispatchEveryChangeOnceAsync(services, ConnectionString, cancellationToken);
  }

  [Test]
  public async Task TwoReaders_OfTheSamePosition_SaveItOnceAsync(CancellationToken cancellationToken) {
    await using var services = _services();
    await StorageChangeSaveScenarios.TwoReaders_OfTheSamePosition_SaveItOnceAsync(services, ConnectionString, cancellationToken);
  }
}
