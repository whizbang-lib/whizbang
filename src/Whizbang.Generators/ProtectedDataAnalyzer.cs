// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Roslyn analyzer for subject-scoped data protection (#2850): a declaration the generator cannot protect correctly is an
/// error from the start, so a protected value is never stored under no subject, under the wrong subject, or as an
/// identifier that cannot be erased. It resolves declarations the way the generator does
/// (<see cref="ProtectedDataResolver"/>), reading an attribute from a property or its primary-constructor parameter.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#analyzers</docs>
/// <tests>tests/Whizbang.Generators.Tests/ProtectedDataAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class ProtectedDataAnalyzer : DiagnosticAnalyzer {
  private const string CATEGORY = "Whizbang.DataProtection";

  /// <summary>
  /// WHIZ149: Error. A command or event has a <c>[Protected]</c> member but no <c>[DataSubjectId]</c> member, on itself or a
  /// base type, so there is no subject to hold the member's key.
  /// </summary>
  /// <docs>operations/diagnostics/whiz149</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ProtectedDataAnalyzerTests.cs:AProtectedMember_WithNoSubjectId_ReportsWHIZ149Async</tests>
  public static readonly DiagnosticDescriptor ProtectedWithoutSubject = new(
    id: "WHIZ149",
    title: "Protected member has no data subject",
    messageFormat: "'{0}' has protected members but no [DataSubjectId] member. A protected value is encrypted under its "
      + "subject's key: mark the member that identifies the subject with [DataSubjectId].",
    category: CATEGORY,
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "Every protected value belongs to a subject whose key encrypts it and whose erasure destroys it. Without a "
      + "subject id, a write of the message fails at run time rather than store the value unprotected.");

  /// <summary>WHIZ144: Error. A <c>[DataSubjectId]</c> member is also <c>[Protected]</c>; an identifier must stay readable.</summary>
  /// <docs>operations/diagnostics/whiz144</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ProtectedDataAnalyzerTests.cs:ASubjectIdThatIsProtected_ReportsWHIZ144Async</tests>
  public static readonly DiagnosticDescriptor ProtectedSubjectId = new(
    id: "WHIZ144",
    title: "Data subject id is protected",
    messageFormat: "'{0}' is both [DataSubjectId] and [Protected]. The subject id is what keys are found and erasure is "
      + "located by, so it stays readable: remove [Protected] from it.",
    category: CATEGORY,
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "A subject id is never encrypted: reads resolve the keys of a message from its subject ids before anything "
      + "is decrypted, and erasure finds a subject's events by them.");

  /// <summary>WHIZ145: Error. A <c>[Protected]</c> member is also a stream id or a key; an identifier cannot be erased.</summary>
  /// <docs>operations/diagnostics/whiz145</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ProtectedDataAnalyzerTests.cs:AProtectedStreamIdOrSupersedingKey_ReportsWHIZ145Async</tests>
  public static readonly DiagnosticDescriptor ProtectedIdentifier = new(
    id: "WHIZ145",
    title: "Protected value used as an identifier or key",
    messageFormat: "'{0}' is [Protected] and also [{1}]. Identifiers and keys are stored in the clear and are never "
      + "erased: identify the stream or key by a value that is not sensitive.",
    category: CATEGORY,
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "Sensitive data must never be an identifier: identifiers are copied into columns and indexes that a key "
      + "destroy cannot reach.");

  /// <summary>
  /// WHIZ146: Error. A <c>[Protected]</c> member's subject is ambiguous (the type has more than one <c>[DataSubjectId]</c>
  /// member and the attribute names none with <c>Subject</c>) or names a member that is not a subject id.
  /// </summary>
  /// <docs>operations/diagnostics/whiz146</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ProtectedDataAnalyzerTests.cs:TwoSubjects_AndAMemberNamingNone_OrNamingANonSubject_ReportWHIZ146Async</tests>
  public static readonly DiagnosticDescriptor AmbiguousSubject = new(
    id: "WHIZ146",
    title: "Protected member's subject is ambiguous",
    messageFormat: "Protected member '{0}' of '{1}' does not name its subject: {2}. Set Subject = nameof(...) to the "
      + "[DataSubjectId] member whose subject the value belongs to.",
    category: CATEGORY,
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "With more than one subject on a message, each protected value must say whose it is, so erasing one subject "
      + "erases exactly that subject's values.");

  /// <summary>
  /// WHIZ147: Error. A <c>[Protected]</c> member is declared on a type that is not a command or an event; in this release
  /// only message members are encrypted, so the value would be stored in plaintext.
  /// </summary>
  /// <docs>operations/diagnostics/whiz147</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ProtectedDataAnalyzerTests.cs:AProtectedMemberOutsideACommandOrEvent_ReportsWHIZ147Async</tests>
  public static readonly DiagnosticDescriptor ProtectedOutsideMessage = new(
    id: "WHIZ147",
    title: "Protected member outside a command or event",
    messageFormat: "'{0}' is [Protected] on '{1}', which is not a command or an event. Protected members are encrypted on "
      + "commands and events: move the value onto the message, or mark the message's member that holds it.",
    category: CATEGORY,
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "A [Protected] attribute the pipeline does not act on would leave the value in plaintext while the code "
      + "reads as if it were protected.");

  /// <summary>WHIZ148: Error. A <c>[DataSubjectId]</c> member is not a Guid, a nullable Guid or a Whizbang id.</summary>
  /// <docs>operations/diagnostics/whiz148</docs>
  /// <tests>tests/Whizbang.Generators.Tests/ProtectedDataAnalyzerTests.cs:ASubjectIdOfAnotherType_ReportsWHIZ148Async</tests>
  public static readonly DiagnosticDescriptor SubjectIdType = new(
    id: "WHIZ148",
    title: "Data subject id has an unsupported type",
    messageFormat: "[DataSubjectId] member '{0}' is a '{1}'. A subject id is a Guid, a nullable Guid or a Whizbang id.",
    category: CATEGORY,
    defaultSeverity: DiagnosticSeverity.Error,
    isEnabledByDefault: true,
    description: "Subject keys and the stored erasure locator are keyed by a UUID.");

  /// <inheritdoc />
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [ProtectedWithoutSubject, ProtectedSubjectId, ProtectedIdentifier, AmbiguousSubject, ProtectedOutsideMessage, SubjectIdType];

  private const string I_EVENT = "global::Whizbang.Core.IEvent";
  private const string I_COMMAND = "global::Whizbang.Core.ICommand";

  /// <inheritdoc />
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterSymbolAction(_analyzeType, SymbolKind.NamedType);
  }

  private static void _analyzeType(SymbolAnalysisContext context) {
    var type = (INamedTypeSymbol)context.Symbol;
    var declaredProtected = ProtectedDataResolver.Members(type, ProtectedDataResolver.PROTECTED_ATTRIBUTE, declaredOnly: true);
    var declaredSubjects = ProtectedDataResolver.Members(type, ProtectedDataResolver.SUBJECT_ID_ATTRIBUTE, declaredOnly: true);
    if (declaredProtected.Count == 0 && declaredSubjects.Count == 0) {
      return;
    }

    foreach (var subject in declaredSubjects) {
      if (!ProtectedDataResolver.IsSubjectIdType(subject.Property.Type)) {
        context.ReportDiagnostic(Diagnostic.Create(SubjectIdType, _location(subject), subject.Property.Name,
          TypeNameUtilities.MinimallyQualified(subject.Property.Type)));
      }
    }

    var isMessage = type.AllInterfaces.Any(static i =>
      TypeNameUtilities.IsFullyQualifiedNamed(i, I_EVENT) || TypeNameUtilities.IsFullyQualifiedNamed(i, I_COMMAND));
    foreach (var member in declaredProtected) {
      _analyzeProtectedMember(context, type, member, declaredSubjects, isMessage);
    }

    if (isMessage) {
      _analyzeSubjects(context, type, declaredProtected);
    }
  }

  // What a protected member declared on the type may not be: a subject id, an identifier, or outside a message.
  private static void _analyzeProtectedMember(SymbolAnalysisContext context, INamedTypeSymbol type,
      ProtectedDataResolver.Attributed member, List<ProtectedDataResolver.Attributed> declaredSubjects, bool isMessage) {
    if (declaredSubjects.Exists(s => s.Property.Name == member.Property.Name)) {
      context.ReportDiagnostic(Diagnostic.Create(ProtectedSubjectId, _location(member), member.Property.Name));
    }
    foreach (var identifier in ProtectedDataResolver.IdentifierAttributes) {
      if (ProtectedDataResolver.AttributeOf(type, member.Property, identifier) is { } marked) {
        context.ReportDiagnostic(Diagnostic.Create(ProtectedIdentifier, _location(member), member.Property.Name,
          TypeNameUtilities.SimpleName(marked.AttributeClass!).Replace("Attribute", string.Empty)));
      }
    }
    if (!isMessage) {
      context.ReportDiagnostic(Diagnostic.Create(ProtectedOutsideMessage, _location(member), member.Property.Name,
        TypeNameUtilities.SimpleName(type)));
    }
  }

  // The subject of each protected member the type declares, against every subject id it has, its base types' included.
  private static void _analyzeSubjects(SymbolAnalysisContext context, INamedTypeSymbol type, List<ProtectedDataResolver.Attributed> declaredProtected) {
    if (declaredProtected.Count == 0) {
      return;
    }
    var subjects = ProtectedDataResolver.Members(type, ProtectedDataResolver.SUBJECT_ID_ATTRIBUTE);
    if (subjects.Count == 0) {
      context.ReportDiagnostic(Diagnostic.Create(ProtectedWithoutSubject, type.Locations.FirstOrDefault(), TypeNameUtilities.SimpleName(type)));
      return;
    }
    foreach (var member in declaredProtected) {
      if (ProtectedDataResolver.SubjectIndexOf(member.Attribute, subjects) >= 0) {
        continue;
      }
      var reason = ProtectedDataResolver.SubjectOf(member.Attribute) is { } named
        ? $"'{named}' is not a [DataSubjectId] member"
        : $"the type has {subjects.Count} [DataSubjectId] members";
      context.ReportDiagnostic(Diagnostic.Create(AmbiguousSubject, _location(member), member.Property.Name,
        TypeNameUtilities.SimpleName(type), reason));
    }
  }

  // The member's declaration: a record's positional parameter or the property. Only members declared in source are reported.
  private static Location? _location(ProtectedDataResolver.Attributed member) => member.Property.Locations.FirstOrDefault();
}
