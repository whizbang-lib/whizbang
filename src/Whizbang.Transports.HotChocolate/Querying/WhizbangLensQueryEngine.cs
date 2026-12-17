// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Sorting;
using HotChocolate.Types;
using HotChocolate.Types.Descriptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Lenses;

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

  /// <summary>
  /// Whether a lens's field can run on Whizbang's SQL engine: true unless the implementation registered for the lens is
  /// one the generator did not read as passing the model's lens query through (#3166). An implementation in another
  /// assembly, or one registered in place of the generator's, may add logic of its own to its query, which the SQL engine
  /// would bypass; its field reads through it instead, Entity Framework Core's path, and a warning (WHIZ066) says so.
  /// </summary>
  /// <typeparam name="TModel">The lens's model; a lens query registered for it in place of Whizbang's also keeps the field on its own path.</typeparam>
  /// <param name="services">The services of the schema being built, or the application's.</param>
  /// <param name="lens">The lens interface.</param>
  /// <param name="passThrough">The implementations the generator read as passing the model's lens query through.</param>
  /// <returns>True when the field may run on the SQL engine.</returns>
  /// <docs>operations/diagnostics/whiz066</docs>
  public static bool RunsOnSql<TModel>(IServiceProvider services, Type lens, Type[] passThrough) where TModel : class {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(lens);
    ArgumentNullException.ThrowIfNull(passThrough);
    var application = services.GetService<IRootServiceProviderAccessor>()?.ServiceProvider ?? services;
    var logger = application.GetService<ILoggerFactory>()?.CreateLogger(TypeNameFormatter.DisplayName(typeof(WhizbangLensQueryEngine)))
      ?? NullLogger.Instance;
    object? implementation;
    object? modelQuery;
    try {
      using var scope = application.CreateScope();
      implementation = scope.ServiceProvider.GetService(lens);
      modelQuery = scope.ServiceProvider.GetService<ILensQuery<TModel>>();
    } catch (InvalidOperationException ex) {
      // Not resolvable while the schema is built: kept on its implementation, today's path, which reports the same
      // failure when the field is asked for.
      LensQueryEngineLog.LensNotResolved(logger, TypeNameFormatter.DisplayName(lens), ex);
      return false;
    }
    // The model's lens query replaced by the host: a pass-through lens reads through the replacement, whose logic the
    // SQL engine (reading the model's rows directly) would skip.
    if (modelQuery is not null and not FactoryOwnedLensQuery<TModel>) {
      LensQueryEngineLog.CustomQueryRunsOnEFCore(logger, TypeNameFormatter.DisplayName(lens), TypeNameFormatter.DisplayName(modelQuery.GetType()));
      return false;
    }
    if (implementation is null || Array.IndexOf(passThrough, implementation.GetType()) >= 0) {
      return true;
    }
    LensQueryEngineLog.CustomQueryRunsOnEFCore(logger, TypeNameFormatter.DisplayName(lens), TypeNameFormatter.DisplayName(implementation.GetType()));
    return false;
  }
}

internal static partial class LensQueryEngineLog {
  [LoggerMessage(Level = LogLevel.Warning, Message = "WHIZ066: the GraphQL lens {Lens} is implemented by {Implementation}, which the build did not read as passing the model's lens query through; its field reads through it, Entity Framework Core's path, so its own logic keeps running but the field is not native AOT ready. Express the logic as [GraphQLLens(DefaultFilter = ...)] to run it on Whizbang's SQL engine.")]
  public static partial void CustomQueryRunsOnEFCore(ILogger logger, string lens, string implementation);

  [LoggerMessage(Level = LogLevel.Warning, Message = "The GraphQL lens {Lens} could not be resolved while the schema was built, so its implementation could not be checked; its field reads through the lens, Entity Framework Core's path.")]
  public static partial void LensNotResolved(ILogger logger, string lens, Exception exception);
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
