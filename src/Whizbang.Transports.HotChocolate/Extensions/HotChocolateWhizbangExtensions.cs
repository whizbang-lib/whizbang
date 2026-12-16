// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using HotChocolate.Execution.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Whizbang.Transports.HotChocolate;

/// <summary>
/// Extension methods for registering Whizbang Lens support with HotChocolate GraphQL.
/// </summary>
/// <docs>apis/graphql/setup</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Tests/Unit/ServiceRegistrationTests.cs</tests>
/// <example>
/// services.AddGraphQLServer()
///     .AddWhizbangLenses()
///     .AddQueryType&lt;Query&gt;();
///
/// // With configuration
/// services.AddGraphQLServer()
///     .AddWhizbangLenses(options => {
///         options.DefaultScope = GraphQLLensScopes.All;
///         options.DefaultPageSize = 25;
///     });
/// </example>
public static class HotChocolateWhizbangExtensions {
  /// <summary>
  /// Adds Whizbang Lens support to HotChocolate with default options.
  /// Registers filter, sort, and projection conventions for <see cref="Whizbang.Core.Lenses.PerspectiveRow{TModel}"/> types.
  /// </summary>
  /// <param name="builder">The HotChocolate request executor builder.</param>
  /// <returns>The builder for chaining.</returns>
  public static IRequestExecutorBuilder AddWhizbangLenses(this IRequestExecutorBuilder builder)
      => builder.AddWhizbangLenses(_ => { });

  /// <summary>
  /// Adds Whizbang Lens support to HotChocolate with custom options.
  /// Registers filter, sort, and projection conventions for <see cref="Whizbang.Core.Lenses.PerspectiveRow{TModel}"/> types,
  /// the <see cref="FieldPermissionTypeInterceptor"/> that enforces <c>[FieldPermission]</c>, and a scalar for each
  /// <c>[WhizbangId]</c> type the schema uses (<see cref="HotChocolateWhizbangIdExtensions.AddWhizbangIds"/>).
  /// </summary>
  /// <param name="builder">The HotChocolate request executor builder.</param>
  /// <param name="configure">Action to configure <see cref="WhizbangGraphQLOptions"/>.</param>
  /// <returns>The builder for chaining.</returns>
  // AddFiltering<TConvention>() and AddSorting<TConvention>() register each convention by Type, and HotChocolate creates
  // it with ActivatorUtilities, so a trimmed or native publish keeps the constructors only when they are declared (#3142).
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(WhizbangFilterConvention))]
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(WhizbangSortConvention))]
  public static IRequestExecutorBuilder AddWhizbangLenses(
      this IRequestExecutorBuilder builder,
      Action<WhizbangGraphQLOptions> configure) {
    var options = new WhizbangGraphQLOptions();
    configure(options);

    builder.Services.AddSingleton(options);

    // The generated lens types read DefaultScope and the filter options while the schema is built.
    builder.ConfigureDescriptorContext(context => context.Features.Set(options));

    builder
        .AddFiltering<WhizbangFilterConvention>()
        .AddSorting<WhizbangSortConvention>()
        .AddProjections();

    // [FieldPermission] is enforced wherever a lens type is built: protected fields are masked for a caller
    // without the permission and are not offered for filtering or sorting.
    // Created by a factory, not from its Type: HotChocolate activates a Type-registered interceptor through
    // ActivatorUtilities, and a native AOT publish trims the constructor that needs (#3142).
    builder.TryAddTypeInterceptor(_ => new FieldPermissionTypeInterceptor());

    // A [WhizbangId] the schema uses is a UUID-string scalar named after the id (#2073).
    builder.AddWhizbangIds();

    return builder;
  }
}
