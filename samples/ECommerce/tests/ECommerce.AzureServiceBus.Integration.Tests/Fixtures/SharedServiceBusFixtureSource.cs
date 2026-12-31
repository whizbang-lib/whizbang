// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using ECommerce.Integration.TestUtilities.Fixtures;

namespace ECommerce.Integration.Tests.Fixtures;

/// <summary>
/// Provides a shared ServiceBusIntegrationFixture for all ServiceBus integration test classes.
/// Creates the fixture once (PostgreSQL database, hosts, schema init) and reuses across tests.
/// Tests call CleanupDatabaseAsync between runs for isolation.
/// Follows the same pattern as SharedInMemoryFixtureSource.
/// </summary>
public static class SharedServiceBusFixtureSource {
  private static readonly SharedFixture<ServiceBusIntegrationFixture> _shared = new(
    static async cancellationToken => {
      var (connectionString, sharedClient) = await SharedFixtureSource.GetSharedResourcesAsync(cancellationToken);
      return new ServiceBusIntegrationFixture(connectionString, sharedClient, 0);
    },
    static (fixture, cancellationToken) => fixture.InitializeAsync(cancellationToken));

  /// <summary>The shared fixture once it has started, else <see langword="null"/>; never creates one.</summary>
  public static ServiceBusIntegrationFixture? Current => _shared.Current;

  [RequiresUnreferencedCode("Test code - reflection allowed")]
  [RequiresDynamicCode("Test code - reflection allowed")]
  public static Task<ServiceBusIntegrationFixture> GetFixtureAsync() => _shared.GetAsync();

  public static Task DisposeAsync() => _shared.DisposeAsync();
}
