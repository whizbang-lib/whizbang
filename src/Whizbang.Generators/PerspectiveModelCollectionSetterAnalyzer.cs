// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Whizbang.Generators.Shared.Models;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Reports a collection in a perspective model's mapped document that has no setter, or only an init one, in a project
/// that builds for native AOT on the Entity Framework driver (#3176).
/// </summary>
/// <remarks>
/// <para>
/// upstream-workaround: dotnet/efcore#40023. EF Core's query precompiler declares a by-value field accessor for a
/// <c>List&lt;T&gt;</c> it reaches through the backing field, and the first read in a native AOT executable throws
/// <c>BadImageFormatException</c>. The generated configuration has Entity Framework fill each collection with a setter
/// through its property instead, which declares no such accessor; it cannot for a get-only or init-only collection (an
/// init setter assigned outside an object initializer does not compile), so the author is asked for a setter. When EF
/// Core ships the fix, this analyzer goes.
/// </para>
/// <para>
/// The advice is a public setter. Entity Framework could use a private one, but the generated JSON context assigns every
/// writable member and does not compile against a private setter (CS0272), so a private setter is not offered.
/// </para>
/// <para>
/// Asked of <see cref="CollectionMemberDiscovery"/>, the same answer the configuration generator emits from, so a member
/// the configuration covers is never reported and one it cannot cover always is.
/// </para>
/// <para>
/// Only where it matters: a compilation that references the Entity Framework driver and builds for native AOT
/// (<c>EnableAotAnalyzer</c>, which <c>PublishAot</c> and <c>IsAotCompatible</c> turn on). A JIT build reads such a
/// collection without precompiled code, and the Dapper driver serializes every model whole.
/// </para>
/// </remarks>
/// <docs>operations/diagnostics/whiz206</docs>
/// <tests>tests/Whizbang.Generators.Tests/PerspectiveModelCollectionSetterAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class PerspectiveModelCollectionSetterAnalyzer : DiagnosticAnalyzer {
  private const string CATEGORY = "Whizbang.ModelValidation";

  /// <summary>The build property the SDK's AOT analyzers make compiler-visible, true in a native AOT build.</summary>
  internal const string AOT_PROPERTY = "build_property.EnableAotAnalyzer";

  /// <summary>The assembly of the Entity Framework driver, whose generated configuration maps the document.</summary>
  private const string ENTITY_FRAMEWORK_DRIVER = "Whizbang.Data.EFCore.Postgres";

  /// <summary>
  /// WHIZ206: Warning - a collection in a perspective model has no setter a native AOT build can use.
  /// </summary>
  /// <docs>operations/diagnostics/whiz206</docs>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveModelCollectionSetterAnalyzerTests.cs:AnInitOnlyList_IsReportedAtItsProperty_AdvisingASetterAsync</tests>
  public static readonly DiagnosticDescriptor CollectionWithoutSetterInPerspectiveModel = new(
      id: "WHIZ206",
      title: "A collection in a perspective model has no setter a native AOT build can use",
      messageFormat: "Collection '{0}' of perspective model '{1}' is {2}, so a native AOT build reads it through its backing field, which EF Core's precompiled queries cannot do (dotnet/efcore#40023). Give it a setter, as in '{{ get; set; }}'.",
      category: CATEGORY,
      defaultSeverity: DiagnosticSeverity.Warning,
      isEnabledByDefault: true,
      description: "In a native AOT build, EF Core runs precompiled queries, which read a List<T> reached through its backing field with an accessor that throws BadImageFormatException. The generated configuration has Entity Framework use the property of every collection with a setter instead. A get-only or init-only collection cannot be assigned that way, so it needs a setter.");

  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [CollectionWithoutSetterInPerspectiveModel];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterCompilationStartAction(_start);
  }

  /// <summary>Analyzes nothing outside a native AOT build on the Entity Framework driver.</summary>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveModelCollectionSetterAnalyzerTests.cs:AJitBuild_IsNotReportedAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveModelCollectionSetterAnalyzerTests.cs:AProjectWithoutTheEntityFrameworkDriver_IsNotReportedAsync</tests>
  private static void _start(CompilationStartAnalysisContext context) {
    if (!_buildsNativeAot(context.Options.AnalyzerConfigOptionsProvider.GlobalOptions)
        || !context.Compilation.ReferencedAssemblyNames.Any(static a => a.Name == ENTITY_FRAMEWORK_DRIVER)) {
      return;
    }

    // One report per property, however many perspectives project its model.
    var reported = new ConcurrentDictionary<ISymbol, byte>(SymbolEqualityComparer.Default);
    context.RegisterSymbolAction(symbolContext => _analyzePerspective(symbolContext, reported), SymbolKind.NamedType);
  }

  private static bool _buildsNativeAot(AnalyzerConfigOptions options) =>
    options.TryGetValue(AOT_PROPERTY, out var value)
    && string.Equals(value.Trim(), "true", System.StringComparison.OrdinalIgnoreCase);

  /// <summary>Reports each collection without a usable setter in the models a perspective projects, once per property.</summary>
  /// <tests>tests/Whizbang.Generators.Tests/PerspectiveModelCollectionSetterAnalyzerTests.cs:AModelTwoPerspectivesProject_IsReportedOnceAsync</tests>
  private static void _analyzePerspective(SymbolAnalysisContext context, ConcurrentDictionary<ISymbol, byte> reported) {
    var perspective = (INamedTypeSymbol)context.Symbol;
    foreach (var model in PerspectiveModelArrayAnalyzer.ModelsProjectedBy(perspective)) {
      foreach (var (property, path, hasSetter) in CollectionMemberDiscovery.From(model)) {
        if (hasSetter || !reported.TryAdd(property, 0)) {
          continue;
        }
        // At the property, so a pragma or a SuppressMessage on it applies; a property of another project has no source
        // here, so it is reported at the perspective that projects its model.
        var location = property.Locations.FirstOrDefault(l => l.SourceTree is { } tree && context.Compilation.ContainsSyntaxTree(tree))
          ?? perspective.Locations[0];
        context.ReportDiagnostic(Diagnostic.Create(
          CollectionWithoutSetterInPerspectiveModel, location,
          path, TypeNameUtilities.SimpleName(model), property.SetMethod is null ? "get-only" : "init-only"));
      }
    }
  }
}
