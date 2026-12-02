// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// The named-lock generator (#1390): for each <c>[LockDefinition]</c> class it emits the static <c>Definition</c> and makes
/// the class an <c>IOperationLock</c> or <c>ISessionLock</c>; for each message carrying <c>[TakesLock&lt;T&gt;]</c>,
/// <c>[ReleasesLock&lt;T&gt;]</c> or <c>[RequiresLock&lt;T&gt;]</c> it registers the key and operation extractors with
/// <c>LockUseRegistry</c> at module load, so Whizbang.Core reads no attribute by reflection. Every misuse it can see is a
/// build error (WHIZ183 to WHIZ191), so a lock is never silently not taken.
/// </summary>
/// <docs>fundamentals/locks/named-locks#declaring-a-lock</docs>
/// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs</tests>
[Generator]
public class LockDiscoveryGenerator : IIncrementalGenerator {
  private const string DEFINITION_ATTRIBUTE = "Whizbang.Core.Locks.LockDefinitionAttribute";
  private const string LOCKS_NAMESPACE = "Whizbang.Core.Locks";
  private const string TAKES = "TakesLockAttribute";
  private const string RELEASES = "ReleasesLockAttribute";
  private const string REQUIRES = "RequiresLockAttribute";
  private const string EVENT_INTERFACE = "Whizbang.Core.IEvent";
  private const int KIND_READ_WRITE = 1;
  private const int KIND_SEMAPHORE = 2;
  private const int KIND_SESSION = 3;
  private const int CONTENTION_WAIT = 2;
  private const string G = "global::Whizbang.Core.Locks.";

  /// <inheritdoc/>
  public void Initialize(IncrementalGeneratorInitializationContext context) {
    var definitions = context.SyntaxProvider.ForAttributeWithMetadataName(
        DEFINITION_ATTRIBUTE,
        predicate: static (node, _) => node is ClassDeclarationSyntax,
        transform: static (ctx, ct) => _definitionOf(ctx, ct));
    var uses = context.SyntaxProvider.CreateSyntaxProvider(
        predicate: IsLockUseCandidate,
        transform: static (ctx, ct) => _usesOf(ctx, ct))
      .Where(static info => info is not null);

    context.RegisterSourceOutput(definitions, static (ctx, definition) => _emitDefinition(ctx, definition));
    context.RegisterSourceOutput(definitions.Collect().Combine(uses.Collect()), static (ctx, all) => _emitRegistrations(ctx, all.Left, all.Right!));
  }

  /// <summary>
  /// The syntactic filter: a class, record or struct with an attribute named TakesLock, ReleasesLock or RequiresLock
  /// (generic), so the semantic pass runs on almost nothing else.
  /// </summary>
  /// <param name="node">The node.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it may declare a lock use.</returns>
  public static bool IsLockUseCandidate(SyntaxNode node, CancellationToken cancellationToken) =>
    node is TypeDeclarationSyntax { AttributeLists.Count: > 0 } type
    && type.AttributeLists.SelectMany(static l => l.Attributes).Any(static a => _lastName(a.Name) is { } name
      && (name.StartsWith("TakesLock", StringComparison.Ordinal) || name.StartsWith("ReleasesLock", StringComparison.Ordinal)
          || name.StartsWith("RequiresLock", StringComparison.Ordinal)));

  private static string? _lastName(NameSyntax name) => name switch {
    GenericNameSyntax generic => generic.Identifier.Text,
    QualifiedNameSyntax qualified => _lastName(qualified.Right),
    AliasQualifiedNameSyntax alias => _lastName(alias.Name),
    _ => null,
  };

  // -----------------------------------------------------------------------------------------------------------------
  // Definitions
  // -----------------------------------------------------------------------------------------------------------------

  private static LockDefinitionInfo _definitionOf(GeneratorAttributeSyntaxContext ctx, CancellationToken ct) {
    var type = (INamedTypeSymbol)ctx.TargetSymbol;
    var syntax = (ClassDeclarationSyntax)ctx.TargetNode;
    var data = _readDefinition(ctx.Attributes[0]);
    var isPartial = syntax.Modifiers.Any(static m => m.IsKind(SyntaxKind.PartialKeyword));
    var placeable = isPartial && type.ContainingType is null && type.TypeParameters.Length == 0;
    ct.ThrowIfCancellationRequested();
    return new LockDefinitionInfo(
      TypeNameUtilities.FullyQualified(type), TypeNameUtilities.SimpleName(type), _namespaceOf(type),
      data, placeable, ctx.TargetNode.GetLocation());
  }

