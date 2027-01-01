// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal;

using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment;

/// <summary>
/// Runs the provider's own postprocessing and then reshapes equalities over JSON members into
/// containment tests.
/// </summary>
/// <remarks>
/// The ordering carries the argument. The base pass is where type mappings are inferred and assigned
/// and where a value converter has already been applied to both sides of a comparison, so a visitor
/// running afterwards sees a fully mapped tree in the stored form. Arranging that on the LINQ tree is
/// what the earlier attempt could not do.
/// </remarks>
/// <remarks>
/// The base is Npgsql's own postprocessor, so every pass it runs also runs here: its type-mapping inference (which gives a
/// primitive collection parameter such as <c>@ids</c> its mapping), unnest, set-operation typing and tree pruning (#2677).
/// Derived from the relational postprocessor, a query Npgsql answers failed only on a Whizbang context.
/// </remarks>
/// <remarks>
/// An application with a query postprocessor of its own derives from this one and calls <see cref="Process"/> on the base,
/// before or after its own step, so Whizbang's rewrites still run; its factory derives from
/// <see cref="ContainmentPostprocessorFactory"/> (#2518).
/// </remarks>
/// <docs>contributors/perspective-query-pipeline</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ContainmentSqlRewriterTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdDocumentStorageTests.cs:Convention_AQueryPostprocessorDerivedFromWhizbangs_RunsBesideItAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/NpgsqlPostprocessingParityTests.cs</tests>
[SuppressMessage("Usage", "EF1001:Internal EF Core API usage",
  Justification = "Npgsql's postprocessor has no public base; deriving from it runs every pass Npgsql runs, as the migrations differ derives from Entity Framework's (#2677).")]
public class ContainmentPostprocessor(
    QueryTranslationPostprocessorDependencies dependencies,
    RelationalQueryTranslationPostprocessorDependencies relationalDependencies,
    RelationalQueryCompilationContext queryCompilationContext)
    : NpgsqlQueryTranslationPostprocessor(dependencies, relationalDependencies, queryCompilationContext) {
  /// <inheritdoc/>
  public override Expression Process(Expression query) {
    ArgumentNullException.ThrowIfNull(query);

    var translated = base.Process(query);

    // Unconditional, and first. A temporal inside a document is stored as the canonical number
    // whatever else is in force, so a query that reads one as a timestamp is refused by the database
    // rather than answered differently, and no switch should be able to leave that in place.
    translated = new CanonicalTemporalSqlRewriter(
      RelationalDependencies.TypeMappingSource.FindMapping(typeof(long))!).Visit(translated);

    // Asked per compilation rather than cached, so a deployment can change mechanism without a
    // release, and asked for this mechanism in particular so that only one of the two ever acts.
    // Before the strong-id rewrite: the reshape matches an equality on the member itself, and builds a containment
    // test that takes either stored form of an id (#2518).
    //
    // A list member's membership test is reshaped here in either mode that rewrites (#3318), for a model that opted in:
    // the provider's own translation is the only place the test exists, and it is built with the element's mapping.
    var equalities = JsonbContainmentSwitch.ReshapesTranslatedTree;
    var lists = JsonbContainmentSwitch.Enabled && JsonbContainmentModelExtensions.IsOptedIn(QueryCompilationContext.Model);
    if ((equalities || lists) && ProviderCapabilities.ContainmentRewriteRequired) {
      translated = new ContainmentSqlRewriter(
        JsonbContainmentTranslator.AsNpgsql(RelationalDependencies.SqlExpressionFactory), JsonIndexRegistry.HasOrderedForTable,
        equalities, lists).Visit(translated);
    }

    // Unconditional (#2518): a strong id read in SQL takes either stored form, so a row the stored-form rewrite has
    // not reached, or one an earlier release wrote after it settled, is found rather than failing the statement.
    var mappings = RelationalDependencies.TypeMappingSource;
    var (text, jsonb, boolean) =
      (mappings.FindMapping(typeof(string))!, mappings.FindMapping(typeof(string), "jsonb")!, mappings.FindMapping(typeof(bool))!);
    translated = new StrongIdToleranceRewriter(text, jsonb, boolean).Rewrite(translated);

    // Unconditional (#2518): ExecuteUpdate sets a strong id in the form the fleet reads, decided when it runs.
    return new StrongIdSetterFormRewriter(QueryCompilationContext, text, jsonb, boolean).Visit(translated);
  }

}

