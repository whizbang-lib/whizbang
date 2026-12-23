// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Transports.HotChocolate.Generators;

/// <summary>
/// Source generator that discovers [GraphQLLens] attributes and generates
/// HotChocolate query fields for Whizbang Lenses, declared through the descriptor so nothing is bound by reflection.
/// </summary>
[Generator]
public sealed class GraphQLLensTypeGenerator : IIncrementalGenerator {
  private const string GRAPHQL_LENS_ATTRIBUTE_NAME = "Whizbang.Transports.HotChocolate.GraphQLLensAttribute";
  private const string LENS_QUERY_INTERFACE_NAME = "Whizbang.Core.Lenses.ILensQuery";
  private const string VECTOR_FIELD_ATTRIBUTE_NAME = "Whizbang.Core.Perspectives.VectorFieldAttribute";
  private const string VECTOR_DISTANCE_TYPE_NAME = "global::Whizbang.Transports.HotChocolate.Querying.WhizbangVectorDistance";
  private const string ENGINE_TYPE_NAME = "global::Whizbang.Transports.HotChocolate.Querying.WhizbangLensQueryEngine";
  private const string PAGING_PROVIDER_TYPE_NAME = "global::Whizbang.Transports.HotChocolate.Querying.WhizbangSqlCursorPagingProvider";
  private const string READ_ALL_TYPE_NAME = "global::Whizbang.Transports.HotChocolate.Querying.WhizbangSqlLensFieldMiddleware";
  private const string SQL_QUERY_TYPE_NAME = "global::Whizbang.Transports.HotChocolate.Querying.PerspectiveSqlLensQuery";
  private const string DEFAULT_FILTER_TYPE_NAME = "global::Whizbang.Transports.HotChocolate.Querying.WhizbangLensDefaultFilter";
  private const string SOURCE_TYPE_NAME = "global::Whizbang.Core.Querying.IPerspectiveQuerySource";
  private const string SCOPES_TYPE_NAME = "global::Whizbang.Transports.HotChocolate.GraphQLLensScopes";
  private const string SCOPE_RESOLVER_TYPE_NAME = "global::Whizbang.Transports.HotChocolate.GraphQLLensScopeResolver";
  private const string ROW_TYPE_SUFFIX = "LensRowType";
  private const string FILTER_TYPE_SUFFIX = "LensRowFilterInputType";
  private const string SORT_TYPE_SUFFIX = "LensRowSortInputType";

  // Each scope flag and the PerspectiveRow members it exposes, in the order the generated types bind them.
  private static readonly (string Flag, string[] Members)[] _rowParts = [
      ("Data", ["Data"]),
      ("Metadata", ["Metadata"]),
      ("Scope", ["Scope"]),
      ("SystemFields", ["Id", "CreatedAt", "UpdatedAt", "Version"])
  ];

  /// <summary>
  /// WHIZ065: a lens declares a <c>DefaultFilter</c> with filtering turned off (#3180). The default filter is ANDed into
  /// the lens's filter argument, which a lens without filtering does not have, so the lens would return rows its default
  /// excludes.
  /// </summary>
  /// <docs>operations/diagnostics/whiz065</docs>
  /// <tests>tests/Whizbang.Generators.Tests/GraphQLLensDefaultFilterGeneratorTests.cs</tests>
  public static readonly DiagnosticDescriptor DefaultFilterNeedsFiltering = new(
    id: "WHIZ065",
    title: "GraphQL lens default filter needs filtering",
    messageFormat: "The GraphQL lens '{0}' declares a DefaultFilter with EnableFiltering = false. The default filter is merged into the lens's filter argument; turn filtering on, or remove the default filter.",
    category: "Whizbang.GraphQL",
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    helpLinkUri: "https://whizbang-lib.github.io/docs/operations/diagnostics/whiz065");

