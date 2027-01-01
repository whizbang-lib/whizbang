// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Addressing;

/// <summary>
/// Registers addressed delivery's dark half (#2847): the settings, the consumer directory and its store, the handshake,
/// its listener on the addressed-delivery control topic, and the hello the maintainer says on winning its role. Called
/// by the one transport registration, so every service with a transport takes part in the handshake and stamps what it
/// publishes (D7); a database driver replaces the in-process store with its own.
/// </summary>
/// <docs>messaging/addressed-delivery#configuration</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedStampingTransportTests.cs:EveryRegisteredTransport_IsWrappedByTheStampingDecoratorAsync</tests>
internal static class AddressedDeliveryServiceCollectionExtensions {
  private static readonly IConfiguration _empty = new ConfigurationBuilder().Build();

  /// <summary>Registers the services. Idempotent.</summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The same collection.</returns>
  internal static IServiceCollection AddWhizbangAddressedDelivery(this IServiceCollection services) {
    AddAddressedDeliveryOptions(services);
    services.AddMetrics();
    services.TryAddSingleton<WhizbangMetrics>();
    services.TryAddSingleton(static sp => new AddressedDeliveryMetrics(sp.GetRequiredService<WhizbangMetrics>().MeterFactory));
    services.TryAddSingleton<IConsumerDirectoryStore>(static sp => new InMemoryConsumerDirectoryStore(_time(sp)));
    services.TryAddSingleton(static sp => new ConsumerDirectory(
      sp.GetRequiredService<IConsumerDirectoryStore>(),
      sp.GetRequiredService<IOptions<AddressedDeliveryOptions>>(),
      _time(sp),
      sp.GetService<IMessageTypeCatalog>() ?? NullMessageTypeCatalog.Instance,
      sp.GetRequiredService<AddressedDeliveryMetrics>(),
      sp.GetService<ILogger<ConsumerDirectory>>() ?? NullLogger<ConsumerDirectory>.Instance));
    services.TryAddSingleton<IConsumerDirectory>(static sp => sp.GetRequiredService<ConsumerDirectory>());
    services.TryAddSingleton(static sp => new AddressedDeliveryHandshake(
      sp.GetRequiredService<ConsumerDirectory>(),
      sp.GetRequiredService<IConsumerDirectoryStore>(),
      new AddressedDeliveryTransportSender(
        sp.GetRequiredService<Transports.ITransport>(),
        sp.GetService<IEnvelopeSerializer>() ?? new EnvelopeSerializer(),
        OperatingMode.TransportRegistration.InstanceOf(sp),
        _time(sp)),
      OperatingMode.TransportRegistration.InstanceOf(sp),
      () => KeepSetOf(sp),
      sp.GetService<ISignalBus>() ?? NullSignalBus.Instance,
      sp.GetRequiredService<IOptions<AddressedDeliveryOptions>>(),
      _time(sp),
      sp.GetRequiredService<AddressedDeliveryMetrics>(),
      sp.GetService<ILogger<AddressedDeliveryHandshake>>() ?? NullLogger<AddressedDeliveryHandshake>.Instance,
      // #3067: the capability the driver registered, announced in the hello.
      sp.GetService<IntegrityCapabilityAnnouncement>()));
    services.TryAddSingleton<IAddressedDeliveryFleet>(static sp => sp.GetRequiredService<AddressedDeliveryHandshake>());
    services.TryAddSingleton(static sp => new AddressedDeliveryWorker(
      sp.GetRequiredService<AddressedDeliveryHandshake>(),
      sp.GetRequiredService<Transports.ITransport>(),
      sp.GetService<IEnvelopeSerializer>() ?? new EnvelopeSerializer(),
      OperatingMode.TransportRegistration.InstanceOf(sp),
      sp.GetService<IReceptorRegistry>() ?? NullReceptorRegistry.Instance,
      sp.GetRequiredService<IOptions<AddressedDeliveryOptions>>(),
      _time(sp),
      sp.GetRequiredService<AddressedDeliveryMetrics>(),
      // Says hello at start only where no role election decides who speaks for the service.
      () => !ElectsTheMaintainer(sp),
      () => MaintainerDuty.IsThisInstancesTurn(sp),
      sp.GetService<ILogger<AddressedDeliveryWorker>>() ?? NullLogger<AddressedDeliveryWorker>.Instance,
      // #2045: the instance's one run permit, when the host runs the worker pipeline (which registers it).
      sp.GetService<Whizbang.Core.RunControl.WhizbangRunPermit>() ?? new Whizbang.Core.RunControl.WhizbangRunPermit()));
    services.AddHostedServiceAtStage(StartupStage.Coordinate, static sp => sp.GetRequiredService<AddressedDeliveryWorker>());
    // The existing role election picks the instance that says hello for the service (2026-12-06, item 1).
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IDutyAcquisitionHandler, AddressedDeliveryHelloOnAcquisition>(
      static sp => new AddressedDeliveryHelloOnAcquisition(
        sp.GetRequiredService<AddressedDeliveryWorker>(),
        sp.GetRequiredService<AddressedDeliveryHandshake>(),
        sp.GetRequiredService<IOptions<AddressedDeliveryOptions>>())));
    return services;
  }

  /// <summary>Binds <see cref="AddressedDeliveryOptions"/> from <see cref="AddressedDeliveryOptions.SECTION"/> and
  /// validates it when the host starts. Idempotent.</summary>
  /// <param name="services">The service collection.</param>
  internal static void AddAddressedDeliveryOptions(IServiceCollection services) {
    services.AddOptions<AddressedDeliveryOptions>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AddressedDeliveryOptions>, AddressedDeliveryOptionsValidator>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<AddressedDeliveryOptions>, AddressedDeliveryBinding>());
  }

  /// <summary>What this instance keeps now, from the registered sources (read again on every cycle).</summary>
  /// <param name="services">The provider.</param>
  /// <returns>The keep set.</returns>
  internal static KeepSet KeepSetOf(IServiceProvider services) =>
    KeepSetEnumerator.Enumerate(new KeepSetSources(
      services.GetService<IMessageTypeCatalog>() ?? NullMessageTypeCatalog.Instance,
      services.GetService<IConsumerRegistry>(),
      services.GetService<IReceptorRegistry>() ?? NullReceptorRegistry.Instance,
      services.GetService<IEventMarkerResolver>(),
      services.GetService<IMessageDiscardPolicy>(),
      // The registration adds the options infrastructure, so the routing options always resolve (to the defaults).
      services.GetRequiredService<IOptions<RoutingOptions>>().Value.AbsorbedNamespaces,
      [.. services.GetServices<IRuntimeEventSubscription>().Select(s => s.EventType)]));

  private static TimeProvider _time(IServiceProvider services) => services.GetService<TimeProvider>() ?? TimeProvider.System;

  /// <summary>Whether a role election decides which instance holds the maintainer duty (the holder loop manages it).</summary>
  internal static bool ElectsTheMaintainer(IServiceProvider services) =>
    services.GetService<DutyHolderWorker>() is { } holder && holder.Roles.Contains(StartupDuties.MAINTAINER, StringComparer.Ordinal);

  /// <summary>Applies <c>Whizbang:AddressedDelivery</c> to <see cref="AddressedDeliveryOptions"/>.</summary>
  /// <param name="services">The provider the host's configuration is read from.</param>
  private sealed class AddressedDeliveryBinding(IServiceProvider services) : IConfigureOptions<AddressedDeliveryOptions> {
    public void Configure(AddressedDeliveryOptions options) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
      (services.GetService<IConfiguration>()?.GetSection(AddressedDeliveryOptions.SECTION) ?? _empty).Bind(options);
#pragma warning restore IL2026
    }
  }
}
