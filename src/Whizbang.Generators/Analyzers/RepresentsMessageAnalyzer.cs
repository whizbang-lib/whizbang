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
    DiagnosticDescriptors.FormerNameUnreadable,
    DiagnosticDescriptors.MessageMemberNameUsedTwice,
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
      if (Representation.ProblemOf(type, represented) is { } problem) {
        context.ReportDiagnostic(_on(DiagnosticDescriptors.RepresentsMessageInvalid, type, problem));
      } else {
        claims.AddRange(represented.Select(claim => (type, claim)));
        var members = MessageContractShapeReader.MembersOf(type).Select(p => MemberVersions.Read(type, p)).ToList();
        foreach (var found in FieldVersionCheck.UnreadableFormerNames(type, members).Concat(FieldVersionCheck.NamesWithTwoMembers(type, members))) {
          context.ReportDiagnostic(found);
        }
      }
    }
    // By full name: a message is read by it, whichever assembly sent it.
    foreach (var claimed in claims.GroupBy(static c => (c.Claim.Message, c.Claim.Version))) {
      var claimants = claimed.Select(static c => c.Type).Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default).ToList();
      if (claimants.Count == 1) {
        continue;
      }
      var version = claimed.Key.Version == 0 ? "any version" : $"version {_number(claimed.Key.Version)}";
      foreach (var type in claimants) {
        var other = claimants.Find(t => !SymbolEqualityComparer.Default.Equals(t, type));
        context.ReportDiagnostic(_on(DiagnosticDescriptors.RepresentsMessageTwice, type, TypeNameUtilities.SimpleName(other), version, claimed.Key.Message));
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
      // One lock can come more than one way: a copy kept here, and the library's own.
      context.Options.AdditionalFiles.Where(file => MessageContractPaths.IsSendersLockPath(file.Path, projectFolder))
        .Select(file => new KeyValuePair<string, string>(file.Path, file.GetText(context.CancellationToken)?.ToString() ?? ""))
        .GroupBy(static file => file.Value, StringComparer.Ordinal).Select(static same => same.First()),
      path => MessageContractPaths.IsSendersLockPath(path, projectFolder));
    foreach (var unusable in set.Unusable) {
      context.ReportDiagnostic(MessageContractAnalyzer.DiagnosticOf(unusable));
    }
    var locksOf = set.Locks.ToLookup(static l => l.Message, StringComparer.Ordinal);
    // A message can have a name of its own, which its locks are kept under and nobody sends it as.
    var messageOf = set.Locks.GroupBy(static l => l.Type, StringComparer.Ordinal).ToDictionary(static g => g.Key, static g => g.First().Message, StringComparer.Ordinal);
    foreach (var (type, claim) in claims.Where(c => messageOf.ContainsKey(c.Claim.Message))) {
      if (_incompatibility(context.Compilation, type, claim, [.. locksOf[messageOf[claim.Message]].OrderBy(static l => l.Version)]) is { } problem) {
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

  private static Diagnostic _on(DiagnosticDescriptor rule, INamedTypeSymbol type, params object?[] arguments) =>
    Diagnostic.Create(rule, LocationUtilities.FirstOrNone(type), [TypeNameUtilities.SimpleName(type), .. arguments]);
}