  private static LockDefinitionData _readDefinition(AttributeData attribute) {
    var name = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
    int Int(string key, int fallback) => attribute.NamedArguments.FirstOrDefault(a => a.Key == key).Value.Value is int value ? value : fallback;
    string? Text(string key) => attribute.NamedArguments.FirstOrDefault(a => a.Key == key).Value.Value as string;
    return new LockDefinitionData(name ?? "", Int("Kind", 0), Int("Order", 0), Int("Scope", 0), Int("Permits", 1), Text("Lease"),
      Int("OnContention", 0), Text("WaitTimeout"));
  }

  private static string? _problemOf(LockDefinitionData data) {
    if (string.IsNullOrWhiteSpace(data.Name)) {
      return "its name is blank";
    }
    if (data.Permits < 1) {
      return "it has no permits";
    }
    if (data.Kind != KIND_SEMAPHORE && data.Permits != 1) {
      return "only a semaphore has more than one permit";
    }
    if (data.Lease is not null && !_tryTicks(data.Lease, out _)) {
      return "Lease '" + data.Lease + "' is not a positive TimeSpan";
    }
    return data.WaitTimeout is not null && !_tryTicks(data.WaitTimeout, out _)
      ? "WaitTimeout '" + data.WaitTimeout + "' is not a positive TimeSpan"
      : null;
  }

