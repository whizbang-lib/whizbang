// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Whizbang.Generators.Contracts;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators.Analyzers;

/// <summary>
/// Checks each type that stands for another service's message with <c>[RepresentsMessage]</c>: that it can (WHIZ230), that no
/// other type claims the same message and version (WHIZ231), and that it isn't pointless because the real type is here
/// (WHIZ232).
/// </summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/RepresentsMessageAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class RepresentsMessageAnalyzer : DiagnosticAnalyzer {
  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [
    DiagnosticDescriptors.RepresentsMessageInvalid,
    DiagnosticDescriptors.RepresentsMessageTwice,
    DiagnosticDescriptors.RepresentedMessageIsHere,
    DiagnosticDescriptors.RepresentationIncompatible,
    DiagnosticDescriptors.MessageContractLockUnusable,
  ];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterCompilationStartAction(static start => {
      var types = new ConcurrentBag<INamedTypeSymbol>();
      start.RegisterSymbolAction(symbol => {
        if (symbol.Symbol is INamedTypeSymbol type && Representation.Is(type)) {
          types.Add(type);
        }
      }, SymbolKind.NamedType);
      start.RegisterCompilationEndAction(end => _check(end, types));
    });
  }

  private static void _check(CompilationAnalysisContext context, IEnumerable<INamedTypeSymbol> types) {
    var claims = new List<(INamedTypeSymbol Type, Representation Claim)>();
    // By name, so two builds of one source report alike.
    foreach (var type in types.OrderBy(TypeNameUtilities.FullyQualified, StringComparer.Ordinal)) {
      var represented = Representation.Of(type);
      if (_problemOf(type, represented) is { } problem) {
        context.ReportDiagnostic(_on(DiagnosticDescriptors.RepresentsMessageInvalid, type, problem));
      } else {
        claims.AddRange(represented.Select(claim => (type, claim)));
      }
    }
    foreach (var twice in claims.GroupBy(static c => c.Claim).Where(static g => g.Count() > 1)) {
      foreach (var (type, claim) in twice) {
        var other = twice.First(c => !SymbolEqualityComparer.Default.Equals(c.Type, type)).Type;
        var version = claim.Version == 0 ? "any version" : $"version {claim.Version.ToString(CultureInfo.InvariantCulture)}";
        context.ReportDiagnostic(_on(DiagnosticDescriptors.RepresentsMessageTwice, type, TypeNameUtilities.SimpleName(other), version, claim.Message));
      }
    }
    foreach (var (type, message) in claims.Select(static c => (c.Type, c.Claim.Message)).Distinct()) {
      if (context.Compilation.GetTypesByMetadataName(message).FirstOrDefault(DeclaredContractReader.IsMessage) is { } real) {
        context.ReportDiagnostic(_on(DiagnosticDescriptors.RepresentedMessageIsHere, type, message, TypeNameUtilities.Display(real)));
      }
    }
  }

  private static string? _problemOf(INamedTypeSymbol type, IReadOnlyList<Representation> represented) {
    if (DeclaredContractReader.KindOf(type) is null) {
      return "it is not an event, a command or a message.";
    }
    if (type.IsAbstract) {
      return "it is abstract, so nothing can be read as it.";
    }
    if (type.IsGenericType) {
      return "it is generic, so a message can't say which type to read.";
    }
    if (DeclaredContractReader.HasVersion(type)) {
      return "it also has [SchemaVersion], which makes it a message of this project.";
    }
    if (_isPinned(type)) {
      return "it also has [PinnedId], which is for messages of this project.";
    }
    if (represented.Any(static r => string.IsNullOrWhiteSpace(r.Message))) {
      return "the name is blank.";
    }
    if (represented.Any(static r => r.Version < 0)) {
      return "versions count from 1 up.";
    }
    return represented.Distinct().Count() < represented.Count ? "it names one message and version twice." : null;
  }

  private static bool _isPinned(INamedTypeSymbol type) => type.GetAttributes().Any(static a =>
    TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, StandardInterfaceNames.PINNED_ID_ATTRIBUTE));

  private static Diagnostic _on(DiagnosticDescriptor rule, INamedTypeSymbol type, params object?[] arguments) =>
    Diagnostic.Create(rule, LocationUtilities.FirstOrNone(type), [TypeNameUtilities.SimpleName(type), .. arguments]);
}
