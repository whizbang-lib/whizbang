// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Driver-supplied factory that creates <see cref="IPerspectiveStore{TModel}"/> instances on demand (#3021),
/// allowing source-generated perspective registration callbacks to wire <see cref="IPerspectiveStore{TModel}"/>
/// turnkey without reflection or compile-time knowledge of the storage driver.
/// </summary>
/// <docs>fundamentals/perspectives/registry</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveStoreServiceCollectionExtensionsTests.cs</tests>
public interface IPerspectiveStoreFactory {
  /// <summary>
  /// Creates an <see cref="IPerspectiveStore{TModel}"/> for the given model type using the scoped service provider.
  /// </summary>
  /// <typeparam name="TModel">The perspective read-model type.</typeparam>
  /// <param name="serviceProvider">Scoped service provider used to resolve driver dependencies.</param>
  /// <returns>The store instance for <typeparamref name="TModel"/>.</returns>
  IPerspectiveStore<TModel> Create<TModel>(IServiceProvider serviceProvider) where TModel : class;
}

/// <summary>
/// Extension methods for driver-agnostic <see cref="IPerspectiveStore{TModel}"/> registration (#3021).
/// </summary>
/// <docs>fundamentals/perspectives/registry</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveStoreServiceCollectionExtensionsTests.cs</tests>
public static class PerspectiveStoreServiceCollectionExtensions {
  /// <summary>
  /// Registers a scoped <see cref="IPerspectiveStore{TModel}"/> backed by the registered
  /// <see cref="IPerspectiveStoreFactory"/> if the storage driver has not already registered one.
  /// </summary>
  /// <typeparam name="TModel">The perspective read-model type.</typeparam>
  /// <param name="services">The service collection.</param>
  /// <returns>The service collection for chaining.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveStoreServiceCollectionExtensionsTests.cs:TryAddPerspectiveStore_RegistersScopedStoreUsingFactoryAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveStoreServiceCollectionExtensionsTests.cs:TryAddPerspectiveStore_WhenAlreadyRegistered_DoesNotReplaceAsync</tests>
  public static IServiceCollection TryAddPerspectiveStore<TModel>(this IServiceCollection services)
      where TModel : class {
    ArgumentNullException.ThrowIfNull(services);
    services.TryAddScoped<IPerspectiveStore<TModel>>(static sp =>
      sp.GetRequiredService<IPerspectiveStoreFactory>().Create<TModel>(sp));
    return services;
  }
}
