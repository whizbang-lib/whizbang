// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.StorageChanges;
using Whizbang.Core.Workers;
using Whizbang.Data.Dapper.Postgres.Tests.Generated;
using Whizbang.Data.Postgres.Tests.StorageChangeSaves;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3241 on the Dapper driver: a storage change's event, its provider id and the source's position are saved in one
/// transaction, with nothing registered but the driver. The scenarios are shared with the EF Core driver
/// (<see cref="StorageChangeSaveScenarios"/>).
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#one-save</docs>
public class DapperStorageChangeSaveTests : PostgresTestBase {
  private ServiceProvider _services() => Services(ConnectionString);

  /// <summary>A real dispatcher and ledger over the test's database, and no worker.</summary>
  internal static ServiceProvider Services(string connectionString) {
    var services = new ServiceCollection();
    services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
    services.AddWhizbangPostgres(connectionString, JsonContextRegistry.CreateCombinedOptions(), initializeSchema: false, perspectiveEntries: []);
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(Guid.CreateVersion7(), "storage-change-svc", "host", 1));
    services.AddSingleton<IEnvelopeSerializer, EnvelopeSerializer>();
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    services.AddWhizbangLifecycleMessageDeserializer();
    services.AddWhizbangStorageChanges();
    var provider = services.BuildServiceProvider();
    // The test's database is a copy of the migrated template, so the dispatcher has no migration to wait for.
    provider.GetRequiredService<ISchemaReadyGate>().MarkReady();
    return provider;
  }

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