/// <summary>
/// Supplies the containment postprocessor in place of the provider's own.
/// </summary>
/// <remarks>
/// <para>
/// A context whose model maps a strongly-typed id needs this factory, or one derived from it: its postprocessor makes an
/// <c>ExecuteUpdate</c> set an id in the form the fleet reads, and the model build fails without it (#2518).
/// </para>
/// <para>
/// An application with a query postprocessor of its own derives its factory from this one, overrides <see cref="Create"/>
/// to return its postprocessor, derived from <see cref="ContainmentPostprocessor"/> and built from
/// <see cref="Dependencies"/> and <see cref="RelationalDependencies"/>, and registers it with
/// <c>ReplaceService&lt;IQueryTranslationPostprocessorFactory, TFactory&gt;()</c> after <c>UseWhizbangFunctions()</c>.
/// </para>
/// </remarks>
/// <param name="dependencies">The provider-independent postprocessor dependencies.</param>
/// <param name="relationalDependencies">The relational postprocessor dependencies.</param>
/// <docs>contributors/perspective-query-pipeline</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdDocumentStorageTests.cs:Convention_AQueryPostprocessorDerivedFromWhizbangs_RunsBesideItAsync</tests>
public class ContainmentPostprocessorFactory(
    QueryTranslationPostprocessorDependencies dependencies,
    RelationalQueryTranslationPostprocessorDependencies relationalDependencies)
    : IQueryTranslationPostprocessorFactory {
  /// <summary>The provider-independent postprocessor dependencies, for a derived factory's postprocessor.</summary>
  protected QueryTranslationPostprocessorDependencies Dependencies { get; } = dependencies;

  /// <summary>The relational postprocessor dependencies, for a derived factory's postprocessor.</summary>
  protected RelationalQueryTranslationPostprocessorDependencies RelationalDependencies { get; } = relationalDependencies;

  /// <inheritdoc/>
  public virtual QueryTranslationPostprocessor Create(QueryCompilationContext queryCompilationContext) {
    ArgumentNullException.ThrowIfNull(queryCompilationContext);

    return new ContainmentPostprocessor(
      Dependencies,
      RelationalDependencies,
      (RelationalQueryCompilationContext)queryCompilationContext);
  }
}

/// <summary>
/// Registers the reshape on a context.
/// </summary>
/// <remarks>
/// Registering it does not put it in force: <see cref="JsonbContainmentSwitch"/> decides which
/// mechanism acts, and this one is not the default. Registering it unconditionally means a
/// deployment can switch mechanism through configuration rather than through a release.
/// </remarks>
/// <docs>contributors/perspective-query-pipeline</docs>
public static class ContainmentPostprocessorExtensions {
  /// <summary>Registers the reshape, which acts only when the configured mode selects it.</summary>
  /// <param name="builder">The options being built.</param>
  /// <returns>The same builder.</returns>
  // EF Core's ReplaceService takes the type unannotated: keeps its constructor in a trimmed or native AOT build.
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(ContainmentPostprocessorFactory))]
  public static DbContextOptionsBuilder UseWhizbangContainmentReshape(
      this DbContextOptionsBuilder builder) {
    ArgumentNullException.ThrowIfNull(builder);

    return builder
      .ReplaceService<IQueryTranslationPostprocessorFactory, ContainmentPostprocessorFactory>();
  }

  /// <summary>Registers the reshape, which acts only when the configured mode selects it.</summary>
  /// <typeparam name="TContext">The context being configured.</typeparam>
  /// <param name="builder">The options being built.</param>
  /// <returns>The same builder, so its typed options remain reachable.</returns>
  // EF Core's ReplaceService takes the type unannotated: keeps its constructor in a trimmed or native AOT build.
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(ContainmentPostprocessorFactory))]
  public static DbContextOptionsBuilder<TContext> UseWhizbangContainmentReshape<TContext>(
      this DbContextOptionsBuilder<TContext> builder)
      where TContext : DbContext {
    ArgumentNullException.ThrowIfNull(builder);

    return builder
      .ReplaceService<IQueryTranslationPostprocessorFactory, ContainmentPostprocessorFactory>();
  }
}
