// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Shared.Models;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Generates the runner of every keyed perspective (<c>IRouteOne&lt;TModel, TEvent&gt;</c> /
/// <c>IRouteMany&lt;TModel, TEvent&gt;</c>, #3013): the routing switch that sends each event to one row by its
/// <c>RowKey</c>, or to many rows by its <c>Change</c>; the new row and the row with its key fields written; and the
/// registration of the key columns a many-row predicate reads. The shared logic is in
/// <c>KeyedPerspectiveRunnerBase&lt;TPerspective, TModel&gt;</c>, in Whizbang.Core. A declaration it cannot build from is
/// reported (WHIZ194) and gets no runner.
/// </summary>
/// <remarks>
/// The runner is named and namespaced as the runner registry expects (<c>{Perspective}Runner</c> in
/// <c>{Assembly}.Generated</c>), so the registry, which lists every perspective by its <c>IPerspectiveBase</c> events,
/// resolves it like any other runner.
/// </remarks>
/// <docs>fundamentals/perspectives/keyed-perspectives#routing</docs>
/// <tests>tests/Whizbang.Generators.Tests/KeyedPerspectiveRunnerGeneratorTests.cs</tests>
[Generator]
public class KeyedPerspectiveRunnerGenerator : IIncrementalGenerator {
  private const string ROUTE_ONE = "Whizbang.Core.Perspectives.IRouteOne<TModel, TEvent>";
  private const string ROUTE_MANY = "Whizbang.Core.Perspectives.IRouteMany<TModel, TEvent>";
  private const string CORE = "global::Whizbang.Core.Perspectives.";

  /// <summary>One event's route: its type and, for a one-row route, how the key is read off what RowKey returns.</summary>
  /// <param name="EventTypeName">The event, fully qualified.</param>
  /// <param name="IsOne">True for an <c>IRouteOne</c> event.</param>
  /// <param name="KeyArguments">The <c>KeyedRowKey</c> constructor's arguments over <c>key</c>, for a one-row route.</param>
  /// <param name="RowKeyIsStatic">Whether the perspective's <c>RowKey</c> for the event is static, so it is called on the type.</param>
  internal sealed record EventRoute(string EventTypeName, bool IsOne, string? KeyArguments, bool RowKeyIsStatic = false);

  /// <summary>One keyed perspective. Sealed record for the incremental pipeline's value equality.</summary>
  internal sealed record KeyedRunnerInfo(
      string PerspectiveName,
      string PerspectiveFqn,
      string ModelName,
      string ModelFqn,
      string RunnerName,
      KeyedModelInfo Model,
      EquatableArray<EventRoute> Routes,
      string? Problem,
      Location? Location,
      string ClrTypeName = "",
      bool ReapingAllowed = false);

