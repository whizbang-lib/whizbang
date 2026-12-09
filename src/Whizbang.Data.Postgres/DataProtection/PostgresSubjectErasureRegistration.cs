// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Whizbang.Core.DataProtection;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// Registers the erasure cascade's work in the service's own database (#2980) over the driver's
/// <see cref="PostgresArchiveConnection"/>: the stream locator, the ledger and the row steps, one
/// <see cref="PostgresSubjectErasureStore"/>. Both drivers call it, so a service that registers a key store cascades
/// erasures with nothing more to register.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#the-erasure-cascade</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamPurgeTests.cs:AddWhizbangPostgres_RegistersPurgeMarkersAndStreamPurger_BothOverloadsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/StreamPurgeTests.cs:Driver_RegistersThePurgeMarkersAndTheStreamPurgerAsync</tests>
internal static class PostgresSubjectErasureRegistration {
  /// <summary>Registers the store and its three roles; a host's own registration wins.</summary>
  /// <param name="services">The driver's service collection.</param>
  internal static void Register(IServiceCollection services) {
    services.TryAddSingleton(static sp => {
      var connection = sp.GetRequiredService<PostgresArchiveConnection>();
      return new PostgresSubjectErasureStore(connection.Open, connection.Schema, sp.GetService<TimeProvider>());
    });
    services.TryAddSingleton<ISubjectStreamLocator>(static sp => sp.GetRequiredService<PostgresSubjectErasureStore>());
    services.TryAddSingleton<ISubjectErasureLedger>(static sp => sp.GetRequiredService<PostgresSubjectErasureStore>());
    services.TryAddSingleton<ISubjectErasureRows>(static sp => sp.GetRequiredService<PostgresSubjectErasureStore>());
    // The read models record their subjects in their own rows, so the cascade finds a row keyed by any stream.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Startup.IStartupStep, PerspectiveSubjectIdsStartupStep>(
      static sp => {
        var connection = sp.GetRequiredService<PostgresArchiveConnection>();
        return new PerspectiveSubjectIdsStartupStep(connection.Open, connection.Schema);
      }));
  }
}
