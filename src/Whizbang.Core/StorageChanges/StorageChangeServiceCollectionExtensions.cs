// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// Registers storage change events (#3241). <c>AddWhizbang()</c> calls it, so every service reads its watches from
/// <c>Whizbang:StorageChanges</c> and refuses to start when a watch asks for what its source cannot report; a storage
/// provider package registers the sources, and a Postgres driver keeps the reader's positions and dispatched ids in the
/// service's database.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#configuration</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeRegistrationTests.cs</tests>
public static class StorageChangeServiceCollectionExtensions {
  /// <summary>
  /// Registers the watches (bound from <c>Whizbang:StorageChanges</c> and checked against the sources when the host
  /// starts), the in-process ledger unless a driver registered one, the dispatcher publisher, what every trigger's
  /// save step saves through (<see cref="StorageChangeSaveServices"/>), what answers a provider that calls the service
  /// (<see cref="StorageChangeWebhooks"/>) and the worker, started at
  /// <see cref="Startup.StartupStage.Running"/>. Safe to call more than once.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The same collection.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeRegistrationTests.cs:AddWhizbang_RegistersStorageChanges_WithNothingWatchedAsync</tests>
  public static IServiceCollection AddWhizbangStorageChanges(this IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);
    if (services.Any(static d => d.ServiceType == typeof(Registered))) {
      return services;
    }
    services.AddSingleton(Registered.Instance);
    services.AddOptions<StorageChangeOptions>().ValidateOnStart();
    services.AddSingleton<IConfigureOptions<StorageChangeOptions>>(sp => new BindFromConfiguration(sp.GetService<IConfiguration>()));
    services.AddSingleton<IValidateOptions<StorageChangeOptions>>(sp => new RefuseWhatTheSourcesCannotServe(sp));
    services.TryAddSingleton<IStorageChangeLedger, InMemoryStorageChangeLedger>();
    services.TryAddSingleton<IStorageChangePublisher>(static sp => new DispatcherStorageChangePublisher(sp.GetRequiredService<IServiceScopeFactory>()));
    services.TryAddSingleton(static sp => new StorageChangeSaveServices(
      sp.GetRequiredService<IStorageChangeLedger>(), sp.GetRequiredService<IStorageChangePublisher>(), sp.GetRequiredService<IServiceScopeFactory>()));
    services.TryAddSingleton(static sp => new StorageChangeWebhooks(sp));
    Locks.LockServiceCollectionExtensions.AddWhizbangLocks(services);
    services.TryAddSingleton(static sp => new StorageChangeWorker(
      _sourcesFor(sp), sp.GetRequiredService<IOptions<StorageChangeOptions>>(),
      sp.GetRequiredService<StorageChangeSaveServices>(), sp.GetRequiredService<Locks.ILocks>(), sp.GetService<TimeProvider>(),
      sp.GetService<ILogger<StorageChangeWorker>>()));
    Startup.WhizbangWorkerServiceCollectionExtensions.AddWhizbangWorker(
      services, Startup.StartupStage.Running, static sp => sp.GetRequiredService<StorageChangeWorker>());
    return services;
  }

  /// <summary>
  /// Registers storage change events, then <paramref name="configure"/>, which runs after configuration is bound and so
  /// wins over it: for watches declared in code.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="configure">Adds watches or changes settings.</param>
  /// <returns>The same collection.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeRegistrationTests.cs:AWatchDeclaredInCode_IsCheckedAndReadLikeAConfiguredOneAsync</tests>
  public static IServiceCollection AddWhizbangStorageChanges(this IServiceCollection services, Action<StorageChangeOptions> configure) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(configure);
    services.AddWhizbangStorageChanges();
    services.Configure(configure);
    return services;
  }

  /// <summary>
  /// Registers a storage provider's change source, chosen when the container is built: the provider decides from its
  /// settings whether it has one, and says why when it has none. Registers storage change events too. A provider package
  /// calls it from its own registration, so a host that references the package and configures it needs no call.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="select">Builds the selection when the container is built.</param>
  /// <returns>The same collection.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeRegistrationTests.cs:AProvidersSelection_AddsItsSource_OrSaysWhyItHasNoneAsync</tests>
  public static IServiceCollection AddWhizbangStorageChangeSource(
      this IServiceCollection services, Func<IServiceProvider, StorageChangeSourceSelection> select) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(select);
    services.AddWhizbangStorageChanges();
    services.AddSingleton(select);
    return services;
  }

  // The sources the worker reads: none to build while nothing is watched, so a provider's clients are made only when used.
  private static IReadOnlyList<IStorageChangeSource> _sourcesFor(IServiceProvider services) =>
    services.GetRequiredService<IOptions<StorageChangeOptions>>().Value.Watches.Count == 0 ? [] : StorageChangeSourceSelection.Resolve(services);

  /// <summary>Marks the feature registered, so a second registration adds nothing.</summary>
  private sealed class Registered {
    public static readonly Registered Instance = new();
  }

  // Whizbang:StorageChanges, bound before any code configuration (registered first), so code given to the registration wins.
  private sealed class BindFromConfiguration(IConfiguration? configuration) : IConfigureOptions<StorageChangeOptions> {
    public void Configure(StorageChangeOptions options) {
      if (configuration is not null) {
        options.Bind(configuration);
      }
    }
  }

  // At start: every watch against the registered sources, and the settings' ranges. With no watch, no source is built: a
  // provider's selection reads its own options, whose refusal is its own to report.
  private sealed class RefuseWhatTheSourcesCannotServe(IServiceProvider services) : IValidateOptions<StorageChangeOptions> {
    public ValidateOptionsResult Validate(string? name, StorageChangeOptions options) {
      var refusal = options.Watches.Count == 0
        ? options.Refusal([])
        : options.Refusal(StorageChangeSourceSelection.Resolve(services), StorageChangeSourceSelection.ResolveInactive(services));
      return refusal is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(refusal);
    }
  }
}