  /// <summary>
  /// Syntax predicate: a class with a base list, which can implement a route.
  /// </summary>
  /// <remarks>Public so the build-cost guard can run it over ordinary code (#1650).</remarks>
  /// <tests>tests/Whizbang.Generators.Tests/KeyedPerspectiveRunnerGeneratorTests.cs:Generator_AClassThatRoutesNothing_GeneratesNothingAsync</tests>
  public static bool IsClassWithBaseListCandidate(SyntaxNode node) =>
      node is ClassDeclarationSyntax { BaseList.Types.Count: > 0 };

  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    var perspectives = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsClassWithBaseListCandidate(node),
        transform: static (ctx, ct) => _extract(ctx, ct)
    ).Where(static info => info is not null);

    var withAssembly = context.CompilationProvider
      .Select(static (compilation, _) => (compilation.AssemblyName, OnDapper: _onDapperOnly(compilation)))
      .Combine(perspectives.Collect());

    context.RegisterSourceOutput(withAssembly, static (ctx, data) => {
      var ns = $"{data.Left.AssemblyName ?? "Whizbang.Core"}.Generated";
      foreach (var info in data.Right) {
        if (info!.Problem is { } problem) {
          ctx.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.KeyedPerspectiveCannotBeGenerated, info.Location, info.PerspectiveName, info.ModelName, problem));
          continue;
        }
        if (data.Left.OnDapper) {
          ctx.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.KeyedPerspectiveNeedsEFCoreDriver, info.Location, info.PerspectiveName, info.ModelName));
          continue;
        }
        ctx.AddSource($"{info.RunnerName}.g.cs", Render(info, ns));
      }
    });
  }

  // A project that references a Dapper driver and not the EF Core PostgreSQL driver, which alone provides the keyed store.
  private static bool _onDapperOnly(Compilation compilation) {
    var names = compilation.ReferencedAssemblyNames.Select(static a => a.Name).ToList();
    return names.Any(static n => n.StartsWith("Whizbang.Data.Dapper.", System.StringComparison.Ordinal))
      && !names.Contains("Whizbang.Data.EFCore.Postgres");
  }

  private static KeyedRunnerInfo? _extract(GeneratorSyntaxContext context, CancellationToken cancellationToken) {
    if (context.SemanticModel.GetDeclaredSymbol((ClassDeclarationSyntax)context.Node, cancellationToken) is not INamedTypeSymbol symbol
        || symbol.IsAbstract
        || KeyedModelDiscovery.KeyedModelsOf(symbol) is not { Count: > 0 } models) {
      return null;
    }

    var model = models[0];
    var keyed = KeyedModelDiscovery.From(model);
    var routes = new List<EventRoute>();
    string? problem = models.Count > 1 ? "a keyed perspective keys one model; split it into one perspective per model" : keyed.Problem;
    foreach (var route in symbol.AllInterfaces.Where(static i =>
        TypeNameUtilities.IsNamed(i.OriginalDefinition, ROUTE_ONE) || TypeNameUtilities.IsNamed(i.OriginalDefinition, ROUTE_MANY))) {
      var eventType = route.TypeArguments[1];
      var isOne = TypeNameUtilities.IsNamed(route.OriginalDefinition, ROUTE_ONE);
      string? keyArguments = null;
      var rowKeyIsStatic = false;
      if (isOne && problem is null) {
        (keyArguments, rowKeyIsStatic, problem) = _keyArguments(symbol, eventType, keyed);
      }
      routes.Add(new EventRoute(TypeNameUtilities.FullyQualified(eventType), isOne, keyArguments, rowKeyIsStatic));
    }
    if (problem is null && _alsoPlainPerspective(symbol)) {
      problem = "a keyed perspective routes every event with IRouteOne or IRouteMany; it does not also implement IPerspectiveFor, IPerspectiveWithActionsFor or IGlobalPerspectiveFor";
    }

    var simpleName = TypeNameUtilities.GetSimpleName(symbol);
    return new KeyedRunnerInfo(
      TypeNameUtilities.SimpleName(symbol),
      TypeNameUtilities.FullyQualified(symbol),
      TypeNameUtilities.SimpleName(model),
      TypeNameUtilities.FullyQualified(model),
      $"{simpleName.Replace(".", "")}Runner",
      keyed,
      [.. routes],
      problem,
      symbol.Locations.FirstOrDefault(),
      TypeNameUtilities.BuildClrTypeName(symbol),
      symbol.GetAttributes().Any(static a => a.AttributeClass is { } c
        && TypeNameUtilities.IsNamed(c, "Whizbang.Core.Attributes.DangerouslyAllowManyRowRoutesOfReapedEventsAttribute")));
  }

  // The KeyedRowKey arguments over what RowKey(TEvent) returns: the value itself for one part, each tuple element in order
  // for more. A RowKey that is missing or returns other types is the problem.
  private static (string? Arguments, bool IsStatic, string? Problem) _keyArguments(INamedTypeSymbol perspective, ITypeSymbol eventType, KeyedModelInfo model) {
    var rowKey = _members(perspective).FirstOrDefault(m =>
      m.Name == "RowKey" && m.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, eventType));
    var eventName = TypeNameUtilities.SimpleName(eventType);
    if (rowKey is null) {
      return (null, false, $"no RowKey({eventName}) method; an IRouteOne event's row is picked by a RowKey method on the perspective");
    }
    var expected = model.Parts.Select(static p => p.TypeName).ToList();
    if (expected.Count == 1) {
      return TypeNameUtilities.FullyQualified(rowKey.ReturnType) == expected[0]
        ? ("key", rowKey.IsStatic, null)
        : (null, false, $"RowKey({eventName}) returns {TypeNameUtilities.MinimallyQualified(rowKey.ReturnType)}; it returns the row-key part's type");
    }
    var elements = rowKey.ReturnType is INamedTypeSymbol { IsTupleType: true } tuple ? tuple.TupleElements : [];
    if (!elements.Select(static e => TypeNameUtilities.FullyQualified(e.Type)).SequenceEqual(expected)) {
      return (null, false, $"RowKey({eventName}) returns {TypeNameUtilities.MinimallyQualified(rowKey.ReturnType)}; it returns a tuple of the row-key parts' types in [RowKey] order");
    }
    // The names are what make a swapped pair of same-typed parts visible: (Guid LevelId, Guid CriterionId), in order.
    var names = model.Parts.Select(static p => p.PropertyName).ToList();
    if (!elements.Select(static (e, i) => (e, i)).All(x =>
        x.e.IsExplicitlyNamedTupleElement && string.Equals(x.e.Name, names[x.i], System.StringComparison.OrdinalIgnoreCase))) {
      return (null, false, $"RowKey({eventName}) returns {TypeNameUtilities.MinimallyQualified(rowKey.ReturnType)}; name its elements after the row-key parts in [RowKey] order: ({string.Join(", ", model.Parts.Select(static p => p.PropertyName))})");
    }
    return (string.Join(", ", Enumerable.Range(1, expected.Count).Select(static i => $"key.Item{i}")), rowKey.IsStatic, null);
  }

  // The perspective's own and inherited methods, a derived declaration first.
  private static IEnumerable<IMethodSymbol> _members(INamedTypeSymbol type) {
    for (var current = type; current is not null; current = current.BaseType) {
      foreach (var method in current.GetMembers().OfType<IMethodSymbol>()) {
        yield return method;
      }
    }
  }

  private static bool _alsoPlainPerspective(INamedTypeSymbol symbol) =>
    symbol.AllInterfaces.Any(static i => TypeNameUtilities.Display(i.OriginalDefinition) is var name
      && (name.StartsWith("Whizbang.Core.Perspectives.IPerspectiveFor<TModel, TEvent", System.StringComparison.Ordinal)
        || name.StartsWith("Whizbang.Core.Perspectives.IPerspectiveWithActionsFor<TModel, TEvent", System.StringComparison.Ordinal)
        || name.StartsWith("Whizbang.Core.Perspectives.IGlobalPerspectiveFor<TModel, TPartitionKey, TEvent", System.StringComparison.Ordinal)));

  // The module initializer: the key columns, so a many-row predicate on a key part reads the column rather than the
  // document, and the reach of each route (the reach catalog), which maintenance reads.
  private static void _renderRegistrations(StringBuilder sb, KeyedRunnerInfo info) {
    var m = info.ModelFqn;
    sb.AppendLine("  // The key columns, so a many-row predicate on a key part reads the column rather than the document; and the");
    sb.AppendLine("  // reach of each route, which maintenance reads (the reach catalog).");
    sb.AppendLine("  [global::System.Runtime.CompilerServices.ModuleInitializer]");
    sb.AppendLine("  internal static void _registerKeyColumns() {");
    foreach (var part in info.Model.Parts) {
      sb.AppendLine($"    {CORE}PerspectivePhysicalFieldRegistry.Register(typeof({m}), \"{part.PropertyName}\", \"{part.ColumnName}\", {CORE}FieldStorageMode.Extracted, isVector: false);");
    }
    foreach (var route in info.Routes) {
      var reach = route.IsOne ? "OneRow" : "StreamWide";
      sb.AppendLine($"    {CORE}KeyedReachCatalog.Register(\"{info.ClrTypeName}\", typeof({route.EventTypeName}), {CORE}KeyedReach.{reach}, reapingAllowed: {(info.ReapingAllowed ? "true" : "false")});");
    }
    sb.AppendLine("  }");
    sb.AppendLine();
  }

  /// <summary>The runner's source.</summary>
  /// <param name="info">The perspective.</param>
  /// <param name="ns">The namespace the runner registry resolves runners in.</param>
  /// <returns>The generated file.</returns>
  internal static string Render(KeyedRunnerInfo info, string ns) {
    var m = info.ModelFqn;
    var sb = new StringBuilder();
    sb.AppendLine("// <auto-generated/>");
    sb.AppendLine($"// Generated by {nameof(KeyedPerspectiveRunnerGenerator)}");
    sb.AppendLine("#nullable enable");
    sb.AppendLine();
    sb.AppendLine($"namespace {ns};");
    sb.AppendLine();
    sb.AppendLine("/// <summary>");
    sb.AppendLine($"/// Generated keyed perspective runner for {info.PerspectiveName}: its routes, a new row and the row with its key");
    sb.AppendLine("/// fields written. The shared logic is in KeyedPerspectiveRunnerBase, in Whizbang.Core (#3013).");
    sb.AppendLine("/// </summary>");
    sb.AppendLine($"internal sealed class {info.RunnerName} : {CORE}KeyedPerspectiveRunnerBase<{info.PerspectiveFqn}, {m}> {{");
    sb.AppendLine("  private static readonly global::System.Type[] _eventTypes = [");
    foreach (var route in info.Routes) {
      sb.AppendLine($"    typeof({route.EventTypeName}),");
    }
    sb.AppendLine("  ];");
    sb.AppendLine();
    sb.AppendLine($"  public {info.RunnerName}(");
    sb.AppendLine("      global::System.IServiceProvider serviceProvider,");
    sb.AppendLine("      global::Whizbang.Core.Messaging.IEventStore eventStore,");
    sb.AppendLine($"      {CORE}IKeyedPerspectiveStore<{m}> store,");
    sb.AppendLine($"      {CORE}IPerspectiveApplyCoordinator? applyCoordinator = null)");
    sb.AppendLine("      : base(serviceProvider, eventStore, store, _eventTypes, applyCoordinator) {");
    sb.AppendLine("  }");
    sb.AppendLine();
    _renderRegistrations(sb, info);
    sb.AppendLine($"  protected override {CORE}KeyedRoute<{m}> Route({info.PerspectiveFqn} perspective, global::Whizbang.Core.IEvent eventData) {{");
    sb.AppendLine("    switch (eventData) {");
    foreach (var route in info.Routes) {
      sb.AppendLine($"      case {route.EventTypeName} e: {{");
      if (route.IsOne) {
        sb.AppendLine($"        var key = {(route.RowKeyIsStatic ? info.PerspectiveFqn : "perspective")}.RowKey(e);");
        sb.AppendLine($"        return {CORE}KeyedRoute.One<{m}>(new {CORE}KeyedRowKey({route.KeyArguments}), current => (({CORE}IRouteOne<{m}, {route.EventTypeName}>)perspective).Apply(current, e));");
      } else {
        sb.AppendLine($"        return {CORE}KeyedRoute.Many<{m}>((({CORE}IRouteMany<{m}, {route.EventTypeName}>)perspective).Change(e));");
      }
      sb.AppendLine("      }");
    }
    sb.AppendLine("      default:");
    sb.AppendLine($"        throw new global::System.InvalidOperationException(\"Keyed perspective {info.PerspectiveName} does not route event type \" + eventData.GetType().Name);");
    sb.AppendLine("    }");
    sb.AppendLine("  }");
    sb.AppendLine();
    var assignments = new List<string> { $"{info.Model.StreamIdPropertyName} = streamId" };
    assignments.AddRange(info.Model.Parts.Select(static (p, i) => $"{p.PropertyName} = ({p.TypeName})key[{i}]"));
    sb.AppendLine($"  protected override {m} NewRow(global::System.Guid streamId, {CORE}KeyedRowKey key) =>");
    sb.AppendLine($"    new {m} {{ {string.Join(", ", assignments)} }};");
    sb.AppendLine();
    sb.AppendLine($"  protected override {m} WithKey({m} row, global::System.Guid streamId, {CORE}KeyedRowKey key) {{");
    if (info.Model.IsRecord) {
      sb.AppendLine($"    return row with {{ {string.Join(", ", assignments)} }};");
    } else {
      foreach (var assignment in assignments) {
        sb.AppendLine($"    row.{assignment};");
      }
      sb.AppendLine("    return row;");
    }
    sb.AppendLine("  }");
    sb.AppendLine("}");
    return sb.ToString();
  }
}
