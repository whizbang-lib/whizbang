// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Observability;
using Whizbang.Core.RunControl;
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// DI wiring for the operating state (#2712). <c>AddWhizbang</c> and every transport registration call
/// <see cref="AddWhizbangOperatingState"/>, so no host that can reach a broker runs without it.
/// </summary>
/// <docs>operations/operating-mode/operating-mode</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeServiceCollectionExtensionsTests.cs</tests>
public static class OperatingModeServiceCollectionExtensions {
  /// <summary>How long the startup resolution waits between attempts.</summary>
  public static readonly TimeSpan ResolutionRetryDelay = TimeSpan.FromSeconds(5);

  /// <summary>
  /// Registers the operating state, its controller, its options (bound from <c>Whizbang:OperatingMode</c>,
  /// <c>Whizbang:OperatingModes</c> and <c>Whizbang:EnvironmentId</c>), the environment fence when a binding store is
  /// registered, and the startup resolution. Idempotent.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The same collection.</returns>
  public static IServiceCollection AddWhizbangOperatingState(this IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);
    if (services.Any(d => d.ServiceType == typeof(OperatingStateEngine))) {
      return services;
    }
    services.AddOptions<OperatingModeOptions>();
    services.AddOptions<OperatingModeHttpOptions>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<OperatingModeOptions>, ConfigureOperatingModeOptions>(
      static sp => new ConfigureOperatingModeOptions(sp.GetService<IConfiguration>())));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IOptionsChangeTokenSource<OperatingModeOptions>, OperatingModeOptionsChangeTokenSource>(
      static sp => new OperatingModeOptionsChangeTokenSource(sp.GetService<IConfiguration>())));
    services.TryAddSingleton(static sp => new EnvironmentFenceHolder(_fenceOf(sp)));
    services.AddSingleton(static sp => new OperatingStateEngine(
      sp.GetRequiredService<IOptionsMonitor<OperatingModeOptions>>(),
      sp.GetServices<OperatingCapabilityDeclaration>(),
      sp.GetService<IOperatingStateStore>(),
      sp.GetRequiredService<EnvironmentFenceHolder>().Fence,
      sp.GetServices<IOperatingModeParticipant>(),
      () => sp.GetServices<IOperatingModeGate>(),
      () => sp.GetService<ISignalBus>(),
      sp.GetService<WhizbangRunPermit>(),
      sp.GetService<TimeProvider>(),
      sp.GetLoggerOrNullLogger<OperatingStateEngine>(),
      sp.GetService<System.Diagnostics.Metrics.IMeterFactory>()) {
      // #2713: the fleet request's authorizer, the control topic it travels on, the sinks every event goes to, and the
      // service and instance the events name; each resolved when first used, so registering the state builds nothing.
      Authorizer = () => sp.GetService<Fleet.IOperatingModeChangeAuthorizer>(),
      ControlChannel = () => sp.GetService<Fleet.IOperatingModeControlChannel>(),
      EventSinks = () => sp.GetServices<Fleet.IOperatingModeEventSink>(),
      Identity = () => _identityOf(sp),
    });
    // #2713: the default authorizer (tighten yes, loosen no) and the fleet-state view, kept in this process unless a
    // database driver registers a shared store. The view records this instance's own events as they are emitted.
    services.TryAddSingleton<Fleet.IOperatingModeChangeAuthorizer, Fleet.DefaultOperatingModeChangeAuthorizer>();
    services.TryAddSingleton<Fleet.IOperatingFleetStore, Fleet.InMemoryOperatingFleetStore>();
    services.TryAddSingleton(static sp => new Fleet.OperatingFleetState(sp.GetRequiredService<Fleet.IOperatingFleetStore>()));
    services.TryAddSingleton<Fleet.IOperatingFleetState>(static sp => sp.GetRequiredService<Fleet.OperatingFleetState>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Fleet.IOperatingModeEventSink, Fleet.OperatingFleetState>(
      static sp => sp.GetRequiredService<Fleet.OperatingFleetState>()));
    // #2714: the application hooks. The external-effect gate (with the dry-run ledger, logged unless a database driver
    // registers its table), [RequiresCapability] on every receptor invocation path, and the filter that gates every
    // IHttpClientFactory client: all registered here, so none depends on an application remembering it.
    services.TryAddSingleton<IDryRunLedger>(static sp => new LoggingDryRunLedger(sp.GetLoggerOrNullLogger<LoggingDryRunLedger>()));
    services.TryAddSingleton(static sp => new ExternalEffectGate(
      sp.GetRequiredService<IOperatingState>(),
      sp.GetRequiredService<IDryRunLedger>(),
      sp.GetServices<IExternalEffectSubstitute>(),
      () => _identityOf(sp),
      sp.GetService<TimeProvider>() ?? TimeProvider.System,
      sp.GetLoggerOrNullLogger<ExternalEffectGate>(),
      sp.GetService<System.Diagnostics.Metrics.IMeterFactory>()));
    services.TryAddSingleton<IExternalEffectGate>(static sp => sp.GetRequiredService<ExternalEffectGate>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Security.IReceptorInterceptor, RequiresCapabilityInterceptor>(
      static sp => new RequiresCapabilityInterceptor(sp.GetRequiredService<ExternalEffectGate>(), sp.GetServices<IExternalEffectSubstitute>())));
    // By type, so a guard test can see that it is the operating state's filter.
    services.TryAddEnumerable(
      ServiceDescriptor.Singleton<Microsoft.Extensions.Http.IHttpMessageHandlerBuilderFilter, OperatingModeHttpMessageHandlerBuilderFilter>());
    services.TryAddSingleton<IOperatingState>(static sp => sp.GetRequiredService<OperatingStateEngine>());
    services.TryAddSingleton<IOperatingModeController>(static sp => sp.GetRequiredService<OperatingStateEngine>());
    services.TryAddSingleton(static sp => new OperatingStateResolutionService(
      sp.GetRequiredService<IOperatingState>(),
      sp.GetService<IWhizbangInstanceExit>(),
      sp.GetService<TimeProvider>(),
      ResolutionRetryDelay,
      sp.GetLoggerOrNullLogger<OperatingStateResolutionService>()));
    services.AddHostedServiceAtStage(StartupStage.Coordinate, static sp => sp.GetRequiredService<OperatingStateResolutionService>());
    // #2988: watches this instance's datastore, stops it pulling messages while that cannot be reached, and disconnects it
    // after the fault window. A database driver registers the probe; without one nothing is watched.
    Configuration.ProcessWideOptionsBinding.AddDatastoreConnection(services);
    Configuration.ProcessWideOptionsBinding.AddDatabaseAvailability(services);
    services.TryAddSingleton<DatastoreConnection>();
    services.TryAddSingleton(static sp => new DatastoreConnectionMonitor(
      sp.GetService<IDatastoreProbe>(),
      sp.GetRequiredService<OperatingStateEngine>(),
      sp.GetRequiredService<DatastoreConnection>(),
      sp.GetRequiredService<Whizbang.Core.Workers.IDatabaseAvailability>(),
      sp.GetRequiredService<IOptions<DatastoreConnectionOptions>>().Value,
      (sp.GetService<Whizbang.Core.Health.WhizbangHealthOptions>() ?? new Whizbang.Core.Health.WhizbangHealthOptions()).FaultAfter,
      sp.GetService<TimeProvider>() ?? TimeProvider.System,
      sp.GetLoggerOrNullLogger<DatastoreConnectionMonitor>(),
      sp.GetService<System.Diagnostics.Metrics.IMeterFactory>()));
    services.AddHostedServiceAtStage(StartupStage.Coordinate, static sp => sp.GetRequiredService<DatastoreConnectionMonitor>());
    // ReadOnly refuses new commands at the dispatcher: one dispatch-policy hook covers every dispatch path.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Dispatch.Policy.IDispatchPolicyHook, OperatingModeCommandAcceptanceHook>(
      static sp => new OperatingModeCommandAcceptanceHook(sp.GetRequiredService<IOperatingState>())));
    // The effective mode on health: anything but Normal reports PausedByDesign, with the mode and the reason.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Health.IWhizbangHealthSource, OperatingModeHealthSource>(
      static sp => new OperatingModeHealthSource(sp.GetRequiredService<IOperatingState>())));
    return services;
  }

  /// <summary>
  /// Declares an application capability and what each mode does with it by default. Configuration overrides the
  /// defaults; a mode left out gives it <see cref="OperatingCapabilities.EXTERNAL"/>'s outcome in that mode.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="name">The capability's name.</param>
  /// <param name="configure">Sets the default outcome per mode (<see cref="OperatingCapabilityBuilder.When"/>).</param>
  /// <returns>The same collection.</returns>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeServiceCollectionExtensionsTests.cs:AddOperatingCapability_IsSeenByTheStateAsync</tests>
  public static IServiceCollection AddOperatingCapability(
      this IServiceCollection services, string name, Action<OperatingCapabilityBuilder>? configure = null) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentException.ThrowIfNullOrWhiteSpace(name);
    var builder = new OperatingCapabilityBuilder();
    configure?.Invoke(builder);
    services.AddSingleton(builder.Build(name));
    return services.AddWhizbangOperatingState();
  }

  /// <summary>Registers a participant that reacts to the operating state's transitions.</summary>
  /// <typeparam name="TParticipant">The participant.</typeparam>
  /// <param name="services">The service collection.</param>
  /// <returns>The same collection.</returns>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeServiceCollectionExtensionsTests.cs:AddOperatingModeParticipant_IsToldOfTransitionsAsync</tests>
  public static IServiceCollection AddOperatingModeParticipant<
      [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TParticipant>(this IServiceCollection services)
      where TParticipant : class, IOperatingModeParticipant {
    ArgumentNullException.ThrowIfNull(services);
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IOperatingModeParticipant, TParticipant>());
    return services.AddWhizbangOperatingState();
  }

  /// <summary>The service and instance this process runs as; an unnamed one when no instance provider is registered.</summary>
  internal static Fleet.OperatingModeIdentity _identityOf(IServiceProvider sp) =>
    sp.GetService<IServiceInstanceProvider>() is { } provider
      ? new Fleet.OperatingModeIdentity(provider.ServiceName, provider.InstanceId)
      : new Fleet.OperatingModeIdentity("unnamed", Guid.Empty);

  private static EnvironmentFence? _fenceOf(IServiceProvider sp) {
    if (sp.GetService<IEnvironmentBindingStore>() is not { } store) {
      return null;
    }
    var instance = sp.GetService<IServiceInstanceProvider>() is { } provider ? provider.ServiceName + "/" + provider.InstanceId : "instance";
    return new EnvironmentFence(
      store,
      sp.GetService<IEnvironmentBrokerMarker>(),
      () => sp.GetRequiredService<IOptionsMonitor<OperatingModeOptions>>().CurrentValue.EnvironmentId,
      sp.GetService<TimeProvider>(),
      instance);
  }

  /// <summary>Holds the fence, which is absent without a binding store (a singleton cannot be registered as null).</summary>
  internal sealed record EnvironmentFenceHolder(EnvironmentFence? Fence);
}

