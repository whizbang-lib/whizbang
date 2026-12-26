// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using HotChocolate;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Projections;
using HotChocolate.Data.Sorting;
using HotChocolate.Execution.Configuration;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Transports.HotChocolate.Querying;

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

    // The engine the service runs its generated lens fields on (#3166) decides the conventions, read when the schema is
    // built: on Whizbang's SQL engine the providers translate a lens field to SQL and leave every other field to
    // HotChocolate's queryable path; on Entity Framework Core the conventions are exactly those before the engine.
    // Registered first, so the conventions AddFiltering, AddSorting and AddProjections would try to add are not added.
    builder
      .TryAddConvention<IFilterConvention>(services => WhizbangLensQueryEngine.Of(services) == Core.Querying.QueryEngine.WhizbangSql
        ? new WhizbangSqlFilterConvention()
        : new WhizbangFilterConvention())
      .TryAddConvention<ISortConvention>(services => WhizbangLensQueryEngine.Of(services) == Core.Querying.QueryEngine.WhizbangSql
        ? new WhizbangSqlSortConvention()
        : new WhizbangSortConvention())
      .TryAddConvention<IProjectionConvention>(services => WhizbangLensQueryEngine.Of(services) == Core.Querying.QueryEngine.WhizbangSql
        ? new ProjectionConvention(descriptor => descriptor.Provider(new WhizbangSqlProjectionProvider()))
        : new ProjectionConvention(descriptor => descriptor.AddDefaults()));

    builder
        .AddFiltering<WhizbangFilterConvention>()
        .AddSorting<WhizbangSortConvention>()
        .AddProjections()
        .AddTypeConverter<char, string>(value => value.ToString())
        .AddTypeConverter<string, char>(value => value.Length == 1 ? value[0] : throw new GraphQLException(
          ErrorBuilder.New().SetMessage($"A char member takes a one-character string; '{value}' has {value.Length}.").Build()));

    // A char member is a one-character String (#3166): HotChocolate has no scalar for char and refuses the schema. Bound
    // after every other configuration, and only when nothing else bound char, so a host's own binding is the one used.
    builder.Services.PostConfigure<RequestExecutorSetup>(builder.Name, setup =>
      setup.OnConfigureSchemaBuilderHooks.Add(new OnConfigureSchemaBuilderAction((context, services) =>
        WhizbangCharBinding.TryBind(context.SchemaBuilder, services))));

    // [FieldPermission] is enforced wherever a lens type is built: protected fields are masked for a caller
    // without the permission and are not offered for filtering or sorting.
    // Created by a factory, not from its Type: HotChocolate activates a Type-registered interceptor through
    // ActivatorUtilities, and a native AOT publish trims the constructor that needs (#3142).
    builder.TryAddTypeInterceptor(_ => new FieldPermissionTypeInterceptor());

    // A perspective row's soft-delete key is a public property only so native AOT can map it (#3319); no output, filter
    // or sort field names it, so the live record's sentinel never reaches a client.
    builder.TryAddTypeInterceptor(_ => new PerspectiveRowStorageKeyTypeInterceptor());

    // A [WhizbangId] the schema uses is a UUID-string scalar named after the id (#2073).
    builder.AddWhizbangIds();

    return builder;
  }
}
