// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Writes the decorator every <c>services.AddExternalEffect&lt;T&gt;(capability)</c> call needs (#2714): a class that
/// implements the interface <c>T</c> and sends each method call through the external-effect gate, registered from a
/// <c>[ModuleInitializer]</c> so nothing is proxied at runtime. Properties and events pass straight through; a method
/// with type parameters or a ref, out or in parameter or return, or a <c>T</c> that is not an interface generated code
/// can name, is reported (WHIZ182) rather than left ungated.
/// </summary>
/// <docs>operations/operating-mode/app-hooks#add-external-effect</docs>
/// <tests>tests/Whizbang.Generators.Tests/ExternalEffectDecoratorGeneratorTests.cs</tests>
[Generator]
public class ExternalEffectDecoratorGenerator : IIncrementalGenerator {
  private const string EXTENSIONS = "global::Whizbang.Core.OperatingMode.ExternalEffectServiceCollectionExtensions";
  private const string RUNTIME = "global::Whizbang.Core.OperatingMode.ExternalEffectDecorators";

  /// <summary>
  /// The syntax predicate: a call of <c>AddExternalEffect&lt;T&gt;(...)</c> with one type argument, the only node whose
  /// symbols the transform binds.
  /// </summary>
  /// <param name="node">The node.</param>
  /// <returns>Whether it is such a call.</returns>
  public static bool IsExternalEffectRegistrationCandidate(SyntaxNode node) =>
    node is InvocationExpressionSyntax {
      Expression: MemberAccessExpressionSyntax { Name: GenericNameSyntax { Identifier.ValueText: "AddExternalEffect", TypeArgumentList.Arguments.Count: 1 } },
    };

  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    var decorators = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: static (node, _) => IsExternalEffectRegistrationCandidate(node),
        transform: static (ctx, ct) => _decoratorOf(ctx, ct))
      .Where(static d => d is not null)
      .Select(static (d, _) => d!);

    context.RegisterSourceOutput(decorators.Collect(), static (ctx, all) => _generate(ctx, all));
  }

  private static DecoratorInfo? _decoratorOf(GeneratorSyntaxContext ctx, System.Threading.CancellationToken ct) {
    if (ctx.SemanticModel.GetSymbolInfo(ctx.Node, ct).Symbol is not IMethodSymbol method
        || TypeNameUtilities.FullyQualified(method.ContainingType) != EXTENSIONS) {
      return null;
    }
    var service = method.TypeArguments[0];
    var name = TypeNameUtilities.FullyQualified(service);
    var location = ctx.Node.GetLocation();
    if (service is not INamedTypeSymbol { TypeKind: TypeKind.Interface } contract) {
      return new DecoratorInfo(name, string.Empty, string.Empty, "it is not an interface", location);
    }
    if (!_accessible(contract)) {
      return new DecoratorInfo(name, string.Empty, string.Empty, "generated code cannot name it", location);
    }
    var body = new StringBuilder();
    foreach (var iface in new[] { contract }.Concat(contract.AllInterfaces)) {
      foreach (var member in iface.GetMembers()) {
        if (_write(body, iface, member) is { } refusal) {
          return new DecoratorInfo(name, string.Empty, string.Empty, refusal, location);
        }
      }
    }
    var className = "ExternalEffect_" + new string([.. name.Select(static c => char.IsLetterOrDigit(c) ? c : '_')]);
    return new DecoratorInfo(name, className, body.ToString(), null, null);
  }

  private static bool _accessible(INamedTypeSymbol type) {
    for (var current = type; current is not null; current = current.ContainingType) {
      if (current.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal) {
        return false;
      }
    }
    return true;
  }

  /// <summary>Writes one member's explicit implementation; returns why it cannot be gated, or null.</summary>
  private static string? _write(StringBuilder body, INamedTypeSymbol iface, ISymbol member) {
    var owner = TypeNameUtilities.FullyQualified(iface);
    if (member.IsStatic) {
      // A static member is not called on an instance (an interface with static abstract members cannot be a type argument).
      return null;
    }
    switch (member) {
      case IMethodSymbol { MethodKind: MethodKind.Ordinary } method:
        return _writeMethod(body, owner, TypeNameUtilities.SimpleName(iface), method);
      case IPropertySymbol property:
        _writeProperty(body, owner, property);
        return null;
      case IEventSymbol @event:
        var type = TypeNameUtilities.FullyQualifiedWithNullability(@event.Type);
        body.Append("  event ").Append(type).Append(' ').Append(owner).Append('.').Append(@event.Name)
          .Append(" { add => _inner.").Append(@event.Name).Append(" += value; remove => _inner.").Append(@event.Name).Append(" -= value; }\n");
        return null;
      default:
        // Accessors are written with their property or event.
        return null;
    }
  }

  private static string? _writeMethod(StringBuilder body, string owner, string ifaceName, IMethodSymbol method) {
    if (method.TypeParameters.Length > 0) {
      return "its method " + method.Name + " has type parameters";
    }
    if (method.ReturnsByRef || method.ReturnsByRefReadonly || method.Parameters.Any(static p => p.RefKind != RefKind.None)) {
      return "its method " + method.Name + " passes by reference";
    }
    var parameters = string.Join(", ", method.Parameters.Select(static p =>
      (p.IsParams ? "params " : string.Empty) + TypeNameUtilities.FullyQualifiedWithNullability(p.Type) + " " + _identifier(p.Name)));
    var arguments = string.Join(", ", method.Parameters.Select(static p => _identifier(p.Name)));
    var token = method.Parameters.FirstOrDefault(static p => TypeNameUtilities.FullyQualified(p.Type) == "global::System.Threading.CancellationToken");
    var tokenArgument = token is null ? "global::System.Threading.CancellationToken.None" : _identifier(token.Name);
    var returnType = TypeNameUtilities.FullyQualifiedWithNullability(method.ReturnType);
    var target = SymbolDisplay.FormatLiteral(ifaceName + "." + method.Name, quote: true);
    var call = "_inner." + _identifier(method.Name) + "(" + arguments + ")";
    var unwrapped = method.ReturnType is INamedTypeSymbol { IsGenericType: true } generic
      ? TypeNameUtilities.FullyQualified(generic.ConstructedFrom)
      : TypeNameUtilities.FullyQualified(method.ReturnType);
    var invocation = unwrapped switch {
      "global::System.Threading.Tasks.Task" => $"return {RUNTIME}.RunTaskAsync(_gate, _capability, {target}, () => {call}, {tokenArgument});",
      "global::System.Threading.Tasks.Task<TResult>" => $"return {RUNTIME}.RunTaskAsync(_gate, _capability, {target}, () => {call}, {tokenArgument});",
      "global::System.Threading.Tasks.ValueTask" => $"return {RUNTIME}.RunValueTaskAsync(_gate, _capability, {target}, () => {call}, {tokenArgument});",
      "global::System.Threading.Tasks.ValueTask<TResult>" => $"return {RUNTIME}.RunValueTaskAsync(_gate, _capability, {target}, () => {call}, {tokenArgument});",
      _ when method.ReturnsVoid => $"{RUNTIME}.Run(_gate, _capability, {target}, () => {call});",
      _ => $"return {RUNTIME}.Run(_gate, _capability, {target}, () => {call});",
    };
    body.Append("  ").Append(returnType).Append(' ').Append(owner).Append('.').Append(_identifier(method.Name))
      .Append('(').Append(parameters).Append(") {\n    ").Append(invocation).Append("\n  }\n");
    return null;
  }

  private static void _writeProperty(StringBuilder body, string owner, IPropertySymbol property) {
    var type = TypeNameUtilities.FullyQualifiedWithNullability(property.Type);
    var name = property.IsIndexer
      ? "this[" + string.Join(", ", property.Parameters.Select(static p => TypeNameUtilities.FullyQualifiedWithNullability(p.Type) + " " + _identifier(p.Name))) + "]"
      : _identifier(property.Name);
    var access = property.IsIndexer
      ? "_inner[" + string.Join(", ", property.Parameters.Select(static p => _identifier(p.Name))) + "]"
      : "_inner." + _identifier(property.Name);
    body.Append("  ").Append(type).Append(' ').Append(owner).Append('.').Append(name).Append(" {");
    if (property.GetMethod is not null) {
      body.Append(" get => ").Append(access).Append(';');
    }
    if (property.SetMethod is not null) {
      body.Append(property.SetMethod.IsInitOnly
        ? " init => throw new global::System.NotSupportedException(\"An init-only property is set when the instance is created, not through its decorator.\");"
        : " set => " + access + " = value;");
    }
    body.Append(" }\n");
  }

  private static string _identifier(string name) =>
    SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

  private static void _generate(SourceProductionContext context, ImmutableArray<DecoratorInfo> all) {
    foreach (var refused in all.Where(static d => d.Refusal is not null).GroupBy(static d => d.ServiceName).Select(static g => g.First())) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.ExternalEffectNotDecoratable, refused.Location, refused.ServiceName, refused.Refusal));
    }
    var decorators = all.Where(static d => d.Refusal is null).GroupBy(static d => d.ServiceName).Select(static g => g.First())
      .OrderBy(static d => d.ServiceName, System.StringComparer.Ordinal).ToList();
    if (decorators.Count == 0) {
      return;
    }
    var source = new StringBuilder();
    source.Append("// <auto-generated/>\n// Generated by Whizbang.Generators.ExternalEffectDecoratorGenerator (#2714).\n#nullable enable\n\nnamespace Whizbang.Generated;\n\n");
    source.Append("internal static class GeneratedExternalEffectDecorators {\n#pragma warning disable CA2255\n  [global::System.Runtime.CompilerServices.ModuleInitializer]\n#pragma warning restore CA2255\n  internal static void Register() {\n");
    foreach (var d in decorators) {
      source.Append("    ").Append(RUNTIME).Append(".Register<").Append(d.ServiceName).Append(">(static (inner, gate, capability) => new ")
        .Append(d.ClassName).Append("(inner, gate, capability));\n");
    }
    source.Append("  }\n}\n");
    foreach (var d in decorators) {
      source.Append("\n/// <summary>Sends every call on ").Append(d.ServiceName.Replace("global::", string.Empty))
        .Append(" through the external-effect gate.</summary>\n[global::System.CodeDom.Compiler.GeneratedCode(\"Whizbang.Generators\", \"1.0\")]\n")
        .Append("[global::System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]\n")
        .Append("internal sealed class ").Append(d.ClassName).Append('(').Append(d.ServiceName)
        .Append(" inner, global::Whizbang.Core.OperatingMode.IExternalEffectGate gate, string capability) : ").Append(d.ServiceName).Append(" {\n")
        .Append("  private readonly ").Append(d.ServiceName).Append(" _inner = inner;\n")
        .Append("  private readonly global::Whizbang.Core.OperatingMode.IExternalEffectGate _gate = gate;\n")
        .Append("  private readonly string _capability = capability;\n\n")
        .Append(d.Body).Append("}\n");
    }
    context.AddSource("ExternalEffectDecorators.g.cs", source.ToString());
  }
}

/// <summary>One decorator to write, or why it cannot be.</summary>
/// <param name="ServiceName">The interface, fully qualified.</param>
/// <param name="ClassName">The decorator's class name.</param>
/// <param name="Body">Its members.</param>
/// <param name="Refusal">Why it cannot be written; null when it can.</param>
/// <param name="Location">Where the call is, set only when it is refused.</param>
internal sealed record DecoratorInfo(string ServiceName, string ClassName, string Body, string? Refusal, Location? Location);
