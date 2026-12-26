// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query;
using Whizbang.Core;

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation;

/// <summary>
/// Translates the <see cref="JsonbContainment"/> and <see cref="JsonbDocument"/> query markers as a service rather than
/// as functions registered on the model.
/// </summary>
/// <remarks>
/// <para>
/// The markers were registered with <c>HasDbFunction(...).HasTranslation(...)</c>, which put a delegate in the model.
/// A compiled model cannot carry a delegate, so <c>dotnet ef dbcontext optimize</c> refused every generated context,
/// and native AOT, which cannot build a model at run time, had no model to run with (#3105). As a translator plugin
/// the translation lives in the context's services, and the model keeps only the opt-in annotation
/// (<see cref="JsonbContainmentModelExtensions.ANNOTATION_NAME"/>).
/// </para>
/// <para>
/// Two things a registered function did implicitly are done here explicitly, so the SQL is unchanged. Each argument is
/// given its default type mapping before the marker's emitter sees it, as Entity Framework does for a function with a
/// custom translation. And a marker call is never evaluated on the client (see
/// <see cref="JsonbMarkerEvaluatableExpressionFilterPlugin"/>).
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.CompiledModel.Tests/CompiledModelGenerationTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/JsonbContainmentSqlMatrixTests.cs</tests>
internal sealed class JsonbContainmentTranslatorPlugin(ISqlExpressionFactory sqlExpressionFactory)
    : IMethodCallTranslatorPlugin {
  public IEnumerable<IMethodCallTranslator> Translators { get; } = [new JsonbContainmentTranslator(sqlExpressionFactory)];
}

/// <summary>The translator behind <see cref="JsonbContainmentTranslatorPlugin"/>.</summary>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
internal sealed class JsonbContainmentTranslator(ISqlExpressionFactory sqlExpressionFactory) : IMethodCallTranslator {
  private static readonly FrozenDictionary<MethodInfo, Func<IReadOnlyList<SqlExpression>, SqlExpression>> _emitters =
    _buildEmitters();

  /// <summary>
  /// The markers whose translation builds the containment operator, which needs the provider's expression factory: its
  /// public <see cref="NpgsqlSqlExpressionFactory.Contains"/> is what builds <c>@&gt;</c> (#3317).
  /// </summary>
  private static readonly FrozenSet<MethodInfo> _containmentMarkers = JsonbContainment.Overloads.ToFrozenSet();

  /// <summary>
  /// upstream-workaround: dotnet/efcore#40026. The markers of a perspective row's converted scope (#3297) whose
  /// translation builds an operator through the provider's public factory (#3317), so they read it as the containment
  /// markers do.
  /// </summary>
  private static readonly FrozenDictionary<MethodInfo, Func<NpgsqlSqlExpressionFactory, IReadOnlyList<SqlExpression>, SqlExpression>>
    _factoryEmitters = new Dictionary<MethodInfo, Func<NpgsqlSqlExpressionFactory, IReadOnlyList<SqlExpression>, SqlExpression>> {
      [ConvertedScopeMembers.AnyAllowedPrincipalMethod] = ConvertedScopeMembers.EmitAnyAllowedPrincipal,
      [ConvertedScopeMembers.HasAllowedPrincipalMethod] = ConvertedScopeMembers.EmitHasAllowedPrincipal,
      [ConvertedScopeMembers.HasExtensionKeyMethod] = ConvertedScopeMembers.EmitHasExtensionKey,
      [ConvertedScopeMembers.HasExtensionValueMethod] = ConvertedScopeMembers.EmitHasExtensionValue,
      [ConvertedScopeMembers.HasExtensionMethod] = ConvertedScopeMembers.EmitHasExtension,
    }.ToFrozenDictionary();

  /// <summary>Whether a method is one of the markers this translator answers for.</summary>
  /// <param name="method">The method.</param>
  /// <returns>True for a marker.</returns>
  internal static bool IsMarker(MethodInfo method) =>
    _emitters.ContainsKey(method) || _containmentMarkers.Contains(method) || _factoryEmitters.ContainsKey(method);

  /// <summary>The factory as the Npgsql provider's own, which builds the containment operator.</summary>
  /// <param name="sqlExpressionFactory">The context's SQL expression factory.</param>
  /// <returns>The same factory.</returns>
  /// <exception cref="InvalidOperationException">The factory is not the Npgsql provider's.</exception>
  internal static NpgsqlSqlExpressionFactory AsNpgsql(ISqlExpressionFactory sqlExpressionFactory) =>
    sqlExpressionFactory as NpgsqlSqlExpressionFactory
      ?? throw new InvalidOperationException(
        "The jsonb containment translation runs on the Npgsql provider, whose SQL expression factory builds the containment "
        + $"operator; this context's factory is {TypeNameFormatter.ForLog(sqlExpressionFactory.GetType())}.");

