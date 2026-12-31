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
/// (WHIZ232). With the sender's lock at hand, also that it can read what is sent (WHIZ233): a copy in
/// <c>.whizbang/represented</c>, or the sender's own file, named with a <c>WhizbangRepresentedContracts</c> item.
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
        var version = claim.Version == 0 ? "any version" : $"version {_number(claim.Version)}";
        context.ReportDiagnostic(_on(DiagnosticDescriptors.RepresentsMessageTwice, type, TypeNameUtilities.SimpleName(other), version, claim.Message));
      }
    }
    _compare(context, claims);
    foreach (var (type, message) in claims.Select(static c => (c.Type, c.Claim.Message)).Distinct()) {
      if (context.Compilation.GetTypesByMetadataName(message).FirstOrDefault(DeclaredContractReader.IsMessage) is { } real) {
        context.ReportDiagnostic(_on(DiagnosticDescriptors.RepresentedMessageIsHere, type, message, TypeNameUtilities.Display(real)));
      }
    }
  }

  /// <summary>Compares each type with the sender's locks for its message, where there are any.</summary>
  private static void _compare(CompilationAnalysisContext context, List<(INamedTypeSymbol Type, Representation Claim)> claims) {
    if (claims.Count == 0) {
      return;
    }
    context.Options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue(MessageContractAnalyzer.PROJECT_FOLDER_PROPERTY, out var projectFolder);
    var set = MessageContractLockSet.Read(
      context.Options.AdditionalFiles.Select(file => new KeyValuePair<string, string>(file.Path, file.GetText(context.CancellationToken)?.ToString() ?? "")),
      path => MessageContractPaths.IsSendersLockPath(path, projectFolder));
    foreach (var unusable in set.Unusable) {
      context.ReportDiagnostic(MessageContractAnalyzer.DiagnosticOf(unusable));
    }
    var locksOf = set.Locks.ToLookup(static l => l.Message, StringComparer.Ordinal);
    foreach (var (type, claim) in claims.Where(c => locksOf.Contains(c.Claim.Message))) {
      if (_incompatibility(context.Compilation, type, claim, [.. locksOf[claim.Message].OrderBy(static l => l.Version)]) is { } problem) {
        context.ReportDiagnostic(_on(DiagnosticDescriptors.RepresentationIncompatible, type, claim.Message, problem));
      }
    }
  }

  private static string? _incompatibility(Compilation compilation, INamedTypeSymbol type, Representation claim, List<MessageContractLock> locks) {
    var latest = locks[^1];
    var sender = claim.Version == 0 ? latest : locks.Find(l => l.Version == claim.Version);
    if (sender is null) {
      return $"version {_number(claim.Version)} is not among the locks at hand, which go up to {_number(latest.Version)}";
    }
    var problems = ContractCompatibility.Problems(
      MessageContractShapeReader.Read(type, DeclaredContractReader.KindOf(type)!, compilation), sender.Shape);
    return problems.Count == 0 ? null : $"version {_number(sender.Version)}: {string.Join("; ", problems)}";
  }

  private static string _number(int number) => number.ToString(CultureInfo.InvariantCulture);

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
