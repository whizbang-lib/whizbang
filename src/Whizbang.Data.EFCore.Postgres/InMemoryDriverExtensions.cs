// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// Extension property for selecting InMemory as the EF Core driver for Whizbang perspectives.
/// Uses C# 14 extension blocks to add .InMemory property to IDriverOptions.
/// Only visible when Whizbang.Data.EFCore.Postgres package is referenced.
/// </summary>
public static class InMemoryDriverExtensions {
  /// <summary>
  /// Extension block for IDriverOptions.
  /// Adds .InMemory property for selecting EF Core InMemory provider as the database driver.
  /// </summary>
  extension(IDriverOptions options) {
    /// <summary>
    /// Configures EF Core InMemory provider as the database driver for perspectives.
    /// Registers IPerspectiveStore&lt;T&gt;, ILensQuery&lt;T&gt;, IInbox, IOutbox, and IEventStore
    /// for all discovered perspective models via source-generated AOT-compatible code.
    /// Uses InMemoryUpsertStrategy for fast, isolated testing.
    /// </summary>
    /// <returns>A WhizbangPerspectiveBuilder for further configuration.</returns>
    /// <exception cref="InvalidOperationException">Thrown if InMemory driver is used with non-EF Core storage.</exception>
    /// <example>
    /// <code>
    /// services
    ///     .AddWhizbangPerspectives()
    ///     .WithEFCore&lt;MyDbContext&gt;()
    ///     .WithDriver.InMemory;
    /// </code>
    /// </example>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InMemoryDriverExtensionsTests.cs:InMemory_WithValidEFCoreSelector_ReturnsWhizbangPerspectiveBuilderAsync</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InMemoryDriverExtensionsTests.cs:InMemory_ReturnedBuilder_HasSameServicesAsync</tests>
    /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InMemoryDriverExtensionsTests.cs:InMemory_WithNonEFCoreDriverOptions_ThrowsInvalidOperationExceptionAsync</tests>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "S2325:Methods and properties that don't access instance data should be static", Justification = "C# 14 extension property - cannot be static. SonarCloud doesn't recognize extension member syntax.")]
    public WhizbangPerspectiveBuilder InMemory {
      get {
        if (options is not EFCoreDriverSelector selector) {
          throw new InvalidOperationException(
              "InMemory driver can only be used with EF Core storage. " +
              "Call .WithEFCore<TDbContext>() before .WithDriver.InMemory");
        }

        // No SQL migration runs under WithDriver.InMemory; open the schema-readiness gate immediately
        // so live hosts and dispatchers never defer waiting for a migration that never executes.
        selector.Services.Replace(ServiceDescriptor.Singleton<ISchemaReadyGate>(SchemaReadyGate.AlreadyReady()));

        // Invoke model registration callback (infrastructure + perspectives)
        // This is registered by source-generated module initializer in consumer assembly
        // The generated code contains AOT-safe registration using concrete types
        ModelRegistrationRegistry.InvokeRegistration(
            selector.Services,
            selector.DbContextType,
            new InMemoryUpsertStrategy()
        );

        // Replace Postgres EFCoreEventStore registered by ModelRegistrationRegistry with pure InMemoryEventStore
        // (shared singleton backing instance exposed via scoped IEventStore so sync decorators resolve cleanly).
        selector.Services.RemoveAll<IEventStore>();
        selector.Services.AddSingleton<InMemoryEventStore>();
        selector.Services.AddScoped<IEventStore>(sp => sp.GetRequiredService<InMemoryEventStore>());

        // TURNKEY: Wrap IEventStore with sync tracking decorator
        // This enables perspective synchronization by tracking emitted events
        // before they reach the database (cross-scope sync support)
        selector.Services.DecorateEventStoreWithSyncTracking();

        // TURNKEY: Invoke perspective runner registration callbacks
        // This is registered by source-generated module initializer in consumer assembly
        // Automatically registers IPerspectiveRunnerRegistry, all runners, and PerspectiveWorker
        PerspectiveRunnerCallbackRegistry.InvokeRegistration(selector.Services);

        return new WhizbangPerspectiveBuilder(selector.Services);
      }
    }
  }
}