  /// <summary>
  /// WHIZ066: a GraphQL lens whose implementation customizes its query. Its field reads through the implementation, the
  /// Entity Framework Core path, on every engine, so the custom logic keeps running; that path is not native AOT ready.
  /// </summary>
  /// <docs>operations/diagnostics/whiz066</docs>
  /// <tests>tests/Whizbang.Generators.Tests/GraphQLLensCustomQueryGeneratorTests.cs</tests>
  public static readonly DiagnosticDescriptor CustomQueryRunsOnEFCore = new(
    id: "WHIZ066",
    title: "GraphQL lens with a custom query runs through Entity Framework Core",
    messageFormat: "The GraphQL lens '{0}' is implemented by '{1}', whose Query is not the model's lens query passed through. The field reads through that implementation, Entity Framework Core's path, on every query engine, so the custom logic keeps running but the field is not native AOT ready. To run it on Whizbang's SQL engine, express the logic as [GraphQLLens(DefaultFilter = \"...\")] and pass the lens query through.",
    category: "Whizbang.GraphQL",
    defaultSeverity: DiagnosticSeverity.Warning,
    isEnabledByDefault: true,
    helpLinkUri: "https://whizbang-lib.github.io/docs/operations/diagnostics/whiz066");

  /// <inheritdoc />
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    // Discover types with [GraphQLLens] attribute
    // Syntactic filtering: only look at interfaces/classes with attributes
    var lenses = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsGraphQLLensCandidate(node),
        transform: static (ctx, ct) => _extractLensInfo(ctx, ct)
    ).Where(static info => info is not null);

    // The implementations of lens interfaces, each with whether its query is the model's lens query passed through (#3166).
    var implementations = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsLensImplementationCandidate(node),
        transform: static (ctx, ct) => GraphQLLensImplementationDiscovery.Extract(ctx, ct)
    ).SelectMany(static (found, _) => found);

    // Generate code from discovered lenses
    context.RegisterSourceOutput(
        lenses.Collect().Combine(implementations.Collect()),
        static (ctx, found) => _generateLensCode(ctx, found.Left!, found.Right)
    );
  }

  /// <summary>
  /// Syntactic predicate: the classes that might implement a lens interface, whose query this generator reads (#3166).
  /// </summary>
  /// <param name="node">The syntax node.</param>
  /// <returns>Whether the node might implement a lens interface.</returns>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsLensImplementationCandidate(SyntaxNode node) => GraphQLLensImplementationDiscovery.IsCandidate(node);

  /// <summary>
  /// Syntactic predicate: quickly filter to types that might have [GraphQLLens].
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Component.Tests/BuildCost/SyntaxCandidateGuardTests.cs</tests>
  public static bool IsGraphQLLensCandidate(SyntaxNode node) {
    // Look for interfaces or classes with at least one attribute
    return node switch {
      InterfaceDeclarationSyntax { AttributeLists.Count: > 0 } => true,
      ClassDeclarationSyntax { AttributeLists.Count: > 0 } => true,
      _ => false
    };
  }

  /// <summary>
  /// Semantic transform: extract lens information if type has [GraphQLLens].
  /// </summary>
  private static GraphQLLensInfo? _extractLensInfo(
      GeneratorSyntaxContext context,
      CancellationToken ct) {
    var typeDeclaration = (TypeDeclarationSyntax)context.Node;

    // The "Roslyn bound no named-type symbol" guard is folded into the attribute test rather than
    // standing alone: a declaration with no symbol exposes no attributes either, so both conditions
    // take the same exit and the symbol is still never dereferenced. Merged so the guard runs on
    // every call instead of sitting on a line no input can reach.
    // Check for [GraphQLLens] attribute
    if (context.SemanticModel.GetDeclaredSymbol(typeDeclaration, ct) is not INamedTypeSymbol symbol
        || symbol.GetAttributes()
             .FirstOrDefault(a => TypeNameUtilities.IsNamed(a.AttributeClass, GRAPHQL_LENS_ATTRIBUTE_NAME))
           is not { } graphQLLensAttr) {
      return null;
    }

    // Find ILensQuery<TModel> interface to get the model type
    var lensQueryInterface = symbol.AllInterfaces
        .FirstOrDefault(i => TypeNameUtilities.Display(i.OriginalDefinition).StartsWith(LENS_QUERY_INTERFACE_NAME, StringComparison.Ordinal));

    if (lensQueryInterface is null || lensQueryInterface.TypeArguments.Length == 0) {
      return null;
    }

    var modelType = lensQueryInterface.TypeArguments[0];

    // Extract attribute properties
    var queryName = AttributeUtilities.GetStringValue(graphQLLensAttr, "QueryName")
                    ?? NamingConventionUtilities.ToDefaultQueryName(TypeNameUtilities.SimpleName(modelType));
    var scope = AttributeUtilities.GetIntValue(graphQLLensAttr, "Scope", 0);
    var enableFiltering = AttributeUtilities.GetBoolValue(graphQLLensAttr, "EnableFiltering", true);
    var enableSorting = AttributeUtilities.GetBoolValue(graphQLLensAttr, "EnableSorting", true);
    var enablePaging = AttributeUtilities.GetBoolValue(graphQLLensAttr, "EnablePaging", true);
    var enableProjection = AttributeUtilities.GetBoolValue(graphQLLensAttr, "EnableProjection", true);
    var defaultPageSize = AttributeUtilities.GetIntValue(graphQLLensAttr, "DefaultPageSize", 10);
    var maxPageSize = AttributeUtilities.GetIntValue(graphQLLensAttr, "MaxPageSize", 100);
    var defaultFilter = AttributeUtilities.GetStringValue(graphQLLensAttr, "DefaultFilter");

    return new GraphQLLensInfo(
        InterfaceName: TypeNameUtilities.FullyQualified(symbol),
        ModelTypeName: TypeNameUtilities.FullyQualified(modelType),
        QueryName: queryName,
        Scope: scope,
        EnableFiltering: enableFiltering,
        EnableSorting: enableSorting,
        EnablePaging: enablePaging,
        EnableProjection: enableProjection,
        DefaultPageSize: defaultPageSize,
        MaxPageSize: maxPageSize,
        Namespace: TypeNameUtilities.Display(TypeNameUtilities.NamespaceOf(symbol)),
        DefaultFilter: defaultFilter,
        Location: symbol.Locations.FirstOrDefault(),
        Polymorphic: GraphQLLensPolymorphicDiscovery.Describe(modelType),
        VectorMembers: string.Join(",", modelType.GetMembers().OfType<IPropertySymbol>()
          .Where(p => !p.IsStatic && p.GetAttributes().Any(a => TypeNameUtilities.IsNamed(a.AttributeClass, VECTOR_FIELD_ATTRIBUTE_NAME)))
          .Select(p => p.Name))
    );
  }

  /// <summary>
  /// Generate code from discovered lenses.
  /// </summary>
  private static void _generateLensCode(
      SourceProductionContext context,
      ImmutableArray<GraphQLLensInfo?> lenses,
      ImmutableArray<GraphQLLensImplementationInfo> implementations) {

    // Filter nulls to ensure type safety
    var validLenses = lenses.Where(l => l is not null).Select(l => l!).ToImmutableArray();

    // A default filter is merged into the lens's filter argument, so a lens without filtering has nowhere to put it.
    foreach (var lens in validLenses.Where(l => l.DefaultFilter is { Length: > 0 } && !l.EnableFiltering)) {
      context.ReportDiagnostic(Diagnostic.Create(DefaultFilterNeedsFiltering, lens.Location, lens.QueryName));
    }
    validLenses = [.. validLenses.Where(l => l.DefaultFilter is not { Length: > 0 } || l.EnableFiltering)];

    if (validLenses.IsEmpty) {
      return;
    }

    // Load template
    var template = TemplateUtilities.GetEmbeddedTemplate(
        typeof(GraphQLLensTypeGenerator).Assembly,
        "GraphQLLensQueryTypeTemplate.cs",
        "Whizbang.Transports.HotChocolate.Generators.Templates"
    );

    // Determine namespace (use first lens's namespace or default)
    var targetNamespace = validLenses[0].Namespace + ".Generated";

    // Generate query methods
    var queryMethods = new StringBuilder();
    var rowTypes = new StringBuilder();
    var lensInfoProps = new StringBuilder();

    foreach (var lens in validLenses) {
      // A lens whose implementation customizes its query keeps reading through it, on every engine (#3166).
      var own = implementations.Where(i => i.LensInterfaceName == lens.InterfaceName).ToList();
      var custom = own.Where(i => i.CustomQuery).Select(i => i.ImplementationName).OrderBy(n => n, StringComparer.Ordinal).ToList();
      foreach (var implementation in custom) {
        context.ReportDiagnostic(Diagnostic.Create(CustomQueryRunsOnEFCore, lens.Location, lens.QueryName, implementation.Replace("global::", "")));
      }
      var passThrough = own.Select(i => i.ImplementationName).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();

      // Generate the lens's query field
      queryMethods.Append(_generateQueryField(lens, custom.Count > 0 ? null : passThrough));

      // Generate the lens's own row, filter and sort types, which carry its scope into the schema
      rowTypes.AppendLine(_generateRowTypes(lens));

      // Generate info property
      var infoCode = _generateLensInfoProperty(lens);
      lensInfoProps.AppendLine(infoCode);
    }

    // Replace regions in template
    var result = template;

    // Replace header manually (we don't have DispatcherSnippets.cs in this generator)
    // Deterministic: wall-clock here would change the compiled output hash every build.
    var timestamp = TemplateUtilities.GetDeterministicBuildStamp(typeof(GraphQLLensTypeGenerator).Assembly);
    var header = $"// <auto-generated/>\n// Generated by GraphQLLensTypeGenerator at {timestamp}\n// DO NOT EDIT - Changes will be overwritten\n#nullable enable";
    result = TemplateUtilities.ReplaceRegion(result, "HEADER", header);

    result = result.Replace("__NAMESPACE__", targetNamespace);
    result = result.Replace("__LENS_COUNT__", validLenses.Length.ToString(CultureInfo.InvariantCulture));
    result = result.Replace("__TIMESTAMP__", timestamp);

    result = TemplateUtilities.ReplaceRegion(result, "LENS_QUERY_METHODS", queryMethods.ToString());
    rowTypes.Append(GraphQLLensPolymorphicDiscovery.Types(validLenses.Select(l => l.Polymorphic)));
    result = TemplateUtilities.ReplaceRegion(result, "LENS_ROW_TYPES", rowTypes.ToString());
    result = TemplateUtilities.ReplaceRegion(result, "LENS_INFO_PROPERTIES", lensInfoProps.ToString());
    result = TemplateUtilities.ReplaceRegion(result, "LENS_TYPE_REGISTRATIONS",
      GraphQLLensPolymorphicDiscovery.Registrations(validLenses.Select(l => l.Polymorphic), ENGINE_TYPE_NAME));

    // Add source
    context.AddSource("WhizbangLensQueries.g.cs", result);
  }

  /// <summary>
  /// Generate the query field of a lens: its type, the paging, projection, filtering and sorting it enables, and a
  /// resolver delegate that reads the lens from the request's services. The field is declared through the descriptor,
  /// so HotChocolate binds nothing by reflection (#3142). The middleware is added in the order HotChocolate requires:
  /// paging, projection, filtering, sorting.
  /// </summary>
  /// <param name="lens">The lens.</param>
  /// <param name="passThrough">
  /// The lens's implementations the generator read as passing the model's lens query through, checked against the
  /// registered one when the schema is built; null when an implementation customizes its query, so the field is the
  /// Entity Framework Core one on every engine.
  /// </param>
  private static string _generateQueryField(GraphQLLensInfo lens, IReadOnlyList<string>? passThrough) {
    var sb = new StringBuilder();
    var pascalName = _pascalName(lens.QueryName);
    var fieldName = char.ToLowerInvariant(pascalName[0]) + pascalName[1..];
    var rowType = pascalName + ROW_TYPE_SUFFIX;
    var row = $"PerspectiveRow<{lens.ModelTypeName}>";

    // The engine is read once, when the schema is built (#3166). On Whizbang's SQL engine the field resolves to a query not
    // yet run, which the middleware complete and paging (or the field's last step) runs through the model's query source;
    // on Entity Framework Core the field is exactly what it was before the engine existed.
    sb.AppendLine($"    // {lens.QueryName}: the {lens.InterfaceName} lens.");
    if (passThrough is null) {
      // Its implementation customizes its query (WHIZ066): the field reads through it on every engine.
      _appendField(sb, lens, fieldName, rowType, row, sql: false);
      return sb.ToString();
    }
    var verified = string.Join(", ", passThrough.Select(t => $"typeof({t})"));
    sb.AppendLine($"    if ({ENGINE_TYPE_NAME}.IsSql(descriptor.Extend().Context) && {ENGINE_TYPE_NAME}.RunsOnSql<{lens.ModelTypeName}>(descriptor.Extend().Context.Services, typeof({lens.InterfaceName}), [{verified}])) {{");
    _appendField(sb, lens, fieldName, rowType, row, sql: true);
    sb.AppendLine("    } else {");
    _appendField(sb, lens, fieldName, rowType, row, sql: false);
    sb.AppendLine("    }");
    return sb.ToString();
  }

  private static void _appendField(StringBuilder sb, GraphQLLensInfo lens, string fieldName, string rowType, string row, bool sql) {
    sb.AppendLine($"    descriptor.Field(\"{fieldName}\")");
    sb.AppendLine($"      .Description(\"Results from the {lens.InterfaceName} lens.\")");
    if (lens.EnablePaging) {
      var provider = sql ? $"resolvePagingProvider: {PAGING_PROVIDER_TYPE_NAME}.Resolve, " : "";
      sb.AppendLine($"      .UsePaging<{rowType}>({provider}options: new PagingOptions {{ DefaultPageSize = {lens.DefaultPageSize.ToString(CultureInfo.InvariantCulture)}, MaxPageSize = {lens.MaxPageSize.ToString(CultureInfo.InvariantCulture)} }})");
    } else {
      sb.AppendLine($"      .Type<NonNullType<ListType<NonNullType<{rowType}>>>>()");
      if (sql) {
        sb.AppendLine($"      .Use({READ_ALL_TYPE_NAME}.ReadAll)");
      }
    }
    if (lens.EnableProjection) {
      sb.AppendLine($"      .UseProjection<{row}>()");
    }
    if (lens.EnableFiltering) {
      sb.AppendLine($"      .UseFiltering<{_pascalName(lens.QueryName)}{FILTER_TYPE_SUFFIX}>()");
      if (lens.DefaultFilter is { Length: > 0 } defaultFilter) {
        // Inside filtering, so the request's filter is replaced by { and: [default, request] } before either engine reads it.
        sb.AppendLine($"      .Use({DEFAULT_FILTER_TYPE_NAME}.Create(@\"{defaultFilter.Replace("\"", "\"\"")}\"))");
      }
    }
    if (sql && lens.VectorMembers is { Length: > 0 } vectors) {
      // Nearest first by a vector member's distance (#3166): outside sorting, so it runs once sorting has set the
      // request's order, and goes ahead of it.
      var input = _pascalName(lens.QueryName) + "VectorDistanceInput";
      var fields = string.Concat(vectors.Split(',').Select(v =>
        $" d.Field(\"{char.ToLowerInvariant(v[0]) + v[1..]}\").Type<global::Whizbang.Transports.HotChocolate.Querying.VectorDistanceInputType>();"));
      sb.AppendLine($"      .Argument({VECTOR_DISTANCE_TYPE_NAME}.ARGUMENT, argument => argument");
      sb.AppendLine("        .Description(\"Orders the rows by a vector member's distance from a vector, ahead of the order argument.\")");
      sb.AppendLine($"        .Type(new InputObjectType(d => {{ d.Name(\"{input}\");{fields} }})))");
      sb.AppendLine($"      .Use({VECTOR_DISTANCE_TYPE_NAME}.Middleware)");
    }
    if (lens.EnableSorting) {
      sb.AppendLine($"      .UseSorting<{_pascalName(lens.QueryName)}{SORT_TYPE_SUFFIX}>()");
    }
    sb.AppendLine(sql
      ? $"      .Resolve(context => new {SQL_QUERY_TYPE_NAME}<{lens.ModelTypeName}>(context.Service<{SOURCE_TYPE_NAME}<{lens.ModelTypeName}>>()));"
      : $"      .Resolve(context => context.Service<{lens.InterfaceName}>().Query);");
  }

  /// <summary>
  /// Generate the lens's own row type, plus its filter and sort input types when those are enabled. Each binds
  /// only the row parts its scope exposes, resolved against the system options when the schema is built. The
  /// declared scope is emitted as its integer value so an undefined value reaches the runtime resolution, which
  /// fails closed, instead of being dropped here.
  /// </summary>
  private static string _generateRowTypes(GraphQLLensInfo lens) {
    var pascalName = _pascalName(lens.QueryName);
    var sb = new StringBuilder();

    _appendRowType(sb, lens, pascalName + ROW_TYPE_SUFFIX, pascalName + "Row",
        "global::HotChocolate.Types.ObjectType", "global::HotChocolate.Types.IObjectTypeDescriptor", "ResolveForOutput");
    if (lens.EnableFiltering) {
      _appendRowType(sb, lens, pascalName + FILTER_TYPE_SUFFIX, pascalName + "RowFilterInput",
          "global::HotChocolate.Data.Filters.FilterInputType", "global::HotChocolate.Data.Filters.IFilterInputTypeDescriptor", "ResolveForInput");
    }
    if (lens.EnableSorting) {
      _appendRowType(sb, lens, pascalName + SORT_TYPE_SUFFIX, pascalName + "RowSortInput",
          "global::HotChocolate.Data.Sorting.SortInputType", "global::HotChocolate.Data.Sorting.ISortInputTypeDescriptor", "ResolveForInput");
    }

    return sb.ToString();
  }

  private static void _appendRowType(
      StringBuilder sb, GraphQLLensInfo lens, string className, string graphQLName,
      string baseType, string descriptorType, string resolveMethod) {
    var row = $"PerspectiveRow<{lens.ModelTypeName}>";
    var declaredScope = $"({SCOPES_TYPE_NAME})({lens.Scope.ToString(CultureInfo.InvariantCulture)})";

    sb.AppendLine("/// <summary>");
    sb.AppendLine($"/// GraphQL type {graphQLName} for the {lens.QueryName} lens, limited to the row parts its scope exposes.");
    sb.AppendLine("/// </summary>");
    sb.AppendLine($"public sealed class {className} : {baseType}<{row}> {{");
    sb.AppendLine($"  protected override void Configure({descriptorType}<{row}> descriptor) {{");
    sb.AppendLine($"    descriptor.Name(\"{graphQLName}\");");
    sb.AppendLine("    descriptor.BindFieldsExplicitly();");
    sb.AppendLine($"    var scope = {SCOPE_RESOLVER_TYPE_NAME}.{resolveMethod}({declaredScope}, descriptor.Extend().Context);");
    foreach (var (flag, members) in _rowParts) {
      sb.AppendLine($"    if (scope.HasFlag({SCOPES_TYPE_NAME}.{flag})) {{");
      foreach (var member in members) {
        sb.AppendLine($"      descriptor.Field(row => row.{member});");
      }
      sb.AppendLine("    }");
    }
    sb.AppendLine("  }");
    sb.AppendLine("}");
    sb.AppendLine();
  }

  private static string _pascalName(string queryName) =>
      char.ToUpperInvariant(queryName[0]) + queryName[1..];

  /// <summary>
  /// Generate a lens info property for diagnostics.
  /// </summary>
  private static string _generateLensInfoProperty(GraphQLLensInfo lens) {
    var propName = _pascalName(lens.QueryName);
    return $"""
  /// <summary>
  /// Information about the {lens.QueryName} lens.
  /// </summary>
  public static (string QueryName, string InterfaceName, string ModelType) {propName}Info =>
      ("{lens.QueryName}", "{lens.InterfaceName}", "{lens.ModelTypeName}");
""";
  }
}
