// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment;

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation;

/// <summary>
/// Extension methods for configuring Whizbang physical field query translation on DbContext.
/// </summary>
public static class WhizbangDbContextOptionsBuilderExtensions {
  // Singleton interceptor instances — reuse across all DbContext resolutions
  // to avoid creating new EF Core internal service providers (ManyServiceProvidersCreatedWarning)
  private static readonly PhysicalFieldQueryInterceptor _queryInterceptor = new();
  private static readonly PhysicalFieldMaterializationInterceptor _materializationInterceptor = new();
  private static readonly SharedVectorCommandInterceptor _sharedVectorInterceptor = new();
  /// <summary>
  /// Enables Whizbang physical field query translation.
  /// When enabled, queries using r.Data.PropertyName will automatically use
  /// physical columns for properties registered in <see cref="PhysicalFieldRegistry"/>.
  /// </summary>
  /// <param name="optionsBuilder">The options builder</param>
  /// <returns>The options builder for chaining</returns>
  /// <remarks>
  /// <para>
  /// Usage:
  /// <code>
  /// var optionsBuilder = new DbContextOptionsBuilder&lt;MyDbContext&gt;();
  /// optionsBuilder
  ///     .UseNpgsql(connectionString)
  ///     .UseWhizbangPhysicalFields();
  /// </code>
  /// </para>
  /// <para>
  /// Before using this extension, ensure physical fields are registered:
  /// <code>
  /// PhysicalFieldRegistry.Register&lt;ProductModel&gt;("Price", "price");
  /// </code>
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/perspectives/physical-fields</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnifiedQuerySyntaxTests.cs:Query_WhereOnPhysicalField_UsesColumnNotJsonbAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnifiedQuerySyntaxTests.cs:Query_MixedPhysicalAndJsonb_BothTranslateCorrectlyAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnifiedQuerySyntaxTests.cs:Query_NonPhysicalField_StillUsesJsonbAsync</tests>
  // EF Core's ReplaceService takes the type unannotated: keeps its constructor in a trimmed or native AOT build.
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(ContainmentParameterProcessorFactory))]
  public static DbContextOptionsBuilder UseWhizbangPhysicalFields(
      this DbContextOptionsBuilder optionsBuilder) {

    ArgumentNullException.ThrowIfNull(optionsBuilder);

    // Add the query interceptor that transforms r.Data.PropertyName to EF.Property()
    // and the materialization interceptor that hydrates physical field values into Data after query
    optionsBuilder.AddInterceptors(_queryInterceptor, _materializationInterceptor);
    // #2629, #2631: a table read through its view while a turned-off field converts, and a shared vector search's
    // index scan widened for its statement.
    optionsBuilder.AddInterceptors(_sharedVectorInterceptor);

    // The containment rewrite rides the query interceptor above, so its correction belongs on the
    // same switch: a context that does not compile filters into containment tests has nothing to
    // correct. The correction is the one decision the rewrite cannot make for itself, because it
    // depends on the candidate values and those are not known until the command is built.
    optionsBuilder.ReplaceService<IRelationalParameterBasedSqlProcessorFactory, ContainmentParameterProcessorFactory>();

    // The markers the containment rewrite plants are translated by a service, not by functions in the model, so the
    // model can be compiled for native AOT (#3105).
    JsonbContainmentOptionsExtension.AddTo(optionsBuilder);


    return optionsBuilder;
  }

  /// <summary>
  /// Enables Whizbang physical field query translation for typed DbContextOptionsBuilder.
  /// </summary>
  /// <typeparam name="TContext">The DbContext type</typeparam>
  /// <param name="optionsBuilder">The options builder</param>
  /// <returns>The options builder for chaining</returns>
  public static DbContextOptionsBuilder<TContext> UseWhizbangPhysicalFields<TContext>(
      this DbContextOptionsBuilder<TContext> optionsBuilder)
      where TContext : DbContext {

    ArgumentNullException.ThrowIfNull(optionsBuilder);

    ((DbContextOptionsBuilder)optionsBuilder).UseWhizbangPhysicalFields();

    return optionsBuilder;
  }
}
