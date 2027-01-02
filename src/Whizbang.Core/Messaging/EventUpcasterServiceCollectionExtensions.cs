// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Registration for <see cref="IEventUpcaster"/>s and the <see cref="MessageUpcasterPipeline"/>.
/// Registration is explicit (no assembly scanning) so it is AOT-safe and the apply order is
/// the call order — register upcasters oldest-shape → newest-shape.
/// </summary>
/// <docs>fundamentals/events/event-upcasting</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventUpcasterRegistrationTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventUpcasterRegistrationTests.cs:AddEventUpcaster_RegistersUpcasterAndPipeline_InOrderAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventUpcasterRegistrationTests.cs:AddEventUpcaster_RegistersAsSingletonAsync</tests>
public static class EventUpcasterServiceCollectionExtensions {
  /// <summary>
  /// Registers <typeparamref name="TUpcaster"/> as an <see cref="IEventUpcaster"/> (singleton —
  /// upcasters are pure and stateless) and ensures the <see cref="MessageUpcasterPipeline"/> is
  /// resolvable. Upcasters apply in the order this is called.
  /// </summary>
  /// <typeparam name="TUpcaster">The upcaster implementation to register.</typeparam>
  /// <param name="services">The service collection.</param>
  /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
  public static IServiceCollection AddEventUpcaster<
      [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TUpcaster>(
      this IServiceCollection services)
      where TUpcaster : class, IEventUpcaster {
    ArgumentNullException.ThrowIfNull(services);

    // Append (not TryAdd) so multiple upcasters register and DI preserves call order in
    // IEnumerable<IEventUpcaster> — that order is the upcast-pass order.
    services.AddSingleton<IEventUpcaster, TUpcaster>();

    // One pipeline, built from whatever upcasters are registered (in order).
    services.TryAddSingleton(sp => new MessageUpcasterPipeline(sp.GetServices<IEventUpcaster>(), sp.GetServices<ICommandUpcaster>()));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ReplacedEventValidator>(static sp => new ReplacedEventValidator(sp)));

    return services;
  }

  /// <summary>
  /// Registers <typeparamref name="TUpcaster"/> as an <see cref="ICommandUpcaster"/>, in the same pipeline. Command
  /// upcasters apply in the order this is called.
  /// </summary>
  /// <typeparam name="TUpcaster">The upcaster implementation to register.</typeparam>
  /// <param name="services">The service collection.</param>
  /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
  public static IServiceCollection AddCommandUpcaster<
      [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TUpcaster>(
      this IServiceCollection services)
      where TUpcaster : class, ICommandUpcaster {
    ArgumentNullException.ThrowIfNull(services);
    services.AddSingleton<ICommandUpcaster, TUpcaster>();
    services.TryAddSingleton(sp => new MessageUpcasterPipeline(sp.GetServices<IEventUpcaster>(), sp.GetServices<ICommandUpcaster>()));
    return services;
  }
}
