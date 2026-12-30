// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres.StorageChanges;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3241: the receptor of a polled storage change source's ticks is registered by the coordination both Postgres drivers
/// share, so a Dapper host that has the temporal engine answers them as an EF Core one does.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PostgresCoordinationRegistration.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/StorageChanges/StorageChangePollDueReceptor.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#how-a-polled-source-is-read</docs>
public class DapperStorageChangePollRegistrationTests {
  [Test]
  public async Task AddWhizbangPostgres_RegistersTheReceptorOfThePollTicks_OnceAsync() {
    var services = new ServiceCollection();

    services.AddWhizbangPostgres("Host=localhost;Database=unused", new JsonSerializerOptions(), initializeSchema: false, []);
    services.AddWhizbangStorageChangePolling();

    await Assert.That(services.Count(static d => d.ServiceType == typeof(IHostedService)
      && d.ImplementationFactory is Func<IServiceProvider, StorageChangePollDueReceptorRegistrar>)).IsEqualTo(1);
  }
}
