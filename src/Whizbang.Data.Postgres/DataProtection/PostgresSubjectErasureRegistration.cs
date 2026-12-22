// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Whizbang.Core.DataProtection;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// Registers the erasure cascade's work in the service's own database (#2980) over the driver's
/// <see cref="PostgresArchiveConnection"/>: the stream locator, the ledger and the row steps, one
/// <see cref="PostgresSubjectErasureStore"/>; and what scheduled erasure needs of the database (#3009): the catalog of
/// pending erasures and the receptor a fired one reaches. Both drivers call it, so a service that registers a key store
/// cascades and schedules erasures with nothing more to register.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamPurgeTests.cs:AddWhizbangPostgres_RegistersPurgeMarkersAndStreamPurger_BothOverloadsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/StreamPurgeTests.cs:Driver_RegistersThePurgeMarkersAndTheStreamPurgerAsync</tests>
internal static class PostgresSubjectErasureRegistration {
  /// <summary>Registers the store and its three roles; a host's own registration wins.</summary>
  /// <param name="services">The driver's service collection.</param>
  /// <param name="openForSchema">How the step that adds each read model's subject column reaches the database to change
  /// its tables: the schema role's connection when the driver has one; null uses the service's own.</param>
  internal static void Register(
      IServiceCollection services, Func<IServiceProvider, Func<CancellationToken, ValueTask<Npgsql.NpgsqlConnection>>?>? openForSchema = null) {
    services.TryAddSingleton(static sp => {
      var connection = sp.GetRequiredService<PostgresArchiveConnection>();
      return new PostgresSubjectErasureStore(connection.Open, connection.Schema, sp.GetService<TimeProvider>());
    });
    services.TryAddSingleton<ISubjectStreamLocator>(static sp => sp.GetRequiredService<PostgresSubjectErasureStore>());
    services.TryAddSingleton<ISubjectErasureLedger>(static sp => sp.GetRequiredService<PostgresSubjectErasureStore>());
    services.TryAddSingleton<ISubjectErasureRows>(static sp => sp.GetRequiredService<PostgresSubjectErasureStore>());
    // #3089: an eager re-encryption's documents and audit, found as the cascade finds what it clears.
    services.TryAddSingleton<ISubjectKeyReencryptionStore>(static sp => sp.GetRequiredService<PostgresSubjectErasureStore>());
    // #3009: scheduled erasure. The pending ones are read back from the temporal engine's schedules, and a fired
    // occurrence reaches the receptor that erases through the service's eraser.
    services.TryAddSingleton<IPendingSubjectErasureCatalog>(static sp => {
      var connection = sp.GetRequiredService<PostgresArchiveConnection>();
      return new PostgresPendingSubjectErasureCatalog(connection.Open, connection.Schema);
    });
    ScheduledSubjectErasureReceptorRegistrar.Register(services);
    // #3186: each protected member's stored form, reconciled at start and on an interval, with the rebuild that rewrites
    // a member's rows queued on the background rebuild queue and settled by the rebuilder.
    PerspectiveProtectedFormsRegistration.Register(services);
    // The read models record their subjects in their own rows, so the cascade finds a row keyed by any stream.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Startup.IStartupStep, PerspectiveSubjectIdsStartupStep>(
      sp => new PerspectiveSubjectIdsStartupStep(() => {
        var connection = sp.GetRequiredService<PostgresArchiveConnection>();
        return new PerspectiveSubjectIdsStartupStep.Target(openForSchema?.Invoke(sp) ?? connection.Open, connection.Open, connection.Schema);
      })));
  }
}
