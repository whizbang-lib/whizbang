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
/// provider package registers the sources, and a Postgres driver keeps their positions and dispatched ids in the service's
/// database and answers the ticks of the polled ones.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#configuration</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeRegistrationTests.cs</tests>
public static class StorageChangeServiceCollectionExtensions {
  /// <summary>
  /// Registers the watches (bound from <c>Whizbang:StorageChanges</c> and checked against the sources when the host
  /// starts), the in-process ledger unless a driver registered one, the dispatcher publisher, what every trigger's
  /// save step saves through (<see cref="StorageChangeSaveServices"/>), what answers a provider that calls the service
  /// (<see cref="StorageChangeWebhooks"/>), the poller of the sources read on a schedule and what keeps their schedules
  /// (<see cref="StorageChangePollScheduler"/>, started at <see cref="Startup.StartupStage.AcceptingCommands"/>), and the
  /// worker that receives from the ones that push, started at <see cref="Startup.StartupStage.Running"/>. Safe to call more
  /// than once.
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
    services.TryAddSingleton(static sp => new StorageChangePoller(
      _sourcesFor(sp), sp.GetRequiredService<IOptions<StorageChangeOptions>>(), sp.GetRequiredService<StorageChangeSaveServices>(),
      sp.GetService<TimeProvider>(), sp.GetService<ILogger<StorageChangePoller>>()));
    services.TryAddSingleton(static sp => new StorageChangePollScheduler(
      sp.GetRequiredService<StorageChangePoller>(), sp.GetRequiredService<IOptions<StorageChangeOptions>>(),
      sp.GetService<Temporal.IScheduleManager>, sp.GetService<Versioning.IOnlineVersionReader>, sp.GetService<TimeProvider>(),
      sp.GetService<ILogger<StorageChangePollScheduler>>()));
    Startup.WhizbangWorkerServiceCollectionExtensions.AddWhizbangWorker(
      services, Startup.StartupStage.AcceptingCommands, static sp => sp.GetRequiredService<StorageChangePollScheduler>());
    services.TryAddSingleton(static sp => new StorageChangeWorker(
      _sourcesFor(sp), sp.GetRequiredService<IOptions<StorageChangeOptions>>(),
      sp.GetRequiredService<StorageChangeSaveServices>(), sp.GetService<RunControl.WhizbangRunPermit>(), sp.GetService<TimeProvider>(),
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

  // The sources to read: none to build while nothing is watched, so a provider's clients are made only when used.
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

  // At start: every watch against the registered sources, the settings' ranges, and what reading a polled source needs. With
  // no watch, no source is built: a provider's selection reads its own options, whose refusal is its own to report.
  private sealed class RefuseWhatTheSourcesCannotServe(IServiceProvider services) : IValidateOptions<StorageChangeOptions> {
    public ValidateOptionsResult Validate(string? name, StorageChangeOptions options) {
      var refusal = options.Watches.Count == 0 ? options.Refusal([]) : _watchesRefusal(options);
      return refusal is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(refusal);
    }

    private string? _watchesRefusal(StorageChangeOptions options) {
      var sources = StorageChangeSourceSelection.Resolve(services);
      return options.Refusal(sources, StorageChangeSourceSelection.ResolveInactive(services))
        ?? StorageChangePollRequirements.Refusal(options, sources, services);
    }
  }
}