/// <summary>Reloads <see cref="OperatingModeOptions"/> when configuration reloads.</summary>
/// <param name="configuration">The host's configuration; null never reloads.</param>
/// <docs>operations/operating-mode/changing-the-mode</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeServiceCollectionExtensionsTests.cs:AConfigurationReload_ChangesTheStateAsync</tests>
public sealed class OperatingModeOptionsChangeTokenSource(IConfiguration? configuration) : IOptionsChangeTokenSource<OperatingModeOptions> {
  /// <inheritdoc />
  public string? Name => Options.DefaultName;

  /// <inheritdoc />
  public Microsoft.Extensions.Primitives.IChangeToken GetChangeToken() =>
    configuration?.GetReloadToken() ?? NullChangeToken.Instance;

  private sealed class NullChangeToken : Microsoft.Extensions.Primitives.IChangeToken {
    public static NullChangeToken Instance { get; } = new();
    public bool HasChanged => false;
    public bool ActiveChangeCallbacks => false;
    public IDisposable RegisterChangeCallback(Action<object?> callback, object? state) => EmptyDisposable.Instance;
  }

  private sealed class EmptyDisposable : IDisposable {
    public static EmptyDisposable Instance { get; } = new();
    public void Dispose() {
      // nothing registered
    }
  }
}
