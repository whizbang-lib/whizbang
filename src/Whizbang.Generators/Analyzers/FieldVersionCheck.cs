// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Whizbang.Generators.Contracts;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators.Analyzers;

/// <summary>Reads the <c>[InVersions]</c> attributes of messages for <see cref="MessageContractAnalyzer"/>, and reports what is wrong with them.</summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractFieldVersionTests.cs</tests>
internal static class FieldVersionCheck {
  /// <summary>The versions each member of <paramref name="message"/> is in, or null when something is wrong with them, which is reported.</summary>
  public static List<MemberVersions>? Read(CompilationAnalysisContext context, INamedTypeSymbol message) {
    var members = MessageContractShapeReader.MembersOf(message).Select(p => MemberVersions.Read(message, p)).ToList();
    var problems = members.Where(static m => m.Problem is not null)
      .Select(m => _on(DiagnosticDescriptors.MessageMemberVersionsInvalid, message, m, m.Problem)).ToList();
    if (problems.Count == 0) {
      var versions = Enumerable.Range(
        DeclaredContractReader.FirstVersionOf(message),
        Math.Max(1, DeclaredContractReader.CurrentVersionOf(message, members) - DeclaredContractReader.FirstVersionOf(message) + 1)).ToList();
      problems.AddRange(members
        .Where(m => versions.Exists(v => m.NameIn(v) is null) && !MessageContractShapeReader.CanBeMissing(message, m.Property))
        .Select(m => _on(DiagnosticDescriptors.MessageMemberNotInEveryVersionNeedsDefault, message, m)));
      problems.AddRange(NamesWithTwoMembers(message, members));
      problems.AddRange(UnreadableFormerNames(message, members));
    }
    foreach (var problem in problems) {
      context.ReportDiagnostic(problem);
    }
    return problems.Count == 0 ? members : null;
  }

  /// <summary>
  /// Reports the attribute on a type whose members no message has as its own. An abstract type's members are those of the
  /// messages that derive from it, here or in another project.
  /// </summary>
  public static void ReportOutsideMessages(CompilationAnalysisContext context, IEnumerable<INamedTypeSymbol> messages, IEnumerable<INamedTypeSymbol> others) {
    var bases = new HashSet<ISymbol>(messages.SelectMany(_basesOf), SymbolEqualityComparer.Default);
    foreach (var type in others.Where(t => !t.IsAbstract && t.TypeKind is TypeKind.Class or TypeKind.Struct && !bases.Contains(t.OriginalDefinition))) {
      foreach (var member in type.GetMembers().OfType<IPropertySymbol>().Select(p => MemberVersions.Read(type, p)).Where(static m => m.IsGiven)) {
        context.ReportDiagnostic(_on(DiagnosticDescriptors.InVersionsOutsideMessage, type, member));
      }
    }
  }

  private static IEnumerable<INamedTypeSymbol> _basesOf(INamedTypeSymbol type) {
    for (var level = type.BaseType; level is not null; level = level.BaseType) {
      yield return level.OriginalDefinition;
    }
  }

  /// <summary>Each member that had another name and can't be read under it, so an older message would lose its value.</summary>
  public static IEnumerable<Diagnostic> UnreadableFormerNames(INamedTypeSymbol type, IEnumerable<MemberVersions> members) => members
    .Where(static m => m.FormerNames.Any() && !JsonMemberRules.CanBeSetAfterConstruction(m.Property))
    .Select(m => _on(DiagnosticDescriptors.FormerNameUnreadable, type, m, string.Join("', '", m.FormerNames)));

  /// <summary>
  /// Each pair of members that had one name, in one version or in two, reported once. A message at version 1 says nothing of
  /// its version, so nothing would tell whose an older message's value is. Names are compared as they are read: without
  /// regard to case.
  /// </summary>
  public static IEnumerable<Diagnostic> NamesWithTwoMembers(INamedTypeSymbol type, IReadOnlyList<MemberVersions> members) {
    var first = DeclaredContractReader.FirstVersionOf(type);
    var versions = Enumerable.Range(first, Math.Max(1, DeclaredContractReader.CurrentVersionOf(type, members) - first + 1)).ToList();
    return members
      .SelectMany(member => versions.Select(version => (Member: member, Version: version, Name: member.NameIn(version))).Where(static had => had.Name is not null)
        .GroupBy(static had => had.Name!, StringComparer.Ordinal).Select(static names => names.First()))
      .GroupBy(static had => had.Name!, StringComparer.OrdinalIgnoreCase)
      .Select(static had => (First: had.First(), Second: had.FirstOrDefault(other => other.Member != had.First().Member)))
      .Where(static clash => clash.Second.Member is not null)
      .GroupBy(static clash => (clash.First.Member.Property.Name, clash.Second.Member.Property.Name)).Select(static same => same.First())
      .Select(clash => _on(DiagnosticDescriptors.MessageMemberNameUsedTwice, type, clash.First.Member, clash.First.Name, _number(clash.First.Version),
        clash.Second.Member.Property.Name, _number(clash.Second.Version)));
  }

  private static string _number(int number) => number.ToString(CultureInfo.InvariantCulture);

  private static Diagnostic _on(DiagnosticDescriptor rule, INamedTypeSymbol type, MemberVersions member, params object?[] more) =>
    Diagnostic.Create(rule, LocationUtilities.FirstOrNone(member.Property), [TypeNameUtilities.SimpleName(type), member.Property.Name, .. more]);
}
