// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using ECommerce.Integration.TestUtilities.Fixtures;

namespace ECommerce.InMemory.Integration.Tests.Fixtures;

/// <summary>
/// Provides a shared InMemoryIntegrationFixture for all in-memory integration test classes.
/// TUnit will create this once and share it across all in-memory tests.
/// Uses InProcessTransport for fast, deterministic testing without Service Bus infrastructure.
/// </summary>
public static class SharedInMemoryFixtureSource {
  private static readonly SharedFixture<InMemoryIntegrationFixture> _shared = new(
    static _ => Task.FromResult(new InMemoryIntegrationFixture()),
    static (fixture, cancellationToken) => fixture.InitializeAsync(cancellationToken));

  [RequiresUnreferencedCode("EF Core in tests may use unreferenced code")]
  [RequiresDynamicCode("EF Core in tests may use dynamic code")]
  public static Task<InMemoryIntegrationFixture> GetFixtureAsync() => _shared.GetAsync();

  public static Task DisposeAsync() => _shared.DisposeAsync();
}
