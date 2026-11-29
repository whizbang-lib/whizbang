// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Analyzers;

/// <summary>
/// Reports WHIZ901 (#2640) where code asks for <c>IStreamModel&lt;TModel&gt;</c> of a model that has none: a constructor
/// or method parameter, a field, a property, or a generic method's type argument (<c>GetRequiredService</c>). The
/// generator registers a stream model only for the model of exactly one perspective keyed by a single stream, with a
/// [StreamId] property, so any other request fails when it is resolved; this says why at build time instead.
/// </summary>
/// <remarks>
/// The perspectives are the ones this compilation declares. A model declared in another assembly and maintained by no
/// perspective here is left alone: the assembly that holds its perspective registers its stream model.
/// </remarks>
/// <docs>operations/diagnostics/whiz901</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/StreamModelRequestAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class StreamModelRequestAnalyzer : DiagnosticAnalyzer {
  private const string STREAM_MODEL = "Whizbang.Core.Perspectives.IStreamModel`1";

  private sealed record Maintainer(ITypeSymbol Model, string Perspective, bool Global);

  private sealed record Request(ITypeSymbol Model, Location Location);

  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [DiagnosticDescriptors.StreamModelUnavailable];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterCompilationStartAction(start => {
      if (start.Compilation.GetTypeByMetadataName(STREAM_MODEL) is not { } streamModel) {
        return;
      }
      var maintainers = new ConcurrentBag<Maintainer>();
      var requests = new ConcurrentBag<Request>();
      start.RegisterSymbolAction(ctx => _collectMaintainers(ctx, maintainers), SymbolKind.NamedType);
      start.RegisterSymbolAction(ctx => _collectMemberRequests(ctx, streamModel, requests), SymbolKind.Field, SymbolKind.Property, SymbolKind.Method);
      start.RegisterOperationAction(ctx => _collectTypeArgumentRequests(ctx, streamModel, requests), OperationKind.Invocation);
      start.RegisterCompilationEndAction(ctx => _evaluate(ctx, maintainers, requests));
    });
  }

  private static void _collectMaintainers(SymbolAnalysisContext context, ConcurrentBag<Maintainer> maintainers) {
    var type = (INamedTypeSymbol)context.Symbol;
    if (type.IsAbstract) {
      return;
    }
    foreach (var (model, global) in StreamModelShapes.MaintainedModels(type)) {
      maintainers.Add(new Maintainer(model, TypeNameUtilities.SimpleName(type), global));
    }
  }

  private static void _collectMemberRequests(SymbolAnalysisContext context, INamedTypeSymbol streamModel, ConcurrentBag<Request> requests) {
    switch (context.Symbol) {
      case IFieldSymbol field:
        _request(field.Type, field.Locations[0], streamModel, requests);
        break;
      case IPropertySymbol property:
        _request(property.Type, property.Locations[0], streamModel, requests);
        break;
      default:
        var method = (IMethodSymbol)context.Symbol;
        // A property's accessors are the property's own; it is asked for once, as the property. A parameter the compiler
        // declares (args of the entry point top-level statements make) is in no source, and no one asks for it.
        if (method.AssociatedSymbol is null) {
          foreach (var parameter in method.Parameters) {
            if (parameter.Locations.FirstOrDefault() is { } location) {
              _request(parameter.Type, location, streamModel, requests);
            }
          }
        }
        break;
    }
  }

  private static void _collectTypeArgumentRequests(OperationAnalysisContext context, INamedTypeSymbol streamModel, ConcurrentBag<Request> requests) {
    var invocation = (IInvocationOperation)context.Operation;
    foreach (var argument in invocation.TargetMethod.TypeArguments) {
      _request(argument, invocation.Syntax.GetLocation(), streamModel, requests);
    }
  }

  private static void _request(ITypeSymbol type, Location location, INamedTypeSymbol streamModel, ConcurrentBag<Request> requests) {
    if (type is INamedTypeSymbol { IsGenericType: true } named && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, streamModel)) {
      requests.Add(new Request(named.TypeArguments[0], location));
    }
  }

  private static void _evaluate(CompilationAnalysisContext context, ConcurrentBag<Maintainer> maintainers, ConcurrentBag<Request> requests) {
    var byModel = maintainers
      .GroupBy(m => m.Model, SymbolEqualityComparer.Default)
      .ToDictionary<IGrouping<ISymbol?, Maintainer>, ITypeSymbol, List<Maintainer>>(
        g => (ITypeSymbol)g.Key!, g => [.. g.OrderBy(m => m.Perspective, System.StringComparer.Ordinal)], SymbolEqualityComparer.Default);
    foreach (var request in requests) {
      if (_whyUnavailable(request.Model, byModel) is { } reason) {
        context.ReportDiagnostic(Diagnostic.Create(
          DiagnosticDescriptors.StreamModelUnavailable, request.Location, TypeNameUtilities.SimpleName(request.Model), reason));
      }
    }
  }

  /// <summary>Why <paramref name="model"/> has no stream model, or null when the generator registers one (or may elsewhere).</summary>
  private static string? _whyUnavailable(ITypeSymbol model, Dictionary<ITypeSymbol, List<Maintainer>> byModel) {
    if (!byModel.TryGetValue(model, out var maintained)) {
      return model.Locations.Any(static l => l.IsInSource) ? "no perspective in this project maintains it" : null;
    }
    if (maintained.Count > 1) {
      return $"{maintained.Count} perspectives maintain it ({string.Join(", ", maintained.Select(static m => m.Perspective))}), and a stream model reads the fold of one";
    }
    if (maintained[0].Global) {
      return $"it is the model of the global perspective {maintained[0].Perspective}, whose rows are keyed by a partition, not a stream";
    }
    return StreamModelShapes.HasStreamId(model) ? null : "it has no [StreamId] property, so no runner folds it";
  }
}