  public SqlExpression? Translate(
      SqlExpression? instance,
      MethodInfo method,
      IReadOnlyList<SqlExpression> arguments,
      IDiagnosticsLogger<DbLoggerCategory.Query> logger) {
    if (_containmentMarkers.Contains(method)) {
      return JsonbContainment.Emit(AsNpgsql(sqlExpressionFactory), _typed(arguments));
    }

    if (_factoryEmitters.TryGetValue(method, out var emitWithFactory)) {
      return emitWithFactory(AsNpgsql(sqlExpressionFactory), _typed(arguments));
    }

    return _emitters.TryGetValue(method, out var emit) ? emit(_typed(arguments)) : null;
  }

  /// <summary>Each argument with its default type mapping, as Entity Framework gives a function with a custom translation.</summary>
  private SqlExpression[] _typed(IReadOnlyList<SqlExpression> arguments) {
    var typed = new SqlExpression[arguments.Count];
    for (var i = 0; i < typed.Length; i++) {
      typed[i] = sqlExpressionFactory.ApplyDefaultTypeMapping(arguments[i]);
    }

    return typed;
  }

  private static FrozenDictionary<MethodInfo, Func<IReadOnlyList<SqlExpression>, SqlExpression>> _buildEmitters() {
    var emitters = new Dictionary<MethodInfo, Func<IReadOnlyList<SqlExpression>, SqlExpression>>();

    foreach (var overload in JsonbContainment.SetOverloads) {
      emitters[overload] = JsonbContainment.EmitSet;
    }

    foreach (var overload in JsonbDocument.ValueOverloads) {
      emitters[overload] = JsonbDocument.EmitValue;
    }

    emitters[JsonbDocument.MemberMethod] = JsonbDocument.EmitMember;
    emitters[JsonbDocument.ArrayMethod] = JsonbDocument.EmitArray;
    emitters[JsonbDocument.MergeMethod] = JsonbDocument.EmitMerge;

    // A member of the event store's converted scope column (#3105), for the filterable event store query.
    emitters[StoredScopeMember.TextMethod] = StoredScopeMember.EmitText;

    // upstream-workaround: dotnet/efcore#40026. The collections of a perspective row's converted scope (#3297).
    // Its operator markers are in _factoryEmitters.
    emitters[ConvertedScopeMembers.CountMethod] = ConvertedScopeMembers.EmitCount;
    emitters[ConvertedScopeMembers.ColumnMethod] = ConvertedScopeMembers.EmitColumn;

    return emitters.ToFrozenDictionary();
  }
}

/// <summary>
/// Keeps a marker call in the query tree, where the translator can see it, instead of letting Entity Framework try to
/// evaluate it on the client.
/// </summary>
/// <remarks>
/// A call whose arguments are all captured values is evaluated before translation, and a marker throws when called. A
/// function registered on the model was exempt from that; the exemption is kept here now that the markers are not.
/// </remarks>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
internal sealed class JsonbMarkerEvaluatableExpressionFilterPlugin : IEvaluatableExpressionFilterPlugin {
  public bool IsEvaluatableExpression(Expression expression) =>
    expression is not MethodCallExpression call || !JsonbContainmentTranslator.IsMarker(call.Method);
}

/// <summary>
/// Adds the marker translation and its evaluation exemption to a context's services. Added by both
/// <c>UseWhizbangFunctions</c> and <c>UseWhizbangPhysicalFields</c>, either of which turns the rewrite on.
/// </summary>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
internal sealed class JsonbContainmentOptionsExtension : IDbContextOptionsExtension {
  /// <summary>The one instance: the extension has no state.</summary>
  internal static readonly JsonbContainmentOptionsExtension Instance = new();

  private JsonbContainmentOptionsExtension() => Info = new ExtensionInfo(this);

  public DbContextOptionsExtensionInfo Info { get; }

  public void ApplyServices(IServiceCollection services) {
    // Scoped, like the provider's own translators: the SQL expression factory it is built over is scoped.
    services.AddScoped<IMethodCallTranslatorPlugin, JsonbContainmentTranslatorPlugin>();
    services.AddSingleton<IEvaluatableExpressionFilterPlugin, JsonbMarkerEvaluatableExpressionFilterPlugin>();
    // upstream-workaround: dotnet/efcore#40026. The collection queries of a converted perspective scope (#3297).
    services.AddScoped<IInterceptor, ConvertedScopeQueryInterceptor>();
  }

  public void Validate(IDbContextOptions options) {
    // Nothing to validate: the extension has no settings.
  }

  /// <summary>Adds the extension once, however many switches ask for it.</summary>
  /// <param name="optionsBuilder">The options being built.</param>
  internal static void AddTo(DbContextOptionsBuilder optionsBuilder) {
    if (optionsBuilder.Options.FindExtension<JsonbContainmentOptionsExtension>() is null) {
      ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(Instance);
    }
  }

  private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : DbContextOptionsExtensionInfo(extension) {
    public override bool IsDatabaseProvider => false;

    public override string LogFragment => "WhizbangJsonbContainment ";

    public override int GetServiceProviderHashCode() => 0;

    public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;

    public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) =>
      debugInfo["Whizbang:JsonbContainment"] = "1";
  }
}
