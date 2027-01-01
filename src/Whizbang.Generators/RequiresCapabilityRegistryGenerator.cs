// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Records every class in the assembly that carries <c>[RequiresCapability("...")]</c> into
/// <c>RequiredCapabilities</c> from a <c>[ModuleInitializer]</c> (#2714), so the receptor interceptor that applies the
/// operating state reads no attribute by reflection. A class generated code cannot name (a private nested one, an open
/// generic) cannot be registered and is reported (WHIZ181), so the attribute is never silently ignored.
/// </summary>
/// <docs>operations/operating-mode/app-hooks#requires-capability</docs>
/// <tests>tests/Whizbang.Generators.Tests/RequiresCapabilityRegistryGeneratorTests.cs</tests>
[Generator]
public class RequiresCapabilityRegistryGenerator : IIncrementalGenerator {
  private const string ATTRIBUTE = "Whizbang.Core.OperatingMode.RequiresCapabilityAttribute";

  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    var receptors = context.SyntaxProvider.ForAttributeWithMetadataName(
        ATTRIBUTE,
        predicate: static (node, _) => node is ClassDeclarationSyntax,
        transform: static (ctx, _) => _receptorOf(ctx));

    context.RegisterSourceOutput(receptors.Collect(), static (ctx, all) => _generate(ctx, all));
  }

  private static RequiredCapabilityInfo _receptorOf(GeneratorAttributeSyntaxContext ctx) {
    var type = (INamedTypeSymbol)ctx.TargetSymbol;
    var capability = System.Convert.ToString(ctx.Attributes[0].ConstructorArguments[0].Value, System.Globalization.CultureInfo.InvariantCulture);
    var nameable = type.TypeParameters.Length == 0 && _accessible(type);
    return new RequiredCapabilityInfo(
      TypeNameUtilities.FullyQualified(type), capability, nameable,
      nameable ? null : ctx.TargetNode.GetLocation());
  }

  private static bool _accessible(INamedTypeSymbol type) {
    for (var current = type; current is not null; current = current.ContainingType) {
      if (current.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal) {
        return false;
      }
    }
    return true;
  }

  private static void _generate(SourceProductionContext context, ImmutableArray<RequiredCapabilityInfo> all) {
    foreach (var unnameable in all.Where(static r => !r.Nameable)) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.RequiresCapabilityNotRegistrable, unnameable.Location, unnameable.TypeName));
    }
    var receptors = all.Where(static r => r.Nameable).OrderBy(static r => r.TypeName, System.StringComparer.Ordinal).ToList();
    if (receptors.Count == 0) {
      return;
    }

    var assembly = typeof(RequiresCapabilityRegistryGenerator).Assembly;
    var registration = TemplateUtilities.ExtractSnippet(assembly, "RequiredCapabilitySnippets.cs", "REGISTRATION").TrimEnd();
    var registrations = string.Join("\n", receptors.Select(r => registration
      .Replace("__TYPE__", r.TypeName)
      .Replace("\"__CAPABILITY__\"", SymbolDisplay.FormatLiteral(r.Capability, quote: true))));

    var result = TemplateUtilities.GetEmbeddedTemplate(assembly, "RequiredCapabilitiesTemplate.cs");
    result = TemplateUtilities.ReplaceHeaderRegion(assembly, result);
    result = TemplateUtilities.ReplaceRegion(result, "REGISTRATIONS", registrations);

    context.AddSource("RequiredCapabilities.g.cs", result);
  }
}

/// <summary>One class carrying [RequiresCapability]: its name as generated code writes it, and its capability.</summary>
/// <param name="TypeName">The fully qualified name.</param>
/// <param name="Capability">The capability.</param>
/// <param name="Nameable">Whether generated code can name it.</param>
/// <param name="Location">Where it is declared, set only when it cannot be named, so the report lands on it.</param>
internal sealed record RequiredCapabilityInfo(string TypeName, string Capability, bool Nameable, Location? Location);
