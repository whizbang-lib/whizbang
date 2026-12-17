// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Sorting;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Whizbang.Core.Configuration;

namespace Whizbang.Transports.HotChocolate.Querying;

/// <summary>
/// Which engine runs a schema's generated lens fields: the service's one setting,
/// <see cref="WhizbangCoreOptions.QueryEngine"/>, read once when the schema is built (#3166, #3177).
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Tests/Unit/WhizbangLensQueryEngineTests.cs</tests>
public static class WhizbangLensQueryEngine {
  /// <summary>The engine the service is configured for; <see cref="Core.Querying.QueryEngine.WhizbangSql"/> when unset.</summary>
  /// <param name="services">The schema's services, or the application's.</param>
  /// <returns>The engine.</returns>
  public static Core.Querying.QueryEngine Of(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    // A schema's own services reach the application's through the root accessor; the application's are tried as given.
    var application = services.GetService<IRootServiceProviderAccessor>()?.ServiceProvider ?? services;
    return application.GetService<IOptions<WhizbangCoreOptions>>()?.Value.QueryEngine
      ?? application.GetService<WhizbangCoreOptions>()?.QueryEngine
      ?? Core.Querying.QueryEngine.WhizbangSql;
  }

  /// <summary>Whether a schema's generated lens fields run on Whizbang's SQL engine.</summary>
  /// <param name="context">The descriptor context of the schema being built.</param>
  /// <returns>True for <see cref="Core.Querying.QueryEngine.WhizbangSql"/>.</returns>
  public static bool IsSql(IDescriptorContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return Of(context.Services) == Core.Querying.QueryEngine.WhizbangSql;
  }
}

/// <summary>
/// The filter convention on the <see cref="Core.Querying.QueryEngine.WhizbangSql"/> engine: today's convention, its
/// provider the one that translates a Whizbang SQL lens query.
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
public class WhizbangSqlFilterConvention : WhizbangFilterConvention {
  /// <inheritdoc/>
  protected override void Configure(IFilterConventionDescriptor descriptor) {
    base.Configure(descriptor);
    descriptor
      .Provider(new WhizbangSqlFilterProvider(provider => provider.AddDefaultFieldHandlers()));
  }
}

/// <summary>
/// The sort convention on the <see cref="Core.Querying.QueryEngine.WhizbangSql"/> engine: today's convention, its provider
/// the one that translates a Whizbang SQL lens query.
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
public class WhizbangSqlSortConvention : WhizbangSortConvention {
  /// <inheritdoc/>
  protected override void Configure(ISortConventionDescriptor descriptor) {
    base.Configure(descriptor);
    descriptor
      .Provider(new WhizbangSqlSortProvider(provider => provider.AddDefaultFieldHandlers()));
  }
}