  private static bool _tryTicks(string text, out long ticks) {
    ticks = 0;
    if (!TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var span) || span <= TimeSpan.Zero) {
      return false;
    }
    ticks = span.Ticks;
    return true;
  }

  private static void _emitDefinition(SourceProductionContext context, LockDefinitionInfo definition) {
    if (!definition.Placeable) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.LockDefinitionNotPartial, definition.Location, definition.TypeName));
      return;
    }
    if (_problemOf(definition.Data) is { } problem) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.LockDefinitionInvalid, definition.Location, definition.TypeName, problem));
      return;
    }
    var d = definition.Data;
    var marker = d.Kind == KIND_SESSION ? "ISessionLock" : "IOperationLock";
    var sb = new StringBuilder();
    sb.AppendLine("// <auto-generated/>");
    sb.AppendLine("#nullable enable");
    if (definition.Namespace is { } ns) {
      sb.AppendLine("namespace " + ns + ";");
    }
    sb.AppendLine();
    sb.AppendLine("partial class " + definition.ClassName + " : " + G + marker + " {");
    sb.AppendLine("  /// <summary>The lock's definition (generated from its [LockDefinition]).</summary>");
    sb.AppendLine("  public static " + G + "LockDefinition Definition { get; } = new(");
    sb.AppendLine("    " + SymbolDisplay.FormatLiteral(d.Name, quote: true) + ", (" + G + "LockKind)" + d.Kind + ", " + d.Order
      + ", (" + G + "LockScope)" + d.Scope + ", " + d.Permits + ", " + _span(d.Lease) + ", (" + G + "LockContention)" + d.OnContention
      + ", " + _span(d.WaitTimeout) + ");");
    sb.AppendLine("}");
    context.AddSource(definition.ClassName + ".LockDefinition.g.cs", sb.ToString());
  }

  private static string _span(string? text) =>
    text is not null && _tryTicks(text, out var ticks) ? "global::System.TimeSpan.FromTicks(" + ticks.ToString(CultureInfo.InvariantCulture) + "L)" : "null";

  // -----------------------------------------------------------------------------------------------------------------
  // Uses
  // -----------------------------------------------------------------------------------------------------------------

  private static LockMessageInfo? _usesOf(GeneratorSyntaxContext ctx, CancellationToken ct) {
    if (ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) is not INamedTypeSymbol message) {
      return null;
    }
    var uses = new List<LockUseInfo>();
    var problems = new List<string>();
    foreach (var attribute in message.GetAttributes()) {
      if (attribute.AttributeClass is not { IsGenericType: true, TypeArguments.Length: 1 } attributeClass
          || TypeNameUtilities.NamespaceName(TypeNameUtilities.NamespaceOf(attributeClass)) != LOCKS_NAMESPACE
          || TypeNameUtilities.SimpleName(attributeClass) is not (TAKES or RELEASES or REQUIRES)) {
        continue;
      }
      var use = _useOf(message, TypeNameUtilities.SimpleName(attributeClass), attributeClass.TypeArguments[0], attribute, problems);
      if (use is not null) {
        uses.Add(use);
      }
    }
    if (uses.Count == 0 && problems.Count == 0) {
      return null;
    }
    var isEvent = message.AllInterfaces.Any(static i => TypeNameUtilities.IsNamed(i, EVENT_INTERFACE));
    var nameable = message.TypeParameters.Length == 0 && _accessible(message);
    return new LockMessageInfo(TypeNameUtilities.FullyQualified(message), isEvent, nameable, new EquatableArray<LockUseInfo>([.. uses]),
      new EquatableArray<string>([.. problems]), ctx.Node.GetLocation());
  }

  private static LockUseInfo? _useOf(INamedTypeSymbol message, string attributeName, ITypeSymbol lockType, AttributeData attribute, List<string> problems) {
    var definitionAttribute = lockType.GetAttributes().FirstOrDefault(static a => TypeNameUtilities.IsNamed(a.AttributeClass, DEFINITION_ATTRIBUTE));
    var lockName = TypeNameUtilities.SimpleName(lockType);
    var use = attributeName.Replace("Attribute", "") + "<" + lockName + ">";
    if (definitionAttribute is null) {
      problems.Add(use + ": " + lockName + " has no [LockDefinition]");
      return null;
    }
    var data = _readDefinition(definitionAttribute);
    string? Text(string key) => attribute.NamedArguments.FirstOrDefault(a => a.Key == key).Value.Value as string;
    int Int(string key, int fallback) => attribute.NamedArguments.FirstOrDefault(a => a.Key == key).Value.Value is int value ? value : fallback;
    var keyIsScope = attribute.NamedArguments.FirstOrDefault(static a => a.Key == "KeyIsScope").Value.Value is true;
    var operation = _operationOf(message, Text("OperationId"), use, problems);
    var kind = attributeName switch { TAKES => 0, RELEASES => 1, _ => 2 };
    var mode = Int("Mode", 1);
    var permits = Int("Permits", 1);
    var key = kind == 0 ? _takeKeyOf(message, keyIsScope, Text("Key"), use, problems) : null;
    if (data.Kind == KIND_SESSION) {
      problems.Add(use + ": " + lockName + " is a session lock, which only the explicit AcquireSessionAsync takes");
    }
    if (kind == 0) {
      _checkTake(data, mode, permits, use, problems);
    }
    var waitTimeout = Text("WaitTimeout");
    if (waitTimeout is not null && !_tryTicks(waitTimeout, out _)) {
      problems.Add(use + ": WaitTimeout '" + waitTimeout + "' is not a positive TimeSpan");
      waitTimeout = null;
    }
    return new LockUseInfo(kind, TypeNameUtilities.FullyQualified(lockType), lockName, data, key, operation, mode, permits,
      Int("OnContention", 0), waitTimeout);
  }

  private static string? _takeKeyOf(INamedTypeSymbol message, bool keyIsScope, string? property, string use, List<string> problems) {
    if (keyIsScope) {
      return null;
    }
    if (property is null) {
      problems.Add(use + ": name the Key property, or set KeyIsScope");
      return null;
    }
    return _keyOf(message, property, use, problems);
  }

  private static void _checkTake(LockDefinitionData data, int mode, int permits, string use, List<string> problems) {
    if (mode == 0 && data.Kind != KIND_READ_WRITE) {
      problems.Add(use + ": only a read-write lock is taken shared");
    }
    if (permits < 1 || permits > data.Permits) {
      problems.Add(use + ": Permits " + permits + " is outside 1 to the lock's " + data.Permits);
    }
  }

  private static string? _operationOf(INamedTypeSymbol message, string? property, string use, List<string> problems) {
    if (property is null) {
      return null;
    }
    var member = _property(message, property);
    if (member is null) {
      problems.Add(use + ": OperationId names '" + property + "', which is not a readable property of " + TypeNameUtilities.SimpleName(message));
      return null;
    }
    var type = member.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : member.Type;
    if (!TypeNameUtilities.IsNamed(type, "System.Guid")) {
      problems.Add(use + ": OperationId property '" + property + "' is a " + TypeNameUtilities.Display(member.Type) + ", not a Guid");
      return null;
    }
    return property;
  }

  private static string? _keyOf(INamedTypeSymbol message, string property, string use, List<string> problems) {
    if (_property(message, property) is null) {
      problems.Add(use + ": Key names '" + property + "', which is not a readable property of " + TypeNameUtilities.SimpleName(message));
      return null;
    }
    return property;
  }

  private static IPropertySymbol? _property(INamedTypeSymbol type, string name) {
    for (var current = type; current is not null; current = current.BaseType) {
      if (current.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault(static p => p.GetMethod is not null && !p.IsStatic) is { } property) {
        return property;
      }
    }
    return null;
  }

  private static string? _namespaceOf(INamedTypeSymbol type) =>
    TypeNameUtilities.NamespaceName(TypeNameUtilities.NamespaceOf(type)) is { Length: > 0 } ns ? ns : null;

  private static bool _accessible(INamedTypeSymbol type) {
    for (var current = type; current is not null; current = current.ContainingType) {
      if (current.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal) {
        return false;
      }
    }
    return true;
  }

  // -----------------------------------------------------------------------------------------------------------------
  // Registration
  // -----------------------------------------------------------------------------------------------------------------

  private static void _emitRegistrations(SourceProductionContext context, ImmutableArray<LockDefinitionInfo> definitions,
      ImmutableArray<LockMessageInfo> messages) {
    _checkDefinitions(context, definitions);
    var registrations = new StringBuilder();
    foreach (var definition in definitions.Where(static d => d.Placeable && _problemOf(d.Data) is null).OrderBy(static d => d.TypeName, StringComparer.Ordinal)) {
      registrations.AppendLine("    " + G + "LockDefinitionRegistry.Register(" + definition.TypeName + ".Definition);");
    }
    foreach (var message in messages.OrderBy(static m => m.TypeName, StringComparer.Ordinal)) {
      if (_checkMessage(context, message)) {
        registrations.Append(_registration(message));
      }
    }
    if (registrations.Length == 0) {
      return;
    }
    var sb = new StringBuilder();
    sb.AppendLine("// <auto-generated/>");
    sb.AppendLine("#nullable enable");
    sb.AppendLine("namespace Whizbang.Generated;");
    sb.AppendLine();
    sb.AppendLine("internal static class GeneratedLockRegistrations {");
    sb.AppendLine("  // CA2255: intentional ModuleInitializer for AOT-compatible registration");
    sb.AppendLine("#pragma warning disable CA2255");
    sb.AppendLine("  [global::System.Runtime.CompilerServices.ModuleInitializer]");
    sb.AppendLine("#pragma warning restore CA2255");
    sb.AppendLine("  internal static void Register() {");
    sb.Append(registrations);
    sb.AppendLine("  }");
    sb.AppendLine("}");
    context.AddSource("LockRegistrations.g.cs", sb.ToString());
  }

  private static void _checkDefinitions(SourceProductionContext context, ImmutableArray<LockDefinitionInfo> definitions) {
    var valid = definitions.Where(static d => d.Placeable && _problemOf(d.Data) is null).OrderBy(static d => d.TypeName, StringComparer.Ordinal).ToList();
    foreach (var group in valid.GroupBy(static d => d.Data.Name, StringComparer.Ordinal).Where(static g => g.Count() > 1)) {
      var first = group.First();
      foreach (var other in group.Skip(1)) {
        context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.LockNameNotUnique, other.Location, other.TypeName, first.TypeName, group.Key));
      }
    }
    foreach (var group in valid.GroupBy(static d => d.Data.Order).Where(static g => g.Count() > 1)) {
      var first = group.First();
      foreach (var other in group.Skip(1)) {
        context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.LockOrderTie, other.Location, other.TypeName, first.TypeName,
          group.Key.ToString(CultureInfo.InvariantCulture)));
      }
    }
  }

  /// <summary>Reports what is wrong with one message's uses; true when they can be registered.</summary>
  private static bool _checkMessage(SourceProductionContext context, LockMessageInfo message) {
    var ok = message.Nameable;
    if (!message.Nameable) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.LockUseInvalid, message.Location, message.TypeName,
        "generated code cannot name it; make it a non-generic internal or public type"));
    }
    foreach (var problem in message.Problems) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.LockUseInvalid, message.Location, message.TypeName, problem));
      ok = false;
    }
    var takes = message.Uses.Where(static u => u.Kind == 0).ToList();
    if (message.IsEvent && message.Uses.Any(static u => u.Kind != 1)) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.LockUseInvalid, message.Location, message.TypeName,
        "an event already happened and cannot be refused or parked; take the lock on the command that causes it"));
      ok = false;
    }
    foreach (var take in takes.Where(static t => _contention(t) == CONTENTION_WAIT && t.WaitTimeout is null && t.Definition.WaitTimeout is null)) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.LockWaitWithoutTimeout, message.Location, message.TypeName, take.LockName));
      ok = false;
    }
    if (takes.Select(_contention).Distinct().Count() > 1) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.LockMixedContention, message.Location, message.TypeName,
        string.Join(", ", takes.Select(static t => t.LockName))));
    }
    foreach (var upgrade in takes.GroupBy(static t => t.LockType).Where(static g => g.Select(static t => t.Mode).Distinct().Count() > 1)) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.LockUpgrade, message.Location, message.TypeName, upgrade.First().LockName));
      ok = false;
    }
    foreach (var required in message.Uses.Where(static u => u.Kind == 2)) {
      foreach (var take in takes.Where(t => t.Definition.Order <= required.Definition.Order && t.LockType != required.LockType)) {
        context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.LockStepOrder, message.Location, message.TypeName, required.LockName,
          required.Definition.Order.ToString(CultureInfo.InvariantCulture), take.LockName, take.Definition.Order.ToString(CultureInfo.InvariantCulture)));
        ok = false;
      }
    }
    return ok;
  }

  /// <summary>The contention a use resolves to at build time: its own, else its definition's (the service default is unknown here).</summary>
  private static int _contention(LockUseInfo use) => use.OnContention != 0 ? use.OnContention : use.Definition.OnContention;

  private static string _registration(LockMessageInfo message) {
    var m = message.TypeName;
    string Op(LockUseInfo u) => u.OperationId is null ? "null" : "static m => (global::System.Guid?)((" + m + ")m)." + u.OperationId;
    var takes = message.Uses.Where(static u => u.Kind == 0).Select(u => G + "LockTakeUse(" + u.LockType + ".Definition, "
      + (u.Key is null ? "null" : "static m => " + G + "LockKeys.Of(((" + m + ")m)." + u.Key + ")") + ", " + Op(u)
      + ", (" + G + "LockMode)" + u.Mode + ", " + u.Permits + ", (" + G + "LockContention)" + u.OnContention + ", " + _span(u.WaitTimeout) + ")");
    string Ends(int kind) => string.Join(", ", message.Uses.Where(u => u.Kind == kind).Select(u => "new " + G + "LockEndUse(" + u.LockType + ".Definition, " + Op(u) + ")"));
    return "    " + G + "LockUseRegistry.Register(typeof(" + m + "), new " + G + "LockMessageUses(\n"
      + "      [" + string.Join(", ", takes.Select(static t => "new " + t)) + "],\n"
      + "      [" + Ends(1) + "],\n"
      + "      [" + Ends(2) + "]));\n";
  }
}

/// <summary>A lock definition's attribute values.</summary>
internal sealed record LockDefinitionData(
    string Name, int Kind, int Order, int Scope, int Permits, string? Lease, int OnContention, string? WaitTimeout);

/// <summary>One [LockDefinition] class.</summary>
internal sealed record LockDefinitionInfo(
    string TypeName, string ClassName, string? Namespace, LockDefinitionData Data, bool Placeable, Location Location);

/// <summary>One lock use on a message: kind 0 takes, 1 releases, 2 requires.</summary>
internal sealed record LockUseInfo(
    int Kind, string LockType, string LockName, LockDefinitionData Definition, string? Key, string? OperationId, int Mode, int Permits,
    int OnContention, string? WaitTimeout);

/// <summary>One message's lock uses and what is wrong with them.</summary>
internal sealed record LockMessageInfo(
    string TypeName, bool IsEvent, bool Nameable, EquatableArray<LockUseInfo> Uses, EquatableArray<string> Problems, Location Location);
