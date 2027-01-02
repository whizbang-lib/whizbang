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
      .Select(m => _on(DiagnosticDescriptors.MessageMemberVersionsInvalid, message, m, m.Problem))
      .Concat(members.Where(static m => m.NamesGiven.Count > 0).Select(m => _on(DiagnosticDescriptors.FormerNameInvalid, message, m,
        $"'{TypeNameUtilities.SimpleName(message)}' is a message, whose versions say when a member had another name. Use [InVersions(Through = n, Name = \"{m.NamesGiven[0]}\")].")))
      .ToList();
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
      var members = type.GetMembers().OfType<IPropertySymbol>().Select(p => MemberVersions.Read(type, p)).ToList();
      foreach (var problem in members.Where(static m => m.IsGiven).Select(m => _on(DiagnosticDescriptors.InVersionsOutsideMessage, type, m))
          .Concat(_formerNameProblems(type, members)).Concat(UnreadableFormerNames(type, members.Where(static m => !m.IsGiven)))) {
        context.ReportDiagnostic(problem);
      }
    }
  }

  // What is wrong with the names [FormerName] gives the members of a type messages carry. A name that was two members' puts an
  // old value in the wrong one, whatever the case it was written in.
  private static IEnumerable<Diagnostic> _formerNameProblems(INamedTypeSymbol type, List<MemberVersions> members) => members
    .SelectMany(member => member.NamesGiven.Select(name => (Member: member, Problem: _problemOf(name, member, members))).Where(static found => found.Problem is not null).Take(1))
    .Select(found => _on(DiagnosticDescriptors.FormerNameInvalid, type, found.Member, found.Problem));

  private static string? _problemOf(string name, MemberVersions member, List<MemberVersions> members) {
    if (string.IsNullOrWhiteSpace(name)) {
      return "the name is blank.";
    }
    if (name == member.OwnName) {
      return $"'{name}' is its own name.";
    }
    // Two members that had one name are one mistake, reported on the first.
    var others = members.Where(other => (other != member && _isCalled(other, name))
      || (members.IndexOf(other) > members.IndexOf(member) && other.NamesGiven.Contains(name, StringComparer.OrdinalIgnoreCase)));
    return others.FirstOrDefault() is { } taken ? $"'{name}' is or was the name of '{taken.Property.Name}', so nothing tells whose an older value is." : null;
  }

  private static bool _isCalled(MemberVersions member, string name) => string.Equals(member.OwnName, name, StringComparison.OrdinalIgnoreCase);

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
